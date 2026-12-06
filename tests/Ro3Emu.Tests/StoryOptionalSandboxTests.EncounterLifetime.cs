using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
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
    public async Task EncounterExpiresWhileAnAdmittedRewardIsPending(bool refuse)
    {
        using var fixture = new EncounterFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("WatchSettling");
        await using var other = await host.InWorldAsync("WatchLate");
        await ComeOfLevel(host, player);
        await ComeOfLevel(host, other);
        long role = (long)player.Self!.Uuid;
        var accounts = host.Service<AccountStore>();
        var opening = ReadWatchEconomy(host, fixture);
        long revision = host.Service<RoleStore>().ReadRevisionVector(role).Revision("inventory");
        var units = await TriggerWatch(host, player);
        var run = Assert.IsType<CrfEncounterRun>(units[0].CrfEncounter);
        await KillWatchTarget(host, player, units[0]);
        await host.AdvanceAsync(TimeSpan.FromSeconds(38));
        if (refuse) RefuseWatchLedgerInsert(accounts);

        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accounts.BeforeOwnedCommitForTest = label =>
        {
            if (label != "economy/" + WatchReward) return Task.CompletedTask;
            admitted.TrySetResult();
            return release.Task;
        };
        try
        {
            await AttackThroughRoute(host, player, units[1]);
            await host.AdvanceAsync(TimeSpan.FromSeconds(2));
            await admitted.Task.WaitAsync(DefaultWait);
            Assert.True(host.Clock.GetUtcNow() < run.ExpiresAt);
            Assert.Equal(0, WatchSupply(host, role));
            await ExpireWatchDuringActorPresentation(host, other, run, units[2]);
            await WatchUnits(host, run.Map, 0);
            Assert.All(units, actor => Assert.True(actor.Removed));
            Assert.Equal(1, run.PendingRewards);
            Assert.True(WatchLineHasPendingWork(host, run.Map));
            Assert.Equal(0, run.Kills.GetValueOrDefault((long)other.Self!.Uuid));
        }
        finally
        {
            accounts.BeforeOwnedCommitForTest = null;
            release.TrySetResult();
        }

        await host.UntilAsync(() => run.PendingRewards == 0 && (refuse
            ? units[1].RewardCommit == null : units[1].KillObserversStarted), "the admitted reward finished");
        await host.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.False(WatchLineHasPendingWork(host, run.Map));
        Assert.Equal(0, units[1].Hp);
        Assert.False(units[1].Dead); // despawned while settlement waited, no corpse appeared afterward
        Assert.Equal(refuse ? 0 : 3, WatchSupply(host, role));
        Assert.Equal(revision + (refuse ? 0 : 1), host.Service<RoleStore>().ReadRevisionVector(role).Revision("inventory"));
        Assert.Equal(refuse ? 0 : 1, WatchRecordCount(accounts, "operation_source", "source_key", "crf/encounter/%"));
        if (refuse) Assert.Equal(opening.Cut.CommitSequence, ReadWatchEconomy(host, fixture).Cut.CommitSequence);
        else AssertWatchLedger(host, fixture, opening, role);
        Assert.Empty((await WatchOffer(host, player)).Choices);
        AssertStockFieldMonster(host, run.Map);
    }

    private static async Task ExpireWatchDuringActorPresentation(TestServer host, BotClient player, CrfEncounterRun run, MonsterUnit target)
    {
        Assert.True(await host.OnLoopAsync(() => target.PresentationGate.WaitAsync(0)));
        try
        {
            // Keep one actor indexed while the cleanup waits on its presentation. Combat must refuse at the deadline.
            await host.AdvanceAsync(run.ExpiresAt - host.Clock.GetUtcNow());
            Assert.False(target.Removed);
            await AssertOutsideLineHit(host, player, target);
            await host.AdvanceAsync(TimeSpan.FromSeconds(1));
            Assert.Same(target, Assert.Single(await WatchUnits(host, run.Map, 1)));
        }
        finally { target.PresentationGate.Release(); }
    }

    [Fact]
    public async Task EncounterCanRetryARolledBackGrantBeforeExpiration()
    {
        using var fixture = new EncounterFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("WatchRetry");
        await ComeOfLevel(host, player);
        long role = (long)player.Self!.Uuid;
        var accounts = host.Service<AccountStore>();
        var opening = ReadWatchEconomy(host, fixture);
        long revision = host.Service<RoleStore>().ReadRevisionVector(role).Revision("inventory");
        var units = await TriggerWatch(host, player);
        var run = Assert.IsType<CrfEncounterRun>(units[0].CrfEncounter);
        await KillWatchTarget(host, player, units[0]);
        RefuseWatchLedgerInsert(accounts);
        await AttackThroughRoute(host, player, units[1]);
        await host.AdvanceAsync(TimeSpan.FromSeconds(2));
        await host.UntilAsync(() => run.PendingRewards == 0 && units[1].Hp == units[1].Template.MaxHp,
            "the refused reward rolled back and the live target recovered");
        Assert.Equal(1, run.Kills.GetValueOrDefault(role));
        Assert.Equal(0, WatchSupply(host, role));
        Assert.Equal(revision, host.Service<RoleStore>().ReadRevisionVector(role).Revision("inventory"));
        Assert.Equal(opening.Cut.CommitSequence, ReadWatchEconomy(host, fixture).Cut.CommitSequence);
        Assert.Equal(0, WatchRecordCount(accounts, "operation_source", "source_key", "crf/encounter/%"));

        FixtureSql.Execute(accounts, "DROP TRIGGER refuse_watch_ledger;");
        await host.AdvanceAsync(TimeSpan.FromSeconds(2));
        await KillWatchTarget(host, player, units[1]);
        Assert.Equal(3, WatchSupply(host, role));
        Assert.Equal(revision + 1, host.Service<RoleStore>().ReadRevisionVector(role).Revision("inventory"));
        AssertWatchLedger(host, fixture, opening, role);
    }

    [Fact]
    public async Task EncounterActivationCommittedAfterDeadlineSpendsWindowWithoutSpawning()
    {
        using var fixture = new EncounterFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("WatchLateOpen");
        await ComeOfLevel(host, player);
        var accounts = host.Service<AccountStore>();
        var offer = await WatchOffer(host, player);
        var inWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accounts.BeforeCommitForTest = label =>
        {
            if (label != "crf/encounter-window") return;
            inWriter.TrySetResult();
            release.Task.WaitAsync(DefaultWait).GetAwaiter().GetResult();
        };
        var map = host.Session(player).RuntimeMap;
        var start = AssertNpcReply(player, MerchantInteraction(WatchNpc(host), AcceptQuest, offer.Offer), ErrorCodes.TaskRequirements);
        try
        {
            await inWriter.Task.WaitAsync(DefaultWait);
            await host.AdvanceAsync(TimeSpan.FromSeconds(46));
            Assert.False(start.IsCompleted);
            Assert.True(WatchLineHasPendingWork(host, map));
            Assert.Equal(0, WatchRecordCount(accounts, "crf_encounter_window", "encounter_id", "crossing-watch/watch"));
            await WatchUnits(host, map, 0);
        }
        finally
        {
            release.TrySetResult();
            accounts.BeforeCommitForTest = null;
        }
        await start;
        Assert.Equal(1, WatchRecordCount(accounts, "crf_encounter_window", "encounter_id", "crossing-watch/watch"));
        Assert.False(WatchLineHasPendingWork(host, map));
        await host.AdvanceAsync(TimeSpan.FromSeconds(2));
        await WatchUnits(host, map, 0);
        Assert.Empty((await WatchOffer(host, player)).Choices);
    }

    [Fact]
    public async Task EncounterExpirationCleansPartialSpawnAndLetsEmptyLineRetire()
    {
        using var fixture = new EncounterFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("WatchBaseLine");
        await using var other = await host.InWorldAsync("WatchSpawning");
        await ComeOfLevel(host, player);
        await ComeOfLevel(host, other);
        await MoveWatchLine(host, other, create: true);
        var extra = host.Session(other).RuntimeMap;
        var baseMap = host.Session(player).RuntimeMap;
        await TriggerWatch(host, player);

        var born = new TaskCompletionSource<MonsterUnit>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = host.Service<PublicLineManager>();
        host.Service<MonsterService>().Born.Subscribe(unit => unit.CrfEncounter != null && unit.RuntimeMap == extra
            ? HoldSpawnAsync(unit) : Task.CompletedTask);
        try
        {
            await host.AdvanceAsync(TimeSpan.FromSeconds(31));
            var partial = await born.Task.WaitAsync(DefaultWait);
            await MoveWatchLine(host, other, create: false);
            await host.AdvanceAsync(TimeSpan.FromSeconds(15));
            await WatchUnits(host, baseMap, 0);
            await host.AdvanceAsync(TimeSpan.FromSeconds(31));
            await WatchUnits(host, extra, 0);
            Assert.True(partial.Removed);
            Assert.True(WatchLineHasPendingWork(host, extra));
            await host.OnLoopAsync(lines.RetireEmptyAsync);
            Assert.Contains(lines.Snapshot(Field), line => line.Map == extra && line.Load == 0);
        }
        finally { release.TrySetResult(); }

        await host.UntilAsync(() => !WatchLineHasPendingWork(host, extra), "the partial spawn released line ownership");
        await host.OnLoopAsync(lines.RetireEmptyAsync);
        Assert.DoesNotContain(lines.Snapshot(Field), line => line.Map == extra);
        await WatchUnits(host, extra, 0);
        AssertStockFieldMonster(host, baseMap);

        async Task HoldSpawnAsync(MonsterUnit unit)
        {
            born.TrySetResult(unit);
            await release.Task;
        }
    }

    private static bool WatchLineHasPendingWork(TestServer host, RuntimeMapKey map) =>
        host.Service<PublicLineManager>().HasPendingWork.Handlers.Any(check => check(map));

    private static void RefuseWatchLedgerInsert(AccountStore accounts) => FixtureSql.Execute(accounts, $"""
        CREATE TRIGGER refuse_watch_ledger BEFORE INSERT ON economy_entry
        WHEN NEW.reason_code={(int)EconomyReason.ActivityReward}
        BEGIN SELECT RAISE(ABORT, 'Refuse Crossing Watch ledger insert'); END;
        """);

    private static long WatchRecordCount(AccountStore accounts, string table, string column, string pattern)
    {
        using var db = accounts.Open();
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {table} WHERE {column} LIKE $pattern";
        command.Parameters.AddWithValue("$pattern", pattern);
        return Assert.IsType<long>(command.ExecuteScalar());
    }
}
