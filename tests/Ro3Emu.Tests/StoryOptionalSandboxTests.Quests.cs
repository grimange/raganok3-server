using System.Net.NetworkInformation;
using System.Text.Json;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.LoadTest;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    private const int AcceptQuest = 9833, TurnInQuest = 9834, QuestPrize = 3990003;
    private const string QuestKey = Trail + "/clear-the-crossing";
    private const string Briefing = "Help Mira clear the trail patrol before dusk.";

    [Fact]
    public async Task QuestUsesNpcAndCombatRoutesWithRoleSpawnAndLineScope()
    {
        using var pack = new PackFixture(quest: true);
        await using var host = await StartSyntheticAsync(pack.Configure);
        long role;
        await using (var player = await host.InWorldAsync("Hunter"))
        {
            role = (long)player.Self!.Uuid;
            await AssertSandboxSync(player, TaskService.FirstTask, guide: 0);
            await DiscoverQuestNpc(host, player);
            await QuestNotice(host, player, TrailInput, Briefing);
            Assert.Null(await QuestProgress(host, role));
            await AssertNpcReply(player, QuestRequest(host, TurnInQuest), ErrorCodes.TaskRequirements);
            await QuestNotice(host, player, AcceptQuest, "Quest progress 0/2.");
            await AssertExcludedQuestKills(host, player);
            await HuntPackMonster(host, player);
            await QuestNotice(host, player, TrailInput, Briefing + "\nQuest progress 1/2.");
            await AssertNpcReply(player, QuestRequest(host, TurnInQuest), ErrorCodes.TaskRequirements);
        }
        await WaitForLogout(host);
        await using var returning = await host.InWorldAsync("Hunter", create: false);
        await QuestNotice(host, returning, TrailInput, Briefing + "\nQuest progress 1/2.");
        await returning.WalkAsync(11, 0, 11, stop: true);
        await host.UntilAsync(() => host.Session(returning).Position.Z == 11, "walk to the authored patrol");
        await HuntPackMonster(host, returning);
        await returning.WalkAsync(11, 0, 10, stop: true);
        await host.UntilAsync(() => host.Session(returning).Position.Z == 10, "return to the quest NPC");
        await QuestNotice(host, returning, TurnInQuest, "Quest completed.");
        var reward = await NextAsync(returning, CharacterService.GetRewardNotify, GetRewardNotify.Parser,
            packet => packet.Rewards.Any(r => r.ItemEntry == QuestPrize));
        Assert.Equal(3, Assert.Single(reward.Rewards).Stack);
        await QuestNotice(host, returning, TurnInQuest, "Quest completed.");
        Assert.Equal(3, DurableQuestReward(host, role));
        Assert.Equal(new CrfQuestProgress(2, true), await QuestProgress(host, role));
        AssertEmptyTasks(host.Service<RoleStore>(), role);
    }

    [Fact]
    public async Task QuestSettlementRecoversFailedWritesAndLostAcknowledgements()
    {
        using var pack = new PackFixture(quest: true);
        await using var host = await StartSyntheticAsync(pack.Configure);
        var catalog = EconomyCatalog.Load(pack.Compatibility.Root);
        long role;
        MonsterUnit original;
        EconomySnapshot opening;
        await using (var player = await host.InWorldAsync("Recovery"))
        {
            role = (long)player.Self!.Uuid;
            opening = S3EconomyReader.Read(host.DataDir, catalog);
            await AssertAcceptanceRetry(host, player, role);
            original = await AssertKillRetry(host, player, role);
        }
        await host.RestartAsync();
        await using (var player = await host.InWorldAsync("Recovery", create: false))
        {
            await ReplayOriginalKill(host, player, original);
            await QuestNotice(host, player, TrailInput, Briefing + "\nQuest progress 1/2.");
            await HuntPackMonster(host, player);
            await AssertTurnInRetry(host, player, role);
        }
        await host.RestartAsync();
        await using var returning = await host.InWorldAsync("Recovery", create: false);
        await QuestNotice(host, returning, TurnInQuest, "Quest completed.");
        Assert.Equal(new CrfQuestProgress(2, true), await QuestProgress(host, role));
        Assert.Equal(3, DurableQuestReward(host, role));
        AssertQuestLedger(host, catalog, opening, role, original);
    }

    [Fact]
    public async Task QuestPackEditsTakeEffectAfterRestart()
    {
        using var pack = new PackFixture(quest: true);
        await using var host = await StartSyntheticAsync(pack.Configure);
        await using (var player = await host.InWorldAsync("Author"))
        {
            await QuestNotice(host, player, TrailInput, Briefing);
            await QuestNotice(host, player, AcceptQuest, "Quest progress 0/2.");
            await HuntPackMonster(host, player);
        }
        const string Revised = "Mira now needs three scouts driven away.";
        pack.Replace(Briefing, Revised);
        pack.Replace("\"killCount\": 2", "\"killCount\": 3");
        pack.Replace("\"count\": 3", "\"count\": 5");
        pack.Replace("\"respawnSeconds\": 3", "\"respawnSeconds\": 1");
        pack.Replace("\"x\": 11, \"y\": 0, \"z\": 10", "\"x\": 13, \"y\": 0, \"z\": 10");
        await host.RestartAsync();
        await using var returning = await host.InWorldAsync("Author", create: false);
        Assert.Equal(13, QuestNpc(host).X);
        var map = host.Service<WorldData>().Map(Field);
        Assert.Equal(1, Assert.Single(map!.SpawnGroups, g => g.CrfOwner != null).RespawnSeconds);
        await QuestNotice(host, returning, TrailInput, Revised + "\nQuest progress 1/3.");
        await HuntPackMonster(host, returning);
        await AssertNpcReply(returning, QuestRequest(host, TurnInQuest), ErrorCodes.TaskRequirements);
        await HuntPackMonster(host, returning);
        await QuestNotice(host, returning, TurnInQuest, "Quest completed.");
        Assert.Equal(5, DurableQuestReward(host, (long)returning.Self!.Uuid));
    }

    [Theory]
    [InlineData("\"npcId\": \"trail-guide\"", "\"npcId\": \"other\"", "quest.npcId")]
    [InlineData("\"spawnId\": \"trail-patrol\"", "\"spawnId\": \"other\"", "quest.objective.spawnId")]
    [InlineData("\"killCount\": 2", "\"killCount\": 0", "quest.objective.killCount")]
    [InlineData("\"killCount\": 2", "\"killCount\": 1, \"killCount\": 2", "killCount")]
    [InlineData("\"killCount\": 2", "\"killCount\": 2, \"type\": \"script\"", "type")]
    [InlineData("\"itemId\": 3990003", "\"itemId\": 42", "quest.reward.itemId")]
    [InlineData("\"count\": 3", "\"count\": -1", "quest.reward.count")]
    [InlineData("\"turnInInteractionId\": 9834", "\"turnInInteractionId\": 9832", "quest.presentation")]
    [InlineData(Briefing, " ", "quest.briefing")]
    public async Task QuestsRejectInvalidDefinitionsBeforeListeners(string from, string to, string property)
    {
        using var pack = new PackFixture(quest: true);
        pack.Replace(from, to);
        await using var host = CreateSyntheticUnstarted(pack.Configure, args: ["--servicesStartConcurrently=true"]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(host.StartAsync);
        Assert.Contains(property, error.Message, StringComparison.Ordinal);
        int[] ports = [host.HttpPort, host.MicroGatePort, host.GameGatePort];
        Assert.DoesNotContain(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(), e => ports.Contains(e.Port));
    }

    private static async Task DiscoverQuestNpc(TestServer host, BotClient player)
    {
        await player.SendGameAsync(MsgId.ClientEnterMainUi, new ClientEnterRes());
        await NextAsync(player, MsgId.ClientEnterMainUi, ClientEnterRes.Parser);
        var npc = QuestNpc(host);
        Assert.Contains(player.Inbox.Snapshot().Where(p => p.IsGame(GameAoiSink.SyncAoiView))
            .SelectMany(p => AoIViewChangeData.Parser.ParseFrom(p.Body).Bases),
            actor => actor.Uuid == (ulong)npc.Uid && actor.Name == "Mira of the Crossing");
        await AssertRefusedPackRequests(host, player, npc, QuestRequest(host, AcceptQuest));
        await host.OnLoopAsync(() => host.Service<SceneService>().TeleportInMapAsync(host.Session(player), new MapPoint(11, 0, 10, 0)));
    }

    private static WorldNpc QuestNpc(TestServer host) =>
        Assert.Single(PackField(host).Npcs, n => n.CrfInput?.Action.Npc == new CrfContentId(Trail, "trail-guide"));

    private static NpcInteractionReq QuestRequest(TestServer host, int interaction) =>
        new() { NpcUid = QuestNpc(host).Uid, InteractionId = interaction, SceneConfigId = Field };

    private static async Task QuestNotice(TestServer host, BotClient player, int interaction, string notice)
    {
        await AssertNpcReply(player, QuestRequest(host, interaction), 0);
        Assert.Equal(notice, (await NextAsync(player, MsgId.BroadcastNotify, BroadCastNotify.Parser)).Content);
    }

    private static async Task<CrfQuestProgress?> QuestProgress(TestServer host, long role)
    {
        var stored = await host.Service<RoleStore>().ReadCrfQuestsAsync(role);
        return stored == null ? null : JsonSerializer.Deserialize<Dictionary<string, CrfQuestProgress>>(stored)?.GetValueOrDefault(QuestKey);
    }

    private static int DurableQuestReward(TestServer host, long role) =>
        host.Service<ItemStore>().Load(role).Where(i => i.Entry == QuestPrize).Sum(i => i.Stack);

    private static async Task AssertExcludedQuestKills(TestServer host, BotClient player)
    {
        var role = (long)player.Self!.Uuid;
        var first = RuntimeMapKey.Public(Field);
        var second = RuntimeMapKey.Public(Field, 2);
        await host.OnLoopAsync(() => host.Service<MonsterService>().EnsureSpawnedAsync(second));
        var otherLine = await host.OnLoopAsync(() => Task.FromResult(PackMonster(host, second)));
        await player.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = Attack, TargetId = otherLine.Uid });
        Assert.Equal(ErrorCodes.SkillTargetInvalid, (await NextAsync(player, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        Assert.False(otherLine.Dead);

        var stock = await host.OnLoopAsync(() => Task.FromResult(Assert.Single(host.Service<World>().AllUnits().OfType<MonsterUnit>(),
            m => m.RuntimeMap == first && m.Template.NpcId == Monster && m.Group.CrfOwner == null)));
        await KillThroughRoute(host, player, stock);
        await using var other = await host.InWorldAsync("Other");
        await QuestNotice(host, other, AcceptQuest, "Quest progress 0/2.");
        await HuntPackMonster(host, other);
        Assert.Equal(new CrfQuestProgress(1, false), await QuestProgress(host, (long)other.Self!.Uuid));
        Assert.Equal(new CrfQuestProgress(0, false), await QuestProgress(host, role));
    }

    private static async Task HuntPackMonster(TestServer host, BotClient player)
    {
        MonsterUnit? target = null;
        await host.UntilAsync(() => (target = host.Service<World>().AllUnits().OfType<MonsterUnit>()
            .SingleOrDefault(m => m.RuntimeMap == host.Session(player).RuntimeMap && m.Group.CrfOwner != null && !m.Dead)) != null,
            "a living authored spawn");
        await KillThroughRoute(host, player, Assert.IsType<MonsterUnit>(target));
    }

    private static async Task<CastSkillRsp> AttackThroughRoute(TestServer host, BotClient player, MonsterUnit monster)
    {
        var session = host.Session(player);
        await host.UntilAsync(() => host.Loop.NowMs >= session.SwingLockUntilMs
            && (session.SkillCast is not { Cancelled: false } swing || host.Loop.NowMs >= swing.StartMs + swing.ChantMs + swing.ActionMs),
            "the previous cast and normal attack lock expired");
        await player.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = Attack, TargetId = monster.Uid });
        var cast = await NextAsync(player, CombatService.UseSkill, CastSkillRsp.Parser);
        Assert.Equal(0, cast.Result);
        return cast;
    }

    private static async Task KillThroughRoute(TestServer host, BotClient player, MonsterUnit monster)
    {
        await AttackThroughRoute(host, player, monster);
        await host.UntilAsync(() => monster.Dead, "the original combat actor retired after its committed death");
    }

    private static void RefuseQuestWrite(AccountStore accounts) => FixtureSql.Execute(accounts, """
        CREATE TRIGGER refuse_crf BEFORE UPDATE OF crf_quests ON role
        BEGIN SELECT RAISE(ABORT, 'refused CRF state write'); END
        """);

    private static void AllowQuestWrite(AccountStore accounts) => FixtureSql.Execute(accounts, "DROP TRIGGER refuse_crf");

    private static async Task AssertAcceptanceRetry(TestServer host, BotClient player, long role)
    {
        var accounts = host.Service<AccountStore>();
        RefuseQuestWrite(accounts);
        try
        {
            await AssertNpcReply(player, QuestRequest(host, AcceptQuest), ErrorCodes.Unknown);
            Assert.Null(await QuestProgress(host, role));
            await QuestNotice(host, player, TrailInput, Briefing);
        }
        finally { AllowQuestWrite(accounts); }

        int writes = 0;
        accounts.BeforeOwnedCommitForTest = label =>
        {
            if (label == CrfQuestService.AcceptLabel) Interlocked.Increment(ref writes);
            return Task.CompletedTask;
        };
        try
        {
            await QuestNotice(host, player, AcceptQuest, "Quest progress 0/2.");
            await QuestNotice(host, player, AcceptQuest, "Quest progress 0/2.");
            Assert.Equal(1, writes);
        }
        finally { accounts.BeforeOwnedCommitForTest = null; }
        Assert.Equal(new CrfQuestProgress(0, false), await QuestProgress(host, role));
    }

    private static async Task<MonsterUnit> AssertKillRetry(TestServer host, BotClient player, long role)
    {
        var accounts = host.Service<AccountStore>();
        var session = host.Session(player);
        var monster = await host.OnLoopAsync(() => Task.FromResult(PackMonster(host, session.RuntimeMap)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RefuseQuestWrite(accounts);
        accounts.BeforeOwnedCommitForTest = label =>
        {
            if (label != "economy/monster-kill") return Task.CompletedTask;
            entered.TrySetResult();
            return release.Task;
        };
        try
        {
            var cast = await AttackThroughRoute(host, player, monster);
            await entered.Task.WaitAsync(DefaultWait);
            await host.OnLoopAsync(() => { session.Attack = null; });
            Assert.False(monster.Dead);
            Assert.Equal(new CrfQuestProgress(0, false), await QuestProgress(host, role));
            Assert.DoesNotContain(player.Inbox.Snapshot(), p => p.IsGame(CombatService.SkillHit)
                && SkillHitInfo.Parser.ParseFrom(p.Body).SessionId == cast.SessionId);
            release.TrySetResult();
            await host.UntilAsync(() => !monster.Dead && monster.Hp > 0 && monster.RewardCommit == null, "unpublished death rolled back");
            Assert.Equal(new CrfQuestProgress(0, false), await QuestProgress(host, role));
            Assert.False(await host.Service<RoleStore>().RewardSourceCommittedAsync(monster.RewardSource!.Key));
        }
        finally
        {
            release.TrySetResult();
            accounts.BeforeOwnedCommitForTest = null;
            AllowQuestWrite(accounts);
        }
        var source = monster.RewardSource;
        accounts.FailNextEconomyAcknowledgementForTest();
        await KillThroughRoute(host, player, monster);
        Assert.Equal(source, monster.RewardSource);
        Assert.Equal(new CrfQuestProgress(1, false), await QuestProgress(host, role));
        return monster;
    }

    private static async Task ReplayOriginalKill(TestServer host, BotClient player, MonsterUnit original)
    {
        Assert.True(await host.Service<RoleStore>().RewardSourceCommittedAsync(original.RewardSource!.Key));
        await host.OnLoopAsync(async () =>
        {
            original.RewardCommit = null;
            original.RewardSettlement = null;
            await host.Service<RewardService>().PrepareKilledAsync(host.Session(player), original);
        });
    }

    private static async Task AssertTurnInRetry(TestServer host, BotClient player, long role)
    {
        var accounts = host.Service<AccountStore>();
        RefuseQuestWrite(accounts);
        try
        {
            await AssertNpcReply(player, QuestRequest(host, TurnInQuest), ErrorCodes.Unknown);
            Assert.Equal(0, DurableQuestReward(host, role));
            Assert.Equal(new CrfQuestProgress(2, false), await QuestProgress(host, role));
        }
        finally { AllowQuestWrite(accounts); }

        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accounts.BeforeOwnedApplyForTest = label =>
        {
            if (label != "economy/" + EconomyMutation.CrfQuestTurnIn) return Task.CompletedTask;
            committed.TrySetResult();
            return publish.Task;
        };
        try
        {
            var priorPackets = player.Inbox.Snapshot().Count;
            await player.SendGameAsync(SceneService.NpcInteraction, QuestRequest(host, TurnInQuest));
            await committed.Task.WaitAsync(DefaultWait);
            Assert.Equal(3, DurableQuestReward(host, role));
            Assert.Equal(new CrfQuestProgress(2, true), await QuestProgress(host, role));
            Assert.DoesNotContain(player.Inbox.Snapshot().Skip(priorPackets), packet => packet.IsGame(SceneService.NpcInteraction));
            await player.DropGameAsync(BotDrop.Abrupt);
        }
        finally { accounts.BeforeOwnedApplyForTest = null; publish.TrySetResult(); }
    }

    private static void AssertQuestLedger(TestServer host, EconomyCatalog catalog, EconomySnapshot opening, long role, MonsterUnit original)
    {
        var closing = S3EconomyReader.Read(host.DataDir, catalog);
        Assert.DoesNotContain(closing.Issues, issue => issue.Key.Contains("crf_quests", StringComparison.Ordinal));
        var ledger = Assert.IsType<EconomyLedgerWindow>(
            S3EconomyReader.ReadLedger(host.DataDir, catalog, opening, closing));
        Assert.DoesNotContain(ledger.Issues, issue => issue.Kind == EconomyIssueKind.Corruption);
        var turnIn = Assert.Single(ledger.Receipts, r => r.CommandKind == EconomyMutation.CrfQuestTurnIn);
        Assert.Equal($"crf-quest/{role}/{QuestKey}", Assert.Single(turnIn.SourceKeys!));
        Assert.Single(ledger.Receipts, r => r.SourceKeys?.Contains(original.RewardSource!.Key) == true);
        var grant = Assert.Single(ledger.Legs, leg => leg.SourceKey == $"crf-quest/{role}/{QuestKey}");
        Assert.Equal(EconomyReason.QuestReward, grant.Reason);
        Assert.Equal(3, grant.Delta);
    }
}
