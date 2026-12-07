using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Accounts.Persistence;

internal readonly record struct ProgressRevision(long Role, long Before, long After)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Epoch { get; init; }
    internal bool IsValid => Role > 0 && Epoch is null or > 0 && Before >= 0 && After >= Before && After - Before <= 1;
}

/// <summary>Progression chain evidence that survives removal of the full intent and, later, the receipt.</summary>
internal sealed record RetentionProgress(long Sequence, string Operation, long Role, string Kind,
    long? BeforeRevision, long? AfterRevision, EconomyProgress? Before, EconomyProgress? After)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProgressRevision[]? OtherRoles { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Epoch { get; init; }

    internal static RetentionProgress Capture(long sequence, string operation, long role, string kind,
        IReadOnlyList<ProgressRevision> revisions, EconomyRewardEvidence? reward)
    {
        var actor = revisions.FirstOrDefault(r => r.Role == role);
        var others = revisions.Where(r => r.Role != role).OrderBy(r => r.Role).ToArray();
        return new(sequence, operation, role, kind, actor.Role > 0 ? actor.Before : null, actor.Role > 0 ? actor.After : null,
            reward is null ? null : new(reward.BeforeBaseLevel, reward.BeforeBaseExp, reward.BeforeJobLevel, reward.BeforeJobExp),
            reward is null ? null : new(reward.AfterBaseLevel, reward.AfterBaseExp, reward.AfterJobLevel, reward.AfterJobExp))
        {
            OtherRoles = others.Length > 0 ? others : null,
            Epoch = actor.Epoch
        };
    }

    internal string Save(SqliteConnection db, SqliteTransaction tx)
    {
        byte[] contents = JsonSerializer.SerializeToUtf8Bytes(this);
        using var insert = DbSql.Command(db, tx, "INSERT INTO economy_progress_witness(commit_seq,evidence) VALUES($seq,$evidence)");
        insert.Parameters.AddWithValue("$seq", Sequence);
        insert.Parameters.AddWithValue("$evidence", contents);
        insert.ExecuteNonQuery();
        return Convert.ToHexString(SHA256.HashData(contents));
    }

    internal static RetentionProgress? ReadReceipt(RetentionIntegrity.Receipt receipt, long role, object stored)
    {
        if (receipt.ProgressHash is null) return null;
        if (stored is not byte[] bytes || Convert.ToHexString(SHA256.HashData(bytes)) != receipt.ProgressHash)
            throw new InvalidDataException("Retained progression witness is missing or differs from the verified receipt.");
        var progress = Parse(bytes, receipt.Sequence);
        if (progress.Operation != receipt.Operation || progress.Role != role || progress.Kind != receipt.Kind)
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
            value.Epoch is not null && value.BeforeRevision is null ||
            value.BeforeRevision is long before && value.AfterRevision is long after &&
                !(new ProgressRevision(value.Role, before, after) { Epoch = value.Epoch }).IsValid ||
            value.OtherRoles is { } others && (others.Any(r => !r.IsValid || r.Role == value.Role) ||
                others.Select(r => r.Role).Distinct().Count() != others.Length) ||
            (value.Before is null) != (value.After is null) ||
            EconomyMutation.IsRewardCommand(value.Kind) != (value.Before is not null) ||
            !Valid(value.Before) || !Valid(value.After))
            throw new InvalidDataException("Invalid retained progression witness.");
        return value;
    }

    private static bool Valid(EconomyProgress? progress) =>
        progress is null or { BaseLevel: > 0, JobLevel: > 0, BaseExp: >= 0, JobExp: >= 0 };
}
