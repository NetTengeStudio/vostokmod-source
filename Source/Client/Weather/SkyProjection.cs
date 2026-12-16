using System;
using Microsoft.Xna.Framework;

namespace Vostok.Weather;

/// <summary>Station coordinates in metres, Y up. Texture coordinates run downwards.</summary>
internal readonly struct SkyProjection
{
    internal readonly Vector4 Bounds;
    internal readonly Vector4 Window;
    internal readonly Vector2 Cross;
    internal readonly float Pitch;

    internal SkyProjection(Matrix camera, float units, int width, int height, int cols, int rows,
        in SkyProjection previous)
    {
        Matrix inverse = Matrix.Invert(Matrix.CreateScale(units, -units, 1f) * camera);
        Vector2 start = new(inverse.M41, inverse.M42);
        Vector2 dx = new(width * inverse.M11, width * inverse.M12);
        Vector2 dy = new(height * inverse.M21, height * inverse.M22);
        Vector2 centre = start + (dx + dy) * .5f;
        Vector2 extent = new(MathF.Abs(dx.X) + MathF.Abs(dy.X), MathF.Abs(dx.Y) + MathF.Abs(dy.Y));
        if (!float.IsFinite(centre.X + centre.Y + extent.X + extent.Y))
            throw new ArgumentException("Invalid sky camera", nameof(camera));

        // Binary pitches keep the same wall in the same texel even after a large pan.
        // Leave room for near emitters and snap to whole GI cells (2 distance cells).
        float required = MathF.Max((extent.X + 6.25f) / (cols - 4), (extent.Y + 6.25f) / (rows - 4));
        float pitch = cols >= 384 ? .0625f : .125f;
        while (pitch < required) pitch *= 2f;
        if (previous.Pitch == pitch * 2f && required > pitch * .96f) pitch = previous.Pitch;
        Pitch = pitch;

        float sx = cols * pitch, sy = rows * pitch;
        float snap = pitch * 2f;
        float x = MathF.Round((centre.X - sx * .5f) / snap) * snap;
        float y = MathF.Round((centre.Y - sy * .5f) / snap) * snap;
        Vector4 old = previous.Bounds;
        // A dead zone avoids rebuilding JFA and sky transport for ordinary camera tracking.
        if (old.Z == sx && old.W == sy &&
            MathF.Abs(centre.X - old.X - sx * .5f) + extent.X * .5f + 3f <= sx * .5f &&
            MathF.Abs(centre.Y - old.Y - sy * .5f) + extent.Y * .5f + 3f <= sy * .5f)
        {
            x = old.X;
            y = old.Y;
        }
        Bounds = new Vector4(x, y, sx, sy);
        Window = new Vector4(dx.X / sx, -dy.Y / sy, (start.X - x) / sx, (y + sy - start.Y) / sy);
        Cross = new Vector2(dy.X / sx, -dx.Y / sy);
    }
}
