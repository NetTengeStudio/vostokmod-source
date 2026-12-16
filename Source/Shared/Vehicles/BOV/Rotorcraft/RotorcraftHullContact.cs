using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal struct HullContact
{
    internal Vector2 Arm, Normal, Impulse, SurfaceVelocity;
    internal Vector2 AppliedArm;
    internal bool AppliedArmKnown;
    internal float Friction, RollingResistance, NearDepth, FarDepth;
}

internal struct HullBodyState
{
    internal Vector2 Velocity;
    internal Vector3 AngularVelocity;
}

internal static class RotorcraftHullContact
{
    internal const int MaximumContacts = 128, Iterations = 32;
    private const float Degenerate = 1e-9f;
    private const float VelocityConvergenceSquared = 1e-12f;

    internal static float SlidingFriction(AirframeSpec airframe, float grip) => airframe.SkinFriction * MathF.Max(0f, grip);

    internal static HullBodyState Resolve(HullBodyState body, in Attitude attitude, in InertiaSolver inertia, float mass, float planarInertia,
        ReadOnlySpan<HullContact> contacts)
    {
        int count = Math.Min(contacts.Length, MaximumContacts);
        if (count == 0 || !(mass > 0f) || !(planarInertia > 0f)) return body;
        float inverseMass = 1f / mass, inversePlanar = 1f / planarInertia;
        int edges = count * 2;
        Span<Vector3> edgeLever = stackalloc Vector3[edges], tangentLever = stackalloc Vector3[edges], twistLever = stackalloc Vector3[edges];
        Span<float> edgeMass = stackalloc float[edges], support = stackalloc float[edges];
        Span<float> normalCross = stackalloc float[count];
        Span<Vector3> tangentMass = stackalloc Vector3[edges];
        Span<Vector2> friction = stackalloc Vector2[edges];
        Span<Vector2> rolling = stackalloc Vector2[count];
        Span<Vector3> rollingMass = stackalloc Vector3[count];
        support.Clear(); friction.Clear(); rolling.Clear();
        for (int k = 0; k < count; k++)
        {
            ref readonly HullContact c = ref contacts[k];
            Vector3 normal = new(c.Normal, 0f);
            Vector3 tangent = new(c.Normal.Y, -c.Normal.X, 0f);
            body.Velocity -= inverseMass * c.Impulse;
            body.AngularVelocity.Z -= Cross(c.AppliedArmKnown ? c.AppliedArm : c.Arm, c.Impulse) * inversePlanar;
            for (int edge = 0; edge < 2; edge++)
            {
                int index = k * 2 + edge;
                Vector3 arm = new(c.Arm, edge == 0 ? c.NearDepth : c.FarDepth);
                Vector3 lever = Vector3.Cross(arm, normal), along = Vector3.Cross(arm, tangent), twist = normal * Cross(c.Normal, c.Arm);
                edgeLever[index] = lever; tangentLever[index] = along; twistLever[index] = twist;
                edgeMass[index] = inverseMass + Vector3.Dot(lever, inertia.WorldRate(in attitude, lever));
                Vector3 alongRate = inertia.WorldRate(in attitude, along), twistRate = inertia.WorldRate(in attitude, twist);
                tangentMass[index] = new Vector3(inverseMass + Vector3.Dot(along, alongRate), Vector3.Dot(along, twistRate), Vector3.Dot(twist, twistRate));
            }
            normalCross[k] = inverseMass + Vector3.Dot(edgeLever[k * 2], inertia.WorldRate(in attitude, edgeLever[k * 2 + 1]));
            Vector3 rollRate = inertia.WorldRate(in attitude, tangent), pitchRate = inertia.WorldRate(in attitude, Vector3.UnitZ);
            rollingMass[k] = new(Vector3.Dot(tangent, rollRate), Vector3.Dot(tangent, pitchRate), pitchRate.Z);
        }
        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            float maximumChange = 0f;
            for (int k = 0; k < count; k++)
            {
                ref readonly HullContact c = ref contacts[k];
                int first = k * 2, second = first + 1;
                float translation = Vector2.Dot(body.Velocity - c.SurfaceVelocity, c.Normal);
                Vector2 approach = new(translation + Vector3.Dot(body.AngularVelocity, edgeLever[first]), translation + Vector3.Dot(body.AngularVelocity, edgeLever[second]));
                Vector2 previous = new(support[first], support[second]);
                Vector2 targetNormal = NormalTargets(approach, previous, edgeMass[first], normalCross[k], edgeMass[second]);
                Vector2 normalDelta = targetNormal - previous;
                support[first] = targetNormal.X; support[second] = targetNormal.Y;
                Vector2 normalVelocity = c.Normal * ((normalDelta.X + normalDelta.Y) * inverseMass);
                Vector3 normalRate = inertia.WorldRate(in attitude, edgeLever[first] * normalDelta.X + edgeLever[second] * normalDelta.Y);
                body.Velocity += normalVelocity;
                body.AngularVelocity += normalRate;
                maximumChange = MathF.Max(maximumChange, normalVelocity.LengthSquared() + normalRate.LengthSquared() * planarInertia * inverseMass);
                Vector2 tangent = new(c.Normal.Y, -c.Normal.X);
                for (int edge = k * 2; edge < k * 2 + 2; edge++)
                {
                    float bound = MathF.Max(0f, c.Friction * support[edge]);
                    Vector3 effective = tangentMass[edge];
                    Vector2 slip = new(Vector2.Dot(body.Velocity - c.SurfaceVelocity, tangent) + Vector3.Dot(body.AngularVelocity, tangentLever[edge]),
                        Vector3.Dot(body.AngularVelocity, twistLever[edge]));
                    float determinant = effective.X * effective.Z - effective.Y * effective.Y;
                    Vector2 change = determinant > Degenerate * effective.X * effective.Z
                        ? new Vector2(effective.Z * slip.X - effective.Y * slip.Y, effective.X * slip.Y - effective.Y * slip.X) / determinant
                        : new Vector2(slip.X / effective.X, 0f);
                    Vector2 target = friction[edge] - change;
                    float length = target.Length();
                    if (length > bound) target *= bound / length;
                    Vector2 delta = target - friction[edge];
                    friction[edge] = target;
                    Vector2 frictionVelocity = tangent * (delta.X * inverseMass);
                    Vector3 frictionRate = inertia.WorldRate(in attitude, tangentLever[edge] * delta.X + twistLever[edge] * delta.Y);
                    body.Velocity += frictionVelocity;
                    body.AngularVelocity += frictionRate;
                    maximumChange = MathF.Max(maximumChange, frictionVelocity.LengthSquared() + frictionRate.LengthSquared() * planarInertia * inverseMass);
                }
                if (c.RollingResistance > 0f)
                {
                    Vector3 axis = new(tangent, 0f), effective = rollingMass[k];
                    Vector2 speed = new(Vector3.Dot(body.AngularVelocity, axis), body.AngularVelocity.Z);
                    float determinant = effective.X * effective.Z - effective.Y * effective.Y;
                    Vector2 change = new Vector2(effective.Z * speed.X - effective.Y * speed.Y, effective.X * speed.Y - effective.Y * speed.X) / determinant;
                    Vector2 target = rolling[k] - change;
                    float bound = c.RollingResistance * (support[first] + support[second]), length = target.Length();
                    if (length > bound) target *= bound / length;
                    Vector2 delta = target - rolling[k];
                    rolling[k] = target;
                    Vector3 rate = inertia.WorldRate(in attitude, axis * delta.X + Vector3.UnitZ * delta.Y);
                    body.AngularVelocity += rate;
                    maximumChange = MathF.Max(maximumChange, rate.LengthSquared() * planarInertia * inverseMass);
                }
            }
            if (maximumChange <= VelocityConvergenceSquared) break;
        }
        return body;
    }

    private static Vector2 NormalTargets(Vector2 velocity, Vector2 previous, float first, float coupling, float second)
    {
        Vector2 free = velocity - new Vector2(first * previous.X + coupling * previous.Y, coupling * previous.X + second * previous.Y);
        float determinant = first * second - coupling * coupling;
        if (determinant > Degenerate * first * second)
        {
            Vector2 both = new Vector2(coupling * free.Y - second * free.X, coupling * free.X - first * free.Y) / determinant;
            if (both.X >= 0f && both.Y >= 0f) return both;
            float one = -free.X / first;
            if (one >= 0f && coupling * one + free.Y >= -Degenerate) return new Vector2(one, 0f);
            float other = -free.Y / second;
            if (other >= 0f && coupling * other + free.X >= -Degenerate) return new Vector2(0f, other);
            return Vector2.Zero;
        }
        return new Vector2(MathF.Max(0f, -free.X / first), 0f);
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
}
