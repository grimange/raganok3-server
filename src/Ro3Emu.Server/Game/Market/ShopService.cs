using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The common shop engine: NPC, point, card (class 220) and tower (240) shops
/// all buy through 82332 / 82340 against the client's ShopConfig + ShopCommodityConfig catalogue. The server resolves
/// payment and goods from the commodity (the request's price is only a quote), pays and grants in one bag transaction,
/// and keeps the personal purchase counters and favourites in 5024 DBShopInfo. Fashion-tab commodities (shop type 7)
/// carry _iAppearanceId instead of _iItemId: WardrobeService.BuyFromShopLockedAsync unlocks the look in the same commit.
/// </summary>
public sealed partial class ShopService(GameData data, CharacterService character, FunctionService functions, RoleStore roles, SeasonService seasons,
    TimeProvider clock, SessionRegistry sessions, GameLoop loop, FriendStore friends, MailService mail, ILogger<ShopService> log,
    WardrobeService? wardrobe = null, AwardService? awards = null) : IGameTicker
{
    public const uint ShopSync = 5024;
    public const uint BuyCommodity = 82332, CommodityCollect = 82333, CommodityPresent = 82335, CommodityGetInfo = 82338,
        BatchBuyCommodity = 82340;
    internal const int NpcShopType = 3; // ShopConfig._iShopType for stock NPC commodities.
    internal CrfActionService? CrfActions { get; set; }

    private readonly GameData _data = data;
    private readonly CharacterService _character = character;
    private readonly FunctionService _functions = functions;
    private readonly RoleStore _roles = roles;
    private readonly SeasonService _seasons = seasons;
    private WardrobeService Wardrobe => wardrobe ?? throw new InvalidOperationException("Appearance shops require the standard profile.");
    private AwardService Awards => awards ?? throw new InvalidOperationException("Appearance shops require the standard profile.");
    private readonly TimeProvider _clock = clock;
    private readonly SessionRegistry _sessions = sessions;
    private readonly GameLoop _loop = loop;
    private readonly FriendStore _friends = friends;
    private readonly MailService _mail = mail;
    private readonly ILogger<ShopService> _log = log;
    private const int SeasonalLimitFamily = 5;
    private const string FirstSeasonPeriod = "S1";
    private TimeSpan _lastTick;
    /// <summary>The game day the online roles were last synced for. Taken when the server starts: taken by the first
    /// throttled tick instead (a second into the loop), it missed a rollover that came before it.</summary>
    private DateTime _gameDay = DailyActivityService.GameDay(clock.GetLocalNow().DateTime);
    private long Now => _clock.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>
    /// At the 05:00 game-day rollover the online roles get 5024 again: their daily (and on Monday weekly, on the 1st
    /// monthly) counters now count as zero, and the client only learns that from the sync (LC_DAL_Shop keeps the map).
    /// </summary>
    public void Tick(GameTime time)
    {
        if (!BeginTick(time)) return;
        SweepGifts();
        SyncRollover();
    }

    private bool BeginTick(GameTime time)
    {
        if (time.Now - _lastTick < TimeSpan.FromSeconds(1)) return false;
        _lastTick = time.Now;
        return true;
    }

    private void SyncRollover()
    {
        var day = DailyActivityService.GameDay(_clock.GetLocalNow().DateTime);
        if (day == _gameDay) return;
        _gameDay = day;
        foreach (var session in _sessions.All())
            if (session.Role != null && session.Social.Shop is { Bought.Count: > 0 })
                _loop.PostOwned(session, () => session.Social.Shop != null && session.Role != null ? SyncAsync(session) : Task.CompletedTask);
    }

    /// <summary>Saved per role: purchase counters with the period they were counted in, and favourites.</summary>
    public sealed class ShopState
    {
        public Dictionary<int, Counter> Bought { get; set; } = [];
        public HashSet<int> Favorites { get; set; } = [];
    }

    public sealed class Counter
    {
        public int Count { get; set; }
        public string Period { get; set; } = "";
    }

    // ---- login / sync ----

    public async Task LoginAsync(GameSession session)
    {
        long roleId = session.Role!.Id;
        var shop = ReadState(_roles.LoadShop(roleId));
        session.Social.Shop = shop;
        bool migrated = false;
        foreach (var (id, counter) in shop.Bought)
        {
            if (_data.Row("ShopCommodityConfig", id) is not { } row || !IsLegacySeason(Family(row), counter)) continue;
            counter.Period = FirstSeasonPeriod;
            migrated = true;
        }
        if (migrated) _roles.SaveShop(roleId, JsonSerializer.SerializeToUtf8Bytes(shop));
        await SyncAsync(session);
        await LoginGiftsAsync(session);
    }

    private static ShopState ReadState(byte[]? saved) =>
        saved != null ? JsonSerializer.Deserialize<ShopState>(saved) ?? new ShopState() : new ShopState();

    private Task SyncAsync(GameSession session)
    {
        var info = new DBShopInfo { ShoppingCartProtocolVersion = 0 }; // 0: the client keeps its own appearance cart
        foreach (var (id, counter) in session.Social.Shop!.Bought)
            if (Current(session, id, counter) is var n and > 0) info.CommodityBuyTimes[id] = n;
        foreach (var id in session.Social.Shop.Favorites) info.CollectCommodities[id] = true; // removed favourites are deleted keys
        return CharacterService.SyncAsync(session, ShopSync, info);
    }

    // ---- buying ----

    /// <summary>82332: one commodity, count units.</summary>
    public async Task BuyAsync(GameSession session, BuyCommodityReq req)
    {
        var (result, price, buyTimes) = await BuyOneAsync(session, req.NpcId, req.CommodityId, req.Count, req.Price);
        if (result == 0) await SyncAsync(session);
        await session.SendGameAsync(BuyCommodity, new BuyCommodityResp
        {
            Result = result, CommodityId = req.CommodityId, Count = req.Count, Price = price, BuyTimes = buyTimes,
        });
    }

    /// <summary>82340: several commodities, each with its own outcome.</summary>
    public async Task BatchBuyAsync(GameSession session, BatchBuyCommodityReq req)
    {
        var resp = new BatchBuyCommodityResp();
        if (CrfActions == null || req.Items.Count <= MaxCrfBatchItems)
        {
            foreach (var item in req.Items)
            {
                var (result, price, buyTimes) = await BuyOneAsync(session, req.NpcId, item.CommodityId, item.Count, item.Price);
                resp.Results.Add(new BatchBuyCommodityItemResult
                { CommodityId = item.CommodityId, Result = result, Count = item.Count, Price = price, BuyTimes = buyTimes });
            }
        }
        // The aggregate code of a batch with failed items is not recovered: the first item's own code (inferred).
        resp.Result = resp.Results.Count == 0 ? ErrorCodes.Parameter : resp.Results.FirstOrDefault(r => r.Result != 0)?.Result ?? 0;
        if (resp.Results.Any(r => r.Result == 0)) await SyncAsync(session);
        await session.SendGameAsync(BatchBuyCommodity, resp);
    }

    internal async Task<ShopPurchaseResult> BuyOneAsync(GameSession session, long npcUid, int commodityId, int count, int quote)
    {
        using var guard = await CharacterService.Lock(session);
        return CrfActions is { } actions
            ? await BuyAuthoredAsync(session, actions, npcUid, commodityId, count, quote)
            : await BuyStockAsync(session, commodityId, count, quote);
    }

    private async Task<ShopPurchaseResult> BuyStockAsync(GameSession session, int commodityId, int count, int quote)
    {
        var row = _data.Row("ShopCommodityConfig", commodityId);
        Fail? error = row is not { } c ? new(ErrorCodes.ShopNoConfig, "unknown commodity")
            : count < 1 ? new(ErrorCodes.Parameter, "bad count")
            : Unavailable(session, c);
        int unit = row is { } r ? UnitPrice(session, r) : 0;
        int bought = row is { } r2 ? Current(session, commodityId, session.Social.Shop!.Bought.GetValueOrDefault(commodityId)) : 0;
        if (error == null) error = CheckCount(row!.Value, bought, count);
        int appearance = row is { } r3 ? (int)GameData.Int(r3, "_iAppearanceId") : 0;
        if (error == null) error = Malformed(row!.Value, appearance, count, unit);
        if (error == null && appearance > 0)
        {
            int currency = PaymentItem(row!.Value);
            var cost = currency > 0 && unit > 0 ? new[] { (currency, (long)unit) } : [];
            var next = Copy(session.Social.Shop!);
            next.Bought[commodityId] = new Counter { Count = bought + 1, Period = Period(Family(row.Value), session) };
            long awardGroup = GameData.Int(row.Value, "_iAppearanceAwardId");
            AwardPlan? bonus = null;
            try { bonus = Awards.Resolve(session, awardGroup, (int)(session.SeasonState?.PlayBookId ?? _seasons.PlayBook)); }
            catch (Exception e) when (e is AwardResolutionException or OverflowException)
            { error = new(ErrorCodes.ShopRewardMissing, $"award {awardGroup}: {e.Message}"); }
            if (bonus != null)
            {
                int code = await Wardrobe.BuyFromShopLockedAsync(session, appearance, Parts(row.Value), cost, bonus,
                    persistShop: tx => tx.RoleBlob(session.Role!.Id, "shop", JsonSerializer.SerializeToUtf8Bytes(next)),
                    committedShop: () => session.Social.Shop = next,
                    shopOutcome: new
                    {
                        Commodity = commodityId, Count = 1, Unit = unit, Payment = currency, Appearance = appearance,
                        Before = bought, Counter = next.Bought[commodityId]
                    });
                if (code != 0) error = new(code, $"appearance {appearance}");
            }
        }
        else if (error == null)
        {
            error = await SettleGoodsAsync(session, row!.Value, commodityId, count, unit, PaymentItem(row.Value), bought);
        }
        _log.LogInformation("{Name} buys {Count}x commodity {Id} at {Unit} (quote {Quote}): {Result}", session.Role!.Name, count, commodityId, unit, quote, error?.Why ?? "ok");
        if (error is { } fail) return new(fail.Code, unit, bought);

        return new(0, unit, session.Social.Shop!.Bought[commodityId].Count);
    }

    private static Fail? CheckCount(JsonElement row, int bought, int count)
    {
        long limit = GameData.Int(row, "_iPurchaseNum");
        long total = (long)bought + count;
        if (limit > 0 && total > limit) return new(ErrorCodes.PurchaseLimit, $"limit {bought}/{limit}");
        return total > int.MaxValue ? new(ErrorCodes.Parameter, "counter overflow") : null;
    }

    private async Task<Fail?> SettleGoodsAsync(GameSession session, JsonElement row, int commodityId,
        int count, int unit, int currency, int bought)
    {
        int entry = (int)GameData.Int(row, "_iItemId"), perUnit = GoodsPerUnit(row);
        if ((long)perUnit * count > int.MaxValue) return new(ErrorCodes.Parameter, "quantity overflow");
        var cost = currency > 0 ? new[] { (currency, (long)unit * count) } : [];
        var next = Copy(session.Social.Shop!);
        var counter = new Counter { Count = bought + count, Period = Period(Family(row), session) };
        next.Bought[commodityId] = counter;
        var economy = NpcPurchase(session, row, commodityId, count, unit, currency, entry, perUnit, bought, counter)
            ?? _character.FamilyEconomy(session, "cd13a/shop-buy", cost, [(entry, perUnit * count)], new
            {
                Commodity = commodityId, Count = count, Unit = unit,
                Payment = currency, Goods = entry, Before = bought, Counter = counter
            });
        // Payment, delivery and the new-cycle allowance commit together.
        var result = await _character.ExchangeLockedAsync(session, new ExchangeRequest
        {
            Cost = cost,
            Goods = [(entry, perUnit * count)],
            Persist = tx =>
            {
                tx.RoleBlob(session.Role!.Id, "shop", JsonSerializer.SerializeToUtf8Bytes(next));
                tx.WithEconomy(economy);
            },
            Committed = () => session.Social.Shop = next,
            AsyncCommit = true,
        });
        return result == null ? new(_character.ShortageOf(session, cost), "payment short") : null;
    }

    /// <summary>
    /// 82338 COMMODITY_GET_INFO: the commodity sale windows of a shop type, map commodity id -> {beginTime, endTime}.
    /// The Fashion tab (UI_Sys_AppearanceShopWidgetCtrl.OnOpen, UI_Sys_AppearanceShopWidgetCtrl.lua:595-603) sends it on
    /// every open and builds its categories and items only when the answer lands: LC_DAL_Shop.CommodityGetInfoResp
    /// (LC_DAL_Shop.lua:1246-1263) replaces the "CommodityTimeMap" asset, whose binding (lua:194-196) calls
    /// _refreshLimitItemList -> OnRefreshByShopType (lua:1076-1350). No answer, no tabs and no items. The map only matters
    /// for commodities with both _kStartTime and _kEndTime (IsValidTime, lua:2868-2920); no ShopCommodityConfig row of
    /// this client has either (or a _kTimeLimit), so every shop type gets an empty map. Answered here, not by the generic
    /// empty reply, so the tab never depends on the message table being present (a fresh realm's DataDir).
    /// </summary>
    /// AppearanceShopTests pins that no row is dated.
    public Task CommodityInfoAsync(GameSession session, CommodityGetInfoReq req) =>
        session.SendGameAsync(CommodityGetInfo, new CommodityGetInfoResp());

    /// <summary>
    /// One server-admitted NPC purchase (ShopConfig type 3) authorizes its exact payment and
    /// goods. The existing wire has no retry token: equal client requests remain distinct purchases. The captured
    /// operation/source survives an internal retry of the detached plan; other shops use the family economy envelope.
    /// </summary>
    private EconomyMutation? NpcPurchase(GameSession session, JsonElement row, int commodity, int count,
        int unit, int payment, int entry, int perUnit, int priorCount, Counter next)
    {
        long classId = GameData.Int(row, "_iClassID");
        var shop = _data.Table("ShopConfig").Values.FirstOrDefault(s => GameData.Int(s, "_iClassID") == classId);
        if (shop.ValueKind != JsonValueKind.Object || GameData.Int(shop, "_iShopType") != NpcShopType) return null;
        EconomyAsset Asset(int id) => new(GameData.Int(_data.Row("ItemConfig", id)!.Value, "_iType") == 1
            ? EconomyAssetKind.Currency : EconomyAssetKind.Item, id);
        string operation = Guid.NewGuid().ToString("N");
        string config = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.GetRawText() + "\n" + shop.GetRawText())));
        // Quote is diagnostic only in the original service; the resolved server price is the semantic input.
        string fingerprint = JsonSerializer.Serialize(new
        {
            Version = 1, Commodity = commodity, Count = count,
            UnitPrice = unit, Payment = payment, Goods = entry, PerUnit = perUnit, Config = config
        });
        byte[] outcome = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1, Result = 0, Commodity = commodity,
            Count = count, Price = unit, BuyTimes = next.Count, BeforeBuyTimes = priorCount, next.Period, Config = config
        });
        EconomyQuantity[] costs = payment > 0 && unit > 0 ? [new(Asset(payment), checked((long)unit * count))] : [];
        return new EconomyMutation(operation, session.Account!, session.Role!.Id, "npc-shop-buy", fingerprint,
            "npc-shop/" + session.Role.Id.ToString(CultureInfo.InvariantCulture) + "/" + operation,
            _clock.GetUtcNow().ToUnixTimeMilliseconds(), costs, [new(Asset(entry), checked((long)perUnit * count))], outcome);
    }

    /// <summary>Why a commodity cannot be bought now, or null: its shop's function, the buy/lock conditions, the variant.</summary>
    private Fail? Unavailable(GameSession session, JsonElement commodity)
    {
        if (session.SeasonState is { } state && state.SeasonId != _seasons.SeasonId)
            return new(ErrorCodes.ShopClosed, "season changed; login required");
        long classId = GameData.Int(commodity, "_iClassID");
        var shop = _data.Table("ShopConfig").Values.FirstOrDefault(s => GameData.Int(s, "_iClassID") == classId);
        if (shop.ValueKind != JsonValueKind.Object) return new(ErrorCodes.ShopMissing, "no shop");
        if (GameData.Int(shop, "_iFunctionId") is var function and > 0 && !_functions.IsOpen(session, function)) return new(ErrorCodes.ShopClosed, $"function {function} closed");
        foreach (var gate in new[] { "_iIsBuy", "_iIsLock" })
            if (GameData.Int(commodity, gate) is var cond and > 0 && !_functions.ConditionMet(session, cond)) return new(ErrorCodes.PurchaseRequirements, $"{gate} {cond}");
        // _kMultiverseArray: [0] in every season, else only in the listed playbooks (the current one: SeasonService).
        if (commodity.TryGetProperty("_kMultiverseArray", out var variants) && variants.ValueKind == JsonValueKind.Array
            && variants.EnumerateArray().Select(v => (long)(GameData.Number(v) ?? 0)).ToList() is { Count: > 0 } books
            && !books.Contains(0) && !books.Contains(session.SeasonState?.PlayBookId ?? _seasons.PlayBook))
            return new(ErrorCodes.NotForSale, "other season");
        return null;
    }

    /// <summary>
    /// The price the buy dialog quotes (GetCommodityPrice of UI_Sys_Shop_NpcListWidgetCtrl.lua:955-997 and
    /// UI_Sys_Shop_CommodityListWidgetCtrl.lua:960-997, which feed UI_Com_Shop_BuyTipsPanelCtrl.m_kPrice): the base
    /// _kItemPerPrice amount times _iDiscount/10000 when positive, times (1 - merchant discount/10000) when the commodity
    /// has _iMerchantDiscount, rounded up when either applied. Lua's double arithmetic is kept so the quote matches.
    /// </summary>
    private int UnitPrice(GameSession session, JsonElement commodity)
    {
        long amount = PricePart(commodity, 1);
        long discount = GameData.Int(commodity, "_iDiscount");
        long merchant = GameData.Int(commodity, "_iMerchantDiscount") > 0 ? MerchantDiscount(session) : 0;
        if (discount <= 0 && merchant <= 0) return (int)amount;
        double price = amount;
        if (discount > 0) price *= discount / 10000.0;
        if (merchant > 0) price *= 1 - merchant / 10000.0;
        return (int)Math.Ceiling(price);
    }

    /// <summary>
    /// LC_DAL_Shop.OnGetMerchantDiscount (lua:858-895): the learned level of the BuyLow profession skill
    /// (PublicParamConfig.DiscountMerchantSkill 16001), and the second _kSpSkillParam of that level's SkillConfig row,
    /// in basis points (1600101 [2,100] = 1% ... 1600110 [2,1000] = 10%). 0 when not learned.
    /// </summary>
    private long MerchantDiscount(GameSession session)
    {
        int skill = (int)(Data.Config.PublicParams.Of(_data).DiscountMerchantSkill ?? 16001);
        int level = session.Progress?.Skills.GetValueOrDefault(skill) ?? 0;
        if (level <= 0) return 0;
        var row = _data.Table("SkillConfig").Values.FirstOrDefault(r => GameData.Int(r, "_iSkillID") == skill && GameData.Int(r, "_iLevel") == level);
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("_kSpSkillParam", out var param)
            || param.ValueKind != JsonValueKind.Array || param.GetArrayLength() < 2) return 0;
        return Math.Clamp((long)(GameData.Number(param[1]) ?? 0), 0, 10000);
    }

    /// <summary>
    /// The items one purchase grants. The Spirit Tower rows 24101-24128 show as "Pet Egg x5" in the shop, and their only 5
    /// is _iIsShowCount (_iItemPerMount is 1); their 25000 Zeny list price is five times the Zeny Shop's single Pet Egg
    /// (12102, 5000). So the purchase grants the larger of the two fields (inferred: the client's shop Lua was not
    /// checked); every other row has both at 1.
    /// </summary>
    private static int GoodsPerUnit(JsonElement commodity)
    {
        var config = new ShopCommodityConfig(commodity);
        return (int)Math.Clamp(Math.Max(config.ItemPerMount, config.IsShowCount), 1, int.MaxValue);
    }

    /// <summary>_kItemPerPrice is one flat [payment item, amount] pair.</summary>
    private static int PaymentItem(JsonElement commodity) => (int)PricePart(commodity, 0);

    private static long PricePart(JsonElement commodity, int index) =>
        commodity.TryGetProperty("_kItemPerPrice", out var price) && price.ValueKind == JsonValueKind.Array && price.GetArrayLength() > index
            ? (long)(GameData.Number(price[index]) ?? 0) : 0;

    /// <summary>
    /// A commodity whose configured payment or goods the server cannot pay or grant is refused before any economy
    /// envelope is built (an envelope over an unknown ItemConfig entry used to throw and drop the gate connection).
    /// Survivor Battle shop rows (type 8) name match-only items that ItemConfig lacks. Appearance commodities carry
    /// _iItemId 0 and are bought one at a time: the cart sends count = m_iCount or 1
    /// (UI_Sys_AppearanceShopCart_PanelCtrl.lua:767-773), and an unlocked look cannot be bought again.
    /// </summary>
    private Fail? Malformed(JsonElement commodity, int appearance, int count, int unit)
    {
        int currency = PaymentItem(commodity), entry = (int)GameData.Int(commodity, "_iItemId");
        if (unit < 0 || currency < 0 || currency > 0 && _data.Row("ItemConfig", currency) == null)
            return new(ErrorCodes.ShopNoConfig, $"payment {currency} x{unit} not configured");
        if (appearance > 0)
            return entry != 0 ? new(ErrorCodes.ShopNoConfig, $"appearance {appearance} with item {entry}")
                : count != 1 ? new(ErrorCodes.Parameter, "appearance count")
                : null;
        if (appearance < 0 || entry <= 0 || _data.Row("ItemConfig", entry) == null)
            return new(ErrorCodes.ShopNoConfig, $"goods {entry} not configured");
        return null;
    }

    /// <summary>_kAppearanceParts: a JSON array of WardRobeConfig ids, or {} when empty.</summary>
    private static List<int> Parts(JsonElement commodity) =>
        commodity.TryGetProperty("_kAppearanceParts", out var parts) && parts.ValueKind == JsonValueKind.Array
            ? [.. parts.EnumerateArray().Select(p => (long)(GameData.Number(p) ?? 0)).Where(id => id is > 0 and <= int.MaxValue).Select(id => (int)id)]
            : [];

    private static ShopState Copy(ShopState state) => new()
    {
        Favorites = [.. state.Favorites],
        Bought = state.Bought.ToDictionary(p => p.Key, p => new Counter { Count = p.Value.Count, Period = p.Value.Period }),
    };

    /// <summary>A refusal: the ErrorCodes result for the client and the reason for the log.</summary>
    private readonly record struct Fail(int Code, string Why);

    // ---- limits ----

    /// <summary>_iPurchaseTimesLimit: 1 daily, 2 weekly, 3 monthly, 4 lifetime, 5 season (enum_ShopLimitType).</summary>
    private static long Family(JsonElement commodity) => GameData.Int(commodity, "_iPurchaseTimesLimit");

    /// <summary>
    /// The period a counter belongs to; a counter of an older period counts as zero. The client's only refresh clock is
    /// the 05:00 game day (Lua_TimeHelper.GetDayRefreshTime) and Monday 05:00, shared with DailyActivityService, in the
    /// realm zone: the game day's date, its ISO week, and its month (month turning on the 1st at 05:00 is inferred).
    /// Family 5 follows the captured server season ID, as the enum_ShopLimitType/LC_ShopHelper seasonal label requires.
    /// </summary>
    private string Period(long family, GameSession session)
    {
        var day = DailyActivityService.GameDay(_clock.GetLocalNow().DateTime);
        return family switch
        {
            1 => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            2 => $"{ISOWeek.GetYear(day)}W{ISOWeek.GetWeekOfYear(day)}",
            3 => day.ToString("yyyyMM", CultureInfo.InvariantCulture),
            SeasonalLimitFamily => $"S{session.SeasonState?.SeasonId ?? 1}",
            _ => "",
        };
    }

    // The empty key counted seasonal purchases before explicit rollover existed in season 1.
    private static bool IsLegacySeason(long family, Counter counter) =>
        family == SeasonalLimitFamily && counter.Period == "";

    private int Current(GameSession session, int commodityId, Counter? counter)
    {
        if (counter == null) return 0;
        if (_data.Row("ShopCommodityConfig", commodityId) is not { } row) return counter.Count;
        long family = Family(row);
        var storedPeriod = IsLegacySeason(family, counter) ? FirstSeasonPeriod : counter.Period;
        return storedPeriod == Period(family, session) ? counter.Count : 0;
    }

    // ---- favourites ----

    /// <summary>82333: op 1 adds, 2 removes a favourite (a removed key is deleted, not set false).</summary>
    public async Task CollectAsync(GameSession session, CommodityCollectReq req)
    {
        using var guard = await CharacterService.Lock(session);
        session.Owners!.Current!.BindPresentation(session);
        int code = _data.Row("ShopCommodityConfig", req.CommodityId) == null ? ErrorCodes.ShopNoConfig
            : req.OpType is CollectOperateType.Add or CollectOperateType.Remove ? 0 : ErrorCodes.Parameter;
        bool ok = code == 0;
        if (ok)
        {
            var next = new ShopState
            {
                Favorites = [.. session.Social.Shop!.Favorites],
                Bought = session.Social.Shop.Bought.ToDictionary(p => p.Key, p => new Counter { Count = p.Value.Count, Period = p.Value.Period }),
            };
            if (req.OpType == CollectOperateType.Add) next.Favorites.Add(req.CommodityId);
            else next.Favorites.Remove(req.CommodityId);
            var tx = _roles.NewTransaction();
            tx.ItemDelta(session.Role!.Id, session.Items, session.Items);
            tx.RoleBlob(session.Role.Id, "shop", JsonSerializer.SerializeToUtf8Bytes(next));
            tx.WithEconomy(_character.FamilyEconomy(session, "cd13a/shop-favorite", [], [], next));
            await _roles.CommitAsync(tx, "shop/favorite", _ => session.Social.Shop = next);
            await SyncAsync(session);
        }
        await session.SendGameAsync(CommodityCollect, new CommodityCollectResp { Result = code, CommodityId = req.CommodityId, NpcId = req.NpcId, OpType = req.OpType });
    }
}
