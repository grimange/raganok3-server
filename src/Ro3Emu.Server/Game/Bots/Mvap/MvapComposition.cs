using System.Globalization;
using Ro3Emu.Panel;
using Ro3Emu.Server.Http;

namespace Ro3Emu.Server.Game.Bots;

internal static class MvapComposition
{
    internal static void Add(WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection("Ro3Emu:SoloWorld:AutonomousPlayer").Get<MvapOptions>();
        if (options is not { Enabled: true }) return;
        options.Validate();
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<MvapController>();
        builder.Services.AddHostedService(services => OperatingSystem.IsLinux()
            ? services.GetRequiredService<MvapController>() : throw new PlatformNotSupportedException());
        builder.Services.AddSingleton<IPanelAutonomousPlayer, MvapPanelSource>();
    }

    internal static void Map(WebApplication app)
    {
        if (!OperatingSystem.IsLinux() || app.Services.GetService<MvapOptions>() is not { Enabled: true }) return;
        app.MapPost("/ro3emu/autonomous-player/{roleId}/{command}", async
            (string roleId, string command, HttpRequest request, MvapController actor) =>
        {
            if (!OperatingSystem.IsLinux()) return Results.NotFound();
            var requests = actor.Requests;
            bool known = command is "enroll" or "activate" or "pause" or "deactivate";
            long role = 0;
            bool validRole = roleId.Length <= 19 && long.TryParse(roleId, NumberStyles.None, CultureInfo.InvariantCulture, out role);
            MvapCommandResult result;
            if (!known || !validRole || (command == "enroll" ? role != 0 : role <= 0))
                result = requests.Record(known ? command : "invalid", validRole ? role : null, new(400, 0, "invalid_command"));
            else if (request.QueryString.HasValue || request.ContentLength is > 0 || request.Headers.ContainsKey("Transfer-Encoding"))
                result = requests.Record(command, role, new(400, 0, "invalid_request"));
            else if (!request.Headers.TryGetValue(MvapRequests.KeyHeader, out var keys) || keys.Count != 1 ||
                keys[0] is not { } key || !MvapRequests.ValidKey(key))
                result = requests.Record(command, role, new(400, 0, "invalid_request_key"));
            else
                result = await requests.RunAsync(key, command, role, actor.IsExactStop(command, role),
                    () => OperatingSystem.IsLinux() ? actor.CommandAsync(command, role) : Task.FromResult(new MvapCommandResult(404, 0, "unavailable")));
            return Results.Json(new { role = result.Role, state = result.State }, statusCode: result.Code);
        }).RequireOperator(context =>
        {
            if (OperatingSystem.IsLinux()) context.RequestServices.GetRequiredService<MvapController>().Requests.DenyAuthentication();
        });
    }
}
