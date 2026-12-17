using System;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MissionSaveState;

internal sealed class LandedAircraftProgress
{
    public string Definition { get; set; }
    public bool? Ignition { get; set; }
    public bool? ParkedPilot { get; set; }
    public float? Throttle { get; set; }
    public float? Brake { get; set; }
    public float? PlayerThrottle { get; set; }
    public GlobalPosition? Velocity { get; set; }
    public string Carrier { get; set; }
    public GlobalPosition? DeckPosition { get; set; }
    public SavedRotation DeckRotation { get; set; }

    internal static LandedAircraftProgress Capture(Aircraft aircraft, out Ship carrier)
    {
        carrier = null;
        if (!aircraft.LocalSim || aircraft.rb == null || aircraft.gearState != LandingGear.GearState.LockedExtended)
            return null;
        float groundRange = Math.Max(0.5f, aircraft.definition.spawnOffset.y + 0.65f);
        if (!Physics.Raycast(aircraft.transform.position, Vector3.down, out var hit, groundRange,
                PhysicsLayers.StaticsMask | PhysicsLayers.ShipsMask) || Vector3.Dot(hit.normal, aircraft.transform.up) < 0.5f)
            return null;
        var wheels = aircraft.GetComponentsInChildren<LandingGear>();
        if (wheels.Length > 0 ? !wheels.Any(gear => gear.WeightOnWheel(0.01f)) : aircraft.radarAlt > 0.2f)
            return null;

        var hangar = aircraft.NetworkspawningHangar;
        if (hangar != null && !hangar.Available)
        {
            var definition = aircraft.definition;
            float clearance = Math.Max(Math.Max(definition.width, definition.length), Math.Max(definition.height, 30f));
            if ((aircraft.transform.position - hangar.GetSpawnTransform().position).sqrMagnitude <= clearance * clearance)
                return null;
        }

        var inputs = aircraft.GetInputs();
        carrier = hit.collider.GetComponentInParent<Ship>();
        if (carrier == null && hit.rigidbody != null)
            carrier = hit.rigidbody.GetComponent<Ship>();
        return new LandedAircraftProgress
        {
            Definition = aircraft.definition.jsonKey,
            Ignition = aircraft.Ignition,
            ParkedPilot = aircraft.pilots.Length > 0 && aircraft.pilots[0].currentState is PilotParkedState,
            Throttle = inputs.throttle,
            Brake = inputs.brake,
            Velocity = new GlobalPosition(StoppedOrVelocity(aircraft.rb.linearVelocity))
        };
    }

    internal void SetDeck(Aircraft aircraft, Ship carrier, string name)
    {
        Carrier = name;
        DeckPosition = new GlobalPosition(carrier.transform.InverseTransformPoint(aircraft.transform.position));
        DeckRotation = SavedRotation.From(Quaternion.Inverse(carrier.transform.rotation) * aircraft.transform.rotation);
        var relativeVelocity = aircraft.rb.linearVelocity - carrier.rb.GetPointVelocity(aircraft.transform.position);
        Velocity = new GlobalPosition(carrier.transform.InverseTransformDirection(StoppedOrVelocity(relativeVelocity)));
    }

    private static Vector3 StoppedOrVelocity(Vector3 velocity) => velocity.sqrMagnitude < 0.01f ? Vector3.zero : velocity;

    internal void CapturePlayerThrottle(Aircraft aircraft)
    {
        if (aircraft.pilots.Length > 0 && aircraft.pilots[0].currentState is PilotPlayerState pilotState)
            PlayerThrottle = (float)AccessTools.Field(typeof(PilotPlayerState), "simulatedThrottle").GetValue(pilotState);
    }

    internal bool TryGetDeck(out Ship ship)
    {
        ship = null;
        if (string.IsNullOrEmpty(Carrier) || !UnitRegistry.TryGetUnit(Carrier, out var unit))
            return false;
        ship = unit as Ship;
        return ship != null && !ship.disabled && ship.rb != null;
    }

    internal void Apply(string name, Aircraft aircraft, ManualLogSource log)
    {
        UnitContinuity.RequireDefinition(Definition, aircraft);
        if (!string.IsNullOrEmpty(Carrier) && !TryGetDeck(out _))
            throw new InvalidOperationException($"Supporting ship '{Carrier}' is unavailable. Using the ordinary aircraft spawn.");

        CampaignProgress.Try(log, $"restore landing gear of '{name}'", () =>
        {
            aircraft.SetGear(LandingGear.GearState.LockedExtended);
            aircraft.SetGear(deployed: true);
        });
        if (Ignition.HasValue)
            CampaignProgress.Try(log, $"restore ignition of '{name}'", () => aircraft.NetworkIgnition = Ignition.Value);
        if (ParkedPilot == true && aircraft.Player == null)
            CampaignProgress.Try(log, $"restore parked pilot of '{name}'", () =>
            {
                var pilot = aircraft.pilots[0];
                pilot.SwitchState(pilot.parkedState);
            });
        CampaignProgress.ApplyFloat(log, $"'{name}' throttle", Throttle, value => aircraft.GetInputs().throttle = Mathf.Clamp01(value));
        CampaignProgress.ApplyFloat(log, $"'{name}' brake", Brake, value => aircraft.GetInputs().brake = Mathf.Clamp01(value));
        if (aircraft.pilots.Length > 0 && aircraft.pilots[0].currentState is PilotPlayerState pilotState)
            CampaignProgress.ApplyFloat(log, $"'{name}' throttle control", PlayerThrottle, value =>
                AccessTools.Field(typeof(PilotPlayerState), "simulatedThrottle").SetValue(pilotState, Mathf.Clamp(value, -1f, 1f)));
        if (TryGetDeck(out var carrier))
            CampaignProgress.Try(log, $"match '{name}' deck angular velocity", () => aircraft.rb.angularVelocity = carrier.rb.angularVelocity);
    }
}

internal sealed class DeckMotion
{
    public string Definition { get; set; }
    public GlobalPosition? Velocity { get; set; }
    public GlobalPosition? AngularVelocity { get; set; }

    internal static DeckMotion Capture(Ship ship) => new DeckMotion
    {
        Definition = ship.definition.jsonKey,
        Velocity = new GlobalPosition(ship.rb.linearVelocity),
        AngularVelocity = new GlobalPosition(ship.rb.angularVelocity)
    };
}

internal sealed class SavedRotation
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float W { get; set; }

    internal static SavedRotation From(Quaternion value) => new SavedRotation { X = value.x, Y = value.y, Z = value.z, W = value.w };

    internal Quaternion ToQuaternion()
    {
        float length = X * X + Y * Y + Z * Z + W * W;
        if (!CampaignProgress.IsFinite(length) || length < 0.01f)
            throw new InvalidOperationException("Invalid deck orientation.");
        return Quaternion.Normalize(new Quaternion(X, Y, Z, W));
    }
}
