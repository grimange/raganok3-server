using Ro3Emu.Panel;

namespace Ro3Emu.Server.Http;

public sealed partial class PanelBackend : IPanelRap2Names
{
    public string? Rap2Name(PanelRap2Catalog catalog, long id)
    {
        if (catalog == PanelRap2Catalog.Slot)
            return id is > 0 and <= int.MaxValue && Enum.IsDefined(typeof(Romsg.EquipGridType), (int)id) ? SlotName((int)id) : null;
        var (table, field) = catalog switch
        {
            PanelRap2Catalog.Skill => ("SkillConfig", "_iName"),
            PanelRap2Catalog.Monster => ("NPCConfig", "_kName"),
            PanelRap2Catalog.Item => ("ItemConfig", "_iName"),
            PanelRap2Catalog.Job => ("JobConfig", "_iName"),
            PanelRap2Catalog.Map => ("MapConfig", "_iName"),
            PanelRap2Catalog.Quest => ("TaskConfig", "_iName"),
            _ => throw new ArgumentOutOfRangeException(nameof(catalog)),
        };
        return data.Row(table, id) is { } row && data.TextOf(row, field) is { Length: > 0 } name ? name : null;
    }
}
