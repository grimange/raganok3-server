#if MVAP
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Romsg;
using Ro3Emu.Server;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Bots;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

public sealed class MvapMapDataFactAttribute : FactAttribute
{
    public const string DataEnvironment = "RO3EMU_MVAP_GAME_DATA";

    public MvapMapDataFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(DataEnvironment) is not { Length: > 0 } path || !Directory.Exists(path))
            Skip = "Requires the operator's read-only game content export.";
    }
}

public sealed class MvapMapTests
{
    [MvapMapDataFact]
    public void SouthGateCuesAreReachableWithBoundedGroundedNativeLegs()
    {
        var options = Options.Create(new ServerOptions
        {
            GameDataDir = Environment.GetEnvironmentVariable(MvapMapDataFactAttribute.DataEnvironment)
        });
        var data = new GameData(options, NullLogger<GameData>.Instance);
        var world = new WorldData(options, data, NullLogger<WorldData>.Instance);
        float step = MathF.Min(3.5f, 0.75f * data.JobAttributes(1000).GetValueOrDefault(113, RoleSessionService.DefaultSpeed) / 100);
        Assert.Equal(3.5f, step);
        var map = world.Map(MvapOptions.SouthGate);
        Assert.NotNull(map);
        var nav = map.Nav;
        Assert.NotNull(nav);
        Assert.True(map.Born.HasValue);
        var born = map.Standable(map.Born.GetValueOrDefault());
        var root = map.Regions[MvapOptions.RootRegion];
        var plot = map.Regions[MvapOptions.PlotRegion];
        var landmark = Assert.Single(map.Npcs, npc => npc.NpcId == MvapOptions.Landmark);
        Assert.Equal(1, root.Shape);
        Assert.Equal(1, plot.Shape);
        Assert.Empty(root.Actions);
        Assert.Empty(plot.Actions);

        var first = Follow(nav, born, new(root.X, root.Y, root.Z, 0), 1, step);
        var second = Follow(nav, first, new(plot.X, plot.Y, plot.Z, 0), 1, step);
        var explored = Follow(nav, born, new(landmark.X, landmark.Y, landmark.Z, 0), 3, step);
        var fromLandmark = Follow(nav, explored, new(root.X, root.Y, root.Z, 0), 1, step, expectAlternate: true);
        Assert.True(root.Contains(first.X, first.Z));
        Assert.True(plot.Contains(second.X, second.Z));
        Assert.True(root.Contains(fromLandmark.X, fromLandmark.Z));
    }

    private static MapPoint Follow(NavGrid nav, MapPoint from, MapPoint to, float arrival, float step, bool expectAlternate = false)
    {
        Assert.True(Distance(from, to) <= 32);
        bool adapted = false;
        int approach = 0;
        for (int i = 0; i < 20 && Distance(from, to) > arrival; i++)
        {
            var next = MvapNavigation.Leg(nav, from, to, approach, step, Stopwatch.GetTimestamp(), default);
            if (!next.HasValue)
            {
                adapted = true;
                for (int alternative = 0; alternative < 3; alternative++)
                {
                    next = MvapNavigation.Leg(nav, from, to, alternative, step, Stopwatch.GetTimestamp(), default);
                    if (!next.HasValue) continue;
                    approach = alternative;
                    break;
                }
            }
            Assert.True(next.HasValue, $"All qualified approaches to leg {i} refused at {from} toward {to}.");
            var point = next.GetValueOrDefault();
            Assert.True(MvapNavigation.Strict(nav, Vector(from), new WalkReq { Pos = Vector(point), SpeedRate = 1 }));
            Assert.False(MvapNavigation.Strict(nav, Vector(from),
                new WalkReq { Pos = Vector(point with { Y = point.Y + 1 }), SpeedRate = 1 }));
            from = point;
        }
        Assert.True(Distance(from, to) <= arrival, $"Did not reach {to} from {from}.");
        Assert.Equal(expectAlternate, adapted);
        return from;
    }

    private static Vec3 Vector(MapPoint point) => new() { X = point.X, Y = point.Y, Z = point.Z };
    private static float Distance(MapPoint from, MapPoint to) => float.Hypot(to.X - from.X, to.Z - from.Z);
}
#endif
