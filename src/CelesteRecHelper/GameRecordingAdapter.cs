using System.Diagnostics;
using System.Runtime.CompilerServices;
using Celeste.Mod.Helpers;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Obs;
using CelesteRecHelper.Core.Persistence;
using CelesteRecHelper.Core.Recording;
using Microsoft.Xna.Framework;
using Monocle;

namespace Celeste.Mod.CelesteRecHelper;

/// <summary>All game objects and input are read on the game thread. Network and disk work belongs to RouteRun.</summary>
internal sealed class GameRecordingAdapter : IAsyncDisposable
{
    private readonly ManifestStore store;
    private readonly MediaWorkerClient mediaWorker;
    private readonly List<RouteRun> runs = [];
    private RouteRun? current;
    private RouteRun? displayed;
    private Task closing = Task.CompletedTask;
    private Scene? hudScene;
    private RecordingHud? hud;
    private Scene? toastScene;
    private StatusToastOverlay? toastOverlay;
    private bool disposed;
    // Set by OnEnter for the level about to start; Update-triggered starts are never continues.
    private Session? enteredFromSave;

    private readonly Action pollBackground;

    public GameRecordingAdapter(ManifestStore store, string workerExecutable, Action? pollBackground = null)
    {
        this.store = store;
        this.pollBackground = pollBackground ?? (() => { });
        mediaWorker = new MediaWorkerClient(store, workerExecutable);
        closing = Task.Run(async () =>
        {
            try
            {
                var report = await new SegmentCutRecovery(store).RecoverAsync(mediaWorker.CutSegmentsAsync).ConfigureAwait(false);
                Logger.Log(LogLevel.Info, "CelesteRecHelper",
                    $"Cut recovery: {report.SucceededSegments} succeeded, {report.FailedSegments} failed, {report.RemovedReplays} replays removed.");
                foreach (var warning in report.Warnings) Logger.Log(LogLevel.Warn, "CelesteRecHelper", warning);
            }
            catch (Exception e) { Logger.Log(LogLevel.Error, "CelesteRecHelper", $"Cut recovery failed: {e.Message}"); }
        });
        Everest.Events.Level.OnEnter += OnEnter;
        Everest.Events.Level.OnExit += OnExit;
        Everest.Events.Level.OnComplete += OnComplete;
        Everest.Events.Player.OnDie += OnDeath;
        Everest.Events.Celeste.OnExiting += OnExiting;
        On.Monocle.Engine.Update += Update;
    }

    private void OnEnter(Session session, bool fromSaveData)
    {
        var identity = IdentityOf(session);
        Logger.Log(LogLevel.Info, "CelesteRecHelper",
            $"Level enter: {identity.MapSid} mode {identity.AreaMode}, slot {identity.SaveSlot}, " +
            $"from save {fromSaveData}, session {SessionTag(session)}, active session {SessionTag(current?.GameSession)}.");
        enteredFromSave = fromSaveData ? session : null;
        if (CelesteRecHelperModule.Settings.Enabled) Start(session, identity);
    }

    private static ResumePoint ResumePointOf(Session session) =>
        new(session.Level ?? "", session.RespawnPoint?.X, session.RespawnPoint?.Y);

    private void Start(Session session, RouteIdentity identity)
    {
        if (disposed) return;
        if (current is { } active && active.Identity == identity)
        {
            active.UseSession(session);
            return;
        }
        CloseCurrent(false, Stopwatch.GetTimestamp());
        var settings = CelesteRecHelperModule.Settings;
        var fromSave = ReferenceEquals(enteredFromSave, session);
        enteredFromSave = null;
        var run = new RouteRun(store, mediaWorker, session, identity,
            Dialog.Clean(AreaData.Get(session.Area).Name), settings.ObsHost, settings.ObsPort,
            settings.ObsPassword, settings.OutputDirectory, settings.CompletionTailSeconds, closing,
            fromSave, ResumePointOf(session));
        runs.Add(run);
        current = displayed = run;
    }

    private void Update(On.Monocle.Engine.orig_Update orig, Engine self, GameTime gameTime)
    {
        orig(self, gameTime);
        if (disposed) return;
        var now = Stopwatch.GetTimestamp();
        if (!CelesteRecHelperModule.Settings.Enabled)
            CloseCurrent(false, now);
        else if (Engine.Scene is Level level && !level.Completed)
        {
            var identity = IdentityOf(level.Session);
            if (current is { } active && active.Identity == identity)
                active.UseSession(level.Session);
            else
                Start(level.Session, identity);
            if (current is { } run && run.Identity == identity && !run.Gate.Completing)
            {
                var player = level.Tracker.GetEntity<Player>();
                var stable = player is { Dead: false, Visible: true, InControl: true } && !player.JustRespawned &&
                    !level.FrozenOrPaused && !level.Transitioning && level.Wipe is null && level.Overlay is null;
                var ready = run.Ready;
                var actions = run.Gate.Observe(now, stable && ready, CelesteRecHelperModule.Settings.EndSegment.Pressed);
                var undo = run.Gate.ObserveUndo(stable && ready, CelesteRecHelperModule.Settings.Undo.Pressed);
                if (ready)
                {
                    if (actions.StartLife) run.Stable(now);
                    if (actions.ConfirmEnd) run.Confirm(now);
                    else if (actions.EndIgnored)
                    {
                        run.Notice("rechelper_recording_end_ignored");
                        CelesteRecHelperModule.Toast("rechelper_toast_end_ignored", ToastLevel.Warning);
                    }
                    if (undo.Undo) run.Undo(now);
                    else if (undo.UndoIgnored)
                    {
                        run.Notice("rechelper_recording_undo_ignored");
                        CelesteRecHelperModule.Toast("rechelper_toast_undo_unavailable", ToastLevel.Warning);
                    }
                }
            }
        }
        if (current is { Ready: true } activeRun) activeRun.Tick(now);
        if (current is { } completing && completing.Gate.TryFinishCompletion(now))
            CloseCurrent(true, now);
        displayed?.ReportStatus();
        AttachHud();
        AttachToastOverlay();
        pollBackground();
    }

    private void OnDeath(Player player)
    {
        if (current is { } run && player.Scene is Level level && run.Identity == IdentityOf(level.Session) && run.Gate.OnDeath())
            run.Died(Stopwatch.GetTimestamp());
    }

    private void OnComplete(Level level)
    {
        if (current is not { } run || run.Identity != IdentityOf(level.Session)) return;
        var player = level.Tracker.GetEntity<Player>();
        if (run.Gate.TryBeginCompletion(Stopwatch.GetTimestamp(), player is { Dead: false }))
        {
            run.Notice("rechelper_recording_tail");
            CelesteRecHelperModule.Toast("rechelper_toast_completed", ToastLevel.Success);
        }
    }

    private void OnExit(Level level, LevelExit exit, LevelExit.Mode mode, Session session, HiresSnow snow)
    {
        var identity = IdentityOf(session);
        var run = current;
        var sameSession = run is not null && ReferenceEquals(run.GameSession, session);
        var sameIdentity = run?.Identity == identity;
        var disposition = RouteExitPolicy.Decide(ToGameplayExitMode(mode));
        var completionNote = disposition == RouteExitDisposition.Complete && run is null &&
            displayed is { ClosedAfterCompletion: true } previous && previous.Identity == identity &&
            ReferenceEquals(previous.GameSession, session)
            ? " Route already closed after completion tail."
            : "";
        Logger.Log(LogLevel.Info, "CelesteRecHelper",
            $"Level exit: {mode}, identity {identity.MapSid} mode {identity.AreaMode}, slot {identity.SaveSlot}, " +
            $"level session {SessionTag(level.Session)}, event session {SessionTag(session)}, " +
            $"active session {SessionTag(run?.GameSession)}, session match {sameSession}, " +
            $"route match {sameIdentity}, disposition {disposition}.{completionNote}");
        if (run is null || (!sameSession && !sameIdentity)) return;
        run.UseSession(session);
        if (disposition == RouteExitDisposition.Continue) return;
        run.Gate.OnExit(disposition == RouteExitDisposition.Complete);
        if (mode == LevelExit.Mode.SaveAndQuit) run.ResumeAt = ResumePointOf(session);
        if (!run.Gate.Completing) CloseCurrent(false, Stopwatch.GetTimestamp());
    }

    private void CloseCurrent(bool completed, long timestamp)
    {
        if (current is not { } run) return;
        current = null;
        if (!completed) run.Gate.OnExit(false);
        closing = run.CloseAsync(completed, timestamp);
    }

    private static RouteIdentity IdentityOf(Session session) => new(
        SaveData.Instance?.FileSlot ?? -1, session.Area.SID, (int)session.Area.Mode);

    private static string SessionTag(Session? session) => session is null
        ? "none"
        : RuntimeHelpers.GetHashCode(session).ToString("x8");

    private static GameplayExitMode ToGameplayExitMode(LevelExit.Mode mode) => mode switch
    {
        LevelExit.Mode.SaveAndQuit => GameplayExitMode.SaveAndQuit,
        LevelExit.Mode.GiveUp => GameplayExitMode.GiveUp,
        LevelExit.Mode.Restart => GameplayExitMode.Restart,
        LevelExit.Mode.GoldenBerryRestart => GameplayExitMode.GoldenBerryRestart,
        LevelExit.Mode.Completed => GameplayExitMode.Completed,
        LevelExit.Mode.CompletedInterlude => GameplayExitMode.CompletedInterlude,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown Celeste level exit mode.")
    };

    private void AttachHud()
    {
        if (!CelesteRecHelperModule.Settings.ShowRecordingHud || displayed is null || Engine.Scene is null)
        {
            hud?.RemoveSelf();
            hud = null;
            hudScene = null;
            return;
        }
        if (hudScene == Engine.Scene && hud is { WasRemoved: false }) return;
        hud?.RemoveSelf();
        hudScene = Engine.Scene;
        hud = new RecordingHud(() => displayed?.View());
        hudScene.Add(hud);
    }

    private void AttachToastOverlay()
    {
        // Only levels draw HUD-tagged entities; menus outside a level show the merge status inline instead.
        if (Engine.Scene is not Level level)
        {
            toastScene = null;
            toastOverlay = null;
            return;
        }
        if (toastScene == level && toastOverlay is { WasRemoved: false }) return;
        toastOverlay?.RemoveSelf();
        toastScene = level;
        toastOverlay = new StatusToastOverlay(CelesteRecHelperModule.Toasts);
        level.Add(toastOverlay);
    }

    public void AddRecoveryMenu(TextMenu menu)
    {
        var run = current ?? displayed;
        var status = new TextMenu.SubHeader(run?.View().Title ?? Dialog.Clean("rechelper_recovery_noroute"));
        menu.Add(status);
        var detail = new TextMenu.SubHeader(run?.RecoverySummary() ?? "");
        menu.Add(detail);
        var button = new TextMenu.Button(Dialog.Clean("rechelper_recording_recover")) { Disabled = run is null };
        menu.Add(button);
        button.Pressed(() =>
        {
            if (run is null || disposed) return;
            button.Disabled = true;
            status.Title = Dialog.Clean("rechelper_recovery_checking");
            _ = Task.Run(async () =>
            {
                ReplayRecoveryResult result;
                try { result = await run.RecoverAsync().ConfigureAwait(false); }
                catch (Exception e) { result = new(ReplayRecoveryStatus.Failed, e.Message, RecordingFailureClassifier.Classify(e, RecordingFailureStage.Buffer)); }
                Logger.Log(LogLevel.Info, "CelesteRecHelper", $"Manual recording recovery: {result.Status}: {result.Detail}");
                _ = MainThreadHelper.Schedule(() =>
                {
                    if (disposed) return;
                    status.Title = Dialog.Clean("rechelper_recovery_" + result.Status.ToString().ToLowerInvariant());
                    var failure = result.Failure;
                    detail.Title = failure is null ? run.RecoverySummary() : Dialog.Clean(failure.MessageKey) +
                        (failure.ObsCode is { } code ? $" ({code}: {failure.ObsRequest})" : "");
                    button.Disabled = false;
                });
            });
        });
    }

    private void OnExiting() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        hud?.RemoveSelf();
        toastOverlay?.RemoveSelf();
        Everest.Events.Level.OnEnter -= OnEnter;
        Everest.Events.Level.OnExit -= OnExit;
        Everest.Events.Level.OnComplete -= OnComplete;
        Everest.Events.Player.OnDie -= OnDeath;
        Everest.Events.Celeste.OnExiting -= OnExiting;
        On.Monocle.Engine.Update -= Update;
        CloseCurrent(false, Stopwatch.GetTimestamp());
        await closing.ConfigureAwait(false);
        foreach (var run in runs) await run.ShutdownConnectionAsync().ConfigureAwait(false);
    }

    private sealed class RouteRun
    {
        private readonly ManifestStore store;
        private readonly MediaWorkerClient mediaWorker;
        // A new route gets a fresh ID; a resumed run adopts the existing route's ID during startup, before any use.
        private Guid routeId = Guid.NewGuid();
        /// <summary>Set by save-and-quit: on close the route becomes resumable at this point.</summary>
        public ResumePoint? ResumeAt { get; set; }
        private readonly CancellationTokenSource startupCancellation = new();
        private readonly Task startup;
        private ObsWebSocketClient? client;
        private ObsCaptureSession? capture;
        private ObsReplayGuardClient? replayGuard;
        private ReplaySaveScheduler? scheduler;
        private readonly SemaphoreSlim recoveryGate = new(1);
        private ReplaySaveSnapshot? closedSnapshot;
        private ReplaySaveSnapshot? CurrentSnapshot => Volatile.Read(ref closedSnapshot) ?? Volatile.Read(ref scheduler)?.Snapshot;
        private RecordingFailure? localFailure;
        private string notice = "rechelper_recording_connecting";
        private long noticeUntil;
        private Task? closeTask;
        private volatile bool closed;
        private string endpoint = "";
        private RecordingFailure? reportedFailure;
        private int reportedSavedSegments;
        private int reportedCutSegments;
        private int reportedFailedCuts;
        private long lastHandoffTick;
        private double? reportedHandoffThreshold;
        private readonly RecordingToastTracker toastTracker = new();
        private readonly FailureToastFilter failureToasts = new();
        public Session GameSession { get; private set; }
        public RouteIdentity Identity { get; }
        public GameplayEventGate Gate { get; }
        public bool Ready => Volatile.Read(ref scheduler) is not null;
        public bool ClosedAfterCompletion { get; private set; }

        public RouteRun(ManifestStore store, MediaWorkerClient mediaWorker, Session gameSession, RouteIdentity identity, string name,
            string host, int port, string password, string directory, int completionTailSeconds, Task previousClose,
            bool fromSaveData, ResumePoint entryPoint)
        {
            this.store = store;
            this.mediaWorker = mediaWorker;
            GameSession = gameSession;
            Identity = identity;
            Gate = new GameplayEventGate(Stopwatch.Frequency, completionTailSeconds);
            startup = Task.Run(async () =>
            {
                RouteManifest? createdRoute = null;
                ObsSession? createdObsSession = null;
                try
                {
                    await previousClose.ConfigureAwait(false);
                    startupCancellation.Token.ThrowIfCancellationRequested();
                    var uri = new UriBuilder("ws", host.Trim(), port).Uri;
                    endpoint = uri.AbsoluteUri;
                    client = new ObsWebSocketClient(uri, password);
                    client.StateChanged += OnConnectionState;
                    client.EventReceived += OnObsEvent;
                    await client.ConnectAsync(startupCancellation.Token).ConfigureAwait(false);
                    var api = new ObsApi(client);
                    capture = new ObsCaptureSession(api, store);
                    var check = await new ObsInspector(api).InspectAsync(ct: startupCancellation.Token).ConfigureAwait(false);
                    if (check.RecordingActive || check.ReplayActive)
                    {
                        SetFailure(new RecordingFailure(RecordingFailureKind.Unknown, RecordingFailureStage.Start,
                            "rechelper_error_inuse", "Existing OBS outputs were not taken over."));
                        return;
                    }
                    if (!check.Configuration.Enabled || !check.ReplayAvailable || !check.Configuration.OutputSupported)
                    {
                        var key = !check.Configuration.Enabled ? "rechelper_error_obs_disabled" :
                            !check.Configuration.OutputSupported ? "rechelper_error_output_unsupported" : "rechelper_error_replay_unavailable";
                        SetFailure(new RecordingFailure(RecordingFailureKind.Unknown, RecordingFailureStage.Start,
                            key, "The current OBS replay configuration is unavailable or unsupported."));
                        return;
                    }
                    var diagnostics = await capture.StartAsync(this.endpoint, directory, startupCancellation.Token,
                        startReplayBuffer: async (profile, ct) =>
                        {
                            replayGuard = await mediaWorker.StartReplayGuardAsync(this.endpoint, password, profile, error =>
                            {
                                SetFailure(RecordingFailureClassifier.Classify(error, RecordingFailureStage.Stop));
                                if (!closed && Volatile.Read(ref scheduler) is { } active)
                                    Observe(active.SuspendAsync(error));
                            }, ct).ConfigureAwait(false);
                            Logger.Log(LogLevel.Info, "CelesteRecHelper", $"Route {routeId:N}: crash replay guard ready.");
                        }).ConfigureAwait(false);
                    startupCancellation.Token.ThrowIfCancellationRequested();
                    var session = new ObsSession
                    {
                        Endpoint = this.endpoint, ProfileName = diagnostics.ProfileName,
                        OutputDirectory = string.IsNullOrWhiteSpace(directory) ? diagnostics.RecordDirectory : Path.GetFullPath(directory),
                        ReplayBufferWasActive = true
                    };
                    RouteManifest route;
                    var plan = PlanResume(identity, entryPoint, fromSaveData);
                    foreach (var stale in plan.Close)
                    {
                        RouteResume.Close(stale);
                        try { store.Save(stale); }
                        catch (Exception e) { Logger.Log(LogLevel.Warn, "CelesteRecHelper", $"Could not close resumable route {stale.RouteId:N}: {e.Message}"); }
                    }
                    if (plan.Resume is { } resumed)
                    {
                        routeId = resumed.RouteId;
                        resumedFrom = resumed.ResumePoint;
                        RouteResume.Reopen(resumed, session);
                        route = resumed;
                        Logger.Log(LogLevel.Info, "CelesteRecHelper", $"Route {routeId:N}: resumed from save with a new OBS session " +
                            $"({resumed.Segments.Count} confirmed segments so far).");
                        CelesteRecHelperModule.Toast("rechelper_toast_resumed", ToastLevel.Success, resumed.Segments.Count.ToString());
                    }
                    else
                    {
                        if (plan.Decision is ResumeDecision.RespawnMismatch or ResumeDecision.Ambiguous)
                        {
                            Logger.Log(LogLevel.Warn, "CelesteRecHelper", $"Continue did not match a resumable route ({plan.Decision}); starting a new route.");
                            CelesteRecHelperModule.Toast("rechelper_toast_resume_mismatch", ToastLevel.Warning);
                        }
                        route = new RouteManifest
                        {
                            RouteId = routeId, SaveSlot = identity.SaveSlot, MapSid = identity.MapSid, MapName = name,
                            AreaMode = identity.AreaMode, ObsSessions = [session]
                        };
                    }
                    createdRoute = route;
                    createdObsSession = session;
                    try { store.Save(route); }
                    catch (Exception e)
                    {
                        SetFailure(RecordingFailureClassifier.Classify(e, RecordingFailureStage.Manifest));
                        return;
                    }
                    var started = new ReplaySaveScheduler(new SegmentStateMachine(route, session.Id), capture, store.Save, this.endpoint,
                        cut: mediaWorker.CutSegmentsAsync,
                        recording: new GuardedRecordingSession(mediaWorker.Executable, store.RootDirectory, this.endpoint,
                            password, diagnostics.ProfileName, session.OutputDirectory, error =>
                            {
                                SetFailure(RecordingFailureClassifier.Classify(error, RecordingFailureStage.Stop));
                                if (!closed && Volatile.Read(ref scheduler) is { } active) Observe(active.SuspendAsync(error));
                            }),
                        handoffSeconds: diagnostics.Capacity.HandoffSeconds, replayConfiguration: diagnostics.Configuration);
                    Volatile.Write(ref scheduler, started);
                    Notice("rechelper_recording_started");
                    CelesteRecHelperModule.Toast("rechelper_toast_started", ToastLevel.Success);
                    Logger.Log(LogLevel.Info, "CelesteRecHelper",
                        $"Route {routeId:N} started: {identity.MapSid}, mode {identity.AreaMode}, slot {identity.SaveSlot}.");
                }
                catch (OperationCanceledException) when (startupCancellation.IsCancellationRequested) { }
                catch (Exception e) { SetFailure(RecordingFailureClassifier.Classify(e, RecordingFailureStage.Start)); }
                finally
                {
                    if (scheduler is null && capture is not null)
                    {
                        var captureStopped = false;
                        try
                        {
                            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                            await capture.StopAsync(this.endpoint, cleanup.Token).ConfigureAwait(false);
                            captureStopped = true;
                        }
                        catch (Exception e) { SetFailure(RecordingFailureClassifier.Classify(e, RecordingFailureStage.Stop)); }
                        // Startup has no in-flight saves. The independent owner can stop its buffer even
                        // when the game's own OBS connection could not finish startup cleanup.
                        if (replayGuard is not null) await replayGuard.ReleaseAsync().ConfigureAwait(false);

                        if (captureStopped && createdRoute is not null && createdObsSession is not null && resumedFrom is { } point)
                        {
                            RouteResume.Revert(createdRoute, createdObsSession.Id, point);
                            try { store.Save(createdRoute); }
                            catch (Exception e) { SetFailure(RecordingFailureClassifier.Classify(e, RecordingFailureStage.Manifest)); }
                        }
                        else if (captureStopped && createdRoute is not null && createdObsSession is not null)
                        {
                            createdObsSession.ReplayBufferWasActive = false;
                            createdObsSession.RecordingWasActive = false;
                            createdObsSession.EndedAtUtc = DateTimeOffset.UtcNow;
                            createdRoute.Status = RouteStatus.Ended;
                            try
                            {
                                store.Save(createdRoute);
                                if (store.DeleteIfEmptyClosedRoute(routeId))
                                    Logger.Log(LogLevel.Info, "CelesteRecHelper", $"Removed empty route {routeId:N} after startup cleanup.");
                            }
                            catch (Exception e)
                            {
                                SetFailure(RecordingFailureClassifier.Classify(e, RecordingFailureStage.Manifest));
                            }
                        }
                    }
                }
            });
        }

        private ResumePoint? resumedFrom;

        private ResumePlan PlanResume(RouteIdentity identity, ResumePoint point, bool fromSaveData)
        {
            var routes = new List<RouteManifest>();
            foreach (var id in store.EnumerateRouteIds())
            {
                try { routes.Add(store.Load(id)); }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
                { Logger.Log(LogLevel.Warn, "CelesteRecHelper", $"Skipping unreadable route {id:N} while checking resume: {e.Message}"); }
            }
            return RouteResume.PlanStart(routes, identity, point, fromSaveData);
        }

        public void UseSession(Session session)
        {
            if (ReferenceEquals(GameSession, session)) return;
            Logger.Log(LogLevel.Info, "CelesteRecHelper",
                $"Route {routeId:N}: replacing Session object while keeping logical identity {Identity.MapSid}, " +
                $"mode {Identity.AreaMode}, slot {Identity.SaveSlot}.");
            GameSession = session;
        }

        private void OnConnectionState(ObsConnectionState state)
        {
            if (!closed && Volatile.Read(ref scheduler) is { } active && state != ObsConnectionState.Connected)
                Observe(active.SuspendAsync(new ObsTransportException("OBS connection changed during gameplay; automatic saving is paused.")));
        }

        private void OnObsEvent(ObsEvent message)
        {
            if (!closed && Volatile.Read(ref scheduler) is { } active && message.Type == "ReplayBufferStateChanged" &&
                message.Data.TryGetProperty("outputState", out var state) && state.GetString() == "OBS_WEBSOCKET_OUTPUT_STOPPED")
                Observe(active.SuspendAsync(new ObsReplayStoppedException("The owned replay buffer stopped during gameplay.")));
        }

        public void Tick(long timestamp)
        {
            if (Volatile.Read(ref scheduler) is not { } active || active.Snapshot.Failure is not null ||
                timestamp - lastHandoffTick < Stopwatch.Frequency / 10) return;
            lastHandoffTick = timestamp;
            Observe(active.TickAsync(timestamp));
        }
        public void Stable(long timestamp)
        {
            Logger.Log(LogLevel.Info, "CelesteRecHelper", $"Route {routeId:N}: stable start at {timestamp}.");
            Observe(scheduler!.OnGameplayStableAsync(timestamp));
        }
        public void Died(long timestamp)
        {
            Logger.Log(LogLevel.Info, "CelesteRecHelper", $"Route {routeId:N}: death at {timestamp}; unconfirmed tail discarded.");
            Observe(scheduler!.OnDeathAsync(timestamp));
        }
        public void Confirm(long timestamp)
        {
            Notice("rechelper_recording_recorded");
            ObserveEnd(scheduler!.OnEndKeyAsync(timestamp, true), timestamp);
        }
        public void Undo(long timestamp)
        {
            Notice("rechelper_recording_undo_pending");
            ObserveUndo(scheduler!.OnUndoAsync(timestamp, true), timestamp);
        }
        private async void ObserveUndo(Task<UndoSegmentResult> task, long timestamp)
        {
            try
            {
                var result = await task.ConfigureAwait(false);
                var message = result.Status switch
                {
                    UndoSegmentStatus.Undone => "rechelper_recording_undo_done",
                    UndoSegmentStatus.HandoffInProgress => "rechelper_recording_undo_handoff",
                    UndoSegmentStatus.NoActiveLife => "rechelper_recording_undo_no_life",
                    UndoSegmentStatus.GameplayUnavailable => "rechelper_recording_undo_ignored",
                    UndoSegmentStatus.RouteClosed => "rechelper_recording_undo_closed",
                    _ => "rechelper_recording_undo_empty"
                };
                Notice(message);
                if (RecordingToasts.UndoKey(result.Status) is { } toast)
                    CelesteRecHelperModule.Toast(toast, result.Status == UndoSegmentStatus.Undone ? ToastLevel.Success : ToastLevel.Warning);
                Logger.Log(result.Status == UndoSegmentStatus.Undone ? LogLevel.Info : LogLevel.Warn,
                    "CelesteRecHelper", $"Route {routeId:N}: undo at {timestamp}, {result.Status}, segment {result.SegmentId:N}.");
            }
            catch (Exception e) when (!closed) { SetFailure(scheduler?.Snapshot.Failure ?? RecordingFailureClassifier.Classify(e, RecordingFailureStage.Save)); }
            catch (Exception) when (closed) { }
        }
        private async void ObserveEnd(Task<EndSegmentResult> task, long timestamp)
        {
            try
            {
                var result = await task.ConfigureAwait(false);
                Logger.Log(LogLevel.Info, "CelesteRecHelper", $"Route {routeId:N}: end at {timestamp}, {result.Status}, segment {result.SaveCommand?.SegmentId:N}.");
            }
            catch (Exception e) when (!closed) { SetFailure(scheduler?.Snapshot.Failure ?? RecordingFailureClassifier.Classify(e, RecordingFailureStage.Save)); }
            catch (Exception) when (closed) { }
        }

        private async void Observe(Task task)
        {
            try { await task.ConfigureAwait(false); }
            catch (Exception e) when (!closed) { SetFailure(scheduler?.Snapshot.Failure ?? RecordingFailureClassifier.Classify(e, RecordingFailureStage.Save)); }
            catch (Exception) when (closed) { }
        }

        public void Notice(string key)
        {
            Volatile.Write(ref notice, key);
            Volatile.Write(ref noticeUntil, Stopwatch.GetTimestamp() + 3 * Stopwatch.Frequency);
        }

        public void ReportStatus()
        {
            var status = CurrentSnapshot;
            foreach (var toast in toastTracker.Observe(status))
                CelesteRecHelperModule.Toasts.Push(Stopwatch.GetTimestamp(), toast);
            if (status is not null && status.SavedSegments != reportedSavedSegments)
            {
                reportedSavedSegments = status.SavedSegments;
                Logger.Log(LogLevel.Info, "CelesteRecHelper", $"Route {routeId:N}: saved {status.SavedSegments}/{status.RecordedSegments} segments. Manifest: {store.GetManifestPath(routeId)}");
            }
            if (status is not null && (status.CutSegments != reportedCutSegments || status.FailedCuts != reportedFailedCuts))
            {
                reportedCutSegments = status.CutSegments;
                reportedFailedCuts = status.FailedCuts;
                Logger.Log(status.FailedCuts > 0 ? LogLevel.Warn : LogLevel.Info, "CelesteRecHelper",
                    $"Route {routeId:N}: cuts {status.CutSegments} ready, {status.PendingCuts} pending, {status.FailedCuts} failed. " +
                    "Failed cuts retain their original replay; details are in the manifest and jobs directory.");
            }
            if (status?.HandoffThresholdSeconds is { } threshold && reportedHandoffThreshold != threshold)
            {
                reportedHandoffThreshold = threshold;
                Logger.Log(LogLevel.Info, "CelesteRecHelper", $"Route {routeId:N}: long-segment handoff threshold {threshold:0.0}s.");
            }
            var failure = status?.Failure ?? status?.StopFailure;
            if (failure is null || failure == reportedFailure) return;
            reportedFailure = failure;
            _ = Task.Run(() => SetFailure(failure));
        }

        private void SetFailure(RecordingFailure failure)
        {
            var first = Interlocked.CompareExchange(ref localFailure, failure, null) is null;
            // The same failure can arrive from the snapshot poll and from a task's exception at once.
            if (failureToasts.ShouldShow(failure))
                CelesteRecHelperModule.Toast(RecordingToasts.FailureKey(failure), ToastLevel.Error,
                    "@" + failure.MessageKey, failure.ObsCode is { } code ? $" ({code})" : "");
            Logger.Log(LogLevel.Warn, "CelesteRecHelper", $"Route {routeId:N}: {failure.Kind}/{failure.Stage}: {failure.Detail}");
            try { AtomicJsonFile.Write(Path.Combine(store.RootDirectory, "diagnostics", "recording", routeId.ToString("N"), first ? "failure.json" : $"failure-{failure.Stage}.json"), failure); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Logger.Log(LogLevel.Warn, "CelesteRecHelper", e.Message); }
        }

        public string RecoverySummary()
        {
            var status = CurrentSnapshot;
            var failure = status?.Failure ?? status?.StopFailure ?? Volatile.Read(ref localFailure);
            return failure is null ? Counts(status) : Dialog.Clean(failure.MessageKey) +
                (failure.ObsCode is { } code ? $" ({code}: {failure.ObsRequest})" : "");
        }

        public async Task<ReplayRecoveryResult> RecoverAsync()
        {
            if (!await recoveryGate.WaitAsync(0).ConfigureAwait(false))
                return new(ReplayRecoveryStatus.Busy, "Another manual recovery is already in progress.");
            try
            {
            ReplayRecoveryResult result;
            if (!closed && Volatile.Read(ref scheduler) is { } active)
                result = await active.RecoverAsync().ConfigureAwait(false);
            else if (closeTask is { IsCompleted: false } || !startup.IsCompleted)
                return new(ReplayRecoveryStatus.Busy, "The route is still starting or closing.");
            else
                result = await RecoverClosedAsync().ConfigureAwait(false);
            if (result.Status is ReplayRecoveryStatus.Resumed or ReplayRecoveryStatus.Recovered or ReplayRecoveryStatus.Stopped)
            {
                Volatile.Write(ref localFailure, null);
                reportedFailure = null;
                failureToasts.Reset(); // A later failure after recovery is new and should be shown.
                Notice("rechelper_recording_recovered");
                CelesteRecHelperModule.Toast("rechelper_toast_recovered", ToastLevel.Success);
            }
            if (closed)
            {
                try { RefreshClosedSnapshot(store.Load(routeId)); }
                catch (FileNotFoundException) { }
            }
            return result;
            }
            finally { recoveryGate.Release(); }
        }

        private void RefreshClosedSnapshot(RouteManifest route)
        {
            var status = new ReplaySaveSnapshot(route.RouteId, route.Status, route.Segments.Count,
                route.Segments.Count(s => s.Status == SegmentStatus.Saved),
                route.Segments.Count(s => s.Status == SegmentStatus.SaveFailed), false,
                capture?.OwnsReplayBuffer == true, route.LastFailure,
                route.Segments.Count(s => s.SliceStatus == SegmentSliceStatus.Succeeded),
                route.Segments.Count(s => s.Status == SegmentStatus.Saved && s.SliceStatus == SegmentSliceStatus.Pending),
                route.Segments.Count(s => s.Status == SegmentStatus.Saved && s.SliceStatus == SegmentSliceStatus.Failed),
                StopFailure: route.LastStopFailure);
            Volatile.Write(ref closedSnapshot, status);
        }

        private async Task<ReplayRecoveryResult> RecoverClosedAsync()
        {
            if (client is null || capture is null)
                return new(ReplayRecoveryStatus.OutputInactive, "No live capture session remains. Old failed intervals cannot be recaptured.");
            if (client.State != ObsConnectionState.Connected)
            {
                try { await client.ConnectAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException)
                {
                    return new(ReplayRecoveryStatus.BufferExpired, "The closed route's capture connection has ended. Existing files were retained.");
                }
            }
            var actual = await capture.InspectRecoveryAsync().ConfigureAwait(false);
            RouteManifest route;
            try { route = store.Load(routeId); }
            catch (FileNotFoundException) { return new(ReplayRecoveryStatus.NoFailure, "The empty route has already been removed."); }
            var session = route.ObsSessions.Last(); // this run's session; earlier ones belong to resumed visits
            var machine = new SegmentStateMachine(route, session.Id);
            var recovered = false;
            if (actual.CompletedReplay is { } replay)
            {
                var request = route.SaveRequests.SingleOrDefault(r => r.RequestedAtTimestamp == replay.RequestedAtTimestamp &&
                    r.Status is SaveRequestStatus.Pending or SaveRequestStatus.Failed);
                if (request is not null)
                {
                    machine.OnSaveRecovered(request.Id, replay);
                    var handoff = route.Handoffs.SingleOrDefault(h => h.SaveRequestId == request.Id);
                    if (handoff is not null)
                    {
                        handoff.ReplayMediaId = route.Media.Single(m => m.SaveRequestId == request.Id).Id;
                        handoff.FailureReason = null;
                        if (handoff.Recording is { } completed) machine.CompleteHandoff(handoff, completed);
                    }
                    store.Save(route);
                    if ((handoff is null || handoff.Status == HandoffStatus.Captured) &&
                        route.CaptureSegments.Any(s => s.SaveRequestId == request.Id && s.Status == SegmentStatus.Saved &&
                            s.SliceStatus != SegmentSliceStatus.Succeeded))
                    {
                        try { machine.ApplyCutResult(await mediaWorker.CutSegmentsAsync(machine.CreateCutRequest(request.Id), CancellationToken.None).ConfigureAwait(false)); }
                        catch (Exception e) { machine.OnCutFailed(request.Id, e.Message); }
                        store.Save(route);
                        SegmentCutFiles.RemoveUnusedReplays(machine, store.Save);
                        SegmentCutFiles.RemoveUnreferencedClips(machine, store.Save);
                    }
                    recovered = true;
                }
            }
            if (actual.ReplayActive && !actual.OwnershipVerified)
                return new(ReplayRecoveryStatus.OwnershipUncertain, "Actual OBS replay is active without verified ownership. No output was controlled.");
            if (actual.ReplayActive)
            {
                try { await capture.StopAsync(endpoint).ConfigureAwait(false); }
                catch (Exception e)
                {
                    route.LastStopFailure = RecordingFailureClassifier.Classify(e, RecordingFailureStage.Stop);
                    store.Save(route);
                    return new(ReplayRecoveryStatus.Failed, e.Message, route.LastStopFailure);
                }
            }
            session.ReplayBufferWasActive = false;
            session.EndedAtUtc ??= DateTimeOffset.UtcNow;
            route.LastStopFailure = null;
            store.Save(route);
            if (actual.SaveUncertain)
                return new(ReplayRecoveryStatus.WaitingForSave, "The original save remains ambiguous; source files and request history were retained.");
            if (route.Segments.Any(s => s.Status == SegmentStatus.SaveFailed))
            {
                route.LastFailure = RecordingFailureClassifier.Classify(
                    new ReplayCoverageExpiredException("This route's replay buffer stopped. Missing intervals cannot be recaptured."), RecordingFailureStage.Save);
                store.Save(route);
                return new(ReplayRecoveryStatus.BufferExpired, route.LastFailure.Detail, route.LastFailure);
            }
            route.LastFailure = null;
            store.Save(route);
            return new(recovered ? ReplayRecoveryStatus.Recovered : ReplayRecoveryStatus.Stopped,
                recovered ? "The original late save was recovered." : "Actual OBS outputs were queried and owned replay cleanup has completed.");
        }

        public async Task ShutdownConnectionAsync()
        {
            if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
        }

        public RecordingHudView View()
        {
            var status = CurrentSnapshot;
            var failure = status?.Failure ?? status?.StopFailure ?? Volatile.Read(ref localFailure);
            if (failure is not null)
            {
                var code = failure.ObsCode is { } value ? $" ({value}: {failure.ObsRequest})" : "";
                return new RecordingHudView(Dialog.Clean(failure.Stage == RecordingFailureStage.Stop ? "rechelper_recording_stop_failed" : "rechelper_recording_suspended"),
                    Dialog.Clean(failure.MessageKey) + code, Counts(status) + " / " +
                    Dialog.Clean(status?.ReplayBufferOwned == true ? "rechelper_recording_buffer_owned" : "rechelper_recording_buffer_check"), true);
            }
            var title = Dialog.Clean(closed ? "rechelper_recording_ended" : Gate.Completing ? "rechelper_recording_tail" :
                status is null ? "rechelper_recording_connecting" : "rechelper_recording_active");
            var message = Stopwatch.GetTimestamp() < Volatile.Read(ref noticeUntil) ? Dialog.Clean(Volatile.Read(ref notice)) : "";
            if (status?.FailedCuts > 0) message = Dialog.Clean("rechelper_recording_cut_failed");
            else if (status?.PendingLongSegments > 0) message = Dialog.Clean("rechelper_recording_long_pending");
            else if (status?.Handoff is not null) message = Dialog.Clean("rechelper_recording_handoff");
            else if (status?.PendingCuts > 0 && string.IsNullOrEmpty(message)) message = Dialog.Clean("rechelper_recording_cut_pending");
            return new RecordingHudView(title, Counts(status), message, status?.FailedCuts > 0);
        }

        private static string Counts(ReplaySaveSnapshot? status) => status is null ? "" :
            Dialog.Clean("rechelper_recording_counts") + $" {status.SavedSegments}/{status.RecordedSegments}" + " / " +
            Dialog.Clean("rechelper_recording_cut_counts") + $" {status.CutSegments}";

        public Task CloseAsync(bool completed, long timestamp) => closeTask ??= CloseCoreAsync(completed, timestamp);
        private async Task CloseCoreAsync(bool completed, long timestamp)
        {
            closed = true;
            ClosedAfterCompletion = completed;
            if (completed && !Ready)
                SetFailure(new RecordingFailure(RecordingFailureKind.Unknown, RecordingFailureStage.Start,
                    "rechelper_error_start_notready", "The chapter completed before the replay capture became ready."));
            startupCancellation.Cancel();
            await startup.ConfigureAwait(false);
            var schedulerStoppedCleanly = false;
            if (scheduler is { } active)
            {
                try
                {
                    if (completed) await active.OnCompletedAsync(timestamp).ConfigureAwait(false);
                    else await active.OnExitAsync(timestamp).ConfigureAwait(false);
                }
                catch (Exception e) { SetFailure(active.Snapshot.Failure ?? RecordingFailureClassifier.Classify(e, RecordingFailureStage.Save)); }
                try
                {
                    await active.DisposeAsync().ConfigureAwait(false);
                    schedulerStoppedCleanly = true;
                }
                catch (Exception e) { SetFailure(active.Snapshot.Failure ?? RecordingFailureClassifier.Classify(e, RecordingFailureStage.Stop)); }
            }
            if (scheduler is { } finished)
                CelesteRecHelperModule.Toast("rechelper_toast_route_ended", ToastLevel.Info,
                    finished.Snapshot.RecordedSegments.ToString());
            if (schedulerStoppedCleanly && replayGuard is not null)
                await replayGuard.ReleaseAsync().ConfigureAwait(false);
            if (client is not null)
            {
                client.StateChanged -= OnConnectionState;
                client.EventReceived -= OnObsEvent;
                // Keep the sole late-event observer and the ownership evidence available to manual recovery.
                if (capture?.SaveUncertain != true && scheduler?.Snapshot.StopFailure is null)
                    await client.DisposeAsync().ConfigureAwait(false);
            }
            if (schedulerStoppedCleanly && !completed && ResumeAt is { } resumeAt)
            {
                try
                {
                    var saved = store.Load(routeId);
                    if (RouteResume.MarkResumable(saved, resumeAt))
                    {
                        store.Save(saved);
                        Logger.Log(LogLevel.Info, "CelesteRecHelper", $"Route {routeId:N}: resumable after save and quit at {resumeAt}.");
                    }
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Logger.Log(LogLevel.Warn, "CelesteRecHelper", $"Could not mark route {routeId:N} resumable: {e.Message}");
                }
            }
            if (schedulerStoppedCleanly)
            {
                try
                {
                    if (store.DeleteIfEmptyClosedRoute(routeId))
                        Logger.Log(LogLevel.Info, "CelesteRecHelper", $"Removed empty route {routeId:N} after OBS stopped.");
                }
                catch (Exception e)
                {
                    Logger.Log(LogLevel.Warn, "CelesteRecHelper", $"Could not clean empty route {routeId:N}: {e.Message}");
                }
            }
            startupCancellation.Dispose();
        }
    }
}
