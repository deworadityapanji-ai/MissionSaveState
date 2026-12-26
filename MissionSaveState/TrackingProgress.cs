using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace MissionSaveState;

/// <summary>What each faction knows about enemy units. Keys are faction names.</summary>
internal sealed class TrackingProgress
{
    public Dictionary<string, List<KnownUnit>> Factions { get; set; }

    internal sealed class KnownUnit
    {
        public string Name { get; set; }
        public GlobalPosition? Position { get; set; }
        // Seconds since the last sighting, so an old contact stays old.
        public float? Age { get; set; }
    }

    internal static TrackingProgress Capture(Func<Unit, string> nameOf, ManualLogSource log)
    {
        var result = new TrackingProgress { Factions = new Dictionary<string, List<KnownUnit>>(StringComparer.Ordinal) };
        foreach (var hq in FactionRegistry.GetAllHQs())
        {
            if (hq == null || hq.faction == null)
                continue;
            CampaignProgress.Try(log, $"capture units known to '{hq.faction.factionName}'", () =>
            {
                var known = new List<KnownUnit>();
                foreach (var info in hq.trackingDatabase.Values)
                {
                    if (!info.TryGetUnit(out var unit) || unit == null || unit.disabled || unit is Missile)
                        continue;
                    string name = nameOf(unit);
                    if (string.IsNullOrEmpty(name))
                        continue;
                    known.Add(new KnownUnit
                    {
                        Name = name,
                        Position = info.lastKnownPosition,
                        Age = Mathf.Max(0f, Time.timeSinceLevelLoad - info.lastSpottedTime)
                    });
                }
                result.Factions[hq.faction.factionName] = known;
            });
        }
        return result;
    }

    internal int Apply(ManualLogSource log)
    {
        if (Factions == null)
            return 0;
        int restored = 0, missing = 0;
        foreach (var hq in FactionRegistry.GetAllHQs())
        {
            if (hq == null || hq.faction == null || !Factions.TryGetValue(hq.faction.factionName, out var known) || known == null)
                continue;
            foreach (var entry in known)
            {
                CampaignProgress.Try(log, $"restore known unit '{entry?.Name}'", () =>
                {
                    if (string.IsNullOrEmpty(entry?.Name) || !UnitRegistry.TryGetUnit(entry.Name, out var unit)
                        || unit == null || unit.disabled || unit.NetworkHQ == hq)
                    {
                        missing++;
                        return;
                    }
                    // Sensors may already have found it again. Their sighting is newer.
                    if (hq.trackingDatabase.ContainsKey(unit.persistentID))
                        return;
                    // The game's own report adds the map icon and HUD marker, but at the unit's present position.
                    hq.CmdUpdateTrackingInfo(unit.persistentID);
                    if (!hq.trackingDatabase.TryGetValue(unit.persistentID, out var info))
                        return;
                    if (entry.Position.HasValue)
                        info.lastKnownPosition = new GlobalPosition(UnitContinuity.CheckedVector(entry.Position.Value));
                    if (entry.Age.HasValue && CampaignProgress.IsFinite(entry.Age.Value))
                        info.lastSpottedTime = Time.timeSinceLevelLoad - Mathf.Max(0f, entry.Age.Value);
                    restored++;
                });
            }
        }
        if (missing > 0)
            log.LogDebug($"{missing} known units from the save are gone or changed sides.");
        return restored;
    }
}
