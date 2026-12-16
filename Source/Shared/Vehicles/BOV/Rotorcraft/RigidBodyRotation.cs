using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal static class RigidBodyRotation
{
    private const float MaximumRotation = .125f, RateToleranceSquared = 4e-12f;
    private const int MidpointIterations = 16;

    internal static void Integrate(ref Attitude attitude, ref Vector3 angularVelocity, in InertiaTensor inertia, Vector3 moment, float dt)
    {
        if (!(dt > 0f) || !float.IsFinite(dt) || !attitude.IsFinite || !Attitude.Finite(angularVelocity) || !Attitude.Finite(moment) || !inertia.Positive)
            throw new ArgumentException("Rigid-body rotation requires finite state and positive inertia");
        InertiaSolver solver = inertia.Factor();
        Vector3 momentum = attitude.ToWorld(inertia.Multiply(attitude.ToBody(angularVelocity)));
        Vector3 endMomentum = momentum + moment * dt;
        Vector3 endRate = solver.WorldRate(in attitude, endMomentum);
        float rotation = MathF.Max(angularVelocity.Length(), endRate.Length()) * dt;
        if (!float.IsFinite(rotation)) throw new ArgumentException("Rigid-body angular momentum exceeds the simulation range");
        float remaining = dt, maximumStep = dt / MathF.Max(1f, MathF.Ceiling(rotation / MaximumRotation));
        while (remaining > 0f)
        {
            float h = MathF.Min(remaining, maximumStep);
            Vector3 startRate = solver.Solve(attitude.ToBody(momentum));
            Attitude end;
            Vector3 nextMomentum;
            while (true)
            {
                nextMomentum = h == remaining ? endMomentum : momentum + moment * h;
                Vector3 middleRate = startRate;
                bool converged = false;
                for (int iteration = 0; iteration < MidpointIterations; iteration++)
                {
                    end = Turn(attitude, middleRate, h);
                    Vector3 nextRate = .5f * (startRate + solver.Solve(end.ToBody(nextMomentum)));
                    converged = Vector3.DistanceSquared(nextRate, middleRate) <= RateToleranceSquared * MathF.Max(1f, nextRate.LengthSquared());
                    middleRate = nextRate;
                    if (converged) break;
                }
                if (converged) { end = Turn(attitude, middleRate, h); break; }
                h *= .5f;
                maximumStep = h;
                if (!(h > 0f) || remaining - h == remaining)
                    throw new InvalidOperationException("Rigid-body midpoint iteration cannot converge at simulation precision");
            }
            attitude = end;
            momentum = nextMomentum;
            remaining -= h;
        }
        angularVelocity = solver.WorldRate(in attitude, endMomentum);
    }

    internal static void FoldContacts(ref Attitude attitude, ref Vector3 angularVelocity, ref float expectedTilt, ref float writtenRate, float bodyTilt, float bodyRate)
    {
        float drift = MathHelper.WrapAngle(bodyTilt - expectedTilt);
        if (MathF.Abs(drift) > 1e-6f) attitude.RotateWorld(Vector3.UnitZ, drift);
        float impulse = bodyRate - writtenRate;
        if (float.IsFinite(impulse)) angularVelocity.Z += impulse;
        expectedTilt = bodyTilt; writtenRate = bodyRate;
    }

    private static Attitude Turn(Attitude attitude, Vector3 bodyRate, float dt)
    {
        float speed = bodyRate.Length();
        if (speed > 0f)
            attitude.RotateWorld(attitude.ToWorld(bodyRate) / speed, 2f * MathF.Atan(speed * dt * .5f));
        attitude.Orthonormalize();
        return attitude;
    }
}
