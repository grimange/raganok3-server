using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

internal sealed partial class CrfEncounterService
{
    internal async Task SettleKillAsync(GameSession player, MonsterUnit monster, CrfEncounterRun run)
    {
        if (!Eligible(player, monster, run) || player.Role is not { } role) return;
        run.PendingRewards++;
        try
        {
            var attachment = player.Attachment;
            using var held = await CharacterService.Lock(player);
            if (!ReferenceEquals(player.Role, role) || player.Attachment != attachment || attachment?.Cancelled == true)
                throw new OperationCanceledException("Encounter beneficiary detached before reward admission.");
            if (!Eligible(player, monster, run)) return;

            int kills = run.Kills.GetValueOrDefault(role.Id);
            if (kills >= run.Definition.KillsPerReward) return;
            if (kills + 1 == run.Definition.KillsPerReward)
                await PayAsync(player, monster, run, role.Id);
            else
                run.Kills[role.Id] = kills + 1;
        }
        finally { run.PendingRewards--; }
    }

    private bool Eligible(GameSession player, MonsterUnit monster, CrfEncounterRun run) =>
        !run.Closed && !monster.Removed && player.RuntimeMap == run.Map
        && calendar.Clock.GetUtcNow() < run.ExpiresAt
        && player.Progress is { } progress && progress.Level >= run.Definition.MinimumLevel;

    private async Task PayAsync(GameSession player, MonsterUnit monster, CrfEncounterRun run, long role)
    {
        var source = FormattableString.Invariant($"crf/encounter/{run.Definition.Id.Qualified}/{run.Map.SceneEntry}/{run.Map.Id}/{run.Day}/{role}");
        var settlement = new RewardSettlement(source, EconomyMutation.CrfEncounterReward, effectiveUtcMs: calendar.Clock.GetUtcNow().ToUnixTimeMilliseconds())
        { DeferPresentation = true };
        monster.RewardSettlement = settlement;
        try
        {
            var reward = run.Definition.Reward;
            _ = await character.ExchangeLockedAsync(player, new ExchangeRequest
            {
                Goods = [(reward.ItemId, reward.Count)],
                RewardSettlement = settlement
            }) ?? throw new InvalidOperationException("Encounter reward exchange was refused.");
        }
        catch
        {
            if (!settlement.Committed) await ResolveRewardFailureAsync(player, settlement);
            throw;
        }
        finally
        {
            if (settlement.Committed) run.Kills[role] = run.Definition.KillsPerReward;
        }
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
