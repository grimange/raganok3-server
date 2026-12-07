using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>The natural delivery acknowledgement carried by an intact intent or its verified compacted projection.</summary>
internal static class MailReplayEvidence
{
    internal const string CommandKind = "mail/deliver";
    internal const string SourcePrefix = CommandKind + "/";

    internal sealed record Claim(long Role, string Key, string SemanticHash, string Letter);

    internal static string? SourceKey(long role, string deliveryKey)
    {
        if (deliveryKey.Length == 0) return null;
        string prefix = $"{SourcePrefix}{role}/";
        return prefix.Length + deliveryKey.Length <= 512 ? prefix + deliveryKey
            : prefix + "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deliveryKey)));
    }

    internal static Claim ReadIntent(byte[] payload, string source)
    {
        using var intent = JsonDocument.Parse(payload);
        Claim? claim = null;
        foreach (var evidence in intent.RootElement.GetProperty("Evidence").EnumerateArray())
        {
            if (!evidence.TryGetProperty("Json", out var stored) || stored.ValueKind != JsonValueKind.String) continue;
            using var detail = JsonDocument.Parse(stored.GetString()!);
            var root = detail.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("DeliverySemanticHash", out var hash)) continue;
            if (claim is not null) throw new InvalidDataException("Multiple mail delivery acknowledgements in one intent.");
            claim = new(root.GetProperty("Role").GetInt64(), root.GetProperty("DeliveryKey").GetString() ?? "",
                hash.GetString() ?? "", root.GetProperty("LetterId").GetString() ?? "");
        }
        return RequireValid(claim, source);
    }

    internal static Claim RequireValid(Claim? claim, string source) =>
        claim is { Role: > 0, Letter.Length: >= 1 and <= 32 } && claim.Letter.All(char.IsAsciiDigit) &&
        RetentionIntegrity.IsHash(claim.SemanticHash) && SourceKey(claim.Role, claim.Key) == source
            ? claim : throw new InvalidDataException("Mail delivery acknowledgement differs from its source or has invalid fields.");

    internal static Claim? ReadProjection(SqliteConnection db, SqliteTransaction tx, RetentionIntegrity.Receipt receipt)
    {
        using var cmd = DbSql.Command(db, tx, """
            SELECT realm_id,source_key,operation_id,role_id,delivery_key,semantic_hash,letter_id
            FROM mail_delivery_replay
            WHERE operation_id=$op OR (realm_id=$realm AND source_key=$source)
            """);
        cmd.Parameters.AddWithValue("$op", receipt.Operation);
        cmd.Parameters.AddWithValue("$realm", receipt.Realm);
        cmd.Parameters.AddWithValue("$source", receipt.Source);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return null;
        if (row.GetString(0) != receipt.Realm || row.GetString(1) != receipt.Source || row.GetString(2) != receipt.Operation)
            throw new InvalidDataException("Mail delivery projection points to a different receipt.");
        var claim = new Claim(row.GetInt64(3), row.GetString(4), row.GetString(5), row.GetString(6));
        if (row.Read()) throw new InvalidDataException("Multiple mail delivery projections for one receipt.");
        return claim;
    }

    internal static void Save(SqliteConnection db, SqliteTransaction tx, RetentionIntegrity.Receipt receipt, Claim claim)
    {
        using var cmd = DbSql.Command(db, tx, """
            INSERT INTO mail_delivery_replay(realm_id,source_key,operation_id,role_id,delivery_key,semantic_hash,letter_id)
            VALUES($realm,$source,$op,$role,$delivery,$hash,$letter)
            """);
        cmd.Parameters.AddWithValue("$realm", receipt.Realm);
        cmd.Parameters.AddWithValue("$source", receipt.Source);
        cmd.Parameters.AddWithValue("$op", receipt.Operation);
        cmd.Parameters.AddWithValue("$role", claim.Role);
        cmd.Parameters.AddWithValue("$delivery", claim.Key);
        cmd.Parameters.AddWithValue("$hash", claim.SemanticHash);
        cmd.Parameters.AddWithValue("$letter", claim.Letter);
        cmd.ExecuteNonQuery();
    }
}
