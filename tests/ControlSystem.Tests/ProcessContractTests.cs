using System.Net;
using System.Text.Json;
using ControlSystem.Agent.Transport;
using ControlSystem.Contracts;

namespace ControlSystem.Tests;

public sealed class ProcessContractTests(ITestOutputHelper output)
{
    private static readonly ProcessObservation Running = new("player", "Player", ProcessObservationStatus.Running,
        1, [new(10, DateTimeOffset.UnixEpoch, 0)], false);

    private sealed record LegacySnapshot(double? CpuUsagePercent, long MemoryTotalBytes,
        long MemoryAvailableBytes, long UptimeSeconds, IReadOnlyList<DiskTelemetry> Disks);
    private sealed record LegacyHeartbeat(int ProtocolVersion, Guid DeviceId, string Hostname, string OperatingSystem,
        string AgentVersion, DateTimeOffset SampledAtUtc, bool IsSimulated, LegacySnapshot Telemetry);

    [Theory]
    [InlineData("0.2.0")]
    [InlineData("0.3.0")]
    public void V1_round_trips_legacy_and_extended_json(string version)
    {
        var json = MonitoringProtocol.Json;
        var request = TestData.Heartbeat() with { AgentVersion = version };
        var baseline = JsonSerializer.Serialize(request, json);
        Assert.DoesNotContain("processMonitoring", baseline);
        var legacy = JsonSerializer.Deserialize<LegacyHeartbeat>(baseline, json)!;
        var oldBytes = JsonSerializer.SerializeToUtf8Bytes(legacy, json);
        var parsed = JsonSerializer.Deserialize<HeartbeatRequest>(oldBytes, json)!;
        Assert.Null(parsed.Telemetry.ProcessMonitoring);
        Assert.Equal(baseline, JsonSerializer.Serialize(parsed, json));
        Assert.Empty(HeartbeatValidator.Validate(parsed, request.SampledAtUtc));
        var extended = request with { Telemetry = request.Telemetry with
        {
            ProcessMonitoring = new(ProcessCollectionStatus.Collected, [Running])
        }};
        var wire = JsonSerializer.Serialize(extended, json);
        Assert.Equal(baseline, JsonSerializer.Serialize(JsonSerializer.Deserialize<LegacyHeartbeat>(wire, json), json));
        Assert.Equal(wire, JsonSerializer.Serialize(JsonSerializer.Deserialize<HeartbeatRequest>(wire, json), json));
    }

    [Fact]
    public void Invalid_observations_are_rejected()
    {
        var instance = Running.Instances.Single();
        ProcessObservation[] invalid =
        [
            Running with { TargetId = "bad id" }, Running with { DisplayName = new string('a', 65) },
            Running with { Status = (ProcessObservationStatus)99 }, Running with { InstanceCount = null },
            Running with { InstanceCount = -1 }, Running with { InstanceCount = 0 },
            Running with { InstanceCount = 2 }, Running with { Truncated = true },
            Running with { Status = ProcessObservationStatus.Stopped },
            Running with { Status = ProcessObservationStatus.Unknown, Instances = [] },
            Running with { Instances = [instance, instance], InstanceCount = 2 },
            Running with { Instances = [instance with { Pid = 0 }] },
            Running with { Instances = [instance with { SessionId = -1 }] },
            Running with { Instances = [instance with { StartedAtUtc = DateTimeOffset.UnixEpoch.ToOffset(TimeSpan.FromHours(1)) }] },
            Running with { Instances = Enumerable.Range(1,17).Select(i => instance with { Pid = i }).ToArray(), InstanceCount = 17 }
        ];
        foreach (var target in invalid)
            Assert.False(ProcessLimits.Valid(new(ProcessCollectionStatus.Collected, [target])));
        Assert.False(ProcessLimits.Valid(new(ProcessCollectionStatus.Collected, [Running, Running with { TargetId = "PLAYER" }])));
        Assert.False(ProcessLimits.Valid(new(ProcessCollectionStatus.Collected, [])));
        Assert.False(ProcessLimits.Valid(new(ProcessCollectionStatus.Disabled, [Running])));
        Assert.False(ProcessLimits.Valid(new(ProcessCollectionStatus.OmittedDueToSize, [Running])));
        Assert.False(ProcessLimits.Valid(new(ProcessCollectionStatus.Collected,
            Enumerable.Range(1,17).Select(i => Running with { TargetId = $"p{i}" }).ToArray())));
        Assert.True(ProcessLimits.Valid(new(ProcessCollectionStatus.Collected, [Running with { Instances = [], Truncated = true }])));
    }

    [Fact]
    public async Task Transport_measures_utf8_and_preserves_base_telemetry()
    {
        var request = TestData.Heartbeat();
        var targets = Enumerable.Range(1, 16).Select(i => Running with
        {
            TargetId = i.ToString().PadLeft(32, 't'), DisplayName = new string('Я', 64), InstanceCount = 16,
            Instances = Enumerable.Range(1, 16).Select(j => new ProcessInstance(int.MaxValue - j,
                request.SampledAtUtc, int.MaxValue)).ToArray()
        }).ToArray();
        var max = request with { Telemetry = request.Telemetry with
        {
            ProcessMonitoring = new(ProcessCollectionStatus.Collected, targets),
            Disks = Enumerable.Range(1, 32).Select(i => new DiskTelemetry(i.ToString().PadLeft(200, 'Д'), 100, 1)).ToArray()
        }};
        Assert.Empty(HeartbeatValidator.Validate(max, request.SampledAtUtc));
        var handler = new Capture();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var client = new HeartbeatClient(http);
        foreach (var item in new[] { max with { Telemetry = max.Telemetry with { Disks = request.Telemetry.Disks } }, max })
        {
            var size = JsonSerializer.SerializeToUtf8Bytes(item, MonitoringProtocol.Json).Length;
            await client.SendAsync(item, TestContext.Current.CancellationToken);
            output.WriteLine($"Heartbeat {size} bytes, transmitted {handler.Body.Length} bytes");
            Assert.InRange(handler.Body.Length, 1, 65536);
            var sent = JsonSerializer.Deserialize<HeartbeatRequest>(handler.Body, MonitoringProtocol.Json)!;
            Assert.Equal(size > 65536 ? ProcessCollectionStatus.OmittedDueToSize : ProcessCollectionStatus.Collected,
                sent.Telemetry.ProcessMonitoring!.Status);
            Assert.Equal(item.Telemetry.Disks.ToArray(), sent.Telemetry.Disks.ToArray());
            Assert.Empty(HeartbeatValidator.Validate(sent, request.SampledAtUtc));
        }
        Assert.Equal(ProcessCollectionStatus.OmittedDueToSize,
            JsonSerializer.Deserialize<HeartbeatRequest>(handler.Body, MonitoringProtocol.Json)!.Telemetry.ProcessMonitoring!.Status);
    }

    private sealed class Capture : HttpMessageHandler
    {
        public byte[] Body { get; private set; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Body = await request.Content!.ReadAsByteArrayAsync(token);
            return new(HttpStatusCode.OK);
        }
    }
}
