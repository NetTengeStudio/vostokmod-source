using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal static class SectionBodyCoupling
{
    internal static bool Configure(ref bool configured, in SectionMotion motion, Body body, ProjectedHull hull,
        in InertiaTensor inertia, float mass, Vector3 modelCentre, float worldScale, float meshScale)
    {
        if (body.SleepingAllowed) body.SleepingAllowed = false;
        Attitude attitude = motion.Pose;
        Matrix orientation = MeshArticulation.Picture(attitude.Forward, attitude.Up, attitude.Left, body.Rotation);
        Vector2 centre = body.WorldCenter, velocity = body.LinearVelocity;
        if (!hull.Update(body, in orientation, meshScale) && configured) return false;
        Vector3 offset = attitude.ToWorld(modelCentre) * worldScale;
        Vector2 local = Vector2.Transform(new Vector2(offset.X, offset.Y), Matrix.CreateRotationZ(-body.Rotation));
        float centroidal = inertia.About(attitude.ToBody(Vector3.UnitZ)) * worldScale * worldScale;
        body.GravityScale = worldScale; body.Mass = mass; body.LocalCenter = local;
        body.Inertia = BodyInertia.AboutOrigin(centroidal, mass, local);
        if (configured) body.SetTransform(body.Position + centre - body.WorldCenter, body.Rotation);
        body.LinearVelocity = velocity; configured = true;
        return true;
    }

    internal static void Step(ref SectionMotion motion, ref QuietClock quiet, Body body, ProjectedHull hull,
        in InertiaTensor inertia, Vector3 modelCentre, float scale, float dt)
    {
        if (!body.Awake)
        {
            if (!QuietClock.Disturbed(Energy(in motion, body, in inertia, scale))) return;
            quiet = default;
        }
        float depth = motion.Pose.ToWorld(modelCentre).Z * scale;
        RotorcraftCoupling.ResolveHullContacts(motion.Pose, ref motion.AngularVelocity, inertia, scale, depth, body, hull, dt, out bool touching);
        bool sleeping = quiet.Step(touching ? Energy(in motion, body, in inertia, scale) : float.MaxValue, dt);
        if (sleeping)
        {
            motion.AngularVelocity = Vector3.Zero;
            body.LinearVelocity = Vector2.Zero; body.AngularVelocity = 0f; body.Awake = false;
            return;
        }
        body.AngularVelocity = motion.Advance(in inertia, body.Rotation, dt);
        if (!body.Awake) body.Awake = true;
    }

    private static float Energy(in SectionMotion motion, Body body, in InertiaTensor inertia, float scale) =>
        RotorcraftLifecycle.SpecificEnergy(body.LinearVelocity / scale, motion.AngularVelocity, in motion.Pose, in inertia, body.Mass);
}
