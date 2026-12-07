using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Economy;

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

    internal static void RequireValid(SqliteConnection db, SqliteTransaction tx, string operation, long claimed,
        EconomyCatalog? catalog = null)
    {
        var inspection = EconomyLedgerReader.InspectOperation(db, tx, catalog, operation);
        if (inspection.Corruption is { } corruption) throw new InvalidDataException(corruption);
        if (inspection.Receipt is not { } receipt || receipt.LegCount != claimed)
            throw new InvalidDataException("Operation receipt has inconsistent ledger evidence.");
    }

    internal static EconomyLegEvidence Read(SqliteDataReader row, int offset, long claimed, bool withinPruningCursor) => Classify(claimed,
        NullableInt64(row, offset), row.GetInt64(offset + 1), NullableInt64(row, offset + 2), NullableInt64(row, offset + 3), withinPruningCursor);

    private static long? NullableInt64(SqliteDataReader row, int ordinal) => row.IsDBNull(ordinal) ? null : row.GetInt64(ordinal);
}
