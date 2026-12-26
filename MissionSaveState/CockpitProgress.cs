using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using UnityEngine;

namespace MissionSaveState;

/// <summary>What the player had switched and selected in the cockpit.</summary>
internal sealed class CockpitProgress
{
    public string Definition { get; set; }
    public bool? Gear { get; set; }
    public float? Throttle { get; set; }
    public float? CustomAxis { get; set; }
    public bool? Radar { get; set; }
    public bool? FlightAssist { get; set; }
    public bool? AutoHover { get; set; }
    public bool? GunsLinked { get; set; }
    public int? WeaponStation { get; set; }
    public int? Countermeasure { get; set; }
    public List<string> Targets { get; set; }

    internal static CockpitProgress Capture(Func<Unit, string> nameOf, ManualLogSource log)
    {
        if (!GameManager.GetLocalAircraft(out var aircraft) || aircraft == null || aircraft.disabled || aircraft.HasEjected())
            return null;
        var result = new CockpitProgress { Definition = aircraft.definition.jsonKey };
        void Part(string what, Action action) => CampaignProgress.Try(log, $"capture cockpit {what}", action);

        Part("gear", () => result.Gear = aircraft.gearDeployed);
        Part("controls", () =>
        {
            if (PlayerState(aircraft) is PilotPlayerState pilot)
            {
                result.Throttle = Read<float>(pilot, "simulatedThrottle");
                result.CustomAxis = Read<float>(pilot, "simulatedCustomAxis1");
            }
        });
        Part("radar", () =>
        {
            if (aircraft.radar != null)
                result.Radar = aircraft.radar.activated;
        });
        Part("flight assist", () => result.FlightAssist = aircraft.flightAssist);
        Part("auto hover", () =>
        {
            var filter = Filter(aircraft);
            if (filter == null || !filter.HasAutoHover())
                return;
            result.AutoHover = filter.IsAutoHoverEnabled();
            // Auto hover can switch flight assist off. Save the setting it goes back to afterwards.
            var hover = Read<object>(filter, "autoHover");
            if (result.AutoHover == true && Read<bool>(hover, "setFlightAssistOff"))
                result.FlightAssist = Read<bool>(hover, "storedFlightAssistState");
        });
        Part("weapons", () =>
        {
            var weapons = aircraft.weaponManager;
            result.GunsLinked = Read<bool>(weapons, "gunsLinked");
            result.WeaponStation = weapons.currentWeaponStation?.Number;
            result.Targets = weapons.GetTargetList().Where(unit => unit != null && !unit.disabled)
                .Select(nameOf).Where(name => !string.IsNullOrEmpty(name)).ToList();
        });
        Part("countermeasures", () => result.Countermeasure = aircraft.countermeasureManager.activeIndex);
        return result;
    }

    internal void Apply(Aircraft aircraft, ManualLogSource log)
    {
        UnitContinuity.RequireDefinition(Definition, aircraft);
        void Part(string what, Action action) => CampaignProgress.Try(log, $"restore cockpit {what}", action);

        if (Gear.HasValue && Gear.Value != aircraft.gearDeployed)
            Part("gear", () =>
            {
                aircraft.SetGear(Gear.Value ? LandingGear.GearState.LockedExtended : LandingGear.GearState.LockedRetracted);
                aircraft.SetGear(deployed: Gear.Value);
            });
        Part("controls", () =>
        {
            if (!(PlayerState(aircraft) is PilotPlayerState pilot))
                return;
            if (Throttle.HasValue && CampaignProgress.IsFinite(Throttle.Value))
                Write(pilot, "simulatedThrottle", Mathf.Clamp(Throttle.Value, -1f, 1f));
            if (CustomAxis.HasValue && CampaignProgress.IsFinite(CustomAxis.Value))
                Write(pilot, "simulatedCustomAxis1", Mathf.Clamp(CustomAxis.Value, -1f, 1f));
        });
        if (Radar.HasValue && aircraft.radar != null && aircraft.radar.activated != Radar.Value)
            Part("radar", () => aircraft.CmdToggleRadar());
        if (FlightAssist.HasValue && aircraft.flightAssist != FlightAssist.Value)
            Part("flight assist", () => aircraft.SetFlightAssist(FlightAssist.Value));
        Part("weapons", () =>
        {
            var weapons = aircraft.weaponManager;
            if (GunsLinked.HasValue)
                weapons.SetGunsLinked(GunsLinked.Value);
            // Step like the player does, so the HUD follows.
            if (WeaponStation.HasValue)
                for (int i = 0; i < aircraft.weaponStations.Count && weapons.currentWeaponStation?.Number != WeaponStation; i++)
                    weapons.NextWeaponStation();
        });
        if (Countermeasure.HasValue)
            Part("countermeasures", () =>
            {
                var manager = aircraft.countermeasureManager;
                for (int i = 0; i < manager.StationCount && manager.activeIndex != Countermeasure; i++)
                    manager.NextCountermeasure();
            });
    }

    /// <summary>These build on the settings above having taken effect.</summary>
    internal void ApplySelections(Aircraft aircraft, ManualLogSource log)
    {
        CampaignProgress.Try(log, "restore cockpit auto hover", () =>
        {
            var filter = Filter(aircraft);
            if (AutoHover.HasValue && filter != null && filter.HasAutoHover() && filter.IsAutoHoverEnabled() != AutoHover.Value)
                filter.ToggleAutoHover();
        });
        // The game puts each new target first, so add them from the last to the first.
        if (Targets == null || aircraft.weaponManager.GetTargetList().Count > 0)
            return;
        foreach (string name in Enumerable.Reverse(Targets))
            CampaignProgress.Try(log, $"restore target '{name}'", () =>
            {
                if (UnitRegistry.TryGetUnit(name, out var unit) && unit != null && !unit.disabled)
                    SceneSingleton<CombatHUD>.i.SelectUnit(unit);
            });
    }

    internal static object PlayerState(Aircraft aircraft) =>
        aircraft.pilots != null && aircraft.pilots.Length > 0 ? aircraft.pilots[0].currentState : null;

    private static ControlsFilter Filter(Aircraft aircraft) => Read<ControlsFilter>(aircraft, "controlsFilter");
    private static T Read<T>(object target, string field) => (T)AccessTools.Field(target.GetType(), field).GetValue(target);
    private static void Write(object target, string field, object value) => AccessTools.Field(target.GetType(), field).SetValue(target, value);
}

internal static class CockpitRestorePatches
{
    [HarmonyPatch(typeof(Spawner), "TrySpawnPlayerAircraft")]
    private static class AfterSavedPlayerAircraft
    {
        private static void Postfix(bool __result, Player player, ref Aircraft aircraft)
        {
            var state = RestorePatches.StateFor(MissionManager.CurrentMission);
            var cockpit = state?.Cockpit;
            if (cockpit == null || !__result || player == null || !player.IsLocalPlayer || aircraft == null || !aircraft.IsServer)
                return;
            // Only the aircraft from the save. Later ones start with the game's defaults.
            state.Cockpit = null;
            Restore(MissionManager.CurrentMission, aircraft, cockpit).Forget();
        }
    }

    private static async UniTask Restore(Mission mission, Aircraft aircraft, CockpitProgress cockpit)
    {
        var log = RestorePatches.Log;
        bool Gone() => aircraft == null || aircraft.disabled || !ReferenceEquals(MissionManager.CurrentMission, mission);
        try
        {
            // The pilot, radar, and HUD set their defaults while the aircraft starts up.
            float deadline = Time.realtimeSinceStartup + 60f;
            while (!Gone() && (Time.timeScale == 0f || !(CockpitProgress.PlayerState(aircraft) is PilotPlayerState)))
            {
                if (Time.realtimeSinceStartup > deadline)
                    return;
                await UniTask.NextFrame();
            }
            await UniTask.DelayFrame(5);
            if (Gone())
                return;
            cockpit.Apply(aircraft, log);
            await UniTask.DelayFrame(5);
            if (Gone())
                return;
            cockpit.ApplySelections(aircraft, log);
            log.LogInfo("Restored cockpit settings.");
        }
        catch (Exception ex)
        {
            log.LogWarning($"Could not restore cockpit settings: {ex.Message}");
        }
    }
}
