using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Content;

internal abstract record CrfQuestObjective(string Id, int Count)
{
    // Persisted identity, independent of the client's numeric interaction adapter.
    internal abstract string StateTarget { get; }
}

internal sealed record CrfKillObjective(string Id, CrfContentId Spawn, int Count) : CrfQuestObjective(Id, Count)
{
    internal override string StateTarget => Spawn.Qualified; // CRF-13 persisted target format
}

internal sealed record CrfCollectObjective(string Id, int ItemId, int Count) : CrfQuestObjective(Id, Count)
{
    internal override string StateTarget => FormattableString.Invariant($"collect:{ItemId}");
}

internal abstract record CrfNpcObjective(string Id, int Count, CrfNpcInput Input, long Scene) : CrfQuestObjective(Id, Count);

internal sealed record CrfDeliverObjective(string Id, CrfNpcInput Input, long Scene, int ItemId, int Count)
    : CrfNpcObjective(Id, Count, Input, Scene)
{
    internal override string StateTarget =>
        FormattableString.Invariant($"deliver:{Input.Action.Npc.Qualified}:{Input.Action.Action}:{ItemId}:{Count}");
}

internal sealed record CrfInteractObjective(string Id, CrfNpcInput Input, long Scene) : CrfNpcObjective(Id, 1, Input, Scene)
{
    internal override string StateTarget => $"interact:{Input.Action.Npc.Qualified}:{Input.Action.Action}";
}

internal sealed record CrfExploreObjective(string Id, long Scene, MapPoint Center, float Radius) : CrfQuestObjective(Id, 1)
{
    internal override string StateTarget => FormattableString.Invariant($"explore:{Scene}:{Center.X:R}:{Center.Y:R}:{Center.Z:R}:{Radius:R}");

    internal bool Contains(float x, float y, float z)
    {
        float dx = x - Center.X, dy = y - Center.Y, dz = z - Center.Z;
        return dx * dx + dy * dy + dz * dz <= Radius * Radius;
    }
}
