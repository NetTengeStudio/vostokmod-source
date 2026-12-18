using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal struct VehicleMotionSnapshot
{
    internal double Time;
    internal uint Tick;
    internal Vector2 Position, Velocity;
    internal float Rotation, AngularVelocity, Heading, YawRate, SteerAngle;
}

internal sealed class VehicleMotionBuffer
{
    private readonly VehicleMotionSnapshot[] samples = new VehicleMotionSnapshot[32];
    private int count, next;
    internal void Clear() { count = next = 0; Array.Clear(samples); }
    internal bool TryLatest(out VehicleMotionSnapshot result)
    { result = count == 0 ? default : samples[(next + 31) % 32]; return count != 0; }

    internal void Shift(Vector2 position, Vector2 velocity, float rotation, float angularVelocity)
    {
        for (int i = 0; i < count; i++)
        {
            ref VehicleMotionSnapshot sample = ref samples[(next + 32 - count + i) % 32];
            sample.Position += position; sample.Velocity += velocity;
            sample.Rotation += rotation; sample.AngularVelocity += angularVelocity;
        }
    }

    internal bool SampleHistory(double time, out VehicleMotionSnapshot result)
    {
        result = default;
        if (count < 2 || !double.IsFinite(time)) return false;
        double first = samples[(next + 32 - count) % 32].Time;
        double last = samples[(next + 31) % 32].Time;
        return time >= first && time <= last + .02 && Sample(time, out result);
    }
    internal bool Push(in VehicleMotionSnapshot sample)
    {
        if (!double.IsFinite(sample.Time) || !float.IsFinite(sample.Position.X) || !float.IsFinite(sample.Position.Y) ||
            !float.IsFinite(sample.Velocity.X) || !float.IsFinite(sample.Velocity.Y) ||
            !float.IsFinite(sample.Rotation) || !float.IsFinite(sample.AngularVelocity) || !float.IsFinite(sample.Heading) || !float.IsFinite(sample.YawRate) || !float.IsFinite(sample.SteerAngle)) return false;
        if (count > 0)
        {
            ref readonly VehicleMotionSnapshot previous = ref samples[(next + 31) % 32];
            if (unchecked((int)(sample.Tick - previous.Tick)) <= 0 || sample.Time <= previous.Time) return false;
        }
        samples[next] = sample; next = (next + 1) % 32; count = Math.Min(32, count + 1); return true;
    }

    internal bool Sample(double time, out VehicleMotionSnapshot result, float reckon = .12f)
    {
        result = default;
        if (count == 0 || !double.IsFinite(time)) return false;
        int oldest = (next + 32 - count) % 32;
        result = samples[oldest];
        if (time <= result.Time) return true;
        for (int i = 1; i < count; i++)
        {
            VehicleMotionSnapshot after = samples[(oldest + i) % 32];
            if (time <= after.Time)
            {
                float dt = (float)(after.Time - result.Time);
                if (dt > 0.0001f)
                {
                    float t = (float)((time - result.Time) / dt);
                    float t2 = t * t;
                    float t3 = t2 * t;
                    float h00 = 2f * t3 - 3f * t2 + 1f;
                    float h10 = t3 - 2f * t2 + t;
                    float h01 = -2f * t3 + 3f * t2;
                    float h11 = t3 - t2;
                    Vector2 p0 = result.Position;
                    Vector2 v0 = result.Velocity;
                    Vector2 p1 = after.Position;
                    Vector2 v1 = after.Velocity;
                    result.Position = h00 * p0 + h10 * (v0 * dt) + h01 * p1 + h11 * (v1 * dt);
                    float dh00 = (6f * t2 - 6f * t) / dt;
                    float dh10 = 3f * t2 - 4f * t + 1f;
                    float dh01 = (-6f * t2 + 6f * t) / dt;
                    float dh11 = 3f * t2 - 2f * t;
                    result.Velocity = dh00 * p0 + dh10 * v0 + dh01 * p1 + dh11 * v1;
                    float angleDiff = MathHelper.WrapAngle(after.Rotation - result.Rotation);
                    float angleBlend = t2 * (3f - 2f * t);
                    result.Rotation = result.Rotation + angleDiff * angleBlend;
                    result.AngularVelocity = MathHelper.Lerp(result.AngularVelocity, after.AngularVelocity, t);
                    result.Heading += MathHelper.WrapAngle(after.Heading - result.Heading) * angleBlend;
                    result.YawRate = MathHelper.Lerp(result.YawRate, after.YawRate, t);
                    result.SteerAngle = MathHelper.Lerp(result.SteerAngle, after.SteerAngle, t);
                }
                else
                {
                    result.Position = after.Position;
                    result.Velocity = after.Velocity;
                    result.Rotation = after.Rotation;
                    result.AngularVelocity = after.AngularVelocity;
                    result.Heading = after.Heading; result.YawRate = after.YawRate; result.SteerAngle = after.SteerAngle;
                }
                result.Time = time;
                return true;
            }
            result = after;
        }
        float horizon = MathF.Max(0, reckon);
        float extra = (float)Math.Clamp(time - result.Time, 0, horizon);
        result.Position += result.Velocity * extra;
        result.Rotation += result.AngularVelocity * extra;
        result.Heading += result.YawRate * extra;
        if (time - result.Time >= horizon)
        { result.Velocity = Vector2.Zero; result.AngularVelocity = 0; result.YawRate = 0; }
        return true;
    }
}
