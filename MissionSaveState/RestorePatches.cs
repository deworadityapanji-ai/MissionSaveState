using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using NuclearOption.SavedMission;
using NuclearOption.SavedMission.Objectives;
using NuclearOption.SavedMission.Outcomes;
using UnityEngine;

namespace MissionSaveState;

internal static class RestorePatches
{
    internal static ManualLogSource Log { get; set; }
    private static RestoreSession session;
    private static int buildingRestoreDepth;

    private sealed class RestoreSession
    {
        internal readonly Mission Mission;
        internal readonly SaveState State;
        internal readonly HashSet<string> ResolvedTargets = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<(bool Map, string Name)> Buildings;
        internal readonly HashSet<(bool Map, string Name)> AppliedBuildings = new HashSet<(bool, string)>();
        internal bool ResolvingObjectives = true;
        internal bool SpawningStartingUnits;
        internal MissionRunner RestoredRunner;
        internal bool SkipInitialUpdate;
        internal Objective AcknowledgedDialogue;

        internal RestoreSession(Mission mission, SaveState state)
        {
            Mission = mission;
            State = state;
            Buildings = new HashSet<(bool, string)>(state.DestroyedBuildings
                .Where(entry => entry != null && !string.IsNullOrEmpty(entry.Name))
                .Select(entry => (entry.Map, entry.Name)));
            foreach (var entry in state.DestroyedBuildings)
                if (string.IsNullOrEmpty(entry?.Name))
                    Log.LogWarning("Sidecar ignored a destroyed building entry with no name.");
        }
    }

    private sealed class DestroyedTarget : SavedUnit
    {
        internal DestroyedTarget(string name) : base(name) { }
    }

    internal static SaveState StateFor(Mission mission) => session?.Mission == mission ? session?.State : null;

    private static void Warn(string operation, Exception ex) =>
        Log.LogWarning($"Sidecar {operation} failed: {ex}");

    [HarmonyPatch(typeof(Mission), nameof(Mission.OnSceneLoaded))]
    private static class SceneLoadedPatch
    {
        private static void Prefix(Mission __instance, MissionManager manager)
        {
            session = null;
            try
            {
                if (manager == null || !manager.IsServer || !manager.IsHost
                    || (GameManager.gameState != GameState.SinglePlayer && GameManager.gameState != GameState.Multiplayer))
                    return;
                var state = SaveState.Read(__instance, Log);
                if (state != null)
                    session = new RestoreSession(__instance, state);
            }
            catch (Exception ex)
            {
                Warn($"read for '{__instance.Name}'", ex);
            }
        }

        private static void Postfix(Mission __instance)
        {
            var current = session;
            if (current?.Mission != __instance)
                return;
            current.ResolvingObjectives = false;
            try
            {
                if (__instance.RuntimeObjectives.StartObjective.SavedObjective.ObjectiveTypeEnum
                    != current.State.Objectives[MissionObjectivesFactory.MissionStartName].Type)
                    throw new InvalidOperationException("The sidecar's Mission Start type does not match.");

                if (current.State.SpawnedStatics.Count > 0)
                    PromoteSpawnedStatics(current);

                foreach (var key in current.Buildings.Where(key => key.Map))
                {
                    if (UnitRegistry.TryGetUnit(key.Name, out var unit)
                        && unit is Building building && building != null && building.BuiltIn)
                        ApplyBuilding(current, key, building);
                }
            }
            catch (Exception ex)
            {
                Warn("scene preparation", ex);
                session = null;
            }
        }

        private static void Finalizer(Mission __instance, Exception __exception)
        {
            if (__exception != null && session?.Mission == __instance)
                session = null;
        }
    }

    private static void PromoteSpawnedStatics(RestoreSession current)
    {
        // Hand previously spawned statics to the game's synthetic starting outcome.
        // Pending scripted statics stay in their original runtime spawn lists.
        var spawnLists = new List<List<SavedUnit>>();
        foreach (var outcome in current.Mission.RuntimeObjectives.AllOutcomes)
        {
            if (!(outcome.SavedOutcome is SpawnUnitSavedOutcome))
                continue;
            var field = AccessTools.Field(outcome.GetType(), "UnitsToSpawn");
            if (!(field?.GetValue(outcome) is List<SavedUnit> units))
                throw new InvalidOperationException("A scripted spawn list could not be read.");
            spawnLists.Add(units);
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var units in spawnLists)
        {
            units.RemoveAll(unit =>
            {
                if (!(unit is SavedBuilding || unit is SavedScenery || unit is SavedContainer)
                    || !current.State.SpawnedStatics.Contains(unit.UniqueName))
                    return false;
                names.Add(unit.UniqueName);
                return true;
            });
        }
        foreach (string name in current.State.SpawnedStatics.Except(names))
            Log.LogWarning($"Sidecar previously spawned static unit '{name}' could not be matched.");
    }

    private static List<string> TargetNames(Objective objective) => objective switch
    {
        DestroyUnitObjective destroy => destroy.Saved.targetUnits,
        SpotUnitObjective spot => spot.Saved.targetUnits,
        _ => null
    };

    [HarmonyPatch]
    private static class UnitTargetsLoadPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(DestroyUnitObjective), nameof(DestroyUnitObjective.Load));
            yield return AccessTools.DeclaredMethod(typeof(SpotUnitObjective), nameof(SpotUnitObjective.Load));
        }

        private static void Prefix(Objective __instance, MissionLookups lookups, out List<string> __state)
        {
            __state = null;
            var current = session;
            if (current == null || !current.ResolvingObjectives)
                return;

            try
            {
                foreach (string name in TargetNames(__instance))
                {
                    if (string.IsNullOrEmpty(name) || !current.State.DestroyedUnits.Contains(name)
                        || lookups.SavedUnits.ContainsKey(name))
                        continue;
                    if (__state == null)
                        __state = new List<string>();
                    __state.Add(name);
                    lookups.SavedUnits.Add(name, new DestroyedTarget(name));
                }
            }
            catch (Exception ex)
            {
                RemoveTemporaryTargets(lookups, __state);
                __state = null;
                Warn("destroyed-target reference resolution", ex);
            }
        }

        private static void Finalizer(MissionLookups lookups, List<string> __state, Exception __exception)
        {
            if (__state == null)
                return;
            try
            {
                RemoveTemporaryTargets(lookups, __state);
                if (__exception == null)
                    session?.ResolvedTargets.UnionWith(__state);
            }
            catch (Exception ex)
            {
                Warn("destroyed-target lookup cleanup", ex);
            }
        }

        private static void RemoveTemporaryTargets(MissionLookups lookups, List<string> names)
        {
            if (names == null)
                return;
            foreach (string name in names)
                if (lookups.SavedUnits.TryGetValue(name, out var target) && target is DestroyedTarget)
                    lookups.SavedUnits.Remove(name);
        }
    }

    [HarmonyPatch(typeof(DestroyUnitObjective), "CheckComplete")]
    private static class DestroyObjectiveCheckPatch
    {
        private static bool Prefix(SavedUnit item, ref bool __result)
        {
            if (!(item is DestroyedTarget))
                return true;
            __result = true;
            return false;
        }
    }

    [HarmonyPatch(typeof(MissionManager), nameof(MissionManager.UpdateNetworkData))]
    private static class ClientProgressPatch
    {
        private static void Prefix(Objective obj, ref List<int> data)
        {
            if (session == null || session.Mission != MissionManager.CurrentMission
                || GameManager.gameState != GameState.Multiplayer || TargetNames(obj) == null)
                return;
            try
            {
                var items = (List<SavedUnit>)AccessTools.Field(typeof(CompleteOrderObjective<SavedUnit>), "allItems")
                    .GetValue(obj);
                if (!items.Any(item => item is DestroyedTarget))
                    return;

                // Remote clients still load vanilla target lists, which omit the host's temporary targets.
                // Translate only the published indices. The server's completion list stays unchanged.
                var clientIndices = new int[items.Count];
                int clientIndex = 0;
                for (int i = 0; i < items.Count; i++)
                    clientIndices[i] = items[i] is DestroyedTarget ? -1 : clientIndex++;

                var clientData = new List<int>(data.Count);
                foreach (int index in data)
                    if (index >= 0 && index < clientIndices.Length && clientIndices[index] >= 0)
                        clientData.Add(clientIndices[index]);
                data = clientData;
            }
            catch (Exception ex)
            {
                Warn($"client progress for '{obj.SavedObjective.UniqueName}'", ex);
            }
        }
    }

    [HarmonyPatch(typeof(MissionRunner), nameof(MissionRunner.OnMissionStart))]
    private static class StartPatch
    {
        private static bool Prefix(MissionRunner __instance)
        {
            var current = session;
            if (current == null || current.Mission != MissionManager.CurrentMission)
                return true;
            try
            {
                RestoreAtStart(current, __instance);
                return false;
            }
            catch (Exception ex)
            {
                Warn("mission startup; continuing with the game startup path", ex);
                session = null;
                return true;
            }
        }
    }

    private static void RestoreAtStart(RestoreSession current, MissionRunner runner)
    {
        var objectives = current.Mission.RuntimeObjectives;
        var byName = objectives.AllObjectives.ToDictionary(obj => obj.SavedObjective.UniqueName, StringComparer.Ordinal);
        var start = AccessTools.Method(typeof(MissionRunner), "StartObjective",
            new[] { typeof(Objective), typeof(bool) });
        if (start == null || objectives.StartObjective == null)
            throw new InvalidOperationException("The native objective startup method is unavailable.");

        // MissionRunner.OnMissionStart runs this before starting the Mission Start objective.
        // It queues player-controlled aircraft before ServerMissionStart assigns them.
        current.SpawningStartingUnits = true;
        try
        {
            objectives.StartingUnitsOutcome?.Complete(objectives.StartObjective);
        }
        finally
        {
            current.SpawningStartingUnits = false;
        }

        int complete = 0;
        int running = 0;
        var active = new List<(Objective Objective, ObjectiveProgress Progress)>();
        foreach (var entry in current.State.Objectives)
        {
            if (!byName.TryGetValue(entry.Key, out var objective) || entry.Value == null
                || entry.Value.Type != objective.SavedObjective.ObjectiveTypeEnum
                || !Enum.IsDefined(typeof(ObjectiveStatus), entry.Value.Status))
            {
                Log.LogWarning($"Sidecar objective '{entry.Key}' could not be matched.");
                continue;
            }
            if (entry.Value.Status == ObjectiveStatus.Complete)
            {
                objective.Status = ObjectiveStatus.Complete;
                complete++;
            }
            else if (entry.Value.Status == ObjectiveStatus.Running)
            {
                active.Add((objective, entry.Value));
            }
        }

        foreach (var entry in active.OrderBy(item => item.Progress.ActiveIndex))
        {
            string name = entry.Objective.SavedObjective.UniqueName;
            if (entry.Objective.NeedsFaction && entry.Objective.FactionHQ == null)
            {
                Log.LogWarning($"Sidecar objective '{name}' could not be started because its faction is missing.");
                continue;
            }
            try
            {
                if (entry.Progress.DialogueAcknowledged)
                    current.AcknowledgedDialogue = entry.Objective;
                start.Invoke(runner, new object[] { entry.Objective, true });
            }
            catch (Exception ex)
            {
                Warn($"startup for objective '{name}'", ex);
                runner.ActiveObjectives.Remove(entry.Objective);
                if (entry.Objective.FactionHQ != null
                    && runner.activeByFaction.TryGetValue(entry.Objective.FactionHQ, out var factionObjectives))
                    factionObjectives.Remove(entry.Objective);
                entry.Objective.Status = ObjectiveStatus.NotStarted;
                try
                {
                    entry.Objective.Cleanup();
                }
                catch (Exception cleanupError)
                {
                    Warn($"cleanup for objective '{name}'", cleanupError);
                }
                continue;
            }
            finally
            {
                current.AcknowledgedDialogue = null;
            }

            running++;
            try
            {
                entry.Progress.Apply(entry.Objective);
            }
            catch (Exception ex)
            {
                Warn($"progress for objective '{name}'; using its initial progress", ex);
            }
        }

        foreach (var key in current.Buildings.Except(current.AppliedBuildings))
            Log.LogWarning($"Sidecar {(key.Map ? "map" : "mission")} building '{key.Name}' could not be restored.");

        current.RestoredRunner = runner;
        current.SkipInitialUpdate = true;
        Log.LogInfo($"Restored sidecar v{current.State.Version} for '{current.Mission.Name}': " +
            $"{complete} complete objectives, {running} running objectives, " +
            $"{current.ResolvedTargets.Count} destroyed targets resolved, {current.AppliedBuildings.Count} buildings disabled.");
    }

    [HarmonyPatch(typeof(DialogueBoxObjective), nameof(DialogueBoxObjective.OnStart))]
    private static class DialoguePatch
    {
        private static bool Prefix(DialogueBoxObjective __instance)
        {
            if (session?.AcknowledgedDialogue != __instance)
                return true;
            try
            {
                ObjectiveProgress.AcknowledgeDialogue(__instance);
                return false;
            }
            catch (Exception ex)
            {
                Warn("dialogue acknowledgement; reopening the dialogue", ex);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(MissionRunner), nameof(MissionRunner.Update))]
    private static class InitialUpdatePatch
    {
        private static bool Prefix(MissionRunner __instance)
        {
            var current = session;
            if (current == null || !current.SkipInitialUpdate || current.RestoredRunner != __instance)
                return true;

            // StartMission ticks once before it attaches the player to the saved aircraft.
            current.SkipInitialUpdate = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(Spawner), "AfterSpawn")]
    private static class SpawnedBuildingPatch
    {
        private static void Postfix(SavedUnit savedUnit, Unit spawnedUnit)
        {
            var current = session;
            if (current == null || !current.SpawningStartingUnits || !(spawnedUnit is Building building) || building == null)
                return;
            try
            {
                var key = (false, savedUnit.UniqueName);
                if (current.Buildings.Contains(key))
                    ApplyBuilding(current, key, building);
            }
            catch (Exception ex)
            {
                Warn($"building '{savedUnit?.UniqueName}'", ex);
            }
        }
    }

    private static void ApplyBuilding(RestoreSession current, (bool Map, string Name) key, Building building)
    {
        buildingRestoreDepth++;
        try
        {
            if (!building.disabled)
            {
                if (HasNativeRepair(building))
                {
                    var critical = AccessTools.Field(typeof(UnitPart), "criticalPart");
                    var parts = building.partLookup;
                    var part = parts.FirstOrDefault(p => p != null && (bool)critical.GetValue(p))
                        ?? parts.FirstOrDefault(p => p != null);
                    if (part != null)
                        part.hitPoints = 0f;
                    building.Building_OnPartDamage(default);
                }
                building.Networkdisabled = true;
                // It fell before the save was made. Without this it would fall again in front of the player.
                // A repair turns all of these back on.
                foreach (var renderer in building.GetComponentsInChildren<MeshRenderer>())
                    renderer.enabled = false;
                foreach (var collider in building.GetComponentsInChildren<Collider>())
                    collider.enabled = false;
            }
            current.AppliedBuildings.Add(key);
        }
        catch (Exception ex)
        {
            Warn($"building '{key.Name}'", ex);
        }
        finally
        {
            buildingRestoreDepth--;
        }
    }

    private static bool HasNativeRepair(Building building) =>
        (float)AccessTools.Field(typeof(Building), "repairTime").GetValue(building) < 999999f;

    [HarmonyPatch(typeof(Unit), nameof(Unit.ReportKilled), new[] { typeof(KillCause) })]
    private static class KillRewardPatch
    {
        // Disable callbacks can synchronously collapse another building and report its loss.
        private static bool Prefix() => buildingRestoreDepth == 0;
    }

    [HarmonyPatch(typeof(Building), "Collapse")]
    private static class KeepMapBuildingPatch
    {
        private static bool Prefix(Building __instance, ref UniTask __result)
        {
            if (buildingRestoreDepth == 0)
                return true;
            try
            {
                if (!__instance.BuiltIn || HasNativeRepair(__instance))
                    return true;

                // Vanilla collapse ends by deleting nonrepairable structures. Keep the named map object.
                foreach (var renderer in __instance.GetComponentsInChildren<Renderer>())
                    renderer.enabled = false;
                foreach (var collider in __instance.GetComponentsInChildren<Collider>())
                    collider.enabled = false;
                __result = UniTask.CompletedTask;
                return false;
            }
            catch (Exception ex)
            {
                Warn("map building collapse", ex);
                return true;
            }
        }
    }
}
