using Ro3Emu.Server.Content;

namespace Ro3Emu.Server.Maps;

public sealed partial class WorldData
{
    private readonly Dictionary<long, CrfPlacement> _crfPlacements = [];

    // Called after validation, before any listener or game-loop work starts.
    internal void RegisterCrfCatalogue(CrfPlacement[] placements)
    {
        lock (_sync)
        {
            if (_crfPlacements.Count != 0) throw new InvalidOperationException("A CRF content catalogue is already registered.");
            foreach (var placement in placements)
            {
                _crfPlacements.Add(placement.Scene, placement);
                if (_maps.TryGetValue(placement.Scene, out var map) && map != null) AddCrfContent(map, placement);
            }
        }
    }

    private static void AddCrfContent(MapWorld map, CrfPlacement content)
    {
        int npcOffset = map.Npcs.Count;
        var npcs = content.Npcs.Select((npc, i) => npc with
        {
            Uid = NpcUidBase | (map.SceneEntry << 16) | (long)(npcOffset + i)
        });

        var occupied = map.SpawnGroups.Select(g => g.Id).ToHashSet();
        var groups = new List<SpawnGroup>(content.Spawns.Count);
        int id = int.MaxValue;
        foreach (var group in content.Spawns)
        {
            // MonsterService uses nonnegative group IDs for its per-line occupancy and respawn schedule.
            while (occupied.Contains(id)) id--;
            groups.Add(group with { Id = id-- });
        }
        map.SetCrfContent([.. map.Npcs, .. npcs], [.. map.SpawnGroups, .. groups]);
    }
}
