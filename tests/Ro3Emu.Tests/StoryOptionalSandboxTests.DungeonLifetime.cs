using Ro3Emu.Bot;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateDungeonExpiresDuringAdmittedReward(bool refuse)
    {
        using var fixture = new DungeonFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("CellarDeadline");
        await ComeOfLevel(host, player);
        var outside = host.Session(player).RuntimeMap;
        var opening = CellarEconomy(host, fixture);
        var run = await EnterCellar(host, player);
        var target = await AdvanceCellarToFinalEnemy(host, player, run);
        var accounts = host.Service<AccountStore>();
        if (refuse) RefuseWatchLedgerInsert(accounts);

        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accounts.BeforeOwnedCommitForTest = label =>
        {
            if (label != "economy/" + EconomyMutation.CrfDungeonReward) return Task.CompletedTask;
            admitted.TrySetResult();
            return release.Task;
        };
        try
        {
            await HitCellarFinalEnemy(host, player, target);
            await admitted.Task.WaitAsync(DefaultWait);
            Assert.False(run.Expired);
            await host.AdvanceAsync(TimeSpan.FromSeconds(26));
            await host.UntilAsync(() => run.Closing && target.Removed, "expiration removed the dungeon actors during the grant");
            Assert.All(run.Wave, actor => Assert.True(actor.EncounterUnavailable && actor.Removed));
            Assert.Equal(0, WatchSupply(host, run.Member.Role.Id));
            Assert.Equal(0, CellarSourceCount(host));
            await AcknowledgeCellarScene(player, packet => packet.SceneID == outside.WorldScene);
            Assert.Equal(outside, host.Session(player).RuntimeMap);
            Assert.True(run.Room.Closed);
        }
        finally
        {
            accounts.BeforeOwnedCommitForTest = null;
            release.TrySetResult();
        }

        await WaitForCellarScene(host, player);
        await host.UntilAsync(() => refuse ? target.RewardSettlement == null : target.DeathDurable, "the admitted grant finished");
        Assert.Equal(0, target.Hp);
        Assert.False(target.KillObserversStarted);
        await AssertOutsideLineHit(host, player, target);
        Assert.Equal(refuse ? 0 : 3, WatchSupply(host, run.Member.Role.Id));
        Assert.Equal(refuse ? 0 : 1, CellarSourceCount(host));
        if (refuse) Assert.Equal(opening.Cut.CommitSequence, CellarEconomy(host, fixture).Cut.CommitSequence);
        else AssertCellarLedger(host, fixture, opening, run);
    }

    [Fact]
    public async Task PrivateDungeonRecoversRollbackAndCommittedRewardAcrossRestart()
    {
        using var fixture = new DungeonFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("CellarRecover");
        await ComeOfLevel(host, player);
        var outside = host.Session(player).RuntimeMap;
        var returnPoint = host.Session(player).Position.Clone();
        var opening = CellarEconomy(host, fixture);
        var run = await EnterCellar(host, player);
        var target = await AdvanceCellarToFinalEnemy(host, player, run);
        var accounts = host.Service<AccountStore>();
        RefuseWatchLedgerInsert(accounts);
        await HitCellarFinalEnemy(host, player, target);
        await host.UntilAsync(() => target.RewardSettlement == null && target.Hp == target.Template.MaxHp,
            "the terminal enemy was restored after rollback");
        Assert.True(run.IsLive);
        Assert.Equal(0, CellarSourceCount(host));
        Assert.Equal(opening.Cut.CommitSequence, CellarEconomy(host, fixture).Cut.CommitSequence);
        FixtureSql.Execute(accounts, "DROP TRIGGER refuse_watch_ledger;");

        var (plan, receipt) = await CommitCellarWithoutPublication(host, fixture, player, run, target, opening);
        await host.RestartAsync();
        await using var returned = await host.InWorldAsync("CellarRecover", create: false);
        Assert.Equal(outside, host.Session(returned).RuntimeMap);
        Assert.Equal(returnPoint, host.Session(returned).Position);
        await ReplayWatchReward(host, returned, run.Member.Role.Id, plan, receipt);
        var later = await EnterCellar(host, returned);
        Assert.True(later.Room.Id > run.Room.Id);
        Assert.Single(later.Wave);

        await returned.DropGameAsync(BotDrop.Abrupt);
        await host.RestartAsync();
        await using var interrupted = await host.InWorldAsync("CellarRecover", create: false);
        Assert.Equal(outside, host.Session(interrupted).RuntimeMap);
        Assert.Equal(0, host.Session(interrupted).InstanceId);
        Assert.Equal(3, WatchSupply(host, run.Member.Role.Id));
        Assert.Equal(1, CellarSourceCount(host));
    }

    private static async Task<(DbPlan, EconomyPersistedReceipt)> CommitCellarWithoutPublication(TestServer host,
        DungeonFixture fixture, BotClient player, CrfDungeonRun run, MonsterUnit actor, EconomySnapshot opening)
    {
        var accounts = host.Service<AccountStore>();
        string command = "economy/" + EconomyMutation.CrfDungeonReward;
        DbPlan? submitted = null;
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accounts.OwnedPlanSubmittedForTest = plan => { if (plan.Label == command) submitted = plan; };
        accounts.BeforeOwnedApplyForTest = label =>
        {
            if (label != command) return Task.CompletedTask;
            committed.TrySetResult();
            return release.Task;
        };
        try
        {
            await HitCellarFinalEnemy(host, player, actor);
            await committed.Task.WaitAsync(DefaultWait);
            var receipt = AssertCellarLedger(host, fixture, opening, run);
            Assert.False(run.ClearCommitted);
            await player.DropGameAsync(BotDrop.Abrupt);
            return (Assert.IsAssignableFrom<DbPlan>(submitted), receipt);
        }
        finally
        {
            accounts.OwnedPlanSubmittedForTest = null;
            accounts.BeforeOwnedApplyForTest = null;
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task PrivateDungeonDeadlineRefusesCombatBeforeActorRemoval()
    {
        using var fixture = new DungeonFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("CellarExpired");
        await ComeOfLevel(host, player);
        var outside = host.Session(player).RuntimeMap;
        var run = await EnterCellar(host, player);
        var actor = Assert.Single(run.Wave);
        Assert.True(await host.OnLoopAsync(() => actor.PresentationGate.WaitAsync(0)));
        try
        {
            await host.AdvanceAsync(TimeSpan.FromSeconds(26));
            Assert.True(run.Expired && actor.EncounterUnavailable);
            Assert.False(actor.Removed);
            await AssertOutsideLineHit(host, player, actor);
        }
        finally { actor.PresentationGate.Release(); }
        await ReturnFromCellar(host, player, run, outside);
        Assert.Equal(0, CellarSourceCount(host));
    }

    [Fact]
    public async Task PrivateDungeonClosesWhileSecondWaveIsPartiallySpawned()
    {
        using var fixture = new DungeonFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("CellarPartial");
        await ComeOfLevel(host, player);
        var outside = host.Session(player).RuntimeMap;
        var run = await EnterCellar(host, player);
        var first = Assert.Single(run.Wave);
        var published = new TaskCompletionSource<MonsterUnit>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Service<MonsterService>().Born.Subscribe(actor =>
        {
            if (actor.CrfDungeon != run) return Task.CompletedTask;
            published.TrySetResult(actor);
            return finish.Task;
        });
        try
        {
            await KillWatchTarget(host, player, first);
            await host.AdvanceAsync(TimeSpan.FromMilliseconds(200));
            var actor = await published.Task.WaitAsync(DefaultWait);
            Assert.Equal(1, run.WaveIndex);
            Assert.False(run.WaveReady);
            await AssertOutsideLineHit(host, player, actor);
            await host.AdvanceAsync(TimeSpan.FromSeconds(26));
            await host.UntilAsync(() => actor.Removed, "expiry retired the actor while its spawn was pending");
            await LoadCellarScene(host, player, packet => packet.SceneID == outside.WorldScene);
            Assert.Equal(outside, host.Session(player).RuntimeMap);
            Assert.True(run.Room.Closed);
            Assert.Equal(1, run.Room.PendingCount);
        }
        finally { finish.TrySetResult(); }

        await host.UntilAsync(() => run.Room.PendingCount == 0 && !run.Preparing, "the stale spawn released room ownership");
        Assert.DoesNotContain(host.Service<World>().AllUnits(), actor => actor.RuntimeMap == run.Map);
        Assert.Equal(0, CellarSourceCount(host));
    }

    [Fact]
    public async Task PrivateDungeonRefusesEntryWhenAllocationFinishesAfterDeadline()
    {
        using var fixture = new DungeonFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("CellarLateEntry");
        await ComeOfLevel(host, player);
        var outside = host.Session(player).RuntimeMap;
        long npc = CellarNpc(host);
        long offer = await DialogueNotice(player, MerchantInteraction(npc, TrailInput), CellarBrief);
        var accounts = host.Service<AccountStore>();
        var allocated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accounts.BeforeOwnedApplyForTest = label =>
        {
            if (label != "crf/dungeon-entry") return Task.CompletedTask;
            allocated.TrySetResult();
            return release.Task;
        };
        var refused = AssertNpcReply(player, MerchantInteraction(npc, AcceptQuest, offer), ErrorCodes.TaskRequirements);
        try
        {
            await allocated.Task.WaitAsync(DefaultWait);
            await host.AdvanceAsync(TimeSpan.FromSeconds(26));
        }
        finally
        {
            accounts.BeforeOwnedApplyForTest = null;
            release.TrySetResult();
        }
        await refused;
        Assert.Equal(outside, host.Session(player).RuntimeMap);
        Assert.DoesNotContain(host.Service<World>().AllUnits().OfType<MonsterUnit>(), unit => unit.CrfDungeon != null);
        Assert.Equal(0, CellarSourceCount(host));
        Assert.True((await EnterCellar(host, player)).Room.Id > 1);
    }
}
