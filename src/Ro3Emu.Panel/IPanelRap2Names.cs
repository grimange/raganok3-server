using System.Text.Json;

namespace Ro3Emu.Panel;

/// <summary>Only native config row identifiers are accepted here. Runtime actor IDs have a separate namespace.</summary>
public enum PanelRap2Catalog { Skill, Monster, Item, Job, Map, Quest, Slot }

public interface IPanelRap2Names
{
    string? Rap2Name(PanelRap2Catalog catalog, long id);
}

// The Alpha composite retains its accepted server assembly. Its panel contains the same narrow name index
// generated at packaging from that realm's native export. Full native builds read the running backend instead.
internal static class Rap2PackagedNames
{
    private static readonly Lazy<Dictionary<PanelRap2Catalog, Dictionary<long, string>>> Index = new(() =>
    {
        using var source = typeof(PanelSite).Assembly.GetManifestResourceStream("rap2.names.json");
        return source is null ? [] :
            JsonSerializer.Deserialize<Dictionary<PanelRap2Catalog, Dictionary<long, string>>>(source) ?? [];
    });

    public static string? Name(PanelRap2Catalog catalog, long id) => Index.Value.GetValueOrDefault(catalog)?.GetValueOrDefault(id);
}
