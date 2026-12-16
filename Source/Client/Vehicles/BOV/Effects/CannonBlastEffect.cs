using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal static class CannonBlastEffect
{
    private static readonly GroundProbe Ground = new();

    internal static bool MuzzleFrame(Item owner, out Vector2 position, out Vector2 bore, out Vector2 carried)
    {
        position = bore = carried = default;
        if (owner is not { Removed: false, body: { Enabled: true } } || owner.GetComponent<VostokVehicleComponent>() is not { TurretDetached: false })
            return false;
        float elevation = owner.GetComponent<VostokVehicleVisualComponent>()?.MeshMotion.GunElevation ?? 0;
        VehicleGunGeometry gun = VehicleGeometry.For(owner).Gun;
        bore = gun.BarrelDirection(owner, elevation);
        position = gun.MuzzleWorld(owner, elevation) - bore * (VehicleRecoil.Tube(owner) * owner.Scale);
        carried = PointVelocity(owner, position);
        return true;
    }

    internal static Vector2 PointVelocity(Item owner, Vector2 world) => owner?.body?.FarseerBody is not { World: not null } body ? Vector2.Zero :
        ConvertUnits.ToDisplayUnits(body.GetLinearVelocityFromWorldPoint(ConvertUnits.ToSimUnits(world) - (owner.Submarine?.SimPosition ?? Vector2.Zero)) +
            (owner.Submarine?.Velocity ?? Vector2.Zero));

    internal static void Play(Item vehicle, Vector2 muzzle, Vector2 bore, VehicleAmmunitionType ammunition, float scale, bool submerged)
    {
        if (bore.LengthSquared() < .0001f) return;
        bore.Normalize();
        Vector2 carried = PointVelocity(vehicle, muzzle);
        if (submerged)
        {
            VehicleFx.Spawn(FxEffect.ShockRing, muzzle + bore * 30, carried, 0, .7f);
            for (int i = 0; i < (VehicleFx.Quality == 0 ? 2 : 4); i++)
                VehicleFx.Native("bovexhauststeam", muzzle + bore * (20 + i * 45), carried + bore * (220 - i * 30) + Vector2.UnitY * 40);
            VehicleVfx.AddFlash(muzzle + bore * 60, 900, new Color(255, 214, 160), .05f);
            return;
        }
        FxCompositions.CannonBlast(VehicleFx.Emitter, muzzle, bore, carried, ammunition == VehicleAmmunitionType.Apfsds, scale);
        if (vehicle != null)
        {
            int wisps = VehicleFx.Quality == 0 ? 2 : 4;
            for (int i = 0; i < wisps; i++)
                FxTimeline.AtMuzzle(FxEffect.MuzzleSmoke, vehicle, 6 - i * 10, 60 + 30 * (wisps - i), 28 + i * 8, .12f + i * .3f, .22f + .05f * i, .45f - .06f * i);
            if (VehicleFx.Quality > 0)
                for (int i = 0; i < 3; i++)
                    FxTimeline.AtMuzzle(FxEffect.HeatHaze, vehicle, -60 - i * 210, 0, 26, .06f + i * .05f, 1.1f - i * .15f);
            GroundBlast(vehicle, muzzle, scale);
        }
        VehicleVfx.AddFlash(muzzle + bore * 110, 2600 * scale, new Color(255, 236, 196), .07f * scale);
        VehicleVfx.AddFlash(muzzle + bore * 220, 1500 * scale, new Color(255, 150, 60), .2f * scale);
    }

    private static void GroundBlast(Item vehicle, Vector2 muzzle, float energyScale)
    {
        if (vehicle.body?.FarseerBody == null || GameMain.World == null) return;
        Vector2 frame = vehicle.Submarine?.SimPosition ?? Vector2.Zero;
        Vector2 origin = ConvertUnits.ToSimUnits(muzzle) - frame;
        float radius = 6f * MathF.Pow(energyScale, 2f / 3f);
        int samples = VehicleFx.Quality == 0 ? 3 : VehicleFx.Quality == 1 ? 6 : 10;
        for (int i = 0; i < samples; i++)
        {
            Vector2 start = origin + Vector2.UnitX * ((i / (float)(samples - 1) - .5f) * radius * 2);
            if (!Ground.Cast(GameMain.World, vehicle.body.FarseerBody, start, start - Vector2.UnitY * radius, Vector2.UnitY,
                out _, out var fixture, out Vector2 contact, out Vector2 normal)) continue;
            VehicleSurfaceDefinition surface = VehicleProjectileCatalog.ResolveSurface(fixture, Ground.SurfacePoint, vehicle.InWater);
            if (surface.Kind is VehicleSurfaceKind.Metal or VehicleSurfaceKind.ShallowWater or VehicleSurfaceKind.DeepWater) continue;
            Vector2 point = ConvertUnits.ToDisplayUnits(contact + frame);
            Vector2 tangent = new(normal.Y, -normal.X);
            float away = MathF.Sign(point.X - muzzle.X + .001f) * MathF.Sign(tangent.X + .0001f);
            float distance = Vector2.Distance(point, muzzle);
            float strength = MathF.Max(0, 1 - distance / ConvertUnits.ToDisplayUnits(radius));
            if (strength <= 0) continue;
            strength *= MathF.Pow(energyScale, 2f / 3f);
            FxTimeline.Schedule(FxEffect.BlastDust, point + normal * 6,
                tangent * (away * (380 + VehicleFx.Random() * 320) * strength) + normal * (70 + VehicleFx.Random() * 80),
                distance / VehicleAcoustics.SoundSpeed, .35f + strength * .7f, strength, normal);
        }
    }
}
