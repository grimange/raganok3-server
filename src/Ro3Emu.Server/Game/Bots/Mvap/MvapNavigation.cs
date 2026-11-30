using System.Diagnostics;
using Romsg;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

internal static class MvapNavigation
{
    // Only direct, bounded segments inside the disclosed actor-to-cue corridor are queried.
    // Alternate legs keep the same goal and stay within 1.5 m of the direct bearing.
    internal static MapPoint? Leg(NavGrid nav, MapPoint from, MapPoint destination, int approach, float meters,
        long started, CancellationToken stop)
    {
        float dx = destination.X - from.X, dz = destination.Z - from.Z;
        float distance = MathF.Sqrt(dx * dx + dz * dz);
        if (!float.IsFinite(distance) || distance is <= 0.05f or > 32 || meters <= 0 ||
            stop.IsCancellationRequested || Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 100)
            return null;
        if (approach != 0 && distance > 4)
        {
            var (sin, cos) = MathF.SinCos(MathF.PI * (25f / 180));
            if (approach == 2) sin = -sin;
            (dx, dz) = (cos * dx - sin * dz, sin * dx + cos * dz);
        }
        var ratio = MathF.Min(1, meters / distance);
        float x = from.X + dx * ratio, z = from.Z + dz * ratio;
        if (nav.WalkHeight(x, z, from.Y) is not { } y || !nav.CanWalk(from.X, from.Y, from.Z, x, z))
            return null;
        return new(x, y, z, MathF.Atan2(dx, dz) * 180 / MathF.PI);
    }

    internal static bool Strict(NavGrid? nav, Vec3 from, WalkReq walk)
    {
        var to = walk.Pos;
        if (walk.BStop) return from.Equals(to) && walk.SpeedRate == 0;
        float dx = to.X - from.X, dz = to.Z - from.Z;
        return walk.SpeedRate == 1 && dx * dx + dz * dz <= 25 &&
            nav?.WalkHeight(to.X, to.Z, from.Y) is { } ground && MathF.Abs(to.Y - ground) <= 0.01f &&
            nav.CanWalk(from.X, from.Y, from.Z, to.X, to.Z);
    }

    internal static MapPoint Current(GameSession session) =>
        new(session.Position.X, session.Position.Y, session.Position.Z, session.Face);
}
