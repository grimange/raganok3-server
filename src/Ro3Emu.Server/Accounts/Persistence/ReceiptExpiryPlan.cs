using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>
/// One batch of <see cref="ReceiptRetention"/>'s receipt expiry (issue #667): walks the receipts after
/// <c>economy_meta.expired_seq</c> in commit order, no further than both the compaction and the ledger pruning watermarks,
/// and deletes whole the old single-use receipts among them (the receipt and its source claim). A compacted monster kill,
/// quest award or gathering still kept about 1 KB forever, for an idempotency no later request can need:
/// - **Single use:** the kind and key shapes of <see cref="SingleUseSources"/>, keys no later request can produce again; a
///   replay of the operation itself comes within seconds of its commit (a lost acknowledgement or a crash).
/// - **Settled:** requires the compaction marker and pruning attestation (or a zero-leg receipt).
///   Receipts with surviving legs, lost source claims or owner acknowledgements stay available to the audit.
/// - **Kept:** every other kind, any key of another shape, and the terminal kills dungeon reward obligations name
///   (<paramref name="keep"/>), which the ledger audit re-checks while their earned receipt is whole.
/// - **Accounted:** each consecutive run deleted records its exact bounds in <c>economy_expiry</c>. Older counted
///   batches can also include kept sequences.
/// </summary>
internal sealed class ReceiptExpiryPlan(long cutoffUtcMs, long nowUtcMs, long futureUtcMs, int batch, IReadOnlySet<string> keep, EconomyCatalog catalog) : DbPlan
{
    internal override int Bytes => 256;
    internal override string Label => "economy/receipt-expiry";

    /// <summary>A batch's result: receipts deleted, receipts the watermark moved past, whether more may be due.</summary>
    internal readonly record struct Batch(int Expired, int Passed, bool More);

    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        long after, limit;
        using (var meta = DbSql.Command(db, tx, "SELECT expired_seq,MIN(compacted_seq,pruned_entry_seq) FROM economy_meta WHERE singleton=1"))
        using (var row = meta.ExecuteReader())
            (after, limit) = row.Read() ? (row.GetInt64(0), row.GetInt64(1)) : (0, 0);
        if (limit <= after) return new Batch(0, 0, false);
        var due = new List<(string Operation, long Sequence, string Source)>(batch);
        long watermark = after;
        int read = 0, passed = 0;
        bool reachedRecent = false;
        using (var scan = DbSql.Command(db, tx, """
            SELECT operation_id,commit_seq,recorded_utc_ms,command_kind,source_key FROM operation_receipt
            WHERE commit_seq>$after AND commit_seq<=$limit ORDER BY commit_seq LIMIT $batch
            """))
        {
            scan.Parameters.AddWithValue("$after", after);
            scan.Parameters.AddWithValue("$limit", limit);
            scan.Parameters.AddWithValue("$batch", batch);
            using var row = scan.ExecuteReader();
            while (row.Read())
            {
                read++;
                long recorded = row.GetInt64(2);
                // A receipt dated a day ahead was written under a wrong clock: passed and kept, as compaction does.
                if (recorded < futureUtcMs && recorded >= cutoffUtcMs) { reachedRecent = true; break; }
                if (recorded < cutoffUtcMs && SingleUseSources.Expirable(row.GetString(3), row.GetString(4), nowUtcMs)
                    && !keep.Contains(row.GetString(4)))
                    due.Add((row.GetString(0), row.GetInt64(1), row.GetString(4)));
                watermark = row.GetInt64(1);
                passed++;
            }
        }
        int expired = Delete(db, tx, due);
        if (watermark > after)
        {
            using var advance = DbSql.Command(db, tx, "UPDATE economy_meta SET expired_seq=$seq WHERE singleton=1 AND expired_seq<$seq");
            advance.Parameters.AddWithValue("$seq", watermark);
            advance.ExecuteNonQuery();
        }
        return new Batch(expired, passed, !reachedRecent && read == batch);
    }

    private int Delete(SqliteConnection db, SqliteTransaction tx, List<(string Operation, long Sequence, string Source)> due)
    {
        using var eligible = DbSql.Command(db, tx, """
            SELECT 1 WHERE NOT EXISTS (SELECT 1 FROM owner_operation_receipt WHERE operation_id=$op)
            """);
        var eligibleOp = eligible.Parameters.Add("$op", SqliteType.Text);
        using var source = DbSql.Command(db, tx, "DELETE FROM operation_source WHERE source_key=$source AND operation_id=$op");
        var sourceOp = source.Parameters.Add("$op", SqliteType.Text);
        var sourceKey = source.Parameters.Add("$source", SqliteType.Text);
        using var receipt = DbSql.Command(db, tx, "DELETE FROM operation_receipt WHERE operation_id=$op AND commit_seq=$seq");
        var receiptOp = receipt.Parameters.Add("$op", SqliteType.Text);
        var receiptSeq = receipt.Parameters.Add("$seq", SqliteType.Integer);
        int expired = 0;
        long first = 0, last = 0;
        bool witnessed = false;
        foreach (var (op, seq, key) in due)
        {
            eligibleOp.Value = op;
            if (eligible.ExecuteScalar() is null) continue;
            var inspection = EconomyLedgerReader.InspectOperation(db, tx, catalog, op);
            if (!inspection.CanExpire) continue;
            bool hasWitness = inspection.Receipt?.ProgressHash is not null;
            (sourceOp.Value, sourceKey.Value) = (op, key);
            source.ExecuteNonQuery();
            (receiptOp.Value, receiptSeq.Value) = (op, seq);
            expired += receipt.ExecuteNonQuery();
            if (first != 0 && (seq != last + 1 || witnessed != hasWitness))
            {
                RecordRun(db, tx, first, last, witnessed);
                first = 0;
            }
            if (first == 0) first = seq;
            last = seq;
            witnessed = hasWitness;
        }
        if (first != 0) RecordRun(db, tx, first, last, witnessed);
        return expired;
    }

    private static void RecordRun(SqliteConnection db, SqliteTransaction tx, long first, long last, bool witnessed)
    {
        using var range = DbSql.Command(db, tx,
            "INSERT INTO economy_expiry(from_seq,to_seq,expired,progress_hash) VALUES($from,$to,$expired,$hash)");
        range.Parameters.AddWithValue("$from", first);
        range.Parameters.AddWithValue("$to", last);
        range.Parameters.AddWithValue("$expired", last - first + 1);
        range.Parameters.AddWithValue("$hash", witnessed ? RetentionProgress.ReadRange(db, tx, first, last).Hash : DBNull.Value);
        range.ExecuteNonQuery();
    }
}
