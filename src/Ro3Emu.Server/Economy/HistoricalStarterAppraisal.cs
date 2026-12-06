using System.Globalization;
using System.Text.Json;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Economy;

/// <summary>The original login migration assigned the appraisal marker to these starter items when
/// they had no equipment roll. The exact historical transition carries no quantity or location change.</summary>
internal static class HistoricalStarterAppraisal
{
    internal static readonly string Before = EconomyRoleAssetRead.Fingerprint(new(null, null, null, 0, 0, 0));
    internal static readonly string After = EconomyRoleAssetRead.Fingerprint(
        new("{\"" + InvItem.AppraisalAttribute.ToString(CultureInfo.InvariantCulture) + "\":1}", null, null, 0, 0, 0));

    internal static bool IsStarterEquipment(EconomyAsset asset) =>
        asset.Kind == EconomyAssetKind.Item && asset.Epoch.Length == 0 &&
        asset.Id is CharacterFamilyEconomy.StarterWeapon or CharacterFamilyEconomy.StarterArmor;

    internal static bool IsOriginalOutcome(byte[] outcome)
    {
        using var document = JsonDocument.Parse(outcome);
        var root = document.RootElement;
        return root.TryGetProperty("Operation", out var operation) && operation.GetString() == "starter-kit" &&
            root.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array &&
            root.TryGetProperty("Progress", out var progress) && progress.ValueKind == JsonValueKind.Object &&
            !root.TryGetProperty("EquipmentMigrationJournaled", out _);
    }
}
