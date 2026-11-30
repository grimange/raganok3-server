using System.Runtime.Versioning;
using System.Text.Json;
using Ro3Emu.Panel;

namespace Ro3Emu.Server.Game.Bots;

[SupportedOSPlatform("linux")]
internal sealed class MvapPanelSource(MvapController actor) : IPanelAutonomousPlayer
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    internal const int EventBytes = 1024;

    public PanelAutonomousReply? Read(long? role, long? after, string? epoch)
    {
        if (actor.Snapshot is not { } snapshot || (role != null && role != snapshot.Status.Role)) return null;
        var tag = string.Concat((char)34, snapshot.Status.Epoch, "-", snapshot.Status.Updated.ToUnixTimeMilliseconds(), "-", after, (char)34);
        if (after is not { } cursor) return new(snapshot.Status, tag);
        bool reset = epoch != snapshot.Status.Epoch || cursor > snapshot.Status.Latest;
        if (reset) cursor = 0;
        return new(Page(snapshot, cursor, reset), tag);
    }

    internal static MvapPage Page(MvapSnapshot snapshot, long cursor, bool reset = false)
    {
        var events = new List<MvapEvent>(25);
        bool gap = reset, oversizeMaterial = false;
        long next = cursor;
        foreach (var entry in snapshot.Events.Where(e => e.Sequence > cursor).Take(25))
        {
            gap |= entry.Sequence != next + 1;
            next = entry.Sequence;
            if (JsonSerializer.SerializeToUtf8Bytes(entry, Wire).Length <= EventBytes) events.Add(entry);
            else
            {
                gap = true;
                oversizeMaterial |= entry.Material;
            }
        }
        return new(snapshot.Status, events, gap || next == cursor && snapshot.Status.Latest > cursor,
            next == cursor ? snapshot.Status.Latest : next, oversizeMaterial);
    }
}

internal sealed record MvapPage(MvapStatus Status, List<MvapEvent> Events, bool Gap, long Next, bool OversizeMaterial);
