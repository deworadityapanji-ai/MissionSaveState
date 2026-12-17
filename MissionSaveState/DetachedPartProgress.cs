using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MissionSaveState;

internal sealed class DetachedPartProgress
{
    public string Definition { get; set; }
    public List<byte> Parts { get; set; }

    private static readonly FieldInfo Attach = AccessTools.DeclaredField(typeof(UnitPart), "attachInfo");
    private static readonly FieldInfo ParentField = AccessTools.Field(Attach.FieldType, "ParentPart");
    private static readonly FieldInfo BrokenField = AccessTools.Field(Attach.FieldType, "Broken");
    private static readonly FieldInfo Critical = AccessTools.DeclaredField(typeof(UnitPart), "criticalPart");
    private static readonly FieldInfo Streamlining = AccessTools.DeclaredField(typeof(AeroPart), "streamlining");
    private static int restoreDepth;

    internal static DetachedPartProgress Capture(string unitName, Unit unit, ManualLogSource log)
    {
        var parts = unit.partLookup.Where(part => part != null).ToArray();
        var result = new DetachedPartProgress { Definition = unit.definition.jsonKey, Parts = new List<byte>() };
        foreach (var part in parts)
        {
            if (!part.id.IsValid || !part.IsDetached())
                continue;
            CampaignProgress.Try(log, $"capture detached part {part.id} of '{unitName}'", () =>
            {
                var attachment = Attach.GetValue(part);
                if (!(bool)BrokenField.GetValue(attachment))
                    return; // The parent detachment already accounts for inherited loss.
                Validate(unit, part, parts);
                result.Parts.Add((byte)part.id.Index);
            });
        }
        return result;
    }

    internal int Apply(string unitName, Unit unit, ManualLogSource log)
    {
        UnitContinuity.RequireDefinition(Definition, unit);
        if (Parts == null || unit.disabled || unit.unitState == Unit.UnitState.Destroyed)
            return 0;
        var parts = unit.partLookup.Where(part => part != null).ToArray();
        var candidates = new List<UnitPart>();
        foreach (byte id in Parts.Distinct())
        {
            CampaignProgress.Try(log, $"match detached part {id} of '{unitName}'", () =>
            {
                var part = parts.SingleOrDefault(candidate => candidate.id.Index == id);
                if (part == null)
                    throw new InvalidOperationException("No matching part ID.");
                Validate(unit, part, parts);
                candidates.Add(part);
            });
        }

        int restored = 0;
        foreach (var part in candidates.OrderBy(Depth))
        {
            if (part.IsDetached())
                continue;
            var affected = parts.Where(candidate => !candidate.IsDetached()
                && (candidate == part || IsBelow(candidate, part))).ToArray();
            CampaignProgress.Try(log, $"restore detached part {part.id} of '{unitName}'", () =>
            {
                restoreDepth++;
                try
                {
                    var parent = Parent(part);
                    var velocity = part.rb != null ? part.rb.GetPointVelocity(part.transform.position) : Vector3.zero;
                    // The native aero break path expresses its position relative to the unit root.
                    var origin = part is AeroPart ? unit.transform.position : parent.transform.position;
                    part.Break(velocity, part.transform.position - origin);
                    if (!part.IsDetached())
                        throw new InvalidOperationException("The game did not detach the part.");
                    // Native aircraft break detection adds this drag before broadcasting BreakPart.
                    if (part is AeroPart)
                    {
                        float drag = (float)Streamlining.GetValue(part);
                        if (drag > 0f)
                            parent.ModifyDrag(drag);
                    }
                }
                finally
                {
                    restoreDepth--;
                    var lost = affected.Where(candidate => candidate.IsDetached()).ToArray();
                    restored += lost.Length;
                    CampaignProgress.Try(log, $"remove debris for part {part.id} of '{unitName}'",
                        () => CullDebris(unit, parts, lost));
                }
            });
        }
        return restored;
    }

    private static void Validate(Unit unit, UnitPart part, UnitPart[] parts)
    {
        var parent = Parent(part);
        if (part.parentUnit != unit || parent == null || parent.parentUnit != unit)
            throw new InvalidOperationException("The part has no native attachment to this unit.");
        if (part is ShipPart && !(parent is ShipPart))
            throw new InvalidOperationException("The ship compartment has no matching parent compartment.");
        foreach (var candidate in parts)
        {
            if (candidate != part && !IsBelow(candidate, part))
                continue;
            if ((bool)Critical.GetValue(candidate) || candidate.transform == unit.transform
                || (unit is Aircraft aircraft && aircraft.cockpit == candidate)
                || (unit is Ship ship && candidate is ShipPart compartment && ship.criticalParts.Contains(compartment)))
                throw new InvalidOperationException("Detaching this assembly can remove a critical part.");
        }
    }

    private static UnitPart Parent(UnitPart part)
    {
        return (UnitPart)ParentField.GetValue(Attach.GetValue(part));
    }

    private static int Depth(UnitPart part)
    {
        int depth = 0;
        for (var parent = Parent(part); parent != null && depth < 256; parent = Parent(parent))
            depth++;
        return depth;
    }

    private static bool IsBelow(UnitPart part, UnitPart ancestor)
    {
        int depth = 0;
        for (var parent = Parent(part); parent != null && depth++ < 256; parent = Parent(parent))
            if (parent == ancestor)
                return true;
        return false;
    }

    private static void CullDebris(Unit unit, UnitPart[] parts, UnitPart[] lost)
    {
        if (lost.Length == 0)
            return;
        var bodies = new HashSet<Rigidbody>(lost.Select(part => part.rb)
            .Where(body => body != null && body != unit.rb));
        foreach (var part in parts)
        {
            bool detached = lost.Contains(part);
            foreach (var joint in part.GetComponents<Joint>())
            {
                if (detached || (joint.connectedBody != null && bodies.Contains(joint.connectedBody)))
                    UnityEngine.Object.Destroy(joint);
            }
            if (!detached)
                continue;
            foreach (var renderer in part.GetComponentsInChildren<Renderer>(true))
                if (renderer.GetComponentInParent<UnitPart>(true) == part)
                    renderer.forceRenderingOff = true;
            foreach (var collider in part.GetComponentsInChildren<Collider>(true))
                if (collider.GetComponentInParent<UnitPart>(true) == part)
                    collider.enabled = false;
            if (part is AeroPart aero)
                aero.UnregisterFromJob();
            part.enabled = false;
        }
        foreach (var body in bodies)
        {
            body.detectCollisions = false;
            body.useGravity = false;
            body.isKinematic = true;
        }
        // Keep the marked components for native systems that hold references and for subsequent F10 captures.
    }

    [HarmonyPatch]
    private static class SuppressDetachmentEffects
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(AeroPart), nameof(AeroPart.SpawnFragments));
            yield return AccessTools.DeclaredMethod(typeof(UnitPart), nameof(UnitPart.SpawnFragments));
            yield return AccessTools.DeclaredMethod(typeof(FuelTank), "FuelTank_OnDetach");
            yield return AccessTools.DeclaredMethod(typeof(MountedUnit), "MountedCargo_OnPartDetached");
            yield return AccessTools.DeclaredMethod(typeof(PartDamageTracker), "PartDamageTracker_OnPartDetached");
            yield return AccessTools.DeclaredMethod(typeof(ShipPart), nameof(ShipPart.Flood));
        }

        private static bool Prefix() => restoreDepth == 0;
    }

    [HarmonyPatch(typeof(LandingGear), "BreakWheel")]
    private static class CullWheel
    {
        private static void Prefix(LandingGear __instance, out AudioSource[] __state) =>
            __state = restoreDepth > 0 ? __instance.GetComponents<AudioSource>() : null;

        private static void Postfix(LandingGear __instance, AudioSource[] __state, Transform ___gearHinge)
        {
            if (__state == null)
                return;
            CampaignProgress.Try(RestorePatches.Log, "remove detached wheel debris", () =>
            {
                foreach (var source in __instance.GetComponents<AudioSource>().Except(__state))
                {
                    source.Stop();
                    UnityEngine.Object.Destroy(source);
                }
                if (___gearHinge != null)
                {
                    ___gearHinge.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(___gearHinge.gameObject);
                }
            });
        }
    }
}
