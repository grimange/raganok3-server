using System.Globalization;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Economy;

/// <summary>Read-only manifest for NPC, family, reward and event envelopes in one committed sequence interval.</summary>
public static partial class EconomyLedgerReader
{
    private sealed record ParsedIntent(IReadOnlyList<(EconomyAsset Asset, bool Cost, BigInteger Amount)> Amounts,
        EconomyRewardEvidence? RewardEvidence);
    public static EconomyLedgerWindow Read(string databasePath, EconomyCatalog catalog, string realmId,
        long fromExclusive, long throughInclusive)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (fromExclusive < 0 || throughInclusive < fromExclusive) throw new ArgumentOutOfRangeException(nameof(fromExclusive));
        if (string.IsNullOrWhiteSpace(realmId)) throw new ArgumentException("Realm identity is required.", nameof(realmId));
        if (!File.Exists(databasePath)) throw new FileNotFoundException("Economy database does not exist.", databasePath);
        var issues = new List<EconomyIssue>();
        using var db = Open(databasePath);
        using var tx = db.BeginTransaction(deferred: true);
        // The first read (this schema check) pins the database view; the watermark below is read from that same view.
        if (!EconomySchema.Has(db, tx, "economy_meta"))
        {
            issues.Add(new(EconomyIssueKind.Coverage, "ledger/schema", "E01 economy tables are absent."));
            return Empty(realmId, catalog, fromExclusive, throughInclusive, issues);
        }
        var (storedRealm, watermark, prunedSeq) = ReadMetadata(db, tx, realmId, fromExclusive, throughInclusive, issues);
        var pass = new ReadPass(db, tx, catalog, storedRealm, watermark, prunedSeq, fromExclusive, throughInclusive, issues);
        pass.Execute();
        tx.Commit();
        bool complete = issues.Count == 0;
        return new(storedRealm, catalog.Version, EconomySnapshotReader.CoverageVersion, fromExclusive, throughInclusive, complete,
            pass.Legs, pass.Receipts, pass.Prior, issues, EconomySnapshotReader.UncoveredFamilies)
        {
            CompactedReceipts = pass.CompactedOps.Count,
            PrunedEntrySequence = prunedSeq,
            ReceiptGapEnds = pass.ReceiptGapEnds,
            ProgressGapEnds = pass.ProgressGapEnds,
            ExpiredProgress = pass.ExpiredProgress,
            HistoricalStarterGrants = [.. pass.HistoricalStarterGrants.Values]
        };
    }

    private static (string StoredRealm, long Watermark, long PrunedSequence) ReadMetadata(SqliteConnection db, SqliteTransaction tx,
        string realmId, long fromExclusive, long throughInclusive, List<EconomyIssue> issues)
    {
        string storedRealm;
        long watermark, floor, prunedSeq = 0;
        using (var meta = Command(db, tx,
            "SELECT realm_id,next_sequence,retained_floor FROM economy_meta WHERE singleton=1"))
        {
            using var row = meta.ExecuteReader();
            if (!row.Read()) throw new InvalidDataException("Missing E01 economy metadata singleton.");
            storedRealm = row.GetString(0); watermark = row.GetInt64(1); floor = row.GetInt64(2);
        }
        if (realmId != "auto" && realmId != storedRealm)
            issues.Add(new(EconomyIssueKind.Corruption, "ledger/realm", "Expected realm ID differs from durable database identity."));
        if (fromExclusive < floor || floor != 0 || throughInclusive > watermark)
            issues.Add(new(EconomyIssueKind.Coverage, "ledger/range", "Requested range is outside the retained committed sequence."));
        using (var hasPruned = Command(db, tx, "SELECT COUNT(*) FROM pragma_table_info('economy_meta') WHERE name='pruned_entry_seq'"))
            if ((long)hasPruned.ExecuteScalar()! > 0)
            {
                using var prunedCmd = Command(db, tx, "SELECT pruned_entry_seq FROM economy_meta WHERE singleton=1");
                prunedSeq = prunedCmd.ExecuteScalar() is long p ? p : 0;
                if (prunedSeq < 0 || prunedSeq > watermark)
                {
                    issues.Add(new(EconomyIssueKind.Corruption, "ledger/pruned", "Pruning watermark is outside committed history."));
                    prunedSeq = 0;
                }
            }
        return (storedRealm, watermark, prunedSeq);
    }

    private sealed partial class ReadPass(SqliteConnection db, SqliteTransaction tx, EconomyCatalog? catalog,
        string storedRealm, long watermark, long prunedSeq, long fromExclusive, long throughInclusive, List<EconomyIssue> issues)
    {
        internal List<EconomyReceipt> Receipts { get; } = [];
        internal List<EconomySourceClaim> Prior { get; } = [];
        internal List<EconomyLeg> Legs { get; } = [];
        internal HashSet<string> CompactedOps { get; } = new(StringComparer.Ordinal);
        internal List<long> ReceiptGapEnds { get; } = [];
        internal List<long> ProgressGapEnds { get; } = [];
        internal List<RetentionProgress> ExpiredProgress { get; } = [];

        internal Dictionary<(EconomyAsset, EconomyLocation), EconomyStarterAppraisal> HistoricalStarterGrants { get; } = [];
        private readonly Dictionary<string, long[]> _originalStarterKits = new(StringComparer.Ordinal);

        private readonly List<EconomyLeg> _allTransferLegs = [];
        private readonly Dictionary<long, (string Operation, int Count, string Source, long Actor, string Kind, long Recorded, long Effective)> _allReceipts = [];
        private readonly Dictionary<(string Operation, EconomyAsset Asset, bool Cost), BigInteger> _intentAmounts = [];
        private readonly Dictionary<(string Operation, EconomyAsset Asset, bool Cost), BigInteger> _ledgerAmounts = [];
        private readonly Dictionary<(string Operation, EconomyAsset Asset, bool Cost, EconomyReason Reason), BigInteger> _escrowReasons = [];
        private readonly Dictionary<(string Operation, EconomyAsset Asset, bool Cost, EconomyReason Reason), BigInteger> _escrowLedgerReasons = [];
        private readonly Dictionary<string, EconomyReason> _escrowTransfers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, EscrowExternalChange[]> _escrowAuthorizations = new(StringComparer.Ordinal);
        private readonly Dictionary<string, EscrowMailRealization[]> _escrowRealizations = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<EconomyLeg>> _escrowExternalLegs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<EconomyLeg>> _escrowAllLegs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, EventEconomyMutation> _eventIntents = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Operation, EconomyOwner Owner, EconomyAsset Asset), BigInteger> _eventOwnerAmounts = [];
        private readonly Dictionary<string, string> _commands = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Operation, EconomyAsset Asset, EconomyOwner Owner,
            EconomyCompartment Compartment, EconomyLegKind Kind, EconomyReason Reason), BigInteger> _e05Intent = [];
        private readonly Dictionary<(string Operation, EconomyAsset Asset, EconomyOwner Owner,
            EconomyCompartment Compartment, EconomyLegKind Kind, EconomyReason Reason), BigInteger> _e05Ledger = [];
        private readonly Dictionary<(string Operation, EconomyAsset Asset, EconomyOwner From,
            EconomyCompartment FromPart, EconomyReason FromReason, EconomyOwner To,
            EconomyCompartment ToPart, EconomyReason ToReason), BigInteger> _e05IntentEdges = [];
        private readonly Dictionary<(string Operation, EconomyAsset Asset, EconomyOwner From,
            EconomyCompartment FromPart, EconomyReason FromReason, EconomyOwner To,
            EconomyCompartment ToPart, EconomyReason ToReason), BigInteger> _e05LedgerEdges = [];
        private bool _obligationSchemaChecked;
        private bool _prunedInWindow, _legacyUnavailableInWindow;
        private EconomyExpiryRanges? _expiry;

        internal void Execute()
        {
            try
            {
                RequireLedgerSchema(db, tx);
                CheckWatermarkBounds();
                _expiry = EconomyExpiryRanges.Load(db, tx, watermark, issues);
                ReadReceipts();
                VerifyProgressWitnesses();
                EconomyRetentionRollup.ReadAggregates(db, tx, issues);
                VerifySources();
                VerifyMailProjections();
                ReadAndValidateEntries();
                ValidateEventBeneficiaries();
                PairTransfers();
                ReconcileTotals();
            }
            catch (EconomySchemaMissingException)
            {
                issues.Add(new(EconomyIssueKind.UnknownSchema, "ledger/schema", "Required economy receipt/source/entry or obligation schema is absent."));
            }
        }

        private void CheckWatermarkBounds()
        {
            using var bounds = Command(db, tx, """
                SELECT (SELECT COUNT(*) FROM operation_receipt WHERE commit_seq<=0 OR commit_seq>$watermark),
                       (SELECT COUNT(*) FROM economy_entry WHERE commit_seq<=0 OR commit_seq>$watermark)
                """);
            bounds.Parameters.AddWithValue("$watermark", watermark);
            using var row = bounds.ExecuteReader();
            if (row.Read() && (row.GetInt64(0) != 0 || row.GetInt64(1) != 0))
                issues.Add(new(EconomyIssueKind.Corruption, "ledger/watermark",
                    "Receipt or leg sequence lies outside the committed metadata watermark."));
        }

        private void ReadReceipts()
        {
            long expectedSequence = 1;
            using (var receipt = ReceiptRows(null))
            {
                using var row = receipt.ExecuteReader();
                while (row.Read())
                {
                    long seq = row.GetInt64(0);
                    // Receipt expiry deleted whole kills: their sequences are history only inside its ranges.
                    if (seq != expectedSequence && !(seq > expectedSequence && CreditExpiredGap(expectedSequence, seq - 1)))
                        issues.Add(new(EconomyIssueKind.Corruption, "ledger/sequence/" + expectedSequence,
                            "Committed receipt history has a gap or nonconsecutive sequence."));
                    expectedSequence = seq == long.MaxValue ? long.MaxValue : seq + 1;
                    ProcessReceiptRow(row, seq);
                }
            }
            if (expectedSequence <= throughInclusive && !CreditExpiredGap(expectedSequence, throughInclusive))
                issues.Add(new(EconomyIssueKind.Corruption, "ledger/sequence/" + expectedSequence,
                    "Committed receipt history ends before the requested cut."));
            _expiry?.Verify(db, tx, fromExclusive, throughInclusive, issues, ExpiredProgress);
            if (_prunedInWindow)
                issues.Add(new(EconomyIssueKind.Coverage, "ledger/pruned", "The range includes operations with ledger legs rolled into daily aggregates."));
            if (_legacyUnavailableInWindow)
                issues.Add(new(EconomyIssueKind.Coverage, "ledger/legacy-prune",
                    "Ledger legs were already absent before pruning recorded which operations it removed."));
        }

        private SqliteCommand ReceiptRows(string? operation)
        {
            bool hasIntegrity = operation is not null || EconomySchema.Has(db, tx, "operation_receipt", "retained_legs_hash");
            bool hasAttestation = operation is not null || EconomySchema.Has(db, tx, "operation_receipt", "pruned_leg_count");
            string progress = operation is not null || EconomySchema.Has(db, tx, "operation_receipt", "progress_hash")
                ? "r.progress_hash" : "NULL";
            bool hasWitness = _hasProgressWitness ??= operation is not null || EconomySchema.Has(db, tx, "economy_progress_witness");
            string witnessColumn = hasWitness ? "p.evidence" : "NULL";
            string witnessJoin = hasWitness ? "LEFT JOIN economy_progress_witness p ON p.commit_seq=r.commit_seq" : "";
            // A read-only pre-migration database has the same uncertainty as a migrated legacy receipt.
            string attestation = hasAttestation ? "r.pruned_leg_count" :
                "CASE WHEN r.commit_seq<=$pruned AND r.leg_count>0 AND COUNT(e.entry_id)=0 THEN 0 END";
            string integrity = hasIntegrity ? "r.retained_legs_hash" : $"CASE WHEN ({attestation}) IS NOT NULL THEN 'legacy' END";
            string receiptIntegrity = hasIntegrity ? "r.retained_receipt_hash" :
                $"CASE WHEN r.intent_payload=$compacted OR ({attestation}) IS NOT NULL THEN 'legacy' END";
            string filter = operation is null ? "r.commit_seq<=$through" : "r.operation_id=$op";
            var receipt = Command(db, tx, $"""
                SELECT r.commit_seq,r.operation_id,r.leg_count,r.source_key,r.realm_id,r.actor_account,r.actor_role,
                    r.command_kind,r.request_fingerprint,r.intent_hash,r.outcome,r.child_receipts,r.before_revisions,
                    r.after_revisions,r.effective_utc_ms,r.intent_payload,
                    {attestation},COUNT(e.entry_id),MIN(e.leg_no),MAX(e.leg_no),
                    r.recorded_utc_ms,{integrity},{receiptIntegrity},{progress},{witnessColumn}
                FROM operation_receipt r LEFT JOIN economy_entry e ON e.operation_id=r.operation_id
                {witnessJoin}
                WHERE {filter} GROUP BY r.commit_seq ORDER BY r.commit_seq
                """);
            if (!hasIntegrity) receipt.Parameters.AddWithValue("$compacted", ReceiptBlobs.CompactedPayload);
            if (!hasAttestation) receipt.Parameters.AddWithValue("$pruned", prunedSeq);
            if (operation is null) receipt.Parameters.AddWithValue("$through", throughInclusive);
            else receipt.Parameters.AddWithValue("$op", operation);
            return receipt;
        }

        private bool CreditExpiredGap(long first, long last)
        {
            bool credited = _expiry?.Credit(first, last, fromExclusive, ProgressGapEnds) == true;
            if (last > fromExclusive) ReceiptGapEnds.Add(last);
            return credited;
        }

        private RetentionIntegrity.Receipt ProcessReceiptRow(SqliteDataReader row, long seq)
        {
            string op = row.GetString(1), source = row.GetString(3), commandKind = row.GetString(7);
            int count = row.GetInt32(2);
            var evidence = ReadLegEvidence(row, seq, op, count);
            bool isEvent = commandKind.StartsWith("event/", StringComparison.Ordinal);
            bool family = EconomyMutation.IsFamilyKind(commandKind) || EconomyMutation.IsProgressionKind(commandKind);
            bool economic = Economic(commandKind);
            bool escrow = EscrowEconomyIntent.IsKind(commandKind);
            // ReceiptRetention dropped this receipt's payload and outcome: its sequence, legs and source claim
            // are still certified below; the intent checks that need those bytes are not possible any more.
            var payload = row.GetValue(15) as byte[];
            bool compacted = payload is not null && ReceiptBlobs.IsCompacted(payload);
            int outcomeLength = row.GetValue(10) is byte[] outcome ? outcome.Length : -1;
            if (compacted) CompactedOps.Add(op);
            if (row.GetString(4) != storedRealm || !_allReceipts.TryAdd(seq, (op, count, source, row.GetInt64(6), commandKind, row.GetInt64(20), row.GetInt64(14))))
                issues.Add(new(EconomyIssueKind.Corruption, "receipt/" + seq, "Duplicate or foreign realm receipt."));
            if (string.IsNullOrWhiteSpace(op) || string.IsNullOrWhiteSpace(source) ||
                (!escrow && string.IsNullOrWhiteSpace(row.GetString(5))) ||
                (isEvent || escrow ? row.GetInt64(6) < 0 : row.GetInt64(6) <= 0) ||
                string.IsNullOrWhiteSpace(commandKind) || string.IsNullOrWhiteSpace(row.GetString(8)) ||
                row.GetString(9).Length != 64 || count < (commandKind == "npc-shop-buy" || isEvent ? 1 : 0) ||
                payload is null || outcomeLength < 0 ||
                (compacted ? outcomeLength != 0 : (economic || isEvent || escrow) && outcomeLength == 0))
                issues.Add(new(EconomyIssueKind.Corruption, "receipt/" + op, "Incomplete committed actor, intent, result or leg count."));
            _commands[op] = commandKind;
            EconomyRewardEvidence? rewardEvidence = null;
            ProgressRevision[] revisions = [];
            if (!compacted)
                (rewardEvidence, revisions) = ValidateReceiptPayload(
                    row, seq, op, source, commandKind, isEvent, family, economic, escrow,
                    evidence is EconomyLegEvidence.Available or EconomyLegEvidence.Invalid);
            string? legsHash = row.IsDBNull(21) ? null : row.GetString(21);
            string? receiptHash = row.IsDBNull(22) ? null : row.GetString(22);
            var integrity = new RetentionIntegrity.Receipt(op, commandKind, storedRealm, source, seq, count, compacted, evidence, legsHash, receiptHash)
            {
                ProgressHash = row.IsDBNull(23) ? null : row.GetString(23)
            };
            var retainedProgress = ValidateRetainedEvidence(integrity, row, escrow);
            integrity.Progress = compacted ? retainedProgress :
                RetentionProgress.Capture(seq, op, row.GetInt64(6), commandKind, revisions, rewardEvidence);
            VerifyOperationSource(integrity);
            if (seq > fromExclusive) Receipts.Add(new EconomyReceipt(seq, op, count, [source])
            {
                ActorRoleId = row.GetInt64(6), CommandKind = commandKind, PayloadCompacted = compacted, RewardEvidence = rewardEvidence,
                BeforeProgressRevision = compacted ? null : integrity.Progress?.BeforeRevision,
                AfterProgressRevision = compacted ? null : integrity.Progress?.AfterRevision,
                OtherProgressRevisions = compacted ? null : integrity.Progress?.OtherRoles,
                LedgerLegEvidence = evidence, RetainedProgress = compacted ? integrity.Progress : null
            });
            return integrity;
        }

        private EconomyLegEvidence ReadLegEvidence(SqliteDataReader row, long seq, string op, int claimed)
        {
            var evidence = EconomyLegEvidenceRead.Read(row, 16, claimed, seq <= prunedSeq);
            if (evidence == EconomyLegEvidence.Invalid)
                issues.Add(new(EconomyIssueKind.Corruption, "receipt/" + op,
                    "Ledger leg count, numbering or pruning attestation contradicts the retained evidence."));
            if (seq > fromExclusive)
            {
                _prunedInWindow |= evidence == EconomyLegEvidence.Pruned;
                _legacyUnavailableInWindow |= evidence == EconomyLegEvidence.LegacyUnavailable;
            }
            return evidence;
        }

        private (EconomyRewardEvidence? Reward, ProgressRevision[] Revisions) ValidateReceiptPayload(
            SqliteDataReader row, long seq, string op, string source, string commandKind,
            bool isEvent, bool family, bool economic, bool escrow, bool compareLegs)
        {
            try
            {
                object?[] typedChildren = escrow
                    ? EscrowEconomyReceiptCodec.Decode((byte[])row.GetValue(11))
                    : EconomyTransactionPlan.DecodeChildReceipts((byte[])row.GetValue(11));
                if (isEvent) return (null, ValidateEventReceipt(row, op, source, typedChildren, compareLegs));
                if (escrow) return (null, ValidateEscrowReceipt(row, op, source, commandKind, typedChildren, compareLegs));
                if (!economic) return (null, ValidateEnvelopeReceipt(row, op, source, commandKind, typedChildren, compareLegs));
                ValidateEconomicChildren(commandKind, family, typedChildren);
                var (reward, before, after) = ValidateEconomicReceipt(row, seq, op, source, commandKind, typedChildren, compareLegs);
                return (reward, before is long start && after is long end ? [new(row.GetInt64(6), start, end)] : []);
            }
            catch (Exception error) when (InvalidEvidence(error))
            {
                issues.Add(new(EconomyIssueKind.Corruption, "receipt/" + op, "Invalid typed child result or revision evidence: " + error.Message));
                return (null, []);
            }
        }

        private ProgressRevision[] ValidateEventReceipt(SqliteDataReader row, string op, string source, object?[] typedChildren, bool compareLegs)
        {
            if (typedChildren.Length == 0) throw new InvalidDataException("Event has no typed children.");
            var revisions = EventEconomyEvidence.ValidateRevisions(row.GetString(12), row.GetString(13), row.GetInt64(6));
            var intent = EventEconomyEvidence.ReadIntent(catalog ?? throw new InvalidDataException("Missing event denomination catalog."), (byte[])row.GetValue(15), row.GetString(9),
                op, row.GetString(5), row.GetInt64(6), row.GetString(7), row.GetString(8), source,
                row.GetInt64(14), (byte[])row.GetValue(10));
            if (!compareLegs) return revisions;
            _eventIntents.Add(op, intent);
            foreach (var quantity in intent.Costs)
                _intentAmounts[(op, quantity.Asset, true)] = _intentAmounts.GetValueOrDefault((op, quantity.Asset, true)) + quantity.Quantity;
            foreach (var quantity in intent.Goods)
                _intentAmounts[(op, quantity.Asset, false)] = _intentAmounts.GetValueOrDefault((op, quantity.Asset, false)) + quantity.Quantity;
            return revisions;
        }

        private ProgressRevision[] ValidateEscrowReceipt(SqliteDataReader row, string op, string source, string commandKind, object?[] typedChildren, bool compareLegs)
        {
            if (!((byte[])row.GetValue(10)).AsSpan().SequenceEqual((byte[])row.GetValue(11)))
                throw new InvalidDataException("E03 outcome differs from typed children.");
            var staged = ValidateEscrowIntentPayload((byte[])row.GetValue(15), row.GetString(9),
                op, row.GetString(5), row.GetInt64(6), commandKind, row.GetString(8), source, row.GetInt64(14));
            var revisions = ValidateEscrowRevisions(row.GetString(12), row.GetString(13), staged.ChildRoleWrites, typedChildren);
            if (!compareLegs) return revisions;
            _escrowTransfers.Add(op, staged.TransferReason);
            _escrowAuthorizations.Add(op, staged.Changes);
            _escrowRealizations.Add(op, staged.Realizations);
            foreach (var change in staged.Changes)
            {
                var key = (op, change.Asset, change.Kind == EconomyLegKind.Sink, change.Reason);
                _escrowReasons[key] = _escrowReasons.GetValueOrDefault(key) + change.Quantity;
            }
            return revisions;
        }

        private ProgressRevision[] ValidateEnvelopeReceipt(SqliteDataReader row, string op, string source, string commandKind, object?[] typedChildren, bool compareLegs)
        {
            if (typedChildren.Length == 0) throw new InvalidDataException("E05d receipt has no typed children.");
            var revisions = ValidateEnvelopeRevisions(row.GetString(12), row.GetString(13));
            var effects = ValidateEnvelopeIntent((byte[])row.GetValue(15), row.GetString(9),
                op, row.GetString(5), row.GetInt64(6), commandKind, row.GetString(8), source,
                row.GetInt64(14), (byte[])row.GetValue(10), typedChildren);
            if (compareLegs)
                foreach (var effect in effects)
                {
                    var key = (op, effect.Asset, effect.Owner, effect.Compartment, effect.Kind, effect.Reason);
                    _e05Intent[key] = _e05Intent.GetValueOrDefault(key) + effect.Delta;
                }
            foreach (var edge in effects.Where(x => x.Kind == EconomyLegKind.Transfer).GroupBy(x => x.EdgeNumber))
            {
                var pair = edge.ToArray();
                if (edge.Key <= 0 || pair.Length != 2 ||
                    pair.Count(x => x.Delta < 0) != 1 || pair.Count(x => x.Delta > 0) != 1)
                    throw new InvalidDataException("E05d transfer intent lacks one exact counterparty.");
                if (!compareLegs) continue;
                var debit = pair.Single(x => x.Delta < 0);
                var credit = pair.Single(x => x.Delta > 0);
                var key = (op, debit.Asset, debit.Owner, debit.Compartment, debit.Reason,
                    credit.Owner, credit.Compartment, credit.Reason);
                _e05IntentEdges[key] = _e05IntentEdges.GetValueOrDefault(key) - debit.Delta;
            }
            return revisions;
        }

        private static void ValidateEconomicChildren(string commandKind, bool family, object?[] typedChildren)
        {
            if (commandKind == "dungeon-obligation-earn")
            {
                if (typedChildren.Length != 0) throw new InvalidDataException("Earned obligation has child results.");
            }
            else if (family)
            {
                if (typedChildren.Length is < 1 or > 32 || typedChildren[0] is not long[] familyIds ||
                    familyIds.Any(id => id <= 0) || familyIds.Distinct().Count() != familyIds.Length ||
                    typedChildren.Skip(1).Any(value => value is not int number || number != 1))
                    throw new InvalidDataException("Family typed child result shape is invalid.");
            }
            else if (commandKind == "cd13e/daily-reset")
            {
                EconomyTransactionPlan.ValidateChildReceipts(typedChildren, -1, commandKind);
            }
            else
            {
                if (typedChildren.Length < 2 || typedChildren[0] is not long[] ids)
                    throw new InvalidDataException("Economic typed child result shape is invalid.");
                EconomyTransactionPlan.ValidateChildReceipts(typedChildren, ids.Length, commandKind);
            }
        }

        private (EconomyRewardEvidence? Reward, long? Before, long? After) ValidateEconomicReceipt(
            SqliteDataReader row, long seq, string op, string source, string commandKind, object?[] typedChildren, bool compareLegs)
        {
            var outcome = (byte[])row.GetValue(10);
            var parsed = ValidateIntentPayload((byte[])row.GetValue(15), row.GetString(9),
                op, row.GetString(5), row.GetInt64(6), commandKind, row.GetString(8), source,
                row.GetInt64(14), outcome);
            var reset = commandKind == "cd13e/daily-reset" ? DailyResetEvidence.Read(outcome, row.GetString(8)) : null;
            var (beforeProgress, afterProgress) = ValidateRevisions(row.GetString(12), row.GetString(13),
                row.GetInt64(6), commandKind, typedChildren, reset);
            if (commandKind == CharacterFamilyEconomy.StarterKitKind &&
                HistoricalStarterAppraisal.IsOriginalOutcome(outcome))
                _originalStarterKits.Add(op, (long[])typedChildren[0]!);
            bool dungeonReceipt = commandKind is "dungeon-reward" or EconomyMutation.CrfPartyDungeonReward or "dungeon-obligation-earn";
            if (dungeonReceipt && !_obligationSchemaChecked)
            {
                RequireObligationSchema(db, tx);
                _obligationSchemaChecked = true;
            }
            if (commandKind is "dungeon-reward" or EconomyMutation.CrfPartyDungeonReward)
            {
                if ((commandKind == EconomyMutation.CrfPartyDungeonReward) !=
                    source.StartsWith(EconomyMutation.CrfPartyDungeonSource, StringComparison.Ordinal))
                    throw new InvalidDataException("Dungeon delivery command and source kind differ.");
                ValidateDungeonObligation(db, tx, source, row.GetInt64(6), parsed);
            }
            if (commandKind == "dungeon-obligation-earn")
                ValidateEarnedObligation(db, tx, source, row.GetInt64(6), seq, throughInclusive, parsed,
                    (byte[])row.GetValue(15), (byte[])row.GetValue(10));
            if (!compareLegs) return (parsed.RewardEvidence, beforeProgress, afterProgress);
            foreach (var amount in parsed.Amounts)
            {
                var amountKey = (op, amount.Asset, amount.Cost);
                _intentAmounts[amountKey] = _intentAmounts.GetValueOrDefault(amountKey) + amount.Amount;
            }
            return (parsed.RewardEvidence, beforeProgress, afterProgress);
        }

        private void VerifySources()
        {
            using (var orphan = Command(db, tx, """
                SELECT COUNT(*) FROM economy_entry e LEFT JOIN operation_receipt r ON r.operation_id=e.operation_id
                WHERE e.commit_seq<=$through AND (r.operation_id IS NULL OR r.commit_seq!=e.commit_seq)
                """))
            {
                orphan.Parameters.AddWithValue("$through", throughInclusive);
                if ((long)orphan.ExecuteScalar()! != 0)
                    issues.Add(new(EconomyIssueKind.Corruption, "ledger/orphan", "Retained ledger prefix has orphan or wrong-sequence legs."));
            }
            using (var source = Command(db, tx, """
                SELECT s.realm_id,s.source_key,s.operation_id,r.commit_seq
                FROM operation_source s LEFT JOIN operation_receipt r ON r.operation_id=s.operation_id
                ORDER BY s.source_key
                """))
            using (var row = source.ExecuteReader())
                while (row.Read())
                {
                    string key = row.GetString(1), op = row.GetString(2);
                    if (row.GetString(0) != storedRealm || row.IsDBNull(3))
                        issues.Add(new(EconomyIssueKind.Corruption, "source/" + key, "Orphan or foreign realm source claim."));
                    else if (row.GetInt64(3) <= fromExclusive) Prior.Add(new(key, op));
                }
        }

        private void ReadAndValidateEntries(RetentionIntegrity.Receipt? receipt = null)
        {
            string filter = receipt is null ? "commit_seq<=$through" : "operation_id=$op OR commit_seq=$seq";
            using var entry = Command(db, tx, $"""
                SELECT commit_seq,operation_id,leg_no,owner_kind,owner_id,compartment_kind,compartment_key,instance_key,
                    asset_kind,asset_id,asset_epoch,delta,reason_code,leg_kind,edge_no,before_fingerprint,after_fingerprint,
                    source_key,counterparty_owner_kind,counterparty_owner_id,counterparty_compartment_kind,
                    counterparty_compartment_key,counterparty_instance_key,recorded_utc_ms,effective_utc_ms
                    FROM economy_entry WHERE {filter} ORDER BY commit_seq,leg_no
                """);
            if (receipt is null) entry.Parameters.AddWithValue("$through", throughInclusive);
            else
            {
                entry.Parameters.AddWithValue("$op", receipt.Operation);
                entry.Parameters.AddWithValue("$seq", receipt.Sequence);
            }
            using var row = entry.ExecuteReader();
            while (row.Read()) ProcessEntryRow(row);
        }

        private void ProcessEntryRow(SqliteDataReader row)
        {
            long seq = row.GetInt64(0);
            string op = row.GetString(1), source = row.GetString(17);
            var asset = new EconomyAsset((EconomyAssetKind)row.GetInt32(8), row.GetInt64(9), row.GetString(10));
            var location = new EconomyLocation(new((EconomyOwnerKind)row.GetInt32(3), row.GetString(4)),
                (EconomyCompartment)row.GetInt32(5), row.GetString(6), row.GetString(7));
            var counterparty = ReadCounterparty(row, op);
            var leg = new EconomyLeg(seq, op, row.GetInt32(2), (EconomyLegKind)row.GetInt32(13),
                (EconomyReason)row.GetInt32(12), asset, location, row.GetInt64(11), row.GetInt32(14),
                Counterparty: counterparty,
                BeforeFingerprint: row.IsDBNull(15) ? null : row.GetString(15),
                AfterFingerprint: row.IsDBNull(16) ? null : row.GetString(16), SourceKey: source);
            TrackHistoricalStarterGrant(leg);
            if (_escrowTransfers.ContainsKey(op))
            {
                if (!_escrowAllLegs.TryGetValue(op, out var economicLegs))
                    _escrowAllLegs.Add(op, economicLegs = []);
                economicLegs.Add(leg);
            }
            bool isEvent = _eventIntents.TryGetValue(op, out var eventIntent);
            if (isEvent)
            {
                var ownerKey = (op, location.Owner, asset);
                _eventOwnerAmounts[ownerKey] = _eventOwnerAmounts.GetValueOrDefault(ownerKey) + leg.Delta;
            }
            if (leg.Kind == EconomyLegKind.Transfer) _allTransferLegs.Add(leg);
            if (seq > fromExclusive) Legs.Add(leg);
            _commands.TryGetValue(op, out string? command);
            bool economic = Economic(command ?? "");
            bool escrow = EscrowEconomyIntent.IsKind(command ?? "");
            bool compacted = CompactedOps.Contains(op);
            if (!compacted) AccumulateEntryTotals(op, asset, leg, command, economic, escrow, isEvent);
            string legKey = "leg/" + op + "/" + leg.LegNumber;
            EconomyExactnessChecker.ValidateIdentity(asset, location, legKey, issues);
            ValidateDenomination(asset, command?.StartsWith("event/", StringComparison.Ordinal) == true, legKey);
            if (leg.Kind != EconomyLegKind.Transfer && counterparty is not null)
                issues.Add(new(EconomyIssueKind.Corruption, legKey, "Non-transfer leg has a transfer counterpart."));
            ValidateEntryReason(seq, op, asset, leg, command, economic, escrow, eventIntent, compacted);
            ValidateMailPosting(leg, legKey);
            if (_allReceipts.TryGetValue(seq, out var receipt) &&
                (receipt.Recorded != row.GetInt64(23) || receipt.Effective != row.GetInt64(24)))
                issues.Add(new(EconomyIssueKind.Corruption, legKey, "Leg timestamps differ from the receipt."));
            ValidateEntryFingerprintsAndLocation(seq, op, source, asset, location, leg, command, economic, escrow);
            if (!compacted && !economic && !isEvent && !escrow && _allReceipts.ContainsKey(seq))
            {
                var key = (op, asset, location.Owner, location.Compartment, leg.Kind, leg.Reason);
                _e05Ledger[key] = _e05Ledger.GetValueOrDefault(key) + leg.Delta;
            }
        }

        private EconomyLocation? ReadCounterparty(SqliteDataReader row, string operation)
        {
            int present = 0;
            for (int column = 18; column <= 22; column++)
                if (!row.IsDBNull(column)) present++;
            if (present == 0) return null; // legacy transfers only have the edge number
            if (present == 5)
                return new(new((EconomyOwnerKind)row.GetInt32(18), row.GetString(19)),
                    (EconomyCompartment)row.GetInt32(20), row.GetString(21), row.GetString(22));
            issues.Add(new(EconomyIssueKind.Corruption, "leg/" + operation + "/" + row.GetInt32(2),
                "Persisted transfer counterpart is incomplete."));
            return null;
        }

        private void TrackHistoricalStarterGrant(EconomyLeg leg)
        {
            if (!HistoricalStarterAppraisal.IsStarterEquipment(leg.Asset)) return;
            var key = (leg.Asset, leg.Location);
            if (_originalStarterKits.TryGetValue(leg.OperationId, out var guids) &&
                long.TryParse(leg.Location.Instance, NumberStyles.None, CultureInfo.InvariantCulture, out long guid) &&
                guids.Contains(guid) &&
                leg is { Kind: EconomyLegKind.Source, Reason: EconomyReason.StarterGrant, Delta: 1, BeforeFingerprint: null } &&
                leg.AfterFingerprint == HistoricalStarterAppraisal.Before)
                HistoricalStarterGrants.TryAdd(key, new(leg.OperationId, leg.Asset, leg.Location));
            else if (leg.CommitSequence <= fromExclusive)
                HistoricalStarterGrants.Remove(key);
        }

        private void AccumulateEntryTotals(string op, EconomyAsset asset, EconomyLeg leg, string? command,
            bool economic, bool escrow, bool isEvent)
        {
            if (escrow && leg.Kind is EconomyLegKind.Sink or EconomyLegKind.Source)
            {
                BigInteger amount = leg.Kind == EconomyLegKind.Sink ? -(BigInteger)leg.Delta : leg.Delta;
                var reasonKey = (op, asset, leg.Kind == EconomyLegKind.Sink, leg.Reason);
                _escrowLedgerReasons[reasonKey] = _escrowLedgerReasons.GetValueOrDefault(reasonKey) + amount;
                if (!_escrowExternalLegs.TryGetValue(op, out var posted))
                    _escrowExternalLegs.Add(op, posted = []);
                posted.Add(leg);
            }
            if ((economic || isEvent) && (leg.Kind is EconomyLegKind.Sink or EconomyLegKind.Source ||
                command is "dungeon-reward" or EconomyMutation.CrfPartyDungeonReward && leg.Kind == EconomyLegKind.Transfer && leg.Delta > 0))
            {
                var amountKey = (op, asset, leg.Kind == EconomyLegKind.Sink);
                _ledgerAmounts[amountKey] = _ledgerAmounts.GetValueOrDefault(amountKey) +
                    (leg.Kind == EconomyLegKind.Sink ? -(BigInteger)leg.Delta : leg.Delta);
            }
        }

        private void ValidateDenomination(EconomyAsset asset, bool isEvent, string key)
        {
            bool knownAsset = asset.Kind switch
            {
                EconomyAssetKind.GuildResource => asset.Id is >= 1 and <= 5 && asset.Epoch.Length == 0,
                EconomyAssetKind.EventResource => asset.Id == EconomyDenominations.EscortGoods && asset.Epoch.Length != 0,
                _ => catalog is null || catalog.TryAsset(asset.Id, out var classified) && classified == asset
            };
            if (!knownAsset && !(isEvent && EventEconomyMutation.ValidAsset(asset)))
                issues.Add(new(EconomyIssueKind.Coverage, key, "Ledger denomination is not catalogued."));
        }

        private void ValidateEntryReason(long seq, string op, EconomyAsset asset, EconomyLeg leg, string? command,
            bool economic, bool escrow, EventEconomyMutation? eventIntent, bool compacted)
        {
            bool family = _allReceipts.TryGetValue(seq, out var receiptOwner) &&
                (EconomyMutation.IsFamilyKind(receiptOwner.Kind) || EconomyMutation.IsProgressionKind(receiptOwner.Kind));
            if (eventIntent is not null)
            {
                if (!EconomyReasonCatalog.Allows(leg.Reason, leg.Kind) ||
                    !(leg.Kind switch
                    {
                        EconomyLegKind.Source => leg.Delta > 0 && leg.EdgeNumber == 0 && leg.Reason == eventIntent.SourceReason,
                        EconomyLegKind.Sink => leg.Delta < 0 && leg.EdgeNumber == 0 && leg.Reason == eventIntent.SinkReason,
                        EconomyLegKind.Transfer => leg.Delta != 0 && leg.EdgeNumber > 0 && leg.Reason == eventIntent.TransferReason,
                        EconomyLegKind.Metadata => leg.Delta == 0 && leg.EdgeNumber == 0 &&
                            leg.Reason == EconomyReason.ItemMetadata && asset.Kind == EconomyAssetKind.Item &&
                            leg.BeforeFingerprint != leg.AfterFingerprint,
                        _ => false
                    }))
                    issues.Add(new(EconomyIssueKind.Corruption, "leg/" + op + "/" + leg.LegNumber,
                        "Illegal event reason, kind, edge or delta."));
            }
            else if (escrow && !compacted)
            {
                bool legal = _escrowTransfers.TryGetValue(op, out var escrowTransfer) &&
                    HasCanonicalLegSign(leg) &&
                    leg.Kind switch
                    {
                        EconomyLegKind.Source or EconomyLegKind.Sink => _escrowReasons.ContainsKey(
                            (op, asset, leg.Kind == EconomyLegKind.Sink, leg.Reason)),
                        EconomyLegKind.Transfer => leg.Reason == escrowTransfer,
                        EconomyLegKind.Metadata => leg.Reason == EconomyReason.ItemMetadata &&
                            asset.Kind == EconomyAssetKind.Item && leg.BeforeFingerprint != leg.AfterFingerprint,
                        _ => false
                    };
                if (!legal)
                    issues.Add(new(EconomyIssueKind.Corruption, "leg/" + op + "/" + leg.LegNumber,
                        "Illegal E03 reason, kind, edge or delta."));
            }
            else if (family)
            {
                string familyName = receiptOwner.Kind[6..].Split('-')[0];
                var reasons = EconomyMutation.IsProgressionKind(receiptOwner.Kind)
                    ? ProgressionEconomyTransactionPlan.Reasons(receiptOwner.Kind)
                    : FamilyReasons(familyName, receiptOwner.Kind);
                bool legal = HasCanonicalLegSign(leg) &&
                    leg.Kind switch
                    {
                        EconomyLegKind.Source => leg.Reason == reasons.Goods,
                        EconomyLegKind.Sink => leg.Reason == reasons.Cost,
                        EconomyLegKind.Transfer => leg.Reason == EconomyReason.InventoryRelocation,
                        EconomyLegKind.Metadata => leg.Reason == EconomyReason.ItemMetadata &&
                            asset.Kind == EconomyAssetKind.Item && leg.BeforeFingerprint != leg.AfterFingerprint,
                        _ => false
                    };
                if (!legal)
                    issues.Add(new(EconomyIssueKind.Corruption, "leg/" + op + "/" + leg.LegNumber,
                        "Illegal command reason, kind, edge or delta."));
            }
            else if (economic)
            {
                var expectedReason = ExpectedEconomicReason(command, leg.Kind);
                if (!EconomyReasonCatalog.Allows(leg.Reason, leg.Kind) ||
                    leg.Kind == EconomyLegKind.Source && leg.Delta <= 0 ||
                    leg.Kind == EconomyLegKind.Sink && leg.Delta >= 0 ||
                    leg.Reason != expectedReason ||
                    leg.Kind is not (EconomyLegKind.Source or EconomyLegKind.Sink or EconomyLegKind.Transfer))
                    issues.Add(new(EconomyIssueKind.Corruption, "leg/" + op + "/" + leg.LegNumber, "Illegal economic reason, kind or delta."));
            }
            else if (!HasCanonicalLegSign(leg))
                issues.Add(new(EconomyIssueKind.Corruption, "leg/" + op + "/" + leg.LegNumber,
                    "Illegal semantic reason, kind or delta."));
        }

        private static bool HasCanonicalLegSign(EconomyLeg leg) =>
            EconomyReasonCatalog.Allows(leg.Reason, leg.Kind) &&
            (leg.Kind == EconomyLegKind.Source && leg.Delta > 0 ||
             leg.Kind == EconomyLegKind.Sink && leg.Delta < 0 ||
             leg.Kind == EconomyLegKind.Transfer && leg.Delta != 0 && leg.EdgeNumber > 0 ||
             leg.Kind == EconomyLegKind.Metadata && leg.Delta == 0 && leg.EdgeNumber == 0);

        private static EconomyReason ExpectedEconomicReason(string? command, EconomyLegKind kind) => command switch
        {
            "monster-kill" when kind == EconomyLegKind.Source => EconomyReason.MonsterDrop,
            "gather-yield" when kind == EconomyLegKind.Source => EconomyReason.GatherYield,
            "gather-yield" when kind == EconomyLegKind.Sink => EconomyReason.LifeCost,
            "tower-reward" or EconomyMutation.CrfEncounterReward or EconomyMutation.CrfDungeonReward when kind == EconomyLegKind.Source => EconomyReason.ActivityReward,
            "dungeon-obligation-earn" when kind == EconomyLegKind.Source => EconomyReason.ActivityReward,
            "dungeon-reward" or EconomyMutation.CrfPartyDungeonReward when kind == EconomyLegKind.Transfer => EconomyReason.DungeonRewardDelivery,
            "world-revive" when kind == EconomyLegKind.Sink => EconomyReason.ItemUse,
            EconomyMutation.CrfQuestDelivery when kind == EconomyLegKind.Sink => EconomyReason.ItemUse,
            "npc-shop-buy" when kind == EconomyLegKind.Source => EconomyReason.NpcShopGoods,
            "npc-shop-buy" when kind == EconomyLegKind.Sink => EconomyReason.NpcShopPayment,
            "cd13e/tower-milestone" when kind == EconomyLegKind.Source => EconomyReason.ActivityReward,
            "cd13e/tower-milestone" when kind == EconomyLegKind.Sink => EconomyReason.ItemUse,
            "cd13e/grant" when kind == EconomyLegKind.Source => EconomyReason.OwnedGrant,
            "cd13e/gm-grant" when kind == EconomyLegKind.Source => EconomyReason.GmGrant,
            "cd13e/quest-award" or EconomyMutation.CrfQuestTurnIn when kind == EconomyLegKind.Source => EconomyReason.QuestReward,
            "cd13e/quest-award" when kind == EconomyLegKind.Sink => EconomyReason.OwnedAwardCost,
            "cd13e/achievement-award" when kind == EconomyLegKind.Source => EconomyReason.AchievementReward,
            "cd13e/achievement-award" when kind == EconomyLegKind.Sink => EconomyReason.OwnedAwardCost,
            "cd13e/advguild-award" when kind == EconomyLegKind.Source => EconomyReason.AdventureGroupReward,
            "cd13e/advguild-award" when kind == EconomyLegKind.Sink => EconomyReason.OwnedAwardCost,
            "cd13e/monsterhunt-award" when kind == EconomyLegKind.Source => EconomyReason.MonsterHuntReward,
            "cd13e/monsterhunt-award" when kind == EconomyLegKind.Sink => EconomyReason.OwnedAwardCost,
            "cd13e/guild-award" when kind == EconomyLegKind.Source => EconomyReason.GuildReward,
            "cd13e/guild-award" when kind == EconomyLegKind.Sink => EconomyReason.OwnedAwardCost,
            "cd13e/growthclass-award" when kind == EconomyLegKind.Source => EconomyReason.GrowthClassReward,
            "cd13e/growthclass-award" when kind == EconomyLegKind.Sink => EconomyReason.OwnedAwardCost,
            "cd13e/library-award" when kind == EconomyLegKind.Source => EconomyReason.LibraryReward,
            "cd13e/library-award" when kind == EconomyLegKind.Sink => EconomyReason.OwnedAwardCost,
            "cd13e/firstheart-award" when kind == EconomyLegKind.Source => EconomyReason.FirstHeartReward,
            "cd13e/firstheart-award" when kind == EconomyLegKind.Sink => EconomyReason.OwnedAwardCost,
            "cd13e/daily-stage" when kind == EconomyLegKind.Source => EconomyReason.DailyReward,
            "cd13e/daily-stage" when kind == EconomyLegKind.Sink => EconomyReason.OwnedAwardCost,
            "cd13e/journey-victory" when kind == EconomyLegKind.Source => EconomyReason.ActivityReward,
            "cd13e/journey-victory" when kind == EconomyLegKind.Sink => EconomyReason.OwnedAwardCost,
            "cd13e/daily-reset" when kind == EconomyLegKind.Sink => EconomyReason.DailyReset,
            _ => EconomyReason.Unknown
        };

        private void ValidateEntryFingerprintsAndLocation(long seq, string op, string source, EconomyAsset asset,
            EconomyLocation location, EconomyLeg leg, string? command, bool economic, bool escrow)
        {
            if (asset.Kind == EconomyAssetKind.Item &&
                (leg.Delta < 0 && string.IsNullOrEmpty(leg.BeforeFingerprint) ||
                 leg.Delta > 0 && string.IsNullOrEmpty(leg.AfterFingerprint) ||
                 leg.Kind == EconomyLegKind.Metadata &&
                    (string.IsNullOrEmpty(leg.BeforeFingerprint) || string.IsNullOrEmpty(leg.AfterFingerprint))))
                issues.Add(new(EconomyIssueKind.Coverage, "leg/" + op + "/" + leg.LegNumber,
                    "Item leg lacks before/after fingerprint evidence."));
            if (asset.Kind == EconomyAssetKind.Item &&
                (!ValidFingerprint(leg.BeforeFingerprint) || !ValidFingerprint(leg.AfterFingerprint)) ||
                economic && location.Compartment == EconomyCompartment.Pending &&
                    (command is not ("dungeon-obligation-earn" or "dungeon-reward" or EconomyMutation.CrfPartyDungeonReward) ||
                     !location.Key.StartsWith("dungeon/", StringComparison.Ordinal) ||
                     location.Instance.Length != 0) ||
                (!economic || location.Compartment != EconomyCompartment.Pending) &&
                asset.Kind == EconomyAssetKind.Currency &&
                (leg.BeforeFingerprint is not null || leg.AfterFingerprint is not null))
                issues.Add(new(EconomyIssueKind.Corruption, "leg/" + op + "/" + leg.LegNumber,
                    "Noncanonical item fingerprint or currency fingerprint evidence."));
            if (!_allReceipts.TryGetValue(seq, out var owner) || owner.Operation != op || owner.Source != source)
                issues.Add(new(EconomyIssueKind.Corruption, "leg/" + op + "/" + leg.LegNumber, "Leg is not linked to matching receipt/source."));
            else if (command == "cd13c/season-reissue" && location.Compartment == EconomyCompartment.Mail)
            {
                if (location.Owner.Kind != EconomyOwnerKind.Role || location.Owner.Id != owner.Actor.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                    !location.Key.StartsWith($"role/{owner.Actor}/mailbox/", StringComparison.Ordinal) ||
                    leg.Kind != EconomyLegKind.Source || leg.Reason != EconomyReason.SeasonGoods || leg.Delta <= 0)
                    issues.Add(new(EconomyIssueKind.Corruption, "leg/" + op + "/" + leg.LegNumber,
                        "Season reissue leg is not a source to its actor's mailbox."));
            }
            else if (economic && (location.Owner.Kind != EconomyOwnerKind.Role ||
                location.Owner.Id != owner.Actor.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                location.Compartment != EconomyCompartment.Pending && asset.Kind == EconomyAssetKind.Currency &&
                    (location.Compartment != EconomyCompartment.Currency || location.Instance.Length != 0 ||
                     location.Key != $"role/{owner.Actor}/currency/{asset.Id}") ||
                location.Compartment != EconomyCompartment.Pending && asset.Kind == EconomyAssetKind.Item &&
                    (location.Compartment != EconomyCompartment.Inventory ||
                     !long.TryParse(location.Instance, out long instance) || instance <= 0 ||
                     !location.Key.StartsWith("item/" + location.Instance + "/pack-", StringComparison.Ordinal))))
                issues.Add(new(EconomyIssueKind.Corruption, "leg/" + op + "/" + leg.LegNumber,
                    "Leg has a foreign actor or noncanonical holding location."));
            if (escrow && (location.Owner.Id.Length == 0 || location.Key.Length == 0 ||
                location.Compartment is < EconomyCompartment.Inventory or > EconomyCompartment.Recovery))
                issues.Add(new(EconomyIssueKind.Corruption, "leg/" + op + "/" + leg.LegNumber,
                    "E03 leg has a noncanonical holding location."));
        }

        private void ValidateEventBeneficiaries()
        {
            foreach (var (operation, intent) in _eventIntents)
            {
                var expectedOwners = intent.OwnerDeltas.GroupBy(d => (d.Owner, d.Asset)).ToDictionary(g => g.Key,
                    g => g.Aggregate(BigInteger.Zero, (sum, d) => sum + d.Delta));
                var actualOwners = _eventOwnerAmounts.Where(p => p.Key.Operation == operation)
                    .ToDictionary(p => (p.Key.Owner, p.Key.Asset), p => p.Value);
                foreach (var key in expectedOwners.Keys.Concat(actualOwners.Keys).Distinct())
                    if (expectedOwners.GetValueOrDefault(key) != actualOwners.GetValueOrDefault(key))
                        issues.Add(new(EconomyIssueKind.Corruption, "event/beneficiary/" + operation, "Event legs changed the frozen recipient or amount."));
            }
        }

        private void PairTransfers()
        {
            var transferIndexes = new Dictionary<(string OperationId, int EdgeNumber), List<int>>();
            for (int i = 0; i < Legs.Count; i++)
                if (Legs[i].Kind == EconomyLegKind.Transfer)
                {
                    var key = (Legs[i].OperationId, Legs[i].EdgeNumber);
                    if (!transferIndexes.TryGetValue(key, out var indexes))
                        transferIndexes.Add(key, indexes = []);
                    indexes.Add(i);
                }
            foreach (var edge in _allTransferLegs.GroupBy(x => (x.OperationId, x.EdgeNumber)))
            {
                var pair = edge.ToArray();
                var debits = pair.Where(x => x.Delta < 0).ToArray();
                var credits = pair.Where(x => x.Delta > 0).ToArray();
                if (pair.Length != 2 || debits.Length != 1 || credits.Length != 1 ||
                    debits[0].Asset != credits[0].Asset ||
                    debits[0].Delta != -credits[0].Delta || debits[0].Location == credits[0].Location ||
                    debits[0].Counterparty is { } debitCounterparty && debitCounterparty != credits[0].Location ||
                    credits[0].Counterparty is { } creditCounterparty && creditCounterparty != debits[0].Location ||
                    EscrowEconomyIntent.IsKind(_commands.GetValueOrDefault(edge.Key.OperationId) ?? "") &&
                        debits[0].Asset.Kind == EconomyAssetKind.Item &&
                        (pair[0].Delta >= 0 || debits[0].BeforeFingerprint != credits[0].AfterFingerprint))
                    issues.Add(new(EconomyIssueKind.Corruption, "edge/" + edge.Key.OperationId + "/" + edge.Key.EdgeNumber,
                        "Relocation edge lacks one exact opposite counterparty."));
                else
                {
                    var debit = debits[0];
                    var credit = credits[0];
                    if (!CompactedOps.Contains(debit.OperationId) && _commands.TryGetValue(debit.OperationId, out var kind) &&
                        !Economic(kind) && !kind.StartsWith("event/", StringComparison.Ordinal) && !EscrowEconomyIntent.IsKind(kind))
                    {
                        var key = (debit.OperationId, debit.Asset, debit.Location.Owner, debit.Location.Compartment,
                            debit.Reason, credit.Location.Owner, credit.Location.Compartment, credit.Reason);
                        _e05LedgerEdges[key] = _e05LedgerEdges.GetValueOrDefault(key) - debit.Delta;
                    }
                    if (transferIndexes.TryGetValue(edge.Key, out var indexes))
                        foreach (int i in indexes)
                            Legs[i] = Legs[i] with
                            {
                                Counterparty = Legs[i].LegNumber == debit.LegNumber
                                    ? credit.Location : debit.Location
                            };
                }
            }
        }

        private void ReconcileTotals()
        {
            foreach (var key in _intentAmounts.Keys.Concat(_ledgerAmounts.Keys).Distinct())
                if (_intentAmounts.GetValueOrDefault(key) != _ledgerAmounts.GetValueOrDefault(key))
                    issues.Add(new(EconomyIssueKind.Corruption, "intent/" + key.Operation + "/" + key.Asset,
                        "Semantic cost/goods amount differs from retained sink/source legs."));
            foreach (var key in _escrowReasons.Keys.Concat(_escrowLedgerReasons.Keys).Distinct())
                if (_escrowReasons.GetValueOrDefault(key) != _escrowLedgerReasons.GetValueOrDefault(key))
                    issues.Add(new(EconomyIssueKind.Corruption, "intent/" + key.Operation + "/" + key.Asset,
                        "E03 reason/denomination amount differs from retained external legs."));
            foreach (var (operation, authorizations) in _escrowAuthorizations)
                try
                {
                    if (!MatchEscrowExternal(authorizations, _escrowExternalLegs.GetValueOrDefault(operation) ?? []))
                        issues.Add(new(EconomyIssueKind.Corruption, "intent/" + operation,
                            "E03 external authorization cannot cover the posted owner and compartment locations."));
                }
                catch (OverflowException)
                {
                    issues.Add(new(EconomyIssueKind.Corruption, "intent/" + operation,
                        "E03 external authorization quantity overflowed."));
                }
            foreach (var (operation, realizations) in _escrowRealizations)
                if (!MatchEscrowRealizations(realizations, _escrowAllLegs.GetValueOrDefault(operation) ?? []))
                    issues.Add(new(EconomyIssueKind.Corruption, "intent/" + operation,
                        "E03 mail attachment realization does not match exact transfer and metadata evidence."));
            foreach (var key in _e05Intent.Keys.Concat(_e05Ledger.Keys).Distinct())
                if (_e05Intent.GetValueOrDefault(key) != _e05Ledger.GetValueOrDefault(key))
                    issues.Add(new(EconomyIssueKind.Corruption, "intent/" + key.Operation + "/" + key.Asset,
                        "E05d semantic owner/compartment/reason differs from retained ledger legs."));
            foreach (var key in _e05IntentEdges.Keys.Concat(_e05LedgerEdges.Keys).Distinct())
                if (_e05IntentEdges.GetValueOrDefault(key) != _e05LedgerEdges.GetValueOrDefault(key))
                    issues.Add(new(EconomyIssueKind.Corruption, "intent/transfer/" + key.Operation + "/" + key.Asset,
                        "E05d transfer counterpart differs from semantic authorization."));
        }
    }

    private static bool MatchEscrowExternal(IReadOnlyList<EscrowExternalChange> authorizations,
        IReadOnlyList<EconomyLeg> posted)
    {
        if (posted.Any(x => !EscrowReasonLocation(x))) return false;
        foreach (var family in authorizations.Select(x => (x.Kind, x.Asset, x.Reason))
            .Concat(posted.Select(x => (x.Kind, x.Asset, x.Reason))).Distinct())
        {
            var grants = authorizations.Where(x => (x.Kind, x.Asset, x.Reason) == family)
                .GroupBy(x => (x.Owner, x.Compartment))
                .Select(x => (x.Key.Owner, x.Key.Compartment,
                    Amount: x.Aggregate(0L, (sum, value) => checked(sum + value.Quantity)))).ToArray();
            var locations = posted.Where(x => (x.Kind, x.Asset, x.Reason) == family)
                .GroupBy(x => (x.Location.Owner, x.Location.Compartment))
                .Select(x => (x.Key.Owner, x.Key.Compartment,
                    Amount: x.Aggregate(0L, (sum, value) => checked(sum + Math.Abs(value.Delta))))).ToArray();
            long authorized = grants.Aggregate(0L, (sum, x) => checked(sum + x.Amount));
            long observed = locations.Aggregate(0L, (sum, x) => checked(sum + x.Amount));
            if (authorized != observed) return false;
            int source = 0, firstGrant = 1, firstLocation = firstGrant + grants.Length;
            int sink = firstLocation + locations.Length;
            var flow = new EscrowAuthorizationFlow(sink + 1);
            for (int i = 0; i < grants.Length; i++)
            {
                flow.Add(source, firstGrant + i, grants[i].Amount);
                for (int j = 0; j < locations.Length; j++)
                    if ((grants[i].Owner is null || grants[i].Owner == locations[j].Owner) &&
                        (grants[i].Compartment is null || grants[i].Compartment == locations[j].Compartment))
                        flow.Add(firstGrant + i, firstLocation + j, Math.Min(grants[i].Amount, locations[j].Amount));
            }
            for (int j = 0; j < locations.Length; j++)
                flow.Add(firstLocation + j, sink, locations[j].Amount);
            if (flow.MaxFlow(source, sink) != authorized) return false;
        }
        return true;
    }

    private static bool EscrowReasonLocation(EconomyLeg leg) => leg.Reason switch
    {
        EconomyReason.MailExpiry => leg.Location.Compartment is EconomyCompartment.Mail or EconomyCompartment.LegacyMail,
        EconomyReason.SystemRetire or EconomyReason.SystemRestock =>
            leg.Location.Compartment == EconomyCompartment.Stall && leg.Location.Owner.Kind == EconomyOwnerKind.System,
        EconomyReason.GuildMarketCapDiscard =>
            leg.Location.Compartment is EconomyCompartment.GuildMarket or EconomyCompartment.Recovery,
        _ => true
    };

    private static bool MatchEscrowRealizations(IReadOnlyList<EscrowMailRealization> realizations,
        IReadOnlyList<EconomyLeg> ledger)
    {
        foreach (var realization in realizations)
        {
            string fingerprint = realization.AbstractFingerprint;
            var debits = ledger.Where(x => x.Kind == EconomyLegKind.Transfer && x.Delta < 0 &&
                x.Asset == realization.Asset && x.Location == realization.SourceLocation).ToArray();
            if (debits.Aggregate(BigInteger.Zero, (sum, x) => sum - x.Delta) != realization.Quantity ||
                debits.Any(x => x.BeforeFingerprint != fingerprint)) return false;
            foreach (var debit in debits)
            {
                var credits = ledger.Where(x => x.Kind == EconomyLegKind.Transfer && x.Delta > 0 &&
                    x.EdgeNumber == debit.EdgeNumber).ToArray();
                if (credits.Length != 1) return false;
                var credit = credits[0];
                if (credit.Delta != -debit.Delta || credit.Asset != realization.Asset ||
                    credit.Location.Owner != realization.SourceLocation.Owner ||
                    credit.Location.Compartment != EconomyCompartment.Inventory ||
                    credit.AfterFingerprint != fingerprint) return false;
                var metadata = ledger.Where(x => x.Kind == EconomyLegKind.Metadata &&
                    x.Asset == realization.Asset && x.Location == credit.Location).ToArray();
                if (metadata.Length > 1 || metadata.Length == 1 &&
                    (metadata[0].BeforeFingerprint != fingerprint ||
                     metadata[0].AfterFingerprint == fingerprint || metadata[0].Delta != 0)) return false;
            }
        }
        return true;
    }

    private sealed class EscrowAuthorizationFlow(int nodes)
    {
        private sealed class Edge(int target, int reverse, long capacity)
        {
            internal int Target = target, Reverse = reverse;
            internal long Capacity = capacity;
        }
        private readonly List<Edge>[] _graph = [.. Enumerable.Range(0, nodes).Select(_ => new List<Edge>())];

        internal void Add(int from, int to, long capacity)
        {
            if (capacity <= 0) return;
            _graph[from].Add(new Edge(to, _graph[to].Count, capacity));
            _graph[to].Add(new Edge(from, _graph[from].Count - 1, 0));
        }

        internal long MaxFlow(int source, int sink)
        {
            long total = 0;
            var previous = new (int Node, int Edge)[_graph.Length];
            while (true)
            {
                Array.Fill(previous, (-1, -1));
                var queue = new Queue<int>();
                queue.Enqueue(source);
                previous[source] = (source, -1);
                while (queue.Count != 0 && previous[sink].Node < 0)
                {
                    int from = queue.Dequeue();
                    for (int i = 0; i < _graph[from].Count; i++)
                    {
                        var edge = _graph[from][i];
                        if (edge.Capacity <= 0 || previous[edge.Target].Node >= 0) continue;
                        previous[edge.Target] = (from, i);
                        queue.Enqueue(edge.Target);
                    }
                }
                if (previous[sink].Node < 0) return total;
                long amount = long.MaxValue;
                for (int node = sink; node != source; node = previous[node].Node)
                {
                    var (from, index) = previous[node];
                    amount = Math.Min(amount, _graph[from][index].Capacity);
                }
                for (int node = sink; node != source; node = previous[node].Node)
                {
                    var (from, index) = previous[node];
                    var edge = _graph[from][index];
                    edge.Capacity -= amount;
                    _graph[node][edge.Reverse].Capacity = checked(_graph[node][edge.Reverse].Capacity + amount);
                }
                total = checked(total + amount);
            }
        }
    }

    private static EconomyLedgerWindow Empty(string realmId, EconomyCatalog catalog, long from, long through,
        IReadOnlyList<EconomyIssue> issues) =>
        new(realmId, catalog.Version, EconomySnapshotReader.CoverageVersion, from, through, false, [], [], [], issues,
            EconomySnapshotReader.UncoveredFamilies);

    private static (EconomyReason Cost, EconomyReason Goods) FamilyReasons(string family, string command) =>
        CharacterFamilyEconomy.IsKind(command) ? CharacterFamilyEconomy.Reasons(command) : family switch
        {
            "pet" => (EconomyReason.PetCost,
                command == "cd13b/pet-rebirth" ? EconomyReason.PetRefund : EconomyReason.PetGoods),
            "mount" => (EconomyReason.MountCost, EconomyReason.MountGoods),
            "wardrobe" => (EconomyReason.WardrobeCost, EconomyReason.WardrobeGoods),
            "totem" => (EconomyReason.TotemCost,
                command == "cd13b/totem-upgrade" ? EconomyReason.TotemRefund : EconomyReason.TotemGoods),
            "emblem" => (EconomyReason.EmblemCost, EconomyReason.EmblemGoods),
            "genre" => (EconomyReason.GenreCost, EconomyReason.GenreGoods),
            "valhalla" => (EconomyReason.ValhallaCost, EconomyReason.ValhallaCost),
            "paragon" => (EconomyReason.ParagonCost, EconomyReason.ParagonGoods),
            _ => throw new InvalidDataException("Unknown family reason namespace.")
        };

    private static ProgressRevision[] ValidateEscrowRevisions(string beforeJson, string afterJson,
        EscrowRolePart[][]? childRoleWrites = null, object?[]? childReceipts = null)
    {
        if (childRoleWrites?.Length != childReceipts?.Length)
            throw new InvalidDataException("E03 child write declarations differ from typed receipt count.");
        var expectedParts = childRoleWrites?.SelectMany(x => x).Distinct()
            .GroupBy(x => x.RoleId)
            .ToDictionary(group => group.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                group => group.Select(x => x.Part).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var mutated = childRoleWrites?.SelectMany((parts, index) =>
            childReceipts?[index] is false or 0 or 0L ? [] : parts).ToHashSet();
        using var before = JsonDocument.Parse(beforeJson);
        using var after = JsonDocument.Parse(afterJson);
        var prior = before.RootElement.EnumerateObject().ToDictionary(x => x.Name, x => x.Value);
        var next = after.RootElement.EnumerateObject().ToDictionary(x => x.Name, x => x.Value);
        if (prior.Count != next.Count || expectedParts is not null && prior.Count != expectedParts.Count)
            throw new InvalidDataException("E03 role vector count differs from declared child writes.");
        var progress = new List<ProgressRevision>();
        foreach (var (id, old) in prior)
        {
            long role = old.GetProperty("roleId").GetInt64();
            if (!next.TryGetValue(id, out var updated) || role <= 0 ||
                role.ToString(CultureInfo.InvariantCulture) != id || role != updated.GetProperty("roleId").GetInt64() ||
                old.GetProperty("epoch").GetInt64() <= 0 ||
                old.GetProperty("epoch").GetInt64() != updated.GetProperty("epoch").GetInt64() ||
                old.GetProperty("deleted").GetBoolean() || updated.GetProperty("deleted").GetBoolean())
                throw new InvalidDataException("Invalid E03 role vector identity.");
            var oldParts = old.GetProperty("parts").EnumerateObject()
                .ToDictionary(x => x.Name, x => x.Value.GetInt64(), StringComparer.Ordinal);
            var newParts = updated.GetProperty("parts").EnumerateObject()
                .ToDictionary(x => x.Name, x => x.Value.GetInt64(), StringComparer.Ordinal);
            if (expectedParts is not null && (!expectedParts.TryGetValue(id, out var parts) || !parts.SetEquals(oldParts.Keys)) ||
                !ConsecutiveRoleParts(oldParts, newParts) ||
                mutated is not null && oldParts.Any(x => newParts[x.Key] - x.Value !=
                    (mutated.Contains(new EscrowRolePart(role, x.Key)) ? 1 : 0)))
                throw new InvalidDataException("E03 role revision advancement differs from typed child mutations.");
            if (oldParts.TryGetValue(RevisionStore.Progress, out long start))
                progress.Add(new(role, start, newParts[RevisionStore.Progress]));
        }
        return [.. progress];
    }

    private static bool ConsecutiveRoleParts(Dictionary<string, long> before, Dictionary<string, long> after) =>
        before.Count == after.Count && before.All(x => x.Value >= 0 && after.TryGetValue(x.Key, out long end) &&
            end >= x.Value && end - x.Value <= 1);

    private static (EconomyReason TransferReason, EscrowExternalChange[] Changes,
        EscrowMailRealization[] Realizations, EscrowRolePart[][] ChildRoleWrites) ValidateEscrowIntentPayload(
        byte[] payload, string hash, string operation, string account, long role, string command,
        string fingerprint, string source, long effective)
    {
        if (payload.Length is < 1 or > 1024 * 1024 ||
            Convert.ToHexString(SHA256.HashData(payload)) != hash || fingerprint != hash)
            throw new InvalidDataException("Invalid E03 intent hash or length.");
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.GetProperty("OperationId").GetString() != operation ||
            root.GetProperty("CommandKind").GetString() != command ||
            root.GetProperty("ActorAccount").GetString() != account ||
            root.GetProperty("ActorRoleId").GetInt64() != role ||
            root.GetProperty("SourceKey").GetString() != source ||
            root.GetProperty("EffectiveUtcMs").GetInt64() != effective || role < 0 ||
            role > 0 && string.IsNullOrWhiteSpace(account))
            throw new InvalidDataException("E03 intent identity differs from receipt.");
        var transfer = (EconomyReason)root.GetProperty("TransferReason").GetInt32();
        if (!EconomyReasonCatalog.Allows(transfer, EconomyLegKind.Transfer))
            throw new InvalidDataException("Unknown E03 transfer reason.");
        var changes = root.GetProperty("Changes").Deserialize<EscrowExternalChange[]>();
        if (changes is null || changes.Length > 8192 || changes.Any(x =>
            x.Quantity <= 0 || x.Asset.Id <= 0 || x.Kind is not (EconomyLegKind.Source or EconomyLegKind.Sink) ||
            !EconomyReasonCatalog.Allows(x.Reason, x.Kind)))
            throw new InvalidDataException("Invalid E03 external authorization.");
        var realizations = root.GetProperty("Realizations").Deserialize<EscrowMailRealization[]>();
        if (realizations is null || realizations.Length > 8192 || realizations.Any(x =>
            x.Asset.Kind != EconomyAssetKind.Item || x.Asset.Id <= 0 || x.Quantity <= 0 || x.RoleId <= 0 ||
            string.IsNullOrWhiteSpace(x.LetterId) || x.LetterId.Length > 128 || x.LetterId.Contains('/') ||
            x.AttachmentIndex < 0 || x.Bind < 0) ||
            realizations.Select(x => x.SourceLocation).Distinct().Count() != realizations.Length)
            throw new InvalidDataException("Invalid E03 mail attachment realization.");
        var evidence = root.GetProperty("Evidence").Deserialize<EscrowEvidence[]>();
        if (evidence is null || evidence.Length > 256 || evidence.Any(x => x.Hash.Length != 64 ||
            x.Bytes < 0 || x.Bytes > 16 * 1024 * 1024 || x.Json is { } json &&
            (Encoding.UTF8.GetByteCount(json) != x.Bytes ||
             Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))) != x.Hash)))
            throw new InvalidDataException("Invalid E03 resolved evidence.");
        var childRoleWrites = root.GetProperty("ChildRoleWrites").Deserialize<EscrowRolePart[][]>();
        if (childRoleWrites is null || childRoleWrites.Length is < 1 or > 16384 ||
            childRoleWrites.Any(parts => parts is null))
            throw new InvalidDataException("Invalid E03 child role-write declarations.");
        foreach (var parts in childRoleWrites)
            for (int i = 0; i < parts.Length; i++)
            {
                var current = parts[i];
                if (current.RoleId <= 0 || string.IsNullOrWhiteSpace(current.Part) || current.Part.Length > 128 ||
                    i > 0 && (parts[i - 1].RoleId > current.RoleId ||
                        parts[i - 1].RoleId == current.RoleId &&
                        StringComparer.Ordinal.Compare(parts[i - 1].Part, current.Part) >= 0))
                    throw new InvalidDataException("Noncanonical E03 child role-write declaration.");
            }
        return (transfer, changes, realizations, childRoleWrites);
    }

    private static (long? BeforeProgress, long? AfterProgress) ValidateRevisions(string beforeJson, string afterJson, long actorRole,
        string commandKind, object?[] childReceipts, DailyResetEvidence? reset)
    {
        using var before = JsonDocument.Parse(beforeJson);
        using var after = JsonDocument.Parse(afterJson);
        var b = before.RootElement; var a = after.RootElement;
        if (b.GetProperty("roleId").GetInt64() != actorRole ||
            b.GetProperty("roleId").GetInt64() != a.GetProperty("roleId").GetInt64() ||
            b.GetProperty("epoch").GetInt64() <= 0 ||
            b.GetProperty("epoch").GetInt64() != a.GetProperty("epoch").GetInt64() ||
            b.GetProperty("deleted").GetBoolean() || a.GetProperty("deleted").GetBoolean())
            throw new InvalidDataException("Role lifecycle identity changed inside purchase receipt.");
        var bParts = b.GetProperty("parts").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetInt64());
        var aParts = a.GetProperty("parts").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetInt64());
        if (EconomyMutation.IsFamilyKind(commandKind) || EconomyMutation.IsProgressionKind(commandKind))
            return ValidateFamilyRevisions(bParts, aParts, commandKind, childReceipts);

        var (required, allowed) = reset == null ? RequiredAndAllowedRevisionParts(commandKind) : DailyResetParts(reset);
        bool library = bParts.ContainsKey("library"), followup = bParts.ContainsKey("task_followup");
        if (reset != null && childReceipts.Length != (reset.Afk == null ? 1 : 2))
            throw new InvalidDataException("Daily reset child/revision shape is incomplete.");
        int expectedChildren = commandKind switch
        {
            "gather-yield" => 5 + (library ? 1 : 0) + (followup ? 1 : 0),
            "dungeon-reward" => 4 + (bParts.ContainsKey("auction_order") ? 1 : 0) +
                (library ? 1 : 0) + (followup ? 1 : 0),
            EconomyMutation.CrfPartyDungeonReward => 3 + (library ? 1 : 0) + (followup ? 1 : 0),
            _ => childReceipts.Length
        };
        bool creditedKill = commandKind == "monster-kill" && childReceipts.Length > 2 &&
            childReceipts[^1] is long[];
        if (required.Except(bParts.Keys).Any() || bParts.Keys.Except(allowed).Any() ||
            commandKind == "monster-kill" && bParts.ContainsKey("life_restrict") && !bParts.ContainsKey("wild_afk") ||
            followup && !library && !(creditedKill && bParts.ContainsKey("tasks")) ||
            (creditedKill && ((long[])childReceipts[^1]!).Contains(actorRole) !=
                (bParts.ContainsKey("tasks") && followup)) ||
            commandKind == "monster-kill" &&
                (!creditedKill || !((long[])childReceipts[^1]!).Contains(actorRole)) && bParts.ContainsKey("tasks") ||
            childReceipts.Length != expectedChildren ||
            aParts.Count != bParts.Count || bParts.Any(x => x.Value < 0 ||
                !aParts.TryGetValue(x.Key, out long next) || next != checked(x.Value +
                    (x.Key == "auction_order" && childReceipts[3] is 0 ? 0 : 1))))
            throw new InvalidDataException("Economic revision vector is incomplete or nonconsecutive.");
        if (commandKind == "monster-kill")
            ValidateKillParticipants(b, a, actorRole, creditedKill ? (long[])childReceipts[^1]! : []);
        return bParts.TryGetValue("progress", out long beforeProgress)
            ? (beforeProgress, aParts["progress"]) : (null, null);
    }

    private static (long? BeforeProgress, long? AfterProgress) ValidateFamilyRevisions(
        Dictionary<string, long> bParts, Dictionary<string, long> aParts, string commandKind, object?[] childReceipts)
    {
        int childCount = childReceipts.Length;
        var familyParts = (EconomyMutation.IsProgressionKind(commandKind)
            ? ProgressionEconomyTransactionPlan.AllowedBlobsForKind(commandKind)
            : FamilyEconomyTransactionPlan.AllowedBlobsForKind(commandKind)).Append("inventory").Append("progress")
            .ToHashSet(StringComparer.Ordinal);
        if (bParts.Count != childCount || !bParts.ContainsKey("inventory") || bParts.Keys.Except(familyParts).Any() ||
            commandKind == CharacterFamilyEconomy.EquipmentMigrationKind && childCount != 1 ||
            commandKind == "cd13b/genre-apply" &&
                (childCount != 11 || bParts.Count != 11 ||
                 new[] { "inventory", "progress", "genre", "stat_plans", "skill_plans", "equip_plans",
                     "card_plans", "totems", "emblems", "pets", "season_talent" }
                    .Any(part => !bParts.ContainsKey(part))) ||
            aParts.Count != bParts.Count || bParts.Any(x => x.Value < 0 ||
                !aParts.TryGetValue(x.Key, out long next) || next != checked(x.Value + 1)))
            throw new InvalidDataException("Receipt revision vector is incomplete or nonconsecutive.");
        return bParts.TryGetValue("progress", out long familyBefore) ? (familyBefore, aParts["progress"]) : (null, null);
    }

    private static (string[] Required, string[] Allowed) DailyResetParts(DailyResetEvidence reset)
    {
        string[] parts = ["progress", .. reset.BlobHashes().Keys];
        return (parts, parts);
    }

    private static (string[] Required, string[] Allowed) RequiredAndAllowedRevisionParts(string commandKind)
    {
        string[] required = commandKind switch
        {
            "npc-shop-buy" => ["inventory", "progress", "shop"],
            "gather-yield" => ["inventory", "progress", "lifejob", "life_restrict", "life_runtime"],
            "dungeon-reward" => ["inventory", "progress", "dungeons"],
            EconomyMutation.CrfPartyDungeonReward => ["inventory", "progress"],
            "tower-reward" => ["inventory", "progress", "tower"],
            EconomyMutation.CrfQuestTurnIn or EconomyMutation.CrfQuestDelivery => ["inventory", "progress", RoleStore.CrfQuestColumn],
            "cd13e/tower-milestone" => ["inventory", "progress", "tower"],
            "cd13e/quest-award" => ["inventory", "progress", "tasks", "task_runtime"],
            "cd13e/achievement-award" => ["inventory", "progress", "achievements"],
            "cd13e/advguild-award" => ["inventory", "progress", "adventure_group"],
            "cd13e/monsterhunt-award" => ["inventory", "progress", "area_concur"],
            "cd13e/guild-award" => ["inventory", "progress", "guild_info"],
            "cd13e/growthclass-award" => ["inventory", "progress", "growth_class"],
            "cd13e/library-award" => ["inventory", "progress", "library"],
            "cd13e/firstheart-award" => ["inventory", "progress", "first_heart"],
            "cd13e/daily-stage" => ["inventory", "progress", "daily"],
            "cd13e/journey-victory" => ["inventory", "progress", "new_activities", "dungeons"],
            "dungeon-obligation-earn" => [],
            _ => ["inventory", "progress"]
        };
        string[] allowed = commandKind switch
        {
            "monster-kill" => ["inventory", "progress", "library", "task_followup", "tower", "tasks", "wild_afk", "area_concur",
                "life_restrict", RoleStore.CrfQuestColumn],
            "gather-yield" or EconomyMutation.CrfPartyDungeonReward => [.. required, "library", "task_followup"],
            "dungeon-reward" => [.. required, "auction_order", "library", "task_followup"],
            // The Job EXP catch-up commits its marker with its EXP (CharacterService.JobExpCatchUp).
            "cd13e/grant" => [.. required, "daily", "library", "task_followup", "activity_runtime", "mounts", "job_exp_catchup"],
            "cd13e/tower-milestone" or "cd13e/quest-award" or "cd13e/achievement-award" or "cd13e/advguild-award"
                or "cd13e/monsterhunt-award" or "cd13e/guild-award" or "cd13e/growthclass-award" or "cd13e/library-award"
                or "cd13e/firstheart-award" or "cd13e/daily-stage" or
            "cd13e/gm-grant" or "cd13e/character-exp" or
                "cd13e/journey-victory" => [.. required, "daily", "library", "task_followup", "activity_runtime", "mounts"],
            _ => required
        };
        return (required, allowed);
    }

    private static void ValidateKillParticipants(JsonElement b, JsonElement a, long actorRole, long[] credited)
    {
        long[] others = [.. credited.Where(role => role != actorRole)];
        var beforeParticipants = b.TryGetProperty("participants", out var bp)
            ? bp.EnumerateArray().ToArray() : [];
        var afterParticipants = a.TryGetProperty("participants", out var ap)
            ? ap.EnumerateArray().ToArray() : [];
        if (beforeParticipants.Length != others.Length || afterParticipants.Length != others.Length)
            throw new InvalidDataException("Kill task participant revision list is incomplete.");
        for (int i = 0; i < others.Length; i++)
        {
            var pb = beforeParticipants[i]; var pa = afterParticipants[i];
            if (pb.GetProperty("roleId").GetInt64() != others[i] ||
                pa.GetProperty("roleId").GetInt64() != others[i] ||
                pb.GetProperty("epoch").GetInt64() <= 0 ||
                pb.GetProperty("epoch").GetInt64() != pa.GetProperty("epoch").GetInt64() ||
                pb.GetProperty("deleted").GetBoolean() || pa.GetProperty("deleted").GetBoolean())
                throw new InvalidDataException("Kill task participant lifecycle is invalid.");
            var ppb = pb.GetProperty("parts").EnumerateObject()
                .ToDictionary(x => x.Name, x => x.Value.GetInt64());
            var ppa = pa.GetProperty("parts").EnumerateObject()
                .ToDictionary(x => x.Name, x => x.Value.GetInt64());
            if (ppb.Count != 2 || !ppb.ContainsKey("tasks") || !ppb.ContainsKey("task_followup") ||
                ppa.Count != 2 || ppb.Any(x => x.Value < 0 ||
                    !ppa.TryGetValue(x.Key, out long next) || next != checked(x.Value + 1)))
                throw new InvalidDataException("Kill task participant revisions are invalid.");
        }
    }

    private static ProgressRevision[] ValidateEnvelopeRevisions(string beforeJson, string afterJson)
    {
        using var before = JsonDocument.Parse(beforeJson);
        using var after = JsonDocument.Parse(afterJson);
        var b = before.RootElement.GetProperty("roles");
        var a = after.RootElement.GetProperty("roles");
        if (b.ValueKind != a.ValueKind) throw new InvalidDataException("E05d role vector shape changed.");
        if (b.ValueKind != JsonValueKind.Null &&
            (b.ValueKind != JsonValueKind.Array || a.ValueKind != JsonValueKind.Array || b.GetArrayLength() != a.GetArrayLength()))
            throw new InvalidDataException("E05d role vector is malformed.");
        var progress = new List<ProgressRevision>();
        var roles = new HashSet<long>();
        for (int i = 0; b.ValueKind == JsonValueKind.Array && i < b.GetArrayLength(); i++)
        {
            var prior = b[i]; var next = a[i];
            long role = prior.GetProperty("RoleId").GetInt64();
            if (role <= 0 || !roles.Add(role) || role != next.GetProperty("RoleId").GetInt64() ||
                prior.GetProperty("Epoch").GetInt64() != next.GetProperty("Epoch").GetInt64() ||
                prior.GetProperty("Deleted").GetBoolean() != next.GetProperty("Deleted").GetBoolean())
                throw new InvalidDataException("E05d lifecycle vector changed inside receipt.");
            var oldParts = prior.GetProperty("parts").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetInt64());
            var newParts = next.GetProperty("parts").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetInt64());
            if (!ConsecutiveRoleParts(oldParts, newParts))
                throw new InvalidDataException("E05d revision evidence is missing or nonconsecutive.");
            if (oldParts.TryGetValue(RevisionStore.Progress, out long start))
                progress.Add(new(role, start, newParts[RevisionStore.Progress]));
        }
        ValidateEnvelopeEntityRevisions(before.RootElement.GetProperty("entities"), after.RootElement.GetProperty("entities"));
        return [.. progress];
    }

    private static void ValidateEnvelopeEntityRevisions(JsonElement be, JsonElement ae)
    {
        if (be.ValueKind != ae.ValueKind || be.ValueKind is not (JsonValueKind.Null or JsonValueKind.Array) ||
            be.ValueKind == JsonValueKind.Array && be.GetArrayLength() != ae.GetArrayLength())
            throw new InvalidDataException("E05d entity vector is malformed.");
        var seen = new HashSet<(string Kind, string Id, string Part)>();
        for (int i = 0; be.ValueKind == JsonValueKind.Array && i < be.GetArrayLength(); i++)
        {
            var prior = be[i]; var next = ae[i];
            var oldKey = prior.GetProperty("Key"); var newKey = next.GetProperty("Key");
            var key = (oldKey.GetProperty("Kind").GetString() ?? "",
                oldKey.GetProperty("Id").GetString() ?? "",
                oldKey.GetProperty("Part").GetString() ?? "");
            if (key.Item1.Length == 0 || key.Item2.Length == 0 || key.Item3.Length == 0 || !seen.Add(key) ||
                newKey.GetProperty("Kind").GetString() != key.Item1 ||
                newKey.GetProperty("Id").GetString() != key.Item2 ||
                newKey.GetProperty("Part").GetString() != key.Item3)
                throw new InvalidDataException("E05d entity identity changed inside receipt.");
            bool oldExists = prior.GetProperty("Exists").GetBoolean();
            bool newExists = next.GetProperty("Exists").GetBoolean();
            long oldRevision = prior.GetProperty("Revision").GetInt64();
            long newRevision = next.GetProperty("Revision").GetInt64();
            if (oldRevision < 0 || !oldExists && oldRevision != 0 ||
                oldExists && !newExists || newRevision < oldRevision ||
                newRevision > checked(oldRevision + 1) ||
                !oldExists && newExists && newRevision != 1 ||
                !newExists && newRevision != 0)
                throw new InvalidDataException("E05d entity revision evidence is missing or nonconsecutive.");
        }
    }

    /// <summary>Intent v1 embeds the outcome in base64 (<c>Outcome</c>); v2 binds it by its SHA-256 (<c>OutcomeHash</c>).</summary>
    private static bool IntentOutcomeMatches(JsonElement root, byte[] outcome) =>
        root.TryGetProperty("Outcome", out var embedded)
            ? Convert.FromBase64String(embedded.GetString() ?? "").AsSpan().SequenceEqual(outcome)
            : root.TryGetProperty("OutcomeHash", out var hash) && hash.GetString() == Convert.ToHexString(SHA256.HashData(outcome));

    private static IReadOnlyList<EconomyEffect> ValidateEnvelopeIntent(byte[] payload, string hash,
        string operation, string account, long role, string command, string fingerprint, string source,
        long effective, byte[] outcome, object?[] typedChildren)
    {
        if (payload.Length is 0 or > 2 * 1024 * 1024 || Convert.ToHexString(SHA256.HashData(payload)) != hash)
            throw new InvalidDataException("E05d canonical intent payload/hash is altered.");
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.GetProperty("OperationId").GetString() != operation ||
            root.GetProperty("ActorAccount").GetString() != account ||
            root.GetProperty("ActorRoleId").GetInt64() != role ||
            root.GetProperty("CommandKind").GetString() != command ||
            root.GetProperty("RequestFingerprint").GetString() != fingerprint ||
            root.GetProperty("SourceKey").GetString() != source ||
            root.GetProperty("EffectiveUtcMs").GetInt64() != effective ||
            !IntentOutcomeMatches(root, outcome))
            throw new InvalidDataException("E05d canonical intent differs from receipt fields.");
        var effects = root.GetProperty("Effects").Deserialize<EconomyEffect[]>() ??
            throw new InvalidDataException("E05d semantic effects are absent.");
        byte[] childIntent = Convert.FromBase64String(root.GetProperty("ChildIntent").GetString() ?? "");
        if (childIntent.Length == 0 || childIntent.Length > 512 * 1024)
            throw new InvalidDataException("E05d typed child intent is absent or oversized.");
        using (var typed = JsonDocument.Parse(childIntent))
            if (typed.RootElement.GetProperty("format").GetString() != "e05d-typed-children-v1" ||
                typed.RootElement.GetProperty("parts").ValueKind != JsonValueKind.Array ||
                typed.RootElement.GetProperty("parts").GetArrayLength() != typedChildren.Length)
                throw new InvalidDataException("E05d typed child intent is malformed.");
        var rebuilt = new EconomyEnvelope(operation, account, role, command, fingerprint, source, effective,
            effects, outcome).BindChildIntent(childIntent);
        byte[] canonical = root.TryGetProperty("Outcome", out _) ? rebuilt.LegacyIntent().Payload : rebuilt.IntentPayload;
        if (!canonical.AsSpan().SequenceEqual(payload))
            throw new InvalidDataException("E05d canonical semantic effects were altered.");
        const string alias = "auction-source:";
        if (!effects.Any(x => x.Owner.Kind == EconomyOwnerKind.Escrow &&
            x.Owner.Id.StartsWith(alias, StringComparison.Ordinal))) return effects;
        using var typedIntent = JsonDocument.Parse(childIntent);
        var parts = typedIntent.RootElement.GetProperty("parts");
        var claims = new HashSet<string>(StringComparer.Ordinal);
        var lots = new Dictionary<string, (long Id, long Entry)>(StringComparer.Ordinal);
        for (int i = 0; i < parts.GetArrayLength(); i++)
        {
            var part = parts[i];
            string label = part.GetProperty("label").GetString() ?? "";
            if (label == "auction/source-claim")
            {
                if (part.GetProperty("type").GetString() != typeof(AuctionSourceClaimPlan).FullName ||
                    typedChildren[i] is not true ||
                    !claims.Add(part.GetProperty("auctionSource").GetString() ?? ""))
                    throw new InvalidDataException("E05d auction source claim child is invalid.");
            }
            else if (label == "auction/item" && typedChildren[i] is AuctionItemWriteReceipt lot)
            {
                if (part.GetProperty("type").GetString() != typeof(AuctionItemWritePlan).FullName ||
                    !part.GetProperty("auctionCreatesNew").GetBoolean() || lot.Id <= 0)
                    throw new InvalidDataException("E05d auction lot child is not a creation.");
                string lotSource = part.GetProperty("auctionSource").GetString() ?? "";
                using var state = JsonDocument.Parse(lot.State);
                if (lotSource.Length == 0 || state.RootElement.GetProperty("Id").GetInt64() != lot.Id ||
                    state.RootElement.GetProperty("SourceKey").GetString() != lotSource ||
                    !lots.TryAdd(lotSource, (lot.Id, state.RootElement.GetProperty("Entry").GetInt64())))
                    throw new InvalidDataException("E05d auction lot receipt identity is invalid.");
            }
        }
        return [.. effects.Select(effect =>
        {
            if (effect.Owner.Kind != EconomyOwnerKind.Escrow ||
                !effect.Owner.Id.StartsWith(alias, StringComparison.Ordinal)) return effect;
            string lotSource = effect.Owner.Id[alias.Length..];
            if (lotSource.Length == 0 || effect.Asset.Kind != EconomyAssetKind.Item ||
                effect.Compartment != EconomyCompartment.AuctionLot || effect.Kind != EconomyLegKind.Source ||
                effect.Delta != 1 || !claims.Contains(source) || !IsLotSource(lotSource, source) ||
                !lots.TryGetValue(lotSource, out var lot) || lot.Entry != effect.Asset.Id)
                throw new InvalidDataException("E05d auction alias lacks its authenticated created lot.");
            return effect with
            {
                Owner = new EconomyOwner(EconomyOwnerKind.Escrow,
                "auction:" + lot.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
            };
        })];

        static bool IsLotSource(string lotSource, string batchSource)
        {
            if (!lotSource.StartsWith(batchSource + ":", StringComparison.Ordinal)) return false;
            string suffix = lotSource[(batchSource.Length + 1)..];
            return int.TryParse(suffix, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int index) &&
                index >= 0 && suffix == index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

    }

    private static ParsedIntent ValidateIntentPayload(
        byte[] payload, string hash, string operation, string account, long role, string command,
        string fingerprint, string source, long effective, byte[] outcome)
    {
        if (payload.Length == 0 || payload.Length > (EconomyMutation.IsFamilyKind(command) || EconomyMutation.IsProgressionKind(command)
                ? EconomyMutation.MaxFamilyIntentBytes : 65536) ||
            Convert.ToHexString(SHA256.HashData(payload)) != hash)
            throw new InvalidDataException("Canonical intent payload/hash is missing or altered.");
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            root.GetProperty("OperationId").GetString() != operation ||
            root.GetProperty("ActorAccount").GetString() != account ||
            root.GetProperty("ActorRoleId").GetInt64() != role ||
            root.GetProperty("CommandKind").GetString() != command ||
            root.GetProperty("RequestFingerprint").GetString() != fingerprint ||
            root.GetProperty("SourceKey").GetString() != source ||
            root.GetProperty("EffectiveUtcMs").GetInt64() != effective ||
            !IntentOutcomeMatches(root, outcome))
            throw new InvalidDataException("Canonical intent differs from committed receipt fields or outcome.");
        if (EconomyMutation.IsProgressionKind(command) &&
            (!root.TryGetProperty("PlanFingerprint", out var planHash) || planHash.GetString() is not { Length: 64 } hashValue ||
             !hashValue.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new InvalidDataException("C/D 13c receipt lacks its frozen plan fingerprint.");
        var costs = root.GetProperty("Costs").Deserialize<EconomyQuantity[]>()
            ?? throw new InvalidDataException("Intent costs are absent.");
        var goods = root.GetProperty("Goods").Deserialize<EconomyQuantity[]>()
            ?? throw new InvalidDataException("Intent goods are absent.");
        bool family = EconomyMutation.IsFamilyKind(command) || EconomyMutation.IsProgressionKind(command);
        if (command == CharacterFamilyEconomy.EquipmentMigrationKind && (costs.Length != 0 || goods.Length != 0))
            throw new InvalidDataException("Equipment migration cannot authorize item or currency amounts.");
        bool reward = EconomyMutation.IsRewardCommand(command);
        bool earned = command == "dungeon-obligation-earn";
        if ((!family && !reward && !earned && command != "cd13e/daily-reset" && costs.Length + goods.Length == 0) ||
            costs.Length + goods.Length > (family ? EconomyMutation.MaxFamilyQuantities : 32) ||
            costs.Concat(goods).Any(q => q.Quantity <= 0 || q.Asset.Id <= 0 || q.Asset.Epoch != "" ||
                q.Asset.Kind is not (EconomyAssetKind.Item or EconomyAssetKind.Currency)))
            throw new InvalidDataException("Canonical economic amounts are invalid.");
        EconomyRewardEvidence? evidence = root.TryGetProperty("RewardEvidence", out var property) &&
            property.ValueKind != JsonValueKind.Null ? property.Deserialize<EconomyRewardEvidence>() : null;
        if (reward != (evidence is not null)) throw new InvalidDataException("Missing or unexpected reward evidence.");
        if (earned && costs.Length != 0) throw new InvalidDataException("Earned obligation has unexpected cost.");
        if (command == EconomyMutation.CrfQuestDelivery && !EconomyMutation.IsDeliveryCost(costs, goods))
            throw new InvalidDataException("Quest delivery must consume a single bag item denomination.");
        if (command == "cd13e/daily-reset" &&
            (goods.Length != 0 || costs.Length > 1 ||
             costs.Any(x => x.Asset != new EconomyAsset(EconomyAssetKind.Currency, 5))))
            throw new InvalidDataException("Daily reset may sink only liveness currency.");
        if (evidence is not null)
        {
            EconomyMutation.ValidateRewardEvidence(evidence, goods);
            if (command == "world-revive" && goods.Length != 0 ||
                command != "world-revive" && !EconomyMutation.IsOwnedExchangeCommand(command) && costs.Length != 0)
                throw new InvalidDataException("Reward command has unsupported cost or goods amounts.");
        }
        return new(
        [
            .. costs.Select(q => (q.Asset, Cost: true, Amount: (BigInteger)q.Quantity))
,
            .. goods.Select(q => (q.Asset, Cost: false, Amount: (BigInteger)q.Quantity)),
        ], evidence);
    }

    /// <summary>Receipts of an EconomyMutation (NPC purchases, family commands, rewards and obligations, owned exchanges,
    /// owned exchanges) keep their command rules. Event and escrow envelopes are separate families;
    /// remaining commands use semantic-envelope validation.</summary>
    private static bool Economic(string kind) => kind == "npc-shop-buy" || EconomyMutation.IsFamilyKind(kind) ||
        EconomyMutation.IsProgressionKind(kind) ||
        EconomyMutation.IsRewardCommand(kind) || kind == "dungeon-obligation-earn" || EconomyMutation.IsOwnedExchangeCommand(kind);

    private static bool ValidFingerprint(string? value) => value is null ||
        value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    /// <summary>The receipt, source and entry columns the ledger read selects.</summary>
    private static void RequireLedgerSchema(SqliteConnection db, SqliteTransaction tx)
    {
        EconomySchema.Require(db, tx, "operation_receipt", "commit_seq", "operation_id", "leg_count", "source_key",
            "realm_id", "actor_account", "actor_role", "command_kind", "request_fingerprint", "intent_hash", "outcome",
            "child_receipts", "before_revisions", "after_revisions", "recorded_utc_ms", "effective_utc_ms", "intent_payload");
        EconomySchema.Require(db, tx, "economy_entry", "entry_id", "commit_seq", "operation_id", "leg_no", "owner_kind",
            "owner_id", "compartment_kind", "compartment_key", "instance_key", "asset_kind", "asset_id", "asset_epoch",
            "delta", "reason_code", "leg_kind", "edge_no", "before_fingerprint", "after_fingerprint", "source_key",
            "counterparty_owner_kind", "counterparty_owner_id", "counterparty_compartment_kind",
            "counterparty_compartment_key", "counterparty_instance_key", "recorded_utc_ms", "effective_utc_ms");
        EconomySchema.Require(db, tx, "operation_source", "realm_id", "source_key", "operation_id");
    }

    /// <summary>Checked once, at the first dungeon receipt: older databases without dungeon rewards lack it.</summary>
    private static void RequireObligationSchema(SqliteConnection db, SqliteTransaction tx) =>
        EconomySchema.Require(db, tx, "dungeon_reward_obligation", "source_key", "role_id", "activated", "completed",
            "state");

    private static void ValidateDungeonObligation(SqliteConnection db, SqliteTransaction tx,
        string sourceKey, long role, ParsedIntent intent)
    {
        using var command = Command(db, tx,
            "SELECT role_id,activated,completed,state FROM dungeon_reward_obligation WHERE source_key=$key");
        command.Parameters.AddWithValue("$key", sourceKey);
        using var row = command.ExecuteReader();
        if (!row.Read() || row.GetInt64(0) != role || row.GetInt64(1) != 1 || row.GetInt64(2) != 1)
            throw new InvalidDataException("Dungeon receipt has no completed matching frozen obligation.");
        var frozen = EconomyDungeonPending.Decode((byte[])row.GetValue(3));
        if (frozen.Key != sourceKey || frozen.RoleId != role)
            throw new InvalidDataException("Frozen dungeon source identity differs from receipt.");
        row.Close();
        using (var earned = Command(db, tx,
            "SELECT COUNT(*) FROM operation_receipt WHERE command_kind='dungeon-obligation-earn' AND source_key=$source AND actor_role=$role"))
        {
            earned.Parameters.AddWithValue("$source", EconomyDungeonPending.EarnedSource(sourceKey));
            earned.Parameters.AddWithValue("$role", role);
            if ((long)earned.ExecuteScalar()! != 1)
                throw new InvalidDataException("Dungeon delivery lacks its earned obligation receipt.");
        }
        var goods = EconomyDungeonPending.Holdings(frozen).GroupBy(h => h.Asset)
            .ToDictionary(x => x.Key, x => x.Aggregate(BigInteger.Zero, (sum, h) => sum + h.Quantity));
        BigInteger baseExp = frozen.Goods.Where(g => g.Entry == 100).Aggregate(BigInteger.Zero,
            (sum, g) => sum + g.Count);
        BigInteger jobExp = frozen.Goods.Where(g => g.Entry == 101).Aggregate(BigInteger.Zero,
            (sum, g) => sum + g.Count);
        var resolved = intent.Amounts.Where(x => !x.Cost).GroupBy(x => x.Asset)
            .ToDictionary(x => x.Key, x => x.Aggregate(BigInteger.Zero, (sum, amount) => sum + amount.Amount));
        if (goods.Count != resolved.Count || goods.Any(x => resolved.GetValueOrDefault(x.Key) != x.Value) ||
            intent.RewardEvidence is not { } evidence || baseExp != evidence.ResolvedBaseExp || jobExp != evidence.ResolvedJobExp)
            throw new InvalidDataException("Frozen dungeon outcome differs from committed goods or EXP.");
    }

    private static void ValidateEarnedObligation(SqliteConnection db, SqliteTransaction tx,
        string sourceKey, long role, long earnedSequence, long throughInclusive,
        ParsedIntent intent, byte[] intentPayload, byte[] outcome)
    {
        if (!sourceKey.EndsWith("/earned", StringComparison.Ordinal))
            throw new InvalidDataException("Earned obligation source suffix is invalid.");
        string deliverySource = sourceKey[..^"/earned".Length];
        using var command = Command(db, tx,
            "SELECT role_id,activated,state FROM dungeon_reward_obligation WHERE source_key=$key");
        command.Parameters.AddWithValue("$key", deliverySource);
        using var row = command.ExecuteReader();
        if (!row.Read() || row.GetInt64(0) != role || row.GetInt64(1) != 1)
            throw new InvalidDataException("Earned receipt has no matching frozen obligation.");
        byte[] state = (byte[])row.GetValue(2);
        byte[] hash = SHA256.HashData(state);
        if (!outcome.AsSpan().SequenceEqual(hash))
            throw new InvalidDataException("Earned outcome differs from frozen obligation state.");
        using var document = JsonDocument.Parse(intentPayload);
        var root = document.RootElement;
        if (root.GetProperty("FrozenStateHash").GetString() != Convert.ToHexString(hash) ||
            root.GetProperty("RequestFingerprint").GetString() != Convert.ToHexString(hash))
            throw new InvalidDataException("Earned intent fingerprint differs from frozen state.");
        var frozen = EconomyDungeonPending.Decode(state);
        if (frozen.Key != deliverySource || frozen.RoleId != role)
            throw new InvalidDataException("Earned source identity differs from frozen state.");
        if (frozen.RequiresKill)
        {
            if (string.IsNullOrWhiteSpace(frozen.KillSourceKey))
                throw new InvalidDataException("Activated dungeon entitlement has no terminal kill source.");
            using var kill = Command(db, tx, """
                SELECT COUNT(*) FROM operation_receipt
                WHERE command_kind='monster-kill' AND source_key=$source
                  AND commit_seq>$earned AND commit_seq<=$through
                """);
            kill.Parameters.AddWithValue("$source", frozen.KillSourceKey);
            kill.Parameters.AddWithValue("$earned", earnedSequence);
            kill.Parameters.AddWithValue("$through", throughInclusive);
            if ((long)kill.ExecuteScalar()! != 1)
                throw new InvalidDataException("Earned dungeon entitlement has no committed terminal kill.");
        }
        long baseExp = frozen.Goods.Where(g => g.Entry == 100).Sum(g => (long)g.Count);
        long jobExp = frozen.Goods.Where(g => g.Entry == 101).Sum(g => (long)g.Count);
        if (root.GetProperty("PendingBaseExp").GetInt64() != baseExp ||
            root.GetProperty("PendingJobExp").GetInt64() != jobExp)
            throw new InvalidDataException("Earned EXP obligation differs from frozen state.");
        var expected = EconomyDungeonPending.Holdings(frozen).GroupBy(h => h.Asset)
            .ToDictionary(g => g.Key, g => g.Aggregate(BigInteger.Zero, (sum, h) => sum + h.Quantity));
        var actual = intent.Amounts.Where(x => !x.Cost).GroupBy(x => x.Asset)
            .ToDictionary(g => g.Key, g => g.Aggregate(BigInteger.Zero, (sum, x) => sum + x.Amount));
        if (expected.Count != actual.Count || expected.Any(x => actual.GetValueOrDefault(x.Key) != x.Value))
            throw new InvalidDataException("Earned pending goods differ from frozen state.");
    }

    internal static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false }.ToString());
        db.Open();
        using var only = db.CreateCommand();
        only.CommandText = "PRAGMA query_only=ON";
        only.ExecuteNonQuery();
        return db;
    }

    internal static SqliteCommand Command(SqliteConnection db, SqliteTransaction tx, string sql)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        return command;
    }
}

public sealed record EconomyChildReceipt(int Index, string Type, long? Number = null,
    IReadOnlyList<long>? GeneratedIds = null, bool? Flag = null, byte[]? Payload = null, string? Text = null);

public sealed record EconomyPersistedReceipt(string RealmId, long CommitSequence, string OperationId,
    string ActorAccount, long ActorRoleId, string CommandKind, string RequestFingerprint, string IntentHash,
    byte[] IntentPayload,
    string SourceKey, long RecordedUtcMs, long EffectiveUtcMs, byte[] Outcome, int LegCount,
    string BeforeRevisions, string AfterRevisions, IReadOnlyList<EconomyChildReceipt> ChildReceipts);

public static class EconomyReceiptReader
{
    public static EconomyPersistedReceipt? Read(string databasePath, string operationId)
    {
        using var db = EconomyLedgerReader.Open(databasePath);
        using var tx = db.BeginTransaction(deferred: true);
        using var command = EconomyLedgerReader.Command(db, tx, """
            SELECT realm_id,commit_seq,operation_id,actor_account,actor_role,command_kind,request_fingerprint,
            source_key,recorded_utc_ms,effective_utc_ms,outcome,leg_count,before_revisions,after_revisions,
            child_receipts,intent_hash,intent_payload
            FROM operation_receipt WHERE operation_id=$op
            """);
        command.Parameters.AddWithValue("$op", operationId);
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        bool escrow = EscrowEconomyIntent.IsKind(row.GetString(5));
        byte[] children = (byte[])row.GetValue(14);
        object?[] child = ReceiptBlobs.IsCompacted(children) ? [] // dropped by ReceiptRetention
            : escrow ? EscrowEconomyReceiptCodec.Decode(children) : EconomyTransactionPlan.DecodeChildReceipts(children);
        var typed = child.Select((value, index) => value switch
        {
            null => new EconomyChildReceipt(index, "null"),
            int number => new EconomyChildReceipt(index, "int", number),
            long number => new EconomyChildReceipt(index, "long", number),
            long[] ids => new EconomyChildReceipt(index, "generated-ids", GeneratedIds: Array.AsReadOnly(ids)),
            bool flag => new EconomyChildReceipt(index, "bool", Flag: flag),
            AuctionItemWriteReceipt lot => new EconomyChildReceipt(index, escrow ? "auction-item" : "auction-lot", lot.Id, Payload: lot.State),
            byte[] bytes => new EconomyChildReceipt(index, "bytes", Payload: bytes),
            string text => new EconomyChildReceipt(index, "string", Text: text),
            _ => throw new InvalidDataException("Unknown committed child result type.")
        }).ToArray();
        return new(row.GetString(0), row.GetInt64(1), row.GetString(2), row.GetString(3), row.GetInt64(4),
            row.GetString(5), row.GetString(6), row.GetString(15), (byte[])row.GetValue(16),
            row.GetString(7), row.GetInt64(8), row.GetInt64(9),
            (byte[])row.GetValue(10), row.GetInt32(11), row.GetString(12), row.GetString(13), typed);
    }
}
