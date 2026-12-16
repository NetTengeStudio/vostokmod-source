using System;
using System.IO;
using System.Text;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal enum VehicleMeshPartKind
{
    Hull = 0, Turret = 1, Gun = 2, RoadWheel = 3, GunCradle = 4, Engine = 5, Hatch = 6, MachineGun = 7,
    TrackLink = 9, HullAddOn = 10, TurretAddOn = 11, HullSkirt = 12,
    RotorHub = 13, RotorBlade = 14, GearLeg = 15, Sight = 16, RotorDisc = 17, StoreBody = 18, StoreRound = 19,
    GearWheel = 21, GearCarrier = 22, GearShockOuter = 23, GearShockInner = 24, GearDoor = 25, GearFixed = 26,
    GearActuatorOuter = 27, GearActuatorInner = 28, LauncherBody = 29, LauncherRound = 30, Radar = 31
}

internal readonly struct VehicleMeshPartHeader(string texture, int kind, int index, Vector3 pivot, float alpha, int vertices)
{
    internal readonly string Texture = texture;
    internal readonly int Kind = kind, Index = index, Vertices = vertices;
    internal readonly Vector3 Pivot = pivot;
    internal readonly float Alpha = alpha;
}

internal readonly struct VehicleMeshVertex(Vector3 position, Vector3 normal, Vector2 uv, uint occlusion)
{
    internal readonly Vector3 Position = position, Normal = normal;
    internal readonly Vector2 UV = uv;
    internal readonly uint Occlusion = occlusion;
}

internal static class VehicleMeshContract
{
    internal const int Magic = 0x334F5642, Version = 1, VertexBytes = 36, MaximumParts = 2048, MaximumVertices = 2_000_000;
    private static readonly UTF8Encoding TextureEncoding = new(false, true);

    internal static bool IsAuthoredKind(int kind) => kind is >= (int)VehicleMeshPartKind.Hull and <= (int)VehicleMeshPartKind.MachineGun or >= (int)VehicleMeshPartKind.TrackLink and <= (int)VehicleMeshPartKind.Sight or >= (int)VehicleMeshPartKind.GearWheel and <= (int)VehicleMeshPartKind.GearActuatorInner or
        (int)VehicleMeshPartKind.LauncherBody or (int)VehicleMeshPartKind.LauncherRound or (int)VehicleMeshPartKind.Radar;

    internal static int ReadHeader(BinaryReader reader)
    {
        if (reader.ReadInt32() != Magic || reader.ReadInt32() != Version)
            throw new InvalidDataException("Unsupported vehicle mesh contract");
        int count = reader.ReadInt32();
        if (count is < 1 or > MaximumParts) throw new InvalidDataException("Invalid mesh part count: " + count);
        return count;
    }

    internal static VehicleMeshPartHeader ReadPart(BinaryReader reader, int ordinal, ref int totalVertices)
    {
        int length = reader.ReadInt32();
        if (length is < 1 or > 256) throw new InvalidDataException("Invalid mesh texture name length at part " + ordinal);
        Span<byte> bytes = stackalloc byte[length];
        reader.BaseStream.ReadExactly(bytes);
        string texture;
        try { texture = TextureEncoding.GetString(bytes); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("Invalid mesh texture encoding at part " + ordinal, error); }
        if (texture is "." or ".." || texture.AsSpan().IndexOfAny('/', '\\', ':') >= 0 || texture.IndexOf('\0') >= 0)
            throw new InvalidDataException("Mesh texture must be a local filename at part " + ordinal);
        int kind = reader.ReadInt32(), index = reader.ReadInt32();
        Vector3 pivot = ReadVector(reader);
        float alpha = reader.ReadSingle();
        int vertices = reader.ReadInt32();
        if (!IsAuthoredKind(kind) || index is < -1 or > 63 || !float.IsFinite(alpha) || alpha is < 0f or > 1f ||
            vertices <= 0 || vertices % 3 != 0 || totalVertices < 0 || totalVertices > MaximumVertices || vertices > MaximumVertices - totalVertices)
            throw new InvalidDataException($"Invalid mesh part {ordinal}: texture={texture}, kind={kind}, index={index}, alpha={alpha}, vertices={vertices}, preceding={totalVertices}");
        if (reader.BaseStream.CanSeek && (long)vertices * VertexBytes > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new EndOfStreamException("Incomplete mesh vertices at part " + ordinal);
        totalVertices += vertices;
        return new VehicleMeshPartHeader(texture, kind, index, pivot, alpha, vertices);
    }

    internal static VehicleMeshVertex ReadVertex(BinaryReader reader)
    {
        Vector3 position = ReadVector(reader), normal = ReadVector(reader);
        Vector2 uv = new(reader.ReadSingle(), reader.ReadSingle());
        if (!float.IsFinite(uv.X) || !float.IsFinite(uv.Y)) throw new InvalidDataException("Invalid mesh UV");
        uint occlusion = reader.ReadUInt32();
        return new VehicleMeshVertex(position, normal, uv, occlusion);
    }

    private static Vector3 ReadVector(BinaryReader reader)
    {
        Vector3 value = new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z) || value.LengthSquared() > 10000f)
            throw new InvalidDataException("Invalid mesh vector");
        return value;
    }

    internal static void ReadEnd(BinaryReader reader)
    {
        if (reader.BaseStream.ReadByte() != -1) throw new InvalidDataException("Trailing bytes in vehicle mesh");
    }
}
