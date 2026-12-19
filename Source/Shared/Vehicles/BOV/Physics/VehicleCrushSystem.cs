using System;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal readonly struct VehicleContactDamageSpec
{
    internal readonly float SafeImpactSpeed, JoulesPerDamage, KnockdownSpeed, ImpactCooldown;
    internal readonly float CrushForceThreshold, CrushNewtonsPerDamageSecond, MaximumImpactDamage, MaximumCrushDamagePerSecond;

    internal VehicleContactDamageSpec(ContentXElement source)
    {
        SafeImpactSpeed = Read(source, "safeimpactspeed", 1.8f, .1f, 10);
        JoulesPerDamage = Read(source, "impactjoulesperdamage", 35, 1, 10000);
        KnockdownSpeed = Read(source, "knockdownspeed", 2.6f, .1f, 20);
        ImpactCooldown = Read(source, "impactcooldown", .8f, .05f, 5);
        CrushForceThreshold = Read(source, "crushforcethreshold", 2500, 100, 100000);
        CrushNewtonsPerDamageSecond = Read(source, "crushnewtonsperdamagesecond", 350, 1, 100000);
        MaximumImpactDamage = Read(source, "maximumimpactdamage", 240, 1, 1000);
        MaximumCrushDamagePerSecond = Read(source, "maximumcrushdamagepersecond", 240, 1, 1000);
    }

    private static float Read(ContentXElement source, string name, float fallback, float low, float high)
    {
        float value = source.GetAttributeFloat(name, fallback);
        return float.IsFinite(value) && value >= low && value <= high ? value : fallback;
    }
}

internal sealed class VehicleCrushSystem
{
    private struct Pair
    {
        internal Item Vehicle;
        internal Character Target;
        internal uint SampleTick;
        internal double NextImpact, LastSeen, NextEffect;
        internal float Force, Damage, Duration, BeltSpeed, Injury;
        internal Limb ContactLimb;
        internal Vector2 WorldPoint, Normal;
        internal VehicleContactDamageSpec Spec;
        internal bool UnderVehicle;
        internal Core.ContactSoundGate Audible;
    }

    private const float SeverStrength = 180f, DecalSeconds = .22f;
    private static readonly Identifier BloodDecalId = "blood".ToIdentifier();
    internal const float Reach = 700f;
    private readonly Core.PairStateStore<Item, Character, Pair> pairs = new();
    private readonly Affliction[] damageAfflictions = new Affliction[3];

    internal void Impact(Item vehicle, Fixture own, Fixture other, Contact contact, Character target,
        in VehicleContactDamageSpec spec)
    {
        if (!Valid(target) || contact == null || own?.Body == null || other?.Body == null || target.GodMode) return;
        if (target.DisableImpactDamageTimer > 0f) return;
        contact.GetWorldManifold(out Vector2 normal, out FixedArray2<Vector2> points);
        if (!ReferenceEquals(contact.FixtureA, own)) normal = -normal;
        Vector2 vehicleVelocity = own.Body.GetLinearVelocityFromWorldPoint(points[0]);
        float vehicleClosing = Vector2.Dot(vehicleVelocity, normal);
        if (!float.IsFinite(vehicleClosing) || vehicleClosing <= spec.SafeImpactSpeed) return;
        Vector2 targetVelocity = other.Body.GetLinearVelocityFromWorldPoint(points[0]);
        float relativeClosing = Vector2.Dot(vehicleVelocity - targetVelocity, normal);
        if (!float.IsFinite(relativeClosing) || relativeClosing <= spec.SafeImpactSpeed) return;
        int index = Find(vehicle, target);
        ref Pair pair = ref pairs.At(index);
        double now = Timing.TotalTime;
        if (now < pair.NextImpact) { pair.Audible.Touch(now); return; }
        float vehicleMass = own.Body.Mass, characterMass = target.Mass;
        if (vehicleMass <= 0 || characterMass <= 0 || !float.IsFinite(vehicleMass) || !float.IsFinite(characterMass)) return;
        float reducedMass = vehicleMass / (vehicleMass + characterMass) * characterMass;
        float strikeSpeed = MathF.Max(vehicleClosing, relativeClosing);
        float energy = .5f * reducedMass * (strikeSpeed * strikeSpeed - spec.SafeImpactSpeed * spec.SafeImpactSpeed);
        float damage = Math.Clamp(energy / spec.JoulesPerDamage, 0, spec.MaximumImpactDamage);
        if (!float.IsFinite(damage) || damage <= 0) return;
        pair.NextImpact = now + spec.ImpactCooldown;
        pair.LastSeen = now;
        float stun = strikeSpeed >= spec.KnockdownSpeed ? Math.Clamp(strikeSpeed * .35f, .5f, 3f) : 0f;
        Vector2 worldPoint = ConvertUnits.ToDisplayUnits(points[0] + (vehicle.Submarine?.SimPosition ?? Vector2.Zero));
        bool audible = pair.Audible.Admit(now, damage);
        Apply(vehicle, target, worldPoint, damage, stun, audible);
        target.DisableImpactDamageTimer = 0.05f;
        if (audible) Emit(vehicle, worldPoint, normal, damage);
    }

    internal bool IsEntrained(Item vehicle, VostokVehicleComponent component, Fixture own, Fixture other, Character target)
    {
        if (!(target.IsDead || target.Stun > .1f) || !Valid(target) || target.GodMode || component == null || component.Spec.Geometry.IsRotorcraft || target.Mass > component.SimulationMassKg * .25f ||
            own.UserData is VehicleFixtureRole.Gun or VehicleFixtureRole.Turret ||
            target.DisableImpactDamageTimer > .1f || !float.IsFinite(vehicle.body.LinearVelocity.X)) return false;
        Body chassis = vehicle.body.FarseerBody;
        float speed = MathF.Abs(chassis.GetLocalVector(chassis.LinearVelocity).X);
        if (Plugin.TryGetVehicleTelemetry(vehicle.ID, out VehicleTelemetry motion)) speed = MathF.Max(speed, MathF.Abs(motion.BeltSpeed));
        if (!float.IsFinite(speed) || speed < .35f) return false;
        return IsInBelt(vehicle, component, other.Body.WorldCenter) &&
            HasOpposingSupport(target, chassis, -chassis.GetWorldVector(Vector2.UnitY));
    }

    private static bool IsInBelt(Item vehicle, VostokVehicleComponent component, Vector2 position)
    {
        Vector2 local = vehicle.body.FarseerBody.GetLocalPoint(position);
        float scale = ConvertUnits.ToSimUnits(vehicle.Scale);
        float authoredX = local.X * vehicle.body.Dir / scale;
        float top = 31f * scale;
        float bottom = component.Spec.Chassis.ContactHeight - component.Spec.Suspension.ProbeTravel - .12f;
        return authoredX >= component.Spec.Geometry.BeltFront && authoredX <= component.Spec.Geometry.BeltRear && local.Y <= top && local.Y >= bottom;
    }

    private static bool IsInLoadedBelt(Item vehicle, VostokVehicleComponent component, in VehicleTelemetry telemetry,
        Vector2 point, out int wheel)
    {
        wheel = 0;
        if (!IsInBelt(vehicle, component, point)) return false;
        Vector2 local = vehicle.body.FarseerBody.GetLocalPoint(point);
        float scale = ConvertUnits.ToSimUnits(vehicle.Scale);
        float authoredX = local.X * vehicle.body.Dir / scale;
        float closest = float.PositiveInfinity;
        for (int i = 0; i < component.Spec.Geometry.RoadWheelCount; i++)
        {
            float distance = MathF.Abs(authoredX - component.Spec.Geometry.Wheel(i, vehicle.body.Dir < 0).X);
            if (distance < closest) { closest = distance; wheel = i; }
        }
        if ((telemetry.ContactMask & (1 << wheel)) == 0) return false;
        float compression = component.Spec.Wheeled != null
            ? TruckAxleFrame.Stroke(telemetry.PackedCompressions, wheel, component.Spec.Suspension.RestLength, component.Spec.Suspension.ProbeTravel)
            : TruckAxleFrame.LegacyCompression(telemetry.PackedCompressions, wheel, component.Spec.Suspension.RestLength);
        float groundY = component.Spec.Chassis.ContactHeight - component.Spec.Suspension.RestLength + compression;
        return local.Y >= groundY - .18f;
    }

    private Character[] nearby = new Character[64];
    private int nearbyCount;

    private readonly System.Collections.Generic.HashSet<Character> gathered = new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
    private readonly Func<Fixture, bool> gather;
    private Vector2 gatherMin, gatherMax;

    internal VehicleCrushSystem() => gather = GatherFixture;

    private bool GatherFixture(Fixture fixture)
    {
        if (fixture?.Body is not { Enabled: true } body) return true;
        Character target = CharacterOf(VehicleCollisionPolicy.Owner(body.UserData));
        if (!Valid(target)) return true;
        Vector2 at = target.WorldPosition;
        if (at.X < gatherMin.X || at.X > gatherMax.X || at.Y < gatherMin.Y || at.Y > gatherMax.Y || !gathered.Add(target)) return true;
        if (nearbyCount == nearby.Length) Array.Resize(ref nearby, nearby.Length * 2);
        nearby[nearbyCount++] = target;
        return true;
    }

    private void Gather(Vector2 min, Vector2 max)
    {
        int previous = nearbyCount;
        nearbyCount = 0; gathered.Clear(); gatherMin = min; gatherMax = max;
        Vector2 worldMin = ConvertUnits.ToSimUnits(min), worldMax = ConvertUnits.ToSimUnits(max);
        for (int frame = -1; frame < Submarine.Loaded.Count; frame++)
        {
            if (frame >= 0 && !VehicleFrames.Overlaps(frame, worldMin, worldMax)) continue;
            Vector2 offset = frame < 0 ? Vector2.Zero : Submarine.Loaded[frame].SimPosition;
            var bounds = new FarseerPhysics.Collision.AABB(worldMin - offset, worldMax - offset);
            GameMain.World.QueryAABB(gather, ref bounds);
        }
        if (nearbyCount < previous) Array.Clear(nearby, nearbyCount, previous - nearbyCount);
    }

    internal void Collect(Item vehicle, VostokVehicleComponent component, in VehicleTelemetry telemetry, uint tick, float dt)
    {
        if (vehicle.body is not { Enabled: true } body || component == null || component.Rotor != null || telemetry.ContactCount == 0 ||
            telemetry.TotalLoad <= component.ContactDamage.CrushForceThreshold) return;
        Body chassis = body.FarseerBody;

        float speed = MathF.Max(MathF.Abs(chassis.GetLocalVector(chassis.LinearVelocity).X), MathF.Abs(telemetry.BeltSpeed));
        if (!float.IsFinite(speed) || speed < .35f) return;
        // A slow rolling truck cannot crush a pedestrian whom its 2.5D hull lets through.
        // Keep the loaded-wheel test for prone victims and actual strikes.
        bool passing = component.Interaction.Cabin != null && chassis.LinearVelocity.LengthSquared() < 1.60f * 1.60f &&
            MathF.Abs(chassis.AngularVelocity) < .55f;
        float reach = Reach * vehicle.Scale;
        Gather(vehicle.WorldPosition - new Vector2(reach), vehicle.WorldPosition + new Vector2(reach));
        for (int c = 0; c < nearbyCount; c++)
        {
            Character target = nearby[c];
            if (passing && target.IsHuman && !target.IsDead && target.Stun <= .1f && !target.IsRagdolled) continue;
            if (!Valid(target) || target.GodMode || target.Mass > chassis.Mass * .25f ||
                Vector2.DistanceSquared(vehicle.WorldPosition, target.WorldPosition) > Reach * Reach * vehicle.Scale * vehicle.Scale) continue;
            Limb[] limbs = target.AnimController.Limbs;
            Limb trapped = null;
            int trappedCount = 0;
            byte trappedWheels = 0;
            for (int l = 0; l < limbs.Length; l++)
            {
                Limb limb = limbs[l];
                if (limb is not { Removed: false, IsSevered: false, body: { PhysEnabled: true } limbBody } ||
                    !IsInLoadedBelt(vehicle, component, in telemetry, ConvertUnits.ToSimUnits(limb.WorldPosition) -
                        (vehicle.Submarine?.SimPosition ?? Vector2.Zero), out int wheel)) continue;
                if (trapped == null || limb.Mass > trapped.Mass) trapped = limb;
                trappedCount++;
                trappedWheels |= (byte)(1 << wheel);
            }
            if (trapped == null || !HasOpposingSupport(target, chassis, -chassis.GetWorldVector(Vector2.UnitY))) continue;
            int index = Find(vehicle, target);
            ref Pair pair = ref pairs.At(index);
            pair.SampleTick = tick;
            pair.Audible.Touch(Timing.TotalTime);
            int totalPackedLoad = 0, trappedPackedLoad = 0;
            for (int wheel = 0; wheel < component.Spec.Geometry.RoadWheelCount; wheel++)
            {
                int load = (int)((telemetry.PackedLoads >> (wheel * 8)) & 255ul);
                totalPackedLoad += load;
                if ((trappedWheels & (1 << wheel)) != 0) trappedPackedLoad += load;
            }
            pair.Force = totalPackedLoad == 0 ? 0 : telemetry.TotalLoad * trappedPackedLoad / totalPackedLoad *
                Math.Clamp(trappedCount * .35f, .35f, 1f);
            pair.BeltSpeed = speed;
            pair.LastSeen = Timing.TotalTime;
            pair.Spec = component.ContactDamage;
            pair.WorldPoint = trapped.WorldPosition;
            pair.Normal = -chassis.GetWorldVector(Vector2.UnitY);
            pair.UnderVehicle = true;
            if (pair.ContactLimb != trapped) pair.Injury = 0;
            pair.ContactLimb = trapped;
            target.SetStun(.75f, true);
            Vector2 localVelocity = chassis.GetLocalVector(trapped.body.LinearVelocity);
            float projection = component.Steering.Projection * (component.Steering.Aligned ? 1 : .5f);
            float beltVelocity = chassis.GetLocalVector(chassis.GetLinearVelocityFromWorldPoint(trapped.body.FarseerBody.WorldCenter)).X +
                body.Dir * telemetry.BeltSpeed * projection;

            Vector2 delta = new(Math.Clamp(beltVelocity - localVelocity.X, -.6f, .6f), 0);
            trapped.body.ApplyLinearImpulse(chassis.GetWorldVector(delta) * trapped.Mass * Math.Clamp(dt * 12f, 0, 1));
        }
    }

    internal void ApplyCollected(uint tick, float dt)
    {
        Array.Clear(nearby, 0, nearbyCount); nearbyCount = 0; gathered.Clear();
        if (!float.IsFinite(dt) || dt <= 0) return;
        double now = Timing.TotalTime;
        for (int i = pairs.Count - 1; i >= 0; i--)
        {
            ref Pair pair = ref pairs.At(i);
            if (pair.Vehicle is not { Removed: false } || !Valid(pair.Target) || now - pair.LastSeen > 2)
            { Drop(i); continue; }
            if (pair.SampleTick != tick)
            {
                if (now - pair.LastSeen > .15) pair.Damage = pair.Duration = 0;
                continue;
            }
            float pressureDamage = MathF.Max(0, pair.Force - pair.Spec.CrushForceThreshold) / pair.Spec.CrushNewtonsPerDamageSecond;
            float damageRate = MathF.Min(pair.Spec.MaximumCrushDamagePerSecond,
                pressureDamage * Math.Clamp((pair.BeltSpeed - .35f) / .75f, 0f, 2f));
            if (!float.IsFinite(damageRate) || damageRate <= 0) continue;
            pair.Damage += damageRate * dt;
            pair.Duration += dt;
            if (pair.Duration < .10f) continue;
            Apply(pair.Vehicle, pair.Target, pair.WorldPoint, pair.Damage, .75f, false);
            pair.Injury += pair.Damage;
            if (pair.Injury >= 55f && pair.ContactLimb != null)
            {
                if (SeverLimb(pair.Target, pair.ContactLimb) && pair.Audible.Admit(now, SeverStrength))
                    Emit(pair.Vehicle, pair.WorldPoint, pair.Normal, SeverStrength);
                pair.Injury = 0;
            }
            if (now >= pair.NextEffect)
            {
                pair.Target.CurrentHull?.AddDecal(!pair.Target.BloodDecalName.IsEmpty ? pair.Target.BloodDecalName : BloodDecalId, pair.WorldPoint, .75f, false);
                pair.NextEffect = now + DecalSeconds;
            }
            if (pair.Audible.Admit(now, pair.Damage))
                Emit(pair.Vehicle, pair.WorldPoint, pair.Normal, pair.Damage);
            pair.Damage = pair.Duration = 0;
        }
    }

    private static bool SeverLimb(Character target, Limb limb)
    {
        LimbJoint[] joints = target.AnimController.LimbJoints;
        if (joints == null) return false;
        for (int i = 0; i < joints.Length; i++)
        {
            LimbJoint joint = joints[i];
            if (joint != null && !joint.IsSevered && (joint.LimbA == limb || joint.LimbB == limb))
            {
                if (target.AnimController.SeverLimbJoint(joint)) return true;
            }
        }
        return false;
    }

    private static bool HasOpposingSupport(Character target, Body chassis, Vector2 push)
    {
        if (Supports(target.AnimController.Collider?.FarseerBody, chassis, target, push)) return true;
        Limb[] limbs = target.AnimController.Limbs;
        for (int i = 0; i < limbs.Length; i++)
            if (limbs[i] is { Removed: false, IsSevered: false, body: { } body } && Supports(body.FarseerBody, chassis, target, push)) return true;
        return false;
    }

    private static bool Supports(Body body, Body chassis, Character target, Vector2 push)
    {
        if (body == null || !body.Enabled) return false;
        for (ContactEdge edge = body.ContactList; edge != null; edge = edge.Next)
        {
            Contact contact = edge.Contact;
            if (contact == null || !contact.Enabled || !contact.IsTouching || contact.Manifold.PointCount == 0) continue;
            Fixture own = ReferenceEquals(contact.FixtureA.Body, body) ? contact.FixtureA : contact.FixtureB;
            Fixture other = ReferenceEquals(own, contact.FixtureA) ? contact.FixtureB : contact.FixtureA;
            if (own.IsSensor || other.IsSensor || other.Body == chassis || CharacterOf(other.Body.UserData) == target ||
                other.Body.UserData is Item item && item.body?.FarseerBody == chassis) continue;
            contact.GetWorldManifold(out Vector2 normal, out _);
            if (!ReferenceEquals(contact.FixtureA, own)) normal = -normal;
            if (Vector2.Dot(normal, push) > .35f) return true;
        }
        return false;
    }

    private int Find(Item vehicle, Character target)
    {
        int index = pairs.GetOrAdd(vehicle, target, out bool added);
        if (added) pairs.At(index) = new Pair { Vehicle = vehicle, Target = target, LastSeen = Timing.TotalTime };
        return index;
    }

    private void Drop(int index) => pairs.RemoveAt(index);

    private void Apply(Item vehicle, Character target, Vector2 point, float damage, float stun, bool sound)
    {
        damageAfflictions[0] ??= AfflictionPrefab.ImpactDamage.Instantiate(1);
        damageAfflictions[0].Strength = damage;
        damageAfflictions[1] ??= AfflictionPrefab.InternalDamage.Instantiate(1);
        damageAfflictions[1].Strength = damage * 0.65f;
        damageAfflictions[2] ??= AfflictionPrefab.Bleeding.Instantiate(1);
        damageAfflictions[2].Strength = MathF.Min(100f, damage * 0.45f);
        Character driver = VostokVehicleRiderComponent.Occupant(vehicle, 0);
        damageAfflictions[0].Source = driver;
        damageAfflictions[1].Source = driver;
        damageAfflictions[2].Source = driver;
        target.AddDamage(point, damageAfflictions, stun, sound, attacker: driver);
    }

    private static void Emit(Item vehicle, Vector2 point, Vector2 normal, float damage)
    {
        float angle = MathF.Atan2(normal.Y, normal.X);
        byte packed = (byte)Math.Clamp((int)MathF.Round((angle + MathF.PI) * (255f / (2 * MathF.PI))), 0, 255);
        VehicleImpactChannel.Emit(vehicle.ID, point, VehicleCosmeticEventKind.Crush, packed,
            (byte)Math.Clamp((int)MathF.Round(damage * (255f / 240f)), 32, 255));
    }

    private static Character CharacterOf(object value) => value is Limb limb ? limb.character : value as Character;
    private static bool Valid(Character target) => target is { Removed: false, AnimController: not null } &&
        !VostokVehicleRiderComponent.IsSeated(target) && !VehicleBoardingService.IsBoarding(target);
    internal void Clear() { pairs.Clear(); Array.Clear(nearby, 0, nearbyCount); nearbyCount = 0; gathered.Clear(); }
}
