using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using NuclearOption.SavedMission;
using NuclearOption.SavedMission.Objectives;

namespace MissionSaveState;

internal sealed class ObjectiveProgress
{
    public ObjectiveStatus Status { get; set; }
    public ObjectiveType Type { get; set; }
    public int ActiveIndex { get; set; } = -1;
    public List<string> Targets { get; set; }
    public List<int> Remaining { get; set; }
    public bool MarkedComplete { get; set; }
    public float? ElapsedSeconds { get; set; }
    public int? Crashes { get; set; }
    public float? SortieScore { get; set; }
    public bool DialogueAcknowledged { get; set; }

    internal static void Capture(Objective objective, ObjectiveProgress progress)
    {
        switch (objective)
        {
            case CompleteOrderObjective<SavedUnit> units: CaptureList(units, progress); break;
            case CompleteOrderObjective<SavedAirbase> airbases: CaptureList(airbases, progress); break;
            case CompleteOrderObjective<Objective> objectives: CaptureList(objectives, progress); break;
            case CompleteOrderObjective<Waypoint> waypoints: CaptureList(waypoints, progress); break;
            case ReachUnitsObjective reach:
                progress.Targets = ReachTargets(reach).Select(target => target.Unit?.UniqueName).ToList();
                progress.Remaining = new List<int>(Field<List<int>>(reach, "networkList"));
                break;
            case CrashAircraftObjective crash:
                progress.Crashes = Field<int>(crash, "crashes");
                break;
            case SuccessfulSortieObjective sortie:
                progress.SortieScore = Field<float>(sortie, "score");
                break;
            case DialogueBoxObjective dialogue:
                progress.DialogueAcknowledged = Field<bool>(dialogue, "dialogueComplete");
                break;
            default:
                if (objective.SavedObjective is WaitTimeSavedObjective)
                    progress.ElapsedSeconds = Math.Max(0f, Timer(objective) - Field<float>(objective, "startTime"));
                // NoObjective has no counters.
                break;
        }
    }

    internal static void AcknowledgeDialogue(DialogueBoxObjective objective) =>
        SetField(objective, "dialogueComplete", true);

    internal void Apply(Objective objective)
    {
        switch (objective)
        {
            case CompleteOrderObjective<SavedUnit> units: RestoreList(units); break;
            case CompleteOrderObjective<SavedAirbase> airbases: RestoreList(airbases); break;
            case CompleteOrderObjective<Objective> objectives: RestoreList(objectives); break;
            case CompleteOrderObjective<Waypoint> waypoints: RestoreList(waypoints); break;
            case ReachUnitsObjective reach: RestoreReachUnits(reach); break;
            case CrashAircraftObjective crash when Crashes.HasValue:
                SetField(crash, "crashes", Math.Max(0, Crashes.Value));
                PublishCounters(crash);
                break;
            case SuccessfulSortieObjective sortie when SortieScore.HasValue:
                ValidateFinite(SortieScore.Value);
                SetField(sortie, "score", SortieScore.Value);
                PublishCounters(sortie);
                break;
            default:
                if (objective.SavedObjective is WaitTimeSavedObjective && ElapsedSeconds.HasValue)
                {
                    ValidateFinite(ElapsedSeconds.Value);
                    float start = Timer(objective) - Math.Max(0f, ElapsedSeconds.Value);
                    SetField(objective, "startTime", start == 0f ? 0.0001f : start);
                    SetField(objective, "duration", ElapsedSeconds.Value);
                    double networkTime = Math.Max(int.MinValue, Math.Min(int.MaxValue, start * 10000d));
                    objective.MissionManager.UpdateNetworkData(objective, new List<int> { (int)networkTime });
                }
                break;
        }
    }

    private static void CaptureList<T>(CompleteOrderObjective<T> objective, ObjectiveProgress progress)
    {
        var items = Field<List<T>>(objective, "allItems");
        var list = Field<IObjectiveList<T>>(objective, "completeList");
        progress.Targets = TargetKeys(items);
        progress.Remaining = new List<int>(list.UpdateNetworkList());
        progress.MarkedComplete = list is CompleteOrderList<T> ordered && ordered.MarkedComplete;
    }

    private void RestoreList<T>(CompleteOrderObjective<T> objective)
    {
        if (Remaining == null)
            return;

        var items = Field<List<T>>(objective, "allItems");
        ValidateTargets(TargetKeys(items));
        var list = Field<IObjectiveList<T>>(objective, "completeList");
        if (list is CompleteOrderList<T> ordered)
        {
            ValidateIndices(items.Count);
            if (Field<CompleteOrder>(objective, "completeOrder") == CompleteOrder.InOrder
                && items.Count > 0 && Remaining.Count != 1)
                throw new InvalidOperationException("Invalid in-order cursor.");

            // Network data holds the cursor or remaining slots. It omits the completion latch.
            var setMarkedComplete = AccessTools.PropertySetter(typeof(CompleteOrderList<T>),
                nameof(CompleteOrderList<T>.MarkedComplete));
            if (setMarkedComplete == null)
                throw new InvalidOperationException("The native completion latch is unavailable.");
            ordered.ReadNetworkData(Remaining);
            setMarkedComplete.Invoke(ordered, new object[] { MarkedComplete });
        }
        else
        {
            if (Remaining.Count != (items.Count + 31) / 32)
                throw new InvalidOperationException("Invalid completion bitset.");
            list.ReadNetworkData(Remaining);
        }
        objective.MissionManager.UpdateNetworkData(objective, list.UpdateNetworkList());
    }

    private void RestoreReachUnits(ReachUnitsObjective objective)
    {
        if (Remaining == null)
            return;

        var targets = ReachTargets(objective);
        ValidateTargets(targets.Select(target => target.Unit?.UniqueName));
        ValidateIndices(targets.Count);
        var order = Field<CompleteOrder>(objective, "completeOrder");
        if (order == CompleteOrder.InOrder && targets.Count > 0)
        {
            if (Remaining.Count != 1)
                throw new InvalidOperationException("Invalid reach-units cursor.");
            SetField(objective, "currentTarget", Remaining[0]);
        }
        else if (order == CompleteOrder.CompleteAll)
        {
            var allReached = Field<List<ReachUnitsObjective.TargetUnit>>(objective, "allReached");
            var remaining = new HashSet<int>(Remaining);
            allReached.Clear();
            for (int i = 0; i < targets.Count; i++)
                if (!remaining.Contains(i))
                    allReached.Add(targets[i]);
        }
        AccessTools.Method(typeof(ReachUnitsObjective), "RefreshTargets").Invoke(objective, null);
    }

    private static List<ReachUnitsObjective.TargetUnit> ReachTargets(ReachUnitsObjective objective) =>
        Field<List<ReachUnitsObjective.TargetUnit>>(objective, "targets");

    private static List<string> TargetKeys<T>(List<T> items) =>
        items.Select(item => (item as ISaveableReference)?.UniqueName).ToList();

    private void ValidateTargets(IEnumerable<string> targets)
    {
        if (Targets == null || !Targets.SequenceEqual(targets, StringComparer.Ordinal))
            throw new InvalidOperationException("The resolved target list differs from the saved list.");
    }

    private void ValidateIndices(int count)
    {
        if (Remaining.Any(index => index < 0 || index >= count) || Remaining.Distinct().Count() != Remaining.Count)
            throw new InvalidOperationException("The saved progress contains invalid target indices.");
    }

    private static void ValidateFinite(float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
            throw new InvalidOperationException("The saved progress is not finite.");
    }

    private static float Timer(Objective objective) =>
        (float)AccessTools.Property(objective.GetType(), "Timer").GetValue(objective);

    private static T Field<T>(Objective objective, string name) =>
        (T)AccessTools.Field(objective.GetType(), name).GetValue(objective);

    private static void SetField(Objective objective, string name, object value) =>
        AccessTools.Field(objective.GetType(), name).SetValue(objective, value);

    private static void PublishCounters(Objective objective) =>
        AccessTools.Method(objective.GetType(), "UpdateNetworkData").Invoke(objective, null);
}
