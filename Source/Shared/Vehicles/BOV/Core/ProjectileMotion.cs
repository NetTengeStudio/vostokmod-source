using System;
using System.Buffers.Binary;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal readonly struct ProjectileMotion(Vector2 position, Vector2 velocity, Vector2 acceleration, float age, float travelled, byte flags)
{
    internal readonly Vector2 Position = position, Velocity = velocity, Acceleration = acceleration;
    internal readonly float Age = age, Travelled = travelled;
    internal readonly byte Flags = flags;
    internal bool Stopped => (Flags & 1) != 0;
    internal bool Commanded => (Flags & 2) != 0;
    internal bool Homing => (Flags & 4) != 0;
    internal bool Valid => Flags <= 7 && float.IsFinite(Position.X) && float.IsFinite(Position.Y) &&
        float.IsFinite(Velocity.X) && float.IsFinite(Velocity.Y) && Velocity.LengthSquared() <= 16000000 &&
        float.IsFinite(Acceleration.X) && float.IsFinite(Acceleration.Y) && Acceleration.LengthSquared() <= 100000000 &&
        float.IsFinite(Age) && Age is >= 0 and <= 3600 && float.IsFinite(Travelled) && Travelled is >= 0 and <= 10000000;
}

internal struct ProjectileMotionReceipt(ulong epoch)
{
    private EntityEpochClock gate = new(epoch);
    internal ProjectileMotion Motion;
    internal ulong Clock;

    internal bool Accept(ulong incomingEpoch, ulong incomingClock, in ProjectileMotion motion)
    {
        if (!motion.Valid || Clock != 0 && (motion.Age < Motion.Age || Motion.Stopped && !motion.Stopped) ||
            !gate.Accept(incomingEpoch, incomingClock)) return false;
        Motion = motion; Clock = incomingClock;
        return true;
    }
}

internal static class ProjectileMotionWire
{
    internal const int Bytes = 51;

    internal static void Write(Span<byte> data, ushort id, ulong epoch, ulong clock, in ProjectileMotion motion)
    {
        if (data.Length != Bytes) throw new ArgumentException("Invalid projectile motion packet length");
        BinaryPrimitives.WriteUInt16LittleEndian(data, id);
        BinaryPrimitives.WriteUInt64LittleEndian(data[2..], epoch);
        BinaryPrimitives.WriteUInt64LittleEndian(data[10..], clock);
        Float(data[18..], motion.Position.X); Float(data[22..], motion.Position.Y);
        Float(data[26..], motion.Velocity.X); Float(data[30..], motion.Velocity.Y);
        Float(data[34..], motion.Acceleration.X); Float(data[38..], motion.Acceleration.Y);
        Float(data[42..], motion.Age); Float(data[46..], motion.Travelled); data[50] = motion.Flags;
    }

    internal static bool Read(ReadOnlySpan<byte> data, out ushort id, out ulong epoch, out ulong clock, out ProjectileMotion motion)
    {
        id = 0; epoch = clock = 0; motion = default;
        if (data.Length != Bytes) return false;
        id = BinaryPrimitives.ReadUInt16LittleEndian(data);
        epoch = BinaryPrimitives.ReadUInt64LittleEndian(data[2..]); clock = BinaryPrimitives.ReadUInt64LittleEndian(data[10..]);
        motion = new(new(Float(data[18..]), Float(data[22..])), new(Float(data[26..]), Float(data[30..])),
            new(Float(data[34..]), Float(data[38..])), Float(data[42..]), Float(data[46..]), data[50]);
        return id != 0 && epoch != 0 && clock != 0 && motion.Valid;
    }

    private static void Float(Span<byte> data, float value) => BinaryPrimitives.WriteInt32LittleEndian(data, BitConverter.SingleToInt32Bits(value));
    private static float Float(ReadOnlySpan<byte> data) => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(data));
}
