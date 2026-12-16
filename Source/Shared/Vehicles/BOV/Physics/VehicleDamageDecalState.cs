using System;
using System.Buffers.Binary;
using Barotrauma;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal struct VehicleDamageMark
{
    internal Vector2 Local;
    internal VehicleModuleId Module;
    internal float Angle, Size, Health;
    internal double Created;
    internal ulong EventKey;
    internal bool Penetration, GunAttached;
}

internal sealed class VehicleDamageDecalState
{
    private const int Capacity = 32;
    internal const int RecordBytes = 21;
    internal const int MaximumRecordBytes = Capacity * RecordBytes;
    private readonly VehicleDamageMark[] marks = new VehicleDamageMark[Capacity];
    private int count, cursor;
    internal uint Revision { get; private set; }
    internal ReadOnlySpan<VehicleDamageMark> Marks => marks.AsSpan(0, count);
    internal ulong BaselineEventKey { get; private set; }
    internal static void Record(Item item, Vector2 world, VehicleCosmeticEventKind kind, byte normalAngle, byte intensity, ulong eventKey = 0)
    {
        if (item?.body == null || item.GetComponent<VostokVehicleComponent>() is not { } tracked ||
            !float.IsFinite(world.X) || !float.IsFinite(world.Y) || item.Scale <= 0 ||
            kind is not (VehicleCosmeticEventKind.Ricochet or VehicleCosmeticEventKind.Penetration or VehicleCosmeticEventKind.ArmorStop)) return;
        if (eventKey != 0 && eventKey <= tracked.Decals.BaselineEventKey) return;
        Vector2 local = Damage.DamageSpace.Point(item, world);
        if (!VehicleProjectileCatalog.TryGetVehicle(item.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition)) return;
        VehicleHitZone zone = VehicleZoneMap.Resolve(definition.Zones, local);

        float gunElevation = item.GetComponent<VostokVehicleWeaponComponent>()?.GunElevation ?? 0;
        Vector2 gunAxis = VehicleGeometry.For(item).Gun.BarrelDirection(item, gunElevation);
        Vector2 gunDelta = (world - VehicleGeometry.For(item).Gun.WorldMountPivot(item)) / item.Scale;
        float alongGun = Vector2.Dot(gunDelta, gunAxis) + VehicleRecoil.Tube(item);
        float acrossGun = gunDelta.X * -gunAxis.Y + gunDelta.Y * gunAxis.X;
        if (alongGun >= 0 && alongGun <= VehicleGeometry.For(item).Gun.MuzzleDistance &&
            MathF.Abs(acrossGun) <= VehicleGeometry.For(item).Gun.CollisionThickness * .5f)
            for (int z = 0; z < definition.Zones.Length; z++)
                if (definition.Zones[z].Module == VehicleModuleId.GunBarrel) { zone = definition.Zones[z]; break; }
        VehicleModuleState modules = tracked.Modules;
#if CLIENT
        if (GameMain.NetworkMember != null && VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote)) modules = remote;
#endif
        float angle = normalAngle * (2f * MathF.PI / 254f) - MathF.PI;
        Vector2 normal = new(MathF.Cos(angle), MathF.Sin(angle));
        Vector2 localNormal = Damage.DamageSpace.Direction(item, normal);
        float dir = item.body.Dir < 0 ? -1 : 1;
        bool gunAttached = zone.Module is VehicleModuleId.GunBarrel or VehicleModuleId.GunMantlet;
        if (gunAttached)
        {
            float elevation = item.GetComponent<VostokVehicleWeaponComponent>()?.GunElevation ?? 0;
            Vector2 axis = VehicleGeometry.For(item).Gun.BarrelDirection(item, elevation);
            Vector2 across = new(-axis.Y * dir, axis.X * dir);
            Vector2 fromPivot = (world - VehicleGeometry.For(item).Gun.WorldMountPivot(item)) / item.Scale;
            local = new(Vector2.Dot(fromPivot, axis) + (zone.Module == VehicleModuleId.GunBarrel ? VehicleRecoil.Tube(item) : 0), Vector2.Dot(fromPivot, across));
            localNormal = new(Vector2.Dot(normal, axis), Vector2.Dot(normal, across));
        }
        tracked.Decals.Add(new VehicleDamageMark { Local = local, Module = zone.Module, GunAttached = gunAttached, EventKey = eventKey,
            Angle = MathF.Atan2(localNormal.Y, localNormal.X),
            Size = 10 + intensity * .06f, Created = Timing.TotalTime,
            Penetration = kind == VehicleCosmeticEventKind.Penetration, Health = modules.Health(zone.Module) });
    }
    internal void Add(in VehicleDamageMark mark)
    {
        if ((byte)mark.Module >= (byte)VehicleModuleId.Count || !float.IsFinite(mark.Local.X) ||
            !float.IsFinite(mark.Local.Y) || !float.IsFinite(mark.Angle) || !float.IsFinite(mark.Size) ||
            mark.Size <= 0 || !float.IsFinite(mark.Health) || !double.IsFinite(mark.Created)) return;
        if (mark.EventKey != 0)
            for (int i = 0; i < count; i++)
                if (marks[i].EventKey == mark.EventKey) { marks[i] = mark; Revision++; return; }
        marks[cursor] = mark; cursor = (cursor + 1) % Capacity; count = Math.Min(Capacity, count + 1); Revision++;
    }
    internal void ObserveHealth(VehicleModuleState modules)
    {
        if (modules == null) return;
        for (int i = 0; i < count; i++)
        {
            ref VehicleDamageMark mark = ref marks[i];
            float health = modules.Health(mark.Module);
            if (health < mark.Health - .01f) { mark.Health = health; Revision++; }
        }
    }
    internal string Save()
    {
        byte[] bytes = new byte[count * RecordBytes];
        for (int i = 0; i < count; i++)
        {
            ref readonly VehicleDamageMark mark = ref marks[(cursor + Capacity - count + i) % Capacity];
            Span<byte> b = bytes.AsSpan(i * RecordBytes, RecordBytes);
            BinaryPrimitives.WriteInt16LittleEndian(b, (short)Math.Clamp((int)MathF.Round(mark.Local.X), -32768, 32767));
            BinaryPrimitives.WriteInt16LittleEndian(b[2..], (short)Math.Clamp((int)MathF.Round(mark.Local.Y), -32768, 32767));
            b[4] = (byte)mark.Module; b[5] = mark.Penetration ? (byte)1 : (byte)0;
            b[6] = (byte)Math.Clamp((int)MathF.Round((MathHelper.WrapAngle(mark.Angle) + MathF.PI) * (255f / (2f * MathF.PI))), 0, 255);
            b[7] = (byte)Math.Clamp((int)MathF.Round(mark.Size), 1, 255);
            BinaryPrimitives.WriteUInt16LittleEndian(b[8..], (ushort)Math.Clamp((int)MathF.Round(mark.Health * 65535), 0, 65535));
            BinaryPrimitives.WriteUInt16LittleEndian(b[10..], (ushort)Math.Clamp((int)((Timing.TotalTime - mark.Created) * 10), 0, 6000));
            b[12] = mark.GunAttached ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt64LittleEndian(b[13..], mark.EventKey);
        }
        return "v3:" + Convert.ToHexString(bytes);
    }
    internal bool Restore(string text)
    {
        if (string.IsNullOrEmpty(text)) { Array.Clear(marks); count = cursor = 0; Revision++; return true; }
        bool legacy = text.StartsWith("v1:", StringComparison.Ordinal);
        bool second = text.StartsWith("v2:", StringComparison.Ordinal);
        int recordBytes = legacy || second ? 13 : RecordBytes;
        if ((!legacy && !second && !text.StartsWith("v3:", StringComparison.Ordinal)) ||
            (text.Length - 3) % (recordBytes * 2) != 0 || text.Length > 3 + Capacity * recordBytes * 2) return false;
        Span<byte> bytes = stackalloc byte[Capacity * RecordBytes];
        int length = (text.Length - 3) / 2;
        for (int i = 0; i < length; i++)
        {
            int a = Hex(text[3 + i * 2]), b = Hex(text[4 + i * 2]);
            if (a < 0 || b < 0) return false; bytes[i] = (byte)(a * 16 + b);
        }
        int restored = length / recordBytes;
        for (int i = 0; i < restored; i++)
        {
            Span<byte> b = bytes.Slice(i * recordBytes, recordBytes);
            if (b[4] >= (byte)VehicleModuleId.Count || b[5] > 1 || b[7] == 0 || b[12] > (legacy ? 0 : 1) || BinaryPrimitives.ReadUInt16LittleEndian(b[10..]) > 6000) return false;
        }
        Revision++; Array.Clear(marks); count = restored; cursor = restored % Capacity;
        for (int i = 0; i < restored; i++)
        {
            Span<byte> b = bytes.Slice(i * recordBytes, recordBytes);
            marks[i] = new VehicleDamageMark { Local = new Vector2(BinaryPrimitives.ReadInt16LittleEndian(b), BinaryPrimitives.ReadInt16LittleEndian(b[2..])),
                Module = (VehicleModuleId)b[4], Penetration = b[5] != 0, GunAttached = b[12] != 0,
                EventKey = recordBytes == RecordBytes ? BinaryPrimitives.ReadUInt64LittleEndian(b[13..]) : 0,
                Angle = legacy ? b[6] * (2f * MathF.PI / 255f) : b[6] * (2f * MathF.PI / 255f) - MathF.PI,
                Size = b[7], Health = BinaryPrimitives.ReadUInt16LittleEndian(b[8..]) / 65535f,
                Created = Timing.TotalTime - BinaryPrimitives.ReadUInt16LittleEndian(b[10..]) * .1 };
        }
        return true;
    }
    internal bool RestoreAuthoritative(string text, ulong eventKey)
    {
        if (eventKey < BaselineEventKey) return false;
        Span<VehicleDamageMark> later = stackalloc VehicleDamageMark[Capacity];
        int laterCount = 0;
        for (int i = 0; i < count; i++)
        {
            ref readonly VehicleDamageMark mark = ref marks[(cursor + Capacity - count + i) % Capacity];
            if (mark.EventKey > eventKey) later[laterCount++] = mark;
        }
        if (!Restore(text)) return false;
        BaselineEventKey = eventKey;
        for (int i = 0; i < laterCount; i++) Add(in later[i]);
        return true;
    }
    private static int Hex(char c) => c is >= '0' and <= '9' ? c - '0' : c is >= 'A' and <= 'F' ? c - 'A' + 10 : c is >= 'a' and <= 'f' ? c - 'a' + 10 : -1;
}
