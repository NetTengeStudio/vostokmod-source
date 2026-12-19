using System;
using Vostok.Vehicles.Core;
using FarseerPhysics;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class ProjectedHull
{
    private readonly Vector2[][] outlines;
    private Vector2[][] wreckOutlines;
    private readonly Vector2[] depths;
    internal readonly Fixture[] Fixtures;
    private readonly ShapePose[] shapePoses;
    private struct ShapePose
    {
        internal Matrix Projection;
        internal float Scale;
        internal bool Wrecked;
    }
    private readonly short group;
    private Category categories, masks;
    private Matrix projection;
    private float projectionScale;
    private Body projectedBody;
    private uint projectedDisabled;
    private bool projectedWrecked;
    internal uint Disabled;
    internal bool Wrecked;
    internal float RollingResistance;
    internal const int MaximumPrisms = 32;

    internal ProjectedHull(Vector2[][] outlines, Vector2[] depths, Category categories, Category masks, short group, object role)
    {
        if (outlines == null || depths == null || outlines.Length != depths.Length || outlines.Length == 0) throw new ArgumentException("Missing prism depths");
        if (outlines.Length > MaximumPrisms) throw new ArgumentException("A projected hull addresses at most 32 prisms through its disabled mask");
        Span<Vector2> validation = stackalloc Vector2[PrismProjection.MaximumHullVertices];
        Matrix identity = Matrix.Identity;
        for (int i = 0; i < outlines.Length; i++)
            if (PrismProjection.Project(outlines[i], depths[i].X, depths[i].Y, 1f, in identity, validation) < 3)
                throw new ArgumentException("Degenerate projected prism");
        this.outlines = outlines; this.depths = depths;
        this.categories = categories; this.masks = masks; this.group = group;
        Fixtures = new Fixture[outlines.Length * PrismProjection.MaximumPieces];
        shapePoses = new ShapePose[Fixtures.Length];
        for (int i = 0; i < Fixtures.Length; i++)
        {
            Fixtures[i] = new Fixture(new PolygonShape(new Vertices(3) { Vector2.Zero, Vector2.UnitX, Vector2.UnitY }, 0f), categories, masks)
            { UserData = role, Friction = .08f, Restitution = 0f };
            PolygonShape polygon = (PolygonShape)Fixtures[i].Shape;
            polygon.Vertices.Capacity = polygon.Normals.Capacity = 8;
        }
    }

    internal void SetFilters(Category newCategories, Category newMasks)
    {
        categories = newCategories; masks = newMasks;
        for (int i = 0; i < Fixtures.Length; i++)
            if (Fixtures[i].Body != null)
            { VehicleFixtureFilter.SetCategories(Fixtures[i], categories); Fixtures[i].CollidesWith = masks; }
    }

    internal void SetWreckOutlines(Vector2[][] replacement)
    {
        if (replacement == null || replacement.Length != outlines.Length) throw new ArgumentException("Wreck prisms must match the original body");
        Span<Vector2> validation = stackalloc Vector2[PrismProjection.MaximumHullVertices];
        Matrix identity = Matrix.Identity;
        for (int i = 0; i < replacement.Length; i++)
            if (PrismProjection.Project(replacement[i], depths[i].X, depths[i].Y, 1f, in identity, validation) < 3)
                throw new ArgumentException("Degenerate wreck prism");
        wreckOutlines = replacement;
        projectedBody = null;
    }

    internal bool Update(Body body, in Matrix orientation, float scale)
    {
        if (body.World?.IsLocked == true) throw new InvalidOperationException("Projected hull update during a physics step");
        if (projectedBody == body && projection == orientation && projectionScale == scale && projectedDisabled == Disabled && projectedWrecked == Wrecked) return false;
        Vector2[][] activeOutlines = Wrecked && wreckOutlines != null ? wreckOutlines : outlines;
        projection = orientation; projectionScale = scale;
        Vector2 center = body.LocalCenter, velocity = body.LinearVelocity;
        float mass = body.Mass, inertia = body.Inertia, angular = body.AngularVelocity;
        bool changed = false;
        Span<Vector2> hull = stackalloc Vector2[PrismProjection.MaximumHullVertices];
        Span<Vector2> piece = stackalloc Vector2[8];
        for (int prism = 0; prism < outlines.Length; prism++)
        {
            int count = (Disabled >> prism & 1) != 0 ? 0 :
                PrismProjection.Project(activeOutlines[prism], depths[prism].X, depths[prism].Y, scale, orientation, hull, Fixtures[0].Shape.Radius);
            for (int part = 0; part < PrismProjection.MaximumPieces; part++)
            {
                Fixture fixture = Fixtures[prism * PrismProjection.MaximumPieces + part];
                PolygonShape polygon = (PolygonShape)fixture.Shape;
                int size = count >= 3 ? PrismProjection.Piece(hull[..count], part, piece) : 0;
                if (size == 0)
                {
                    if (fixture.Body == body) { body.Remove(fixture); changed = true; }
                    continue;
                }
                int fixtureIndex = prism * PrismProjection.MaximumPieces + part;
                bool equal = fixture.Body == body && polygon.Vertices.Count == size && shapePoses[fixtureIndex].Wrecked == Wrecked;
                float skinSquared = polygon.Radius * polygon.Radius;
                for (int i = 0; equal && i < size; i++) equal = Vector2.DistanceSquared(polygon.Vertices[i], piece[i]) <= skinSquared;
                if (equal) continue;
                if (fixture.Body == body) body.Remove(fixture);
                SetPolygon(polygon, piece[..size]);
                body.Add(fixture, false);
                shapePoses[fixtureIndex] = new ShapePose { Projection = orientation, Scale = scale, Wrecked = Wrecked };
                if (fixture.CollisionGroup != group) fixture.CollisionGroup = group;
                VehicleFixtureFilter.SetCategories(fixture, categories);
                fixture.CollidesWith = masks;
                changed = true;
            }
        }
        if (changed && body.BodyType == BodyType.Dynamic)
        {
            body.Mass = mass; body.LocalCenter = center; body.Inertia = inertia;
            body.LinearVelocity = velocity; body.AngularVelocity = angular;
        }
        projectedBody = body; projectedDisabled = Disabled; projectedWrecked = Wrecked;
        return changed;
    }

    internal static void SetPolygon(PolygonShape polygon, ReadOnlySpan<Vector2> vertices)
    {
        polygon.Vertices.Clear(); polygon.Normals.Clear();
        Vector2 origin = vertices[0];
        double area = 0, x = 0, y = 0;
        for (int i = 0; i < vertices.Length; i++)
        {
            Vector2 a = vertices[i], b = vertices[(i + 1) % vertices.Length];
            polygon.Vertices.Add(a);
            Vector2 edge = b - a;
            polygon.Normals.Add(Vector2.Normalize(new Vector2(edge.Y, -edge.X)));
            Vector2 p = a - origin, q = b - origin;
            double cross = (double)p.X * q.Y - (double)p.Y * q.X;
            area += cross;
            x += (p.X + q.X) * cross;
            y += (p.Y + q.Y) * cross;
        }
        if (!(area > 0)) throw new InvalidOperationException("A projected fixture must have positive area and counterclockwise vertices");
        MassData data = default;
        data.Area = (float)(area * .5);
        data.Centroid = origin + new Vector2((float)(x / (3 * area)), (float)(y / (3 * area)));
        polygon.MassData = data;
    }

    internal bool SupportDepth(Fixture fixture, Vector2 localDirection, float tolerance, out float near, out float far)
    {
        near = far = 0f;
        int index = Array.IndexOf(Fixtures, fixture);
        if (index < 0 || !(shapePoses[index].Scale > 0f)) return false;
        ref readonly ShapePose pose = ref shapePoses[index];
        Matrix contactProjection = pose.Projection;
        int prism = index / PrismProjection.MaximumPieces;
        Vector2[] outline = (pose.Wrecked && wreckOutlines != null ? wreckOutlines : outlines)[prism];
        Span<float> reach = stackalloc float[PrismProjection.MaximumHullVertices];
        Span<float> depth = stackalloc float[PrismProjection.MaximumHullVertices];
        float best = float.NegativeInfinity;
        int count = 0;
        for (int i = 0; i < outline.Length; i++)
        {
            Vector2 p = outline[i] * pose.Scale;
            for (int side = 0; side < 2; side++)
            {
                float z = (side == 0 ? depths[prism].X : depths[prism].Y) * pose.Scale;
                Vector2 local = new(p.X * contactProjection.M11 + p.Y * contactProjection.M21 + z * contactProjection.M31,
                    p.X * contactProjection.M12 + p.Y * contactProjection.M22 + z * contactProjection.M32);
                reach[count] = Vector2.Dot(local, localDirection);
                depth[count] = -(p.X * contactProjection.M13 + p.Y * contactProjection.M23 + z * contactProjection.M33);
                best = MathF.Max(best, reach[count++]);
            }
        }
        near = float.PositiveInfinity; far = float.NegativeInfinity;
        for (int i = 0; i < count; i++)
        {
            if (reach[i] < best - tolerance) continue;
            near = MathF.Min(near, depth[i]); far = MathF.Max(far, depth[i]);
        }
        return true;
    }
}
