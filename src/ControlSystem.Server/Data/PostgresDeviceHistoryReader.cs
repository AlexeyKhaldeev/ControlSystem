using System.Runtime.CompilerServices;
using ControlSystem.Server.Monitoring;
using Microsoft.EntityFrameworkCore;

namespace ControlSystem.Server.Data;

public sealed class PostgresDeviceHistoryReader(IDbContextFactory<MonitoringDbContext> factory) : IDeviceHistoryReader
{
    public bool IsAvailable => true;

    public async IAsyncEnumerable<DeviceHistoryRow> ReadAsync(Guid deviceId, DateTimeOffset startUtc,
        DateTimeOffset endUtc, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (deviceId == Guid.Empty) throw new ArgumentException("Device ID must be non-empty.", nameof(deviceId));
        if (startUtc.Offset != TimeSpan.Zero || endUtc.Offset != TimeSpan.Zero ||
            endUtc <= startUtc || endUtc - startUtc > TimeSpan.FromHours(24))
            throw new ArgumentOutOfRangeException(nameof(endUtc));
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        // EF parameterizes UUID, bounds and LIMIT. CASE bounds text before transfer even if
        // a manually modified database contains a payload larger than the heartbeat limit.
        var query = db.TelemetryHistory.AsNoTracking()
            .Where(h => h.DeviceId == deviceId && h.LastSeenAtUtc >= startUtc && h.LastSeenAtUtc < endUtc)
            .OrderBy(h => h.LastSeenAtUtc).ThenBy(h => h.Id)
            .Take(DeviceHistoryService.MaximumRows + 1)
            .Select(h => new DeviceHistoryRow(h.Id, h.LastSeenAtUtc,
                h.TelemetryJson.Length <= DeviceHistoryService.MaximumPayloadCharacters ? h.TelemetryJson : "", h.IsSimulated));
        await foreach (var row in query.AsAsyncEnumerable().WithCancellation(cancellationToken)) yield return row;
    }
}
