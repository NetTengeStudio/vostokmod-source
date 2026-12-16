using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal static class GearContactSolve
{
    private const int Iterations = 24;

    internal static void Predict(ReadOnlySpan<GearLeg> legs, in LandingGearState state, ReadOnlySpan<GearSample> samples,
        in GearContactInput input, float mass, in InertiaTensor tensor, Vector3 force, Vector3 moment, Span<Vector2> response)
    {
        int count = legs.Length;
        Span<Vector3> normals = stackalloc Vector3[count], levers = stackalloc Vector3[count];
        Span<float> shifts = stackalloc float[count], forces = stackalloc float[count], compliance = stackalloc float[count * count];
        InertiaSolver inertia = tensor.Factor();
        Vector3 acceleration = new(force.X / mass, force.Y / mass - RotorcraftFlightModel.Gravity, 0);
        Vector3 momentum = input.Attitude.ToWorld(tensor.Multiply(input.Attitude.ToBody(input.AngularVelocity)));
        Vector3 angularAcceleration = inertia.WorldRate(input.Attitude, moment - Vector3.Cross(input.AngularVelocity, momentum));
        float dt2 = input.Dt * input.Dt;
        for (int i = 0; i < count; i++)
        {
            ref readonly GearLegState previous = ref state.Legs[i];
            GearSample sample = i < samples.Length ? samples[i] : default;
            Vector3 n = sample.Hit && previous.Position > 0 && !previous.Has(GearFault.StrutBroken) ? new(sample.Normal, 0) : Vector3.Zero;
            Vector3 arm = input.Attitude.ToWorld(LandingGearModel.WheelCentre(legs[i], previous.Position, previous.Stroke) - input.MassCenter) - n * legs[i].Tyre.Radius;
            normals[i] = n; levers[i] = Vector3.Cross(arm, n);
            Vector3 velocity = input.Velocity + Vector3.Cross(input.AngularVelocity, arm) - new Vector3(sample.SurfaceVelocity, 0);
            Vector3 angularMotion = Vector3.Cross(angularAcceleration, arm) + Vector3.Cross(input.AngularVelocity, Vector3.Cross(input.AngularVelocity, arm));
            shifts[i] = -input.Dt * Vector3.Dot(velocity, n) - dt2 * Vector3.Dot(acceleration + .5f * angularMotion, n);
            forces[i] = n == Vector3.Zero ? 0 : previous.Load;
        }
        for (int i = 0; i < count; i++)
        for (int j = 0; j < count; j++)
            compliance[i * count + j] = dt2 * (Vector3.Dot(normals[i], normals[j]) / mass +
                .5f * Vector3.Dot(levers[i], inertia.WorldRate(input.Attitude, levers[j])));
        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            float maximumChange = 0, maximumLoad = 1;
            for (int i = 0; i < count; i++)
            {
                if (normals[i] == Vector3.Zero) continue;
                GearContactInput predicted = input;
                predicted.NormalShift = shifts[i]; predicted.NormalCompliance = compliance[i * count + i];
                for (int j = 0; j < count; j++) if (j != i) predicted.NormalShift -= compliance[i * count + j] * forces[j];
                float next = ContactLoad(in legs[i], in state.Legs[i], in samples[i], in predicted, normals[i], forces[i]);
                maximumChange = MathF.Max(maximumChange, MathF.Abs(next - forces[i]));
                maximumLoad = MathF.Max(maximumLoad, next);
                forces[i] = next;
            }
            if (maximumChange <= maximumLoad * 1e-5f) break;
        }
        for (int i = 0; i < count; i++)
        {
            float shift = shifts[i];
            for (int j = 0; j < count; j++) if (j != i) shift -= compliance[i * count + j] * forces[j];
            float coupled = compliance[i * count + i];
            SurfaceResponse(in legs[i], in samples[i], forces[i], ref shift, ref coupled);
            response[i] = new Vector2(shift, coupled);
        }
    }

    private static float ContactLoad(in GearLeg leg, in GearLegState state, in GearSample sample, in GearContactInput input, Vector3 normal, float previous)
    {
        float rigid = Evaluate(in leg, in state, in sample, in input, normal);
        if (!sample.Material.Present || !(rigid > 0)) return rigid;
        float low = 0, high = rigid, guess = Math.Clamp(previous, low, high);
        for (int iteration = 0; iteration < 22; iteration++)
        {
            GearContactInput predicted = input;
            SurfaceResponse(in leg, in sample, guess, ref predicted.NormalShift, ref predicted.NormalCompliance);
            float next = Evaluate(in leg, in state, in sample, in predicted, normal);
            if (MathF.Abs(next - guess) <= MathF.Max(1, next) * 1e-5f) return next;
            if (next > guess) low = guess; else high = guess;
            guess = next > low && next < high ? next : (low + high) * .5f;
        }
        return guess;
    }

    private static float Evaluate(in GearLeg leg, in GearLegState state, in GearSample sample, in GearContactInput input, Vector3 normal)
    {
        return LandingGearModel.NormalLoad(in leg, in state, in sample, in input);
    }

    private static void SurfaceResponse(in GearLeg leg, in GearSample sample, float load, ref float shift, ref float compliance)
    {
        if (!sample.Material.Present || !(sample.MaterialScale > 0)) return;
        float scale = sample.MaterialScale;
        float sinkage = sample.Material.Sinkage(leg.Tyre.Radius * scale, leg.Tyre.Width * scale, load * scale, out float soft);
        shift += soft * load - sinkage / scale;
        compliance += soft;
    }
}
