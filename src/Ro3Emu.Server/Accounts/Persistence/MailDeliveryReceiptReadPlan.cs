using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>Resolve a verified natural mail acknowledgement even after its letter leaves the mailbox.</summary>
internal sealed class MailDeliveryReceiptReadPlan(string sourceKey, long role, string deliveryKey,
    string semanticHash, EconomyCatalog catalog) : DbReadPlan
{
    internal override int Bytes => 256 + sourceKey.Length * 2 + deliveryKey.Length * 2;
    internal override string Label => "mail/delivery-replay";

    internal override object? Execute(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = DbSql.Command(db, tx, """
            SELECT operation_id FROM operation_source
            WHERE realm_id=(SELECT realm_id FROM economy_meta WHERE singleton=1) AND source_key=$source
            UNION
            SELECT operation_id FROM operation_receipt
            WHERE source_key=$source AND source_key >= 'mail/deliver/' AND source_key < 'mail/deliver0'
            UNION
            SELECT operation_id FROM mail_delivery_replay
            WHERE realm_id=(SELECT realm_id FROM economy_meta WHERE singleton=1) AND source_key=$source
            """);
        command.Parameters.AddWithValue("$source", sourceKey);
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        string operation = row.GetString(0);
        if (row.Read()) throw new InvalidDataException("Multiple committed mail deliveries claim the same source.");
        row.Close();

        var inspection = EconomyLedgerReader.InspectOperation(db, tx, catalog, operation);
        if (inspection.Corruption is { } corruption) throw new InvalidDataException(corruption);
        if (inspection.Receipt is not { Kind: MailReplayEvidence.CommandKind } receipt ||
            receipt.Source != sourceKey || receipt.Evidence == EconomyLegEvidence.LegacyUnavailable ||
            inspection.Mail is not { } claim)
            throw new InvalidDataException("Committed mail delivery has incomplete replay evidence.");
        if (claim.Role != role || claim.Key != deliveryKey || claim.SemanticHash != semanticHash)
            throw new EconomyOperationConflictException("Mail delivery source was already committed with another reward.");
        return claim.Letter;
    }
}
