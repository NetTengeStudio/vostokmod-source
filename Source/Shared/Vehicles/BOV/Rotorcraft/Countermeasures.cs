using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Xml.Linq;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal sealed class CountermeasureSpec
{
    internal readonly ushort Flares, Chaff;
    internal readonly float Interval;
    internal readonly Nozzle[] Outlets;
    internal static readonly CountermeasureSpec None = new();
    private CountermeasureSpec() { Outlets = []; }

    internal CountermeasureSpec(XElement e)
    {
        Flares = (ushort)VehicleModelData.Integer(e, "flares", 0, ushort.MaxValue);
        Chaff = (ushort)VehicleModelData.Integer(e, "chaff", 0, ushort.MaxValue);
        Interval = VehicleModelData.Number(e, "intervalSeconds", .05f, 60f);
        var outlets = new List<Nozzle>();
        foreach (XElement outlet in e.Elements("Outlet"))
        {
            Vector3 point = new(VehicleModelData.Number(outlet, "x", -50, 50), VehicleModelData.Number(outlet, "y", -5, 20), VehicleModelData.Number(outlet, "z", -50, 50));
            Vector3 direction = new(VehicleModelData.Number(outlet, "dx", -1, 1), VehicleModelData.Number(outlet, "dy", -1, 1), VehicleModelData.Number(outlet, "dz", -1, 1));
            if (MathF.Abs(direction.LengthSquared() - 1f) > .01f) throw new InvalidDataException("Countermeasure outlet direction must be unit length");
            outlets.Add(new(point, Vector3.Normalize(direction)));
        }
        if (outlets.Count == 0 || outlets.Count > ushort.MaxValue || Flares + Chaff == 0) throw new InvalidDataException("Countermeasure loadout needs outlets and ammunition");
        Outlets = outlets.ToArray();
    }
}

internal static class CountermeasureKinematics
{
    internal static void Sample(in Attitude attitude, Vector3 massCentre, float scale, Vector2 origin, Vector2 velocity, Vector3 angularVelocity,
        in Nozzle outlet, float ejectSpeed, out Vector2 position, out Vector2 initialVelocity)
    {
        Vector3 offset = attitude.ToWorld(outlet.Exit - massCentre) * scale;
        Vector3 motion = Vector3.Cross(angularVelocity, offset) + attitude.ToWorld(outlet.Direction) * ejectSpeed;
        position = origin + new Vector2(offset.X, offset.Y);
        initialVelocity = velocity + new Vector2(motion.X, motion.Y);
    }
}

internal struct CountermeasureState
{
    internal const int WireBytes = 12;
    internal ushort Flares, Chaff, FlareOutlet, ChaffOutlet;
    internal float FlareCooldown, ChaffCooldown;

    internal static CountermeasureState Filled(CountermeasureSpec spec) => new() { Flares = spec.Flares, Chaff = spec.Chaff };

    internal void Step(float dt)
    {
        if (!(dt > 0f) || !float.IsFinite(dt)) return;
        FlareCooldown = MathF.Max(0f, FlareCooldown - dt);
        ChaffCooldown = MathF.Max(0f, ChaffCooldown - dt);
    }

    internal int Begin(CountermeasureSpec spec, DecoyKind kind, bool operable, out int first)
    {
        first = 0;
        if (!operable || spec.Outlets.Length == 0 || kind is not (DecoyKind.Flare or DecoyKind.Chaff)) return 0;
        ref ushort rounds = ref (kind == DecoyKind.Flare ? ref Flares : ref Chaff);
        ref ushort cursor = ref (kind == DecoyKind.Flare ? ref FlareOutlet : ref ChaffOutlet);
        ref float cooldown = ref (kind == DecoyKind.Flare ? ref FlareCooldown : ref ChaffCooldown);
        if (cooldown > 0f || rounds == 0) return 0;
        int count = Math.Min(rounds, spec.Outlets.Length);
        first = cursor % spec.Outlets.Length;
        rounds -= (ushort)count; cursor = (ushort)((first + count) % spec.Outlets.Length); cooldown = spec.Interval;
        return count;
    }

    internal readonly int Missing(CountermeasureSpec spec, DecoyKind kind) => kind switch
    {
        DecoyKind.Flare => Math.Max(0, spec.Flares - Flares), DecoyKind.Chaff => Math.Max(0, spec.Chaff - Chaff), _ => 0
    };

    internal int Resupply(CountermeasureSpec spec, DecoyKind kind, int units)
    {
        int added = Math.Clamp(units, 0, Missing(spec, kind));
        if (kind == DecoyKind.Flare) Flares += (ushort)added;
        else if (kind == DecoyKind.Chaff) Chaff += (ushort)added;
        return added;
    }

    internal readonly void Write(Span<byte> bytes)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, Flares);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[2..], Chaff);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[4..], FlareOutlet);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[6..], ChaffOutlet);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[8..], (ushort)Math.Clamp((int)MathF.Ceiling(FlareCooldown * 1000f), 0, 60000));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[10..], (ushort)Math.Clamp((int)MathF.Ceiling(ChaffCooldown * 1000f), 0, 60000));
    }

    internal static bool Read(ReadOnlySpan<byte> bytes, CountermeasureSpec spec, out CountermeasureState state)
    {
        state = default;
        if (bytes.Length != WireBytes) return false;
        CountermeasureState value = new()
        {
            Flares = BinaryPrimitives.ReadUInt16LittleEndian(bytes), Chaff = BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]),
            FlareOutlet = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]), ChaffOutlet = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]),
            FlareCooldown = BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]) * .001f, ChaffCooldown = BinaryPrimitives.ReadUInt16LittleEndian(bytes[10..]) * .001f
        };
        int outlets = Math.Max(1, spec.Outlets.Length);
        if (value.Flares > spec.Flares || value.Chaff > spec.Chaff || value.FlareOutlet >= outlets || value.ChaffOutlet >= outlets ||
            value.FlareCooldown > spec.Interval + .001f || value.ChaffCooldown > spec.Interval + .001f) return false;
        state = value; return true;
    }
}
