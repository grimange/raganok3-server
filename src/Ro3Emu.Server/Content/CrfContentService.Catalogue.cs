using System.Globalization;
using Ro3Emu.Panel;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Content;

internal sealed partial class CrfContentService
{
    private const int CatalogueLimit = 24;

    public PanelCrfCapabilities Capabilities() => new(1, CrfPackLoader.MinSchemaVersion, CrfPackLoader.MaxSchemaVersion,
        CrfPackLoader.MaxManifestBytes, CrfPackLoader.MaxPacks, CatalogueLimit, CrfContentSql.HistoryPageSize,
        ["scene", "npc", "monster", "boss", "interaction", "item", "bag", "currency", "skill", "commodity"]);

    public IReadOnlyList<PanelCrfCatalogueEntry> Catalogue(string kind, string query, int? npcTemplate)
    {
        var candidates = kind switch
        {
            "scene" => MapConfig.All(data).Where(row => row.Id is > 0 and < (1L << 24)
                && StoryOptionalSandbox.IsPublicScene(data, row.Id) && scenes.Unplaceable(row.Id) == null
                && world.Map(row.Id)?.Nav != null).Select(row => new PanelCrfCatalogueEntry(row.Id, Label(row.Name, row.ResSceneEditorName))),
            "npc" => Npcs(row => row.NPCType != 1),
            "monster" => Npcs(row => row.IsOrdinaryMonster),
            "boss" => Npcs(row => row.IsBossMonster),
            "interaction" => Interactions(npcTemplate),
            "item" => Items(_ => true),
            "bag" => Items(row => row.Type != CharacterService.ItemTypeCurrency),
            "currency" => Items(row => row.Type == CharacterService.ItemTypeCurrency),
            "skill" => SkillConfig.All(data).Where(row => row is { Mode: 0, Level: > 0, SkillId: > 0 })
                .Select(row => new PanelCrfCatalogueEntry(row.Id, $"{Label(row.Name, "Skill")} · rank {row.Level}")),
            "commodity" => Commodities(),
            _ => throw new PanelRefusalException("Choose a supported content catalogue."),
        };

        if (long.TryParse(query, NumberStyles.None, CultureInfo.InvariantCulture, out long id))
            return [.. candidates.Where(entry => entry.Id == id).Take(1)];
        return [.. candidates.Where(entry => entry.Id > 0 && entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(CatalogueLimit)];
    }

    private IEnumerable<PanelCrfCatalogueEntry> Npcs(Func<NPCConfig, bool> match) =>
        NPCConfig.All(data).Where(match).Select(row => new PanelCrfCatalogueEntry(row.Id, row.DisplayName(data)));

    private IEnumerable<PanelCrfCatalogueEntry> Items(Func<ItemConfig, bool> match) =>
        ItemConfig.All(data).Where(match).Select(row => new PanelCrfCatalogueEntry(row.Id, Label(row.Name, "Item")));

    private IEnumerable<PanelCrfCatalogueEntry> Interactions(int? npcTemplate)
    {
        var ids = npcTemplate is { } template
            ? NPCConfig.Get(data, template)?.InteractId ?? []
            : NPCConfig.All(data).Where(row => row.NPCType != 1).SelectMany(row => row.InteractId).Distinct();
        return ids.Where(id => id is > 0 and <= int.MaxValue && !SceneService.IsTravelInteraction((int)id)
                && NPCInteractConfig.Get(data, id) != null)
            .Select(id => new PanelCrfCatalogueEntry(id, "NPC interaction"));
    }

    private IEnumerable<PanelCrfCatalogueEntry> Commodities()
    {
        var npcClasses = ShopConfig.All(data).GroupBy(row => row.ClassId)
            .Where(group => group.First().ShopType == ShopService.NpcShopType).Select(group => group.Key).ToHashSet();
        foreach (var row in ShopCommodityConfig.All(data))
            if (row is { AppearanceId: 0, ItemId: > 0 and <= int.MaxValue } && npcClasses.Contains(row.ClassId)
                && ItemConfig.Get(data, row.ItemId) is { Type: not CharacterService.ItemTypeCurrency } item)
                yield return new(row.Id, $"{Label(item.Name, "Item")} · item {row.ItemId}");
    }

    private string Label(long[] textIds, string fallback) =>
        data.Text(textIds.FirstOrDefault()) is { Length: > 0 } name ? name : fallback;
}
