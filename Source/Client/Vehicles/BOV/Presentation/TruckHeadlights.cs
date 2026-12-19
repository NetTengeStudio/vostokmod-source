using System;
using Barotrauma;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Vostok.Weather;

namespace Vostok.Vehicles;

internal static partial class VehicleMeshRenderer
{
    // BOV3 meshes store metres. Extract both rim centres before CPU indexing
    // discards the vertices. Each LOD owns its own sockets and visibility table.
    private sealed class TruckLenses
    {
        internal readonly Vector3[] Centre = new Vector3[2];
        private readonly float[,] visibility = new float[2, 361];

        internal static TruckLenses Read(ReadOnlySpan<MeshVertex> hull)
        {
            var result = new TruckLenses();
            for (int i = 0; i < 2; i++)
            {
                float side = i == 0 ? -1f : 1f;
                Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
                foreach (ref readonly MeshVertex v in hull)
                {
                    Vector3 p = v.Position;
                    if (p.X is < -3.84f or > -3.79f) continue;
                    float y = p.Y - .423f, z = p.Z * side - .818f;
                    if (y * y + z * z is < .00491f or > .00578f) continue;
                    lo = Vector3.Min(lo, p);
                    hi = Vector3.Max(hi, p);
                }
                if (hi.Y - lo.Y < .12f || hi.Z - lo.Z < .12f) return null;
                Vector3 centre = result.Centre[i] = (lo + hi) * .5f;
                // Horizontal cross section through the optical axis. Test five
                // points across the emitting disc against real bumper triangles.
                var edges = new System.Collections.Generic.List<(Vector2 A, Vector2 B)>();
                for (int j = 0; j + 2 < hull.Length; j += 3)
                {
                    Vector3 a = hull[j].Position, b = hull[j+1].Position, d = hull[j+2].Position;
                    if (MathF.Min(a.X, MathF.Min(b.X, d.X)) > -3.45f) continue;
                    bool above = a.Y > centre.Y;
                    if (above == (b.Y > centre.Y) && above == (d.Y > centre.Y)) continue;
                    if (above == (b.Y > centre.Y)) (a, d) = (d, a);
                    else if (above == (d.Y > centre.Y)) (a, b) = (b, a);
                    edges.Add((Section(a, b, centre), Section(a, d, centre)));
                }
                for (int angle = 0; angle <= 360; angle++)
                {
                    var (sin, cos) = MathF.SinCos(MathHelper.ToRadians(angle));
                    Vector2 ray = new(-sin, cos);
                    for (int k = -2; k <= 2; k++)
                    {
                        Vector2 start = new(-.012f, k * .026f);
                        bool clear = true;
                        foreach (var (a, b) in edges)
                        {
                            Vector2 segment = b - a;
                            float den = Cross(ray, segment);
                            if (MathF.Abs(den) < 1e-7f) continue;
                            float t = Cross(a - start, segment) / den;
                            float u = Cross(a - start, ray) / den;
                            if (t > .001f && u >= 0 && u <= 1) { clear = false; break; }
                        }
                        if (clear) result.visibility[i, angle] += .2f;
                    }
                }
            }
            return result;
        }

        private static Vector2 Section(Vector3 a, Vector3 b, Vector3 origin)
        {
            Vector3 p = Vector3.Lerp(a, b, (origin.Y - a.Y) / (b.Y - a.Y)) - origin;
            return new Vector2(p.X, p.Z);
        }

        private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

        internal float Visible(int index, float heading)
        {
            float degrees = (MathHelper.ToDegrees(heading) % 360 + 360) % 360;
            int left = (int)degrees;
            return MathHelper.Lerp(visibility[index, left], visibility[index, left + 1], degrees - left);
        }
    }

    internal readonly struct Headlight
    {
        internal readonly Vector2 Origin, Axis;
        internal readonly float Depth, AimDepth, Pixels, Range, Scatter, Lens, Intensity;

        internal Headlight(Vector3 centre, Matrix orientation, Vector2 origin, float pitch, float pixels,
            float visibility, float scatter)
        {
            Matrix attitude = orientation * Matrix.CreateRotationZ(pitch);
            Vector3 p = Vector3.Transform(centre, attitude);
            Vector3 aim = Vector3.TransformNormal(Vector3.Normalize(new Vector3(-1, -.078f, 0)), attitude);
            Origin = origin + new Vector2(p.X, p.Y) * pixels;
            Depth = p.Z * pixels;
            Axis = new Vector2(aim.X, aim.Y);
            AimDepth = aim.Z;
            Pixels = pixels;
            Scatter = scatter;
            Range = MathHelper.Lerp(19f, 8.5f, scatter);
            float near = MathHelper.SmoothStep(0f, 1f, Math.Clamp(.5f + MathF.Sign(centre.Z) * orientation.M33 * 4f, 0, 1));
            float facing = Math.Clamp(aim.Z, 0, 1);
            // The far lens is hidden in profile, but its pool still reaches the road.
            float rear = MathHelper.SmoothStep(0f, 1f, Math.Clamp(1f + aim.Z * 4f, 0, 1));
            Lens = visibility * rear * MathHelper.Lerp(.52f * near, 1f, MathF.Sqrt(facing));
            Intensity = rear * MathHelper.Lerp(.46f + .20f * near, .88f, facing);
        }
    }

    internal static bool TryHeadlight(Item item, int side, in WeatherState weather, out Headlight result)
    {
        result = default;
        if (!Frames.TryGet(item, out Frame frame) || !frame.HasPicture || frame.Wrecked ||
            frame.Lenses is not { } lenses || frame.Tracked?.Interaction.Cabin is not { Lit: true } ||
            item.Condition <= 0 || item.InWater || item.body is not { Enabled: true }) return false;
        int i = side < 0 ? 0 : 1;
        Matrix orientation = Orientation(item, frame.Tracked, null);
        float heading = MathF.Atan2(orientation.M31, orientation.M33);
        float scatter = Math.Clamp(weather.Extinction * 12f + weather.Snowfall * .72f + weather.Drifting * .34f, 0, 1);
        item.body.UpdateDrawPosition();
        result = new Headlight(lenses.Centre[i], orientation, item.body.DrawPosition, item.body.DrawRotation,
            VehiclePicture.PixelsPerMetre * item.Scale / frame.Geometry.NominalScale, lenses.Visible(i, heading), scatter);
        return result.Intensity > .001f;
    }
}
