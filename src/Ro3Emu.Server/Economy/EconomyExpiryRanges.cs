using Microsoft.Data.Sqlite;

namespace Ro3Emu.Server.Economy;

/// <summary>
/// The ledger audit's account of receipts deleted by expiry (<c>economy_expiry</c>, Accounts.Persistence.ReceiptExpiryPlan,
/// issue #667). Each row says that exactly <c>expired</c> receipts in <c>[from_seq, to_seq]</c> were deleted. A sequence gap is
/// history only when every missing sequence falls in a row, and at the end each row must miss exactly its count, so a
/// receipt lost among the kept ones is still corruption.
/// </summary>
internal sealed class EconomyExpiryRanges
{
    private readonly (long From, long To, long Expired)[] _ranges;
    private readonly long[] _missing;
    private bool _expiredInWindow;

    private EconomyExpiryRanges((long From, long To, long Expired)[] ranges)
    {
        _ranges = ranges;
        _missing = new long[ranges.Length];
    }

    internal static EconomyExpiryRanges Load(SqliteConnection db, SqliteTransaction tx,
        long committedThrough, List<EconomyIssue> issues)
    {
        var ranges = new List<(long, long, long)>();
        if (EconomySchema.Has(db, tx, "economy_expiry"))
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "SELECT from_seq,to_seq,expired FROM economy_expiry ORDER BY from_seq";
            using var row = command.ExecuteReader();
            long previous = 0;
            while (row.Read())
            {
                var (from, to, expired) = (row.GetInt64(0), row.GetInt64(1), row.GetInt64(2));
                if (from <= previous || to < from || to > committedThrough || expired <= 0 || expired > to - from + 1)
                    InvalidRange(from, issues);
                else
                {
                    ranges.Add((from, to, expired));
                    previous = to;
                }
            }
        }
        return new([.. ranges]);
    }

    /// <summary>Counts the missing sequences <paramref name="first"/>..<paramref name="last"/> against the rows covering them;
    /// false when any of them lies outside every row.</summary>
    internal bool Credit(long first, long last, long fromExclusive)
    {
        long covered = 0;
        for (int i = FirstEndingAtOrAfter(first); i < _ranges.Length && _ranges[i].From <= last; i++)
        {
            long overlap = Math.Min(last, _ranges[i].To) - Math.Max(first, _ranges[i].From) + 1;
            if (overlap <= 0) continue;
            _missing[i] += overlap;
            _expiredInWindow |= Math.Min(last, _ranges[i].To) > fromExclusive;
            covered += overlap;
        }
        return covered == last - first + 1;
    }

    /// <summary>A historical closing cut can split a batch. The same database view still contains the rest
    /// of that batch, so validate its full count while reporting coverage only for gaps inside the cut.</summary>
    internal void Verify(SqliteConnection db, SqliteTransaction tx, long through, List<EconomyIssue> issues)
    {
        for (int i = 0; i < _ranges.Length && _ranges[i].From <= through; i++)
        {
            var (from, to, expired) = _ranges[i];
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
        }
        if (_expiredInWindow)
            issues.Add(new(EconomyIssueKind.Coverage, "ledger/expired",
                "Requested range includes single-use receipts deleted after their retention window."));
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
