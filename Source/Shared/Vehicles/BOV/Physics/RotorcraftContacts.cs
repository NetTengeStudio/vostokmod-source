using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using FarseerPhysics.Common;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class RotorcraftContacts
{
    internal static void ConfigureHull(Item vehicle, RotorcraftRuntime runtime, Fixture other, Contact contact)
    {
        contact.GetWorldManifold(out _, out FixedArray2<Vector2> points);
        VehicleSurfaceDefinition surface = VehicleProjectileCatalog.ResolveSurface(other, points[0], vehicle.InWater);
        contact.Friction = RotorcraftHullContact.SlidingFriction(runtime.Spec.Airframe, surface.Grip);
    }

    internal static void RecordHull(Item vehicle, RotorcraftRuntime runtime, Fixture sender, Fixture other, Contact contact)
    {
        if (contact == null || other.IsSensor || other.Body.UserData is Character or Limb or Hull or Submarine ||
            (other.CollisionCategories & (Category.Cat1 | Category.Cat3 | Category.Cat4 | Category.Cat6 | Category.Cat8 | Category.Cat9)) == 0) return;
        Body body = vehicle.body.FarseerBody;
        contact.GetWorldManifold(out Vector2 normal, out FixedArray2<Vector2> points);
        if (!ReferenceEquals(contact.FixtureA, sender)) normal = -normal;
        Vector2 point = points[0];
        Vector2 relative = body.GetLinearVelocityFromWorldPoint(point) - other.Body.GetLinearVelocityFromWorldPoint(point);
        float closing = MathF.Max(0f, Vector2.Dot(relative, normal));
        float inertia = runtime.Mass.PlanarInertia(in runtime.State.Attitude) * runtime.WorldScale * runtime.WorldScale;
        float inverse = RotorcraftImpactMath.InverseContactMass(body.Mass, inertia, point - body.WorldCenter, normal);
        if (other.Body.BodyType == BodyType.Dynamic)
        {
            float peerInertia = MathF.Max(.001f, other.Body.Inertia - other.Body.Mass * other.Body.LocalCenter.LengthSquared());
            inverse += RotorcraftImpactMath.InverseContactMass(other.Body.Mass, peerInertia, point - other.Body.WorldCenter, normal);
        }
        runtime.PendingImpact.Observe(RotorcraftImpactMath.Energy(closing, inverse) / (runtime.WorldScale * runtime.WorldScale), point, normal,
            inverse > 0f ? closing / inverse / runtime.WorldScale : 0f);
    }

    internal static void ApplyHull(Item vehicle, VostokVehicleComponent tracked, VehicleModuleState modules)
    {
        RotorcraftRuntime runtime = tracked.Rotor;
        if (runtime == null) return;
        RotorcraftImpact impact = runtime.PendingImpact;
        runtime.PendingImpact = default;
        if (!(impact.Energy > 0f)) return;
        Body body = vehicle.body.FarseerBody;
        Vector2 arm = (impact.Point - body.WorldCenter) / runtime.WorldScale;
        Vector3 airframePoint = runtime.State.Attitude.ToBody(new Vector3(arm, 0f)) + runtime.Mass.Center;
        CrashOutcome crash = RotorcraftCrash.Assess(impact.Energy, body.Mass, runtime.Spec.Impact, runtime.Spec.Airframe.LoadFactorLimit,
            runtime.Spec.Sections, airframePoint, runtime.State.Attitude.Up.Y);
        Vector2 world = ConvertUnits.ToDisplayUnits(impact.Point + (vehicle.Submarine?.SimPosition ?? Vector2.Zero));
        VehicleCrashCrew.Apply(vehicle, tracked, in impact, arm, world);
        if (crash.Severity == CrashSeverity.None) return;
        if (vehicle.Condition > 0f)
        {
            Vector2 local = -VehicleAccessGeometry.Local(vehicle, world);
            VehicleHitZone zone = VehicleZoneMap.Resolve(tracked.ActiveDamageZones, local);
            modules.MarkHit(zone.Module, local);
            VehicleZoneMap.ApplyStoppedHit(modules, zone.Module, crash.HullDamage);
            vehicle.Condition = MathF.Max(0f, vehicle.Condition - vehicle.MaxCondition * crash.HullDamage);
        }
        for (int i = 0; i < runtime.Spec.Sections.Length; i++)
        {
            VehicleModuleId module = runtime.Spec.Sections[i].Module;
            if ((crash.SectionsLost >> i & 1u) != 0 && modules.Health(module) > 0f) modules.ApplyDamage(module, modules.Health(module));
        }
        if (crash.Ignites) RotorcraftWreck.ObserveHeat(runtime.Spec.Wreck, ref runtime.Wreck, impact.Energy);
        if (crash.Severity == CrashSeverity.BreakingUp)
            VehicleModuleFailures.AnnounceDestruction(vehicle, world, vehicle.GetComponent<VostokVehicleFuelComponent>()?.Fraction ?? 0f,
                VehicleModuleFailures.EnergeticShare(vehicle, vehicle.GetComponent<VostokVehicleComponent>(), 0));
        else
            VehicleImpactChannel.Emit(vehicle.ID, world, VehicleCosmeticEventKind.Ram, VehicleImpactChannel.PackAngle(impact.Normal),
                (byte)Math.Clamp((int)(MathF.Min(1f, crash.Overload / runtime.Spec.Impact.BreakupFactor) * 255f), 1, 255));
        runtime.Revision++;
    }

    internal static void SweepRotors(Item vehicle, VostokVehicleComponent tracked, VehicleModuleState modules, GroundProbe probe, float dt)
    {
        RotorcraftRuntime runtime = tracked.Rotor;
        float advance = runtime.State.Power.RotorSpeed * dt, phase = runtime.RotorPhase, tailPhase = runtime.TailPhase;
        runtime.AdvanceRotorPhase(dt);
        if (!VehicleFleetStore.IsAuthoritative || runtime.Ejected) return;
        Body body = vehicle.body.FarseerBody;
        Attitude attitude = runtime.State.Attitude;
        Vector2 travel = body.LinearVelocity * dt;
        for (int index = 0; index < 2; index++)
        {
            RotorSpec rotor = runtime.Spec.RotorAt(index);
            RotorDiscFrame disc = runtime.Spec.DiscAt(index, in runtime.State);
            var rotorAttitude = new Attitude { Forward = attitude.ToWorld(disc.Forward), Up = attitude.ToWorld(disc.Up), Left = attitude.ToWorld(disc.Left) };
            VehicleModuleId module = index == 0 ? VehicleModuleId.UpperRotor : VehicleModuleId.LowerRotor;
            if (modules.Health(module) <= 0f) continue;
            float direction = runtime.Spec.RotationRatio(index);
            Vector3 hub3 = runtime.WorldOffset(runtime.Spec.HubAt(index));
            Vector2 hub = body.WorldCenter + new Vector2(hub3.X, hub3.Y);
            Vector2 extent = RotorcraftImpactMath.ProjectedExtent(rotorAttitude, rotor.Radius) * runtime.WorldScale;
            if (!probe.HasObstacle(GameMain.World, body, hub - extent + Vector2.Min(travel, Vector2.Zero), hub + extent + Vector2.Max(travel, Vector2.Zero))) continue;
            int steps = RotorcraftImpactMath.SweepSteps(advance * MathF.Abs(direction), rotor.Radius, rotor.Chord);
            float worst = 0f;
            Vector2 strikePoint = default, strikeNormal = default, peerPoint = default;
            Body struckBody = null;
            RotorContactResponse response = default;
            byte mask = runtime.Blades(index);
            int struckBlade = -1;
            for (int blade = 0; blade < rotor.Blades; blade++)
            {
                if ((mask >> blade & 1) == 0) continue;
                float before = worst;
                float initial = (index == 1 && runtime.Spec.TailRotor != null ? tailPhase : phase * direction) + rotor.BladePhase(index) + rotor.BladeAzimuth(blade);
                Vector3 previous = attitude.ToWorld(disc.Blade(initial, rotor.Radius)) * runtime.WorldScale;
                Vector2 previousTip = hub + new Vector2(previous.X, previous.Y);
                for (int step = 0; step <= steps; step++)
                {
                    float share = step / (float)steps;
                    Vector3 arm = attitude.ToWorld(disc.Blade(initial + advance * direction * share, rotor.Radius)) * runtime.WorldScale;
                    Vector2 sweptHub = hub + travel * share;
                    Vector2 tip = sweptHub + new Vector2(arm.X, arm.Y);
                    ObserveBlade(vehicle, runtime, probe, body, sweptHub, tip, sweptHub, arm, rotorAttitude.Up, direction, ref worst, ref strikePoint, ref strikeNormal, ref struckBody, ref peerPoint, ref response);
                    if (step > 0) ObserveBlade(vehicle, runtime, probe, body, previousTip, tip, sweptHub, arm, rotorAttitude.Up, direction, ref worst, ref strikePoint, ref strikeNormal, ref struckBody, ref peerPoint, ref response);
                    previousTip = tip;
                }
                if (worst > before) struckBlade = blade;
            }
            if (!(worst > 0f)) continue;
            if (struckBlade >= 0 && worst >= runtime.Spec.Impact.BladeFractureEnergy)
                runtime.SetBlades(index, (byte)(mask & ~(1 << struckBlade)));
            float fraction = MathF.Min(1f, worst / runtime.Spec.Impact.BladeFractureEnergy) / rotor.Blades;
            modules.ApplyDamage(module, fraction);
            runtime.State.Power.RotorSpeed = response.RotorSpeed;
            Vector2 impulse = strikeNormal * response.Impulse;
            body.ApplyLinearImpulse(impulse, strikePoint);
            if (struckBody is { Enabled: true, BodyType: BodyType.Dynamic }) struckBody.ApplyLinearImpulse(-impulse, peerPoint);
            if (modules.Health(module) <= 0f) modules.ApplyDamage(VehicleModuleId.Transmission, fraction);
            Vector2 world = ConvertUnits.ToDisplayUnits(strikePoint + (vehicle.Submarine?.SimPosition ?? Vector2.Zero));
            VehicleImpactChannel.Emit(vehicle.ID, world, VehicleCosmeticEventKind.Ram, VehicleImpactChannel.PackAngle(strikeNormal), (byte)Math.Clamp((int)(fraction * rotor.Blades * 255f), 1, 255));
        }
    }

    internal static void SyncBlades(RotorcraftRuntime runtime, VehicleModuleState modules)
    {
        for (int index = 0; index < 2; index++)
        {
            float health = modules.Health(index == 0 ? VehicleModuleId.UpperRotor : VehicleModuleId.LowerRotor);
            if (health <= 0f) runtime.SetBlades(index, 0);
            else if (health >= 1f) runtime.SetBlades(index, RotorBlades.Full(runtime.Spec.RotorAt(index).Blades));
        }
    }

    private static void ObserveBlade(Item vehicle, RotorcraftRuntime runtime, GroundProbe probe, Body body, Vector2 start, Vector2 end,
        Vector2 hubPoint, Vector3 arm, Vector3 rotorAxis, float direction, ref float worst, ref Vector2 strikePoint, ref Vector2 strikeNormal,
        ref Body struckBody, ref Vector2 peerPoint, ref RotorContactResponse response)
    {
        if (Vector2.DistanceSquared(start, end) < .000001f || !probe.Cast(GameMain.World, body, start, end, Vector2.Zero, out Body peer, out _, out Vector2 point, out Vector2 normal)) return;
        Vector2 projectedArm = new(arm.X, arm.Y);
        float projectedLength = projectedArm.LengthSquared();
        float radiusShare = projectedLength > .000001f ? Math.Clamp(Vector2.Dot(point - hubPoint, projectedArm) / projectedLength, 0f, 1f) : 0f;
        Vector3 lever = arm * radiusShare;
        Vector3 rotation = Vector3.Cross(rotorAxis * (runtime.State.Power.RotorSpeed * direction), lever);
        Vector2 relative = body.GetLinearVelocityFromWorldPoint(point) + new Vector2(rotation.X, rotation.Y) - probe.SurfaceVelocity;
        float inertia = MathF.Max(.001f, body.Inertia - body.Mass * body.LocalCenter.LengthSquared());
        float inverse = RotorcraftImpactMath.InverseContactMass(body.Mass, inertia, point - body.WorldCenter, normal);
        if (peer.BodyType == BodyType.Dynamic)
        {
            float peerInertia = MathF.Max(.001f, peer.Inertia - peer.Mass * peer.LocalCenter.LengthSquared());
            inverse += RotorcraftImpactMath.InverseContactMass(peer.Mass, peerInertia, probe.SurfacePoint - peer.WorldCenter, normal);
        }
        Vector3 spinVelocity = Vector3.Cross(rotorAxis * direction, lever);
        float rotorLever = -Vector2.Dot(new Vector2(spinVelocity.X, spinVelocity.Y), normal);
        RotorContactResponse candidate = RotorcraftImpactMath.BladeResponse(MathF.Max(0f, -Vector2.Dot(relative, normal)), inverse,
            rotorLever, (runtime.Spec.Rotor.Inertia + runtime.Spec.TailInertia(1)) * runtime.WorldScale * runtime.WorldScale, runtime.State.Power.RotorSpeed);
        if (candidate.DissipatedEnergy / (runtime.WorldScale * runtime.WorldScale) <= worst) return;
        worst = candidate.DissipatedEnergy / (runtime.WorldScale * runtime.WorldScale); strikePoint = point; strikeNormal = normal;
        struckBody = peer; peerPoint = probe.SurfacePoint; response = candidate;
    }
}
