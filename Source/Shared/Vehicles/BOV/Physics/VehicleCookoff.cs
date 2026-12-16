using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleCookoff
{
    private const float ChargeCasingKg = 60f, CasingPerRoundKg = 7f;

    internal static void Blow(Item vehicle, VostokVehicleComponent tracked, int rounds)
    {
        if (GameMain.NetworkMember?.IsClient == true || tracked.TurretDetached || rounds <= 0 ||
            tracked.Spec.Geometry.Loading.Stowage != VehicleAmmunitionStowage.Exposed || TurretMassKg(vehicle) <= 0f) return;
        VehicleTacticalState state = tracked.Tactical;
        if (state.CookoffAge >= 0 && state.CookoffStage >= 2) return;
        state.CookoffRounds = Math.Max(state.CookoffRounds, Math.Max(1, rounds));
        state.CookoffAge = MathF.Max(state.CookoffAge, tracked.Spec.Geometry.Tactical.CookoffTurretSeconds);
        state.CookoffStage = Math.Max(state.CookoffStage, 1);
        tracked.IgnitionOn = false;
        vehicle.Condition = 0f;
        state.Revision++;
    }

    internal static float StageSeconds(VehicleTacticalSpec spec, int stage) => stage switch
    {
        <= 0 => 0,
        1 => spec.CookoffVentSeconds,
        2 => spec.CookoffTurretSeconds,
        _ => spec.CookoffTurretSeconds + (stage - 1) * .65f
    };

    internal static void Step(Item vehicle, VostokVehicleComponent tracked, float dt)
    {
        VehicleTacticalState state = tracked.Tactical;
        if (GameMain.NetworkMember?.IsClient == true || state.CookoffAge < 0 || !float.IsFinite(dt) || dt <= 0) return;
        state.CookoffAge = MathF.Min(60, state.CookoffAge + MathF.Min(dt, .1f));
        VehicleTacticalSpec spec = tracked.Spec.Geometry.Tactical;
        float time = state.CookoffAge;
        if (state.CookoffStage == 0 && time >= spec.CookoffVentSeconds)
        {
            state.CookoffStage = 1;
            VehicleExplosion.Apply(new Explosion(220, 8, 16, 25, 12), vehicle.WorldPosition, vehicle);
            Announce(vehicle, state);
        }
        if (state.CookoffStage == 1 && time >= spec.CookoffTurretSeconds)
        {
            state.CookoffStage = 2;
            Detonate(vehicle, tracked, state, spec);
            Announce(vehicle, state);
        }
        if (state.CookoffStage >= 2 && !tracked.TurretDetached && !state.TurretRetained && time >= spec.CookoffTurretSeconds + .22f)
            ThrowTurret(vehicle, tracked, state);
        if (state.CookoffStage is >= 2 and < 5)
        {
            uint seed = (uint)vehicle.ID * 747796405u + (uint)state.CookoffStage * 2891336453u;
            seed ^= seed >> 16;
            float at = StageSeconds(spec, state.CookoffStage + 1) + (seed & 255) / 1024f;
            if (time < at) return;
            state.CookoffStage++;
            if (state.CookoffRounds > 1)
            {
                float side = (seed & 1) == 0 ? -1 : 1;
                Vector2 point = VehicleAccessGeometry.World(vehicle,
                    new(tracked.Spec.Geometry.Gun.MountX + side * 75, tracked.Spec.Geometry.HullHeight * .65f));
                VehicleExplosion.Apply(new Explosion(260, 12, 20, 28, 12), point, vehicle);
            }
            Announce(vehicle, state);
        }
    }

    private static void Detonate(Item vehicle, VostokVehicleComponent tracked, VehicleTacticalState state, VehicleTacticalSpec spec)
    {
        int rounds = Math.Max(1, state.CookoffRounds);
        float radius = MathF.Min(spec.CookoffMaximumRadius, 310 * MathF.Cbrt(rounds));
        Vector2 source = tracked.ModuleWorldCenter(VehicleModuleId.AmmunitionRack, Vector2.Zero);
        VehicleExplosion.ApplyInfrastructure(new Explosion(radius, 35, 0, 120, 75), source, vehicle);
        VehicleBlastField.Burst(source, TurretThrow.ChargeKg(rounds), ChargeCasingKg + CasingPerRoundKg * rounds,
            false, null, (uint)vehicle.ID * 2654435761u | 1u, vehicle);
        VehicleBlastStun.Apply(source, 2200f, 1.5f);
        tracked.Modules.ApplyDamage(VehicleModuleId.Turret, 1);
        float speed = TurretThrow.Speed(TurretThrow.ChargeKg(rounds), TurretMassKg(vehicle));
        state.TurretRetained = !TurretThrow.Detaches(speed);
    }

    private static void ThrowTurret(Item vehicle, VostokVehicleComponent tracked, VehicleTacticalState state)
    {
        float real = TurretThrow.Speed(TurretThrow.ChargeKg(Math.Max(1, state.CookoffRounds)), TurretMassKg(vehicle));
        VehicleTurretDetachment.Detach(vehicle, tracked, VehicleWorldScale.FlightSpeed(real));
        state.Revision++;
    }

    private static void Announce(Item vehicle, VehicleTacticalState state)
    {
        state.Revision++;
        VehicleImpactChannel.Emit(vehicle.ID, vehicle.WorldPosition, VehicleCosmeticEventKind.Cookoff,
            (byte)Math.Clamp(state.CookoffRounds, 0, 255), (byte)state.CookoffStage);
    }

    internal static float TurretMassKg(Item vehicle)
    {
        if (!VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition)) return 0f;
        return definition.MassKg * definition.TurretMassShare;
    }
}
