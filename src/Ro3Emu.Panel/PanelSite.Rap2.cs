using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Ro3Emu.Panel;

public sealed partial class PanelSite
{
    private const string Rap2Path = "/api/admin/rap2";
    private sealed record Rap2Stop(string? Generation);
    private sealed record Rap2Report(int Schema, string? RoleId, string? Generation, string? State,
        DateTimeOffset UpdatedUtc, string? StopOwner, string? StopRequestedBy, string? Intention,
        JsonElement? Observed, JsonElement[]? Events);

    private IEnumerable<Route> Rap2Routes() =>
    [
        Get(Rap2Path, Access.Admin, Rap2Async),
        Get(Rap2Path + "/observations", Access.Admin, Rap2Async),
        Post(Rap2Path + "/{}/stop", Access.Admin, Rap2Async),
    ];

    private static bool Rap2Id(string? value, out long id) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id) &&
        id > 0 && value == id.ToString(CultureInfo.InvariantCulture);

    private static bool Recent(DateTimeOffset? at, DateTimeOffset now, int seconds) =>
        at.HasValue && at.Value <= now && now - at.Value < TimeSpan.FromSeconds(seconds);

    private static T? ReadRap2File<T>(string path, int maxBytes)
    {
        if (!File.Exists(path)) return default;
        if (File.ResolveLinkTarget(path, false) != null) throw new InvalidDataException();
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length == 0 || input.Length > maxBytes) throw new InvalidDataException();
        return JsonSerializer.Deserialize<T>(input, Json);
    }

    private static Rap2Report? ReadRap2Report(string directory, string id)
    {
        try
        {
            var report = ReadRap2File<Rap2Report>(Path.Combine(directory, id + ".json"), 131072);
            if (report is { Schema: 1, State: "attached" or "detached", Generation: { } generation } &&
                report.RoleId == id && Guid.TryParseExact(generation, "N", out var parsed) &&
                parsed.ToString("N") == generation && report.UpdatedUtc != default) return report;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    private async Task<bool> Rap2StaffAsync(Call call) =>
        _ops.ListedRoleOf(call.Signed) == PanelRole.Admin && _sessions.SecondFactor(call.SessionId) &&
        (await _ops.TwoFactorAsync(call.Signed)).Enabled;

    private async Task<Reply> Rap2Async(Call call)
    {
        if (!await Rap2StaffAsync(call))
            return Reply.Error(403, "A listed Admin signed in with a verified second factor is required.");
        try
        {
            string state = Environment.GetEnvironmentVariable("XDG_STATE_HOME") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
            string directory = Environment.GetEnvironmentVariable("RAP2_PANEL_DIRECTORY") ?? Path.Combine(state, "rap2", "panel");
            if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory) ||
                Directory.ResolveLinkTarget(directory, false) != null || ((int)File.GetUnixFileMode(directory) & 0x3f) != 0)
                return Reply.Error(503, "The private RAP 2.0 roster is unavailable.");
            string[]? ids = ReadRap2File<string[]>(Path.Combine(directory, "roster.json"), 8192);
            if (ids == null || ids.Any(id => !Rap2Id(id, out _)) || ids.Distinct().Count() != ids.Length)
                return Reply.Error(503, "The enrolled RAP 2.0 roster is unavailable.");
            if (call.Args.Length != 0) return await StopRap2Async(call, directory, ids);

            if (call.Context.Request.Path == Rap2Path + "/observations")
            {
                var now = _clock.GetUtcNow();
                return Reply.Ok(new { now, roles = ids.Select(id =>
                {
                    var r = ReadRap2Report(directory, id);
                    if (r is null) return new { roleId = id, report = (object?)null };
                    string command = Path.Combine(directory, $"{id}.{r.Generation}.stop");
                    bool owned = r.StopOwner == call.Signed;
                    return new { roleId = id, report = (object?)new
                    {
                        r.State, r.UpdatedUtc, r.Intention, observed = Rap2Sample(r.Observed), events = Rap2Events(r.Events),
                        accepted = r.StopRequestedBy != null, pending = File.Exists(command),
                        generation = owned && r.State == "attached" && Recent(r.UpdatedUtc, now, 10) ? r.Generation : null
                    }};
                }).ToArray() });
            }

            var roles = new List<object>();
            foreach (string id in ids)
            {
                Rap2Id(id, out long numericId);
                var sheet = await _backend.CharacterAsync(numericId);
                roles.Add(new { roleId = id, sheet = sheet == null ? null : new
                {
                    sheet.Name, sheet.Account, sheet.Class, sheet.Level, sheet.JobLevel, sheet.Exp, sheet.JobExp,
                    sheet.ClassId, sheet.MapId, sheet.Map, sheet.StatPoints, sheet.Stats, sheet.Skills, sheet.Live,
                    equipment = sheet.Equipment.Select(e => new { e.Grid, e.Slot, e.Item.ItemId, e.Item.Name, e.Strengthen, e.Refine })
                } });
            }
            return Reply.Ok(new { capturedUtc = _clock.GetUtcNow(), roles });
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return Reply.Error(503, "The private RAP 2.0 data is unavailable.");
        }
    }

    private async Task<Reply> StopRap2Async(Call call, string directory, string[] ids)
    {
        string id = call.Args[0];
        if (!ids.Contains(id) || !Rap2Id(id, out long numericId)) return Reply.Error(404, "Role is not enrolled.");
        var form = await BodyAsync<Rap2Stop>(call);
        if (form?.Generation is not { } generation || !Guid.TryParseExact(generation, "N", out _))
            return Reply.Error(400, "Choose the current runtime attachment.");
        var sheet = await _backend.CharacterAsync(numericId);
        var census = _backend.Online();
        var report = ReadRap2Report(directory, id);
        var now = _clock.GetUtcNow();
        if (sheet == null || !Recent(census.CapturedUtc, now, 5) ||
            !census.Players.Any(p => p.Name == sheet.Name && p.Account == sheet.Account && p.State == "inWorld") ||
            report is not { State: "attached" } || report.Generation != generation || !Recent(report.UpdatedUtc, now, 10))
            return Reply.Error(409, "The role needs a fresh in-world session and matching runtime attachment.");
        if (report.StopOwner != call.Signed || !await Rap2StaffAsync(call))
            return Reply.Error(403, "Control of this attachment is delegated to its designated Admin.");
        string command = Path.Combine(directory, $"{id}.{generation}.stop");
        string temporary = command + "." + Guid.NewGuid().ToString("N") + ".tmp";
        if (report.StopRequestedBy != null || File.Exists(command)) return Reply.Error(409, "A stop is already requested.");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, new { roleId = id, generation, actor = call.Signed }, Json);
            File.Move(temporary, command);
        }
        catch (IOException) when (File.Exists(command)) { return Reply.Error(409, "A stop is already requested."); }
        finally { File.Delete(temporary); }
        LogRap2Stop(_log, id, generation, call.Signed);
        return Reply.Ok(new { requested = true });
    }

    [LoggerMessage(0, LogLevel.Information, "RAP2 stop requested for role {Role} attachment {Generation} by {Actor}.")]
    private static partial void LogRap2Stop(ILogger logger, string role, string generation, string actor);
}
