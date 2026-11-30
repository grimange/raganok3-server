using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game.Messaging;
using Operation = Romsg.KafraWarehouseReq.Types.Operation;

namespace Ro3Emu.Server.Game;

public sealed class KafraWarehouseService(CharacterService character, CharacterInventoryService inventory,
    RoleStore roles, ItemStore itemStore, GameData data, SceneService scene) : INpcInteractionHandler
{
    // Private interoperability extension (inferred). 31410-31412 remain equipment socket operations.
    public const uint KafraWarehouse = 190001;
    internal const int NpcWarehouseInteraction = 60009999;

    int INpcInteractionHandler.Order => 900; // After activity interactions, before the scene fallback.

    async Task<bool> INpcInteractionHandler.TryInteractAsync(GameSession session, NpcInteractionReq request)
    {
        if (request.InteractionId != NpcWarehouseInteraction) return false;
        int result = scene.WarehouseAccess(session, request.NpcUid);
        if (result == 0 && request.SceneConfigId != 0 && request.SceneConfigId != session.SceneEntry)
            result = ErrorCodes.NpcParameter;
        await session.SendGameAsync(SceneService.NpcInteraction, new NpcInteractionRsp { Result = result, Req = request });
        if (result == 0) await HandleAsync(session, new KafraWarehouseReq { NpcUid = request.NpcUid });
        return true;
    }

    internal async Task HandleAsync(GameSession session, KafraWarehouseReq req)
    {
        var reply = new KafraWarehouseResp { NpcUid = req.NpcUid };
        if (session.Role is not { } role || session.Progress is not { } progress)
        {
            reply.Result = ErrorCodes.NpcMissing;
            await session.SendGameAsync(KafraWarehouse, reply);
            return;
        }

        using var gate = await CharacterService.LockAsync(session);
        reply.Result = scene.WarehouseAccess(session, req.NpcUid);
        if (reply.Result == 0)
        {
            var record = roles.LoadWarehouse(role.Id) is { Length: > 0 } bytes
                ? KafraWarehouseRecord.Parser.ParseFrom(bytes) : new KafraWarehouseRecord();
            var stored = itemStore.LoadWarehouse(role.Id);
            var tabs = OpenTabs(record);

            if (req.Operation != Operation.Open)
                reply.Result = await ChangeAsync(session, role.Id, progress, req, record, tabs, stored);

            reply.Revision = record.Revision;
            reply.Tabs.Add(tabs);
            foreach (var item in stored.OrderBy(i => i.Grid).ThenBy(i => i.Sort))
                reply.Slots.Add(new KafraWarehouseSlot { Tab = item.Grid, Slot = checked((int)item.Sort), Item = inventory.ItemInfo(item) });
        }
        await session.SendGameAsync(KafraWarehouse, reply);
    }

    private List<KafraWarehouseTab> OpenTabs(KafraWarehouseRecord record) =>
        [.. WarehouseConfig.All(data).OrderBy(row => row.Id).Select(row =>
        {
            var price = row.UnlockPrice();
            return new KafraWarehouseTab
            {
                Id = checked((int)row.Id), Capacity = checked((int)row.Capacity),
                PriceAsset = price.Asset, PriceAmount = price.Amount,
                Unlocked = price.Amount == 0 || record.PurchasedTabs.Contains((int)row.Id)
            };
        })];

    private async Task<int> ChangeAsync(GameSession session, long role, RoleProgress currentProgress, KafraWarehouseReq req,
        KafraWarehouseRecord record, List<KafraWarehouseTab> tabs, List<InvItem> stored)
    {
        var tab = tabs.Find(t => t.Id == req.Tab);
        if (req.Revision != record.Revision || tab == null) return ErrorCodes.Parameter;
        var nextBag = session.Items.Select(i => i.Clone()).ToList();
        var nextStored = stored.Select(i => i.Clone()).ToList();
        RoleProgress? progress = null;
        List<(int Entry, long Count)> costs = [];

        if (req.Operation == Operation.Unlock)
        {
            if (tab.Unlocked || tabs.FirstOrDefault(t => !t.Unlocked) != tab) return ErrorCodes.Parameter;
            if (currentProgress.Currency.GetValueOrDefault(tab.PriceAsset) < tab.PriceAmount) return ErrorCodes.CurrencyShort;
            progress = CharacterService.CloneProgress(currentProgress);
            progress.Currency[tab.PriceAsset] -= tab.PriceAmount;
            costs.Add((tab.PriceAsset, tab.PriceAmount));
            record.PurchasedTabs.Add(tab.Id);
            tab.Unlocked = true;
        }
        else
        {
            if (!tab.Unlocked) return ErrorCodes.FunctionLocked;
            if (req.Operation is not (Operation.Deposit or Operation.Withdraw)) return ErrorCodes.Parameter;
            int result = StageWarehouseTransfer(session, req, tab, nextBag, nextStored);
            if (result != 0) return result;
        }

        record.Revision = checked(record.Revision + 1);
        await CommitAsync(session, role, currentProgress, req, record, stored, nextBag, nextStored, progress, costs);
        stored.Clear();
        stored.AddRange(nextStored);
        return 0;
    }

    private async Task CommitAsync(GameSession session, long role, RoleProgress currentProgress, KafraWarehouseReq req,
        KafraWarehouseRecord record, List<InvItem> stored, List<InvItem> nextBag, List<InvItem> nextStored,
        RoleProgress? progress, List<(int Entry, long Count)> costs)
    {
        string action = req.Operation.ToString().ToLowerInvariant();
        CharacterService.RequireOwnedRole(session).BindPresentation(session);
        var tx = roles.NewTransaction();
        List<InvItem> after = [.. nextBag, .. nextStored];
        int receipt = tx.ItemDelta(role, [.. session.Items, .. stored], after);
        tx.RoleBlob(role, "warehouse", record.ToByteArray());
        if (progress != null) tx.Progress(role, progress);
        var plans = CharacterInventoryService.PrunedEquipmentPlans(session, nextBag);
        if (plans != null) tx.RoleBlob(role, "equip_plans", plans.ToByteArray());
        tx.WithEconomy(inventory.FamilyEconomy(session, "cd13a/character-warehouse-" + action, costs, [],
            new { req.Tab, req.ItemGuid, req.Quantity, record.Revision, Action = action }));
        await roles.CommitAsync(tx, "character/warehouse-" + action, receipts =>
        {
            var ids = (long[])receipts[receipt]!;
            ItemSnapshotWritePlan.ApplyGuids(after, ids);
            CharacterInventoryService.ApplyStagedItems(session, nextBag, ids[..nextBag.Count]);
            if (progress != null) CharacterService.CopyProgress(currentProgress, progress);
            if (plans != null) session.Profile.EquipmentPlans = plans;
        });
        await character.SyncItemsAsync(session); // 5009 also carries the wallet debit on unlock.
        if (plans != null) await inventory.SyncEquipmentAsync(session);
    }

    private int StageWarehouseTransfer(GameSession session, KafraWarehouseReq req, KafraWarehouseTab tab,
        List<InvItem> bag, List<InvItem> stored)
    {
        bool deposit = req.Operation == Operation.Deposit;
        var source = deposit ? bag : stored;
        var destination = deposit ? stored : bag;
        var item = source.Find(i => i.Guid == req.ItemGuid && i.Grid == (deposit ? 0 : tab.Id));
        if (item == null) return ErrorCodes.ItemMissing;
        if (req.Quantity <= 0) return ErrorCodes.Parameter;
        if (req.Quantity > item.Stack) return ErrorCodes.ItemsShort;
        if (item.IsLocked || EmblemService.IsReserved(session, item) || TotemService.IsReserved(session, item)) return ErrorCodes.ItemLocked;
        if (item.BindType != 0 || item.BindExpire != 0) return ErrorCodes.TradeBound;
        if (ItemConfig.Get(data, item.Entry) is not { } row) return ErrorCodes.ItemNoConfig;
        int pack = TotemService.IsTotem(data, item.Entry) ? 4 : EmblemService.IsEmblem(data, item.Entry) ? 5 : CharacterInventoryService.ConfigPack(data, row.Row);
        if (deposit && item.Pack != pack) return ErrorCodes.ItemMissing;
        int destinationPack = deposit ? ItemStore.WarehousePack : pack;
        int destinationGrid = deposit ? tab.Id : 0;
        var contents = destination.Where(i => i.Pack == destinationPack && i.Grid == destinationGrid).OrderBy(i => i.Sort).ToList();
        int capacity = deposit ? tab.Capacity : inventory.PackCapacity(pack);
        bool plain = !inventory.IsEquipment(item.Entry) && PlainStack(item);
        if (!plain && req.Quantity != item.Stack) return ErrorCodes.Parameter;
        int remaining = req.Quantity;
        if (plain && row.StackLimit > 1)
        {
            foreach (var target in contents.Where(i => i.Entry == item.Entry && PlainStack(i) && i.Stack < row.StackLimit))
            {
                int moved = (int)Math.Min(remaining, row.StackLimit - target.Stack);
                target.Stack += moved;
                remaining -= moved;
                if (remaining == 0) break;
            }
        }
        if (remaining > 0)
        {
            if (contents.Count >= capacity) return ErrorCodes.BagFull;
            var moved = item.Clone();
            if (req.Quantity != item.Stack) moved.Guid = 0;
            moved.Stack = remaining;
            moved.Pack = destinationPack;
            moved.Grid = destinationGrid;
            moved.Sort = deposit ? Enumerable.Range(1, capacity).First(slot => contents.All(i => i.Sort != slot))
                : contents.Select(i => i.Sort).DefaultIfEmpty(0).Max() + 1;
            destination.Add(moved);
        }
        item.Stack -= req.Quantity;
        if (item.Stack == 0) source.Remove(item);
        return 0;
    }

    private static bool PlainStack(InvItem item) =>
        !item.IsLocked && item.BindType == 0 && item.BindExpire == 0 &&
        item.Attrs is not { Count: > 0 } && item.StringAttrs is not { Count: > 0 } && item.Enchantments.Count == 0;
}
