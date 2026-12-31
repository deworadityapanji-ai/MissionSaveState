using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;

namespace MissionSaveState;

internal sealed class UnitAmmo
{
    public string Definition { get; set; }
    public List<WeaponRounds> Weapons { get; set; }
    public List<CountermeasureRounds> Countermeasures { get; set; }
    public float? SortieScore { get; set; }

    internal bool HasData => Weapons.Count > 0 || Countermeasures.Count > 0 || SortieScore.HasValue;

    internal sealed class WeaponRounds
    {
        public string Kind { get; set; }
        public string Info { get; set; }
        public int? Station { get; set; }
        public int? Slot { get; set; }
        public int? Hardpoint { get; set; }
        public int? Ammo { get; set; }
        public int? Loaded { get; set; }
        public int? Magazines { get; set; }
        public float? ReloadSeconds { get; set; }
        public int? CurrentCell { get; set; }
    }

    internal sealed class CountermeasureRounds
    {
        public string Component { get; set; }
        public int? Ammo { get; set; }
    }

    internal static UnitAmmo Capture(string name, Unit unit, ManualLogSource log)
    {
        var result = new UnitAmmo
        {
            Definition = unit.definition.jsonKey,
            Weapons = new List<WeaponRounds>(),
            Countermeasures = new List<CountermeasureRounds>()
        };
        var seen = new HashSet<Weapon>();
        for (int station = 0; station < unit.weaponStations.Count; station++)
        for (int slot = 0; slot < unit.weaponStations[station].Weapons.Count; slot++)
        {
            var weapon = unit.weaponStations[station].Weapons[slot];
            if (!(weapon is Gun || weapon is MountedMissile || weapon is MissileLauncher || weapon is UnitCargo || weapon is MountedUnit)
                || weapon == null || !seen.Add(weapon))
                continue;
            CampaignProgress.Try(log, $"capture '{name}' weapon {station}/{slot}", () =>
            {
                var rounds = new WeaponRounds
                {
                    Kind = weapon.GetType().Name, Info = weapon.info?.name, Station = station, Slot = slot,
                    Hardpoint = HardpointOf(weapon)?.HardpointIndex, Ammo = weapon.ammo
                };
                // Cargo on its way down the ramp is off the count but not in the world yet, so it is still aboard.
                if (weapon is UnitCargo && (bool)AccessTools.Method(typeof(UnitCargo), "IsDeploying").Invoke(weapon, null))
                    rounds.Ammo++;
                result.Weapons.Add(rounds);
                if (weapon is Gun gun)
                {
                    CampaignProgress.Try(log, $"capture '{name}' gun magazine", () =>
                    {
                        rounds.Loaded = gun.GetAmmoLoaded();
                        rounds.Magazines = Read<int>(gun, "magazines");
                        rounds.ReloadSeconds = Math.Max(0f, Read<float>(gun, "timeUntilReload"));
                    });
                }
                else if (weapon is MissileLauncher launcher)
                    CampaignProgress.Try(log, $"capture '{name}' launcher cell", () => rounds.CurrentCell = Read<int>(launcher, "currentCell"));
            });
        }
        if (unit is Aircraft aircraft)
        {
            result.SortieScore = aircraft.sortieScore;
            CampaignProgress.Try(log, $"capture '{name}' countermeasures", () =>
            {
                foreach (var counter in CountermeasuresOf(aircraft))
                    CampaignProgress.Try(log, $"capture '{name}' countermeasure", () => result.Countermeasures.Add(
                        new CountermeasureRounds { Component = CountermeasureKey(counter, aircraft), Ammo = counter.ammo }));
            });
        }
        return result;
    }

    internal bool Apply(string name, Unit unit, ManualLogSource log)
    {
        if (Definition != null && Definition != unit.definition?.jsonKey)
            throw new InvalidOperationException("The unit definition does not match.");

        var stations = new HashSet<WeaponStation>();
        var seen = new HashSet<Weapon>();
        if (Weapons != null)
        {
            foreach (var rounds in Weapons)
            {
                CampaignProgress.Try(log, $"restore '{name}' weapon {rounds?.Station}/{rounds?.Slot}", () =>
                {
                    var (station, weapon) = FindWeapon(unit, rounds, seen);
                    seen.Add(weapon);
                    RestoreWeapon(weapon, rounds);
                    stations.Add(station);
                    if (weapon is MissileLauncher launcher && rounds.CurrentCell.HasValue)
                        CampaignProgress.Try(log, $"restore '{name}' launcher cell", () =>
                            RestoreLauncherCell(launcher, rounds.CurrentCell.Value));
                });
            }
        }
        foreach (var station in stations)
        {
            CampaignProgress.Try(log, $"refresh '{name}' station {station.Number}", () =>
            {
                // The game fires a station's missiles in order and rearms them from the end. A new station starts at the
                // first one, so every missile that was used before the save would cost a press that fires nothing.
                if (station.Weapons.Count > 0 && station.Weapons[0] is MountedMissile)
                    Write(station, "weaponIndex", station.Weapons.TakeWhile(weapon =>
                        weapon is MountedMissile && weapon.ammo == 0).Count());
                station.AccountAmmo();
                station.Reloading = station.Weapons.Any(weapon => weapon != null &&
                    (weapon is Gun && weapon.GetReloadProgress() > 0f || weapon is MissileLauncher && weapon.ammo == 0));
                station.Updated();
                if (unit.IsServer)
                    unit.SendRpcSyncAmmoCount(station.Number);
            });
        }
        if (!(unit is Aircraft aircraft))
            return stations.Count > 0;
        bool applied = CampaignProgress.ApplyFloat(log, $"'{name}' sortie score", SortieScore,
            value => aircraft.NetworksortieScore = value);
        if (Countermeasures == null || Countermeasures.Count == 0)
            return applied || stations.Count > 0;
        int counters = 0;
        CampaignProgress.Try(log, $"restore '{name}' countermeasure counts", () =>
            RestoreCountermeasures(name, aircraft, log, () => counters++));
        return applied || stations.Count > 0 || counters > 0;
    }

    private static (WeaponStation Station, Weapon Weapon) FindWeapon(Unit unit, WeaponRounds rounds, HashSet<Weapon> used)
    {
        if (rounds == null || !rounds.Ammo.HasValue)
            throw new InvalidOperationException("Missing weapon record or count.");

        bool Matches(Weapon weapon) => weapon != null && !used.Contains(weapon) && weapon.GetType().Name == rounds.Kind
            && weapon.info?.name == rounds.Info && HardpointOf(weapon)?.HardpointIndex == rounds.Hardpoint;

        if (rounds.Station >= 0 && rounds.Station < unit.weaponStations.Count)
        {
            var station = unit.weaponStations[rounds.Station.Value];
            if (rounds.Slot >= 0 && rounds.Slot < station.Weapons.Count && Matches(station.Weapons[rounds.Slot.Value]))
                return (station, station.Weapons[rounds.Slot.Value]);
        }
        // The game reorders a station as weapons are used. Weapons of one kind on one hardpoint are
        // interchangeable, so take any that no other record has claimed.
        if (rounds.Hardpoint >= 0)
            foreach (var station in unit.weaponStations)
                foreach (var weapon in station.Weapons)
                    if (Matches(weapon))
                        return (station, weapon);
        throw new InvalidOperationException("No matching weapon in the saved station and slot.");
    }

    private static void RestoreWeapon(Weapon weapon, WeaponRounds rounds)
    {
        int ammo = rounds.Ammo.Value;
        if (ammo < 0 || ammo > weapon.GetFullAmmo())
            throw new InvalidOperationException("Ammo is outside the mount's capacity.");
        switch (weapon)
        {
            case MountedMissile mounted:
                if (ammo == 0 && !Read<bool>(mounted, "fired"))
                {
                    AccessTools.Method(typeof(MountedMissile), "RemoveFromHardpoint").Invoke(mounted, null);
                    Write(mounted, "fired", true);
                    mounted.ammo = 0;
                    mounted.gameObject.SetActive(false);
                }
                break;
            case MountedUnit carried:
                if (ammo == 0)
                    carried.ForceRemoval();
                break;
            case UnitCargo cargo:
                // The plane spawns with its full load. The game takes out the units it would have deployed first,
                // and tells clients that join later to do the same.
                if (ammo < cargo.ammo)
                    cargo.SetAmmoLevel((float)ammo / cargo.GetFullAmmo());
                break;
            case Gun gun:
                if (!rounds.Loaded.HasValue || !rounds.Magazines.HasValue || !rounds.ReloadSeconds.HasValue)
                    throw new InvalidOperationException("Gun magazine state is incomplete.");
                int capacity = Read<int>(gun, "magazineCapacity");
                int loaded = rounds.Loaded.Value;
                int magazines = rounds.Magazines.Value;
                float reload = rounds.ReloadSeconds.Value;
                // Gun.Rearm counts the loaded magazine as a spare too, so a rearmed gun can report one over its maximum.
                int maxMagazines = Read<int>(gun, "maxMagazines");
                if (maxMagazines > 0 && magazines == maxMagazines + 1)
                    magazines = maxMagazines;
                if (loaded < 0 || loaded > capacity || magazines < 0 || magazines > maxMagazines
                    || !CampaignProgress.IsFinite(reload) || reload < 0f)
                    throw new InvalidOperationException("Invalid gun magazine state.");
                var hardpoint = HardpointOf(gun);
                if (hardpoint != null && ammo != gun.ammo)
                    hardpoint.ModifyMass((ammo - gun.ammo) * gun.info.massPerRound);
                Write(gun, "bulletsLoaded", loaded);
                Write(gun, "magazines", magazines);
                Write(gun, "timeUntilReload", reload);
                gun.ammo = ammo;
                if (reload > 0f)
                    gun.enabled = true;
                break;
            case MissileLauncher launcher:
                launcher.ammo = ammo;
                break;
            default:
                throw new InvalidOperationException("Unsupported weapon type.");
        }
    }

    private static void RestoreLauncherCell(MissileLauncher launcher, int cell)
    {
        var transforms = Read<UnityEngine.Transform[]>(launcher, "launchTransforms");
        int lastCell = transforms.Length > 0 ? transforms.Length - 1
            : Read<int>(launcher, "cellRows") * Read<int>(launcher, "cellColumns");
        if (cell < 0 || cell > lastCell)
            throw new InvalidOperationException("Launcher cell is outside the current layout.");
        Write(launcher, "currentCell", cell);
    }

    private void RestoreCountermeasures(string name, Aircraft aircraft, ManualLogSource log, Action onApplied)
    {
        var ejectors = CountermeasuresOf(aircraft).ToLookup(counter => CountermeasureKey(counter, aircraft));
        foreach (var record in Countermeasures)
        {
            CampaignProgress.Try(log, $"restore '{name}' countermeasure '{record?.Component}'", () =>
            {
                if (record?.Ammo == null)
                    throw new InvalidOperationException("Missing countermeasure count.");
                var ejector = ejectors[record.Component].Single();
                int capacity = ejector is FlareEjector flare ? flare.GetMaxAmmo() : ((ChaffEjector)ejector).GetMaxAmmo();
                if (record.Ammo < 0 || (capacity >= 0 && record.Ammo > capacity))
                    throw new InvalidOperationException("Countermeasure count is outside the ejector's capacity.");
                ejector.ammo = record.Ammo.Value;
                onApplied();
            });
        }
        var manager = aircraft.countermeasureManager;
        var stations = Read<IList>(manager, "countermeasureStations");
        foreach (var station in stations)
            CampaignProgress.Try(log, $"refresh '{name}' countermeasure station", () =>
                AccessTools.Method(station.GetType(), "CountAmmo").Invoke(station, new object[] { aircraft }));
        if (GameManager.IsLocalAircraft(aircraft) && manager.activeIndex < stations.Count)
            manager.UpdateHUD();
    }

    private static IEnumerable<Countermeasure> CountermeasuresOf(Aircraft aircraft) =>
        aircraft.GetComponentsInChildren<Countermeasure>(includeInactive: true)
            .Where(counter => counter is FlareEjector || counter is ChaffEjector);

    private static string CountermeasureKey(Countermeasure counter, Aircraft aircraft)
    {
        var path = new Stack<int>();
        for (var transform = counter.transform; transform != aircraft.transform && transform != null; transform = transform.parent)
            path.Push(transform.GetSiblingIndex());
        return counter.GetType().Name + ":" + string.Join("/", path);
    }

    private static Hardpoint HardpointOf(Weapon weapon) => Read<Hardpoint>(weapon, "hardpoint");
    private static T Read<T>(object target, string field) => (T)AccessTools.Field(target.GetType(), field).GetValue(target);
    private static void Write(object target, string field, object value) => AccessTools.Field(target.GetType(), field).SetValue(target, value);
}
