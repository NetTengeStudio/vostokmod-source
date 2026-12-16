using System;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using FarseerPhysics.Collision;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal readonly struct RotorcraftBodyMass
{
    internal readonly float Mass, Inertia;
    internal readonly Vector2 LocalCenter;

    internal RotorcraftBodyMass(float mass, Vector2 localCenter, float inertia)
    {
        Mass = mass; LocalCenter = localCenter; Inertia = inertia;
    }
}

internal static class RotorcraftCoupling
{
    internal static void Begin(RotorcraftRuntime runtime, Body body, float heading)
    {
        if (!runtime.State.Attitude.IsFinite) throw new InvalidOperationException("Nonfinite rotorcraft attitude at the physics boundary");
        if (!runtime.Synced)
        {
            if (runtime.RemoteTickKnown) runtime.AttachBody(body.Rotation, body.AngularVelocity);
            else runtime.Resync(body.Rotation, body.AngularVelocity, heading);
        }
        else runtime.FoldContacts(body.Rotation, body.AngularVelocity);
    }

    internal static Vector2 ModelCenterLocal(RotorcraftSpec spec, Attitude attitude, float screenTilt, float worldScale)
    {
        Vector3 offset = attitude.ToWorld(spec.Airframe.CenterOfMass) * worldScale;
        return Vector2.Transform(new Vector2(offset.X, offset.Y), Matrix.CreateRotationZ(-screenTilt));
    }

    internal static void ConfigureMass(RotorcraftRuntime runtime, Body body, float mass, Vector2 localCenter, Vector3 payloadInertia, Vector3 firstMoment = default, Vector3 products = default)
    {
        Vector3 previousMassCenter = runtime.Mass.Center;
        runtime.Mass = RotorcraftMass.Compose(runtime.Spec.Airframe, mass, firstMoment, payloadInertia, products);
        float centroidal = runtime.Mass.PlanarInertia(in runtime.State.Attitude) * runtime.WorldScale * runtime.WorldScale;
        Vector2 velocity = body.LinearVelocity, previousCenter = body.WorldCenter;
        Vector3 offset = runtime.State.Attitude.ToWorld(runtime.Mass.Center) * runtime.WorldScale;
        localCenter += Vector2.Transform(new Vector2(offset.X, offset.Y), Matrix.CreateRotationZ(-body.Rotation));
        body.GravityScale = runtime.WorldScale;
        if (body.Mass != mass) body.Mass = mass;
        if (body.LocalCenter != localCenter) body.LocalCenter = localCenter;
        float inertia = Core.BodyInertia.AboutOrigin(centroidal, mass, localCenter);
        if (body.Inertia != inertia) body.Inertia = inertia;
        Vector3 movement = runtime.State.Attitude.ToWorld(runtime.Mass.Center - previousMassCenter) * runtime.WorldScale;
        if (runtime.MassBound)
        {
            Vector2 desired = previousCenter + new Vector2(movement.X, movement.Y);
            if (desired != body.WorldCenter) body.SetTransform(body.Position + desired - body.WorldCenter, body.Rotation);
        }
        else { runtime.MassBound = true; movement = new Vector3(body.WorldCenter - previousCenter, movement.Z); }
        Vector3 shiftVelocity = Vector3.Cross(runtime.State.AngularVelocity, movement);
        body.LinearVelocity = velocity + new Vector2(shiftVelocity.X, shiftVelocity.Y);
    }

    internal static RotorcraftBodyMass Advance(RotorcraftRuntime runtime, Body body, in RotorcraftEnvironment environment, RotorcraftDamage damage,
        ReadOnlySpan<GearSample> gear, Vector2 velocity, float dt, bool destroyed = false, Vector2 worldFrameOffset = default)
    {
        RotorcraftSpec spec = runtime.Spec;
        float mass = runtime.Mass.Mass;
        Vector2 center = body.WorldCenter / runtime.WorldScale;
        velocity /= runtime.WorldScale;
        PilotInput input = runtime.Cinematic.Active
            ? new PilotInput { Hover = true, GearDown = runtime.GearDown, Brake = runtime.Cinematic.Target.Landing || !runtime.Cinematic.Target.Active && runtime.Report.WeightOnWheels,
                Collective = !runtime.Cinematic.Target.Active ? 0f : runtime.Cinematic.Target.Landing ? -1f : 1f }
            : runtime.CurrentInput();
        runtime.AutomationAvailable = RotorcraftFlightControl.AutomationAvailable(spec.Controls, damage.Hydraulics);
        runtime.AutomationAvailable &= !destroyed;
        Vector3 controlArm = -runtime.State.Attitude.ToWorld(runtime.Mass.Center);
        Vector3 controlVelocity = new Vector3(velocity, 0f) + Vector3.Cross(runtime.State.AngularVelocity, controlArm);
        Vector2 controlPosition = center + worldFrameOffset / runtime.WorldScale + new Vector2(controlArm.X, controlArm.Y);
        RotorcraftControls command = destroyed ? default
            : RotorcraftFlightControl.Command(spec, ref runtime.Control, in input, in runtime.State, in environment, damage, mass, new Vector2(controlVelocity.X, controlVelocity.Y), controlPosition, runtime.Report.WeightOnWheels, dt,
                runtime.Cinematic.Active ? runtime.Cinematic.Target : default);
        RotorcraftFlightModel.Step(spec, ref runtime.State, in command, in environment, damage, gear, mass, center, velocity, dt, out runtime.Report, destroyed);
        body.ApplyForce(runtime.Report.Force * runtime.WorldScale, body.WorldCenter);
        float centroidal = runtime.Mass.PlanarInertia(in runtime.State.Attitude) * runtime.WorldScale * runtime.WorldScale;
        return new RotorcraftBodyMass(mass, body.LocalCenter, Core.BodyInertia.AboutOrigin(centroidal, mass, body.LocalCenter));
    }

    internal static float ResolveHullContacts(RotorcraftRuntime runtime, Body body, ProjectedHull hull, float dt, out bool touching)
    {
        float depth = runtime.State.Attitude.ToWorld(runtime.Spec.Airframe.CenterOfMass + runtime.Mass.Center).Z * runtime.WorldScale;
        return ResolveHullContacts(runtime.State.Attitude, ref runtime.State.AngularVelocity, runtime.Mass.Inertia, runtime.WorldScale, depth, body, hull, dt, out touching);
    }

    internal static float ResolveHullContacts(Attitude attitude, ref Vector3 angularVelocity, InertiaTensor inertia, float scale, float centreDepth, Body body, ProjectedHull hull, float dt, out bool touching)
    {
        touching = false;
        if (!(dt > 0f)) return 0f;
        Span<HullContact> contacts = stackalloc HullContact[RotorcraftHullContact.MaximumContacts];
        float total = 0f;
        Vector2 centre = body.WorldCenter;
        float cos = MathF.Cos(body.Rotation), sin = MathF.Sin(body.Rotation);
        int count = 0;
        for (ContactEdge edge = body.ContactList; edge != null; edge = edge.Next)
        {
            Contact contact = edge.Contact;
            if (contact == null || !contact.IsTouching || !contact.Enabled || contact.FixtureA.IsSensor || contact.FixtureB.IsSensor) continue;
            touching = true;
            bool first = contact.FixtureA.Body == body;
            Fixture own = first ? contact.FixtureA : contact.FixtureB;
            contact.GetWorldManifold(out Vector2 normal, out FixedArray2<Vector2> points);
            FarseerContactFrame.Applied(contact, body, out Vector2 appliedNormal, out FixedArray2<Vector2> appliedPoints, out Vector2 appliedCenter);
            Vector2 toward = first ? normal : -normal;
            float near = 0f, far = 0f;
            bool measured = hull != null && hull.SupportDepth(own, new Vector2(cos * toward.X + sin * toward.Y, -sin * toward.X + cos * toward.Y),
                2f * own.Shape.Radius + Settings.LinearSlop, out near, out far);
            Vector2 tangent = new(appliedNormal.Y, -appliedNormal.X);
            ref Manifold manifold = ref contact.Manifold;
            Vector2 inward = first ? -normal : normal;
            for (int p = 0; p < manifold.PointCount; p++)
            {
                float normalImpulse = manifold.Points[p].NormalImpulse;
                total += normalImpulse;
                if (!measured || count == contacts.Length) continue;
                Vector2 applied = (appliedNormal * normalImpulse + tangent * manifold.Points[p].TangentImpulse) * (first ? -1f : 1f);
                contacts[count++] = new HullContact
                {
                    Arm = (points[p] - centre) / scale, Normal = inward, Impulse = applied / scale, Friction = contact.Friction,
                    AppliedArm = (appliedPoints[p] - appliedCenter) / scale, AppliedArmKnown = true,
                    RollingResistance = hull.RollingResistance * contact.Friction,
                    SurfaceVelocity = (first ? contact.FixtureB : contact.FixtureA).Body.GetLinearVelocityFromWorldPoint(points[p]) / scale,
                    NearDepth = (near - centreDepth) / scale, FarDepth = (far - centreDepth) / scale
                };
            }
        }
        if (count > 0)
        {
            HullBodyState state = new() { Velocity = body.LinearVelocity / scale, AngularVelocity = angularVelocity };
            float planarInertia = Core.BodyInertia.Centroidal(body.Inertia, body.Mass, body.LocalCenter) / (scale * scale);
            state = RotorcraftHullContact.Resolve(state, in attitude, inertia.Factor(), body.Mass,
                planarInertia, contacts[..count]);
            body.LinearVelocity = state.Velocity * scale;
            angularVelocity = state.AngularVelocity;
        }
        return total / dt;
    }

    internal static void Finish(RotorcraftRuntime runtime, Body body, float dt)
    {
        body.AngularVelocity = runtime.WriteTilt(body.Rotation, dt);
        runtime.LastPosition = body.Position; runtime.LastVelocity = body.LinearVelocity; runtime.LastStep = dt; runtime.Tracked = true;
    }

    internal static bool Relocated(RotorcraftRuntime runtime, Body body)
    {
        if (!runtime.Tracked) return false;
        Vector2 expected = runtime.LastPosition + runtime.LastVelocity * runtime.LastStep;
        if (Vector2.Distance(body.Position, expected) <= LandingGearModel.ProbeAbove * runtime.WorldScale) return false;
        runtime.Seated = false; runtime.Tracked = false;
        return true;
    }
}
