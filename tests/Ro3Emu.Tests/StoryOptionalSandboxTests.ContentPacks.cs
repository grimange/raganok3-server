using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Diagnostics;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    private const int TrailInput = 9832;
    private const string Patrol = "trail-patrol", Trail = "trail-crossing";
    private const string TrailAction = Trail + "/trail-guide/ask-about-trail";

    [Fact]
    public async Task ContentPacksResolveOnlyTheirOwnNpcActionsOnTheNormalRoute()
    {
        using var pack = new PackFixture();
        await using var host = await StartSyntheticAsync(pack.Configure);
        await using var player = await host.InWorldAsync("Visitor");
        await AssertLocalEndpoints(host, player);
        await AssertSandboxSync(player, TaskService.FirstTask, guide: 0);

        var map = Assert.IsType<MapWorld>(host.Service<WorldData>().Map(Field));
        var npc = Assert.Single(map.Npcs, n => n.CrfInput != null);
        var kafra = Assert.Single(map.Npcs, n => n.Kind == WorldNpcKind.Kafra);
        await player.SendGameAsync(MsgId.ClientEnterMainUi, new ClientEnterRes());
        await NextAsync(player, MsgId.ClientEnterMainUi, ClientEnterRes.Parser);
        Assert.Contains(player.Inbox.Snapshot().Where(p => p.IsGame(GameAoiSink.SyncAoiView))
            .SelectMany(p => AoIViewChangeData.Parser.ParseFrom(p.Body).Bases),
            actor => actor.Uuid == (ulong)npc.Uid && actor.Name == "Mira of the Crossing" && actor.EntityTemplateID == 9831);

        var request = new NpcInteractionReq { NpcUid = npc.Uid, InteractionId = TrailInput, SceneConfigId = Field };
        var tasks = await host.OnLoopAsync(() => Task.FromResult(host.Session(player).Tasks?.ToByteArray()));
        await AssertNpcReply(player, request, 0);
        await AssertRefusedPackRequests(host, player, npc, request);

        await AssertNpcReply(player, new NpcInteractionReq
        {
            NpcUid = kafra.Uid, InteractionId = 9, TargetSceneEntry = SyntheticData.Town
        }, 0);
        await host.UntilAsync(() => host.Session(player).SceneEntry == SyntheticData.Town, "visited another public scene");
        await AssertNpcReply(player, request, ErrorCodes.NpcMissing);
        Assert.Single(host.Service<RecentLogBuffer>().Matching(TrailAction, null, 20, DateTimeOffset.MinValue));
        await host.OnLoopAsync(() => Assert.Equal(tasks, host.Session(player).Tasks?.ToByteArray()));
    }

    private static async Task AssertRefusedPackRequests(TestServer host, BotClient player, WorldNpc npc, NpcInteractionReq request)
    {
        long monster = await host.OnLoopAsync(() => Task.FromResult(PackMonster(host, RuntimeMapKey.Public(Field)).Uid));
        var wrongActor = request.Clone();
        wrongActor.NpcUid = monster;
        await AssertNpcReply(player, wrongActor, ErrorCodes.NpcMissing);
        var wrongAction = request.Clone();
        wrongAction.InteractionId = 9;
        await AssertNpcReply(player, wrongAction, ErrorCodes.NpcParameter);
        var wrongScene = request.Clone();
        wrongScene.SceneConfigId = SyntheticData.Town;
        await AssertNpcReply(player, wrongScene, ErrorCodes.NpcParameter);

        var scenes = host.Service<SceneService>();
        await host.OnLoopAsync(() => scenes.TeleportInMapAsync(host.Session(player), new MapPoint(21, 0, 10, 0)));
        var forgedPosition = request.Clone();
        forgedPosition.Pos = new Vec3 { X = npc.X, Y = npc.Y, Z = npc.Z };
        await AssertNpcReply(player, forgedPosition, ErrorCodes.NpcTooFar);
    }

    [Fact]
    public async Task ContentPacksRespawnWithinTheirLineAndRetireWithIt()
    {
        using var pack = new PackFixture();
        await using var host = await StartSyntheticAsync(pack.Configure, CreateFakeClock());
        await using var player = await host.InWorldAsync("Patrol");
        var first = RuntimeMapKey.Public(Field);
        var second = RuntimeMapKey.Public(Field, 2);
        var monsters = host.Service<MonsterService>();
        await host.OnLoopAsync(() => monsters.EnsureSpawnedAsync(second));
        var (one, two) = await host.OnLoopAsync(() => Task.FromResult((PackMonster(host, first), PackMonster(host, second))));
        Assert.NotEqual(one.Uid, two.Uid);
        Assert.Equal(new CrfContentId(Trail, Patrol), one.Group.CrfOwner);
        Assert.True(await host.OnLoopAsync(() => Task.FromResult(host.Service<World>().AllUnits().OfType<MonsterUnit>()
            .Any(m => m.RuntimeMap == first && m.Template.NpcId == Monster && m.Group.CrfOwner == null))));

        await host.OnLoopAsync(() => monsters.KillAsync(two));
        await host.AdvanceAsync(TimeSpan.FromSeconds(1));
        await AssertPackAbsent(host, second);
        await host.AdvanceAsync(TimeSpan.FromSeconds(2));
        await AssertPackAbsent(host, second);
        await host.AdvanceAsync(TimeSpan.FromSeconds(1));

        await host.OnLoopAsync(async () =>
        {
            var replacement = PackMonster(host, second);
            Assert.NotEqual(two.Uid, replacement.Uid);
            Assert.Equal(two.Group.CrfOwner, replacement.Group.CrfOwner);
            Assert.Equal(two.Home, replacement.Home);
            Assert.Equal(one.Uid, PackMonster(host, first).Uid);
            await monsters.KillAsync(replacement);
            await monsters.RetireRuntimeAsync(second);
            Assert.False(monsters.HasPendingWork(second));
        });
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));
        await AssertPackAbsent(host, second);
    }

    [Fact]
    public async Task ContentPacksAllowPackOnlyEditsAcrossRestartAndKeepOrdinaryCombat()
    {
        using var pack = new PackFixture();
        await using var host = await StartSyntheticAsync(pack.Configure);
        await using (var player = await host.InWorldAsync("Hiker"))
        {
            var monster = await host.OnLoopAsync(() => Task.FromResult(PackMonster(host, RuntimeMapKey.Public(Field))));
            await player.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = Attack, TargetId = monster.Uid });
            Assert.Equal(0, (await NextAsync(player, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
            await host.UntilAsync(() => host.Session(player).Progress?.Level == 2, "pack monster awarded ordinary experience");
            Assert.Contains(host.Session(player).Items, i => i.Entry == OrdinaryDrop);
            Assert.DoesNotContain(host.Session(player).Items, i => i.Entry == StoryPrize);
        }

        pack.Replace("\"x\": 11, \"y\": 0, \"z\": 10", "\"x\": 13, \"y\": 0, \"z\": 10");
        pack.Replace("\"respawnSeconds\": 3", "\"respawnSeconds\": 7");
        await host.RestartAsync();
        await using var returning = await host.InWorldAsync("Hiker", create: false);
        await AssertSandboxSync(returning, TaskService.FirstTask, guide: 0);
        var map = Assert.IsType<MapWorld>(host.Service<WorldData>().Map(Field));
        Assert.Equal(13, Assert.Single(map.Npcs, n => n.CrfInput?.Action.Npc == new CrfContentId(Trail, "trail-guide")).X);
        Assert.Equal(7, Assert.Single(map.SpawnGroups, g => g.CrfOwner == new CrfContentId(Trail, Patrol)).RespawnSeconds);
        Assert.Equal(2, host.Session(returning).Progress?.Level);
    }

    [Theory]
    [InlineData("\"schemaVersion\": 1", "\"schemaVersion\": 7", "schemaVersion")]
    [InlineData("\"schemaVersion\": 1", "\"schemaVersion\": 2, \"schemaVersion\": 1", "schemaVersion")]
    [InlineData("\"trail-patrol\"", "\"trail-guide\"", "spawns[0].id")]
    [InlineData("\"npcTemplateId\": 9831", "\"npcTemplateId\": 42", "npcs[0].presentation.npcTemplateId")]
    [InlineData("\"interactionId\": 9832", "\"interactionId\": 42", "npcs[0].presentation.interactionId")]
    [InlineData("\"monsterTemplateId\": 16320099", "\"monsterTemplateId\": 9831", "spawns[0].monsterTemplateId")]
    [InlineData("\"scene\": 10112", "\"scene\": 42", "npcs[0].scene")]
    [InlineData("\"scene\": 10112", "\"scene\": 10111", "npcs[0].position")]
    [InlineData("\"x\": 11, \"y\": 0, \"z\": 10", "\"x\": 50, \"y\": 0, \"z\": 10", "npcs[0].position")]
    [InlineData("\"x\": 11, \"y\": 0, \"z\": 12", "\"x\": 11, \"y\": 80, \"z\": 12", "spawns[0].points[1]")]
    [InlineData("\"x\": 11, \"y\": 0, \"z\": 12", "\"x\": 11, \"y\": 0, \"z\": 11", "spawns[0].points[1]")]
    [InlineData("\"population\": 1", "\"population\": 3", "spawns[0].population")]
    [InlineData("\"respawnSeconds\": 3", "\"respawnSeconds\": 0", "spawns[0].respawnSeconds")]
    [InlineData("\"population\": 1", "\"population\": 1, \"unknown\": 2", "unknown")]
    public async Task ContentPacksRejectInvalidManifestBeforeAnyListenerStarts(string from, string to, string key)
    {
        using var pack = new PackFixture();
        pack.Replace(from, to);
        await using var host = CreateSyntheticUnstarted(pack.Configure, args: ["--servicesStartConcurrently=true"]);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(host.StartAsync);
        Assert.Contains(pack.Manifest, failure.Message, StringComparison.Ordinal);
        Assert.Contains(key, failure.Message, StringComparison.Ordinal);
        var ports = new[] { host.HttpPort, host.MicroGatePort, host.GameGatePort };
        Assert.DoesNotContain(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(), endpoint => ports.Contains(endpoint.Port));
        var map = Assert.IsType<MapWorld>(host.Service<WorldData>().Map(Field));
        Assert.DoesNotContain(map.Npcs, n => n.CrfInput != null);
        Assert.DoesNotContain(map.SpawnGroups, g => g.CrfOwner != null);
    }

    [Fact]
    public async Task ContentPacksRequireExplicitSandboxActivation()
    {
        using var pack = new PackFixture();
        var error = Assert.Throws<InvalidOperationException>(() => CreateSyntheticUnstarted(o =>
        {
            Configure(o, pack.Compatibility, sandbox: false);
            o.CrfContentPackDir = pack.DirectoryPath;
        }));
        Assert.Contains("CrfContentPackDir", error.Message, StringComparison.Ordinal);
        await using var standard = await StartSyntheticAsync(o => Configure(o, pack.Compatibility, sandbox: false));
        var map = Assert.IsType<MapWorld>(standard.Service<WorldData>().Map(Field));
        Assert.DoesNotContain(map.Npcs, n => n.CrfInput != null);
        Assert.Null(Assert.Single(map.SpawnGroups).CrfOwner);
    }

    private static async Task AssertNpcReply(BotClient player, NpcInteractionReq request, int result)
    {
        await player.SendGameAsync(SceneService.NpcInteraction, request);
        var reply = await NextAsync(player, SceneService.NpcInteraction, NpcInteractionRsp.Parser);
        Assert.Equal(request, reply.Req);
        Assert.Equal(result, reply.Result);
    }

    private static MonsterUnit PackMonster(TestServer host, RuntimeMapKey line) =>
        Assert.Single(host.Service<World>().AllUnits().OfType<MonsterUnit>(), m => m.RuntimeMap == line && m.Group.CrfOwner != null);

    private static Task AssertPackAbsent(TestServer host, RuntimeMapKey line) =>
        host.OnLoopAsync(() => Assert.DoesNotContain(host.Service<World>().AllUnits().OfType<MonsterUnit>(),
            m => m.RuntimeMap == line && m.Group.CrfOwner != null));

    private sealed class PackFixture : IDisposable
    {
        public Catalogue Compatibility { get; } = new();
        public string DirectoryPath { get; } = Directory.CreateTempSubdirectory("ro3emu-content-pack-").FullName;
        public string Manifest => Path.Combine(DirectoryPath, "manifest.json");

        public PackFixture(bool quest = false)
        {
            var templates = JsonNode.Parse(File.ReadAllText(Path.Combine(Compatibility.Root, "config/NPCConfig.json")))!.AsObject();
            templates["9831"] = JsonNode.Parse("""{ "_iID": 9831, "_iNPCType": 2, "_iInteractID": [9832, 9833, 9834] }""");
            Compatibility.Write("config/NPCConfig.json", templates.ToJsonString());
            Compatibility.Write("config/NPCInteractConfig.json", """{ "9832": { "_iID": 9832 }, "9833": { "_iID": 9833 }, "9834": { "_iID": 9834 } }""");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ContentPacks", quest ? "trail-quest" : Trail, "manifest.json"), Manifest);
        }

        public void Configure(ServerOptions options)
        {
            ConfigureCompatibility(options);
            options.CrfContentPackDir = DirectoryPath;
        }

        public void ConfigureCompatibility(ServerOptions options) => StoryOptionalSandboxTests.Configure(options, Compatibility, sandbox: true);

        public void Replace(string from, string to)
        {
            string text = File.ReadAllText(Manifest);
            Assert.Contains(from, text, StringComparison.Ordinal);
            File.WriteAllText(Manifest, text.Replace(from, to, StringComparison.Ordinal));
        }

        public void Dispose()
        {
            Compatibility.Dispose();
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }
}
