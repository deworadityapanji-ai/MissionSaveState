using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MissionSaveState;

/// <summary>
/// How an aircraft was moving and what its AI pilot was busy with. The mission file only has a speed, so the game
/// starts every aircraft along its nose with its engines at a fixed setting, wheels up in the air, and an AI pilot
/// that was taking off or landing starts over with something else.
/// </summary>
internal sealed class FlightProgress
{
    public string Definition { get; set; }
    public bool? Airborne { get; set; }
    public GlobalPosition? Velocity { get; set; }
    public GlobalPosition? AngularVelocity { get; set; }
    public Dictionary<string, Dictionary<string, float>> Engines { get; set; }
    // The stick, and what the flight computer has worked out so far. From zero it overshoots, and a flying wing tumbles.
    public GlobalPosition? Stick { get; set; }
    public GlobalPosition? SmoothedStick { get; set; }
    public Dictionary<string, float> FlightComputer { get; set; }
    // The rest is for AI pilots. The player's own controls are part of the cockpit settings.
    public bool? Gear { get; set; }
    public float? Throttle { get; set; }
    public float? CustomAxis { get; set; }
    public GlobalPosition? Destination { get; set; }
    public float? Height { get; set; }
    public float? AimEffort { get; set; }
    public bool? FollowTerrain { get; set; }
    public PilotTask? Task { get; set; }
    public string Airbase { get; set; }
    public byte? Runway { get; set; }
    public bool? Reverse { get; set; }
    public int? LandingPhase { get; set; }

    private static readonly string[] ComputerFields =
        { "pPrev", "i", "pitchAdjuster", "rollTrim", "limitFactorSmoothed", "remapFactor", "targetPitchAngVel", "pitchAngVel", "lockFactor" };

    private static readonly System.Reflection.FieldInfo DestinationField = AccessTools.Field(typeof(PilotBaseState), "destination");

    internal enum PilotTask { Takeoff, Landing, HeloTakeoff, HeloLanding }

    // What the game itself sets when an aircraft spawns in the air, plus the propeller pitch it leaves flat.
    private static readonly Dictionary<Type, string[]> EngineFields = new Dictionary<Type, string[]>
    {
        [typeof(Turbofan)] = new[] { "currentRPM" },
        [typeof(Turbojet)] = new[] { "rpm" },
        [typeof(TurbineEngine)] = new[] { "currentRPM", "currentPower", "startedAmount" },
        [typeof(ConstantSpeedProp)] = new[] { "RPM", "angularVelocity", "PropPitch", "averageAoA" },
        [typeof(PropFan)] = new[] { "currentRPM" },
        [typeof(DuctedFan)] = new[] { "rpm" },
        [typeof(RotorShaft)] = new[] { "angularSpeed" }
    };

    internal static FlightProgress Capture(Aircraft aircraft, ManualLogSource log)
    {
        if (!aircraft.LocalSim || aircraft.rb == null || aircraft.pilots.Length == 0)
            return null;
        var result = new FlightProgress
        {
            Definition = aircraft.definition.jsonKey,
            Airborne = aircraft.radarAlt > aircraft.definition.spawnOffset.y + 1f,
            Velocity = new GlobalPosition(aircraft.rb.linearVelocity),
            AngularVelocity = new GlobalPosition(aircraft.rb.angularVelocity)
        };
        CampaignProgress.Try(log, $"capture engines of '{aircraft.UniqueName}'", () => result.Engines = CaptureEngines(aircraft));
        var inputs = aircraft.GetInputs();
        CampaignProgress.Try(log, $"capture flight computer of '{aircraft.UniqueName}'", () =>
        {
            result.Stick = new GlobalPosition(new Vector3(inputs.pitch, inputs.roll, inputs.yaw));
            var computer = aircraft.GetControlsFilter()?.GetFlyByWire();
            if (computer == null)
                return;
            result.SmoothedStick = new GlobalPosition(Get<Vector3>(computer, "inputsSmoothed"));
            result.FlightComputer = ComputerFields.ToDictionary(field => field, field => Get<float>(computer, field));
        });
        if (aircraft.Player != null)
            return result;

        result.Gear = aircraft.gearDeployed;
        result.Throttle = inputs.throttle;
        result.CustomAxis = inputs.customAxis1;
        CampaignProgress.Try(log, $"capture pilot of '{aircraft.UniqueName}'", () =>
        {
            result.CaptureTask(aircraft.pilots[0]);
            var state = aircraft.pilots[0].currentState;
            if (!(state is AIPilotCombatModes || state is AIHeloCombatState))
                return;
            result.Destination = (GlobalPosition)DestinationField.GetValue(state);
            result.Height = Get<float>(state, state is AIHeloCombatState ? "desiredHeight" : "targetHeight");
            if (state is AIPilotCombatModes)
            {
                result.AimEffort = Get<float>(state, "aimEffort");
                result.FollowTerrain = Get<bool>(state, "followTerrain");
            }
        });
        return result;
    }

    private void CaptureTask(Pilot pilot)
    {
        switch (pilot.currentState)
        {
            case AIPilotTakeoffState takeoff:
                Task = PilotTask.Takeoff;
                if (Get<Airbase.Runway.RunwayUsage?>(takeoff, "runwayUsage") is { } used)
                    CaptureRunway(Get<Airbase>(takeoff, "airbase"), used);
                break;
            case AIPilotLandingState landing:
                Task = PilotTask.Landing;
                CaptureRunway(Get<Airbase>(landing, "airbase"), Get<Airbase.Runway.RunwayUsage>(landing, "runwayUsage"));
                LandingPhase = Convert.ToInt32(AccessTools.Field(typeof(AIPilotLandingState), "landingMode").GetValue(landing));
                break;
            case AIHeloTakeoffState _: Task = PilotTask.HeloTakeoff; break;
            case AIHeloLandingState _: Task = PilotTask.HeloLanding; break;
        }
    }

    private void CaptureRunway(Airbase airbase, Airbase.Runway.RunwayUsage usage)
    {
        if (airbase == null || usage.Runway == null)
            return;
        Airbase = FactionRegistry.airbaseLookup.FirstOrDefault(entry => entry.Value == airbase).Key;
        Runway = usage.Runway.index;
        Reverse = usage.Reverse;
    }

    private static Dictionary<string, Dictionary<string, float>> CaptureEngines(Aircraft aircraft)
    {
        var result = new Dictionary<string, Dictionary<string, float>>(StringComparer.Ordinal);
        foreach (var engine in EnginesOf(aircraft))
            result[engine.Key] = EngineFields[engine.Value.GetType()].ToDictionary(field => field, field => Get<float>(engine.Value, field));
        return result;
    }

    // Parts may be missing on one side of the save, so engines go by name and not by position in a list.
    private static Dictionary<string, Component> EnginesOf(Aircraft aircraft)
    {
        var result = new Dictionary<string, Component>(StringComparer.Ordinal);
        foreach (var part in aircraft.GetComponentsInChildren<MonoBehaviour>(true))
        {
            if (part == null || !EngineFields.ContainsKey(part.GetType()))
                continue;
            string name = part.name + ":" + part.GetType().Name;
            string key = name;
            for (int copy = 2; result.ContainsKey(key); copy++)
                key = $"{name} {copy}";
            result.Add(key, part);
        }
        return result;
    }

    /// <summary>Runs when the aircraft has spawned.</summary>
    internal void Apply(string name, Aircraft aircraft, ManualLogSource log)
    {
        UnitContinuity.RequireDefinition(Definition, aircraft);
        CampaignProgress.Try(log, $"restore engines of '{name}'", () => ApplyEngines(aircraft));
        // An aircraft on the ground is placed by its own record, which follows a moving deck.
        if (Airborne == true)
        {
            CampaignProgress.Try(log, $"restore motion of '{name}'", () => ApplyMotion(aircraft));
            CampaignProgress.Try(log, $"restore flight computer of '{name}'", () => ApplyComputer(aircraft));
        }
        if (aircraft.Player == null)
            CampaignProgress.Try(log, $"restore controls of '{name}'", () => ApplyControls(aircraft));
    }

    /// <summary>
    /// A new AI pilot looks around for the first time after a second or two. Until then its destination is the middle of
    /// the map at sea level, and a helicopter wants to be at height zero, so they turn or dive as hard as they can.
    /// Saves without a flight get a point straight ahead at the height the aircraft has.
    /// </summary>
    internal static void Steer(Aircraft aircraft, FlightProgress saved)
    {
        if (aircraft.Player != null || aircraft.pilots.Length == 0)
            return;
        var state = aircraft.pilots[0].currentState;
        bool helicopter = state is AIHeloCombatState;
        if (!helicopter && !(state is AIPilotCombatModes))
            return;

        var ahead = aircraft.transform.forward;
        ahead.y = 0f;
        var destination = aircraft.transform.position.ToGlobalPosition().AsVector3() + ahead.normalized * 5000f;
        if (saved?.Destination is { } wanted && UnitContinuity.CheckedVector(wanted) != Vector3.zero)
            destination = UnitContinuity.CheckedVector(wanted);
        DestinationField.SetValue(state, new GlobalPosition(destination));

        Set(state, helicopter ? "desiredHeight" : "targetHeight", Finite(saved?.Height) ?? aircraft.radarAlt);
        if (helicopter)
            return;
        // What the game uses on the way to a target.
        float effort = Finite(saved?.AimEffort) ?? 0f;
        Set(state, "aimEffort", effort > 0f ? effort : 0.25f);
        Set(state, "followTerrain", saved?.FollowTerrain ?? true);
    }

    private static float? Finite(float? value) => value.HasValue && CampaignProgress.IsFinite(value.Value) ? value : null;

    private void ApplyEngines(Aircraft aircraft)
    {
        if (Engines == null)
            return;
        var live = EnginesOf(aircraft);
        foreach (var entry in Engines)
        {
            // Rotors on the ground unfold and start up by themselves.
            if (entry.Value == null || !live.TryGetValue(entry.Key, out var engine) || (engine is RotorShaft && Airborne != true))
                continue;
            if (engine is ConstantSpeedProp prop && entry.Value.TryGetValue("PropPitch", out float pitch) && CampaignProgress.IsFinite(pitch))
                TurnBlades(prop, pitch - prop.PropPitch);
            foreach (string field in EngineFields[engine.GetType()])
                if (entry.Value.TryGetValue(field, out float value) && CampaignProgress.IsFinite(value))
                    AccessTools.Field(engine.GetType(), field).SetValue(engine, value);
        }
    }

    // The game turns the blades by each change of the pitch, so they have to follow the restored value here.
    private static void TurnBlades(ConstantSpeedProp prop, float change)
    {
        float direction = Convert.ToInt32(AccessTools.Field(typeof(ConstantSpeedProp), "turnDirection").GetValue(prop))
            * Convert.ToInt32(AccessTools.Field(typeof(ConstantSpeedProp), "pitchDirection").GetValue(prop));
        foreach (var blade in (System.Collections.IEnumerable)AccessTools.Field(typeof(ConstantSpeedProp), "blades").GetValue(prop))
            if (blade != null)
                AccessTools.Method(blade.GetType(), "SetPitch").Invoke(blade, new object[] { change * direction });
    }

    private void ApplyMotion(Aircraft aircraft)
    {
        if (!Velocity.HasValue || !AngularVelocity.HasValue)
            return;
        var velocity = UnitContinuity.CheckedVector(Velocity.Value);
        var spin = UnitContinuity.CheckedVector(AngularVelocity.Value);
        var center = aircraft.rb.worldCenterOfMass;
        // Near the camera every part has a body of its own. They have to turn as one or the joints tear.
        foreach (var body in aircraft.partLookup.Where(part => part != null && !part.IsDetached()).Select(part => part.rb)
                     .Append(aircraft.rb).Where(body => body != null && !body.isKinematic).Distinct())
        {
            body.linearVelocity = velocity + Vector3.Cross(spin, body.worldCenterOfMass - center);
            body.angularVelocity = spin;
        }
    }

    private void ApplyComputer(Aircraft aircraft)
    {
        if (Stick.HasValue)
        {
            var stick = UnitContinuity.CheckedVector(Stick.Value);
            var inputs = aircraft.GetInputs();
            (inputs.pitch, inputs.roll, inputs.yaw) = (stick.x, stick.y, stick.z);
        }
        var computer = aircraft.GetControlsFilter()?.GetFlyByWire();
        if (computer == null || FlightComputer == null)
            return;
        if (SmoothedStick.HasValue)
            Set(computer, "inputsSmoothed", UnitContinuity.CheckedVector(SmoothedStick.Value));
        foreach (string field in ComputerFields)
            if (FlightComputer.TryGetValue(field, out float value) && CampaignProgress.IsFinite(value))
                Set(computer, field, value);
    }

    private void ApplyControls(Aircraft aircraft)
    {
        var inputs = aircraft.GetInputs();
        if (Throttle.HasValue && CampaignProgress.IsFinite(Throttle.Value))
            inputs.throttle = Mathf.Clamp01(Throttle.Value);
        if (CustomAxis.HasValue && CampaignProgress.IsFinite(CustomAxis.Value))
            inputs.customAxis1 = Mathf.Clamp(CustomAxis.Value, -1f, 1f);
        if (Gear.HasValue && Gear.Value != aircraft.gearDeployed)
        {
            aircraft.SetGear(Gear.Value ? LandingGear.GearState.LockedExtended : LandingGear.GearState.LockedRetracted);
            aircraft.SetGear(deployed: Gear.Value);
        }
    }

    /// <summary>Runs once the mission has started, when all airbases exist and have their owners.</summary>
    internal void ResumeTask(string name, Aircraft aircraft, ManualLogSource log)
    {
        if (!Task.HasValue || aircraft.disabled || aircraft.Player != null || aircraft.pilots.Length == 0)
            return;
        var pilot = aircraft.pilots[0];
        var fallback = pilot.currentState;
        if (fallback == null || fallback is PilotParkedState)
            return;
        bool resumed = false;
        try
        {
            resumed = Task.Value switch
            {
                PilotTask.Takeoff => ResumeTakeoff(pilot, aircraft),
                PilotTask.Landing => ResumeLanding(pilot, aircraft),
                PilotTask.HeloTakeoff => Switch(pilot, pilot.AIHeloTakeoffState),
                PilotTask.HeloLanding => Switch(pilot, pilot.AIHeloLandingState),
                _ => false
            };
        }
        finally
        {
            // An AI pilot without a runway ejects, so leave it with what the game picked instead.
            if (!resumed && !ReferenceEquals(pilot.currentState, fallback) && !aircraft.disabled)
                pilot.SwitchState(fallback);
        }
        if (!resumed)
        {
            log.LogWarning($"Sidecar could not resume {Task.Value} of '{name}'.");
            return;
        }
        ApplyControls(aircraft);
        log.LogInfo($"Resumed {Task.Value} of '{name}'.");
    }

    private static bool Switch(Pilot pilot, PilotBaseState state)
    {
        if (state == null)
            return false;
        pilot.SwitchState(state);
        return ReferenceEquals(pilot.currentState, state);
    }

    private bool TryGetRunway(Aircraft aircraft, out Airbase airbase, out Airbase.Runway.RunwayUsage usage)
    {
        usage = default;
        airbase = null;
        if (string.IsNullOrEmpty(Airbase) || !Runway.HasValue || !Reverse.HasValue
            || !FactionRegistry.airbaseLookup.TryGetValue(Airbase, out airbase) || airbase == null
            || airbase.CurrentHQ != aircraft.NetworkHQ)
            return false;
        var runway = airbase.runways.FirstOrDefault(candidate => candidate.index == Runway.Value);
        if (runway == null)
            return false;
        usage = new Airbase.Runway.RunwayUsage(runway, Reverse.Value);
        return true;
    }

    private bool ResumeTakeoff(Pilot pilot, Aircraft aircraft)
    {
        var state = pilot.AITakeoffState;
        if (state == null || !TryGetRunway(aircraft, out var airbase, out var usage) || !Switch(pilot, state))
            return false;
        // Entering the state picks the nearest runway. Halfway down one, that can be another or the wrong way round.
        var picked = Get<Airbase.Runway.RunwayUsage?>(state, "runwayUsage");
        if (picked?.Runway != usage.Runway)
        {
            picked?.Runway?.RegisterTakeoffLeftRunway(aircraft);
            usage.Runway.RegisterStartTakeoff(aircraft);
        }
        usage.Runway.SetUsageDirection(usage.Reverse);
        Set(state, "airbase", airbase);
        Set(state, "runwayUsage", usage);
        Set(state, "runwayLength", usage.Runway.Length);
        Set(state, "runwayVector", usage.Runway.GetDirection(usage.Reverse));
        return true;
    }

    private bool ResumeLanding(Pilot pilot, Aircraft aircraft)
    {
        var state = pilot.AILandingState;
        if (state == null || !Switch(pilot, state) || Get<Airbase>(state, "airbase") == null)
            return false;
        var picked = Get<Airbase.Runway.RunwayUsage>(state, "runwayUsage");
        if (picked.Runway == null)
            return false;
        var mode = AccessTools.Field(typeof(AIPilotLandingState), "landingMode");
        if (!LandingPhase.HasValue || !Enum.IsDefined(mode.FieldType, LandingPhase.Value)
            || !TryGetRunway(aircraft, out var airbase, out var usage))
            return true;
        if (picked.Runway != usage.Runway)
            picked.Runway.DeregisterLanding(aircraft);
        Set(state, "airbase", airbase);
        Set(state, "runwayUsage", usage);
        AccessTools.Method(typeof(AIPilotLandingState), "SwitchMode")
            .Invoke(state, new[] { Enum.ToObject(mode.FieldType, LandingPhase.Value) });
        return true;
    }

    private static T Get<T>(object target, string field) => (T)AccessTools.Field(target.GetType(), field).GetValue(target);

    private static void Set(object target, string field, object value) =>
        AccessTools.Field(target.GetType(), field).SetValue(target, value);
}
