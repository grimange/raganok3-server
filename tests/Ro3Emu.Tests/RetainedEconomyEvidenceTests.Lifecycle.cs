using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Tests;

public sealed partial class RetainedEconomyEvidenceTests
{
    [Theory]
    [InlineData("event", "$.Roles[1].Revision", false, false)]
    [InlineData("event", "$.Roles[1].Revision", false, true)]
    [InlineData("event", "$.Roles[1].Revision", true, false)]
    [InlineData("event", "$.Roles[1].Revision", true, true)]
    [InlineData("envelope", "$.roles[0].parts.progress", false, false)]
    [InlineData("envelope", "$.roles[0].parts.progress", true, true)]
    [InlineData("escrow", null, false, false)]
    [InlineData("escrow", null, true, true)]
    public async Task MixedProgressionWitnessesSurviveCompactionPruningAndExpiry(string family, string? path,
        bool damaged, bool pruneFirst)
    {
        var opening = Cut();
        string reward = await Commit("reward", _now.AddDays(-4), expirable: true);
        long before = Cut().ProgressRevisions[_role];
        string middle = await Commit(family, _now.AddDays(-4));
        long after = Cut().ProgressRevisions[_role];
        Assert.Equal(before + 1, after);
        if (damaged)
            BackdateProgress(middle, path ?? $"""$."{_role}".parts.progress""", before, after);
        await Commit("reward", _now);
        var closing = Cut();
        CheckPhase(false);

        var settings = _options.Value.ReceiptRetention;
        if (pruneFirst) settings.Days = 0;
        else settings.LedgerDays = 0;
        var firstPass = NewRetention();
        Assert.Equal(pruneFirst ? 0 : 2, await firstPass.CompactAsync());
        Assert.Equal(pruneFirst ? (family == "event" ? 3 : 2) : 0, firstPass.LastLedgerEntriesPruned);
        CheckPhase(!pruneFirst);

        (settings.Days, settings.LedgerDays) = (1, 3);
        var retention = Retention();
        Assert.Equal(pruneFirst ? 2 : 0, await retention.CompactAsync());
        CheckPhase(true);
        Assert.Equal(1, await retention.ExpireAsync());
        Assert.Equal(reward, Assert.Single(Window(opening, closing).ExpiredProgress).Operation);
        CheckPhase(true);
        Assert.Equal(closing.Cut.CommitSequence, Cut().Cut.CommitSequence);
        Assert.Equal(closing.Progress[_role], Cut().Progress[_role]);
        Assert.Equal(closing.ProgressRevisions[_role], Cut().ProgressRevisions[_role]);

        void CheckPhase(bool compacted)
        {
            var receipt = Assert.Single(Window(opening, closing).Receipts, r => r.OperationId == middle);
            Assert.Equal(compacted, receipt.PayloadCompacted);
            Assert.Equal(before - (damaged ? 1 : 0), receipt.RetainedProgress?.BeforeRevision ?? receipt.BeforeProgressRevision);
            Assert.Equal(after - (damaged ? 1 : 0), receipt.RetainedProgress?.AfterRevision ?? receipt.AfterProgressRevision);
            var result = Check(opening, closing);
            if (damaged)
            {
                AssertFailure(result, "progress/" + middle);
                Assert.Contains(result.Issues, i => i.Key == "progress/" + middle && i.Detail.Contains("moved backwards", StringComparison.Ordinal));
            }
            else ValidateClean(result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MisplacedWitnessLeavesEvidenceIntactAndUnrelatedMaintenanceAdvancesAcrossRestart(bool damaged)
    {
        long other = CreateRetentionRole();
        var opening = Cut();
        string first = await Commit("reward", _now.AddDays(-4), expirable: true);
        Assert.Equal(1, await Retention().CompactAsync());
        string second = await Commit("reward", _now.AddDays(-4), expirable: true);
        string healthy = await CommitRetentionEnvelope("retention-other", other, other);
        var closing = Cut();
        if (damaged)
        {
            Sql("UPDATE economy_progress_witness SET commit_seq=2 WHERE commit_seq=1");
            AssertFailure(Check(opening, closing), "progress/witness/2");
        }

        var beforeRestart = Retention();
        Assert.Equal(damaged ? 1 : 2, await beforeRestart.CompactAsync());
        Assert.Equal(damaged ? 1 : 2, beforeRestart.LastLedgerEntriesPruned);
        _accounts.Dispose();
        _accounts = new(_options);
        _roles = new(_accounts);

        var afterRestart = Retention();
        Assert.Equal(0, await afterRestart.CompactAsync());
        Assert.Equal(damaged ? 0 : 2, await afterRestart.ExpireAsync());
        var window = Window(opening, closing);
        var retained = Assert.Single(window.Receipts, r => r.OperationId == healthy);
        Assert.True(retained.PayloadCompacted);
        Assert.NotNull(retained.RetainedProgress?.BeforeRevision);
        Assert.DoesNotContain(window.Legs, l => l.OperationId == healthy);
        Assert.Equal(90, _roles.LoadProgress(other).Currency[1]);
        Assert.Equal(closing.Cut.CommitSequence, Cut().Cut.CommitSequence);
        Assert.Equal(closing.Progress[_role], Cut().Progress[_role]);
        if (damaged)
        {
            AssertFailure(Check(opening, closing), "progress/witness/2");
            AssertFailure(Check(opening, closing), "receipt/" + first);
            Assert.False(Assert.Single(window.Receipts, r => r.OperationId == second).PayloadCompacted);
            Assert.Equal(second, Assert.Single(window.Legs).OperationId);
        }
        else
        {
            ValidateClean(Check(opening, closing));
            Assert.Equal([first, second], window.ExpiredProgress.Select(w => w.Operation));
        }
    }

    [Fact]
    public async Task AParticipantProgressRevisionSurvivesEnvelopeCompaction()
    {
        long actor = CreateRetentionRole();
        var opening = Cut();
        await Commit("reward", _now.AddDays(-4));
        long before = Cut().ProgressRevisions[_role];
        string operation = await CommitRetentionEnvelope("retention-other", actor, _role);
        BackdateProgress(operation, "$.roles[0].parts.progress", before, before + 1);
        var closing = Cut();
        AssertFailure(Check(opening, closing), "progress/" + operation);
        Assert.Equal(2, await Retention().CompactAsync());
        var receipt = Assert.Single(Window(opening, closing).Receipts, r => r.OperationId == operation);
        Assert.Equal(actor, receipt.ActorRoleId);
        Assert.Null(receipt.RetainedProgress?.BeforeRevision);
        var participant = Assert.Single(receipt.RetainedProgress?.OtherRoles ?? []);
        Assert.Equal((_role, before - 1, before), (participant.Role, participant.Before, participant.After));
        AssertFailure(Check(opening, closing), "progress/" + operation);
    }

    private void BackdateProgress(string operation, string path, long before, long after)
    {
        using var db = _accounts.Open();
        using var original = db.CreateCommand();
        original.CommandText = "SELECT json_extract(before_revisions,$path) FROM operation_receipt WHERE operation_id=$op";
        original.Parameters.AddWithValue("$path", path);
        original.Parameters.AddWithValue("$op", operation);
        Assert.Equal(before, Assert.IsType<long>(original.ExecuteScalar()));
        FixtureSql.Execute(_accounts, """
            UPDATE operation_receipt SET before_revisions=json_set(before_revisions,$path,$before),
                after_revisions=json_set(after_revisions,$path,$after) WHERE operation_id=$op
            """, ("$path", path), ("$before", before - 1), ("$after", after - 1), ("$op", operation));
    }

    private long CreateRetentionRole()
    {
        var role = _roles.Create("retention-other", 1, "HealthyHero", 1, 1000, 1);
        Assert.NotNull(role);
        var progress = _roles.LoadProgress(role.Id);
        progress.Currency[1] = 100;
        _roles.SaveProgress(role.Id, progress);
        return role.Id;
    }

    private async Task<string> CommitRetentionEnvelope(string account, long actor, long beneficiary)
    {
        var transaction = _roles.NewTransaction();
        var progress = _roles.LoadProgress(beneficiary);
        progress.Currency[1] -= 10;
        transaction.Progress(beneficiary, progress);
        string operation = Guid.NewGuid().ToString("N");
        var owner = new EconomyOwner(EconomyOwnerKind.Role, beneficiary.ToString(System.Globalization.CultureInfo.InvariantCulture));
        long time = _now.AddDays(-4).ToUnixTimeMilliseconds();
        transaction.WithEconomy(new EconomyEnvelope(operation, account, actor, "e05d-test-retained", "spend:10",
            "retained:" + operation, time, [new(Currency, owner, EconomyCompartment.Currency,
                -10, EconomyLegKind.Sink, EconomyReason.FriendGiftCost)], [1]));
        await _roles.CommitAsync(transaction, "test/mixed-progression");
        FixtureSql.Execute(_accounts, """
            UPDATE operation_receipt SET recorded_utc_ms=$time WHERE operation_id=$op;
            UPDATE economy_entry SET recorded_utc_ms=$time WHERE operation_id=$op;
            """, ("$time", time), ("$op", operation));
        return operation;
    }
}
