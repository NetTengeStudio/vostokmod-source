using System;
using System.Collections.Generic;
using Barotrauma;
using Vostok.Vehicles.Core;
using FarseerPhysics;
using FarseerPhysics.Collision;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class GroundVehicleImpact
{
    private struct Sample { internal Contact Contact; internal Body Peer; internal Vector2 LocalPoint, Normal; internal float Closing, OwnShare; internal int PointIndex; internal bool BumpStopVertical; }
    private struct Episode
    {
        internal Body Peer;
        internal bool Fired;
        internal uint Seen;
        internal Vector2 Impulse, PointSum;
        internal float Energy, PeerEnergy, ScalarImpulse;
    }
    private readonly List<Sample> samples = new(8);
    private readonly List<Episode> episodes = new(8);

    internal void Observe(Fixture own, Fixture other, Contact contact)
    {
        if (contact == null || other.IsSensor || own.IsSensor ||
            VehicleCollisionPolicy.Owner(other.Body.UserData) is Character or Limb) return;
        for (int i = 0; i < samples.Count; i++) if (ReferenceEquals(samples[i].Contact, contact)) return;
        contact.GetWorldManifold(out Vector2 normal, out FixedArray2<Vector2> points);
        if (!ReferenceEquals(contact.FixtureA, own)) normal = -normal;
        bool isBumpStop = own.UserData is VehicleFixtureRole.SuspensionStop;
        Vector2 up = isBumpStop ? new Vector2(-MathF.Sin(own.Body.Rotation), MathF.Cos(own.Body.Rotation)) : default;
        bool bumpVertical = isBumpStop && Vector2.Dot(normal, -up) > 0.65f;
        for (int i = 0; i < contact.Manifold.PointCount; i++)
        {
            Vector2 relative = own.Body.GetLinearVelocityFromWorldPoint(points[i]) - other.Body.GetLinearVelocityFromWorldPoint(points[i]);
            float closing = Vector2.Dot(relative, normal);
            if (!(closing > 0) || !float.IsFinite(closing)) continue;
            float ownInverse = InverseAt(own.Body, points[i], normal), peerInverse = InverseAt(other.Body, points[i], normal);
            float share = WheeledImpactMath.EnergyShare(ownInverse, peerInverse);
            samples.Add(new Sample { Contact = contact, Peer = other.Body, LocalPoint = own.Body.GetLocalPoint(points[i]),
                Normal = normal, Closing = closing, OwnShare = share, PointIndex = i, BumpStopVertical = bumpVertical });
        }
    }

    internal void After(Item item, VostokVehicleComponent tracked, uint tick)
    {
        Body body = item.body.FarseerBody;
        for (ContactEdge edge = body.ContactList; edge != null; edge = edge.Next)
        {
            Contact contact = edge.Contact;
            if (!contact.Enabled || !contact.IsTouching) continue;
            Body peer = contact.FixtureA.Body == body ? contact.FixtureB.Body : contact.FixtureA.Body;
            int index = Find(peer);
            Episode episode = index < 0 ? new Episode { Peer = peer } : episodes[index];
            episode.Seen = tick;
            if (index < 0) episodes.Add(episode); else episodes[index] = episode;
        }
        for (int i = 0; i < samples.Count; i++)
        {
            Sample sample = samples[i];
            int index = Find(sample.Peer);
            if (index < 0) continue;
            Episode episode = episodes[index];
            if (episode.Fired || !sample.Contact.Enabled) continue;
            ref Manifold manifold = ref sample.Contact.Manifold;
            if (sample.PointIndex >= manifold.PointCount) continue;
            if (sample.BumpStopVertical && sample.Closing < tracked.Spec.Wheeled.ImpactSafeSpeed * 2.5f) continue;
            float impulse = MathF.Max(0, manifold.Points[sample.PointIndex].NormalImpulse);
            float energy = WheeledImpactMath.DissipatedEnergy(impulse, sample.Closing, tracked.Spec.Wheeled.ImpactSafeSpeed);
            if (!(energy > 0)) continue;
            episode.Impulse -= sample.Normal * impulse;
            episode.PointSum += sample.LocalPoint * impulse;
            episode.ScalarImpulse += impulse;
            episode.Energy += energy * sample.OwnShare;
            episode.PeerEnergy += energy * (1 - sample.OwnShare);
            episodes[index] = episode;
        }
        samples.Clear();
        for (int i = episodes.Count - 1; i >= 0; i--)
        {
            Episode episode = episodes[i];
            if (episode.Energy > 0 && !episode.Fired && item.Condition > 0)
            {
                Vector2 point = body.GetWorldPoint(episode.PointSum / episode.ScalarImpulse);
                float impulse = episode.Impulse.Length();
                float loss = Math.Clamp(episode.Energy / tracked.Spec.Wheeled.ImpactEnergyPerHealth, 0, 1);
                item.Condition = MathF.Max(0, item.Condition - item.MaxCondition * loss);
                VehicleModuleId module = ModuleAt(item, tracked, point);
                tracked.Modules.ApplyDamage(module, loss);
                if (VehicleCollisionPolicy.Owner(episode.Peer.UserData) is Item { Removed: false, Condition: > 0 } target &&
                    target != item && target.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled == null && target.ImpactTolerance <= 0)
                    target.Condition = MathF.Max(0, target.Condition - target.MaxCondition *
                        Math.Clamp(episode.PeerEnergy / tracked.Spec.Wheeled.ImpactEnergyPerHealth, 0, 1));
                Vector2 local = body.GetLocalPoint(point);
                if (local.X * item.body.Dir < body.LocalCenter.X * item.body.Dir)
                {
                    tracked.Modules.ApplyDamage(VehicleModuleId.Engine, loss);
                    tracked.Modules.ApplyDamage(VehicleModuleId.Transmission, loss * .5f);
                }
                Vector2 world = FarseerPhysics.ConvertUnits.ToDisplayUnits(point + (item.Submarine?.SimPosition ?? Vector2.Zero));
                if (impulse > 0) VehicleCrashCrew.ApplyGround(item, tracked, impulse, episode.Impulse / impulse, point, world);
                VehicleImpactChannel.Emit(item.ID, world, VehicleCosmeticEventKind.Ram, VehicleImpactChannel.PackAngle(episode.Impulse),
                    (byte)Math.Clamp((int)(MathF.Sqrt(loss) * 255), 1, 255));
                episode.Fired = true;
            }
            episode.Energy = episode.PeerEnergy = episode.ScalarImpulse = 0; episode.Impulse = episode.PointSum = default;
            if (tick - episode.Seen > 1) episodes.RemoveAt(i); else episodes[i] = episode;
        }
    }

    private int Find(Body peer)
    { for (int i = 0; i < episodes.Count; i++) if (ReferenceEquals(episodes[i].Peer, peer)) return i; return -1; }

    private static float InverseAt(Body body, Vector2 point, Vector2 normal)
    {
        if (body.BodyType != BodyType.Dynamic || !(body.Mass > 0)) return 0;
        float inertia = BodyInertia.Centroidal(body.Inertia, body.Mass, body.LocalCenter);
        float arm = WheeledDrive.Cross(point - body.WorldCenter, normal);
        return 1 / body.Mass + (inertia > 0 ? arm * arm / inertia : 0);
    }

    private static VehicleModuleId ModuleAt(Item item, VostokVehicleComponent tracked, Vector2 point)
    {
        Vector2 local = -item.body.FarseerBody.GetLocalPoint(point) * (100 / item.Scale);
        local.X *= item.body.Dir;
        ReadOnlySpan<VehicleHitZone> zones = tracked.ActiveDamageZones;
        VehicleModuleId result = VehicleModuleId.HullSide;
        int priority = -1;
        for (int i = 0; i < zones.Length; i++)
            if (!VehicleModuleState.IsCrew(zones[i].Module) && zones[i].Priority > priority && zones[i].Contains(local))
            { result = zones[i].Module; priority = zones[i].Priority; }
        return result;
    }
}
