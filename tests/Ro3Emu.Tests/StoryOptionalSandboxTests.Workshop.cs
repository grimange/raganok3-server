using System.Text.Json.Nodes;
using Google.Protobuf;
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
    private const int FieldSkill = 9825;
    private const string Workshop = "crossing-workshop", Bench = "What would you like to practice?";
    private const string Recruit = "Reach level two and finish the marshal's patrol first.";

    private static long Instructor(TestServer host) =>
        Assert.Single(PackNpcs(host), npc => npc.Id == new CrfContentId(Workshop, "instructor")).Uid;

    private static Task<long> BenchOffer(TestServer host, BotClient player) =>
        DialogueNotice(player, MerchantInteraction(Instructor(host), TrailInput), Bench);

    [Fact]
    public async Task WorkshopRequiresPatrolResourcesAndScopedOfferAtSettlement()
    {
        using var fixture = new WorkshopFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure);
        await using var player = await host.InWorldAsync("Apprentice");
        await using var other = await host.InWorldAsync("Visitor");
        var npc = Instructor(host);
        long role = (long)player.Self!.Uuid;
        await ComeOfLevel(host, player);
        Assert.Equal(0, await DialogueNotice(player, MerchantInteraction(npc, TrailInput), Recruit));
        await FinishMerchantPatrol(host, player);
        var session = host.Session(player);
        var character = host.Service<CharacterService>();
        var open = await DialogueAction(host, player, new(npc));
        var view = Assert.IsType<CrfDialogueView>(open.Dialogue);
        Assert.Equal([CrfActionKind.TrainSkill, CrfActionKind.Craft], view.Choices.Select(c => c.Kind));
        Assert.Equal(FieldSkill, view.Choices[0].Workshop?.Training?.Group);
        var balance = ReadMerchantBalance(host, role);
        await AssertNpcReply(other, MerchantInteraction(npc, TurnInQuest, view.Offer), ErrorCodes.NpcParameter);
        await WalkAt(host, player, 17);
        await AssertNpcReply(player, MerchantInteraction(npc, TurnInQuest, view.Offer), ErrorCodes.NpcTooFar);
        await WalkAt(host, player, 10);
        await host.OnLoopAsync(() => character.SetLevelAsync(session, 1, null));
        await AssertNpcReply(player, MerchantInteraction(npc, AcceptQuest, view.Offer), ErrorCodes.TaskRequirements);
        await ComeOfLevel(host, player);
        Assert.Equal(balance, ReadMerchantBalance(host, role));
        await host.OnLoopAsync(() => character.RemoveItemAsync(session, QuestPrize, 3));
        await AssertNpcReply(player, MerchantInteraction(npc, TurnInQuest, view.Offer), ErrorCodes.TaskRequirements);
        Assert.Equal(balance, ReadMerchantBalance(host, role));
        await host.OnLoopAsync(() => character.RemoveItemAsync(session, 1, int.MaxValue));
        var empty = ReadMerchantBalance(host, role);
        long cut = MerchantCut(host, fixture.Merchant);
        await AssertNpcReply(player, MerchantInteraction(npc, AcceptQuest, view.Offer), ErrorCodes.TaskRequirements);
        Assert.Empty((await DialogueAction(host, player, new(npc))).Dialogue!.Choices);
        Assert.Equal(empty, ReadMerchantBalance(host, role));
        Assert.Equal(cut, MerchantCut(host, fixture.Merchant));
        Assert.False(host.Service<RoleStore>().LoadProgress(role).Skills.ContainsKey(FieldSkill));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkshopPreservesHistoricalPlansAndShopAcrossTrainingCraftingAndRestart(bool legacy)
    {
        using var fixture = new WorkshopFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure);
        long role;
        await using (var player = await host.InWorldAsync("FieldSmith"))
        {
            role = (long)player.Self!.Uuid;
            await FinishMerchantPatrol(host, player);
        }
        await WaitForLogout(host);
        var roles = host.Service<RoleStore>();
        byte[] historical = WorkshopPlans(legacy, learned: false);
        roles.SaveSkillPlans(role, historical);
        byte[] shop = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(SeedLegacyMerchantShop(roles, role));
        var initial = roles.ReadRevisionVector(role);
        long stale;
        var balance = ReadMerchantBalance(host, role);
        await using (var player = await host.InWorldAsync("FieldSmith", create: false))
        {
            await BenchOffer(host, player);
            await ReconnectMerchantPlayer(host, player);
            stale = await BenchOffer(host, player);
            Assert.Equal(historical, roles.LoadSkillPlans(role));
            Assert.Equal(initial.Revision("skill_plans"), roles.ReadRevisionVector(role).Revision("skill_plans"));
            AssertShopSnapshot(roles, role, shop, initial.Revision("shop"));
            var opening = EconomySnapshotReader.Read(host.Service<AccountStore>().DatabasePath, fixture.Merchant.Economy, "auto");
            long cut = opening.Cut.CommitSequence!.Value;
            await ProveWorkshopCommit(host, player, fixture, cut, role, stale, AcceptQuest);
            Assert.Equal(1, roles.LoadProgress(role).Skills[FieldSkill]);
            Assert.Equal(1, host.Session(player).Progress!.Skills[FieldSkill]);
            AssertWorkshopPlans(legacy, roles.LoadSkillPlans(role)!);
            await AssertNpcReply(player, MerchantInteraction(Instructor(host), AcceptQuest, stale), ErrorCodes.NpcParameter);
            var next = (await DialogueAction(host, player, new(Instructor(host)))).Dialogue!;
            Assert.Equal(CrfActionKind.Craft, Assert.Single(next.Choices).Kind);
            await ProveWorkshopCommit(host, player, fixture, MerchantCut(host, fixture.Merchant), role, next.Offer, TurnInQuest);
            stale = next.Offer;
            AssertWorkshopLedger(host, fixture, opening, role);
            Assert.Equal((balance.Zeny - 20, balance.Tokens, balance.Supplies + 2, balance.TokenGoods), ReadMerchantBalance(host, role));
            Assert.Equal(2, DurableQuestReward(host, role));
            await player.SwitchRoleAsync();
        }
        await WaitForLogout(host);
        await host.RestartAsync();
        await using var returned = await host.InWorldAsync("FieldSmith", create: false);
        roles = host.Service<RoleStore>();
        Assert.Equal(1, roles.LoadProgress(role).Skills[FieldSkill]);
        AssertWorkshopPlans(legacy, roles.LoadSkillPlans(role)!);
        Assert.Equal(initial.Revision("skill_plans") + 1, roles.ReadRevisionVector(role).Revision("skill_plans"));
        await AssertNpcReply(returned, MerchantInteraction(Instructor(host), TurnInQuest, stale), ErrorCodes.NpcParameter);
        var offer = await BenchOffer(host, returned);
        var craft = await DialogueAction(host, returned, new(Instructor(host), new("make", offer)));
        Assert.Equal(CrfActionStatus.Committed, craft.Status);
        Assert.Equal((balance.Zeny - 27, balance.Tokens, balance.Supplies + 4, balance.TokenGoods), ReadMerchantBalance(host, role));
        Assert.Equal(1, DurableQuestReward(host, role));
        AssertShopSnapshot(roles, role, shop, initial.Revision("shop"));
    }

    [Fact]
    public async Task WorkshopCraftPreservesHistoricalLockedAndCartMaterials()
    {
        using var fixture = new WorkshopFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure);
        long role;
        await using (var player = await host.InWorldAsync("CartSmith"))
        {
            role = (long)player.Self!.Uuid;
            await FinishMerchantPatrol(host, player);
        }
        await WaitForLogout(host);
        var items = host.Service<ItemStore>();
        var locked = Assert.Single(items.Load(role), item => item.Entry == QuestPrize);
        locked.IsLocked = true;
        items.Update(locked);
        var cart = locked.Clone();
        cart.Guid = 0;
        cart.IsLocked = false;
        cart.Pack = 100;
        items.Insert(role, cart);
        await using var returned = await host.InWorldAsync("CartSmith", create: false);
        var view = (await DialogueAction(host, returned, new(Instructor(host)))).Dialogue!;
        Assert.Equal(CrfActionKind.TrainSkill, Assert.Single(view.Choices).Kind);
        var balance = ReadMerchantBalance(host, role);
        await AssertNpcReply(returned, MerchantInteraction(Instructor(host), TurnInQuest, view.Offer), ErrorCodes.TaskRequirements);
        Assert.Equal(balance, ReadMerchantBalance(host, role));
        var stored = items.Load(role);
        Assert.Equal((true, 3), (stored.Single(i => i.Guid == locked.Guid).IsLocked, stored.Single(i => i.Guid == locked.Guid).Stack));
        Assert.Equal((100, 3), (stored.Single(i => i.Guid == cart.Guid).Pack, stored.Single(i => i.Guid == cart.Guid).Stack));
    }

    [Theory]
    [InlineData("career")]
    [InlineData("points")]
    [InlineData("prerequisite")]
    public async Task WorkshopTrainingRequiresTheStockCareerPointsAndSkillPrerequisites(string gate)
    {
        using var fixture = new WorkshopFixture();
        var catalogue = fixture.Merchant.Compatibility;
        if (gate == "career") catalogue.Write("config/SkillTreeConfig.json", "{}");
        else if (gate == "points") catalogue.Write("config/JobLvConfig.json", """{"101":{"_iID":101,"_iSkillPoint":0,"_iMaxJobLv":3,"_iJobeExp":10000}}""");
        else
        {
            var rows = ReadTable(catalogue, "SkillConfig");
            rows["982501"]!["_kPreSkillRequired"] = JsonNode.Parse("[[9870,1]]");
            catalogue.Write("config/SkillConfig.json", rows.ToJsonString());
        }
        await using var host = await StartSyntheticAsync(fixture.Configure);
        await using var player = await host.InWorldAsync("Novice");
        await FinishMerchantPatrol(host, player);
        var role = (long)player.Self!.Uuid;
        var balance = ReadMerchantBalance(host, role);
        var view = (await DialogueAction(host, player, new(Instructor(host)))).Dialogue!;
        Assert.Equal(CrfActionKind.Craft, Assert.Single(view.Choices).Kind);
        await AssertNpcReply(player, MerchantInteraction(Instructor(host), AcceptQuest, view.Offer), ErrorCodes.TaskRequirements);
        Assert.Equal(balance, ReadMerchantBalance(host, role));
        Assert.False(host.Service<RoleStore>().LoadProgress(role).Skills.ContainsKey(FieldSkill));
    }

    [Fact]
    public async Task WorkshopCraftReplaysItsOriginalReceiptAfterLostReplyAndRestart()
    {
        using var fixture = new WorkshopFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure);
        long role, offer;
        DbPlan? submitted = null;
        EconomyPersistedReceipt receipt;
        await using (var player = await host.InWorldAsync("CraftReplay"))
        {
            role = (long)player.Self!.Uuid;
            await FinishMerchantPatrol(host, player);
            offer = await BenchOffer(host, player);
            var accounts = host.Service<AccountStore>();
            accounts.FamilyPlanSubmittedForTest = plan =>
            {
                if (plan.Label == "economy/cd13c/life-crf-craft") submitted = plan;
            };
            var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            accounts.BeforeOwnedApplyForTest = label =>
            {
                if (label != "economy/cd13c/life-crf-craft") return Task.CompletedTask;
                committed.TrySetResult();
                return release.Task;
            };
            try
            {
                long cut = MerchantCut(host, fixture.Merchant);
                int packets = player.Inbox.Snapshot().Count;
                await player.SendGameAsync(SceneService.NpcInteraction, MerchantInteraction(Instructor(host), TurnInQuest, offer));
                await committed.Task.WaitAsync(DefaultWait);
                var ledger = EconomyLedgerReader.Read(accounts.DatabasePath, fixture.Merchant.Economy, "auto", cut, MerchantCut(host, fixture.Merchant));
                receipt = Assert.IsType<EconomyPersistedReceipt>(EconomyReceiptReader.Read(accounts.DatabasePath, Assert.Single(ledger.Receipts).OperationId));
                Assert.DoesNotContain(player.Inbox.Snapshot().Skip(packets), packet => packet.IsGame(SceneService.NpcInteraction));
                await player.DropGameAsync(BotDrop.Abrupt);
            }
            finally
            {
                accounts.BeforeOwnedApplyForTest = null;
                accounts.FamilyPlanSubmittedForTest = null;
                release.TrySetResult();
            }
        }
        await host.RestartAsync();
        await using var returned = await host.InWorldAsync("CraftReplay", create: false);
        await AssertNpcReply(returned, MerchantInteraction(Instructor(host), TurnInQuest, offer), ErrorCodes.NpcParameter);
        await ReplayWorkshopCraft(host, returned, role, Assert.IsAssignableFrom<DbPlan>(submitted), receipt, fixture);
    }

    private static async Task ReplayWorkshopCraft(TestServer host, BotClient player, long role, DbPlan submitted,
        EconomyPersistedReceipt receipt, WorkshopFixture fixture)
    {
        var roles = host.Service<RoleStore>();
        var revisions = roles.ReadRevisionVector(role);
        var balance = ReadMerchantBalance(host, role);
        var ids = Assert.IsAssignableFrom<IReadOnlyList<long>>(receipt.ChildReceipts[0].GeneratedIds);
        long cut = MerchantCut(host, fixture.Merchant);
        await host.OnLoopAsync(() => host.Service<OwnerRegistry>().RunSessionAsync("test/workshop replay",
            [ReservationKey.Role(role)], host.Session(player), async () =>
            {
                var replayed = await host.Service<AccountStore>().WriteOwnedAsync<object?[]>(submitted);
                Assert.Equal(ids, Assert.IsType<long[]>(replayed[0]));
            }));
        Assert.Equal(balance, ReadMerchantBalance(host, role));
        Assert.True(submitted.IsReplay);
        Assert.Equal(cut, MerchantCut(host, fixture.Merchant));
        Assert.Equal(2, DurableQuestReward(host, role));
        foreach (string part in new[] { "inventory", "progress", "skill_plans", "shop" })
            Assert.Equal(revisions.Revision(part), roles.ReadRevisionVector(role).Revision(part));
    }

    private static async Task ProveWorkshopCommit(TestServer host, BotClient player, WorkshopFixture fixture, long cut, long role, long offer, int input)
    {
        var accounts = host.Service<AccountStore>();
        var roles = host.Service<RoleStore>();
        var revisions = roles.ReadRevisionVector(role);
        var balance = ReadMerchantBalance(host, role);
        var plans = roles.LoadSkillPlans(role);
        int material = DurableQuestReward(host, role);
        var request = MerchantInteraction(Instructor(host), input, offer);
        FixtureSql.Execute(accounts, """
            CREATE TRIGGER fail_workshop BEFORE INSERT ON economy_entry
            BEGIN SELECT RAISE(ABORT,'workshop ledger write'); END
            """);
        try
        {
            await AssertNpcReply(player, request, ErrorCodes.Unknown);
            Assert.Equal(balance, ReadMerchantBalance(host, role));
            Assert.Equal(material, DurableQuestReward(host, role));
            Assert.Equal(plans, roles.LoadSkillPlans(role));
            Assert.Equal(cut, MerchantCut(host, fixture.Merchant));
            foreach (string part in new[] { "inventory", "progress", "skill_plans" })
                Assert.Equal(revisions.Revision(part), roles.ReadRevisionVector(role).Revision(part));
        }
        finally { FixtureSql.Execute(accounts, "DROP TRIGGER fail_workshop"); }
        string? recovered = null;
        accounts.BeforeEconomyResolveForTest = id => { recovered = id; return Task.CompletedTask; };
        try
        {
            accounts.FailNextEconomyAcknowledgementForTest();
            await DialogueNotice(player, request, Bench, "Cost 1 x 3990003, 7 x 1 | Receive 2 x 3990004");
        }
        finally { accounts.BeforeEconomyResolveForTest = null; }
        Assert.NotNull(recovered);
        var receipt = EconomyReceiptReader.Read(accounts.DatabasePath, recovered);
        Assert.Equal(role, receipt?.ActorRoleId);
        Assert.EndsWith("/" + offer, receipt?.SourceKey, StringComparison.Ordinal);
    }

    private static void AssertWorkshopLedger(TestServer host, WorkshopFixture fixture, EconomySnapshot opening, long role)
    {
        var database = host.Service<AccountStore>().DatabasePath;
        var closing = EconomySnapshotReader.Read(database, fixture.Merchant.Economy, "auto");
        var ledger = EconomyLedgerReader.Read(database, fixture.Merchant.Economy, "auto", opening.Cut.CommitSequence!.Value, closing.Cut.CommitSequence!.Value);
        var reconciled = EconomyExactnessChecker.Check(opening, closing, ledger);
        Assert.DoesNotContain(reconciled.Issues, issue => issue.Kind == EconomyIssueKind.Corruption);
        Assert.All(reconciled.Assets, asset => Assert.Equal(("0", "0"), (asset.Residual, asset.LegResidual)));
        Assert.All(reconciled.Locations, location => Assert.Equal("0", location.Residual));
        Assert.True(ledger.CompleteHistory, string.Join('\n', ledger.Issues));
        Assert.Equal(2, ledger.Receipts.Count);
        Assert.Equal(2, ledger.Receipts.Select(r => r.OperationId).Distinct().Count());
        Assert.Equal(2, ledger.Receipts.Select(r => Assert.Single(r.SourceKeys!)).Distinct().Count());
        Assert.All(ledger.Receipts, r => Assert.Equal(role, r.ActorRoleId));
        Assert.Single(ledger.Receipts, r => r.CommandKind == "cd13c/skill-crf-train");
        Assert.Single(ledger.Receipts, r => r.CommandKind == "cd13c/life-crf-craft");
        long Delta(EconomyAsset asset) => ledger.Legs.Where(leg => leg.Asset == asset).Sum(leg => leg.Delta);
        Assert.Equal(-20, Delta(new(EconomyAssetKind.Currency, 1)));
        Assert.Equal(-1, Delta(new(EconomyAssetKind.Item, QuestPrize)));
        Assert.Equal(2, Delta(new(EconomyAssetKind.Item, SupplyItem)));
    }

    private static byte[] WorkshopPlans(bool legacy, bool learned)
    {
        if (legacy)
        {
            var raw = JsonNode.Parse("""{"Current":0,"Unknown":97,"Plans":[{"Name":"Field","Genre":4,"Levels":{}},{"Name":"Reserve","Queue":{"1":874}}]}""")!;
            if (learned) { raw["Plans"]![0]!["Levels"]!["9825"] = 1; raw["Plans"]![0]!["Genre"] = 0; }
            return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(raw);
        }
        var active = new SkillPlan { IsUnlock = true, Name = "Field", SkillGenre = learned ? 0 : 4 };
        active.SkillPoints[77] = 42;
        if (learned)
        {
            active.SkillAssigns[FieldSkill] = new SkillData { SkillId = FieldSkill, SkillLevel = 1 };
            active.SkillPoints[1] = 0;
        }
        return new DBSkillData { SkillAssignPlans = { active, new SkillPlan { Name = "Reserve" } }, SkillList = { 987654 }, MaxPlanCount = 2 }.ToByteArray();
    }

    private static void AssertWorkshopPlans(bool legacy, byte[] actual)
    {
        var expected = WorkshopPlans(legacy, learned: true);
        if (legacy) Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)));
        else Assert.Equal(DBSkillData.Parser.ParseFrom(expected), DBSkillData.Parser.ParseFrom(actual));
    }

    [Theory]
    [InlineData("\"schemaVersion\": 6", "\"schemaVersion\": 5", "schema 6")]
    [InlineData("982501", "982599", ".skillRowId")]
    [InlineData("3990004", "3990003", "distinct bag output")]
    [InlineData("3990003", "1", "distinct catalogue")]
    [InlineData("\"count\": 13", "\"count\": 0", ".cost")]
    public async Task WorkshopCatalogueRejectsInvalidRecipesAndRanks(string from, string to, string diagnostic)
    {
        using var fixture = new WorkshopFixture();
        string json = File.ReadAllText(fixture.Manifest);
        File.WriteAllText(fixture.Manifest, json.Replace(from, to, StringComparison.Ordinal));
        await AssertMultiPackRefused(fixture.Configure, diagnostic, fixture.Manifest);
    }

    private sealed class WorkshopFixture : IDisposable
    {
        public MerchantFixture Merchant { get; } = new();
        private readonly string _directory = Directory.CreateTempSubdirectory("ro3emu-workshop-").FullName;
        public string Manifest => Path.Combine(_directory, "manifest.json");

        public WorkshopFixture()
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ContentPacks", Workshop, "manifest.json"), Manifest);
            var data = Merchant.Compatibility;
            var skills = ReadTable(data, "SkillConfig");
            skills["982501"] = JsonNode.Parse("""{"_iID":982501,"_iSkillID":9825,"_iLevel":1,"_iMaxLevel":1,"_iBasicType":0}""");
            data.Write("config/SkillConfig.json", skills.ToJsonString());
            data.Write("config/JobConfig.json", """{"1000":{"_iID":1000,"_iJobRank":1,"_kSkillNormalID":[1000001]}}""");
            data.Write("config/JobLvConfig.json", """{"101":{"_iID":101,"_iMaxJobLv":3,"_iJobeExp":10000,"_iSkillPoint":1}}""");
            data.Write("config/SkillTreeConfig.json", """{"1":{"_iID":1,"_iJob":1000,"_iY":1,"_iX1":9825}}""");
        }

        public void Configure(ServerOptions options)
        {
            Merchant.Configure(options);
            options.CrfContentPackDirs = [.. options.CrfContentPackDirs, _directory];
        }

        public void Dispose()
        {
            Merchant.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
