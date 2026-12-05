using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    [MvpQuestMigrationFact]
    public async Task GeneralizedQuestsUpgradeOriginalMvpProgressAndReceipts()
    {
        string source = Assert.IsType<string>(Environment.GetEnvironmentVariable("RO3EMU_CRF_MVP_INPUT"));
        string copy = Directory.CreateTempSubdirectory("ro3emu-mvp-quest-upgrade-").FullName;
        try
        {
            CopyMvpState(source, copy);
            using var packs = new GeneralQuestFixture();
            var receipt = ReadLegacyReceipt(copy);
            await RefuseMvpQuestShapeChange(packs.Base, copy);
            Assert.Equal(receipt, ReadLegacyReceipt(copy));
            await using var host = await StartSyntheticAsync(packs.Configure, dataDir: copy);
            long completedRole = await ReplayMvpCompletedQuest(host, receipt.Source);
            long activeRole = await FinishMvpActiveQuest(host);
            UpgradeMvpManifestToV2(packs);
            await host.RestartAsync();
            await using var returning = await host.InWorldAsync("MvpActive", create: false);
            await QuestNotice(host, returning, TurnInQuest, "Quest completed.");
            Assert.Equal(new CrfQuestProgress(2, true), await QuestProgress(host, activeRole));
            Assert.Equal(3, DurableQuestReward(host, activeRole));
            Assert.Equal(3, DurableQuestReward(host, completedRole));
            Assert.Equal(receipt, ReadLegacyReceipt(copy, receipt.Source));
        }
        finally { Directory.Delete(copy, recursive: true); }
    }

    private static async Task RefuseMvpQuestShapeChange(PackFixture pack, string state)
    {
        string original = File.ReadAllText(pack.Manifest);
        var root = ReadQuestManifest(pack.Manifest);
        var quest = Assert.IsType<JsonObject>(root["quest"]);
        var objective = Assert.IsType<JsonObject>(quest["objective"]);
        quest.Remove("objective");
        objective["id"] = "hunt";
        objective["type"] = "kill";
        quest["objectives"] = new JsonArray(objective);
        Assert.IsType<JsonObject>(quest["presentation"])["briefInteractionId"] = TrailInput;
        root.Remove("quest");
        root["schemaVersion"] = 3;
        root["dependencies"] = new JsonArray();
        root["quests"] = new JsonArray(quest);
        WriteQuestManifest(pack.Manifest, root);
        try { await AssertMultiPackRefused(pack.Configure, "quest state format", pack.Manifest, state); }
        finally { File.WriteAllText(pack.Manifest, original); }
    }

    private static void UpgradeMvpManifestToV2(GeneralQuestFixture packs)
    {
        string file = packs.Base.Manifest;
        var manifest = ReadQuestManifest(file);
        manifest["schemaVersion"] = 2;
        manifest["dependencies"] = new JsonArray();
        Assert.IsType<JsonObject>(manifest["quest"]?["objective"])["spawnId"] = Trail + "/" + Patrol;
        WriteQuestManifest(file, manifest);
        foreach (string pack in new[] { SurveyPack, RidgeQuests })
        {
            file = packs.Manifest(pack);
            var consumer = ReadQuestManifest(file);
            var dependencies = Assert.IsType<JsonArray>(consumer["dependencies"]);
            var trail = Assert.Single(dependencies.OfType<JsonObject>(), dependency => (string?)dependency["id"] == Trail);
            trail["schemaVersion"] = 2;
            WriteQuestManifest(file, consumer);
        }
    }

    private static async Task<long> ReplayMvpCompletedQuest(TestServer host, string source)
    {
        await using var complete = await host.InWorldAsync("MvpComplete", create: false);
        long role = (long)complete.Self!.Uuid;
        Assert.Equal(FormattableString.Invariant($"crf-quest/{role}/{QuestKey}"), source);
        Assert.Equal(new CrfQuestProgress(2, true), await QuestProgress(host, role));
        await QuestNotice(host, complete, TurnInQuest, "Quest completed.");
        await QuestNotice(host, complete, TurnInQuest, "Quest completed.");
        Assert.Equal(3, DurableQuestReward(host, role));
        return role;
    }

    private static async Task<long> FinishMvpActiveQuest(TestServer host)
    {
        await using var active = await host.InWorldAsync("MvpActive", create: false);
        long role = (long)active.Self!.Uuid;
        Assert.Equal(new CrfQuestProgress(1, false), await QuestProgress(host, role));
        await QuestNotice(host, active, TrailInput, Briefing + "\nQuest progress 1/2.");
        await AuthoredNotice(host, active, Survey, AcceptQuest, 1, "Attempt 1.");
        await HuntPackMonster(host, active);
        var book = await GeneralBook(host, role);
        Assert.Equal(new CrfQuestProgress(2, false), book[QuestKey]);
        Assert.Equal(1, book[Survey].Objectives?["scout"].Kills);
        await QuestNotice(host, active, TurnInQuest, "Quest completed.");
        string source = FormattableString.Invariant($"crf-quest/{role}/{QuestKey}");
        Assert.True(await host.Service<RoleStore>().RewardSourceCommittedAsync(source));
        Assert.Equal(3, DurableQuestReward(host, role));
        return role;
    }

    private static void CopyMvpState(string source, string destination)
    {
        using var original = OpenMvpDatabase(source, SqliteOpenMode.ReadOnly);
        using var copy = OpenMvpDatabase(destination, SqliteOpenMode.ReadWriteCreate);
        original.BackupDatabase(copy);
        string marker = ".crf-story-optional";
        File.Copy(Path.Combine(source, marker), Path.Combine(destination, marker));
    }

    private static SqliteConnection OpenMvpDatabase(string directory, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "ro3emu.db"),
            Mode = mode,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static MvpReceipt ReadLegacyReceipt(string directory, string? source = null)
    {
        using var connection = OpenMvpDatabase(directory, SqliteOpenMode.ReadOnly);
        using var query = connection.CreateCommand();
        query.CommandText = """
            SELECT r.source_key, r.operation_id, r.commit_seq, r.request_fingerprint, r.intent_hash,
                   hex(r.intent_payload), hex(r.outcome), hex(r.child_receipts)
            FROM operation_receipt r INNER JOIN operation_source s
              ON s.realm_id = r.realm_id AND s.source_key = r.source_key AND s.operation_id = r.operation_id
            WHERE r.command_kind = 'crf-quest-turn-in' AND ($source IS NULL OR r.source_key = $source)
            """;
        query.Parameters.AddWithValue("$source", (object?)source ?? DBNull.Value);
        using var rows = query.ExecuteReader();
        Assert.True(rows.Read());
        var receipt = new MvpReceipt(rows.GetString(0), rows.GetString(1), rows.GetInt64(2), rows.GetString(3),
            rows.GetString(4), rows.GetString(5), rows.GetString(6), rows.GetString(7));
        Assert.False(rows.Read());
        return receipt;
    }

    private sealed record MvpReceipt(string Source, string Operation, long Sequence, string RequestFingerprint,
        string IntentHash, string IntentPayload, string Outcome, string ChildReceipts);
}

public sealed class MvpQuestMigrationFactAttribute : FactAttribute
{
    public MvpQuestMigrationFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RO3EMU_CRF_MVP_INPUT")))
            Skip = "Run scripts/crf/verify-quest-upgrade to generate state with the accepted MVP executable.";
    }
}
