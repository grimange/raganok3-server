using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server;
using Ro3Emu.Server.Game;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    [Theory]
    [InlineData("repeatability", false)]
    [InlineData("repeatability", true)]
    [InlineData("objective IDs", false)]
    [InlineData("spawn ownership", false)]
    [InlineData("quest state format", false)]
    public async Task QuestCompatibilityRefusesIncompatibleSurveyActivation(string change, bool registered)
    {
        using var packs = new GeneralQuestFixture();
        string state = Path.Combine(packs.Base.DirectoryPath, "compatibility-state");
        long role = await CompleteSurvey(packs, state);
        if (!registered) ExecuteQuestSql(state, "DELETE FROM crf_quest_definition");
        var receipt = ReadLegacyReceipt(state);
        string book = ReadQuestBookBytes(state, role);
        string file = packs.Manifest(SurveyPack);
        string original = File.ReadAllText(file);
        EditSurveyShape(packs, change);
        await AssertMultiPackRefused(o =>
        {
            packs.Configure(o);
            if (change == "quest state format")
                o.CrfContentPackDirs = [packs.Base.DirectoryPath, Path.GetDirectoryName(file) ?? throw new InvalidOperationException()];
        }, change, file, state);

        Assert.Equal(book, ReadQuestBookBytes(state, role));
        Assert.Equal(receipt, ReadLegacyReceipt(state));
        if (!registered) Assert.Equal(0L, ExecuteQuestSql(state, "SELECT count(*) FROM crf_quest_definition"));
        File.WriteAllText(file, original);
        await using var restored = await StartSyntheticAsync(packs.Configure, dataDir: state);
        await using var returning = await restored.InWorldAsync("SurveyComplete", create: false);
        await AuthoredNotice(restored, returning, Survey, TurnInQuest, 1, "Quest completed.");
        Assert.Equal(2, DurableQuestReward(restored, role));
        Assert.Equal(receipt, ReadLegacyReceipt(state));
        await AuthoredNotice(restored, returning, Successor, AcceptQuest, 1, "Attempt 1.");
    }

    [Fact]
    public async Task QuestCompatibilityUsesTheSameRuleForRequestsAndPrerequisites()
    {
        using var packs = new GeneralQuestFixture();
        string state = Path.Combine(packs.Base.DirectoryPath, "compatibility-state");
        long role = await CompleteSurvey(packs, state);
        await using var host = await StartSyntheticAsync(packs.Configure, dataDir: state);
        await using var returning = await host.InWorldAsync("SurveyComplete", create: false);

        // Simulate an incompatible role book appearing after the startup check.
        ExecuteQuestSql(state, """
            UPDATE role SET crf_quests = CAST(json_set(crf_quests, '$."crossing-quests/survey".Repeatable', json('true')) AS BLOB)
            WHERE id = $role
            """, role);
        await AssertNpcReply(returning, AuthoredRequest(host, Survey, TrailInput, 0), ErrorCodes.TaskRequirements);
        await AssertNpcReply(returning, AuthoredRequest(host, Successor, AcceptQuest, 1), ErrorCodes.TaskRequirements);
        Assert.Single(await GeneralBook(host, role));
        Assert.Equal(2, DurableQuestReward(host, role));
    }

    [Fact]
    public async Task QuestCompatibilityAllowsEditsWithStableObjectiveIdentity()
    {
        using var packs = new GeneralQuestFixture();
        string state = Path.Combine(packs.Base.DirectoryPath, "compatibility-state");
        long completed = await CompleteSurvey(packs, state);
        var receipt = ReadLegacyReceipt(state);
        await using var host = await StartSyntheticAsync(packs.Configure, dataDir: state);
        long active;
        await using (var player = await host.InWorldAsync("SurveyActive"))
        {
            active = (long)player.Self!.Uuid;
            await AuthoredNotice(host, player, Survey, AcceptQuest, 1, "Attempt 1.");
            await HuntPackMonster(host, player);
        }
        string oldBook = ReadQuestBookBytes(state, active);
        EditCompatibleSurvey(packs);

        await host.RestartAsync();
        Assert.Equal(oldBook, ReadQuestBookBytes(state, active));
        await using var returning = await host.InWorldAsync("SurveyActive", create: false);
        await AuthoredNotice(host, returning, Survey, TrailInput, 0, "Survey briefing revised.");
        await AuthoredNotice(host, returning, Survey, TurnInQuest, 1, "Quest completed.");
        Assert.Equal(5, DurableQuestReward(host, active));
        Assert.Equal(2, DurableQuestReward(host, completed));
        Assert.Equal(receipt, ReadLegacyReceipt(state, receipt.Source));
    }

    [Fact]
    public async Task QuestCompatibilityKeepsRetiredIdsAndProgress()
    {
        using var pack = new PackFixture(quest: true);
        string state = Path.Combine(pack.DirectoryPath, "compatibility-state");
        long role;
        await using (var original = await StartSyntheticAsync(pack.Configure, dataDir: state))
        {
            await using var player = await original.InWorldAsync("LegacyRetirement");
            role = (long)player.Self!.Uuid;
            await QuestNotice(original, player, AcceptQuest, "Quest progress 0/2.");
            await HuntPackMonster(original, player);
        }
        string book = ReadQuestBookBytes(state, role);

        var root = ReadQuestManifest(pack.Manifest);
        var quest = Assert.IsType<JsonObject>(root["quest"]);
        var spawn = Assert.IsType<JsonObject>(root["spawns"]?[0]).DeepClone().AsObject();
        spawn["id"] = "replacement-patrol";
        Assert.IsType<JsonArray>(root["spawns"]).Add(spawn);
        Assert.IsType<JsonObject>(quest["objective"])["spawnId"] = "replacement-patrol";
        quest["id"] = "replacement-hunt";
        WriteQuestManifest(pack.Manifest, root);
        await using (var replacement = await StartSyntheticAsync(pack.Configure, dataDir: state))
        {
            Assert.Equal(Trail + "/replacement-hunt", Assert.Single(replacement.Service<CrfQuestService>().Definitions).Id.Qualified);
            Assert.Equal(book, ReadQuestBookBytes(state, role));
        }

        quest["id"] = QuestKey.Split('/')[1];
        WriteQuestManifest(pack.Manifest, root);
        await AssertMultiPackRefused(pack.Configure, "spawn ownership", pack.Manifest, state);
        Assert.Equal(book, ReadQuestBookBytes(state, role));
    }

    private static async Task<long> CompleteSurvey(GeneralQuestFixture packs, string state)
    {
        await using var host = await StartSyntheticAsync(packs.Configure, dataDir: state);
        await using var player = await host.InWorldAsync("SurveyComplete");
        long role = (long)player.Self!.Uuid;
        await ComeOfLevel(host, player);
        await AuthoredNotice(host, player, Survey, AcceptQuest, 1, "Attempt 1.");
        await HuntPackMonster(host, player);
        await HuntPackMonster(host, player);
        await AuthoredNotice(host, player, Survey, TurnInQuest, 1, "Quest completed.");
        Assert.Equal(2, DurableQuestReward(host, role));
        return role;
    }

    private static void EditSurveyShape(GeneralQuestFixture packs, string change)
    {
        string file = packs.Manifest(SurveyPack);
        var root = ReadQuestManifest(file);
        var quest = Assert.IsType<JsonObject>(root["quests"]?[0]);
        var objective = Assert.IsType<JsonObject>(quest["objectives"]?[0]);
        switch (change)
        {
            case "repeatability":
                quest["repeatable"] = true;
                break;
            case "objective IDs":
                objective["id"] = "scout-again";
                break;
            case "spawn ownership":
                var spawn = Assert.IsType<JsonObject>(ReadQuestManifest(packs.Base.Manifest)["spawns"]?[0]);
                Assert.IsType<JsonArray>(root["spawns"]).Add(spawn.DeepClone());
                objective["spawnId"] = Patrol;
                break;
            case "quest state format":
                root["schemaVersion"] = 2;
                root["quest"] = new JsonObject
                {
                    ["id"] = quest["id"]?.DeepClone(),
                    ["npcId"] = quest["npcId"]?.DeepClone(),
                    ["briefing"] = quest["briefing"]?.DeepClone(),
                    ["objective"] = new JsonObject { ["spawnId"] = objective["spawnId"]?.DeepClone(), ["killCount"] = 2 },
                    ["reward"] = quest["reward"]?.DeepClone(),
                    ["presentation"] = new JsonObject { ["acceptInteractionId"] = AcceptQuest, ["turnInInteractionId"] = TurnInQuest }
                };
                root.Remove("quests");
                break;
        }
        WriteQuestManifest(file, root);
    }

    private static void EditCompatibleSurvey(GeneralQuestFixture packs)
    {
        string file = packs.Manifest(SurveyPack);
        var root = ReadQuestManifest(file);
        var quest = Assert.IsType<JsonObject>(root["quests"]?[0]);
        var objectives = Assert.IsType<JsonArray>(quest["objectives"]);
        var first = Assert.IsType<JsonObject>(objectives[0]);
        objectives.RemoveAt(0);
        Assert.IsType<JsonObject>(objectives[0])["killCount"] = 1;
        objectives.Add(first);
        quest["briefing"] = "Survey briefing revised.";
        Assert.IsType<JsonObject>(quest["reward"])["count"] = 5;
        Assert.IsType<JsonObject>(root["npcs"]?[0]?["position"])["x"] = 12;
        WriteQuestManifest(file, root);
    }

    private static JsonObject ReadQuestManifest(string path) =>
        Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(path)));

    private static void WriteQuestManifest(string path, JsonObject manifest) => File.WriteAllText(path, manifest.ToJsonString());

    private static string ReadQuestBookBytes(string state, long role) =>
        Assert.IsType<string>(ExecuteQuestSql(state, "SELECT hex(crf_quests) FROM role WHERE id=$role", role));

    private static object? ExecuteQuestSql(string state, string sql, long role = 0)
    {
        using var db = OpenMvpDatabase(state, SqliteOpenMode.ReadWrite);
        using var command = db.CreateCommand();
        command.CommandText = sql;
        if (role != 0) command.Parameters.AddWithValue("$role", role);
        return command.ExecuteScalar();
    }
}
