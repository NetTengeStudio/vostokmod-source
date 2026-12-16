using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal readonly struct PicturePart
{
    internal readonly MeshArticulation.PartShape Shape;
    internal readonly bool Turret, Hinged;
    internal readonly HatchHinge Hinge;
    internal readonly float SlideTravel;

    internal PicturePart(in MeshArticulation.PartShape shape, bool turret, bool hinged, HatchHinge hinge, float slideTravel = 0f)
    {
        Shape = shape; Turret = turret; Hinged = hinged; Hinge = hinge; SlideTravel = slideTravel;
    }
}

internal readonly struct PictureRig
{
    internal readonly Vector3 TurretRing;
    internal readonly float Elevation, Depression;
    internal readonly bool FreeAttitude;

    internal PictureRig(Vector3 turretRing, float elevation, float depression, bool freeAttitude)
    {
        TurretRing = turretRing; Elevation = elevation; Depression = depression; FreeAttitude = freeAttitude;
    }
}

internal readonly struct VehiclePicture
{
    internal const float PixelsPerMetre = 100f, Margin = .3f;
    private const int Alignment = 16, ElevationSteps = 8, RingSteps = 16;
    internal readonly int Width, Height;
    internal readonly float Centre;

    private VehiclePicture(float halfWidth, float bottom, float top)
    {
        Width = Align(2f * (halfWidth + Margin));
        Height = Align(top - bottom + 2f * Margin);
        Centre = (top + bottom) * .5f;
    }

    internal bool Valid => Width > 0 && Height > 0 && float.IsFinite(Centre);

    internal float Top => Centre + Height * .5f / PixelsPerMetre;
    internal float Bottom => Centre - Height * .5f / PixelsPerMetre;
    internal float HalfWidth => Width * .5f / PixelsPerMetre;
    internal float ReachMetres => MathF.Sqrt(HalfWidth * HalfWidth + MathF.Max(Top * Top, Bottom * Bottom));

    internal static VehiclePicture Enclose(ReadOnlySpan<PicturePart> parts, in PictureRig rig)
    {
        Bounds bounds = Bounds.None;
        Span<Vector3> corners = stackalloc Vector3[8];
        for (int i = 0; i < parts.Length; i++)
        {
            ref readonly PicturePart part = ref parts[i];
            ref readonly MeshArticulation.PartShape shape = ref part.Shape;
            if (!Finite(shape.Min) || !Finite(shape.Max) || shape.Min.X > shape.Max.X) continue;
            Corners(shape.Min, shape.Max, corners);
            Add(ref bounds, corners, Matrix.Identity, in part, in rig);
            if (shape.Kind is 2 or 4)
                for (int step = 0; step <= ElevationSteps; step++)
                    Add(ref bounds, corners, MeshArticulation.Gun(in shape, MathHelper.Lerp(-rig.Depression, rig.Elevation, step / (float)ElevationSteps), 0f), in part, in rig);
            if (part.Hinged)
            {
                Add(ref bounds, corners, MeshArticulation.Hatch(in shape, .8f, part.Hinge, part.SlideTravel), in part, in rig);
                Add(ref bounds, corners, MeshArticulation.Hatch(in shape, 1f, part.Hinge, part.SlideTravel), in part, in rig);
            }
            if (MeshArticulation.IsAddOn(shape.Kind)) Add(ref bounds, corners, MeshArticulation.Hanging(in shape), in part, in rig);
            if (MeshArticulation.IsRotor(shape.Kind)) Spin(ref bounds, in shape, in part, in rig);
        }
        return bounds.Empty ? default : new VehiclePicture(bounds.Half, bounds.Bottom, bounds.Top);
    }

    private static void Add(ref Bounds bounds, ReadOnlySpan<Vector3> corners, in Matrix pose, in PicturePart part, in PictureRig rig)
    {
        for (int c = 0; c < corners.Length; c++) Include(ref bounds, Vector3.Transform(corners[c], pose), in part, in rig);
    }

    private static void Spin(ref Bounds bounds, in MeshArticulation.PartShape shape, in PicturePart part, in PictureRig rig)
    {
        float reach = MathF.Max(MathF.Max(MathF.Abs(shape.Min.X - shape.Pivot.X), MathF.Abs(shape.Max.X - shape.Pivot.X)),
            MathF.Max(MathF.Abs(shape.Min.Z - shape.Pivot.Z), MathF.Abs(shape.Max.Z - shape.Pivot.Z)));
        for (int step = 0; step < RingSteps; step++)
        {
            float angle = step * MathF.Tau / RingSteps;
            Vector3 rim = shape.Pivot + new Vector3(MathF.Cos(angle) * reach, 0f, MathF.Sin(angle) * reach);
            Include(ref bounds, rim + new Vector3(0f, shape.Max.Y - shape.Pivot.Y, 0f), in part, in rig);
            Include(ref bounds, rim + new Vector3(0f, shape.Min.Y - shape.Pivot.Y, 0f), in part, in rig);
        }
    }

    private static void Include(ref Bounds bounds, Vector3 point, in PicturePart part, in PictureRig rig)
    {
        if (!Finite(point)) return;
        if (rig.FreeAttitude)
        {
            float radius = point.Length();
            bounds.Grow(radius, -radius, radius);
            return;
        }
        float horizontal = part.Turret
            ? new Vector2(rig.TurretRing.X, rig.TurretRing.Z).Length() + new Vector2(point.X - rig.TurretRing.X, point.Z - rig.TurretRing.Z).Length()
            : new Vector2(point.X, point.Z).Length();
        bounds.Grow(horizontal, point.Y, point.Y);
    }

    private static void Corners(Vector3 min, Vector3 max, Span<Vector3> corners)
    {
        for (int c = 0; c < 8; c++)
            corners[c] = new Vector3((c & 1) == 0 ? min.X : max.X, (c & 2) == 0 ? min.Y : max.Y, (c & 4) == 0 ? min.Z : max.Z);
    }

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static int Align(float metres) => (int)MathF.Ceiling(metres * PixelsPerMetre / Alignment) * Alignment;

    private struct Bounds
    {
        internal float Half, Bottom, Top;
        internal bool Empty;

        internal static Bounds None => new() { Empty = true, Bottom = float.MaxValue, Top = float.MinValue };

        internal void Grow(float half, float low, float high)
        {
            Empty = false;
            Half = MathF.Max(Half, half);
            Bottom = MathF.Min(Bottom, low);
            Top = MathF.Max(Top, high);
        }
    }
}
