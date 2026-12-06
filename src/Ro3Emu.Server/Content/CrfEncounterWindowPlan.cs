using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Content;

/// <summary>Desktop-only activation ownership. A committed window stays spent across process restarts.</summary>
internal sealed class CrfEncounterWindowPlan(string id, long scene, long line, int day) : DbPlan
{
    internal override string Label => "crf/encounter-window";
    internal override int Bytes => id.Length * sizeof(char) + 3 * sizeof(long);

    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        using var sql = DbSql.Command(db, tx, """
            INSERT INTO crf_encounter_window (encounter_id, scene_id, line_id, game_day)
            VALUES ($id, $scene, $line, $day)
            ON CONFLICT (encounter_id, scene_id, line_id) DO UPDATE SET game_day = excluded.game_day
            WHERE crf_encounter_window.game_day < excluded.game_day;
            """);
        sql.Parameters.AddWithValue("$id", id);
        sql.Parameters.AddWithValue("$scene", scene);
        sql.Parameters.AddWithValue("$line", line);
        sql.Parameters.AddWithValue("$day", day);
        return sql.ExecuteNonQuery() == 1;
    }

    internal sealed record Spent(string Id, long Scene, int Line, int Day);

    internal sealed class Initialize(int today) : DbPlan
    {
        internal override string Label => "crf/encounter-init";
        internal override int Bytes => sizeof(int);

        internal override object Execute(SqliteConnection db, SqliteTransaction tx)
        {
            using var sql = DbSql.Command(db, tx, """
                CREATE TABLE IF NOT EXISTS crf_encounter_window (
                    encounter_id TEXT NOT NULL,
                    scene_id INTEGER NOT NULL,
                    line_id INTEGER NOT NULL,
                    game_day INTEGER NOT NULL,
                    PRIMARY KEY (encounter_id, scene_id, line_id)
                ) WITHOUT ROWID;
                """);
            sql.ExecuteNonQuery();
            using var read = DbSql.Command(db, tx, """
                SELECT encounter_id, scene_id, line_id, game_day FROM crf_encounter_window WHERE game_day >= $today;
                """);
            read.Parameters.AddWithValue("$today", today);
            using var rows = read.ExecuteReader();
            List<Spent> spent = [];
            while (rows.Read()) spent.Add(new(rows.GetString(0), rows.GetInt64(1), rows.GetInt32(2), rows.GetInt32(3)));
            return spent.ToArray();
        }
    }
}
