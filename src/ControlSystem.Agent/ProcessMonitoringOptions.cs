using ControlSystem.Contracts;

namespace ControlSystem.Agent;

public sealed class ProcessMonitoringOptions
{
    public bool Enabled { get; set; }
    public ProcessTargetOptions[] Targets { get; set; } = [];

    public bool IsValid()
    {
        if (Targets is null || Targets.Length > ProcessLimits.MaxTargets || (Enabled && Targets.Length == 0)) return false;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in Targets)
        {
            if (target is null || !ProcessLimits.ValidId(target.Id) || !ids.Add(target.Id) ||
                !ProcessLimits.ValidDisplayName(target.DisplayName) ||
                target.ProcessNames is not { Length: >= 1 and <= 8 }) return false;

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in target.ProcessNames)
            {
                if (!ValidText(name, 128) || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
                    return false;
                var normalized = Normalize(name);
                if (!ValidText(normalized, 128) || normalized.EndsWith('.') || !names.Add(normalized)) return false;
            }
        }
        return true;
    }

    private static bool ValidText(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && value.Trim() == value && !value.Any(char.IsControl);

    internal static string Normalize(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
}

public sealed class ProcessTargetOptions
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string[] ProcessNames { get; set; } = [];
}
