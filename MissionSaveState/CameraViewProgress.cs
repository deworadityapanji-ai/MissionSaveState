using System;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using UnityEngine;

namespace MissionSaveState;

internal sealed class CameraViewProgress
{
    public string State { get; set; }
    public float? Zoom { get; set; }
    public float? Pan { get; set; }
    public float? Tilt { get; set; }

    private static CameraBaseState Resolve(CameraStateManager camera, string state) => state switch
    {
        "cockpit" when camera.cockpitState?.GetType() == typeof(CameraCockpitState) => camera.cockpitState,
        "chase" when camera.chaseState?.GetType() == typeof(CameraChaseState) => camera.chaseState,
        "orbit" when camera.orbitState?.GetType() == typeof(CameraOrbitState) => camera.orbitState,
        _ => null
    };

    internal static CameraViewProgress Capture(ManualLogSource log)
    {
        try
        {
            var camera = SceneSingleton<CameraStateManager>.i;
            if (!GameManager.GetLocalAircraft(out var aircraft) || !IsOwnAircraftView(camera, aircraft))
                return null;

            var current = camera.currentState;
            if (current != null)
            {
                if (ReferenceEquals(current, Resolve(camera, "cockpit")))
                    return new CameraViewProgress { State = "cockpit" };
                if (ReferenceEquals(current, Resolve(camera, "chase")))
                    return new CameraViewProgress { State = "chase", Zoom = Read(current, "viewDistAdjust") };
                if (ReferenceEquals(current, Resolve(camera, "orbit")))
                    return new CameraViewProgress
                    {
                        State = "orbit",
                        Zoom = Read(current, "viewDistAdjust"),
                        Pan = Read(current, "panView"),
                        Tilt = Read(current, "tiltView")
                    };
            }
            log.LogDebug($"Skipped unsupported camera view '{current?.GetType().Name ?? "<none>"}'.");
        }
        catch (Exception ex)
        {
            log.LogWarning($"Could not capture the camera view: {ex.Message}");
        }
        return null;
    }

    internal static bool IsOwnAircraftView(CameraStateManager camera, Aircraft aircraft) =>
        camera != null && aircraft != null && camera.followingUnit == aircraft && !aircraft.disabled
        && !aircraft.HasEjected() && camera.deathTimer <= 0f && !DynamicMap.mapMaximized;

    internal bool Apply(CameraStateManager camera)
    {
        var target = Resolve(camera, State);
        if (target == null)
            return false;

        if (!ReferenceEquals(camera.currentState, target))
            camera.SwitchState(target);
        if (!ReferenceEquals(camera.currentState, target))
            return false;

        // EnterState initializes these as defaults, so apply the saved values after switching.
        if (State == "chase" || State == "orbit")
            Write(target, "viewDistAdjust", Zoom, 0f, 10f);
        if (State == "orbit")
        {
            Write(target, "panView", Pan, -180f, 180f);
            Write(target, "tiltView", Tilt, -89f, 89f);
        }
        return true;
    }

    private static float? Read(CameraBaseState state, string field) =>
        AccessTools.DeclaredField(state.GetType(), field)?.GetValue(state) is float value
            && CampaignProgress.IsFinite(value) ? value : (float?)null;

    private static void Write(CameraBaseState state, string field, float? value, float min, float max)
    {
        if (value.HasValue && CampaignProgress.IsFinite(value.Value))
            AccessTools.DeclaredField(state.GetType(), field)?.SetValue(state, Mathf.Clamp(value.Value, min, max));
    }
}

internal static class CameraRestorePatches
{
    private sealed class RestoreView
    {
        internal bool IsQuickLoad;
        internal CameraViewProgress LiveView;
        internal bool Consumed;
    }

    private static readonly ConditionalWeakTable<Mission, RestoreView> Views =
        new ConditionalWeakTable<Mission, RestoreView>();

    internal static void SetQuickLoadView(Mission mission, CameraViewProgress liveView)
    {
        var view = Views.GetValue(mission, _ => new RestoreView());
        view.IsQuickLoad = true;
        view.LiveView = liveView;
    }

    [HarmonyPatch(typeof(Spawner), "TrySpawnPlayerAircraft")]
    private static class AfterSavedPlayerAircraft
    {
        private static void Postfix(bool __result, Player player, ref Aircraft aircraft)
        {
            try
            {
                if (!__result || player == null || !player.IsLocalPlayer || aircraft == null || !aircraft.IsServer)
                    return;
                var mission = MissionManager.CurrentMission;
                if (mission == null)
                    return;
                var restore = Views.GetValue(mission, _ => new RestoreView());
                if (restore.Consumed)
                    return;
                restore.Consumed = true;
                var view = restore.IsQuickLoad ? restore.LiveView : RestorePatches.StateFor(mission)?.CameraView;
                restore.LiveView = null;
                var camera = SceneSingleton<CameraStateManager>.i;
                if (view == null || Plugin.Instance?.RestoreCameraView != true
                    || !CameraViewProgress.IsOwnAircraftView(camera, aircraft)
                    || !ReferenceEquals(camera.currentState, camera.cockpitState))
                    return;
                RestoreNextFrame(mission, aircraft, camera, view).Forget();
            }
            catch (Exception ex)
            {
                RestorePatches.Log?.LogWarning($"Could not schedule camera restore: {ex.Message}");
            }
        }
    }

    private static async UniTask RestoreNextFrame(Mission mission, Aircraft aircraft, CameraStateManager camera,
        CameraViewProgress view)
    {
        bool switched = false;
        void NoteSwitch() => switched = true;
        camera.onSwitchCamera += NoteSwitch;
        try
        {
            await UniTask.NextFrame();
            if (switched || Plugin.Instance?.RestoreCameraView != true
                || !ReferenceEquals(MissionManager.CurrentMission, mission)
                || camera != SceneSingleton<CameraStateManager>.i
                || !CameraViewProgress.IsOwnAircraftView(camera, aircraft)
                || !ReferenceEquals(camera.currentState, camera.cockpitState))
                return;

            if (view.Apply(camera))
                RestorePatches.Log?.LogInfo($"Restored camera view '{view.State}'.");
            else
                RestorePatches.Log?.LogDebug($"Skipped unsupported camera view '{view.State}'.");
        }
        catch (Exception ex)
        {
            RestorePatches.Log?.LogWarning($"Could not restore the camera view: {ex.Message}");
        }
        finally
        {
            camera.onSwitchCamera -= NoteSwitch;
        }
    }
}
