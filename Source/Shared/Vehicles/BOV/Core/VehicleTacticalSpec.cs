using System;
using System.IO;
using System.Xml.Linq;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal sealed class VehicleTacticalSpec
{
    internal const float MinimumSmokeInterval = 1f, MaximumSmokeSeconds = 120f;
    internal readonly float TraverseSpeed, TraverseAcceleration, HatchSeconds, ReloadSeconds;
    internal readonly bool TraverseRequiresPower;
    internal readonly VehicleModuleId TraverseModule;
    internal readonly float GunInterval, GunHeat, GunCooling, GunDamage, GunRange, WreckClearSeconds;
    internal readonly float SmokeRadius, SmokeSeconds, SmokeInterval, ConcussionRecovery, RecoilStroke, RecoilFrequency;
    internal readonly int GunCapacity, MachineGunTracerInterval;
    internal readonly float MachineGunTracerSeconds;
    internal readonly byte MachineGunTracer;
    internal readonly float CookoffVentSeconds, CookoffTurretSeconds, CookoffMaximumRadius;
    internal readonly Vector3 MachineGunTrunnion, MachineGunAxis;
    internal readonly float MachineGunTraverseSpeed, MachineGunTraverseAcceleration, MachineGunElevationSpeed;
    internal readonly bool CommanderGun;
    internal readonly bool RemoteMount;
    internal readonly VehicleModuleId? MachineGunModule;
    internal readonly bool MachineGunRequiresPower;
    internal readonly VehicleActiveProtectionKind ActiveProtection;
    internal readonly float MachineGunPenetration;
    internal readonly float MachineGunExplosiveRadius, MachineGunExplosiveDamage;
    internal readonly VehicleBulletSpec CommanderBullet;
    internal readonly float MachineGunDepression, MachineGunElevation, MachineGunBarrelLength, MachineGunVelocity, MachineGunBulletMass, MachineGunDrag, MachineGunSpread;
    internal VehicleTacticalSpec(XElement e)
    {
        TraverseSpeed = Read(e, "traverseSpeed", .45f, .01f, 3);
        TraverseAcceleration = Read(e, "traverseAcceleration", .8f, .01f, 10);
        TraverseRequiresPower = (string)e?.Attribute("traverseRequiresPower") == "true";
        string drive = (string)e?.Attribute("traverseModule");
        TraverseModule = VehicleModuleId.Turret;
        if (drive != null && (!Enum.TryParse(drive, out TraverseModule) || TraverseModule >= VehicleModuleId.Count))
            throw new InvalidDataException("Unknown traverse drive module " + drive);
        HatchSeconds = Read(e, "hatchSeconds", .65f, .2f, 5);
        ReloadSeconds = Read(e, "reloadSeconds", 4, 1, 30);
        GunCapacity = e?.Attribute("gunCapacity") == null ? 150 : VehicleModelData.Integer(e, "gunCapacity", 1, 150);
        GunInterval = Read(e, "gunInterval", .1f, .05f, 1);
        GunHeat = Read(e, "gunHeat", .035f, .001f, 1);
        GunCooling = Read(e, "gunCooling", .08f, .001f, 1);
        GunDamage = Read(e, "gunDamage", 24, 1, 100);
        GunRange = Read(e, "gunRangeMetres", 3800, 100, 8000);
        WreckClearSeconds = Read(e, "wreckClearSeconds", 30, 5, 300);
        SmokeRadius = Read(e, "smokeRadius", 340, 50, 1500);
        SmokeSeconds = Read(e, "smokeSeconds", 30, 5, MaximumSmokeSeconds);
        SmokeInterval = Read(e, "smokeInterval", 3, MinimumSmokeInterval, 30);
        ConcussionRecovery = Read(e, "concussionRecovery", .15f, .01f, 1);
        RecoilStroke = Read(e, "recoilStroke", 65, 10, 160);
        RecoilFrequency = Read(e, "recoilFrequency", 12, 3, 30);
        CookoffVentSeconds = Read(e, "cookoffVentSeconds", .25f, .05f, 3);
        CookoffTurretSeconds = Read(e, "cookoffTurretSeconds", .9f, CookoffVentSeconds + .1f, 8);
        CookoffMaximumRadius = Read(e, "cookoffMaximumRadius", 1200, 200, 2000);
        if (e?.Attribute("machineGunPivotX") != null)
            MachineGunTrunnion = new Vector3(VehicleModelData.Number(e, "machineGunPivotX", -4000, 4000), VehicleModelData.Number(e, "machineGunPivotY", 0, 4000),
                VehicleModelData.Number(e, "machineGunPivotZ", -4000, 4000));
        if (e?.Attribute("machineGunAxisX") != null)
            MachineGunAxis = new Vector3(VehicleModelData.Number(e, "machineGunAxisX", -4000, 4000), 0, VehicleModelData.Number(e, "machineGunAxisZ", -4000, 4000));
        MachineGunTraverseSpeed = Read(e, "machineGunTraverseSpeed", 2.8f, .1f, 8);
        MachineGunTraverseAcceleration = Read(e, "machineGunTraverseAcceleration", 9, .1f, 40);
        MachineGunElevationSpeed = Read(e, "machineGunElevationSpeed", 1.7f, .1f, 5);
        MachineGunDepression = Read(e, "machineGunDepression", .18f, 0, .6f);
        MachineGunElevation = Read(e, "machineGunElevation", 1.05f, .1f, 1.5f);
        MachineGunBarrelLength = Read(e, "machineGunBarrelLength", 1.25f, .3f, 2);
        MachineGunVelocity = Read(e, "machineGunVelocity", 850, 100, 1500);
        MachineGunBulletMass = Read(e, "machineGunBulletMass", .048f, .002f, 1);
        MachineGunDrag = Read(e, "machineGunDrag", .00028f, 0, .005f);
        MachineGunSpread = Read(e, "machineGunSpread", .0015f, 0, .03f);
        MachineGunTracerInterval = e?.Attribute("machineGunTracerInterval") == null ? 4 : VehicleModelData.Integer(e, "machineGunTracerInterval", 1, 10);
        MachineGunTracerSeconds = Read(e, "machineGunTracerSeconds", 3.2f, .2f, 10);
        MachineGunTracer = VehicleBulletSpec.ParseTracer((string)e?.Attribute("machineGunTracer"));
        MachineGunPenetration = Read(e, "machineGunPenetration", 12, 0, 60);
        CommanderGun = (string)e?.Attribute("commanderGun") != "false";
        RemoteMount = CommanderGun && (string)e?.Attribute("commanderGunRemote") == "true";
        MachineGunRequiresPower = (string)e?.Attribute("machineGunRequiresPower") == "true";
        if ((string)e?.Attribute("machineGunModule") is { } gunModule)
        {
            if (!Enum.TryParse(gunModule, out VehicleModuleId module) || module >= VehicleModuleId.Count || VehicleModuleState.IsCrew(module))
                throw new InvalidDataException("Unknown independent weapon module " + gunModule);
            MachineGunModule = module;
        }
        ActiveProtection = (string)e?.Attribute("activeProtection") switch
        {
            null or "" or "none" => VehicleActiveProtectionKind.None,
            "arena" => VehicleActiveProtectionKind.Arena,
            _ => throw new InvalidDataException("Unknown active protection")
        };
        if (CommanderGun && (e?.Attribute("machineGunPivotX") == null || e.Attribute("machineGunAxisX") == null))
            throw new InvalidDataException("A commander's machine gun needs machineGunPivotX/Y/Z and machineGunAxisX/Z (Tools/author_machine_gun_mount.py)");
        MachineGunExplosiveRadius = Read(e, "machineGunExplosiveRadius", 0, 0, 600);
        MachineGunExplosiveDamage = MachineGunExplosiveRadius > 0 ? Read(e, "machineGunExplosiveDamage", 0, 1, 200) : 0;
        CommanderBullet = new VehicleBulletSpec(this);
    }
    private static float Read(XElement e, string name, float fallback, float minimum, float maximum)
        => e?.Attribute(name) == null ? fallback : VehicleModelData.Number(e, name, minimum, maximum);
}

internal enum VehicleActiveProtectionKind : byte { None = 0, Arena = 1 }
