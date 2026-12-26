using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using NuclearOption.SavedMission;
using NuclearOption.SavedMission.Outcomes;

namespace MissionSaveState;

internal sealed class SaveState
{
    internal const int SupportedVersion = 5;
    internal const string FileName = "savestate.json";
    private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
    {
        ContractResolver = new DefaultContractResolver
        {
            NamingStrategy = new CamelCaseNamingStrategy { ProcessDictionaryKeys = false }
        },
        TypeNameHandling = TypeNameHandling.None,
        Converters = { new StringEnumConverter() }
    };

    public int Version { get; set; }
    public string MissionName { get; set; }
    public DateTime? SavedAtUtc { get; set; }
    public HashSet<string> DestroyedUnits { get; set; } = new HashSet<string>(StringComparer.Ordinal);
    public List<DestroyedBuilding> DestroyedBuildings { get; set; } = new List<DestroyedBuilding>();
    public Dictionary<string, ObjectiveProgress> Objectives { get; set; } =
        new Dictionary<string, ObjectiveProgress>(StringComparer.Ordinal);
    public HashSet<string> SpawnedStatics { get; set; } = new HashSet<string>(StringComparer.Ordinal);
    public CampaignProgress Campaign { get; set; }
    public UnitContinuity Continuity { get; set; }
    public List<HangarProgress> Hangars { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public CameraViewProgress CameraView { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public CockpitProgress Cockpit { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public TrackingProgress Tracking { get; set; }
    [JsonIgnore] internal bool HangarRestoreStarted;
    [JsonIgnore] internal int HangarLinksRestored;

    internal sealed class DestroyedBuilding
    {
        public string Name { get; set; }
        public bool Map { get; set; }
    }

    internal static string BuildingName(Building building) =>
        building.BuiltIn && !string.IsNullOrEmpty(building.MapUniqueName)
            ? building.MapUniqueName : UnitName(building);

    private static string UnitName(Unit unit) => !string.IsNullOrEmpty(unit.SavedUnit?.UniqueName)
        ? unit.SavedUnit.UniqueName : unit.UniqueName;

    internal static SaveState Capture(Mission mission, string saveName, List<SavedUnit> sourceUnits, ManualLogSource log)
    {
        var state = new SaveState { Version = SupportedVersion, MissionName = saveName, SavedAtUtc = DateTime.UtcNow };
        var active = MissionManager.Runner.ActiveObjectives;
        foreach (var objective in mission.RuntimeObjectives.AllObjectives)
        {
            string name = objective.SavedObjective.UniqueName;
            var progress = new ObjectiveProgress
            {
                Status = objective.Status,
                Type = objective.SavedObjective.ObjectiveTypeEnum,
                ActiveIndex = active.IndexOf(objective)
            };
            state.Objectives[name] = progress;
            if (objective.Status != ObjectiveStatus.Running)
                continue;

            try
            {
                ObjectiveProgress.Capture(objective, progress);
            }
            catch (Exception ex)
            {
                log.LogWarning($"Sidecar saved status only for objective '{name}': {ex.Message}");
            }
        }

        var previous = RestorePatches.StateFor(mission);
        if (previous != null)
            state.DestroyedUnits.UnionWith(previous.DestroyedUnits);

        var liveNames = new HashSet<string>(StringComparer.Ordinal);
        var buildingKeys = new HashSet<(bool Map, string Name)>();
        // Include previously disabled units and map objects that may have left allUnits.
        var persistentUnits = new HashSet<Unit>(UnitRegistry.persistentUnitLookup.Values.Select(record => record.unit));
        foreach (var unit in persistentUnits.Concat(NamedUnits.Registry.Values).Distinct())
        {
            if (ReferenceEquals(unit, null))
                continue;

            try
            {
                string name = UnitName(unit);
                bool confirmedDestroyed = unit.unitState == Unit.UnitState.Destroyed
                    || (unit == null && persistentUnits.Contains(unit));
                if (!string.IsNullOrEmpty(name))
                {
                    if (confirmedDestroyed)
                        state.DestroyedUnits.Add(name);
                    else if (unit != null)
                        liveNames.Add(name);
                }
                if (unit is Building building && (confirmedDestroyed || building.disabled))
                {
                    string buildingName = BuildingName(building);
                    var key = (building.BuiltIn, buildingName);
                    if (!string.IsNullOrEmpty(buildingName) && buildingKeys.Add(key))
                        state.DestroyedBuildings.Add(new DestroyedBuilding { Name = buildingName, Map = building.BuiltIn });
                }
            }
            catch (Exception ex)
            {
                log.LogWarning($"Sidecar skipped unit ID {unit.persistentID}: {ex.Message}");
            }
        }
        state.DestroyedUnits.ExceptWith(liveNames);

        var scriptedNames = new HashSet<string>(mission.outcomes.OfType<SpawnUnitSavedOutcome>()
            .SelectMany(outcome => outcome.UnitsToSpawn), StringComparer.Ordinal);
        foreach (var saved in sourceUnits)
        {
            if (!(saved is SavedBuilding || saved is SavedScenery || saved is SavedContainer)
                || !scriptedNames.Contains(saved.UniqueName))
                continue;
            var unit = saved.Unit;
            if (!ReferenceEquals(unit, null) && !unit.BuiltIn && (unit != null || saved is SavedBuilding))
                state.SpawnedStatics.Add(saved.UniqueName);
        }
        return state;
    }

    internal string Serialize() => JsonConvert.SerializeObject(this, Formatting.Indented, Settings);

    internal string WriteSummary()
    {
        return $"Wrote sidecar v{Version} for '{MissionName}': {Objectives.Count} objectives, " +
                $"{DestroyedUnits.Count} confirmed destroyed units, {DestroyedBuildings.Count} destroyed buildings, " +
                $"{Campaign?.Factions?.Count ?? 0} faction records, {(Campaign?.Escalation.HasValue == true ? 1 : 0)} escalation values, " +
                $"{Campaign?.Factories?.Count ?? 0} factory timers, " +
                $"{Campaign?.Ammo?.Count ?? 0} armed units, {(Campaign?.Player == null ? 0 : 1)} player ledgers, " +
                $"{(Campaign?.ElapsedSeconds.HasValue == true ? 1 : 0)} mission clocks, " +
                $"{Continuity?.Damage?.Count ?? 0} damaged units, {Continuity?.Landed?.Count ?? 0} parked aircraft, " +
                $"{Continuity?.Orders?.Count ?? 0} surface orders, {Hangars?.Count(bay => bay.Aircraft != null) ?? 0} hangar links, " +
                $"{Hangars?.Count(bay => bay.Aircraft == null) ?? 0} empty hangar door cycles, " +
                $"{Continuity?.Detached?.Values.Sum(unit => unit.Parts.Count) ?? 0} detached part roots.";
    }

    internal static SaveState Read(Mission mission, ManualLogSource log)
    {
        if (!mission.LoadKey.HasValue)
            return null;
        var key = mission.LoadKey.Value;
        string path;
        string sidecarName = mission.Name;
        if (key.Group == SavesGroup.Instance && SavesGroup.Instance.TryGetFilePath(key, out var missionPath))
        {
            path = Path.Combine(Path.GetDirectoryName(missionPath), FileName);
            // The move can add a suffix to the folder while preserving the original mission and sidecar.
            sidecarName = Path.GetFileNameWithoutExtension(missionPath);
        }
        else if (key.Group == MissionGroup.User)
        {
            path = Path.Combine(MissionGroup.UserGroup.GetFolder(key.Key), FileName);
        }
        else
        {
            return null;
        }
        if (!File.Exists(path))
            return null;

        // Check the header first so future versions can change the payload layout.
        var json = JObject.Parse(File.ReadAllText(path));
        var versionField = json["version"];
        long? version = versionField?.Type == JTokenType.Integer ? (long?)versionField : null;
        if (version == null || version < 1 || version > SupportedVersion)
        {
            log.LogWarning($"Ignoring sidecar for '{mission.Name}': unsupported version {versionField?.ToString() ?? "<missing>"}.");
            return null;
        }
        if (!string.Equals((string)json["missionName"], sidecarName, StringComparison.Ordinal))
        {
            log.LogWarning($"Ignoring sidecar for '{mission.Name}': missionName does not match.");
            return null;
        }
        // Keep malformed optional sections away from the stage-2 contract.
        var campaign = json["campaign"];
        var continuity = json["continuity"];
        var hangars = json["hangars"];
        var cameraView = json["cameraView"];
        json.Remove("campaign");
        json.Remove("continuity");
        json.Remove("hangars");
        json.Remove("cameraView");
        var cockpit = json["cockpit"];
        var tracking = json["tracking"];
        json.Remove("cockpit");
        json.Remove("tracking");
        var state = json.ToObject<SaveState>(JsonSerializer.Create(Settings));
        if (!(json["objectives"] is JObject) || !(json["destroyedUnits"] is JArray)
            || !(json["destroyedBuildings"] is JArray) || !(json["spawnedStatics"] is JArray)
            || state.Objectives == null || state.DestroyedUnits == null || state.DestroyedBuildings == null
            || state.SpawnedStatics == null
            || !state.Objectives.TryGetValue(MissionObjectivesFactory.MissionStartName, out var start)
            || start == null || !Enum.IsDefined(typeof(ObjectiveStatus), start.Status))
            throw new InvalidDataException("The sidecar is missing restore data or a valid Mission Start.");

        if (version >= 2)
            state.Campaign = ReadOptional<CampaignProgress>(campaign, "campaign", log);
        if (version >= 3)
            state.Continuity = ReadOptional<UnitContinuity>(continuity, "unit continuity", log);
        if (version >= 4)
            state.Hangars = ReadOptional<List<HangarProgress>>(hangars, "hangar occupancy", log);
        state.CameraView = ReadOptional<CameraViewProgress>(cameraView, "camera view", log);
        state.Cockpit = ReadOptional<CockpitProgress>(cockpit, "cockpit", log);
        state.Tracking = ReadOptional<TrackingProgress>(tracking, "known units", log);
        log.LogInfo($"Found sidecar v{version} for '{mission.Name}'.");
        return state;
    }

    private static T ReadOptional<T>(JToken token, string section, ManualLogSource log) where T : class
    {
        if (token == null || token.Type == JTokenType.Null)
            return null;
        try
        {
            var serializer = JsonSerializer.Create(Settings);
            serializer.Error += (_, args) =>
            {
                log.LogWarning($"Sidecar skipped {section} field '{args.ErrorContext.Path}': {args.ErrorContext.Error.Message}");
                args.ErrorContext.Handled = true;
            };
            return token.ToObject<T>(serializer);
        }
        catch (Exception ex)
        {
            log.LogWarning($"Sidecar skipped optional {section} data: {ex.Message}");
            return null;
        }
    }
}
