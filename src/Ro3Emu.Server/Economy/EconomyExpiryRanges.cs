using System.Text.Json;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Economy;

/// <summary>
/// The ledger audit's account of receipts deleted by expiry (<c>economy_expiry</c>, Accounts.Persistence.ReceiptExpiryPlan,
/// issue #667). Each row says that exactly <c>expired</c> receipts in <c>[from_seq, to_seq]</c> were deleted. A sequence gap is
/// history only when every missing sequence falls in a row, and at the end each row must miss exactly its count, so a
/// receipt lost among the kept ones is still corruption.
/// </summary>
internal sealed class EconomyExpiryRanges
{
    private readonly record struct Range(long From, long To, long Expired, string? ProgressHash);
    private readonly Range[] _ranges;
    private readonly long[] _missing;
    private bool _expiredInWindow;

    private EconomyExpiryRanges(Range[] ranges)
    {
        _ranges = ranges;
        _missing = new long[ranges.Length];
    }

    internal static EconomyExpiryRanges Load(SqliteConnection db, SqliteTransaction tx,
        long committedThrough, List<EconomyIssue> issues)
    {
        var ranges = new List<Range>();
        if (EconomySchema.Has(db, tx, "economy_expiry"))
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            string progress = EconomySchema.Has(db, tx, "economy_expiry", "progress_hash") ? "progress_hash" : "NULL";
            command.CommandText = $"SELECT from_seq,to_seq,expired,{progress} FROM economy_expiry ORDER BY from_seq";
            using var row = command.ExecuteReader();
            long previous = 0;
            while (row.Read())
            {
                var (from, to, expired) = (row.GetInt64(0), row.GetInt64(1), row.GetInt64(2));
                if (from <= previous || to < from || to > committedThrough || expired <= 0 || expired > to - from + 1)
                    InvalidRange(from, issues);
                else
                {
                    ranges.Add(new(from, to, expired, row.IsDBNull(3) ? null : row.GetString(3)));
                    previous = to;
                }
            }
        }
        return new([.. ranges]);
    }

    /// <summary>Counts the missing sequences <paramref name="first"/>..<paramref name="last"/> against the rows covering them;
    /// false when any of them lies outside every row.</summary>
    internal bool Credit(long first, long last, long fromExclusive, List<long> progressGaps)
    {
        long covered = 0, next = first;
        for (int i = FirstEndingAtOrAfter(first); i < _ranges.Length && _ranges[i].From <= last; i++)
        {
            var range = _ranges[i];
            long start = Math.Max(first, range.From), end = Math.Min(last, range.To);
            long overlap = end - start + 1;
            if (overlap <= 0) continue;
            if (next < start && start - 1 > fromExclusive) progressGaps.Add(start - 1);
            if (range.ProgressHash is null && end > fromExclusive) progressGaps.Add(end);
            next = end == long.MaxValue ? end : end + 1;
            _missing[i] += overlap;
            _expiredInWindow |= end > fromExclusive;
            covered += overlap;
        }
        if (covered != last - first + 1 && next <= last && last > fromExclusive) progressGaps.Add(last);
        return covered == last - first + 1;
    }

    /// <summary>A historical closing cut can split a batch. The same database view still contains the rest
    /// of that batch, so validate its full count while reporting coverage only for gaps inside the cut.</summary>
    internal void Verify(SqliteConnection db, SqliteTransaction tx, long fromExclusive, long through,
        List<EconomyIssue> issues, List<RetentionProgress> progress)
    {
        for (int i = 0; i < _ranges.Length && _ranges[i].From <= through; i++)
        {
            var (from, to, expired, progressHash) = _ranges[i];
            long missing = _missing[i];
            if (to > through)
            {
                using var tail = EconomyLedgerReader.Command(db, tx,
                    "SELECT COUNT(*) FROM operation_receipt WHERE commit_seq>$through AND commit_seq<=$end");
                tail.Parameters.AddWithValue("$through", through);
                tail.Parameters.AddWithValue("$end", to);
                missing += to - through - (long)tail.ExecuteScalar()!;
            }
            if (missing != expired) InvalidRange(from, issues);
            if (progressHash is not null)
                VerifyProgress(db, tx, _ranges[i], fromExclusive, through, issues, progress);
        }
        if (_expiredInWindow)
            issues.Add(new(EconomyIssueKind.Coverage, "ledger/expired",
                "Requested range includes single-use receipts deleted after their retention window."));
    }

    private static void VerifyProgress(SqliteConnection db, SqliteTransaction tx, Range range, long fromExclusive, long through,
        List<EconomyIssue> issues, List<RetentionProgress> progress)
    {
        try
        {
            if (range.Expired != range.To - range.From + 1 || !RetentionIntegrity.IsHash(range.ProgressHash))
                throw new InvalidDataException();
            var (hash, witnesses) = RetentionProgress.ReadRange(db, tx, range.From, range.To);
            if (hash != range.ProgressHash || witnesses.Count != range.Expired) throw new InvalidDataException();
            progress.AddRange(witnesses.Where(w => w.Sequence > fromExclusive && w.Sequence <= through));
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or SqliteException)
        {
            issues.Add(new(EconomyIssueKind.Corruption, "progress/expiry/" + range.From,
                "Expiry range differs from its sealed progression witnesses."));
        }
    }

    private static void InvalidRange(long from, List<EconomyIssue> issues) =>
        issues.Add(new(EconomyIssueKind.Corruption, "ledger/expiry/" + from,
            "Expiry bounds overlap or exceed committed history, or missing receipts differ from the expiry count."));

    private int FirstEndingAtOrAfter(long sequence)
    {
        int low = 0, high = _ranges.Length;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (_ranges[mid].To < sequence) low = mid + 1; else high = mid;
        }
        return low;
    }
}
