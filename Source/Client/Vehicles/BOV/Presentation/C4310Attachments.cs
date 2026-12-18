using System;
using System.Buffers;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Animation;

namespace Vostok.Vehicles;

internal static partial class VehicleMeshRenderer
{
    // Runtime partition only. No change to the serialized mesh contract.
    private const int SteeringRimKind = 8;
    private sealed class C4310Attachments
    {
        private readonly MeshVertex[][] fittings = new MeshVertex[C4310Leaf.Count][];

        private static bool OnWheel(Vector3 a, Vector3 b, Vector3 c)
        {
            // The column stalk and hub share vertices at low detail. Test the
            // axial slab and central hub separately to leave the stalk fixed.
            static bool Member(Vector3 p, ref bool hubOrRim)
            {
                Vector3 v = p - C4310SteeringWheel.Centre;
                float axial = Vector3.Dot(v, C4310SteeringWheel.Axis);
                if (axial is < -.09f or > .025f) return false;
                float radial2 = v.LengthSquared() - axial * axial;
                hubOrRim |= axial > -.061f || radial2 < .028f * .028f;
                return radial2 < .225f * .225f;
            }
            bool hit = false;
            return Member(a, ref hit) && Member(b, ref hit) && Member(c, ref hit) && hit;
        }

        private static bool OnDoor(Vector3 p, bool cab)
        {
            if (!cab)
                return p.X is >= 2.886f and <= 3.016f && p.Y is >= 1.862f and <= 2.028f && p.Z is >= 1.147f and <= 1.176f ||
                    p.X is >= 2.284f and <= 2.629f && p.Y is >= 1.667f and <= 2.034f && p.Z is >= -1.187f and <= -1.143f ||
                    p.X is >= 2.763f and <= 2.87f && p.Y is >= 1.455f and <= 1.69f && p.Z is >= -1.177f and <= -1.142f ||
                    p.X is >= 3.039f and <= 3.4f && p.Y is >= .865f and <= 2.085f && p.Z is >= 1.147f and <= 1.168f ||
                    p.X is >= 3.281f and <= 3.451f && p.Y is >= .993f and <= 1.851f && p.Z is >= -1.231f and <= -1.144f;
            float z = MathF.Abs(p.Z);
            return p.X is >= -2.555f and <= -2.342f && p.Y is >= 1.194f and <= 1.244f && z is >= 1.115f and <= 1.158f ||
                p.X is >= -2.68f and <= -2.5098f && p.Y is >= 1.155f and <= 1.243f && z is >= .975f and <= 1.022f ||
                p.X is >= -3.05f and <= -2.936f && p.Y is >= 1.297f and <= 1.432f && z is >= .949f and <= 1.013f ||
                p.X is >= -3.304f and <= -3.01f && p.Y is >= 1.294f and <= 1.921f && z is >= 1.094f and <= 1.483f;
        }

        private static bool Lining(in MeshVertex v)
        {
            Vector3 p = v.Position;
            return p.X is >= -3.47f and <= -2.218f && p.Y >= .705f &&
                (p.Y <= 1.546f || p.X is >= -3f and <= -2.94f && p.Y <= 2f) &&
                MathF.Abs(p.Z) is >= 1.006f and <= 1.066f &&
                (v.UV.X is >= .42f and <= .53f && v.UV.Y is >= .2f and <= .3f ||
                 v.UV.X is >= .21f and <= .3f && v.UV.Y is >= .98f and <= .99f);
        }

        internal bool Index(List<PreparedPart> parts, PreparedPart part, ReadOnlySpan<MeshVertex> source)
        {
            bool cab = part.TextureName == "trucks_c4310__d.png";
            if (!cab && part.TextureName != "trucks_kraz_utility__d.png") return false;
            if (part.Kind == (int)VehicleMeshPartKind.Hatch && (uint)part.Wheel < fittings.Length && fittings[part.Wheel] is { } extra)
            {
                MeshVertex[] joined = ArrayPool<MeshVertex>.Shared.Rent(source.Length + extra.Length);
                try
                {
                    source.CopyTo(joined);
                    extra.CopyTo(joined, source.Length);
                    fittings[part.Wheel] = null;
                    IndexCpu(parts, part, joined.AsSpan(0, source.Length + extra.Length));
                }
                finally { ArrayPool<MeshVertex>.Shared.Return(joined); }
                return true;
            }
            if (part.Kind != (int)VehicleMeshPartKind.Hull || (cab ? source.Length is not (102552 or 63240) : source.Length is not (10884 or 5823))) return false;
            int triangles = source.Length / 3;
            int[] owners = ArrayPool<int>.Shared.Rent(triangles);
            try
            {
                int positive = 0, negative = 0, steering = 0;
                for (int i = 0; i < triangles; i++)
                {
                    Vector3 a = source[i * 3].Position, b = source[i * 3 + 1].Position, c = source[i * 3 + 2].Position;
                    bool attached = OnDoor(a, cab) && OnDoor(b, cab) && OnDoor(c, cab) ||
                        cab && Lining(source[i * 3]) && Lining(source[i * 3 + 1]) && Lining(source[i * 3 + 2]);
                    int side = attached && a.Z * b.Z > 0 && a.Z * c.Z > 0 ? a.Z > 0 ? 0 : 1 : -1;
                    if (cab && side < 0 && OnWheel(a, b, c)) { side = 2; steering++; }
                    owners[i] = side;
                    if (side == 0) positive++;
                    if (side == 1) negative++;
                }
                var expected = cab ? source.Length == 102552 ? (466, 465) : (174, 173)
                    : source.Length == 10884 ? (96, 399) : (61, 156);
                if ((positive, negative) != expected) return false;
                if (cab && steering != (source.Length == 102552 ? 260 : 150))
                {
                    // Unknown mesh revision. Keep the steering wheel on the hull.
                    for (int i = 0; i < triangles; i++) if (owners[i] == 2) owners[i] = -1;
                    steering = 0;
                }
                SplitGroups(source, owners.AsSpan(0, triangles), steering == 0 ? 2 : 3, (_, side, group) =>
                {
                    if (side < 0) IndexCpu(parts, part, group);
                    else if (side == 2)
                    {
                        var rim = new PreparedPart
                        {
                            Kind = SteeringRimKind, Wheel = -1, Pivot = C4310SteeringWheel.Centre,
                            TextureName = part.TextureName, Alpha = part.Alpha, VertexAlbedo = part.VertexAlbedo
                        };
                        parts.Add(rim);
                        IndexCpu(parts, rim, group);
                    }
                    else fittings[side + (cab ? 0 : 2)] = group.ToArray();
                });
                return true;
            }
            finally { ArrayPool<int>.Shared.Return(owners); }
        }
    }
}
