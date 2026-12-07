using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Tests;

public sealed partial class RetainedEconomyEvidenceTests : IDisposable
{
    private const string Account = "retained-evidence";
    private const int ItemEntry = 1000000;
    private static readonly EconomyAsset Currency = new(EconomyAssetKind.Currency, 1);
    private static readonly EconomyAsset Item = new(EconomyAssetKind.Item, ItemEntry);
    private static readonly EconomyCatalog Catalog = EconomyCatalog.Load(SyntheticData.Dir);

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly IOptions<ServerOptions> _options = Options.Create(new ServerOptions
    {
        DataDir = Path.Combine(Path.GetTempPath(), "crf-retained-evidence-" + Guid.NewGuid().ToString("N")),
        GameDataDir = SyntheticData.Dir
    });
    private AccountStore _accounts;
    private RoleStore _roles;
    private readonly long _role;

    public RetainedEconomyEvidenceTests()
    {
        _accounts = new(_options);
        _roles = new(_accounts);
        _role = _roles.Create(Account, 1, "RetainedHero", 1, 1000, 1)!.Id;
        var progress = _roles.LoadProgress(_role);
        progress.Currency[1] = 100;
        _roles.SaveProgress(_role, progress);
    }

    [Theory]
    [InlineData("reward")]
    [InlineData("event")]
    [InlineData("envelope")]
    [InlineData("escrow")]
    public async Task APruningCursorCannotHideRetainedRowsOrTheirLoss(string family)
    {
        var opening = Cut();
        string future = await Commit(family, _now.AddDays(2));
        var afterFuture = Cut();
        await Commit("reward", _now.AddDays(-4), expirable: true);
        await Commit("reward", _now.AddHours(-1));
        var closing = Cut();
        ValidateClean(Check(opening, closing));

        var retention = Retention();
        Assert.Equal(1, await retention.CompactAsync());
        Assert.Equal(1, retention.LastLedgerEntriesPruned);
        Assert.Equal(1, await retention.ExpireAsync());
        var persisted = Cut();
        Assert.Equal(closing.Holdings, persisted.Holdings);
        Assert.Equal(closing.Progress[_role], persisted.Progress[_role]);
        Assert.Equal(closing.ProgressRevisions[_role], persisted.ProgressRevisions[_role]);

        var ledger = Window(opening, closing);
        Assert.Equal(2, ledger.PrunedEntrySequence);
        Assert.Equal([2L], ledger.ReceiptGapEnds);
        Assert.Contains(ledger.Legs, leg => leg.OperationId == future);
        var sparse = Check(opening, closing);
        Assert.Equal(EconomyVerdict.NotMeasured, sparse.Verdict);
        ValidateClean(sparse);
        Assert.Contains(sparse.Issues, issue => issue.Key == "ledger/expired");
        Assert.Empty(sparse.Locations);

        var complete = Check(opening, afterFuture);
        ValidateClean(complete);
        Assert.NotEmpty(complete.Locations);
        Assert.All(complete.Locations, location => Assert.Equal("0", location.Residual));
        Assert.DoesNotContain(complete.Issues, issue => issue.Key is "ledger/pruned" or "ledger/expired");

        Sql("UPDATE economy_entry SET delta=delta+1 WHERE operation_id=$op AND leg_no=0", future);
        AssertFailure(Check(opening, closing), "intent/" + future);
        AssertFailure(Check(afterFuture, closing), "intent/" + future); // the retained prefix is still audited
        Sql("DELETE FROM economy_entry WHERE operation_id=$op", future);
        AssertFailure(Check(opening, closing), "receipt/" + future);
    }

    [Fact]
    public async Task PartialLegsRemainAvailableAndPreventAttestation()
    {
        var opening = Cut();
        string partial = await Commit("event", _now.AddDays(-4));
        string compacted = await Commit("reward", _now.AddDays(-2));
        var closing = Cut();
        Sql("DELETE FROM economy_entry WHERE operation_id=$op AND leg_no=1", partial);
        var retention = Retention();
        Assert.Equal(1, await retention.CompactAsync());
        Assert.Equal(0, retention.LastLedgerEntriesPruned);
        Assert.Equal(0, await retention.ExpireAsync());

        var ledger = Window(opening, closing);
        Assert.Equal(1, ledger.PrunedEntrySequence);
        Assert.Single(ledger.Legs, l => l.OperationId == partial);
        Assert.True(Assert.Single(ledger.Receipts, r => r.OperationId == compacted).PayloadCompacted);
        AssertFailure(Check(opening, closing), "receipt/" + partial);
        Sql("UPDATE economy_entry SET reason_code=0 WHERE operation_id=$op", compacted);
        AssertFailure(Check(opening, closing), "leg/" + compacted);
    }

    [Fact]
    public async Task RetentionCannotCureAnAttestationThatContradictsSurvivingRows()
    {
        var opening = Cut();
        string contradictory = await Commit("reward", _now.AddDays(-4), expirable: true);
        await Commit("reward", _now.AddDays(-4));
        var closing = Cut();
        Sql("UPDATE operation_receipt SET pruned_leg_count=leg_count WHERE operation_id=$op", contradictory);
        AssertFailure(Check(opening, closing), "receipt/" + contradictory);

        var retention = Retention();
        await retention.CompactAsync();
        Assert.Equal(1, retention.LastLedgerEntriesPruned);
        Assert.Equal(0, await retention.ExpireAsync());
        Assert.Single(Window(opening, closing).Legs, leg => leg.OperationId == contradictory);
        AssertFailure(Check(opening, closing), "receipt/" + contradictory);
    }

    [Fact]
    public async Task MigrationPreservesHistoricalAbsenceAndKeepsLaterLossDetectable()
    {
        var opening = Cut();
        string future = await Commit("reward", _now.AddDays(2));
        string old = await Commit("reward", _now.AddDays(-4), expirable: true);
        var closing = Cut();
        Assert.Equal(1, await Retention().CompactAsync());
        RemoveV13Evidence();
        Sql("""
            ALTER TABLE operation_receipt DROP COLUMN retained_receipt_hash;
            ALTER TABLE operation_receipt DROP COLUMN retained_legs_hash;
            ALTER TABLE operation_receipt DROP COLUMN pruned_leg_count;
            PRAGMA user_version=10;
            """);
        AssertLegacyCoverage(Check(opening, closing));
        _accounts.Dispose();
        _accounts = new(_options);
        _roles = new(_accounts);
        AssertLegacyCoverage(Check(opening, closing));
        Assert.Equal(0, await Retention().ExpireAsync()); // legacy absence has no deletion attestation
        Assert.NotNull(EconomyReceiptReader.Read(_accounts.DatabasePath, old));

        Sql("DELETE FROM economy_entry WHERE operation_id=$op", future);
        AssertFailure(Check(opening, closing), "receipt/" + future);
    }

    [Fact]
    public async Task PruningAndRollupRetryAtomicallyAndExpiryCannotHideAnUnattestedLoss()
    {
        var opening = Cut();
        string pruned = await Commit("reward", _now.AddDays(-4));
        string missing = await Commit("reward", _now.AddDays(-4), expirable: true);
        var closing = Cut();
        Sql("DELETE FROM economy_entry WHERE operation_id=$op", missing);
        Sql("CREATE TRIGGER reject_prune BEFORE DELETE ON economy_entry BEGIN SELECT RAISE(ABORT,'test-prune'); END");
        var retention = Retention();
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => retention.CompactAsync());
        Assert.Single(Window(opening, closing).Legs, leg => leg.OperationId == pruned);
        Sql("DROP TRIGGER reject_prune");

        await retention.CompactAsync();
        Assert.Equal(1, retention.LastLedgerEntriesPruned);
        Assert.Equal(0, await retention.ExpireAsync());
        var ledger = Window(opening, closing);
        Assert.Contains(ledger.Issues, issue => issue.Key == "ledger/pruned");
        Assert.Equal(EconomyLegEvidence.Pruned, Assert.Single(ledger.Receipts, r => r.OperationId == pruned).LedgerLegEvidence);
        AssertFailure(Check(opening, closing), "receipt/" + missing);
    }

    [Theory]
    [InlineData("reward", false)]
    [InlineData("reward", true)]
    [InlineData("event", false)]
    [InlineData("event", true)]
    [InlineData("envelope", false)]
    [InlineData("envelope", true)]
    [InlineData("escrow", false)]
    [InlineData("escrow", true)]
    public async Task ContradictoryOperationsCannotBePrunedOrExpired(string family, bool afterCompaction)
    {
        var opening = Cut();
        string bad = await Commit(family, _now.AddDays(-4), expirable: family == "reward");
        string good = await Commit("reward", _now.AddDays(-4), expirable: true);
        var closing = Cut();
        if (afterCompaction)
        {
            _options.Value.ReceiptRetention.LedgerDays = 0;
            var compactOnly = new ReceiptRetention(_options, _accounts, new FixedClock(_now), NullLogger<ReceiptRetention>.Instance);
            Assert.Equal(2, await compactOnly.CompactAsync());
            _options.Value.ReceiptRetention.LedgerDays = 3;
        }
        Sql("UPDATE economy_entry SET reason_code=0 WHERE operation_id=$op AND leg_no=0", bad);
        AssertFailure(Check(opening, closing), "leg/" + bad);

        var retention = Retention();
        await retention.CompactAsync();
        Assert.Equal(1, retention.LastLedgerEntriesPruned);
        Assert.Equal(1, await retention.ExpireAsync());
        Assert.NotNull(EconomyReceiptReader.Read(_accounts.DatabasePath, bad));
        Assert.Null(EconomyReceiptReader.Read(_accounts.DatabasePath, good));
        var window = Window(opening, closing);
        Assert.Contains(window.Legs, l => l.OperationId == bad);
        Assert.Equal(afterCompaction, Assert.Single(window.Receipts).PayloadCompacted);
        AssertFailure(Check(opening, closing), "leg/" + bad);
    }

    [Fact]
    public async Task HistoricalImpossibleRollupsStayVisibleWithoutCreatingReceiptProof()
    {
        var opening = Cut();
        string old = await Commit("reward", _now.AddDays(-4), expirable: true);
        var closing = Cut();
        var retention = Retention();
        Assert.Equal(1, await retention.CompactAsync());
        RemoveV13Evidence();
        Sql("""
            ALTER TABLE operation_receipt DROP COLUMN retained_receipt_hash;
            ALTER TABLE operation_receipt DROP COLUMN retained_legs_hash;
            PRAGMA user_version=11;
            UPDATE economy_daily_aggregate SET reason_code=0;
            UPDATE economy_owner_daily_aggregate SET reason_code=0;
            """);

        _accounts.Dispose();
        _accounts = new(_options);
        _roles = new(_accounts);
        AssertFailure(Check(opening, closing), "economy_daily_aggregate/");
        AssertFailure(Check(opening, closing), "economy_owner_daily_aggregate/");
        Assert.Equal(0, await Retention().ExpireAsync());
        Assert.NotNull(EconomyReceiptReader.Read(_accounts.DatabasePath, old));
    }

    [Fact]
    public async Task AContradictoryHistoricalBucketCannotBeMadePlausibleByValidPostings()
    {
        var opening = Cut();
        string reward = await Commit("reward", _now.AddDays(-4), expirable: true);
        string unrelated = await Commit("envelope", _now.AddDays(-4));
        var closing = Cut();
        Sql("""
            INSERT INTO economy_daily_aggregate(day_utc,asset_kind,asset_id,reason_code,leg_kind,entry_count,net_delta,abs_delta)
            SELECT strftime('%Y-%m-%d',recorded_utc_ms/1000,'unixepoch'),asset_kind,asset_id,reason_code,leg_kind,0,0,0
            FROM economy_entry WHERE operation_id=$op;
            """, reward);

        var retention = Retention();
        await retention.CompactAsync();
        Assert.Equal(1, retention.LastLedgerEntriesPruned);
        Assert.Equal(0, await retention.ExpireAsync());
        var window = Window(opening, closing);
        Assert.Single(window.Legs, l => l.OperationId == reward);
        Assert.DoesNotContain(window.Legs, l => l.OperationId == unrelated);
        AssertFailure(Check(opening, closing), "economy_daily_aggregate/");
    }

    private async Task<string> Commit(string family, DateTimeOffset recorded, bool expirable = false)
    {
        string op = Guid.NewGuid().ToString("N");
        string source = expirable ? $"kill/{Guid.NewGuid():N}/{Guid.NewGuid():N}/{Guid.NewGuid():N}" : "retained:" + op;
        var tx = _roles.NewTransaction();
        var progress = _roles.LoadProgress(_role);
        var owner = new EconomyOwner(EconomyOwnerKind.Role, _role.ToString(CultureInfo.InvariantCulture));
        long time = recorded.ToUnixTimeMilliseconds();
        if (family != "envelope")
        {
            var beforeItems = new ItemStore(_accounts).Load(_role);
            var afterItems = beforeItems.Select(item => item.Clone()).ToList();
            afterItems.Add(new InvItem { Entry = ItemEntry, Stack = 1, Pack = 1, Sort = afterItems.Count + 1 });
            tx.ItemDelta(_role, beforeItems, afterItems);
        }
        switch (family)
        {
            case "reward":
                long before = progress.Exp;
                progress.Exp += 10;
                tx.Progress(_role, progress);
                tx.WithEconomy(new EconomyMutation(op, Account, _role, "monster-kill", "kill/roll/fixture", source,
                    time, [], [new(Item, 1)], Encoding.UTF8.GetBytes($"{{\"exp\":{progress.Exp}}}"),
                    new EconomyRewardEvidence(1, before, 1, progress.Exp, 1, 0, 1, 0, 10, 0)));
                break;
            case "event":
                progress.Currency[1] -= 10;
                tx.Progress(_role, progress);
                tx.WithEventEconomy(new(Catalog, op, Account, _role, "event/test-retained", source, time,
                    [new(Currency, 10)], [new(Item, 1)], [new(owner, Currency, -10), new(owner, Item, 1)], [1]));
                break;
            case "envelope":
                progress.Currency[1] -= 10;
                tx.Progress(_role, progress);
                tx.WithEconomy(new EconomyEnvelope(op, Account, _role, "e05d-test-retained", "spend:10", source, time,
                    [new(Currency, owner, EconomyCompartment.Currency, -10, EconomyLegKind.Sink, EconomyReason.FriendGiftCost)], [1]));
                break;
            case "escrow":
                progress.Exp++;
                tx.Progress(_role, progress);
                var intent = new EscrowEconomyIntent("e03/test-retained", Account, _role)
                    .Source(Item, 1, EconomyReason.QuestReward, EconomyCompartment.Inventory, owner);
                tx.WithEscrowEconomy(intent);
                op = intent.OperationId;
                break;
            default:
                throw new ArgumentException("Unexpected fixture family.", nameof(family));
        }
        await _roles.CommitAsync(tx, "test/retained-evidence");
        FixtureSql.Execute(_accounts, """
            UPDATE operation_receipt SET recorded_utc_ms=$at WHERE operation_id=$op;
            UPDATE economy_entry SET recorded_utc_ms=$at WHERE operation_id=$op;
            """, ("$at", time), ("$op", op));
        return op;
    }

    private void Sql(string sql, string? operation = null)
    {
        if (operation is null) FixtureSql.Execute(_accounts, sql);
        else FixtureSql.Execute(_accounts, sql, ("$op", operation));
    }

    private ReceiptRetention Retention()
    {
        var settings = _options.Value.ReceiptRetention;
        Assert.Equal((1, 3, 2, 3), (settings.Days, settings.LedgerDays, settings.MailDays, settings.ExpireDays));
        return new(_options, _accounts, new FixedClock(_now), NullLogger<ReceiptRetention>.Instance);
    }

    private static void AssertLegacyCoverage(EconomyCheckResult result)
    {
        ValidateClean(result);
        Assert.Equal(EconomyVerdict.NotMeasured, result.Verdict);
        Assert.Contains(result.Issues, issue => issue.Key == "ledger/legacy-prune");
    }

    private static void AssertFailure(EconomyCheckResult result, string issueKey)
    {
        Assert.Equal(EconomyVerdict.Fail, result.Verdict);
        Assert.Contains(result.Issues, i => i.Kind == EconomyIssueKind.Corruption && i.Key.StartsWith(issueKey, StringComparison.Ordinal));
    }

    private static void ValidateClean(EconomyCheckResult result) =>
        Assert.DoesNotContain(result.Issues, issue => issue.Kind is EconomyIssueKind.Corruption or EconomyIssueKind.UnknownSchema);

    private EconomySnapshot Cut() => EconomySnapshotReader.Read(_accounts.DatabasePath, Catalog, "auto");

    private EconomyLedgerWindow Window(EconomySnapshot opening, EconomySnapshot closing) =>
        EconomyLedgerReader.Read(_accounts.DatabasePath, Catalog, "auto",
            opening.Cut.CommitSequence!.Value, closing.Cut.CommitSequence!.Value);

    private EconomyCheckResult Check(EconomySnapshot opening, EconomySnapshot closing) =>
        EconomyExactnessChecker.Check(opening, closing, Window(opening, closing));

    public void Dispose()
    {
        _accounts.Dispose();
        Directory.Delete(_options.Value.DataDir, recursive: true);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
