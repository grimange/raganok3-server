using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

internal sealed partial class CrfDungeonService
{
    internal async Task SettleKillAsync(GameSession player, MonsterUnit monster, CrfDungeonRun run)
    {
        CheckKill(player, monster, run);
        // CombatService serializes lethal admissions per room. This is the one terminal actor of the last wave.
        if (run.WaveIndex != run.Definition.Waves.Length - 1 || run.Wave.Any(actor => actor != monster && !actor.DeathDurable))
            return;

        if (run.Definition.PartySize > 1)
        {
            await AdmitPartyClearAsync(monster, run);
            return;
        }

        using var held = await CharacterService.Lock(player);
        CheckKill(player, monster, run);
        var source = FormattableString.Invariant($"crf/dungeon/{run.Definition.Id.Qualified}/{run.Room.Id}/{run.Member.Role.Id}");
        var settlement = new RewardSettlement(source, EconomyMutation.CrfDungeonReward,
            effectiveUtcMs: calendar.Clock.GetUtcNow().ToUnixTimeMilliseconds())
        { DeferPresentation = true };
        monster.RewardSettlement = settlement;
        // The grant is admitted here. Keep the fixed room and role key across expiry, actor cleanup and departure.
        // The reward source and grant are one transaction, so a restart never needs to reconstruct a live room.
        try
        {
            var reward = run.Definition.Reward;
            _ = await character.ExchangeLockedAsync(player, new ExchangeRequest
            {
                Goods = [(reward.ItemId, reward.Count)],
                RewardSettlement = settlement
            }) ?? throw new InvalidOperationException("CRF dungeon clear reward exchange was refused.");
        }
        catch
        {
            if (!settlement.Committed) await ResolveRewardFailureAsync(player, settlement);
            throw;
        }
        finally { if (settlement.Committed) run.ClearCommitted = true; }

        // Scene departure may suppress ordinary kill observers. Present the committed grant to the same owner here.
        await settlement.PresentAsync();
    }

    private static void CheckKill(GameSession session, MonsterUnit monster, CrfDungeonRun run)
    {
        if (session.Dead || !run.IsMember(session) || monster.EncounterUnavailable || !run.Wave.Contains(monster))
            throw new OperationCanceledException("CRF dungeon combat has ended or the actor is outside the current wave.");
    }

    private async Task ResolveRewardFailureAsync(GameSession player, RewardSettlement settlement)
    {
        try
        {
            if (!await character.RewardSourceCommittedAsync(settlement.SourceKey)) return;
            settlement.Committed = true;
        }
        catch { settlement.OutcomeUnknown = true; }
        player.CancelPendingCharacterIntents();
        player.AbortForRecovery();
    }
}
