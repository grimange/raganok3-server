using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    private const string CrossingKeep = "crossing-keep";
    private const string KeepBrief = "Bring your party to clear the gate and defeat the Crossing Keep boss.";

    [Fact]
    public async Task CooperativeDungeonSharesBossAndSettlesTwoRolesInIsolation()
    {
        using var fixture = new DungeonFixture(CrossingKeep);
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var leader = await host.InWorldAsync("KeepLeader");
        await using var partner = await host.InWorldAsync("KeepPartner");
        await using var rival = await host.InWorldAsync("KeepRival");
        await using var scout = await host.InWorldAsync("KeepScout");
        var outside = host.Session(leader).RuntimeMap;
        foreach (var player in new[] { leader, partner, rival }) await ComeOfLevel(host, player);
        await SelectKeep(host, leader, ErrorCodes.TaskRequirements); // no party
        long firstTeam = await FormKeepParty(leader, partner);
        await SelectKeep(host, partner, ErrorCodes.NoPermission);
        await FormKeepParty(rival, scout);
        await SelectKeep(host, rival, ErrorCodes.TaskRequirements); // ineligible follower
        await ComeOfLevel(host, scout);
        await WalkAt(host, partner, 15);
        await SelectKeep(host, leader, ErrorCodes.TaskRequirements);
        await WalkAt(host, leader, 12);
        await WalkAt(host, partner, 11);
        var leaderPoint = host.Session(leader).Position.Clone();
        var partnerPoint = host.Session(partner).Position.Clone();
        var opening = CellarEconomy(host, fixture);

        var first = await EnterKeep(host, leader, partner);
        Assert.Equal(first.Map, host.Session(partner).RuntimeMap);
        Assert.Equal(firstTeam, host.Service<TeamService>().TeamOf(KeepRole(partner)).TeamId);
        var second = await EnterKeep(host, rival, scout);
        Assert.NotEqual(first.Map, second.Map);
        await AssertOutsideLineHit(host, rival, Assert.Single(first.Wave));
        var boss = await OpenKeepGate(host, partner, first);
        Assert.Equal(0, WatchSupply(host, KeepRole(partner)));
        Assert.Equal(0, second.WaveIndex);
        await DefeatKeepBoss(host, leader, first, boss);
        await AssertKeepReturn(host, first, outside, leader, partner);
        Assert.Equal(leaderPoint, host.Session(leader).Position);
        Assert.Equal(partnerPoint, host.Session(partner).Position);
        await host.UntilAsync(() => WatchSupply(host, KeepRole(leader)) == 3 && WatchSupply(host, KeepRole(partner)) == 3,
            "both eligible roles received their individual clear");
        Assert.False(Assert.Single(second.Wave).Dead);
        await host.AdvanceAsync(TimeSpan.FromSeconds(46));
        await AssertKeepReturn(host, second, outside, rival, scout);
        Assert.False(second.ClearCommitted);
        Assert.Equal(0, WatchSupply(host, KeepRole(rival)));
        Assert.Equal(0, WatchSupply(host, KeepRole(scout)));
        AssertKeepLedger(host, fixture, opening, first.Room.Id, KeepRole(leader), KeepRole(partner));
        AssertStockFieldMonster(host, outside);
    }

    [Theory]
    [InlineData("revived")]
    [InlineData("dead")]
    [InlineData("wipe")]
    public async Task CooperativeDungeonDistinguishesIndividualDefeatFromPartyWipe(string state)
    {
        using var fixture = new DungeonFixture(CrossingKeep);
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var leader = await host.InWorldAsync("KeepDefender");
        await using var partner = await host.InWorldAsync("KeepBearer");
        var outside = host.Session(leader).RuntimeMap;
        await PrepareKeepParty(host, leader, partner);
        var run = await EnterKeep(host, leader, partner);
        var boss = await OpenKeepGate(host, leader, run);
        var combat = host.Service<CombatService>();
        await host.OnLoopAsync(() => combat.EnvironmentDamageAsync(host.Session(partner), long.MaxValue));
        Assert.True(host.Session(partner).Dead);
        Assert.False(run.Closing);
        if (state == "wipe")
        {
            await host.OnLoopAsync(() => combat.EnvironmentDamageAsync(host.Session(leader), long.MaxValue));
            Assert.True(run.Closing);
            Assert.True(boss.EncounterUnavailable);
            await ReviveInCellar(host, partner);
            Assert.True(run.Closing);
        }
        else
        {
            if (state == "revived") await ReviveInCellar(host, partner);
            await DefeatKeepBoss(host, leader, run, boss);
        }
        await AssertKeepReturn(host, run, outside, leader, partner);
        Assert.False(host.Session(partner).Dead);
        Assert.Equal(state != "wipe", run.ClearCommitted);
        Assert.Equal(state == "wipe" ? 0 : 3, WatchSupply(host, KeepRole(leader)));
        Assert.Equal(state == "revived" ? 3 : 0, WatchSupply(host, KeepRole(partner)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CooperativeDungeonDepartureOrDisconnectExcludesOnlyThatRole(bool disconnect)
    {
        using var fixture = new DungeonFixture(CrossingKeep);
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var leader = await host.InWorldAsync("KeepStayer");
        await using var partner = await host.InWorldAsync("KeepLeaver");
        var outside = host.Session(leader).RuntimeMap;
        await PrepareKeepParty(host, leader, partner);
        await WalkAt(host, partner, 12);
        var point = host.Session(partner).Position.Clone();
        var run = await EnterKeep(host, leader, partner);
        var departed = host.Session(partner);
        var boss = await OpenKeepGate(host, leader, run);
        if (disconnect)
        {
            await partner.DropGameAsync(BotDrop.Abrupt);
            await host.UntilAsync(() => !run.IsMember(departed), "the dropped connection lost its seat");
            await using var fresh = await host.InWorldAsync("KeepLeaver", create: false);
            Assert.Equal(outside, host.Session(fresh).RuntimeMap);
            Assert.Equal(point, host.Session(fresh).Position);
            Assert.False(run.IsMember(host.Session(fresh)));
            await AssertOutsideLineHit(host, fresh, boss);
        }
        else
        {
            await partner.SendGameAsync(DungeonService.Leave, new LeaveDungeonReq());
            Assert.Equal(0, (await NextAsync(partner, DungeonService.Leave, LeaveDungeonRsp.Parser)).Result);
            Assert.False(run.IsMember(departed));
            await host.AdvanceAsync(TimeSpan.FromMilliseconds(200));
            await LoadCellarScene(host, partner, packet => packet.SceneID == outside.WorldScene);
            Assert.Equal(point, host.Session(partner).Position);
            await AssertOutsideLineHit(host, partner, boss);
        }
        Assert.True(run.IsLive);
        await DefeatKeepBoss(host, leader, run, boss);
        await AssertKeepReturn(host, run, outside, leader);
        Assert.Equal(3, WatchSupply(host, KeepRole(leader)));
        Assert.Equal(0, WatchSupply(host, KeepRole(partner)));
    }

    [Fact]
    public async Task CooperativeDungeonRollsBackAtomicClearAndRecoversPersonalDeliveryAfterRestart()
    {
        using var fixture = new DungeonFixture(CrossingKeep);
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var leader = await host.InWorldAsync("KeepWinner");
        await using var partner = await host.InWorldAsync("KeepUnpaid");
        await PrepareKeepParty(host, leader, partner);
        await WalkAt(host, partner, 12);
        var outside = host.Session(partner).RuntimeMap;
        var point = host.Session(partner).Position.Clone();
        long leaderId = KeepRole(leader), partnerId = KeepRole(partner);
        var opening = CellarEconomy(host, fixture);
        var run = await EnterKeep(host, leader, partner);
        var boss = await OpenKeepGate(host, leader, run);
        var accounts = host.Service<AccountStore>();
        var obligations = host.Service<DungeonObligationStore>();
        InstallKeepRewardFault(accounts, partnerId, delivery: false);
        await RefuseKeepBossClear(host, leader, run, boss);
        Assert.True(run.IsLive && !run.ClearCommitted && !boss.Dead);
        Assert.Empty(obligations.FrozenRoom(run.Room.Id));
        Assert.Equal(opening.Cut.CommitSequence, CellarEconomy(host, fixture).Cut.CommitSequence);
        FixtureSql.Execute(accounts, "DROP TRIGGER refuse_keep_reward;");

        InstallKeepRewardFault(accounts, partnerId, delivery: true);
        await DefeatKeepBoss(host, partner, run, boss);
        await AssertKeepReturn(host, run, outside, leader, partner);
        await AssertOutsideLineHit(host, leader, boss); // Repeat the terminal actor request after removal.
        Assert.Equal(3, WatchSupply(host, leaderId));
        Assert.Equal(0, WatchSupply(host, partnerId));
        Assert.Equal(partnerId, Assert.Single(obligations.PendingRoom(run.Room.Id)).RoleId);
        var pending = Assert.Single(CellarEconomy(host, fixture).Holdings, entry =>
            entry.Asset.Id == SupplyItem && entry.Location.Compartment == EconomyCompartment.Pending);
        Assert.Equal(3, pending.Quantity);

        await host.RestartAsync();
        var recoveredAccounts = host.Service<AccountStore>();
        FixtureSql.Execute(recoveredAccounts, "DROP TRIGGER refuse_keep_reward;");
        int deliveryCommits = 0;
        recoveredAccounts.AfterWriterCommitForTest = label =>
        {
            if (label == "economy/" + EconomyMutation.CrfPartyDungeonReward && Interlocked.Increment(ref deliveryCommits) == 1)
                throw new IOException("Lost the cooperative reward commit acknowledgement.");
        };
        await using var returned = await host.InWorldAsync("KeepUnpaid", create: false);
        Assert.Equal(outside, host.Session(returned).RuntimeMap);
        Assert.Equal(point, host.Session(returned).Position);
        await host.UntilAsync(() => WatchSupply(host, partnerId) == 3, "login recovered the pending personal delivery");
        await AssertOutsideLineHit(host, returned, boss);
        Assert.Null(host.Service<InstanceService>().Find(run.Room.Id));
        Assert.Empty(host.Service<DungeonObligationStore>().PendingRoom(run.Room.Id));
        AssertKeepLedger(host, fixture, opening, run.Room.Id, leaderId, partnerId);
        Assert.Equal(1, Volatile.Read(ref deliveryCommits));
    }

    [Fact]
    public async Task CooperativeDungeonRestartAbandonsUnfinishedRoomAndRestoresBothEntryPoints()
    {
        using var fixture = new DungeonFixture(CrossingKeep);
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var leader = await host.InWorldAsync("KeepRestartA");
        await using var partner = await host.InWorldAsync("KeepRestartB");
        await PrepareKeepParty(host, leader, partner);
        await WalkAt(host, leader, 11);
        await WalkAt(host, partner, 12);
        var outside = host.Session(leader).RuntimeMap;
        var leaderPoint = host.Session(leader).Position.Clone();
        var partnerPoint = host.Session(partner).Position.Clone();
        var run = await EnterKeep(host, leader, partner);
        await OpenKeepGate(host, partner, run);
        await host.RestartAsync();
        await using var first = await host.InWorldAsync("KeepRestartA", create: false);
        await using var second = await host.InWorldAsync("KeepRestartB", create: false);
        Assert.Equal(outside, host.Session(first).RuntimeMap);
        Assert.Equal(outside, host.Session(second).RuntimeMap);
        Assert.Equal(leaderPoint, host.Session(first).Position);
        Assert.Equal(partnerPoint, host.Session(second).Position);
        Assert.Empty(host.Service<DungeonObligationStore>().FrozenRoom(run.Room.Id));
        Assert.Null(host.Service<InstanceService>().Find(run.Room.Id));
        Assert.Equal(0, WatchSupply(host, KeepRole(first)));
        Assert.Equal(0, WatchSupply(host, KeepRole(second)));
        await FormKeepParty(first, second);
        Assert.True((await EnterKeep(host, first, second)).Room.Id > run.Room.Id);
    }

    [Theory]
    [InlineData("\"partySize\": 2", "\"partySize\": 3", ".partySize")]
    [InlineData("\"defeatBoss\"", "\"defeatAllWaves\"", ".completion")]
    [InlineData("16320002", "16320099", ".waves[1].monsterTemplateId")]
    public async Task CooperativeDungeonRejectsInvalidBossAuthoring(string from, string to, string field)
    {
        using var fixture = new DungeonFixture(CrossingKeep);
        fixture.Replace(from, to);
        await using var host = CreateSyntheticUnstarted(fixture.Configure);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(host.StartAsync);
        Assert.Contains(field, error.Message, StringComparison.Ordinal);
    }

    private static long KeepRole(BotClient player) => (long)player.Self!.Uuid;

    private static async Task<long> FormKeepParty(BotClient leader, BotClient partner)
    {
        await leader.SendGameAsync(TeamService.TeamCreate, new TeamCreateReq { TeamType = TeamType.Five, TargetId = 1001 });
        var team = await NextAsync(leader, TeamService.TeamCreate, TeamCreateResp.Parser);
        Assert.Equal(0, team.Result);
        await leader.SendGameAsync(TeamService.TeamInvite, new InviteIntoTeamReq { Guid = KeepRole(partner) });
        var invite = await NextAsync(partner, TeamService.TeamNotifyInvitee, NotifyInvitee.Parser);
        await partner.SendGameAsync(TeamService.TeamInviteeResp, new InviteeResp
        {
            TeamId = team.TeamId, IsAgree = true, InviteGuid = invite.InviteGuid
        });
        Assert.Equal(0, (await NextAsync(partner, TeamService.TeamInviteeResp, InviteeRespResp.Parser)).Result);
        return team.TeamId;
    }

    private static async Task PrepareKeepParty(TestServer host, BotClient leader, BotClient partner)
    {
        await ComeOfLevel(host, leader);
        await ComeOfLevel(host, partner);
        await FormKeepParty(leader, partner);
    }

    private static async Task SelectKeep(TestServer host, BotClient leader, int result = 0)
    {
        long npc = Assert.Single(PackNpcs(host), n => n.Id == new CrfContentId(CrossingKeep, "keep-warden")).Uid;
        long offer = await DialogueNotice(leader, MerchantInteraction(npc, TrailInput), KeepBrief);
        Assert.True(offer > 0);
        await AssertNpcReply(leader, MerchantInteraction(npc, AcceptQuest, offer), result);
    }

    private static async Task<CrfDungeonRun> EnterKeep(TestServer host, BotClient leader, BotClient partner)
    {
        long outside = host.Session(leader).WorldScene;
        await SelectKeep(host, leader);
        await LoadCellarScene(host, leader, packet => packet.SceneID != outside);
        Assert.DoesNotContain(host.Service<World>().AllUnits(), unit => unit.RuntimeMap == host.Session(leader).RuntimeMap);
        await LoadCellarScene(host, partner, packet => packet.SceneID != outside);
        await host.AdvanceAsync(TimeSpan.FromMilliseconds(200));
        CrfDungeonRun? run = null;
        await host.UntilAsync(() =>
        {
            run = host.Service<World>().AllUnits().OfType<MonsterUnit>()
                .FirstOrDefault(actor => actor.RuntimeMap == host.Session(leader).RuntimeMap)?.CrfDungeon;
            return run?.WaveReady == true;
        }, "both party members admitted the first wave");
        return Assert.IsType<CrfDungeonRun>(run);
    }

    private static async Task<MonsterUnit> OpenKeepGate(TestServer host, BotClient player, CrfDungeonRun run)
    {
        var guard = Assert.Single(run.Wave);
        await KillWatchTarget(host, player, guard);
        await host.AdvanceAsync(TimeSpan.FromMilliseconds(200));
        await host.UntilAsync(() => run.WaveReady && run.WaveIndex == 1, "the party boss appeared after the shared wave");
        Assert.True(guard.Removed);
        var boss = Assert.Single(run.Wave);
        Assert.True(boss.Template.IsBoss);
        return boss;
    }

    private static async Task DefeatKeepBoss(TestServer host, BotClient player, CrfDungeonRun run, MonsterUnit boss)
    {
        for (int swing = 0; swing < 8 && !run.ClearCommitted; swing++)
            await ResolveKeepBossSwing(host, player, run, boss);
        Assert.True(run.ClearCommitted, $"Boss did not settle with {boss.Hp} HP left.");
    }

    private static async Task RefuseKeepBossClear(TestServer host, BotClient player, CrfDungeonRun run, MonsterUnit boss)
    {
        var lethal = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observe = host.Service<CombatService>().BeforeLethalPublication.Subscribe((_, target, hp) =>
        {
            if (target == boss) lethal.TrySetResult(hp);
            return Task.CompletedTask;
        });
        for (int swing = 0; swing < 8 && !lethal.Task.IsCompleted; swing++)
            await ResolveKeepBossSwing(host, player, run, boss);
        Assert.Equal(await lethal.Task.WaitAsync(DefaultWait), boss.Hp);
        Assert.False(run.ClearCommitted);
    }

    private static async Task ResolveKeepBossSwing(TestServer host, BotClient player, CrfDungeonRun run, MonsterUnit boss)
    {
        await HitCellarFinalEnemy(host, player, boss);
        await host.UntilAsync(() => run.ClearCommitted || boss.Hp > 0, "the boss clear committed or the hit rolled back");
    }

    private static void InstallKeepRewardFault(AccountStore accounts, long role, bool delivery)
    {
        string operation = delivery ? "UPDATE OF completed" : "INSERT";
        FixtureSql.Execute(accounts, FormattableString.Invariant($"""
            CREATE TRIGGER refuse_keep_reward BEFORE {operation} ON dungeon_reward_obligation
            WHEN NEW.role_id={role} BEGIN SELECT RAISE(ABORT,'cooperative QA fault'); END;
            """));
    }

    private static async Task AssertKeepReturn(TestServer host, CrfDungeonRun run, RuntimeMapKey outside, params BotClient[] players)
    {
        await host.AdvanceAsync(TimeSpan.FromMilliseconds(200));
        foreach (var player in players)
        {
            await LoadCellarScene(host, player, packet => packet.SceneID == outside.WorldScene);
            Assert.Equal(outside, host.Session(player).RuntimeMap);
        }
        await host.UntilAsync(() => host.Service<InstanceService>().Find(run.Room.Id) == null, "the party room was released");
        Assert.DoesNotContain(host.Service<World>().AllUnits(), unit => unit.RuntimeMap == run.Map);
    }

    private static void AssertKeepLedger(TestServer host, DungeonFixture fixture, EconomySnapshot opening, long room, params long[] roles)
    {
        var closing = CellarEconomy(host, fixture);
        var ledger = EconomyLedgerReader.Read(host.Service<AccountStore>().DatabasePath, fixture.Merchant.Economy,
            "auto", opening.Cut.CommitSequence!.Value, closing.Cut.CommitSequence!.Value);
        Assert.True(ledger.CompleteHistory, string.Join('\n', ledger.Issues));
        var exact = EconomyExactnessChecker.Check(opening, closing, ledger);
        Assert.All(exact.Assets, asset => Assert.Equal(("0", "0"), (asset.Residual, asset.LegResidual)));
        Assert.All(exact.Locations, location => Assert.Equal("0", location.Residual));
        // The full ledger and quantities reconcile. Scope item-fingerprint evidence to the authored award.
        var reward = new EconomyAsset(EconomyAssetKind.Item, SupplyItem);
        var rewardOnly = EconomyExactnessChecker.Check(
            opening with { Holdings = [.. opening.Holdings.Where(h => h.Asset == reward)] },
            closing with { Holdings = [.. closing.Holdings.Where(h => h.Asset == reward)] }, ledger);
        Assert.DoesNotContain(rewardOnly.Issues, issue => issue.Kind == EconomyIssueKind.Corruption);
        var earns = ledger.Receipts.Where(r => r.CommandKind == "dungeon-obligation-earn").ToArray();
        var deliveries = ledger.Receipts.Where(r => r.CommandKind == EconomyMutation.CrfPartyDungeonReward).ToArray();
        Assert.Equal(roles.Order(), earns.Select(r => r.ActorRoleId).Order());
        Assert.Equal(roles.Order(), deliveries.Select(r => r.ActorRoleId).Order());
        Assert.All(earns, receipt =>
        {
            var leg = Assert.Single(ledger.Legs, l => l.OperationId == receipt.OperationId);
            Assert.Equal((reward, EconomyCompartment.Pending, EconomyReason.ActivityReward, 3L),
                (leg.Asset, leg.Location.Compartment, leg.Reason, leg.Delta));
        });
        foreach (var receipt in deliveries)
        {
            Assert.Equal($"crf/party-dungeon/{CrossingKeep}/keep/{room}/{receipt.ActorRoleId}", Assert.Single(receipt.SourceKeys!));
            Assert.Equal([-3L, 3L], ledger.Legs.Where(l => l.OperationId == receipt.OperationId
                && l.Reason == EconomyReason.DungeonRewardDelivery && l.Asset.Id == SupplyItem).Select(l => l.Delta).Order());
        }
    }
}
