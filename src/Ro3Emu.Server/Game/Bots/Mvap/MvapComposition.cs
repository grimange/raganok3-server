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
        app.MapPost("/ro3emu/autonomous-player/{roleId:long}/{command}", async
            (long roleId, string command, HttpRequest request, MvapController actor) =>
        {
            if (request.QueryString.HasValue || request.ContentLength is > 0 || request.Headers.ContainsKey("Transfer-Encoding"))
                return Results.BadRequest();
            if (!OperatingSystem.IsLinux()) return Results.NotFound();
            var (code, role, state) = await actor.CommandAsync(command, roleId);
            return Results.Json(new { role, state }, statusCode: code);
        }).RequireOperator();
    }
}
