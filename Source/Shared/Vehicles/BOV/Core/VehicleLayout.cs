using System;
using System.Collections.Generic;
using System.IO;
using System.Xml.Linq;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal sealed class VehicleLoadingSpec
{
    internal readonly VehicleAmmunitionStowage Stowage;
    internal readonly int Loaders;
    internal readonly float UnassistedFactor;
    internal readonly bool Stationary;

    internal VehicleLoadingSpec(XElement weapon)
    {
        Stowage = ((string)weapon.Attribute("stowage") ?? "exposed") switch
        {
            "exposed" => VehicleAmmunitionStowage.Exposed, "isolated" => VehicleAmmunitionStowage.Isolated, "belts" => VehicleAmmunitionStowage.Belts,
            _ => throw new InvalidDataException("Unknown ammunition stowage")
        };
        Loaders = weapon.Attribute("loaders") == null ? 0 : VehicleModelData.Integer(weapon, "loaders", 0, VehicleSeats.Max - VehicleSeats.Stations);
        UnassistedFactor = Loaders == 0 ? 1 : VehicleModelData.Number(weapon, "unassistedFactor", 1, 6);
        Stationary = (string)weapon.Attribute("stationary") == "true";
    }

    internal float Reload(float nominal, int workingLoaders)
    {
        if (Loaders == 0) return nominal;
        float factor = workingLoaders <= 0 ? UnassistedFactor : MathF.Min(UnassistedFactor, Loaders / (float)Math.Min(workingLoaders, Loaders));
        return MathF.Min(nominal * factor, VehicleWeaponLimits.MaximumReloadSeconds);
    }
}

internal readonly struct VehicleSeatSpec
{
    internal readonly VehicleSeatRole Role;
    internal readonly VehicleEntryKind Entry;
    internal readonly Vector3 Hatch;
    internal readonly Vector3 Seating;
    internal readonly bool Turret;
    internal readonly HatchHinge Hinge;
    internal readonly float Headroom, SeatDepth;
    internal readonly float CrashStroke;
    internal readonly float SlideTravel;
    internal readonly bool Restrained;

    internal VehicleSeatSpec(VehicleSeatRole role, VehicleEntryKind entry, Vector3 hatch, bool turret, HatchHinge hinge, float headroom, float seatDepth = 0f,
        float crashStroke = 0f, bool restrained = false, float slideTravel = 0f, Vector2 seating = default)
    { Role = role; Entry = entry; Hatch = hatch; Turret = turret; Hinge = hinge; Headroom = headroom; SeatDepth = seatDepth; CrashStroke = crashStroke; Restrained = restrained; SlideTravel = slideTravel; Seating = new Vector3(seating, seatDepth); }

    internal static int AddressablePassengers(ReadOnlySpan<VehicleSeatSpec> layout, Span<int> seats)
    {
        int count = 0, addressable = Math.Min(layout.Length, seats.Length);
        for (int seat = 0; seat < addressable; seat++)
            if (layout[seat].Role == VehicleSeatRole.Passenger) seats[count++] = seat;
        return count;
    }

    internal static VehicleSeatSpec[] Parse(XElement access, XElement crew, float widthDisplay)
    {
        var points = new List<XElement>(VehicleModelData.Child(access, "Hatches").Elements("Point"));
        if (points.Count < VehicleSeats.MinimumCrew || points.Count > VehicleSeats.Max) throw new InvalidDataException("Invalid seat count");
        var roles = new List<VehicleSeatRole> { VehicleSeatRole.Driver, VehicleSeatRole.Gunner, VehicleSeatRole.Commander };
        roles.RemoveRange(Math.Min(points.Count, VehicleSeats.Stations), VehicleSeats.Stations - Math.Min(points.Count, VehicleSeats.Stations));
        if (crew != null)
            foreach (XElement seat in crew.Elements("Seat"))
                roles.Add(VehicleModelData.Text(seat, "role") switch
                {
                    "loader" => VehicleSeatRole.Loader,
                    "passenger" => VehicleSeatRole.Passenger,
                    "engineer" => VehicleSeatRole.Engineer,
                    _ => throw new InvalidDataException("Unknown seat role")
                });
        if (roles.Count != points.Count && !points.TrueForAll(point => point.Attribute("role") != null)) throw new InvalidDataException("Crew roles do not match the hatch list");
        var seats = new VehicleSeatSpec[points.Count];
        for (int i = 0; i < seats.Length; i++)
        {
            XElement p = points[i];
            float z = p.Attribute("z") != null ? VehicleModelData.Number(p, "z") : i == 0 ? 0 : widthDisplay * (i == 2 ? .22f : -.22f);
            string mount = (string)p.Attribute("mount") ?? (i == 0 ? "hull" : "turret");
            if (mount != "hull" && mount != "turret") throw new InvalidDataException("Unknown hatch mount");
            string entry = (string)p.Attribute("entry") ?? "hatch";
            if (entry != "hatch" && entry != "door") throw new InvalidDataException("Unknown entry kind");
            VehicleSeatRole role = p.Attribute("role") is { } explicitRole ? ParseRole(explicitRole.Value) : roles[i];
            HatchHinge hinge = MeshArticulation.ParseHinge((string)p.Attribute("hinge"), entry == "door");
            seats[i] = new VehicleSeatSpec(role, entry == "door" ? VehicleEntryKind.Door : VehicleEntryKind.Hatch,
                new Vector3(VehicleModelData.Number(p, "x"), VehicleModelData.Number(p, "y"), z), mount == "turret",
                hinge,
                p.Attribute("headroom") != null ? VehicleModelData.Number(p, "headroom") : float.NaN,
                p.Attribute("seatz") != null ? VehicleModelData.Number(p, "seatz") : 0f,
                p.Attribute("crashStrokeMetres") != null ? VehicleModelData.Number(p, "crashStrokeMetres", 0f, 1f) : 0f,
                (string)p.Attribute("restrained") == "true",
                hinge == HatchHinge.Slide ? VehicleModelData.Number(p, "slideTravelMetres", .1f, 5f) : 0f,
                new Vector2(VehicleModelData.Number(p, "seatx"), VehicleModelData.Number(p, "seaty")));
        }
        return seats;
    }

    private static VehicleSeatRole ParseRole(string role) => role switch
    {
        "driver" => VehicleSeatRole.Driver, "gunner" => VehicleSeatRole.Gunner, "commander" => VehicleSeatRole.Commander,
        "loader" => VehicleSeatRole.Loader, "passenger" => VehicleSeatRole.Passenger, "engineer" => VehicleSeatRole.Engineer,
        _ => throw new InvalidDataException("Unknown seat role")
    };
}

internal sealed class VehicleMobilitySpec
{
    internal readonly VehicleMobilityKind Kind;
    internal readonly float TurnRadius;
    internal readonly bool Amphibious;
    internal readonly float SwimSpeed, JetThrust, Draught;
    internal readonly float SoftRolling = 1, SoftGrip = 1, HardRolling = 1;

    internal VehicleMobilitySpec(XElement e)
    {
        string kind = e == null ? "tracked" : VehicleModelData.Text(e, "type");
        Kind = kind switch
        {
            "tracked" => VehicleMobilityKind.Tracked, "wheeled" => VehicleMobilityKind.Wheeled, "rotorcraft" => VehicleMobilityKind.Rotorcraft,
            _ => throw new InvalidDataException("Unknown mobility type")
        };
        TurnRadius = Kind == VehicleMobilityKind.Wheeled ? VehicleModelData.Number(e, "turnRadius", 2, 40) : 0;
        if (Kind == VehicleMobilityKind.Wheeled)
        {
            SoftRolling = VehicleModelData.Number(e, "softRolling", 1, 4);
            SoftGrip = VehicleModelData.Number(e, "softGrip", .2f, 1);
            HardRolling = VehicleModelData.Number(e, "hardRolling", .2f, 1);
        }
        Amphibious = e?.Attribute("amphibious") is { } a && a.Value == "true";
        if (Amphibious)
        {
            SwimSpeed = VehicleModelData.Number(e, "swimSpeed", .2f, 6);
            JetThrust = VehicleModelData.Number(e, "jetThrust", 100, 200000);
            Draught = VehicleModelData.Number(e, "draught", .1f, 3);
        }
    }
}

internal static class VehicleAutomaticStations { internal const int Count = 2; }

internal sealed class VehicleBulletSpec
{
    internal readonly string Code, Name, NameRu;
    internal readonly float Velocity, Mass, Drag, Damage, PenetrationMm, Range, ExplosiveRadius, ExplosiveDamage;
    internal readonly int TracerInterval;
    internal readonly byte Tracer;

    internal static byte ParseTracer(string value) => value switch
    {
        null or "red" => 0,
        "green" => 1,
        "white" => 2,
        _ => throw new InvalidDataException("Unknown tracer colour " + value)
    };

    internal VehicleBulletSpec(XElement e)
    {
        Code = VehicleModelData.Text(e, "code"); Name = VehicleModelData.Text(e, "name"); NameRu = VehicleModelData.Text(e, "nameRu");
        if (Code.Length > 6) throw new InvalidDataException("Belt code is limited to six characters");
        Velocity = VehicleModelData.Number(e, "velocity", 100, 2000); Mass = VehicleModelData.Number(e, "massKg", .002f, 1);
        Drag = VehicleModelData.Number(e, "drag", 0, .005f); Damage = VehicleModelData.Number(e, "damage", 1, 400);
        PenetrationMm = VehicleModelData.Number(e, "penetrationMm", 0, 200); Range = VehicleModelData.Number(e, "rangeMetres", 100, 8000);
        TracerInterval = VehicleModelData.Integer(e, "tracerInterval", 1, 10);
        Tracer = ParseTracer((string)e.Attribute("tracer"));
        if (e.Attribute("explosiveRadius") != null)
        {
            ExplosiveRadius = VehicleModelData.Number(e, "explosiveRadius", 10, 600);
            ExplosiveDamage = VehicleModelData.Number(e, "explosiveDamage", 1, 200);
        }
    }

    internal VehicleBulletSpec(VehicleTacticalSpec tactical)
    {
        Code = "MG"; Name = "machine gun"; NameRu = "пулемёт";
        Velocity = tactical.MachineGunVelocity; Mass = tactical.MachineGunBulletMass; Drag = tactical.MachineGunDrag;
        Damage = tactical.GunDamage; PenetrationMm = tactical.MachineGunPenetration; Range = tactical.GunRange;
        ExplosiveRadius = tactical.MachineGunExplosiveRadius; ExplosiveDamage = tactical.MachineGunExplosiveDamage;
        TracerInterval = tactical.MachineGunTracerInterval; Tracer = tactical.MachineGunTracer;
    }
}

internal sealed class VehicleAutomaticSpec
{
    internal const int MaximumBelts = 2;
    internal readonly VehicleBulletSpec[] Belts;
    internal readonly string Name, NameRu;
    internal readonly int Box, Reserve;
    internal readonly float Interval, Spread, HeatPerShot, Cooling, ReloadSeconds, SwitchSeconds, MuzzleAlong, MuzzleDrop;
    internal readonly Vector3[] MuzzleOffsets;
    internal float MuzzleRun(VehicleGunGeometry gun)=>float.IsNaN(MuzzleAlong) ? gun.MuzzleDistance : MuzzleAlong;

    internal VehicleAutomaticSpec(XElement e)
    {
        Name = VehicleModelData.Text(e, "name"); NameRu = VehicleModelData.Text(e, "nameRu");
        var belts = new List<VehicleBulletSpec>(MaximumBelts);
        foreach (XElement belt in e.Elements("Belt")) belts.Add(new VehicleBulletSpec(belt));
        if (belts.Count is < 1 or > MaximumBelts) throw new InvalidDataException("An automatic weapon feeds one or two belts");
        Belts = belts.ToArray();
        Box = VehicleModelData.Integer(e, "box", 10, 2000); Reserve = VehicleModelData.Integer(e, "reserve", 0, 8000);
        Interval = VehicleModelData.Number(e, "interval", .005f, 2); Spread = VehicleModelData.Number(e, "spread", 0, .03f);
        HeatPerShot = VehicleModelData.Number(e, "heatPerShot", .0005f, .5f); Cooling = VehicleModelData.Number(e, "cooling", .001f, 2);
        ReloadSeconds = VehicleModelData.Number(e, "reloadSeconds", 1, 60);
        SwitchSeconds = Belts.Length > 1 ? VehicleModelData.Number(e, "switchSeconds", .1f, 10) : 0;
        MuzzleAlong = e.Attribute("muzzleAlong")==null ? float.NaN : VehicleModelData.Number(e, "muzzleAlong", 0, 3000);
        MuzzleDrop = VehicleModelData.Number(e, "muzzleDrop", -300, 300);
        int muzzles=0;
        foreach(XElement muzzle in e.Elements("Muzzle")) muzzles++;
        if(muzzles>8) throw new InvalidDataException("An automatic weapon supports at most eight barrels");
        MuzzleOffsets=muzzles==0 ? Array.Empty<Vector3>() : new Vector3[muzzles];
        int index=0;
        foreach(XElement muzzle in e.Elements("Muzzle"))
            MuzzleOffsets[index++]=new Vector3(VehicleModelData.Number(muzzle,"x",-3000,3000),VehicleModelData.Number(muzzle,"y",-3000,3000),VehicleModelData.Number(muzzle,"z",-3000,3000));
    }
}

internal sealed class VehicleArtillerySpec
{
    internal readonly float[] ChargeVelocity;
    internal readonly string[] ChargeNames, ChargeNamesRu;
    internal readonly float MaximumRangeMetres, LayingTolerance;

    internal VehicleArtillerySpec(XElement e)
    {
        var velocities = new List<float>(); var names = new List<string>(); var namesRu = new List<string>();
        foreach (XElement charge in e.Elements("Charge"))
        {
            velocities.Add(VehicleModelData.Number(charge, "velocityFactor", .1f, 1));
            names.Add(VehicleModelData.Text(charge, "name")); namesRu.Add(VehicleModelData.Text(charge, "nameRu"));
        }
        if (velocities.Count is < 1 or > 8) throw new InvalidDataException("A howitzer needs one to eight charges");
        for (int i = 1; i < velocities.Count; i++)
            if (velocities[i] >= velocities[i - 1]) throw new InvalidDataException("Charges must be ordered from full to weakest");
        ChargeVelocity = velocities.ToArray(); ChargeNames = names.ToArray(); ChargeNamesRu = namesRu.ToArray();
        MaximumRangeMetres = VehicleModelData.Number(e, "maximumRangeMetres", 500, 60000);
        LayingTolerance = VehicleModelData.Number(e, "layingTolerance", .0005f, .05f);
    }
}
