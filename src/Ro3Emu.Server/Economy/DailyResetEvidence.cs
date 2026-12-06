using System.Security.Cryptography;
using System.Text.Json;

namespace Ro3Emu.Server.Economy;

/// <summary>The version-one reset outcome records exactly which role blobs the reset owns. A null
/// hash means the reset carried that component forward without writing or advancing its revision.</summary>
internal sealed record DailyResetEvidence(string Daily, string? Tasks, string? Afk)
{
    internal static DailyResetEvidence Read(byte[] outcome, string fingerprint)
    {
        if (Hash(outcome) != fingerprint)
            throw new InvalidDataException("Daily reset outcome does not match its request fingerprint.");
        using var document = JsonDocument.Parse(outcome);
        var root = document.RootElement;
        if (root.GetProperty("Version").GetInt32() != 1)
            throw new InvalidDataException("Unknown daily reset outcome version.");
        return new(ReadHash(root.GetProperty("DailyHash")) ??
            throw new InvalidDataException("Daily reset must write daily state."),
            ReadHash(root.GetProperty("TasksHash")), ReadHash(root.GetProperty("AfkHash")));
    }

    internal Dictionary<string, string> BlobHashes()
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal) { ["daily"] = Daily };
        if (Tasks != null) hashes.Add("tasks", Tasks);
        if (Afk != null) hashes.Add("wild_afk", Afk);
        return hashes;
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string? ReadHash(JsonElement element)
    {
        string? hash = element.GetString();
        if (hash != null && (hash.Length != 64 || !hash.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new InvalidDataException("Invalid daily reset blob hash.");
        return hash;
    }
}
