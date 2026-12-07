using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ro3Emu.Panel;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Content;

/// <summary>Stores authoring revisions and previews them through the same loader used at desktop startup.</summary>
internal sealed partial class CrfContentService(AccountStore accounts, WorldData world, GameData data, SceneService scenes, TimeProvider clock)
    : IPanelCrfContent
{
    internal long? Running { get; set; }

    internal async Task<CrfStoredRevision> ReadSelectedAsync()
    {
        await accounts.WriteAsync<bool>(new CrfContentSchemaPlan());
        return await accounts.ReadAsync<CrfStoredRevision?>(new CrfContentRevisionRead())
            ?? throw new InvalidDataException("The selected CRF content revision is missing.");
    }

    internal CrfCatalogue Load(CrfStoredRevision revision) =>
        CrfPackLoader.Load(revision.Packs.Select(pack => new CrfManifestSource(pack.Slot + "/manifest.json", pack.Body)).ToArray(), world, data, scenes);

    public Task<PanelCrfOverview> OverviewAsync() =>
        accounts.ReadPanelAsync<PanelCrfOverview>(new CrfContentOverviewRead(Running));

    public async Task<PanelCrfRevision?> RevisionAsync(long id) =>
        await accounts.ReadPanelAsync<CrfStoredRevision?>(new CrfContentRevisionRead(id)) is { } revision
            ? new(revision.Info, [.. revision.Packs.Select(Describe)]) : null;

    public async Task<string?> ManifestAsync(long id, string slot)
    {
        CheckSlot(slot);
        return await accounts.ReadPanelAsync<byte[]?>(new CrfContentManifestRead(id, slot)) is { } body
            ? Encoding.UTF8.GetString(body) : null;
    }

    public Task<long> StageAsync(string admin, long parent, string slot, string? manifest)
    {
        CheckSlot(slot);
        if (manifest != null && Encoding.UTF8.GetByteCount(manifest) > CrfPackLoader.MaxManifestBytes)
            throw new PanelRefusalException($"Keep {slot}/manifest.json within {CrfPackLoader.MaxManifestBytes} UTF-8 bytes.");
        byte[]? body = manifest == null ? null : Encoding.UTF8.GetBytes(manifest);
        string? digest = body == null ? null : Convert.ToHexStringLower(SHA256.HashData(body));
        return accounts.WriteAsync<long>(new CrfContentStagePlan(parent, slot, body, digest, Now, admin));
    }

    public async Task<PanelCrfValidation> ValidateAsync(long id)
    {
        try
        {
            var activation = await PrepareAsync(id);
            await accounts.ReadPanelAsync<bool>(new CrfContentShapeRead(activation));
            return new(true, null);
        }
        catch (InvalidOperationException error) { return new(false, error.Message); }
    }

    public async Task SelectAsync(string admin, long id, long expected)
    {
        try
        {
            var activation = await PrepareAsync(id);
            await accounts.WriteAsync<bool>(new CrfContentSelectPlan(id, expected, Now, admin, activation));
        }
        catch (InvalidOperationException error) { throw new PanelRefusalException(error.Message); }
    }

    public Task<object?> PlayerAsync(long role) => accounts.ReadPanelAsync<object?>(new CrfContentPlayerRead(role));
    public Task<object?> PlayerAsync(string name) => accounts.ReadPanelAsync<object?>(new CrfContentPlayerRead(name: name));

    private async Task<CrfQuestActivationPlan> PrepareAsync(long id)
    {
        var revision = await accounts.ReadPanelAsync<CrfStoredRevision?>(new CrfContentRevisionRead(id))
            ?? throw new PanelRefusalException("Revision was not found. Open an existing revision and try again.");
        return new(CrfQuestActivationPlan.Shapes(Load(revision)));
    }

    private long Now => clock.GetUtcNow().ToUnixTimeSeconds();

    private static void CheckSlot(string slot)
    {
        if (slot.Length is < 1 or > 64 || !char.IsAsciiLetterLower(slot[0])
            || slot.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-'))
            throw new PanelRefusalException("Use a slot name of 1 to 64 lowercase letters, digits or hyphens, starting with a letter.");
    }

    private static PanelCrfPack Describe(CrfStoredPack pack)
    {
        try
        {
            using var document = JsonDocument.Parse(pack.Body);
            var root = document.RootElement;
            var header = DescribeHeader(root);
            List<PanelCrfDependency> dependencies = [];
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("dependencies", out var entries)
                && entries.ValueKind == JsonValueKind.Array)
                foreach (var entry in entries.EnumerateArray().Take(CrfPackLoader.MaxPacks))
                    dependencies.Add(DescribeHeader(entry));
            return new(pack.Slot, header.Id, header.SchemaVersion, dependencies);
        }
        catch (JsonException) { return new(pack.Slot, null, null, []); }
    }

    private static PanelCrfDependency DescribeHeader(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return new(null, null);
        string? id = root.TryGetProperty("id", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
        int? schema = root.TryGetProperty("schemaVersion", out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out int version) ? version : null;
        return new(id, schema);
    }
}
