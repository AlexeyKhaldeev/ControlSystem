using ControlSystem.Contracts;
using Microsoft.Extensions.Options;

namespace ControlSystem.Server.Monitoring;

public sealed record ProcessTransition(string TargetId, string DisplayName, DateTimeOffset LastSeenAtUtc,
    ProcessObservationStatus Previous, ProcessObservationStatus Current, bool PossibleRestart, bool IsSimulated);

public sealed record ProcessHistoryResult(DeviceHistoryStatus Status, IReadOnlyList<ProcessTransition> Events, bool Truncated);

public sealed class ProcessHistoryService(IDeviceHistoryReader reader, TimeProvider clock, IOptions<MonitoringOptions> options)
{
    public const int MaximumEvents = 256;

    public async Task<ProcessHistoryResult> ReadAsync(Guid deviceId, CancellationToken token)
    {
        if (deviceId == Guid.Empty) throw new ArgumentException("Device ID must be non-empty.", nameof(deviceId));
        token.ThrowIfCancellationRequested();
        if (!reader.IsAvailable) return new(DeviceHistoryStatus.Unavailable, [], false);

        var end = clock.GetUtcNow().ToUniversalTime();
        var start = end.AddHours(-24);
        var window = new HistoryReadWindow(start, end);
        var offlineAfter = TimeSpan.FromSeconds(options.Value.OfflineAfterSeconds);
        var events = new Queue<ProcessTransition>(MaximumEvents);
        var truncated = false;
        var observed = false;
        var previous = new Dictionary<string, ProcessObservation>(StringComparer.OrdinalIgnoreCase);
        var current = new Dictionary<string, ProcessObservation>(StringComparer.OrdinalIgnoreCase);
        DateTimeOffset? lastSeen = null;
        bool? simulated = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var readToken = timeout.Token;

        await foreach (var row in reader.ReadAsync(deviceId, start, end, readToken).WithCancellation(readToken))
        {
            readToken.ThrowIfCancellationRequested();
            if (window.Read(row) is not { } sample)
                return new(DeviceHistoryStatus.LimitExceeded, [], false);

            if (simulated != row.IsSimulated || row.LastSeenAtUtc - lastSeen > offlineAfter)
                previous.Clear();
            simulated = row.IsSimulated;
            lastSeen = row.LastSeenAtUtc;

            // Only compare adjacent samples. Missing targets, legacy and omitted blocks break continuity.
            current.Clear();
            if (sample.ProcessMonitoring is { Status: ProcessCollectionStatus.Collected } collection)
            {
                foreach (var target in collection.Targets)
                {
                    observed = true;
                    current.Add(target.TargetId, target);
                    if (!previous.TryGetValue(target.TargetId, out var before)) continue;
                    var restart = before.Status == target.Status && PossibleRestart(before, target);
                    if (!restart && before.Status == target.Status) continue;
                    if (events.Count == MaximumEvents)
                    {
                        events.Dequeue();
                        truncated = true;
                    }
                    events.Enqueue(new(target.TargetId, target.DisplayName, row.LastSeenAtUtc,
                        before.Status, target.Status, restart, row.IsSimulated));
                }
            }
            (previous, current) = (current, previous);
        }
        readToken.ThrowIfCancellationRequested();
        return new(observed ? DeviceHistoryStatus.Available : DeviceHistoryStatus.Empty,
            events.Reverse().ToArray(), truncated);
    }

    private static bool PossibleRestart(ProcessObservation before, ProcessObservation after)
    {
        // Count changes alone are not restarts. Require a complete turnover of known identities.
        static bool Complete(ProcessObservation target) =>
            target.Status == ProcessObservationStatus.Running && !target.Truncated &&
            target.Instances.Count > 0 && target.Instances.Count == target.InstanceCount &&
            target.Instances.All(i => i.Pid > 0 && i.StartedAtUtc.HasValue);

        return Complete(before) && Complete(after) && !before.Instances.Any(old =>
            after.Instances.Any(next => old.Pid == next.Pid && old.StartedAtUtc == next.StartedAtUtc));
    }
}
