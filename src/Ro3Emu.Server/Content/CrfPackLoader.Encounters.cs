using System.Globalization;
using System.Text.Json;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Content;

internal sealed record CrfEncounterDefinition(CrfContentId Id, long Scene, int MonsterTemplateId, int Population, MapPoint[] Points,
    TimeOnly OpensAt, int WindowSeconds, int AutoStartAfterSeconds, int DurationSeconds, int MinimumLevel, int KillsPerReward,
    CrfQuantity Reward);

internal sealed partial class CrfPackLoader
{
    private const int MaxEncounterWindowSeconds = 3600;

    private sealed record VersionSeven(int SchemaVersion, string Id, Npc?[] Npcs, Spawn?[] Spawns, Dependency?[] Dependencies,
        AuthoredQuest?[] Quests, AuthoredDialogue?[] Dialogues, AuthoredMerchant?[] Merchants, AuthoredEncounter?[] Encounters)
        : VersionFive(SchemaVersion, Id, Npcs, Spawns, Dependencies, Quests, Dialogues, Merchants);
    private sealed record AuthoredEncounter(string Id, long Scene, int MonsterTemplateId, int Population, Position?[] Points,
        string OpensAt, int WindowSeconds, int AutoStartAfterSeconds, int DurationSeconds, int MinimumLevel, int KillsPerReward,
        CrfQuantity Reward);

    private void CheckEncounterIds(VersionSeven pack, HashSet<string> ids)
    {
        if (pack.Encounters.Length > MaxEntries) throw Invalid("encounters", $"at most {MaxEntries} encounters are allowed");
        for (int i = 0; i < pack.Encounters.Length; i++)
        {
            string key = Key("encounters", i);
            var entry = pack.Encounters[i] ?? throw Invalid(key, "expected an encounter definition");
            AddId(pack.Id, entry.Id, key, ids);
        }
    }

    private static Dictionary<CrfContentId, CrfEncounterDefinition> LoadEncounters(List<Pack> ordered)
    {
        Dictionary<CrfContentId, CrfEncounterDefinition> encounters = [];
        foreach (var pack in ordered)
        {
            if (pack.Manifest is not VersionSeven manifest) continue;
            int population = pack.Placements.Sum(placement => placement.Spawns.Sum(group => group.Total));
            for (int i = 0; i < manifest.Encounters.Length; i++)
            {
                string key = Key("encounters", i);
                var entry = manifest.Encounters[i] ?? throw pack.Loader.Invalid(key, "expected an encounter definition");
                var encounter = pack.Loader.LoadEncounter(manifest.Id, entry, key);
                population += encounter.Population;
                if (population > MaxPackPopulation)
                    throw pack.Loader.Invalid(key + ".population", $"pack population exceeds {MaxPackPopulation} per set of public lines");
                encounters.Add(encounter.Id, encounter);
            }
        }
        return encounters;
    }

    private CrfEncounterDefinition LoadEncounter(string pack, AuthoredEncounter entry, string key)
    {
        if (entry.MonsterTemplateId < 1 || NPCConfig.Get(data, entry.MonsterTemplateId) is not { IsOrdinaryMonster: true })
            throw Invalid(key + ".monsterTemplateId", "expected an ordinary monster NPCConfig template");
        if (entry.Points.Length is < 1 or > MaxGroupPoints || entry.Population < 1 || entry.Population > entry.Points.Length)
            throw Invalid(key + ".population", $"expected 1 to {MaxGroupPoints} points and population within that count");
        if (entry.MinimumLevel is < 1 or > 1000 || entry.KillsPerReward < 1 || entry.KillsPerReward > entry.Population)
            throw Invalid(key, "expected minimumLevel from 1 to 1000 and killsPerReward within the population");
        if (!TimeOnly.TryParseExact(entry.OpensAt, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var opensAt))
            throw Invalid(key + ".opensAt", "expected realm-local HH:mm");
        double offset = (opensAt - new TimeOnly(GameCalendar.ResetHour, 0)).TotalSeconds;
        if (entry.WindowSeconds is < 1 or > MaxEncounterWindowSeconds || offset + entry.WindowSeconds > TimeSpan.FromDays(1).TotalSeconds
            || entry.AutoStartAfterSeconds < 0 || entry.AutoStartAfterSeconds >= entry.WindowSeconds
            || entry.DurationSeconds < 1 || entry.DurationSeconds > entry.WindowSeconds)
            throw Invalid(key, $"expected a window of at most {MaxEncounterWindowSeconds}s within a game day, an auto-start inside it and a bounded duration");
        CheckCrfReward(entry.Reward.ItemId, entry.Reward.Count, key);
        var map = ReadMap(entry.Scene, key);
        var points = entry.Points.Select((p, i) => ReadPoint(map, p, Key(key + ".points", i))).ToArray();
        if (points.DistinctBy(p => (p.X, p.Y, p.Z)).Count() != points.Length)
            throw Invalid(key + ".points", "duplicate spawn position");
        return new(new(pack, entry.Id), entry.Scene, entry.MonsterTemplateId, entry.Population, points, opensAt,
            entry.WindowSeconds, entry.AutoStartAfterSeconds, entry.DurationSeconds, entry.MinimumLevel, entry.KillsPerReward, entry.Reward);
    }

    private CrfEncounterDefinition? LoadEncounterEffect(Pack pack, Effect? effect, CrfQuestAction? binding,
        Dictionary<CrfContentId, CrfEncounterDefinition> encounters, long npcScene, string key)
    {
        if (effect is not { Type: "startEncounter" })
        {
            if (effect is { EncounterId.ValueKind: not JsonValueKind.Undefined })
                throw Invalid(key + ".encounterId", "requires startEncounter");
            return null;
        }
        if (pack.Manifest is not VersionSeven || binding != null || effect.EncounterId.ValueKind != JsonValueKind.String
            || effect.QuestId != null || effect.MerchantId != null)
            throw Invalid(key, "startEncounter requires an unbound schema 7 choice and encounterId");
        var id = Reference(pack, effect.EncounterId.GetString() ?? "", key + ".encounterId");
        if (!encounters.TryGetValue(id, out var encounter) || encounter.Scene != npcScene)
            throw Invalid(key + ".encounterId", $"'{id.Qualified}' must name an encounter in the NPC's public scene");
        return encounter;
    }
}
