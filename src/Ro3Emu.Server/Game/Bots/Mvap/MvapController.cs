using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.Versioning;
using Google.Protobuf;
using Microsoft.Extensions.Options;
using Rap.Mvap;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

[SupportedOSPlatform("linux")]
internal sealed class MvapController(MvapOptions config, IOptions<ServerOptions> options, AccountStore accounts, RoleStore roles,
    GameLoop loop, GameMessageHandler messages, RoleSessionService roleSessions, TaskService tasks, TaskDomainService domains,
    WorldData data, World world, SessionRegistry sessions, MaintenanceMode maintenance, ILogger<MvapController> log) : IHostedService, IGameTicker
{
    private static readonly TimeSpan Cadence = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan IntentLife = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan ScanGap = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(15);
    private readonly Admission _admission = new();
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly LatestWorker<Frame, Planned> _worker = new(Decide);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly MvapTrace _trace = new();
    private readonly HashSet<Cue> _crossings = [];
    private GameSession? _actor, _receiver;
    private AttachmentLease? _lease, _receiverLease;
    private MapWorld? _map;
    private RoleJournal? _journal;
    private RoleState? _state;
    private Frame? _frame;
    private WalkReq? _walk;
    private Intent? _ownerIntent;
    private Commitment? _commitment;
    private Arm? _arm;
    private bool _walkApplied, _entered, _busy, _open, _quarantine, _attaching, _detachPosted, _dwellBroken;
    private long _actorScene, _observerScene, _actorWorld, _observerWorld;
    private long _activation, _sequence, _facts, _role;
    private Guid _attachment;
    private TimeSpan _next, _lastScan, _drainStarted, _nextPublish;
    private string _mode = "paused";

    internal MvapSnapshot? Snapshot => _trace.Read();
    private DateTimeOffset Utc => loop.Time.GetUtcNow();

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await loop.InvokeAsync(() =>
        {
            Publish();
            return Task.CompletedTask;
        });
        loop.Add(this);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _shutdown.CancelAsync();
        await loop.InvokeAsync(() =>
        {
            Fence("host_stop");
            return Task.CompletedTask;
        });
        await _commands.WaitAsync(cancellationToken);
        try
        {
            long start = Stopwatch.GetTimestamp();
            while (await loop.InvokeAsync(() => Task.FromResult(_actor != null)) &&
                Stopwatch.GetElapsedTime(start) < DrainLimit)
                await Task.Delay(50, cancellationToken);
        }
        finally
        {
            _commands.Release();
            loop.Remove(this);
            await _worker.DisposeAsync();
            _shutdown.Dispose();
        }
    }

    internal async Task<(int Code, long Role, string State)> CommandAsync(string command, long id)
    {
        if (command is not ("enroll" or "activate" or "pause" or "deactivate") ||
            (command == "enroll" ? id != 0 : id <= 0)) return (400, 0, "invalid_command");
        if (!_commands.Wait(0)) return (409, 0, "command_busy");
        try
        {
            if (_shutdown.IsCancellationRequested) return (503, 0, "stopping");
            if (command is "pause" or "deactivate")
                return await loop.InvokeAsync(() =>
                {
                    if (_role != id) return Task.FromResult((404, 0L, "unknown_role"));
                    Fence(command);
                    return Task.FromResult((200, _role, _mode));
                });
            if (!await loop.InvokeAsync(() => Task.FromResult(FindReceiver() != null &&
                _actor == null && !_busy && !_quarantine && !maintenance.Refuses(config.Account))))
                return (409, 0, "receiver_or_lifecycle_unavailable");
            if (!string.Equals(config.RealmId, await accounts.ReadAsync<string>(new Accounts.Persistence.RewardSourceReadPlan()),
                StringComparison.Ordinal)) return (409, 0, "realm_mismatch");

            var list = await roles.ForAccountAsync(config.Account);
            if (command == "enroll")
            {
                if (list.Count != 0) return (409, 0, "already_enrolled_use_exact_role");
                if (!await accounts.EnsureBotAccountAsync(config.Account)) return (409, 0, "account_unavailable");
                var screen = new GameSession(new BotChannel(), null!, loop.Time);
                try
                {
                    await NativeBotSession.SignInAsync(loop, sessions, screen, config.Account);
                    var request = new AccountLoginCreateRoleReq { RoleName = config.RoleName, AreaId = 1, Sex = 1 };
                    await loop.InvokeAsync(() => messages.HandleAsync(screen, MsgId.LoginRoleCreate, request.ToByteArray()));
                }
                finally { await NativeBotSession.DiscardAsync(loop, sessions, roleSessions, screen); }
                list = await roles.ForAccountAsync(config.Account);
                if (list is not [var created] || !ValidRole(created) || created.Level != 1)
                    return (409, 0, "ordinary_creation_unproven");
                var journal = NewJournal(created.Id);
                var state = await journal.InitializeAsync(_shutdown.Token);
                await loop.InvokeAsync(() =>
                {
                    _role = created.Id;
                    _journal = journal;
                    _state = state;
                    Event("lifecycle", "ordinary_novice_created");
                    return Task.CompletedTask;
                });
                return (201, created.Id, "enrolled_detached");
            }
            if (list is not [var existing] || existing.Id != id || !ValidRole(existing))
                return (404, 0, "unknown_role");
            return await AttachAsync(existing);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            LogFault(log, error, "operator command");
            await loop.InvokeAsync(() =>
            {
                Quarantine("command_failed");
                return Task.CompletedTask;
            });
            return (409, 0, "quarantined");
        }
        finally { _commands.Release(); }
    }

    private bool ValidRole(Role role) => role.Account == config.Account && role.Name == config.RoleName &&
        role.Area == 1 && role.Career == 1000 && role.SceneEntry == MvapOptions.SouthGate && role.Id != config.ObserverRole;

    private RoleJournal NewJournal(long id) => new(options.Value.DataDir, new(config.RealmId, config.Account, id));

    private async Task<(int Code, long Role, string State)> AttachAsync(Role role)
    {
        var journal = NewJournal(role.Id);
        var state = await journal.LoadAsync(_shutdown.Token);
        if (state.Pending is { } pending)
        {
            var proof = await ReadProofAsync(state.Binding, pending);
            state = await journal.SaveAsync(state.Finish(proof), _shutdown.Token);
            await loop.InvokeAsync(() =>
            {
                _role = role.Id;
                _state = state;
                Event("recovery", proof.Outcome.ToString(), result: proof, intent: pending.IntentId);
                if (proof.Outcome == Outcome.Unknown) Quarantine("unresolved_previous_intent");
                return Task.CompletedTask;
            });
            if (state.Pending != null) return (409, role.Id, "quarantined");
        }
        var map = await Task.Run(() => data.Map(MvapOptions.SouthGate), _shutdown.Token);
        if (map?.Nav == null || Region(map, Cue.StarterArea) == null || Region(map, Cue.PlotRegion) == null)
            return (409, role.Id, "catalogue_unqualified");
        var actor = new GameSession(new BotChannel(), null!, loop.Time) { ViewLimit = 0, Mvap = this };
        var planned = await loop.InvokeAsync(() =>
        {
            if (FindReceiver() is not { } observer || _actor != null || _quarantine || maintenance.Refuses(config.Account))
                return Task.FromResult(false);
            _map = map;
            _actor = actor;
            _receiver = observer;
            _receiverLease = observer.Attachment;
            _observerScene = observer.SceneGeneration;
            _observerWorld = observer.WorldMembershipGeneration;
            _role = role.Id;
            _journal = journal;
            _state = state;
            _attaching = true;
            _mode = "attaching";
            Event("lifecycle", "native_select_start");
            return Task.FromResult(true);
        });
        if (!planned) return (409, role.Id, "receiver_or_lifecycle_unavailable");
        bool ready = false;
        try
        {
            await NativeBotSession.SignInAsync(loop, sessions, actor, config.Account);
            if (!await NativeBotSession.EnterAsync(loop, messages, actor, config.Account, role.Id,
                () => _attaching && ObserverCurrent() && Scope(actor) == Scope(_receiver!), _shutdown.Token))
                return (409, role.Id, "native_attach_refused");
            ready = await loop.InvokeAsync(() =>
            {
                if (!_attaching || !ObserverCurrent() || !Loaded(actor) || Scope(actor) != Scope(_receiver!))
                    return Task.FromResult(false);
                _lease = actor.Attachment;
                _actorScene = actor.SceneGeneration;
                _actorWorld = actor.WorldMembershipGeneration;
                _attachment = _admission.Open(++_activation);
                _open = true;
                _attaching = false;
                _next = loop.Now + Cadence;
                _mode = "active_observed";
                Event("lifecycle", "native_attachment_ready");
                return Task.FromResult(true);
            });
            return ready ? (200, role.Id, "active_observed") : (409, role.Id, "native_attach_refused");
        }
        finally
        {
            if (!ready)
            {
                await loop.InvokeAsync(() =>
                {
                    _attaching = false;
                    Fence("attach_failed");
                    return Task.CompletedTask;
                });
            }
        }
    }

    private GameSession? FindReceiver() => sessions.ByRole(config.ObserverRole) is { IsBot: false } observer &&
        observer.ReceivesMessages && Loaded(observer) && observer.SceneEntry == MvapOptions.SouthGate &&
        observer.LineNumber == config.Line && observer.InstanceId == 0 && world.IsCurrentMember(observer) ? observer : null;

    private bool ObserverCurrent() => _receiver is { } observer && ReferenceEquals(FindReceiver(), observer) &&
        ReferenceEquals(observer.Attachment, _receiverLease) && observer.SceneGeneration == _observerScene &&
        observer.WorldMembershipGeneration == _observerWorld;

    private bool Loaded(GameSession session) => session.Role != null && session.Attachment is { Cancelled: false } lease &&
        sessions.IsWinner(session) && !session.Channel.PeerClosed && !session.TransportLost && !session.SceneLoading &&
        session.Handoff == null && session.Owners?.IsCurrentAttachedTimer(session, session.Owner, lease) == true;

    private static SceneScope Scope(GameSession s) => new((int)s.SceneEntry, s.LineNumber, s.InstanceId);

    private bool Ready(GameSession session) => _open && ReferenceEquals(session, _actor) && Loaded(session) &&
        ReferenceEquals(session.Attachment, _lease) && session.SceneGeneration == _actorScene &&
        session.WorldMembershipGeneration == _actorWorld && world.IsCurrentMember(session) &&
        ObserverCurrent() && Scope(session) == Scope(_receiver!) && !session.Dead &&
        !session.Activities.InCutScene && !maintenance.Refuses(config.Account);

    public void Tick(GameTime time)
    {
        Publish();
        if (_actor is not { } actor) return;
        if (_attaching) return;
        if (_open && (!Ready(actor) || _worker.Completion.IsCompleted)) Fence("owner_or_receiver_lost");
        if (!_open)
        {
            if (_busy && time.Now - _drainStarted > DrainLimit && !_quarantine) Quarantine("drain_timeout");
            if (!_busy && !_detachPosted)
            {
                _detachPosted = true;
                if (!TryPost(DetachAsync)) _detachPosted = false;
            }
            return;
        }
        if (_busy) return;
        if (_arm is { } arm && (!DwellValid(actor, arm) || time.Now - _lastScan > ScanGap))
        {
            _busy = true;
            _arm = null;
            if (!TryPost(() => CancelPendingAsync("dwell_interrupted")))
            {
                _busy = false;
                Quarantine("dwell_cancel_queue_refused");
            }
            return;
        }
        if (_worker.Take() is { } action && _frame?.Observation.Key == action.Choice.Key)
        {
            HandlePlan(actor, action);
            return;
        }
        if (_arm != null || time.Now < _next) return;
        _next = time.Now + Cadence;
        var started = Stopwatch.GetTimestamp();
        var frame = Capture(actor, time.Now);
        if (frame == null) { Fence("catalogue_unavailable"); return; }
        _frame = frame;
        _admission.Publish(frame.Observation.Key);
        _worker.Publish(frame);
        double projection = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (projection > 1) _trace.Add(Utc, "timing", "projection_over_1ms", elapsedMs: projection);
        if (projection > 2) Fence("projection_budget");
    }

    private Frame? Capture(GameSession actor, TimeSpan now)
    {
        if (_map is not { Nav: { } nav } map || _state is not { } state) return null;
        var key = new Opportunity(_attachment, _activation, actor.SceneGeneration, Scope(actor), ++_sequence, _facts, now, now + IntentLife);
        var position = MvapNavigation.Current(actor);
        bool done = actor.Tasks?.CompleteTaskNum.GetValueOrDefault(MvapOptions.PlotTask) == 1;
        var cues = ImmutableArray.CreateBuilder<Offer>(6);
        if (!done)
        {
            Cue cue = MvapTaskCue.Active(tasks, domains, actor, Cue.StarterArea) ? Cue.StarterArea : Cue.PlotRegion;
            if (MvapTaskCue.Active(tasks, domains, actor, cue) && Region(map, cue) is { } region)
                AddOffers(cues, key, cue, (int)region.Id, position, new(region.X, region.Y, region.Z, 0),
                    Inner(region, actor.Position), _crossings.Contains(cue), EvidenceKind.TaskTrack);
        }
        if (config.LandmarkVerified && !done && !state.Memory.Any(m => m.Cue == Cue.Landmark &&
            m.Result == ApproachResult.Visited && m.ExpiresAt > Utc) &&
            map.Npcs.FirstOrDefault(n => n.NpcId == MvapOptions.Landmark && n.Kind == WorldNpcKind.Npc) is { } landmark &&
            Distance(position.X, position.Z, landmark.X, landmark.Z) <= 32)
        {
            AddOffers(cues, key, Cue.Landmark, MvapOptions.Landmark, position, new(landmark.X, landmark.Y, landmark.Z, 0),
                Distance(position.X, position.Z, landmark.X, landmark.Z) <= 3, false, EvidenceKind.VisibleLandmark);
        }
        return new(new(key, Quantize(position), true, actor.WorldState.Walking, _arm != null, done, []),
            position, nav, cues.ToImmutable(), config.Motives, _commitment, state.Memory, Utc,
            MathF.Min(3.5f, (float)SceneService.WalkSpeed(actor) * 0.75f));
    }

    private static void AddOffers(ImmutableArray<Offer>.Builder offers, Opportunity key, Cue cue, int subject,
        MapPoint position, MapPoint target, bool inside, bool crossed, EvidenceKind source)
    {
        if (source == EvidenceKind.TaskTrack && inside && !crossed)
        {
            // A fresh ordinary crossing is required even after loading a previously saved position inside.
            target = new(target.X + (position.X >= target.X ? 2 : -2), target.Y, target.Z, 0);
            inside = false;
        }
        if (Distance(position.X, position.Z, target.X, target.Z) > 32) return;
        for (int i = 0; i < (inside ? 1 : 3); i++)
        {
            var belief = new Belief(offers.Count + 1, cue, subject, i, Quantize(target), source, key.Sequence, key.Deadline,
                false, inside, crossed, i == 0 ? 0.90 : 0.68);
            offers.Add(new(belief, target));
        }
    }

    private static Planned Decide(Frame frame, CancellationToken stop)
    {
        long start = Stopwatch.GetTimestamp();
        var legs = frame.Offers.Select(offer => offer.Belief.AtDestination ? null :
            MvapNavigation.Leg(frame.Nav, frame.Position, offer.Destination, offer.Belief.Approach, frame.Step, start, stop))
            .ToImmutableArray();
        var observation = frame.Observation with
        {
            Beliefs = [.. frame.Offers.Select((o, index) => o.Belief with { Walkable = legs[index] != null })],
        };
        var elapsed = Stopwatch.GetElapsedTime(start);
        var choice = UtilityPolicy.Decide(observation, frame.Profile, frame.Commitment, frame.Memory,
            frame.Observation.Key.Captured + elapsed, frame.Utc);
        return new(observation, choice, choice.Intent is { } intent ? legs[(int)intent.Handle - 1] : null,
            Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    private void HandlePlan(GameSession actor, Planned plan)
    {
        _commitment = plan.Choice.Commitment;
        _trace.Add(Utc, "decision", plan.Choice.Reason.ToString(), plan.Observation, plan.Choice, elapsedMs: plan.ElapsedMs);
        Publish();
        if (plan.ElapsedMs > 100) { Fence("worker_budget"); return; }
        if (plan.Choice.Intent is not { } intent) return;
        var refusal = Check(actor, intent);
        if (refusal != Refusal.None) { Event("refusal", refusal.ToString()); return; }
        var belief = plan.Observation.Beliefs[(int)intent.Handle - 1];
        _busy = true;
        if (!TryPost(() => DispatchAsync(actor, intent, belief, plan.Leg)))
        {
            _busy = false;
            Fence("action_queue_refused");
        }
    }

    private Refusal Check(GameSession actor, Intent intent) =>
        _admission.Check(intent, loop.Now, Scope(actor), actor.SceneGeneration, _facts, Ready(actor));

    private async Task DispatchAsync(GameSession actor, Intent intent, Belief belief, MapPoint? leg)
    {
        try
        {
            if (Check(actor, intent) is not Refusal.None)
            {
                Event("refusal", "queued_scope_changed");
                return;
            }
            _ownerIntent = intent;
            if (intent.Kind is IntentKind.Walk or IntentKind.Stop)
            {
                var point = intent.Kind == IntentKind.Stop ? MvapNavigation.Current(actor) : leg!.Value;
                _walk = new WalkReq
                {
                    Pos = new() { X = point.X, Y = point.Y, Z = point.Z }, Face = point.Face,
                    Dir = point.Face, SpeedRate = intent.Kind == IntentKind.Stop ? 0 : 1, BStop = intent.Kind == IntentKind.Stop
                };
                _walkApplied = false;
                await messages.HandleAsync(actor, MsgId.Walk, _walk.ToByteArray());
                Event(_walkApplied ? "action" : "refusal", _walkApplied ? intent.Kind.ToString() : "walk_not_applied");
                if (!_walkApplied && Ready(actor) && intent.Kind == IntentKind.Walk)
                    await RememberAsync(belief, ApproachResult.Refused);
                return;
            }
            if (intent.Kind == IntentKind.VisitLandmark)
            {
                if (Check(actor, intent) != Refusal.None || actor.WorldState.Walking || !belief.AtDestination) return;
                _admission.Consume(intent);
                await RememberAsync(belief, ApproachResult.Visited);
                return;
            }
            if (!QuestCurrent(actor, belief.Cue) || _state?.Pending != null) return;
            if (actor.Owner is not { } owner || !owner.Revisions.TryGetValue("tasks", out var taskRevision) ||
                !owner.Revisions.TryGetValue(RevisionStore.Progress, out var progressRevision))
            {
                Quarantine("missing_committed_revision");
                return;
            }
            var pending = new PendingQuest(Guid.NewGuid(), intent.Key, Source(actor, belief.Cue),
                taskRevision, progressRevision, owner.LifecycleEpoch);
            _state = await _journal!.SaveAsync(_state! with { Pending = pending }, _shutdown.Token);
            _entered = false;
            if (Check(actor, intent) != Refusal.None || !QuestCurrent(actor, belief.Cue))
            {
                await CancelPendingAsync("checkpoint_expired");
                return;
            }
            if (intent.Kind == IntentKind.ArmDwell)
            {
                _admission.Consume(intent);
                _lastScan = loop.Now;
                _dwellBroken = false;
                _arm = new(loop.Now, intent.Key, pending, belief, false, TimeSpan.Zero);
                Event("action", "dwell_armed", intent: pending.IntentId);
                return;
            }
            await messages.HandleAsync(actor, SceneService.ClientEnterArea,
                new ClientEnterAreaReq { AreaId = MvapOptions.RootRegion }.ToByteArray());
            if (_entered) await ReconcileAsync(pending, belief);
            else await CancelPendingAsync("area_refused_before_mutation");
        }
        catch (Exception error) when (error is not OperationCanceledException || !_shutdown.IsCancellationRequested)
        {
            LogFault(log, error, "dispatch");
            Quarantine("dispatch_failed");
        }
        finally
        {
            _ownerIntent = null;
            _walk = null;
            _busy = false;
            Publish();
        }
    }

    internal bool EnterWalk(GameSession actor, WalkReq walk)
    {
        if (_ownerIntent is not { Kind: IntentKind.Walk or IntentKind.Stop } intent || _walk == null || !_walk.Equals(walk) ||
            Check(actor, intent) != Refusal.None || !MvapNavigation.Strict(_map?.Nav, actor.Position, walk))
            return false;
        _admission.Consume(intent);
        return true;
    }

    internal void WalkApplied(GameSession actor, Vec3 previous)
    {
        _walkApplied = true;
        RecordCrossing(Cue.StarterArea);
        RecordCrossing(Cue.PlotRegion);
        void RecordCrossing(Cue cue)
        {
            if (_map != null && Region(_map, cue) is { } region && !Inner(region, previous) && Inner(region, actor.Position))
                _crossings.Add(cue);
        }
    }

    internal void PositionChanged(GameSession actor)
    {
        if (!ReferenceEquals(_actor, actor)) return;
        _facts++;
        if (_map is not { } map) return;
        _crossings.RemoveWhere(cue => Region(map, cue) is not { } region || !Inner(region, actor.Position));
        if (_arm is { } arm && !DwellValid(actor, arm)) _dwellBroken = true;
    }

    internal bool EnterQuest(GameSession actor, Cue cue)
    {
        if (_entered || _state?.Pending is not { } pending || pending.Source != Source(actor, cue) ||
            !QuestCurrent(actor, cue)) return false;
        if (cue == Cue.StarterArea)
        {
            if (_ownerIntent is not { Kind: IntentKind.ReportEntry } intent || pending.Opportunity != intent.Key ||
                Check(actor, intent) != Refusal.None) return false;
            _admission.Consume(intent);
        }
        else if (_arm is not { Queued: true } arm || !DwellValid(actor, arm) ||
            loop.Now - arm.Since < arm.Required || loop.Now - _lastScan > ScanGap)
            return false;
        _entered = true;
        Event("action", cue == Cue.StarterArea ? "ordinary_31209" : "ordinary_plot_fallback", intent: pending.IntentId);
        return true;
    }

    internal Guid? Lineage(long task, string source) => _entered && _state?.Pending is { } pending &&
        pending.Source.Task == task && source == pending.Source.Key(_role) ? pending.IntentId : null;

    internal void ScanPlot(GameSession actor, TimeSpan required, Action queue)
    {
        if (_arm is not { Queued: false } arm || _busy || !DwellValid(actor, arm) ||
            loop.Now - _lastScan > ScanGap) return;
        _lastScan = loop.Now;
        if (loop.Now - arm.Since < required) return;
        _arm = arm with { Queued = true, Required = required };
        _busy = true;
        try { queue(); }
        catch (InvalidOperationException)
        {
            _arm = null;
            _busy = false;
            Quarantine("plot_owner_queue_refused");
        }
    }

    internal async Task PlotDoneAsync()
    {
        try
        {
            if (_arm is not { } arm) return;
            if (_entered) await ReconcileAsync(arm.Pending, arm.Belief);
            else await CancelPendingAsync("plot_refused_before_mutation");
        }
        catch (Exception error)
        {
            LogFault(log, error, "plot settlement");
            Quarantine("plot_recovery_required");
        }
        finally
        {
            _arm = null;
            _busy = false;
            Publish();
        }
    }

    private bool DwellValid(GameSession actor, Arm arm) => !_dwellBroken && arm.Opportunity.Attachment == _attachment &&
        arm.Opportunity.Activation == _activation && arm.Opportunity.SceneGeneration == actor.SceneGeneration &&
        _state?.Pending == arm.Pending && QuestCurrent(actor, Cue.PlotRegion);

    private bool QuestCurrent(GameSession actor, Cue cue) => Ready(actor) && !actor.WorldState.Walking &&
        _crossings.Contains(cue) && _map is { } map && Region(map, cue) is { } region && Inner(region, actor.Position) &&
        MvapTaskCue.Active(tasks, domains, actor, cue);

    private static QuestSource Source(GameSession actor, Cue cue) =>
        new(cue == Cue.StarterArea ? MvapOptions.RootTask : MvapOptions.PlotTask, 1,
            actor.Activities.Daily?.DailyEpoch ?? 0, actor.Activities.Daily?.WeeklyEpoch ?? 0);

    private async Task RememberAsync(Belief belief, ApproachResult result)
    {
        var now = Utc;
        var memory = new Experience(belief.Cue, belief.Subject, belief.Approach, result, Guid.NewGuid(), now,
            now.AddHours(result == ApproachResult.Refused ? 1 : 24));
        _state = await _journal!.SaveAsync(_state!.Record(memory, now), CancellationToken.None);
        _facts++;
        _trace.Add(now, "memory", result.ToString(), memory: memory);
        Publish();
    }

    private async Task ReconcileAsync(PendingQuest pending, Belief belief)
    {
        var proof = await ReadProofAsync(_state!.Binding, pending);
        _state = await _journal!.SaveAsync(_state.Finish(proof), CancellationToken.None);
        _facts++;
        Event("settlement", proof.Outcome.ToString(), result: proof, intent: pending.IntentId);
        if (proof.Outcome == Outcome.Unknown) Quarantine("missing_exact_receipt");
        else if (proof.Outcome == Outcome.Committed) await RememberAsync(belief, ApproachResult.Verified);
    }

    private async Task<QuestResult> ReadProofAsync(RoleBinding binding, PendingQuest pending)
    {
        try
        {
            return await accounts.ReadAsync<QuestResult>(new MvapReceiptRead(binding, pending))
                .WaitAsync(TimeSpan.FromSeconds(4));
        }
        catch (Exception error)
        {
            LogFault(log, error, "authoritative proof");
            return new(pending.IntentId, pending.Source, Outcome.Unknown, 0, 0);
        }
    }

    private async Task CancelPendingAsync(string reason)
    {
        try
        {
            if (_state?.Pending is not { } pending || _entered) return;
            var proof = new QuestResult(pending.IntentId, pending.Source, Outcome.ProvenUnchanged, 0, 0);
            _state = await _journal!.SaveAsync(_state.Finish(proof), CancellationToken.None);
            _facts++;
            Event("settlement", reason, result: proof, intent: pending.IntentId);
        }
        catch (Exception error)
        {
            LogFault(log, error, "cancel pending");
            Quarantine("cancel_checkpoint_failed");
        }
        finally { _busy = false; }
    }

    private void Fence(string reason)
    {
        if (_open || _attaching) _drainStarted = loop.Now;
        _admission.Fence();
        _open = false;
        _attaching = false;
        _frame = null;
        _commitment = null;
        _crossings.Clear();
        _mode = _quarantine ? "quarantined" : _actor != null ? "draining" : reason == "deactivate" ? "detached" : "paused";
        if (_arm is { Queued: false } && !_busy)
        {
            _arm = null;
            _busy = true;
            if (!TryPost(() => CancelPendingAsync("fenced_dwell"))) _busy = false;
        }
        Event("lifecycle", reason);
    }

    private bool TryPost(Func<Task> work)
    {
        try { loop.Post(work); return true; }
        catch (InvalidOperationException) { return false; }
    }

    private void Quarantine(string reason)
    {
        _quarantine = true;
        Fence(reason);
    }

    private async Task DetachAsync()
    {
        try
        {
            if (_actor is { } actor) await NativeBotSession.DiscardAsync(loop, sessions, roleSessions, actor);
        }
        catch (Exception error)
        {
            LogFault(log, error, "ordinary detach");
            _quarantine = true;
        }
        finally
        {
            _actor = null;
            _receiver = null;
            _detachPosted = false;
            _arm = null;
            _lease = null;
            _mode = _quarantine ? "quarantined" : "paused";
            Event("lifecycle", "native_detach_finished");
        }
    }

    private static MapRegion? Region(MapWorld map, Cue cue) =>
        map.Regions.GetValueOrDefault(cue == Cue.StarterArea ? MvapOptions.RootRegion : MvapOptions.PlotRegion) is
        { Width: 3, Length: 3, Shape: 1, Actions: "" } region ? region : null;

    private static bool Inner(MapRegion region, Vec3 position) => region.Contains(position.X, position.Z) &&
        Distance(region.X, region.Z, position.X, position.Z) <= 1 && MathF.Abs(position.Y - region.Y) <= 3;

    private static float Distance(float x, float z, float toX, float toZ) =>
        MathF.Sqrt((toX - x) * (toX - x) + (toZ - z) * (toZ - z));

    private static Place Quantize(MapPoint p) => new((int)MathF.Round(p.X * 10), (int)MathF.Round(p.Y * 10), (int)MathF.Round(p.Z * 10));

    private void Event(string kind, string reason, QuestResult? result = null, Guid? intent = null)
    {
        _trace.Add(Utc, kind, reason, result: result, intent: intent);
        Publish();
    }

    private void Publish()
    {
        if (loop.Now < _nextPublish) return;
        _nextPublish = loop.Now + Cadence;
        _trace.Publish(Utc, _mode, _role, ObserverCurrent(),
            _receiver != null && _actor != null && _receiver.Visible.Contains(_actor), _activation, _state);
    }

    private static readonly Action<ILogger, string, Exception?> Fault =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(1, "MvapFault"), "Autonomous player failed at {Stage}");

    private static void LogFault(ILogger logger, Exception error, string stage) => Fault(logger, stage, error);

    private sealed record Offer(Belief Belief, MapPoint Destination);
    private sealed record Frame(Observation Observation, MapPoint Position, NavGrid Nav, ImmutableArray<Offer> Offers,
        Profile Profile, Commitment? Commitment, ImmutableArray<Experience> Memory, DateTimeOffset Utc, float Step);
    private sealed record Planned(Observation Observation, Choice Choice, MapPoint? Leg, double ElapsedMs);
    private sealed record Arm(TimeSpan Since, Opportunity Opportunity, PendingQuest Pending, Belief Belief, bool Queued, TimeSpan Required);
}
