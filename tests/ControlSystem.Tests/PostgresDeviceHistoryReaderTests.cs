using System.Diagnostics;
using ControlSystem.Server.Data;
using ControlSystem.Server.Monitoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace ControlSystem.Tests;

public sealed class PostgresDeviceHistoryReaderTests
{
    public static bool IsConfigured => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CONTROLSYSTEM_TEST_POSTGRES"));
    private const string Prerequisite = "Set CONTROLSYSTEM_TEST_POSTGRES to a dedicated PostgreSQL database; no InMemory fallback.";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset End = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact(SkipUnless = nameof(IsConfigured), Skip = Prerequisite)]
    public async Task Reads_real_history_by_device_half_open_time_bounds_and_stable_id_order()
    {
        await using var database = await Database.CreateAsync();
        using var services = database.Services();
        var store = services.GetRequiredService<PostgresDeviceStore>();
        var start = End.AddHours(-1);
        var device = Guid.NewGuid();
        foreach (var time in new[] { start.AddTicks(-10), start, start, End.AddTicks(-10), End })
            await store.UpsertAsync(Snapshot(device, time), Ct);
        await store.UpsertAsync(Snapshot(Guid.NewGuid(), start), Ct);
        var rows = await ReadAll(services.GetRequiredService<PostgresDeviceHistoryReader>(), device, start, End);
        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { start, start, End.AddTicks(-10) }, rows.Select(r => r.LastSeenAtUtc));
        Assert.True(rows[0].Id < rows[1].Id);
        Assert.All(rows, row => Assert.Equal(Snapshot(device, start).TelemetryJson, row.TelemetryJson));
        var result = await new DeviceHistoryService(services.GetRequiredService<PostgresDeviceHistoryReader>(), new Clock())
            .ReadAsync(device, DeviceHistoryRange.OneHour, Ct);
        Assert.Equal(DeviceHistoryStatus.Available, result.Status);
        Assert.Equal(3, result.SamplesRead);
        Assert.Equal(2, result.Points.Count(p => p.MemoryUsedGiB is not null));
    }

    [Fact(SkipUnless = nameof(IsConfigured), Skip = Prerequisite)]
    public async Task Reader_bounds_database_rows_and_service_rejects_truncated_series()
    {
        await using var database = await Database.CreateAsync();
        using var services = database.Services();
        var device = Guid.NewGuid();
        await using (var db = database.Context())
        {
            for (var n = 0; n < DeviceHistoryService.MaximumRows + 2; n++) db.TelemetryHistory.Add(History(Snapshot(device, End.AddSeconds(-10))));
            await db.SaveChangesAsync(Ct);
        }
        var reader = services.GetRequiredService<PostgresDeviceHistoryReader>();
        Assert.Equal(DeviceHistoryService.MaximumRows + 1, (await ReadAll(reader, device, End.AddHours(-1), End)).Count);
        var result = await new DeviceHistoryService(reader, new Clock()).ReadAsync(device, DeviceHistoryRange.OneHour, Ct);
        Assert.Equal(DeviceHistoryStatus.LimitExceeded, result.Status);
        Assert.Empty(result.Points);
    }

    [Fact(SkipUnless = nameof(IsConfigured), Skip = Prerequisite)]
    public async Task Oversize_payload_is_not_transferred_and_cancellation_is_propagated()
    {
        await using var database = await Database.CreateAsync();
        using var services = database.Services();
        var device = Guid.NewGuid();
        await using (var db = database.Context())
        {
            var history = History(Snapshot(device, End.AddSeconds(-10)));
            history.TelemetryJson = new string('x', 100000);
            db.TelemetryHistory.Add(history);
            await db.SaveChangesAsync(Ct);
        }
        var reader = services.GetRequiredService<PostgresDeviceHistoryReader>();
        Assert.Empty(Assert.Single(await ReadAll(reader, device, End.AddHours(-1), End)).TelemetryJson);
        var result = await new DeviceHistoryService(reader, new Clock()).ReadAsync(device, DeviceHistoryRange.OneHour, Ct);
        Assert.Equal(DeviceHistoryStatus.LimitExceeded, result.Status);
        using var stop = new CancellationTokenSource(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var row in reader.ReadAsync(device, End.AddHours(-1), End, stop.Token)) { }
        });
    }

    [Fact(SkipUnless = nameof(IsConfigured), Skip = Prerequisite)]
    public async Task Explain_analyze_uses_existing_device_time_index_for_bounded_projection()
    {
        await using var database = await Database.CreateAsync();
        using var services = database.Services();
        var device = Guid.NewGuid();
        await using (var db = database.Context())
        {
            for (var n = 0; n < 10000; n++) db.TelemetryHistory.Add(History(Snapshot(n % 100 == 0 ? device : Guid.NewGuid(), End.AddSeconds(-n - 1))));
            await db.SaveChangesAsync(Ct);
        }
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var analyze = new NpgsqlCommand("ANALYZE \"TelemetryHistory\"", connection)) await analyze.ExecuteNonQueryAsync(Ct);
        await using var explain = new NpgsqlCommand("""
            EXPLAIN (ANALYZE, BUFFERS) SELECT "Id", "LastSeenAtUtc",
                CASE WHEN length("TelemetryJson") <= 65536 THEN "TelemetryJson" ELSE '' END
            FROM "TelemetryHistory"
            WHERE "DeviceId" = @device AND "LastSeenAtUtc" >= @start AND "LastSeenAtUtc" < @end
            ORDER BY "LastSeenAtUtc", "Id" LIMIT @limit
            """, connection);
        explain.Parameters.AddWithValue("device", device);
        explain.Parameters.AddWithValue("start", End.AddHours(-1));
        explain.Parameters.AddWithValue("end", End);
        explain.Parameters.AddWithValue("limit", DeviceHistoryService.MaximumRows + 1);
        var lines = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync(Ct))
            while (await reader.ReadAsync(Ct)) lines.Add(reader.GetString(0));
        var plan = string.Join(Environment.NewLine, lines);
        TestContext.Current.TestOutputHelper!.WriteLine(plan);
        Assert.Contains("IX_TelemetryHistory_DeviceId_LastSeenAtUtc_Id", plan);
        Assert.Contains("Buffers:", plan);
        var watch = Stopwatch.StartNew();
        var result = await new DeviceHistoryService(services.GetRequiredService<PostgresDeviceHistoryReader>(), new Clock())
            .ReadAsync(device, DeviceHistoryRange.OneHour, Ct);
        Assert.Equal(36, result.SamplesRead);
        TestContext.Current.TestOutputHelper.WriteLine($"Bounded projection plus service aggregation: {watch.Elapsed.TotalMilliseconds:F2}ms, {result.SamplesRead} samples, {result.Points.Count} bins. Local warm smoke, not a capacity SLA.");
    }

    [Fact(SkipUnless = nameof(IsConfigured), Skip = Prerequisite)]
    public async Task Full_day_at_normal_heartbeat_frequency_aggregates_all_8640_samples()
    {
        await using var database = await Database.CreateAsync();
        using var services = database.Services();
        var device = Guid.NewGuid();
        await using (var db = database.Context())
        {
            for (var n = 0; n < 8640; n++) db.TelemetryHistory.Add(History(Snapshot(device, End.AddHours(-24).AddSeconds(n * 10))));
            await db.SaveChangesAsync(Ct);
        }
        var watch = Stopwatch.StartNew();
        var result = await new DeviceHistoryService(services.GetRequiredService<PostgresDeviceHistoryReader>(), new Clock())
            .ReadAsync(device, DeviceHistoryRange.TwentyFourHours, Ct);
        Assert.Equal(DeviceHistoryStatus.Available, result.Status);
        Assert.Equal(8640, result.SamplesRead);
        Assert.Equal(288, result.Points.Count);
        Assert.All(result.Points, point => Assert.NotNull(point.MemoryUsedGiB));
        TestContext.Current.TestOutputHelper!.WriteLine($"24h / 8640 normal heartbeat samples / 288 bins: bounded read plus aggregation {watch.Elapsed.TotalMilliseconds:F2}ms. Synthetic payload and local warm PostgreSQL; not production capacity proof.");
    }

    private static async Task<List<DeviceHistoryRow>> ReadAll(IDeviceHistoryReader reader, Guid device, DateTimeOffset start, DateTimeOffset end)
    {
        var rows = new List<DeviceHistoryRow>();
        await foreach (var row in reader.ReadAsync(device, start, end, Ct)) rows.Add(row);
        return rows;
    }
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => End; }
    private static DeviceSnapshot Snapshot(Guid device, DateTimeOffset time) =>
        DeviceSnapshot.From(TestData.Heartbeat(time) with { DeviceId = device }, time);
    private static TelemetryHistorySnapshot History(DeviceSnapshot snapshot) => new()
    {
        DeviceId = snapshot.DeviceId, Hostname = snapshot.Hostname, OperatingSystem = snapshot.OperatingSystem,
        AgentVersion = snapshot.AgentVersion, SampledAtUtc = snapshot.SampledAtUtc, LastSeenAtUtc = snapshot.LastSeenAtUtc,
        IsSimulated = snapshot.IsSimulated, TelemetryJson = snapshot.TelemetryJson
    };
    internal sealed class Database(string connectionString, string schema) : IAsyncDisposable
    {
        public string ConnectionString => connectionString;
        public MonitoringDbContext Context() => new(new DbContextOptionsBuilder<MonitoringDbContext>().UseNpgsql(connectionString).Options);
        public ServiceProvider Services() => new ServiceCollection()
            .AddDbContextFactory<MonitoringDbContext>(o => o.UseNpgsql(connectionString))
            .AddSingleton<PostgresDeviceStore>().AddSingleton<PostgresDeviceHistoryReader>().BuildServiceProvider();
        public static async Task<Database> CreateAsync()
        {
            var schema = "history_read_test_" + Guid.NewGuid().ToString("N");
            var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("CONTROLSYSTEM_TEST_POSTGRES")) { SearchPath = schema };
            await using var admin = new NpgsqlConnection(connection.ConnectionString);
            await admin.OpenAsync(Ct);
            await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin);
            await create.ExecuteNonQueryAsync(Ct);
            var database = new Database(connection.ConnectionString, schema);
            try
            {
                await using var db = database.Context();
                await db.Database.MigrateAsync(Ct);
                return database;
            }
            catch { await database.DisposeAsync(); throw; }
        }
        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
