using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using NuclearOption.SavedMission;
using UnityEngine;

namespace MissionSaveState;

internal sealed class HangarProgress
{
    private static readonly ConditionalWeakTable<Aircraft, Hangar> HostedLinks =
        new ConditionalWeakTable<Aircraft, Hangar>();

    public string Owner { get; set; }
    public bool Map { get; set; }
    public string OwnerDefinition { get; set; }
    public int Index { get; set; }
    public string BayName { get; set; }
    public string Aircraft { get; set; }
    public string AircraftDefinition { get; set; }
    public float OpenAmount { get; set; }
    public bool Opening { get; set; }

    private string Label => $"{Owner} / {BayName ?? "root"} [{Index}]";

    internal static List<HangarProgress> Capture(Dictionary<string, Unit> units, ManualLogSource log)
    {
        var captured = units.Where(entry => entry.Value is Aircraft)
            .ToDictionary(entry => (Aircraft)entry.Value, entry => entry.Key);
        var names = units.ToDictionary(entry => entry.Value, entry => entry.Key);
        var bays = new HashSet<Hangar>();
        foreach (var airbase in FactionRegistry.airbaseLookup.Values)
        {
            if (airbase != null)
                bays.UnionWith(airbase.hangars);
        }
        foreach (var aircraft in captured.Keys)
        {
            CampaignProgress.Try(log, $"find hangar for '{captured[aircraft]}'", () =>
            {
                if (aircraft.NetworkspawningHangar != null)
                    bays.Add(aircraft.NetworkspawningHangar);
                else if (HostedLinks.TryGetValue(aircraft, out var bay))
                    bays.Add(bay);
            });
        }

        var records = new List<HangarProgress>();
        foreach (var bay in bays)
        {
            if (bay == null)
                continue;
            CampaignProgress.Try(log, $"capture hangar '{bay.name}'", () =>
            {
                // The game leaves spawnedObject set even after a completed door cycle.
                if (bay.Networkavailable || !bay.IsFunctional())
                    return;
                var owner = bay.attachedUnit;
                string ownerName = owner.BuiltIn ? owner.MapUniqueName
                    : names.TryGetValue(owner, out string savedName) ? savedName : owner.SavedUnit?.UniqueName ?? owner.UniqueName;
                int index = Array.IndexOf(OwnedHangars(owner), bay);
                if (string.IsNullOrEmpty(ownerName) || index < 0)
                    throw new InvalidOperationException("The bay has no stable owner name or component index.");

                var doors = bay.NetworkdoorState;
                var record = new HangarProgress
                {
                    Owner = ownerName, Map = owner.BuiltIn, OwnerDefinition = owner.definition.jsonKey,
                    Index = index, BayName = NameInOwner(bay), OpenAmount = doors.openAmount, Opening = doors.opening
                };
                var spawned = Occupant(bay);
                var aircraft = spawned == null ? null : spawned.GetComponent<Aircraft>();
                if (aircraft != null && !aircraft.disabled && aircraft.unitState != Unit.UnitState.Destroyed
                    && !FastMath.OutOfRange(aircraft.transform.position, bay.GetSpawnTransform().position, Radius(bay, aircraft)))
                {
                    bool linked = aircraft.NetworkspawningHangar == bay
                        || (HostedLinks.TryGetValue(aircraft, out var hosted) && hosted == bay);
                    if (linked && captured.TryGetValue(aircraft, out var name))
                    {
                        record.Aircraft = name;
                        record.AircraftDefinition = aircraft.definition.jsonKey;
                    }
                    else
                    {
                        log.LogWarning($"Sidecar captured only the doors of hangar '{record.Label}' because its occupant is unavailable in the snapshot.");
                    }
                }
                records.Add(record);
            });
        }
        return records;
    }

    internal static void RestoreStartup(SaveState state, Mission mission, ManualLogSource log)
    {
        if (state?.Hangars == null || state.HangarRestoreStarted || !MissionManager.IsRunning)
            return;
        state.HangarRestoreStarted = true;
        foreach (var record in state.Hangars)
        {
            CampaignProgress.Try(log, $"restore hangar '{record?.Label}'", () =>
            {
                if (record == null)
                    throw new InvalidOperationException("The hangar record is missing.");
                record.Resume(state, mission, log).Forget();
            });
        }
    }

    private async UniTask Resume(SaveState state, Mission mission, ManualLogSource log)
    {
        Hangar bay = null;
        Aircraft linked = null;
        bool reserved = false;
        try
        {
            bay = Resolve();
            if (!bay.Networkavailable || Occupant(bay) != null)
                throw new InvalidOperationException("The live bay is already in use.");
            if (!CampaignProgress.IsFinite(OpenAmount))
                throw new InvalidOperationException("The saved door position is invalid.");

            var aircraft = FindAircraft();
            bool waitingForPlayer = !string.IsNullOrEmpty(Aircraft) && aircraft == null
                && mission.aircraft.Any(saved => saved.UniqueName == Aircraft && saved.playerControlled
                    && saved.type == AircraftDefinition);
            if (!string.IsNullOrEmpty(Aircraft) && aircraft == null && !waitingForPlayer)
                throw new InvalidOperationException($"No matching aircraft '{Aircraft}' spawned.");

            bool spawnAfterOpening = (bool)Field("waitForOpenBeforeSpawn").GetValue(bay);
            bay.Networkavailable = false;
            reserved = true;
            SetDoorPosition(bay);

            if (aircraft != null)
                Link(bay, aircraft, state, log, ref linked);

            // Land bays stay open as aircraft taxi out. A carrier using the queued-spawn path
            // closes its elevator doors after the aircraft is already on deck.
            bool occupied = aircraft != null || waitingForPlayer;
            bool openUntilClear = !spawnAfterOpening && occupied;
            if (openUntilClear || (!occupied && Opening && OpenAmount < 1f))
            {
                await Run(bay, "OpenDoors");
            }
            if (!openUntilClear && StillRestoring(bay, state, mission))
                await Run(bay, "CloseDoors");

            if (waitingForPlayer && StillRestoring(bay, state, mission))
            {
                var deadline = Time.realtimeSinceStartup + 60f;
                while ((aircraft = FindAircraft()) == null && Time.realtimeSinceStartup < deadline
                    && StillRestoring(bay, state, mission) && bay.IsFunctional())
                    await UniTask.Yield();
                if (!StillRestoring(bay, state, mission))
                    return;
                if (aircraft != null && bay.IsFunctional())
                    Link(bay, aircraft, state, log, ref linked);
                else
                    log.LogWarning($"Sidecar hangar '{Label}' could not link the pending aircraft '{Aircraft}'.");
            }

            if (linked != null && StillRestoring(bay, state, mission))
                await Run(bay, "WaitForUnitToLeave", Radius(bay, linked), bay.destroyCancellationToken);
            if (openUntilClear && StillRestoring(bay, state, mission))
                await Run(bay, "CloseDoors");
        }
        catch (Exception ex)
        {
            log.LogWarning($"Sidecar could not restore hangar '{Label}' for '{Aircraft ?? "<empty>"}': {ex.GetBaseException().Message}");
        }
        finally
        {
            if (reserved && StillRestoring(bay, state, mission))
            {
                CampaignProgress.Try(log, $"release restored hangar '{Label}'", () =>
                {
                    try
                    {
                        Field("spawnedObject").SetValue(bay, null);
                        if (linked != null)
                        {
                            HostedLinks.Remove(linked);
                            if (linked.NetworkspawningHangar == bay)
                                linked.NetworkspawningHangar = null;
                        }
                    }
                    finally
                    {
                        bay.Networkavailable = true;
                        AccessTools.DeclaredMethod(typeof(Hangar), "RpcHangarAvailable").Invoke(bay, null);
                    }
                });
            }
        }
    }

    private static bool StillRestoring(Hangar bay, SaveState state, Mission mission) =>
        bay != null && bay.IsServer && ReferenceEquals(MissionManager.CurrentMission, mission)
        && ReferenceEquals(RestorePatches.StateFor(mission), state);

    private Hangar Resolve()
    {
        if (string.IsNullOrEmpty(Owner) || !UnitRegistry.customIDLookup.TryGetValue(Owner, out var owner)
            || owner == null || owner.BuiltIn != Map || owner.disabled || owner.unitState == Unit.UnitState.Destroyed
            || (Map && owner.MapUniqueName != Owner))
            throw new InvalidOperationException("The attached building or ship is missing or disabled.");
        UnitContinuity.RequireDefinition(OwnerDefinition, owner);
        var bays = OwnedHangars(owner);
        if (Index < 0 || Index >= bays.Length || NameInOwner(bays[Index]) != BayName)
            throw new InvalidOperationException("The saved bay no longer matches the attached unit.");
        var bay = bays[Index];
        if (!bay.IsServer || !bay.isActiveAndEnabled || !bay.IsFunctional() || bay.GetSpawnTransform() == null)
            throw new InvalidOperationException("The matching bay is disabled or uninitialized.");
        return bay;
    }

    private Aircraft FindAircraft()
    {
        if (string.IsNullOrEmpty(Aircraft) || !UnitRegistry.customIDLookup.TryGetValue(Aircraft, out var unit)
            || !(unit is Aircraft aircraft) || aircraft == null)
            return null;
        UnitContinuity.RequireDefinition(AircraftDefinition, aircraft);
        if (aircraft.disabled || aircraft.unitState == Unit.UnitState.Destroyed)
            return null;
        return aircraft;
    }

    private void Link(Hangar bay, Aircraft aircraft, SaveState state, ManualLogSource log, ref Aircraft linked)
    {
        if (aircraft.NetworkspawningHangar != null || HostedLinks.TryGetValue(aircraft, out _))
            throw new InvalidOperationException($"Aircraft '{Aircraft}' is already linked to a bay.");
        linked = aircraft;
        Field("spawnedObject").SetValue(bay, aircraft.gameObject);
        if (GameManager.gameState == GameState.SinglePlayer)
            aircraft.NetworkspawningHangar = bay;
        else
            HostedLinks.Add(aircraft, bay);
        state.HangarLinksRestored++;
        log.LogInfo($"Restored sidecar v{state.Version} hangar link for '{Aircraft}' at '{Label}'.");
    }

    private void SetDoorPosition(Hangar bay)
    {
        float amount = Mathf.Clamp01(OpenAmount);
        bay.NetworkdoorState = new Hangar.DoorState { openAmount = amount };
        foreach (var door in (HangarDoor[])Field("doors").GetValue(bay))
            door.Move(amount);
    }

    private static Hangar[] OwnedHangars(Unit owner) =>
        owner.GetComponentsInChildren<Hangar>(true).Where(bay => bay.attachedUnit == owner).ToArray();

    private static string NameInOwner(Hangar bay) => bay.transform == bay.attachedUnit.transform ? null : bay.name;

    private static GameObject Occupant(Hangar bay) => (GameObject)Field("spawnedObject").GetValue(bay);

    private static float Radius(Hangar bay, Aircraft aircraft) => Mathf.Max(
        aircraft.definition.length, aircraft.definition.width, aircraft.definition.height,
        (float)Field("clearDistance").GetValue(bay));

    private static System.Reflection.FieldInfo Field(string name) => AccessTools.DeclaredField(typeof(Hangar), name);

    private static UniTask Run(Hangar bay, string method, params object[] args) =>
        (UniTask)AccessTools.DeclaredMethod(typeof(Hangar), method).Invoke(bay, args);
}
