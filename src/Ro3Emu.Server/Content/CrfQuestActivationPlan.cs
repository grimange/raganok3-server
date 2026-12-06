using System.Text.Json;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Content;

/// <summary>Validates the selected shapes and remembers newly activated IDs before the host publishes any content.</summary>
internal sealed class CrfQuestActivationPlan((string Id, string Source, CrfQuestStateShape Shape)[] definitions) : DbPlan
{
    internal override string Label => "crf/quest-activation";
    internal override int Bytes => definitions.Sum(quest => quest.Source.Length + quest.Id.Length
        + quest.Shape.Targets.Sum(target => target.Key.Length + target.Value.Length)) * sizeof(char);

    internal override object Execute(SqliteConnection connection, SqliteTransaction transaction)
    {
        Check(connection, transaction, definitions, remember: true);
        return true;
    }

    internal void Validate(SqliteConnection db, SqliteTransaction tx) => Check(db, tx, definitions);

    internal static (string Id, string Source, CrfQuestStateShape Shape)[] Shapes(CrfCatalogue catalogue) =>
        [.. catalogue.Quests.Select(quest => (quest.Id.Qualified, quest.Source, quest.StateShape))];

    private static void Check(SqliteConnection connection, SqliteTransaction transaction,
        (string Id, string Source, CrfQuestStateShape Shape)[] definitions, bool remember = false)
    {
        if (definitions.Length == 0) return;
        var selected = definitions.ToDictionary(quest => quest.Id, StringComparer.Ordinal);
        foreach (var (id, source, shape) in definitions) CheckDefinition(connection, transaction, id, source, shape, remember);
        CheckRoleBooks(connection, transaction, selected);
    }

    private static void CheckDefinition(SqliteConnection db, SqliteTransaction tx, string id, string source, CrfQuestStateShape shape, bool remember)
    {
        using var read = DbSql.Command(db, tx, "SELECT state_shape FROM crf_quest_definition WHERE quest_id=$id");
        read.Parameters.AddWithValue("$id", id);
        if (read.ExecuteScalar() is string json)
        {
            var previous = JsonSerializer.Deserialize<CrfQuestStateShape>(json)
                ?? throw Refuse(id, source, "missing stored definition shape");
            if (shape.Incompatibility(previous) is { } reason)
                throw Refuse(id, source, reason);
            return;
        }

        if (!remember) return;
        using var insert = DbSql.Command(db, tx, "INSERT INTO crf_quest_definition (quest_id, state_shape) VALUES ($id, $shape)");
        insert.Parameters.AddWithValue("$id", id);
        insert.Parameters.AddWithValue("$shape", JsonSerializer.Serialize(shape));
        insert.ExecuteNonQuery();
    }

    private static void CheckRoleBooks(SqliteConnection db, SqliteTransaction tx,
        Dictionary<string, (string Id, string Source, CrfQuestStateShape Shape)> selected)
    {
        using var query = DbSql.Command(db, tx, "SELECT id, crf_quests FROM role WHERE crf_quests IS NOT NULL ORDER BY id");
        using var rows = query.ExecuteReader();
        while (rows.Read())
        {
            long role = rows.GetInt64(0);
            Dictionary<string, CrfQuestProgress> book;
            try { book = CrfQuestProgress.ReadBook(rows.GetFieldValue<byte[]>(1)); }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                throw new InvalidOperationException(FormattableString.Invariant($"Cannot read the CRF quest book for role {role}."), error);
            }

            foreach (var (id, progress) in book)
            {
                if (!selected.TryGetValue(id, out var quest)) continue;
                string? reason = progress == null ? "missing quest progress" : quest.Shape.Incompatibility(progress);
                if (reason != null) throw Refuse(id, quest.Source, FormattableString.Invariant($"role {role}: {reason}"));
            }
        }
    }

    private static InvalidOperationException Refuse(string id, string source, string reason) =>
        new($"CRF content pack {source}: incompatible quest '{id}': {reason}. Use its original shape or a new quest ID.");
}
