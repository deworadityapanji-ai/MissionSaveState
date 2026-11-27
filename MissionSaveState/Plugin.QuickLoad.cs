using System;
using System.IO;
using BepInEx.Configuration;
using Cysharp.Threading.Tasks;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using UnityEngine;

namespace MissionSaveState;

public sealed partial class Plugin
{
    private ConfigEntry<KeyboardShortcut> quickLoadShortcut;
    private ConfigEntry<bool> confirmQuickLoad;
    private (Mission Source, MissionKey Target, float ExpiresAt)? quickLoadConfirmation;
    private bool quickLoadInProgress;

    private string QuickLoadUnavailableReason()
    {
        if (quickLoadInProgress || NetworkManagerNuclearOption.IsLoadingScene)
            return "Wait until the mission finishes loading.";
        var mission = MissionManager.CurrentMission;
        if (mission == null || !MissionManager.IsRunning
            || (GameManager.gameState != GameState.SinglePlayer && GameManager.gameState != GameState.Multiplayer))
            return "No mission is running.";
        if (!NetworkManagerNuclearOption.IsLoaded || !NetworkManagerNuclearOption.i.Server.Active
            || !RestartMissionButton.RestartAllowed())
            return "Quick load is available in single-player and on hosted auto-start servers.";
        if (ReferenceEquals(exitAttempt, mission))
            return "The mission is closing.";
        if (saving || pendingWrite != null)
            return "Wait for the current save to finish.";
        if (Time.realtimeSinceStartup < nextSaveAt)
            return "Wait a moment after saving before using quick load.";
        return null;
    }

    internal bool CanOfferQuickLoad() => QuickLoadUnavailableReason() == null;

    internal void RequestQuickLoad() => QuickLoadAsync().Forget();

    private async UniTask QuickLoadAsync()
    {
        MissionKey? key = null;
        try
        {
            string unavailable = QuickLoadUnavailableReason();
            if (unavailable != null)
            {
                quickLoadConfirmation = null;
                feedback.Show(unavailable, overlay: true);
                return;
            }

            var source = MissionManager.CurrentMission;
            key = SavesGroup.Instance.Newest(source.Name ?? MissionSaveLoad.UNTITLED_NAME);
            if (!key.HasValue)
            {
                quickLoadConfirmation = null;
                feedback.Show($"No save for this mission yet. Press {saveShortcut.Value} to save.", overlay: true);
                return;
            }

            var pending = quickLoadConfirmation;
            float now = Time.realtimeSinceStartup;
            if (confirmQuickLoad.Value && (!pending.HasValue || now >= pending.Value.ExpiresAt
                || !ReferenceEquals(pending.Value.Source, source) || !pending.Value.Target.Equals(key.Value)))
            {
                quickLoadConfirmation = (source, key.Value, now + 3f);
                feedback.Show($"Press {quickLoadShortcut.Value} again to load '{key.Value.Name}'", overlay: true);
                return;
            }

            quickLoadConfirmation = null;
            quickLoadInProgress = true;
            try
            {
                await RestartFromSave(source, key.Value, CameraViewProgress.Capture(Logger));
            }
            finally
            {
                quickLoadInProgress = false;
            }
        }
        catch (Exception ex)
        {
            quickLoadConfirmation = null;
            Logger.LogWarning($"Quick load failed for '{key?.Name ?? "<unknown>"}': {ex}");
            string reason = ex.Message.Split('\r', '\n')[0].Trim();
            if (string.IsNullOrEmpty(reason) || reason.Length > 140)
                reason = "The save could not be loaded. See LogOutput.log.";
            feedback.Show($"Quick load failed: {reason}", overlay: true);
        }
    }

    private async UniTask RestartFromSave(Mission source, MissionKey key, CameraViewProgress liveView)
    {
        if (!SavesGroup.Instance.TryGetFilePath(key, out var missionPath))
            throw new FileNotFoundException("The selected save is no longer on disk.");

        // Keep the files readable until scene load has read the sidecar, even if retention is running.
        using var missionFile = File.Open(missionPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        string sidecarPath = Path.Combine(Path.GetDirectoryName(missionPath), SaveState.FileName);
        using var sidecarFile = File.Exists(sidecarPath)
            ? File.Open(sidecarPath, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        if (!key.TryLoad(out var mission, out var error) || mission == null)
            throw new InvalidOperationException(error ?? "The selected save could not be read.");

        var network = NetworkManagerNuclearOption.i;
        bool playingFromEditor = GameManager.IsPlayingFromEditor;
        float previousScale = TimeScaleManager.Scale;
        var screen = LoadingScreen.GetLoadingScreen();
        Logger.LogInfo($"Quick loading mission save '{key.Name}'.");
        // Mirror RestartMission after its file load. The live mission keeps its original LoadKey throughout.
        try
        {
            screen.ShowLoadingScreen();
            screen.SetProgressRange(0f, 0.3f);
            TimeScaleManager.Scale = 0f;
            await network.StopAsync(setDisconnectReason: true);
            await UniTask.Yield();
            if (network.Server.Active || network.Client.Active)
                throw new InvalidOperationException("The current session could not be stopped.");
            CameraRestorePatches.SetQuickLoadView(mission, liveView);
            MissionManager.SetMission(mission, checkIfSame: false);
            var start = network.StartHostAsync(new HostOptions(SocketType.Offline, GameState.SinglePlayer, mission.MapKey));
            screen.SetProgressRange(0.3f, 1f);
            await start;
            if (!network.Server.Active)
                throw new InvalidOperationException("The game could not start the saved mission. See LogOutput.log.");
            GameManager.IsPlayingFromEditor = playingFromEditor;
        }
        finally
        {
            try
            {
                if (ReferenceEquals(MissionManager.CurrentMission, source) && MissionManager.IsRunning)
                    TimeScaleManager.Scale = previousScale;
            }
            finally
            {
                screen.HideLoadingScreen();
            }
        }
    }
}
