using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal readonly struct VehicleDoorFrame(Vector2 origin, float rotation, float direction)
{
    internal readonly Vector2 Origin = origin;
    internal readonly float Rotation = rotation, Direction = direction < 0 ? -1f : 1f;
    internal bool Valid => float.IsFinite(Origin.X) && float.IsFinite(Origin.Y) && float.IsFinite(Rotation) && MathF.Abs(MathHelper.WrapAngle(Rotation)) < MathF.PI * .25f;
    internal Matrix Transform(float scale) => Matrix.CreateScale(Direction * scale, scale, 1) * Matrix.CreateRotationZ(Rotation) *
        Matrix.CreateTranslation(Origin.X, Origin.Y, 0);
    internal Matrix RelativeTo(in VehicleDoorFrame current, float scale) => Transform(scale) * Matrix.Invert(current.Transform(scale));
    internal float GroundSlope => -Direction * MathF.Tan(Rotation);
    internal static bool TryProjectedPlane(Vector2 origin, Vector3 forward, Vector3 up, float units, out Matrix transform)
    {
        transform = Matrix.Identity;
        Vector3 x = -forward * units, y = up * units;
        float determinant = x.X * y.Y - x.Y * y.X;
        if (!(units > 0) || !float.IsFinite(units) || !float.IsFinite(origin.X) || !float.IsFinite(origin.Y) ||
            !float.IsFinite(determinant) || MathF.Abs(determinant) < units * units * .0001f) return false;
        transform.M11 = x.X; transform.M12 = x.Y;
        transform.M21 = y.X; transform.M22 = y.Y;
        transform.M41 = origin.X; transform.M42 = origin.Y;
        return true;
    }
}
