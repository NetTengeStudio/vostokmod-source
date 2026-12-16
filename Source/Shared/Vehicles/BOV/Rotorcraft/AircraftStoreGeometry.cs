using System;
using System.Collections.Generic;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal readonly struct StoreVertex
{
    internal readonly Vector3 Position, Normal;
    internal readonly Color Colour;
    internal StoreVertex(Vector3 position, Vector3 normal, Color colour) { Position = position; Normal = normal; Colour = colour; }
}

internal readonly struct StorePiece
{
    internal readonly int Kind, Wheel;
    internal readonly Vector3 Pivot;
    internal readonly StoreVertex[] Vertices;
    internal StorePiece(int kind, int wheel, Vector3 pivot, StoreVertex[] vertices) { Kind = kind; Wheel = wheel; Pivot = pivot; Vertices = vertices; }
}

internal static class AircraftStoreGeometry
{
    private const int StoreSegments = 20, TubeSegments = 10;
    private const float FairingShare = .45f, FairingTip = .3f, BeamShare = .16f, BeamWidth = .18f, TubeWallShare = .65f, HoleInset = .002f, CapInset = .006f;
    private static readonly Color Paint = new(84, 90, 66), Hole = new(18, 18, 16), RocketCap = new(122, 116, 74), TubeCap = new(150, 150, 138);

    internal static int Round(int station, int round) => station * AircraftStores.MaximumRounds + round;
    internal static int Station(int wheel) => wheel / AircraftStores.MaximumRounds;
    internal static int RoundOf(int wheel) => wheel % AircraftStores.MaximumRounds;

    internal static List<StorePiece> Build(StoresSpec stores)
    {
        var pieces = new List<StorePiece>();
        var body = new List<StoreVertex>(4096);
        var round = new List<StoreVertex>(64);
        for (int s = 0; s < stores.Stations.Length; s++)
        {
            ref readonly StoreStation station = ref stores.Stations[s];
            if (!station.Loaded) continue;
            StoreType type = station.Type;
            Vector3 mount = new(-station.Mount.X, station.Mount.Y, station.Mount.Z);
            float radius = type.Diameter * .5f, front = mount.X - type.Length * .5f, rear = mount.X + type.Length * .5f;
            Vector3 axis = new(0f, mount.Y - radius, mount.Z), cluster;
            float tubeRadius;
            body.Clear();
            if (type.Layout == StoreLayout.Ring)
            {
                float fairing = type.Diameter * FairingShare;
                Cylinder(body, axis, front, rear - fairing, radius, StoreSegments, Paint);
                Cone(body, axis, rear - fairing, rear, radius, radius * FairingTip, StoreSegments, Paint);
                Disc(body, axis, front, radius, StoreSegments, Paint, -1f);
                cluster = axis;
                tubeRadius = type.Calibre * .5f;
            }
            else
            {
                float beam = type.Diameter * BeamShare;
                Box(body, new Vector3((front + rear) * .5f, mount.Y - beam * .5f, mount.Z), new Vector3(type.Length * .5f, beam * .5f, type.Diameter * BeamWidth), Paint);
                tubeRadius = type.Calibre * TubeWallShare;
                float top = float.MinValue;
                for (int r = 0; r < type.Rounds; r++) top = MathF.Max(top, type.Tube(r).Y);
                cluster = new Vector3(0f, mount.Y - beam - top - tubeRadius, mount.Z);
            }
            for (int r = 0; r < type.Rounds; r++)
            {
                Vector2 offset = type.Tube(r);
                Vector3 centre = cluster + new Vector3(0f, offset.Y, offset.X);
                if (type.Layout == StoreLayout.Grid)
                {
                    Cylinder(body, centre, front, rear, tubeRadius, TubeSegments, Paint);
                    Disc(body, centre, rear, tubeRadius, TubeSegments, Paint, 1f);
                }
                Disc(body, centre, front - HoleInset, tubeRadius, TubeSegments, Hole, -1f);
                round.Clear();
                Disc(round, centre, front - CapInset, tubeRadius * .96f, TubeSegments, type.Kind == StoreKind.Missiles ? TubeCap : RocketCap, -1f);
                pieces.Add(new StorePiece(MeshArticulation.StoreRound, Round(s, r), centre, round.ToArray()));
            }
            pieces.Add(new StorePiece(MeshArticulation.StoreBody, s, axis, body.ToArray()));
        }
        return pieces;
    }

    private static void Cylinder(List<StoreVertex> to, Vector3 axis, float x0, float x1, float radius, int segments, Color colour)
    {
        for (int i = 0; i < segments; i++)
        {
            Vector3 n0 = Ring(i, segments), n1 = Ring(i + 1, segments);
            Vector3 a = axis + n0 * radius, b = axis + n1 * radius;
            Quad(to, new Vector3(x0, a.Y, a.Z), new Vector3(x1, a.Y, a.Z), new Vector3(x1, b.Y, b.Z), new Vector3(x0, b.Y, b.Z), n0, n0, n1, n1, colour);
        }
    }

    private static void Cone(List<StoreVertex> to, Vector3 axis, float x0, float x1, float r0, float r1, int segments, Color colour)
    {
        float slope = (r0 - r1) / MathF.Max(.001f, x1 - x0);
        for (int i = 0; i < segments; i++)
        {
            Vector3 n0 = Ring(i, segments), n1 = Ring(i + 1, segments);
            Vector3 m0 = Vector3.Normalize(n0 + Vector3.UnitX * slope), m1 = Vector3.Normalize(n1 + Vector3.UnitX * slope);
            Vector3 a0 = axis + n0 * r0, b0 = axis + n1 * r0, a1 = axis + n0 * r1, b1 = axis + n1 * r1;
            Quad(to, new Vector3(x0, a0.Y, a0.Z), new Vector3(x1, a1.Y, a1.Z), new Vector3(x1, b1.Y, b1.Z), new Vector3(x0, b0.Y, b0.Z), m0, m0, m1, m1, colour);
        }
        Disc(to, axis, x1, r1, segments, colour, 1f);
    }

    private static void Disc(List<StoreVertex> to, Vector3 axis, float x, float radius, int segments, Color colour, float facing)
    {
        Vector3 normal = Vector3.UnitX * facing, centre = new(x, axis.Y, axis.Z);
        for (int i = 0; i < segments; i++)
        {
            Vector3 a = axis + Ring(i, segments) * radius, b = axis + Ring(i + 1, segments) * radius;
            to.Add(new StoreVertex(centre, normal, colour));
            to.Add(new StoreVertex(new Vector3(x, a.Y, a.Z), normal, colour));
            to.Add(new StoreVertex(new Vector3(x, b.Y, b.Z), normal, colour));
        }
    }

    private static void Box(List<StoreVertex> to, Vector3 centre, Vector3 half, Color colour)
    {
        for (int axis = 0; axis < 3; axis++)
            for (int sign = -1; sign <= 1; sign += 2)
            {
                Vector3 n = (axis == 0 ? Vector3.UnitX : axis == 1 ? Vector3.UnitY : Vector3.UnitZ) * sign;
                Vector3 u = axis == 0 ? Vector3.UnitY : Vector3.UnitX, v = axis == 2 ? Vector3.UnitY : Vector3.UnitZ;
                Vector3 c = centre + n * Extent(n, half);
                Vector3 du = u * Extent(u, half), dv = v * Extent(v, half);
                Quad(to, c - du - dv, c + du - dv, c + du + dv, c - du + dv, n, n, n, n, colour);
            }
    }

    private static float Extent(Vector3 axis, Vector3 half) => MathF.Abs(axis.X) * half.X + MathF.Abs(axis.Y) * half.Y + MathF.Abs(axis.Z) * half.Z;

    private static Vector3 Ring(int i, int segments)
    {
        float angle = i * MathF.Tau / segments;
        return new Vector3(0f, MathF.Cos(angle), MathF.Sin(angle));
    }

    private static void Quad(List<StoreVertex> to, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 na, Vector3 nb, Vector3 nc, Vector3 nd, Color colour)
    {
        to.Add(new StoreVertex(a, na, colour)); to.Add(new StoreVertex(b, nb, colour)); to.Add(new StoreVertex(c, nc, colour));
        to.Add(new StoreVertex(a, na, colour)); to.Add(new StoreVertex(c, nc, colour)); to.Add(new StoreVertex(d, nd, colour));
    }
}
