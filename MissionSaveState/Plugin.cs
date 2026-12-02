using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using UnityEngine;

namespace MissionSaveState;

[BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
public sealed partial class Plugin : BaseUnityPlugin
{
    internal static Plugin Instance { get; private set; }
    private ManualLogSource log;
    private PluginHost host;
    private bool applicationQuitting;
    private bool hostLossLogged;
    private bool managerLossLogged;
    private ConfigEntry<KeyboardShortcut> saveShortcut;
    private ConfigEntry<bool> saveOnExit;
    private ConfigEntry<bool> playSaveSound;
    private ConfigEntry<int> maxSaves;
    private ConfigEntry<bool> showContinueButton;
    private ConfigEntry<bool> showLoadSaveButton;
    private ConfigEntry<bool> showPauseSaveButton;
    private ConfigEntry<bool> showPauseQuickLoadButton;
    private ConfigEntry<bool> restoreCameraView;
    private int mainMenuSettingsRevision;
    private int pauseMenuSettingsRevision;
    private SaveFeedback feedback;
    private SaveRetention retention;
    private Task<TimeSpan> pendingWrite;
    private PreparedSave pendingSave;
    private Stopwatch pendingTimer;
    private int pendingLimit;
    private Mission exitAttempt;
    private bool saving;
    private float nextSaveAt;

    private void Awake()
    {
        log = Logger;
        saveShortcut = Config.Bind("General", "SaveShortcut",
            new KeyboardShortcut(KeyCode.F10), "Save the current mission to the Saves tab.");
        quickLoadShortcut = Config.Bind("General", "QuickLoadShortcut",
            new KeyboardShortcut(KeyCode.F9), "Load the newest save of the current mission.");
        confirmQuickLoad = Config.Bind("General", "ConfirmQuickLoad", false,
            "Require a second press within three seconds before loading a save.");
        restoreCameraView = Config.Bind("General", "RestoreCameraView", true,
            "Restore your camera view when your saved aircraft spawns.");
        saveOnExit = Config.Bind("General", "SaveOnExit", false,
            "Save before leaving or restarting an ongoing mission as the host, or before closing the game.");
        playSaveSound = Config.Bind("General", "PlaySaveSound", true,
            "Play the game's rank-up chime after a successful save.");
        maxSaves = Config.Bind("General", "MaxSaves", 10, new ConfigDescription(
            "Keep at most this many mission saves. Old saves are deleted after a successful save. 0 keeps all saves.",
            new AcceptableValueRange<int>(0, 999)));
        showContinueButton = Config.Bind("Main Menu", "ShowContinueButton", true,
            "Show the Continue button on the main menu. Saves stay available under Missions > Saves.");
        showLoadSaveButton = Config.Bind("Main Menu", "ShowLoadSaveButton", true,
            "Show the Load Save button on the main menu. Saves stay available under Missions > Saves.");
        showPauseSaveButton = Config.Bind("Pause Menu", "ShowSaveButton", true,
            "Show the Save Mission button in the pause menu. The save shortcut (F10 by default) still works.");
        showPauseQuickLoadButton = Config.Bind("Pause Menu", "ShowQuickLoadButton", true,
            "Show the Quick Load button in the pause menu. The quick-load shortcut (F9 by default) still works.");
        showContinueButton.SettingChanged += MainMenuSettingChanged;
        showLoadSaveButton.SettingChanged += MainMenuSettingChanged;
        showPauseSaveButton.SettingChanged += PauseMenuSettingChanged;
        showPauseQuickLoadButton.SettingChanged += PauseMenuSettingChanged;
        Instance = this;
        RestorePatches.Log = log;
        retention = new SaveRetention(log);
        EnsureHost();
        new Harmony(MyPluginInfo.PLUGIN_GUID).PatchAll();
        Application.wantsToQuit += BeforeApplicationQuit;
        Application.quitting += Shutdown;
        log.LogInfo($"Mission Save State {MyPluginInfo.PLUGIN_VERSION} beta loaded.");
        log.LogInfo("Running from a persistent host object.");
    }

    internal void HostUpdate()
    {
        if (applicationQuitting)
            return;
        if (exitAttempt != null && !ReferenceEquals(exitAttempt, MissionManager.CurrentMission))
            exitAttempt = null;
        if (quickLoadConfirmation is { } confirmation && (Time.realtimeSinceStartup >= confirmation.ExpiresAt
            || !ReferenceEquals(confirmation.Source, MissionManager.CurrentMission)))
            quickLoadConfirmation = null;
        CampaignRestorePatches.WarnPendingAmmo();
        UnitContinuityPatches.WarnPending();
        if (pendingWrite?.IsCompleted == true)
            CompleteWrite();
        if (saveShortcut.Value.IsDown())
            RequestSave();
        if (quickLoadShortcut.Value.IsDown())
            RequestQuickLoad();
    }

    internal void HostOnGUI()
    {
        if (!applicationQuitting)
            feedback?.Draw();
    }

    private void OnDestroy()
    {
        if (!applicationQuitting && !managerLossLogged)
        {
            managerLossLogged = true;
            log?.LogInfo("BepInEx manager object was destroyed; Mission Save State keeps running.");
        }
    }

    internal void EnsureHost()
    {
        if (applicationQuitting || host != null)
            return;
        var hostObject = new GameObject("MissionSaveState.Host");
        try
        {
            UnityEngine.Object.DontDestroyOnLoad(hostObject);
            hostObject.hideFlags = HideFlags.HideAndDontSave;
            var createdHost = hostObject.AddComponent<PluginHost>();
            createdHost.Initialize(this);
            feedback = new SaveFeedback(hostObject, log);
            host = createdHost;
        }
        catch
        {
            UnityEngine.Object.Destroy(hostObject);
            throw;
        }
    }

    internal void HostDestroyed(PluginHost destroyedHost)
    {
        if (!ReferenceEquals(host, destroyedHost))
            return;
        host = null;
        if (!applicationQuitting && !hostLossLogged)
        {
            hostLossLogged = true;
            log.LogWarning("The persistent Mission Save State host was destroyed. It will be recreated on the main menu.");
        }
    }

    internal void Shutdown()
    {
        if (applicationQuitting)
            return;
        applicationQuitting = true;
        Application.wantsToQuit -= BeforeApplicationQuit;
        Application.quitting -= Shutdown;
        if (showContinueButton != null)
            showContinueButton.SettingChanged -= MainMenuSettingChanged;
        if (showLoadSaveButton != null)
            showLoadSaveButton.SettingChanged -= MainMenuSettingChanged;
        if (showPauseSaveButton != null)
            showPauseSaveButton.SettingChanged -= PauseMenuSettingChanged;
        if (showPauseQuickLoadButton != null)
            showPauseQuickLoadButton.SettingChanged -= PauseMenuSettingChanged;
        if (ReferenceEquals(Instance, this))
            Instance = null;
    }

    internal bool ShowContinueButton => showContinueButton.Value;
    internal bool ShowLoadSaveButton => showLoadSaveButton.Value;
    internal int MainMenuSettingsRevision => Volatile.Read(ref mainMenuSettingsRevision);
    internal bool ShowPauseSaveButton => showPauseSaveButton.Value;
    internal bool ShowPauseQuickLoadButton => showPauseQuickLoadButton.Value;
    internal int PauseMenuSettingsRevision => Volatile.Read(ref pauseMenuSettingsRevision);
    internal bool RestoreCameraView => restoreCameraView.Value;

    private void MainMenuSettingChanged(object sender, EventArgs args) =>
        Interlocked.Increment(ref mainMenuSettingsRevision);

    private void PauseMenuSettingChanged(object sender, EventArgs args) =>
        Interlocked.Increment(ref pauseMenuSettingsRevision);

    private static string UnavailableReason()
    {
        if (NetworkManagerNuclearOption.IsLoadingScene)
            return "Wait until the mission finishes loading.";
        var mode = GameManager.gameState;
        if (mode != GameState.SinglePlayer && mode != GameState.Multiplayer)
            return "No mission is running.";
        if (mode == GameState.Multiplayer && NetworkManagerNuclearOption.IsLoaded
            && !NetworkManagerNuclearOption.i.Server.Active)
            return "Only the multiplayer host can save.";
        if (GameManager.gameResolution != GameResolution.Ongoing)
            return "The mission has ended.";
        if (MissionManager.CurrentMission == null || !MissionManager.IsRunning || MissionManager.Runner == null)
            return "No mission is running.";
        var manager = NetworkSceneSingleton<MissionManager>.i;
        if (GameManager.IsHeadless || manager == null || !manager.IsServer || !manager.IsHost
            || !NetworkManagerNuclearOption.IsLoaded || !NetworkManagerNuclearOption.i.Server.Active)
            return "Saving requires single-player or the multiplayer host.";
        return null;
    }

    internal bool CanOfferSave() => !quickLoadInProgress && !ReferenceEquals(exitAttempt, MissionManager.CurrentMission)
        && UnavailableReason() == null;
    internal bool SaveInProgress => saving;

    internal void NotifyContinueFailure(string reason) => feedback.Show($"Could not continue: {reason}", overlay: true);
    internal void NotifySaveMissing() => feedback.Show("This save is no longer on disk.", overlay: true);
    internal void ResumeSaveRetention() => retention.Schedule(SavesGroup.Root, keepFolder: null, maxSaves.Value);

    internal void RequestSave()
    {
        try
        {
            if (quickLoadInProgress)
                return;
            if (saving || Time.realtimeSinceStartup < nextSaveAt)
                return;
            nextSaveAt = Time.realtimeSinceStartup + 2f;
            string reason = UnavailableReason();
            if (reason == null && ReferenceEquals(exitAttempt, MissionManager.CurrentMission))
                reason = "The mission is closing.";
            if (reason != null)
            {
                log.LogInfo($"Mission save unavailable: {reason}");
                feedback.Show(reason);
                return;
            }

            saving = true;
            var timer = Stopwatch.StartNew();
            var save = new Snapshot(log, MissionManager.CurrentMission).Prepare(timer);
            int limit = maxSaves.Value;
            var worker = retention;
            pendingWrite = Task.Run(() => worker.Write(save, limit));
            pendingSave = save;
            pendingTimer = timer;
            pendingLimit = limit;
        }
        catch (Exception ex)
        {
            saving = false;
            Failed(ex, "Save");
        }
    }

    internal void SaveBeforeExit()
    {
        // Quit buttons, network shutdown and application exit all come through this method.
        if (quickLoadInProgress)
            return;
        try
        {
            // The worker only touches disk. Waiting here cannot depend on Unity's player loop.
            if (pendingWrite != null)
                CompleteWrite();
            if (!saveOnExit.Value || saving || UnavailableReason() != null)
                return;

            var mission = MissionManager.CurrentMission;
            if (ReferenceEquals(exitAttempt, mission))
                return;
            exitAttempt = mission;
            saving = true;
            try
            {
                var timer = Stopwatch.StartNew();
                var save = new Snapshot(log, mission).Prepare(timer);
                int limit = maxSaves.Value;
                var disk = retention.Write(save, limit);
                Succeeded(save, timer, disk, autosave: true, limit);
            }
            finally
            {
                saving = false;
            }
        }
        catch (Exception ex)
        {
            Failed(ex, "Save on exit", overlay: true);
        }
    }

    private bool BeforeApplicationQuit()
    {
        SaveBeforeExit();
        return true;
    }

    private void CompleteWrite()
    {
        try
        {
            var disk = pendingWrite.GetAwaiter().GetResult();
            Succeeded(pendingSave, pendingTimer, disk, autosave: false, pendingLimit);
        }
        catch (Exception ex)
        {
            Failed(ex, "Save");
        }
        finally
        {
            pendingWrite = null;
            pendingSave = null;
            pendingTimer = null;
            saving = false;
            nextSaveAt = Time.realtimeSinceStartup + 2f;
        }
    }

    private void Succeeded(PreparedSave save, Stopwatch timer, TimeSpan disk, bool autosave, int limit)
    {
        retention.Schedule(Path.GetDirectoryName(save.Folder), save.Folder, limit);
        log.LogInfo(save.SidecarSummary);
        log.LogInfo($"Saved '{save.Name}' to '{save.PathToMission}'. " +
            $"{(autosave ? "Exit autosave" : "Manual save")} took {timer.Elapsed.TotalMilliseconds:F0} ms " +
            $"(capture {save.CaptureTime.TotalMilliseconds:F0} ms, serialization {save.SerializeTime.TotalMilliseconds:F0} ms, " +
            $"disk {disk.TotalMilliseconds:F0} ms). {save.CaptureSummary}");
        feedback.Show($"Mission saved: {save.Name}", overlay: autosave, sound: playSaveSound.Value);
    }

    private void Failed(Exception ex, string action, bool overlay = false)
    {
        log.LogWarning($"{action} failed: {ex}");
        string reason = ex is UnauthorizedAccessException ? "the save folder is not writable"
            : ex is IOException ? "could not write the save files"
            : "could not capture the mission";
        feedback.Show($"Save failed: {reason}, see LogOutput.log.", overlay);
    }
}
