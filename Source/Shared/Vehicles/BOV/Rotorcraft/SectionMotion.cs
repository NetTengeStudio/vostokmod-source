using System;
using System.Globalization;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal struct SectionMotion
{
    internal Attitude Pose;
    internal Vector3 AngularVelocity;
    internal bool Known;
    private float expectedTilt, writtenRate;

    internal void Attach(Attitude attitude, Vector3 angularVelocity, float bodyTilt, float bodyRate)
    {
        if (!attitude.IsFinite || !Attitude.Finite(angularVelocity)) throw new ArgumentException("Section motion requires finite state");
        Pose = attitude; AngularVelocity = angularVelocity; expectedTilt = bodyTilt; writtenRate = bodyRate; Known = true;
    }

    internal void Fold(float bodyTilt, float bodyRate) =>
        RigidBodyRotation.FoldContacts(ref Pose, ref AngularVelocity, ref expectedTilt, ref writtenRate, bodyTilt, bodyRate);

    internal float Advance(in InertiaTensor inertia, float bodyTilt, float dt)
    {
        RigidBodyRotation.Integrate(ref Pose, ref AngularVelocity, in inertia, Vector3.Zero, dt);
        writtenRate = AngularVelocity.Z; expectedTilt = MathHelper.WrapAngle(bodyTilt + writtenRate * dt);
        return writtenRate;
    }

    internal readonly Quaternion Rotation
    {
        get
        {
            Matrix matrix = new(Pose.Forward.X, Pose.Forward.Y, Pose.Forward.Z, 0f,
                Pose.Up.X, Pose.Up.Y, Pose.Up.Z, 0f, Pose.Left.X, Pose.Left.Y, Pose.Left.Z, 0f, 0f, 0f, 0f, 1f);
            return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(matrix));
        }
    }

    internal static string SaveRotation(Quaternion rotation) => string.Create(32, rotation, static (text, value) =>
    {
        BitConverter.SingleToUInt32Bits(value.X).TryFormat(text[..8], out _, "x8", CultureInfo.InvariantCulture);
        BitConverter.SingleToUInt32Bits(value.Y).TryFormat(text.Slice(8, 8), out _, "x8", CultureInfo.InvariantCulture);
        BitConverter.SingleToUInt32Bits(value.Z).TryFormat(text.Slice(16, 8), out _, "x8", CultureInfo.InvariantCulture);
        BitConverter.SingleToUInt32Bits(value.W).TryFormat(text.Slice(24, 8), out _, "x8", CultureInfo.InvariantCulture);
    });

    internal static bool TryLoadRotation(ReadOnlySpan<char> text, out Attitude attitude)
    {
        attitude = default;
        if (text.Length != 32) return false;
        Span<float> values = stackalloc float[4];
        for (int i = 0; i < values.Length; i++)
        {
            if (!uint.TryParse(text.Slice(i * 8, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint bits)) return false;
            values[i] = BitConverter.UInt32BitsToSingle(bits);
        }
        return TryRotation(new Quaternion(values[0], values[1], values[2], values[3]), Vector3.Zero, out attitude);
    }

    internal static bool TryRotation(Quaternion rotation, Vector3 rates, out Attitude attitude)
    {
        attitude = default;
        float norm = rotation.LengthSquared();
        if (!float.IsFinite(norm) || MathF.Abs(norm - 1f) > .0001f || !Attitude.Finite(rates)) return false;
        rotation = Quaternion.Normalize(rotation);
        attitude = new Attitude { Forward = Vector3.Transform(Vector3.UnitX, rotation), Up = Vector3.Transform(Vector3.UnitY, rotation), Left = Vector3.Transform(Vector3.UnitZ, rotation) };
        return true;
    }
}

internal readonly struct SectionSeparation
{
    internal readonly Attitude Attitude;
    internal readonly Vector2 Anchor, Velocity;
    internal readonly Vector3 AngularVelocity;

    internal SectionSeparation(Attitude attitude, Vector3 angularVelocity, Vector2 anchor, Vector2 carrierVelocity, Vector3 sectionOffset, float scale)
    {
        Attitude = attitude; AngularVelocity = angularVelocity; Anchor = anchor;
        Vector3 velocity = new Vector3(carrierVelocity, 0f) + Vector3.Cross(angularVelocity, attitude.ToWorld(sectionOffset) * scale);
        Velocity = new Vector2(velocity.X, velocity.Y);
    }
}
