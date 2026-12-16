using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Input;
#if SERVER
using Barotrauma.Networking;
#endif
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Damage;
using FarseerPhysics;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleProjectileStrikes
{
    private struct BlastTarget
    {
        internal int Slot;
        internal Vector2 Point, Incoming;
        internal float Falloff, Weight;
        internal bool Gun;
    }
    private BlastTarget[] blastTargets = new BlastTarget[VehicleStore.InitialCapacity];
    private readonly VehicleFleetStore store;

    internal VehicleProjectileStrikes(VehicleFleetStore store) { this.store = store; }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Projectile, System.Runtime.CompilerServices.StrongBox<int>> ricochets = new();

    private static bool RicochetsLeft(Projectile projectile)
    {
        System.Runtime.CompilerServices.StrongBox<int> count = ricochets.GetOrCreateValue(projectile);
        return ++count.Value <= 2;
    }

    internal bool TryHandleProjectileImpact(Projectile projectile, Fixture target, Vector2 collisionNormal,
        Vector2 collisionVelocity, out bool engineResult)
    {
        engineResult = false;
        if (!VehicleFleetStore.IsAuthoritative || projectile?.Item == null ||
            projectile.Item.body is not { Enabled: true } shellBody ||
            !VehicleProjectileCatalog.TryGetForPrefab(projectile.Item.Prefab.Identifier.ToString(),
                out VehicleProjectileSpec spec)) { return false; }

        if (target?.Body?.UserData is not Item vehicle || vehicle.Removed ||
            !store.Vehicles.TryGetHandle(vehicle.ID, out uint handle))
        {
            if (target == null || target.IsSensor || target.Body.UserData is Limb or Character or Item) return false;
            Vector2 impactPt = projectile.Item.WorldPosition;
            Vector2 framePoint = ConvertUnits.ToSimUnits(impactPt) -
                (target.Body.UserData is Structure wall ? wall.Submarine?.SimPosition ?? Vector2.Zero : Vector2.Zero);
            VehicleSurfaceDefinition surface = VehicleProjectileCatalog.ResolveSurface(target, framePoint,
                projectile.Item.InWater, classifyWater: false);
            if (surface.RicochetResistanceMm <= 0) return false;
            Vector2 vel = collisionVelocity;
            if (!float.IsFinite(vel.X) || !float.IsFinite(vel.Y) || vel.LengthSquared() < 0.0001f)
                vel = shellBody.LinearVelocity;
            if (vel.LengthSquared() < 0.0001f) return false;
            if (!Plugin.OwnsVehicleProjectileFlight(projectile))
                vel += projectile.Item.Submarine?.Velocity ?? Vector2.Zero;
            Submarine surfaceFrame = VehicleLaserQuery.WorldFrame(target);
            Vector2 surfaceVelocity = target.Body.GetLinearVelocityFromWorldPoint(ConvertUnits.ToSimUnits(impactPt) -
                (surfaceFrame?.SimPosition ?? Vector2.Zero)) + (surfaceFrame?.Velocity ?? Vector2.Zero);
            vel -= surfaceVelocity;
            Vector2 norm = collisionNormal;
            if (!float.IsFinite(norm.X) || !float.IsFinite(norm.Y) || norm.LengthSquared() < 0.0001f)
                norm = -Vector2.Normalize(vel);

            uint seedWorld = (uint)projectile.Item.ID * 0x9e3779b9u ^ store.Tick;
            seedWorld ^= seedWorld << 13; seedWorld ^= seedWorld >> 17; seedWorld ^= seedWorld << 5;
            float rnd = (seedWorld & 0x00ffffffu) * (1f / 16777216f);

            VehicleImpactSolution worldSol = VehicleBallistics.ResolveImpact(in spec, vel, norm, surface.RicochetResistanceMm, rnd);
            if (worldSol.Outcome == VehicleImpactOutcome.Ricochet && RicochetsLeft(projectile))
            {
                byte nAngle = VehicleImpactChannel.PackAngle(norm);
                float deposited = spec.RealEnergy(MathF.Max(0f, .5f * spec.MassKg * vel.LengthSquared() - worldSol.ResidualEnergyJoules));
                byte intens = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(MathF.Sqrt(deposited / 5_000_000f), .015f, 1f) * byte.MaxValue), 0, byte.MaxValue);
                Vector2 exitWorld = worldSol.ExitVelocity + surfaceVelocity;
                shellBody.FarseerBody.LinearVelocity = exitWorld - (projectile.Item.Submarine?.Velocity ?? Vector2.Zero);
                float exitAngle = MathF.Atan2(worldSol.ExitVelocity.Y, worldSol.ExitVelocity.X);
                Vector2 sep = worldSol.ExitVelocity;
                float sepLen = sep.Length();
                if (sepLen > 0.0001f)
                    shellBody.SetTransform(shellBody.SimPosition + sep * (0.05f / sepLen), exitAngle);
                ImpactFrame presentation = new(ConvertUnits.ToDisplayUnits(surfaceVelocity), worldSol.ExitVelocity);
                VehicleImpactChannel.Emit(0, impactPt, VehicleCosmeticEventKind.Ricochet, nAngle, VehicleHitSignature.Encode(intens, spec.Type), in presentation);
                engineResult = false;
                return true;
            }
            return false;
        }

        int index = VehicleFleetStore.SlotFromHandle(handle);
        VehicleModuleState modules = store.Modules[index];
        if (modules == null || vehicle.body is not { Enabled: true } body ||
            !VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out _)) { return false; }

        Vector2 impactWorld = projectile.Item.WorldPosition;
        Vector2 velocity = collisionVelocity;
        if (!float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y) || velocity.LengthSquared() < 0.0001f)
        {
            velocity = shellBody.LinearVelocity;
        }
        if (velocity.LengthSquared() < 0.0001f) { return false; }
        if (!Plugin.OwnsVehicleProjectileFlight(projectile))
            velocity += projectile.Item.Submarine?.Velocity ?? Vector2.Zero;
        Vector2 targetVelocity = body.FarseerBody.GetLinearVelocityFromWorldPoint(
            ConvertUnits.ToSimUnits(impactWorld) - (vehicle.Submarine?.SimPosition ?? Vector2.Zero)) +
            (vehicle.Submarine?.Velocity ?? Vector2.Zero);
        velocity -= targetVelocity;
        ImpactFrame surfaceMotion = new(ConvertUnits.ToDisplayUnits(targetVelocity), velocity);

        if (vehicle.Condition <= 0f)
        {
            VehicleImpactChannel.Emit(vehicle.ID, impactWorld, VehicleCosmeticEventKind.ArmorStop, VehicleImpactChannel.PackAngle(
                Vector2.Dot(collisionNormal, velocity) > 0 ? -collisionNormal : collisionNormal), VehicleHitSignature.Encode(40, spec.Type), in surfaceMotion);
            FinishProjectile(projectile);
            engineResult = true;
            return true;
        }
        bool gunHit = target.UserData is VehicleFixtureRole.Gun;
        uint seed = (uint)projectile.Item.ID * 0x9e3779b9u ^ (uint)vehicle.ID * 0x85ebca6bu ^ store.Tick;
        seed ^= seed << 13;
        seed ^= seed >> 17;
        seed ^= seed << 5;
        Penetrator penetrator = Penetrator.Shell(in spec, velocity.Length(), Plugin.IsVehicleProjectileArmed(projectile, in spec))
            .Scaled(Plugin.VehicleProjectileIntegrity(projectile));
        StrikeReport strike = ArmorStrike.Strike(vehicle, store.Refs[index].Tracked, modules, in penetrator, impactWorld,
            velocity, collisionNormal, gunHit, seed, projectile.Attacker);
        Vector2 outward = Vector2.Dot(collisionNormal, velocity) > 0 ? -collisionNormal : collisionNormal;
        byte normalAngle = VehicleImpactChannel.PackAngle(outward);
        float depositedEnergy = spec.RealEnergy(MathF.Max(0, spec.MassKg * .5f * (velocity.LengthSquared() - strike.ExitVelocity.LengthSquared())));
        byte intensity = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(
            MathF.Sqrt(depositedEnergy / 5_000_000f), .015f, 1f) * byte.MaxValue), 0, byte.MaxValue);
        intensity = VehicleHitSignature.Encode(intensity, spec.Type);
        ImpactFrame impactMotion = new(ConvertUnits.ToDisplayUnits(targetVelocity), strike.ExitVelocity.LengthSquared() > .0001f ? strike.ExitVelocity : velocity);
        Vector2 frameVelocity = projectile.Item.Submarine?.Velocity ?? Vector2.Zero;
        switch (strike.Outcome)
        {
            case VehicleImpactOutcome.Ricochet when !RicochetsLeft(projectile):
                VehicleImpactChannel.Emit(vehicle.ID, impactWorld, VehicleCosmeticEventKind.ArmorStop, normalAngle, intensity, in impactMotion);
                FinishProjectile(projectile);
                engineResult = true;
                return true;
            case VehicleImpactOutcome.Ricochet:
            {
                shellBody.FarseerBody.LinearVelocity = strike.ExitVelocity + targetVelocity - frameVelocity;
                float separationLength = strike.ExitVelocity.Length();
                if (separationLength > 0.0001f)
                    shellBody.SetTransform(shellBody.SimPosition + strike.ExitVelocity * (0.04f / separationLength),
                        MathF.Atan2(strike.ExitVelocity.Y, strike.ExitVelocity.X));
                VehicleImpactChannel.Emit(vehicle.ID, impactWorld, VehicleCosmeticEventKind.Ricochet, normalAngle, intensity, in impactMotion);
                engineResult = false;
                return true;
            }
            case VehicleImpactOutcome.Penetrated:
            {
                VehicleImpactChannel.Emit(vehicle.ID, impactWorld, VehicleCosmeticEventKind.Penetration, normalAngle, intensity, in impactMotion);
                if (strike.ExitVelocity.LengthSquared() < 1f)
                {
                    FinishProjectile(projectile);
                    engineResult = true;
                    return true;
                }
                shellBody.FarseerBody.LinearVelocity = strike.ExitVelocity + targetVelocity - frameVelocity;
                projectile.IgnoredBodies ??= new List<Body>(2);
                if (!projectile.IgnoredBodies.Contains(body.FarseerBody)) projectile.IgnoredBodies.Add(body.FarseerBody);
                if (store.Cold[index].GunBody is { } gunBody && !projectile.IgnoredBodies.Contains(gunBody))
                    projectile.IgnoredBodies.Add(gunBody);
                engineResult = false;
                return true;
            }
            case VehicleImpactOutcome.Stopped:
                VehicleImpactChannel.Emit(vehicle.ID, impactWorld, VehicleCosmeticEventKind.ArmorStop, normalAngle, intensity, in impactMotion);
                FinishProjectile(projectile);
                engineResult = true;
                return true;
            default:
                return false;
        }
    }

    private static void FinishProjectile(Projectile projectile)
    {
        projectile.Item.HiddenInGame = true;
        projectile.Item.body.FarseerBody.Enabled = false;
        Entity.Spawner?.AddItemToRemoveQueue(projectile.Item);
    }

    internal void ApplyProjectileBlast(Projectile projectile, in VehicleProjectileSpec spec, Fixture hit = null)
    {
        if (!VehicleFleetStore.IsAuthoritative || projectile?.Item == null || spec.ExplosiveMassKg <= 0) return;
        Vector2 impactWorld = projectile.Item.WorldPosition;
        VehicleFireSupport.OnImpact(projectile.Launcher, impactWorld);
        float radius = spec.ExplosionRadiusDisplay;
        VehicleStorage.Ensure(ref blastTargets, store.Vehicles.SlotCount);
        int targetCount = 0;
        float sumWeights = 0;
        const float tntEnergyJoulesPerKg = 4_184_000f;
        for (int i = 0; i < store.Vehicles.SlotCount; i++)
        {
            if (!store.Vehicles.IsActive(i)) { continue; }
            Item candidate = store.Refs[i].Item;
            VehicleModuleState state = store.Modules[i];
            if (candidate?.body is not { Enabled: true } body || state == null ||
                !VehicleProjectileCatalog.TryGetVehicle(candidate.Prefab.Identifier.ToString(),
                    out VehicleBodyDefinition bodyDefinition)) { continue; }
            if (!ClosestBlastSurface(candidate, in store.Cold[i], impactWorld, out Vector2 surface, out bool gun)) continue;
            Vector2 delta = surface - impactWorld;
            float distance = delta.Length();
            float falloff = VehicleBallistics.ExplosionFalloff(distance, radius);
            if (falloff <= 0f) { continue; }
            Vector2 incoming = distance > .001f ? delta / distance : candidate.WorldPosition - impactWorld;
            incoming = incoming.LengthSquared() > .0001f ? Vector2.Normalize(incoming) : Vector2.UnitY;
            if (!new VehicleWorldClearance(null, candidate).HasLineOfSight(impactWorld + incoming * 2f, surface)) continue;
            float area = ConvertUnits.ToSimUnits(VehicleGeometry.For(candidate).HullWidth * candidate.Scale) *
                ConvertUnits.ToSimUnits(VehicleGeometry.For(candidate).HullHeight * candidate.Scale);
            float meters = ConvertUnits.ToSimUnits(distance);
            float weight = Math.Clamp(area / (4 * MathF.PI * meters * meters + area), 0, .5f) * falloff * falloff;
            blastTargets[targetCount++] = new BlastTarget { Slot = i, Point = surface, Incoming = incoming,
                Falloff = falloff, Weight = weight, Gun = gun };
            sumWeights += weight;
        }
        float totalEnergy = spec.ExplosiveMassKg * tntEnergyJoulesPerKg;
        float normalization = 1f / MathF.Max(1, sumWeights);
        for (int b = 0; b < targetCount; b++)
        {
            ref BlastTarget target = ref blastTargets[b];
            Item candidate = store.Refs[target.Slot].Item;
            VehicleModuleState state = store.Modules[target.Slot];
            if (candidate?.body?.FarseerBody is not { } body || state == null) continue;
            ArmorStrike.Blast(candidate, store.Refs[target.Slot].Tracked, state, in spec, target.Point, target.Incoming,
                target.Falloff, target.Gun);
            Vector2 point = ConvertUnits.ToSimUnits(target.Point) - (candidate.Submarine?.SimPosition ?? Vector2.Zero);
            Vector2 lever = point - body.WorldCenter;
            float cross = lever.X * target.Incoming.Y - lever.Y * target.Incoming.X;
            float centerInertia = body.Inertia - body.Mass * body.LocalCenter.LengthSquared();
            float inverseMass = 1f / body.Mass + cross * cross / MathF.Max(centerInertia, .001f);
            float speed = Vector2.Dot(body.GetLinearVelocityFromWorldPoint(point) + (candidate.Submarine?.Velocity ?? Vector2.Zero), target.Incoming);
            float impulse = VehicleBallistics.ImpulseFromEnergy(totalEnergy * spec.Blast.ImpulseEnergyFraction * target.Weight * normalization, speed, inverseMass);
            body.ApplyLinearImpulse(target.Incoming * impulse, point);
        }

        VehicleBurstSurface burstSurface = BurstSurface(hit);
        Vector2 travel = projectile.Item.body?.LinearVelocity ?? Vector2.Zero;
        Vector2 burstWorld = hit == null ? impactWorld : VehicleBlastField.StandOff(impactWorld, travel);
        VehicleExplosion.Apply(new Explosion(radius, spec.Blast.CharacterImpulse * .25f, 0f,
            spec.Blast.StructureDamage, spec.Blast.ItemDamage), burstWorld, projectile.Item, projectile.Attacker);
        float casing = spec.Type == VehicleAmmunitionType.HighExplosive ? MathF.Max(0f, spec.MassKg - spec.ExplosiveMassKg) :
            spec.Type == VehicleAmmunitionType.Heat ? spec.MassKg * .08f : 0f;
        byte packed = VehicleBurstSignature.PackDirection(travel, burstSurface), signature = VehicleBurstSignature.Encode(in spec);
        VehicleBlastField.Burst(burstWorld, spec.BlastMassKg, casing, burstSurface is VehicleBurstSurface.Earth or VehicleBurstSurface.Structure or VehicleBurstSurface.Metal,
            projectile.Attacker, VehicleBlastField.SeedOf(impactWorld, signature));
        Item eventOwner = projectile.Launcher;
        if (eventOwner is not { Removed: false } || !eventOwner.HasTag(Plugin.VehicleTagId))
            eventOwner = targetCount > 0 ? store.Refs[blastTargets[0].Slot].Item : null;
        VehicleImpactChannel.Emit(eventOwner?.ID ?? 0, impactWorld, VehicleCosmeticEventKind.ShellBurst, packed, signature);
    }

    private static VehicleBurstSurface BurstSurface(Fixture hit) => hit?.Body == null ? VehicleBurstSurface.Air : hit.Body.UserData switch
    {
        Item => VehicleBurstSurface.Metal,
        Structure => VehicleBurstSurface.Structure,
        Limb or Character => VehicleBurstSurface.Flesh,
        _ => VehicleBurstSurface.Earth
    };

    private static bool ClosestBlastSurface(Item item, in ColdVehicleBindingState binding,
        Vector2 worldDisplay, out Vector2 nearestDisplay, out bool gun)
    {
        Vector2 world = ConvertUnits.ToSimUnits(worldDisplay);
        Vector2 frameOffset = item.Submarine?.SimPosition ?? Vector2.Zero;
        Vector2 query = world - frameOffset;
        Vector2 nearest = world;
        float best = float.MaxValue;
        bool bestGun = false;
        Fixture[] fixtures = binding.HullFixtures;
        int count = fixtures?.Length ?? 0;
        for (int f = 0; f <= count; f++)
        {
            Fixture fixture = f < count ? fixtures[f] : binding.GunBody?.FixtureList.Count > 0 ? binding.GunBody.FixtureList[0] : null;
            if (fixture?.Body == null || fixture.Shape is not FarseerPhysics.Collision.Shapes.PolygonShape polygon) continue;
            if (fixture.TestPoint(ref query))
            { nearestDisplay = worldDisplay; gun = f == count; return true; }
            for (int v = 0; v < polygon.Vertices.Count; v++)
            {
                Vector2 a = fixture.Body.GetWorldPoint(polygon.Vertices[v]) + frameOffset;
                Vector2 end = fixture.Body.GetWorldPoint(polygon.Vertices[(v + 1) % polygon.Vertices.Count]) + frameOffset;
                Vector2 edge = end - a;
                float t = Math.Clamp(Vector2.Dot(world - a, edge) / MathF.Max(edge.LengthSquared(), .000001f), 0, 1);
                Vector2 point = a + edge * t;
                float distance = Vector2.DistanceSquared(world, point);
                if (distance >= best) continue;
                best = distance; nearest = point; bestGun = f == count;
            }
        }
        nearestDisplay = ConvertUnits.ToDisplayUnits(nearest); gun = bestGun;
        return best < float.MaxValue;
    }
}
