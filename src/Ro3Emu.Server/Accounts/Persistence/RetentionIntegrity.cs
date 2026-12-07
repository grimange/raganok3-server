using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>Decides which evidence can be removed after the ledger validator has checked an operation in the writer transaction.</summary>
internal static class RetentionIntegrity
{
    internal const string Legacy = "legacy";

    internal sealed record Receipt(string Operation, string Kind, string Realm, string Source, long Sequence, int LegCount,
        bool Compacted, EconomyLegEvidence Evidence, string? LegsHash, string? ReceiptHash)
    {
        internal string? ProgressHash { get; init; }
        internal RetentionProgress? Progress { get; set; }
    }

    internal sealed record Inspection(Receipt? Receipt, MailReplayEvidence.Claim? Mail, string? Corruption)
    {
        internal bool CanCompact => Corruption is null && Receipt is { Compacted: false } receipt &&
            (receipt.Evidence == EconomyLegEvidence.Available ||
             receipt.Evidence == EconomyLegEvidence.Pruned && IsHash(receipt.LegsHash));

        internal bool CanPrune => Corruption is null && Receipt is { Evidence: EconomyLegEvidence.Available, LegCount: > 0 } receipt &&
            (!receipt.Compacted || IsHash(receipt.ReceiptHash) && IsHash(receipt.LegsHash));

        internal bool CanExpire => Corruption is null && Receipt is { Compacted: true } receipt &&
            IsHash(receipt.ReceiptHash) && IsHash(receipt.LegsHash) &&
            (receipt.Evidence == EconomyLegEvidence.Pruned ||
             receipt.Evidence == EconomyLegEvidence.Available && receipt.LegCount == 0);
    }

    internal static bool IsHash(string? hash) =>
        hash is { Length: 64 } && hash.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    internal static string HashLegs(SqliteConnection db, SqliteTransaction tx, string operation)
    {
        using var cmd = DbSql.Command(db, tx, """
            SELECT json_array(commit_seq,operation_id,leg_no,recorded_utc_ms,effective_utc_ms,owner_kind,owner_id,
                compartment_kind,compartment_key,instance_key,asset_kind,asset_id,asset_epoch,delta,reason_code,leg_kind,
                edge_no,counterparty_owner_kind,counterparty_owner_id,counterparty_compartment_kind,counterparty_compartment_key,
                counterparty_instance_key,before_fingerprint,after_fingerprint,source_key)
            FROM economy_entry WHERE operation_id=$op ORDER BY leg_no
            """);
        cmd.Parameters.AddWithValue("$op", operation);
        using var rows = cmd.ExecuteReader();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (rows.Read())
        {
            hash.AppendData(Encoding.UTF8.GetBytes(rows.GetString(0)));
            hash.AppendData("\n"u8);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // Bind whichever receipt fields survive the transition, including the projection that replaces a mail acknowledgement.
    internal static string HashReceipt(SqliteConnection db, SqliteTransaction tx, string operation, string? progressHash)
    {
        using var cmd = DbSql.Command(db, tx, """
            SELECT json_array(r.realm_id,r.operation_id,r.commit_seq,r.source_key,r.actor_account,r.actor_role,
                r.command_kind,r.request_fingerprint,r.intent_hash,r.recorded_utc_ms,r.effective_utc_ms,r.leg_count,
                r.retained_legs_hash,r.pruned_leg_count,hex(r.intent_payload),hex(r.outcome),hex(r.child_receipts),r.before_revisions,r.after_revisions,
                m.role_id,m.delivery_key,m.semantic_hash,m.letter_id)
            FROM operation_receipt r LEFT JOIN mail_delivery_replay m
                ON m.realm_id=r.realm_id AND m.source_key=r.source_key AND m.operation_id=r.operation_id
            WHERE r.operation_id=$op
            """);
        cmd.Parameters.AddWithValue("$op", operation);
        string signed = (string)cmd.ExecuteScalar()!;
        // Keep the byte representation of all v12 seals. A v13 seal binds its additional witness.
        if (progressHash is not null) signed += "\n" + progressHash;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signed)));
    }

    internal static void Compact(SqliteConnection db, SqliteTransaction tx, Receipt receipt,
        MailReplayEvidence.Claim? mail = null)
    {
        string progressHash = (receipt.Progress ?? throw new InvalidDataException("Compaction lacks inspected progression.")).Save(db, tx);
        using var update = DbSql.Command(db, tx, """
            UPDATE operation_receipt SET intent_payload=$marker,outcome=X'',retained_legs_hash=$legs,progress_hash=$progress,
                child_receipts=CASE WHEN $keep THEN child_receipts ELSE $marker END,
                before_revisions=CASE WHEN $keep THEN before_revisions ELSE '' END,
                after_revisions=CASE WHEN $keep THEN after_revisions ELSE '' END
            WHERE operation_id=$op
            """);
        update.Parameters.AddWithValue("$marker", ReceiptBlobs.CompactedPayload);
        update.Parameters.AddWithValue("$legs", receipt.LegsHash ?? HashLegs(db, tx, receipt.Operation));
        update.Parameters.AddWithValue("$progress", progressHash);
        update.Parameters.AddWithValue("$keep", EscrowEconomyIntent.IsKind(receipt.Kind));
        update.Parameters.AddWithValue("$op", receipt.Operation);
        update.ExecuteNonQuery();
        if (mail is not null) MailReplayEvidence.Save(db, tx, receipt, mail);
        SealReceipt(db, tx, receipt.Operation, progressHash);
        using var owner = DbSql.Command(db, tx, "DELETE FROM owner_operation_receipt WHERE operation_id=$op");
        owner.Parameters.AddWithValue("$op", receipt.Operation);
        owner.ExecuteNonQuery();
    }

    internal static void SealReceipt(SqliteConnection db, SqliteTransaction tx, string operation, string? progressHash)
    {
        using var seal = DbSql.Command(db, tx, "UPDATE operation_receipt SET retained_receipt_hash=$hash WHERE operation_id=$op");
        seal.Parameters.AddWithValue("$hash", HashReceipt(db, tx, operation, progressHash));
        seal.Parameters.AddWithValue("$op", operation);
        seal.ExecuteNonQuery();
    }
}
