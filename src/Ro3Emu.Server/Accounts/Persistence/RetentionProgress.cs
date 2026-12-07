using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>Progression chain evidence that survives removal of the full intent and, later, the receipt.</summary>
internal sealed record RetentionProgress(long Sequence, string Operation, long Role, string Kind,
    long? BeforeRevision, long? AfterRevision, EconomyProgress? Before, EconomyProgress? After)
{
    internal static RetentionProgress Capture(long sequence, string operation, long role, string kind,
        long? beforeRevision, long? afterRevision, EconomyRewardEvidence? reward) => new(sequence, operation, role, kind,
        beforeRevision, afterRevision,
        reward is null ? null : new(reward.BeforeBaseLevel, reward.BeforeBaseExp, reward.BeforeJobLevel, reward.BeforeJobExp),
        reward is null ? null : new(reward.AfterBaseLevel, reward.AfterBaseExp, reward.AfterJobLevel, reward.AfterJobExp));

    internal string Save(SqliteConnection db, SqliteTransaction tx)
    {
        byte[] contents = JsonSerializer.SerializeToUtf8Bytes(this);
        using var insert = DbSql.Command(db, tx, "INSERT INTO economy_progress_witness(commit_seq,evidence) VALUES($seq,$evidence)");
        insert.Parameters.AddWithValue("$seq", Sequence);
        insert.Parameters.AddWithValue("$evidence", contents);
        insert.ExecuteNonQuery();
        return Convert.ToHexString(SHA256.HashData(contents));
    }

    internal static RetentionProgress ReadReceipt(SqliteConnection db, SqliteTransaction tx, RetentionIntegrity.Receipt receipt)
    {
        using var command = DbSql.Command(db, tx, "SELECT evidence FROM economy_progress_witness WHERE commit_seq=$seq");
        command.Parameters.AddWithValue("$seq", receipt.Sequence);
        if (command.ExecuteScalar() is not byte[] bytes || Convert.ToHexString(SHA256.HashData(bytes)) != receipt.ProgressHash)
            throw new InvalidDataException("Retained progression witness is missing or differs from the verified receipt.");
        var progress = Parse(bytes, receipt.Sequence);
        if (progress.Operation != receipt.Operation || progress.Role != receipt.Progress?.Role || progress.Kind != receipt.Kind)
            throw new InvalidDataException("Retained progression witness has a different operation or actor.");
        return progress;
    }

    internal static (string Hash, List<RetentionProgress> Witnesses) ReadRange(SqliteConnection db, SqliteTransaction tx, long first, long last)
    {
        using var command = DbSql.Command(db, tx, """
            SELECT commit_seq,evidence FROM economy_progress_witness WHERE commit_seq BETWEEN $first AND $last ORDER BY commit_seq
            """);
        command.Parameters.AddWithValue("$first", first);
        command.Parameters.AddWithValue("$last", last);
        using var rows = command.ExecuteReader();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var witnesses = new List<RetentionProgress>();
        while (rows.Read())
        {
            if (rows.GetValue(1) is not byte[] bytes) throw new InvalidDataException("Invalid progression witness storage.");
            witnesses.Add(Parse(bytes, rows.GetInt64(0)));
            hash.AppendData(SHA256.HashData(bytes));
        }
        return (Convert.ToHexString(hash.GetHashAndReset()), witnesses);
    }

    private static RetentionProgress Parse(byte[] bytes, long sequence)
    {
        var value = JsonSerializer.Deserialize<RetentionProgress>(bytes);
        if (value is null || value.Sequence != sequence || sequence <= 0 || value.Role < 0 ||
            string.IsNullOrWhiteSpace(value.Operation) || string.IsNullOrWhiteSpace(value.Kind) ||
            (value.BeforeRevision is null) != (value.AfterRevision is null) ||
            value.BeforeRevision < 0 || value.AfterRevision < value.BeforeRevision ||
            (value.Before is null) != (value.After is null) ||
            EconomyMutation.IsRewardCommand(value.Kind) != (value.Before is not null) ||
            !Valid(value.Before) || !Valid(value.After))
            throw new InvalidDataException("Invalid retained progression witness.");
        return value;
    }

    private static bool Valid(EconomyProgress? progress) =>
        progress is null or { BaseLevel: > 0, JobLevel: > 0, BaseExp: >= 0, JobExp: >= 0 };
}
