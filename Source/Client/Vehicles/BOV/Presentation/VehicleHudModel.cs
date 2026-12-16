using System;
using System.Globalization;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal readonly struct VehicleHudLabels
{
    internal readonly string Driver, Gunner, Commander, Vacant, Hull, Fuel, Gear;
    internal readonly string Safe, Ready, Reloading, Thermal, Day;
    internal static VehicleHudLabels Default => new("DRIVER", "GUNNER", "COMMANDER", "VACANT", "HULL",
        "FUEL", "GEAR", "SAFE", "READY", "RELOADING", "THERMAL", "DAY");
    internal VehicleHudLabels(string driver, string gunner, string commander, string vacant, string hull,
        string fuel, string gear, string safe, string ready, string reloading, string thermal, string day)
    {
        Driver = driver; Gunner = gunner; Commander = commander; Vacant = vacant; Hull = hull; Fuel = fuel;
        Gear = gear; Safe = safe; Ready = ready;
        Reloading = reloading; Thermal = thermal; Day = day;
    }
}

internal sealed class VehicleHudVehicle
{
    internal const int Entries = 3;
    internal static readonly VehicleHudVehicle Reference = new(VehicleClass.Tank, "VEHICLE", "МАШИНА", 0f, 120f, 300f, .35f, new Vector4(-380f, -230f, 380f, 60f),
        -260f, 260f, 40f, 6, 0, false, ["—", "—", "—"], ["—", "—", "—"], ["—", "—", "—"], new bool[Entries], "", "");

    internal readonly VehicleClass Class;
    internal readonly string Title, TitleRu, Loader, LoaderRu;
    internal readonly float TrunnionX, TrunnionHeight, MuzzleDistance, ElevationLimit, TrackStartX, TrackEndX, GroundY;
    internal readonly Vector4 ViewBounds;
    internal readonly int RoadWheels, MagazineCapacity;
    internal readonly bool Automatic;
    internal readonly string[] Codes, Names, NamesRu, Pairs = new string[Entries];
    internal readonly bool[] Explosive;
    private int lastReady = -1, lastReserve = -1, lastCapacity = -1;
    private bool lastRussian;
    private string magazine;

    internal VehicleHudVehicle(VehicleClass type, string title, string titleRu, float trunnionX, float trunnionHeight, float muzzleDistance, float elevationLimit, Vector4 viewBounds,
        float trackStartX, float trackEndX, float groundY, int roadWheels, int magazineCapacity, bool automatic, string[] codes, string[] names, string[] namesRu, bool[] explosive,
        string loader, string loaderRu)
    {
        Class = type; Title = title; TitleRu = titleRu; TrunnionX = trunnionX; TrunnionHeight = trunnionHeight; MuzzleDistance = muzzleDistance; ElevationLimit = elevationLimit;
        ViewBounds = viewBounds; TrackStartX = trackStartX; TrackEndX = trackEndX; GroundY = groundY; RoadWheels = roadWheels; MagazineCapacity = magazineCapacity;
        Automatic = automatic; Codes = codes; Names = names; NamesRu = namesRu; Explosive = explosive; Loader = loader; LoaderRu = loaderRu;
        for (int i = 0; i < Entries; i++) Pairs[i] = Codes[i] + ": ";
    }

    internal string Name(int entry, bool russian) => (uint)entry >= Entries ? "—" : russian ? NamesRu[entry] : Names[entry];

    internal string Magazine(int ready, int capacity, int reserve, bool russian)
    {
        if (ready == lastReady && reserve == lastReserve && capacity == lastCapacity && russian == lastRussian && magazine != null) return magazine;
        lastReady = ready; lastReserve = reserve; lastCapacity = capacity; lastRussian = russian;
        return magazine = (russian ? LoaderRu : Loader) + " " + ready.ToString(CultureInfo.InvariantCulture) + "/" + capacity.ToString(CultureInfo.InvariantCulture) +
            " · " + (russian ? "ЗАП " : "RES ") + reserve.ToString(CultureInfo.InvariantCulture);
    }

    internal Vector2 BarrelMidpoint(float elevation) =>
        new(TrunnionX - MathF.Cos(elevation) * MuzzleDistance * .5f, -TrunnionHeight - MathF.Sin(elevation) * MuzzleDistance * .5f);
}

internal readonly struct VehicleHudSnapshot
{
    internal readonly float Speed, Rpm, Fuel, Hull, Cooldown;
    internal readonly float Direction, GunElevation;
    internal readonly float EngineTemperatureC, BarrelTemperatureC;
    internal readonly float DialMaxSpeedKmh, RedlineRpm;
    internal readonly sbyte Gear;
    internal readonly byte Mode, Ap, He, Heat, CrewMask;
    internal readonly int Seat;
    internal readonly bool Thermal, HasModules, ReserveFeeding, HasReadyRound, TurretDetached, Starting, Running;
    internal readonly VehicleHudVehicle Vehicle;
    internal readonly byte MagazineCount;
    internal readonly int Ready, Reserve, ReadyCapacity;
    internal readonly VehicleModuleState Modules;
    internal readonly VehicleHitZone[] Zones;
    internal readonly string Driver, Gunner, Commander;
    internal readonly VehicleSeatRole Role;
    internal readonly byte TroopsAboard, TroopCapacity;
    internal readonly ulong PresentModules;
    internal readonly float HitFlash;

    internal VehicleHudSnapshot(float speed, float rpm, sbyte gear, float fuel, float hull, byte mode,
        byte ap, byte he, byte heat, float cooldown, int seat, byte crewMask, bool thermal,
        bool hasModules, VehicleModuleState modules, string driver, string gunner, string commander,
        float direction = 1f, float gunElevation = 0f, VehicleHitZone[] zones = null,
        float engineTemperatureC = 10f, float barrelTemperatureC = 10f,
        float dialMaxSpeedKmh = 65f, float redlineRpm = 3000f, byte magazineCount = 0, bool reserveFeeding = false, bool hasReadyRound = false, bool turretDetached = false, VehicleHudVehicle vehicle = null,
        int ready = -1, int reserve = -1, int readyCapacity = -1, VehicleSeatRole role = VehicleSeatRole.Driver,
        byte troopsAboard = 0, byte troopCapacity = 0, ulong presentModules = ulong.MaxValue, bool starting = false, bool running = false, float hitFlash = 0f)
    {
        Role = role; TroopsAboard = troopsAboard; TroopCapacity = troopCapacity; PresentModules = presentModules;
        Vehicle = vehicle ?? VehicleHudVehicle.Reference;
        TurretDetached = turretDetached;
        MagazineCount = magazineCount; ReserveFeeding = reserveFeeding; HasReadyRound = hasReadyRound;
        Speed = speed; Rpm = rpm; Gear = gear; Fuel = fuel; Hull = hull; Mode = mode; Ap = ap; He = he;
        Heat = heat; Cooldown = cooldown; Seat = seat; CrewMask = crewMask; Thermal = thermal;
        HasModules = hasModules; Modules = modules; Driver = driver; Gunner = gunner; Commander = commander;
        ReadyCapacity = readyCapacity >= 0 ? readyCapacity : Vehicle.MagazineCapacity;
        Ready = ready >= 0 ? ready : Math.Min(ReadyCapacity, (int)MagazineCount);
        Reserve = reserve >= 0 ? reserve : Math.Max(0, ap + he + heat - Ready);
        if (Vehicle.Automatic) { HasReadyRound = Ready > 0; ReserveFeeding = false; }
        Direction = direction < 0f ? -1f : 1f;
        GunElevation = gunElevation;
        Zones = zones;
        EngineTemperatureC = engineTemperatureC;
        BarrelTemperatureC = barrelTemperatureC;
        DialMaxSpeedKmh = float.IsFinite(dialMaxSpeedKmh) ? Math.Clamp(dialMaxSpeedKmh, 1, 360) : 60;
        RedlineRpm = float.IsFinite(redlineRpm) ? Math.Clamp(redlineRpm, 1, 20000) : 2500;
        Starting = starting; Running = running;
        HitFlash = float.IsFinite(hitFlash) ? Math.Clamp(hitFlash, 0f, 1f) : 0f;
    }

    internal bool Crew => (uint)Seat < 3u;

    internal byte Count(int slot) => slot switch { 0 => Ap, 1 => He, _ => Heat };
}
