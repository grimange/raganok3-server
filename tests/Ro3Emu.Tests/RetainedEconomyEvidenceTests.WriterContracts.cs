using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Tests;

public sealed partial class RetainedEconomyEvidenceTests
{
    [Theory]
    [InlineData("event", "$.Roles[1].Epoch", true, 2)]
    [InlineData("event", "$.Roles[1].Epoch", false, 2)]
    [InlineData("event", "$.Pins[0].Epoch", true, 2)]
    [InlineData("reward", "$.epoch", true, 2)]
    [InlineData("envelope", "$.roles[0].Epoch", true, 2)]
    [InlineData("escrow", null, true, 2)]
    public async Task WriterEpochContractPreservesContradictionsAndAllowsIndependentMaintenance(
        string family, string? path, bool both, long value)
    {
        long other = CreateRetentionRole();
        var opening = Cut();
        string bad = await Commit(family, _now.AddDays(-4));
        string good = await CommitRetentionEnvelope("retention-other", other, other);
        var closing = Cut();
        ValidateClean(Check(opening, closing));
        SetRevisionEvidence(bad, path ?? $"""$."{_role}".epoch""", value, both);
        AssertInvalidWriterEvidence(opening, closing, bad);
        var damaged = EconomyReceiptReader.Read(_accounts.DatabasePath, bad);
        Assert.NotNull(damaged);

        var retention = Retention();
        Assert.Equal(1, await retention.CompactAsync());
        Assert.Equal(1, retention.LastLedgerEntriesPruned);
        Assert.Equal(0, await retention.ExpireAsync());
        _accounts.Dispose();
        _accounts = new(_options);
        _roles = new(_accounts);

        AssertInvalidWriterEvidence(opening, closing, bad);
        var retained = EconomyReceiptReader.Read(_accounts.DatabasePath, bad);
        Assert.NotNull(retained);
        Assert.Equal((damaged.BeforeRevisions, damaged.AfterRevisions), (retained.BeforeRevisions, retained.AfterRevisions));
        Assert.Equal(damaged.IntentPayload, retained.IntentPayload);
        Assert.Equal(damaged.Outcome, retained.Outcome);
        var window = Window(opening, closing);
        Assert.Equal(family == "event" ? 2 : 1, window.Legs.Count(l => l.OperationId == bad));
        Assert.DoesNotContain(window.Legs, l => l.OperationId == good);
        Assert.True(Assert.Single(window.Receipts, r => r.OperationId == good).PayloadCompacted);
        Assert.Equal(90, _roles.LoadProgress(other).Currency[1]);
        Assert.Equal(closing.Cut.CommitSequence, Cut().Cut.CommitSequence);
        Assert.Equal(closing.Progress[_role], Cut().Progress[_role]);
        Assert.Equal(closing.ProgressRevisions[_role], Cut().ProgressRevisions[_role]);
    }

    [Theory]
    [InlineData("envelope", "$.roles[0].parts.progress")]
    [InlineData("escrow", null)]
    public async Task AValidUnchangedRevisionPairCannotDescribeASuccessfulChildWrite(string family, string? path)
    {
        var opening = Cut();
        long before = opening.ProgressRevisions[_role];
        string operation = await Commit(family, _now.AddDays(-4));
        var closing = Cut();
        SetRevisionEvidence(operation, path ?? $"""$."{_role}".parts.progress""", before, both: false);
        AssertInvalidWriterEvidence(opening, closing, operation);
        var retention = Retention();
        Assert.Equal(0, await retention.CompactAsync());
        Assert.Equal(0, retention.LastLedgerEntriesPruned);
        AssertInvalidWriterEvidence(opening, closing, operation);
    }

    [Theory]
    [InlineData("event")]
    [InlineData("reward")]
    [InlineData("envelope")]
    [InlineData("escrow")]
    public async Task AHealthyHistoricalEpochSurvivesDeletionAndReceiptCompaction(string family)
    {
        var opening = Cut();
        string operation = await Commit(family, _now.AddDays(-4));
        var closing = Cut();
        Assert.True(_roles.Delete(Account, _role));
        ValidateClean(Check(opening, closing));
        var retention = Retention();
        Assert.Equal(1, await retention.CompactAsync());
        Assert.Equal(family == "event" ? 2 : 1, retention.LastLedgerEntriesPruned);
        var receipt = Assert.Single(Window(opening, closing).Receipts, r => r.OperationId == operation);
        Assert.Equal(1L, receipt.RetainedProgress?.Epoch);
        ValidateClean(Check(opening, closing));
    }

    [Fact]
    public async Task DungeonFreezeReplayChecksTheEarnedReceiptBeforeReturningSuccess()
    {
        var obligations = new DungeonObligationStore(_accounts);
        var frozen = new DungeonRewardObligation
        {
            Key = "dungeon/retained-contract", RoleId = _role, RoomId = 1, SceneEntry = 1,
            Success = true, DurationMs = 1, NewRecord = false, BaseState = [], NextState = [],
            Goods = [new(ItemEntry, 1, 0, EconomyAssetKind.Item)], GuildId = 0, AuctionSourceType = 0,
            PlayBook = 0, AuctionTiers = [], RequiresKill = false, KillSourceKey = ""
        };
        var opening = Cut();
        await obligations.FreezeAsync([frozen]);
        await obligations.FreezeAsync([frozen]);
        var closing = Cut();
        ValidateClean(Check(opening, closing));
        string operation = Assert.Single(Window(opening, closing).Receipts).OperationId;
        SetRevisionEvidence(operation, "$.epoch", 2, both: true);
        FixtureSql.Execute(_accounts, """
            UPDATE operation_receipt SET recorded_utc_ms=$at WHERE operation_id=$op;
            UPDATE economy_entry SET recorded_utc_ms=$at WHERE operation_id=$op;
            """, ("$at", _now.AddDays(-4).ToUnixTimeMilliseconds()), ("$op", operation));
        AssertFailure(Check(opening, closing), "receipt/" + operation);
        await Assert.ThrowsAsync<InvalidDataException>(() => obligations.FreezeAsync([frozen]));
        var retention = Retention();
        Assert.Equal(0, await retention.CompactAsync());
        Assert.Equal(0, retention.LastLedgerEntriesPruned);
        AssertFailure(Check(opening, closing), "receipt/" + operation);
        Assert.Single(obligations.Pending(_role));
    }

    [Fact]
    public async Task FrozenEventPostingsRequireTheirCapturedParticipant()
    {
        var opening = Cut();
        string operation = await Commit("event", _now.AddDays(-4));
        var closing = Cut();
        Sql("""
            UPDATE operation_receipt SET before_revisions=json_set(before_revisions,'$.Roles',json('[]')),
                after_revisions=json_set(after_revisions,'$.Roles',json('[]')) WHERE operation_id=$op
            """, operation);
        AssertFailure(Check(opening, closing), "event/beneficiary/" + operation);
        var retention = Retention();
        Assert.Equal(0, await retention.CompactAsync());
        Assert.Equal(0, retention.LastLedgerEntriesPruned);
        AssertFailure(Check(opening, closing), "event/beneficiary/" + operation);
    }

    [Fact]
    public async Task AnExistingBeneficiaryCannotReplaceTheEnvelopeChildOwner()
    {
        long other = CreateRetentionRole();
        var opening = Cut();
        string operation = await Commit("envelope", _now.AddDays(-4));
        var closing = Cut();
        SetRevisionEvidence(operation, "$.roles[0].RoleId", other, both: true);
        AssertInvalidWriterEvidence(opening, closing, operation);
        var retention = Retention();
        Assert.Equal(0, await retention.CompactAsync());
        Assert.Equal(0, retention.LastLedgerEntriesPruned);
        AssertInvalidWriterEvidence(opening, closing, operation);
    }

    [Fact]
    public async Task AnExistingRoleFromAnotherAccountCannotOwnTheReceipt()
    {
        long other = CreateRetentionRole();
        var opening = Cut();
        string operation = await CommitRetentionEnvelope("retention-other", other, _role);
        var closing = Cut();
        FixtureSql.Execute(_accounts, "UPDATE operation_receipt SET actor_account=$account WHERE operation_id=$op",
            ("$account", Account), ("$op", operation));
        var result = Check(opening, closing);
        AssertFailure(result, "receipt/" + operation);
        Assert.Contains(result.Issues, i => i.Key == "receipt/" + operation &&
            i.Detail.Contains("does not own its actor role", StringComparison.Ordinal));
        Assert.Equal(0, await Retention().CompactAsync());
        AssertInvalidWriterEvidence(opening, closing, operation);
    }

    private void SetRevisionEvidence(string operation, string path, long value, bool both)
    {
        FixtureSql.Execute(_accounts, """
            UPDATE operation_receipt SET after_revisions=json_replace(after_revisions,$path,$value),
                before_revisions=CASE WHEN $both THEN json_replace(before_revisions,$path,$value) ELSE before_revisions END
            WHERE operation_id=$op
            """, ("$path", path), ("$value", value), ("$both", both), ("$op", operation));
    }

    private void AssertInvalidWriterEvidence(EconomySnapshot opening, EconomySnapshot closing, string operation)
    {
        AssertFailure(Check(opening, closing), "receipt/" + operation);
        var receipt = Assert.Single(Window(opening, closing).Receipts, r => r.OperationId == operation);
        Assert.False(receipt.PayloadCompacted);
        using var db = _accounts.Open();
        using var tx = db.BeginTransaction(deferred: true);
        Assert.Throws<InvalidDataException>(() => EconomyLegEvidenceRead.RequireValid(db, tx, operation, receipt.LegCount, Catalog));
    }
}
