using System.Text.Json;
using ControlSystem.Contracts;

namespace ControlSystem.Agent.Transport;

public interface IHeartbeatClient
{
    Task SendAsync(HeartbeatRequest heartbeat, CancellationToken cancellationToken);
}

public sealed class HeartbeatClient(HttpClient client, ILogger<HeartbeatClient>? logger = null) : IHeartbeatClient
{
    public async Task SendAsync(HeartbeatRequest heartbeat, CancellationToken cancellationToken)
    {
        const int maximumBytes = 65_536;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(heartbeat, MonitoringProtocol.Json);
        if (bytes.Length > maximumBytes && heartbeat.Telemetry.ProcessMonitoring is not null)
        {
            logger?.LogWarning("Process telemetry omitted because heartbeat exceeded the body limit.");
            var reduced = heartbeat.Telemetry with
            {
                ProcessMonitoring = new(ProcessCollectionStatus.OmittedDueToSize, [])
            };
            bytes = JsonSerializer.SerializeToUtf8Bytes(heartbeat with { Telemetry = reduced }, MonitoringProtocol.Json);
            if (bytes.Length > maximumBytes)
                bytes = JsonSerializer.SerializeToUtf8Bytes(heartbeat with
                {
                    Telemetry = reduced with { ProcessMonitoring = null }
                }, MonitoringProtocol.Json);
        }
        if (bytes.Length > maximumBytes) throw new IOException("Base telemetry exceeds the heartbeat body limit.");
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/heartbeats")
        {
            Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("application/json") } }
        };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
