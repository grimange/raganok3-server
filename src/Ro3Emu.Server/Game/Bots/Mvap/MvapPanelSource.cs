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
        var events = new List<MvapEvent>(25);
        bool gap = reset;
        long next = cursor;
        foreach (var entry in snapshot.Events.Where(e => e.Sequence > cursor).Take(25))
        {
            gap |= entry.Sequence != next + 1;
            next = entry.Sequence;
            if (JsonSerializer.SerializeToUtf8Bytes(entry, Wire).Length <= EventBytes) events.Add(entry);
            else gap = true;
        }
        return new(new
        {
            snapshot.Status,
            Events = events,
            Gap = gap || next == cursor && snapshot.Status.Latest > cursor,
            Next = next == cursor ? snapshot.Status.Latest : next,
        }, tag);
    }
}
