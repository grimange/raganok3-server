using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Phonest.Proto;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Ownership;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    private const string MerchantPack = "crossing-merchant", MerchantId = MerchantPack + "/patrol-supplies";
    private const string MerchantGreeting = "Supplies are reserved for crossing patrol veterans.";
    private const int BrowseInput = 9836, MerchantOffer = 9871, TokenOffer = 9872, StockOnlyOffer = 9873;
    private const int SupplyItem = 3990004, TokenItem = 3990001, SupplyPrice = 31, TokenPrice = 9;

    [Fact]
    public async Task AuthoredMerchantRechecksAccessAndChargesBothCurrenciesThroughShopRoutes()
    {
        using var fixture = new MerchantFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure);
        var genesis = EconomySnapshotReader.Read(host.Service<AccountStore>().DatabasePath, fixture.Economy, "auto");
        await using var player = await host.InWorldAsync("PatrolMerchant");
        await using var other = await host.InWorldAsync("MerchantVisitor");
        await AssertLocalEndpoints(host, player);
        long npc = MerchantNpc(host), role = (long)player.Self!.Uuid;
        var beforePatrol = ReadMerchantBalance(host, role);
        await AssertMerchantClosedBeforePatrol(host, player, npc);
        Assert.Equal(beforePatrol, ReadMerchantBalance(host, role));
        await FinishMerchantPatrol(host, player);
        await GrantMerchantTokens(host, player);
        await OpenMerchant(host, player);
        var baseline = ReadMerchantBalance(host, role);
        long visitor = (long)other.Self!.Uuid;
        var visitorBalance = ReadMerchantBalance(host, visitor);
        await AssertMerchantScope(host, player, other, npc);
        Assert.Equal(baseline, ReadMerchantBalance(host, role));
        Assert.Equal(visitorBalance, ReadMerchantBalance(host, visitor));
        Assert.Equal((0, 0), ReadMerchantCounters(host, role));
        Assert.Equal((0, 0), ReadMerchantCounters(host, visitor));
        long cut = MerchantCut(host, fixture);

        var single = await MerchantBuy(player, npc, MerchantOffer, SupplyPrice, count: 2);
        Assert.Equal((0, SupplyPrice, 2), (single.Result, single.Price, single.BuyTimes));
        await AssertMerchantBatch(player, npc);
        var typed = await TypedMerchantBuy(host, player, npc, TokenOffer, TokenPrice);
        Assert.Equal(new ShopPurchaseResult(0, TokenPrice, 2), typed);
        Assert.Equal(CrfActionStatus.Committed, typed.Status);
        Assert.Equal(ErrorCodes.PurchaseLimit, (await MerchantBuy(player, npc, MerchantOffer, SupplyPrice, count: 4)).Result);
        Assert.Equal((baseline.Zeny - 3 * SupplyPrice, baseline.Tokens - 2 * TokenPrice, baseline.Supplies + 6, baseline.TokenGoods + 2),
            ReadMerchantBalance(host, role));
        Assert.Equal((3, 2), ReadMerchantCounters(host, role));
        Assert.Equal(3, DurableQuestReward(host, role));
        AssertMerchantLedger(host, fixture, cut, role, (-3 * SupplyPrice, -2 * TokenPrice, 6, 2), receipts: 4);
        var whole = AssertCertifiedHistory(host, fixture.Economy, genesis);
        Assert.Contains(whole.Receipts, r => r.CommandKind == "npc-shop-buy");
        Assert.Contains(whole.Receipts, r => r.CommandKind == EconomyMutation.CrfQuestTurnIn);
    }

    private static async Task AssertMerchantClosedBeforePatrol(TestServer host, BotClient player, long npc)
    {
        Assert.Equal(ErrorCodes.ShopClosed, (await MerchantBuy(player, npc, MerchantOffer, SupplyPrice)).Result);
        var batch = new BatchBuyCommodityReq
        {
            NpcId = npc, Items = { new BatchBuyCommodityItem { CommodityId = MerchantOffer, Count = 1, Price = SupplyPrice } }
        };
        await player.SendGameAsync(ShopService.BatchBuyCommodity, batch);
        var result = await NextAsync(player, ShopService.BatchBuyCommodity, BatchBuyCommodityResp.Parser);
        Assert.Equal(ErrorCodes.ShopClosed, Assert.Single(result.Results).Result);
        await ComeOfLevel(host, player);
        Assert.Equal(0, await DialogueNotice(player, MerchantInteraction(npc, TrailInput), MerchantGreeting));
        await AssertNpcReply(player, MerchantInteraction(npc, BrowseInput, 1), ErrorCodes.NpcParameter);
        Assert.Empty((await DialogueAction(host, player, new(npc))).Dialogue!.Choices);
    }

    private static async Task AssertMerchantScope(TestServer host, BotClient player, BotClient other, long npc)
    {
        Assert.Equal(ErrorCodes.ShopClosed, (await MerchantBuy(other, npc, MerchantOffer, SupplyPrice)).Result);
        var wrongNpc = AuthoredRequest(host, DialogueQuest, TrailInput, 0).NpcUid;
        Assert.Equal(ErrorCodes.ShopClosed, (await MerchantBuy(player, wrongNpc, MerchantOffer, SupplyPrice)).Result);
        Assert.Equal(ErrorCodes.NotForSale, (await MerchantBuy(player, npc, StockOnlyOffer, SupplyPrice)).Result);
        var forged = await MerchantBuy(player, npc, MerchantOffer, 1);
        Assert.Equal((ErrorCodes.Parameter, SupplyPrice), (forged.Result, forged.Price));
        await WalkAt(host, player, 17);
        Assert.Equal(ErrorCodes.NpcTooFar, (await MerchantBuy(player, npc, MerchantOffer, SupplyPrice)).Result);
        await WalkAt(host, player, 10);
        var session = host.Session(player);
        await host.OnLoopAsync(() => host.Service<CharacterService>().SetLevelAsync(session, 1, null));
        var ineligible = await TypedMerchantBuy(host, player, npc, MerchantOffer, SupplyPrice);
        Assert.Equal(ErrorCodes.PurchaseRequirements, ineligible.Result);
        Assert.Equal(CrfActionStatus.Refused, ineligible.Status);
        await ComeOfLevel(host, player);
        var opening = await DialogueAction(host, player, new(npc));
        var offered = Assert.IsType<CrfDialogueView>(opening.Dialogue);
        Assert.Equal(CrfActionKind.OpenMerchant, Assert.Single(offered.Choices).Kind);
        Assert.Equal(ErrorCodes.ShopClosed, (await MerchantBuy(player, npc, MerchantOffer, SupplyPrice)).Result);
        var typed = await DialogueAction(host, player, new(npc, new("browse", offered.Offer)));
        Assert.Equal(CrfActionStatus.Observed, typed.Status);
        Assert.Equal(MerchantId, typed.Merchant?.Id.Qualified);
        Assert.Collection(typed.Merchant!.Offers,
            offer => Assert.Equal(new CrfMerchantOffer(MerchantOffer, 1, SupplyPrice), offer),
            offer => Assert.Equal(new CrfMerchantOffer(TokenOffer, 2, TokenPrice), offer));
        var stale = await DialogueAction(host, player, new(npc, new("browse", offered.Offer)));
        Assert.Equal(CrfActionStatus.Refused, stale.Status);
    }

    private static Task GrantMerchantTokens(TestServer host, BotClient player) =>
        host.OnLoopAsync(() => host.Service<CharacterService>().GrantAsync(host.Session(player), [(2, 20)]));

    private static async Task AssertMerchantBatch(BotClient player, long npc)
    {
        await player.SendGameAsync(ShopService.BatchBuyCommodity, new BatchBuyCommodityReq
        {
            NpcId = npc,
            Items =
            {
                new BatchBuyCommodityItem { CommodityId = TokenOffer, Count = 3, Price = TokenPrice },
                new BatchBuyCommodityItem { CommodityId = MerchantOffer, Count = 1, Price = 30 },
                new BatchBuyCommodityItem { CommodityId = MerchantOffer, Count = 1, Price = SupplyPrice },
                new BatchBuyCommodityItem { CommodityId = TokenOffer, Count = 1, Price = TokenPrice }
            }
        });
        var reply = await NextAsync(player, ShopService.BatchBuyCommodity, BatchBuyCommodityResp.Parser);
        Assert.Equal(ErrorCodes.CurrencyShort, reply.Result);
        Assert.Equal([(ErrorCodes.CurrencyShort, TokenPrice, 0), (ErrorCodes.Parameter, SupplyPrice, 0),
            (0, SupplyPrice, 3), (0, TokenPrice, 1)], reply.Results.Select(r => (r.Result, r.Price, r.BuyTimes)));
    }

    [Fact]
    public async Task AuthoredMerchantRollsBackLateFailureAndReplaysTheSameOperationAfterLostAcknowledgement()
    {
        using var fixture = new MerchantFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure);
        long role;
        await using (var player = await host.InWorldAsync("MerchantRecovery"))
        {
            role = (long)player.Self!.Uuid;
            await FinishMerchantPatrol(host, player);
            await OpenMerchant(host, player);
            await VerifyMerchantRecovery(host, player, fixture, role);
        }
        await host.RestartAsync();
        await using var returned = await host.InWorldAsync("MerchantRecovery", create: false);
        Assert.Equal(ErrorCodes.ShopClosed, (await MerchantBuy(returned, MerchantNpc(host), MerchantOffer, SupplyPrice)).Result);
        Assert.Equal((2, 0), ReadMerchantCounters(host, role));
        Assert.Equal(4, ReadMerchantBalance(host, role).Supplies);
        await OpenMerchant(host, returned);
        Assert.Equal(3, (await MerchantBuy(returned, MerchantNpc(host), MerchantOffer, SupplyPrice)).BuyTimes);
    }

    private static async Task VerifyMerchantRecovery(TestServer host, BotClient player, MerchantFixture fixture, long role)
    {
        long npc = MerchantNpc(host), cut = MerchantCut(host, fixture);
        var accounts = host.Service<AccountStore>();
        var roles = host.Service<RoleStore>();
        var beforeItems = host.Service<ItemStore>().Load(role);
        var balance = ReadMerchantBalance(host, role);
        var revisions = roles.ReadRevisionVector(role);
        FixtureSql.Execute(accounts, """
            CREATE TRIGGER fail_merchant_leg BEFORE INSERT ON economy_entry
            WHEN NEW.leg_no=1 BEGIN SELECT RAISE(ABORT,'merchant last ledger leg'); END
            """);
        try
        {
            Assert.Equal(ErrorCodes.Unknown, (await MerchantBuy(player, npc, MerchantOffer, SupplyPrice)).Result);
            Assert.Equal(balance, ReadMerchantBalance(host, role));
            Assert.Equal((0, 0), ReadMerchantCounters(host, role));
            Assert.Equal(cut, MerchantCut(host, fixture));
            AssertMerchantRevisions(revisions, roles.ReadRevisionVector(role));
        }
        finally { FixtureSql.Execute(accounts, "DROP TRIGGER fail_merchant_leg"); }

        string? operation = null;
        accounts.BeforeEconomyResolveForTest = id => { operation = id; return Task.CompletedTask; };
        try
        {
            accounts.FailNextEconomyAcknowledgementForTest();
            var recovered = await MerchantBuy(player, npc, MerchantOffer, SupplyPrice);
            Assert.Equal((0, SupplyPrice, 1), (recovered.Result, recovered.Price, recovered.BuyTimes));
        }
        finally { accounts.BeforeEconomyResolveForTest = null; }
        Assert.NotNull(operation);
        var receipt = Assert.IsType<EconomyPersistedReceipt>(EconomyReceiptReader.Read(accounts.DatabasePath, operation));
        Assert.Equal((balance.Zeny - SupplyPrice, balance.Tokens, balance.Supplies + 2, balance.TokenGoods), ReadMerchantBalance(host, role));
        await ReplayMerchantOperation(host, player, role, beforeItems, receipt);
        AssertMerchantLedger(host, fixture, cut, role, (-SupplyPrice, 0, 2, 0), receipts: 1);
        Assert.Equal((1, 0), ReadMerchantCounters(host, role));
        Assert.Equal(2, (await MerchantBuy(player, npc, MerchantOffer, SupplyPrice)).BuyTimes);
        AssertMerchantLedger(host, fixture, cut, role, (-2 * SupplyPrice, 0, 4, 0), receipts: 2);
    }

    private static async Task ReplayMerchantOperation(TestServer host, BotClient player, long role, List<InvItem> beforeItems,
        EconomyPersistedReceipt receipt)
    {
        var roles = host.Service<RoleStore>();
        var revisions = roles.ReadRevisionVector(role);
        var originalIds = Assert.IsAssignableFrom<IReadOnlyList<long>>(receipt.ChildReceipts[0].GeneratedIds);
        var committed = host.Service<ItemStore>().Load(role).ToDictionary(item => item.Guid);
        var afterItems = originalIds.Select(id => committed[id].Clone()).ToList();
        Assert.Single(afterItems, item => item.Entry == SupplyItem).Guid = 0;
        var tx = roles.NewTransaction();
        tx.ItemDelta(role, beforeItems, afterItems);
        tx.Progress(role, roles.LoadProgress(role));
        tx.RoleBlob(role, "shop", roles.LoadShop(role)!);
        tx.WithEconomy(new EconomyMutation(receipt.OperationId, receipt.ActorAccount, role, receipt.CommandKind,
            receipt.RequestFingerprint, receipt.SourceKey, receipt.EffectiveUtcMs,
            [new(new(EconomyAssetKind.Currency, 1), SupplyPrice)], [new(new(EconomyAssetKind.Item, SupplyItem), 2)], receipt.Outcome));
        var session = host.Session(player);
        await host.OnLoopAsync(() => host.Service<OwnerRegistry>().RunSessionAsync("test/replay merchant",
            [ReservationKey.Role(role)], session, async () =>
            {
                var replayed = await roles.CommitAsync(tx, "test/replay merchant");
                Assert.Equal(originalIds, Assert.IsType<long[]>(replayed[0]));
            }));
        AssertMerchantRevisions(revisions, roles.ReadRevisionVector(role));
    }

    private static void AssertMerchantRevisions(RoleRevisionVector before, RoleRevisionVector after)
    {
        foreach (string part in new[] { "inventory", "progress", "shop" })
            Assert.Equal(before.Revision(part), after.Revision(part));
    }

    [Fact]
    public async Task AuthoredMerchantPreservesLegacyShopStateUntilAnAuthorizedPurchase()
    {
        using var fixture = new MerchantFixture(seasonalCounters: true);
        await using var host = await StartSyntheticAsync(fixture.Configure);
        const string name = "LegacyPatrol";
        long role;
        await using (var initial = await host.InWorldAsync(name))
        {
            role = (long)initial.Self!.Uuid;
            await FinishMerchantPatrol(host, initial);
        }
        await WaitForLogout(host);
        var roles = host.Service<RoleStore>();
        var state = SeedLegacyMerchantShop(roles, role);
        byte[] original = JsonSerializer.SerializeToUtf8Bytes(state);
        long revision = roles.ReadRevisionVector(role).Revision("shop");
        await using (var player = await host.InWorldAsync(name, create: false))
        {
            var sync = await NextAsync(player, ShopService.ShopSync, DBShopInfoIncrement.Parser);
            Assert.Equal(4, sync.CommodityBuyTimes[MerchantOffer].All);
            Assert.Equal(2, sync.CommodityBuyTimes[StockOnlyOffer].All);
            Assert.True(sync.CollectCommodities[StockOnlyOffer].All);
            AssertShopSnapshot(roles, role, original, revision);
            await ReconnectMerchantPlayer(host, player);
            AssertShopSnapshot(roles, role, original, revision);
            await AssertLegacyMerchantPurchase(host, fixture, player, role, original, revision);
            state.Bought[MerchantOffer] = new() { Count = 6, Period = "S1" };
            AssertShopSnapshot(roles, role, JsonSerializer.SerializeToUtf8Bytes(state), revision + 1);
            await player.SwitchRoleAsync();
        }
        await WaitForLogout(host);
        await host.RestartAsync();
        await using var returned = await host.InWorldAsync(name, create: false);
        await OpenMerchant(host, returned);
        Assert.Equal(ErrorCodes.PurchaseLimit, (await MerchantBuy(returned, MerchantNpc(host), MerchantOffer, SupplyPrice)).Result);
        AssertShopSnapshot(host.Service<RoleStore>(), role, JsonSerializer.SerializeToUtf8Bytes(state), revision + 1);
    }

    private static async Task ReconnectMerchantPlayer(TestServer host, BotClient player)
    {
        await host.UntilAsync(() => host.Session(player).Handoff == null, "selection ready");
        var session = host.Session(player);
        Assert.True(await player.CompleteGateAuthAsync());
        await player.DropGameAsync(BotDrop.HalfOpen);
        await player.ReconnectMicroAsync();
        Assert.Equal(ConnectServerResp.Types.RespType.Reconnected, await player.TryReconnectGateAsync());
        Assert.True(await player.CompleteGateAuthAsync());
        await NextAsync(player, MsgId.LoginReconnect, UserLoginReconnectRsp.Parser);
        Assert.Same(session, host.Session(player));
    }

    private static async Task AssertLegacyMerchantPurchase(TestServer host, MerchantFixture fixture, BotClient player, long role,
        byte[] original, long revision)
    {
        var roles = host.Service<RoleStore>();
        var balance = ReadMerchantBalance(host, role);
        var cut = MerchantCut(host, fixture);
        long npc = MerchantNpc(host);
        await OpenMerchant(host, player);
        AssertShopSnapshot(roles, role, original, revision);
        Assert.Equal(ErrorCodes.PurchaseLimit, (await MerchantBuy(player, npc, MerchantOffer, SupplyPrice, count: 3)).Result);
        AssertShopSnapshot(roles, role, original, revision);
        Assert.Equal(balance, ReadMerchantBalance(host, role));
        Assert.Equal(cut, MerchantCut(host, fixture));
        var purchase = await MerchantBuy(player, npc, MerchantOffer, SupplyPrice, count: 2);
        Assert.Equal((0, SupplyPrice, 6), (purchase.Result, purchase.Price, purchase.BuyTimes));
        Assert.Equal((balance.Zeny - 2 * SupplyPrice, balance.Tokens, balance.Supplies + 4, balance.TokenGoods),
            ReadMerchantBalance(host, role));
        AssertMerchantLedger(host, fixture, cut, role, (-2 * SupplyPrice, 0, 4, 0), receipts: 1);
    }

    [Fact]
    public async Task StandardNpcShopStillMigratesLegacySeasonalCountersOnLogin()
    {
        using var fixture = new MerchantFixture(seasonalCounters: true);
        await using var host = await StartSyntheticAsync(fixture.ConfigureStandard);
        const string name = "LegacyStockShop";
        long role;
        await using (var initial = await host.InWorldAsync(name))
            role = (long)initial.Self!.Uuid;
        await WaitForLogout(host);
        var roles = host.Service<RoleStore>();
        var state = SeedLegacyMerchantShop(roles, role);
        long revision = roles.ReadRevisionVector(role).Revision("shop");
        await using var returned = await host.InWorldAsync(name, create: false);
        var sync = await NextAsync(returned, ShopService.ShopSync, DBShopInfoIncrement.Parser);
        Assert.Equal(4, sync.CommodityBuyTimes[MerchantOffer].All);
        Assert.Equal(2, sync.CommodityBuyTimes[StockOnlyOffer].All);
        state.Bought[MerchantOffer].Period = "S1";
        state.Bought[StockOnlyOffer].Period = "S1";
        AssertShopSnapshot(roles, role, JsonSerializer.SerializeToUtf8Bytes(state), revision + 1);
        Assert.Equal(ErrorCodes.PurchaseLimit, (await MerchantBuy(returned, 0, MerchantOffer, 19, count: 3)).Result);
    }

    private static ShopService.ShopState SeedLegacyMerchantShop(RoleStore roles, long role)
    {
        var state = new ShopService.ShopState { Favorites = [StockOnlyOffer] };
        state.Bought[MerchantOffer] = new() { Count = 4 };
        state.Bought[StockOnlyOffer] = new() { Count = 2 };
        roles.SaveShop(role, JsonSerializer.SerializeToUtf8Bytes(state));
        return state;
    }

    private static void AssertShopSnapshot(RoleStore roles, long role, byte[] bytes, long revision)
    {
        Assert.Equal(bytes, roles.LoadShop(role));
        Assert.Equal(revision, roles.ReadRevisionVector(role).Revision("shop"));
    }

    [Fact]
    public async Task StandardNpcShopKeepsStockPricingAndQuoteSemantics()
    {
        using var fixture = new MerchantFixture();
        await using var host = await StartSyntheticAsync(fixture.ConfigureStandard);
        await using var player = await host.InWorldAsync("StockMerchant");
        long role = (long)player.Self!.Uuid;
        var before = ReadMerchantBalance(host, role);
        var receipt = await MerchantBuy(player, 0, MerchantOffer, SupplyPrice, count: 2);
        Assert.Equal((0, 19, 2), (receipt.Result, receipt.Price, receipt.BuyTimes));
        Assert.Equal((before.Zeny - 38, before.Tokens, before.Supplies + 4, before.TokenGoods), ReadMerchantBalance(host, role));
        Assert.Equal((2, 0), ReadMerchantCounters(host, role));
    }

    [Theory]
    [InlineData("\"commodityId\": 9871", "\"commodityId\": 999", ".commodityId")]
    [InlineData("\"commodityId\": 9872", "\"commodityId\": 9871", "already offered")]
    [InlineData("\"currencyItemId\": 1", "\"currencyItemId\": 3990004", ".currencyItemId")]
    [InlineData("\"unitPrice\": 31", "\"unitPrice\": 0", ".unitPrice")]
    [InlineData("\"merchantId\": \"patrol-supplies\"", "\"merchantId\": \"missing\"", ".merchantId")]
    public async Task MerchantCatalogueRejectsInvalidOffersAndActions(string from, string to, string diagnostic)
    {
        using var fixture = new MerchantFixture();
        string original = File.ReadAllText(fixture.Manifest);
        Assert.Contains(from, original, StringComparison.Ordinal);
        File.WriteAllText(fixture.Manifest, original.Replace(from, to, StringComparison.Ordinal));
        await AssertMultiPackRefused(fixture.Configure, diagnostic, fixture.Manifest);
    }

    private static long MerchantNpc(TestServer host) =>
        Assert.Single(PackNpcs(host), actor => actor.Id == new CrfContentId(MerchantPack, "quartermaster")).Uid;

    private static NpcInteractionReq MerchantInteraction(long npc, int input, long offer = 0) =>
        new() { NpcUid = npc, InteractionId = input, SceneConfigId = Field, Timestamp = offer };

    private static async Task FinishMerchantPatrol(TestServer host, BotClient player, Func<TestServer, BotClient, Task>? hunt = null)
    {
        await ComeOfLevel(host, player);
        var brief = AuthoredRequest(host, DialogueQuest, TrailInput, 0);
        long accept = await DialogueNotice(player, brief, "Can you take the crossing patrol?");
        await DialogueNotice(player, AuthoredRequest(host, DialogueQuest, AcceptQuest, accept), "Clear one patrol at the crossing.");
        await (hunt ?? HuntPackMonster)(host, player);
        long report = await DialogueNotice(player, brief, "The crossing is clear. I can sign your report.");
        await DialogueNotice(player, AuthoredRequest(host, DialogueQuest, TurnInQuest, report), "Thank you. Your patrol has been recorded.");
    }

    private static async Task OpenMerchant(TestServer host, BotClient player)
    {
        long npc = MerchantNpc(host);
        long offer = await DialogueNotice(player, MerchantInteraction(npc, TrailInput), MerchantGreeting, "browse [9836]: Show me your patrol supplies.");
        await AssertNpcReply(player, MerchantInteraction(npc, BrowseInput, offer), 0);
        var message = await NextAsync(player, MsgId.BroadcastNotify, BroadCastNotify.Parser);
        Assert.Equal(["Here are the patrol supplies.", "Merchant " + MerchantId + ".",
            "Commodity 9871 | Currency 1 | Unit price 31", "Commodity 9872 | Currency 2 | Unit price 9"], message.Content.Split('\n'));
    }

    private static async Task<BuyCommodityResp> MerchantBuy(BotClient player, long npc, int commodity, int quote, int count = 1)
    {
        await player.SendGameAsync(ShopService.BuyCommodity, new BuyCommodityReq { NpcId = npc, CommodityId = commodity, Count = count, Price = quote });
        return await NextAsync(player, ShopService.BuyCommodity, BuyCommodityResp.Parser);
    }

    private static Task<ShopPurchaseResult> TypedMerchantBuy(TestServer host, BotClient player, long npc, int commodity, int quote) =>
        host.OnLoopAsync(() => host.Service<ShopService>().BuyOneAsync(host.Session(player), npc, commodity, 1, quote));

    private static (long Zeny, long Tokens, int Supplies, int TokenGoods) ReadMerchantBalance(TestServer host, long role)
    {
        var progress = host.Service<RoleStore>().LoadProgress(role);
        var items = host.Service<ItemStore>().Load(role);
        return (progress.Currency.GetValueOrDefault(1), progress.Currency.GetValueOrDefault(2),
            items.Where(i => i.Entry == SupplyItem).Sum(i => i.Stack), items.Where(i => i.Entry == TokenItem).Sum(i => i.Stack));
    }

    private static (int Supplies, int Tokens) ReadMerchantCounters(TestServer host, long role)
    {
        var shop = host.Service<RoleStore>().LoadShop(role) is { } bytes ? JsonSerializer.Deserialize<ShopService.ShopState>(bytes) : null;
        return (shop?.Bought.GetValueOrDefault(MerchantOffer)?.Count ?? 0, shop?.Bought.GetValueOrDefault(TokenOffer)?.Count ?? 0);
    }

    private static long MerchantCut(TestServer host, MerchantFixture fixture) =>
        EconomySnapshotReader.Read(host.Service<AccountStore>().DatabasePath, fixture.Economy, "auto").Cut.CommitSequence!.Value;

    private static void AssertMerchantLedger(TestServer host, MerchantFixture fixture, long cut, long role,
        (long Zeny, long Tokens, long Supplies, long TokenGoods) movement, int receipts)
    {
        var window = EconomyLedgerReader.Read(host.Service<AccountStore>().DatabasePath, fixture.Economy, "auto", cut, MerchantCut(host, fixture));
        Assert.True(window.CompleteHistory, string.Join('\n', window.Issues));
        Assert.Equal(receipts, window.Receipts.Count);
        Assert.Equal(receipts, window.Receipts.Select(r => r.OperationId).Distinct().Count());
        Assert.Equal(receipts, window.Receipts.Select(r => Assert.Single(r.SourceKeys!)).Distinct().Count());
        Assert.All(window.Receipts, receipt =>
        {
            Assert.Equal(role, receipt.ActorRoleId);
            Assert.Equal("npc-shop-buy", receipt.CommandKind);
            Assert.Equal(2, receipt.LegCount);
        });
        long Delta(EconomyAssetKind kind, int item) => window.Legs.Where(l => l.Asset == new EconomyAsset(kind, item)).Sum(l => l.Delta);
        Assert.Equal(movement, (Delta(EconomyAssetKind.Currency, 1), Delta(EconomyAssetKind.Currency, 2),
            Delta(EconomyAssetKind.Item, SupplyItem), Delta(EconomyAssetKind.Item, TokenItem)));
    }

    private sealed class MerchantFixture : IDisposable
    {
        private readonly DialogueFixture _dialogue = new();
        private readonly string _directory = Directory.CreateTempSubdirectory("ro3emu-merchant-").FullName;
        public string Manifest => Path.Combine(_directory, "manifest.json");
        public EconomyCatalog Economy { get; }
        public Catalogue Compatibility => _dialogue.Compatibility;

        public MerchantFixture(bool seasonalCounters = false, bool includeLiveness = false)
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ContentPacks", MerchantPack, "manifest.json"), Manifest);
            var catalogue = _dialogue.Compatibility;
            var npcs = ReadQuestManifest(Path.Combine(catalogue.Root, "config/NPCConfig.json"));
            Assert.IsType<JsonArray>(npcs["9831"]?["_iInteractID"]).Add(BrowseInput);
            catalogue.Write("config/NPCConfig.json", npcs.ToJsonString());
            var inputs = ReadQuestManifest(Path.Combine(catalogue.Root, "config/NPCInteractConfig.json"));
            inputs[BrowseInput.ToString(CultureInfo.InvariantCulture)] = new JsonObject { ["_iID"] = BrowseInput };
            catalogue.Write("config/NPCInteractConfig.json", inputs.ToJsonString());
            catalogue.Write("config/ShopConfig.json", """{"9870":{"_iID":9870,"_iClassID":9870,"_iShopType":3}}""");
            const string commodityConfig = "config/ShopCommodityConfig.json";
            catalogue.Write(commodityConfig, """
                {
                  "9871":{"_iID":9871,"_iClassID":9870,"_iItemId":3990004,"_iItemPerMount":2,"_iPurchaseNum":6,"_kItemPerPrice":[1,19]},
                  "9872":{"_iID":9872,"_iClassID":9870,"_iItemId":3990001,"_kItemPerPrice":[1,13]},
                  "9873":{"_iID":9873,"_iClassID":9870,"_iItemId":3990001,"_kItemPerPrice":[1,21]}
                }
                """);
            if (seasonalCounters)
            {
                var commodities = ReadQuestManifest(Path.Combine(catalogue.Root, commodityConfig));
                commodities["9871"]!["_iPurchaseTimesLimit"] = 5;
                commodities["9873"]!["_iPurchaseTimesLimit"] = 5;
                catalogue.Write(commodityConfig, commodities.ToJsonString());
            }
            if (includeLiveness)
            {
                var items = ReadTable(catalogue, "ItemConfig");
                items["5"] = JsonNode.Parse("""{"_iID":5,"_iType":1,"_iStackLimit":999}""");
                catalogue.Write("config/ItemConfig.json", items.ToJsonString());
            }
            Economy = EconomyCatalog.Load(catalogue.Root);
        }

        public void Configure(ServerOptions options)
        {
            _dialogue.Configure(options);
            options.CrfContentPackDirs = [.. options.CrfContentPackDirs, _directory];
        }

        public void ConfigureStandard(ServerOptions options) => StoryOptionalSandboxTests.Configure(options, _dialogue.Compatibility, sandbox: false);

        public void Dispose()
        {
            _dialogue.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
