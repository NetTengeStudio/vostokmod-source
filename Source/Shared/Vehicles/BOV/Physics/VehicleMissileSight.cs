using System;
using Barotrauma;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Core;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleMissileSight
{
    internal const float VisibilitySeconds = .05f, MinimumLinkTransmission = .05f;

    internal static bool Beam(Item launcher, out GuidanceBeam beam) => Beam(launcher, launcher?.GetComponent<VostokVehicleComponent>(), out beam);

    internal static bool Beam(Item launcher, VostokVehicleComponent tracked, out GuidanceBeam beam)
    {
        beam = default;
        if (tracked == null || launcher is not { Removed: false }) return false;
        VehicleSensorSystem.Refresh(launcher, tracked, tracked.Sensors);
        if (!Transmitter(launcher, tracked)) return false;
        if (tracked.Sensors.Spec.Sight != null)
            return tracked.Sensors.SightHealth >= .25f && VehicleSensorFrames.Beam(launcher, tracked, out beam);
        VehicleGunGeometry gun = VehicleGeometry.For(launcher).Gun;
        float elevation = Plugin.GetLocalGunElevation(launcher.ID);
        Vector2 origin = ConvertUnits.ToSimUnits(gun.WorldMountPivot(launcher));
        beam = new GuidanceBeam(origin, gun.BarrelDirection(launcher, elevation), tracked.Tactical.TurretRate,
            launcher.body.FarseerBody.GetLinearVelocityFromWorldPoint(origin - (launcher.Submarine?.SimPosition ?? Vector2.Zero)) + (launcher.Submarine?.Velocity ?? Vector2.Zero));
        return beam.Valid;
    }

    internal static VehicleSightLine Of(Item launcher) =>
        Beam(launcher, out GuidanceBeam beam) ? new VehicleSightLine(beam.Origin, beam.Direction) : default;

    internal static bool LinkClear(Item launcher, VostokVehicleComponent tracked, in GuidanceBeam beam, Vector2 missile, CommandLink link)
    {
        if (!beam.Valid || tracked == null || launcher is not { Removed: false }) return false;
        float scale = VehicleWorldScale.Range;
        float range = Vector2.Distance(beam.Origin, missile) / scale;
        float chord = Seekers.SmokeChord(beam.Origin, missile, VehicleCombatWorld.Smoke) / scale;
        SensorBand band = link == CommandLink.LaserBeam ? SensorBand.Laser : SensorBand.MidInfrared;
        if (CombatPhysics.Transmission(band, range, chord, VehicleCombatWorld.Weather) < MinimumLinkTransmission) return false;
        return tracked.MissileSightClearance.HasLineOfSight(ConvertUnits.ToDisplayUnits(beam.Origin), ConvertUnits.ToDisplayUnits(missile), null, launcher);
    }

    private static bool Transmitter(Item launcher, VostokVehicleComponent tracked)
    {
        return launcher is { Removed: false, Condition: > 0f, body: { Enabled: true } } && tracked != null &&
            (!tracked.TurretDetached || tracked.Sensors.Spec.Sight != null && tracked.Sensors.Spec.SightMount == SensorMount.Hull) &&
            tracked.Modules.Condition(tracked.Sensors.Spec.Sight != null ? tracked.Sensors.Spec.SightModule : VehicleModuleId.Optics) < VehicleModuleCondition.Disabled &&
            tracked.Modules.Condition(VehicleModuleId.Electrical) < VehicleModuleCondition.Disabled &&
            VehicleSensorSystem.Supply(launcher, tracked, out _) &&
            VostokVehicleRiderComponent.WeaponOperator(launcher) is { Removed: false, IsDead: false, IsIncapacitated: false };
    }
}
