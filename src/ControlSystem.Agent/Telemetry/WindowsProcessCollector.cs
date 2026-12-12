using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using ControlSystem.Contracts;

namespace ControlSystem.Agent.Telemetry;

public interface IProcessSource
{
    // Ownership of all returned handles transfers to the caller.
    IReadOnlyList<IProcessHandle> FindByName(string exactName);
}

public interface IProcessHandle : IDisposable
{
    int Pid { get; }
    DateTimeOffset StartedAtUtc { get; }
    int SessionId { get; }
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsProcessSource : IProcessSource
{
    public IReadOnlyList<IProcessHandle> FindByName(string exactName) =>
        Process.GetProcessesByName(exactName).Select(p => new Handle(p)).ToArray();

    private sealed class Handle(Process process) : IProcessHandle
    {
        public int Pid => process.Id;
        public DateTimeOffset StartedAtUtc => process.StartTime.ToUniversalTime();
        public int SessionId => process.SessionId;
        public void Dispose() => process.Dispose();
    }
}

public sealed class WindowsProcessCollector
{
    private readonly ProcessTargetOptions[] _targets;
    private readonly IProcessSource _source;

    public WindowsProcessCollector(ProcessMonitoringOptions options, IProcessSource source)
    {
        if (!options.IsValid()) throw new ArgumentException("Invalid ProcessMonitoring allowlist.", nameof(options));
        _source = source;
        _targets = !options.Enabled ? [] : options.Targets.Select(t => new ProcessTargetOptions
        {
            Id = t.Id,
            DisplayName = t.DisplayName,
            ProcessNames = t.ProcessNames.Select(ProcessMonitoringOptions.Normalize).ToArray()
        }).ToArray();
    }

    public ProcessMonitoringTelemetry Collect(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_targets.Length == 0) return new(ProcessCollectionStatus.Disabled, []);
        return new(ProcessCollectionStatus.Collected, _targets.Select(t => Observe(t, token)).ToArray());
    }

    private ProcessObservation Observe(ProcessTargetOptions target, CancellationToken token)
    {
        var instances = new List<ProcessInstance>();
        var pids = new HashSet<int>();
        var missingPids = 0;
        foreach (var name in target.ProcessNames)
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<IProcessHandle> matches;
            try { matches = _source.FindByName(name); }
            catch (Exception ex) when (Unavailable(ex))
            {
                token.ThrowIfCancellationRequested();
                // A failed alias lookup cannot establish the total, even if another alias matched.
                return new(target.Id, target.DisplayName, ProcessObservationStatus.Unknown, null, [], false);
            }
            try
            {
                foreach (var process in matches)
                {
                    token.ThrowIfCancellationRequested();
                    // The exact match itself is evidence, even if the process has already exited.
                    var pid = Optional(() => process.Pid);
                    if (pid is null or <= 0) { missingPids++; continue; }
                    if (!pids.Add(pid.Value) || instances.Count == ProcessLimits.MaxInstances) continue;
                    var started = Optional(() => process.StartedAtUtc);
                    var session = Optional(() => process.SessionId);
                    instances.Add(new(pid.Value, started, session < 0 ? null : session));
                }
            }
            finally
            {
                foreach (var process in matches) process.Dispose();
            }
        }
        token.ThrowIfCancellationRequested();
        var count = pids.Count + missingPids;
        return new(target.Id, target.DisplayName,
            count == 0 ? ProcessObservationStatus.Stopped : ProcessObservationStatus.Running,
            count, instances, count > instances.Count);
    }

    private static T? Optional<T>(Func<T> read) where T : struct
    {
        try { return read(); }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private static bool Unavailable(Exception ex) =>
        ex is UnauthorizedAccessException or Win32Exception or InvalidOperationException or NotSupportedException or IOException;
}
