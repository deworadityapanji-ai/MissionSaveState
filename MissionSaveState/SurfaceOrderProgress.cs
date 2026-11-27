using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using NuclearOption.SavedMission;

namespace MissionSaveState;

internal sealed class SurfaceOrderProgress
{
    public string Definition { get; set; }
    public GlobalPosition? Destination { get; set; }
    public bool? Hold { get; set; }
    public bool? Anchored { get; set; }
    public bool? Commanded { get; set; }
    public bool? HostCommand { get; set; }
    public float? CommandTime { get; set; }
    public string RequiredUnit { get; set; }
    public bool? AllowDisabledTarget { get; set; }
    public ShipAI.ShipAIState? ShipState { get; set; }
    public List<VehicleWaypoint> Waypoints { get; set; }

    internal static SurfaceOrderProgress Capture(string name, Unit unit, Dictionary<Unit, string> names, ManualLogSource log)
    {
        var state = new SurfaceOrderProgress { Definition = unit.definition.jsonKey };
        CampaignProgress.Try(log, $"capture '{name}' remaining mission waypoints", () =>
        {
            var points = Read<List<VehicleWaypoint>>(unit, "savedWaypoints");
            if (points.Count != 0 || unit.SavedUnit is SavedVehicle || unit.SavedUnit is SavedShip)
                state.Waypoints = new List<VehicleWaypoint>(points);
        });

        UnitCommand command;
        if (unit is GroundVehicle ground)
        {
            command = ground.UnitCommand;
            state.Hold = ground.GetHoldPosition();
            CampaignProgress.Try(log, $"capture '{name}' ground movement", () =>
            {
                state.Anchored = Read<bool>(ground, "anchored");
                state.Commanded = Read<bool>(ground, "commandedDestination");
                var pathfinder = Read<PathfindingAgent>(ground, "pathfinder");
                if (!state.Anchored.GetValueOrDefault() &&
                    (state.Commanded == true || Read<List<GlobalPosition>>(pathfinder, "waypoints").Count > 0))
                    state.Destination = ground.GetDestination();
            });
        }
        else if (unit is Ship ship)
        {
            command = ship.UnitCommand;
            state.Hold = ship.holdPosition;
            CampaignProgress.Try(log, $"capture '{name}' ship movement", () =>
            {
                var ai = ship.GetComponentInChildren<ShipAI>();
                if (ai == null)
                    return;
                if (ai.state == ShipAI.ShipAIState.navigating || ai.state == ShipAI.ShipAIState.attacking)
                {
                    state.ShipState = ai.state;
                    state.Commanded = Read<bool>(ai, "commandedDestination");
                    state.Destination = Read<GlobalPosition>(ai, "destination");
                }
            });
        }
        else
            return null;

        if (state.Destination.HasValue && command != null)
        {
            var cached = command.GetCommandCached();
            if (cached.position.Equals(state.Destination.Value))
            {
                state.CommandTime = cached.time;
                state.HostCommand = cached.FromPlayer && GameManager.IsLocalPlayer(cached.player);
            }
        }
        if (state.Destination.HasValue && state.HostCommand != true)
            CampaignProgress.Try(log, $"capture '{name}' order dependency", () => state.CaptureDependency(name, unit, names, log));
        return state.Destination.HasValue || state.Hold == true || state.Waypoints != null ? state : null;
    }

    private void CaptureDependency(string name, Unit unit, Dictionary<Unit, string> names, ManualLogSource log)
    {
        Unit target = null;
        if (unit is Ship ship && ShipState == ShipAI.ShipAIState.attacking)
        {
            var ai = ship.GetComponentInChildren<ShipAI>();
            target = Read<Unit>(ai, "currentTarget");
        }
        else if (unit is GroundVehicle)
        {
            var collector = unit.GetComponentInChildren<WreckCollector>();
            if (collector != null)
            {
                var wreck = Read<Wreckage>(collector, "currentTarget");
                if (wreck != null && (Destination.Value - wreck.transform.GlobalPosition()).sqrMagnitude < 100f)
                {
                    Destination = null;
                    log.LogWarning($"Sidecar skipped '{name}' wreck recovery destination because wrecks are not restored.");
                    return;
                }
                target = Read<Building>(collector, "nearestDepot");
                if (target != null && (Destination.Value - target.GlobalPosition()).sqrMagnitude >= 100f)
                    target = null;
            }
            var rearmer = unit.GetComponentInChildren<RearmVehicleAI>();
            if (target == null && rearmer != null)
                target = rearmer.GetTarget();
            var repairer = unit.GetComponentInChildren<Repairer>();
            if (target == null && repairer != null)
            {
                target = Read<Unit>(repairer, "unitToRepair");
                if (target is IRepairable)
                    AllowDisabledTarget = true;
            }
        }
        if (target == null)
            return;

        RequiredUnit = names.TryGetValue(target, out var exported) ? exported
            : string.IsNullOrEmpty(target.MapUniqueName) ? target.UniqueName : target.MapUniqueName;
        if (string.IsNullOrEmpty(RequiredUnit))
        {
            Destination = null;
            log.LogWarning($"Sidecar skipped '{name}' destination because its target has no saved name.");
        }
    }

    internal void Prepare(SavedUnit saved, Mission mission, string name, ManualLogSource log)
    {
        if (saved.type != Definition)
            throw new InvalidOperationException("The saved order's unit definition does not match.");

        List<VehicleWaypoint> remaining = null;
        if (Waypoints != null)
        {
            remaining = new List<VehicleWaypoint>();
            foreach (var point in Waypoints)
            {
                CampaignProgress.Try(log, $"restore '{name}' waypoint '{point?.objective}'", () =>
                {
                    if (point == null || string.IsNullOrEmpty(point.objective))
                        throw new InvalidOperationException("Missing waypoint trigger.");
                    UnitContinuity.CheckedVector(point.position);
                    if (point.objective != "Unit Spawn")
                        mission.RuntimeObjectives.GetObjective(point.objective);
                    remaining.Add(point);
                });
            }
        }
        if (saved is SavedVehicle vehicle)
        {
            if (Hold.HasValue) vehicle.holdPosition = Hold.Value;
            if (remaining != null) vehicle.waypoints = remaining;
        }
        else if (saved is SavedShip ship)
        {
            if (Hold.HasValue) ship.holdPosition = Hold.Value;
            if (remaining != null) ship.waypoints = remaining;
        }
    }

    internal bool Apply(string name, Unit unit, ManualLogSource log)
    {
        UnitContinuity.RequireDefinition(Definition, unit);
        var vehicle = unit as GroundVehicle;
        var ship = unit as Ship;
        var command = vehicle != null ? vehicle.UnitCommand : ship.UnitCommand;
        bool destinationRestored = false;
        if (Destination.HasValue)
        {
            CampaignProgress.Try(log, $"reissue '{name}' destination", () =>
            {
                if (!string.IsNullOrEmpty(RequiredUnit)
                    && (!UnitRegistry.customIDLookup.TryGetValue(RequiredUnit, out var target) || target == null
                        || target.disabled && AllowDisabledTarget != true))
                    throw new InvalidOperationException($"Order target '{RequiredUnit}' is unavailable.");
                UnitContinuity.CheckedVector(Destination.Value);
                command.SetDestination(Destination.Value, playerCommand: HostCommand == true);
                destinationRestored = true;
                if (CommandTime.HasValue && CampaignProgress.IsFinite(CommandTime.Value))
                {
                    var cached = command.GetCommandCached();
                    cached.time = CommandTime.Value;
                    Write(command, "currentCommand", cached);
                }
            });
        }
        if (vehicle != null)
        {
            if (Commanded.HasValue && destinationRestored)
                CampaignProgress.Try(log, $"restore '{name}' player order flag", () => Write(vehicle, "commandedDestination", Commanded.Value));
            if (Anchored.HasValue)
                CampaignProgress.Try(log, $"restore '{name}' anchored state", () => Write(vehicle, "anchored", Anchored.Value));
        }
        else if (destinationRestored)
        {
            CampaignProgress.Try(log, $"restore '{name}' ship navigation mode", () =>
            {
                var ai = ship.GetComponentInChildren<ShipAI>();
                if (ai == null)
                    throw new InvalidOperationException("Ship AI is unavailable.");
                if (Commanded.HasValue) Write(ai, "commandedDestination", Commanded.Value);
                if (ShipState == ShipAI.ShipAIState.navigating || ShipState == ShipAI.ShipAIState.attacking)
                    ai.state = ShipState.Value;
            });
        }
        return destinationRestored || Hold.HasValue || Waypoints != null || Anchored.HasValue;
    }

    private static T Read<T>(object target, string name) => (T)AccessTools.Field(target.GetType(), name).GetValue(target);
    private static void Write(object target, string name, object value) => AccessTools.Field(target.GetType(), name).SetValue(target, value);
}
