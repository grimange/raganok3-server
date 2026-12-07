using Microsoft.Data.Sqlite;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>Classifies receipt leg counts from the surviving rows and the retention transaction's attestation.</summary>
internal enum EconomyLegEvidence { Available, Pruned, LegacyUnavailable, Invalid }

internal static class EconomyLegEvidenceRead
{
    internal static EconomyLegEvidence Classify(long claimed, long? pruned, long actual, long? first, long? last, bool withinPruningCursor)
    {
        if (pruned is null)
            return claimed >= 0 && actual == claimed && (actual == 0 || first == 0 && last == actual - 1)
                ? EconomyLegEvidence.Available : EconomyLegEvidence.Invalid;
        if (!withinPruningCursor || actual != 0 || claimed <= 0) return EconomyLegEvidence.Invalid;
        if (pruned == 0) return EconomyLegEvidence.LegacyUnavailable;
        return pruned == claimed ? EconomyLegEvidence.Pruned : EconomyLegEvidence.Invalid;
    }

    internal static void RequireValid(SqliteConnection db, SqliteTransaction tx, string operation, long claimed)
    {
        using var counts = DbSql.Command(db, tx, """
            SELECT r.pruned_leg_count,COUNT(e.entry_id),MIN(e.leg_no),MAX(e.leg_no),
                   r.commit_seq<=(SELECT pruned_entry_seq FROM economy_meta WHERE singleton=1),
                   COUNT(CASE WHEN e.commit_seq<>r.commit_seq OR e.source_key<>r.source_key THEN 1 END)
            FROM operation_receipt r LEFT JOIN economy_entry e ON e.operation_id=r.operation_id
            WHERE r.operation_id=$op GROUP BY r.operation_id
            """);
        counts.Parameters.AddWithValue("$op", operation);
        using var row = counts.ExecuteReader();
        if (!row.Read() || Read(row, 0, claimed, row.GetBoolean(4)) == EconomyLegEvidence.Invalid || row.GetInt64(5) != 0)
            throw new InvalidDataException("Operation receipt has missing, extra or nonconsecutive ledger legs.");
    }

    internal static EconomyLegEvidence Read(SqliteDataReader row, int offset, long claimed, bool withinPruningCursor) => Classify(claimed,
        NullableInt64(row, offset), row.GetInt64(offset + 1), NullableInt64(row, offset + 2), NullableInt64(row, offset + 3), withinPruningCursor);

    private static long? NullableInt64(SqliteDataReader row, int ordinal) => row.IsDBNull(ordinal) ? null : row.GetInt64(ordinal);
}
