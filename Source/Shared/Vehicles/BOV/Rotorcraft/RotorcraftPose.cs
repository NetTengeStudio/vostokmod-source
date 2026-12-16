using System;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal struct RotorcraftPose
{
    internal const int LegFloats = 4, HeaderFloats = 18, Floats = HeaderFloats + LandingGearModel.MaximumLegs * LegFloats;
    internal Attitude Attitude;
    internal Vector2 Position, Velocity;
    internal float Rotation, RotorSpeed, FlapLongitudinal, FlapLateral, RotorPhase, TailPhase, InducedVelocity;
    internal GearLegStates Legs;

    internal static RotorcraftPose Capture(RotorcraftRuntime runtime, Body body, Vector2 frame)
    {
        RotorcraftPose pose = new()
        {
            Attitude = runtime.State.Attitude, Position = body.Position + frame, Velocity = body.LinearVelocity, Rotation = body.Rotation,
            RotorSpeed = runtime.State.Power.RotorSpeed, FlapLongitudinal = runtime.State.FlapLongitudinal, FlapLateral = runtime.State.FlapLateral,
            RotorPhase = runtime.RotorPhase, TailPhase = runtime.TailPhase, InducedVelocity = runtime.State.Flow.InducedVelocity, Legs = runtime.State.Gear.Legs
        };
        return pose;
    }

    internal readonly void Apply(RotorcraftRuntime runtime)
    {
        runtime.State.Attitude = Attitude;
        runtime.State.Power.RotorSpeed = RotorSpeed;
        runtime.State.FlapLongitudinal = FlapLongitudinal;
        runtime.State.FlapLateral = FlapLateral;
        runtime.State.Flow.InducedVelocity = InducedVelocity;
        runtime.State.Gear.Legs = Legs;
        runtime.RotorPhase = RotorPhase;
        runtime.TailPhase = TailPhase;
    }

    internal readonly void Write(Span<float> target)
    {
        if (target.Length < Floats) throw new ArgumentException("Pose buffer is too short", nameof(target));
        target[0] = Attitude.Forward.X; target[1] = Attitude.Forward.Y; target[2] = Attitude.Forward.Z;
        target[3] = Attitude.Up.X; target[4] = Attitude.Up.Y; target[5] = Attitude.Up.Z;
        target[6] = Position.X; target[7] = Position.Y; target[8] = Velocity.X; target[9] = Velocity.Y;
        target[10] = Rotation; target[11] = RotorSpeed; target[12] = FlapLongitudinal; target[13] = FlapLateral;
        target[14] = RotorPhase; target[15] = TailPhase; target[16] = InducedVelocity; target[17] = 0f;
        for (int i = 0; i < LandingGearModel.MaximumLegs; i++)
        {
            int at = HeaderFloats + i * LegFloats;
            target[at] = Legs[i].Position; target[at + 1] = Legs[i].Stroke; target[at + 2] = Legs[i].WheelAngle; target[at + 3] = Legs[i].Castor;
        }
    }

    internal static bool Read(ReadOnlySpan<float> source, out RotorcraftPose pose)
    {
        pose = default;
        if (source.Length < Floats) return false;
        for (int i = 0; i < Floats; i++) if (!float.IsFinite(source[i])) return false;
        Vector3 forward = new(source[0], source[1], source[2]), up = new(source[3], source[4], source[5]);
        if (forward.LengthSquared() < .25f || up.LengthSquared() < .25f) return false;
        forward.Normalize();
        up = Vector3.Normalize(up - forward * Vector3.Dot(up, forward));
        pose.Attitude = new Attitude { Forward = forward, Up = up, Left = Vector3.Cross(forward, up) };
        pose.Position = new Vector2(source[6], source[7]); pose.Velocity = new Vector2(source[8], source[9]);
        pose.Rotation = source[10]; pose.RotorSpeed = source[11]; pose.FlapLongitudinal = source[12]; pose.FlapLateral = source[13];
        pose.RotorPhase = source[14]; pose.TailPhase = source[15]; pose.InducedVelocity = source[16];
        for (int i = 0; i < LandingGearModel.MaximumLegs; i++)
        {
            int at = HeaderFloats + i * LegFloats;
            pose.Legs[i].Position = source[at]; pose.Legs[i].Stroke = source[at + 1]; pose.Legs[i].WheelAngle = source[at + 2]; pose.Legs[i].Castor = source[at + 3];
        }
        return true;
    }
}
