using System.Collections.Generic;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

internal sealed class VehicleHudWeapons
{
    internal const int Entries = 3;
    internal readonly string[] Codes = new string[Entries], Pairs = new string[Entries], Names = new string[Entries], NamesRu = new string[Entries];
    internal readonly bool[] Explosive = new bool[Entries];
    internal readonly bool Automatic;
    private static readonly Dictionary<VehicleGeometry, VehicleHudWeapons> Cache = new();

    private VehicleHudWeapons(VehicleGeometry geometry)
    {
        VehicleAutomaticSpec main = geometry.Automatic[(int)VehicleAutomaticStation.Main];
        Automatic = main != null;
        for (int i = 0; i < Entries; i++) Codes[i] = Names[i] = NamesRu[i] = "—";
        Loader = geometry.LoaderName; LoaderRu = geometry.LoaderNameRu;
        if (Automatic)
        {
            for (int belt = 0; belt < main.Belts.Length; belt++) Set(belt, main.Belts[belt]);
            if (geometry.Automatic[(int)VehicleAutomaticStation.Coaxial] is { } coaxial) Set(Entries - 1, coaxial.Belts[0]);
            Loader = main.Name; LoaderRu = main.NameRu;
            FinishPairs();
            return;
        }
        if (!VehicleProjectileCatalog.TryGetVehicle(geometry.VehiclePrefab, out VehicleBodyDefinition definition)) return;
        for (byte mode = 1; mode <= definition.ShellSlots; mode++)
        {
            string prefab = definition.Prefab(mode);
            if (VehicleProjectileCatalog.TryGetLabel(prefab, out VehicleAmmunitionLabel label))
            { Codes[mode - 1] = label.Code; Names[mode - 1] = label.Name; NamesRu[mode - 1] = label.NameRu; }
            Explosive[mode - 1] = VehicleProjectileCatalog.TryGetForPrefab(prefab, out VehicleProjectileSpec spec) && spec.Type != VehicleAmmunitionType.Apfsds;
        }
        FinishPairs();
    }

    private void FinishPairs() { for (int i = 0; i < Entries; i++) Pairs[i] = Codes[i] + ": "; }

    internal readonly string Loader, LoaderRu;
    private int lastReady = -1, lastReserve = -1;
    private bool lastRussian;
    private string magazine;

    internal string Magazine(int ready, int capacity, int reserve)
    {
        bool russian = VehicleClientSettings.Russian;
        if (ready == lastReady && reserve == lastReserve && russian == lastRussian && magazine != null) return magazine;
        lastReady = ready; lastReserve = reserve; lastRussian = russian;
        return magazine = (russian ? LoaderRu : Loader) + " " + ready + "/" + capacity + " · " + (russian ? "ЗАП " : "RES ") + reserve;
    }

    private void Set(int entry, VehicleBulletSpec bullet)
    { Codes[entry] = bullet.Code; Names[entry] = bullet.Name; NamesRu[entry] = bullet.NameRu; Explosive[entry] = bullet.ExplosiveRadius > 0; }

    internal string Name(int entry) => (uint)entry >= Entries ? "—" : VehicleClientSettings.Russian ? NamesRu[entry] : Names[entry];

    internal static VehicleHudWeapons For(VehicleGeometry geometry)
    {
        if (Cache.TryGetValue(geometry, out VehicleHudWeapons weapons)) return weapons;
        weapons = new VehicleHudWeapons(geometry);
        Cache.Add(geometry, weapons);
        return weapons;
    }

    internal static void Reset() { Cache.Clear(); Vehicles.Clear(); }

    private static readonly Dictionary<VehicleGeometry, VehicleHudVehicle> Vehicles = new();

    internal static VehicleHudVehicle Vehicle(VehicleGeometry geometry)
    {
        if (Vehicles.TryGetValue(geometry, out VehicleHudVehicle vehicle)) return vehicle;
        VehicleHudWeapons weapons = For(geometry);
        float start = geometry.RoadWheelCount > 0 ? geometry.LeftWheels[0].X : 0f, end = geometry.RoadWheelCount > 0 ? geometry.LeftWheels[^1].X : 0f;
        vehicle = new VehicleHudVehicle(geometry.Class, geometry.Title, geometry.TitleRu, geometry.Gun.TrunnionX, geometry.Gun.TrunnionHeight, geometry.Gun.MuzzleDistance,
            geometry.Gun.ElevationLimit, geometry.ViewBounds, start, end, geometry.GroundY, geometry.RoadWheelCount, geometry.MagazineCapacity, weapons.Automatic,
            weapons.Codes, weapons.Names, weapons.NamesRu, weapons.Explosive, weapons.Loader, weapons.LoaderRu);
        Vehicles.Add(geometry, vehicle);
        return vehicle;
    }
}
