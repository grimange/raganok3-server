using System.Globalization;
using System.Numerics;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>Checks the actual buckets before allowing a destructive ledger rollup.</summary>
internal static class EconomyRetentionRollup
{
    private readonly record struct Bucket(string Day, long AssetKind, long Asset, long Reason, EconomyLegKind Kind,
        long OwnerKind, string Owner);
    private readonly record struct Totals(BigInteger Count, BigInteger Net, BigInteger Absolute)
    {
        public static Totals operator +(Totals left, Totals right) =>
            new(left.Count + right.Count, left.Net + right.Net, left.Absolute + right.Absolute);
    }

    internal static bool CanAdd(SqliteConnection db, SqliteTransaction tx, string operation)
    {
        var totals = new Dictionary<Bucket, Totals>();
        using (var cmd = DbSql.Command(db, tx, """
            SELECT strftime('%Y-%m-%d', recorded_utc_ms / 1000, 'unixepoch'),asset_kind,asset_id,reason_code,
                   leg_kind,owner_kind,owner_id,delta
            FROM economy_entry WHERE operation_id=$op
            """))
        {
            cmd.Parameters.AddWithValue("$op", operation);
            using var row = cmd.ExecuteReader();
            while (row.Read())
            {
                if (row.IsDBNull(0)) return false;
                var bucket = new Bucket(row.GetString(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3),
                    (EconomyLegKind)row.GetInt32(4), row.GetInt64(5), row.GetString(6));
                BigInteger delta = row.GetInt64(7);
                var leg = new Totals(1, delta, BigInteger.Abs(delta));
                var global = bucket with { OwnerKind = 0, Owner = "" };
                totals[bucket] = totals.GetValueOrDefault(bucket) + leg;
                totals[global] = totals.GetValueOrDefault(global) + leg;
            }
        }
        return totals.All(pair => CanAddToBucket(db, tx, pair.Key, pair.Value));
    }

    private static bool CanAddToBucket(SqliteConnection db, SqliteTransaction tx, Bucket bucket, Totals added)
    {
        bool owned = bucket.OwnerKind != 0;
        string table = owned ? "economy_owner_daily_aggregate" : "economy_daily_aggregate";
        string owner = owned ? " AND owner_kind=$ownerKind AND owner_id=$owner" : "";
        using var cmd = DbSql.Command(db, tx, $"""
            SELECT entry_count,net_delta,abs_delta FROM {table}
            WHERE day_utc=$day AND asset_kind=$kind AND asset_id=$asset AND reason_code=$reason AND leg_kind=$leg{owner}
            """);
        cmd.Parameters.AddWithValue("$day", bucket.Day);
        cmd.Parameters.AddWithValue("$kind", bucket.AssetKind);
        cmd.Parameters.AddWithValue("$asset", bucket.Asset);
        cmd.Parameters.AddWithValue("$reason", bucket.Reason);
        cmd.Parameters.AddWithValue("$leg", (int)bucket.Kind);
        if (owned)
        {
            cmd.Parameters.AddWithValue("$ownerKind", bucket.OwnerKind);
            cmd.Parameters.AddWithValue("$owner", bucket.Owner);
        }
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return ValidTotals(bucket.Kind, added);
        if (!ReadTotals(row, 0, out var current)) return false;
        return ValidTotals(bucket.Kind, current) && ValidTotals(bucket.Kind, current + added);
    }

    private static bool ReadTotals(SqliteDataReader row, int offset, out Totals totals)
    {
        if (row.GetValue(offset) is long count && row.GetValue(offset + 1) is long net && row.GetValue(offset + 2) is long absolute)
        {
            totals = new(count, net, absolute);
            return true;
        }
        totals = default;
        return false;
    }

    internal static void ReadAggregates(SqliteConnection db, SqliteTransaction tx, List<EconomyIssue> issues)
    {
        ReadAggregateTable(db, tx, issues, owned: false);
        ReadAggregateTable(db, tx, issues, owned: true);
    }

    private static void ReadAggregateTable(SqliteConnection db, SqliteTransaction tx, List<EconomyIssue> issues, bool owned)
    {
        string table = owned ? "economy_owner_daily_aggregate" : "economy_daily_aggregate";
        if (!EconomySchema.Has(db, tx, table)) return;
        string owner = owned ? ",owner_kind,owner_id" : "";
        using var cmd = DbSql.Command(db, tx,
            $"SELECT day_utc,asset_kind,asset_id,reason_code,leg_kind,entry_count,net_delta,abs_delta{owner} FROM {table}");
        using var row = cmd.ExecuteReader();
        while (row.Read())
        {
            string day = row.GetString(0);
            var kind = (EconomyLegKind)row.GetInt32(4);
            if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                !Enum.IsDefined((EconomyAssetKind)row.GetInt32(1)) || row.GetInt64(2) <= 0 ||
                !EconomyReasonCatalog.Allows((EconomyReason)row.GetInt32(3), kind) ||
                (!ReadTotals(row, 5, out var totals) || !ValidTotals(kind, totals)) ||
                owned && (!Enum.IsDefined((EconomyOwnerKind)row.GetInt32(8)) || string.IsNullOrWhiteSpace(row.GetString(9))))
                issues.Add(new(EconomyIssueKind.Corruption, $"{table}/{day}/{row.GetInt64(2)}/{row.GetInt32(3)}",
                    "Daily rollup contains an impossible denomination, reason, owner or total."));
        }
    }

    private static bool ValidTotals(EconomyLegKind kind, Totals totals) =>
        totals is var (count, net, absolute) && count > 0 && count <= long.MaxValue && absolute >= 0 && absolute <= long.MaxValue &&
        net >= -absolute && net <= absolute && kind switch
        {
            EconomyLegKind.Source => net == absolute && absolute >= count,
            EconomyLegKind.Sink => net == -absolute && absolute >= count,
            EconomyLegKind.Transfer => absolute >= count && (absolute & 1) == (net & 1),
            EconomyLegKind.Metadata => net == 0 && absolute == 0,
            _ => false
        };

    /// <summary>The legs about to be pruned, summed per day into economy_daily_aggregate and per owner and day into
    /// economy_owner_daily_aggregate, in the transaction that deletes them.</summary>
    internal static void Add(SqliteConnection db, SqliteTransaction tx, string operation)
    {
        using (var agg = DbSql.Command(db, tx, """
            INSERT INTO economy_daily_aggregate(day_utc, asset_kind, asset_id, reason_code, leg_kind, entry_count, net_delta, abs_delta)
            SELECT strftime('%Y-%m-%d', recorded_utc_ms / 1000, 'unixepoch'),
                   asset_kind, asset_id, reason_code, leg_kind,
                   COUNT(*), SUM(delta), SUM(ABS(delta))
            FROM economy_entry
            WHERE operation_id=$op
            GROUP BY 1, asset_kind, asset_id, reason_code, leg_kind
            ON CONFLICT(day_utc, asset_kind, asset_id, reason_code, leg_kind) DO UPDATE SET
                entry_count = entry_count + excluded.entry_count,
                net_delta = net_delta + excluded.net_delta,
                abs_delta = abs_delta + excluded.abs_delta
            """))
        {
            agg.Parameters.AddWithValue("$op", operation);
            agg.ExecuteNonQuery();
        }

        // The same legs per owner and day: the suspicion window and per-character totals read them past LedgerDays (issue #667).
        using (var owners = DbSql.Command(db, tx, """
            INSERT INTO economy_owner_daily_aggregate(owner_kind, owner_id, day_utc, asset_kind, asset_id, reason_code, leg_kind,
                entry_count, net_delta, abs_delta)
            SELECT owner_kind, owner_id, strftime('%Y-%m-%d', recorded_utc_ms / 1000, 'unixepoch'),
                   asset_kind, asset_id, reason_code, leg_kind, COUNT(*), SUM(delta), SUM(ABS(delta))
            FROM economy_entry
            WHERE operation_id=$op
            GROUP BY owner_kind, owner_id, 3, asset_kind, asset_id, reason_code, leg_kind
            ON CONFLICT(owner_kind, owner_id, day_utc, asset_kind, asset_id, reason_code, leg_kind) DO UPDATE SET
                entry_count = entry_count + excluded.entry_count,
                net_delta = net_delta + excluded.net_delta,
                abs_delta = abs_delta + excluded.abs_delta
            """))
        {
            owners.Parameters.AddWithValue("$op", operation);
            owners.ExecuteNonQuery();
        }
    }
}
