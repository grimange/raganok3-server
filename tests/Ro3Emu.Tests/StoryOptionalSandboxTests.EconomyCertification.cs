using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Economy;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    [Fact]
    public async Task StoryDisabledDailyResetReconcilesWithoutWritingQuestHistory()
    {
        using var fixture = new DungeonFixture(includeLiveness: true);
        var clock = CreateFakeClock(new DateTimeOffset(2026, 10, 8, 4, 59, 59, TimeSpan.Zero));
        clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        await using var host = await StartSyntheticAsync(fixture.Configure, clock);
        var genesis = CellarEconomy(host, fixture);
        long role;
        await using (var first = await host.InWorldAsync("LedgerDaily"))
        {
            role = (long)first.Self!.Uuid;
            await host.OnLoopAsync(() => host.Service<CharacterService>().AddItemAsync(host.Session(first), 5, 7));
        }
        await WaitForLogout(host);
        var roles = host.Service<RoleStore>();
        var (tasks, runtime) = SeedRolloverHistory(roles, role);
        long oldEpoch = ReadDailyEpoch(roles, role);
        long tasksRevision = roles.ReadRevisionVector(role).Revision("tasks");

        await using (var sameDay = await host.InWorldAsync("LedgerDaily", create: false))
            await AssertRejectedDailyResetIsAtomic(host, fixture, sameDay, role, oldEpoch, clock.GetLocalNow().DateTime.AddSeconds(1));
        await WaitForLogout(host);
        clock.Advance(TimeSpan.FromSeconds(1));
        await host.RestartAsync();
        await using var relog = await host.InWorldAsync("LedgerDaily", create: false);
        roles = host.Service<RoleStore>();
        Assert.Equal(oldEpoch + 86400, ReadDailyEpoch(roles, role));
        Assert.Equal(tasks, roles.LoadTasks(role));
        Assert.Equal(runtime, roles.LoadTaskRuntime(role));
        Assert.Equal(tasksRevision, roles.ReadRevisionVector(role).Revision("tasks"));
        Assert.Equal(0, roles.LoadProgress(role).Currency.GetValueOrDefault(5));
        var whole = AssertCertifiedHistory(host, fixture, genesis);
        var receipt = Assert.Single(whole.Receipts, r => r.CommandKind == "cd13e/daily-reset");
        Assert.Equal(role, receipt.ActorRoleId);
        var sink = Assert.Single(whole.Legs, leg => leg.OperationId == receipt.OperationId);
        Assert.Equal((new EconomyAsset(EconomyAssetKind.Currency, 5), EconomyReason.DailyReset, -7L),
            (sink.Asset, sink.Reason, sink.Delta));
        string db = host.Service<AccountStore>().DatabasePath;
        var stored = Assert.IsType<EconomyPersistedReceipt>(EconomyReceiptReader.Read(db, receipt.OperationId));
        using var outcome = JsonDocument.Parse(stored.Outcome);
        Assert.Equal(JsonValueKind.Null, outcome.RootElement.GetProperty("TasksHash").ValueKind);

        using var sql = OpenCertificationDatabase(db);
        using var tamper = sql.CreateCommand();
        tamper.CommandText = """
            UPDATE operation_receipt SET before_revisions=json_set(before_revisions,'$.parts.tasks',0),
                after_revisions=json_set(after_revisions,'$.parts.tasks',1) WHERE operation_id=$operation
            """;
        tamper.Parameters.AddWithValue("$operation", receipt.OperationId);
        Assert.Equal(1, tamper.ExecuteNonQuery());
        var rejected = EconomyLedgerReader.Read(db, fixture.Merchant.Economy, "auto", 0, whole.ThroughInclusive);
        Assert.False(rejected.CompleteHistory);
        Assert.Contains(rejected.Issues, issue => issue.Kind == EconomyIssueKind.Corruption &&
            issue.Key == "receipt/" + receipt.OperationId);
    }

    private static async Task AssertRejectedDailyResetIsAtomic(TestServer host, DungeonFixture fixture,
        BotClient player, long role, long epoch, DateTime nextLocalTime)
    {
        var opening = CellarEconomy(host, fixture);
        var roles = host.Service<RoleStore>();
        var revisions = roles.ReadRevisionVector(role);
        var session = host.Session(player);
        using var sql = OpenCertificationDatabase(host.Service<AccountStore>().DatabasePath);
        using var trigger = sql.CreateCommand();
        trigger.CommandText = """
            CREATE TRIGGER refuse_daily_reset BEFORE INSERT ON operation_receipt
            WHEN NEW.command_kind='cd13e/daily-reset' BEGIN SELECT RAISE(ABORT,'reset receipt refused'); END;
            """;
        trigger.ExecuteNonQuery();
        await Assert.ThrowsAsync<SqliteException>(
            () => host.OnLoopAsync(() => host.Service<DailyActivityService>().ReconcileAsync(session, nextLocalTime)));
        Assert.Equal(epoch, ReadDailyEpoch(roles, role));
        Assert.Equal(epoch, session.Activities.Daily!.DailyEpoch);
        Assert.Equal(7, roles.LoadProgress(role).Currency.GetValueOrDefault(5));
        Assert.Equal(revisions.Revision("daily"), roles.ReadRevisionVector(role).Revision("daily"));
        Assert.Equal(revisions.Revision("progress"), roles.ReadRevisionVector(role).Revision("progress"));
        Assert.Empty(AssertCertifiedHistory(host, fixture, opening).Receipts);
        trigger.CommandText = "DROP TRIGGER refuse_daily_reset";
        trigger.ExecuteNonQuery();
    }

    [Fact]
    public async Task PublicStarterEquipmentReconcilesAcrossRelogAndRestart()
    {
        using var fixture = new DungeonFixture();
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        var genesis = CellarEconomy(host, fixture);
        await using (var first = await host.InWorldAsync("LedgerStarter"))
            await ComeOfLevel(host, first);
        await WaitForLogout(host);
        var opening = CellarEconomy(host, fixture);
        await host.RestartAsync();
        AssertCertifiedHistory(host, fixture, opening);

        await using (var relog = await host.InWorldAsync("LedgerStarter", create: false))
        {
            var closing = CellarEconomy(host, fixture);
            var starterItems = opening.Holdings.Where(h => h.Asset.Id is 2010121 or 2550120).ToArray();
            Assert.Equal(2, starterItems.Length);
            foreach (var item in starterItems)
            {
                var after = Assert.Single(closing.Holdings, h => h.Asset == item.Asset && h.Location == item.Location);
                Assert.Equal(1, item.Quantity);
                Assert.Equal(item.Quantity, after.Quantity);
                Assert.NotEqual(item.Fingerprint, after.Fingerprint);
            }
            var delta = AssertCertifiedHistory(host, fixture, opening);
            var migration = Assert.Single(delta.Receipts, r => r.CommandKind == CharacterFamilyEconomy.EquipmentMigrationKind);
            Assert.Equal(2, migration.LegCount);
            Assert.All(delta.Legs.Where(leg => leg.OperationId == migration.OperationId), leg =>
                Assert.Equal((EconomyLegKind.Metadata, EconomyReason.ItemMetadata, 0L), (leg.Kind, leg.Reason, leg.Delta)));
            AssertCertifiedHistory(host, fixture, genesis);
        }
        await WaitForLogout(host);
        var migrated = CellarEconomy(host, fixture);
        await host.RestartAsync();
        await using var secondRelog = await host.InWorldAsync("LedgerStarter", create: false);
        Assert.Empty(AssertCertifiedHistory(host, fixture, migrated).Receipts);
        AssertCertifiedHistory(host, fixture, genesis);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OriginalStarterAppraisalIsProvenAtTheFirstLaterWitness(bool legacyIntent)
    {
        using var fixture = new DungeonFixture();
        await using var host = await StartSyntheticAsync(fixture.Merchant.ConfigureStandard, CreateFakeClock());
        var genesis = CellarEconomy(host, fixture);
        long role;
        await using (var first = await host.InWorldAsync("OriginalKit"))
            role = (long)first.Self!.Uuid;
        await WaitForLogout(host);

        var initial = CellarEconomy(host, fixture);
        var db = host.Service<AccountStore>().DatabasePath;
        var starter = Assert.Single(AssertCertifiedHistory(host, fixture, genesis).Receipts,
            r => r.CommandKind == CharacterService.StarterKitEconomyKind);
        WriteOriginalStarterFixture(db, starter, role, legacyIntent);
        var normalized = CellarEconomy(host, fixture);
        var sameCut = AssertCertifiedHistory(host, fixture, initial);
        Assert.Equal(initial.Cut.CommitSequence, normalized.Cut.CommitSequence);
        Assert.Empty(sameCut.Receipts);
        var check = EconomyExactnessChecker.Check(initial, normalized, sameCut);
        Assert.Equal(2, check.HistoricalStarterAppraisals.Count);
        Assert.All(check.HistoricalStarterAppraisals, a => Assert.Equal(starter.OperationId, a.GrantOperationId));
        var weapon = Assert.Single(normalized.Holdings, h => h.Asset.Id == CharacterService.StarterWeapon);
        var wrong = normalized with
        {
            Holdings = [.. normalized.Holdings.Select(h => h != weapon ? h :
                h with { Fingerprint = EconomyRoleAssetRead.Fingerprint(new("""{"3":1,"80":9}""", null, null, 0, 0, 0)) })]
        };
        Assert.Equal(EconomyVerdict.Fail, EconomyExactnessChecker.Check(initial, wrong, sameCut).Verdict);
        Assert.Equal(EconomyVerdict.Fail, EconomyExactnessChecker.Check(normalized, initial, sameCut).Verdict);

        await host.RestartAsync();
        await using var returned = await host.InWorldAsync("OriginalKit", create: false);
        await returned.SendGameAsync(EquipmentService.ItemLockDecompose, new ItemLockDecomposeReq
        {
            ItemGuid = long.Parse(weapon.Location.Instance, CultureInfo.InvariantCulture), IsLocked = true
        });
        await host.UntilAsync(() => host.Session(returned).Items.Any(i => i.Entry == CharacterService.StarterWeapon && i.IsLocked),
            "starter lock committed");
        var whole = AssertCertifiedHistory(host, fixture, genesis);
        Assert.Contains(whole.Receipts, r => r.CommandKind == "cd13a/equipment-lock");
        Assert.DoesNotContain(whole.Receipts, r => r.CommandKind == CharacterFamilyEconomy.EquipmentMigrationKind);
        var result = EconomyExactnessChecker.Check(genesis, CellarEconomy(host, fixture), whole);
        Assert.Equal(2, result.HistoricalStarterAppraisals.Count);
    }

    private static void WriteOriginalStarterFixture(string path, EconomyReceipt starter, long role, bool legacyIntent)
    {
        var receipt = Assert.IsType<EconomyPersistedReceipt>(EconomyReceiptReader.Read(path, starter.OperationId));
        var outcome = Assert.IsType<JsonObject>(JsonNode.Parse(receipt.Outcome));
        Assert.True(outcome.Remove("EquipmentMigrationJournaled"));
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(outcome);
        using var intent = JsonDocument.Parse(receipt.IntentPayload);
        var mutation = new EconomyMutation(receipt.OperationId, receipt.ActorAccount, role, receipt.CommandKind,
            Convert.ToHexString(SHA256.HashData(bytes)), receipt.SourceKey, receipt.EffectiveUtcMs, [],
            intent.RootElement.GetProperty("Goods").Deserialize<EconomyQuantity[]>()!, bytes);
        var (hash, payload) = legacyIntent ? mutation.LegacyIntent() : (mutation.IntentHash, mutation.IntentPayload);

        using var sql = OpenCertificationDatabase(path);
        using var command = sql.CreateCommand();
        command.CommandText = """
            UPDATE operation_receipt SET outcome=$outcome, request_fingerprint=$fingerprint,
                intent_payload=$payload, intent_hash=$hash WHERE operation_id=$operation;
            UPDATE item SET attrs='{"3":1}' WHERE role_id=$role AND entry IN ($weapon,$armor) AND attrs IS NULL;
            """;
        command.Parameters.AddWithValue("$outcome", bytes);
        command.Parameters.AddWithValue("$fingerprint", mutation.RequestFingerprint);
        command.Parameters.AddWithValue("$payload", payload);
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$operation", receipt.OperationId);
        command.Parameters.AddWithValue("$role", role);
        command.Parameters.AddWithValue("$weapon", CharacterService.StarterWeapon);
        command.Parameters.AddWithValue("$armor", CharacterService.StarterArmor);
        Assert.Equal(3, command.ExecuteNonQuery());
    }

    private static SqliteConnection OpenCertificationDatabase(string path)
    {
        var sql = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        sql.Open();
        return sql;
    }

    private static EconomyLedgerWindow AssertCertifiedHistory(TestServer host, DungeonFixture fixture, EconomySnapshot opening)
        => AssertCertifiedHistory(host, fixture.Merchant.Economy, opening);

    private static EconomyLedgerWindow AssertCertifiedHistory(TestServer host, EconomyCatalog catalog, EconomySnapshot opening)
    {
        var db = host.Service<AccountStore>().DatabasePath;
        var closing = EconomySnapshotReader.Read(db, catalog, "auto");
        var ledger = EconomyLedgerReader.Read(db, catalog, "auto",
            opening.Cut.CommitSequence!.Value, closing.Cut.CommitSequence!.Value);
        Assert.True(ledger.CompleteHistory, string.Join('\n', ledger.Issues));
        var exact = EconomyExactnessChecker.Check(opening, closing, ledger);
        Assert.DoesNotContain(exact.Issues, issue => issue.Kind is EconomyIssueKind.Corruption or EconomyIssueKind.UnknownSchema);
        Assert.All(exact.Assets, asset => Assert.Equal(("0", "0"), (asset.Residual, asset.LegResidual)));
        Assert.All(exact.Locations, location => Assert.Equal("0", location.Residual));
        return ledger;
    }
}
