using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using BepInEx.Logging;
using NuclearOption.SavedMission;
using NuclearOption.SavedMission.Outcomes;

namespace MissionSaveState;

internal sealed class Snapshot
{
    private readonly ManualLogSource log;
    private readonly Mission original;
    private readonly Mission copy;
    private readonly Dictionary<string, SavedUnit> templates = new Dictionary<string, SavedUnit>(StringComparer.Ordinal);
    private readonly HashSet<string> reservedNames = new HashSet<string>(StringComparer.Ordinal);
    private readonly HashSet<string> staticNames = new HashSet<string>(StringComparer.Ordinal);
    private readonly HashSet<string> spawnedNames = new HashSet<string>(StringComparer.Ordinal);
    private readonly HashSet<string> capturedNames = new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<PersistentID, string> targetNames = new Dictionary<PersistentID, string>();
    private readonly Dictionary<string, Unit> armedUnits = new Dictionary<string, Unit>(StringComparer.Ordinal);
    private readonly List<(SavedMissile Saved, PersistentID Target)> missiles = new List<(SavedMissile, PersistentID)>();
    private readonly Dictionary<string, int> destroyedCounts = new Dictionary<string, int>();
    private int skipped;
    private int stockRecords;

    public Snapshot(ManualLogSource log, Mission original)
    {
        this.log = log;
        this.original = original;
        copy = Clone(original);
        if (original.ObjectiveGraphLayout != null)
            copy.ObjectiveGraphLayout = Clone(original.ObjectiveGraphLayout);
    }

    internal PreparedSave Prepare(Stopwatch timer)
    {
        string saveName = NewSaveName();
        copy.Name = saveName;
        copy.LoadKey = null;

        var sourceUnits = new List<SavedUnit>();
        var copiedUnits = new List<SavedUnit>();
        MissionManager.GetAllSavedUnitsNonAlloc(original, sourceUnits, includeBuiltIn: false);
        MissionManager.GetAllSavedUnitsNonAlloc(copy, copiedUnits, includeBuiltIn: false);
        var spawnOutcomes = copy.outcomes.OfType<SpawnUnitSavedOutcome>().ToArray();
        var scriptedNames = new HashSet<string>(spawnOutcomes.SelectMany(outcome => outcome.UnitsToSpawn), StringComparer.Ordinal);
        reservedNames.UnionWith(scriptedNames);
        reservedNames.UnionWith(NamedUnits.Registry.Keys);

        foreach (var saved in copiedUnits)
        {
            if (saved == null || string.IsNullOrEmpty(saved.UniqueName))
                continue;

            reservedNames.Add(saved.UniqueName);
            if (IsMobile(saved))
                templates[saved.UniqueName] = saved;
            else
                staticNames.Add(saved.UniqueName);
        }

        copy.aircraft.Clear();
        copy.vehicles.Clear();
        copy.ships.Clear();
        copy.pilots.Clear();
        copy.missiles.Clear();

        GameManager.GetLocalAircraft(out var localAircraft);
        var liveUnits = new HashSet<Unit>(UnitRegistry.allUnits);
        reservedNames.UnionWith(UnitRegistry.allUnits.Select(SourceName));
        foreach (var unit in UnitRegistry.allUnits)
            CaptureUnit(unit, localAircraft);

        // The live registry drops disabled units. The persistent registry keeps their records.
        foreach (var record in UnitRegistry.persistentUnitLookup.Values)
        {
            var unit = record.unit;
            if (unit is null || liveUnits.Contains(unit) || !IsMobile(unit))
                continue;

            try
            {
                MarkSpawned(unit);
                SkipUnavailableUnit(unit, "absent from the live registry");
            }
            catch (Exception ex)
            {
                Skip($"unit ID {record.id}", ex.ToString());
            }
        }

        int aircraft = copy.aircraft.Count;
        int vehicles = copy.vehicles.Count;
        int ships = copy.ships.Count;
        int pilots = copy.pilots.Count;
        int missileCount = copy.missiles.Count;

        int pending = 0;
        foreach (var source in sourceUnits)
        {
            if (!IsMobile(source) || string.IsNullOrEmpty(source.UniqueName))
                continue;

            string name = source.UniqueName;
            // HasSpawned is set by SpawnUnitOutcome even after Unity destroys the live object.
            if (source.HasSpawned || !ReferenceEquals(source.Unit, null))
            {
                if (spawnedNames.Add(name))
                    Skip(name, "previously spawned and missing from the live unit registry");
            }
            else if (scriptedNames.Contains(name) && !spawnedNames.Contains(name))
            {
                if (!templates.TryGetValue(name, out var saved) || saved.GetType() != source.GetType())
                {
                    Skip(name, "pending unit has no matching copied entry");
                    continue;
                }

                AddUnit(saved);
                pending++;
            }
        }

        int removed = 0;
        foreach (var outcome in spawnOutcomes)
            removed += outcome.UnitsToSpawn.RemoveAll(spawnedNames.Contains);

        foreach (var missile in missiles)
        {
            if (targetNames.TryGetValue(missile.Target, out var target))
                missile.Saved.targetUnitName = target;
            else
                log.LogWarning($"Missile '{missile.Saved.UniqueName}' target {missile.Target} was unavailable in the snapshot.");
        }

        var (updatedAirbases, newAirbaseOverrides) = CaptureAirbases();
        int factions = CaptureFactions();
        copy.environment.timeOfDay = NetworkSceneSingleton<LevelInfo>.i.timeOfDay;

        var state = SaveState.Capture(original, saveName, sourceUnits, log);
        state.CameraView = CameraViewProgress.Capture(log);
        string NameOf(Unit unit) => targetNames.TryGetValue(unit.persistentID, out var savedName) ? savedName : unit.UniqueName;
        CampaignProgress.Try(log, "capture cockpit settings", () => state.Cockpit = CockpitProgress.Capture(NameOf, log));
        CampaignProgress.Try(log, "capture known units", () => state.Tracking = TrackingProgress.Capture(NameOf, log));
        try
        {
            state.Campaign = CampaignProgress.Capture(armedUnits, log);
        }
        catch (Exception ex)
        {
            log.LogWarning($"Sidecar skipped campaign data: {ex.Message}");
        }
        CampaignProgress.Try(log, "capture surviving unit state", () => state.Continuity = UnitContinuity.Capture(armedUnits, log));
        CampaignProgress.Try(log, "capture hangar occupancy", () => state.Hangars = HangarProgress.Capture(armedUnits, log));
        var capture = timer.Elapsed;
        string summary =
            $"Captured {aircraft} aircraft, {vehicles} vehicles, {ships} ships, {pilots} pilots, {missileCount} missiles, " +
            $"and {factions} factions with {stockRecords} live stock entries. " +
            $"Updated {updatedAirbases} existing airbases and added {newAirbaseOverrides} airbase overrides. " +
            $"Retained {pending} pending units, " +
            $"removed {removed} names from scripted spawn lists and skipped {skipped} units. " +
            $"Destroyed, dead or despawned: {DestroyedCount("aircraft")} aircraft, {DestroyedCount("vehicles")} vehicles, " +
            $"{DestroyedCount("ships")} ships, {DestroyedCount("pilots")} pilots, {DestroyedCount("missiles")} missiles.";
        // The editor's BeforeSave rebuilds references from runtime links absent in the copy.
        return SavesGroup.Instance.Prepare(saveName, copy, state, summary, timer, capture, log);
    }

    private static T Clone<T>(T source) => NewtonsoftHelper.FromJson<T>(NewtonsoftHelper.ToJson(source));

    private string NewSaveName()
    {
        string stamp = DateTime.Now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture);
        string sourceName = original.Name ?? MissionSaveLoad.UNTITLED_NAME;
        if (original.LoadKey is MissionKey key && key.Group == SavesGroup.Instance
            && SavesGroup.Instance.TryGetFilePath(key, out var path))
            sourceName = Path.GetFileNameWithoutExtension(path);
        sourceName = SavesGroup.SaveNameSuffix.Replace(sourceName, "");
        if (string.IsNullOrWhiteSpace(sourceName))
            sourceName = MissionSaveLoad.UNTITLED_NAME;
        string baseName = $"{sourceName} - save {stamp}";
        string name = baseName;
        for (int suffix = 2; ; suffix++)
        {
            MissionSaveLoad.ValidateName(ref name, allowEmpty: false);
            string folder = SavesGroup.GetFolder(name);
            if (!string.Equals(name, original.Name, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, original.LoadKey?.Key, StringComparison.OrdinalIgnoreCase)
                && !Directory.Exists(folder) && !File.Exists(folder))
                return name;

            name = $"{baseName} ({suffix})";
        }
    }

    private void CaptureUnit(Unit unit, Aircraft localAircraft)
    {
        try
        {
            if (unit is null)
            {
                Skip("<missing unit>", "null entry in the live unit registry");
                return;
            }
            if (!IsMobile(unit))
            {
                // A live static unit explicitly present in the original file can also be a target.
                string name = SourceName(unit);
                if (unit != null && IsLive(unit) && staticNames.Contains(name))
                    targetNames[unit.persistentID] = name;
                return;
            }

            string sourceName = MarkSpawned(unit);
            if (unit == null || !IsLive(unit))
            {
                SkipUnavailableUnit(unit, "not operational");
                return;
            }
            if (unit is PilotDismounted pilot && (pilot.animationState != PilotDismounted.PilotState.landing
                || pilot.transform.position.GlobalY() < 0f))
            {
                skipped++;
                return;
            }

            string key = unit.definition?.jsonKey;
            if (string.IsNullOrEmpty(key) || !Encyclopedia.Lookup.TryGetValue(key, out var definition)
                || definition.unitPrefab == null)
            {
                Skip(Describe(unit), $"unknown definition '{key}'");
                return;
            }
            if (!definition.IsAllowed(copy.missionSettings.allowEventContent))
            {
                Skip(Describe(unit), $"definition '{key}' is disabled by the mission's content settings");
                return;
            }

            var fresh = CreateSavedUnit(unit);
            SavedUnit saved = fresh;
            if (!string.IsNullOrEmpty(sourceName) && templates.TryGetValue(sourceName, out var template)
                && fresh.GetType() == template.GetType() && template.type == key && !capturedNames.Contains(sourceName))
                saved = template;

            // SavedUnit.AfterCreate writes NetworkUniqueName on the live unit. Only copy its data here.
            string nameToSave = GetUnitName(unit, sourceName, saved != fresh);
            saved.private_uniqueName = nameToSave;
            saved.type = key;
            saved.faction = unit.NetworkHQ?.faction?.factionName ?? "";
            saved.SetPosition(unit.transform, this);

            if (saved is SavedAircraft aircraft)
            {
                var live = (Aircraft)unit;
                aircraft.playerControlled = live == localAircraft;
                aircraft.fuel = live.LocalSim ? live.GetFuelLevel() : live.fuelLevel;
                aircraft.savedLoadout = SaveLoadout(live);
                aircraft.startingSpeed = CurrentSpeed(unit);
                aircraft.liveryKey = live.NetworkLiveryKey;
            }
            else if (saved is SavedMissile missile)
            {
                var live = (Missile)unit;
                missile.startingSpeed = CurrentSpeed(unit);
                missile.targetUnitName = "";
                missile.guidingUnit = "";
                if (live.targetID.IsValid)
                    missiles.Add((missile, live.targetID));
            }

            AddUnit(saved);
            capturedNames.Add(nameToSave);
            targetNames[unit.persistentID] = nameToSave;
            if (unit is Aircraft || unit is GroundVehicle || unit is Ship)
                armedUnits.Add(nameToSave, unit);
        }
        catch (Exception ex)
        {
            Skip(Describe(unit), ex.ToString());
        }
    }

    private string MarkSpawned(Unit unit)
    {
        string name = SourceName(unit);
        if (!string.IsNullOrEmpty(name) && !staticNames.Contains(name))
            spawnedNames.Add(name);
        return name;
    }

    private static string SourceName(Unit unit) => unit?.SavedUnit?.UniqueName is string name && name.Length > 0
        ? name : unit?.UniqueName;

    private static string Describe(Unit unit) => unit is null
        ? "<missing unit>" : $"{unit.GetType().Name} '{SourceName(unit)}' (ID {unit.persistentID})";

    private static bool IsLive(Unit unit) => !unit.disabled && unit.isActiveAndEnabled
        && unit.unitState != Unit.UnitState.Destroyed && unit.unitState != Unit.UnitState.Returned
        && (!(unit is PilotDismounted pilot) || pilot.animationState != PilotDismounted.PilotState.dead);

    private static bool IsMobile(Unit unit) =>
        unit is Aircraft || unit is GroundVehicle || unit is Ship || unit is PilotDismounted || unit is Missile;

    private static bool IsMobile(SavedUnit unit) =>
        unit is SavedAircraft || unit is SavedVehicle || unit is SavedShip || unit is SavedPilot || unit is SavedMissile;

    private static SavedUnit CreateSavedUnit(Unit unit)
    {
        switch (unit)
        {
            case Aircraft _: return new SavedAircraft();
            case GroundVehicle _: return new SavedVehicle { holdPosition = true };
            case Ship _: return new SavedShip { holdPosition = true };
            case PilotDismounted _: return new SavedPilot();
            case Missile _: return new SavedMissile();
            default: throw new ArgumentException($"Unsupported unit type {unit.GetType()}.");
        }
    }

    private void AddUnit(SavedUnit saved)
    {
        switch (saved)
        {
            case SavedAircraft aircraft: copy.aircraft.Add(aircraft); break;
            case SavedVehicle vehicle: copy.vehicles.Add(vehicle); break;
            case SavedShip ship: copy.ships.Add(ship); break;
            case SavedPilot pilot: copy.pilots.Add(pilot); break;
            case SavedMissile missile: copy.missiles.Add(missile); break;
        }
    }

    private string GetUnitName(Unit unit, string sourceName, bool matched)
    {
        if (!string.IsNullOrEmpty(sourceName) && !capturedNames.Contains(sourceName)
            && (matched || (!staticNames.Contains(sourceName) && !templates.ContainsKey(sourceName))))
            return sourceName;

        string prefix = $"Snapshot {unit.GetType().Name} {unit.persistentID}";
        string name = prefix;
        for (int suffix = 2; reservedNames.Contains(name) || capturedNames.Contains(name); suffix++)
            name = $"{prefix} ({suffix})";
        return name;
    }

    private static float CurrentSpeed(Unit unit) =>
        unit.LocalSim && unit.rb != null ? unit.rb.linearVelocity.magnitude : unit.speed;

    private static SavedLoadout SaveLoadout(Aircraft aircraft)
    {
        var mounts = aircraft.weaponManager.GetCurrentLoadout()?.mounts;
        if (mounts == null)
            return null;

        var saved = new SavedLoadout();
        foreach (var mount in mounts)
            saved.Selected.Add(SavedMount.FromMount(mount));
        return saved;
    }

    private (int Updated, int Added) CaptureAirbases()
    {
        int updated = 0;
        int added = 0;
        var existingNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var saved in copy.airbases)
        {
            try
            {
                existingNames.Add(saved.UniqueName);
                if (saved.TryGetAirbase(out var airbase) && airbase != null)
                {
                    saved.faction = airbase.CurrentHQ?.faction?.factionName ?? "";
                    updated++;
                }
                else
                    log.LogWarning($"Airbase '{saved.UniqueName}' has no live match. Keeping its saved faction.");
            }
            catch (Exception ex)
            {
                log.LogWarning($"Airbase '{saved?.UniqueName}' ownership skipped: {ex}");
            }
        }

        foreach (var entry in FactionRegistry.airbaseLookup)
        {
            try
            {
                var airbase = entry.Value;
                if (airbase == null)
                    continue;

                var saved = airbase.SavedAirbase;
                string name = saved?.UniqueName;
                if (string.IsNullOrEmpty(name) || existingNames.Contains(name)
                    || name.StartsWith(Airbase.ATTACHED_AIRBASE_PREFIX, StringComparison.Ordinal) || saved.IsAttached())
                    continue;

                // CreateOverride shares editor wrappers. Export only its serialized fields, without linking it.
                var airbaseOverride = SavedAirbase.CreateOverride(saved);
                airbaseOverride.SavedInMission = true;
                airbaseOverride.faction = airbase.CurrentHQ?.faction?.factionName ?? "";
                copy.airbases.Add(airbaseOverride);
                existingNames.Add(name);
                added++;
            }
            catch (Exception ex)
            {
                log.LogWarning($"Airbase '{entry.Key}' override skipped: {ex}");
            }
        }

        return (updated, added);
    }

    private int CaptureFactions()
    {
        int count = 0;
        foreach (var saved in copy.factions)
        {
            try
            {
                var hq = FactionRegistry.HqFromName(saved.factionName);
                if (hq == null)
                {
                    log.LogWarning($"Faction '{saved.factionName}' has no live HQ. Keeping its saved resources.");
                    continue;
                }

                int warheads = hq.GetWarheadStockpile();
                saved.startingBalance = hq.factionFunds;
                saved.startingWarheads = warheads;
                saved.reserveWarheads = hq.warheadsReserve;
                saved.reserveAirframes = hq.reserveAirframes;
                try
                {
                    var stock = new List<UnitCount>();
                    foreach (var entry in hq.AircraftSupply)
                        AddStockEntry(stock, saved.factionName, entry.Key, entry.Value.Count);
                    foreach (var entry in hq.VehicleSupply)
                        AddStockEntry(stock, saved.factionName, entry.Key, entry.Value.Count);
                    saved.supplies = stock;
                    stockRecords += stock.Count;
                }
                catch (Exception ex)
                {
                    log.LogWarning($"Faction '{saved.factionName}' stock skipped: {ex.Message}");
                }
                count++;
            }
            catch (Exception ex)
            {
                log.LogWarning($"Faction '{saved.factionName}' resources skipped: {ex}");
            }
        }
        return count;
    }

    private void AddStockEntry(List<UnitCount> stock, string faction, UnitDefinition definition, int count)
    {
        CampaignProgress.Try(log, $"capture stock for '{faction}'", () =>
        {
            if (definition == null || string.IsNullOrEmpty(definition.jsonKey))
                throw new InvalidOperationException("The stock entry has no unit definition.");
            stock.Add(new UnitCount(definition.jsonKey, count));
        });
    }

    private void Skip(string label, string reason)
    {
        skipped++;
        log.LogWarning($"Skipped {label}: {reason}");
    }

    private void SkipUnavailableUnit(Unit unit, string reason)
    {
        if (unit == null || unit.unitState == Unit.UnitState.Destroyed
            || (unit is PilotDismounted pilot && pilot.animationState == PilotDismounted.PilotState.dead))
        {
            // Unity-destroyed objects still retain their managed type.
            string category = unit switch
            {
                Aircraft _ => "aircraft",
                GroundVehicle _ => "vehicles",
                Ship _ => "ships",
                PilotDismounted _ => "pilots",
                Missile _ => "missiles",
                _ => throw new ArgumentException("Expected a mobile unit.")
            };
            destroyedCounts[category] = DestroyedCount(category) + 1;
            skipped++;
        }
        else if (unit.unitState == Unit.UnitState.Returned)
        {
            skipped++;
        }
        else
        {
            Skip(Describe(unit), $"{reason} (state {unit.unitState}, disabled={unit.disabled})");
        }
    }

    private int DestroyedCount(string category) => destroyedCounts.TryGetValue(category, out int count) ? count : 0;
}
