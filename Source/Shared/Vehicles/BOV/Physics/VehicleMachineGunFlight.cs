using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleMachineGunFlight
{
    private const float RicochetRetention = .45f;
    private static readonly Identifier GunshotId = "gunshotwound".ToIdentifier();

    private struct Bullet
    {
        internal Item Launcher;
        internal VehicleTacticalState Tactical;
        internal Character Attacker;
        internal Vector2 Position, Velocity;
        internal VehicleBulletSpec Spec;
        internal FixedStepClock Clock;
        internal float Distance, Age, Drag, Range, ReferenceSpeed, ReferenceMach;
        internal ushort Sequence, Carrier;
        internal uint Epoch;
        internal byte Contacts;
        internal byte Station;
        internal bool Ricocheted;
        internal byte Bounces, Penetrations;
    }

    private static readonly DenseBuffer<Bullet> Bullets = new(512);

    internal const byte CommanderStation = 0;
    internal static byte StationOf(VehicleAutomaticStation station) => (byte)(station + 1);

    internal static bool Launch(Item launcher, Character attacker, Vector2 world, Vector2 direction, ushort sequence,
        VehicleBulletSpec spec, byte station)
    {
        if (GameMain.NetworkMember?.IsClient == true ||
            launcher.GetComponent<VostokVehicleComponent>() is not { } tracked) return false;
        Vector2 position = ConvertUnits.ToSimUnits(world);
        Vector2 inherited = launcher.body.FarseerBody.GetLinearVelocityFromWorldPoint(position - (launcher.Submarine?.SimPosition ?? Vector2.Zero)) +
            (launcher.Submarine?.Velocity ?? Vector2.Zero);
        Bullets.Add(new Bullet { Launcher = launcher, Tactical = tracked.Tactical, Attacker = attacker, Position = position,
            Velocity = direction * VehicleBulletBallistics.MuzzleSpeed(spec.Velocity, VehicleFireSupport.Air.MuzzleVelocityFactor, sequence, station) + inherited,
            Spec = spec, Sequence = sequence, Carrier = launcher.ID, Epoch = Plugin.VehicleGeneration(launcher.ID), Station = station,
            Drag = VehicleWorldScale.FlightDragPerMetre(spec.Drag), Range = VehicleWorldScale.FlightDistance(spec.Range),
            ReferenceSpeed = VehicleWorldScale.FlightSpeed(spec.Velocity), ReferenceMach = ProjectileAerodynamics.ReferenceMach(spec.Velocity) });
        return true;
    }

    internal static void Step(float dt)
    {
        if (GameMain.NetworkMember?.IsClient == true || !float.IsFinite(dt) || dt <= 0) return;
        for (int i = Bullets.Count - 1; i >= 0; i--)
        {
            ref Bullet bullet = ref Bullets.At(i);
            bullet.Clock.Add(dt);
            VehicleLaserQuery query = bullet.Tactical.MachineGunQuery ??= new VehicleLaserQuery(bullet.Launcher, hitCharacters: true);
            while (bullet.Clock.Take(VehicleBulletBallistics.MaximumStep))
            {
                if (Advance(ref bullet, query)) continue;
                Remove(i);
                break;
            }
        }
    }

    private static bool Advance(ref Bullet bullet, VehicleLaserQuery query)
    {
        const float dt = VehicleBulletBallistics.MaximumStep;
        bullet.Age += dt;
        Vector2 start = bullet.Position;
        VehicleBulletBallistics.Step(ref bullet.Position, ref bullet.Velocity, bullet.Drag, bullet.ReferenceMach, dt, VehicleFireSupport.AirFlight);
        Vector2 travel = bullet.Position - start;
        bullet.Position = start;
        float length = travel.Length();
        if (!float.IsFinite(length) || length <= .0001f) return false;
        if (query.Measure(bullet.Position, travel / length, length, out Vector2 point, out Fixture surface))
        {
            bullet.Distance += Vector2.Distance(start, point);
            if (!Hit(ref bullet, surface, point, query.HitNormal) || bullet.Distance >= bullet.Range || bullet.Age >= 8) return false;
            bullet.Position = point + bullet.Velocity * (.01f / MathF.Max(.001f, bullet.Velocity.Length()));
            return true;
        }
        bullet.Position += travel; bullet.Distance += length;
        return bullet.Distance < bullet.Range && bullet.Age < 8;
    }

    private static bool Hit(ref Bullet bullet, Fixture surface, Vector2 simPoint, Vector2 normal)
    {
        object owner = surface.Body.UserData is PhysicsBody body ? body.UserData : surface.Body.UserData;
        Vector2 point = ConvertUnits.ToDisplayUnits(simPoint);
        Character target = owner is Limb limb ? limb.character : owner as Character;
        float energy = Math.Clamp(bullet.Velocity.LengthSquared() / (bullet.ReferenceSpeed * bullet.ReferenceSpeed), .1f, 1f);
        Vector2 direction = Vector2.Normalize(bullet.Velocity);
        float cosine = normal.LengthSquared() > .0001f ? Math.Clamp(-Vector2.Dot(direction, Vector2.Normalize(normal)), 0f, 1f) : 1f;
        uint roll = (uint)(bullet.Sequence * 2654435761u ^ (uint)bullet.Bounces * 40503u ^ (uint)(bullet.Distance * 7f));
        bool glance = (((roll ^ (roll >> 13)) * 1274126177u >> 8) & 0xffffff) * (1f / 16777216f) < VehicleBulletDispersion.RicochetProbability(cosine, energy);
        MachineGunImpact material = owner is Limb or Character ? MachineGunImpact.Flesh : owner is Item or Structure ? MachineGunImpact.Metal : MachineGunImpact.Earth;
        bool through = false;
        if (target is { Removed: false, IsDead: false } && target != bullet.Attacker)
            Wound(target, in bullet, point, energy);
        else if (owner is Structure structure)
        {
            int section = structure.FindSectionIndex(point, world: true, clamp: true);
            if (section >= 0) structure.AddDamage(section, 3 * energy, bullet.Attacker);
            through = !glance && bullet.Penetrations < 2 && bullet.Spec.PenetrationMm * MathF.Pow(energy, .7f) >= 18f;
        }
        else if (owner is Item vehicle && vehicle.HasTag(Plugin.VehicleTagId))
        {
            material = StrikeVehicle(vehicle, in bullet, point, normal, energy);
            glance = material == MachineGunImpact.ArmorGlance;
        }
        else if (owner is Item item)
            item.Condition = MathF.Max(0, item.Condition - 5 * energy);
        if (target == null && surface.Body.BodyType == BodyType.Dynamic)
            surface.Body.ApplyLinearImpulse(bullet.Velocity * (bullet.Spec.Velocity / bullet.ReferenceSpeed * bullet.Spec.Mass),
                simPoint - ((owner as Item)?.Submarine?.SimPosition ?? Vector2.Zero));
        if (bullet.Spec.ExplosiveRadius > 0)
            VehicleExplosion.Apply(new Explosion(bullet.Spec.ExplosiveRadius, bullet.Spec.ExplosiveDamage * .3f, bullet.Spec.ExplosiveDamage,
                bullet.Spec.ExplosiveDamage * 2, bullet.Spec.ExplosiveDamage), VehicleBlastField.StandOff(point, bullet.Velocity), bullet.Launcher, bullet.Attacker);
        Input.VehicleMachineGunChannel.Impact(bullet.Carrier, bullet.Epoch, bullet.Spec.Mass, ++bullet.Contacts, point, MathF.Atan2(normal.Y, normal.X), bullet.Sequence, material, bullet.Station);
        if (bullet.Spec.ExplosiveRadius > 0) return false;
        if (through)
        {
            bullet.Penetrations++;
            bullet.Velocity *= MathF.Sqrt(.4f);
            return true;
        }
        if (target != null || !glance || bullet.Bounces >= 2) return false;
        bullet.Bounces++; bullet.Ricocheted = true;
        float scatter = (((roll >> 5) & 255) / 127.5f - 1f) * .1f;
        Vector2 unit = Vector2.Normalize(normal);
        Vector2 reflected = Vector2.Reflect(bullet.Velocity, unit);
        float c = MathF.Cos(scatter), sn = MathF.Sin(scatter);
        bullet.Velocity = new Vector2(reflected.X * c - reflected.Y * sn, reflected.X * sn + reflected.Y * c) * (RicochetRetention * (1f - .45f * (1f - cosine)));
        return true;
    }

    private static Vector2 Nudge(Vector2 momentum)
    {
        const float Limit = .55f;
        float length = momentum.Length();
        return length > Limit ? momentum * (Limit / length) : momentum;
    }

    private static void Wound(Character target, in Bullet bullet, Vector2 point, float energy)
    {
        float damage = bullet.Spec.Damage * energy;
        AfflictionPrefab wound = AfflictionPrefab.Prefabs.TryGet(GunshotId, out AfflictionPrefab gunshot) ? gunshot : AfflictionPrefab.InternalDamage;
        target.AddDamage(point, new[] { wound.Instantiate(damage * .8f), AfflictionPrefab.Bleeding.Instantiate(damage * .35f) },
            .12f, true, attackImpulse: Nudge(bullet.Velocity * (bullet.Spec.Velocity / bullet.ReferenceSpeed * bullet.Spec.Mass)),
            attacker: bullet.Attacker);
    }

    private static MachineGunImpact StrikeVehicle(Item vehicle, in Bullet bullet, Vector2 point, Vector2 normal, float energy)
    {
        if (vehicle.Condition <= 0f || vehicle.GetComponent<VostokVehicleComponent>() is not { Modules: { } modules } tracked)
            return MachineGunImpact.ArmorStopped;
        Damage.Penetrator penetrator = Damage.Penetrator.Bullet(bullet.Spec.Mass, bullet.Spec.Velocity, bullet.Spec.PenetrationMm, bullet.Spec.Damage, energy);
        uint seed = bullet.Sequence * 747796405u ^ (uint)vehicle.ID * 2891336453u ^ (uint)bullet.Station * 40503u;
        Damage.StrikeReport report = Damage.ArmorStrike.Strike(vehicle, tracked, modules, in penetrator, point, bullet.Velocity,
            normal.LengthSquared() > .0001f ? normal : -bullet.Velocity, false, seed, bullet.Attacker);
        return report.Outcome switch
        {
            VehicleImpactOutcome.Ricochet => MachineGunImpact.ArmorGlance,
            VehicleImpactOutcome.Penetrated => MachineGunImpact.ArmorPerforated,
            _ => MachineGunImpact.ArmorStopped
        };
    }

    private static void Remove(int index) => Bullets.RemoveAt(index);
    internal static void Reset() => Bullets.Clear();
}
