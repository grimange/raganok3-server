using System.Text.Json;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Content;

internal sealed record CrfDungeonDefinition(CrfContentId Id, long Scene, int DurationSeconds,
    CrfDialogueCondition[] EntryWhen, CrfDungeonWave[] Waves, CrfQuantity Reward, int PartySize = 1);

internal sealed record CrfDungeonWave(int MonsterTemplateId, MapPoint[] Points);

internal sealed partial class CrfPackLoader
{
    private const int MaxDungeonDurationSeconds = 1800;

    private sealed record VersionEight(int SchemaVersion, string Id, Npc?[] Npcs, Spawn?[] Spawns, Dependency?[] Dependencies,
        AuthoredQuest?[] Quests, AuthoredDialogue?[] Dialogues, AuthoredMerchant?[] Merchants, AuthoredEncounter?[] Encounters,
        AuthoredDungeon?[] Dungeons)
        : VersionSeven(SchemaVersion, Id, Npcs, Spawns, Dependencies, Quests, Dialogues, Merchants, Encounters);

    private sealed record AuthoredDungeon(string Id, long Scene, int DurationSeconds, Condition?[] EntryWhen,
        AuthoredWave?[] Waves, string Completion, string Return, CrfQuantity Reward, int PartySize = 1);
    private sealed record AuthoredWave(int MonsterTemplateId, Position?[] Points);

    private void CheckDungeonIds(VersionEight pack, HashSet<string> ids)
    {
        if (pack.Dungeons.Length > MaxEntries) throw Invalid("dungeons", $"at most {MaxEntries} dungeons are allowed");
        for (int i = 0; i < pack.Dungeons.Length; i++)
        {
            string key = Key("dungeons", i);
            var entry = pack.Dungeons[i] ?? throw Invalid(key, "expected a dungeon definition");
            AddId(pack.Id, entry.Id, key, ids);
        }
    }

    private static Dictionary<CrfContentId, CrfDungeonDefinition> LoadDungeons(List<Pack> ordered,
        Dictionary<CrfContentId, CrfQuestDefinition> quests)
    {
        Dictionary<CrfContentId, CrfDungeonDefinition> dungeons = [];
        foreach (var pack in ordered)
        {
            if (pack.Manifest is not VersionEight manifest) continue;
            for (int i = 0; i < manifest.Dungeons.Length; i++)
            {
                string key = Key("dungeons", i);
                var entry = manifest.Dungeons[i] ?? throw pack.Loader.Invalid(key, "expected a dungeon definition");
                var dungeon = pack.Loader.LoadDungeon(pack, entry, quests, key);
                dungeons.Add(dungeon.Id, dungeon);
            }
        }
        return dungeons;
    }

    private CrfDungeonDefinition LoadDungeon(Pack pack, AuthoredDungeon entry, Dictionary<CrfContentId, CrfQuestDefinition> quests, string key)
    {
        if (entry.DurationSeconds is < 1 or > MaxDungeonDurationSeconds)
            throw Invalid(key + ".durationSeconds", $"expected 1 to {MaxDungeonDurationSeconds} seconds");
        if (entry.PartySize is not (1 or 2)) throw Invalid(key + ".partySize", "expected 1 or 2");
        string completion = entry.PartySize == 2 ? "defeatBoss" : "defeatAllWaves";
        if (entry.Completion != completion) throw Invalid(key + ".completion", $"expected {completion}");
        if (entry.Return != "entryPoint") throw Invalid(key + ".return", "expected entryPoint");
        if (entry.Waves.Length != 2) throw Invalid(key + ".waves", "expected two ordered waves");
        CheckCrfReward(entry.Reward.ItemId, entry.Reward.Count, key);
        var map = ReadMap(entry.Scene, key);
        if (scenes.BornPoint(entry.Scene) is not { } born || map.Nav is not { } nav || !nav.IsWalkable(born.X, born.Y, born.Z))
            throw Invalid(key + ".scene", "the scene needs a walkable born point");
        var waves = entry.Waves.Select((wave, i) => LoadDungeonWave(map, wave, entry.PartySize == 2 && i == 1, Key(key + ".waves", i))).ToArray();
        if (entry.PartySize == 2 && waves[^1].Points.Length != 1)
            throw Invalid(key + ".waves[1].points", "expected one boss spawn point");
        return new(new(pack.Manifest.Id, entry.Id), entry.Scene, entry.DurationSeconds,
            LoadConditions(pack, entry.EntryWhen, quests, key + ".entryWhen"), waves, entry.Reward, entry.PartySize);
    }

    private CrfDungeonWave LoadDungeonWave(MapWorld map, AuthoredWave? input, bool boss, string key)
    {
        var wave = input ?? throw Invalid(key, "expected a wave");
        var template = NPCConfig.Get(data, wave.MonsterTemplateId);
        if (!(boss ? template?.IsBossMonster : template?.IsOrdinaryMonster).GetValueOrDefault())
            throw Invalid(key + ".monsterTemplateId", boss ? "expected a boss NPCConfig template" : "expected an ordinary monster NPCConfig template");
        if (wave.Points.Length is < 1 or > MaxGroupPoints)
            throw Invalid(key + ".points", $"expected 1 to {MaxGroupPoints} spawn points");
        var points = wave.Points.Select((point, i) => ReadPoint(map, point, Key(key + ".points", i))).ToArray();
        if (points.DistinctBy(p => (p.X, p.Y, p.Z)).Count() != points.Length)
            throw Invalid(key + ".points", "duplicate spawn position");
        return new(wave.MonsterTemplateId, points);
    }

    private CrfDungeonDefinition? LoadDungeonEffect(Pack pack, Effect? effect, CrfQuestAction? binding,
        Dictionary<CrfContentId, CrfDungeonDefinition> dungeons, string key)
    {
        if (effect is not { Type: "enterDungeon" })
        {
            if (effect is { DungeonId.ValueKind: not JsonValueKind.Undefined })
                throw Invalid(key + ".dungeonId", "requires enterDungeon");
            return null;
        }
        if (pack.Manifest is not VersionEight || binding != null || effect.DungeonId.ValueKind != JsonValueKind.String
            || effect.QuestId != null || effect.MerchantId != null || effect.Cost != null || effect.Output != null || effect.SkillRowId != null)
            throw Invalid(key, "enterDungeon requires an unbound schema 8 choice and dungeonId");
        var id = Reference(pack, effect.DungeonId.GetString() ?? "", key + ".dungeonId");
        return dungeons.TryGetValue(id, out var dungeon) ? dungeon : throw Invalid(key + ".dungeonId", $"'{id.Qualified}' does not name a dungeon");
    }
}
