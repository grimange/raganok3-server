using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ro3Emu.Panel;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Tests.PanelTests;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    private const string ContentApi = "/api/admin/content", ContentAdmin = "content-operator", ContentSlot = "crossing";

    [Fact]
    public async Task ManagedContentPublishesPlaysAndRollsBackWithDurableQuestAndSettlement()
    {
        using var pack = new PackFixture(quest: true);
        int port = TestPorts.FreePort();
        await using var host = await StartSyntheticAsync(o => ConfigureManaged(o, pack, port));
        string manifest = File.ReadAllText(pack.Manifest);
        long original = await PublishFirstRevisionAsync(host, port, manifest);
        await host.RestartAsync();
        long role = await CompleteManagedQuestAsync(host);
        using var editor = await ContentEditorAsync(host, port);
        await AssertManagedSelectionAsync(editor, original, original);
        await AssertManagedSettlementAsync(editor, role);

        const string Revised = "Mira has updated the trail report.";
        long updated = await StageManagedAsync(editor, original, ContentSlot, manifest.Replace(Briefing, Revised, StringComparison.Ordinal));
        await SelectManagedAsync(editor, updated, original);
        await AssertManagedSelectionAsync(editor, original, updated);
        await host.RestartAsync();
        await AssertManagedBriefingAsync(host, Revised);
        await RollBackManagedAsync(host, port, role, original, updated);
    }

    [Fact]
    public async Task ManagedContentRejectsInvalidRevisionsAndStaleSelectionAndCanRecover()
    {
        using var pack = new PackFixture(quest: true);
        int port = TestPorts.FreePort();
        bool recovery = false;
        await using var host = await StartSyntheticAsync(o => ConfigureManaged(o, pack, port, recovery));
        string manifest = File.ReadAllText(pack.Manifest);
        long original = await PublishFirstRevisionAsync(host, port, manifest);
        await host.RestartAsync();
        using var editor = await ContentEditorAsync(host, port);
        await AssertManagedDependencyAsync(editor, manifest, original);
        await AssertManagedShapeConflictAsync(editor, manifest, original);
        await AssertManagedSelectionAsync(editor, original, original);

        recovery = true;
        await host.RestartAsync();
        using var rescue = await ContentEditorAsync(host, port);
        await AssertManagedSelectionAsync(rescue, null, original);
        Assert.DoesNotContain(host.Service<WorldData>().Map(Field)!.Npcs, n => n.CrfInput != null);
        await SelectManagedAsync(rescue, 0, original);
        recovery = false;
        await host.RestartAsync();
        using var restored = await ContentEditorAsync(host, port);
        await AssertManagedSelectionAsync(restored, 0, 0);
    }

    [Fact]
    public async Task ManagedContentPanelRequiresAdminCsrfAndTheDedicatedPort()
    {
        using var pack = new PackFixture();
        int port = TestPorts.FreePort();
        await using var host = await StartSyntheticAsync(o => ConfigureManaged(o, pack, port));
        using var visitor = new PanelBrowser(PanelAddress(port));
        using var editor = await ContentEditorAsync(host, port);
        Assert.Equal(HttpStatusCode.Unauthorized, (await visitor.Http.GetAsync(ContentApi)).StatusCode);
        string catalogue = ContentApi + "/catalogue?kind=npc";
        string capabilities = ContentApi + "/capabilities";
        string stage = ContentApi + "/stage";
        var candidate = new { parent = 0, slot = ContentSlot, manifest = "{}" };
        Assert.Equal(HttpStatusCode.Unauthorized, (await visitor.Http.GetAsync(catalogue)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await visitor.Http.GetAsync(capabilities)).StatusCode);
        await using (var player = host.NewBot()) await player.LoginAsync("content-visitor", "local-password");
        Assert.Equal(HttpStatusCode.OK, (await visitor.LoginAsync("content-visitor", "local-password")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await visitor.Http.GetAsync(ContentApi)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await visitor.Http.GetAsync(catalogue)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await visitor.Http.GetAsync(capabilities)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await visitor.PostAsync(stage, candidate)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await visitor.PostAsync(ContentApi + "/revisions", candidate)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await visitor.PostAsync(ContentApi + "/selection", new { revision = 0, expected = 0 })).StatusCode);
        editor.Csrf = "wrong-token";
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PostAsync(ContentApi + "/selection", new { revision = 0, expected = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PostAsync(stage, candidate)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PostAsync(ContentApi + "/revisions", candidate)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.Http.GetAsync("/api/admin/server")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.RegisterAsync("other", "local-password")).StatusCode);
        using var gameHttp = new HttpClient { BaseAddress = new(host.Http) };
        Assert.Equal(HttpStatusCode.NotFound, (await gameHttp.GetAsync(ContentApi)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await gameHttp.GetAsync(catalogue)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await gameHttp.GetAsync(capabilities)).StatusCode);
        Assert.Contains("/pages/admin-crf.js", await editor.Http.GetStringAsync("/admin/content"), StringComparison.Ordinal);
        Assert.Contains("function crfPage", await editor.Http.GetStringAsync("/pages/admin-crf.js"), StringComparison.Ordinal);
        Assert.Empty(host.Service<Microsoft.Extensions.Options.IOptions<ServerOptions>>().Value.GmAccounts);
    }

    [Fact]
    public void ManagedContentRequiresIsolatedOptIn()
    {
        using var pack = new PackFixture();
        void Reject(Action<ServerOptions> configure, string reason)
        {
            var error = Assert.Throws<InvalidOperationException>(() => CreateSyntheticUnstarted(configure));
            Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        }

        Reject(o => o.CrfManageContent = true, "requires the CRF desktop");
        Reject(o => { pack.Configure(o); o.CrfManageContent = true; }, "an unset CrfContentPackDir");
        Reject(o => { pack.ConfigureCompatibility(o); o.CrfContentRecovery = true; }, "requires CrfManageContent");
        Reject(o => { ConfigureManaged(o, pack, o.HttpPort); }, "separate local panel port");
        Reject(o => { ConfigureManaged(o, pack, TestPorts.FreePort()); o.Panel.TrustedProxies = ["127.0.0.1"]; }, "no proxy");
    }

    private static void ConfigureManaged(ServerOptions options, PackFixture pack, int port, bool recovery = false)
    {
        pack.ConfigureCompatibility(options);
        options.CrfManageContent = true;
        options.CrfContentRecovery = recovery;
        options.Panel.Enabled = true;
        options.Panel.Port = port;
        options.Panel.Roles = new(StringComparer.Ordinal) { [ContentAdmin] = "admin" };
    }

    private static string PanelAddress(int port) => FormattableString.Invariant($"http://127.0.0.1:{port}");

    private static async Task<PanelBrowser> ContentEditorAsync(TestServer host, int port)
    {
        await using var bot = host.NewBot();
        await bot.LoginAsync(ContentAdmin, "local-password");
        var browser = new PanelBrowser(PanelAddress(port));
        Assert.Equal(HttpStatusCode.OK, (await browser.LoginAsync(ContentAdmin, "local-password")).StatusCode);
        var session = await browser.SessionAsync();
        Assert.True(session.GetProperty("crf").GetBoolean());
        Assert.Equal("admin", session.GetProperty("role").GetString());
        return browser;
    }

    private static async Task<long> PublishFirstRevisionAsync(TestServer host, int port, string manifest)
    {
        using var editor = await ContentEditorAsync(host, port);
        long original = await StageManagedAsync(editor, 0, ContentSlot, manifest);
        Assert.True((await ValidateManagedAsync(editor, original)).Valid);
        await SelectManagedAsync(editor, original, 0);
        await AssertManagedSelectionAsync(editor, 0, original);
        Assert.DoesNotContain(host.Service<WorldData>().Map(Field)!.Npcs, n => n.CrfInput != null);
        return original;
    }

    private static async Task<long> CompleteManagedQuestAsync(TestServer host)
    {
        await using var player = await host.InWorldAsync("ContentTester");
        long role = (long)player.Self!.Uuid;
        await QuestNotice(host, player, TrailInput, Briefing);
        await QuestNotice(host, player, AcceptQuest, "Quest progress 0/2.");
        await HuntPackMonster(host, player);
        await HuntPackMonster(host, player);
        await QuestNotice(host, player, TurnInQuest, "Quest completed.");
        Assert.Equal(3, DurableQuestReward(host, role));
        return role;
    }

    private static async Task AssertManagedBriefingAsync(TestServer host, string briefing)
    {
        await using var player = await host.InWorldAsync("ContentTester", create: false);
        await QuestNotice(host, player, TrailInput, briefing + "\nQuest completed.");
    }

    private static async Task RollBackManagedAsync(TestServer host, int port, long role, long original, long updated)
    {
        using (var editor = await ContentEditorAsync(host, port))
        {
            await AssertManagedSelectionAsync(editor, updated, updated);
            await AssertManagedSettlementAsync(editor, role);
            await SelectManagedAsync(editor, original, updated);
        }
        await host.RestartAsync();
        await using (var player = await host.InWorldAsync("ContentTester", create: false))
        {
            await QuestNotice(host, player, TrailInput, Briefing + "\nQuest completed.");
            await QuestNotice(host, player, TurnInQuest, "Quest completed.");
        }
        Assert.Equal(3, DurableQuestReward(host, role));
        using var restored = await ContentEditorAsync(host, port);
        await AssertManagedSelectionAsync(restored, original, original);
        await AssertManagedSettlementAsync(restored, role);
        var (total, _) = await host.Service<AccountStore>().ReadPanelAsync<(int, List<AdminAuditRow>)>(new AdminAuditRead(0, 25, "crf-select"));
        Assert.Equal(3, total);
    }

    private static async Task AssertManagedSettlementAsync(PanelBrowser editor, long role)
    {
        var result = await editor.GetJsonAsync(FormattableString.Invariant($"{ContentApi}/players/{role}"));
        var found = await editor.GetJsonAsync(ContentApi + "/players?name=contenttester");
        Assert.Equal(result.GetProperty("role").GetString(), found.GetProperty("role").GetString());
        var quest = result.GetProperty("progress").GetProperty("quests").GetProperty(QuestKey);
        Assert.True(quest.GetProperty("completed").GetBoolean());
        Assert.Equal(2, quest.GetProperty("kills").GetInt32());
        Assert.Single(result.GetProperty("receipts").EnumerateArray(),
            entry => entry.GetProperty("command").GetString() == EconomyMutation.CrfQuestTurnIn);
    }

    private static async Task AssertManagedDependencyAsync(PanelBrowser editor, string manifest, long original)
    {
        string dependent = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ContentPacks", "waystation", "manifest.json"));
        var stale = await editor.PostAsync(ContentApi + "/revisions", new { parent = 0, slot = "waystation", manifest = dependent });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var diagnostic = await stale.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("stale-base", diagnostic.GetProperty("code").GetString());
        Assert.Equal(original, diagnostic.GetProperty("latest").GetInt64());

        long orphan = await StageManagedAsync(editor, 0, "waystation", dependent, allowBranch: true);
        Assert.Equal(original + 1, orphan);
        var report = await ValidateManagedAsync(editor, orphan);
        Assert.False(report.Valid);
        Assert.Contains("waystation/manifest.json", report.Error, StringComparison.Ordinal);
        Assert.Contains("dependencies[0]", report.Error, StringComparison.Ordinal);
        Assert.Contains("trail-crossing", report.Error, StringComparison.Ordinal);

        long full = await StageManagedAsync(editor, orphan, ContentSlot, manifest);
        var revision = await editor.GetJsonAsync(ManagedRevisionPath(full));
        var dependency = Assert.Single(revision.GetProperty("packs")[1].GetProperty("dependencies").EnumerateArray());
        Assert.Equal(Trail, dependency.GetProperty("id").GetString());
        Assert.True((await ValidateManagedAsync(editor, full)).Valid);
        await AssertManagedRefusalAsync(editor, full, 0, "Publication changed");

        var remove = await editor.PostAsync(ContentApi + "/revisions", new { parent = full, slot = ContentSlot, remove = true });
        Assert.Equal(HttpStatusCode.OK, remove.StatusCode);
        long removed = (await remove.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revision").GetInt64();
        Assert.False((await ValidateManagedAsync(editor, removed)).Valid);
        await AssertManagedRefusalAsync(editor, removed, original, "dependencies[0]");
    }

    private static async Task AssertManagedShapeConflictAsync(PanelBrowser editor, string manifest, long original)
    {
        long incompatible = await StageManagedAsync(editor, original, ContentSlot,
            manifest.Replace(Patrol, "new-patrol", StringComparison.Ordinal), allowBranch: true);
        var report = await ValidateManagedAsync(editor, incompatible);
        Assert.False(report.Valid);
        Assert.Contains("incompatible quest", report.Error, StringComparison.Ordinal);
        await AssertManagedRefusalAsync(editor, incompatible, original, "new quest ID");
    }

    private static async Task<long> StageManagedAsync(PanelBrowser editor, long parent, string slot, string manifest,
        bool allowBranch = false)
    {
        var response = await editor.PostAsync(ContentApi + "/revisions", new { parent, slot, manifest, allowBranch });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        long revision = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revision").GetInt64();
        var stored = await editor.GetJsonAsync(ManagedRevisionPath(revision) + "/packs/" + slot);
        Assert.Equal(manifest, stored.GetProperty("manifest").GetString());
        return revision;
    }

    private static string ManagedRevisionPath(long revision) => FormattableString.Invariant($"{ContentApi}/revisions/{revision}");

    private static async Task<PanelCrfValidation> ValidateManagedAsync(PanelBrowser editor, long revision) =>
        (await editor.Http.GetFromJsonAsync<PanelCrfValidation>(ManagedRevisionPath(revision) + "/validate"))!;

    private static async Task SelectManagedAsync(PanelBrowser editor, long revision, long expected)
    {
        var response = await editor.PostAsync(ContentApi + "/selection", new { revision, expected });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task AssertManagedRefusalAsync(PanelBrowser editor, long revision, long expected, string reason)
    {
        var response = await editor.PostAsync(ContentApi + "/selection", new { revision, expected });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(reason, body.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    private static async Task AssertManagedSelectionAsync(PanelBrowser editor, long? running, long selected)
    {
        var status = await editor.Http.GetFromJsonAsync<PanelCrfOverview>(ContentApi);
        Assert.NotNull(status);
        Assert.Equal(running, status.Running);
        Assert.Equal(selected, status.Selected);
    }
}
