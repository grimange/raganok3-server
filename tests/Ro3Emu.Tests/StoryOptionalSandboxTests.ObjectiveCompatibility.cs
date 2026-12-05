using System.Text.Json.Nodes;
using Ro3Emu.Server.Game;
using Romsg;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    [Theory]
    [InlineData(1, "itemId", "3990001", true)]
    [InlineData(2, "itemId", "3990004", true)]
    [InlineData(2, "count", "3", true)]
    [InlineData(3, "action", "\"confirm-clearance\"", true)]
    [InlineData(4, "radius", "2", true)]
    [InlineData(4, "position", "{\"x\":16,\"y\":0,\"z\":10}", false)]
    public async Task ObjectiveCompatibilityRefusesChangedStateMeaning(int index, string field, string value, bool registered)
    {
        using var packs = new ObjectiveFixture();
        string state = Path.Combine(packs.Base.DirectoryPath, "compatibility-state");
        long role;
        await using (var host = await StartSyntheticAsync(packs.Configure, dataDir: state))
        await using (var player = await host.InWorldAsync("Shape"))
        {
            role = (long)Assert.IsType<EntityBase>(player.Self).Uuid;
            await AuthoredNotice(host, player, RouteQuest, AcceptQuest, 1, "instructions 0/1.");
            await ObjectiveNotice(player, ObjectiveRequest(host, "lookout", TurnInQuest, 1), "instructions 1/1.");
        }
        if (!registered) ExecuteQuestSql(state, "DELETE FROM crf_quest_definition");
        string book = ReadQuestBookBytes(state, role);
        const string definition = "SELECT hex(state_shape) FROM crf_quest_definition WHERE quest_id='waystation/open-route'";
        var shape = ExecuteQuestSql(state, definition);
        var manifest = ReadQuestManifest(packs.Manifest);
        Assert.IsType<JsonObject>(RouteObjectives(manifest)[index])[field] = JsonNode.Parse(value);
        if (field == "action")
            Assert.IsType<JsonObject>(Assert.IsType<JsonArray>(manifest["npcs"])[2])[field] = JsonNode.Parse(value);
        WriteQuestManifest(packs.Manifest, manifest);

        await AssertMultiPackRefused(packs.Configure, "changed state meaning", packs.Manifest, state);
        Assert.Equal(shape, ExecuteQuestSql(state, definition));
        Assert.Equal(book, ReadQuestBookBytes(state, role));
    }

    [Fact]
    public async Task ObjectiveCompatibilityKeepsProgressThroughRetirementAndCompatibleEdits()
    {
        using var packs = new ObjectiveFixture();
        await using var host = await StartSyntheticAsync(packs.Configure);
        long role;
        await using (var player = await host.InWorldAsync("RestoreRoute"))
        {
            role = (long)Assert.IsType<EntityBase>(player.Self).Uuid;
            await AuthoredNotice(host, player, RouteQuest, AcceptQuest, 1, "instructions 0/1.");
            await ObjectiveNotice(player, ObjectiveRequest(host, "lookout", TurnInQuest, 1), "instructions 1/1.");
            await WalkAt(host, player, 17);
            await WalkAt(host, player, 10);
            await AuthoredNotice(host, player, RouteQuest, TrailInput, 0, "cairn 1/1.");
        }
        string book = ReadQuestBookBytes(host.DataDir, role);
        var original = ReadQuestManifest(packs.Manifest);
        var retired = Assert.IsType<JsonObject>(original.DeepClone());
        retired["quests"] = new JsonArray();
        WriteQuestManifest(packs.Manifest, retired);
        await host.RestartAsync();
        Assert.DoesNotContain(host.Service<CrfQuestService>().Definitions, quest => quest.Id.Qualified == RouteQuest);
        Assert.Equal(book, ReadQuestBookBytes(host.DataDir, role));

        var objectives = RouteObjectives(original);
        Assert.IsType<JsonObject>(objectives[1])["count"] = 2;
        Assert.IsType<JsonObject>(objectives[0])["killCount"] = 2;
        var reversed = objectives.Reverse().Select(x => x?.DeepClone()).ToArray();
        objectives.Clear();
        foreach (var objective in reversed) objectives.Add(objective);
        var npcs = Assert.IsType<JsonArray>(original["npcs"]);
        var lookout = Assert.IsType<JsonObject>(npcs[2]);
        Assert.IsType<JsonObject>(lookout["presentation"])["interactionId"] = TrailInput;
        WriteQuestManifest(packs.Manifest, original);
        await host.RestartAsync();
        Assert.Equal(book, ReadQuestBookBytes(host.DataDir, role));
        await using var returning = await host.InWorldAsync("RestoreRoute", create: false);
        await WalkAt(host, returning, 10);
        await AuthoredNotice(host, returning, RouteQuest, TrailInput, 0, "specimens 0/2.");
        await AuthoredNotice(host, returning, RouteQuest, TrailInput, 0, "patrol 0/2.");
        await AuthoredNotice(host, returning, RouteQuest, TrailInput, 0, "cairn 1/1.");
        await AssertNpcReply(returning, ObjectiveRequest(host, "lookout", TurnInQuest, 1), ErrorCodes.NpcParameter);
        await ObjectiveNotice(returning, ObjectiveRequest(host, "lookout", TrailInput, 1), "instructions 1/1.");
    }

    [Theory]
    [InlineData(1, "itemId", "99999999", ".itemId")]
    [InlineData(1, "itemId", "1", ".itemId")]
    [InlineData(2, "count", "0", ".count")]
    [InlineData(3, "action", "\"unknown-action\"", ".action")]
    [InlineData(4, "radius", "101", ".radius")]
    [InlineData(4, "position", "{\"x\":990,\"y\":0,\"z\":990}", ".position")]
    public async Task AdditionalObjectiveDefinitionsFailClosed(int index, string field, string value, string diagnostic)
    {
        using var packs = new ObjectiveFixture();
        var manifest = ReadQuestManifest(packs.Manifest);
        Assert.IsType<JsonObject>(RouteObjectives(manifest)[index])[field] = JsonNode.Parse(value);
        WriteQuestManifest(packs.Manifest, manifest);
        await AssertMultiPackRefused(packs.Configure, $"objectives[{index}]{diagnostic}", packs.Manifest);
    }

    private static JsonArray RouteObjectives(JsonObject manifest) =>
        Assert.IsType<JsonArray>(Assert.IsType<JsonObject>(Assert.IsType<JsonArray>(manifest["quests"])[0])["objectives"]);
}
