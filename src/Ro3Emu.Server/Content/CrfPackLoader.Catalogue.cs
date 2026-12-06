using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Content;

internal sealed record CrfManifestSource(string Name, byte[]? Body = null);

internal sealed partial class CrfPackLoader
{
    internal const int MaxPacks = 16;
    private const int MaxCatalogueEntries = 512, MaxCataloguePopulation = 512;

    internal static CrfCatalogue Load(string[] directories, WorldData world, GameData data, SceneService scenes) =>
        Load(directories.Select(path => new CrfManifestSource(Path.Combine(path, "manifest.json"))).ToArray(), world, data, scenes);

    internal static CrfCatalogue Load(CrfManifestSource[] sources, WorldData world, GameData data, SceneService scenes)
    {
        if (sources.Length > MaxPacks)
            throw new InvalidOperationException($"CrfContentPackDirs allows at most {MaxPacks} pack directories.");
        Dictionary<string, Pack> packs = new(StringComparer.Ordinal);
        foreach (var source in sources.OrderBy(source => source.Name, StringComparer.Ordinal))
        {
            var pack = new CrfPackLoader(source, world, data, scenes).ReadPack();
            if (!packs.TryAdd(pack.Manifest.Id, pack))
                throw pack.Loader.Invalid("id", $"duplicate pack ID '{pack.Manifest.Id}' also defined in {packs[pack.Manifest.Id].Loader.QuestSource("id")}");
        }

        var ordered = OrderPacks(packs);
        var (quests, questInputs) = LoadQuests(ordered, packs);
        var questIds = quests.ToDictionary(q => q.Id);
        var merchants = LoadMerchants(ordered, packs, questIds);
        var encounters = LoadEncounters(ordered);
        var dungeons = LoadDungeons(ordered, questIds);
        var dialogues = LoadDialogues(ordered, new DialogueReferences(packs, questIds, questInputs, merchants, encounters, dungeons));
        CheckMerchantBindings(merchants, dialogues, packs);
        ValidateCatalogueLimits(ordered, world, dialogues, merchants.Values, encounters.Values, dungeons.Values);
        CrfPlacement[] placements = [.. ordered.SelectMany(p => p.Placements).GroupBy(p => p.Scene).OrderBy(g => g.Key)
            .Select(g => new CrfPlacement(g.Key, [.. g.SelectMany(p => p.Npcs)], [.. g.SelectMany(p => p.Spawns)]))];
        return new CrfCatalogue(placements, quests, dialogues, [.. encounters.Values]);
    }

    private static List<Pack> OrderPacks(Dictionary<string, Pack> packs)
    {
        List<Pack> ordered = [];
        HashSet<string> visiting = new(StringComparer.Ordinal);
        HashSet<string> visited = new(StringComparer.Ordinal);
        foreach (string id in packs.Keys.Order(StringComparer.Ordinal)) Visit(packs[id]);
        return ordered;

        void Visit(Pack pack)
        {
            string id = pack.Manifest.Id;
            if (visited.Contains(id)) return;
            visiting.Add(id);
            if (pack.Manifest is VersionTwo manifest)
            {
                if (manifest.Dependencies.Length >= MaxPacks)
                    throw pack.Loader.Invalid("dependencies", $"at most {MaxPacks - 1} dependencies are allowed");
                HashSet<string> declared = new(StringComparer.Ordinal);
                for (int i = 0; i < manifest.Dependencies.Length; i++)
                {
                    string key = Key("dependencies", i);
                    var dependency = manifest.Dependencies[i] ?? throw pack.Loader.Invalid(key, "expected a dependency object");
                    pack.Loader.CheckId(dependency.Id, key + ".id");
                    if (!declared.Add(dependency.Id)) throw pack.Loader.Invalid(key, $"duplicate dependency '{dependency.Id}'");
                    if (!packs.TryGetValue(dependency.Id, out var target))
                        throw pack.Loader.Invalid(key, $"required pack '{dependency.Id}' is missing from the selected set");
                    if (target.Manifest.SchemaVersion != dependency.SchemaVersion)
                        throw pack.Loader.Invalid(key, $"pack '{dependency.Id}' has schema version {target.Manifest.SchemaVersion}, expected {dependency.SchemaVersion}");
                    if (visiting.Contains(dependency.Id))
                        throw pack.Loader.Invalid(key, $"cyclic dependency from '{id}' to '{dependency.Id}'");
                    Visit(target);
                }
            }
            visiting.Remove(id);
            visited.Add(id);
            ordered.Add(pack);
        }
    }

    private CrfContentId Reference(Pack owner, string reference, string key)
    {
        int slash = reference.IndexOf('/');
        string pack = owner.Manifest.Id, id = reference;
        if (slash >= 0 && owner.Manifest is VersionTwo manifest)
        {
            pack = reference[..slash];
            id = reference[(slash + 1)..];
            CheckId(pack, key);
            if (pack != manifest.Id && !manifest.Dependencies.Any(dependency => dependency?.Id == pack))
                throw Invalid(key, $"'{reference}' refers to undeclared dependency '{pack}'");
        }
        CheckId(id, key);
        return new CrfContentId(pack, id);
    }

    private static void ValidateCatalogueLimits(List<Pack> ordered, WorldData world, CrfDialogue[] dialogues,
        IEnumerable<CrfMerchant> merchants, IEnumerable<CrfEncounterDefinition> encounters,
        IEnumerable<CrfDungeonDefinition> dungeons)
    {
        int population = encounters.Sum(encounter => encounter.Population) + dungeons.Sum(d => d.Waves.Sum(w => w.Points.Length));
        int entries = encounters.Count() + dungeons.Count() + dialogues.Sum(dialogue => 1 + dialogue.Entries.Length
            + dialogue.Nodes.Values.Sum(node => 1 + node.Choices.Length)) + merchants.Sum(merchant => 1 + merchant.Offers.Count);
        Dictionary<long, int> actorsPerScene = [];
        foreach (var pack in ordered)
        {
            entries += pack.Manifest.Quest == null ? 0 : 1;
            if (pack.Manifest is VersionThree advanced) entries += advanced.Quests.Sum(q => 1 + (q?.Objectives.Length ?? 0));
            foreach (var placement in pack.Placements)
            {
                int count = actorsPerScene.TryGetValue(placement.Scene, out int previous)
                    ? previous : world.Map(placement.Scene)?.Npcs.Count(npc => npc.CrfInput == null) ?? 0;
                count += placement.Npcs.Count;
                if (count > ushort.MaxValue + 1)
                    throw pack.Loader.Invalid("npcs", $"scene {placement.Scene} has no room for all selected NPC UIDs");
                actorsPerScene[placement.Scene] = count;

                entries += placement.Npcs.Count + placement.Spawns.Count;
                population += placement.Spawns.Sum(g => g.Total);
            }
            if (entries > MaxCatalogueEntries)
                throw pack.Loader.Invalid("npcs/spawns/quest/dialogues/merchants/encounters/dungeons", $"selected catalogue exceeds {MaxCatalogueEntries} entries");
            if (population > MaxCataloguePopulation)
                throw pack.Loader.Invalid("spawns/encounters/dungeons", $"selected catalogue population exceeds {MaxCataloguePopulation} before runtime replication");
        }
    }
}
