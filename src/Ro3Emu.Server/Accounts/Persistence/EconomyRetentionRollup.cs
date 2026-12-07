using System.Globalization;
using System.Numerics;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>Checks the actual buckets before allowing a destructive ledger rollup.</summary>
internal static class EconomyRetentionRollup
{
    private readonly record struct Bucket(string Day, long AssetKind, long Asset, long Reason, long LegKind)
    {
        internal EconomyLegKind Kind => FitsEnum(LegKind) ? (EconomyLegKind)LegKind : default;
        internal string Key(string table) => $"{table}/{Day}/{Asset}/{Reason}";
    }

    private readonly record struct Totals(BigInteger Count, BigInteger Net, BigInteger Absolute)
    {
        public static Totals operator +(Totals left, Totals right) =>
            new(left.Count + right.Count, left.Net + right.Net, left.Absolute + right.Absolute);
        public static Totals operator -(Totals left, Totals right) =>
            new(left.Count - right.Count, left.Net - right.Net, left.Absolute - right.Absolute);
    }

    private readonly record struct Projection(bool Valid, Totals Global, Totals Owners, bool Complete)
    {
        internal bool Accepts(EconomyLegKind kind)
        {
            var remaining = Global - Owners;
            return Valid && (remaining == default || !Complete && ValidTotals(kind, remaining));
        }
    }

    /// <summary>Checks each touched bucket once per writer transaction. Only this batch updates its verified totals.</summary>
    internal sealed class PruningBatch(SqliteConnection db, SqliteTransaction tx)
    {
        private readonly Dictionary<Bucket, Projection> _verified = [];

        internal bool TryAdd(string operation)
        {
            var additions = ReadAdditions(db, tx, operation);
            if (additions is null) return false;
            foreach (var (bucket, added) in additions)
            {
                if (!_verified.TryGetValue(bucket, out var projection))
                {
                    using var cmd = ProjectionRows(db, tx, true, true, bucket);
                    using var row = cmd.ExecuteReader();
                    projection = row.Read() ? ReadProjection(row, bucket, null, out _) : new(true, default, default, true);
                    _verified.Add(bucket, projection);
                }
                if (!projection.Accepts(bucket.Kind) || !ValidTotals(bucket.Kind, projection.Global + added))
                    return false;
            }
            Add(db, tx, operation);
            foreach (var (bucket, added) in additions)
            {
                var projection = _verified[bucket];
                _verified[bucket] = projection with { Global = projection.Global + added, Owners = projection.Owners + added };
            }
            return true;
        }
    }

    private static Dictionary<Bucket, Totals>? ReadAdditions(SqliteConnection db, SqliteTransaction tx, string operation)
    {
        var totals = new Dictionary<Bucket, Totals>();
        using var cmd = DbSql.Command(db, tx, """
            SELECT strftime('%Y-%m-%d', recorded_utc_ms / 1000, 'unixepoch'),asset_kind,asset_id,reason_code,leg_kind,delta
            FROM economy_entry WHERE operation_id=$op
            """);
        cmd.Parameters.AddWithValue("$op", operation);
        using var row = cmd.ExecuteReader();
        while (row.Read())
        {
            if (row.IsDBNull(0)) return null;
            var bucket = ReadBucket(row);
            BigInteger delta = row.GetInt64(5);
            totals[bucket] = totals.GetValueOrDefault(bucket) + new Totals(1, delta, BigInteger.Abs(delta));
        }
        return totals;
    }

    internal static void ReadAggregates(SqliteConnection db, SqliteTransaction tx, List<EconomyIssue> issues)
    {
        bool hasGlobal = EconomySchema.Has(db, tx, "economy_daily_aggregate");
        bool hasOwners = EconomySchema.Has(db, tx, "economy_owner_daily_aggregate");
        if (!hasGlobal && !hasOwners) return;
        using var cmd = ProjectionRows(db, tx, hasGlobal, hasOwners, null);
        using var row = cmd.ExecuteReader();
        bool hasRow = row.Read();
        while (hasRow)
        {
            var bucket = ReadBucket(row);
            var projection = ReadProjection(row, bucket, issues, out hasRow);
            if (!projection.Accepts(bucket.Kind))
                issues.Add(new(EconomyIssueKind.Corruption, bucket.Key("economy_daily_aggregate"),
                    "Global daily rollup contradicts its owner projections."));
            else if (projection.Global != projection.Owners)
                issues.Add(new(EconomyIssueKind.Coverage, bucket.Key("economy_daily_aggregate"),
                    "Historical daily rollup includes amounts without established owner attribution."));
        }
    }

    private static SqliteCommand ProjectionRows(SqliteConnection db, SqliteTransaction tx, bool hasGlobal, bool hasOwners, Bucket? bucket)
    {
        const string Key = "day_utc,asset_kind,asset_id,reason_code,leg_kind";
        const string Totals = "entry_count,net_delta,abs_delta";
        string filter = bucket is null ? "" : " WHERE day_utc=$day AND asset_kind=$kind AND asset_id=$asset AND reason_code=$reason AND leg_kind=$leg";
        string complete = bucket is not null || EconomySchema.Has(db, tx, "economy_daily_aggregate", "owner_projection_complete")
            ? "owner_projection_complete" : "0";
        var selects = new List<string>(2);
        if (hasGlobal) selects.Add($"SELECT {Key},{Totals},{complete},NULL,NULL FROM economy_daily_aggregate{filter}");
        if (hasOwners) selects.Add($"SELECT {Key},{Totals},0,owner_kind,owner_id FROM economy_owner_daily_aggregate{filter}");
        string order = bucket is null ? $" ORDER BY {Key}" : "";
        var cmd = DbSql.Command(db, tx, string.Join(" UNION ALL ", selects) + order);
        if (bucket is { } key)
        {
            cmd.Parameters.AddWithValue("$day", key.Day);
            cmd.Parameters.AddWithValue("$kind", key.AssetKind);
            cmd.Parameters.AddWithValue("$asset", key.Asset);
            cmd.Parameters.AddWithValue("$reason", key.Reason);
            cmd.Parameters.AddWithValue("$leg", key.LegKind);
        }
        return cmd;
    }

    // Typed SQLite getters can coerce stored values. Read keys without coercion before grouping or validating.
    private static Bucket ReadBucket(SqliteDataReader row) =>
        new(row.GetValue(0) as string ?? "<invalid UTC day>", ReadBucketInteger(row, 1),
            ReadBucketInteger(row, 2), ReadBucketInteger(row, 3), ReadBucketInteger(row, 4));

    private static long ReadBucketInteger(SqliteDataReader row, int column) =>
        row.GetValue(column) is long value ? value : 0;

    private static Projection ReadProjection(SqliteDataReader row, Bucket bucket, List<EconomyIssue>? issues, out bool hasRow)
    {
        bool valid = true, complete = true;
        Totals global = default, owners = default;
        do
        {
            bool owned = !row.IsDBNull(9);
            string table = owned ? "economy_owner_daily_aggregate" : "economy_daily_aggregate";
            if (!ValidRow(row, bucket, owned, out var totals))
            {
                issues?.Add(new(EconomyIssueKind.Corruption, bucket.Key(table),
                    "Daily rollup contains an invalid day, denomination, reason, owner or total."));
                valid = false;
            }
            if (owned) owners += totals;
            else
            {
                global = totals;
                complete = row.GetValue(8) is 1L;
            }
        } while ((hasRow = row.Read()) && ReadBucket(row) == bucket);
        return new(valid, global, owners, complete);
    }

    private static bool ValidRow(SqliteDataReader row, Bucket bucket, bool owned, out Totals totals)
    {
        totals = default;
        if (row.GetValue(5) is not long count || row.GetValue(6) is not long net || row.GetValue(7) is not long absolute)
            return false;
        totals = new(count, net, absolute);
        return DateOnly.TryParseExact(bucket.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
            FitsEnum(bucket.AssetKind) && Enum.IsDefined((EconomyAssetKind)bucket.AssetKind) && bucket.Asset > 0 &&
            FitsEnum(bucket.Reason) && EconomyReasonCatalog.Allows((EconomyReason)bucket.Reason, bucket.Kind) &&
            ValidTotals(bucket.Kind, totals) &&
            (owned
                ? row.GetValue(9) is long owner && FitsEnum(owner) && Enum.IsDefined((EconomyOwnerKind)owner) &&
                    row.GetValue(10) is string id && !string.IsNullOrWhiteSpace(id)
                : row.GetValue(8) is 0L or 1L);
    }

    private static bool FitsEnum(long value) => value is > 0 and <= int.MaxValue;

    private static bool ValidTotals(EconomyLegKind kind, Totals totals) =>
        totals is var (count, net, absolute) && count > 0 && count <= long.MaxValue && absolute >= 0 && absolute <= long.MaxValue &&
        net >= -absolute && net <= absolute && kind switch
        {
            EconomyLegKind.Source => net == absolute && absolute >= count,
            EconomyLegKind.Sink => net == -absolute && absolute >= count,
            EconomyLegKind.Transfer => absolute >= count && (absolute & 1) == (net & 1) &&
                (BigInteger.Abs(net) == absolute || count >= 2),
            EconomyLegKind.Metadata => net == 0 && absolute == 0,
            _ => false
        };

    /// <summary>The legs about to be pruned, summed per day into economy_daily_aggregate and per owner and day into
    /// economy_owner_daily_aggregate, in the transaction that deletes them.</summary>
    private static void Add(SqliteConnection db, SqliteTransaction tx, string operation)
    {
        using (var agg = DbSql.Command(db, tx, """
            INSERT INTO economy_daily_aggregate(day_utc, asset_kind, asset_id, reason_code, leg_kind, entry_count, net_delta, abs_delta, owner_projection_complete)
            SELECT strftime('%Y-%m-%d', recorded_utc_ms / 1000, 'unixepoch'),
                   asset_kind, asset_id, reason_code, leg_kind,
                   COUNT(*), SUM(delta), SUM(ABS(delta)), 1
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
