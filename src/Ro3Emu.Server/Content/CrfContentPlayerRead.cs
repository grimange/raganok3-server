using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Content;

internal sealed class CrfContentPlayerRead(long role = 0, string? name = null) : DbReadPlan
{
    internal override string Label => "crf/content-player";
    internal override int Bytes => 16384;

    internal override object? Execute(SqliteConnection db, SqliteTransaction tx)
    {
        if (Progress(db, tx) is not { } saved) return null;
        return new
        {
            role = FormattableString.Invariant($"{saved.Role}"), progress = saved.Progress,
            receipts = Receipts(db, tx, saved.Role), obligations = Obligations(db, tx, saved.Role)
        };
    }

    private (long Role, object Progress)? Progress(SqliteConnection db, SqliteTransaction tx)
    {
        const string Query = "SELECT name,career,level,job_level,exp,job_exp,crf_quests,id FROM role WHERE deleted_time=0 AND ";
        using var command = DbSql.Command(db, tx, Query + (name == null ? "id=$key" : "name=$key COLLATE NOCASE"));
        command.Parameters.AddWithValue("$key", name == null ? role : name);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return (reader.GetInt64(7), new
        {
            name = reader.GetString(0), career = reader.GetInt64(1), level = reader.GetInt64(2), jobLevel = reader.GetInt64(3),
            exp = reader.GetInt64(4), jobExp = reader.GetInt64(5),
            quests = reader.IsDBNull(6) ? [] : CrfQuestProgress.ReadBook(reader.GetFieldValue<byte[]>(6))
        });
    }

    private static List<object> Receipts(SqliteConnection db, SqliteTransaction tx, long role)
    {
        using var command = ForRole(db, tx, """
            SELECT commit_seq,command_kind,source_key,leg_count,recorded_utc_ms
            FROM operation_receipt WHERE actor_role=$role ORDER BY commit_seq DESC LIMIT 50
            """, role);
        using var reader = command.ExecuteReader();
        List<object> rows = [];
        while (reader.Read()) rows.Add(new
        {
            sequence = reader.GetInt64(0), command = reader.GetString(1), source = reader.GetString(2), legs = reader.GetInt32(3),
            recordedUtcMs = reader.GetInt64(4)
        });
        return rows;
    }

    private static List<object> Obligations(SqliteConnection db, SqliteTransaction tx, long role)
    {
        using var command = ForRole(db, tx, """
            SELECT source_key,activated,completed FROM dungeon_reward_obligation
            WHERE role_id=$role AND source_key GLOB 'crf/*' ORDER BY completed,source_key LIMIT 50
            """, role);
        using var reader = command.ExecuteReader();
        List<object> rows = [];
        while (reader.Read()) rows.Add(new { source = reader.GetString(0), activated = reader.GetBoolean(1), completed = reader.GetBoolean(2) });
        return rows;
    }

    private static SqliteCommand ForRole(SqliteConnection db, SqliteTransaction tx, string sql, long role)
    {
        var command = DbSql.Command(db, tx, sql);
        command.Parameters.AddWithValue("$role", role);
        return command;
    }
}
