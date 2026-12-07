namespace Ro3Emu.Panel;

/// <summary>Desktop content administration. All validation and activation belong to SCE.</summary>
public interface IPanelCrfContent
{
    Task<PanelCrfOverview> OverviewAsync();
    Task<PanelCrfRevision?> RevisionAsync(long id);
    Task<string?> ManifestAsync(long id, string slot);
    Task<long> StageAsync(string admin, long parent, string slot, string? manifest);
    Task<PanelCrfValidation> ValidateAsync(long id);
    Task SelectAsync(string admin, long id, long expected);
    IReadOnlyList<PanelCrfCatalogueEntry> Catalogue(string kind, string query, int? npcTemplate);
    Task<object?> PlayerAsync(long role);
    Task<object?> PlayerAsync(string name);
}

public sealed record PanelCrfRevisionInfo(long Id, long Parent, long CreatedUtc, string Author);
public sealed record PanelCrfOverview(long? Running, long Selected, IReadOnlyList<PanelCrfRevisionInfo> Revisions);
public sealed record PanelCrfDependency(string? Id, int? SchemaVersion);
public sealed record PanelCrfPack(string Slot, string? Id, int? SchemaVersion, IReadOnlyList<PanelCrfDependency> Dependencies);
public sealed record PanelCrfRevision(PanelCrfRevisionInfo Info, IReadOnlyList<PanelCrfPack> Packs);
public sealed record PanelCrfValidation(bool Valid, string? Error);
public sealed record PanelCrfCatalogueEntry(long Id, string Name);
