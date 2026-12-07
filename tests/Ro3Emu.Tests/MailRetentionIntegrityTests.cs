using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Tests;

public sealed class MailRetentionIntegrityTests : MailTestsHost
{
    protected override string GameDataDir => SyntheticData.Dir;
    private AccountStore Accounts => app.Services.GetRequiredService<AccountStore>();
    private ReceiptRetention Retention => app.Services.GetRequiredService<ReceiptRetention>();
    private static readonly EconomyCatalog Catalog = EconomyCatalog.Load(SyntheticData.Dir);
    private long _role;

    private async Task<string> BeginDelivery()
    {
        var settings = app.Services.GetRequiredService<IOptions<ServerOptions>>().Value.ReceiptRetention;
        Assert.Equal((1, 3, 2, 3), (settings.Days, settings.LedgerDays, settings.MailDays, settings.ExpireDays));
        _role = app.Services.GetRequiredService<RoleStore>().Create("retention-mail", 1, "RetainedMail", 1, 1000, 1)!.Id;
        return await Deliver();
    }

    private Task<string> Deliver(int quantity = 2) =>
        Mail.SendTemplateOnceAsync(_role, 1020, [new(1000000, quantity)], "retained-mail-key", _ => { });

    private int Sql(string sql, params (string, object?)[] values) => FixtureSql.Execute(Accounts, sql, values);
    private EconomyLedgerWindow Ledger() => EconomyLedgerReader.Read(Accounts.DatabasePath, Catalog, "auto", 0, 1);

    private async Task Advance(long days)
    {
        clock.Advance(days * 86400 + 60);
        await Retention.CompactAsync();
    }

    private void AssertCorruption() => Assert.Contains(Ledger().Issues, issue => issue.Kind == EconomyIssueKind.Corruption);

    [Fact]
    public async Task ChangedAcknowledgementCannotBecomeValidThroughCompaction()
    {
        string id = await BeginDelivery();
        Assert.Equal(id, await Deliver());
        string wrong = id[..^1] + (id[^1] == '9' ? "8" : "9");
        Assert.Equal(1, Sql("""
            UPDATE operation_receipt SET intent_payload=CAST(replace(CAST(intent_payload AS TEXT),$id,$wrong) AS BLOB)
            WHERE command_kind='mail/deliver' AND instr(CAST(intent_payload AS TEXT),$id)>0
            """, ("$id", id), ("$wrong", wrong)));
        AssertCorruption();
        await Assert.ThrowsAsync<InvalidDataException>(() => Deliver());

        await Advance(2);
        Assert.Equal(0, Retention.LastMailCompacted);
        await Advance(1);
        Assert.Equal(0, Retention.LastLedgerEntriesPruned);
        Assert.False(Assert.Single(Ledger().Receipts).PayloadCompacted);
        AssertCorruption();
        await Assert.ThrowsAsync<InvalidDataException>(() => Deliver());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnexpectedlyMissingLedgerLegRefusesReplay(bool compacted)
    {
        string id = await BeginDelivery();
        if (compacted) await Advance(2);
        Assert.Equal(compacted, Assert.Single(Ledger().Receipts).PayloadCompacted);
        Assert.Equal(id, await Deliver());
        Assert.Equal(1, Sql("DELETE FROM economy_entry"));
        AssertCorruption();
        await Assert.ThrowsAsync<InvalidDataException>(() => Deliver());
        await Advance(compacted ? 1 : 3);
        Assert.Equal(EconomyLegEvidence.Invalid, Assert.Single(Ledger().Receipts).LedgerLegEvidence);
        AssertCorruption();
    }

    [Fact]
    public async Task MailReplaysTheSameVerifiedAcknowledgementAcrossBothTransitions()
    {
        string id = await BeginDelivery();
        await Advance(2);
        Assert.Equal(1, Retention.LastMailCompacted);
        Assert.Equal(id, await Deliver());
        await Assert.ThrowsAsync<EconomyOperationConflictException>(() => Deliver(3));
        await Advance(1);
        Assert.Equal(1, Retention.LastLedgerEntriesPruned);
        Assert.Equal(id, await Deliver());
        Assert.Equal(EconomyLegEvidence.Pruned, Assert.Single(Ledger().Receipts).LedgerLegEvidence);
        Assert.DoesNotContain(Ledger().Issues, i => i.Kind == EconomyIssueKind.Corruption);
        Assert.Equal(1, Sql("UPDATE mail_delivery_replay SET letter_id=letter_id||'9'"));
        AssertCorruption();
        await Assert.ThrowsAsync<InvalidDataException>(() => Deliver());
    }

    [Fact]
    public async Task MailPrunedBeforeCompactionRetainsItsVerifiedAcknowledgement()
    {
        string id = await BeginDelivery();
        var settings = app.Services.GetRequiredService<IOptions<ServerOptions>>().Value.ReceiptRetention;
        settings.MailDays = 0;
        await Advance(3);
        Assert.Equal(1, Retention.LastLedgerEntriesPruned);
        var pruned = Assert.Single(Ledger().Receipts);
        Assert.False(pruned.PayloadCompacted);
        Assert.Equal(EconomyLegEvidence.Pruned, pruned.LedgerLegEvidence);
        Assert.Equal(id, await Deliver());

        settings.MailDays = 2;
        await Retention.CompactAsync();
        Assert.Equal(1, Retention.LastMailCompacted);
        Assert.True(Assert.Single(Ledger().Receipts).PayloadCompacted);
        Assert.Equal(id, await Deliver());
        Assert.DoesNotContain(Ledger().Issues, i => i.Kind == EconomyIssueKind.Corruption);
    }

    [Theory]
    [InlineData("DELETE FROM operation_source")]
    [InlineData("DELETE FROM economy_progress_witness")]
    [InlineData("DELETE FROM economy_entry; DELETE FROM operation_source; DELETE FROM operation_receipt")]
    [InlineData("UPDATE operation_receipt SET retained_receipt_hash=NULL,retained_legs_hash=NULL")]
    public async Task CompactedDeliveryWithMissingSourceOrProofNeverMintsAnotherLetter(string damage)
    {
        await BeginDelivery();
        await Advance(2);
        Assert.True(Sql(damage) > 0);
        await Assert.ThrowsAsync<InvalidDataException>(() => Deliver());
        AssertCorruption();
    }

    [Fact]
    public async Task HistoricalCompactedAcknowledgementStaysUnverified()
    {
        await BeginDelivery();
        await Advance(2);
        Sql("""
            DELETE FROM economy_progress_witness;
            UPDATE operation_receipt SET retained_receipt_hash='legacy',retained_legs_hash=NULL,progress_hash=NULL;
            """);
        await Advance(1);
        Assert.Equal(0, Retention.LastLedgerEntriesPruned);
        Assert.Single(Ledger().Legs);
        Assert.Contains(Ledger().Issues, i => i.Kind == EconomyIssueKind.Coverage && i.Key.StartsWith("receipt/", StringComparison.Ordinal));
        Assert.DoesNotContain(Ledger().Issues, i => i.Kind == EconomyIssueKind.Corruption);
        await Assert.ThrowsAsync<InvalidDataException>(() => Deliver());
        Assert.Equal(1, Sql("UPDATE mail_delivery_replay SET letter_id=letter_id||'9'"));
        AssertCorruption();
    }

    [Theory]
    [InlineData("CREATE TRIGGER fail_rollup BEFORE INSERT ON economy_owner_daily_aggregate BEGIN SELECT RAISE(ABORT,'owner rollup fault'); END")]
    [InlineData("CREATE TRIGGER fail_rollup BEFORE DELETE ON economy_entry BEGIN SELECT RAISE(ABORT,'delete fault'); END")]
    [InlineData("CREATE TRIGGER fail_rollup BEFORE UPDATE OF pruned_entry_seq ON economy_meta BEGIN SELECT RAISE(ABORT,'cursor fault'); END")]
    public async Task LedgerRollupRollsBackWithItsAttestationAndCursor(string trigger)
    {
        string id = await BeginDelivery();
        await Advance(2);
        Sql(trigger);
        var error = await Assert.ThrowsAsync<SqliteException>(() => Advance(1));
        Assert.Contains("fault", error.Message);
        var rolledBack = Ledger();
        Assert.Equal(0, rolledBack.PrunedEntrySequence);
        Assert.Equal(EconomyLegEvidence.Available, Assert.Single(rolledBack.Receipts).LedgerLegEvidence);
        Assert.Single(rolledBack.Legs);
        using (var db = Accounts.Open())
        using (var read = db.CreateCommand())
        {
            read.CommandText = "SELECT (SELECT COUNT(*) FROM economy_daily_aggregate)+(SELECT COUNT(*) FROM economy_owner_daily_aggregate)";
            Assert.Equal(0L, read.ExecuteScalar());
        }
        Assert.Equal(id, await Deliver());
        Sql("DROP TRIGGER fail_rollup");
        await Retention.CompactAsync();
        Assert.Equal(1, Retention.LastLedgerEntriesPruned);
        Assert.Equal(id, await Deliver());
    }
}
