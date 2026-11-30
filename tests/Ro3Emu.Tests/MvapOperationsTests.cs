#if MVAP
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Rap.Mvap;
using Ro3Emu.Panel;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Bots;
using Ro3Emu.Server.Http;
using Ro3Emu.Server.Maps;
using Xunit.Abstractions;

namespace Ro3Emu.Tests;

public sealed class MvapOperationsTests(ITestOutputHelper output)
{
    private const string Actor = "bot-mvap-operations", Observer = "mvap-observer";
    private const string StatusPath = "/api/admin/autonomous-players";

    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task KeyedOperationsReplayAcrossAttachmentsAndPauseFencesAnInFlightActivation()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var fixture = await StartAsync();
        var host = fixture.Host;
        using var http = new HttpClient();
        Assert.Equal(HttpStatusCode.NotFound, (await CommandAsync(http, host, "0/enroll", "hidden", token: false)).Code);
        Assert.Equal(HttpStatusCode.NotFound, (await CommandAsync(http, host, "0/enroll", "hidden", forwarded: true)).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await CommandAsync(http, host, "0/enroll", null)).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await CommandAsync(http, host, "0/enroll", "wrong key")).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await CommandAsync(http, host, "0/enroll", "multiple", extraKey: true)).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await CommandAsync(http, host, "0/enroll?extra=1", "query")).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await CommandAsync(http, host, "0/enroll", "body", body: true)).Code);
        var noReceiver = await CommandAsync(http, host, "0/enroll", "no-receiver");
        Assert.Equal(HttpStatusCode.Conflict, noReceiver.Code);
        await InstallTerrainAsync(host);
        await using var observer = await host.InWorldAsync("MvapObserver", create: false, account: Observer);
        Assert.Equal(noReceiver, await CommandAsync(http, host, "0/enroll", "no-receiver"));

        var created = await CommandAsync(http, host, "0/enroll", "enroll-1");
        long role = created.Role;
        Assert.Equal(HttpStatusCode.Created, created.Code);
        Assert.Equal(created, await CommandAsync(http, host, "0/enroll", "enroll-1"));
        Assert.Equal(role, Assert.Single(await host.Service<RoleStore>().ForAccountAsync(Actor)).Id);
        Assert.Equal("request_key_conflict", (await CommandAsync(http, host, $"{role}/activate", "enroll-1")).State);

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selection = host.Service<RoleSessionService>();
        selection.SelectionPhaseForTest = (stage, session) =>
        {
            if (stage != "BeforeAttach" || session.Mvap == null) return Task.CompletedTask;
            reached.TrySetResult();
            return release.Task;
        };
        var activating = CommandAsync(http, host, $"{role}/activate", "interrupted");
        Task<Reply>? duplicate = null;
        try
        {
            await reached.Task.WaitAsync(TestServer.DefaultWait);
            duplicate = CommandAsync(http, host, $"{role}/activate", "interrupted");
            Assert.Equal(HttpStatusCode.NotFound, (await CommandAsync(http, host, $"{fixture.ObserverRole}/pause", "wrong-role")).Code);
            var ack = await CommandAsync(http, host, $"{role}/pause", "stop-1").WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(HttpStatusCode.OK, ack.Code);
            Assert.False(activating.IsCompleted);
        }
        finally
        {
            await host.OnLoopAsync(() => selection.SelectionPhaseForTest = null);
            release.TrySetResult();
        }
        var refused = await activating;
        Assert.Equal(HttpStatusCode.Conflict, refused.Code);
        Assert.Equal(refused, await duplicate!);
        await UntilDetachedAsync(host, role, count: 1);
        var active = await CommandAsync(http, host, $"{role}/activate", "activate-1");
        Assert.True(active.Code == HttpStatusCode.OK, $"Activation returned {active}. " +
            string.Join(", ", host.Service<MvapController>().Snapshot!.Events.Select(e => $"{e.Kind}/{e.Reason}")));
        Assert.Equal(refused, await CommandAsync(http, host, $"{role}/activate", "interrupted"));
        Assert.Equal("request_key_conflict",
            (await CommandAsync(http, host, $"{fixture.ObserverRole}/activate", "activate-1")).State);
        var controller = host.Service<MvapController>();
        await host.UntilAsync(() => controller.Snapshot?.Status.Timings.Policy.Count >= 1, "Policy lane did not run");
        long generation = controller.Snapshot!.Status.Attachment;
        var firstPause = await CommandAsync(http, host, $"{role}/pause", "stop-2");
        Assert.Equal(HttpStatusCode.OK, firstPause.Code);
        await UntilDetachedAsync(host, role, count: 2);
        Assert.Equal(active, await CommandAsync(http, host, $"{role}/activate", "activate-1"));
        Assert.Null(host.Service<SessionRegistry>().ByRole(role));
        Assert.Equal(HttpStatusCode.OK, (await CommandAsync(http, host, $"{role}/activate", "activate-2")).Code);
        Assert.Equal(firstPause, await CommandAsync(http, host, $"{role}/pause", "stop-2"));
        await host.UntilAsync(() => controller.Snapshot?.Status.Attachment > generation, "New activation generation missing");
        Assert.NotNull(host.Service<SessionRegistry>().ByRole(role));
        var measurements = controller.Snapshot!.Status.Timings;
        output.WriteLine($"Native fixture timing {JsonSerializer.Serialize(measurements)}");
        Assert.True(measurements.ProjectionAndGuards.Count >= 1);
        Assert.True(measurements.Navigation.Count >= 1);
        Assert.Equal(HttpStatusCode.OK, (await CommandAsync(http, host, $"{role}/deactivate", "deactivate-1")).Code);
        await UntilDetachedAsync(host, role, count: 3);
        var audit = controller.Requests.Audit();
        Assert.Equal(2, audit.AuthenticationDenied);
        Assert.InRange(audit.Decisions.Length, 1, 16);
        Assert.True(audit.Dropped > 0);
        Assert.Contains(audit.Decisions, item => item is { Command: "activate", Allowed: true, Replay: true, Code: 200 });
        Assert.Contains(audit.Decisions, item => item is { Command: "activate", Allowed: false, Replay: true, Code: 409 });
        Assert.Contains(audit.Decisions, item => item is { Command: "pause", Allowed: false, Code: 404 });
        Assert.Contains(audit.Decisions, item => item is { Command: "deactivate", Allowed: true, Replay: false });
        Assert.DoesNotContain("activate-1", JsonSerializer.Serialize(audit), StringComparison.Ordinal);
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task PausedRestartRestoresTheExactBindingAndSafeJournalSummary()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var fixture = await StartAsync();
        var host = fixture.Host;
        using var http = new HttpClient();
        await using var setup = await host.InWorldAsync("MvapObserver", create: false, account: Observer);
        long role = (await CommandAsync(http, host, "0/enroll", "enroll")).Role;
        Assert.True(role > 0);
        var journal = new RoleJournal(host.DataDir, new(fixture.Realm, Actor, role));
        var state = await journal.LoadAsync(default);
        var now = host.Clock.GetUtcNow();
        var expected = new Experience(Cue.StarterArea, MvapOptions.RootRegion, 0, ApproachResult.Refused,
            Guid.NewGuid(), now, now.AddHours(1));
        var result = new QuestResult(Guid.NewGuid(), new(MvapOptions.RootTask, 1, 0, 0), Outcome.Committed, 7, 6);
        var opportunity = new Opportunity(Guid.NewGuid(), 1, 1, new(10111, 1, 0), 1, 1,
            TimeSpan.Zero, TimeSpan.FromSeconds(1));
        var pending = new PendingQuest(result.IntentId, opportunity, result.Source, 0);
        await journal.SaveAsync((state.Record(expected, now) with { Pending = pending }).Finish(result), default);

        using var browser = new PanelTests.PanelBrowser($"http://127.0.0.1:{fixture.PanelPort}");
        Assert.Equal(HttpStatusCode.OK, (await browser.LoginAsync(Observer, "pw")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.Http.GetAsync(StatusPath)).StatusCode);
        var begin = await BodyAsync(await browser.PostAsync("/api/account/2fa/begin", new { }));
        var code = Totp.Code(Totp.FromBase32(begin.GetProperty("secret").GetString()!)!, Totp.TimeStep(DateTimeOffset.UtcNow));
        var recovery = (await BodyAsync(await browser.PostAsync("/api/account/2fa/enable", new { code })))
            .GetProperty("recoveryCodes")[0].GetString();
        await setup.DisposeAsync();
        await host.RestartAsync();

        using var restarted = new PanelTests.PanelBrowser($"http://127.0.0.1:{fixture.PanelPort}");
        var challenge = (await BodyAsync(await restarted.LoginAsync(Observer, "pw"))).GetProperty("challenge").GetString();
        Assert.Equal(HttpStatusCode.Unauthorized, (await restarted.Http.GetAsync(StatusPath)).StatusCode);
        await BodyAsync(await restarted.PostAsync("/api/login/2fa", new { challenge, code = recovery }));
        var status = await restarted.GetJsonAsync(StatusPath);
        Assert.Equal(role, status.GetProperty("role").GetInt64());
        Assert.Equal("paused", status.GetProperty("state").GetString());
        Assert.Equal(0, status.GetProperty("attachment").GetInt64());
        Assert.Equal(1, status.GetProperty("memoryCount").GetInt32());
        Assert.Equal(result.IntentId, status.GetProperty("recoverableResults")[0].GetProperty("intentId").GetGuid());
        Assert.Null(host.Service<SessionRegistry>().ByRole(role));
        Assert.Equal(HttpStatusCode.NotFound, (await CommandAsync(http, host, $"{fixture.ObserverRole}/pause", "wrong")).Code);
        Assert.Equal(new(HttpStatusCode.OK, role, "paused"), await CommandAsync(http, host, $"{role}/pause", "right"));
        Assert.Equal(HttpStatusCode.Conflict, (await CommandAsync(http, host, $"{role}/activate", "no-observer")).Code);

        string primary = Assert.Single(Directory.GetFiles(Path.Combine(host.DataDir, "mvap"), "*.json"));
        var invalid = "invalid binding checkpoint"u8.ToArray();
        await using (var observer = await host.InWorldAsync("MvapObserver", create: false, account: Observer))
        {
            await File.WriteAllBytesAsync(primary, invalid);
            Assert.Equal("quarantined", (await CommandAsync(http, host, $"{role}/activate", "changed-primary")).State);
            Assert.Null(host.Service<SessionRegistry>().ByRole(role));
        }
        await host.RestartAsync();
        var quarantined = host.Service<MvapController>().Snapshot!.Status;
        Assert.Equal("quarantined", quarantined.State);
        Assert.Equal(0, quarantined.Role);
        Assert.Equal(HttpStatusCode.NotFound, (await CommandAsync(http, host, $"{role}/pause", "corrupt")).Code);
        Assert.Equal(invalid, await File.ReadAllBytesAsync(primary));
    }

    [SupportedOSPlatform("linux")]
    private static Task UntilDetachedAsync(TestServer host, long role, int count) => host.UntilAsync(
        () => host.Service<SessionRegistry>().ByRole(role) == null &&
            host.Service<MvapController>().Snapshot is { Status.State: "paused" } snapshot &&
            snapshot.Events.Count(e => e is { Kind: "lifecycle", Reason: "native_detach_finished" }) >= count,
        "Ordinary native disconnect did not complete");

    private static async Task<Fixture> StartAsync()
    {
        var root = Directory.CreateTempSubdirectory("mvap-operations-");
        try
        {
            long observer;
            string realm;
            await using (var initial = await TestServer.StartSyntheticAsync(dataDir: root.FullName))
            {
                using var client = new HttpClient();
                Assert.Equal(HttpStatusCode.NotFound, (await CommandAsync(client, initial, "0/enroll", "disabled")).Code);
                await using var ordinary = await initial.InWorldAsync("MvapObserver", account: Observer);
                observer = initial.Session(ordinary).Role!.Id;
                realm = initial.Service<RoleStore>().RewardRealmId;
            }
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int panelPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            const string option = "--Ro3Emu:SoloWorld:AutonomousPlayer:";
            var host = await TestServer.StartSyntheticAsync(o =>
            {
                o.GmOpenWhenEmpty = false;
                o.Panel.Enabled = true;
                o.Panel.Port = panelPort;
                o.Panel.Roles[Observer] = "Admin";
            }, dataDir: root.FullName, args: [option + "Enabled=true", option + $"RealmId={realm}",
                option + $"Account={Actor}", option + "RoleName=MvapOperations", option + $"ObserverRole={observer}"]);
            return new(host, root, realm, observer, panelPort);
        }
        catch
        {
            root.Delete(recursive: true);
            throw;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_maps")]
    private static extern ref Dictionary<long, MapWorld?> Maps(WorldData world);

    private static Task InstallTerrainAsync(TestServer host)
    {
        const int header = 48, block = 30;
        var bytes = new byte[header + 16 + block * block * 4];
        BitConverter.TryWriteBytes(bytes.AsSpan(20), block);
        BitConverter.TryWriteBytes(bytes.AsSpan(24), block);
        BitConverter.TryWriteBytes(bytes.AsSpan(28), block);
        BitConverter.TryWriteBytes(bytes.AsSpan(header), header + 16);
        for (int i = header + 16; i < bytes.Length; i += 4) bytes[i] = 0x80;
        var path = Path.Combine(host.DataDir, "fixture-nav.bytes");
        File.WriteAllBytes(path, bytes);
        return host.OnLoopAsync(() =>
        {
            Maps(host.Service<WorldData>())[MvapOptions.SouthGate] = new MapWorld
            {
                SceneEntry = MvapOptions.SouthGate,
                Born = new(5.5f, 0, 5.5f, 0),
                Nav = NavGrid.Load(path),
                Regions = new Dictionary<long, MapRegion>
                {
                    [MvapOptions.RootRegion] = new(MvapOptions.RootRegion, 12.5f, 0, 12.5f, 3, 3, "", 1),
                    [MvapOptions.PlotRegion] = new(MvapOptions.PlotRegion, 20.5f, 0, 20.5f, 3, 3, "", 1),
                },
            };
        });
    }

    private static async Task<Reply> CommandAsync(HttpClient http, TestServer host, string route, string? key,
        bool token = true, bool forwarded = false, bool extraKey = false, bool body = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{host.Http}/ro3emu/autonomous-player/{route}");
        if (token) request.Headers.Add(OperatorToken.Header, OperatorToken.Read(host.DataDir));
        if (key != null) request.Headers.Add(MvapRequests.KeyHeader, extraKey ? [key, "extra"] : [key]);
        if (forwarded) request.Headers.Add("X-Forwarded-For", "192.0.2.3");
        if (body) request.Content = JsonContent.Create(new { role = 1 });
        using var response = await http.SendAsync(request);
        if (response.Content.Headers.ContentType?.MediaType != "application/json") return new(response.StatusCode, 0, "");
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new(response.StatusCode, json.GetProperty("role").GetInt64(), json.GetProperty("state").GetString()!);
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
    {
        using (response)
        {
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }

    private sealed record Reply(HttpStatusCode Code, long Role, string State);

    private sealed record Fixture(TestServer Host, DirectoryInfo Root, string Realm, long ObserverRole, int PanelPort)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            Root.Delete(recursive: true);
        }
    }
}
#endif
