using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    private const string CliLauncher = "RO3EMU_SCECTL";

    public sealed class SceCtlCampaignFactAttribute : FactAttribute
    {
        public SceCtlCampaignFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(CliLauncher))
                || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(StudioResults)))
                Skip = $"Set {CliLauncher} and {StudioResults} and install Playwright to run CLI qualification.";
        }
    }

    [SceCtlCampaignFact]
    public async Task SceCtlStagesStudioInteroperableCampaignAndRollsBackAfterGameplay()
    {
        using var workshop = new WorkshopFixture();
        using var dungeon = new DungeonFixture(CrossingKeep);
        using var objective = new ObjectiveFixture();
        int port = TestPorts.FreePort();
        await using var host = await StartStudioHost(workshop, dungeon, objective, port);
        using var editor = await ContentEditorAsync(host, port);
        string evidence = Path.Combine(Path.GetFullPath(Environment.GetEnvironmentVariable(StudioResults)!), "scectl");

        await RunSceCtl(port, evidence, "author");
        await RunStudioBrowser(port, "cli-edit", evidence);
        await RunSceCtl(port, evidence, "select");
        await AssertManagedSelectionAsync(editor, 0, StudioRevision + 1);
        Assert.DoesNotContain(host.Service<WorldData>().Map(Field)!.Npcs, n => n.CrfInput != null);

        await host.RestartAsync();
        long role = await PlayStudioCampaign(host);
        await PlayStudioWaystation(host);
        await PlayStudioDungeons(host);
        await RunSceCtl(port, evidence, "rollback");
        await host.RestartAsync();

        Assert.DoesNotContain(host.Service<WorldData>().Map(Field)!.Npcs, n => n.CrfInput != null);
        Assert.True((await GeneralBook(host, role))[DialogueQuest].Completed);
        Assert.Equal(1, host.Service<RoleStore>().LoadProgress(role).Skills[FieldSkill]);
        await RunSceCtl(port, evidence, "restored");
    }

    [SceCtlCampaignFact]
    public async Task SceCtlAndStudioShareRevisionAdmission()
    {
        using var workshop = new WorkshopFixture();
        using var dungeon = new DungeonFixture(CrossingKeep);
        using var objective = new ObjectiveFixture();
        int port = TestPorts.FreePort();
        await using var host = await StartStudioHost(workshop, dungeon, objective, port);
        using var editor = await ContentEditorAsync(host, port);
        var evidence = Path.Combine(Path.GetFullPath(Environment.GetEnvironmentVariable(StudioResults)!), "revision-admission");
        await RunStudioBrowser(port, "admission", evidence);
        await AssertManagedSelectionAsync(editor, 0, 0);
    }

    private static Task RunSceCtl(int port, string evidence, string phase)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Fixtures", "SceCtl", "qualify.cjs");
        return RunAuthoringFixture(script, evidence, phase, Environment.GetEnvironmentVariable(CliLauncher)!,
            PanelAddress(port), evidence, phase);
    }
}
