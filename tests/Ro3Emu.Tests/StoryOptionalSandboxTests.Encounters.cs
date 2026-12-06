using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    private const string CrossingWatch = "crossing-watch", Alarm = "sound-the-alarm";
    private const string WatchBrief = "Can you hold the crossing until help arrives?";
    private const string WatchStarted = "The watch has begun.";
    private const string WatchReward = EconomyMutation.CrfEncounterReward;

    [Fact]
    public async Task EncounterActivatesByDialogueAndClockOncePerPublicLine()
    {
        using var fixture = new EncounterFixture();
        var clock = CreateFakeClock(new DateTimeOffset(2026, 10, 8, 11, 59, 59, TimeSpan.Zero));
        await using var host = await StartSyntheticAsync(fixture.Configure, clock);
        await using var leader = await host.InWorldAsync("WatchLeader");
        await using var neighbor = await host.InWorldAsync("WatchNeighbor");
        await using var novice = await host.InWorldAsync("WatchNovice");
        await ComeOfLevel(host, leader);
        await ComeOfLevel(host, neighbor);
        long npc = WatchNpc(host);
        Assert.Equal(0, await DialogueNotice(leader, MerchantInteraction(npc, TrailInput), WatchBrief));
        await host.AdvanceAsync(TimeSpan.FromSeconds(1));
        var offer = await WatchOffer(host, leader);
        var choice = Assert.Single(offer.Choices);
        Assert.Equal((CrfActionKind.StartEncounter, new CrfContentId(CrossingWatch, "watch")), (choice.Kind, choice.Encounter));
        Assert.Equal(0, await DialogueNotice(novice, MerchantInteraction(npc, TrailInput), WatchBrief));
        var select = MerchantInteraction(npc, AcceptQuest, offer.Offer);
        await AssertNpcReply(novice, select, ErrorCodes.NpcParameter);
        await MoveWatchLine(host, neighbor, create: true);

        await DialogueNotice(leader, select, WatchStarted);
        await AssertNpcReply(leader, select, ErrorCodes.NpcParameter);
        var one = host.Session(leader).RuntimeMap;
        var two = host.Session(neighbor).RuntimeMap;
        Assert.NotEqual(one, two);
        var original = await WatchUnits(host, one, 4);
        Assert.Equal(4, original.Select(unit => unit.Home).Distinct().Count());
        Assert.Empty(await WatchUnits(host, two, 0));
        await AssertOutsideLineHit(host, neighbor, original[0]);

        await host.AdvanceAsync(TimeSpan.FromSeconds(31));
        var scheduled = await WatchUnits(host, two, 4);
        Assert.Equal(original.Select(m => m.Uid), (await WatchUnits(host, one, 4)).Select(m => m.Uid));
        Assert.All(scheduled, m => Assert.DoesNotContain(original, first => first.Uid == m.Uid));
        Assert.Empty((await WatchOffer(host, neighbor)).Choices);
        await MoveWatchLine(host, neighbor, create: false);
        await host.OnLoopAsync(() => host.Service<PublicLineManager>().RetireEmptyAsync());
        Assert.DoesNotContain(host.Service<PublicLineManager>().Snapshot(Field), line => line.Map == two);
        Assert.Empty(await WatchUnits(host, two, 0));

        await host.AdvanceAsync(TimeSpan.FromSeconds(15));
        Assert.Empty(await WatchUnits(host, one, 0));
        Assert.Empty((await WatchOffer(host, leader)).Choices);
        await AssertOutsideLineHit(host, leader, original[0]); // previously visible, now expired
        AssertStockFieldMonster(host, one);
        Assert.Equal(0, WatchSupply(host, (long)leader.Self!.Uuid));
    }

    [Fact]
    public async Task EncounterProgressAndRewardsFollowAuthoritativeKillsAndReconcileOnce()
    {
        using var fixture = new EncounterFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("WatchFighter");
        await using var novice = await host.InWorldAsync("Ineligible");
        await ComeOfLevel(host, player);
        long role = (long)player.Self!.Uuid;
        var open = AuthoredRequest(host, DialogueQuest, TrailInput, 0);
        long accept = await DialogueNotice(player, open, "Can you take the crossing patrol?");
        await DialogueNotice(player, AuthoredRequest(host, DialogueQuest, AcceptQuest, accept), "Clear one patrol at the crossing.");

        var stock = AssertStockFieldMonster(host, host.Session(player).RuntimeMap);
        await KillWatchTarget(host, player, stock); // same template, ordinary EXP and drops
        var prior = WatchRoleState(host, role);
        var opening = ReadWatchEconomy(host, fixture);
        var run = await TriggerWatch(host, player);
        await KillWatchTarget(host, novice, run[0]);
        Assert.Equal(0, WatchSupply(host, (long)novice.Self!.Uuid));
        await KillWatchTarget(host, player, run[1]);
        Assert.Equal(0, WatchSupply(host, role));
        await KillWatchTarget(host, player, run[2]);
        Assert.Equal(3, WatchSupply(host, role));
        await KillWatchTarget(host, player, run[3]);
        await host.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Empty(await WatchUnits(host, host.Session(player).RuntimeMap, 0));
        Assert.Empty((await WatchOffer(host, player)).Choices);
        Assert.Equal(0, (await GeneralBook(host, role))[DialogueQuest].Objectives!["patrol"].Kills);
        Assert.Equal(prior, WatchRoleState(host, role));
        AssertWatchLedger(host, fixture, opening, role);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncounterRestartKeepsCommittedRewardsAndInterruptsUnfinishedWindows(bool committed)
    {
        using var fixture = new EncounterFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        long role;
        EconomySnapshot opening;
        (DbPlan Plan, EconomyPersistedReceipt Receipt)? settlement = null;
        await using (var player = await host.InWorldAsync("WatchRecovery"))
        {
            await ComeOfLevel(host, player);
            role = (long)player.Self!.Uuid;
            opening = ReadWatchEconomy(host, fixture);
            var run = await TriggerWatch(host, player);
            await KillWatchTarget(host, player, run[0]);
            if (committed) settlement = await InterruptWatchPublication(host, player, run[1], fixture, opening);
            else await RollBackWatchReward(host, player, run[1]);
        }

        await host.RestartAsync();
        var restart = ReadWatchEconomy(host, fixture);
        Assert.Equal(settlement?.Receipt.CommitSequence ?? opening.Cut.CommitSequence, restart.Cut.CommitSequence);
        await using var returned = await host.InWorldAsync("WatchRecovery", create: false);
        var relog = AssertCertifiedHistory(host, fixture.Merchant.Economy, restart);
        Assert.Equal(CharacterFamilyEconomy.EquipmentMigrationKind, Assert.Single(relog.Receipts).CommandKind);
        var map = host.Session(returned).RuntimeMap;
        Assert.Equal(committed ? 3 : 0, WatchSupply(host, role));
        Assert.Empty((await WatchOffer(host, returned)).Choices);
        await host.AdvanceAsync(TimeSpan.FromSeconds(31));
        Assert.Empty(await WatchUnits(host, map, 0));
        if (settlement is { } paid)
        {
            string database = host.Service<AccountStore>().DatabasePath;
            var receipt = Assert.IsType<EconomyPersistedReceipt>(EconomyReceiptReader.Read(database, paid.Receipt.OperationId));
            Assert.Equal(paid.Receipt.SourceKey, receipt.SourceKey);
            Assert.Equal(paid.Receipt.Outcome, receipt.Outcome);
            Assert.Equal(restart.Cut.CommitSequence, receipt.CommitSequence);
            await ReplayWatchReward(host, returned, role, paid.Plan, receipt);
        }
        Assert.Equal(relog.ThroughInclusive, ReadWatchEconomy(host, fixture).Cut.CommitSequence);

        host.FakeClock!.Advance(TimeSpan.FromDays(1));
        await host.AdvanceAsync(TimeSpan.FromSeconds(1));
        await WatchUnits(host, map, 4); // the new game day can open the same authored encounter
    }

    [Fact]
    public async Task EncounterConcurrentStartsShareOneWaveAndEachBeneficiarySettles()
    {
        using var fixture = new EncounterFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var first = await host.InWorldAsync("WatchFirst");
        await using var second = await host.InWorldAsync("WatchSecond");
        await ComeOfLevel(host, first);
        await ComeOfLevel(host, second);
        long npc = WatchNpc(host);
        long firstOffer = (await WatchOffer(host, first)).Offer, secondOffer = (await WatchOffer(host, second)).Offer;
        var results = await Task.WhenAll(DialogueAction(host, first, new(npc, new(Alarm, firstOffer))),
            DialogueAction(host, second, new(npc, new(Alarm, secondOffer))));
        Assert.Single(results, result => result.Status == CrfActionStatus.Committed);
        Assert.Equal(ErrorCodes.TaskRequirements, Assert.Single(results, result => result.Status == CrfActionStatus.Refused).Error);

        var map = host.Session(first).RuntimeMap;
        var run = await WatchUnits(host, map, 4);
        for (int i = 0; i < run.Length; i++)
            await KillWatchTarget(host, i % 2 == 0 ? first : second, run[i]);
        Assert.Equal(3, WatchSupply(host, (long)first.Self!.Uuid));
        Assert.Equal(3, WatchSupply(host, (long)second.Self!.Uuid));
        await host.AdvanceAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(await WatchUnits(host, map, 0));
    }

    [Theory]
    [InlineData("\"population\": 4", "\"population\": 6", ".population")]
    [InlineData("\"opensAt\": \"12:00\"", "\"opensAt\": \"04:59\"", "within a game day")]
    [InlineData("\"killsPerReward\": 2", "\"killsPerReward\": 5", "killsPerReward")]
    [InlineData("\"encounterId\": \"watch\"", "\"encounterId\": \"absent\"", ".encounterId")]
    [InlineData("\"itemId\": 3990004", "\"itemId\": 42", ".reward.itemId")]
    public async Task EncounterCatalogueRefusesInvalidAuthoring(string from, string to, string diagnostic)
    {
        using var fixture = new EncounterFixture();
        string json = File.ReadAllText(fixture.Manifest);
        File.WriteAllText(fixture.Manifest, json.Replace(from, to, StringComparison.Ordinal));
        await AssertMultiPackRefused(fixture.Configure, diagnostic, fixture.Manifest);
    }

    private static async Task RollBackWatchReward(TestServer host, BotClient player, MonsterUnit target)
    {
        var accounts = host.Service<AccountStore>();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accounts.BeforeCommitForTest = label =>
        {
            if (label != "economy/" + WatchReward) return;
            failed.TrySetResult();
            throw new IOException("Refuse the encounter reward before commit.");
        };
        try
        {
            await host.AdvanceAsync(TimeSpan.FromSeconds(2));
            await AttackThroughRoute(host, player, target);
            await host.AdvanceAsync(TimeSpan.FromSeconds(2));
            await failed.Task.WaitAsync(DefaultWait);
            await host.UntilAsync(() => target.Hp == target.Template.MaxHp, "reward rollback restored the lethal hit");
            Assert.Equal(0, WatchSupply(host, (long)player.Self!.Uuid));
        }
        finally { accounts.BeforeCommitForTest = null; }
    }

    private static async Task<(DbPlan, EconomyPersistedReceipt)> InterruptWatchPublication(TestServer host, BotClient player,
        MonsterUnit target, EncounterFixture fixture, EconomySnapshot opening)
    {
        var accounts = host.Service<AccountStore>();
        DbPlan? submitted = null;
        accounts.OwnedPlanSubmittedForTest = plan =>
        {
            if (plan.Label == "economy/" + WatchReward) submitted = plan;
        };
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accounts.BeforeOwnedApplyForTest = label =>
        {
            if (label != "economy/" + WatchReward) return Task.CompletedTask;
            committed.TrySetResult();
            return release.Task;
        };
        try
        {
            await host.AdvanceAsync(TimeSpan.FromSeconds(2));
            await AttackThroughRoute(host, player, target);
            await host.AdvanceAsync(TimeSpan.FromSeconds(2));
            await committed.Task.WaitAsync(DefaultWait);
            long role = (long)player.Self!.Uuid;
            Assert.Equal(3, WatchSupply(host, role));
            var receipt = AssertWatchLedger(host, fixture, opening, role);
            await player.DropGameAsync(BotDrop.Abrupt);
            return (Assert.IsAssignableFrom<DbPlan>(submitted), receipt);
        }
        finally
        {
            accounts.BeforeOwnedApplyForTest = null;
            accounts.OwnedPlanSubmittedForTest = null;
            release.TrySetResult();
        }
    }

    private static async Task ReplayWatchReward(TestServer host, BotClient player, long role, DbPlan plan, EconomyPersistedReceipt receipt)
    {
        var roles = host.Service<RoleStore>();
        long inventoryRevision = roles.ReadRevisionVector(role).Revision("inventory");
        var ids = Assert.IsAssignableFrom<IReadOnlyList<long>>(receipt.ChildReceipts[0].GeneratedIds);
        var supply = Assert.Single(host.Service<ItemStore>().Load(role), item => item.Entry == SupplyItem);
        Assert.Contains(supply.Guid, ids);
        await host.OnLoopAsync(() => host.Service<OwnerRegistry>().RunSessionAsync("test/watch reward replay",
            [ReservationKey.Role(role)], host.Session(player), async () =>
            {
                var replayed = await host.Service<AccountStore>().WriteOwnedAsync<object?[]>(plan);
                Assert.Equal(ids, Assert.IsType<long[]>(replayed[0]));
            }));
        Assert.True(plan.IsReplay);
        Assert.Equal(inventoryRevision, roles.ReadRevisionVector(role).Revision("inventory"));
        Assert.Equal(3, WatchSupply(host, role));
    }

    private static async Task MoveWatchLine(TestServer host, BotClient player, bool create)
    {
        var session = host.Session(player);
        await host.OnLoopAsync(async () => Assert.True(await host.Service<SceneService>()
            .EnterSceneAsync(session, Field, lineNumber: create ? 0 : 1, createLine: create)));
        await NextAsync(player, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser, response => response.Result == 0);
        await player.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = Field });
        await host.UntilAsync(() => !session.SceneLoading && (create ? session.LineNumber > 1 : session.LineNumber == 1), "crossing line loaded");
    }

    private static async Task AssertOutsideLineHit(TestServer host, BotClient player, MonsterUnit monster)
    {
        long health = monster.Hp;
        await player.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = Attack, TargetId = monster.Uid });
        var refusal = await NextAsync(player, CombatService.UseSkill, CastSkillRsp.Parser);
        Assert.NotEqual(0, refusal.Result);
        Assert.Equal(health, monster.Hp);
    }

    private static long WatchNpc(TestServer host) =>
        Assert.Single(PackNpcs(host), npc => npc.Id == new CrfContentId(CrossingWatch, "watch-captain")).Uid;

    private static async Task<CrfDialogueView> WatchOffer(TestServer host, BotClient player) =>
        Assert.IsType<CrfDialogueView>((await DialogueAction(host, player, new(WatchNpc(host)))).Dialogue);

    private static async Task<MonsterUnit[]> TriggerWatch(TestServer host, BotClient player)
    {
        var offer = await WatchOffer(host, player);
        var started = await DialogueAction(host, player, new(WatchNpc(host), new(Alarm, offer.Offer)));
        Assert.Equal(CrfActionStatus.Committed, started.Status);
        return await WatchUnits(host, host.Session(player).RuntimeMap, 4);
    }

    private static async Task<MonsterUnit[]> WatchUnits(TestServer host, RuntimeMapKey map, int count)
    {
        MonsterUnit[] units = [];
        await host.UntilAsync(() => (units = [.. host.Service<World>().AllUnits().OfType<MonsterUnit>()
            .Where(m => m.RuntimeMap == map && m.CrfEncounter != null).OrderBy(m => m.Uid)]).Length == count, $"line {map.Id} has {count} watch monsters");
        return units;
    }

    private static async Task KillWatchTarget(TestServer host, BotClient player, MonsterUnit target)
    {
        await AttackThroughRoute(host, player, target);
        await host.AdvanceAsync(TimeSpan.FromSeconds(2));
        await host.UntilAsync(() => target.Dead, "the watch target died after the authoritative hit");
    }

    private static MonsterUnit AssertStockFieldMonster(TestServer host, RuntimeMapKey map) =>
        Assert.Single(host.Service<World>().AllUnits().OfType<MonsterUnit>(),
            m => m.RuntimeMap == map && m.Template.NpcId == Monster && m.CrfEncounter == null && m.Group.CrfOwner == null);

    private static (string? Tasks, long TaskRevision, int Level) WatchRoleState(TestServer host, long role)
    {
        var roles = host.Service<RoleStore>();
        return (roles.LoadTasks(role) is { } bytes ? Convert.ToHexString(bytes) : null, roles.ReadRevisionVector(role).Revision("tasks"), roles.LoadProgress(role).Level);
    }

    private static int WatchSupply(TestServer host, long role) =>
        host.Service<ItemStore>().Load(role).Where(item => item.Entry == SupplyItem).Sum(item => item.Stack);

    private static EconomySnapshot ReadWatchEconomy(TestServer host, EncounterFixture fixture) =>
        EconomySnapshotReader.Read(host.Service<AccountStore>().DatabasePath, fixture.Merchant.Economy, "auto");

    private static EconomyPersistedReceipt AssertWatchLedger(TestServer host, EncounterFixture fixture, EconomySnapshot opening, long role)
    {
        var closing = ReadWatchEconomy(host, fixture);
        var ledger = EconomyLedgerReader.Read(host.Service<AccountStore>().DatabasePath, fixture.Merchant.Economy,
            "auto", opening.Cut.CommitSequence!.Value, closing.Cut.CommitSequence!.Value);
        var checkedLedger = EconomyExactnessChecker.Check(opening, closing, ledger);
        Assert.DoesNotContain(checkedLedger.Issues, issue => issue.Kind == EconomyIssueKind.Corruption);
        Assert.All(checkedLedger.Assets, asset => Assert.Equal(("0", "0"), (asset.Residual, asset.LegResidual)));
        Assert.All(checkedLedger.Locations, location => Assert.Equal("0", location.Residual));
        Assert.True(ledger.CompleteHistory, string.Join('\n', ledger.Issues));
        var receipt = Assert.Single(ledger.Receipts);
        Assert.Equal((WatchReward, role), (receipt.CommandKind, receipt.ActorRoleId));
        Assert.Single(receipt.SourceKeys!);
        var leg = Assert.Single(ledger.Legs);
        Assert.Equal((new EconomyAsset(EconomyAssetKind.Item, SupplyItem), EconomyReason.ActivityReward, 3L), (leg.Asset, leg.Reason, leg.Delta));
        return Assert.IsType<EconomyPersistedReceipt>(EconomyReceiptReader.Read(host.Service<AccountStore>().DatabasePath, receipt.OperationId));
    }

    private sealed class EncounterFixture : IDisposable
    {
        internal MerchantFixture Merchant { get; } = new();
        private readonly string _directory = Directory.CreateTempSubdirectory("ro3emu-watch-").FullName;
        internal string Manifest => Path.Combine(_directory, "manifest.json");

        internal EncounterFixture()
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ContentPacks", CrossingWatch, "manifest.json"), Manifest);
            var maps = ReadTable(Merchant.Compatibility, "MapConfig");
            maps["10112"]!["_iAllowCreateLine"] = 1;
            Merchant.Compatibility.Write("config/MapConfig.json", maps.ToJsonString());
        }

        internal void Configure(ServerOptions options)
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
