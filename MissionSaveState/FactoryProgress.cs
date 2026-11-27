using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MissionSaveState;

internal sealed class FactoryProgress
{
    public string Name { get; set; }
    public bool? Map { get; set; }
    public string Product { get; set; }
    public float? Interval { get; set; }
    public float? RemainingSeconds { get; set; }

    private sealed class ScheduledFactory
    {
        internal Factory Factory;
        internal string Product;
        internal float[] Deadlines;
        internal int Index;
        internal (bool Map, string Name) Key;
    }

    private static List<ScheduledFactory> ReadSchedule(ManualLogSource log)
    {
        var result = new List<ScheduledFactory>();
        var runner = AccessTools.Field(typeof(SlowUpdateExtensions), "runner").GetValue(null);
        if (runner == null)
            return result;

        Type runnerType = runner.GetType();
        var calls = (Array)AccessTools.Field(runnerType, "calls").GetValue(runner);
        var deadlines = (float[])AccessTools.Field(runnerType, "nextInvokeTime").GetValue(runner);
        int count = (int)AccessTools.Field(runnerType, "count").GetValue(runner);
        Type callType = calls.GetType().GetElementType();
        var actionField = AccessTools.Field(callType, "Action");
        var cancellationField = AccessTools.Field(callType, "Cancellation");
        for (int i = 0; i < count; i++)
        {
            int index = i;
            CampaignProgress.Try(log, $"inspect schedule slot {index}", () =>
            {
                var call = calls.GetValue(index);
                var action = (Action)actionField.GetValue(call);
                if (!(action?.Target is Factory factory) || factory == null
                    || !(factory.attachedUnit is Building building) || building == null
                    || ((CancellationToken)cancellationField.GetValue(call)).IsCancellationRequested)
                    return;
                string product;
                switch (action.Method.Name)
                {
                    case "ProduceWarhead": product = "Nuclear Warhead"; break;
                    case "ProduceUnit": product = factory.ProductionUnit?.jsonKey; break;
                    default: return;
                }
                result.Add(new ScheduledFactory { Factory = factory, Product = product,
                    Key = (building.BuiltIn, SaveState.BuildingName(building)),
                    Deadlines = deadlines, Index = index });
            });
        }
        return result;
    }

    internal static void Capture(List<FactoryProgress> saved, ManualLogSource log)
    {
        foreach (var group in ReadSchedule(log).GroupBy(entry => entry.Key))
        {
            CampaignProgress.Try(log, $"capture factory '{group.Key.Name}'", () =>
            {
                var entry = group.Single();
                if (string.IsNullOrEmpty(group.Key.Name) || string.IsNullOrEmpty(entry.Product))
                    throw new InvalidOperationException("Factory name or product is missing.");
                float remaining = entry.Deadlines[entry.Index] - Time.timeSinceLevelLoad;
                if (!CampaignProgress.IsFinite(remaining))
                    throw new InvalidOperationException("The production deadline is invalid.");
                saved.Add(new FactoryProgress
                {
                    Map = group.Key.Map, Name = group.Key.Name, Product = entry.Product,
                    Interval = entry.Factory.ProductionInterval, RemainingSeconds = Math.Max(0f, remaining)
                });
            });
        }
    }

    internal static int Restore(List<FactoryProgress> saved, MissionManager manager, ManualLogSource log)
    {
        if (saved == null || saved.Count == 0)
            return 0;
        var schedule = ReadSchedule(log).ToLookup(entry => entry.Key);
        int restored = 0;
        foreach (var item in saved)
        {
            CampaignProgress.Try(log, $"restore factory '{item?.Name}'", () =>
            {
                if (item?.Map == null || string.IsNullOrEmpty(item.Name) || !item.RemainingSeconds.HasValue)
                    throw new InvalidOperationException("Factory name or remaining time is missing.");
                var matches = schedule[(item.Map.Value, item.Name)]
                    .Where(entry => item.Product == null || item.Product == entry.Product).ToArray();
                if (matches.Length != 1)
                    throw new InvalidOperationException("No unique matching production callback.");
                var entry = matches[0];
                float remaining = item.RemainingSeconds.Value;
                if (!CampaignProgress.IsFinite(remaining) || remaining < 0f
                    || (item.Interval.HasValue && item.Interval.Value != entry.Factory.ProductionInterval))
                    throw new InvalidOperationException("Invalid remaining time or the production interval changed.");

                // Set the registered callback's real deadline, including the originally sampled jitter.
                entry.Deadlines[entry.Index] = Time.timeSinceLevelLoad + remaining;
                restored++;
                CampaignProgress.ApplyFloat(log, $"{item.Name} factory display clock",
                    manager.MissionTime + remaining - entry.Factory.ProductionInterval,
                    value => entry.Factory.NetworklastProductionTime = value);
            });
        }
        return restored;
    }
}
