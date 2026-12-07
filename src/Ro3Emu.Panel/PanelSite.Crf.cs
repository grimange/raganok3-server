using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace Ro3Emu.Panel;

public sealed partial class PanelSite
{
    // A 1 MiB manifest encoded as a JSON string can use six characters per input byte.
    private const int CrfBodyLimit = 6 * 1024 * 1024 + MaxBody;
    private const string CrfRoot = "/api/admin/content";
    private sealed record StageContent(long? Parent, string? Slot, string? Manifest, bool Remove);
    private sealed record SelectContent(long? Revision, long? Expected);

    private static IEnumerable<Route> CrfRoutes(IPanelCrfContent content) =>
    [
        Get(CrfRoot, Access.Admin, async _ => Reply.Ok(await content.OverviewAsync())),
        Get(CrfRoot + "/revisions/{}", Access.Admin, async call => Found(await content.RevisionAsync(RevisionId(call)), "Revision")),
        Get(CrfRoot + "/revisions/{}/packs/{}", Access.Admin, async call =>
            await content.ManifestAsync(RevisionId(call), call.Args[1]) is { } manifest
                ? Reply.Ok(new { manifest }) : Found(null, "Pack slot")),
        Get(CrfRoot + "/revisions/{}/validate", Access.Admin, async call => Reply.Ok(await content.ValidateAsync(RevisionId(call)))),
        Post(CrfRoot + "/revisions", Access.Admin, call => StageContentAsync(content, call)),
        Post(CrfRoot + "/selection", Access.Admin, call => SelectContentAsync(content, call)),
        Get(CrfRoot + "/catalogue", Access.Admin, call => FindContentAssets(content, call)),
        Get(CrfRoot + "/players", Access.Admin, call => FindContentPlayerAsync(content, call)),
        Get(CrfRoot + "/players/{}", Access.Admin, async call => Found(await content.PlayerAsync(RoleId(call)), "Character")),
    ];

    private static Task<Reply> FindContentAssets(IPanelCrfContent content, Call call)
    {
        var query = call.Query("q").Trim();
        var template = call.Query("npc");
        int? npc = template.Length == 0 ? null : int.TryParse(template, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0
            ? id : throw new PanelRefusalException("Enter a valid NPC template ID.");
        if (query.Length > 80 || query.Any(char.IsControl))
            throw new PanelRefusalException("Search by name or ID using at most 80 characters.");
        return Task.FromResult(Reply.Ok(content.Catalogue(call.Query("kind"), query, npc)));
    }

    private static async Task<Reply> FindContentPlayerAsync(IPanelCrfContent content, Call call)
    {
        string? name = call.Query("name")?.Trim();
        if (name is not { Length: > 0 and <= NameMax } || name.Any(char.IsControl))
            throw new PanelRefusalException("Enter an exact character name of at most 64 characters.");
        return Found(await content.PlayerAsync(name), "Character");
    }

    private static async Task<Reply> StageContentAsync(IPanelCrfContent content, Call call)
    {
        var form = await BodyAsync<StageContent>(call, CrfBodyLimit);
        if (form is not { Parent: >= 0, Slot: { } slot } || form.Remove == (form.Manifest != null))
            throw new PanelRefusalException("Provide a base revision and slot with a manifest or request removal.");
        long revision = await content.StageAsync(call.Signed, form.Parent.Value, slot, form.Manifest);
        return Reply.Ok(new { revision });
    }

    private static async Task<Reply> SelectContentAsync(IPanelCrfContent content, Call call)
    {
        var form = await BodyAsync<SelectContent>(call);
        if (form is not { Revision: >= 0, Expected: >= 0 })
            throw new PanelRefusalException("Provide the target revision and the current selection.");
        await content.SelectAsync(call.Signed, form.Revision.Value, form.Expected.Value);
        return Reply.Ok(new { selected = form.Revision.Value });
    }

    private static Reply Found(object? data, string label) =>
        data == null ? Reply.Error(StatusCodes.Status404NotFound, $"{label} was not found.") : Reply.Ok(data);

    private static long RevisionId(Call call) => ParseContentId(call, 0, "revision ID");
    private static long RoleId(Call call) => ParseContentId(call, 1, "character ID");

    private static long ParseContentId(Call call, long min, string label) =>
        long.TryParse(call.Args[0], NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id >= min
            ? id : throw new PanelRefusalException($"Enter a valid {label}.");
}
