using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Rap.Mvap;
using Romsg;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Game.Bots;

internal sealed class MvapReceiptRead(RoleBinding binding, PendingQuest pending) : DbReadPlan
{
    internal override int Bytes => 1024;
    internal override string Label => "mvap/quest-proof";

    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = DbSql.Command(db, tx, """
            SELECT r.commit_seq,r.outcome,r.intent_payload,role.tasks,
                   (SELECT COUNT(*) FROM economy_entry e WHERE e.operation_id=r.operation_id),r.intent_hash,r.source_key
            FROM economy_meta m
            JOIN operation_source s ON s.realm_id=m.realm_id
            JOIN operation_receipt r ON r.operation_id=s.operation_id AND r.realm_id=m.realm_id AND r.source_key=s.source_key
            JOIN role ON role.id=r.actor_role
            WHERE m.singleton=1 AND m.realm_id=$realm AND s.source_key=$source AND r.actor_role=$role
              AND r.actor_account=$account AND role.account=$account AND r.command_kind='cd13e/quest-award' AND r.leg_count=0
            """);
        cmd.Parameters.AddWithValue("$realm", binding.Realm);
        cmd.Parameters.AddWithValue("$source", pending.Source.Key(binding.RoleId));
        cmd.Parameters.AddWithValue("$role", binding.RoleId);
        cmd.Parameters.AddWithValue("$account", binding.Account);
        using var row = cmd.ExecuteReader();
        if (row.Read())
            return row.GetInt64(4) == 0 && Valid(row)
                ? new QuestResult(pending.IntentId, pending.Source, Outcome.Committed, row.GetInt64(0),
                    pending.Source.Task == MvapOptions.PlotTask ? 6 : 0)
                : new QuestResult(pending.IntentId, pending.Source, Outcome.Unknown, 0, 0);
        row.Close();
        return new QuestResult(pending.IntentId, pending.Source,
            Unchanged(db, tx) ? Outcome.ProvenUnchanged : Outcome.Unknown, 0, 0);
    }

    private bool Unchanged(SqliteConnection db, SqliteTransaction tx)
    {
        if (pending.RoleEpoch < 0 || pending.PreProgress < 0) return false;
        // A missing receipt alone is ambiguous. In the same durable snapshot require both unchanged parts,
        // the same undeleted role lifecycle, and the absence of an exact claim even if receipt retention changed.
        using var cmd = DbSql.Command(db, tx, """
            SELECT r.tasks
            FROM role r
            JOIN role_lifecycle l ON l.role_id=r.id AND l.deleted=0 AND l.epoch=$epoch
            JOIN economy_meta m ON m.singleton=1 AND m.realm_id=$realm
            JOIN owner_revision t ON t.kind='role' AND t.id=r.id AND t.part='tasks' AND t.revision=$tasks
            JOIN owner_revision p ON p.kind='role' AND p.id=r.id AND p.part='progress' AND p.revision=$progress
            WHERE r.id=$role AND r.account=$account AND r.deleted_time=0
              AND NOT EXISTS (SELECT 1 FROM operation_source s WHERE s.realm_id=m.realm_id AND s.source_key=$source)
              AND NOT EXISTS (SELECT 1 FROM operation_receipt x WHERE x.realm_id=m.realm_id AND x.source_key=$source)
            """);
        cmd.Parameters.AddWithValue("$epoch", pending.RoleEpoch);
        cmd.Parameters.AddWithValue("$realm", binding.Realm);
        cmd.Parameters.AddWithValue("$tasks", pending.PreRevision);
        cmd.Parameters.AddWithValue("$progress", pending.PreProgress);
        cmd.Parameters.AddWithValue("$role", binding.RoleId);
        cmd.Parameters.AddWithValue("$account", binding.Account);
        cmd.Parameters.AddWithValue("$source", pending.Source.Key(binding.RoleId));
        return cmd.ExecuteScalar() is byte[] tasks &&
            DBTaskInfo.Parser.ParseFrom(tasks).CompleteTaskNum.GetValueOrDefault(pending.Source.Task) == 0;
    }

    private bool Valid(SqliteDataReader row)
    {
        var plot = pending.Source.Task == MvapOptions.PlotTask;
        if (row.IsDBNull(1) || row.IsDBNull(2) || row.IsDBNull(3)) return false;
        var outcomeBytes = (byte[])row.GetValue(1);
        var intentBytes = (byte[])row.GetValue(2);
        if (Convert.ToHexString(SHA256.HashData(intentBytes)) != row.GetString(5)) return false;
        using var result = JsonDocument.Parse(outcomeBytes);
        var outcome = result.RootElement;
        if (!outcome.TryGetProperty("MvapIntent", out var origin) || origin.GetGuid() != pending.IntentId ||
            outcome.GetProperty("Version").GetInt32() != 1 || outcome.GetProperty("Task").GetInt64() != pending.Source.Task ||
            outcome.GetProperty("Count").GetInt32() != 1 || outcome.GetProperty("AwardId").GetInt64() != (plot ? 10031102 : 10031101))
            return false;
        using var canonical = JsonDocument.Parse(intentBytes);
        var intent = canonical.RootElement;
        if (intent.GetProperty("SourceKey").GetString() != row.GetString(6) ||
            intent.GetProperty("OutcomeHash").GetString() != Convert.ToHexString(SHA256.HashData(outcomeBytes))) return false;
        var reward = intent.GetProperty("RewardEvidence");
        if (intent.GetProperty("Costs").GetArrayLength() != 0 || intent.GetProperty("Goods").GetArrayLength() != 0 ||
            reward.GetProperty("ResolvedBaseExp").GetInt64() != (plot ? 6 : 0))
            return false;
        return DBTaskInfo.Parser.ParseFrom((byte[])row.GetValue(3)).CompleteTaskNum.GetValueOrDefault(pending.Source.Task) == 1;
    }
}
