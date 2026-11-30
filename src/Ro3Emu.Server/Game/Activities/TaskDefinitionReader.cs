using System.Text.Json;
using Ro3Emu.Server.Data;
using static Ro3Emu.Server.Game.TaskService;

namespace Ro3Emu.Server.Game;

internal static class TaskDefinitionReader
{
    internal static Dictionary<long, TaskDef> Read(GameData data)
    {
        var defs = new Dictionary<long, TaskDef>();
        foreach (var row in data.Table("TaskConfig").Values)
        {
            long id = GameData.Int(row, "_iTaskID");
            if (id == 0) continue;
            defs[id] = new TaskDef(id, (int)GameData.Int(row, "_iTaskType"), Longs(row, "_kPreTask"), GameData.Int(row, "_iCondition"),
                (int)First(row, "_kAcceptTask"), (int)First(row, "_kDeliverTask"), Targets(row), GameData.Int(row, "_iAward"),
                Longs(row, "_kEXP") is [1, var exp, ..] ? exp : 0,
                Longs(row, "_kAcceptTask"), Longs(row, "_kDeliverTask"), Actions(row, "_kAcceptAction"), Actions(row, "_kEXECAction"), Actions(row, "_kTrack"));
        }
        return defs;
    }

    private static long First(JsonElement row, string field) => Longs(row, field) is [var first, ..] ? first : 0;

    private static long[][] Targets(JsonElement row) =>
        row.TryGetProperty("_kProgressTarget", out var a) && a.ValueKind == JsonValueKind.Array
            ? [.. a.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Array && t.GetArrayLength() > 0).Select(t => t.EnumerateArray().Select(e => (long)(GameData.Number(e) ?? 0)).ToArray())]
            : [];
}
