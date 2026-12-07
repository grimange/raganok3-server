using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>
/// Bounded retention batch for <c>mail/*</c> receipt compaction (extracting replay metadata into
/// <c>mail_delivery_replay</c>) and <c>economy_entry</c> pruning (rolling old legs into
/// <c>economy_daily_aggregate</c>, and per owner into <c>economy_owner_daily_aggregate</c>, before deletion).
/// </summary>
internal sealed class EconomyRetentionPlan(long ledgerCutoffUtcMs, long mailCutoffUtcMs, long futureUtcMs, int batch, EconomyCatalog catalog) : DbPlan
{
    internal override int Bytes => 256;
    internal override string Label => "economy/retention";

    internal readonly record struct Batch(int MailCompacted, int LedgerEntriesPruned, bool More);

    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        long mailWatermark, prunedWatermark;
        using (var meta = DbSql.Command(db, tx,
            "SELECT compacted_mail_seq, pruned_entry_seq FROM economy_meta WHERE singleton=1"))
        using (var row = meta.ExecuteReader())
        {
            if (!row.Read()) return new Batch(0, 0, false);
            mailWatermark = row.GetInt64(0);
            prunedWatermark = row.GetInt64(1);
        }

        int mailCompacted = 0;
        bool moreMail = false;
        if (mailCutoffUtcMs > 0)
            (mailCompacted, moreMail) = CompactMailBatch(db, tx, mailWatermark);

        int ledgerPruned = 0;
        bool moreLedger = false;
        if (ledgerCutoffUtcMs > 0)
            (ledgerPruned, moreLedger) = PruneLedgerBatch(db, tx, prunedWatermark);

        return new Batch(mailCompacted, ledgerPruned, moreMail || moreLedger);
    }

    private (int Compacted, bool More) CompactMailBatch(SqliteConnection db, SqliteTransaction tx, long after)
    {
        var due = new List<string>(batch);
        long watermark = after;
        int read = 0;
        bool reachedRecent = false;
        using (var scan = DbSql.Command(db, tx, """
            SELECT operation_id, commit_seq, recorded_utc_ms
            FROM operation_receipt
            WHERE commit_seq > $after AND command_kind >= 'mail/' AND command_kind < 'mail0'
            ORDER BY commit_seq LIMIT $batch
            """))
        {
            scan.Parameters.AddWithValue("$after", after);
            scan.Parameters.AddWithValue("$batch", batch);
            using var row = scan.ExecuteReader();
            while (row.Read())
            {
                read++;
                long recorded = row.GetInt64(2);
                if (recorded >= futureUtcMs) { watermark = row.GetInt64(1); continue; }
                if (recorded >= mailCutoffUtcMs) { reachedRecent = true; break; }
                due.Add(row.GetString(0));
                watermark = row.GetInt64(1);
            }
        }

        int compacted = 0;
        foreach (string operation in due)
        {
            var inspection = EconomyLedgerReader.InspectOperation(db, tx, catalog, operation);
            if (!inspection.CanCompact || inspection.Receipt is not { } receipt) continue;
            RetentionIntegrity.Compact(db, tx, receipt, inspection.Mail);
            compacted++;
        }

        if (watermark > after)
        {
            using var advance = DbSql.Command(db, tx,
                "UPDATE economy_meta SET compacted_mail_seq=$seq WHERE singleton=1 AND compacted_mail_seq<$seq");
            advance.Parameters.AddWithValue("$seq", watermark);
            advance.ExecuteNonQuery();
        }
        return (compacted, !reachedRecent && read == batch);
    }

    private (int Pruned, bool More) PruneLedgerBatch(SqliteConnection db, SqliteTransaction tx, long after)
    {
        long watermark = after;
        int read = 0;
        bool reachedRecent = false;
        using (var scan = DbSql.Command(db, tx, """
            SELECT commit_seq, recorded_utc_ms
            FROM operation_receipt
            WHERE commit_seq > $after
            ORDER BY commit_seq LIMIT $batch
            """))
        {
            scan.Parameters.AddWithValue("$after", after);
            scan.Parameters.AddWithValue("$batch", batch);
            using var row = scan.ExecuteReader();
            while (row.Read())
            {
                read++;
                long recorded = row.GetInt64(1);
                if (recorded >= futureUtcMs) { watermark = row.GetInt64(0); continue; }
                if (recorded >= ledgerCutoffUtcMs) { reachedRecent = true; break; }
                watermark = row.GetInt64(0);
            }
        }

        if (watermark <= after) return (0, false);

        int pruned = PruneOperations(db, tx, after, watermark);

        using (var advance = DbSql.Command(db, tx,
            "UPDATE economy_meta SET pruned_entry_seq=$seq WHERE singleton=1 AND pruned_entry_seq<$seq"))
        {
            advance.Parameters.AddWithValue("$seq", watermark);
            advance.ExecuteNonQuery();
        }
        return (pruned, !reachedRecent && read == batch);
    }

    /// <summary>Attest only complete operations. Invalid or partial evidence stays visible to reconciliation.</summary>
    private int PruneOperations(SqliteConnection db, SqliteTransaction tx, long after, long watermark)
    {
        var due = new List<string>(batch);
        using (var scan = DbSql.Command(db, tx, """
            SELECT operation_id FROM operation_receipt
            WHERE commit_seq>$after AND commit_seq<=$upto AND recorded_utc_ms<$cutoff AND leg_count>0
              AND pruned_leg_count IS NULL ORDER BY commit_seq
            """))
        {
            scan.Parameters.AddWithValue("$after", after);
            scan.Parameters.AddWithValue("$upto", watermark);
            scan.Parameters.AddWithValue("$cutoff", ledgerCutoffUtcMs);
            using var row = scan.ExecuteReader();
            while (row.Read()) due.Add(row.GetString(0));
        }
        using var attest = DbSql.Command(db, tx, """
            UPDATE operation_receipt SET pruned_leg_count=leg_count,retained_legs_hash=$hash WHERE operation_id=$op
            """);
        var op = attest.Parameters.Add("$op", SqliteType.Text);
        var hash = attest.Parameters.Add("$hash", SqliteType.Text);
        using var delete = DbSql.Command(db, tx, "DELETE FROM economy_entry WHERE operation_id=$op");
        var deleteOp = delete.Parameters.Add("$op", SqliteType.Text);
        var rollup = new EconomyRetentionRollup.PruningBatch(db, tx);
        int count = 0;
        foreach (string operation in due)
        {
            var inspection = EconomyLedgerReader.InspectOperation(db, tx, catalog, operation);
            if (!inspection.CanPrune || inspection.Receipt is not { } receipt || !rollup.TryAdd(operation))
                continue;
            op.Value = deleteOp.Value = operation;
            hash.Value = receipt.LegsHash ?? RetentionIntegrity.HashLegs(db, tx, operation);
            attest.ExecuteNonQuery();
            if (delete.ExecuteNonQuery() != receipt.LegCount)
                throw new InvalidDataException("Ledger pruning removed a different number of rows than it attested.");
            RetentionIntegrity.SealReceipt(db, tx, operation, receipt.ProgressHash);
            count += receipt.LegCount;
        }
        return count;
    }
}
