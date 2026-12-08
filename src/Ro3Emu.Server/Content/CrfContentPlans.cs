using Microsoft.Data.Sqlite;
using Ro3Emu.Panel;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Content;

internal sealed class CrfContentSchemaPlan : DbPlan
{
    internal override string Label => "crf/content-schema";
    internal override int Bytes => 1536;
    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        SchemaSql.Execute(db, tx, """
            CREATE TABLE IF NOT EXISTS crf_content_revision (
                id INTEGER PRIMARY KEY, parent INTEGER NOT NULL REFERENCES crf_content_revision(id),
                created_utc INTEGER NOT NULL, author TEXT NOT NULL);
            INSERT OR IGNORE INTO crf_content_revision(id,parent,created_utc,author) VALUES(0,0,0,'');
            CREATE TABLE IF NOT EXISTS crf_content_manifest (
                digest TEXT PRIMARY KEY, body BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS crf_content_slot (
                revision INTEGER NOT NULL REFERENCES crf_content_revision(id),
                slot TEXT NOT NULL, digest TEXT NOT NULL REFERENCES crf_content_manifest(digest),
                PRIMARY KEY(revision,slot));
            CREATE TABLE IF NOT EXISTS crf_content_selection (
                singleton INTEGER PRIMARY KEY CHECK(singleton=1),
                revision INTEGER NOT NULL REFERENCES crf_content_revision(id));
            INSERT OR IGNORE INTO crf_content_selection(singleton,revision) VALUES(1,0);
            """);
        return true;
    }
}

internal sealed record CrfStoredPack(string Slot, byte[] Body);
internal sealed record CrfStoredRevision(PanelCrfRevisionInfo Info, CrfStoredPack[] Packs);

internal static class CrfContentSql
{
    internal const int HistoryPageSize = 25;

    internal static long Latest(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = DbSql.Command(db, tx, "SELECT MAX(id) FROM crf_content_revision");
        return (long)(command.ExecuteScalar() ?? throw new InvalidDataException("Missing CRF content history."));
    }

    internal static long Selected(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = DbSql.Command(db, tx, "SELECT revision FROM crf_content_selection WHERE singleton=1");
        return (long)(command.ExecuteScalar() ?? throw new InvalidDataException("Missing CRF content selection."));
    }

    internal static PanelCrfRevisionInfo? Find(SqliteConnection db, SqliteTransaction tx, long id)
    {
        using var command = DbSql.Command(db, tx, "SELECT id,parent,created_utc,author FROM crf_content_revision WHERE id=$id");
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadInfo(reader) : null;
    }

    internal static PanelCrfRevisionInfo ReadInfo(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3));

    internal static IReadOnlyList<PanelCrfRevisionInfo> History(SqliteConnection db, SqliteTransaction tx, long? before)
    {
        using var command = DbSql.Command(db, tx, """
            SELECT id,parent,created_utc,author FROM crf_content_revision
            WHERE $before IS NULL OR id < $before ORDER BY id DESC LIMIT $limit
            """);
        command.Parameters.AddWithValue("$before", (object?)before ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", HistoryPageSize);
        using var reader = command.ExecuteReader();
        List<PanelCrfRevisionInfo> revisions = [];
        while (reader.Read()) revisions.Add(ReadInfo(reader));
        return revisions;
    }
}

internal sealed class CrfContentHistoryRead(long? before) : DbReadPlan
{
    internal override string Label => "crf/content-history";
    internal override int Bytes => 4096;
    internal override object Execute(SqliteConnection db, SqliteTransaction tx) => CrfContentSql.History(db, tx, before);
}

internal sealed class CrfContentOverviewRead(long? running) : DbReadPlan
{
    internal override string Label => "crf/content-overview";
    internal override int Bytes => 4096;
    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
        => new PanelCrfOverview(running, CrfContentSql.Selected(db, tx), CrfContentSql.History(db, tx, null));
}

internal sealed class CrfContentRevisionRead(long? id = null) : DbReadPlan
{
    internal override string Label => "crf/content-revision";
    internal override int Bytes => 4096;
    internal override object? Execute(SqliteConnection db, SqliteTransaction tx)
    {
        long revision = id ?? CrfContentSql.Selected(db, tx);
        if (CrfContentSql.Find(db, tx, revision) is not { } info) return null;
        using var command = DbSql.Command(db, tx, """
            SELECT s.slot,m.body FROM crf_content_slot s JOIN crf_content_manifest m ON m.digest=s.digest
            WHERE s.revision=$revision ORDER BY s.slot
            """);
        command.Parameters.AddWithValue("$revision", revision);
        using var reader = command.ExecuteReader();
        List<CrfStoredPack> packs = [];
        while (reader.Read()) packs.Add(new(reader.GetString(0), reader.GetFieldValue<byte[]>(1)));
        return new CrfStoredRevision(info, [.. packs]);
    }
}

internal sealed class CrfContentManifestRead(long id, string slot) : DbReadPlan
{
    internal override string Label => "crf/content-manifest";
    internal override int Bytes => 1024;
    internal override object? Execute(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = DbSql.Command(db, tx, """
            SELECT m.body FROM crf_content_slot s JOIN crf_content_manifest m ON m.digest=s.digest
            WHERE s.revision=$id AND s.slot=$slot
            """);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$slot", slot);
        return command.ExecuteScalar();
    }
}

internal sealed class CrfContentStagePlan(long parent, string slot, byte[]? body, string? digest, long now, string admin) : DbPlan
{
    internal override string Label => "crf/content-stage";
    internal override int Bytes => 1024 + (body?.Length ?? 0);
    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        if (CrfContentSql.Find(db, tx, parent) == null)
            throw new PanelRefusalException("Base revision was not found. Open an existing revision and try again.");
        CheckSlot(db, tx);
        long revision = CreateRevision(db, tx);
        CopySlots(db, tx, revision);
        if (body != null) InsertManifest(db, tx, revision);
        AdminAudit.Insert(db, tx, now, admin, "crf-stage", FormattableString.Invariant($"{revision}"),
            FormattableString.Invariant($"Base {parent}. {(body == null ? "Removed" : "Saved")} {slot}."));
        return revision;
    }

    private void CheckSlot(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = DbSql.Command(db, tx,
            "SELECT COUNT(*),COUNT(CASE WHEN slot=$slot THEN 1 END) FROM crf_content_slot WHERE revision=$parent");
        command.Parameters.AddWithValue("$slot", slot);
        command.Parameters.AddWithValue("$parent", parent);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException("Missing CRF slot counts.");
        bool exists = reader.GetInt64(1) != 0;
        if (body == null && !exists)
            throw new PanelRefusalException("That slot is absent from the base revision. Choose a slot listed in the revision.");
        if (body != null && !exists && reader.GetInt64(0) >= CrfPackLoader.MaxPacks)
            throw new PanelRefusalException($"A revision can hold at most {CrfPackLoader.MaxPacks} pack slots.");
    }

    private long CreateRevision(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = DbSql.Command(db, tx, """
            INSERT INTO crf_content_revision(parent,created_utc,author) VALUES($parent,$now,$author) RETURNING id
            """);
        command.Parameters.AddWithValue("$parent", parent);
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$author", admin);
        return (long)(command.ExecuteScalar() ?? throw new InvalidDataException("Missing new CRF revision ID."));
    }

    private void CopySlots(SqliteConnection db, SqliteTransaction tx, long revision)
    {
        using var command = DbSql.Command(db, tx, """
            INSERT INTO crf_content_slot(revision,slot,digest)
            SELECT $revision,slot,digest FROM crf_content_slot WHERE revision=$parent AND slot<>$slot
            """);
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue("$parent", parent);
        command.Parameters.AddWithValue("$slot", slot);
        command.ExecuteNonQuery();
    }

    private void InsertManifest(SqliteConnection db, SqliteTransaction tx, long revision)
    {
        using var command = DbSql.Command(db, tx, """
            INSERT OR IGNORE INTO crf_content_manifest(digest,body) VALUES($digest,$body);
            INSERT INTO crf_content_slot(revision,slot,digest) VALUES($revision,$slot,$digest);
            """);
        command.Parameters.AddWithValue("$digest", digest);
        command.Parameters.AddWithValue("$body", body);
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue("$slot", slot);
        command.ExecuteNonQuery();
    }
}

internal sealed class CrfContentSelectPlan(long id, long expected, long now, string admin, CrfQuestActivationPlan activation) : DbPlan
{
    internal override string Label => "crf/content-select";
    internal override int Bytes => 1024 + activation.Bytes;
    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        if (CrfContentSql.Selected(db, tx) != expected)
            throw new PanelRefusalException("Publication changed. Refresh the selected revision and try again.");
        activation.Validate(db, tx);
        if (id == expected) return true;
        using var command = DbSql.Command(db, tx, "UPDATE crf_content_selection SET revision=$revision WHERE singleton=1");
        command.Parameters.AddWithValue("$revision", id);
        command.ExecuteNonQuery();
        AdminAudit.Insert(db, tx, now, admin, "crf-select", FormattableString.Invariant($"{id}"),
            FormattableString.Invariant($"Previous selection {expected}. Applies on restart."));
        return true;
    }
}

internal sealed class CrfContentShapeRead(CrfQuestActivationPlan activation) : DbReadPlan
{
    internal override string Label => "crf/content-shapes";
    internal override int Bytes => activation.Bytes;
    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        activation.Validate(db, tx);
        return true;
    }
}
