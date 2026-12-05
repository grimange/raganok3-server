using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Content;

internal sealed partial class CrfPackLoader
{
    private sealed record AuthoredMerchant(string Id, string NpcId, Condition?[] When, CrfMerchantOffer?[] Offers);

    private void CheckMerchantIds(VersionFive pack, HashSet<string> ids)
    {
        if (pack.Merchants.Length > MaxEntries) throw Invalid("merchants", $"at most {MaxEntries} merchants are allowed");
        for (int i = 0; i < pack.Merchants.Length; i++)
        {
            string key = Key("merchants", i);
            var merchant = pack.Merchants[i] ?? throw Invalid(key, "expected a merchant definition");
            AddId(pack.Id, merchant.Id, key, ids);
        }
    }

    private static Dictionary<CrfContentId, CrfMerchant> LoadMerchants(List<Pack> ordered, Dictionary<string, Pack> packs,
        Dictionary<CrfContentId, CrfQuestDefinition> quests)
    {
        Dictionary<CrfContentId, CrfMerchant> result = [];
        HashSet<CrfContentId> npcs = [];
        HashSet<int> commodities = [];
        foreach (var pack in ordered)
        {
            if (pack.Manifest is not VersionFive manifest) continue;
            for (int i = 0; i < manifest.Merchants.Length; i++)
            {
                string key = Key("merchants", i);
                var definition = manifest.Merchants[i] ?? throw pack.Loader.Invalid(key, "expected a merchant definition");
                var merchant = pack.Loader.LoadMerchant(pack, definition, key, packs, quests, commodities);
                if (!npcs.Add(merchant.Npc))
                    throw pack.Loader.Invalid(key + ".npcId", $"'{merchant.Npc.Qualified}' already has a merchant");
                result.Add(merchant.Id, merchant);
            }
        }
        return result;
    }

    private CrfMerchant LoadMerchant(Pack pack, AuthoredMerchant merchant, string key, Dictionary<string, Pack> packs,
        Dictionary<CrfContentId, CrfQuestDefinition> quests, HashSet<int> commodities)
    {
        var npc = Reference(pack, merchant.NpcId, key + ".npcId");
        QuestNpc(npc, packs, key + ".npcId");
        var when = LoadConditions(pack, merchant.When, quests, key + ".when");
        if (merchant.Offers.Length is < 1 or > MaxEntries)
            throw Invalid(key + ".offers", $"expected 1 to {MaxEntries} offers");
        Dictionary<int, CrfMerchantOffer> offers = [];
        for (int i = 0; i < merchant.Offers.Length; i++)
        {
            string path = Key(key + ".offers", i);
            var offer = merchant.Offers[i] ?? throw Invalid(path, "expected a merchant offer");
            CheckMerchantOffer(offer, path);
            if (!commodities.Add(offer.CommodityId))
                throw Invalid(path + ".commodityId", $"commodity {offer.CommodityId} is already offered in the selected catalogue");
            offers.Add(offer.CommodityId, offer);
        }
        return new(new(pack.Manifest.Id, merchant.Id), npc, when, offers);
    }

    private void CheckMerchantOffer(CrfMerchantOffer offer, string key)
    {
        if (ShopCommodityConfig.Get(data, offer.CommodityId) is not { AppearanceId: 0, ItemId: > 0 and <= int.MaxValue } commodity
            || ItemConfig.Get(data, commodity.ItemId) is not { Type: not CharacterService.ItemTypeCurrency }
            || ShopConfig.All(data).Where(shop => shop.ClassId == commodity.ClassId).Select(shop => (long?)shop.ShopType).FirstOrDefault()
                != ShopService.NpcShopType)
            throw Invalid(key + ".commodityId", "expected a stock NPC commodity for a known inventory item");
        if (ItemConfig.Get(data, offer.CurrencyItemId) is not { Type: CharacterService.ItemTypeCurrency })
            throw Invalid(key + ".currencyItemId", "expected a known ItemConfig currency");
        if (offer.UnitPrice <= 0) throw Invalid(key + ".unitPrice", "expected a positive unit price");
    }

    private static void CheckMerchantBindings(Dictionary<CrfContentId, CrfMerchant> merchants, CrfDialogue[] dialogues,
        Dictionary<string, Pack> packs)
    {
        var bound = dialogues.SelectMany(dialogue => dialogue.Nodes.Values).SelectMany(node => node.Choices)
            .Select(choice => choice.Merchant?.Id).ToHashSet();
        foreach (var id in merchants.Keys)
            if (!bound.Contains(id))
                throw packs[id.Pack].Loader.Invalid("merchants", $"'{id.Qualified}' needs an openMerchant choice on its NPC");
    }
}
