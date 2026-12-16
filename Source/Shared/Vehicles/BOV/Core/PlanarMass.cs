using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal struct PlanarMass
{
    private double mass, firstX, firstY, originInertia;

    internal PlanarMass(float mass, Vector2 center, float originInertia)
    { this.mass = mass; firstX = mass * (double)center.X; firstY = mass * (double)center.Y; this.originInertia = originInertia; }

    internal void Add(float kilograms, Vector2 point, float centroidalInertia = 0)
    {
        if (!float.IsFinite(kilograms) || !float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(centroidalInertia))
            throw new ArgumentException("Nonfinite payload mass properties.");
        mass += kilograms; firstX += kilograms * (double)point.X; firstY += kilograms * (double)point.Y;
        originInertia += kilograms * ((double)point.X * point.X + (double)point.Y * point.Y) + centroidalInertia;
    }

    internal readonly bool Resolve(out float kilograms, out Vector2 center, out float inertia)
    {
        kilograms = (float)mass; center = new Vector2((float)(firstX / mass), (float)(firstY / mass)); inertia = (float)originInertia;
        return kilograms > 0 && float.IsFinite(kilograms) && float.IsFinite(center.X) && float.IsFinite(center.Y) &&
            float.IsFinite(inertia) && inertia > kilograms * center.LengthSquared();
    }
}
