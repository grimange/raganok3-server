using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Server.Game;

internal readonly record struct ShopPurchaseResult(int Result, int Price = 0, int BuyTimes = 0)
{
    internal CrfActionStatus Status => Result == 0 ? CrfActionStatus.Committed : CrfActionStatus.Refused;
}

public sealed partial class ShopService
{
    private const int MaxCrfBatchItems = 64;

    private async Task<ShopPurchaseResult> BuyAuthoredAsync(GameSession session, CrfActionService actions, long npcUid,
        int commodityId, int count, int quote)
    {
        var original = session.Social.Shop;
        try
        {
            var (error, offer) = await actions.AuthorizePurchaseAsync(session, npcUid, commodityId);
            if (offer == null) return new(error);
            int unit = offer.UnitPrice;
            if (count < 1 || quote != unit) return new(ErrorCodes.Parameter, unit);
            if (_data.Row("ShopCommodityConfig", commodityId) is not { } row || original == null)
                return new(ErrorCodes.ShopNoConfig, unit);
            int bought = Current(session, commodityId, original.Bought.GetValueOrDefault(commodityId));
            var fail = CheckCount(row, bought, count)
                ?? await SettleGoodsAsync(session, row, commodityId, count, unit, offer.CurrencyItemId, bought);
            return fail is { } refused ? new(refused.Code, unit, bought) : new(0, unit, bought + count);
        }
        catch (Exception error) when ((error is SqliteException or DbQueueFullException or IOException)
            && session.Social.Shop == original && session.Owner?.State != RoleOwnerState.RecoveryRequired)
        {
            LogMerchantWriteFailure(_log, commodityId, error);
            return new(ErrorCodes.Unknown);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "CRF merchant could not settle commodity {Commodity}")]
    private static partial void LogMerchantWriteFailure(ILogger logger, int commodity, Exception error);
}
