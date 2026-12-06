using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

internal sealed partial class CrfDungeonService
{
    private async Task AdmitPartyClearAsync(MonsterUnit boss, CrfDungeonRun run)
    {
        // Combat serializes terminal admissions for this room. Freeze the roster once, before yielding to the writer.
        var recipients = run.Participants.Where(p => !p.Departed && run.IsPresent(p) && !p.Session.Dead
            && !p.Session.SceneLoading && p.Session.Handoff == null).ToArray();
        if (recipients.Length == 0) throw new OperationCanceledException("The party has no eligible boss clear recipients.");
        var rows = FreezePartyRewards(run, recipients);
        var terminal = new RewardSettlement(rows[0].Key, EconomyMutation.CrfPartyDungeonReward);
        boss.RewardSettlement = terminal;
        try { await obligations.FreezeAsync(rows); }
        catch
        {
            try { terminal.Committed = await obligations.IsActivatedAsync(run.Room.Id); }
            catch
            {
                terminal.OutcomeUnknown = true;
                Close(run); // freeze may already be durable; reconnect can deliver any earned rows
            }
            if (!terminal.Committed) throw;
        }

        terminal.Committed = run.ClearCommitted = true;
        foreach (var recipient in recipients) ScheduleDelivery(recipient.Session);
    }

    private DungeonRewardObligation[] FreezePartyRewards(CrfDungeonRun run, CrfDungeonParticipant[] recipients)
    {
        var reward = run.Definition.Reward;
        var kind = character.IsCurrency(reward.ItemId) ? EconomyAssetKind.Currency : EconomyAssetKind.Item;
        long elapsed = run.ElapsedMs;
        return [.. recipients.Select(p => new DungeonRewardObligation
        {
            Key = FormattableString.Invariant($"{EconomyMutation.CrfPartyDungeonSource}{run.Definition.Id.Qualified}/{run.Room.Id}/{p.Member.Role.Id}"),
            RoleId = p.Member.Role.Id,
            RoomId = run.Room.Id,
            SceneEntry = run.Room.SceneEntry,
            Success = true,
            DurationMs = elapsed,
            NewRecord = false,
            BaseState = [],
            NextState = [],
            Goods = [new(reward.ItemId, reward.Count, 0, kind)],
            GuildId = 0,
            AuctionSourceType = 0,
            PlayBook = 0,
            AuctionTiers = [],
            RequiresKill = false,
            KillSourceKey = ""
        })];
    }

    internal Task ScheduleDeliveryAsync(GameSession session)
    {
        if (session.InstanceId == 0) ScheduleDelivery(session);
        return Task.CompletedTask;
    }

    private void ScheduleDelivery(GameSession session)
    {
        if (session.Role is not { } role) return;
        var lease = session.Attachment;
        loop.TrackRuntimeDetached("CRF party dungeon delivery", async () =>
        {
            await Task.Yield();
            try
            {
                using var held = await CharacterService.Lock(session);
                if (session.Role != role || session.Attachment != lease || lease?.Cancelled == true || session.TransportLost) return;
                foreach (var row in await obligations.PendingAsync(role.Id))
                {
                    if (session.Role != role || session.Attachment != lease || lease?.Cancelled == true || session.TransportLost) return;
                    if (row.Key.StartsWith(EconomyMutation.CrfPartyDungeonSource, StringComparison.Ordinal))
                        await DeliverPartyRewardAsync(session, row);
                }
            }
            catch (Exception error) { LogDelivery(log, role.Id, error); }
        });
    }

    private async Task DeliverPartyRewardAsync(GameSession session, DungeonRewardObligation row)
    {
        var settlement = new RewardSettlement(row.Key, EconomyMutation.CrfPartyDungeonReward) { DeferPresentation = true };
        try
        {
            _ = await character.ExchangeLockedAsync(session, new ExchangeRequest
            {
                BoundGoods = [.. row.Goods.Select(g => (g.Entry, g.Count, g.Bind))],
                Persist = tx => obligations.EnlistComplete(row.Key, tx),
                RewardSettlement = settlement
            });
        }
        catch
        {
            if (!settlement.Committed) await ResolveRewardFailureAsync(session, settlement);
            throw;
        }
        await settlement.PresentAsync();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "CRF party dungeon delivery interrupted for role {Role}")]
    private static partial void LogDelivery(ILogger logger, long role, Exception error);
}
