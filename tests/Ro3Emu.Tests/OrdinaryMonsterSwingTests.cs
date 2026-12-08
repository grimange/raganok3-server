using System.Buffers.Binary;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;
using Ro3Emu.Server.Net;

namespace Ro3Emu.Tests;

public sealed class OrdinaryMonsterSwingTests
{
    public enum Victim { Player, TowerPet, Companion }

    private const int Npc = 16320001, PetId = 792341;
    private const int FirstSwingMs = 300, IntervalMs = 600, ImpactMs = 1000, TickMs = 50;
    private const int SwingDamage = 200;
    private const int AutomaticRecoveryBuff = 1430501, TimedRecoveryBuff = 2052001, TestShieldBuff = 7712101;
    private const long LastingHp = 10_000;

    [Theory]
    [InlineData(Victim.Player)]
    [InlineData(Victim.TowerPet)]
    [InlineData(Victim.Companion)]
    public async Task OrdinarySwingCadenceAndDelayedDamageUseTheMapTick(Victim kind)
    {
        await using var fight = await Fight.StartAsync(kind);
        long start = fight.Loop.NowMs;
        var (monster, targetId) = await fight.EngageAsync(kind);
        long hp = await fight.ReadHpAsync();
        Assert.Equal(start + FirstSwingMs, monster.NextSwingMs);
        await fight.AdvanceAsync(FirstSwingMs - TickMs);
        Assert.False(await fight.HasPendingAsync(monster));
        await fight.AdvanceAsync(TickMs);
        Assert.True(await fight.HasPendingAsync(monster));
        Assert.Equal(start + FirstSwingMs + IntervalMs, monster.NextSwingMs);
        Assert.Equal(MonsterService.Angle(monster.X, monster.Z, fight.TargetX, fight.TargetZ), monster.Face);

        await fight.AdvanceAsync(IntervalMs);
        Assert.Equal(start + FirstSwingMs + 2 * IntervalMs, monster.NextSwingMs);
        Assert.Equal(hp, await fight.ReadHpAsync());
        await fight.AdvanceAsync(ImpactMs - IntervalMs - TickMs);
        Assert.Equal(hp, await fight.ReadHpAsync());
        await fight.AdvanceAsync(TickMs);
        var hit = await fight.HitAsync(monster);
        if (kind != Victim.Player)
        {
            var timeline = await fight.TimelineAsync(monster, hit.SessionId);
            Assert.Equal(targetId, timeline.TargetId);
            Assert.Equal(hit.SessionId, timeline.SessionId);
            Assert.Equal(start + FirstSwingMs, timeline.StartTime);
        }
        Assert.Equal(targetId, Assert.Single(hit.Dsts).DstID);
        Assert.Equal(SwingDamage, Assert.Single(hit.Dsts).Damage);
        Assert.Equal(hp - SwingDamage, await fight.ReadHpAsync());
        await fight.AdvanceAsync(IntervalMs);
        var second = await fight.HitAsync(monster);
        Assert.NotEqual(hit.SessionId, second.SessionId);
        Assert.Equal(targetId, Assert.Single(second.Dsts).DstID);
        Assert.Equal(hp - 2 * SwingDamage, await fight.ReadHpAsync());
    }

    [Fact]
    public async Task RefusedTowerPetSwingStillSpendsTheDueInterval()
    {
        await using var fight = await Fight.StartAsync(Victim.TowerPet);
        var (monster, _) = await fight.EngageAsync(Victim.TowerPet);
        long due = monster.NextSwingMs;
        await fight.SetTowerPetRegisteredAsync(false);
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.Equal(due + IntervalMs, monster.NextSwingMs);
        Assert.False(await fight.HasPendingAsync(monster));

        await fight.SetTowerPetRegisteredAsync(true);
        await fight.AdvanceAsync(IntervalMs - TickMs);
        Assert.False(await fight.HasPendingAsync(monster));
        await fight.AdvanceAsync(TickMs);
        Assert.True(await fight.HasPendingAsync(monster));
        await fight.AdvanceAsync(ImpactMs);
        var hit = await fight.HitAsync(monster);
        Assert.Equal(SwingDamage, Assert.Single(hit.Dsts).Damage);
        Assert.Equal(LastingHp - SwingDamage, await fight.ReadHpAsync());
    }

    [Theory]
    [InlineData(Victim.Player)]
    [InlineData(Victim.TowerPet)]
    [InlineData(Victim.Companion)]
    public async Task BusyHoldStopsAChaseWithoutConsumingTheSwing(Victim kind)
    {
        await using var fight = await Fight.StartAsync(kind);
        var (monster, _) = await fight.EngageAsync(kind, offset: 8);
        Assert.False(await fight.HasPendingAsync(monster));
        await fight.AdvanceAsync(TickMs);
        Assert.True(monster.Moving);

        long swing = monster.NextSwingMs;
        long busyUntil = fight.Loop.NowMs + FirstSwingMs + TickMs;
        await fight.SetBusyAsync(monster, busyUntil);
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.False(monster.Moving);
        Assert.Equal(swing, monster.NextSwingMs);
        Assert.False(await fight.HasPendingAsync(monster));
        await fight.AdvanceAsync(TickMs);
        Assert.True(monster.Moving);
    }

    [Theory]
    [InlineData(Victim.Player)]
    [InlineData(Victim.TowerPet)]
    [InlineData(Victim.Companion)]
    public async Task DeadSourceCannotLandItsPendingSwing(Victim kind)
    {
        await using var fight = await Fight.StartAsync(kind);
        var (monster, _) = await fight.EngageAsync(kind);
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.True(await fight.HasPendingAsync(monster));
        await fight.KillSourceAsync(monster);
        await fight.AdvanceAsync(ImpactMs);
        Assert.Equal(LastingHp, await fight.ReadHpAsync());
        Assert.False(await fight.HasPendingAsync(monster));
        Assert.False(await fight.HasHitAsync(monster));
    }

    [Theory]
    [InlineData(Victim.Player)]
    [InlineData(Victim.TowerPet)]
    [InlineData(Victim.Companion)]
    public async Task ATargetThatStepsAwayBeforeImpactKeepsItsHp(Victim kind)
    {
        await using var fight = await Fight.StartAsync(kind);
        var (monster, _) = await fight.EngageAsync(kind);
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.True(await fight.HasPendingAsync(monster));
        await fight.StepAwayAsync(monster);
        await fight.AdvanceAsync(ImpactMs);
        Assert.Equal(LastingHp, await fight.ReadHpAsync());
        Assert.False(await fight.HasPendingAsync(monster));
        Assert.False(await fight.HasHitAsync(monster));
    }

    [Fact]
    public async Task ValidImpactStillHitsTheOriginalPlayerAfterThreatChanges()
    {
        await using var fight = await Fight.StartAsync(Victim.Player);
        await using var other = await fight.JoinPlayerAsync();
        var (monster, targetId) = await fight.EngageAsync(Victim.Player);
        await fight.AdvanceAsync(FirstSwingMs);
        await fight.ChangeThreatAsync(monster, other);
        await fight.AdvanceAsync(ImpactMs);
        var hit = await fight.HitAsync(monster);
        Assert.Equal(targetId, Assert.Single(hit.Dsts).DstID);
        Assert.Equal(LastingHp - SwingDamage, await fight.ReadHpAsync());
    }

    [Theory]
    [InlineData(Victim.Player, false)]
    [InlineData(Victim.Player, true)]
    [InlineData(Victim.TowerPet, false)]
    [InlineData(Victim.TowerPet, true)]
    [InlineData(Victim.Companion, false)]
    [InlineData(Victim.Companion, true)]
    public async Task RemovedSourceSwingDrainsWithoutDamage(Victim kind, bool readd)
    {
        await using var fight = await Fight.StartAsync(kind);
        var (monster, _) = await fight.EngageAsync(kind);
        long hp = await fight.ReadHpAsync();
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.True(await fight.HasPendingAsync(monster));
        await fight.RemoveSourceAsync(monster, readd);
        await fight.AdvanceAsync(ImpactMs);
        Assert.Equal(hp, await fight.ReadHpAsync());
        Assert.False(await fight.HasPendingAsync(monster));
        Assert.False(await fight.HasHitAsync(monster));
    }

    [Theory]
    [InlineData(Victim.TowerPet)]
    [InlineData(Victim.Companion)]
    public async Task ReaddedVictimDoesNotInheritAnOldSwing(Victim kind)
    {
        await using var fight = await Fight.StartAsync(kind);
        var (monster, _) = await fight.EngageAsync(kind);
        long hp = await fight.ReadHpAsync();
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.True(await fight.HasPendingAsync(monster));
        await fight.ReaddVictimAsync(monster);
        await fight.AdvanceAsync(ImpactMs);
        Assert.Equal(hp, await fight.ReadHpAsync());
        Assert.False(await fight.HasPendingAsync(monster));
        Assert.False(await fight.HasHitAsync(monster));
    }

    [Fact]
    public async Task ReplacementWithTheSameUidOnlyLandsItsOwnSwing()
    {
        await using var fight = await Fight.StartAsync(Victim.Player);
        var (monster, targetId) = await fight.EngageAsync(Victim.Player);
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.True(await fight.HasPendingAsync(monster));
        var replacement = await fight.ReplaceSourceAsync(monster);
        await fight.AdvanceAsync(FirstSwingMs);
        await fight.AdvanceAsync(ImpactMs - FirstSwingMs);
        Assert.Equal(LastingHp, await fight.ReadHpAsync());
        Assert.False(await fight.HasHitAsync(monster));
        await fight.AdvanceAsync(FirstSwingMs);
        var hit = await fight.HitAsync(replacement);
        Assert.Equal(targetId, Assert.Single(hit.Dsts).DstID);
        Assert.Equal(LastingHp - SwingDamage, await fight.ReadHpAsync());
    }

    [Fact]
    public async Task APrivateRuntimeCanRetireWithANonOwningSwingStillPending()
    {
        await using var fight = await Fight.StartAsync(Victim.TowerPet);
        var (monster, _) = await fight.EngageAsync(Victim.TowerPet);
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.True(await fight.HasPendingAsync(monster));
        await fight.RetireRoomAsync();
        await fight.AdvanceAsync(ImpactMs);
        Assert.False(await fight.HasPendingAsync(monster));
        Assert.Equal(LastingHp, await fight.ReadHpAsync());
        Assert.False(await fight.HasHitAsync(monster));
    }

    [Fact]
    public async Task RetiringOneHostActorDoesNotCancelASecondHostsSwing()
    {
        await using var first = await Fight.StartAsync(Victim.Player);
        await using var second = await Fight.StartAsync(Victim.Player);
        var (retiring, _) = await first.EngageAsync(Victim.Player);
        var (acting, targetId) = await second.EngageAsync(Victim.Player);
        Assert.Equal(retiring.Uid, acting.Uid);
        await first.AdvanceAsync(FirstSwingMs);
        await second.AdvanceAsync(FirstSwingMs);
        await first.RemoveSourceAsync(retiring, readd: true);
        await first.AdvanceAsync(ImpactMs);
        await second.AdvanceAsync(ImpactMs);
        Assert.Equal(LastingHp, await first.ReadHpAsync());
        var hit = await second.HitAsync(acting);
        Assert.Equal(targetId, Assert.Single(hit.Dsts).DstID);
        Assert.Equal(LastingHp - SwingDamage, await second.ReadHpAsync());
    }

    [Fact]
    public async Task RemovedSourceCannotCommitAfterAnAwaitedDamageAdjustment()
    {
        await using var fight = await Fight.StartAsync(Victim.Player);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fight.PauseDamageAsync(entered, resume);
        var (monster, _) = await fight.EngageAsync(Victim.Player);
        try
        {
            await fight.AdvanceAsync(FirstSwingMs);
            await fight.SetBusyAsync(monster, long.MaxValue);
            await fight.AdvanceAsync(ImpactMs);
            await entered.Task.WaitAsync(TestServer.DefaultWait);
            await fight.RemoveSourceAsync(monster, readd: true);
        }
        finally
        {
            resume.TrySetResult();
        }
        await fight.WaitForImpactsAsync(monster);
        Assert.Equal(LastingHp, await fight.ReadHpAsync());
        Assert.False(await fight.HasHitAsync(monster));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TakenReactionsContinueOnlyWhileTheirSwingIsCurrent(bool readdSource)
    {
        await using var fight = await Fight.StartAsync(Victim.Player);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterReaction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fight.PauseTakenAsync(entered, resume, laterReaction);
        var (monster, _) = await fight.EngageAsync(Victim.Player);
        try
        {
            await fight.AdvanceAsync(FirstSwingMs);
            await fight.SetBusyAsync(monster, long.MaxValue);
            await fight.AdvanceAsync(ImpactMs);
            await entered.Task.WaitAsync(TestServer.DefaultWait);
            Assert.Equal(LastingHp - SwingDamage, await fight.ReadHpAsync());
            if (readdSource) await fight.RemoveSourceAsync(monster, readd: true);
        }
        finally
        {
            resume.TrySetResult();
        }
        await fight.WaitForImpactsAsync(monster);
        Assert.Equal(!readdSource, laterReaction.Task.IsCompleted);
    }

    [Fact]
    public async Task LethalProtectionCommitsRecoveryWithItsChargeBeforePublication()
    {
        await using var fight = await Fight.StartAsync(Victim.Player);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fight.PauseLethalBuffRemovalAsync(entered, resume);
        var (monster, _) = await fight.EngageAsync(Victim.Player);
        long recoveredHp;
        try
        {
            await fight.AdvanceAsync(FirstSwingMs);
            await fight.SetBusyAsync(monster, long.MaxValue);
            await fight.AdvanceAsync(ImpactMs);
            await entered.Task.WaitAsync(TestServer.DefaultWait);
            recoveredHp = await fight.ReadHpAsync();
            await fight.RemoveSourceAsync(monster, readd: true);
        }
        finally
        {
            resume.TrySetResult();
        }
        await fight.WaitForImpactsAsync(monster);
        Assert.Equal(LastingHp * 30 / 100, recoveredHp);
        Assert.Equal(recoveredHp, await fight.ReadHpAsync());
        Assert.False(await fight.HasHitAsync(monster));
    }

    [Fact]
    public async Task AReplacementPlayerAttachmentCannotReceiveAPendingSwing()
    {
        await using var fight = await Fight.StartAsync(Victim.Player);
        var (monster, _) = await fight.EngageAsync(Victim.Player);
        await fight.AdvanceAsync(FirstSwingMs);
        await fight.SetBusyAsync(monster, long.MaxValue);
        await fight.ReplaceAttachmentAsync();
        await fight.AdvanceAsync(ImpactMs);
        await fight.WaitForImpactsAsync(monster);
        Assert.Equal(LastingHp, await fight.ReadHpAsync());
        Assert.False(await fight.HasHitAsync(monster));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommittedPlayerHpPublicationStaysInItsOriginalSceneGeneration(bool reenter)
    {
        await using var fight = await Fight.StartAsync(Victim.Player);
        await using var observer = await fight.JoinPlayerAsync();
        var (monster, targetId) = await fight.EngageAsync(Victim.Player);
        var pause = await fight.PausePlayerHpPublicationAsync();
        try
        {
            await fight.AdvanceAsync(FirstSwingMs);
            await fight.SetBusyAsync(monster, long.MaxValue);
            await fight.AdvanceAsync(ImpactMs);
            await pause.Entered.Task.WaitAsync(TestServer.DefaultWait);
            Assert.Equal(LastingHp - SwingDamage, await fight.ReadHpAsync());
            if (reenter) await fight.ReenterSceneAsync();
        }
        finally { pause.Resume.TrySetResult(); }
        await fight.WaitForImpactsAsync(monster);
        Assert.Equal(!reenter, await fight.ObserverReceivedHpAsync(observer, targetId, LastingHp - SwingDamage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompanionHitPublicationRechecksEachViewer(bool readdSource)
    {
        await using var fight = await Fight.StartAsync(Victim.Companion);
        await using var observer = await fight.JoinPlayerAsync();
        var (monster, _) = await fight.EngageAsync(Victim.Companion);
        var pause = await fight.PauseCompanionHitAsync(monster, observer);
        try
        {
            await fight.AdvanceAsync(FirstSwingMs);
            await fight.SetBusyAsync(monster, long.MaxValue);
            await fight.AdvanceAsync(ImpactMs);
            await pause.Entered.Task.WaitAsync(TestServer.DefaultWait);
            Assert.Equal(LastingHp - SwingDamage, await fight.ReadHpAsync());
            if (readdSource) await fight.RemoveSourceAsync(monster, readd: true);
        }
        finally { pause.Resume.TrySetResult(); }
        await fight.WaitForImpactsAsync(monster);
        Assert.Equal(!readdSource, await fight.HasHitAsync(monster, observer));
    }

    public enum ViewerChange { None, LeaveAoi, Scene, Attachment, Channel }

    [Theory]
    [InlineData(ViewerChange.None)]
    [InlineData(ViewerChange.LeaveAoi)]
    [InlineData(ViewerChange.Scene)]
    [InlineData(ViewerChange.Attachment)]
    [InlineData(ViewerChange.Channel)]
    public async Task CompanionHitRespectsViewerLifetime(ViewerChange change)
    {
        await using var fight = await Fight.StartAsync(Victim.Companion);
        await using var observer = await fight.JoinPlayerAsync();
        var (monster, _) = await fight.EngageAsync(Victim.Companion);
        var pause = await fight.PauseCompanionHitAsync(monster, observer);
        try
        {
            await fight.AdvanceAsync(FirstSwingMs);
            await fight.SetBusyAsync(monster, long.MaxValue);
            await fight.AdvanceAsync(ImpactMs);
            await pause.Entered.Task.WaitAsync(TestServer.DefaultWait);
            Assert.Equal(LastingHp - SwingDamage, await fight.ReadHpAsync());
            if (change == ViewerChange.LeaveAoi) await fight.MoveObserverOutOfAoiAsync(monster, observer);
            else await fight.ChangeObserverLifetimeAsync(monster, observer, change);
        }
        finally { pause.Resume.TrySetResult(); }
        await fight.WaitForImpactsAsync(monster);
        Assert.Equal(change == ViewerChange.None, await fight.HasHitAsync(monster, observer));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LethalDeathPublicationRespectsVictimSceneGeneration(bool reenter)
    {
        await using var fight = await Fight.StartAsync(Victim.Player);
        var (monster, _) = await fight.EngageAsync(Victim.Player);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fight.PauseDeathClearingAsync(entered, resume);
        try
        {
            await fight.AdvanceAsync(FirstSwingMs);
            await fight.SetBusyAsync(monster, long.MaxValue);
            await fight.AdvanceAsync(ImpactMs);
            await entered.Task.WaitAsync(TestServer.DefaultWait);
            Assert.Equal(0, await fight.ReadHpAsync());
            if (reenter) await fight.ReenterSceneAsync();
            Assert.Equal(0, await fight.ReadPlayerEntityHpAsync());
        }
        finally { resume.TrySetResult(); }
        await fight.WaitForImpactsAsync(monster);
        Assert.Equal(0, await fight.ReadHpAsync());
        Assert.Equal(0, await fight.ReadBuffCountAsync());
        var (deadStatus, reviveInfo) = await fight.ReadDeathPacketsAsync();
        Assert.Equal(!reenter, deadStatus);
        Assert.Equal(!reenter, reviveInfo);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommittedReviveRespectsVictimSceneGeneration(bool reenter)
    {
        await using var fight = await Fight.StartAsync(Victim.Player);
        var (monster, _) = await fight.EngageAsync(Victim.Player);
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.True(await fight.HasPendingAsync(monster));
        await fight.SetBusyAsync(monster, long.MaxValue);
        await fight.SetLethalHpAsync();
        await fight.AdvanceAsync(ImpactMs);
        await fight.WaitForImpactsAsync(monster);
        Assert.Equal(0, await fight.ReadHpAsync());

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fight.PauseReviveAsync(entered, resume);
        var revive = fight.ReviveAtPointAsync();
        try
        {
            await entered.Task.WaitAsync(TestServer.DefaultWait);
            Assert.Equal(LastingHp, await fight.ReadHpAsync());
            if (reenter) await fight.ReenterSceneAsync();
        }
        finally { resume.TrySetResult(); }
        await revive.WaitAsync(TestServer.DefaultWait);
        Assert.Equal(LastingHp, await fight.ReadHpAsync());
        Assert.Equal(!reenter, await fight.HasRevivedAtPointAsync());
        Assert.Equal(!reenter, await fight.HasAliveReviveInfoAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExhaustedPlayerShieldCommitsHpBeforeRemovalPublication(bool replaceVictim)
    {
        await using var fight = await Fight.StartAsync(Victim.Player, shield: true);
        var (monster, targetId) = await fight.EngageAsync(Victim.Player);
        var (pause, shieldGuid) = await fight.PausePlayerShieldPublicationAsync();
        try
        {
            await fight.AdvanceAsync(FirstSwingMs);
            await fight.SetBusyAsync(monster, long.MaxValue);
            await fight.AdvanceAsync(ImpactMs);
            await pause.Entered.Task.WaitAsync(TestServer.DefaultWait);
            Assert.Equal(LastingHp - SwingDamage + 50, await fight.ReadHpAsync());
            if (replaceVictim) await fight.ReplaceAttachmentAsync();
        }
        finally { pause.Resume.TrySetResult(); }
        await fight.WaitForImpactsAsync(monster);
        Assert.Equal(!replaceVictim, await fight.HasHitAsync(monster));
        Assert.Equal(!replaceVictim, fight.HasShieldRemoval(targetId, shieldGuid));
        if (replaceVictim) return;
        var dst = Assert.Single((await fight.HitAsync(monster)).Dsts);
        Assert.Equal(50, dst.SheildDamage);
        Assert.Equal(SwingDamage - 50, dst.Damage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExhaustedTowerShieldCommitsHpAndPublishesOnlyToItsOwnLifetime(bool replaceVictim)
    {
        await using var fight = await Fight.StartAsync(Victim.TowerPet);
        var (monster, targetId) = await fight.EngageAsync(Victim.TowerPet);
        var (pause, shieldGuid) = await fight.PauseTowerShieldPublicationAsync();
        try
        {
            await fight.AdvanceAsync(FirstSwingMs);
            await fight.SetBusyAsync(monster, long.MaxValue);
            await fight.AdvanceAsync(ImpactMs);
            await pause.Entered.Task.WaitAsync(TestServer.DefaultWait);
            Assert.Equal(LastingHp - SwingDamage + 50, await fight.ReadTowerHpAsync());
            if (replaceVictim) await fight.ReaddVictimAsync(monster);
        }
        finally { pause.Resume.TrySetResult(); }
        await fight.WaitForImpactsAsync(monster);
        Assert.Equal(!replaceVictim, await fight.HasHitAsync(monster));
        Assert.Equal(!replaceVictim, fight.HasShieldRemoval(targetId, shieldGuid));
        if (replaceVictim) return;
        var dst = Assert.Single((await fight.HitAsync(monster)).Dsts);
        Assert.Equal(targetId, dst.DstID);
        Assert.Equal(50, dst.SheildDamage);
        Assert.Equal(SwingDamage - 50, dst.Damage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedLethalProtectionCommitsOfferCooldownAndHpTogether(bool replaceSource)
    {
        await using var fight = await Fight.StartAsync(Victim.Player, timedOffer: true);
        var pause = await fight.PauseTimedOfferAsync();
        var (monster, _) = await fight.EngageAsync(Victim.Player);
        try
        {
            await fight.AdvanceAsync(FirstSwingMs);
            await fight.SetBusyAsync(monster, long.MaxValue);
            await fight.AdvanceAsync(ImpactMs);
            await pause.Entered.Task.WaitAsync(TestServer.DefaultWait);
            Assert.True(await fight.HasRecoveryOfferAsync());
            Assert.Equal(1, await fight.ReadHpAsync());
            if (replaceSource) await fight.RemoveSourceAsync(monster, readd: true);
        }
        finally { pause.Resume.TrySetResult(); }
        await fight.WaitForImpactsAsync(monster);
        Assert.True(await fight.HasRecoveryOfferAsync());
        Assert.Equal(1, await fight.ReadHpAsync());
    }

    private sealed class Fight(TestServer server, BotClient bot, GameSession player, string? fixturePath) : IAsyncDisposable
    {
        private InstanceService.Room? _room;
        private CompanionUnit? _companion;
        private TowerPetUnit? _pet;

        public GameLoop Loop => server.Loop;
        public float TargetX => _companion?.X ?? _pet?.X ?? player.Position.X;
        public float TargetZ => _companion?.Z ?? _pet?.Z ?? player.Position.Z;
        private World World => server.Service<World>();
        private MonsterService Monsters => server.Service<MonsterService>();
        private CombatService Combat => server.Service<CombatService>();

        public static async Task<Fight> StartAsync(Victim kind, bool timedOffer = false, bool shield = false)
        {
            string? fixturePath = kind == Victim.TowerPet || timedOffer || shield ? CopyExtendedFixture() : null;
            var server = await TestServer.StartSyntheticAsync(o => o.GameDataDir = fixturePath ?? SyntheticData.Dir, TestServer.CreateFakeClock());
            var bot = await server.InWorldAsync("SwingTarget");
            var player = server.Service<SessionRegistry>().All().Single(s => s.Role != null);
            var fight = new Fight(server, bot, player, fixturePath);
            await server.OnLoopAsync(async () =>
            {
                var characters = server.Service<CharacterService>();
                characters.MatchAttributes = _ => [(AttributeId.MaxHp, LastingHp)];
                player.CurrentHp = LastingHp;
                await characters.RefreshStatsAsync(player);
            });
            if (kind == Victim.TowerPet) await fight.EnterRoomAsync();
            return fight;
        }

        private static string CopyExtendedFixture()
        {
            string root = Directory.CreateTempSubdirectory("ro3emu-swing-pet-").FullName;
            foreach (string file in Directory.EnumerateFiles(SyntheticData.Dir, "*", SearchOption.AllDirectories))
            {
                string dest = Path.Combine(root, Path.GetRelativePath(SyntheticData.Dir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest);
            }
            string config = Path.Combine(root, "config");
            string npcPath = Path.Combine(config, "NPCConfig.json");
            var npcs = JsonNode.Parse(File.ReadAllText(npcPath))?.AsObject() ?? throw new InvalidOperationException();
            npcs["1981234"] = JsonNode.Parse("""{ "_iID": 1981234, "_iNPCType": 7, "_iAttributeVariated": 901, "_iCamp": 1 }""");
            File.WriteAllText(npcPath, npcs.ToJsonString());
            File.WriteAllText(Path.Combine(config, "PetBaseConfig.json"), """{ "792341": { "_iID": 792341, "_iMonster": 1981234 } }""");
            File.WriteAllText(Path.Combine(config, "PetStarConfig.json"), """{ "1": { "_iPetID": 792341, "_iStar": 1, "_iBaseAttr": 10000 } }""");
            File.WriteAllText(Path.Combine(config, "BuffConfig.json"), """
                {
                  "7712101": { "_iID": 7712101, "_iBuffID": 77121, "_kChangeAttri": [] },
                  "2052001": { "_iID": 2052001, "_iBuffID": 20520, "_iDescription": [0, 0, 0, 0, 0, 1] }
                }
                """);
            string attrsPath = Path.Combine(config, "AttriMonsterConfig.json");
            var attrs = JsonNode.Parse(File.ReadAllText(attrsPath))?.AsObject() ?? throw new InvalidOperationException();
            attrs["901001"] = JsonNode.Parse("""{ "_iID": 901001, "_kAttri": [[101, 10000]] }""");
            File.WriteAllText(attrsPath, attrs.ToJsonString());
            return root;
        }

        private async Task EnterRoomAsync()
        {
            var instances = server.Service<InstanceService>();
            var room = await server.OnLoopAsync(() => Task.FromResult(instances.Create(player.SceneEntry, [player])));
            _room = room;
            Assert.True(await server.OnLoopAsync(() => instances.EnterAsync(room, player, reason: 3)));
            await bot.Inbox.WaitAsync(e => e.IsGame(MsgId.SwitchSceneLine) && SwitchSceneLineResp.Parser.ParseFrom(e.Body).SceneID == room.Id,
                TestServer.DefaultWait);
            using var ready = bot.Inbox.Expect(e => e.IsGame(MsgId.EntitySelf));
            await bot.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = room.SceneEntry });
            await ready.WaitAsync(TestServer.DefaultWait);
            await server.OnLoopAsync(() =>
            {
                player.Instances.TowerAttempt = new TowerService.Attempt
                {
                    Room = room, Floor = default, SeasonId = 1, PlayBook = 1, Spawns = [], Loaded = true,
                };
            });
        }

        public Task<(MonsterUnit Monster, long TargetId)> EngageAsync(Victim kind, float offset = 2) => server.OnLoopAsync(async () =>
        {
            var template = Monsters.Template(Npc) ?? throw new InvalidOperationException("Missing fixture monster.");
            template = template with
            {
                Aggressive = false,
                RoamDistance = 0,
                SurroundDistance = 0,
                LeashDistance = 20,
                SpeedCm = 200,
                NormalSkill = 0,
                Atk = SwingDamage,
                AttackRange = 3,
                HitPointSeconds = ImpactMs / 1000f,
                SwingIntervalMs = IntervalMs,
            };
            var p = player.Position;
            var at = new MapPoint(p.X + offset, p.Y, p.Z + 1, 0);
            var monster = _room is { } room
                ? await server.Service<InstanceService>().SpawnAsync(room, Npc, at, customTemplate: template)
                : await Monsters.SpawnSingleAsync(player.RuntimeMap, Npc, at, customTemplate: template);
            Assert.NotNull(monster);
            return (monster, await EngageTargetAsync(monster, kind, template));
        });

        private async Task<long> EngageTargetAsync(MonsterUnit monster, Victim kind, MonsterTemplate template)
        {
            var p = player.Position;
            if (kind == Victim.Companion)
            {
                var kit = new CompanionUnit.Kit(Npc, template with { Camp = CompanionUnit.PlayerCamp, MaxHp = LastingHp }, [], 0, 100, 0, 0, 0);
                _companion = new CompanionUnit(kit, World, Combat)
                {
                    Uid = CompanionUnit.UidBase + 1, RuntimeMap = player.RuntimeMap, SceneEntry = player.SceneEntry,
                    Point = 1, X = p.X, Y = p.Y, Z = p.Z, HomeX = p.X, HomeZ = p.Z, Credit = () => player, Fell = _ => Task.CompletedTask,
                };
                await World.AddUnitAsync(_companion);
                Monsters.Engage(monster, _companion);
                return _companion.Uid;
            }
            if (kind == Victim.TowerPet)
            {
                var owned = new DBPetInfo();
                owned.ListPet.Add(PetId, new PetData { PetId = PetId, Level = 1, Star = 1 });
                _pet = TowerPetUnit.Create(server.Service<GameData>(), owned, player, World, Monsters, Combat,
                    TowerPetUnit.UidBase + 1, PetId, player.InstanceId, p.X, p.Y, p.Z);
                Assert.NotNull(_pet);
                var room = _room ?? throw new InvalidOperationException("Missing tower room.");
                Assert.True(await server.Service<InstanceService>().AddPropAsync(room, _pet));
                (player.Instances.TowerAttempt ?? throw new InvalidOperationException()).Pets.Add(_pet);
                Monsters.Engage(monster, _pet);
                return _pet.Uid;
            }
            Monsters.Engage(monster, player);
            return player.Role?.Id ?? throw new InvalidOperationException("No fixture role.");
        }

        public Task SetBusyAsync(MonsterUnit monster, long until) => server.OnLoopAsync(() => { monster.BusyUntilMs = until; });

        public Task SetTowerPetRegisteredAsync(bool registered) => server.OnLoopAsync(() =>
        {
            var pet = _pet ?? throw new InvalidOperationException("Missing fixture pet.");
            var attempt = player.Instances.TowerAttempt ?? throw new InvalidOperationException("Missing fixture tower attempt.");
            if (registered) attempt.Pets.Add(pet);
            else Assert.True(attempt.Pets.Remove(pet));
        });

        public Task<BotClient> JoinPlayerAsync() => server.InWorldAsync("SwingBystander");

        public Task ChangeThreatAsync(MonsterUnit monster, BotClient other) => server.OnLoopAsync(() =>
        {
            var session = server.Service<SessionRegistry>().All().Single(s => s.Account == other.Account);
            Monsters.AddHatred(monster, session, 10_000);
            Assert.Same(session, monster.Target);
        });

        public Task KillSourceAsync(MonsterUnit monster) => server.OnLoopAsync(() => Monsters.KillAsync(monster));

        public Task StepAwayAsync(MonsterUnit monster) => server.OnLoopAsync(() =>
        {
            monster.BusyUntilMs = long.MaxValue;
            if (_companion != null) _companion.X -= 6;
            else if (_pet != null) _pet.X -= 6;
            else player.Position.X -= 6;
        });

        public Task RemoveSourceAsync(MonsterUnit monster, bool readd) => server.OnLoopAsync(async () =>
        {
            monster.BusyUntilMs = long.MaxValue;
            await World.RemoveUnitAsync(monster);
            if (readd) await World.AddUnitAsync(monster);
        });

        public Task<MonsterUnit> ReplaceSourceAsync(MonsterUnit monster) => server.OnLoopAsync(async () =>
        {
            await World.RemoveUnitAsync(monster);
            var replacement = new MonsterUnit
            {
                Uid = monster.Uid, SceneEntry = monster.SceneEntry, RuntimeMap = monster.RuntimeMap,
                X = monster.X, Y = monster.Y, Z = monster.Z, Template = monster.Template, Hp = monster.Template.MaxHp,
                Group = monster.Group, Home = monster.Home, Brain = Monsters,
            };
            await World.AddUnitAsync(replacement);
            Monsters.Engage(replacement, player);
            return replacement;
        });

        public Task RetireRoomAsync() => server.OnLoopAsync(async () =>
        {
            var room = _room ?? throw new InvalidOperationException("Missing tower room.");
            await RemoveRoomMemberAsync(room);
        });

        private async Task RemoveRoomMemberAsync(InstanceService.Room room)
        {
            var instances = server.Service<InstanceService>();
            await instances.AbandonAsync(room, player);
            Assert.True(room.IsClosed);
            Assert.Null(instances.Find(room.Id));
        }

        public Task ReaddVictimAsync(MonsterUnit monster) => server.OnLoopAsync(async () =>
        {
            var victim = (WorldUnit?)_pet ?? _companion ?? throw new InvalidOperationException();
            monster.BusyUntilMs = long.MaxValue;
            await World.RemoveUnitAsync(victim);
            await World.AddUnitAsync(victim);
        });

        public Task PauseDamageAsync(TaskCompletionSource entered, TaskCompletionSource resume) => server.OnLoopAsync(() =>
        {
            Combat.IncomingDamageAdjusters.Subscribe(async (_, _, _, damage) =>
            {
                entered.TrySetResult();
                await resume.Task;
                return damage;
            });
        });

        public Task PauseTakenAsync(TaskCompletionSource entered, TaskCompletionSource resume, TaskCompletionSource laterReaction) => server.OnLoopAsync(() =>
        {
            Combat.TakenAsync.Subscribe((_, _, _) =>
            {
                entered.TrySetResult();
                return resume.Task;
            }, order: int.MinValue);
            Combat.TakenAsync.Subscribe((_, _, _) =>
            {
                laterReaction.TrySetResult();
                return Task.CompletedTask;
            }, order: int.MaxValue);
        });

        public Task PauseLethalBuffRemovalAsync(TaskCompletionSource entered, TaskCompletionSource resume) => server.OnLoopAsync(() =>
        {
            var save = new ActiveBuff(1, AutomaticRecoveryBuff, Loop.NowMs + 5000, 5000, [], player.Role?.Id ?? 0);
            player.Buffs.Add(save);
            player.CurrentHp = 1;
            server.Service<BuffService>().Changed.Subscribe(session =>
            {
                if (session != player || player.Buffs.Contains(save)) return Task.CompletedTask;
                entered.TrySetResult();
                return resume.Task;
            });
        });

        public Task ReplaceAttachmentAsync() => server.OnLoopAsync(() =>
        {
            var lease = player.Attachment ?? throw new InvalidOperationException("Missing attachment.");
            player.Attachment = lease with { Generation = lease.Generation + 1 };
        });

        public Task ReenterSceneAsync() => server.OnLoopAsync(() => { player.SceneGeneration++; });

        public Task MoveObserverOutOfAoiAsync(MonsterUnit monster, BotClient observer) => server.OnLoopAsync(async () =>
        {
            var viewer = server.Service<SessionRegistry>().All().Single(session => session.Account == observer.Account);
            viewer.Position.X += 1000;
            await World.MoveAsync(viewer, new WalkReq(), forceTeleport: true);
            Assert.DoesNotContain(viewer, monster.Viewers);
        });

        public Task ChangeObserverLifetimeAsync(MonsterUnit monster, BotClient observer, ViewerChange change) => server.OnLoopAsync(() =>
        {
            var viewer = server.Service<SessionRegistry>().All().Single(session => session.Account == observer.Account);
            switch (change)
            {
                // During a handoff the old AOI edges can still exist until the awaited leave hooks finish.
                case ViewerChange.Scene:
                    viewer.SceneGeneration++;
                    break;
                case ViewerChange.Attachment:
                    var lease = viewer.Attachment ?? throw new InvalidOperationException("Missing observer attachment.");
                    viewer.Attachment = lease with { Generation = lease.Generation + 1 };
                    break;
                case ViewerChange.Channel:
                    var channel = new PausedFrame(viewer.Channel, CombatService.SkillHit);
                    channel.Resume.SetResult();
                    viewer.Channel = channel;
                    break;
            }
            Assert.Contains(viewer, monster.Viewers);
        });

        public Task PauseDeathClearingAsync(TaskCompletionSource entered, TaskCompletionSource resume) => server.OnLoopAsync(() =>
        {
            const int unconfiguredBuff = 7799901;
            var buff = new ActiveBuff(1, unconfiguredBuff, Loop.NowMs + 5000, 5000, [], player.Role?.Id ?? 0);
            player.Buffs.Add(buff);
            player.Buffs.Add(buff with { Guid = 2, ConfigId = unconfiguredBuff + 1 });
            player.CurrentHp = 1;
            server.Service<BuffService>().Changed.Subscribe(session =>
            {
                if (session != player || player.Buffs.Contains(buff)) return Task.CompletedTask;
                entered.TrySetResult();
                return resume.Task;
            });
        });

        public Task<int> ReadBuffCountAsync() => server.OnLoopAsync(() => Task.FromResult(player.Buffs.Count));

        public Task SetLethalHpAsync() => server.OnLoopAsync(() => { player.CurrentHp = 1; });

        public Task PauseReviveAsync(TaskCompletionSource entered, TaskCompletionSource resume) => server.OnLoopAsync(() =>
        {
            Combat.ReviveBroadcastedForTest = _ =>
            {
                entered.TrySetResult();
                return resume.Task;
            };
        });

        private static readonly MapPoint RevivePoint = new(100, 0, 100, 0);

        public Task ReviveAtPointAsync() => server.OnLoopAsync(async () =>
        {
            Assert.True(Combat.TryClaimRevive(player));
            try
            {
                Assert.True(Combat.CommitReviveClaim(player));
                await Combat.PublishReviveAsync(player, RevivePoint);
            }
            finally { Combat.ReleaseReviveClaim(player); }
        });

        public Task<bool> HasRevivedAtPointAsync() => server.OnLoopAsync(() =>
            Task.FromResult(player.Position.X == RevivePoint.X && player.Position.Z == RevivePoint.Z));

        public async Task<bool> HasAliveReviveInfoAsync()
        {
            var packets = await ReadAfterHpFenceAsync();
            return packets.Any(e => e.IsGame(CombatService.ReviveInfo)
                && !SyncClientPlayerReviveInfoNtf.Parser.ParseFrom(e.Body).BDead);
        }

        private async Task<IReadOnlyList<BotEvent>> ReadAfterHpFenceAsync()
        {
            var role = player.Role ?? throw new InvalidOperationException();
            using var fence = bot.Inbox.Expect(e => e.IsGame(CharacterService.AoiAttrChange)
                && AOIAttrChange.Parser.ParseFrom(e.Body).EntityUuid == (ulong)role.Id);
            await server.OnLoopAsync(() => server.Service<CharacterService>().SetHpSpAsync(player, null, null));
            await fence.WaitAsync(TestServer.DefaultWait);
            return bot.Inbox.Snapshot();
        }

        public async Task<(bool DeadStatus, bool ReviveInfo)> ReadDeathPacketsAsync()
        {
            var role = player.Role ?? throw new InvalidOperationException();
            var packets = await ReadAfterHpFenceAsync();
            // WorldCoreService also publishes 31024 on its own tick as soon as HP commits. The death
            // settlement sends the 31049 base update and revive offer after it finishes clearing buffs.
            bool deadStatus = packets.Where(e => e.IsGame(CombatService.EntityBaseChange))
                .Select(e => EntityBase.Parser.ParseFrom(e.Body))
                .Any(p => p.Uuid == (ulong)role.Id && p.NotifyType == EntityBase.Types.NotifyType.Base && p.State == EntityState.Dead);
            bool reviveInfo = packets.Any(e => e.IsGame(CombatService.ReviveInfo)
                && SyncClientPlayerReviveInfoNtf.Parser.ParseFrom(e.Body).BDead);
            return (deadStatus, reviveInfo);
        }

        public Task<PausedFrame> PausePlayerHpPublicationAsync() => server.OnLoopAsync(() =>
            Task.FromResult(PauseOnFrame(CharacterService.OnePropertyChange)));

        public Task<PausedFrame> PauseCompanionHitAsync(MonsterUnit monster, BotClient observer) => server.OnLoopAsync(() =>
        {
            Assert.Equal(2, monster.Viewers.Count);
            Assert.Same(player, monster.Viewers.First());
            Assert.Equal(observer.Account, monster.Viewers.Last().Account);
            return Task.FromResult(PauseOnFrame(CombatService.SkillHit));
        });

        public async Task<bool> ObserverReceivedHpAsync(BotClient observer, long targetId, long hp)
        {
            var viewer = server.Service<SessionRegistry>().All().Single(session => session.Account == observer.Account);
            var viewerId = viewer.Role?.Id ?? throw new InvalidOperationException("Missing fixture observer.");
            using var fence = observer.Inbox.Expect(e => e.IsGame(CharacterService.AoiAttrChange)
                && AOIAttrChange.Parser.ParseFrom(e.Body).EntityUuid == (ulong)viewerId);
            await server.OnLoopAsync(() => server.Service<CharacterService>().SetHpSpAsync(viewer, null, null));
            await fence.WaitAsync(TestServer.DefaultWait);
            return observer.Inbox.Snapshot().Where(e => e.IsGame(CharacterService.AoiAttrChange))
                .Select(e => AOIAttrChange.Parser.ParseFrom(e.Body))
                .Any(change => change.EntityUuid == (ulong)targetId
                    && change.Property.Any(p => p.Idx == AttributeId.Hp && p.Data == hp));
        }

        public Task<(PausedFrame, long)> PausePlayerShieldPublicationAsync() => server.OnLoopAsync(async () =>
        {
            var buffs = server.Service<BuffService>();
            await buffs.AddSupportAsync(player, TestShieldBuff, 8000, player.Role?.Id ?? 0, shieldAmount: 50);
            var shield = Assert.Single(player.Buffs, buff => buff.ConfigId == TestShieldBuff);
            Assert.Equal(50, shield.ShieldRemaining);
            return (PauseOnFrame(BuffService.BuffRemove), shield.Guid);
        });

        public Task<(PausedFrame, long)> PauseTowerShieldPublicationAsync() => server.OnLoopAsync(async () =>
        {
            var pet = _pet ?? throw new InvalidOperationException();
            var buffs = server.Service<BuffService>();
            await buffs.AddSupportAsync(pet, TestShieldBuff, 8000, pet.Uid, shieldAmount: 50);
            Assert.Equal(50, buffs.ShieldAmount(pet));
            return (PauseOnFrame(BuffService.BuffRemove), Assert.Single(buffs.UnitBuffs(pet)).Guid);
        });

        public Task<PausedFrame> PauseTimedOfferAsync() => server.OnLoopAsync(() =>
        {
            player.Buffs.Add(new ActiveBuff(1, TimedRecoveryBuff, Loop.NowMs + 5000, 5000, [], player.Role?.Id ?? 0));
            player.CurrentHp = 100;
            return Task.FromResult(PauseOnFrame(BuffService.BuffEffectCd));
        });

        public Task<bool> HasRecoveryOfferAsync() => server.OnLoopAsync(() => Task.FromResult(
            player.Combat.ImmuneDeathOffer is { BuffConfigId: TimedRecoveryBuff, BuffGuid: 1 }
            && player.Combat.BuffEffectCds.GetValueOrDefault(1) > Loop.NowMs));

        public Task<long> ReadTowerHpAsync() => server.OnLoopAsync(() => Task.FromResult(_pet?.Hp ?? -1));

        private PausedFrame PauseOnFrame(uint messageId)
        {
            var paused = new PausedFrame(player.Channel, messageId);
            player.Channel = paused;
            return paused;
        }

        public async Task WaitForImpactsAsync(MonsterUnit monster)
        {
            using var timeout = new CancellationTokenSource(TestServer.DefaultWait);
            using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
            while (await HasPendingAsync(monster))
                await poll.WaitForNextTickAsync(timeout.Token);
        }

        public async Task<bool> HasHitAsync(MonsterUnit monster, BotClient? observer = null)
        {
            // The game-channel fence arrives after any hit already sent by the loop.
            var viewer = observer == null ? player : server.Service<SessionRegistry>().All().Single(s => s.Account == observer.Account);
            var role = viewer.Role ?? throw new InvalidOperationException();
            var inbox = (observer ?? bot).Inbox;
            using var fence = inbox.Expect(e => e.IsGame(CharacterService.AoiAttrChange)
                && AOIAttrChange.Parser.ParseFrom(e.Body).EntityUuid == (ulong)role.Id);
            await server.OnLoopAsync(() => server.Service<CharacterService>().SetHpSpAsync(viewer, null, null));
            await fence.WaitAsync(TestServer.DefaultWait);
            return inbox.Snapshot().Any(e => IsHitFrom(e, monster));
        }

        public bool HasShieldRemoval(long targetId, long shieldGuid) => bot.Inbox.Snapshot()
            .Where(e => e.IsGame(CharacterService.AoiAttrChange)).Select(e => AOIAttrChange.Parser.ParseFrom(e.Body))
            .Any(change => change.EntityUuid == (ulong)targetId && change.BuffInfo?.RemoveBuffs.Contains(shieldGuid) == true);

        private static bool IsHitFrom(BotEvent e, MonsterUnit monster) => e.IsGame(CombatService.SkillHit)
            && SkillHitInfo.Parser.ParseFrom(e.Body).SrcID == monster.Uid;

        public Task<long> ReadHpAsync() => server.OnLoopAsync(() =>
            Task.FromResult(_companion?.Hp ?? _pet?.Hp ?? player.CurrentHp ?? server.Service<CharacterService>().Stats(player)[AttributeId.Hp]));

        public Task<long> ReadPlayerEntityHpAsync() => server.OnLoopAsync(() => Task.FromResult(
            RoleSessionService.PlayerEntity(player).Property.Single(p => p.Idx == AttributeId.Hp).Data));

        public Task<bool> HasPendingAsync(MonsterUnit monster) => server.OnLoopAsync(() =>
            Task.FromResult(Combat.HasPendingMapWork(monster.RuntimeMap)));

        public Task AdvanceAsync(int ms) => server.AdvanceAsync(TimeSpan.FromMilliseconds(ms));

        public async Task<SkillHitInfo> HitAsync(MonsterUnit monster)
        {
            var evt = await bot.Inbox.WaitAsync(e => IsHitFrom(e, monster), TestServer.DefaultWait);
            return SkillHitInfo.Parser.ParseFrom(evt.Body);
        }

        public async Task<UseInSkillInfo> TimelineAsync(MonsterUnit monster, long sessionId)
        {
            var evt = await bot.Inbox.WaitAsync(e => e.IsGame(CombatService.UseInSkill)
                && UseInSkillInfo.Parser.ParseFrom(e.Body) is var timeline && timeline.SrcID == monster.Uid
                && timeline.SessionId == sessionId, TestServer.DefaultWait);
            return UseInSkillInfo.Parser.ParseFrom(evt.Body);
        }

        public async ValueTask DisposeAsync()
        {
            await bot.DisposeAsync();
            await server.DisposeAsync();
            if (fixturePath != null) Directory.Delete(fixturePath, recursive: true);
        }
    }

    private sealed class PausedFrame(IGameChannel inner, uint messageId) : IGameChannel
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool AcceptsOutbound => inner.AcceptsOutbound;
        public string Remote => inner.Remote;
        public System.Net.IPAddress? LocalAddress => inner.LocalAddress;
        public Ro3Emu.Server.Diagnostics.ConnectionMetrics? Metrics => inner.Metrics;
        public bool PeerClosed => inner.PeerClosed;
        public bool Encrypted => inner.Encrypted;
        public object? Session { get => inner.Session; set => inner.Session = value; }
        public Task SendAsync(ushort index, IMessage message) => inner.SendAsync(index, message);

        public async Task SendFrameAsync(byte[] frame)
        {
            if (!Entered.Task.IsCompleted && BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4)) == GameGateServer.EntityMessageOut)
            {
                var envelope = Phonest.Proto.EntityMessage.Parser.ParseFrom(frame.AsSpan(6));
                if (BinaryPrimitives.ReadUInt32LittleEndian(envelope.Parameters.Span) == messageId)
                {
                    // The first notification has been queued; suspend before its publisher reaches the follow-up.
                    await inner.SendFrameAsync(frame);
                    Entered.TrySetResult();
                    await Resume.Task;
                    return;
                }
            }
            await inner.SendFrameAsync(frame);
        }

        public void Abort() => inner.Abort();
        public void AbortAfterFlush() => inner.AbortAfterFlush();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
