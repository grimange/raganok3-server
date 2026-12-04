using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task CappedKillAndLegacyEntitlementHaveIndependentOwners(bool sandbox, bool outstanding)
    {
        using var catalogue = new Catalogue();
        catalogue.Write("config/BaseLvLimitConfig.json", """{"10001":{"_iID":10001,"_iDay":1,"_iBaseLimit":2}}""");
        catalogue.Write("config/JobLvConfig.json", """{"101":{"_iID":101,"_iMaxJobLv":3,"_iJobeExp":100},"102":{"_iID":102,"_iMaxJobLv":3,"_iJobeExp":100}}""");
        catalogue.Write("config/BaseLvConfig.json", """{"1":{"_iID":1,"_iBaseExp":12},"2":{"_iID":2,"_iBaseExp":20}}""");
        // Isolate one kill worth 7 Base EXP and 1 Job EXP. The story quest must not complete on standard.
        var tasks = ReadTable(catalogue, "TaskConfig");
        tasks[TaskService.FirstTask.ToString(CultureInfo.InvariantCulture)]!["_kProgressTarget"] = JsonNode.Parse("[[104002,777771,1]]");
        catalogue.Write("config/TaskConfig.json", tasks.ToJsonString());
        var npcs = ReadTable(catalogue, "NPCConfig");
        npcs[Monster.ToString(CultureInfo.InvariantCulture)]!["_iLevel"] = 2;
        catalogue.Write("config/NPCConfig.json", npcs.ToJsonString());
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox));
        long role;
        await using (var fresh = await host.InWorldAsync("Capped"))
            role = (long)fresh.Self!.Uuid;
        await WaitForLogout(host);
        var roles = host.Service<RoleStore>();
        var progress = roles.LoadProgress(role);
        progress.Level = 2;
        progress.JobLevel = 1;
        progress.ParagonLevel = 4;
        progress.ParagonExp = 11;
        roles.SaveProgress(role, progress);
        roles.SavePosition(role, Field, 10, 0, 10, 0);
        byte[] before = outstanding ? """{"Granted":8,"Remaining":3,"Rank":0,"Origin":"historical"}"""u8.ToArray() : [];
        roles.SaveJobExpCatchUp(role, before);
        int selectedJob = sandbox ? 0 : 3;
        await using (var player = await host.InWorldAsync("Capped", create: false))
        {
            await host.UntilAsync(() => host.Session(player).Handoff == null, "selection ready");
            Assert.Equal(selectedJob, roles.LoadProgress(role).JobExp);
            await player.WalkAsync(11, 0, 10, stop: true);
            await host.UntilAsync(() => host.Session(player).Position.X == 11, "walk accepted");
            var monster = await host.OnLoopAsync(() => Task.FromResult(host.Service<World>().UnitsIn(host.Session(player).WorldScene)
                .OfType<MonsterUnit>().Single(unit => unit.Template.NpcId == Monster)));
            if (outstanding)
            {
                var accounts = host.Service<AccountStore>();
                FixtureSql.Execute(accounts, "CREATE TRIGGER refuse_kill BEFORE INSERT ON operation_receipt WHEN NEW.command_kind='monster-kill' BEGIN SELECT RAISE(ABORT,'refused kill'); END");
                try
                {
                    await Assert.ThrowsAsync<SqliteException>(() => host.OnLoopAsync(async () =>
                    {
                        long hp = monster.Hp;
                        monster.Hp = 0;
                        await host.Service<CombatService>().SettleMonsterHitAsync(host.Session(player), monster, hp, hp);
                    }));
                    Assert.True(monster.Hp > 0);
                    Assert.Null(monster.RewardSettlement);
                    var retained = roles.LoadProgress(role);
                    Assert.Equal((11L, (long)selectedJob), (retained.ParagonExp, retained.JobExp));
                    Assert.DoesNotContain(host.Service<ItemStore>().Load(role), i => i.Entry == OrdinaryDrop);
                    Assert.Equal(0, CountKillReceipts(accounts));
                }
                finally { FixtureSql.Execute(accounts, "DROP TRIGGER refuse_kill"); }
            }
            await player.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = Attack, TargetId = monster.Uid });
            Assert.Equal(0, (await NextAsync(player, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
            await host.UntilAsync(() => host.Session(player).Items.Any(i => i.Entry == OrdinaryDrop), "ordinary drop committed");
            await host.OnLoopAsync(() => host.Service<RewardService>().PrepareKilledAsync(host.Session(player), monster));
            Assert.Equal(1, CountKillReceipts(host.Service<AccountStore>()));
        }
        await WaitForLogout(host);
        await host.RestartAsync();
        await using var restored = await host.InWorldAsync("Capped", create: false);
        var store = host.Service<RoleStore>();
        var settled = store.LoadProgress(role);
        Assert.Equal((2, 0L, 4, sandbox ? 11L : 18L, (long)selectedJob + 1),
            (settled.Level, settled.Exp, settled.ParagonLevel, settled.ParagonExp, settled.JobExp));
        Assert.Contains(host.Service<ItemStore>().Load(role), i => i.Entry == OrdinaryDrop);
        var marker = store.LoadJobExpCatchUp(role);
        if (sandbox) Assert.Equal(before, marker);
        else
        {
            var debt = JsonSerializer.Deserialize<CharacterService.JobExpCatchUpState>(marker!)!;
            Assert.Equal((outstanding ? 11L : 3L, 0L), (debt.Granted, debt.Remaining));
        }
    }

    private static long CountKillReceipts(AccountStore accounts)
    {
        using var db = accounts.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT count(*) FROM operation_receipt WHERE command_kind='monster-kill'";
        return (long)query.ExecuteScalar()!;
    }

    private static JsonObject ReadTable(Catalogue catalogue, string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(catalogue.Root, "config", name + ".json")))!.AsObject();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OrdinarySkillPlanAndQueueEditsSurviveRestart(bool sandbox)
    {
        const int Group = 10000, Unknown = 987654;
        using var catalogue = new Catalogue();
        var skills = ReadTable(catalogue, "SkillConfig");
        skills[Attack.ToString(CultureInfo.InvariantCulture)]!["_iQueue"] = 1;
        skills[Attack.ToString(CultureInfo.InvariantCulture)]!["_iInitialLevel"] = 1;
        catalogue.Write("config/SkillConfig.json", skills.ToJsonString());
        catalogue.Write("config/JobConfig.json", """{"1000":{"_iID":1000,"_iJobRank":1,"_kSkillNormalID":[1000001]}}""");
        catalogue.Write("config/SkillTreeConfig.json", """{"1":{"_iID":1,"_iJob":1000,"_iY":1,"_iX1":10000}}""");
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox));
        long role;
        await using (var player = await host.InWorldAsync("Loadouts"))
        {
            role = (long)player.Self!.Uuid;
            await player.SendGameAsync(SkillService.SwitchPlan, new SwitchPlanReq { Plan = 1 });
            Assert.Equal(0, (await NextAsync(player, SkillService.SwitchPlan, SwitchPlanResp.Parser)).Result);
            await player.SendGameAsync(SkillService.RenamePlan, new SkillPlanChangeNameReq { Plan = 1, Name = "Field" });
            Assert.Equal(0, (await NextAsync(player, SkillService.RenamePlan, SkillPlanChangeNameResp.Parser)).Result);
            var edit = new SkillGrowthSkillPlanUpdateReq { Plan = 1 };
            edit.LevelUpList[Group] = new SkillData { SkillId = Group, SkillLevel = 1 };
            await player.SendGameAsync(SkillService.PlanUpdate, edit);
            Assert.Equal(0, (await NextAsync(player, SkillService.PlanUpdate, SkillGrowthSkillPlanUpdateResp.Parser)).Result);
            var queue = new SkillQueueUpdateReq { Plan = 1, OpType = SkillLoadOperation.SkillLoadOpLoad, Info = edit.LevelUpList[Group] };
            await player.SendGameAsync(SkillService.QueueUpdate, queue);
            Assert.Equal(0, (await NextAsync(player, SkillService.QueueUpdate, SkillQueueUpdateResp.Parser)).Result);
            var store = host.Service<RoleStore>();
            var before = store.LoadSkillPlans(role);
            edit.LevelUpList[Unknown] = new SkillData { SkillId = Unknown, SkillLevel = 1 };
            await player.SendGameAsync(SkillService.PlanUpdate, edit);
            Assert.Equal(ErrorCodes.SkillNotInTree, (await NextAsync(player, SkillService.PlanUpdate, SkillGrowthSkillPlanUpdateResp.Parser)).Result);
            queue.Info = edit.LevelUpList[Unknown];
            await player.SendGameAsync(SkillService.QueueUpdate, queue);
            Assert.Equal(ErrorCodes.SkillNotLearned, (await NextAsync(player, SkillService.QueueUpdate, SkillQueueUpdateResp.Parser)).Result);
            Assert.Equal(before, store.LoadSkillPlans(role));
        }
        await WaitForLogout(host);
        await host.RestartAsync();
        await using var restored = await host.InWorldAsync("Loadouts", create: false);
        var plans = DBSkillData.Parser.ParseFrom(host.Service<RoleStore>().LoadSkillPlans(role));
        Assert.Equal(1, plans.CurrentPlanIndex);
        var selected = plans.SkillAssignPlans[1];
        Assert.Equal(("Field", 1, Group), (selected.Name, selected.SkillAssigns[Group].SkillLevel, selected.SkillQueue[0].SkillId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InventoryRepairsCombatModifiersAndPackSubtypesFollowTheirOwners(bool sandbox)
    {
        const int Gear = 3990104, AttackStat = 103, Timed = 3990003;
        using var catalogue = new Catalogue();
        catalogue.Write("config/JobResonanceActiveConfig.json", """{"1":{"_iId":1,"_iJob":1000,"_iJobResonanceId":2,"_iJobResonanceSkills":[]}}""");
        catalogue.Write("config/JobResonanceConfig.json", """{"2":{"_iJobResonanceId":2,"_kAttribute":[[88888,37]]}}""");
        var items = ReadTable(catalogue, "ItemConfig");
        items[Gear.ToString(CultureInfo.InvariantCulture)]!["_iEquipId"] = 3990002;
        items[Timed.ToString(CultureInfo.InvariantCulture)]!["_iTimeBoundEnum"] = 1;
        items[Timed.ToString(CultureInfo.InvariantCulture)]!["_kTimeBoundPara"] = JsonNode.Parse("[60]");
        catalogue.Write("config/ItemConfig.json", items.ToJsonString());
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox), CreateFakeClock());
        long role, bare;
        await using (var fresh = await host.InWorldAsync("Packowner"))
        {
            role = (long)fresh.Self!.Uuid;
            bare = await host.OnLoopAsync(() => Task.FromResult(host.Service<CharacterService>().Stats(host.Session(fresh))[AttackStat]));
        }
        await WaitForLogout(host);
        var store = host.Service<ItemStore>();
        store.Insert(role, new InvItem
        {
            Entry = Gear, Stack = 2, Grid = 1, Pack = 2, Attrs = new() { [30] = AttackStat, [60] = 17 },
            Enchantments = new() { [7] = new() { Attr = new() { [AttackStat] = 29 } } }
        });
        store.Insert(role, new InvItem { Entry = Timed, Stack = 1, Pack = (int)PackType.CareerSpecial, Sort = 99 });
        store.Insert(role, new InvItem { Entry = OrdinaryDrop, Stack = 1, Pack = (int)PackType.Card, Sort = 89 });
        long expiry = host.Clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds();
        await using (var player = await host.InWorldAsync("Packowner", create: false))
        {
            var types = Enum.GetValues<PackType>().Concat([(PackType)(-1), (PackType)103, (PackType)9999]);
            foreach (var type in types)
            {
                await player.SendGameAsync(CharacterService.PackItems, new ArrangeItemReq { PackType = type });
                var reply = await NextAsync(player, CharacterService.PackItems, ArrangeItemRes.Parser, r => r.Req?.PackType == type);
                Assert.Equal(sandbox && type != PackType.Item ? ErrorCodes.FeatureUnavailable : 0, reply.Result);
            }
        }
        await WaitForLogout(host);
        await host.RestartAsync();
        await using var again = await host.InWorldAsync("Packowner", create: false);
        var bag = host.Service<ItemStore>().Load(role);
        var gear = bag.Where(i => i.Entry == Gear).ToArray();
        Assert.Equal(2, gear.Length);
        Assert.Single(gear, i => i.Grid == 1);
        Assert.All(gear, i =>
        {
            Assert.Equal(1, i.Stack);
            Assert.Equal(29, i.Enchantments[7].Attr[AttackStat]);
            Assert.Equal(1, i.Attrs![CharacterService.AttrAppraise]);
        });
        long wearing = await host.OnLoopAsync(() => Task.FromResult(host.Service<CharacterService>().Stats(host.Session(again))[AttackStat]));
        Assert.Equal(bare + 17 + (sandbox ? 0 : 29), wearing);
        var resonance = await host.OnLoopAsync(() => Task.FromResult((host.Service<CombatService>().ResonanceOf(host.Session(again)),
            host.Service<CharacterService>().Stats(host.Session(again))[88888])));
        Assert.Equal(sandbox ? (JobResonance.Inactive, 0L) : (2, 37L), resonance);
        var timed = Assert.Single(bag, i => i.Entry == Timed);
        Assert.Equal((sandbox ? 99L : 1L, sandbox ? 0L : expiry), (timed.Sort, timed.BindExpire));
        Assert.Contains(bag, i => i.Entry == OrdinaryDrop && i.Pack == (int)PackType.Item && i.Sort < 89);
    }
}
