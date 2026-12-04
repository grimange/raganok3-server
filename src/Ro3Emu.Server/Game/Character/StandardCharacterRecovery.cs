using System.Text.Json;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Economy;
using static Ro3Emu.Server.Game.CharacterService;

namespace Ro3Emu.Server.Game;

/// <summary>Original-profile item conversions, timed-item migration and legacy Job EXP settlement.</summary>
internal sealed partial class StandardCharacterRecovery(CharacterService character, RoleStore roles, AwardService awards, GameData data, ILogger<StandardCharacterRecovery> log) : IRoleLifecycle
{
    public void RegisterLifecycle(RoleLifecycleBuilder builder)
    {
        builder.OnLoad(RoleLifecycleOrder.LoadLegacyPass, "StandardCharacterRecovery.BlueCards", MigrateBlueCardPlaceholdersAsync);
        builder.OnLogin(RoleLifecycleOrder.LoginCharacterJobExp, "StandardCharacterRecovery.JobExp", CatchUpJobExpAsync);
    }

    /// <summary>
    /// (inferred) Characters that claimed BattlePass level 27 before AwardService replaced placeholder 1255010
    /// ("Blue Cards") keep an unusable, undiscardable item in inventory. Swap every stack for rolled Blue Cards from
    /// DropGroupConfig 203000 at login, before 5009 bag sync and 5057 card library reconciliation.
    /// </summary>
    private async Task MigrateBlueCardPlaceholdersAsync(GameSession session)
    {
        if (session.Role is not { } role || session.Progress is not { } progress) return;
        var placeholders = session.Items.Where(i => i.Entry == AwardService.BlueCardPlaceholderItemId && i.Stack > 0).ToList();
        if (placeholders.Count == 0) return;
        int total = checked((int)placeholders.Sum(i => (long)i.Stack));
        if (!awards.TryRollBlueCards(progress, total, out var rolled)) return;

        var before = session.Items.Select(i => i.Clone()).ToList();
        var staged = session.Items.Where(i => i.Entry != AwardService.BlueCardPlaceholderItemId || i.Stack <= 0)
            .Select(i => i.Clone()).ToList();
        var gained = new List<(int Entry, int Count)>();
        var original = session.Items;
        session.Items = staged;
        try
        {
            foreach (var grant in rolled)
            {
                character.AddItemCore(session, grant.Entry, grant.Count, out bool currency, persist: false, notifyItemGained: false, bind: grant.BindType);
                if (!currency) gained.Add((grant.Entry, grant.Count));
            }
        }
        finally { session.Items = original; }

        var tx = roles.NewTransaction();
        int receipt = tx.ItemDelta(role.Id, before, staged);
        tx.WithEconomy(character.FamilyEconomy(session, BlueCardMigrationEconomyKind,
            [(AwardService.BlueCardPlaceholderItemId, total)], gained,
            new { Operation = "blue-card-migration", Replaced = total, Grants = gained }));
        await roles.CommitAsync(tx, "character/blue-card-migration", receipts =>
        {
            var guids = (long[])receipts[receipt]!;
            for (int i = 0; i < staged.Count; i++) staged[i].Guid = guids[i];
            session.Items = staged;
        });
        foreach (var (entry, count) in gained) foreach (var handler in character.ItemGained.Handlers) handler(session, entry, count);
    }

    /// <summary>
    /// (inferred) An _iTimeBoundEnum 1 instance obtained while the end was not stored has none, and the client shows it as
    /// expired (AcquireExpiry). It was never usable, so it gets one full duration from this login; the stored end makes
    /// this happen once.
    /// </summary>
    internal void MigrateAcquireTimeBoundItems(GameSession session)
    {
        var stamped = new Dictionary<long, InvItem>();
        foreach (var old in session.Items.Where(i => i.BindExpire == 0))
            if (character.AcquireExpiry(old.Entry) is var end and not 0)
            {
                var item = old.Clone();
                item.BindExpire = end;
                stamped[item.Guid] = item;
            }
        if (stamped.Count == 0) return;
        var builder = roles.NewTransaction();
        foreach (var item in stamped.Values) builder.ItemUpdate(item);
        roles.Commit(builder, "character/time-bound-migration");
        session.Items = [.. session.Items.Select(i => stamped.GetValueOrDefault(i.Guid, i))];
    }

    /// <summary>
    /// Job EXP for roles older than <see cref="CharacterService.JobExpFromBase"/>. (Not original: it repairs this server's earlier rule.)
    /// Their quests paid no Job EXP, so a role can stand at Base 30 far below the Job 40 that Job Advance asks with it, and
    /// from now on kills bring only their share. At its first login since the rule a role's debt is frozen: what its total
    /// Base EXP should have brought, less the Job EXP it earned. The current rank is paid as far as it has room, and the rest
    /// with each job advance. The debt is never worked out again, so EXP lost later at a rank's cap is not refunded, and
    /// nobody loses Job EXP it already has.
    /// </summary>
    private async Task CatchUpJobExpAsync(GameSession session)
    {
        long role = session.Role!.Id;
        if (roles.LoadJobExpCatchUp(role) is { Length: > 0 } stored)
        {
            if (JsonSerializer.Deserialize<JobExpCatchUpState>(stored)?.Remaining > 0) await PayJobExpCatchUpAsync(session);
            return;
        }
        using var held = await LockAsync(session);
        var progress = session.Progress!;
        long owed = JobExpOwed(progress);
        long paid = Math.Min(owed, JobExpRoom(progress));
        var state = new JobExpCatchUpState { Granted = paid, Remaining = owed - paid, Rank = character.JobRank(progress.Career) };
        try
        {
            if (paid <= 0) roles.SaveJobExpCatchUp(role, JsonSerializer.SerializeToUtf8Bytes(state));
            else await GrantJobExpCatchUpAsync(session, paid, $"job-exp-catchup/{role}", state);
        }
        catch (EconomyOperationConflictException)
        {
            // The natural source allows one first grant per role, whatever happened to its marker.
            LogJobExpCaughtUp(log, role);
            roles.SaveJobExpCatchUp(role, JsonSerializer.SerializeToUtf8Bytes(new JobExpCatchUpState()));
        }
    }

    /// <summary>
    /// After a job advance: the current rank's part of the debt, as far as it has room. A refused write leaves the debt
    /// as it is, for the next login; the job change itself has already committed.
    /// </summary>
    internal async Task PayJobExpCatchUpAsync(GameSession session)
    {
        long role = session.Role!.Id;
        try
        {
            using var held = await LockAsync(session);
            if (roles.LoadJobExpCatchUp(role) is not { Length: > 0 } stored) return;
            var state = JsonSerializer.Deserialize<JobExpCatchUpState>(stored) ?? new JobExpCatchUpState();
            var progress = session.Progress!;
            int rank = character.JobRank(progress.Career);
            long paid = Math.Min(state.Remaining, JobExpRoom(progress));
            if (paid <= 0 || rank == state.Rank) return;
            // One payment per rank, which the natural source holds too: the rest waits for the next rank.
            await GrantJobExpCatchUpAsync(session, paid, $"job-exp-catchup/{role}/{rank}", new JobExpCatchUpState
            {
                Granted = checked(state.Granted + paid),
                Remaining = state.Remaining - paid,
                Rank = rank,
            });
        }
        catch (Exception error) when (error is EconomyOperationConflictException or PersistenceException)
        {
            LogJobExpCatchUpWaits(log, role, error.Message);
        }
    }

    /// <summary>Pays Job EXP and writes the marker in one commit (caller holds the lock). A refused plan changes nothing.</summary>
    private async Task GrantJobExpCatchUpAsync(GameSession session, long paid, string sourceKey, JobExpCatchUpState next)
    {
        long role = session.Role!.Id;
        byte[] marker = JsonSerializer.SerializeToUtf8Bytes(next);
        var source = new OwnedAwardSource("cd13e/grant", sourceKey, new { Version = 1, Granted = paid, next.Remaining });
        await character.ApplyAwardAsync(session, new AwardPlan(0, 0, [new AwardGrant(JobExpItem, checked((int)paid))]),
            persist: builder => roles.SaveJobExpCatchUp(role, marker, builder), stateLockHeld: true, ownedAward: source);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Role {Role} already had its Job EXP catch-up")]
    private static partial void LogJobExpCaughtUp(ILogger logger, long role);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Role {Role}: the rest of its Job EXP catch-up waits for a later login or rank: {Reason}")]
    private static partial void LogJobExpCatchUpWaits(ILogger logger, long role, string reason);

    /// <summary>Base EXP's share of Job EXP less the Job EXP earned, through the ranks up to the current one.</summary>
    private long JobExpOwed(RoleProgress p)
    {
        long baseExp = p.Exp;
        for (int level = 1; level < p.Level; level++) baseExp += character.BaseExpNeed(level);
        long earned = p.JobExp;
        for (int rank = 1; rank < character.JobRank(p.Career); rank++)
            for (int level = 1; JobLvConfig.Get(data, rank * 100L + level) is { } row && level < row.MaxJobLv; level++)
                earned += row.JobeExp;
        for (int level = 1; level < p.JobLevel; level++) earned += character.JobExpNeed(p.Career, level);
        return Math.Max(0, character.JobExpFromBase(baseExp) - earned);
    }

    /// <summary>The Job EXP the current rank can still take, as ApplyExp would hold it.</summary>
    private long JobExpRoom(RoleProgress p)
    {
        long room = -p.JobExp;
        for (int level = p.JobLevel; level < character.MaxJobLevel(p.Career); level++) room += character.JobExpNeed(p.Career, level);
        return Math.Max(0, room);
    }
}
