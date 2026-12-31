using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace MissionSaveState;

internal sealed class UnitContinuity
{
    public Dictionary<string, PartDamageProgress> Damage { get; set; }
    public Dictionary<string, DetachedPartProgress> Detached { get; set; }
    public Dictionary<string, LandedAircraftProgress> Landed { get; set; }
    public Dictionary<string, SurfaceOrderProgress> Orders { get; set; }
    public Dictionary<string, DeckMotion> Carriers { get; set; }
    public Dictionary<string, FlightProgress> Flights { get; set; }

    [JsonIgnore] internal int DamagedRestored;
    [JsonIgnore] internal int DetachedRestored;
    [JsonIgnore] internal int LandedRestored;
    [JsonIgnore] internal int OrdersRestored;
    [JsonIgnore] internal bool StartupFinished;
    [JsonIgnore] internal float? PendingWarningAt;
    [JsonIgnore] internal readonly HashSet<Unit> RestoredOrderUnits = new HashSet<Unit>();
    [JsonIgnore] internal readonly Dictionary<string, Unit> DeferredOrders = new Dictionary<string, Unit>(StringComparer.Ordinal);

    internal static UnitContinuity Capture(Dictionary<string, Unit> units, ManualLogSource log)
    {
        var result = new UnitContinuity
        {
            Damage = new Dictionary<string, PartDamageProgress>(StringComparer.Ordinal),
            Detached = new Dictionary<string, DetachedPartProgress>(StringComparer.Ordinal),
            Landed = new Dictionary<string, LandedAircraftProgress>(StringComparer.Ordinal),
            Orders = new Dictionary<string, SurfaceOrderProgress>(StringComparer.Ordinal),
            Carriers = new Dictionary<string, DeckMotion>(StringComparer.Ordinal),
            Flights = new Dictionary<string, FlightProgress>(StringComparer.Ordinal)
        };
        var names = new Dictionary<Unit, string>();
        foreach (var entry in units)
            names[entry.Value] = entry.Key;
        foreach (var entry in units)
        {
            string name = entry.Key;
            var unit = entry.Value;
            CampaignProgress.Try(log, $"capture surviving parts of '{name}'", () =>
            {
                var damage = PartDamageProgress.Capture(name, unit, log);
                if (damage.Parts.Count > 0)
                    result.Damage.Add(name, damage);
            });
            CampaignProgress.Try(log, $"capture detached parts of '{name}'", () =>
            {
                var detached = DetachedPartProgress.Capture(name, unit, log);
                if (detached.Parts.Count > 0)
                    result.Detached.Add(name, detached);
            });

            if (unit is Aircraft aircraft)
            {
                CampaignProgress.Try(log, $"capture flight of '{name}'", () =>
                {
                    var flight = FlightProgress.Capture(aircraft, log);
                    if (flight != null)
                        result.Flights.Add(name, flight);
                });
                CampaignProgress.Try(log, $"capture ground state of '{name}'", () =>
                {
                    var landed = LandedAircraftProgress.Capture(aircraft, out var carrier);
                    if (landed == null)
                        return;
                    CampaignProgress.Try(log, $"capture '{name}' throttle control", () => landed.CapturePlayerThrottle(aircraft));
                    if (carrier != null)
                    {
                        string carrierName = names.TryGetValue(carrier, out var savedName) ? savedName : carrier.UniqueName;
                        if (string.IsNullOrEmpty(carrierName))
                            throw new InvalidOperationException("The supporting ship has no saved name.");
                        landed.SetDeck(aircraft, carrier, carrierName);
                        if (names.ContainsKey(carrier) && !result.Carriers.ContainsKey(carrierName))
                            result.Carriers.Add(carrierName, DeckMotion.Capture(carrier));
                    }
                    result.Landed.Add(name, landed);
                });
            }
            else
            {
                CampaignProgress.Try(log, $"capture orders of '{name}'", () =>
                {
                    var order = SurfaceOrderProgress.Capture(name, unit, names, log);
                    if (order != null)
                        result.Orders.Add(name, order);
                });
            }
        }
        return result;
    }

    internal static void RequireDefinition(string definition, Unit unit)
    {
        if (string.IsNullOrEmpty(definition) || !string.Equals(definition, unit.definition?.jsonKey, StringComparison.Ordinal))
            throw new InvalidOperationException("The saved unit definition does not match.");
    }

    internal static Vector3 CheckedVector(GlobalPosition value)
    {
        if (!CampaignProgress.IsFinite(value.x) || !CampaignProgress.IsFinite(value.y) || !CampaignProgress.IsFinite(value.z))
            throw new InvalidOperationException("Invalid saved coordinates.");
        return value.AsVector3();
    }
}

internal sealed class PartDamageProgress
{
    public string Definition { get; set; }
    public Dictionary<byte, float?> Parts { get; set; }

    internal static PartDamageProgress Capture(string name, Unit unit, ManualLogSource log)
    {
        var state = new PartDamageProgress { Definition = unit.definition.jsonKey, Parts = new Dictionary<byte, float?>() };
        foreach (var part in unit.partLookup)
        {
            CampaignProgress.Try(log, $"capture '{name}' part {part?.id}", () =>
            {
                if (part != null && part.id.IsValid && !part.IsDetached() && CampaignProgress.IsFinite(part.hitPoints) && part.hitPoints < 100f)
                    state.Parts.Add((byte)part.id.Index, part.hitPoints);
            });
        }
        return state;
    }

    internal bool Apply(string name, Unit unit, ManualLogSource log)
    {
        UnitContinuity.RequireDefinition(Definition, unit);
        bool applied = false;
        if (Parts == null)
            return applied;
        foreach (var entry in Parts)
        {
            CampaignProgress.Try(log, $"restore '{name}' part {entry.Key}", () =>
            {
                var part = unit.partLookup.SingleOrDefault(candidate => candidate != null && candidate.id.Index == entry.Key);
                if (part == null || part.IsDetached() || !entry.Value.HasValue || !CampaignProgress.IsFinite(entry.Value.Value)
                    || entry.Value.Value > 100f)
                    throw new InvalidOperationException("No matching surviving part or valid hit points.");

                float structural = (float)AccessTools.Field(typeof(UnitPart), "structuralThreshold").GetValue(part);
                float integrity = (float)AccessTools.Field(typeof(UnitPart), "integrityThreshold").GetValue(part);
                float floor = Math.Max(0f, Math.Max(structural, integrity)) + 0.05f;
                if (!CampaignProgress.IsFinite(floor) || floor >= 100f)
                    throw new InvalidOperationException("The part has no safe damage range.");
                // Use the post-hit callback, not TakeDamage. Blast damage avoids impact-triggered cargo
                // damage and AeroPart's pierce-hit sound. Fuel and pilot reactions are scoped out below.
                float target = Math.Max(floor, entry.Value.Value);
                if (target != entry.Value.Value)
                    log.LogWarning($"Sidecar clamped '{name}' part {entry.Key} to {target:0.##} HP above its failure threshold.");
                float delta = part.hitPoints - target;
                if (delta > 0f)
                    UnitContinuityPatches.ApplyPartDamage(part, delta);
                applied = true;
            });
        }
        return applied;
    }
}
