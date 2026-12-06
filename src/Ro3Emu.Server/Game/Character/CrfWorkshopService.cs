using Ro3Emu.Server.Content;

namespace Ro3Emu.Server.Game;

/// <summary>CRF trainer and fixed recipes run only inside an authorized dialogue selection.</summary>
internal sealed class CrfWorkshopService(CharacterService character, SkillService skills)
{
    internal int Check(GameSession session, CrfWorkshopAction service, Dictionary<long, int>? materials = null)
    {
        foreach (var cost in service.Cost)
        {
            if (character.IsCurrency(cost.ItemId))
            {
                if (character.CountOf(session, cost.ItemId) < cost.Count) return ErrorCodes.CurrencyShort;
                continue;
            }
            int remaining = cost.Count;
            var eligible = session.Items.Where(item => item.Entry == cost.ItemId && item.Grid == 0 && !item.IsLocked
                && CharacterInventoryService.IsBagPack(item.Pack) && !EmblemService.IsReserved(session, item) && !TotemService.IsReserved(session, item));
            foreach (var item in eligible.OrderBy(item => item.Stack).ThenBy(item => item.Guid))
            {
                int take = Math.Min(remaining, item.Stack);
                if (take <= 0) continue;
                materials?.Add(item.Guid, take);
                remaining -= take;
                if (remaining == 0) break;
            }
            if (remaining > 0) return ErrorCodes.ItemsShort;
        }
        return service.Training is { } skill ? skills.CheckCrfRank(session, skill) : 0;
    }

    internal async Task<int> ExecuteAsync(GameSession session, CrfContentId dialogue, string choice, long offer,
        CrfWorkshopAction service, Func<bool> stillAttached)
    {
        using (await CharacterService.Lock(session))
        {
            if (!stillAttached()) return ErrorCodes.NpcMissing;
            Dictionary<long, int> materials = [];
            int error = Check(session, service, materials);
            if (error != 0) return error;
            (int Entry, long Count)[] costs = [.. service.Cost.Select(cost => (cost.ItemId, (long)cost.Count))];
            (int Entry, int Count)[] goods = service.Output is { } output ? [(output.ItemId, output.Count)] : [];
            string kind = service.Training == null ? "cd13c/life-crf-craft" : "cd13c/skill-crf-train";
            string source = FormattableString.Invariant($"crf/service/{session.Role?.Id}/{dialogue.Qualified}/{choice}/{offer}");
            var exchange = new ExchangeRequest
            {
                Cost = [.. costs.Where(cost => character.IsCurrency(cost.Entry))], Instances = materials, Goods = goods, AsyncCommit = true,
                Economy = character.ProgressionEconomy(session, kind, costs, goods,
                    new { Dialogue = dialogue.Qualified, Choice = choice, service.Cost, service.Training, service.Output }, source)
            };
            if (service.Training is { } skill) exchange = await skills.StageCrfRankAsync(session, skill, exchange);
            if (!stillAttached()) return ErrorCodes.NpcMissing;
            if (await character.ExchangeLockedAsync(session, exchange) == null) return ErrorCodes.ItemsShort;
        }
        if (service.Training != null && stillAttached())
        {
            await skills.OnActivePlanChangedAsync(session);
            await skills.SyncAsync(session);
        }
        return 0;
    }
}
