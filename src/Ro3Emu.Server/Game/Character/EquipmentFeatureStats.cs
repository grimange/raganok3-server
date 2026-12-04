using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;

namespace Ro3Emu.Server.Game;

/// <summary>Stat contributions owned by original equipment features. CRF uses ordinary base stats, affixes and combat buffs.</summary>
public interface IEquipmentFeatureStats
{
    void AddEnchantments(GameSession session, InvItem item, Action<long, double> addStat);
    void AddBuild(GameSession session, Action<long, double> addStat, Action<long, double> addRaw);
    StatSheet Convert(GameSession session, Dictionary<int, double> raw, bool ownBuild);
}

internal sealed class EquipmentFeatureStats(CharacterInventoryService inventory, GameData data) : IEquipmentFeatureStats
{
    public void AddEnchantments(GameSession session, InvItem item, Action<long, double> addStat)
    {
        foreach (var (enchantId, enchant) in item.Enchantments)
        {
            foreach (var (id, value) in enchant.Attr) addStat(id, value);
            foreach (var (id, value) in EnchantService.SkillAttributes(session, enchantId, data)) addStat(id, value);
        }
    }

    public void AddBuild(GameSession session, Action<long, double> addStat, Action<long, double> addRaw)
    {
        foreach (var (id, value) in EquipmentStunts.FlatAttributes(session, data)) addStat(id, value);
        // Strengthen/RefiningTable grid totals and the reached resonance row enter as raw properties.
        foreach (int grid in inventory.WornGrids(CharacterInventoryService.Equipped(session)))
        {
            var rows = new[]
            {
                inventory.StrengthenRow(grid, session.Profile.EquipLevels.Strength.GetValueOrDefault(grid)),
                inventory.RefineRow(grid, session.Profile.EquipLevels.Refine.GetValueOrDefault(grid))
            };
            foreach (var row in rows)
                if (row is { } r)
                    foreach (var (id, value) in GameData.Pairs(r, "_kAttr")) addRaw(id, value);
        }
        foreach (var table in new[] { "StrengthenEffectTable", "RefiningEffectTable" })
            if (inventory.ResonanceRow(session, table) is { } effect)
                foreach (var (id, value) in GameData.Pairs(effect, "_kEffect")) addRaw(id, value);
        foreach (var card in EquipmentStunts.ActiveCards(session, data)) AddCard(card, addStat);
        // (inferred) The active Soul Echo plan feeds the shared final-stat calculation.
        foreach (var emblem in EmblemService.Worn(session))
            foreach (var (id, value) in EmblemService.Attributes(emblem, data)) addStat(id, value);
    }

    private void AddCard(InvItem card, Action<long, double> addStat)
    {
        int tier = (int)(card.Attrs?.GetValueOrDefault(CharacterInventoryService.AttrCardStar) ?? 0);
        int level = (int)(card.Attrs?.GetValueOrDefault(CharacterInventoryService.AttrCardLevel) ?? 0);
        if (inventory.CardRow(card.Entry, tier) is not { } row) return;
        foreach (var (id, value) in GameData.Pairs(row, "_kBasicAttribute")) addStat(id, value);
        if (data.Row("ItemConfig", card.Entry) is not { } item) return;
        if (inventory.CardUpgradeRow(level, GameData.Int(item, "_iCardPart"), GameData.Int(item, "_iQuality")) is { } upgrade)
            foreach (var (id, value) in GameData.Pairs(upgrade, "_iAttr")) addStat(id, value);
    }

    public StatSheet Convert(GameSession session, Dictionary<int, double> raw, bool ownBuild)
    {
        var sheet = EquipmentStunts.ApplyConversions(session, raw, data);
        return ownBuild ? EmblemService.ApplyResonanceConversions(session, raw, sheet, data) : sheet;
    }
}
