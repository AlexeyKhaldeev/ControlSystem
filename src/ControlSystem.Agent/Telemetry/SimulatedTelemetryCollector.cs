using System.Diagnostics;
using ControlSystem.Contracts;
using Microsoft.Extensions.Options;

namespace ControlSystem.Agent.Telemetry;

public sealed class SimulatedTelemetryCollector(IOptions<ProcessMonitoringOptions>? options = null) : ITelemetryCollector
{
    private readonly Stopwatch _uptime = Stopwatch.StartNew();
    private readonly ProcessMonitoringOptions _monitoring = options?.Value ?? new();
    private int _step;
    public bool IsSimulated => true;
    public string Hostname => "SIM-" + Environment.MachineName;
    public string OperatingSystemName => "Windows 11 (simulated on " + System.Runtime.InteropServices.RuntimeInformation.OSDescription + ")";

    public Task<TelemetrySnapshot> CollectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        const long gib = 1_073_741_824;
        return Task.FromResult(new TelemetrySnapshot(
            Math.Round(15 + Random.Shared.NextDouble() * 55, 1),
            16 * gib, (long)((4 + Random.Shared.NextDouble() * 6) * gib),
            (long)_uptime.Elapsed.TotalSeconds,
            [new("C:\\", 512 * gib, 210 * gib), new("D:\\", 1024 * gib, 680 * gib)], SimulateProcesses()));
    }

    private ProcessMonitoringTelemetry? SimulateProcesses()
    {
        if (!_monitoring.Enabled) return new(ProcessCollectionStatus.Disabled, []);
        var step = _step;
        _step = (_step + 1) % 5;
        if (step == 4) return null; // Legacy heartbeat.
        return new(ProcessCollectionStatus.Collected, _monitoring.Targets.Select((target, index) =>
        {
            var pid = 1000 + index * 10;
            return step switch
            {
                0 => new ProcessObservation(target.Id, target.DisplayName, ProcessObservationStatus.Running, 2,
                    [new(pid, DateTimeOffset.UtcNow, 1), new(pid + 1, null, 2)], false),
                1 => new(target.Id, target.DisplayName, ProcessObservationStatus.Stopped, 0, [], false),
                2 => new(target.Id, target.DisplayName, ProcessObservationStatus.Unknown, null, [], false),
                _ => new(target.Id, target.DisplayName, ProcessObservationStatus.Running, 1,
                    [new(pid + 2, DateTimeOffset.UtcNow, 1)], false)
            };
        }).ToArray());
    }
}
