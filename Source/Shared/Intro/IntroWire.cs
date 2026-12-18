using System;
using Vostok.Net;

namespace Vostok.Intro;

public readonly record struct IntroStride(ushort Id, float Speed, float TurnStart, byte Flags)
{
    internal int Facing => (Flags & 1) != 0 ? 1 : -1;
    internal bool Turning => (Flags & 2) != 0;
    internal bool Duck => (Flags & 4) != 0;
}

public struct IntroSnapshot
{
    public uint Epoch;
    public uint Sequence;
    public IntroState State;
    public uint Seed;
    public ushort HeliItemId;
    public float PadX;
    public float PadY;
    public float PhaseStart, FlightStart, X, Y, Vx, Vy;
    public bool Skipped;
    public bool DoorOpen;
    public float ElapsedSec;
    public double ServerTime;
    public double ClientEchoTime;
    public uint DisembarkedMask;
    public byte ReadyCount;
    public byte TotalCount;
    public IntroStride[] Actors;
}

public static class IntroWire
{
    public const string Channel = "vostok.intro";
    public const byte Version = 5;
    public const int MaximumPacket = 208;

    public const byte OpSnapshot = 1;
    public const byte OpClientPing = 2;
    public const byte OpSkipRequest = 3;
    public const byte OpClientHello = 4;

    public const byte HelloFlagOnGameScreen = 1;
    public const byte HelloFlagLocalReady = 2;
    public const byte HelloFlagWeatherReady = 4;
    public const byte HelloFlagSnowReady = 8;
    public const byte HelloFlagVehiclesReady = 16;

    public static void WriteSnapshot(WireWriter writer, in IntroSnapshot s)
    {
        writer.Clear();
        writer.U8(Version);
        writer.U8(OpSnapshot);
        writer.U32(s.Epoch);
        writer.U32(s.Sequence);
        writer.U8((byte)s.State);
        writer.U32(s.Seed);
        writer.U16(s.HeliItemId);
        writer.F32(s.PadX);
        writer.F32(s.PadY);
        writer.F32(s.PhaseStart);
        writer.F32(s.FlightStart);
        writer.F32(s.X);
        writer.F32(s.Y);
        writer.F32(s.Vx);
        writer.F32(s.Vy);
        byte snapFlags = (byte)((s.Skipped ? 1 : 0) | (s.DoorOpen ? 2 : 0));
        writer.U8(snapFlags);
        writer.F32(s.ElapsedSec);
        writer.U64(BitConverter.DoubleToUInt64Bits(s.ServerTime));
        writer.U64(BitConverter.DoubleToUInt64Bits(s.ClientEchoTime));
        writer.U32(s.DisembarkedMask);
        writer.U8(s.ReadyCount);
        writer.U8(s.TotalCount);
        int count = s.Actors?.Length ?? 0;
        writer.U8((byte)count);
        for (int i = 0; i < count; i++)
        {
            // Compact 5-byte IntroStride (Id:2 + SpeedQ:1 + TurnAgeQ:1 + Flags:1)
            var a = s.Actors[i];
            writer.U16(a.Id);
            writer.U8(unchecked((byte)(sbyte)Math.Clamp(MathF.Round(a.Speed * 25f), -125, 125)));
            byte turnAgeQ = a.Turning ? (byte)Math.Clamp(MathF.Round(MathF.Max(0f, s.ElapsedSec - a.TurnStart) * 50f), 0, 255) : (byte)0;
            writer.U8(turnAgeQ);
            writer.U8(a.Flags);
        }
    }

    public static bool ReadSnapshot(ReadOnlySpan<byte> payload, out IntroSnapshot s)
    {
        s = default;
        var r = new WireReader(payload);
        if (r.U8() != Version || r.U8() != OpSnapshot) return false;
        s.Epoch = r.U32();
        s.Sequence = r.U32();
        byte stateRaw = r.U8();
        if (stateRaw > (byte)IntroState.Completed) return false;
        s.State = (IntroState)stateRaw;
        s.Seed = r.U32();
        s.HeliItemId = r.U16();
        s.PadX = r.F32();
        s.PadY = r.F32();
        s.PhaseStart = r.F32();
        s.FlightStart = r.F32();
        s.X = r.F32();
        s.Y = r.F32();
        s.Vx = r.F32();
        s.Vy = r.F32();
        byte snapFlags = r.U8();
        if (snapFlags > 3) return false;
        s.Skipped = (snapFlags & 1) != 0;
        s.DoorOpen = (snapFlags & 2) != 0;
        s.ElapsedSec = r.F32();
        s.ServerTime = BitConverter.UInt64BitsToDouble(r.U64());
        s.ClientEchoTime = BitConverter.UInt64BitsToDouble(r.U64());
        s.DisembarkedMask = r.U32();
        s.ReadyCount = r.U8();
        s.TotalCount = r.U8();
        int count = r.U8();
        if (count > 16 || (count > 0 && s.State is not (IntroState.Disembark or IntroState.Handoff))) return false;
        s.Actors = count == 0 ? Array.Empty<IntroStride>() : new IntroStride[count];
        for (int i = 0; i < count; i++)
        {
            ushort id = r.U16();
            float speed = unchecked((sbyte)r.U8()) * 0.04f;
            byte turnAgeQ = r.U8();
            byte flags = r.U8();
            if (flags > 7) return false;
            float turnStart = (flags & 2) != 0 ? MathF.Max(0f, s.ElapsedSec - turnAgeQ * 0.02f) : 0f;
            var a = new IntroStride(id, speed, turnStart, flags);
            if (!float.IsFinite(a.Speed) || MathF.Abs(a.Speed) > 5 || !float.IsFinite(a.TurnStart)) return false;
            s.Actors[i] = a;
        }
        if (r.Failed || !r.End) return false;
        return float.IsFinite(s.PadX) && float.IsFinite(s.PadY) && float.IsFinite(s.PhaseStart) && float.IsFinite(s.FlightStart) && float.IsFinite(s.X) && float.IsFinite(s.Y) && float.IsFinite(s.Vx) && float.IsFinite(s.Vy) &&
               float.IsFinite(s.ElapsedSec) && double.IsFinite(s.ServerTime) && double.IsFinite(s.ClientEchoTime);
    }

    public static void WriteClientPing(WireWriter writer, uint epoch, double clientTime)
    {
        writer.Clear();
        writer.U8(Version);
        writer.U8(OpClientPing);
        writer.U32(epoch);
        writer.U64(BitConverter.DoubleToUInt64Bits(clientTime));
    }

    public static bool ReadClientPing(ReadOnlySpan<byte> payload, out uint epoch, out double clientTime)
    {
        epoch = 0;
        clientTime = 0;
        var r = new WireReader(payload);
        if (r.U8() != Version || r.U8() != OpClientPing) return false;
        epoch = r.U32();
        clientTime = BitConverter.UInt64BitsToDouble(r.U64());
        return !r.Failed && r.End && double.IsFinite(clientTime) && clientTime >= 0;
    }

    public static void WriteSkipRequest(WireWriter writer, uint epoch)
    {
        writer.Clear();
        writer.U8(Version);
        writer.U8(OpSkipRequest);
        writer.U32(epoch);
    }

    public static bool ReadSkipRequest(ReadOnlySpan<byte> payload, out uint epoch)
    {
        epoch = 0;
        var r = new WireReader(payload);
        if (r.U8() != Version || r.U8() != OpSkipRequest) return false;
        epoch = r.U32();
        return !r.Failed && r.End;
    }

    public static void WriteClientHello(WireWriter writer, uint epoch, double clientTime, byte readyFlags)
    {
        writer.Clear();
        writer.U8(Version);
        writer.U8(OpClientHello);
        writer.U32(epoch);
        writer.U64(BitConverter.DoubleToUInt64Bits(clientTime));
        writer.U8(readyFlags);
    }

    public static bool ReadClientHello(ReadOnlySpan<byte> payload, out uint epoch, out double clientTime, out byte readyFlags)
    {
        epoch = 0;
        clientTime = 0;
        readyFlags = 0;
        var r = new WireReader(payload);
        if (r.U8() != Version || r.U8() != OpClientHello) return false;
        epoch = r.U32();
        clientTime = BitConverter.UInt64BitsToDouble(r.U64());
        readyFlags = r.U8();
        return !r.Failed && r.End && double.IsFinite(clientTime) && clientTime >= 0;
    }
}
