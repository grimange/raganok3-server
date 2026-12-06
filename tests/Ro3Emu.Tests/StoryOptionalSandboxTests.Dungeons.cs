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
    private const string CrossingCellar = "crossing-cellar";
    private const string CellarBrief = "Clear both groups of pests in the crossing cellar.";

    [Fact]
    public async Task PrivateDungeonRoutesEnforceEntryIsolationAndTwoWaves()
    {
        using var fixture = new DungeonFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("CellarFirst");
        await using var neighbor = await host.InWorldAsync("CellarSecond");
        await using var novice = await host.InWorldAsync("CellarNovice");
        await ComeOfLevel(host, player);
        await ComeOfLevel(host, neighbor);
        await WalkAt(host, player, 12);
        long npc = CellarNpc(host);
        long offer = await DialogueNotice(player, MerchantInteraction(npc, TrailInput), CellarBrief);
        await RefuseCellarEntry(host, novice, npc, offer);
        var publicMap = host.Session(player).RuntimeMap;
        var returnPoint = host.Session(player).Position.Clone();
        long role = (long)player.Self!.Uuid;
        var original = WatchRoleState(host, role);
        var opening = CellarEconomy(host, fixture);

        var first = await EnterCellar(host, player, offer);
        var second = await EnterCellar(host, neighbor);
        Assert.NotEqual(first.Map, second.Map);
        Assert.Same(host.Session(player), Assert.Single(host.Service<World>().PlayersIn(first.Map.WorldScene)));
        Assert.Same(host.Session(neighbor), Assert.Single(host.Service<World>().PlayersIn(second.Map.WorldScene)));
        await AssertOutsideLineHit(host, neighbor, Assert.Single(first.Wave));
        await AssertOutsideLineHit(host, novice, Assert.Single(first.Wave));

        var last = await AdvanceCellarToFinalEnemy(host, player, first);
        Assert.Equal(0, WatchSupply(host, role));
        Assert.Equal(0, second.WaveIndex);
        await HitCellarFinalEnemy(host, player, last);
        await host.UntilAsync(() => first.ClearCommitted, "the last required kill committed the clear");
        await ReturnFromCellar(host, player, first, publicMap);
        Assert.Equal(returnPoint, host.Session(player).Position);
        Assert.Equal(3, WatchSupply(host, role));
        Assert.Equal(original, WatchRoleState(host, role));
        AssertStockFieldMonster(host, publicMap);
        AssertCellarLedger(host, fixture, opening, first);

        await neighbor.SendGameAsync(DungeonService.Leave, new LeaveDungeonReq());
        Assert.Equal(0, (await NextAsync(neighbor, DungeonService.Leave, LeaveDungeonRsp.Parser)).Result);
        await ReturnFromCellar(host, neighbor, second, publicMap);
        Assert.Equal(0, WatchSupply(host, (long)neighbor.Self!.Uuid));
        Assert.Equal(1, CellarSourceCount(host));
    }

    [Fact]
    public async Task PrivateDungeonEntryCanRequireAnActiveAuthoredQuest()
    {
        using var fixture = new DungeonFixture();
        fixture.Replace("\"dependencies\": []", "\"dependencies\": [{ \"id\": \"trail-dialogue\", \"schemaVersion\": 4 }]");
        fixture.Replace("{ \"minimumLevel\": 2 }", "{ \"minimumLevel\": 2 }, { \"questId\": \"trail-dialogue/marshal-patrol\", \"state\": \"active\" }");
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("CellarQuest");
        await ComeOfLevel(host, player);
        Assert.Equal(0, await DialogueNotice(player, MerchantInteraction(CellarNpc(host), TrailInput), CellarBrief));
        var brief = AuthoredRequest(host, DialogueQuest, TrailInput, 0);
        long offer = await DialogueNotice(player, brief, "Can you take the crossing patrol?");
        await DialogueNotice(player, AuthoredRequest(host, DialogueQuest, AcceptQuest, offer), "Clear one patrol at the crossing.");
        var outside = host.Session(player).RuntimeMap;
        var run = await EnterCellar(host, player);
        await AdvanceCellarToFinalEnemy(host, player, run);
        await host.AdvanceAsync(TimeSpan.FromSeconds(26));
        await ReturnFromCellar(host, player, run, outside);
        Assert.Equal(0, CellarSourceCount(host));
        await DialogueNotice(player, brief, "Clear one patrol at the crossing.");
    }

    [Theory]
    [InlineData("\"return\": \"entryPoint\"", "\"return\": \"city\"", "dungeons[0].return")]
    [InlineData("\"dungeonId\": \"cellar\"", "\"dungeonId\": \"missing\"", ".dungeonId")]
    [InlineData("\"x\": 10, \"y\": 0, \"z\": 11", "\"x\": 93, \"y\": 0, \"z\": 110", "dungeons[0].waves[0].points[0]")]
    public async Task PrivateDungeonRejectsInvalidAuthoring(string from, string to, string path)
    {
        using var fixture = new DungeonFixture();
        fixture.Replace(from, to);
        await using var host = CreateSyntheticUnstarted(fixture.Configure);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(host.StartAsync);
        Assert.Contains(path, error.Message, StringComparison.Ordinal);
    }

    private static async Task RefuseCellarEntry(TestServer host, BotClient novice, long npc, long foreignOffer)
    {
        var accounts = host.Service<AccountStore>();
        long sequenceRows = WatchRecordCount(accounts, "server_state", "key", "instance_sequence");
        Assert.Equal(0, await DialogueNotice(novice, MerchantInteraction(npc, TrailInput), CellarBrief));
        await AssertNpcReply(novice, MerchantInteraction(npc, AcceptQuest, foreignOffer), ErrorCodes.NpcParameter);
        Assert.Equal(0, host.Session(novice).InstanceId);
        Assert.Equal(sequenceRows, WatchRecordCount(accounts, "server_state", "key", "instance_sequence"));
    }

    private static long CellarNpc(TestServer host) =>
        Assert.Single(PackNpcs(host), npc => npc.Id == new CrfContentId(CrossingCellar, "cellar-keeper")).Uid;

    private static async Task<CrfDungeonRun> EnterCellar(TestServer host, BotClient player, long offer = 0)
    {
        long npc = CellarNpc(host);
        if (offer == 0) offer = await DialogueNotice(player, MerchantInteraction(npc, TrailInput), CellarBrief);
        Assert.True(offer > 0);
        long outside = host.Session(player).WorldScene;
        await AssertNpcReply(player, MerchantInteraction(npc, AcceptQuest, offer), 0);
        await LoadCellarScene(host, player, packet => packet.SceneID != outside);
        await host.AdvanceAsync(TimeSpan.FromMilliseconds(200));
        CrfDungeonRun? run = null;
        await host.UntilAsync(() =>
        {
            run = host.Service<World>().AllUnits().OfType<MonsterUnit>()
                .FirstOrDefault(actor => actor.RuntimeMap == host.Session(player).RuntimeMap)?.CrfDungeon;
            return run?.WaveReady == true;
        }, "the first private wave is ready");
        return Assert.IsType<CrfDungeonRun>(run);
    }

    private static async Task AcknowledgeCellarScene(BotClient player, Func<SwitchSceneLineResp, bool> scene)
    {
        var change = await NextAsync(player, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser, scene);
        Assert.Equal(0, change.Result);
        await player.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = change.SceneEntry });
        Assert.Equal(0, (await NextAsync(player, MsgId.SceneLoaded, SceneLoadedResp.Parser)).Result);
    }

    private static async Task LoadCellarScene(TestServer host, BotClient player, Func<SwitchSceneLineResp, bool> scene)
    {
        await AcknowledgeCellarScene(player, scene);
        await WaitForCellarScene(host, player);
    }

    private static Task WaitForCellarScene(TestServer host, BotClient player) =>
        host.UntilAsync(() => !host.Session(player).SceneLoading && host.Session(player).Handoff == null,
            "the destination finished loading");

    private static async Task<MonsterUnit> AdvanceCellarToFinalEnemy(TestServer host, BotClient player, CrfDungeonRun run)
    {
        var first = Assert.Single(run.Wave);
        await KillWatchTarget(host, player, first);
        await host.AdvanceAsync(TimeSpan.FromMilliseconds(200));
        await host.UntilAsync(() => run.WaveReady && run.WaveIndex == 1, "both second-wave enemies are ready");
        Assert.True(first.Removed);
        Assert.Equal(2, run.Wave.Count);
        await KillWatchTarget(host, player, run.Wave[0]);
        return run.Wave[1];
    }

    private static async Task HitCellarFinalEnemy(TestServer host, BotClient bot, MonsterUnit target)
    {
        await AttackThroughRoute(host, bot, target);
        await host.AdvanceAsync(TimeSpan.FromSeconds(2));
    }

    private static async Task ReturnFromCellar(TestServer host, BotClient player, CrfDungeonRun run, RuntimeMapKey outside)
    {
        await host.AdvanceAsync(TimeSpan.FromMilliseconds(200));
        await LoadCellarScene(host, player, packet => packet.SceneID == outside.WorldScene);
        Assert.Equal(outside, host.Session(player).RuntimeMap);
        await host.UntilAsync(() => host.Service<InstanceService>().Find(run.Room.Id) == null, "the solo room was released");
        Assert.DoesNotContain(host.Service<World>().AllUnits(), unit => unit.RuntimeMap == run.Map);
    }

    private static long CellarSourceCount(TestServer host) =>
        WatchRecordCount(host.Service<AccountStore>(), "operation_source", "source_key", "crf/dungeon/%");

    private static EconomySnapshot CellarEconomy(TestServer host, DungeonFixture fixture) =>
        EconomySnapshotReader.Read(host.Service<AccountStore>().DatabasePath, fixture.Merchant.Economy, "auto");

    private static EconomyPersistedReceipt AssertCellarLedger(TestServer host, DungeonFixture fixture,
        EconomySnapshot opening, CrfDungeonRun run)
    {
        var closing = CellarEconomy(host, fixture);
        var database = host.Service<AccountStore>().DatabasePath;
        var ledger = EconomyLedgerReader.Read(database, fixture.Merchant.Economy,
            "auto", opening.Cut.CommitSequence!.Value, closing.Cut.CommitSequence!.Value);
        Assert.True(ledger.CompleteHistory, string.Join('\n', ledger.Issues));
        var exact = EconomyExactnessChecker.Check(opening, closing, ledger);
        Assert.DoesNotContain(exact.Issues, issue => issue.Kind == EconomyIssueKind.Corruption);
        Assert.All(exact.Assets, asset => Assert.Equal(("0", "0"), (asset.Residual, asset.LegResidual)));
        Assert.All(exact.Locations, location => Assert.Equal("0", location.Residual));
        var receipt = Assert.Single(ledger.Receipts);
        long role = run.Member.Role.Id;
        Assert.Equal((EconomyMutation.CrfDungeonReward, role), (receipt.CommandKind, receipt.ActorRoleId));
        Assert.Equal($"crf/dungeon/{CrossingCellar}/cellar/{run.Room.Id}/{role}", Assert.Single(receipt.SourceKeys!));
        var leg = Assert.Single(ledger.Legs);
        Assert.Equal((new EconomyAsset(EconomyAssetKind.Item, SupplyItem), EconomyReason.ActivityReward, 3L),
            (leg.Asset, leg.Reason, leg.Delta));
        return Assert.IsType<EconomyPersistedReceipt>(EconomyReceiptReader.Read(database, receipt.OperationId));
    }

    private sealed class DungeonFixture : IDisposable
    {
        internal MerchantFixture Merchant { get; }
        private readonly string _directory = Directory.CreateTempSubdirectory("ro3emu-cellar-").FullName;
        internal string Manifest => Path.Combine(_directory, "manifest.json");

        internal DungeonFixture(string pack = CrossingCellar, bool includeLiveness = false)
        {
            Merchant = new MerchantFixture(includeLiveness: includeLiveness);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ContentPacks", pack, "manifest.json"), Manifest);
            if (pack != CrossingKeep) return;
            var catalogue = Merchant.Compatibility;
            var npcs = ReadTable(catalogue, "NPCConfig");
            npcs["16320002"] = System.Text.Json.Nodes.JsonNode.Parse("""
                {"_iID":16320002,"_iNPCType":1,"_iNPCSubType":3,"_iLevel":2,"_iAttribute":9812,"_iCamp":2,"_iSpeed":0,"_iDrop":9813}
                """);
            catalogue.Write("config/NPCConfig.json", npcs.ToJsonString());
        }

        internal void Replace(string from, string to)
        {
            var text = File.ReadAllText(Manifest);
            Assert.Contains(from, text, StringComparison.Ordinal);
            File.WriteAllText(Manifest, text.Replace(from, to, StringComparison.Ordinal));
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
