using System.Collections.Generic;
using HarmonyLib;

namespace MissionSaveState;

internal static class NamedUnits
{
    private static readonly System.Reflection.FieldInfo Lookup =
        AccessTools.DeclaredField(typeof(UnitRegistry), "uniqueNameLookup");

    // The stock registry retains names even after their units are destroyed.
    internal static IReadOnlyDictionary<string, Unit> Registry =>
        (IReadOnlyDictionary<string, Unit>)Lookup.GetValue(null);
}
