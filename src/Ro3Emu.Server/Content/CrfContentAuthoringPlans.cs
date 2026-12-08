using Microsoft.Data.Sqlite;
using Ro3Emu.Panel;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Content;

internal sealed class CrfContentAuthoringGuard(bool allowBranch, long parent, CrfQuestActivationPlan? activation)
{
    internal int Bytes => 128 + (activation?.Bytes ?? 0);

    internal PanelCrfChangeResult? Check(SqliteConnection db, SqliteTransaction tx)
    {
        if (!allowBranch)
        {
            long latest = CrfContentSql.Latest(db, tx);
            if (latest != parent)
                return new(false, "stale-base", FormattableString.Invariant($"Latest revision is {latest}. Review it before staging from a new base."),
                    Latest: latest);
        }
        try { activation?.Validate(db, tx); }
        catch (InvalidOperationException error) { return new(false, "invalid-content", error.Message); }
        return null;
    }
}

internal sealed class CrfContentPreviewRead(CrfContentAuthoringGuard guard) : DbReadPlan
{
    internal override string Label => "crf/content-preview";
    internal override int Bytes => guard.Bytes;
    internal override object Execute(SqliteConnection db, SqliteTransaction tx) => guard.Check(db, tx) ?? new(true);
}

internal sealed class CrfContentGuardedStagePlan(CrfContentAuthoringGuard guard, CrfContentStagePlan stage) : DbPlan
{
    internal override string Label => "crf/content-guarded-stage";
    internal override int Bytes => guard.Bytes + stage.Bytes;
    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
        => guard.Check(db, tx) ?? new(true, Revision: (long)stage.Execute(db, tx));
}
