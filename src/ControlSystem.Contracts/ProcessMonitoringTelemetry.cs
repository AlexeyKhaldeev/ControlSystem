using System.Text.Json;
using System.Text.Json.Serialization;

namespace ControlSystem.Contracts;

[JsonConverter(typeof(ProcessStatusConverter<ProcessCollectionStatus>))]
public enum ProcessCollectionStatus { Disabled, Collected, OmittedDueToSize }

[JsonConverter(typeof(ProcessStatusConverter<ProcessObservationStatus>))]
public enum ProcessObservationStatus { Running, Stopped, Unknown }

// Used by both ASP.NET JSON binding and the agent/storage serializer.
internal sealed class ProcessStatusConverter<T> : JsonConverter<T> where T : struct, Enum
{
    public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && reader.GetString() is { } name &&
            Enum.TryParse<T>(name, out var value) && Enum.GetName(value) == name) return value;
        throw new JsonException("Invalid process status.");
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WriteStringValue(Enum.GetName(value) ?? throw new JsonException("Invalid process status."));
}

public sealed record ProcessMonitoringTelemetry(
    [property: JsonRequired] ProcessCollectionStatus Status,
    [property: JsonRequired] IReadOnlyList<ProcessObservation> Targets);

public sealed record ProcessObservation(
    [property: JsonRequired] string TargetId,
    [property: JsonRequired] string DisplayName,
    [property: JsonRequired] ProcessObservationStatus Status,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int? InstanceCount,
    [property: JsonRequired] IReadOnlyList<ProcessInstance> Instances,
    [property: JsonRequired] bool Truncated);

public sealed record ProcessInstance(
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.Strict)] int Pid,
    [property: JsonConverter(typeof(ProcessUtcConverter))] DateTimeOffset? StartedAtUtc,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int? SessionId);

internal sealed class ProcessUtcConverter : JsonConverter<DateTimeOffset?>
{
    public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && reader.GetString() is { } text &&
            (text.EndsWith('Z') || text.EndsWith("+00:00", StringComparison.Ordinal)) &&
            reader.TryGetDateTimeOffset(out var value) && value.Offset == TimeSpan.Zero)
            return value;
        throw new JsonException("Process start requires explicit UTC.");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value!.Value.ToUniversalTime());
}

public static class ProcessLimits
{
    public const int MaxTargets = 16;
    public const int MaxInstances = 16;

    public static bool ValidId(string? id) => id is { Length: > 0 and <= 32 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    public static bool ValidDisplayName(string? name) => !string.IsNullOrWhiteSpace(name) &&
        name.Length <= 64 && name == name.Trim() && !name.Any(char.IsControl);

    public static bool Valid(ProcessMonitoringTelemetry block)
    {
        if (block.Status is ProcessCollectionStatus.Disabled or ProcessCollectionStatus.OmittedDueToSize)
            return block.Targets is { Count: 0 };
        if (block.Status != ProcessCollectionStatus.Collected || block.Targets is not { Count: > 0 and <= MaxTargets })
            return false;

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in block.Targets)
        {
            if (target is null || !ValidId(target.TargetId) || !ids.Add(target.TargetId) ||
                !ValidDisplayName(target.DisplayName) || target.Instances is not { Count: <= MaxInstances } instances)
                return false;
            var consistent = target.Status switch
            {
                ProcessObservationStatus.Running => target.InstanceCount is > 0 &&
                    target.InstanceCount >= instances.Count && target.Truncated == (target.InstanceCount > instances.Count),
                ProcessObservationStatus.Stopped => target.InstanceCount == 0 && instances.Count == 0 && !target.Truncated,
                ProcessObservationStatus.Unknown => target.InstanceCount is null && instances.Count == 0 && !target.Truncated,
                _ => false
            };
            if (!consistent) return false;
            var pids = new HashSet<int>();
            foreach (var instance in instances)
                if (instance is null || instance.Pid <= 0 || !pids.Add(instance.Pid) || instance.SessionId < 0 ||
                    instance.StartedAtUtc is { } started && started.Offset != TimeSpan.Zero) return false;
        }
        return true;
    }
}
