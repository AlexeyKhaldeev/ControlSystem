using System.ComponentModel;
using ControlSystem.Agent;
using ControlSystem.Agent.Telemetry;
using ControlSystem.Contracts;
using Microsoft.Extensions.Options;

namespace ControlSystem.Tests;

public sealed class ProcessCollectorTests
{
    private static ProcessTargetOptions Target(string id = "show") =>
        new() { Id = id, DisplayName = "Show Player", ProcessNames = ["Show.Player.EXE"] };
    private static ProcessMonitoringOptions Enabled() => new() { Enabled = true, Targets = [Target()] };

    [Theory]
    [InlineData("")]
    [InlineData(".exe")]
    [InlineData(" show.exe")]
    [InlineData("show*.exe")]
    [InlineData("show?.exe")]
    [InlineData(@"c:\apps\show.exe")]
    [InlineData("bin/show.exe")]
    [InlineData("show\nplayer")]
    public void Invalid_names_are_rejected(string name)
    {
        var config = Enabled();
        config.Targets[0].ProcessNames = [name];
        Assert.Throws<ArgumentException>(() => new WindowsProcessCollector(config, new Source(_ => [])));
    }

    [Fact]
    public void Configuration_requires_stable_ids_and_bounded_unique_aliases()
    {
        var config = Enabled();
        config.Targets = [];
        Assert.False(config.IsValid());
        config.Targets = [Target(), Target("SHOW")];
        Assert.False(config.IsValid());
        config.Targets = [Target("bad id")];
        Assert.False(config.IsValid());
        config.Targets = [Target(new string('a', 33))];
        Assert.False(config.IsValid());
        config.Targets = Enumerable.Range(1, 17).Select(i => Target($"player-{i}")).ToArray();
        Assert.False(config.IsValid());
        config.Targets = config.Targets[..16];
        Assert.True(config.IsValid());
        var target = config.Targets[0];
        target.ProcessNames = ["Show", "show.EXE"];
        Assert.False(config.IsValid());
        target.ProcessNames = [new string('a', 129)];
        Assert.False(config.IsValid());
        target.ProcessNames = Enumerable.Range(1, 9).Select(i => $"App{i}").ToArray();
        Assert.False(config.IsValid());
        target.ProcessNames = target.ProcessNames[..8];
        Assert.True(config.IsValid());
        target.DisplayName = new string('a', 65);
        Assert.False(config.IsValid());
    }

    [Fact]
    public void Disabled_does_not_query_windows()
    {
        var collector = new WindowsProcessCollector(new(), new Source(_ => throw new InvalidOperationException()));
        var result = collector.Collect(CancellationToken.None);
        Assert.Equal(ProcessCollectionStatus.Disabled, result.Status);
        Assert.Empty(result.Targets);
    }

    [Fact]
    public void Exact_aliases_are_normalized_and_deduplicated_by_pid_and_every_handle_is_released()
    {
        var config = Enabled();
        config.Targets[0].ProcessNames = ["Show.Player.EXE", "Another"];
        var handles = Enumerable.Range(1, 18).Select(i => new Handle(i)).ToArray();
        var duplicate = new Handle(2);
        var collector = new WindowsProcessCollector(config, new Source(name => name switch
        {
            "Show.Player" => handles,
            "Another" => [duplicate],
            _ => throw new ArgumentException(name)
        }));
        config.Targets[0].Id = "changed";
        var observation = Assert.Single(collector.Collect(CancellationToken.None).Targets);
        Assert.Equal("show", observation.TargetId);
        Assert.Equal(ProcessObservationStatus.Running, observation.Status);
        Assert.Equal(18, observation.InstanceCount);
        Assert.Equal(16, observation.Instances.Count);
        Assert.True(observation.Truncated);
        Assert.All(handles.Append(duplicate), h => Assert.Equal(1, h.Disposed));
    }

    [Fact]
    public void Lookup_failure_is_unknown_and_other_targets_still_collect()
    {
        var config = Enabled();
        var other = Target("other");
        other.ProcessNames = ["Other"];
        config.Targets = [Target(), other];
        var collector = new WindowsProcessCollector(config, new Source(name =>
            name == "Show.Player" ? throw new UnauthorizedAccessException() : []));
        var observations = collector.Collect(CancellationToken.None).Targets;
        Assert.Equal(ProcessObservationStatus.Unknown, observations[0].Status);
        Assert.Null(observations[0].InstanceCount);
        Assert.Equal(ProcessObservationStatus.Stopped, observations[1].Status);
        Assert.Equal(0, observations[1].InstanceCount);
    }

    [Fact]
    public void Exited_and_restricted_matches_remain_running_without_invented_metadata()
    {
        var exited = new Handle(1) { ReadPid = () => throw new InvalidOperationException() };
        var restricted = new Handle(2) { ReadStart = () => throw new Win32Exception(5) };
        var noSession = new Handle(3) { ReadSession = () => throw new UnauthorizedAccessException() };
        var collector = new WindowsProcessCollector(Enabled(), new Source(_ => [exited, restricted, noSession]));
        var observation = Assert.Single(collector.Collect(CancellationToken.None).Targets);
        Assert.Equal(ProcessObservationStatus.Running, observation.Status);
        Assert.Equal(3, observation.InstanceCount);
        Assert.True(observation.Truncated);
        Assert.Equal(2, observation.Instances.Count);
        Assert.Null(observation.Instances[0].StartedAtUtc);
        Assert.Equal(1, observation.Instances[0].SessionId);
        Assert.Null(observation.Instances[1].SessionId);
        Assert.Equal(DateTimeOffset.UnixEpoch, observation.Instances[1].StartedAtUtc);
        Assert.Equal(1, exited.Disposed);
    }

    [Fact]
    public void Cancellation_releases_even_unvisited_matches()
    {
        using var cts = new CancellationTokenSource();
        var first = new Handle(1) { ReadPid = () => { cts.Cancel(); return 1; } };
        var second = new Handle(2);
        var collector = new WindowsProcessCollector(Enabled(), new Source(_ => [first, second]));
        Assert.Throws<OperationCanceledException>(() => collector.Collect(cts.Token));
        Assert.Equal(1, first.Disposed);
        Assert.Equal(1, second.Disposed);
    }

    [Fact]
    public async Task Simulation_cycles_through_states_without_windows_queries()
    {
        var collector = new SimulatedTelemetryCollector(Options.Create(Enabled()));
        async Task<ProcessObservation?> Next() =>
            (await collector.CollectAsync(CancellationToken.None)).ProcessMonitoring?.Targets.Single();
        Assert.Equal(2, (await Next())!.InstanceCount);
        Assert.Equal(ProcessObservationStatus.Stopped, (await Next())!.Status);
        Assert.Equal(ProcessObservationStatus.Unknown, (await Next())!.Status);
        Assert.Equal(1, (await Next())!.InstanceCount);
        Assert.Null(await Next());
        Assert.Equal(2, (await Next())!.InstanceCount);
    }

    private sealed class Source(Func<string, IReadOnlyList<IProcessHandle>> find) : IProcessSource
    {
        public IReadOnlyList<IProcessHandle> FindByName(string exactName) => find(exactName);
    }

    private sealed class Handle(int pid) : IProcessHandle
    {
        public Func<int> ReadPid { get; init; } = () => pid;
        public Func<DateTimeOffset> ReadStart { get; init; } = () => DateTimeOffset.UnixEpoch;
        public Func<int> ReadSession { get; init; } = () => 1;
        public int Pid => ReadPid();
        public DateTimeOffset StartedAtUtc => ReadStart();
        public int SessionId => ReadSession();
        public int Disposed { get; private set; }
        public void Dispose() => Disposed++;
    }
}
