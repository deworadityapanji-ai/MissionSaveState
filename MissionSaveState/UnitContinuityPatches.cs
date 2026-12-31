using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using NuclearOption.SavedMission;
using UnityEngine;

namespace MissionSaveState;

internal static class UnitContinuityPatches
{
    private static UnitContinuity Current => RestorePatches.StateFor(MissionManager.CurrentMission)?.Continuity;
    private static int damageRestoreDepth;

    internal static void ApplyPartDamage(UnitPart part, float delta)
    {
        damageRestoreDepth++;
        try { part.ApplyDamage(0f, delta, 0f, 0f); }
        finally { damageRestoreDepth--; }
    }

    [HarmonyPatch]
    private static class RestoreDamageReactionsPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(FuelTank), "FuelTank_OnPartApplyDamage");
            yield return AccessTools.DeclaredMethod(typeof(AIPilotTaxiState), "Taxi_OnTakeDamage");
            yield return AccessTools.DeclaredMethod(typeof(AIPilotTakeoffState), "Takeoff_OnTakeDamage");
            yield return AccessTools.DeclaredMethod(typeof(AIHeloTakeoffState), "Takeoff_OnTakeDamage");
            yield return AccessTools.DeclaredMethod(typeof(StatusDisplay), nameof(StatusDisplay.AddMessage));
            yield return AccessTools.DeclaredMethod(typeof(AircraftActionsReport), nameof(AircraftActionsReport.ReportText));
        }

        private static bool Prefix() => damageRestoreDepth == 0;
    }

    [HarmonyPatch(typeof(Spawner), nameof(Spawner.SpawnAircraft))]
    private static class AircraftPlacementPatch
    {
        private static void Prefix(Spawner __instance, GameObject prefab, string uniqueName, Hangar spawningHangar,
            ref GlobalPosition globalPosition, ref Quaternion rotation, ref Vector3 startingVel)
        {
            if (!__instance.IsServer || spawningHangar != null || string.IsNullOrEmpty(uniqueName))
                return;
            try
            {
                var state = Current;
                if (state?.Landed == null || !state.Landed.TryGetValue(uniqueName, out var landed) || landed == null)
                    return;
                UnitContinuity.RequireDefinition(landed.Definition, prefab.GetComponent<Aircraft>());
                if (string.IsNullOrEmpty(landed.Carrier))
                {
                    if (landed.Velocity.HasValue)
                        startingVel = UnitContinuity.CheckedVector(landed.Velocity.Value);
                    return;
                }

                if (!landed.TryGetDeck(out var carrier) || !landed.DeckPosition.HasValue || landed.DeckRotation == null)
                    throw new InvalidOperationException($"No matching deck or pose for ship '{landed.Carrier}'.");
                var localPosition = carrier.transform.TransformPoint(UnitContinuity.CheckedVector(landed.DeckPosition.Value));
                var deckRotation = carrier.transform.rotation * landed.DeckRotation.ToQuaternion();
                var relativeVelocity = landed.Velocity.HasValue
                    ? carrier.transform.TransformDirection(UnitContinuity.CheckedVector(landed.Velocity.Value)) : Vector3.zero;
                globalPosition = localPosition.ToGlobalPosition();
                rotation = deckRotation;
                startingVel = carrier.rb.GetPointVelocity(localPosition) + relativeVelocity;
            }
            catch (Exception ex)
            {
                RestorePatches.Log.LogWarning($"Sidecar could not place parked aircraft '{uniqueName}': {ex.Message}");
            }
        }
    }

    internal static void AfterUnitReady(Unit unit)
    {
        var state = Current;
        string name = unit.UniqueName;
        if (state == null || string.IsNullOrEmpty(name))
            return;
        var log = RestorePatches.Log;
        if (unit is Ship ship && state.Carriers != null && state.Carriers.TryGetValue(name, out var motion))
        {
            CampaignProgress.Try(log, $"restore carrier motion of '{name}'", () =>
            {
                UnitContinuity.RequireDefinition(motion.Definition, ship);
                if (motion.Velocity.HasValue)
                    CampaignProgress.Try(log, $"restore '{name}' velocity", () =>
                        ship.rb.linearVelocity = UnitContinuity.CheckedVector(motion.Velocity.Value));
                if (motion.AngularVelocity.HasValue)
                    CampaignProgress.Try(log, $"restore '{name}' angular velocity", () =>
                        ship.rb.angularVelocity = UnitContinuity.CheckedVector(motion.AngularVelocity.Value));
                state.Carriers.Remove(name);
            });
        }
        if (state.Damage != null && state.Damage.TryGetValue(name, out var damage))
        {
            CampaignProgress.Try(log, $"restore damage of '{name}'", () =>
            {
                if (!damage.Apply(name, unit, log))
                    return;
                state.Damage.Remove(name);
                state.DamagedRestored++;
                log.LogDebug($"Restored sidecar v3 damage for '{name}'.");
                if (unit is Aircraft damaged)
                    HideUndamagedParts(damaged);
            });
        }
        if (state.Detached != null && state.Detached.TryGetValue(name, out var detached))
        {
            state.Detached.Remove(name);
            CampaignProgress.Try(log, $"restore detached parts of '{name}'", () =>
            {
                int restored = detached.Apply(name, unit, log);
                if (restored > 0)
                {
                    state.DetachedRestored += restored;
                    log.LogInfo($"Restored {restored} detached parts on '{name}'.");
                }
            });
        }
        // Before the parked state, which has the last word on an aircraft that stands on the ground.
        if (unit is Aircraft flying && !state.StartupFinished)
        {
            FlightProgress flight = null;
            state.Flights?.TryGetValue(name, out flight);
            if (flight != null)
                CampaignProgress.Try(log, $"restore flight of '{name}'", () => flight.Apply(name, flying, log));
            CampaignProgress.Try(log, $"restore steering of '{name}'", () => FlightProgress.Steer(flying, flight));
        }
        if (unit is Aircraft aircraft && state.Landed != null && state.Landed.TryGetValue(name, out var landed))
        {
            CampaignProgress.Try(log, $"restore parked aircraft '{name}'", () =>
            {
                landed.Apply(name, aircraft, log);
                state.Landed.Remove(name);
                state.LandedRestored++;
                log.LogInfo($"Restored sidecar v3 parked aircraft '{name}'.");
            });
        }
    }

    // The damage display lights up every part of a new aircraft and fades them out again. The first damage stops
    // the fade, so restored damage would leave the whole aircraft lit as if every part was hit.
    private static void HideUndamagedParts(Aircraft aircraft)
    {
        var display = AccessTools.Field(typeof(Aircraft), "statusDisplay").GetValue(aircraft) as StatusDisplay;
        if (display == null)
            return;
        foreach (var part in (List<PartStatusDisplay>)AccessTools.Field(typeof(StatusDisplay), "statusDisplays").GetValue(display))
        {
            if (part?.partImage == null)
                continue;
            var color = part.partImage.color;
            color.a = 1f - part.displayCondition;
            part.partImage.color = color;
        }
    }

    private static void ResumeFlights(UnitContinuity state)
    {
        if (state.Flights == null)
            return;
        foreach (var entry in state.Flights)
            CampaignProgress.Try(RestorePatches.Log, $"resume flight of '{entry.Key}'", () =>
            {
                if (entry.Value != null && UnitRegistry.TryGetUnit(entry.Key, out var unit) && unit is Aircraft aircraft && aircraft != null)
                    entry.Value.ResumeTask(entry.Key, aircraft, RestorePatches.Log);
            });
        state.Flights = null;
    }

    [HarmonyPatch(typeof(Spawner), "TrySpawnSavedUnitInternal")]
    private static class SurfaceWaypointPatch
    {
        private static void Prefix(Spawner __instance, SavedUnit savedUnit)
        {
            if (!__instance.IsServer || !(savedUnit is SavedVehicle || savedUnit is SavedShip))
                return;
            var orders = Current?.Orders;
            string name = savedUnit.UniqueName;
            if (orders != null && !string.IsNullOrEmpty(name) && orders.TryGetValue(name, out var order))
                CampaignProgress.Try(RestorePatches.Log, $"prepare surface order of '{name}'", () =>
                    order.Prepare(savedUnit, MissionManager.CurrentMission, name, RestorePatches.Log));
        }
    }

    [HarmonyPatch(typeof(Spawner), "AfterSpawn")]
    private static class SurfaceOrderPatch
    {
        private static void Postfix(Spawner __instance, SavedUnit savedUnit, Unit spawnedUnit)
        {
            if (!__instance.IsServer || !(spawnedUnit is GroundVehicle || spawnedUnit is Ship))
                return;
            var state = Current;
            string name = savedUnit.UniqueName;
            if (state?.Orders == null || string.IsNullOrEmpty(name) || !state.Orders.TryGetValue(name, out var order))
                return;
            if (!state.StartupFinished)
            {
                if (order?.Waypoints != null && order.Definition == savedUnit.type)
                    state.RestoredOrderUnits.Add(spawnedUnit);
                if (!string.IsNullOrEmpty(order?.RequiredUnit))
                {
                    state.DeferredOrders[name] = spawnedUnit;
                    return;
                }
            }
            ApplyOrder(state, name, spawnedUnit, order);
        }
    }

    private static void ApplyOrder(UnitContinuity state, string name, Unit unit, SurfaceOrderProgress order)
    {
        var log = RestorePatches.Log;
        CampaignProgress.Try(log, $"restore surface order for '{name}'", () =>
        {
            if (unit == null || unit.disabled || order == null)
                throw new InvalidOperationException("The unit or its saved order is unavailable.");
            if (!order.Apply(name, unit, log))
                return;
            state.Orders.Remove(name);
            state.OrdersRestored++;
            log.LogDebug($"Restored sidecar v3 surface order for '{name}'.");
        });
    }

    [HarmonyPatch]
    private static class AvoidReplayingWaypointPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(GroundVehicle), "Vehicle_OnObjectiveStarted");
            yield return AccessTools.DeclaredMethod(typeof(Ship), "Ship_OnObjectiveStarted");
        }

        private static bool Prefix(Unit __instance)
        {
            // Stage 2 starts already-running objectives again to rebuild their callbacks.
            // Their old waypoint events have already happened in the saved world.
            var state = Current;
            return state == null || state.StartupFinished || !state.RestoredOrderUnits.Contains(__instance);
        }
    }

    internal static void ReportStartup()
    {
        var mission = MissionManager.CurrentMission;
        var save = RestorePatches.StateFor(mission);
        var state = Current;
        if (save == null || !MissionManager.IsRunning || (state == null && save.Hangars == null)
            || state?.StartupFinished == true)
            return;
        if (state != null)
        {
            foreach (var entry in state.DeferredOrders)
                if (state.Orders.TryGetValue(entry.Key, out var order))
                    ApplyOrder(state, entry.Key, entry.Value, order);
            state.DeferredOrders.Clear();
            ResumeFlights(state);
            state.StartupFinished = true;
            state.RestoredOrderUnits.Clear();
            state.PendingWarningAt = Time.realtimeSinceStartup + 60f;
        }
        string hangars = save.Version >= 4 ? $", {save.HangarLinksRestored} hangar links" : "";
        string detached = save.Version >= 5 ? $", {state?.DetachedRestored ?? 0} detached parts" : "";
        RestorePatches.Log.LogInfo($"Restored sidecar v{save.Version} unit state for '{mission.Name}': " +
            $"{state?.DamagedRestored ?? 0} damaged units, {state?.LandedRestored ?? 0} parked aircraft, " +
            $"{state?.OrdersRestored ?? 0} surface orders{hangars}{detached}.");
    }

    internal static void WarnPending()
    {
        var state = Current;
        if (state?.PendingWarningAt == null || !MissionManager.IsRunning || Time.realtimeSinceStartup < state.PendingWarningAt.Value)
            return;
        state.PendingWarningAt = null;
        WarnPending("damage", state.Damage?.Keys);
        WarnPending("detached parts", state.Detached?.Keys);
        WarnPending("parked aircraft", state.Landed?.Keys);
        WarnPending("surface orders", state.Orders?.Keys);
        WarnPending("carrier motion", state.Carriers?.Keys);
    }

    private static void WarnPending(string section, IEnumerable<string> names)
    {
        if (names != null && names.Any())
            RestorePatches.Log.LogWarning($"Sidecar v3 {section} still pending after 60 seconds: " +
                string.Join(", ", names.OrderBy(name => name, StringComparer.Ordinal)) + ".");
    }
}
