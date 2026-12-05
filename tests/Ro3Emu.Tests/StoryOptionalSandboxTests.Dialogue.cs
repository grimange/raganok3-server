using System.Globalization;
using System.Text.Json.Nodes;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Ownership;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    private const string DialoguePackId = "trail-dialogue", DialogueQuest = DialoguePackId + "/marshal-patrol";
    private const int DirectionsInput = 9835;

    [Fact]
    public async Task DialogueRouteRechecksRoleScopeAndQuestStateBeforeSelecting()
    {
        using var packs = new DialogueFixture();
        await using var host = await StartSyntheticAsync(packs.Configure);
        await using var player = await host.InWorldAsync("DialogueRoute");
        await using var other = await host.InWorldAsync("DialogueNeighbor");
        var open = AuthoredRequest(host, DialogueQuest, TrailInput, 0);
        long role = (long)player.Self!.Uuid;
        Assert.Equal(0, await DialogueNotice(player, open, "Come back at level two."));
        var accept = AuthoredRequest(host, DialogueQuest, AcceptQuest, 1);
        await AssertNpcReply(player, accept, ErrorCodes.NpcParameter);
        Assert.Empty(await GeneralBook(host, role));

        await ComeOfLevel(host, player);
        await ComeOfLevel(host, other);
        var first = DialogueNotice(player, open, "Can you take the crossing patrol?", "take-patrol [9833]: I will patrol.");
        var second = DialogueNotice(other, open, "Can you take the crossing patrol?", "take-patrol [9833]: I will patrol.");
        long[] offers = await Task.WhenAll(first, second);
        Assert.NotEqual(offers[0], offers[1]);
        accept.Timestamp = offers[0];
        await AssertNpcReply(other, accept, ErrorCodes.NpcParameter);
        await AssertDialogueScope(host, player, accept);
        Assert.Empty(await GeneralBook(host, (long)other.Self!.Uuid));
        Assert.Empty(await GeneralBook(host, role));

        accept.Timestamp = await DialogueNotice(player, open, "Can you take the crossing patrol?");
        long active = await DialogueNotice(player, accept, "Clear one patrol at the crossing.");
        await AssertNpcReply(player, accept, ErrorCodes.NpcParameter);
        var directions = AuthoredRequest(host, DialogueQuest, DirectionsInput, active);
        Assert.Equal(0, await DialogueNotice(player, directions, "Search just north of the crossing."));
        directions.Timestamp = await DialogueNotice(player, open, "Clear one patrol at the crossing.");
        await HuntPackMonster(host, player);
        await AssertNpcReply(player, directions, ErrorCodes.TaskRequirements);
        Assert.False((await GeneralBook(host, role))[DialogueQuest].Completed);
    }

    private static async Task AssertDialogueScope(TestServer host, BotClient player, NpcInteractionReq accept)
    {
        var session = host.Session(player);
        await WalkAt(host, player, 17);
        var spoof = accept.Clone();
        spoof.Pos = ObjectiveWalk(11).Pos;
        await AssertNpcReply(player, spoof, ErrorCodes.NpcTooFar);
        await WalkAt(host, player, 10);
        var wrong = accept.Clone();
        wrong.NpcUid = Assert.Single(PackNpcs(host), n => n.Id.Pack == Trail).Uid;
        await AssertNpcReply(player, wrong, ErrorCodes.NpcParameter);

        long scene = session.SceneEntry;
        await host.OnLoopAsync(() => { session.SceneEntry = scene + 1; });
        try { await AssertNpcReply(player, accept, ErrorCodes.NpcMissing); }
        finally { await host.OnLoopAsync(() => { session.SceneEntry = scene; }); }

        await host.OnLoopAsync(() => { session.InstanceId = 99; });
        try { await AssertNpcReply(player, accept, ErrorCodes.NpcMissing); }
        finally { await host.OnLoopAsync(() => { session.InstanceId = 0; }); }

        int line = session.LineNumber;
        await host.OnLoopAsync(() => { session.LineNumber = line + 1; });
        try { await AssertNpcReply(player, accept, ErrorCodes.NpcParameter); }
        finally { await host.OnLoopAsync(() => { session.LineNumber = line; }); }
    }

    [Fact]
    public async Task DialogueAdaptersShareRefusalsAndCommittedQuestOutcomes()
    {
        using var packs = new DialogueFixture();
        await using var host = await StartSyntheticAsync(packs.Configure);
        await using var protocol = await host.InWorldAsync("DialogueProtocol");
        await using var typed = await host.InWorldAsync("DialogueTyped");
        var open = AuthoredRequest(host, DialogueQuest, TrailInput, 0);
        var accept = AuthoredRequest(host, DialogueQuest, AcceptQuest, 0);
        await AssertNpcReply(protocol, accept, ErrorCodes.NpcParameter);
        Assert.Equal(new CrfActionResult(ErrorCodes.NpcParameter),
            await DialogueAction(host, typed, new(accept.NpcUid, new("take-patrol", 0))));

        await ComeOfLevel(host, protocol);
        await ComeOfLevel(host, typed);
        await AcceptThroughAdapters(host, protocol, typed, open, accept);
        foreach (var player in new[] { protocol, typed }) await HuntPackMonster(host, player);
        await SettleThroughAdapters(host, protocol, typed, open);
        foreach (var player in new[] { protocol, typed })
        {
            long role = (long)player.Self!.Uuid;
            Assert.True((await GeneralBook(host, role))[DialogueQuest].Completed);
            Assert.Equal(3, DurableQuestReward(host, role));
            Assert.True(await host.Service<RoleStore>().RewardSourceCommittedAsync(FormattableString.Invariant($"crf-quest/{role}/{DialogueQuest}")));
        }
    }

    private static async Task AcceptThroughAdapters(TestServer host, BotClient protocol, BotClient typed, NpcInteractionReq open,
        NpcInteractionReq accept)
    {
        accept.Timestamp = await DialogueNotice(protocol, open, "Can you take the crossing patrol?");
        var offer = Assert.IsType<CrfDialogueView>((await DialogueAction(host, typed, new(open.NpcUid))).Dialogue);
        Assert.Equal("recruiting", offer.Node);
        var choice = Assert.Single(offer.Choices);
        Assert.Equal(CrfActionKind.AcceptQuest, choice.Kind);
        Assert.Equal(DialogueQuest, choice.Quest?.Qualified);
        Assert.Equal(new CrfActionResult(ErrorCodes.TaskRequirements),
            await DialogueAction(host, typed, new(open.NpcUid, new("report-patrol", offer.Offer))));

        await DialogueNotice(protocol, accept, "Clear one patrol at the crossing.");
        var invocation = new CrfActionRequest(open.NpcUid, new(choice.Id, offer.Offer));
        var result = await DialogueAction(host, typed, invocation);
        Assert.Equal(CrfActionStatus.Committed, result.Status);
        Assert.Equal("on-patrol", result.Dialogue?.Node);
        Assert.Equal(new CrfActionResult(ErrorCodes.NpcParameter), await DialogueAction(host, typed, invocation));
        await AssertNpcReply(protocol, accept, ErrorCodes.NpcParameter);
    }

    private static async Task SettleThroughAdapters(TestServer host, BotClient protocol, BotClient typed, NpcInteractionReq open)
    {
        var request = AuthoredRequest(host, DialogueQuest, TurnInQuest,
            await DialogueNotice(protocol, open, "The crossing is clear. I can sign your report."));
        long role = (long)protocol.Self!.Uuid;
        var accounts = host.Service<AccountStore>();
        RefuseQuestWrite(accounts);
        try
        {
            await AssertNpcReply(protocol, request, ErrorCodes.Unknown);
            Assert.False((await GeneralBook(host, role))[DialogueQuest].Completed);
            Assert.Equal(0, DurableQuestReward(host, role));
        }
        finally { AllowQuestWrite(accounts); }

        await DialogueNotice(protocol, request, "Thank you. Your patrol has been recorded.");
        await AssertNpcReply(protocol, request, ErrorCodes.NpcParameter);

        var offer = Assert.IsType<CrfDialogueView>((await DialogueAction(host, typed, new(open.NpcUid))).Dialogue);
        Assert.Equal(CrfActionKind.TurnInQuest, Assert.Single(offer.Choices).Kind);
        var result = await DialogueAction(host, typed, new(open.NpcUid, new("report-patrol", offer.Offer)));
        Assert.Equal(CrfActionStatus.Committed, result.Status);
        Assert.Equal("finished", result.Dialogue?.Node);
    }

    private static async Task<CrfActionResult> DialogueAction(TestServer host, BotClient player, CrfActionRequest request)
    {
        var session = host.Session(player);
        long role = (long)player.Self!.Uuid;
        var owners = host.Service<OwnerRegistry>();
        CrfActionResult? result = null;
        await host.OnLoopAsync(() => owners.RunSessionAsync("test/typed CRF adapter", [ReservationKey.Role(role)], session,
            async () => result = await host.Service<CrfActionService>().ExecuteAsync(session, request)));
        return Assert.IsType<CrfActionResult>(result);
    }

    [Fact]
    public async Task DialogueTurnInSurvivesLostReplyAndReadsEditedTextAfterRestart()
    {
        using var packs = new DialogueFixture();
        await using var host = await StartSyntheticAsync(packs.Configure);
        const string Finished = "Thank you. Your patrol has been recorded.";
        const string Edited = "Your patrol report is in the logbook.";
        long role, offer;
        await using (var player = await host.InWorldAsync("DialogueRestart"))
        {
            role = (long)player.Self!.Uuid;
            await ComeOfLevel(host, player);
            var open = AuthoredRequest(host, DialogueQuest, TrailInput, 0);
            var accept = AuthoredRequest(host, DialogueQuest, AcceptQuest, await DialogueNotice(player, open, "Can you take the crossing patrol?"));
            await DialogueNotice(player, accept, "Clear one patrol at the crossing.");
            await HuntPackMonster(host, player);
            offer = await DialogueNotice(player, open, "The crossing is clear. I can sign your report.");
            await LoseDialogueTurnInReply(host, player, role, AuthoredRequest(host, DialogueQuest, TurnInQuest, offer));
        }

        File.WriteAllText(packs.Manifest, File.ReadAllText(packs.Manifest).Replace(Finished, Edited, StringComparison.Ordinal));
        await host.RestartAsync();
        await using var returning = await host.InWorldAsync("DialogueRestart", create: false);
        await AssertNpcReply(returning, AuthoredRequest(host, DialogueQuest, TurnInQuest, offer), ErrorCodes.NpcParameter);
        Assert.Equal(0, await DialogueNotice(returning, AuthoredRequest(host, DialogueQuest, TrailInput, 0), Edited));
        Assert.True((await GeneralBook(host, role))[DialogueQuest].Completed);
        Assert.Equal(3, DurableQuestReward(host, role));
    }

    private static async Task LoseDialogueTurnInReply(TestServer host, BotClient player, long role, NpcInteractionReq request)
    {
        var accounts = host.Service<AccountStore>();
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
            Assert.True((await GeneralBook(host, role))[DialogueQuest].Completed);
            Assert.Equal(3, DurableQuestReward(host, role));
            Assert.DoesNotContain(player.Inbox.Snapshot().Skip(before), packet => packet.IsGame(SceneService.NpcInteraction));
            await player.DropGameAsync(BotDrop.Abrupt);
        }
        finally { accounts.BeforeOwnedApplyForTest = null; publish.TrySetResult(); }
    }

    private static async Task<long> DialogueNotice(BotClient player, NpcInteractionReq request, string text, string? choice = null)
    {
        await AssertNpcReply(player, request, 0);
        var notification = await NextAsync(player, MsgId.BroadcastNotify, BroadCastNotify.Parser);
        var lines = notification.Content.Split('\n');
        Assert.Equal(text, lines[0]);
        if (choice != null) Assert.Contains(choice, lines);
        if (lines.Length == 1) return 0;
        Assert.StartsWith("Offer ", lines[1], StringComparison.Ordinal);
        return long.Parse(lines[1].AsSpan(6, lines[1].Length - 7), CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData("\"next\": \"directions\"", "\"next\": \"unknown\"", "does not name a node")]
    [InlineData("\"interactionId\": 9835", "\"interactionId\": 9833", "cannot replace an existing quest interaction")]
    [InlineData("\"interactionId\": 9835", "\"interactionId\": 42", ".interactionId")]
    [InlineData("\"questId\": \"marshal-patrol\", \"state\": \"ready\"", "\"questId\": \"marshal\", \"state\": \"ready\"", "does not name a quest")]
    [InlineData("\"type\": \"acceptQuest\"", "\"type\": \"turnInQuest\"", "matching quest interaction")]
    public async Task DialogueCatalogueRejectsInvalidTargetsAndBindings(string from, string to, string diagnostic)
    {
        using var packs = new DialogueFixture();
        string original = File.ReadAllText(packs.Manifest);
        Assert.Contains(from, original, StringComparison.Ordinal);
        File.WriteAllText(packs.Manifest, original.Replace(from, to, StringComparison.Ordinal));
        await AssertMultiPackRefused(packs.Configure, diagnostic, packs.Manifest);
    }

    private sealed class DialogueFixture : IDisposable
    {
        private readonly PackFixture _base = new();
        private readonly string _directory = Directory.CreateTempSubdirectory("ro3emu-dialogue-").FullName;
        public string Manifest => Path.Combine(_directory, "manifest.json");
        public Catalogue Compatibility => _base.Compatibility;

        public DialogueFixture()
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ContentPacks", DialoguePackId, "manifest.json"), Manifest);
            var templates = ReadQuestManifest(Path.Combine(_base.Compatibility.Root, "config/NPCConfig.json"));
            Assert.IsType<JsonArray>(templates["9831"]?["_iInteractID"]).Add(DirectionsInput);
            _base.Compatibility.Write("config/NPCConfig.json", templates.ToJsonString());
            var interactions = ReadQuestManifest(Path.Combine(_base.Compatibility.Root, "config/NPCInteractConfig.json"));
            interactions[DirectionsInput.ToString(CultureInfo.InvariantCulture)] = new JsonObject { ["_iID"] = DirectionsInput };
            _base.Compatibility.Write("config/NPCInteractConfig.json", interactions.ToJsonString());
        }

        public void Configure(ServerOptions options)
        {
            _base.ConfigureCompatibility(options);
            options.CrfContentPackDirs = [_base.DirectoryPath, _directory];
        }

        public void Dispose()
        {
            _base.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
