using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Economy;

public static partial class EconomyLedgerReader
{
    // The writer calls the same validator as the full ledger pass, scoped to one indexed operation.
    internal static RetentionIntegrity.Inspection InspectOperation(SqliteConnection db, SqliteTransaction tx,
        EconomyCatalog? catalog, string operation)
    {
        using var meta = Command(db, tx, "SELECT realm_id,next_sequence,pruned_entry_seq FROM economy_meta WHERE singleton=1");
        using var row = meta.ExecuteReader();
        if (!row.Read()) return new(null, null, "Missing economy metadata.");
        (string realm, long watermark, long pruned) = (row.GetString(0), row.GetInt64(1), row.GetInt64(2));
        row.Close();
        if (pruned < 0 || pruned > watermark) return new(null, null, "Invalid pruning watermark.");
        return new ReadPass(db, tx, catalog, realm, watermark, pruned, 0, watermark, []).Inspect(operation);
    }

    private sealed partial class ReadPass
    {
        private readonly Dictionary<string, MailReplayEvidence.Claim> _mailClaims = new(StringComparer.Ordinal);
        private bool? _hasMailProjection;
        private bool? _hasProgressWitness;
        private readonly Dictionary<long, (string Account, long Epoch, bool Deleted)> _roleIdentities = [];

        private (string Account, long Epoch, bool Deleted) ReadRoleIdentity(long role)
        {
            if (_roleIdentities.TryGetValue(role, out var identity)) return identity;
            using var query = Command(db, tx, """
                SELECT r.account,l.epoch,l.deleted FROM role r
                JOIN role_lifecycle l ON l.role_id=r.id WHERE r.id=$role
                """);
            query.Parameters.AddWithValue("$role", role);
            using var row = query.ExecuteReader();
            if (!row.Read()) throw new InvalidDataException($"No durable lifecycle for receipt role {role}.");
            identity = (row.GetString(0), row.GetInt64(1), row.GetInt64(2) != 0);
            _roleIdentities.Add(role, identity);
            return identity;
        }

        private void RequireRoleEpoch(long role, long epoch)
        {
            var current = ReadRoleIdentity(role);
            // Delete and restore advance the epoch. An older active epoch is still valid evidence.
            if (epoch <= 0 || epoch > current.Epoch || epoch == current.Epoch && current.Deleted)
                throw new InvalidDataException($"Receipt role {role} has an impossible active lifecycle epoch.");
        }

        internal RetentionIntegrity.Inspection Inspect(string operation)
        {
            _hasMailProjection = true; // The writer opens only the migrated schema.
            using var receipt = ReceiptRows(operation);
            using var row = receipt.ExecuteReader();
            if (!row.Read() || row.GetInt64(0) is <= 0 || row.GetInt64(0) > watermark)
                return new(null, null, "Missing operation receipt or invalid commit sequence.");
            var retained = ProcessReceiptRow(row, row.GetInt64(0));
            row.Close();
            ReadAndValidateEntries(retained);
            ValidateEventBeneficiaries();
            PairTransfers();
            ReconcileTotals();
            var mail = RetentionIntegrity.IsHash(retained.ReceiptHash) || !retained.Compacted
                ? _mailClaims.GetValueOrDefault(operation) : null;
            return new(retained, mail, issues.Find(i => i.Kind == EconomyIssueKind.Corruption)?.Detail);
        }

        private static bool InvalidEvidence(Exception error) => error is InvalidDataException or JsonException or
            EndOfStreamException or KeyNotFoundException or OverflowException or FormatException or ArgumentException or
            InvalidOperationException or InvalidCastException or NullReferenceException;

        private void VerifyOperationSource(RetentionIntegrity.Receipt receipt)
        {
            using var source = Command(db, tx, "SELECT realm_id,source_key FROM operation_source WHERE operation_id=$op");
            source.Parameters.AddWithValue("$op", receipt.Operation);
            using var row = source.ExecuteReader();
            if (!row.Read() || row.GetString(0) != storedRealm || row.GetString(1) != receipt.Source || row.Read())
                issues.Add(new(EconomyIssueKind.Corruption, "source/" + receipt.Source, "Receipt does not have one exact source claim."));
        }

        private RetentionProgress? ValidateRetainedEvidence(RetentionIntegrity.Receipt receipt, SqliteDataReader row, bool escrow)
        {
            try
            {
                long role = row.GetInt64(6);
                if (role > 0 && ReadRoleIdentity(role).Account != row.GetString(5))
                    throw new InvalidDataException("Receipt account does not own its actor role.");
                ValidateRetentionHashes(receipt);
                object witness = row.GetValue(24);
                if (receipt.ProgressHash is null && witness is not DBNull)
                {
                    issues.Add(new(EconomyIssueKind.Corruption, "progress/witness/" + receipt.Sequence,
                        "Progression witness has no sealed receipt or expiry range."));
                    return null;
                }
                var progress = RetentionProgress.ReadReceipt(receipt, role, witness);
                if (progress?.Epoch is long epoch) RequireRoleEpoch(role, epoch);
                foreach (var part in progress?.OtherRoles ?? [])
                    if (part.Epoch is long participantEpoch) RequireRoleEpoch(part.Role, participantEpoch);
                if (ValidateMailAcknowledgement(receipt, row) is { } claim)
                    _mailClaims.Add(receipt.Operation, claim);
                if (escrow && receipt.Compacted)
                    return ReadCompactedEscrowProgress(receipt, row, role, progress);
                return progress;
            }
            catch (Exception error) when (InvalidEvidence(error))
            {
                issues.Add(new(EconomyIssueKind.Corruption, "receipt/" + receipt.Operation, error.Message));
                return null;
            }
        }

        private RetentionProgress? ReadCompactedEscrowProgress(RetentionIntegrity.Receipt receipt,
            SqliteDataReader row, long role, RetentionProgress? witness)
        {
            string before = row.GetString(12), after = row.GetString(13);
            if (before.Length == 0 && after.Length == 0) return witness;
            var revisions = ValidateEscrowRevisions(before, after, RequireRoleEpoch);
            var surviving = RetentionProgress.Capture(receipt.Sequence, receipt.Operation, role, receipt.Kind, revisions, null);
            // Older compactions kept the escrow vectors but could omit their revisions from the witness.
            if (witness is null || witness is { BeforeRevision: null, OtherRoles: null })
                return revisions.Length > 0 ? surviving : witness;
            if (surviving.BeforeRevision != witness.BeforeRevision || surviving.AfterRevision != witness.AfterRevision ||
                witness.Epoch is long epoch && epoch != surviving.Epoch ||
                !(surviving.OtherRoles ?? []).Select(r => (r.Role, r.Before, r.After))
                    .SequenceEqual((witness.OtherRoles ?? []).Select(r => (r.Role, r.Before, r.After))) ||
                (witness.OtherRoles ?? []).Zip(surviving.OtherRoles ?? []).Any(
                    p => p.First.Epoch is long partEpoch && partEpoch != p.Second.Epoch))
                throw new InvalidDataException("Retained progression witness differs from the surviving escrow vector.");
            return witness;
        }

        private void ValidateRetentionHashes(RetentionIntegrity.Receipt receipt)
        {
            bool removedLegs = receipt.Evidence is EconomyLegEvidence.Pruned or EconomyLegEvidence.LegacyUnavailable;
            if (receipt.LegsHash == RetentionIntegrity.Legacy)
            {
                if (!removedLegs) throw new InvalidDataException("Legacy pruning marker contradicts the surviving ledger.");
            }
            else if (receipt.LegsHash is { } legs
                ? !RetentionIntegrity.IsHash(legs) || receipt.Evidence is EconomyLegEvidence.Invalid or EconomyLegEvidence.LegacyUnavailable ||
                  receipt.Evidence == EconomyLegEvidence.Available && RetentionIntegrity.HashLegs(db, tx, receipt.Operation) != legs
                : removedLegs)
                throw new InvalidDataException("Retained ledger legs differ from the verified ledger.");

            bool transitioned = receipt.Compacted || removedLegs;
            if (receipt.ProgressHash is not null && (!receipt.Compacted || !RetentionIntegrity.IsHash(receipt.ProgressHash) ||
                    !RetentionIntegrity.IsHash(receipt.ReceiptHash)))
                throw new InvalidDataException("Progression witness is not sealed by a compacted receipt.");
            if (receipt.ReceiptHash == RetentionIntegrity.Legacy && transitioned) return;
            if (transitioned
                ? !RetentionIntegrity.IsHash(receipt.ReceiptHash) || !RetentionIntegrity.IsHash(receipt.LegsHash) ||
                  RetentionIntegrity.HashReceipt(db, tx, receipt.Operation, receipt.ProgressHash) != receipt.ReceiptHash
                : receipt.ReceiptHash is not null)
                throw new InvalidDataException("Retained receipt differs from the verified completion.");
        }

        private void VerifyProgressWitnesses()
        {
            if (!(_hasProgressWitness ??= EconomySchema.Has(db, tx, "economy_progress_witness"))) return;
            if (!EconomySchema.Has(db, tx, "operation_receipt", "progress_hash") ||
                !EconomySchema.Has(db, tx, "economy_expiry", "progress_hash"))
            {
                issues.Add(new(EconomyIssueKind.Corruption, "progress/schema", "Progression witness seal schema is incomplete."));
                return;
            }
            using var command = Command(db, tx, """
                SELECT p.commit_seq FROM economy_progress_witness p
                LEFT JOIN operation_receipt r ON r.commit_seq=p.commit_seq
                WHERE p.commit_seq<=$through AND r.commit_seq IS NULL AND
                    (SELECT progress_hash FROM economy_expiry
                        WHERE from_seq<=p.commit_seq AND to_seq>=p.commit_seq ORDER BY from_seq DESC LIMIT 1) IS NULL
                """);
            command.Parameters.AddWithValue("$through", throughInclusive);
            using var row = command.ExecuteReader();
            while (row.Read())
                issues.Add(new(EconomyIssueKind.Corruption, "progress/witness/" + row.GetInt64(0),
                    "Progression witness has no sealed receipt or expiry range."));
        }

        private MailReplayEvidence.Claim? ValidateMailAcknowledgement(RetentionIntegrity.Receipt receipt, SqliteDataReader row)
        {
            bool keyed = receipt.Source.StartsWith(MailReplayEvidence.SourcePrefix, StringComparison.Ordinal);
            if (keyed && (receipt.Kind != MailReplayEvidence.CommandKind || row.GetString(5) != "" || row.GetInt64(6) != 0))
                throw new InvalidDataException("Natural mail delivery has the wrong command or actor.");
            _hasMailProjection ??= EconomySchema.Has(db, tx, "mail_delivery_replay");
            var projected = _hasMailProjection.Value ? MailReplayEvidence.ReadProjection(db, tx, receipt) : null;
            if (projected is not null && (!keyed || !receipt.Compacted))
                throw new InvalidDataException("Unexpected replay projection for this mail receipt.");
            if (!keyed) return null;
            if (!receipt.Compacted) return MailReplayEvidence.ReadIntent((byte[])row.GetValue(15), receipt.Source);
            var claim = MailReplayEvidence.RequireValid(projected, receipt.Source);
            if (!RetentionIntegrity.IsHash(receipt.ReceiptHash) && receipt.Sequence > fromExclusive)
                issues.Add(new(EconomyIssueKind.Coverage, "receipt/" + receipt.Operation,
                    "Historical mail acknowledgement cannot be verified against its removed intent."));
            return claim;
        }

        private void ValidateMailPosting(EconomyLeg leg, string key)
        {
            if (leg.Delta <= 0 || leg.Location.Compartment != EconomyCompartment.Mail ||
                !_mailClaims.TryGetValue(leg.OperationId, out var claim)) return;
            string role = claim.Role.ToString(CultureInfo.InvariantCulture);
            string prefix = "role/" + role + "/mailbox/" + claim.Letter + "/";
            if (leg.Location.Owner != new EconomyOwner(EconomyOwnerKind.Role, role) ||
                !leg.Location.Key.StartsWith(prefix, StringComparison.Ordinal))
                issues.Add(new(EconomyIssueKind.Corruption, key, "Mail posting points to a different delivered letter."));
        }

        private void VerifyMailProjections()
        {
            if (!(_hasMailProjection ??= EconomySchema.Has(db, tx, "mail_delivery_replay"))) return;
            using var projection = Command(db, tx, """
                SELECT m.source_key FROM mail_delivery_replay m LEFT JOIN operation_receipt r ON r.operation_id=m.operation_id
                WHERE m.realm_id<>$realm OR r.operation_id IS NULL OR r.realm_id<>m.realm_id OR
                      (r.commit_seq<=$through AND (r.source_key<>m.source_key OR r.command_kind<>$kind))
                """);
            projection.Parameters.AddWithValue("$realm", storedRealm);
            projection.Parameters.AddWithValue("$through", throughInclusive);
            projection.Parameters.AddWithValue("$kind", MailReplayEvidence.CommandKind);
            using var row = projection.ExecuteReader();
            while (row.Read())
                issues.Add(new(EconomyIssueKind.Corruption, "mail/replay/" + row.GetString(0),
                    "Mail replay projection has no matching committed receipt."));
        }
    }
}
