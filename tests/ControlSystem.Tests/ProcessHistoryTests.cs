using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ControlSystem.Contracts;
using ControlSystem.Server.Data;
using ControlSystem.Server.Monitoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static ControlSystem.Contracts.ProcessObservationStatus;

namespace ControlSystem.Tests;

public sealed class ProcessHistoryTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Start = End.AddDays(-1);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProcessHistoryService Service(IDeviceHistoryReader reader, int seconds = 35) =>
        new(reader, new ManualClock(End), Options.Create(new MonitoringOptions { OfflineAfterSeconds = seconds }));

    private static ProcessObservation Target(ProcessObservationStatus status, string id = "app") =>
        new(id, "Application", status, status switch { Running => 1, Stopped => 0, _ => null },
            status == Running ? [new ProcessInstance(123, Start.AddSeconds(-30), 2)] : [], false);

    private static ProcessMonitoringTelemetry Collect(params ProcessObservation[] targets) =>
        new(ProcessCollectionStatus.Collected, targets);

    private static HeartbeatRequest Request(ProcessMonitoringTelemetry? block)
    {
        var request = TestData.Heartbeat(Start);
        return request with { Telemetry = request.Telemetry with { ProcessMonitoring = block } };
    }

    private static DeviceHistoryRow Row(int offset, ProcessMonitoringTelemetry? block, bool simulated = false) =>
        new(offset, Start.AddSeconds(offset), DeviceSnapshot.From(Request(block), Start).TelemetryJson, simulated);

    [Fact]
    public async Task Only_adjacent_targets_within_configured_online_window_have_transitions()
    {
        var running = Collect(Target(Running));
        var stopped = Collect(Target(Stopped));
        var reader = new Reader([
            Row(0, stopped), Row(12, Collect(Target(Running, "APP") with { DisplayName = "Renamed" })),
            Row(25, stopped), Row(26, null), Row(27, running),
            Row(28, new(ProcessCollectionStatus.OmittedDueToSize, [])), Row(29, stopped),
            Row(30, new(ProcessCollectionStatus.Disabled, [])), Row(31, running),
            Row(32, Collect(Target(Running, "other"))), Row(33, stopped), Row(34, running, true),
            Row(35, Collect(Target(Unknown)), true), Row(36, stopped, true), Row(37, stopped, true)
        ]);
        var result = await Service(reader, 12).ReadAsync(TestData.DeviceId, Ct);
        Assert.Equal(DeviceHistoryStatus.Available, result.Status);
        Assert.False(result.Truncated);
        Assert.Equal(new[] { (Unknown, Stopped), (Running, Unknown), (Stopped, Running) },
            result.Events.Select(e => (e.Previous, e.Current)));
        Assert.True(result.Events[0].IsSimulated);
        Assert.Equal("Renamed", result.Events[^1].DisplayName);
        Assert.Equal(Start.AddSeconds(12), result.Events[^1].LastSeenAtUtc);
    }

    [Fact]
    public async Task Restart_requires_complete_disjoint_identity_sets_including_start_time()
    {
        var app = Target(Running);
        ProcessObservation Instances(params ProcessInstance[] instances) =>
            app with { Instances = instances, InstanceCount = instances.Length };
        var first = app.Instances[0];
        var reused = first with { StartedAtUtc = Start };
        var changed = first with { Pid = 456 };
        var unknown = first with { StartedAtUtc = null };
        var truncated = app with
        {
            Truncated = true, InstanceCount = 17,
            Instances = Enumerable.Range(1, 16).Select(n => first with { Pid = n }).ToArray()
        };
        var sequence = new[] { app, Instances(reused), Instances(changed), Instances(changed, first),
            app, Instances(unknown), Instances(changed), truncated, app };
        var result = await Service(new Reader(sequence.Select((t, i) => Row(i, Collect(t)))))
            .ReadAsync(TestData.DeviceId, Ct);
        Assert.Equal(new[] { Start.AddSeconds(2), Start.AddSeconds(1) }, result.Events.Select(e => e.LastSeenAtUtc));
        Assert.All(result.Events, e => Assert.True(e.PossibleRestart));
    }

    [Fact]
    public async Task Event_cap_keeps_most_recent_but_read_budget_failure_discards_everything()
    {
        var rows = Enumerable.Range(0, 300).Select(n => Row(n, Collect(Target(n % 2 == 0 ? Running : Stopped)))).ToArray();
        var result = await Service(new Reader(rows)).ReadAsync(TestData.DeviceId, Ct);
        Assert.True(result.Truncated);
        Assert.Equal(ProcessHistoryService.MaximumEvents, result.Events.Count);
        Assert.Equal(Start.AddSeconds(299), result.Events[0].LastSeenAtUtc);
        var over = await Service(new Reader(rows.Append(new(301, End.AddSeconds(-1), "")))).ReadAsync(TestData.DeviceId, Ct);
        Assert.Equal(DeviceHistoryStatus.LimitExceeded, over.Status);
        Assert.Empty(over.Events);
    }

    private sealed class Reader(IEnumerable<DeviceHistoryRow> rows) : IDeviceHistoryReader
    {
        public bool IsAvailable => true;
        public async IAsyncEnumerable<DeviceHistoryRow> ReadAsync(Guid deviceId, DateTimeOffset startUtc,
            DateTimeOffset endUtc, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Assert.Equal(TestData.DeviceId, deviceId);
            Assert.Equal(Start, startUtc);
            Assert.Equal(End, endUtc);
            await Task.CompletedTask;
            foreach (var row in rows) { cancellationToken.ThrowIfCancellationRequested(); yield return row; }
        }
    }

    public static bool IsConfigured => PostgresDeviceHistoryReaderTests.IsConfigured;
    private const string Prerequisite = "Set CONTROLSYSTEM_TEST_POSTGRES to a dedicated PostgreSQL database.";

    [Fact(SkipUnless = nameof(IsConfigured), Skip = Prerequisite)]
    public async Task PostgreSql_scopes_process_transitions_and_retains_latest_independently()
    {
        await using var database = await PostgresDeviceHistoryReaderTests.Database.CreateAsync();
        using var services = database.Services();
        var store = services.GetRequiredService<PostgresDeviceStore>();
        var service = Service(services.GetRequiredService<PostgresDeviceHistoryReader>());
        var running = Request(Collect(Target(Running)));
        var stopped = Request(Collect(Target(Stopped)));
        await store.UpsertAsync(DeviceSnapshot.From(running, Start.AddSeconds(-1)), Ct);
        await store.UpsertAsync(DeviceSnapshot.From(stopped, Start), Ct);
        await store.UpsertAsync(DeviceSnapshot.From(running with { DeviceId = Guid.NewGuid() }, Start.AddSeconds(1)), Ct);
        await store.UpsertAsync(DeviceSnapshot.From(running, Start.AddSeconds(10)), Ct);
        await store.UpsertAsync(DeviceSnapshot.From(Request(null), Start.AddSeconds(20)), Ct);
        await store.UpsertAsync(DeviceSnapshot.From(stopped, Start.AddSeconds(30)), Ct);
        await store.UpsertAsync(DeviceSnapshot.From(stopped, End.AddSeconds(-10)), Ct);
        await store.UpsertAsync(DeviceSnapshot.From(running, End), Ct);
        var transition = Assert.Single((await service.ReadAsync(TestData.DeviceId, Ct)).Events);
        Assert.Equal(Start.AddSeconds(10), transition.LastSeenAtUtc);
        Assert.True(transition.IsSimulated);
        Assert.Equal((Stopped, Running), (transition.Previous, transition.Current));
        Assert.Equal(3, await store.PruneHistoryAsync(Start.AddSeconds(10), 100, Ct));
        Assert.Empty((await service.ReadAsync(TestData.DeviceId, Ct)).Events);
        var latest = (await store.ListAsync(Ct)).Single(d => d.DeviceId == TestData.DeviceId);
        Assert.Equal(End, latest.LastSeenAtUtc);
        Assert.Equal(Running, latest.ToResponse(End, TimeSpan.FromSeconds(35)).Telemetry.ProcessMonitoring!.Targets[0].Status);
    }

    [Theory(SkipUnless = nameof(IsConfigured), Skip = Prerequisite)]
    [InlineData(3, 1, DeviceHistoryStatus.Available)]
    [InlineData(16, 16, DeviceHistoryStatus.LimitExceeded)]
    public async Task PostgreSql_day_budget(int targets, int count, DeviceHistoryStatus expected)
    {
        await using var database = await PostgresDeviceHistoryReaderTests.Database.CreateAsync();
        using var services = database.Services();
        var reader = services.GetRequiredService<PostgresDeviceHistoryReader>();
        var request = Request(Collect(Enumerable.Range(1, targets).Select(i =>
            Target(Running, $"app-{i}") with
            {
                InstanceCount = count,
                Instances = Enumerable.Range(1, count).Select(j =>
                    new ProcessInstance(i * 1000 + j, Start.AddMinutes(-1), 1)).ToArray()
            }).ToArray()));
        var snapshot = DeviceSnapshot.From(request, Start);
        var bytes = Encoding.UTF8.GetByteCount(snapshot.TelemetryJson);
        var wire = JsonSerializer.SerializeToUtf8Bytes(request, MonitoringProtocol.Json).Length;
        Assert.InRange(wire, 1, 65536);
        await using var db = database.Context();
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "TelemetryHistory" ("DeviceId","Hostname","OperatingSystem","AgentVersion",
                "SampledAtUtc","LastSeenAtUtc","IsSimulated","TelemetryJson")
            SELECT {request.DeviceId}, {request.Hostname}, {request.OperatingSystem}, {request.AgentVersion},
                {Start}, {Start} + n * interval '10 seconds', true, {snapshot.TelemetryJson}
            FROM generate_series(0, 8639) AS n
            """, Ct);
        Assert.Equal(8640, inserted);
        var watch = Stopwatch.StartNew();
        var result = await Service(reader).ReadAsync(request.DeviceId, Ct);
        var elapsed = watch.ElapsedMilliseconds;
        watch.Restart();
        var charts = await new DeviceHistoryService(reader, new ManualClock(End))
            .ReadAsync(request.DeviceId, DeviceHistoryRange.TwentyFourHours, Ct);
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"Day {targets}x{count}: wire={wire}, snapshot={bytes}, total={bytes * 8640L}, process={elapsed}ms, chart={watch.ElapsedMilliseconds}ms, rows={charts.SamplesRead}");
        Assert.Equal(expected, result.Status);
        Assert.Equal(expected, charts.Status);
        Assert.Empty(result.Events);
        if (expected == DeviceHistoryStatus.Available) Assert.Equal(8640, charts.SamplesRead);
    }
}
