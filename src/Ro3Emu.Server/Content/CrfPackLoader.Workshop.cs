using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Content;

internal sealed partial class CrfPackLoader
{
    private CrfWorkshopAction? LoadWorkshop(Pack pack, Effect? effect, CrfQuestAction? binding, string key)
    {
        if (effect == null) return null;
        if (effect.Type is not ("trainSkill" or "craft"))
        {
            if (effect.Cost != null || effect.Output != null || effect.SkillRowId != null)
                throw Invalid(key, "workshop fields require trainSkill or craft");
            return null;
        }
        if (pack.Manifest.SchemaVersion < WorkshopSchema || binding != null || effect.QuestId != null || effect.MerchantId != null)
            throw Invalid(key, "expected an unbound schema 6 workshop interaction");
        if (effect.Cost is not { Length: >= 1 and <= 8 } costs)
            throw Invalid(key + ".cost", "expected 1 to 8 distinct costs");
        List<CrfQuantity> price = [];
        foreach (var cost in costs)
        {
            if (cost is not { Count: >= 1 and <= 1000, ItemId: > 0 and not (ItemId.BaseExp or ItemId.JobExp) }
                || ItemConfig.Get(data, cost.ItemId) == null || price.Any(c => c.ItemId == cost.ItemId))
                throw Invalid(key + ".cost", "expected distinct catalogue bag items or currencies with counts of 1 to 1000");
            price.Add(cost);
        }
        if (effect.Type == "trainSkill")
        {
            if (effect.Output != null || effect.SkillRowId is not > 0
                || SkillConfig.Get(data, effect.SkillRowId.Value) is not { Mode: 0, Level: > 0 and <= int.MaxValue, SkillId: > 0 and <= int.MaxValue } row)
                throw Invalid(key + ".skillRowId", "expected a mode-zero skill rank and no item output");
            return new([.. price], new(effect.SkillRowId.Value, (int)row.SkillId, (int)row.Level), null);
        }
        if (effect.SkillRowId != null || effect.Output is not { } output || price.Any(c => c.ItemId == output.ItemId)
            || price.All(c => ItemConfig.Get(data, c.ItemId)?.Type == CharacterService.ItemTypeCurrency))
            throw Invalid(key, "craft requires a material and a distinct bag output");
        CheckObjectiveItem(output.ItemId, output.Count, key + ".output");
        return new([.. price], null, output);
    }
}
