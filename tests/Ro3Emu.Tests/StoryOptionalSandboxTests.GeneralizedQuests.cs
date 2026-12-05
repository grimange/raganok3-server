using System.Text.Json;
using System.Text.Json.Nodes;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.LoadTest;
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
    private const string SurveyPack = "crossing-quests", RidgeQuests = "ridge-quests";
    private const string Survey = SurveyPack + "/survey", Repeat = RidgeQuests + "/patrol", Successor = RidgeQuests + "/ridge-finish";

    [Fact]
    public async Task GeneralizedQuestsShareCreditAndEnforceCrossPackChain()
    {
        using var packs = new GeneralQuestFixture();
        await using var host = await StartSyntheticAsync(packs.Configure);
        await using var player = await host.InWorldAsync("CrossPack");
        host.Service<RewardService>().ResolveKillForTest = (_, _) => ([], 0, 0);
        long role = (long)player.Self!.Uuid;
        await AssertNpcReply(player, AuthoredRequest(host, Successor, AcceptQuest, 1), ErrorCodes.TaskRequirements);
        await AssertNpcReply(player, AuthoredRequest(host, Survey, AcceptQuest, 0), ErrorCodes.TaskRequirements);
        await AuthoredNotice(host, player, Survey, AcceptQuest, 1, "Attempt 1.");
        await AuthoredNotice(host, player, Repeat, AcceptQuest, 1, "Attempt 1.");
        await HuntPackMonster(host, player);
        await AssertGeneralBook(host, role, scout: 1, secure: 1, attempt: 1, repeatKills: 1);
        await AssertNpcReply(player, AuthoredRequest(host, Survey, TurnInQuest, 1), ErrorCodes.TaskRequirements);

        await HuntPackMonster(host, player);
        await AssertGeneralBook(host, role, scout: 1, secure: 2, attempt: 1, repeatKills: 1);
        await AuthoredNotice(host, player, Survey, TurnInQuest, 1, "Quest completed.");
        await AssertNpcReply(player, AuthoredRequest(host, Successor, AcceptQuest, 1), ErrorCodes.TaskRequirements);
        await ComeOfLevel(host, player);
        await AuthoredNotice(host, player, Successor, TrailInput, 0, "Accept attempt 1.");
        await AuthoredNotice(host, player, Successor, AcceptQuest, 1, "Attempt 1.");
        await HuntPackMonster(host, player);
        await AuthoredNotice(host, player, Successor, TurnInQuest, 1, "Quest completed.");
        Assert.Equal(4, DurableQuestReward(host, role));

        await using var unrelated = await host.InWorldAsync("NoPrerequisite");
        await ComeOfLevel(host, unrelated);
        await AssertNpcReply(unrelated, AuthoredRequest(host, Successor, AcceptQuest, 1), ErrorCodes.TaskRequirements);
        await AssertNpcReply(unrelated, AuthoredRequest(host, Survey, TurnInQuest, 1), ErrorCodes.TaskRequirements);
        Assert.Empty(await GeneralBook(host, (long)unrelated.Self!.Uuid));
    }

    [Fact]
    public async Task GeneralizedRepeatAttemptsSurviveFailuresRestartAndStaleReplay()
    {
        using var packs = new GeneralQuestFixture();
        await using var host = await StartSyntheticAsync(packs.Configure);
        var catalog = EconomyCatalog.Load(packs.Base.Compatibility.Root);
        long role;
        MonsterUnit original;
        EconomySnapshot opening;
        await using (var player = await host.InWorldAsync("RepeatAttempts"))
        {
            role = (long)player.Self!.Uuid;
            opening = S3EconomyReader.Read(host.DataDir, catalog);
            await AuthoredNotice(host, player, Survey, AcceptQuest, 1, "Attempt 1.");
            await AuthoredNotice(host, player, Repeat, AcceptQuest, 1, "Attempt 1.");
            original = await RollBackGeneralizedKill(host, player);
            await AssertGeneralBook(host, role, scout: 0, secure: 0, attempt: 1, repeatKills: 0);
            var source = original.RewardSource;
            host.Service<AccountStore>().FailNextEconomyAcknowledgementForTest();
            await KillThroughRoute(host, player, original);
            Assert.Equal(source, original.RewardSource);
            await AssertGeneralBook(host, role, scout: 1, secure: 1, attempt: 1, repeatKills: 1);
            await LoseRepeatTurnInResponse(host, player, role);
        }
        await host.RestartAsync();
        await using (var player = await host.InWorldAsync("RepeatAttempts", create: false))
        {
            await AuthoredNotice(host, player, Repeat, TurnInQuest, 1, "Quest completed.");
            await AuthoredNotice(host, player, Repeat, TrailInput, 0, "Accept attempt 2.");
            await AssertNpcReply(player, AuthoredRequest(host, Repeat, AcceptQuest, 1), ErrorCodes.TaskRequirements);
            await AuthoredNotice(host, player, Repeat, AcceptQuest, 2, "Attempt 2.");
        }
        await host.RestartAsync();
        await using var returning = await host.InWorldAsync("RepeatAttempts", create: false);
        await ReplayOriginalKill(host, returning, original);
        await AssertGeneralBook(host, role, scout: 1, secure: 1, attempt: 2, repeatKills: 0);
        await HuntPackMonster(host, returning);
        await AssertNpcReply(returning, AuthoredRequest(host, Repeat, TurnInQuest, 1), ErrorCodes.TaskRequirements);
        await AssertGeneralBook(host, role, scout: 1, secure: 2, attempt: 2, repeatKills: 1);
        await AuthoredNotice(host, returning, Repeat, TurnInQuest, 2, "Quest completed.");
        await AuthoredNotice(host, returning, Repeat, TurnInQuest, 2, "Quest completed.");
        Assert.Equal(6, DurableQuestReward(host, role));
        AssertRepeatLedger(host, catalog, opening, role, original);
    }

    [Fact]
    public async Task GeneralizedQuestsDoNotCreditAnAttemptAcceptedAfterKillAdmission()
    {
        using var packs = new GeneralQuestFixture();
        await using var host = await StartSyntheticAsync(packs.Configure);
        await using var player = await host.InWorldAsync("LatePatrol");
        long role = (long)player.Self!.Uuid;
        await AuthoredNotice(host, player, Survey, AcceptQuest, 1, "Attempt 1.");
        var original = await RollBackGeneralizedKill(host, player);
        await AuthoredNotice(host, player, Repeat, AcceptQuest, 1, "Attempt 1.");
        await KillThroughRoute(host, player, original);
        await AssertGeneralBook(host, role, scout: 1, secure: 1, attempt: 1, repeatKills: 0);
        await HuntPackMonster(host, player);
        await AssertGeneralBook(host, role, scout: 1, secure: 2, attempt: 1, repeatKills: 1);
    }

    private static async Task<MonsterUnit> RollBackGeneralizedKill(TestServer host, BotClient player)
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
            await AttackThroughRoute(host, player, monster);
            await entered.Task.WaitAsync(DefaultWait);
            await host.OnLoopAsync(() => { session.Attack = null; });
            release.TrySetResult();
            await host.UntilAsync(() => !monster.Dead && monster.Hp > 0 && monster.RewardCommit == null, "the authored kill rolled back");
            Assert.False(await host.Service<RoleStore>().RewardSourceCommittedAsync(monster.RewardSource!.Key));
        }
        finally
        {
            release.TrySetResult();
            accounts.BeforeOwnedCommitForTest = null;
            AllowQuestWrite(accounts);
        }
        return monster;
    }

    private static async Task LoseRepeatTurnInResponse(TestServer host, BotClient player, long role)
    {
        var accounts = host.Service<AccountStore>();
        var request = AuthoredRequest(host, Repeat, TurnInQuest, 1);
        RefuseQuestWrite(accounts);
        try
        {
            await AssertNpcReply(player, request, ErrorCodes.Unknown);
            Assert.False((await GeneralBook(host, role))[Repeat].Completed);
            Assert.Equal(0, DurableQuestReward(host, role));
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
            int before = player.Inbox.Snapshot().Count;
            await player.SendGameAsync(SceneService.NpcInteraction, request);
            await committed.Task.WaitAsync(DefaultWait);
            Assert.True((await GeneralBook(host, role))[Repeat].Completed);
            Assert.Equal(3, DurableQuestReward(host, role));
            Assert.DoesNotContain(player.Inbox.Snapshot().Skip(before), packet => packet.IsGame(SceneService.NpcInteraction));
            await player.DropGameAsync(BotDrop.Abrupt);
        }
        finally { accounts.BeforeOwnedApplyForTest = null; publish.TrySetResult(); }
    }

    private static void AssertRepeatLedger(TestServer host, EconomyCatalog catalog, EconomySnapshot opening, long role, MonsterUnit original)
    {
        var closing = S3EconomyReader.Read(host.DataDir, catalog);
        Assert.DoesNotContain(closing.Issues, issue => issue.Key.Contains("crf_quests", StringComparison.Ordinal));
        var ledger = Assert.IsType<EconomyLedgerWindow>(S3EconomyReader.ReadLedger(host.DataDir, catalog, opening, closing));
        Assert.DoesNotContain(ledger.Issues, issue => issue.Kind == EconomyIssueKind.Corruption);
        var turnIns = ledger.Receipts.Where(r => r.CommandKind == EconomyMutation.CrfQuestTurnIn).ToArray();
        Assert.Equal(2, turnIns.Select(r => r.OperationId).Distinct().Count());
        string source = FormattableString.Invariant($"crf-quest/{role}/{Repeat}/attempt/");
        Assert.Equal([source + "1", source + "2"], turnIns.Select(r => Assert.Single(r.SourceKeys!)).Order());
        Assert.Single(ledger.Receipts, r => r.SourceKeys?.Contains(original.RewardSource!.Key) == true);
        Assert.Equal([3L, 3L], ledger.Legs.Where(l => l.SourceKey.StartsWith(source, StringComparison.Ordinal)).Select(l => l.Delta));
    }

    private static async Task AssertGeneralBook(TestServer host, long role, int scout, int secure, long attempt, int repeatKills)
    {
        var book = await GeneralBook(host, role);
        Assert.Equal(2, book.Count);
        Assert.Equal(1, book[Survey].Attempt);
        Assert.False(book[Survey].Completed);
        var objectives = Assert.IsType<Dictionary<string, CrfObjectiveProgress>>(book[Survey].Objectives);
        Assert.Equal(new CrfObjectiveProgress(Trail + "/" + Patrol, scout), objectives["scout"]);
        Assert.Equal(new CrfObjectiveProgress(Trail + "/" + Patrol, secure), objectives["secure"]);
        Assert.Equal(attempt, book[Repeat].Attempt);
        Assert.True(book[Repeat].Repeatable);
        Assert.False(book[Repeat].Completed);
        var repeat = Assert.IsType<Dictionary<string, CrfObjectiveProgress>>(book[Repeat].Objectives);
        Assert.Equal(repeatKills, Assert.Single(repeat).Value.Kills);
    }

    private static Task<string> ComeOfLevel(TestServer host, BotClient player) =>
        host.OnLoopAsync(() => host.Service<CharacterService>().SetLevelAsync(host.Session(player), 2, null));

    private static async Task<Dictionary<string, CrfQuestProgress>> GeneralBook(TestServer host, long role) =>
        await host.Service<RoleStore>().ReadCrfQuestsAsync(role) is { } bytes
            ? Assert.IsType<Dictionary<string, CrfQuestProgress>>(JsonSerializer.Deserialize<Dictionary<string, CrfQuestProgress>>(bytes))
            : [];

    private static NpcInteractionReq AuthoredRequest(TestServer host, string quest, int interaction, long attempt)
    {
        var definition = Assert.Single(host.Service<CrfQuestService>().Definitions, q => q.Id.Qualified == quest);
        long npc = Assert.Single(PackNpcs(host), n => n.Id == definition.Npc).Uid;
        return new NpcInteractionReq { NpcUid = npc, InteractionId = interaction, SceneConfigId = Field, Timestamp = attempt };
    }

    private static async Task AuthoredNotice(TestServer host, BotClient player, string quest, int interaction, long attempt, string notice)
    {
        await AssertNpcReply(player, AuthoredRequest(host, quest, interaction, attempt), 0);
        var reply = await NextAsync(player, MsgId.BroadcastNotify, BroadCastNotify.Parser);
        Assert.StartsWith(quest + "\n", reply.Content, StringComparison.Ordinal);
        Assert.Contains(notice, reply.Content.Split('\n'));
    }

    [Theory]
    [InlineData("crossing-quests/survey", "ridge-finish", "cyclic quest prerequisite")]
    [InlineData("crossing-quests/survey", "crossing-quests/trail-guide", "does not name a quest")]
    [InlineData("crossing-quests/survey", "another-pack/survey", "undeclared dependency")]
    [InlineData("\"minimumLevel\": 2", "\"minimumLevel\": 0", ".minimumLevel")]
    [InlineData("\"type\": \"kill\"", "\"type\": \"explore\"", ".type")]
    [InlineData("\"npcId\": \"ridge-guide\"", "\"npcId\": \"trail-guide\"", "already bound")]
    public async Task GeneralizedCatalogueRefusesInvalidQuestGraphsAndActions(string from, string to, string diagnostic)
    {
        using var packs = new GeneralQuestFixture();
        string manifest = packs.Manifest(RidgeQuests);
        string original = File.ReadAllText(manifest);
        Assert.Contains(from, original, StringComparison.Ordinal);
        File.WriteAllText(manifest, original.Replace(from, to, StringComparison.Ordinal));
        await AssertMultiPackRefused(packs.Configure, diagnostic, manifest);
    }

    [Fact]
    public async Task GeneralizedCatalogueRefusesDuplicateObjectiveIdentity()
    {
        using var packs = new GeneralQuestFixture();
        string manifest = packs.Manifest(SurveyPack);
        var root = Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(manifest)));
        var objectives = Assert.IsType<JsonArray>(root["quests"]?[0]?["objectives"]);
        Assert.IsType<JsonObject>(objectives[1])["id"] = "scout";
        File.WriteAllText(manifest, root.ToJsonString());
        await AssertMultiPackRefused(packs.Configure, "objectives[1].id", manifest);
    }

    private sealed class GeneralQuestFixture : IDisposable
    {
        public PackFixture Base { get; } = new(quest: true);
        private readonly string _directory = Directory.CreateTempSubdirectory("ro3emu-quest-catalogue-").FullName;

        public GeneralQuestFixture()
        {
            foreach (string pack in new[] { SurveyPack, RidgeQuests })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Manifest(pack))!);
                File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ContentPacks", pack, "manifest.json"), Manifest(pack));
            }
        }

        public string Manifest(string pack) => Path.Combine(_directory, pack, "manifest.json");

        public void Configure(ServerOptions options)
        {
            Base.ConfigureCompatibility(options);
            options.CrfContentPackDirs = [Path.Combine(_directory, RidgeQuests), Path.Combine(_directory, SurveyPack), Base.DirectoryPath];
        }

        public void Dispose()
        {
            Base.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
