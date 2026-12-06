using System.Globalization;
using System.Text.Json.Nodes;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    private const int CellarLethalMonster = 16320100;
    private const int CellarLethalAttributes = 9814;

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task PrivateDungeonDefeatClosesBeforeRevivalOrMaintenance(int wave, bool revive)
    {
        using var fixture = new DungeonFixture();
        MakeCellarWaveLethal(fixture, wave);
        var clock = CreateFakeClock();
        await using var host = await StartSyntheticAsync(fixture.Configure, clock);
        await using var player = await host.InWorldAsync("CellarDefeated");
        await ComeOfLevel(host, player);
        var session = host.Session(player);
        var outside = session.RuntimeMap;
        var returnPoint = session.Position.Clone();
        var run = await EnterCellar(host, player);
        var attacker = await TakeLethalCellarHit(host, player, run, wave);
        var deathTime = clock.GetUtcNow();
        if (revive)
        {
            await ReviveInCellar(host, player);
            Assert.Equal(run.Map, session.RuntimeMap);
            Assert.False(run.IsLive);
            await AssertOutsideLineHit(host, player, attacker);
        }
        Assert.Equal(deathTime, clock.GetUtcNow());
        await ReturnFromCellar(host, player, run, outside);
        Assert.Equal(returnPoint, session.Position);
        Assert.False(session.Dead);
        Assert.True(session.CurrentHp > 0);
        Assert.Equal(wave, run.WaveIndex);
        AssertCellarDefeatOutcome(host, run, rewardAdmitted: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateDungeonDefeatDuringFinalHitPreservesOnlyAdmittedReward(bool rewardAdmitted)
    {
        using var fixture = new DungeonFixture();
        SetCellarPlayerHealth(fixture);
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("CellarFinalHit");
        await ComeOfLevel(host, player);
        var session = host.Session(player);
        var outside = session.RuntimeMap;
        var opening = CellarEconomy(host, fixture);
        var run = await EnterCellar(host, player);
        var target = await AdvanceCellarToFinalEnemy(host, player, run);

        await DefeatDuringCellarHit(host, player, target, rewardAdmitted);
        Assert.True(run.Closing);
        Assert.False(target.KillObserversStarted);
        Assert.Equal(rewardAdmitted, target.DeathDurable);
        await AssertOutsideLineHit(host, player, target);
        await ReturnFromCellar(host, player, run, outside);
        AssertCellarDefeatOutcome(host, run, rewardAdmitted);
        if (rewardAdmitted) AssertCellarLedger(host, fixture, opening, run);
        else Assert.Equal(opening.Cut.CommitSequence, CellarEconomy(host, fixture).Cut.CommitSequence);
    }

    private static async Task DefeatDuringCellarHit(TestServer host, BotClient player, MonsterUnit target, bool rewardAdmitted)
    {
        var combat = host.Service<CombatService>();
        var session = host.Session(player);
        var accounts = host.Service<AccountStore>();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task HoldHit()
        {
            held.TrySetResult();
            return release.Task;
        }

        using var hitBarrier = combat.BeforeKilled.Subscribe((_, monster) =>
            !rewardAdmitted && monster == target ? HoldHit() : Task.CompletedTask, order: -100);
        accounts.BeforeOwnedCommitForTest = label =>
            rewardAdmitted && label == "economy/" + EconomyMutation.CrfDungeonReward ? HoldHit() : Task.CompletedTask;
        var row = host.Service<GameData>().Row("SkillConfig", Attack) ?? throw new InvalidOperationException("Cellar attack is missing.");
        var hit = host.OnLoopAsync(() => combat.CastExtraAsync(session, row, [target]));
        try
        {
            await held.Task.WaitAsync(DefaultWait);
            Assert.Equal(0, target.Hp);
            Assert.Equal(rewardAdmitted, target.RewardSettlement != null);
            if (rewardAdmitted)
            {
                // Drive the immune-death decline callback while the admitted exchange holds the character lock.
                await host.OnLoopAsync(() =>
                {
                    session.CurrentHp = 0;
                    return combat.PlayerDiesAsync(session);
                }).WaitAsync(DefaultWait);
            }
            else
            {
                await host.OnLoopAsync(() => combat.EnvironmentDamageAsync(session, 1_000_000)).WaitAsync(DefaultWait);
            }
            Assert.True(target.EncounterUnavailable);
            await host.UntilAsync(() => target.Removed, "defeat removed the actors while the final hit was suspended");
            Assert.False(target.CrfDungeon?.ClearCommitted);
            Assert.Equal(0, CellarSourceCount(host));
            if (!rewardAdmitted) await ReviveInCellar(host, player);
        }
        finally
        {
            accounts.BeforeOwnedCommitForTest = null;
            release.TrySetResult();
        }
        if (rewardAdmitted) await hit.WaitAsync(DefaultWait);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hit.WaitAsync(DefaultWait));
    }

    private static async Task<MonsterUnit> TakeLethalCellarHit(TestServer host, BotClient player, CrfDungeonRun run, int wave)
    {
        var combat = host.Service<CombatService>();
        var session = host.Session(player);
        var incoming = new TaskCompletionSource<MonsterUnit>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closedAtHit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hold = combat.IncomingDamageAdjusters.Subscribe(async (monster, target, _, damage) =>
        {
            if (target != session || monster.CrfDungeon != run || monster.Template.NpcId != CellarLethalMonster) return damage;
            if (!incoming.TrySetResult(monster)) return 0;
            await release.Task;
            return damage;
        });
        using var observe = combat.Taken.Subscribe((monster, target, _, lethal) =>
        {
            if (monster.CrfDungeon == run && target == session && lethal)
                closedAtHit.TrySetResult(run.Closing && run.Wave.All(actor => actor.EncounterUnavailable));
        });
        try
        {
            if (wave == 1)
            {
                await KillWatchTarget(host, player, Assert.Single(run.Wave));
                await host.AdvanceAsync(TimeSpan.FromMilliseconds(200));
                await host.UntilAsync(() => run.WaveReady && run.WaveIndex == wave, "the second wave is ready");
            }
            Assert.Equal(wave + 1, run.Wave.Count);
            Assert.All(run.Wave, actor => Assert.Equal(CellarLethalMonster, actor.Template.NpcId));
            for (int i = 0; i < 80 && !incoming.Task.IsCompleted; ++i)
                await host.AdvanceAsync(TimeSpan.FromMilliseconds(50));
            Assert.True(incoming.Task.IsCompleted, "The aggressive dungeon monster should admit a swing.");
        }
        finally { release.TrySetResult(); }
        var death = await NextAsync(player, CombatService.ReviveInfo, SyncClientPlayerReviveInfoNtf.Parser, packet => packet.BDead);
        Assert.Equal(session.SceneEntry, death.SceneEntry);
        Assert.True(await closedAtHit.Task.WaitAsync(DefaultWait));
        Assert.True(session.Dead);
        return await incoming.Task;
    }

    private static async Task ReviveInCellar(TestServer host, BotClient player)
    {
        var session = host.Session(player);
        var combat = host.Service<CombatService>();
        await host.OnLoopAsync(() => combat.WaitForReviveAvailabilityAsync(session)).WaitAsync(DefaultWait);
        await player.SendGameAsync(CombatService.Relive, new EntityReliveReq());
        Assert.Equal(0, (await NextAsync(player, CombatService.Relive, EntityReliveAck.Parser)).Result);
        Assert.False(session.Dead);
    }

    private static void AssertCellarDefeatOutcome(TestServer host, CrfDungeonRun run, bool rewardAdmitted)
    {
        Assert.True(run.Closing && run.Room.Closed);
        Assert.Equal(rewardAdmitted, run.ClearCommitted);
        Assert.All(run.Wave, actor => Assert.True(actor.EncounterUnavailable && actor.Removed));
        Assert.Equal(rewardAdmitted ? 1 : 0, CellarSourceCount(host));
        Assert.Equal(rewardAdmitted ? 3 : 0, WatchSupply(host, run.Member.Role.Id));
    }

    private static void SetCellarPlayerHealth(DungeonFixture fixture) =>
        fixture.Merchant.Compatibility.Write("config/JobConfig.json", """{"1000":{"_iID":1000,"_iJobRank":1,"_kAttri":[[101,100]]}}""");

    private static void MakeCellarWaveLethal(DungeonFixture fixture, int wave)
    {
        SetCellarPlayerHealth(fixture);
        var catalogue = fixture.Merchant.Compatibility;
        var npcs = ReadTable(catalogue, "NPCConfig");
        npcs[CellarLethalMonster.ToString(CultureInfo.InvariantCulture)] = JsonNode.Parse($$"""
            { "_iID": {{CellarLethalMonster}}, "_iNPCType": 1, "_iNPCSubType": 1, "_iLevel": 1,
              "_iAttribute": {{CellarLethalAttributes}}, "_iCamp": 2, "_iSpeed": 0, "_iAI": 20000004 }
            """);
        catalogue.Write("config/NPCConfig.json", npcs.ToJsonString());
        var attributes = ReadTable(catalogue, "AttriMonsterConfig");
        attributes[CellarLethalAttributes.ToString(CultureInfo.InvariantCulture)] = JsonNode.Parse($$"""
            { "_iID": {{CellarLethalAttributes}}, "_kAttri": [[101, 10], [103, 1000000]] }
            """);
        catalogue.Write("config/AttriMonsterConfig.json", attributes.ToJsonString());
        var manifest = Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(fixture.Manifest)));
        var dungeon = Assert.IsType<JsonObject>(Assert.Single(Assert.IsType<JsonArray>(manifest["dungeons"])));
        var waves = Assert.IsType<JsonArray>(dungeon["waves"]);
        Assert.IsType<JsonObject>(waves[wave])["monsterTemplateId"] = CellarLethalMonster;
        File.WriteAllText(fixture.Manifest, manifest.ToJsonString());
    }
}
