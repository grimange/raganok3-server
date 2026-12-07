using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Tests;

public sealed partial class RetainedEconomyEvidenceTests
{
    [Theory]
    [InlineData("reward", false)]
    [InlineData("reward", true)]
    [InlineData("event", true)]
    [InlineData("envelope", true)]
    [InlineData("escrow", true)]
    public async Task ObservedProgressEpochsCannotGoBackwardsAcrossCommits(string family, bool damaged)
    {
        var opening = Cut();
        await Commit("reward", _now.AddDays(-4), expirable: true);
        Assert.True(_roles.Delete(Account, _role));
        Assert.Equal(PanelRoleResult.Done, await _accounts.WriteAsync<PanelRoleResult>(
            new PanelRoleRestorePlan(_role, Account, _now.ToUnixTimeMilliseconds())));
        string restored = await Commit("reward", _now.AddDays(-4), expirable: true);
        string later = await Commit(family, _now.AddDays(-4), expirable: family == "reward");
        var closing = Cut();
        if (damaged) BackdateEpoch(later, family);

        CheckEpochOrder();
        var retention = Retention();
        Assert.Equal(3, await retention.CompactAsync());
        var window = Window(opening, closing);
        Assert.Empty(window.Legs);
        Assert.Equal(damaged ? 1 : 3, Assert.Single(window.Receipts, receipt => receipt.OperationId == later).RetainedProgress?.Epoch);
        CheckEpochOrder();
        Assert.Equal(family == "reward" ? 3 : 2, await retention.ExpireAsync());
        Assert.Contains(Window(opening, closing).ExpiredProgress, receipt => receipt.Operation == restored && receipt.Epoch == 3);
        CheckEpochOrder();

        void CheckEpochOrder()
        {
            var result = Check(opening, closing);
            if (damaged)
            {
                Assert.Equal(EconomyVerdict.Fail, result.Verdict);
                Assert.Contains(result.Issues, issue => issue.Key == "progress/" + later &&
                    issue.Detail.Contains("epoch moved backwards", StringComparison.Ordinal));
                Assert.DoesNotContain(result.Issues, issue => issue.Kind == EconomyIssueKind.Corruption &&
                    issue.Key.StartsWith("receipt/", StringComparison.Ordinal));
            }
            else ValidateClean(result);
        }
    }

    private void BackdateEpoch(string operation, string family) => Sql(family switch
    {
        "event" or "envelope" => """
            UPDATE operation_receipt
            SET before_revisions=REPLACE(before_revisions,'"Epoch":3','"Epoch":1'),
                after_revisions=REPLACE(after_revisions,'"Epoch":3','"Epoch":1')
            WHERE operation_id=$op
            """,
        _ => """
            UPDATE operation_receipt
            SET before_revisions=REPLACE(before_revisions,'"epoch":3','"epoch":1'),
                after_revisions=REPLACE(after_revisions,'"epoch":3','"epoch":1')
            WHERE operation_id=$op
            """
    }, operation);

    [Theory]
    [InlineData("healthy", false)]
    [InlineData("revision", false)]
    [InlineData("endpoint", false)]
    [InlineData("healthy", true)]
    [InlineData("revision", true)]
    [InlineData("endpoint", true)]
    public async Task ProgressionChainSurvivesBothMaintenanceOrdersAndExpiry(string damage, bool pruneFirst)
    {
        var opening = Cut();
        string first = await Commit("reward", _now.AddDays(-4), expirable: true);
        var insideExpiryRun = Cut();
        string second = await Commit("reward", _now.AddDays(-4), expirable: true);
        string recent = await Commit("reward", _now);
        var closing = Cut();
        if (damage == "revision")
            FixtureSql.Execute(_accounts, """
                UPDATE operation_receipt SET
                    before_revisions=json_set(before_revisions,'$.parts.progress',
                        (SELECT json_extract(before_revisions,'$.parts.progress') FROM operation_receipt WHERE operation_id=$first)),
                    after_revisions=json_set(after_revisions,'$.parts.progress',
                        (SELECT json_extract(after_revisions,'$.parts.progress') FROM operation_receipt WHERE operation_id=$first))
                WHERE operation_id=$second
                """, ("$first", first), ("$second", second));
        if (damage == "endpoint") ChangeRewardEndpoints(second);
        VerifyChain(closing, "whole");

        var settings = _options.Value.ReceiptRetention;
        if (pruneFirst) settings.Days = 0;
        else settings.LedgerDays = 0;
        var firstPass = NewRetention();
        Assert.Equal(pruneFirst ? 0 : 2, await firstPass.CompactAsync());
        Assert.Equal(pruneFirst ? 2 : 0, firstPass.LastLedgerEntriesPruned);
        VerifyChain(closing, "one transition");

        (settings.Days, settings.LedgerDays) = (1, 3);
        var retention = Retention();
        await retention.CompactAsync();
        Assert.Equal(2, Window(opening, closing).Receipts.Count(r => r.PayloadCompacted));
        VerifyChain(closing, "both transitions");
        Assert.Equal(2, await retention.ExpireAsync());
        var expired = Window(opening, closing);
        Assert.Equal(recent, Assert.Single(expired.Receipts).OperationId);
        Assert.Equal([first, second], expired.ExpiredProgress.Select(w => w.Operation));
        VerifyChain(closing, "expired");
        var split = Check(opening, insideExpiryRun);
        ValidateClean(split);
        Assert.Equal(EconomyVerdict.NotMeasured, split.Verdict);
        Assert.Equal(closing.Cut.CommitSequence, Cut().Cut.CommitSequence);
        Assert.Equal(closing.Progress[_role], Cut().Progress[_role]);
        Assert.Equal(closing.ProgressRevisions[_role], Cut().ProgressRevisions[_role]);

        void VerifyChain(EconomySnapshot end, string phase)
        {
            var check = Check(opening, end);
            if (damage == "healthy") ValidateClean(check);
            else
            {
                string expected = damage == "revision" ? "revision moved backwards" : "before-state breaks";
                Assert.True(check.Issues.Any(i => i.Kind == EconomyIssueKind.Corruption &&
                    i.Key == "progress/" + second && i.Detail.Contains(expected, StringComparison.Ordinal)),
                    $"{phase}: {string.Join(" | ", check.Issues)}");
                Assert.Equal(EconomyVerdict.Fail, check.Verdict);
            }
        }
    }

    [Theory]
    [InlineData("greater")]
    [InlineData("extra-owner")]
    [InlineData("missing-owner")]
    [InlineData("missing-global")]
    [InlineData("historical")]
    [InlineData("historical-impossible")]
    public async Task PruningUsesTheSameProjectionContractAsReconciliation(string scenario)
    {
        var opening = Cut();
        var when = _now.AddDays(-4);
        await Commit("envelope", when);
        await Retention().CompactAsync();
        var firstCut = Cut();
        ValidateClean(Check(opening, firstCut));
        var change = scenario switch
        {
            "greater" => "UPDATE economy_owner_daily_aggregate SET entry_count=2,net_delta=-11,abs_delta=11",
            "extra-owner" => """
                INSERT INTO economy_owner_daily_aggregate(day_utc,owner_kind,owner_id,asset_kind,asset_id,reason_code,
                    leg_kind,entry_count,net_delta,abs_delta)
                SELECT day_utc,owner_kind,'extra',asset_kind,asset_id,reason_code,leg_kind,1,-1,1
                FROM economy_owner_daily_aggregate
                """,
            "missing-owner" => "DELETE FROM economy_owner_daily_aggregate",
            "missing-global" => "DELETE FROM economy_daily_aggregate",
            "historical" => "UPDATE economy_daily_aggregate SET owner_projection_complete=0,entry_count=2,net_delta=-11,abs_delta=11",
            "historical-impossible" => "UPDATE economy_daily_aggregate SET owner_projection_complete=0,entry_count=3,net_delta=-11,abs_delta=11",
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        Sql(change);
        var before = Check(opening, firstCut);
        if (scenario == "historical") AssertHistoricalAttribution(before);
        else AssertFailure(before, "economy_daily_aggregate/");

        string sameBucket = await Commit("envelope", when);
        string good = await Commit("reward", when, expirable: true);
        var closing = Cut();
        var retention = Retention();
        Assert.Equal(2, await retention.CompactAsync());
        Assert.Equal(1, await retention.ExpireAsync());
        Assert.Null(EconomyReceiptReader.Read(_accounts.DatabasePath, good));
        if (scenario == "historical")
        {
            Assert.Equal(2, retention.LastLedgerEntriesPruned);
            AssertHistoricalAttribution(Check(opening, closing));
            Assert.Empty(Window(opening, closing).Legs);
        }
        else
        {
            Assert.Equal(1, retention.LastLedgerEntriesPruned);
            AssertFailure(Check(opening, closing), "economy_daily_aggregate/");
            Assert.Equal(sameBucket, Assert.Single(Window(opening, closing).Legs).OperationId);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProjectionKeyWithMalformedStorageFailsAndAValidBucketCanAdvance(bool ownerId)
    {
        var opening = Cut();
        var when = _now.AddDays(-4);
        await Commit("envelope", when);
        await Retention().CompactAsync();
        Sql(ownerId
            ? "UPDATE economy_owner_daily_aggregate SET owner_id=CAST(owner_id AS BLOB)"
            : """
                UPDATE economy_daily_aggregate SET day_utc=CAST(day_utc AS BLOB);
                UPDATE economy_owner_daily_aggregate SET day_utc=CAST(day_utc AS BLOB);
                """);
        var earlier = Cut();
        AssertFailure(Check(opening, earlier), "economy_daily_aggregate/");

        await Commit("reward", when, expirable: true);
        var closing = Cut();
        var retention = Retention();
        Assert.Equal(1, await retention.CompactAsync());
        Assert.Equal(1, retention.LastLedgerEntriesPruned);
        Assert.Equal(1, await retention.ExpireAsync());
        AssertFailure(Check(opening, closing), "economy_daily_aggregate/");
    }

    [Fact]
    public async Task WitnessAndExpirySealAreAtomicAndMissingWitnessesAreCorruption()
    {
        var opening = Cut();
        string old = await Commit("reward", _now.AddDays(-4), expirable: true);
        var closing = Cut();
        var retention = Retention();
        Sql("CREATE TRIGGER fail_witness BEFORE INSERT ON economy_progress_witness BEGIN SELECT RAISE(ABORT,'witness'); END");
        await Assert.ThrowsAsync<SqliteException>(() => retention.CompactAsync());
        Assert.False(Assert.Single(Window(opening, closing).Receipts).PayloadCompacted);
        Sql("DROP TRIGGER fail_witness");
        Assert.Equal(1, await retention.CompactAsync());
        Assert.True(Assert.Single(Window(opening, closing).Receipts).PayloadCompacted);
        Sql("CREATE TRIGGER fail_expiry BEFORE INSERT ON economy_expiry BEGIN SELECT RAISE(ABORT,'expiry'); END");
        await Assert.ThrowsAsync<SqliteException>(() => retention.ExpireAsync());
        Assert.NotNull(EconomyReceiptReader.Read(_accounts.DatabasePath, old));
        Assert.Empty(Window(opening, closing).ExpiredProgress);
        Sql("DROP TRIGGER fail_expiry");
        Assert.Equal(1, await retention.ExpireAsync());
        Assert.Single(Window(opening, closing).ExpiredProgress);
        ValidateClean(Check(opening, closing));
        Sql("DELETE FROM economy_progress_witness");
        AssertFailure(Check(opening, closing), "progress/expiry/");
    }

    [Fact]
    public async Task WitnessAlterationRefusesExpiryAndPreservesOtherOperations()
    {
        var opening = Cut();
        string damaged = await Commit("reward", _now.AddDays(-4), expirable: true);
        string healthy = await Commit("reward", _now.AddDays(-4), expirable: true);
        var closing = Cut();
        var retention = Retention();
        Assert.Equal(2, await retention.CompactAsync());
        Sql("UPDATE economy_progress_witness SET evidence=X'7B7D' WHERE commit_seq=1");
        AssertFailure(Check(opening, closing), "receipt/" + damaged);
        Assert.Equal(1, await retention.ExpireAsync());
        Assert.NotNull(EconomyReceiptReader.Read(_accounts.DatabasePath, damaged));
        Assert.Null(EconomyReceiptReader.Read(_accounts.DatabasePath, healthy));
        AssertFailure(Check(opening, closing), "receipt/" + damaged);
    }

    [Fact]
    public async Task V12SealsRemainVerifiableWithoutInventingProgression()
    {
        var opening = Cut();
        string old = await Commit("reward", _now.AddDays(-4), expirable: true);
        var closing = Cut();
        Assert.Equal(1, await Retention().CompactAsync());
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _accounts.DatabasePath }.ToString()))
        {
            db.Open();
            using var tx = db.BeginTransaction();
            RetentionIntegrity.SealReceipt(db, tx, old, null);
            tx.Commit();
        }
        RemoveV13Evidence();
        Sql("PRAGMA user_version=12");
        var historical = Check(opening, closing);
        ValidateClean(historical);
        Assert.Contains(historical.Issues, i => i.Key == "progress/" + old && i.Kind == EconomyIssueKind.Coverage);

        _accounts.Dispose();
        _accounts = new(_options);
        _roles = new(_accounts);
        Assert.Null(Assert.Single(Window(opening, closing).Receipts).RetainedProgress);
        ValidateClean(Check(opening, closing));
        Assert.Equal(1, await Retention().ExpireAsync());
        var expired = Window(opening, closing);
        Assert.Empty(expired.ExpiredProgress);
        Assert.Equal([1L], expired.ProgressGapEnds);
        ValidateClean(Check(opening, closing));
    }

    private void ChangeRewardEndpoints(string operation)
    {
        using var db = _accounts.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT intent_payload FROM operation_receipt WHERE operation_id=$op";
        query.Parameters.AddWithValue("$op", operation);
        var payload = JsonNode.Parse((byte[])query.ExecuteScalar()!)!;
        var evidence = payload["RewardEvidence"]!;
        evidence["BeforeBaseExp"] = 11;
        evidence["AfterBaseExp"] = 21;
        byte[] bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        FixtureSql.Execute(_accounts, "UPDATE operation_receipt SET intent_payload=$payload,intent_hash=$hash WHERE operation_id=$op",
            ("$op", operation), ("$payload", bytes), ("$hash", Convert.ToHexString(SHA256.HashData(bytes))));
    }

    private static void AssertHistoricalAttribution(EconomyCheckResult result)
    {
        ValidateClean(result);
        Assert.Equal(EconomyVerdict.NotMeasured, result.Verdict);
        Assert.Contains(result.Issues, i => i.Kind == EconomyIssueKind.Coverage && i.Key.StartsWith("economy_daily_aggregate/", StringComparison.Ordinal));
    }

    private void RemoveV13Evidence() => Sql("""
        DROP TABLE economy_progress_witness;
        DROP INDEX economy_owner_daily_bucket;
        ALTER TABLE operation_receipt DROP COLUMN progress_hash;
        ALTER TABLE economy_expiry DROP COLUMN progress_hash;
        ALTER TABLE economy_daily_aggregate DROP COLUMN owner_projection_complete;
        """);

    private ReceiptRetention NewRetention() => new(_options, _accounts, new FixedClock(_now), NullLogger<ReceiptRetention>.Instance);
}
