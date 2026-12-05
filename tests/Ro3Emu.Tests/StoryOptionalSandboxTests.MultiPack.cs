using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;
using Romsg;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    private const string Ridge = "ridge-watch";

    [Fact]
    public async Task MultiPackResolvesQualifiedOwnersOnNormalRoutes()
    {
        using var packs = new MultiPackFixture();
        await using var host = await StartSyntheticAsync(packs.Configure);
        await using var reversed = await StartSyntheticAsync(o => packs.Configure(o, reverse: true));
        var actors = PackNpcs(host);
        Assert.Equal(actors, PackNpcs(reversed));
        Assert.Equal([new CrfContentId(Trail, "trail-guide"), new CrfContentId(Ridge, "trail-guide")], actors.Select(a => a.Id));
        Assert.NotEqual(actors[0].Uid, actors[1].Uid);
        var groups = PackGroups(host);
        Assert.Equal(groups, PackGroups(reversed));
        Assert.Equal([new CrfContentId(Trail, Patrol), new CrfContentId(Ridge, Patrol)], groups.Select(g => g.Owner));
        Assert.NotEqual(groups[0].Id, groups[1].Id);

        await using var player = await host.InWorldAsync("Watcher");
        await AssertLocalEndpoints(host, player);
        await player.SendGameAsync(MsgId.ClientEnterMainUi, new ClientEnterRes());
        await NextAsync(player, MsgId.ClientEnterMainUi, ClientEnterRes.Parser);
        var visible = player.Inbox.Snapshot().Where(p => p.IsGame(GameAoiSink.SyncAoiView))
            .SelectMany(p => AoIViewChangeData.Parser.ParseFrom(p.Body).Bases).Select(a => a.Uuid).ToHashSet();
        Assert.All(actors, a => Assert.Contains((ulong)a.Uid, visible));

        NpcInteractionReq Request(int actor, int input) => new() { NpcUid = actors[actor].Uid, InteractionId = input, SceneConfigId = Field };
        await AssertNpcReply(player, Request(0, AcceptQuest), ErrorCodes.NpcParameter);
        await AssertNpcReply(player, Request(1, AcceptQuest), 0);
        Assert.Equal("Quest progress 0/1.", (await NextAsync(player, MsgId.BroadcastNotify, BroadCastNotify.Parser)).Content);
        var monsters = await host.OnLoopAsync(() => Task.FromResult(host.Service<World>().AllUnits().OfType<MonsterUnit>()
            .Where(m => m.RuntimeMap == host.Session(player).RuntimeMap && m.Group.CrfOwner != null).ToDictionary(m => m.Group.CrfOwner.GetValueOrDefault())));
        await KillThroughRoute(host, player, monsters[new CrfContentId(Ridge, Patrol)]);
        await AssertNpcReply(player, Request(1, TurnInQuest), ErrorCodes.TaskRequirements);
        await KillThroughRoute(host, player, monsters[new CrfContentId(Trail, Patrol)]);
        for (int i = 0; i < 2; i++) await AssertNpcReply(player, Request(1, TurnInQuest), 0);
        Assert.NotNull(player.Self);
        long role = (long)player.Self.Uuid;
        Assert.Equal(3, DurableQuestReward(host, role));
        var saved = await host.Service<RoleStore>().ReadCrfQuestsAsync(role);
        Assert.NotNull(saved);
        var book = JsonSerializer.Deserialize<Dictionary<string, CrfQuestProgress>>(saved);
        Assert.NotNull(book);
        Assert.Equal(new KeyValuePair<string, CrfQuestProgress>(Ridge + "/watch-the-crossing", new(1, true)), Assert.Single(book));
    }

    [Fact]
    public async Task MultiPackPreservesUnchangedMvpHuntAndSettlementWithIndexedOptions()
    {
        using var packs = new MultiPackFixture(legacyQuest: true);
        var dependent = packs.ReadDependent();
        dependent.Remove("quest");
        packs.WriteDependent(dependent);
        string state = Path.Combine(packs.DependentDir, "test-state");
        long role;
        await using (var original = await StartSyntheticAsync(packs.Base.Configure, dataDir: state))
        {
            await using var player = await original.InWorldAsync("LegacyHunt");
            Assert.NotNull(player.Self);
            role = (long)player.Self.Uuid;
            await QuestNotice(original, player, TrailInput, Briefing);
            await QuestNotice(original, player, AcceptQuest, "Quest progress 0/2.");
            await HuntPackMonster(original, player);
            await HuntPackMonster(original, player);
            await QuestNotice(original, player, TurnInQuest, "Quest completed.");
            Assert.Equal(3, DurableQuestReward(original, role));
        }

        await using var host = await StartSyntheticAsync(packs.Base.ConfigureCompatibility, dataDir: state, args:
        [
            $"--Ro3Emu:CrfContentPackDirs:0={packs.DependentDir}",
            $"--Ro3Emu:CrfContentPackDirs:1={packs.Base.DirectoryPath}"
        ]);
        await using var returning = await host.InWorldAsync("LegacyHunt", create: false);
        var legacy = Assert.Single(PackNpcs(host), actor => actor.Id == new CrfContentId(Trail, "trail-guide"));
        await AssertNpcReply(returning, new NpcInteractionReq { NpcUid = legacy.Uid, InteractionId = TurnInQuest, SceneConfigId = Field }, 0);
        Assert.Equal("Quest completed.", (await NextAsync(returning, MsgId.BroadcastNotify, BroadCastNotify.Parser)).Content);
        Assert.Equal(new CrfQuestProgress(2, true), await QuestProgress(host, role));
        Assert.Equal(3, DurableQuestReward(host, role));
        Assert.Equal(2, PackGroups(host).Length);
    }

    [Theory]
    [InlineData("duplicate-pack", "duplicate pack ID")]
    [InlineData("duplicate-local", "spawns[0].id")]
    [InlineData("missing-dependency", "dependencies[0]")]
    [InlineData("duplicate-dependency", "dependencies[1]")]
    [InlineData("no-dependencies-field", "dependencies")]
    [InlineData("null-dependencies", "dependencies")]
    [InlineData("wrong-schema", "expected 2")]
    [InlineData("cycle", "cyclic dependency")]
    [InlineData("undeclared", "undeclared dependency")]
    [InlineData("missing-target", "quest.objective.spawnId")]
    [InlineData("wrong-kind", "quest.npcId")]
    [InlineData("placement", "npcs[0].position")]
    [InlineData("second-hunt", "only one hunt")]
    public async Task MultiPackRejectsInvalidCatalogueBeforeAnyPublication(string defect, string diagnostic)
    {
        using var packs = new MultiPackFixture(legacyQuest: defect == "second-hunt");
        packs.BreakDependencyFixture(defect);
        await AssertMultiPackRefused(packs.Configure, diagnostic, defect == "cycle" ? packs.Base.Manifest : packs.DependentManifest);
    }

    [Fact]
    public async Task MultiPackEnforcesPopulationLimitsPerPackAndAcrossTheCatalogue()
    {
        using var packs = new MultiPackFixture();
        string[] directories = [.. Enumerable.Range(0, 5).Select(i => packs.WritePopulationPack(i))];
        await using (var host = await StartSyntheticAsync(o => packs.ConfigureDirectories(o, directories[..4])))
            Assert.Equal(416, PackField(host).SpawnGroups.Where(g => g.CrfOwner != null).Sum(g => g.Total));
        await AssertMultiPackRefused(o => packs.ConfigureDirectories(o, directories), "population exceeds 512", Path.Combine(directories[4], "manifest.json"));
        string oversized = packs.WritePopulationPack(5, groupCount: 5);
        await AssertMultiPackRefused(o => packs.ConfigureDirectories(o, [oversized]), "population exceeds 128", Path.Combine(oversized, "manifest.json"));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void MultiPackRequiresCrfAbsolutePathsAndOneSelectionForm(bool sandbox, bool singular, bool relative)
    {
        using var packs = new MultiPackFixture();
        var error = Assert.Throws<InvalidOperationException>(() => CreateSyntheticUnstarted(options =>
        {
            Configure(options, packs.Base.Compatibility, sandbox);
            if (singular) options.CrfContentPackDir = packs.Base.DirectoryPath;
            options.CrfContentPackDirs = [relative ? Ridge : packs.DependentDir];
        }));
        Assert.Contains("CrfContentPackDirs", error.Message, StringComparison.Ordinal);
    }

    private static async Task AssertMultiPackRefused(Action<ServerOptions> configure, string diagnostic, string manifest)
    {
        await using var host = CreateSyntheticUnstarted(configure, args: ["--servicesStartConcurrently=true"]);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(host.StartAsync);
        Assert.Contains(diagnostic, failure.Message, StringComparison.Ordinal);
        Assert.Contains(manifest, failure.Message, StringComparison.Ordinal);
        int[] ports = [host.HttpPort, host.MicroGatePort, host.GameGatePort];
        Assert.DoesNotContain(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(), e => ports.Contains(e.Port));
        Assert.Empty(PackNpcs(host));
        Assert.Empty(PackGroups(host));
        Assert.Null(host.Service<CrfQuestService>().Definition);
    }

    private static MapWorld PackField(TestServer host) => Assert.IsType<MapWorld>(host.Service<WorldData>().Map(Field));

    private static (CrfContentId Id, long Uid)[] PackNpcs(TestServer host) =>
        [.. PackField(host).Npcs.Where(n => n.CrfInput != null).Select(n => (Assert.IsType<CrfNpcInput>(n.CrfInput).Action.Npc, n.Uid))];

    private static (CrfContentId Owner, int Id)[] PackGroups(TestServer host) =>
        [.. PackField(host).SpawnGroups.Where(g => g.CrfOwner != null).Select(g => (g.CrfOwner.GetValueOrDefault(), g.Id))];

    private sealed class MultiPackFixture : IDisposable
    {
        public PackFixture Base { get; }
        public string DependentDir { get; } = Directory.CreateTempSubdirectory("ro3emu-dependent-pack-").FullName;
        public string DependentManifest => Path.Combine(DependentDir, "manifest.json");

        public MultiPackFixture(bool legacyQuest = false)
        {
            Base = new PackFixture(legacyQuest);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ContentPacks", Ridge, "manifest.json"), DependentManifest);
        }

        public void Configure(ServerOptions options) => Configure(options, reverse: false);

        public void Configure(ServerOptions options, bool reverse) => ConfigureDirectories(options,
            reverse ? [Base.DirectoryPath, DependentDir] : [DependentDir, Base.DirectoryPath]);

        public void ConfigureDirectories(ServerOptions options, string[] directories)
        {
            Base.ConfigureCompatibility(options);
            options.CrfContentPackDirs = directories;
        }

        public JsonObject ReadDependent() => Read(DependentManifest);
        public void WriteDependent(JsonObject document) => File.WriteAllText(DependentManifest, document.ToJsonString());

        public void BreakDependencyFixture(string defect)
        {
            var document = ReadDependent();
            var dependencies = Assert.IsType<JsonArray>(document["dependencies"]);
            var dependency = Assert.IsType<JsonObject>(dependencies[0]);
            switch (defect)
            {
                case "duplicate-pack": document["id"] = Trail; break;
                case "duplicate-local": First(document, "spawns")["id"] = "trail-guide"; break;
                case "missing-dependency": dependency["id"] = "missing-pack"; break;
                case "duplicate-dependency": dependencies.Add(dependency.DeepClone()); break;
                case "no-dependencies-field": document.Remove("dependencies"); break;
                case "null-dependencies": document["dependencies"] = null; break;
                case "wrong-schema": dependency["schemaVersion"] = 2; break;
                case "cycle":
                    var basePack = Read(Base.Manifest);
                    basePack["schemaVersion"] = 2;
                    basePack["dependencies"] = new JsonArray(new JsonObject { ["id"] = Ridge, ["schemaVersion"] = 2 });
                    dependency["schemaVersion"] = 2;
                    File.WriteAllText(Base.Manifest, basePack.ToJsonString());
                    break;
                case "undeclared": dependencies.Clear(); break;
                case "missing-target": Object(Object(document["quest"])["objective"])["spawnId"] = Trail + "/missing"; break;
                case "wrong-kind": Object(document["quest"])["npcId"] = Trail + "/trail-patrol"; break;
                case "placement": Object(First(document, "npcs")["position"])["x"] = 200; break;
            }
            WriteDependent(document);
        }

        public string WritePopulationPack(int index, int groupCount = 4)
        {
            string directory = Directory.CreateDirectory(Path.Combine(DependentDir, $"fixture-{index}")).FullName;
            var document = Read(Base.Manifest);
            var template = First(document, "spawns");
            var groups = new JsonArray();
            for (int group = 0; group < groupCount; group++)
            {
                var spawn = template.DeepClone();
                spawn["id"] = $"patrol-{group}";
                spawn["population"] = 26;
                spawn["points"] = new JsonArray([.. Enumerable.Range(0, 26)
                    .Select(i => new JsonObject { ["x"] = 11 + i / 100.0, ["y"] = 0, ["z"] = 11 })]);
                groups.Add(spawn);
            }
            document["id"] = $"population-fixture-{index}";
            document["spawns"] = groups;
            File.WriteAllText(Path.Combine(directory, "manifest.json"), document.ToJsonString());
            return directory;
        }

        private static JsonObject Read(string path) => Object(JsonNode.Parse(File.ReadAllText(path)));
        private static JsonObject First(JsonObject document, string field) => Object(Assert.IsType<JsonArray>(document[field])[0]);
        private static JsonObject Object(JsonNode? node) => Assert.IsType<JsonObject>(node);

        public void Dispose()
        {
            Base.Dispose();
            Directory.Delete(DependentDir, recursive: true);
        }
    }
}
