using System.Diagnostics;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    private const string StudioResults = "RO3EMU_STUDIO_RESULTS";
    private const string StudioPlayer = "StudioAuthor";
    private const long StudioRevision = 8;

    public sealed class ContentStudioBrowserFactAttribute : FactAttribute
    {
        public ContentStudioBrowserFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(StudioResults)))
                Skip = $"Set {StudioResults} and install Playwright to run the browser campaign.";
        }
    }

    [ContentStudioBrowserFact]
    public async Task ContentStudioBrowserPublishesCampaignAndRollsBackAfterGameplay()
    {
        using var workshop = new WorkshopFixture();
        using var dungeon = new DungeonFixture(CrossingKeep);
        using var objective = new ObjectiveFixture();
        int port = TestPorts.FreePort();
        await using var host = await StartStudioHost(workshop, dungeon, objective, port);
        using var editor = await ContentEditorAsync(host, port);
        await RunStudioBrowser(port, "author");
        await RunStudioBrowser(port, "drafts");
        await AssertManagedSelectionAsync(editor, 0, StudioRevision);
        Assert.DoesNotContain(host.Service<WorldData>().Map(Field)!.Npcs, n => n.CrfInput != null);

        await host.RestartAsync();
        long role = await PlayStudioCampaign(host);
        await PlayStudioWaystation(host);
        await PlayStudioDungeons(host);
        await RunStudioBrowser(port, "rollback");
        await host.RestartAsync();

        Assert.DoesNotContain(host.Service<WorldData>().Map(Field)!.Npcs, n => n.CrfInput != null);
        Assert.True((await GeneralBook(host, role))[DialogueQuest].Completed);
        Assert.Equal(1, host.Service<RoleStore>().LoadProgress(role).Skills[FieldSkill]);
        await RunStudioBrowser(port, "restored");
    }

    private static Task<TestServer> StartStudioHost(WorkshopFixture workshop, DungeonFixture dungeon, ObjectiveFixture objective, int port)
    {
        var data = workshop.Merchant.Compatibility;
        foreach (string table in new[] { "MultiverseGroupConfig", "NPCDropConfig", "DropPoolConfig", "DropGroupConfig" })
            data.Write($"config/{table}.json", File.ReadAllText(Path.Combine(objective.Base.Compatibility.Root, $"config/{table}.json")));
        var npcs = ReadTable(data, "NPCConfig");
        npcs["16320099"]!["_iDrop"] = 9739;
        npcs["16320002"] = ReadTable(dungeon.Merchant.Compatibility, "NPCConfig")["16320002"]!.DeepClone();
        npcs["16320002"]!["_iDrop"] = 0;
        data.Write("config/NPCConfig.json", npcs.ToJsonString());

        var clock = CreateFakeClock(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero));
        clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        return StartSyntheticAsync(o =>
        {
            Configure(o, data, sandbox: true);
            o.CrfManageContent = true;
            o.Panel.Enabled = true;
            o.Panel.Port = port;
            o.Panel.Roles = new(StringComparer.Ordinal) { [ContentAdmin] = "admin" };
        }, clock);
    }

    private static async Task<long> PlayStudioCampaign(TestServer host)
    {
        await using var player = await host.InWorldAsync(StudioPlayer);
        await FinishMerchantPatrol(host, player, HuntStudioPatrol);
        await OpenMerchant(host, player);
        Assert.Equal(0, (await MerchantBuy(player, MerchantNpc(host), MerchantOffer, SupplyPrice)).Result);

        long role = (long)player.Self!.Uuid;
        long npc = Instructor(host);
        long bench = await BenchOffer(host, player);
        long craft = await DialogueNotice(player, MerchantInteraction(npc, AcceptQuest, bench), Bench);
        Assert.Equal(1, host.Service<RoleStore>().LoadProgress(role).Skills[FieldSkill]);
        await DialogueNotice(player, MerchantInteraction(npc, TurnInQuest, craft), Bench);
        Assert.Equal(2, DurableQuestReward(host, role));

        npc = WatchNpc(host);
        long offer = await DialogueNotice(player, MerchantInteraction(npc, TrailInput), WatchBrief);
        await DialogueNotice(player, MerchantInteraction(npc, AcceptQuest, offer), WatchStarted);
        var targets = await WatchUnits(host, host.Session(player).RuntimeMap, 4);
        Assert.Equal(4, targets.Select(target => target.Home).Distinct().Count());
        int watchSupply = WatchSupply(host, role);
        await KillWatchTarget(host, player, targets[0]);
        await KillWatchTarget(host, player, targets[1]);
        Assert.Equal(watchSupply + 3, WatchSupply(host, role));
        await host.AdvanceAsync(TimeSpan.FromSeconds(46));
        return role;
    }

    private static async Task PlayStudioWaystation(TestServer host)
    {
        await using var player = await host.InWorldAsync("StudioScout");
        await AssertNpcReply(player, AuthoredRequest(host, Report, AcceptQuest, 1), ErrorCodes.TaskRequirements);
        await AuthoredNotice(host, player, RouteQuest, AcceptQuest, 1, "specimens 0/3.");
        await HuntStudioPatrol(host, player);
        await HuntStudioPatrol(host, player);
        await ObjectiveNotice(player, ObjectiveRequest(host, "quartermaster", AcceptQuest, 1), "supplies 2/2.");
        await ObjectiveNotice(player, ObjectiveRequest(host, "lookout", TurnInQuest, 1), "instructions 1/1.");
        await WalkAt(host, player, 17);
        await WalkAt(host, player, 10);
        await AuthoredNotice(host, player, RouteQuest, TurnInQuest, 1, "Quest completed.");
        await AuthoredNotice(host, player, Report, AcceptQuest, 1, "record 5/5.");
    }

    private static async Task HuntStudioPatrol(TestServer host, BotClient player)
    {
        await host.AdvanceAsync(TimeSpan.FromSeconds(4));
        var patrol = PackMonster(host, host.Session(player).RuntimeMap);
        await KillWatchTarget(host, player, patrol);
    }

    private static async Task PlayStudioDungeons(TestServer host)
    {
        await using (var solo = await host.InWorldAsync("StudioSolo"))
        {
            await ComeOfLevel(host, solo);
            var outside = host.Session(solo).RuntimeMap;
            var run = await EnterCellar(host, solo);
            var last = await AdvanceCellarToFinalEnemy(host, solo, run);
            await HitCellarFinalEnemy(host, solo, last);
            await host.UntilAsync(() => run.ClearCommitted, "Studio solo dungeon clear committed");
            await ReturnFromCellar(host, solo, run, outside);
            Assert.Equal(3, WatchSupply(host, (long)solo.Self!.Uuid));
        }

        await using var leader = await host.InWorldAsync("StudioLeader");
        await using var partner = await host.InWorldAsync("StudioPartner");
        await PrepareKeepParty(host, leader, partner);
        var publicMap = host.Session(leader).RuntimeMap;
        var keep = await EnterKeep(host, leader, partner);
        var boss = await OpenKeepGate(host, partner, keep);
        await DefeatKeepBoss(host, leader, keep, boss);
        await AssertKeepReturn(host, keep, publicMap, leader, partner);
        await host.UntilAsync(() => WatchSupply(host, KeepRole(leader)) == 3 && WatchSupply(host, KeepRole(partner)) == 3,
            "both Studio cooperative dungeon rewards committed");
    }

    private static Task RunStudioBrowser(int port, string phase, string? evidence = null)
    {
        var output = evidence ?? Path.GetFullPath(Environment.GetEnvironmentVariable(StudioResults)!);
        var script = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ContentStudio", "browser.cjs");
        return RunAuthoringFixture(script, output, phase, PanelAddress(port), phase, output, FormattableString.Invariant($"{StudioRevision}"));
    }

    private static async Task RunAuthoringFixture(string script, string output, string phase, params string[] args)
    {
        Directory.CreateDirectory(output);
        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(script);
        foreach (var arg in args) start.ArgumentList.Add(arg);

        using var browser = Process.Start(start)!;
        var stdout = browser.StandardOutput.ReadToEndAsync();
        var stderr = browser.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            await browser.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!browser.HasExited) browser.Kill(entireProcessTree: true);
            throw;
        }

        var log = await stdout + await stderr;
        File.WriteAllText(Path.Combine(output, phase + ".log"), log);
        Assert.True(browser.ExitCode == 0, log);
    }
}
