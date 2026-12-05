using System.Diagnostics;
using CelesteRecHelper.Core.Persistence;
using CelesteRecHelper.Core.Recording;

namespace Celeste.Mod.CelesteRecHelper;

public sealed class CelesteRecHelperModule : EverestModule
{
    public static CelesteRecHelperModule Instance { get; private set; } = null!;
    public override Type SettingsType => typeof(CelesteRecHelperModuleSettings);
    public static CelesteRecHelperModuleSettings Settings => (CelesteRecHelperModuleSettings)Instance._Settings;
    public ManifestStore? Manifests { get; private set; }
    public RecoveryReport? Recovery { get; private set; }
    private ObsMenu? obsMenu;
    private GameRecordingAdapter? recording;
    private MergeMenu? mergeMenu;

    /// <summary>Bottom-left notices, shown only while the full recording HUD is hidden.</summary>
    internal static StatusToastQueue Toasts { get; } = new(Stopwatch.Frequency);
    internal static void Toast(string key, ToastLevel level = ToastLevel.Info, params string[] args) =>
        Toasts.Push(Stopwatch.GetTimestamp(), new ToastEvent(key, level, args));

    public CelesteRecHelperModule() => Instance = this;

    /// <summary>Folder installs run the Worker in place; zip installs extract it once to Mods/Cache.</summary>
    internal string WorkerExecutable => BundledTools.ResolveWorker(Metadata.PathDirectory, Metadata.PathArchive,
        Path.Combine(Everest.Loader.PathCache, "CelesteRecHelper"));

    public override void Load()
    {
        // Recovery is required even when recording is disabled.
        try
        {
            Manifests = new ManifestStore(Path.Combine(Everest.PathSettings, "CelesteRecHelper"));
            Recovery = new StartupRecovery(Manifests).Recover();
            obsMenu = new ObsMenu(this);
            var worker = WorkerExecutable;
            mergeMenu = new MergeMenu(Manifests, worker);
            recording = new GameRecordingAdapter(Manifests, worker, () => mergeMenu?.PollAnnouncements());
            Logger.Log(LogLevel.Info, "CelesteRecHelper",
                $"Manifest storage initialized. Data: {Manifests.RootDirectory}; interrupted routes: " +
                $"{Recovery.InterruptedRoutes.Count}; recovered saves: {Recovery.RecoveredSaves}; " +
                $"failed saves: {Recovery.FailedSaves}; unfinished jobs: {Recovery.UnfinishedJobs.Count}.");
            foreach (var warning in Recovery.Warnings)
                Logger.Log(LogLevel.Warn, "CelesteRecHelper", warning);
            if (Recovery.OutputsMayStillBeActive)
                Logger.Log(LogLevel.Warn, "CelesteRecHelper", "OBS may still have outputs running from the previous session. Check OBS before starting again.");
            if (Recovery.ObsDirectoryRecovery is not null)
                Logger.Log(LogLevel.Warn, "CelesteRecHelper", "An OBS directory recovery record is pending. Use the OBS connection check to restore it after checking the profile.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Logger.Log(LogLevel.Error, "CelesteRecHelper", $"Could not initialize manifest storage: {e.Message}");
        }
    }

    public override void CreateModMenuSection(TextMenu menu, bool inGame, FMOD.Studio.EventInstance snapshot)
    {
        base.CreateModMenuSection(menu, inGame, snapshot);
        obsMenu?.AddTo(menu);
        recording?.AddRecoveryMenu(menu);
        mergeMenu?.AddTo(menu);
    }

    public override void Unload()
    {
        recording?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        recording = null;
        obsMenu?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        obsMenu = null;
        mergeMenu?.Dispose();
        mergeMenu = null;
        Recovery = null;
        Manifests = null;
    }
}
