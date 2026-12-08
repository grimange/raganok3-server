namespace Ro3Emu.Panel;

/// <summary>Desktop content administration. All validation and activation belong to SCE.</summary>
public interface IPanelCrfContent
{
    Task<PanelCrfOverview> OverviewAsync();
    PanelCrfCapabilities Capabilities();
    Task<IReadOnlyList<PanelCrfRevisionInfo>> HistoryAsync(long? before);
    Task<PanelCrfRevision?> RevisionAsync(long id);
    Task<string?> ManifestAsync(long id, string slot);
    Task<PanelCrfChangeResult> StageDraftAsync(string admin, long parent, string slot, string? manifest, bool allowBranch);
    Task<PanelCrfValidation> ValidateAsync(long id);
    Task<PanelCrfChangeResult> ChangeAsync(string admin, PanelCrfChange change, bool stage);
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
public sealed record PanelCrfCapabilities(int AuthoringApi, int MinSchema, int MaxSchema, int MaxManifestBytes, int MaxPacks,
    int CatalogueLimit, int HistoryPageSize, IReadOnlyList<string> CatalogueKinds);
public sealed record PanelCrfChange(long Parent, string Slot, string? Manifest, string? ExpectedDigest, bool AllowBranch);
public sealed record PanelCrfChangeResult(bool Valid, string? Code = null, string? Error = null, long? Revision = null,
    long? Latest = null);
