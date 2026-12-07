using System.Text.Json;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Economy;

public static partial class EconomyLedgerReader
{
    private static ProgressRevision[] ValidateEnvelopeRevisions(string beforeJson, string afterJson, JsonElement intent,
        object?[] children, Action<long, long> requireRoleEpoch)
    {
        using var before = JsonDocument.Parse(beforeJson);
        using var after = JsonDocument.Parse(afterJson);
        var pinned = intent.GetProperty("guards").EnumerateArray()
            .SelectMany(ChildPins).ToHashSet();
        var requiredParts = new HashSet<RoleRevisionKey>();
        var changedParts = new HashSet<RoleRevisionKey>();
        var requiredEntities = new HashSet<OwnerRevisionKey>();
        var changedEntities = new HashSet<OwnerRevisionKey>();
        var generatedEntities = new HashSet<OwnerRevisionKey>();
        var parts = intent.GetProperty("parts");
        for (int i = 0; i < children.Length; i++)
        {
            var part = parts[i];
            pinned.UnionWith(ChildPins(part));
            var roles = part.GetProperty("roles").Deserialize<RoleRevisionKey[]>() ??
                throw new InvalidDataException("E05d child role declarations are missing.");
            var entities = part.GetProperty("entities").EnumerateArray().Concat(part.GetProperty("deltas").EnumerateArray())
                .Select(ReadEntityKey).ToArray();
            requiredParts.UnionWith(roles);
            pinned.UnionWith(roles.Select(role => role.RoleId));
            requiredEntities.UnionWith(entities);
            if (DbPlan.DidMutate(children[i]))
            {
                changedParts.UnionWith(roles);
                changedEntities.UnionWith(entities);
            }
            if (entities.Length == 0 && part.GetProperty("type").GetString() == typeof(GuildSavePlan).FullName)
            {
                if (children[i] is not long guildId || guildId <= 0 ||
                    !generatedEntities.Add(RevisionStore.Entity("guild", guildId)))
                    throw new InvalidDataException("E05d guild creation lacks its generated entity identity.");
            }
        }
        requiredEntities.UnionWith(generatedEntities);
        changedEntities.UnionWith(generatedEntities);
        ValidateEntityRevisions(before.RootElement.GetProperty("entities"), after.RootElement.GetProperty("entities"),
            requiredEntities, changedEntities, generatedEntities);
        return ValidateEnvelopeRoles(before.RootElement.GetProperty("roles"), after.RootElement.GetProperty("roles"),
            pinned, requiredParts, changedParts, requireRoleEpoch);
    }

    private static IEnumerable<long> ChildPins(JsonElement child) =>
        child.GetProperty("pins").EnumerateArray().Select(pin => pin.GetInt64());

    private static ProgressRevision[] ValidateEnvelopeRoles(JsonElement before, JsonElement after, HashSet<long> pins,
        HashSet<RoleRevisionKey> writes, HashSet<RoleRevisionKey> changed, Action<long, long> requireRoleEpoch)
    {
        if (before.ValueKind != after.ValueKind)
            throw new InvalidDataException("E05d role vector shape changed.");
        var prior = before.ValueKind == JsonValueKind.Null ? [] : before.EnumerateArray().ToArray();
        var next = after.ValueKind == JsonValueKind.Null ? [] : after.EnumerateArray().ToArray();
        if (prior.Length != next.Length)
            throw new InvalidDataException("E05d role vector count changed.");
        var progress = new List<ProgressRevision>();
        var roles = new HashSet<long>();
        for (int i = 0; i < prior.Length; i++)
        {
            var b = prior[i]; var a = next[i];
            long role = b.GetProperty("RoleId").GetInt64();
            long epoch = b.GetProperty("Epoch").GetInt64();
            bool deleted = b.GetProperty("Deleted").GetBoolean();
            if (role <= 0 || epoch <= 0 || !roles.Add(role) || role != a.GetProperty("RoleId").GetInt64() ||
                epoch != a.GetProperty("Epoch").GetInt64() ||
                deleted != a.GetProperty("Deleted").GetBoolean() || deleted && pins.Contains(role))
                throw new InvalidDataException("Invalid E05d role lifecycle identity.");
            if (!deleted) requireRoleEpoch(role, epoch);
            var oldParts = b.GetProperty("parts").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetInt64());
            var newParts = a.GetProperty("parts").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetInt64());
            if (!ConsecutiveRoleParts(oldParts, newParts))
                throw new InvalidDataException("E05d revision evidence is missing or nonconsecutive.");
            foreach (var (part, original) in oldParts)
            {
                var key = RevisionStore.Role(role, part);
                writes.Remove(key);
                if (string.IsNullOrWhiteSpace(part) || newParts[part] - original != (changed.Contains(key) ? 1 : 0))
                    throw new InvalidDataException("E05d role revision advancement differs from typed child mutations.");
            }
            if (!deleted && oldParts.TryGetValue(RevisionStore.Progress, out long start))
                progress.Add(new(role, start, newParts[RevisionStore.Progress]) { Epoch = epoch });
        }
        if (!pins.IsSubsetOf(roles) || writes.Count != 0)
            throw new InvalidDataException("E05d role vectors omit a declared pin or write.");
        return [.. progress];
    }

    internal static IEnumerable<OwnerRevisionKey> ValidateEntityRevisions(JsonElement before, JsonElement after,
        HashSet<OwnerRevisionKey>? writes = null, HashSet<OwnerRevisionKey>? changed = null,
        HashSet<OwnerRevisionKey>? generated = null)
    {
        var prior = before.EnumerateArray().Select(ReadEntityRevision).ToDictionary(x => x.Key);
        var next = after.EnumerateArray().Select(ReadEntityRevision).ToDictionary(x => x.Key);
        if (prior.Count != next.Count || writes is not null && !writes.SetEquals(prior.Keys))
            throw new InvalidDataException("Entity revision vector differs from its declared writes.");
        foreach (var (key, value) in prior)
            if (!next.TryGetValue(key, out var updated) || !value.CanAdvanceTo(updated) ||
                generated?.Contains(key) == true && value.Exists ||
                changed is not null && updated.Revision - value.Revision != (changed.Contains(key) ? 1 : 0))
                throw new InvalidDataException("Entity revision transition differs from the committed mutation.");
        return prior.Keys;
    }

    private static OwnerRevisionValue ReadEntityRevision(JsonElement value) =>
        new(ReadEntityKey(value.GetProperty("Key")), value.GetProperty("Revision").GetInt64(),
            value.GetProperty("Exists").GetBoolean());

    private static OwnerRevisionKey ReadEntityKey(JsonElement value) =>
        new(value.GetProperty("Kind").GetString() ?? "", value.GetProperty("Id").GetString() ?? "",
            value.GetProperty("Part").GetString() ?? "");
}
