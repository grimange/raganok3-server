using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Http;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    private const int Field = 10112, Attack = 1000001, Monster = 16320099, Guide = 7001;
    private const int Bag = 26, BagItems = 2601, Map = 57, Excluded = 47;
    private const int OrdinaryDrop = 3990001, StoryPrize = 3990002;
    private const long RingTask = 3001;
    private const long HistoricalTask = 10281234, UnknownTask = 10281235;

    [Fact]
    public async Task FreshSandboxRoleSpawnsFightsAndKeepsItsProgressAcrossRestart()
    {
        using var catalogue = new Catalogue();
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox: true));
        long role;
        await using (var fresh = await host.InWorldAsync("Fresh"))
        {
            role = (long)fresh.Self!.Uuid;
            await AssertLocalEndpoints(host, fresh);
            await AssertSandboxSync(fresh, TaskService.FirstTask, guide: 0);
            Assert.Equal(Field, host.Session(fresh).SceneEntry);
            Assert.Equal(10, host.Session(fresh).Position.X);
            await WalkFightAndSortBag(host, fresh);
        }
        await WaitForLogout(host);
        AssertEmptyTasks(host.Service<RoleStore>(), role);
        await using (var relog = await host.InWorldAsync("Fresh", create: false))
            await AssertFreshProgress(host, relog);
        await host.RestartAsync();
        await using var restarted = await host.InWorldAsync("Fresh", create: false);
        await AssertFreshProgress(host, restarted);
        AssertEmptyTasks(host.Service<RoleStore>(), role);
    }

    [Fact]
    public async Task SandboxKeepsInitializedLegacyStateFrozenAcrossRestart()
    {
        using var catalogue = new Catalogue();
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox: true));
        long role;
        await using (var first = await host.InWorldAsync("Sandbox"))
        {
            role = (long)first.Self!.Uuid;
            await AssertSandboxSync(first, TaskService.FirstTask, guide: 0);
            await first.SendGameAsync(GuideService.UpdateGuide, new UpdateGuideReq { GuideIds = { Guide }, Records = { [Guide] = 5 } });
            await host.UntilAsync(() => host.Session(first).Activities.Guides?.GuideFinishRecord.GetValueOrDefault(Guide) == 5, "guide persisted");
        }
        await WaitForLogout(host);
        var roles = host.Service<RoleStore>();
        AssertEmptyTasks(roles, role);
        var legacy = SeedLegacyTasks(roles, role);

        await using (var player = await host.InWorldAsync("Sandbox", create: false))
        {
            await AssertSandboxSync(player, HistoricalTask, Guide);
            await AssertExcludedRequests(host, player);
            await player.SendGameAsync(GuideService.CompleteGuide, new ClientCompleteGuideReq { GuildId = Guide });
            await WalkFightAndSortBag(host, player);
            await host.OnLoopAsync(() => Assert.Equal(legacy.Tasks, host.Session(player).Tasks?.ToByteArray()));
        }
        await WaitForLogout(host);
        Assert.Equal(legacy.Tasks, roles.LoadTasks(role));
        Assert.Equal(legacy.Runtime, roles.LoadTaskRuntime(role));

        await using (var relog = await host.InWorldAsync("Sandbox", create: false))
            await AssertProgressAndSync(host, relog, legacy.Tasks);
        await host.RestartAsync();
        await using var restarted = await host.InWorldAsync("Sandbox", create: false);
        await AssertProgressAndSync(host, restarted, legacy.Tasks);
        Assert.Equal(legacy.Runtime, host.Service<RoleStore>().LoadTaskRuntime(role));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RolloverPreservesSandboxQuestHistoryAndResetsStandardQuests(bool sandbox)
    {
        using var catalogue = new Catalogue();
        catalogue.Write("config/DailyActivityConfig.json", $$"""
            { "9301": { "_iID": 9301, "_iResetTimeType": 105, "_kTaskProgress": [{{HistoricalTask}}] } }
            """);
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox), CreateFakeClock());
        long role;
        await using (var first = await host.InWorldAsync("Rollover"))
            role = (long)first.Self!.Uuid;
        await WaitForLogout(host);
        var roles = host.Service<RoleStore>();
        var (original, runtime) = SeedRolloverHistory(roles, role);
        long initialEpoch = ReadDailyEpoch(roles, role);

        await using (var sameDay = await host.InWorldAsync("Rollover", create: false))
            await AssertRolloverHistory(sameDay, preserved: true);
        await WaitForLogout(host);
        // The first crossed boundary is applied by selection after a cold restart.
        host.FakeClock!.Advance(TimeSpan.FromDays(8));
        await host.RestartAsync();
        await using (var restarted = await host.InWorldAsync("Rollover", create: false))
        {
            await AssertRolloverHistory(restarted, preserved: sandbox);
            roles = host.Service<RoleStore>();
            long restartedEpoch = ReadDailyEpoch(roles, role);
            Assert.True(restartedEpoch > initialEpoch);
            if (sandbox)
            {
                var daily = host.Service<DailyActivityService>();
                await host.OnLoopAsync(() => daily.ReconcileAsync(host.Session(restarted), host.Clock.GetLocalNow().DateTime.AddDays(8)));
                Assert.True(ReadDailyEpoch(roles, role) > restartedEpoch);
                Assert.Equal(original, roles.LoadTasks(role));
            }
        }
        await WaitForLogout(host);
        await using var relog = await host.InWorldAsync("Rollover", create: false);
        await AssertRolloverHistory(relog, preserved: sandbox);
        if (sandbox)
        {
            Assert.Equal(original, roles.LoadTasks(role));
            Assert.Equal(runtime, roles.LoadTaskRuntime(role));
        }
        else
        {
            var stored = DBTaskInfo.Parser.ParseFrom(roles.LoadTasks(role));
            Assert.All<long>([RingTask, HistoricalTask], id => Assert.False(stored.CompleteTaskNum.ContainsKey(id)));
        }
    }

    [Theory]
    [InlineData(true, 6)]
    [InlineData(true, 7)]
    [InlineData(false, 7)]
    public async Task EndingDayLivenessOnlyCompensatesInStandardProfile(bool sandbox, int endingLiveness)
    {
        using var catalogue = new Catalogue();
        catalogue.WriteCompensation();
        var clock = CreateFakeClock(new DateTimeOffset(2026, 10, 8, 4, 59, 59, TimeSpan.Zero));
        clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox), clock);
        long role;
        await using (var fresh = await host.InWorldAsync("MailCheck"))
            role = (long)fresh.Self!.Uuid;
        await WaitForLogout(host);
        var roles = host.Service<RoleStore>();
        var p = roles.LoadProgress(role);
        p.Currency[5] = endingLiveness;
        roles.SaveProgress(role, p);
        var (original, runtime) = SeedRolloverHistory(roles, role);
        long oldEpoch = ReadDailyEpoch(roles, role);
        Assert.Empty(CompensationLetters(roles, role));
        clock.Advance(TimeSpan.FromSeconds(1));
        await host.RestartAsync();
        await using var relog = await host.InWorldAsync("MailCheck", create: false);
        roles = host.Service<RoleStore>();
        var nextDay = ReadDaily(roles, role);
        Assert.Equal(oldEpoch + 86400, nextDay.DailyEpoch);
        Assert.Empty(nextDay.Compensation);
        Assert.Equal(0, roles.LoadProgress(role).Currency.GetValueOrDefault(5));
        if (sandbox)
        {
            Assert.Equal(original, roles.LoadTasks(role));
            Assert.Equal(runtime, roles.LoadTaskRuntime(role));
        }
        var letters = CompensationLetters(roles, role);
        foreach (var letter in letters)
        {
            Assert.Equal($"daily-compensation/{role}/{oldEpoch}", letter.DeliveryKey);
            Assert.Contains(letter.Attachments, a => a.Entry == 1000000 && a.Count == 2);
        }
        Assert.Equal(sandbox || endingLiveness < 7 ? 0 : 1, letters.Length);
    }

    private static MailService.Letter[] CompensationLetters(RoleStore roles, long role) =>
        roles.LoadMailbox(role) is { Length: > 0 } data
            ? [.. JsonSerializer.Deserialize<MailService.Mailbox>(data)!.Letters.Where(l => l.TemplateId == 97005)] : [];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SavedDailyDebtAndActivityRowsFollowProfileAcrossOnlineReset(bool sandbox)
    {
        using var catalogue = new Catalogue();
        catalogue.WriteCompensation();
        catalogue.Write("config/DailyActivityConfig.json", """{"9301":{"_iID":9301,"_iResetTimeType":5}}""");
        var clock = CreateFakeClock(new DateTimeOffset(2026, 10, 8, 4, 59, 59, TimeSpan.Zero));
        clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox), clock);
        long role;
        await using (var fresh = await host.InWorldAsync("DailyDebt"))
            role = (long)fresh.Self!.Uuid;
        await WaitForLogout(host);
        var roles = host.Service<RoleStore>();
        var state = ReadDaily(roles, role);
        long epoch = state.DailyEpoch, owedDay = epoch - 86400;
        DailyActivityService.CompensationGood good = new(1000000, 3, 0);
        state.Compensation[owedDay] = [good];
        state.ActiveRingStart = (int)RingTask;
        state.Claims.Add(97001);
        state.Rows = new DBDailyActivityInfo
        {
            ActivityData = { [9301] = new DBDailyActivityData
            { ActivityId = 9301, TaskCompleteTimes = 3, LastRefreshTime = epoch } }
        }.ToByteArray();
        roles.SaveDaily(role, JsonSerializer.SerializeToUtf8Bytes(state));
        await using (var player = await host.InWorldAsync("DailyDebt", create: false))
        {
            if (sandbox)
            {
                Assert.Empty(CompensationLetters(roles, role));
                var sameDay = ReadDaily(roles, role);
                Assert.Equal(state.Rows, sameDay.Rows);
                Assert.Equal(good, Assert.Single(sameDay.Compensation[owedDay]));
            }
            clock.Advance(TimeSpan.FromSeconds(2));
            await host.UntilAsync(() => host.Session(player).Activities.Daily?.DailyEpoch == epoch + 86400, "online day change");
        }
        await WaitForLogout(host);
        await host.RestartAsync();
        await using var relog = await host.InWorldAsync("DailyDebt", create: false);
        roles = host.Service<RoleStore>();
        var after = ReadDaily(roles, role);
        Assert.Equal(epoch + 86400, after.DailyEpoch);
        Assert.Equal(sandbox, after.Claims.Contains(97001));
        Assert.Equal(sandbox ? (int)RingTask : 0, after.ActiveRingStart);
        if (sandbox)
        {
            Assert.Equal(state.Rows, after.Rows);
            Assert.Equal(good, Assert.Single(after.Compensation[owedDay]));
            Assert.Empty(CompensationLetters(roles, role));
        }
        else
        {
            Assert.Empty(after.Compensation);
            var letter = Assert.Single(CompensationLetters(roles, role));
            Assert.Equal($"daily-compensation/{role}/{owedDay}", letter.DeliveryKey);
            Assert.Contains(letter.Attachments, a => a.Entry == good.Entry && a.Count == good.Count);
            Assert.Equal(0, DBDailyActivityInfo.Parser.ParseFrom(after.Rows).ActivityData[9301].TaskCompleteTimes);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FrozenBattleAwardFollowsProfileAcrossRepeatSelection(bool sandbox)
    {
        using var catalogue = new Catalogue();
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox));
        long role;
        await using (var fresh = await host.InWorldAsync("BattleDebt"))
            role = (long)fresh.Self!.Uuid;
        await WaitForLogout(host);
        var accounts = host.Service<AccountStore>();
        long balance = host.Service<RoleStore>().LoadProgress(role).Currency.GetValueOrDefault(1);
        var row = new TimedBattleObligationRow($"timed_battle/41/{role}", 41, 2, role,
            JsonSerializer.SerializeToUtf8Bytes(new AwardGrant[] { new(1, 17) }), [], [], []);
        var tx = accounts.NewTransaction();
        tx.Add(TimedBattleService.Obligations.CreatePlan([row]));
        await tx.CommitAsync(accounts, "seed frozen battle award");
        await host.RestartAsync();
        for (int login = 0; login < 2; login++)
        {
            await using (var player = await host.InWorldAsync("BattleDebt", create: false))
            {
                var pending = await TimedBattleService.Obligations.PendingAsync(host.Service<AccountStore>(), role);
                if (sandbox) Assert.True(row.SameFrozen(Assert.Single(pending)));
                else Assert.Empty(pending);
                Assert.Equal(sandbox ? balance : balance + 17, host.Service<RoleStore>().LoadProgress(role).Currency.GetValueOrDefault(1));
            }
            await WaitForLogout(host);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartOnlyRecoversOriginalDungeonAuctionInStandardProfile(bool sandbox)
    {
        using var catalogue = new Catalogue();
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox), CreateFakeClock());
        var accounts = host.Service<AccountStore>();
        var auctions = host.Service<AuctionStore>();
        long role;
        await using (var fresh = await host.InWorldAsync("DungeonLot"))
            role = (long)fresh.Self!.Uuid;
        await WaitForLogout(host);
        var run = new AuctionStore.Run { Id = 201, Eligible = [role] };
        var tx = accounts.NewTransaction();
        auctions.EnlistRunSave(run, null, tx);
        await tx.CommitAsync(accounts, "seed dungeon auction run");
        var before = auctions.GetRunSnapshot(run.Id);
        await host.RestartAsync();
        var after = host.Service<AuctionStore>().GetRunSnapshot(run.Id);
        Assert.Equal(!sandbox, Assert.IsType<AuctionStore.Run>(after.Run).Ready);
        if (sandbox) Assert.Equal(before.Raw, after.Raw);
    }

    private static (byte[] Tasks, byte[] Runtime) SeedRolloverHistory(RoleStore roles, long role)
    {
        var tasks = DBTaskInfo.Parser.ParseFrom(roles.LoadTasks(role));
        foreach (long id in new[] { RingTask, HistoricalTask })
        {
            tasks.Infos[id] = new TaskInfo { TaskId = id, Status = TaskState.Delivery, CompleteNum = { 1 } };
            tasks.CompleteTaskNum[id] = 1;
        }
        byte[] original = tasks.ToByteArray();
        roles.SaveTasks(role, original);
        byte[] runtime = JsonSerializer.SerializeToUtf8Bytes(new TaskRuntimeState { CompletedGuides = [Guide] });
        roles.SaveTaskRuntime(role, runtime);
        return (original, runtime);
    }

    private static DailyActivityService.DailyState ReadDaily(RoleStore roles, long role) =>
        JsonSerializer.Deserialize<DailyActivityService.DailyState>(Assert.IsType<byte[]>(roles.LoadDaily(role)))!;

    private static long ReadDailyEpoch(RoleStore roles, long role) => ReadDaily(roles, role).DailyEpoch;

    private static async Task AssertRolloverHistory(BotClient player, bool preserved)
    {
        var full = await NextAsync(player, TaskService.TaskInfoSync, DBTaskInfoIncrement.Parser, m => m.SyncAllMark);
        foreach (long id in new[] { RingTask, HistoricalTask })
        {
            Assert.Equal(preserved, full.Infos.ContainsKey(id));
            Assert.Equal(preserved, full.CompleteTaskNum.ContainsKey(id));
            if (!preserved) continue;
            Assert.Equal(TaskState.Delivery, full.Infos[id].All.Status);
            Assert.Equal(1, full.CompleteTaskNum[id].All);
        }
    }

    [Fact]
    public async Task SeparateStandardHostStartsFirstTaskAndUsesItsConfiguredFunctionGates()
    {
        using var catalogue = new Catalogue();
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox: false));
        await using var bot = await host.InWorldAsync("Standard");
        var task = await NextAsync(bot, TaskService.TaskInfoSync, DBTaskInfoIncrement.Parser, m => m.SyncAllMark);
        Assert.Equal(TaskState.Running, task.Infos[TaskService.FirstTask].All.Status);
        Assert.Equal(0, task.CompleteTaskNum[TaskService.FirstTask].All);
        var functions = await NextAsync(bot, FunctionService.FunctionOpenSync, FunctionOpenInfoIncrement.Parser, m => m.SyncAllMark);
        Assert.DoesNotContain(FunctionService.SkillFunction, functions.FunctionOpenInfos.Keys);
        Assert.True(functions.FunctionOpenInfos[Excluded].All);
        Assert.Equal(SyntheticData.Town, host.Session(bot).SceneEntry);
    }

    [Theory]
    [InlineData("open", "OpenContent:Enabled=false")]
    [InlineData("gm", "GmOpenWhenEmpty=false")]
    [InlineData("public", "matching loopback")]
    [InlineData("ports", "three distinct")]
    [InlineData("data", "separate absolute")]
    public void SandboxRejectsUnsafeHostSettings(string setting, string expected)
    {
        using var catalogue = new Catalogue();
        var error = Assert.Throws<InvalidOperationException>(() => CreateSyntheticUnstarted(o =>
        {
            Configure(o, catalogue, sandbox: true);
            if (setting == "open") o.OpenContent.Enabled = true;
            if (setting == "gm") o.GmOpenWhenEmpty = null;
            if (setting == "public") o.BindAddress = "0.0.0.0";
            if (setting == "ports") o.MicroGatePort = o.HttpPort;
            if (setting == "data") o.DataDir = catalogue.Root;
        }));
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("state-link")]
    [InlineData("state-link-parent")]
    [InlineData("catalogue-link")]
    [InlineData("linked-state-file")]
    [InlineData("linked-catalogue-child")]
    [InlineData("state-inside-catalogue")]
    [InlineData("catalogue-inside-state")]
    public void DesktopRejectsOverlappingOrLinkedPathsBeforeCreatingState(string layout)
    {
        var root = Directory.CreateTempSubdirectory("ro3emu-crf-paths-");
        try
        {
            string catalogue = root.CreateSubdirectory("catalogue").FullName;
            string empty = Directory.CreateDirectory(Path.Combine(catalogue, "empty")).FullName;
            string state = Path.Combine(root.FullName, "state");
            switch (layout)
            {
                case "state-link":
                case "state-link-parent":
                    Directory.CreateSymbolicLink(state, empty);
                    state = layout == "state-link-parent" ? Path.Combine(state, "new") : state + Path.DirectorySeparatorChar;
                    break;
                case "catalogue-link":
                    string alias = Path.Combine(root.FullName, "alias");
                    Directory.CreateSymbolicLink(alias, catalogue);
                    catalogue = alias;
                    state = empty;
                    break;
                case "linked-state-file":
                    Directory.CreateDirectory(state);
                    File.WriteAllText(Path.Combine(state, ".crf-story-optional"), "");
                    File.CreateSymbolicLink(Path.Combine(state, "ro3emu.db"), Path.Combine(empty, "missing"));
                    break;
                case "linked-catalogue-child":
                    Directory.CreateSymbolicLink(Path.Combine(catalogue, "alias"), state);
                    break;
                case "state-inside-catalogue":
                    state = Path.Combine(root.FullName, "sibling", "..", "catalogue", "empty", "new");
                    break;
                case "catalogue-inside-state":
                    state = root.FullName;
                    break;
            }
            var entries = root.EnumerateFileSystemInfos().Select(entry => entry.Name).Order().ToArray();
            var error = Assert.Throws<InvalidOperationException>(() => ServerHost.ResolveOptions([
                $"--Ro3Emu:DataDir={state}", $"--Ro3Emu:GameDataDir={catalogue}", $"--Ro3Emu:StoryOptionalSpawnScene={Field}",
                "--Ro3Emu:BindAddress=127.0.0.1", "--Ro3Emu:PublicHost=127.0.0.1", "--Ro3Emu:GmOpenWhenEmpty=false", "--Ro3Emu:OpenContent:Enabled=false",
            ]));
            Assert.Contains(layout.Contains("inside", StringComparison.Ordinal) ? "separate absolute" : "link-free", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFileSystemEntries(empty));
            Assert.Equal(entries, root.EnumerateFileSystemInfos().Select(entry => entry.Name).Order());
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task SandboxRefusesAConfiguredSpawnWithoutNavigation()
    {
        using var catalogue = new Catalogue();
        await using var host = CreateSyntheticUnstarted(o =>
        {
            Configure(o, catalogue, sandbox: true);
            o.StoryOptionalSpawnScene = SyntheticData.Town;
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(host.StartAsync);
        Assert.Contains("walkable born point and nav data", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SandboxRefusesAWalkableSpawnThatRequiresDungeonAdmission()
    {
        using var catalogue = new Catalogue();
        catalogue.AddDungeon(Field);
        await using var host = CreateSyntheticUnstarted(o => Configure(o, catalogue, sandbox: true));
        Assert.NotNull(host.Service<SceneService>().Unplaceable(Field));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(host.StartAsync);
        Assert.Contains($"StoryOptionalSpawnScene {Field}", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SandboxKafraTravelUsesPublicSceneAdmission(bool dungeon)
    {
        using var catalogue = new Catalogue();
        if (dungeon) catalogue.AddDungeon(SyntheticData.Town);
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox: true));
        await using var player = await host.InWorldAsync("Travel");
        var kafra = Assert.Single(host.Service<WorldData>().Map(Field)!.Npcs, npc => npc.Kind == WorldNpcKind.Kafra);
        await player.SendGameAsync(SceneService.NpcInteraction, new NpcInteractionReq
        {
            NpcUid = kafra.Uid, InteractionId = 9, TargetSceneEntry = SyntheticData.Town,
        });
        var reply = await NextAsync(player, SceneService.NpcInteraction, NpcInteractionRsp.Parser);
        Assert.Equal(dungeon ? ErrorCodes.FeatureUnavailable : 0, reply.Result);
        if (!dungeon)
            await host.UntilAsync(() => host.Session(player).SceneEntry == SyntheticData.Town, "ordinary travel entered the town");
        else Assert.Equal(Field, host.Session(player).SceneEntry);
    }

    [Fact]
    public async Task StandardAndSandboxStateDirectoriesCannotBeAccidentallyReused()
    {
        using var catalogue = new Catalogue();
        await using var standard = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox: false));
        await using var sandbox = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox: true));
        var regular = Assert.Throws<InvalidOperationException>(() => CreateSyntheticUnstarted(
            o => Configure(o, catalogue, sandbox: false), dataDir: sandbox.DataDir));
        Assert.Contains("belongs to the CRF", regular.Message, StringComparison.Ordinal);
        var isolated = Assert.Throws<InvalidOperationException>(() => CreateSyntheticUnstarted(
            o => Configure(o, catalogue, sandbox: true), dataDir: standard.DataDir));
        Assert.Contains("empty disposable DataDir", isolated.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CliRequiresOpenContentToBeExplicitlyDisabled()
    {
        string[] args = [$"--Ro3Emu:StoryOptionalSpawnScene={Field}", "--Ro3Emu:GmOpenWhenEmpty=false"];
        var error = Assert.Throws<InvalidOperationException>(() => ServerHost.ResolveOptions(args));
        Assert.Contains("OpenContent:Enabled=false", error.Message, StringComparison.Ordinal);
    }

    private static void Configure(ServerOptions options, Catalogue catalogue, bool sandbox)
    {
        options.GameDataDir = catalogue.Root;
        options.OpenContent.Enabled = false;
        options.GmOpenWhenEmpty = false;
        if (!sandbox) return;
        options.StoryOptionalSpawnScene = Field;
        options.BindAddress = "127.0.0.1";
        options.PublicHost = "127.0.0.1";
    }

    private static async Task AssertSandboxSync(BotClient bot, long visibleTask, long guide)
    {
        var tasks = await NextAsync(bot, TaskService.TaskInfoSync, DBTaskInfoIncrement.Parser, m => m.SyncAllMark);
        Assert.Equal(visibleTask, Assert.Single(tasks.Infos).Key);
        Assert.Equal(visibleTask, Assert.Single(tasks.CompleteTaskNum).Key);
        var entry = tasks.Infos[visibleTask].All;
        Assert.Equal(visibleTask, entry.TaskId);
        Assert.Single(entry.CompleteNum);
        Assert.False(entry.Follow);
        Assert.Equal(guide == 0 ? TaskState.None : TaskState.Delivery, entry.Status);
        Assert.Equal(guide == 0 ? 0 : 1, tasks.CompleteTaskNum[visibleTask].All);
        var guides = await NextAsync(bot, GuideService.GuideInfoSync, DBGuideInfoIncrement.Parser, m => m.SyncAllMark);
        Assert.Equal(guide, Assert.Single(guides.FinishedGuideIds.All.Value));
        Assert.Equal(guide == 0 ? 0 : 5, guides.GuideFinishRecord[guide].All);
        var functions = await NextAsync(bot, FunctionService.FunctionOpenSync, FunctionOpenInfoIncrement.Parser, m => m.SyncAllMark);
        Assert.Equal([FunctionService.SkillFunction, Bag, Map, BagItems], functions.FunctionOpenInfos.Keys.Order());
        Assert.All(functions.FunctionOpenInfos.Values, open => Assert.True(open.All));
    }

    private static async Task AssertLocalEndpoints(TestServer host, BotClient bot)
    {
        Assert.Equal($"127.0.0.1:{host.MicroGatePort}", bot.MicroGate);
        Assert.Equal($"127.0.0.1:{host.GameGatePort}", bot.GameGate);
        var listening = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
        foreach (int port in new[] { host.HttpPort, host.MicroGatePort, host.GameGatePort })
            Assert.Equal(IPAddress.Loopback, Assert.Single(listening, endpoint => endpoint.Port == port).Address);
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, host.Http + SdkEndpoints.ServerListPath);
        request.Headers.Host = "192.0.2.42";
        using var response = await http.SendAsync(request);
        const string prefix = "RO3_RECOVERY_JSON:";
        string body = await response.Content.ReadAsStringAsync();
        Assert.StartsWith(prefix, body, StringComparison.Ordinal);
        using var list = JsonDocument.Parse(body[prefix.Length..]);
        var routes = list.RootElement.GetProperty("data");
        Assert.Equal(bot.MicroGate, routes.GetProperty("gate_address")[0].GetString());
        Assert.Equal(bot.GameGate, routes.GetProperty("clusters")[0].GetProperty("game_gate")[0].GetString());
    }

    private static async Task AssertExcludedRequests(TestServer host, BotClient bot)
    {
        await bot.SendGameAsync(TaskService.TaskDelivery, new TaskDeliveryReq { Req = { new TaskDeliverySingleReq { Id = TaskService.FirstTask } } });
        await AssertRefused(bot, TaskService.TaskDelivery);
        await bot.SendGameAsync(GuildService.Recommend, new GuildRecommendListReq());
        await AssertRefused(bot, GuildService.Recommend);
        var micro = await bot.MicroAsync("UserDataService", "getAttributeBatchByVersion", []);
        Assert.Equal([false, "feature unavailable"], Assert.IsType<object[]>(micro["Ret"]));
        using var http = Operator.Client(host.Http);
        using var reply = await http.PostAsync("/ro3emu/gm?account=sandbox", Operator.Command("!lvl 99"));
        Assert.Equal(HttpStatusCode.NotFound, reply.StatusCode);
    }

    private static async Task AssertRefused(BotClient bot, uint origin)
    {
        var error = await NextAsync(bot, TaskService.ApiError, APIErrorMsg.Parser, m => m.OriginMsgId == origin);
        Assert.Equal(ErrorCodes.FeatureUnavailable, error.ErrorCode);
    }

    private static async Task WalkFightAndSortBag(TestServer host, BotClient bot)
    {
        var pack = await NextAsync(bot, CharacterService.ItemsSync, DBItemsInfoIncrement.Parser, m => m.SyncAllMark);
        Assert.NotEmpty(pack.PackInfo);
        await bot.WalkAsync(11, 0, 10, stop: true);
        await host.UntilAsync(() => host.Session(bot).Position.X == 11, "walk accepted");
        long monster = await host.OnLoopAsync(() => Task.FromResult(host.Service<World>().AllUnits().OfType<MonsterUnit>()
            .Single(unit => unit.Template.NpcId == Monster).Uid));
        await bot.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = Attack, TargetId = monster });
        Assert.Equal(0, (await NextAsync(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        var hit = await NextAsync(bot, CombatService.SkillHit, SkillHitInfo.Parser, m => m.SkillId == Attack);
        Assert.Contains(hit.Dsts, target => target.DstID == monster && target.Damage > 0);
        await host.UntilAsync(() => host.Session(bot).Progress?.Level == 2, "ordinary kill granted level 2");
        await bot.SendGameAsync(CharacterService.PackItems, new ArrangeItemReq { PackType = PackType.Item });
        var sort = await NextAsync(bot, CharacterService.PackItems, ArrangeItemRes.Parser);
        Assert.Equal(0, sort.Result);
        Assert.Equal(PackType.Item, sort.Req.PackType);
    }

    private static async Task AssertProgressAndSync(TestServer host, BotClient bot, byte[] tasks)
    {
        await AssertSandboxSync(bot, HistoricalTask, Guide);
        await host.OnLoopAsync(() =>
        {
            var session = host.Session(bot);
            AssertOrdinaryProgress(session);
            Assert.Equal(tasks, session.Tasks?.ToByteArray());
            Assert.Equal(new long[] { 6655 }, session.Activities.TaskRuntime.CompletedGuides);
            Assert.False(session.Activities.TaskRuntime.InCutScene);
        });
    }

    private static async Task AssertFreshProgress(TestServer host, BotClient bot)
    {
        await AssertSandboxSync(bot, TaskService.FirstTask, guide: 0);
        await host.OnLoopAsync(() => AssertOrdinaryProgress(host.Session(bot)));
    }

    private static void AssertOrdinaryProgress(GameSession session)
    {
        Assert.Equal(2, session.Progress?.Level);
        Assert.Equal(1, session.Progress?.Exp);
        Assert.Equal(11, session.Position.X);
        Assert.Contains(session.Items, i => i.Entry == OrdinaryDrop);
        Assert.DoesNotContain(session.Items, i => i.Entry == StoryPrize);
    }

    private static void AssertEmptyTasks(RoleStore roles, long role)
    {
        var tasks = DBTaskInfo.Parser.ParseFrom(Assert.IsType<byte[]>(roles.LoadTasks(role)));
        Assert.Empty(tasks.Infos);
        Assert.Empty(tasks.CompleteTaskNum);
        Assert.Null(roles.LoadTaskRuntime(role));
    }

    private static Task WaitForLogout(TestServer host) =>
        host.UntilAsync(() => host.Service<SessionRegistry>().All().All(s => s.Role == null), "character logout");

    private static (byte[] Tasks, byte[] Runtime) SeedLegacyTasks(RoleStore roles, long role)
    {
        var tasks = new DBTaskInfo();
        tasks.Infos[TaskService.FirstTask] = new TaskInfo { TaskId = TaskService.FirstTask, Status = TaskState.Running, Follow = true, CompleteNum = { 0 } };
        tasks.Infos[HistoricalTask] = new TaskInfo { TaskId = HistoricalTask, Status = TaskState.Delivery, CompleteNum = { 1 } };
        tasks.Infos[UnknownTask] = new TaskInfo { TaskId = UnknownTask, Status = TaskState.Running };
        tasks.CompleteTaskNum[HistoricalTask] = 1;
        tasks.CompleteTaskNum[UnknownTask] = 3;
        byte[] bytes = tasks.ToByteArray();
        byte[] runtime = JsonSerializer.SerializeToUtf8Bytes(new TaskRuntimeState { CompletedGuides = [6655] });
        roles.SaveTasks(role, bytes);
        roles.SaveTaskRuntime(role, runtime);
        return (bytes, runtime);
    }

    private sealed class Catalogue : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("ro3emu-crf-catalogue-").FullName;

        public Catalogue()
        {
            foreach (string file in Directory.EnumerateFiles(SyntheticData.Dir, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(Root, Path.GetRelativePath(SyntheticData.Dir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            WriteWorld();
            WriteProgression();
            WriteDrops();
        }

        public void WriteCompensation()
        {
            Write("config/PublicParamConfig.json", """{"AUCTION_CURRENCY":1,"BaseToJobConversionPercent":2500,"CampfireBubbleRewardLimit":2,"TeamDropBuffWeights":2000,"DailyTaskCompensationMail":97005}""");
            Write("config/MailConfig.json", """{"97005":{"_iID":97005,"_iTimerMethod":0,"_kTimes":30}}""");
            Write("config/GenericStageRewardsConfig.json", """{"97001":{"_iID":97001,"_iType":7,"_iItem":5,"_iScore":7,"_iAward":97002}}""");
            Write("config/MultiverseGroupConfig.json", """{"97002":{"_iID":97002,"_iValue_default":97003}}""");
            Write("config/AwardConfig.json", """{"97003":[{"_iID":97003,"_kAward":[[1000000,2,0]]}]}""");
        }

        private void WriteWorld()
        {
            Write("config/MapConfig.json", $$"""
                {
                  "{{SyntheticData.Town}}": { "_iID": {{SyntheticData.Town}}, "_kResSceneEditorName": "synthetic_town" },
                  "{{Field}}": { "_iID": {{Field}}, "_iSceneType": 1, "_iMapResourceID": 9811, "_kResSceneEditorName": "synthetic_field" }
                }
                """);
            Write("config/MapResource.json", """{ "9811": { "_iID": 9811, "_kNavDataName": "crf_dynamicmapdata.bytes" } }""");
            Write("sceneeditor/synthetic_field.json", $$"""
                {
                  "m_kBornPoints": [ { "isDefault": true, "position": { "x": 10, "y": 0, "z": 10 }, "direction": 0 } ],
                  "kNpcList": { "1": { "NpcTag": 28, "NpcId": 9830, "x": 10, "z": 10 } },
                  "m_kWorldMonsterSpawnGroups": { "1": {
                    "Id": 1, "genNumberRandomRange": { "x": 1, "y": 1 }, "reSpawnTime": { "x": 60, "y": 60 }
                  } },
                  "m_kWorldMonsterSpawnPoints": { "1": {
                    "Id": 1, "monsterGroupId": 1, "position": { "x": 12, "y": 0, "z": 10 }, "direction": 0, "m_kConfigIds": [ {{Monster}} ]
                  } }
                }
                """);
            Write("config/NPCConfig.json", $$"""
                { "9830": { "_iID": 9830 }, "{{Monster}}": { "_iID": {{Monster}}, "_iNPCType": 1, "_iNPCSubType": 1, "_iLevel": 1, "_iAttribute": 9812, "_iCamp": 2, "_iSpeed": 0, "_iDrop": 9813 } }
                """);
            Write("config/AttriMonsterConfig.json", """{ "9812": { "_iID": 9812, "_kAttri": [ [ 101, 10 ] ] } }""");
            Write("sceneeditor/MapLinkData.json", $$"""{ "Capra": { "{{SyntheticData.Town}}": {} } }""");
            WriteNavigation();
        }

        public void AddDungeon(long scene) => Write("config/DungeonConfig.json", $$"""{ "{{scene}}": { "_iID": {{scene}} } }""");

        private void WriteNavigation()
        {
            // Flat 30 m square at height zero in the NavGrid format.
            const int Size = 30, Header = 48, CellStart = Header + 16;
            var bytes = new byte[CellStart + Size * Size * 4];
            foreach (int offset in new[] { 20, 24, 28 }) BitConverter.GetBytes(Size).CopyTo(bytes, offset);
            BitConverter.GetBytes(CellStart).CopyTo(bytes, Header);
            for (int i = CellStart; i < bytes.Length; i += 4) bytes[i] = 0x80;
            Directory.CreateDirectory(Path.Combine(Root, "nav"));
            File.WriteAllBytes(Path.Combine(Root, "nav", "crf_dynamicmapdata.bytes"), bytes);
        }

        private void WriteProgression()
        {
            Write("config/SkillConfig.json", $$"""
                { "{{Attack}}": { "_iID": {{Attack}}, "_iSkillID": 10000, "_iLevel": 1, "_iMaxLevel": 1, "_iBasicType": 1,
                  "_iIsNormalAtk": 1, "_iRelease": 1, "_iDmgType": 1, "_iDistanceMax": 400, "_iSkillHit": 10000,
                  "_iActionTime": 100, "_kDamageParam1": [ 10000 ], "_kDamageParam2": [ 500 ] } }
                """);
            Write("config/TaskConfig.json", $$"""
                {
                  "{{TaskService.FirstTask}}": { "_iTaskID": {{TaskService.FirstTask}}, "_iTaskType": 1, "_kAcceptTask": [1],
                    "_kProgressTarget": [ [104002, {{Monster}}, 1] ], "_kDeliverTask": [1], "_iAward": 9814, "_kEXP": [1, 50] },
                  "{{RingTask}}": { "_iTaskID": {{RingTask}}, "_iTaskType": 24, "_kProgressTarget": [ [101002, 2] ] },
                  "{{HistoricalTask}}": { "_iTaskID": {{HistoricalTask}}, "_iTaskType": 2,
                    "_kPreTask": [{{TaskService.FirstTask}}], "_kProgressTarget": [ [101002, 2] ] }
                }
                """);
            Write("config/LC_ConditionList.json", $$"""
                { "9820": { "m_kSubConditionList": [ { "m_kData": [4004, {{TaskService.FirstTask}}] } ] } }
                """);
            Write("config/FunctionConfig.json", $$"""
                {
                  "{{FunctionService.SkillFunction}}": { "_iID": {{FunctionService.SkillFunction}}, "_kOpenCondition": 9820 },
                  "{{Bag}}": { "_iID": {{Bag}}, "_kOpenCondition": 9820 },
                  "{{BagItems}}": { "_iID": {{BagItems}}, "_kOpenCondition": 9820 },
                  "{{Map}}": { "_iID": {{Map}}, "_kOpenCondition": 9820 },
                  "{{Excluded}}": { "_iID": {{Excluded}}, "_kOpenCondition": 0 }
                }
                """);
        }

        private void WriteDrops()
        {
            Write("config/MultiverseGroupConfig.json", """{ "9813": { "_iID": 9813, "_iValue_default": 9813 } }""");
            Write("config/NPCDropConfig.json", """
                { "9813": { "0": { "_iID": 9813, "_iDropPool1": 9815 }, "1": { "_iID": 9813, "_iDropPool1": 9815 } } }
                """);
            Write("config/DropPoolConfig.json", """
                { "9815": { "_iID": 9815, "_iDropGroup_1": [9816, 1000000, 1, 1], "_iDropGroup_2": [9817, 1000000, 1, 1],
                  "_iDropGroup_3": [9818, 1000000, 1, 1] } }
                """);
            Write("config/DropGroupConfig.json", $$"""
                {
                  "9816": [ { "_iID": 9816, "_iWeights": 1, "_kDropItem": 100, "_iMinNumber": 7, "_iMaxNumber": 7 } ],
                  "9817": [ { "_iID": 9817, "_iWeights": 1, "_kDropItem": {{OrdinaryDrop}}, "_iMinNumber": 1, "_iMaxNumber": 1 } ],
                  "9818": [ { "_iID": 9818, "_iWeights": 1, "_kDropItem": {{StoryPrize}}, "_iMinNumber": 1, "_iMaxNumber": 1,
                    "_iQuestLimit": {{TaskService.FirstTask}} } ]
                }
                """);
            Write("config/AwardConfig.json", $$"""
                { "9814": [ { "_iID": 9814, "_kAward": [ [{{StoryPrize}}, 10, 0] ] } ] }
                """);
        }

        public void Write(string path, string json) => File.WriteAllText(Path.Combine(Root, path), json);

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
