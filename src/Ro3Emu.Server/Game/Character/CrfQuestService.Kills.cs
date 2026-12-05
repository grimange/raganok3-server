using System.Text.Json;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

internal sealed partial class CrfQuestService
{
    // A failed lethal commit can be re-admitted with the same reward source. Pin the eligible
    // attempts at first admission. Re-staging may advance those attempts only if still active.
    internal async Task<(byte[]? Credit, Dictionary<CrfContentId, long>? Admitted)> StageKillAsync(
        GameSession recipient, MonsterUnit monster, Dictionary<CrfContentId, long>? admitted)
    {
        if (Definitions.Length == 0 || monster.Group.CrfOwner is not { } spawn || monster.RuntimeMap.Kind != RuntimeMapKind.PublicLine
            || recipient.RuntimeMap != monster.RuntimeMap || recipient.Role is not { } role
            || role.Id != monster.RewardRecipient || recipient.Progress is not { } stats)
            return (null, admitted);

        var book = await ReadAsync(role.Id);
        admitted ??= AdmitKill(spawn, stats.Level, book);
        bool changed = false;
        foreach (var quest in Definitions)
        {
            string key = quest.Id.Qualified;
            if (!admitted.TryGetValue(quest.Id, out long attempt)
                || book.GetValueOrDefault(key) is not { Completed: false } progress
                || progress.Attempt != attempt || !Matches(quest, progress) || !Eligible(quest, stats.Level, book))
                continue;
            if (CreditObjectives(spawn, quest, progress) is not { } credited) continue;
            book[key] = credited;
            changed = true;
        }
        return (changed ? JsonSerializer.SerializeToUtf8Bytes(book) : null, admitted);
    }

    private Dictionary<CrfContentId, long> AdmitKill(CrfContentId spawn, int level, Dictionary<string, CrfQuestProgress> book)
    {
        Dictionary<CrfContentId, long> accepted = [];
        foreach (var quest in Definitions)
            if (quest.Objectives.Any(o => o.Spawn == spawn) && Eligible(quest, level, book)
                && book.GetValueOrDefault(quest.Id.Qualified) is { Completed: false } progress && Matches(quest, progress))
                accepted.Add(quest.Id, progress.Attempt);
        return accepted;
    }

    // One committed death counts once for each matching, unfinished objective, including
    // multiple objectives of one attempt. The existing reward-source claim covers the whole book write.
    private static CrfQuestProgress? CreditObjectives(CrfContentId spawn, CrfQuestDefinition quest, CrfQuestProgress progress)
    {
        var matches = quest.Objectives.Where(o => o.Spawn == spawn && Kills(progress, o) < o.Count).ToArray();
        if (matches.Length == 0) return null;
        if (progress.Objectives is not { } objectives) return progress with { Kills = progress.Kills + 1 };
        foreach (var objective in matches)
        {
            var current = objectives[objective.Id];
            objectives[objective.Id] = current with { Kills = current.Kills + 1 };
        }
        return progress;
    }
}
