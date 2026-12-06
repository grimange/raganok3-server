using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    private const int Node = 97900, NodePoint = 97901, Boss = 97905, StoryNpc = 97906, Kafra = 9830, SpecialMonster = 97907, BirthBuff = 97911;

    private const int PointNpc = 97912, Portal = 97913;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicScenesPublishOnlyProfileOwnedActorsThroughoutRoleLifetime(bool sandbox)
    {
        using var catalogue = new Catalogue();
        WriteActivationActors(catalogue);
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox));
        long first = sandbox ? Field : SyntheticData.Town, next = sandbox ? SyntheticData.Town : Field;
        PlacePointNpcs(host);
        await using (var player = await host.InWorldAsync("Producer"))
        {
            await AssertPopulation(host, player, first, sandbox);
            int cursor = player.Inbox.Snapshot().Count;
            var kafra = Assert.Single(host.Service<WorldData>().Map(first)!.Npcs, npc => npc.Kind == WorldNpcKind.Kafra);
            await player.SendGameAsync(SceneService.NpcInteraction, new NpcInteractionReq
            {
                NpcUid = kafra.Uid, InteractionId = 9, TargetSceneEntry = next,
            });
            Assert.Equal(0, (await NextAsync(player, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);
            await NextAsync(player, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser, m => m.SceneEntry == next);
            await player.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = next });
            await AssertPopulation(host, player, next, sandbox, cursor);
            // An unsolicited duplicate scene ACK is refused. It must not populate the destination a second time.
            cursor = player.Inbox.Snapshot().Count;
            await player.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = next, LodHighCount = 27 });
            var duplicate = await NextAsync(player, MsgId.SceneLoaded, SceneLoadedResp.Parser, m => m.LodHighCount == 27);
            Assert.Equal(ErrorCodes.SceneMissing, duplicate.Result);
            Assert.DoesNotContain(player.Inbox.Snapshot().Skip(cursor), e => e.IsGame(GameAoiSink.SyncAoiView));
        }
        await WaitForLogout(host);
        await using (var relog = await host.InWorldAsync("Producer", create: false))
            await AssertPopulation(host, relog, next, sandbox);
        await WaitForLogout(host);
        await host.RestartAsync();
        PlacePointNpcs(host);
        await using var restored = await host.InWorldAsync("Producer", create: false);
        await AssertPopulation(host, restored, next, sandbox);
        await WalkFightAndSortBag(host, restored);
        await host.OnLoopAsync(() => Assert.Contains(host.Session(restored).Items, item => item.Entry == OrdinaryDrop));
    }

    private static void PlacePointNpcs(TestServer host)
    {
        // Exercise the shared placement API even when its original feature owner is absent.
        var world = host.Service<WorldData>();
        world.PlacePointNpcs(Field, [(PointNpc, 4)]);
        world.PlacePointNpcs(SyntheticData.Town, [(PointNpc, 4)]);
    }

    private static async Task AssertPopulation(TestServer host, BotClient player, long scene, bool sandbox, int cursor = 0)
    {
        await host.UntilAsync(() => host.Session(player).SceneEntry == scene && host.Session(player).Handoff == null, "scene publication completed");
        // An ordered reply after publication bounds the negative assertion on the actual wire.
        await player.SendGameAsync(MsgId.ClientEnterMainUi, new ClientEnterRes());
        await NextAsync(player, MsgId.ClientEnterMainUi, ClientEnterRes.Parser);
        var entities = player.Inbox.Snapshot().Skip(cursor).Where(e => e.IsGame(GameAoiSink.SyncAoiView))
            .SelectMany(e => AoIViewChangeData.Parser.ParseFrom(e.Body).Bases).ToArray();
        Assert.Contains(entities, e => e.EntityTemplateID == Monster);
        Assert.Contains(entities, e => e.EntityTemplateID == Kafra);
        Assert.Contains(entities, e => e.EntityTemplateID == Portal);
        Assert.Equal(!sandbox, entities.Any(e => e.EntityTemplateID == PointNpc));
        Assert.Equal(!sandbox, entities.Any(e => e.EntityTemplateID == SpecialMonster));
        Assert.Equal(!sandbox, entities.Any(e => e.EntityTemplateID == Boss));
        Assert.Equal(!sandbox, entities.Any(e => e.EntityTemplateID == StoryNpc));
        var nodes = entities.Where(e => e.EntityTemplateID == Node).ToArray();
        if (sandbox) Assert.Empty(nodes);
        else Assert.Equal(NodePoint, Assert.Single(nodes).CollectionInfo?.PointConfigId);
        await host.OnLoopAsync(() =>
        {
            var units = host.Service<World>().UnitsIn(host.Session(player).WorldScene);
            Assert.Equal(sandbox ? 0 : 1, units.OfType<GatheringUnit>().Count(u => u.NpcId == Node && u.Source.Id == NodePoint));
            Assert.Equal(sandbox ? 0 : 1, units.OfType<MonsterUnit>().Count(u => u.Template.NpcId == Boss));
            var ordinary = Assert.Single(units.OfType<MonsterUnit>(), u => u.Template.NpcId == Monster);
            Assert.Contains(host.Service<BuffService>().UnitBuffs(ordinary), buff => buff.ConfigId == BirthBuff);
        });
    }

    private static void WriteActivationActors(Catalogue catalogue)
    {
        JsonObject Read(string path) => JsonNode.Parse(File.ReadAllText(Path.Combine(catalogue.Root, path)))!.AsObject();
        var npcs = Read("config/NPCConfig.json");
        npcs[Monster.ToString(CultureInfo.InvariantCulture)]!["_kBornEventBuff"] = JsonNode.Parse("[[97911,-1,1,10000]]");
        catalogue.Write("config/BuffConfig.json", """{"97911":{"_iID":97911,"_iBuffID":97911,"_iTime":-1}}""");
        npcs["97912"] = JsonNode.Parse("""{"_iID":97912,"_iNPCType":2}""");
        npcs["97913"] = JsonNode.Parse("""{"_iID":97913,"_iNPCType":2}""");
        npcs["97907"] = JsonNode.Parse("""{"_iID":97907,"_iNPCType":1,"_iNPCSubType":7,"_iAttribute":9812,"_iLevel":1}""");
        npcs["97900"] = JsonNode.Parse("""{"_iID":97900,"_iNPCType":2,"_iNPCSubType":12,"_iSubTypeValue":97902,"_iInteractID":[97903]}""");
        npcs["97905"] = JsonNode.Parse("""{"_iID":97905,"_iNPCType":1,"_iNPCSubType":4,"_iAttribute":9812,"_iLevel":1}""");
        npcs["97906"] = JsonNode.Parse("""{"_iID":97906,"_iNPCType":2}""");
        catalogue.Write("config/NPCConfig.json", npcs.ToJsonString());
        catalogue.Write("config/NPCInteractConfig.json", """{"97903":{"_iID":97903,"_iStatusID":5}}""");
        catalogue.Write("config/RefreshInfo.json", """{"97904":{"_iID":97904,"_kUnitIDs":[[97900,1]],"_iMinExistUnitNum":1,"_iUnitNum":1,"_iRefreshTime":30}}""");
        catalogue.Write("config/LifeCollectionConfig.json", """{"97902":{"_iID":97902,"_iMapIds":[10111,10112]}}""");
        catalogue.Write("sceneeditor/MapLinkData.json", """{"Capra":{"10111":{},"10112":{}}}""");
        var map = Read("sceneeditor/synthetic_field.json");
        map["m_kMonsterSpawnPoints"] = JsonNode.Parse("""{"4":{"position":{"x":9,"y":0,"z":10},"direction":0}}""");
        map["kNpcList"]!["3"] = JsonNode.Parse("""{"NpcTag":26,"NpcId":97913,"x":12,"z":12}""");
        map["kNpcList"]!["2"] = JsonNode.Parse("""{"NpcTag":2,"IsServerNpc":true,"NpcId":97906,"x":10,"z":10}""");
        map["m_kWorldMonsterSpawnGroups"]!["2"] = JsonNode.Parse("""{"Id":2,"useRefreshInfo":true,"m_iRefreshId":97904}""");
        map["m_kWorldMonsterSpawnGroups"]!["3"] = JsonNode.Parse("""{"Id":3,"genNumberRandomRange":{"x":1,"y":1}}""");
        map["m_kWorldMonsterSpawnGroups"]!["4"] = JsonNode.Parse("""{"Id":4,"genNumberRandomRange":{"x":1,"y":1}}""");
        var points = map["m_kWorldMonsterSpawnPoints"]!;
        points["97907"] = JsonNode.Parse("""{"Id":97907,"monsterGroupId":4,"position":{"x":9,"y":0,"z":10},"m_kConfigIds":[97907]}""");
        points["97901"] = JsonNode.Parse("""{"Id":97901,"monsterGroupId":2,"position":{"x":10,"y":0,"z":11},"direction":0}""");
        points["97905"] = JsonNode.Parse("""{"Id":97905,"monsterGroupId":3,"position":{"x":11,"y":0,"z":10},"m_kConfigIds":[97905]}""");
        catalogue.Write("sceneeditor/synthetic_town.json", map.ToJsonString());
        catalogue.Write("sceneeditor/synthetic_field.json", map.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OriginalOwnersAndSavedBonusTimeFollowTheProfileAcrossRecoveryAndTimers(bool sandbox)
    {
        using var catalogue = new Catalogue();
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox), CreateFakeClock());
        var registrations = host.Service<IServiceProviderIsService>();
        foreach (var type in new[] { typeof(GatheringService), typeof(WildAfkService), typeof(FlyingDragonService), typeof(MvpService),
            typeof(DungeonService), typeof(AuctionService), typeof(GuildService), typeof(SeasonTalentService), typeof(StandardCharacterRecovery),
            typeof(AwardService), typeof(TaskService.QuestServices), typeof(IEquipmentFeatureStats), typeof(ParagonService), typeof(ActivityPassService),
            typeof(CardEffects), typeof(ResonancePassives), typeof(EmblemService), typeof(ICombatRestraints) })
            Assert.Equal(!sandbox, registrations.IsService(type));
        var character = host.Service<CharacterService>();
        var rewards = host.Service<RewardService>();
        Assert.Equal(!sandbox, character.RestoreLegacyExpiry != null);
        Assert.Equal(!sandbox, character.SettleRankEntitlement != null);
        Assert.Equal(!sandbox, character.ConvertBaseOverflow != null);
        Assert.Equal(!sandbox, character.AutoDecomposeReturns != null);
        Assert.Equal(!sandbox, character.StageFirstCardSight != null);
        Assert.Equal(!sandbox, rewards.ModifyKillDrops != null);
        Assert.Equal(!sandbox, rewards.FieldAutoBattleExp != null);
        Assert.Equal(!sandbox, rewards.ActiveDropQuest != null);
        Assert.Equal(!sandbox, rewards.QualifiesForBonus != null);
        Assert.Equal(!sandbox, host.App.Services.GetServices<IStartupInitializer>().Any());
        if (sandbox)
        {
            Type[] allowed = [typeof(WorldRoleLifecycle), typeof(SceneService), typeof(WorldCoreService),
                typeof(Server.Game.Persistence.SettingsPersistence), typeof(CombatService), typeof(BuffService),
                typeof(CharacterService), typeof(FunctionService), typeof(GuideService), typeof(SkillService), typeof(TaskService),
                typeof(DailyActivityService), typeof(CrfShopLifecycle), typeof(InstanceService)];
            Assert.Equal(allowed.OrderBy(type => type.FullName), host.App.Services.GetServices<IRoleLifecycle>().Select(owner => owner.GetType()).OrderBy(type => type.FullName));
            var expected = File.ReadAllLines(Path.Combine(ClientData.RepoRoot, "tests", "Ro3Emu.Tests", "Snapshots", "sandbox-role-lifecycle-order.txt"));
            Assert.Equal(expected, host.Service<RoleSystems>().DescribeOrder());
            await host.OnLoopAsync(() => AssertDesktopTickers(host.Loop));
            HookOrderTests.AssertRegisteredOrder(host.App.Services, sandbox: true);
        }
        long role;
        await using (var initial = await host.InWorldAsync("Recovery"))
            role = (long)initial.Self!.Uuid;
        await WaitForLogout(host);
        byte[] saved = JsonSerializer.SerializeToUtf8Bytes(new WildAfkService.State
        {
            DailyEpoch = 1, ConsumedTodaySeconds = 90, Info = new DBWildAFKInfo { IsInit = true, HighMultiplierTimeSeconds = 77 },
        });
        host.Service<RoleStore>().SaveWildAfk(role, saved);
        const string History = """{"7":{"Id":7,"PlayBook":101,"Start":"2020-01-01","End":"2020-02-01"}}""";
        host.Service<AccountStore>().WriteLegacySync<int>(new SeasonStateWritePlan("season_history", History));
        await host.RestartAsync();
        Assert.Equal(!sandbox, host.Service<SeasonService>().History.ContainsKey(7));
        Assert.Equal(History, host.Service<AccountStore>().ReadSync<string?>(new SeasonStateReadPlan("season_history")));
        await using (var restored = await host.InWorldAsync("Recovery", create: false))
        {
            await host.UntilAsync(() => host.Session(restored).Handoff == null, "restored scene ready");
            await restored.SendGameAsync(MsgId.SaveSetting, new SaveSettingReq
            {
                Type = { SettingType.WildAfk }, DbSettingInfo = new DBSettingInfo { WildAFKInfo = new SettingWildAFKInfo() },
            });
            Assert.Equal(0, (await NextAsync(restored, MsgId.SaveSetting, SaveSettingResp.Parser)).Result);
            host.FakeClock!.Advance(TimeSpan.FromDays(2));
            await host.AdvanceAsync(TimeSpan.FromSeconds(1));
            await restored.SendGameAsync(MsgId.Heartbeat, new Pong());
            await NextAsync(restored, MsgId.Heartbeat, Pong.Parser);
            Assert.Equal(!sandbox, host.Session(restored).Activities.WildAfk != null);
        }
        await WaitForLogout(host);
        var bytes = Assert.IsType<byte[]>(host.Service<RoleStore>().LoadWildAfk(role));
        if (sandbox) Assert.Equal(saved, bytes);
        else Assert.True(JsonSerializer.Deserialize<WildAfkService.State>(bytes)!.DailyEpoch > 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacySceneAndUnattributedOfflineEffectAreAdmittedByTheirOwners(bool sandbox)
    {
        using var catalogue = new Catalogue();
        const int ClosedMap = 97908, Effect = 97909, Earned = 97910;
        string path = "config/MapConfig.json";
        var maps = JsonNode.Parse(File.ReadAllText(Path.Combine(catalogue.Root, path)))!.AsObject();
        maps["97908"] = JsonNode.Parse("""{"_iID":97908,"_iSceneType":8,"_kResSceneEditorName":"synthetic_field","_iMapResourceID":9811}""");
        catalogue.Write(path, maps.ToJsonString());
        catalogue.Write("config/BuffConfig.json", """
            {"97909":{"_iID":97909,"_iBuffID":97909,"_iOffline":2,"_iTime":3600},
             "97910":{"_iID":97910,"_iBuffID":97910,"_iOffline":2,"_iTime":3600}}
            """);
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox), CreateFakeClock());
        long role;
        await using (var initial = await host.InWorldAsync("Historical"))
            role = (long)initial.Self!.Uuid;
        await WaitForLogout(host);
        var roles = host.Service<RoleStore>();
        roles.SavePosition(role, ClosedMap, 10, 0, 10, 0);
        byte[] blob = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Buffs = new[] { new { ConfigId = Effect,
            ExpireMs = host.Clock.GetUtcNow().AddHours(1).ToUnixTimeMilliseconds(), DurationMs = 3600000,
            SourceId = role, PileCount = 1, Changes = Array.Empty<int>() } }
        });
        roles.SaveOfflineBuffs(role, blob);
        await host.RestartAsync();
        await using (var restored = await host.InWorldAsync("Historical", create: false))
        {
            await host.UntilAsync(() => host.Session(restored).Handoff == null, "restored scene ready");
            Assert.Equal(sandbox ? Field : ClosedMap, host.Session(restored).SceneEntry);
            Assert.Equal(!sandbox, host.Session(restored).Buffs.Any(b => b.ConfigId == Effect));
        }
        await WaitForLogout(host);
        if (sandbox) Assert.Equal(blob, host.Service<RoleStore>().LoadOfflineBuffs(role));
        await using (var playing = await host.InWorldAsync("Historical", create: false))
            await host.OnLoopAsync(() => host.Service<BuffService>().AddAsync(host.Session(playing), Earned, 60000, role));
        await WaitForLogout(host);
        await host.RestartAsync();
        await using var again = await host.InWorldAsync("Historical", create: false);
        Assert.Contains(host.Session(again).Buffs, b => b.ConfigId == Earned);
        Assert.Equal(!sandbox, host.Session(again).Buffs.Any(b => b.ConfigId == Effect));
        if (sandbox)
        {
            var stored = JsonNode.Parse(host.Service<RoleStore>().LoadOfflineBuffs(role)!)!;
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(blob)!["Buffs"], stored["Buffs"]));
        }
    }
}
