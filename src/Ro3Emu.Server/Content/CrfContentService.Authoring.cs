using System.Security.Cryptography;
using System.Text;
using Ro3Emu.Panel;

namespace Ro3Emu.Server.Content;

internal sealed partial class CrfContentService
{
    public async Task<PanelCrfChangeResult> ChangeAsync(string admin, PanelCrfChange change, bool stage)
    {
        byte[]? body = ManifestBytes(change.Slot, change.Manifest);
        var parent = await accounts.ReadPanelAsync<CrfStoredRevision?>(new CrfContentRevisionRead(change.Parent));
        if (parent == null) return new(false, "not-found", "Base revision was not found.");
        var existing = parent.Packs.SingleOrDefault(pack => pack.Slot == change.Slot);
        if (Digest(existing?.Body) != change.ExpectedDigest || (body == null && existing == null))
            return new(false, "slot-conflict", "The slot differs from the expected state. Inspect the base manifest before replacing or removing it.");

        var packs = parent.Packs.Where(pack => pack.Slot != change.Slot).ToList();
        if (body != null) packs.Add(new(change.Slot, body));
        var candidate = parent with { Packs = [.. packs.OrderBy(pack => pack.Slot, StringComparer.Ordinal)] };
        CrfQuestActivationPlan activation;
        try { activation = new(CrfQuestActivationPlan.Shapes(Load(candidate))); }
        catch (InvalidOperationException error) { return new(false, "invalid-content", error.Message); }
        if (stage) return await StageAsync(admin, change.Parent, change.Slot, body, change.AllowBranch, activation);
        var guard = new CrfContentAuthoringGuard(change.AllowBranch, change.Parent, activation);
        return await accounts.ReadPanelAsync<PanelCrfChangeResult>(new CrfContentPreviewRead(guard));
    }

    private Task<PanelCrfChangeResult> StageAsync(string admin, long parent, string slot, byte[]? body, bool allowBranch,
        CrfQuestActivationPlan? activation)
    {
        var guard = new CrfContentAuthoringGuard(allowBranch, parent, activation);
        var write = new CrfContentStagePlan(parent, slot, body, Digest(body), Now, admin);
        return accounts.WriteAsync<PanelCrfChangeResult>(new CrfContentGuardedStagePlan(guard, write));
    }

    private static byte[]? ManifestBytes(string slot, string? manifest)
    {
        CheckSlot(slot);
        if (manifest == null) return null;
        if (Encoding.UTF8.GetByteCount(manifest) > CrfPackLoader.MaxManifestBytes)
            throw new PanelRefusalException($"Keep {slot}/manifest.json within {CrfPackLoader.MaxManifestBytes} UTF-8 bytes.");
        return Encoding.UTF8.GetBytes(manifest);
    }

    private static string? Digest(byte[]? body) => body == null ? null : Convert.ToHexStringLower(SHA256.HashData(body));
}
