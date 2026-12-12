using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ControlSystem.Contracts;

namespace ControlSystem.Server.Monitoring;

public enum DeviceHistoryRange { OneHour = 1, SixHours = 6, TwentyFourHours = 24 }
public enum DeviceHistoryStatus { Available, Empty, Unavailable, LimitExceeded }
public sealed record HistoryPoint(DateTimeOffset TimestampUtc, double? CpuUsagePercent,
    double? MemoryUsedGiB, IReadOnlyDictionary<string, double?> DiskFreeGiB);
public sealed record DeviceHistoryResult(DeviceHistoryStatus Status, DateTimeOffset StartUtc,
    DateTimeOffset EndUtc, int BucketSeconds, IReadOnlyList<HistoryPoint> Points,
    IReadOnlyList<string> DiskNames, int SamplesRead);
public sealed record DeviceHistoryRow(long Id, DateTimeOffset LastSeenAtUtc, string TelemetryJson, bool IsSimulated = false);

/// <summary>Internal server read boundary; callers must enforce OperatorUi session validity.</summary>
public interface IDeviceHistoryReader
{
    bool IsAvailable { get; }
    IAsyncEnumerable<DeviceHistoryRow> ReadAsync(Guid deviceId, DateTimeOffset startUtc,
        DateTimeOffset endUtc, CancellationToken cancellationToken);
}

public sealed class UnavailableDeviceHistoryReader : IDeviceHistoryReader
{
    public bool IsAvailable => false;
    public async IAsyncEnumerable<DeviceHistoryRow> ReadAsync(Guid deviceId, DateTimeOffset startUtc,
        DateTimeOffset endUtc, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.CompletedTask;
        yield break;
    }
}

public sealed class DeviceHistoryService(IDeviceHistoryReader reader, TimeProvider clock)
{
    public const int MaximumRows = 10_000;
    public const int MaximumPayloadCharacters = 65_536;
    public const long MaximumJsonBytes = 64L * 1024 * 1024;
    public const int MaximumDiskNames = 128;
    private const double GiB = 1073741824d;

    public async Task<DeviceHistoryResult> ReadAsync(Guid deviceId, DeviceHistoryRange range,
        CancellationToken cancellationToken)
    {
        if (deviceId == Guid.Empty) throw new ArgumentException("Device ID must be non-empty.", nameof(deviceId));
        var bucketSeconds = range switch
        {
            DeviceHistoryRange.OneHour => 10,
            DeviceHistoryRange.SixHours => 60,
            DeviceHistoryRange.TwentyFourHours => 300,
            _ => throw new ArgumentOutOfRangeException(nameof(range))
        };
        cancellationToken.ThrowIfCancellationRequested();
        var end = clock.GetUtcNow().ToUniversalTime();
        var start = end.AddHours(-(int)range);
        var count = (int)(end - start).TotalSeconds / bucketSeconds;
        DeviceHistoryResult Result(DeviceHistoryStatus status, int samples = 0,
            IReadOnlyList<HistoryPoint>? points = null, IReadOnlyList<string>? disks = null) =>
            new(status, start, end, bucketSeconds, points ?? [], disks ?? [], samples);
        if (!reader.IsAvailable) return Result(DeviceHistoryStatus.Unavailable);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var readToken = timeout.Token;
        var bins = Enumerable.Range(0, count).Select(_ => new Bucket()).ToArray();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var window = new HistoryReadWindow(start, end);
        await foreach (var row in reader.ReadAsync(deviceId, start, end, readToken).WithCancellation(readToken))
        {
            readToken.ThrowIfCancellationRequested();
            if (window.Read(row) is not { } telemetry)
                return Result(DeviceHistoryStatus.LimitExceeded, window.Rows);
            var bin = bins[(int)((row.LastSeenAtUtc - start).Ticks / TimeSpan.FromSeconds(bucketSeconds).Ticks)];
            if (telemetry.CpuUsagePercent is { } cpu && double.IsFinite(cpu) && cpu is >= 0 and <= 100) bin.Cpu.Add(cpu);
            if (telemetry.MemoryTotalBytes > 0 && telemetry.MemoryAvailableBytes >= 0 &&
                telemetry.MemoryAvailableBytes <= telemetry.MemoryTotalBytes)
                bin.Memory.Add((telemetry.MemoryTotalBytes - telemetry.MemoryAvailableBytes) / GiB);
            if (telemetry.Disks is null || telemetry.Disks.Count > MonitoringProtocol.MaxDisks)
                throw new InvalidDataException("Invalid history disks.");
            var sampleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var disk in telemetry.Disks)
            {
                if (disk is null || string.IsNullOrWhiteSpace(disk.Name) || disk.Name.Length > 200 ||
                    !sampleNames.Add(disk.Name) || disk.TotalBytes <= 0 || disk.FreeBytes < 0 || disk.FreeBytes > disk.TotalBytes)
                    throw new InvalidDataException("Invalid history disk.");
                names.Add(disk.Name);
                if (names.Count > MaximumDiskNames) return Result(DeviceHistoryStatus.LimitExceeded, window.Rows);
                if (!bin.Disks.TryGetValue(disk.Name, out var average)) bin.Disks[disk.Name] = average = new();
                average.Add(disk.FreeBytes / GiB);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var sortedNames = names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var points = bins.Select((b, i) => new HistoryPoint(start.AddSeconds(i * bucketSeconds), b.Cpu.Value,
            b.Memory.Value, sortedNames.ToDictionary(name => name,
                name => b.Disks.TryGetValue(name, out var average) ? average.Value : null,
                StringComparer.OrdinalIgnoreCase))).ToArray();
        return Result(window.Rows == 0 ? DeviceHistoryStatus.Empty : DeviceHistoryStatus.Available, window.Rows, points, sortedNames);
    }

    private sealed class Bucket
    {
        public Average Cpu { get; } = new();
        public Average Memory { get; } = new();
        public Dictionary<string, Average> Disks { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
    private sealed class Average
    {
        private double _sum;
        private int _count;
        public void Add(double value) { _sum += value; _count++; }
        public double? Value => _count == 0 ? null : _sum / _count;
    }
}

/// <summary>Shared per-query byte, row and ordering guards for both history views.</summary>
internal sealed class HistoryReadWindow(DateTimeOffset start, DateTimeOffset end)
{
    private long _bytes;
    private DateTimeOffset? _previousTime;
    private long _previousId;
    public int Rows { get; private set; }

    // Null means the whole result must be discarded due to a limit.
    public TelemetrySnapshot? Read(DeviceHistoryRow row)
    {
        if (++Rows > DeviceHistoryService.MaximumRows ||
            row.TelemetryJson.Length is 0 or > DeviceHistoryService.MaximumPayloadCharacters ||
            (_bytes += Encoding.UTF8.GetByteCount(row.TelemetryJson)) > DeviceHistoryService.MaximumJsonBytes)
            return null;
        if (row.LastSeenAtUtc < start || row.LastSeenAtUtc >= end ||
            _previousTime > row.LastSeenAtUtc || (_previousTime == row.LastSeenAtUtc && _previousId >= row.Id))
            throw new InvalidDataException("History reader returned an invalid range or order.");
        _previousTime = row.LastSeenAtUtc;
        _previousId = row.Id;
        return JsonSerializer.Deserialize<TelemetrySnapshot>(row.TelemetryJson, MonitoringProtocol.Json)
            ?? throw new InvalidDataException("History payload is missing.");
    }
}
