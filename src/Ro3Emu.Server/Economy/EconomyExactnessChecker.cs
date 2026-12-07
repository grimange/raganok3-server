using System.Globalization;
using System.Numerics;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Economy;

/// <summary>
/// Pure committed-cut equations. No packets, clocks, RNG, gameplay builders or SQL writes.
/// Snapshot completeness and ledger continuity are prerequisites; a concrete violation still wins over unknowns.
/// This library verifies supplied evidence, not the authority of an arbitrary caller supplying that evidence.
/// </summary>
public static class EconomyExactnessChecker
{
    private readonly record struct BalanceKey(EconomyAsset Asset, EconomyLocation Location);

    public static EconomyCheckResult Check(EconomySnapshot opening, EconomySnapshot closing, EconomyLedgerWindow? ledger)
    {
        var issues = opening.Issues.Concat(closing.Issues).ToList();
        var uncovered = opening.UncoveredMutationFamilies.Concat(closing.UncoveredMutationFamilies)
            .Concat(ledger?.UncoveredMutationFamilies ?? []).Distinct().Order(StringComparer.Ordinal).ToArray();
        var before = Balances(opening, "opening", issues);
        var after = Balances(closing, "closing", issues);
        var assets = new List<EconomyResidual>();
        var locations = new List<EconomyLocationResidual>();
        var appraisals = new List<EconomyStarterAppraisal>();
        void Unknown(string key, string detail) => issues.Add(new(EconomyIssueKind.Coverage, key, detail));
        void Fail(string key, string detail) => issues.Add(new(EconomyIssueKind.Corruption, key, detail));

        if (opening.Cut.RealmId != closing.Cut.RealmId || string.IsNullOrWhiteSpace(opening.Cut.RealmId))
            Unknown("cut/realm", "Cuts must name the same nonempty realm");
        if (opening.Cut.SchemaVersion != closing.Cut.SchemaVersion || string.IsNullOrEmpty(opening.Cut.SchemaVersion) ||
            opening.Cut.CatalogVersion != closing.Cut.CatalogVersion || string.IsNullOrEmpty(opening.Cut.CatalogVersion) ||
            opening.Cut.CoverageVersion != closing.Cut.CoverageVersion || string.IsNullOrEmpty(opening.Cut.CoverageVersion))
            Unknown("cut/version", "Schema, catalogue and coverage versions must match");
        if (opening.Cut.CommitSequence == null || closing.Cut.CommitSequence == null)
            Unknown("cut/watermark", "Legacy baseline has no committed economy sequence; wall-clock time is not a cut");
        else if (opening.Cut.CommitSequence < 0 || closing.Cut.CommitSequence < opening.Cut.CommitSequence)
            Fail("cut/order", "Invalid committed-cut order");

        if (ledger == null)
            Unknown("ledger", "No committed ledger window; existing holdings are a baseline, not new sources");
        else
        {
            issues.AddRange(ledger.Issues);
            if (!ledger.CompleteHistory) Unknown("ledger/continuity", "Archive/range or prior source-key continuity is not established");
            if (ledger.ReasonVersion != EconomyReasonCatalog.Version)
                Unknown("ledger/reasons", "Unknown reason catalogue version");
            if (ledger.RealmId != opening.Cut.RealmId || ledger.CatalogVersion != opening.Cut.CatalogVersion ||
                ledger.CoverageVersion != opening.Cut.CoverageVersion || ledger.FromExclusive != opening.Cut.CommitSequence ||
                ledger.ThroughInclusive != closing.Cut.CommitSequence)
                Unknown("ledger/cut", "Ledger identity or actual committed range differs from the snapshots");

            ValidateLedger(ledger, issues);
            var gaps = ledger.ReceiptGapEnds.Concat(ledger.Receipts
                .Where(r => r.LedgerLegEvidence != EconomyLegEvidence.Available).Select(r => r.CommitSequence))
                .Distinct().Order().ToArray();
            if (gaps.Length == 0) ReconcileHoldings(before, after, ledger, assets, locations, issues);
            if (ledger.Receipts.Any(r => r.PayloadCompacted))
                Unknown("ledger/compacted", "Receipt compaction removed semantic intent and result evidence.");
            ValidateFingerprints(opening, closing, ledger, gaps, appraisals, issues);
            var commits = ledger.Legs.GroupBy(x => x.CommitSequence);
            if (gaps.Length == 0) ValidateCommittedBalances(before, commits.OrderBy(x => x.Key), 1, issues);
            else
            {
                ValidateCommittedBalances(before, commits.Where(x => x.Key < gaps[0]).OrderBy(x => x.Key), 1, issues);
                ValidateCommittedBalances(after, commits.Where(x => x.Key > gaps[^1]).OrderByDescending(x => x.Key), -1, issues);
            }
            ValidateRewardProgress(opening, closing, ledger, issues);
        }
        var verdict = issues.Any(x => x.Kind == EconomyIssueKind.Corruption) ? EconomyVerdict.Fail
            : issues.Count != 0 || uncovered.Length != 0 ? EconomyVerdict.NotMeasured : EconomyVerdict.Pass;
        return new(verdict, assets, locations, [.. issues.Distinct()], uncovered)
        { HistoricalStarterAppraisals = appraisals };
    }

    private static void ReconcileHoldings(Dictionary<BalanceKey, BigInteger> before, Dictionary<BalanceKey, BigInteger> after,
        EconomyLedgerWindow ledger, List<EconomyResidual> assets, List<EconomyLocationResidual> locations, List<EconomyIssue> issues)
    {
        void Fail(string key, string detail) => issues.Add(new(EconomyIssueKind.Corruption, key, detail));
        var delta = new Dictionary<BalanceKey, BigInteger>();
        var sources = new Dictionary<EconomyAsset, BigInteger>();
        var sinks = new Dictionary<EconomyAsset, BigInteger>();
        foreach (var leg in ledger.Legs)
        {
            Add(delta, new(leg.Asset, leg.Location), leg.Delta);
            if (leg.Kind == EconomyLegKind.Source) Add(sources, leg.Asset, leg.Delta);
            if (leg.Kind == EconomyLegKind.Sink) Add(sinks, leg.Asset, -(BigInteger)leg.Delta);
        }
        var totalBefore = Totals(before);
        var totalAfter = Totals(after);
        var totalLegs = Totals(delta);
        foreach (var asset in totalBefore.Keys.Concat(totalAfter.Keys).Concat(totalLegs.Keys).Distinct())
        {
            var b = totalBefore.GetValueOrDefault(asset);
            var a = totalAfter.GetValueOrDefault(asset);
            var s = sources.GetValueOrDefault(asset);
            var k = sinks.GetValueOrDefault(asset);
            var l = totalLegs.GetValueOrDefault(asset);
            var residual = a - b - s + k;
            var legResidual = a - b - l;
            assets.Add(new(asset, N(b), N(a), N(s), N(k), N(l), N(residual), N(legResidual)));
            if (residual != 0 || legResidual != 0) Fail($"asset/{asset}", $"Source/sink residual {residual}; real-owner leg residual {legResidual}");
        }
        foreach (var key in before.Keys.Concat(after.Keys).Concat(delta.Keys).Distinct())
        {
            var residual = after.GetValueOrDefault(key) - before.GetValueOrDefault(key) - delta.GetValueOrDefault(key);
            locations.Add(new(key.Asset, key.Location, N(residual)));
            if (residual != 0) Fail($"location/{key}", $"Unexplained owner/location delta {residual}");
        }
    }

    private static void ValidateRewardProgress(EconomySnapshot opening, EconomySnapshot closing,
        EconomyLedgerWindow ledger, List<EconomyIssue> issues)
    {
        var expired = ledger.ExpiredProgress.Select(p => new EconomyReceipt(p.Sequence, p.Operation, 0)
        {
            ActorRoleId = p.Role, CommandKind = p.Kind, PayloadCompacted = true, RetainedProgress = p
        });
        var roles = ledger.Receipts.Concat(expired).OrderBy(x => x.CommitSequence).ThenBy(x => x.CommitOrder)
            .SelectMany(RoleProgressReceipts).GroupBy(x => x.Role);
        foreach (var receipts in roles)
        {
            ValidateEpochFloor(receipts, issues);
            if (receipts.Any(r => r.IsReward))
                ValidateRoleProgress(receipts.Key, receipts, opening, closing, ledger.ProgressGapEnds ?? ledger.ReceiptGapEnds, issues);
            else
            {
                long floor = ValidateRevisionFloor(receipts, opening.ProgressRevisions.GetValueOrDefault(receipts.Key), issues);
                if (closing.ProgressRevisions.TryGetValue(receipts.Key, out long final) && final < floor)
                    issues.Add(new(EconomyIssueKind.Corruption, "progress/" + receipts.Key,
                        "Closing progress revision is below the committed economy receipt chain."));
            }
        }
    }

    private readonly record struct RoleProgressReceipt(EconomyReceipt Receipt, long Role, long? Before, long? After, long? Epoch)
    {
        internal bool IsReward => Role == Receipt.ActorRoleId && EconomyMutation.IsRewardCommand(Receipt.CommandKind);
    }

    private static IEnumerable<RoleProgressReceipt> RoleProgressReceipts(EconomyReceipt receipt)
    {
        var retained = receipt.RetainedProgress;
        if (receipt.ActorRoleId > 0)
            yield return new(receipt, receipt.ActorRoleId, retained?.BeforeRevision ?? receipt.BeforeProgressRevision,
                retained?.AfterRevision ?? receipt.AfterProgressRevision, retained?.Epoch ?? receipt.ProgressEpoch);
        foreach (var revision in retained?.OtherRoles ?? receipt.OtherProgressRevisions ?? [])
            yield return new(receipt, revision.Role, revision.Before, revision.After, revision.Epoch);
    }

    private static void ValidateEpochFloor(IEnumerable<RoleProgressReceipt> receipts, List<EconomyIssue> issues)
    {
        long floor = 0;
        foreach (var observation in receipts)
        {
            if (observation.Epoch is not long epoch) continue;
            if (epoch < floor)
                issues.Add(new(EconomyIssueKind.Corruption, "progress/" + observation.Receipt.OperationId,
                    "Role progress lifecycle epoch moved backwards."));
            floor = Math.Max(floor, epoch);
        }
    }

    private static long ValidateRevisionFloor(IEnumerable<RoleProgressReceipt> receipts, long floor, List<EconomyIssue> issues)
    {
        foreach (var observation in receipts)
        {
            if (observation.Before is not long start || observation.After is not long end) continue;
            if (start < floor || end < start)
                issues.Add(new(EconomyIssueKind.Corruption, "progress/" + observation.Receipt.OperationId, "Role progress revision moved backwards."));
            floor = Math.Max(floor, end);
        }
        return floor;
    }

    private static void ValidateRoleProgress(long role, IEnumerable<RoleProgressReceipt> receipts, EconomySnapshot opening,
        EconomySnapshot closing, IReadOnlyList<long> receiptGapEnds, List<EconomyIssue> issues)
    {
        string roleKey = "progress/" + role;
        if (!opening.Progress.TryGetValue(role, out var known))
            issues.Add(new(EconomyIssueKind.Coverage, roleKey, "Opening cut lacks reward role progression."));
        bool hasOpeningRevision = opening.ProgressRevisions.TryGetValue(role, out long revision);
        bool hasClosingRevision = closing.ProgressRevisions.TryGetValue(role, out long closingRevision);
        bool revisionAware = opening.ProgressRevisions.Count != 0 || closing.ProgressRevisions.Count != 0;
        if (!revisionAware) ValidateRevisionFloor(receipts, revision, issues);
        if (revisionAware && !(hasOpeningRevision && hasClosingRevision))
            issues.Add(new(EconomyIssueKind.Coverage, roleKey, "A cut lacks the role progress revision."));
        bool revisionContinuous = hasOpeningRevision;
        int nextGap = 0;
        foreach (var observation in receipts)
        {
            var receipt = observation.Receipt;
            while (nextGap < receiptGapEnds.Count && receiptGapEnds[nextGap] < receipt.CommitSequence)
            {
                known = null;
                revisionContinuous = false;
                nextGap++;
            }
            // An earned obligation records pending goods and no role progress write.
            if (receipt.CommandKind == "dungeon-obligation-earn") continue;

            string key = "progress/" + receipt.OperationId;
            bool reward = observation.IsReward;
            var retained = receipt.RetainedProgress;
            if (receipt.PayloadCompacted && retained is null)
            {
                issues.Add(new(EconomyIssueKind.Coverage, key, reward
                    ? "Receipt compaction removed resolved EXP evidence."
                    : "Receipt compaction removed role progress revision evidence."));
                known = null;
                revisionContinuous = false;
                continue;
            }
            if (revisionAware && !ValidateProgressRevisions(observation.Before, observation.After, reward,
                key, ref revision, ref revisionContinuous, issues))
                known = null;
            if (reward) known = retained is not null
                ? ApplyRewardEndpoints(retained.Before, retained.After, known, key, issues)
                : ReadRewardTransition(receipt.RewardEvidence, known, key, issues);
        }
        if (nextGap < receiptGapEnds.Count)
        {
            known = null;
            revisionContinuous = false;
        }
        if (hasClosingRevision && (closingRevision < revision || revisionContinuous && closingRevision > revision))
        {
            issues.Add(new(closingRevision > revision ? EconomyIssueKind.Coverage : EconomyIssueKind.Corruption,
                roleKey, "Progress revision differs from the committed economy receipt chain."));
            known = null;
        }
        if (!closing.Progress.TryGetValue(role, out var final))
            issues.Add(new(EconomyIssueKind.Coverage, roleKey, "Closing cut lacks role progression."));
        else if ((!revisionAware || hasClosingRevision) && known is not null && final != known)
            issues.Add(new(EconomyIssueKind.Corruption, roleKey, "Closing progression differs from committed reward receipts."));
    }

    private static bool ValidateProgressRevisions(long? beforeRevision, long? afterRevision, bool reward, string key, ref long revision,
        ref bool continuous, List<EconomyIssue> issues)
    {
        if (beforeRevision is not long before || afterRevision is not long after)
        {
            issues.Add(new(EconomyIssueKind.Coverage, key, "Receipt lacks role progress revision evidence."));
            continuous = false;
            return false;
        }
        if (before < revision || after < before)
        {
            issues.Add(new(EconomyIssueKind.Corruption, key, "Role progress revision moved backwards."));
            return false;
        }

        bool anchored = continuous && before == revision;
        if (continuous && before > revision)
            issues.Add(new(EconomyIssueKind.Coverage, key, "Uncovered progress write occurred before this economy receipt."));
        revision = after;
        continuous = true;
        if (reward || after == before) return anchored;
        issues.Add(new(EconomyIssueKind.Coverage, key, "This economy receipt writes progress without resolved EXP evidence."));
        return false;
    }

    private static EconomyProgress? ReadRewardTransition(EconomyRewardEvidence? evidence, EconomyProgress? known, string key,
        List<EconomyIssue> issues)
    {
        if (evidence is null)
        {
            issues.Add(new(EconomyIssueKind.Corruption, key, "Reward receipt lacks resolved EXP evidence."));
            return null;
        }
        try { EconomyMutation.ValidateExpTransition(evidence); }
        catch (ArgumentException error)
        {
            issues.Add(new(EconomyIssueKind.Corruption, key, error.Message));
            return null;
        }
        return ApplyRewardEndpoints(
            new(evidence.BeforeBaseLevel, evidence.BeforeBaseExp, evidence.BeforeJobLevel, evidence.BeforeJobExp),
            new(evidence.AfterBaseLevel, evidence.AfterBaseExp, evidence.AfterJobLevel, evidence.AfterJobExp),
            known, key, issues);
    }

    private static EconomyProgress? ApplyRewardEndpoints(EconomyProgress? before, EconomyProgress? after,
        EconomyProgress? known, string key, List<EconomyIssue> issues)
    {
        if (known is not null && known != before)
            issues.Add(new(EconomyIssueKind.Corruption, key, "Reward EXP before-state breaks the committed progression chain."));
        return after;
    }

    private static Dictionary<BalanceKey, BigInteger> Balances(EconomySnapshot snapshot, string phase, List<EconomyIssue> issues)
    {
        var result = new Dictionary<BalanceKey, BigInteger>();
        foreach (var h in snapshot.Holdings)
        {
            ValidateIdentity(h.Asset, h.Location, phase, issues);
            if (h.Quantity <= 0) issues.Add(new(EconomyIssueKind.Corruption, phase, "A materialized holding must have positive quantity"));
            if (h.Asset.Kind == EconomyAssetKind.Item && string.IsNullOrEmpty(h.Fingerprint))
                issues.Add(new(EconomyIssueKind.Coverage, phase, "Item holding lacks binding/attribute fingerprint evidence"));
            if (result.ContainsKey(new(h.Asset, h.Location)))
                issues.Add(new(EconomyIssueKind.Corruption, phase, "Duplicate denomination/location holding; distinct assets need distinct audit locations"));
            Add(result, new(h.Asset, h.Location), h.Quantity);
        }
        foreach (var pair in result.Where(x => x.Value > long.MaxValue))
            issues.Add(new(EconomyIssueKind.Corruption, phase, $"Location quantity overflow: {pair.Key}"));
        return result;
    }

    private static void ValidateLedger(EconomyLedgerWindow ledger, List<EconomyIssue> issues)
    {
        void Fail(string key, string detail) => issues.Add(new(EconomyIssueKind.Corruption, key, detail));
        var receiptMap = new Dictionary<string, EconomyReceipt>(StringComparer.Ordinal);
        var claims = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var claim in ledger.PriorSourceClaims)
        {
            if (string.IsNullOrWhiteSpace(claim.SourceKey) || string.IsNullOrWhiteSpace(claim.OperationId) || !claims.TryAdd(claim.SourceKey, claim.OperationId))
                Fail("source/history", "Invalid or duplicated retained source claim");
        }
        foreach (var receipt in ledger.Receipts)
        {
            string key = $"receipt/{receipt.OperationId}";
            if (string.IsNullOrWhiteSpace(receipt.OperationId) || !receiptMap.TryAdd(receipt.OperationId, receipt))
                Fail(key, "Invalid or duplicate operation receipt");
            if (!receipt.Committed || receipt.LegCount < 0 || receipt.CommitOrder < 0 || receipt.CommitSequence <= ledger.FromExclusive || receipt.CommitSequence > ledger.ThroughInclusive)
                Fail(key, "Receipt is uncommitted or outside the requested range, or has invalid leg count");
            foreach (string source in receipt.SourceKeys ?? [])
                if (string.IsNullOrWhiteSpace(source) || !claims.TryAdd(source, receipt.OperationId))
                    Fail(key, $"Invalid or already committed natural source: {source}");
        }
        foreach (var group in ledger.Receipts.GroupBy(x => (x.CommitSequence, x.CommitOrder)).Where(x => x.Count() > 1))
            Fail($"receipt/order/{group.Key}", "Ambiguous operation order within one committed group");
        var legNumbers = new HashSet<(string, int)>();
        foreach (var leg in ledger.Legs)
        {
            string key = $"leg/{leg.OperationId}/{leg.LegNumber}";
            ValidateIdentity(leg.Asset, leg.Location, key, issues);
            if (leg.LegNumber < 0 || !legNumbers.Add((leg.OperationId, leg.LegNumber))) Fail(key, "Invalid or duplicate leg number");
            if (!receiptMap.TryGetValue(leg.OperationId, out var receipt) || receipt.CommitSequence != leg.CommitSequence)
                Fail(key, "Missing receipt or different committed sequence");
            if (leg.CommitSequence <= ledger.FromExclusive || leg.CommitSequence > ledger.ThroughInclusive)
                Fail(key, "Leg is outside (opening, closing]");
            if (!EconomyReasonCatalog.Allows(leg.Reason, leg.Kind)) Fail(key, "Unknown/illegal reason and leg kind");
            if ((leg.Kind == EconomyLegKind.Source && leg.Delta <= 0) || (leg.Kind == EconomyLegKind.Sink && leg.Delta >= 0) ||
                (leg.Kind == EconomyLegKind.Transfer && leg.Delta == 0) || (leg.Kind == EconomyLegKind.Metadata && leg.Delta != 0))
                Fail(key, "Illegal delta sign");
            if (leg.Kind == EconomyLegKind.Source && (string.IsNullOrWhiteSpace(leg.SourceKey) ||
                !(receipt?.SourceKeys?.Contains(leg.SourceKey, StringComparer.Ordinal) ?? false)))
                Fail(key, "Source leg has no matching receipt natural-source claim");
            if (leg.Kind == EconomyLegKind.Transfer && (leg.EdgeNumber < 0 || leg.Counterparty == null || leg.Counterparty == leg.Location))
                Fail(key, "Transfer has no distinct real-owner counterpart");
            if (leg.Kind != EconomyLegKind.Transfer && leg.Counterparty != null) Fail(key, "External/metadata leg has a real-owner transfer counterpart");
            if (leg.Kind == EconomyLegKind.Metadata && (string.IsNullOrEmpty(leg.BeforeFingerprint) || string.IsNullOrEmpty(leg.AfterFingerprint)))
                Fail(key, "Metadata change lacks before/after evidence");
        }
        var legCounts = ledger.Legs.GroupBy(x => x.OperationId, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal);
        foreach (var receipt in ledger.Receipts)
        {
            int actual = legCounts.GetValueOrDefault(receipt.OperationId);
            bool unavailable = receipt.LedgerLegEvidence is EconomyLegEvidence.Pruned or EconomyLegEvidence.LegacyUnavailable;
            if (unavailable ? actual != 0 || receipt.LegCount <= 0 : actual != receipt.LegCount)
                Fail($"receipt/{receipt.OperationId}", "Receipt leg count mismatch");
        }
        foreach (var edge in ledger.Legs.Where(x => x.Kind == EconomyLegKind.Transfer).GroupBy(x => (x.OperationId, x.EdgeNumber)))
        {
            var legs = edge.ToArray();
            if (legs.Length != 2 || legs[0].Asset != legs[1].Asset || (BigInteger)legs[0].Delta + legs[1].Delta != 0 ||
                legs[0].Counterparty != legs[1].Location || legs[1].Counterparty != legs[0].Location)
                Fail($"transfer/{edge.Key}", "Transfer edge must contain two opposite, reciprocal legs of the same denomination");
        }
    }

    internal static void ValidateIdentity(EconomyAsset asset, EconomyLocation location, string key, List<EconomyIssue> issues)
    {
        if (!Enum.IsDefined(asset.Kind) || asset.Id <= 0 || asset.Epoch == null || !Enum.IsDefined(location.Owner.Kind) ||
            !Enum.IsDefined(location.Compartment) || string.IsNullOrWhiteSpace(location.Owner.Id) || string.IsNullOrWhiteSpace(location.Key) ||
            location.Instance == null || location.Owner.Id.Length > 512 || location.Key.Length > 2048 || location.Instance.Length > 512 || asset.Epoch.Length > 512)
            issues.Add(new(EconomyIssueKind.Corruption, key, "Invalid denomination, owner or location identity"));
    }

    private static void ValidateFingerprints(EconomySnapshot opening, EconomySnapshot closing, EconomyLedgerWindow ledger,
        long[] gaps, List<EconomyStarterAppraisal> appraisals, List<EconomyIssue> issues)
    {
        var initial = opening.Holdings.Where(h => !string.IsNullOrEmpty(h.Fingerprint)).GroupBy(h => new BalanceKey(h.Asset, h.Location))
            .ToDictionary(g => g.Key, g => g.First().Fingerprint);
        var final = closing.Holdings.Where(h => !string.IsNullOrEmpty(h.Fingerprint)).GroupBy(h => new BalanceKey(h.Asset, h.Location))
            .ToDictionary(g => g.Key, g => g.First().Fingerprint);
        var states = new Dictionary<BalanceKey, string?>(initial.ToDictionary(x => x.Key, x => (string?)x.Value));
        var originalGrants = ledger.CompleteHistory
            ? ledger.HistoricalStarterGrants.ToDictionary(g => new BalanceKey(g.Asset, g.Location))
            : [];
        var order = ledger.Receipts.GroupBy(x => x.OperationId).ToDictionary(x => x.Key, x => x.First().CommitOrder);
        int nextGap = 0;
        foreach (var leg in ledger.Legs.OrderBy(x => x.CommitSequence).ThenBy(x => order.GetValueOrDefault(x.OperationId)).ThenBy(x => x.LegNumber))
        {
            if (SkipGapsBefore(leg.CommitSequence))
            {
                states.Clear();
                originalGrants.Clear();
            }
            var key = new BalanceKey(leg.Asset, leg.Location);
            if (leg.Asset.Kind == EconomyAssetKind.Item &&
                ((leg.Delta < 0 && string.IsNullOrEmpty(leg.BeforeFingerprint)) || (leg.Delta > 0 && string.IsNullOrEmpty(leg.AfterFingerprint))))
                issues.Add(new(EconomyIssueKind.Coverage, $"fingerprint/{leg.OperationId}/{leg.LegNumber}", "Item debit/credit lacks fingerprint evidence"));
            if (leg.BeforeFingerprint == null && leg.AfterFingerprint == null && !initial.ContainsKey(key) && !final.ContainsKey(key)) continue;
            // Missing counts have already failed validation; any surviving rows in that commit still
            // provide their own leg evidence but cannot connect to either adjacent state.
            if (nextGap < gaps.Length && gaps[nextGap] == leg.CommitSequence) continue;
            if ((nextGap == 0 || states.ContainsKey(key)) && !Matches(key, leg.BeforeFingerprint))
                issues.Add(new(EconomyIssueKind.Corruption, $"fingerprint/{leg.OperationId}/{leg.LegNumber}", "Before fingerprint does not match the committed state chain"));
            if (originalGrants.TryGetValue(key, out var grant) && grant.GrantOperationId != leg.OperationId)
                originalGrants.Remove(key);
            states[key] = leg.AfterFingerprint;
        }
        if (nextGap < gaps.Length) return; // closing is separated from every last-seen state
        foreach (var key in gaps.Length > 0 ? states.Keys.AsEnumerable() : states.Keys.Concat(final.Keys).Distinct())
            if (!Matches(key, final.GetValueOrDefault(key)))
                issues.Add(new(EconomyIssueKind.Corruption, $"fingerprint/{key}", "Closing instance fingerprint differs from ledger evidence"));

        bool SkipGapsBefore(long sequence)
        {
            int previous = nextGap;
            while (nextGap < gaps.Length && gaps[nextGap] < sequence) nextGap++;
            return previous != nextGap;
        }

        bool Matches(BalanceKey key, string? witnessed)
        {
            string? expected = states.GetValueOrDefault(key);
            if (expected == witnessed) return true;
            if (expected != HistoricalStarterAppraisal.Before || witnessed != HistoricalStarterAppraisal.After ||
                !originalGrants.Remove(key, out var evidence)) return false;
            appraisals.Add(evidence);
            return true;
        }
    }

    private static void ValidateCommittedBalances(Dictionary<BalanceKey, BigInteger> endpoint,
        IEnumerable<IGrouping<long, EconomyLeg>> commits, int direction, List<EconomyIssue> issues)
    {
        var state = new Dictionary<BalanceKey, BigInteger>(endpoint);
        foreach (var commit in commits)
        {
            foreach (var leg in commit) Add(state, new(leg.Asset, leg.Location), (BigInteger)leg.Delta * direction);
            foreach (var key in commit.Select(x => new BalanceKey(x.Asset, x.Location)).Distinct())
                if (state[key] < 0 || state[key] > long.MaxValue)
                    issues.Add(new(EconomyIssueKind.Corruption, $"balance/{commit.Key}/{key}", "Committed balance underflow/overflow"));
        }
    }

    private static Dictionary<EconomyAsset, BigInteger> Totals(Dictionary<BalanceKey, BigInteger> values)
    {
        var totals = new Dictionary<EconomyAsset, BigInteger>();
        foreach (var (key, value) in values) Add(totals, key.Asset, value);
        return totals;
    }
    private static void Add<T>(Dictionary<T, BigInteger> target, T key, BigInteger value) where T : notnull => target[key] = target.GetValueOrDefault(key) + value;
    private static string N(BigInteger value) => value.ToString(CultureInfo.InvariantCulture);
}
