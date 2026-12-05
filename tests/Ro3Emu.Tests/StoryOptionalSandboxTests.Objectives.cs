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
    private const string Waystation = "waystation", RouteQuest = Waystation + "/open-route", Report = Waystation + "/field-report";
    private const int Supplies = 3990001, Specimens = 3990004;

    [Fact]
    public async Task MixedObjectivesUseOwnedRoutesAndRepeatWithAConcurrentChain()
    {
        using var packs = new ObjectiveFixture();
        await using var host = await StartSyntheticAsync(packs.Configure);
        long role;
        EconomySnapshot opening;
        var catalog = EconomyCatalog.Load(packs.Base.Compatibility.Root);
        await using (var player = await host.InWorldAsync("Waystation"))
        {
            role = (long)Assert.IsType<EntityBase>(player.Self).Uuid;
            opening = S3EconomyReader.Read(host.DataDir, catalog);
            await PlayFirstRouteAttempt(host, player, role);
        }
        await host.RestartAsync();
        await using (var player = await host.InWorldAsync("Waystation", create: false))
        {
            await WalkAt(host, player, 10);
            await AuthoredNotice(host, player, RouteQuest, TrailInput, 0, "cairn 1/1.");
            await AuthoredNotice(host, player, RouteQuest, TurnInQuest, 1, "Quest completed.");
            await PlaySecondRouteAttempt(host, player, role);
        }
        Assert.Equal(9, DurableQuestReward(host, role));
        Assert.Equal(0, ObjectiveHolding(host, role, Supplies));
        Assert.Equal(12, ObjectiveHolding(host, role, Specimens));
        AssertMixedLedger(host, role, catalog, opening);
    }

    private static async Task PlayFirstRouteAttempt(TestServer host, BotClient player, long role)
    {
        var delivery = ObjectiveRequest(host, "quartermaster", AcceptQuest, 1);
        await AssertNpcReply(player, delivery, ErrorCodes.TaskRequirements);
        await AssertNpcReply(player, AuthoredRequest(host, Report, AcceptQuest, 1), ErrorCodes.TaskRequirements);
        await AuthoredNotice(host, player, RouteQuest, AcceptQuest, 1, "specimens 0/3.");
        await AssertNpcReply(player, delivery, ErrorCodes.ItemsShort);
        await AssertNpcReply(player, AuthoredRequest(host, RouteQuest, TurnInQuest, 1), ErrorCodes.TaskRequirements);
        await RejectWrongObjectiveInputs(host, player);

        await HuntPackMonster(host, player);
        await AuthoredNotice(host, player, RouteQuest, TrailInput, 0, "specimens 3/3.");
        Assert.Equal(1, (await GeneralBook(host, role))[RouteQuest].Objectives?["patrol"].Kills);
        Assert.Equal(1, ObjectiveHolding(host, role, Supplies));
        Assert.Equal(3, ObjectiveHolding(host, role, Specimens));
        await AssertNpcReply(player, delivery, ErrorCodes.ItemsShort);
        await HuntPackMonster(host, player);
        await ObjectiveNotice(player, delivery, "supplies 2/2.");
        await ObjectiveNotice(player, delivery, "supplies 2/2.");
        Assert.Equal(0, ObjectiveHolding(host, role, Supplies));
        await AssertRejectedExploreWalk(host, player, role);
        await ObjectiveNotice(player, ObjectiveRequest(host, "lookout", TurnInQuest, 1), "instructions 1/1.");
        await WalkAt(host, player, 17);
        await WalkAt(host, player, 10);
        await AuthoredNotice(host, player, RouteQuest, TrailInput, 0, "cairn 1/1.");
    }

    private static async Task PlaySecondRouteAttempt(TestServer host, BotClient player, long role)
    {
        await AuthoredNotice(host, player, RouteQuest, TurnInQuest, 1, "Quest completed.");
        await AuthoredNotice(host, player, RouteQuest, AcceptQuest, 2, "cairn 0/1.");
        await AuthoredNotice(host, player, Report, AcceptQuest, 1, "record 5/5.");
        await AssertNpcReply(player, ObjectiveRequest(host, "quartermaster", AcceptQuest, 1), ErrorCodes.TaskRequirements);
        await AssertNpcReply(player, ObjectiveRequest(host, "lookout", TurnInQuest, 1), ErrorCodes.TaskRequirements);
        await AssertNpcReply(player, AuthoredRequest(host, RouteQuest, TurnInQuest, 1), ErrorCodes.TaskRequirements);
        await HuntPackMonster(host, player);
        await HuntPackMonster(host, player);
        await ObjectiveNotice(player, ObjectiveRequest(host, "quartermaster", AcceptQuest, 2), "supplies 2/2.");
        await ObjectiveNotice(player, ObjectiveRequest(host, "lookout", TurnInQuest, 2), "instructions 1/1.");
        await WalkAt(host, player, 17);
        await WalkAt(host, player, 10);
        Assert.Equal(1, (await GeneralBook(host, role))[Report].Objectives?["observation"].Kills);
        await AuthoredNotice(host, player, Report, TurnInQuest, 1, "Quest completed.");
        await AuthoredNotice(host, player, RouteQuest, TurnInQuest, 2, "Quest completed.");
    }

    private static async Task RejectWrongObjectiveInputs(TestServer host, BotClient player)
    {
        var delivery = ObjectiveRequest(host, "quartermaster", AcceptQuest, 1);
        var stock = Assert.Single(PackField(host).Npcs, n => n.Kind == WorldNpcKind.Kafra);
        var spoof = delivery.Clone();
        spoof.NpcUid = stock.Uid;
        await AssertNpcReply(player, spoof, ErrorCodes.NpcParameter);
        spoof = delivery.Clone();
        spoof.InteractionId = TrailInput;
        await AssertNpcReply(player, spoof, ErrorCodes.NpcParameter);
        spoof = delivery.Clone();
        spoof.SceneConfigId = SyntheticData.Town;
        await AssertNpcReply(player, spoof, ErrorCodes.NpcParameter);
        await WalkAt(host, player, 15);
        spoof = delivery.Clone();
        spoof.Pos = new Vec3 { X = 10, Y = 0, Z = 11 };
        await AssertNpcReply(player, spoof, ErrorCodes.NpcTooFar);
        await WalkAt(host, player, 10);
    }

    private static async Task AssertRejectedExploreWalk(TestServer host, BotClient player, long role)
    {
        var session = host.Session(player);
        await host.OnLoopAsync(() => { session.InstanceId = 42; });
        try
        {
            await AssertNpcReply(player, ObjectiveRequest(host, "lookout", TurnInQuest, 1), ErrorCodes.NpcMissing);
            await WalkAt(host, player, 17);
            await WalkAt(host, player, 10);
            await AssertNpcReply(player, ObjectiveRequest(host, "lookout", TurnInQuest, 1), ErrorCodes.NpcMissing);
        }
        finally { await host.OnLoopAsync(() => { session.InstanceId = 0; }); }
        await player.SendGameAsync(MsgId.Walk, ObjectiveWalk(17, y: 90));
        var correction = await NextAsync(player, GameAoiSink.MovementChange, MovementChangeNtf.Parser);
        Assert.Equal(10, correction.MovementInfo.Pos.X);
        var progress = (await GeneralBook(host, role))[RouteQuest];
        Assert.Equal(0, progress.Objectives?["instructions"].Kills);
        Assert.Equal(0, progress.Objectives?["cairn"].Kills);
    }

    [Fact]
    public async Task CollectionRechecksCommittedHoldingsAfterDelivery()
    {
        using var packs = new ObjectiveFixture();
        var manifest = ReadQuestManifest(packs.Manifest);
        var collect = Assert.IsType<JsonObject>(RouteObjectives(manifest)[1]);
        collect["itemId"] = Supplies;
        collect["count"] = 2;
        WriteQuestManifest(packs.Manifest, manifest);
        await using var host = await StartSyntheticAsync(packs.Configure);
        await using var player = await host.InWorldAsync("Holdings");
        await AuthoredNotice(host, player, RouteQuest, AcceptQuest, 1, "specimens 0/2.");
        await HuntPackMonster(host, player);
        await HuntPackMonster(host, player);
        await AuthoredNotice(host, player, RouteQuest, TrailInput, 0, "specimens 2/2.");
        await ObjectiveNotice(player, ObjectiveRequest(host, "quartermaster", AcceptQuest, 1), "specimens 0/2.");
        await ObjectiveNotice(player, ObjectiveRequest(host, "lookout", TurnInQuest, 1), "instructions 1/1.");
        await WalkAt(host, player, 17);
        await WalkAt(host, player, 10);
        await AuthoredNotice(host, player, RouteQuest, TrailInput, 0, "cairn 1/1.");
        await AssertNpcReply(player, AuthoredRequest(host, RouteQuest, TurnInQuest, 1), ErrorCodes.TaskRequirements);
        await HuntPackMonster(host, player);
        await HuntPackMonster(host, player);
        await AuthoredNotice(host, player, RouteQuest, TurnInQuest, 1, "Quest completed.");
        Assert.Equal(2, ObjectiveHolding(host, (long)Assert.IsType<EntityBase>(player.Self).Uuid, Supplies));
    }

    [Fact]
    public async Task DeliveryRollsBackAndRecoversTheSameAttemptAfterADisconnect()
    {
        using var packs = new ObjectiveFixture();
        await using var host = await StartSyntheticAsync(packs.Configure);
        long role;
        await using (var player = await host.InWorldAsync("HandOver"))
        {
            role = (long)Assert.IsType<EntityBase>(player.Self).Uuid;
            await AuthoredNotice(host, player, RouteQuest, AcceptQuest, 1, "supplies 0/2.");
            await HuntPackMonster(host, player);
            await HuntPackMonster(host, player);
            await RollBackAndDropDelivery(host, player, role);
        }
        await using (var returning = await host.InWorldAsync("HandOver", create: false))
            await ObjectiveNotice(returning, ObjectiveRequest(host, "quartermaster", AcceptQuest, 1), "supplies 2/2.");
        await host.RestartAsync();
        await using var restarted = await host.InWorldAsync("HandOver", create: false);
        await ObjectiveNotice(restarted, ObjectiveRequest(host, "quartermaster", AcceptQuest, 1), "supplies 2/2.");
        Assert.Equal(0, ObjectiveHolding(host, role, Supplies));
        Assert.Equal(6, ObjectiveHolding(host, role, Specimens));
        Assert.Equal(0, DurableQuestReward(host, role));
    }

    private static async Task RollBackAndDropDelivery(TestServer host, BotClient player, long role)
    {
        var accounts = host.Service<AccountStore>();
        var delivery = ObjectiveRequest(host, "quartermaster", AcceptQuest, 1);
        RefuseQuestWrite(accounts);
        try
        {
            await AssertNpcReply(player, delivery, ErrorCodes.Unknown);
            Assert.Equal(0, (await GeneralBook(host, role))[RouteQuest].Objectives?["supplies"].Kills);
            Assert.Equal(2, ObjectiveHolding(host, role, Supplies));
        }
        finally { AllowQuestWrite(accounts); }

        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accounts.BeforeOwnedApplyForTest = label =>
        {
            if (label != "economy/" + EconomyMutation.CrfQuestDelivery) return Task.CompletedTask;
            committed.TrySetResult();
            return release.Task;
        };
        try
        {
            int before = player.Inbox.Snapshot().Count;
            await player.SendGameAsync(SceneService.NpcInteraction, delivery);
            await committed.Task.WaitAsync(DefaultWait);
            Assert.Equal(2, (await GeneralBook(host, role))[RouteQuest].Objectives?["supplies"].Kills);
            Assert.Equal(0, ObjectiveHolding(host, role, Supplies));
            Assert.DoesNotContain(player.Inbox.Snapshot().Skip(before), packet => packet.IsGame(SceneService.NpcInteraction));
            await player.DropGameAsync(BotDrop.Abrupt);
        }
        finally { accounts.BeforeOwnedApplyForTest = null; release.TrySetResult(); }
    }

    private static void AssertMixedLedger(TestServer host, long role, EconomyCatalog catalog, EconomySnapshot opening)
    {
        var closing = S3EconomyReader.Read(host.DataDir, catalog);
        Assert.DoesNotContain(closing.Issues, issue => issue.Key.Contains("crf_quests", StringComparison.Ordinal));
        var ledger = Assert.IsType<EconomyLedgerWindow>(S3EconomyReader.ReadLedger(host.DataDir, catalog, opening, closing));
        Assert.DoesNotContain(ledger.Issues, issue => issue.Kind == EconomyIssueKind.Corruption);
        string source = FormattableString.Invariant($"crf-quest-delivery/{role}/{RouteQuest}/attempt/");
        Assert.Equal([source + "1/supplies", source + "2/supplies"], ledger.Receipts
            .Where(r => r.CommandKind == EconomyMutation.CrfQuestDelivery).Select(r =>
            {
                Assert.NotNull(r.SourceKeys);
                return Assert.Single(r.SourceKeys);
            }).Order());
        Assert.Equal([-2L, -2L], ledger.Legs.Where(l => l.SourceKey.StartsWith(source, StringComparison.Ordinal)).Select(l => l.Delta));
        Assert.Equal(3, ledger.Receipts.Count(r => r.CommandKind == EconomyMutation.CrfQuestTurnIn));
    }

    private static int ObjectiveHolding(TestServer host, long role, int entry) =>
        host.Service<ItemStore>().Load(role).Where(i => i.Entry == entry).Sum(i => i.Stack);

    private static NpcInteractionReq ObjectiveRequest(TestServer host, string npc, int interaction, long attempt) => new()
    {
        NpcUid = Assert.Single(PackNpcs(host), n => n.Id == new CrfContentId(Waystation, npc)).Uid,
        InteractionId = interaction, SceneConfigId = Field, Timestamp = attempt
    };

    private static async Task ObjectiveNotice(BotClient player, NpcInteractionReq request, string notice)
    {
        await AssertNpcReply(player, request, 0);
        var reply = await NextAsync(player, MsgId.BroadcastNotify, BroadCastNotify.Parser);
        Assert.Contains(notice, reply.Content.Split('\n'));
    }

    private static WalkReq ObjectiveWalk(float x, float y = 0) => new()
    {
        Pos = new Vec3 { X = x, Y = y, Z = 10 }, BStop = true, SpeedRate = 1
    };

    private static async Task WalkAt(TestServer host, BotClient player, float x)
    {
        var session = host.Session(player);
        var move = ObjectiveWalk(x);
        float dx = session.Position.X - x, dz = session.Position.Z - move.Pos.Z;
        double distance = Math.Sqrt(dx * dx + dz * dz);
        await host.UntilAsync(() => session.WalkAllowance.Available(session.UtcNow, SceneService.WalkSpeed(session)) >= distance,
            "the normal walk allowance covers the route");
        await player.SendGameAsync(MsgId.Walk, move);
        await host.UntilAsync(() => session.Position.Equals(move.Pos), "the normal walk reached the authored position");
    }

    private sealed class ObjectiveFixture : IDisposable
    {
        public PackFixture Base { get; } = new(quest: true);
        private readonly string _directory = Directory.CreateTempSubdirectory("ro3emu-waystation-").FullName;
        public string Manifest => Path.Combine(_directory, "manifest.json");

        public ObjectiveFixture()
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ContentPacks", Waystation, "manifest.json"), Manifest);
            var compatibility = Base.Compatibility;
            var npcs = ReadQuestManifest(Path.Combine(compatibility.Root, "config/NPCConfig.json"));
            Assert.IsType<JsonObject>(npcs["16320099"])["_iDrop"] = 9739;
            compatibility.Write("config/NPCConfig.json", npcs.ToJsonString());
            compatibility.Write("config/MultiverseGroupConfig.json", """
                { "9739": { "_iValue_default": 9740 } }
                """);
            compatibility.Write("config/NPCDropConfig.json", """
                { "9740": { "0": { "_iDropPool1": 9741 }, "1": { "_iDropPool1": 9741 } } }
                """);
            compatibility.Write("config/DropPoolConfig.json", """
                { "9741": { "_iDropGroup_1": [9742, 1000000, 1, 1], "_iDropGroup_2": [9743, 1000000, 1, 1] } }
                """);
            compatibility.Write("config/DropGroupConfig.json", """
                {
                  "9742": [{ "_iID": 9742, "_iWeights": 1, "_kDropItem": 3990001, "_iMinNumber": 1, "_iMaxNumber": 1 }],
                  "9743": [{ "_iID": 9743, "_iWeights": 1, "_kDropItem": 3990004, "_iMinNumber": 3, "_iMaxNumber": 3 }]
                }
                """);
        }

        public void Configure(ServerOptions options)
        {
            Base.ConfigureCompatibility(options);
            options.CrfContentPackDirs = [_directory, Base.DirectoryPath];
            options.WalkCheck = "off"; // This fixture verifies that authored objective scenes still validate walks.
        }

        public void Dispose()
        {
            Base.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
