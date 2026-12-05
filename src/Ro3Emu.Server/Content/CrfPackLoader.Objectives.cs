using System.Text.Json;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Content;

internal sealed partial class CrfPackLoader
{
    private sealed record KillInput(string Id, string Type, string SpawnId, int KillCount);
    private sealed record CollectInput(string Id, string Type, int ItemId, int Count);
    private sealed record DeliverInput(string Id, string Type, string NpcId, string Action, int ItemId, int Count);
    private sealed record InteractInput(string Id, string Type, string NpcId, string Action);
    private sealed record ExploreInput(string Id, string Type, long Scene, Position Position, float Radius);

    private CrfQuestObjective LoadObjective(Pack pack, JsonElement entry, Dictionary<string, Pack> catalogue, long scene, string key)
    {
        if (entry.ValueKind != JsonValueKind.Object) throw Invalid(key, "expected an objective definition");
        if (!entry.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
            throw Invalid(key + ".type", "expected an objective type");
        try
        {
            return type.GetString() switch
            {
                "kill" => LoadKill(pack, ReadObjective<KillInput>(entry), catalogue, scene, key),
                "collect" => LoadCollect(ReadObjective<CollectInput>(entry), key),
                "deliver" => LoadDelivery(pack, ReadObjective<DeliverInput>(entry), catalogue, key),
                "interact" => LoadInteraction(pack, ReadObjective<InteractInput>(entry), catalogue, key),
                "explore" => LoadExplore(ReadObjective<ExploreInput>(entry), key),
                _ => throw Invalid(key + ".type", "expected kill, collect, deliver, interact or explore")
            };
        }
        catch (JsonException error) { throw Invalid(key, error.Message, error); }
    }

    private static T ReadObjective<T>(JsonElement entry) where T : class =>
        entry.Deserialize<T>(JsonOptions) ?? throw new JsonException("Expected an objective definition.");

    private CrfKillObjective LoadKill(Pack pack, KillInput objective, Dictionary<string, Pack> catalogue, long scene, string key)
    {
        var spawn = QuestSpawn(pack, objective.SpawnId, catalogue, scene, key + ".spawnId");
        CheckKillCount(objective.KillCount, key + ".killCount");
        return new(objective.Id, spawn, objective.KillCount);
    }

    private CrfCollectObjective LoadCollect(CollectInput objective, string key)
    {
        CheckObjectiveItem(objective.ItemId, objective.Count, key);
        return new(objective.Id, objective.ItemId, objective.Count);
    }

    private CrfDeliverObjective LoadDelivery(Pack pack, DeliverInput objective, Dictionary<string, Pack> catalogue, string key)
    {
        var (input, scene) = LoadObjectiveAction(pack, objective.NpcId, objective.Action, catalogue, key);
        CheckObjectiveItem(objective.ItemId, objective.Count, key);
        return new(objective.Id, input, scene, objective.ItemId, objective.Count);
    }

    private CrfInteractObjective LoadInteraction(Pack pack, InteractInput objective, Dictionary<string, Pack> catalogue, string key)
    {
        var (input, scene) = LoadObjectiveAction(pack, objective.NpcId, objective.Action, catalogue, key);
        return new(objective.Id, input, scene);
    }

    private (CrfNpcInput Input, long Scene) LoadObjectiveAction(Pack pack, string reference, string action,
        Dictionary<string, Pack> catalogue, string key)
    {
        var id = Reference(pack, reference, key + ".npcId");
        var (npc, _, input) = QuestNpc(id, catalogue, key + ".npcId");
        if (action != input.Action.Action) throw Invalid(key + ".action", $"expected authored NPC action '{input.Action.Action}'");
        return (input, npc.SceneEntry);
    }

    private CrfExploreObjective LoadExplore(ExploreInput objective, string key)
    {
        var map = ReadMap(objective.Scene, key);
        var point = ReadPoint(map, objective.Position, key + ".position");
        if (!float.IsFinite(objective.Radius) || objective.Radius is <= 0 or > 100)
            throw Invalid(key + ".radius", "expected a positive radius of at most 100 metres");
        static float Zero(float value) => value == 0 ? 0 : value;
        return new(objective.Id, objective.Scene, new(Zero(point.X), Zero(point.Y), Zero(point.Z), 0), objective.Radius);
    }

    private void CheckObjectiveItem(int item, int count, string key)
    {
        if (item is <= 0 or ItemId.BaseExp or ItemId.JobExp || ItemConfig.Get(data, item) is not { } config
            || config.Type == CharacterService.ItemTypeCurrency)
            throw Invalid(key + ".itemId", "expected a catalogue bag item");
        if (count is < 1 or > 1000) throw Invalid(key + ".count", "expected 1 to 1000 items");
    }
}
