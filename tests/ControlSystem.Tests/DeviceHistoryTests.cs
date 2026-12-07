using System.Runtime.CompilerServices;
using System.Text.Json;
using ControlSystem.Contracts;
using ControlSystem.Server.Monitoring;

namespace ControlSystem.Tests;

public sealed class DeviceHistoryTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Device = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    [Theory]
    [InlineData(DeviceHistoryRange.OneHour, 10, 360)]
    [InlineData(DeviceHistoryRange.SixHours, 60, 360)]
    [InlineData(DeviceHistoryRange.TwentyFourHours, 300, 288)]
    public async Task Ranges_are_anchored_to_server_now_and_empty_buckets_are_null(DeviceHistoryRange range, int seconds, int bins)
    {
        var reader = new Reader([]);
        var result = await new DeviceHistoryService(reader, new Clock()).ReadAsync(Device, range, Ct);
        Assert.Equal(DeviceHistoryStatus.Empty, result.Status);
        Assert.Equal(End.AddHours(-(int)range), result.StartUtc);
        Assert.Equal(End, result.EndUtc);
        Assert.Equal(seconds, result.BucketSeconds);
        Assert.Equal(bins, result.Points.Count);
        Assert.Equal(Device, reader.Device);
        Assert.All(result.Points, point => { Assert.Null(point.CpuUsagePercent); Assert.Null(point.MemoryUsedGiB); Assert.Empty(point.DiskFreeGiB); });
        Assert.Equal(result.StartUtc, result.Points[0].TimestampUtc);
        Assert.Equal(End.AddSeconds(-seconds), result.Points[^1].TimestampUtc);
    }

    [Fact]
    public async Task Averages_cpu_nonnull_ram_bytes_to_gib_and_disks_without_filling_gaps()
    {
        var start = End.AddHours(-1);
        var rows = new[] {
            Row(1, start, null, 2, 1, [new("C:", 10L << 30, 2L << 30)]),
            Row(2, start.AddSeconds(5), 20, 4, 1, [new("c:", 10L << 30, 4L << 30)]),
            Row(3, start.AddSeconds(9), 40, 4, 2, []),
            Row(4, start.AddSeconds(10), null, 8, 2, []) };
        var result = await Service(rows).ReadAsync(Device, DeviceHistoryRange.OneHour, Ct);
        Assert.Equal(DeviceHistoryStatus.Available, result.Status);
        Assert.Equal(4, result.SamplesRead);
        Assert.Single(result.DiskNames);
        Assert.Equal(30, result.Points[0].CpuUsagePercent);
        Assert.Equal(2, result.Points[0].MemoryUsedGiB);
        Assert.Equal(3, result.Points[0].DiskFreeGiB["C:"]);
        Assert.Null(result.Points[1].CpuUsagePercent);
        Assert.Equal(6, result.Points[1].MemoryUsedGiB);
        Assert.Null(result.Points[1].DiskFreeGiB["C:"]);
        Assert.Null(result.Points[2].MemoryUsedGiB);
    }

    [Theory]
    [InlineData(-1)] [InlineData(101)]
    public async Task Invalid_cpu_samples_do_not_contribute(double cpu)
    {
        var result = await Service([Row(1, End.AddSeconds(-10), cpu)]).ReadAsync(Device, DeviceHistoryRange.OneHour, Ct);
        Assert.Null(result.Points[^1].CpuUsagePercent);
    }

    [Fact]
    public async Task Equal_timestamps_are_processed_in_id_order()
    {
        var result = await Service([Row(1, End.AddSeconds(-10), 10), Row(2, End.AddSeconds(-10), 30)])
            .ReadAsync(Device, DeviceHistoryRange.OneHour, Ct);
        Assert.Equal(20, result.Points[^1].CpuUsagePercent);
        await Assert.ThrowsAsync<InvalidDataException>(() => Service([Row(2, End.AddSeconds(-10)), Row(1, End.AddSeconds(-10))])
            .ReadAsync(Device, DeviceHistoryRange.OneHour, Ct));
    }

    [Theory]
    [InlineData(-3601)] [InlineData(0)]
    public async Task Broken_reader_cannot_return_out_of_range_data(int offset)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Service([Row(1, End.AddSeconds(offset))])
            .ReadAsync(Device, DeviceHistoryRange.OneHour, Ct));
    }

    [Fact]
    public async Task Invalid_parameters_and_cancelled_requests_fail_before_reading()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Service([]).ReadAsync(Guid.Empty, DeviceHistoryRange.OneHour, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Service([]).ReadAsync(Device, (DeviceHistoryRange)2, Ct));
        using var stop = new CancellationTokenSource(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service([]).ReadAsync(Device, DeviceHistoryRange.OneHour, stop.Token));
    }

    [Fact]
    public async Task Cancellation_interrupts_an_inflight_reader()
    {
        var reader = new BlockingReader();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var task = new DeviceHistoryService(reader, new Clock()).ReadAsync(Device, DeviceHistoryRange.OneHour, stop.Token);
        await reader.Entered.Task.WaitAsync(Ct);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task Inmemory_explicitly_reports_unavailable()
    {
        var result = await new DeviceHistoryService(new UnavailableDeviceHistoryReader(), new Clock())
            .ReadAsync(Device, DeviceHistoryRange.OneHour, Ct);
        Assert.Equal(DeviceHistoryStatus.Unavailable, result.Status);
        Assert.Empty(result.Points);
    }

    [Fact]
    public async Task Row_limit_reports_no_partial_series_and_stops_at_sentinel()
    {
        var rows = Enumerable.Range(1, DeviceHistoryService.MaximumRows + 2).Select(n => Row(n, End.AddSeconds(-10)));
        var result = await Service(rows).ReadAsync(Device, DeviceHistoryRange.OneHour, Ct);
        Assert.Equal(DeviceHistoryStatus.LimitExceeded, result.Status);
        Assert.Equal(DeviceHistoryService.MaximumRows + 1, result.SamplesRead);
        Assert.Empty(result.Points); Assert.Empty(result.DiskNames);
    }

    [Fact]
    public async Task Exactly_maximum_rows_is_complete()
    {
        var result = await Service(Enumerable.Range(1, DeviceHistoryService.MaximumRows).Select(n => Row(n, End.AddSeconds(-10))))
            .ReadAsync(Device, DeviceHistoryRange.OneHour, Ct);
        Assert.Equal(DeviceHistoryStatus.Available, result.Status);
        Assert.Equal(DeviceHistoryService.MaximumRows, result.SamplesRead);
        Assert.Equal(360, result.Points.Count);
    }

    [Theory]
    [InlineData("")] [InlineData("oversize")]
    public async Task Per_row_transfer_guard_is_explicit(string value)
    {
        var json = value.Length == 0 ? "" : new string('x', DeviceHistoryService.MaximumPayloadCharacters + 1);
        var result = await Service([new(1, End.AddSeconds(-10), json)]).ReadAsync(Device, DeviceHistoryRange.OneHour, Ct);
        Assert.Equal(DeviceHistoryStatus.LimitExceeded, result.Status);
        Assert.Empty(result.Points);
    }

    [Fact]
    public async Task Total_byte_limit_returns_no_partial_series()
    {
        var payload = Row(1, End.AddSeconds(-10)).TelemetryJson;
        payload = payload.PadRight(60000); // JSON whitespace remains valid.
        var result = await Service(Enumerable.Range(1, 1200).Select(n => new DeviceHistoryRow(n, End.AddSeconds(-10), payload)))
            .ReadAsync(Device, DeviceHistoryRange.OneHour, Ct);
        Assert.Equal(DeviceHistoryStatus.LimitExceeded, result.Status);
        Assert.Empty(result.Points);
        Assert.InRange(result.SamplesRead, 1118, 1120);
    }

    [Fact]
    public async Task Historical_volume_churn_is_bounded()
    {
        var result = await Service(Enumerable.Range(1, 129).Select(n => Row(n, End.AddSeconds(-10), disks: [new($"volume-{n}", 10, 5)])))
            .ReadAsync(Device, DeviceHistoryRange.OneHour, Ct);
        Assert.Equal(DeviceHistoryStatus.LimitExceeded, result.Status);
        Assert.Empty(result.Points);
    }

    [Fact]
    public async Task Corrupt_json_is_an_error_not_an_incomplete_series()
    {
        await Assert.ThrowsAsync<JsonException>(() => Service([new(1, End.AddSeconds(-10), "{")])
            .ReadAsync(Device, DeviceHistoryRange.OneHour, Ct));
    }

    private static DeviceHistoryService Service(IEnumerable<DeviceHistoryRow> rows) => new(new Reader(rows), new Clock());
    private static DeviceHistoryRow Row(long id, DateTimeOffset time, double? cpu = 10,
        long totalGiB = 4, long availableGiB = 2, IReadOnlyList<DiskTelemetry>? disks = null) =>
        new(id, time, JsonSerializer.Serialize(new TelemetrySnapshot(cpu, totalGiB << 30, availableGiB << 30, 1, disks ?? []), MonitoringProtocol.Json));
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => End; }
    private sealed class Reader(IEnumerable<DeviceHistoryRow> rows) : IDeviceHistoryReader
    {
        public bool IsAvailable => true;
        public Guid Device { get; private set; }
        public async IAsyncEnumerable<DeviceHistoryRow> ReadAsync(Guid deviceId, DateTimeOffset startUtc, DateTimeOffset endUtc,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Device = deviceId;
            await Task.CompletedTask;
            foreach (var row in rows) { cancellationToken.ThrowIfCancellationRequested(); yield return row; }
        }
    }
    private sealed class BlockingReader : IDeviceHistoryReader
    {
        public bool IsAvailable => true;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async IAsyncEnumerable<DeviceHistoryRow> ReadAsync(Guid deviceId, DateTimeOffset startUtc, DateTimeOffset endUtc,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Entered.SetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }
    }
}
