using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Content;

/// <summary>The authored identity of the state that a quest ID can carry across activations.</summary>
internal sealed record CrfQuestStateShape(bool Legacy, bool Repeatable, Dictionary<string, string> Targets)
{
    internal string? Incompatibility(CrfQuestStateShape previous)
    {
        if (Legacy != previous.Legacy) return "quest state format changed between schema v1/v2 and v3";
        if (Repeatable != previous.Repeatable) return "repeatability changed";
        return CompareTargets(previous.Targets, static target => target);
    }

    internal string? Incompatibility(CrfQuestProgress progress)
    {
        bool legacyProgress = progress is { Attempt: 0, Objectives: null };
        if (Legacy != legacyProgress) return "quest state format changed between schema v1/v2 and v3";
        if (Repeatable != progress.Repeatable) return "repeatability changed";
        // MVP and v2 stored a single count without its target. The activation record pins that target going forward.
        if (Legacy) return null;
        if (progress.Attempt < 1 || !Repeatable && progress.Attempt != 1 || progress.Objectives is not { } objectives)
            return "invalid stored attempt";
        return CompareTargets(objectives, static objective => objective?.Target);
    }

    private string? CompareTargets<T>(Dictionary<string, T> previous, Func<T, string?> targetOf)
    {
        if (Targets.Count != previous.Count) return "objective IDs changed";
        foreach (var (id, target) in Targets)
        {
            if (!previous.TryGetValue(id, out var value)) return $"objective IDs changed (new ID '{id}')";
            string? oldTarget = targetOf(value);
            if (target != oldTarget)
            {
                string change = !target.Contains(':') && oldTarget?.Contains(':') == false ? "spawn ownership" : "state meaning";
                return $"objective '{id}' changed {change} from '{oldTarget}' to '{target}'";
            }
        }
        return null;
    }
}
