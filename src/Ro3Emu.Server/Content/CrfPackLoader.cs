using System.Text.Json;
using System.Text.Json.Serialization;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Content;

internal readonly record struct CrfContentId(string Pack, string Id);
internal sealed record CrfNpcAction(CrfContentId Npc, string Action);
internal sealed record CrfNpcInput(CrfNpcAction Action, int InteractionId);
internal sealed record CrfPlacement(long Scene, IReadOnlyList<WorldNpc> Npcs, IReadOnlyList<SpawnGroup> Spawns);
internal sealed record CrfCatalogue(CrfPlacement[] Placements, CrfQuestDefinition? Quest);
internal sealed record CrfQuestDefinition(CrfContentId Id, CrfContentId Npc, string Briefing, CrfContentId Spawn,
    int KillCount, int ItemId, int RewardCount, int BriefInteractionId, int AcceptInteractionId, int TurnInInteractionId);

/// <summary>Validate startup-selected CRF content against the host's read-only catalogue before registration.</summary>
internal sealed partial class CrfPackLoader(string directory, WorldData world, GameData data, SceneService scenes)
{
    private const int LegacySchema = 1, DependencySchema = 2;
    private const int MaxManifestBytes = 1024 * 1024;
    private const int MaxEntries = 64;
    private const int MaxGroupPoints = 32;
    private const int MaxPackPopulation = 128;
    private const int MaxRespawnSeconds = 3600;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };
    private static readonly JsonElement EmptyEditorEntry = JsonElement.Parse("{}");

    private readonly string _file = Path.Combine(directory, "manifest.json");

    private Pack ReadPack()
    {
        var pack = ReadManifest();
        CheckId(pack.Id, "id");
        if (pack.Npcs.Length > MaxEntries || pack.Spawns.Length > MaxEntries)
            throw Invalid("npcs/spawns", $"each list allows at most {MaxEntries} entries");
        if (pack.Npcs.Length + pack.Spawns.Length == 0)
            throw Invalid("npcs/spawns", "define at least one NPC or spawn group");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var npcs = pack.Npcs.Select((entry, i) => LoadNpc(pack.Id, entry, Key("npcs", i), ids)).ToLookup(n => n.SceneEntry);
        var spawns = pack.Spawns.Select((entry, i) => LoadSpawn(pack.Id, entry, Key("spawns", i), ids)).ToLookup(s => s.Scene);
        if (pack.Quest is { } quest) AddId(pack.Id, quest.Id, "quest", ids);
        if (spawns.SelectMany(g => g).Sum(s => s.Group.Total) > MaxPackPopulation)
            throw Invalid("spawns", $"total population exceeds {MaxPackPopulation} per set of public lines");

        CrfPlacement[] placements = [.. npcs.Select(g => g.Key).Union(spawns.Select(g => g.Key)).Select(scene =>
            new CrfPlacement(scene, [.. npcs[scene]], [.. spawns[scene].Select(s => s.Group)]))];
        return new Pack(this, pack, placements);
    }

    private Manifest ReadManifest()
    {
        try
        {
            using var stream = File.OpenRead(_file);
            if (stream.Length > MaxManifestBytes) throw Invalid("$", $"manifest exceeds {MaxManifestBytes} bytes");
            // Keep the read bounded even if the file is edited while the host starts.
            byte[] json = new byte[(int)stream.Length];
            stream.ReadExactly(json);
            if (stream.ReadByte() != -1) throw Invalid("$", "manifest changed during the read");
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Invalid("$", "expected a manifest object");
            if (!root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out int schema) || schema is not (LegacySchema or DependencySchema))
                throw Invalid("schemaVersion", "expected version 1 or 2");
            Manifest? manifest = schema == LegacySchema ? root.Deserialize<Manifest>(JsonOptions) : root.Deserialize<VersionTwo>(JsonOptions);
            return manifest ?? throw Invalid("$", "expected a manifest object");
        }
        catch (JsonException error) { throw Invalid(error.Path ?? "$", error.Message, error); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Invalid("$", error.Message, error);
        }
    }

    private WorldNpc LoadNpc(string packId, Npc? entry, string key, HashSet<string> ids)
    {
        var npc = entry ?? throw Invalid(key, "expected an NPC definition");
        var owner = AddId(packId, npc.Id, key, ids);
        CheckId(npc.Action, key + ".action");
        if (string.IsNullOrWhiteSpace(npc.Name) || npc.Name.Length > 80 || npc.Name.Any(char.IsControl))
            throw Invalid(key + ".name", "expected a display name of 1 to 80 characters");

        var map = ReadMap(npc.Scene, key);
        var point = ReadPoint(map, npc.Position, key + ".position");
        var adapter = npc.Presentation;
        if (adapter.NpcTemplateId <= 0 || NPCConfig.Get(data, adapter.NpcTemplateId) is not { } template || template.NPCType == 1)
            throw Invalid(key + ".presentation.npcTemplateId", "expected a non-monster NPCConfig template");
        if (!ValidInteraction(template, adapter.InteractionId))
            throw Invalid(key + ".presentation.interactionId", "expected a non-travel NPCInteractConfig action listed on the template");

        return new WorldNpc(0, npc.Scene, WorldNpcKind.Npc, adapter.NpcTemplateId, npc.Name, (int)template.Camp,
            point.X, point.Y, point.Z, point.Face, EmptyEditorEntry)
        {
            CrfInput = new CrfNpcInput(new CrfNpcAction(owner, npc.Action), adapter.InteractionId)
        };
    }

    private CrfQuestDefinition LoadQuest(Pack pack, Quest quest, Dictionary<string, Pack> catalogue)
    {
        var id = new CrfContentId(pack.Manifest.Id, quest.Id);
        var npcId = Reference(pack, quest.NpcId, "quest.npcId");
        var npc = catalogue[npcId.Pack].Placements.SelectMany(p => p.Npcs).SingleOrDefault(n => n.CrfInput?.Action.Npc == npcId);
        if (npc?.CrfInput is not { } input || NPCConfig.Get(data, npc.NpcId) is not { } template)
            throw Invalid("quest.npcId", $"'{quest.NpcId}' does not name an NPC in pack '{npcId.Pack}'");
        var spawn = Reference(pack, quest.Objective.SpawnId, "quest.objective.spawnId");
        if (!catalogue[spawn.Pack].Placements.Any(p => p.Scene == npc.SceneEntry && p.Spawns.Any(s => s.CrfOwner == spawn)))
            throw Invalid("quest.objective.spawnId", $"'{quest.Objective.SpawnId}' does not name a spawn in pack '{spawn.Pack}' in the quest NPC's public scene");
        if (quest.Objective.KillCount is < 1 or > 1000)
            throw Invalid("quest.objective.killCount", "expected 1 to 1000 kills");
        if (string.IsNullOrWhiteSpace(quest.Briefing) || quest.Briefing.Length > 1000
            || quest.Briefing.Any(c => char.IsControl(c) && c != '\n'))
            throw Invalid("quest.briefing", "expected 1 to 1000 characters of text");
        if (quest.Reward.ItemId is <= 0 or ItemId.BaseExp or ItemId.JobExp || ItemConfig.Get(data, quest.Reward.ItemId) == null)
            throw Invalid("quest.reward.itemId", "expected a catalogue item or currency");
        if (quest.Reward.Count is < 1 or > 1000)
            throw Invalid("quest.reward.count", "expected a positive reward count of at most 1000");
        var adapter = quest.Presentation;
        if (adapter.AcceptInteractionId == input.InteractionId || adapter.TurnInInteractionId == input.InteractionId
            || adapter.AcceptInteractionId == adapter.TurnInInteractionId || !ValidInteraction(template, adapter.AcceptInteractionId)
            || !ValidInteraction(template, adapter.TurnInInteractionId))
            throw Invalid("quest.presentation", "expected distinct non-travel NPCInteractConfig actions listed on the quest NPC template");
        return new CrfQuestDefinition(id, npcId, quest.Briefing, spawn, quest.Objective.KillCount, quest.Reward.ItemId,
            quest.Reward.Count, input.InteractionId, adapter.AcceptInteractionId, adapter.TurnInInteractionId);
    }

    private bool ValidInteraction(NPCConfig template, int id) => id > 0 && !SceneService.IsTravelInteraction(id)
        && NPCInteractConfig.Get(data, id) != null && template.InteractId.Contains(id);

    private (long Scene, SpawnGroup Group) LoadSpawn(string packId, Spawn? entry, string key, HashSet<string> ids)
    {
        var spawn = entry ?? throw Invalid(key, "expected a spawn group");
        var owner = AddId(packId, spawn.Id, key, ids);
        if (spawn.MonsterTemplateId <= 0 || NPCConfig.Get(data, spawn.MonsterTemplateId) is not { IsOrdinaryMonster: true })
            throw Invalid(key + ".monsterTemplateId", "expected an ordinary monster NPCConfig template");
        if (spawn.Points.Length is < 1 or > MaxGroupPoints)
            throw Invalid(key + ".points", $"expected 1 to {MaxGroupPoints} spawn points");
        if (spawn.Population < 1 || spawn.Population > spawn.Points.Length)
            throw Invalid(key + ".population", "expected a population between 1 and the number of points");
        if (spawn.RespawnSeconds is < 1 or > MaxRespawnSeconds)
            throw Invalid(key + ".respawnSeconds", $"expected 1 to {MaxRespawnSeconds} seconds");

        var map = ReadMap(spawn.Scene, key);
        var positions = new HashSet<(float X, float Y, float Z)>();
        var points = new SpawnPoint[spawn.Points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            string pointKey = Key(key + ".points", i);
            var p = ReadPoint(map, spawn.Points[i], pointKey);
            if (!positions.Add((p.X, p.Y, p.Z))) throw Invalid(pointKey, "duplicate spawn position in this group");
            points[i] = new SpawnPoint(i, p.X, p.Y, p.Z, p.Face, spawn.MonsterTemplateId);
        }
        return (spawn.Scene, new SpawnGroup(0, false, spawn.Population, spawn.RespawnSeconds, [], Array.AsReadOnly(points))
        {
            CrfOwner = owner
        });
    }

    private MapWorld ReadMap(long scene, string key)
    {
        if (scene is <= 0 or >= (1L << 24) || !StoryOptionalSandbox.IsPublicScene(data, scene)
            || scenes.Unplaceable(scene) != null || world.Map(scene) is not { } map)
            throw Invalid(key + ".scene", "expected an enterable public MapConfig scene");
        return map;
    }

    private MapPoint ReadPoint(MapWorld map, Position? entry, string key)
    {
        if (entry is not { } p || !float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z) || !float.IsFinite(p.Face))
            throw Invalid(key, "expected finite x, y, z and face coordinates");
        if (map.Nav is not { } nav || !nav.IsWalkable(p.X, p.Y, p.Z))
            throw Invalid(key, $"expected a walkable position on scene {map.SceneEntry} with nav data");
        return map.Grounded(new MapPoint(p.X, p.Y, p.Z, p.Face));
    }

    private CrfContentId AddId(string packId, string id, string key, HashSet<string> ids)
    {
        CheckId(id, key + ".id");
        if (!ids.Add(id)) throw Invalid(key + ".id", $"duplicate content ID '{id}'");
        return new CrfContentId(packId, id);
    }

    private void CheckId(string id, string key)
    {
        if (id.Length is < 1 or > 64 || id[0] is < 'a' or > 'z'
            || id.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            throw Invalid(key, "expected 1 to 64 lowercase ASCII letters, digits or hyphens, starting with a letter");
    }

    private static string Key(string list, int index) => FormattableString.Invariant($"{list}[{index}]");

    private InvalidOperationException Invalid(string key, string reason, Exception? inner = null) =>
        new($"CRF content pack '{_file}' at {key}: {reason}", inner);

    private record Manifest(int SchemaVersion, string Id, Npc?[] Npcs, Spawn?[] Spawns, Quest? Quest = null);
    private sealed record VersionTwo(int SchemaVersion, string Id, Npc?[] Npcs, Spawn?[] Spawns, Dependency?[] Dependencies,
        Quest? Quest = null) : Manifest(SchemaVersion, Id, Npcs, Spawns, Quest);
    private sealed record Dependency(string Id, int SchemaVersion);
    private sealed record Pack(CrfPackLoader Loader, Manifest Manifest, CrfPlacement[] Placements);
    private sealed record Npc(string Id, string Name, long Scene, Position Position, string Action, NpcPresentation Presentation);
    private sealed record NpcPresentation(int NpcTemplateId, int InteractionId);
    private sealed record Spawn(string Id, long Scene, int MonsterTemplateId, int Population, int RespawnSeconds, Position?[] Points);
    private sealed record Position(float X, float Y, float Z, float Face = 0);
    private sealed record Quest(string Id, string NpcId, string Briefing, QuestObjective Objective, QuestReward Reward, QuestPresentation Presentation);
    private sealed record QuestObjective(string SpawnId, int KillCount);
    private sealed record QuestReward(int ItemId, int Count);
    private sealed record QuestPresentation(int AcceptInteractionId, int TurnInInteractionId);
}
