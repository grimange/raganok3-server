namespace Ro3Emu.Server.Content;

internal sealed record CrfMerchantOffer(int CommodityId, int CurrencyItemId, int UnitPrice);

internal sealed record CrfMerchant(CrfContentId Id, CrfContentId Npc, CrfDialogueCondition[] When,
    Dictionary<int, CrfMerchantOffer> Offers);
