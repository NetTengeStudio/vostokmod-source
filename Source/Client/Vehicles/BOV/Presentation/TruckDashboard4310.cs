using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using static Vostok.Vehicles.TruckDashboardCalibration;

namespace Vostok.Vehicles;

// Screen-space instruments only. No drawing into vehicle or world render passes.
internal static class TruckDashboard4310
{
    internal static Rectangle Layout(int width, int height, float scale, int inventoryTop)
    {
        var r = Dock(width, height, scale, inventoryTop);
        return new Rectangle(r.X, r.Y, r.Width, r.Height);
    }

    internal static void Draw(SpriteBatch batch, Texture2D face, Texture2D hands, Rectangle dock,
        in Truck4310Signals signals, float night, float reveal) =>
        Draw(batch, face, hands, dock, in signals, night, reveal, signals.LowFuel, signals.Hot);

    internal static void Draw(SpriteBatch batch, Texture2D face, Texture2D hands, Rectangle dock,
        in Truck4310Signals signals, float night, float reveal, bool lowFuel, bool hot)
    {
        if (dock.Width <= 0 || dock.Height <= 0 || !float.IsFinite(reveal) || reveal <= 0f) return;
        reveal = MathF.Min(1f, reveal);
        night = float.IsFinite(night) ? Math.Clamp(night, 0f, 1f) : 0f;
        var source = Source(dock.Width);
        Rectangle crop = new(source.X, source.Y, source.Width, source.Height);
        // Two prefiltered, uncompressed layers. Correct the first pass opacity
        // for the second source-over composition during a simultaneous fade.
        float dark = night * reveal;
        if (night < 1f) batch.Draw(face, dock, crop, Color.White * ((reveal - dark) / (1f - dark)));
        if (dark > 0f)
        {
            crop.Y += Height;
            batch.Draw(face, dock, crop, Color.White * dark);
        }
        Vector2 origin = new(dock.X, dock.Y);
        Vector2 unit = new(dock.Width / (float)Width, dock.Height / (float)Height);
        Color ink = Color.Lerp(Color.White, new Color(249, 229, 177), night) * reveal;
        int tier = dock.Width > 1050 ? 2 : 1;
        if (signals.Speed is float kmh && float.IsFinite(kmh))
            Main(batch, hands, origin + new Vector2(SpeedX, MainY) * unit, unit, Speed(kmh), ink, reveal, tier);
        if (signals.Rpm is float rpm && float.IsFinite(rpm))
            Main(batch, hands, origin + new Vector2(RpmX, MainY) * unit, unit, Rpm(rpm), ink, reveal, tier);
        if (signals.Fuel is float fuel && float.IsFinite(fuel))
            Small(batch, hands, origin + new Vector2(FuelX, FuelY) * unit, unit, Fuel(fuel), ink, reveal, tier, lowFuel, -LensOffset);
        if (signals.Temperature is float temp && float.IsFinite(temp))
            Small(batch, hands, origin + new Vector2(TemperatureX, TemperatureY) * unit, unit, Temperature(temp), ink, reveal, tier, hot, LensOffset);
    }

    private static Rectangle Part(int tier, int x, int y, int w, int h) =>
        new(x * tier, y * tier + (tier == 1 ? 128 : 0), w * tier, h * tier);

    private static void Main(SpriteBatch batch, Texture2D atlas, Vector2 centre, Vector2 unit, float degrees,
        Color ink, float alpha, int tier)
    {
        float angle = degrees * Radians;
        Vector2 pivot = new(32 * tier, 16 * tier);
        Vector2 scale = unit / tier;
        batch.Draw(atlas, centre + new Vector2(1.3f, 2.15f) * unit, Part(tier, 0, 32, 112, 32),
            Color.White * (.62f * alpha), angle, pivot, scale, SpriteEffects.None, 0f);
        batch.Draw(atlas, centre, Part(tier, 0, 0, 112, 32), ink, angle, pivot, scale, SpriteEffects.None, 0f);
        batch.Draw(atlas, centre, Part(tier, 160, 0, 32, 32), ink, 0f, new Vector2(16 * tier), scale, SpriteEffects.None, 0f);
    }

    private static void Small(SpriteBatch batch, Texture2D atlas, Vector2 centre, Vector2 unit, float degrees,
        Color ink, float alpha, int tier, bool alarm, float lensX)
    {
        float angle = degrees * Radians;
        Vector2 axis = new(MathF.Cos(angle), MathF.Sin(angle));
        // The small indicators rotate about hidden bearings, not the dial centre.
        // Cut the exposed length analytically at the horizontal mask: no scissors,
        // render-target switches or sprites protruding through the lower apron.
        float hidden = (SmallMask - SmallPivot) / axis.Y;
        Vector2 at = centre + new Vector2(hidden * axis.X, SmallMask) * unit;
        Vector2 scale = new Vector2((SmallTip - hidden) / 35f, 1f) * unit / tier;
        Vector2 pivot = new(8 * tier, 16 * tier);
        batch.Draw(atlas, at + new Vector2(.98f * unit.X, 0f), Part(tier, 112, 32, 48, 32),
            Color.White * (.54f * alpha), angle, pivot, scale, SpriteEffects.None, 0f);
        batch.Draw(atlas, at, Part(tier, 112, 0, 48, 32), ink, angle, pivot, scale, SpriteEffects.None, 0f);
        if (alarm)
            batch.Draw(atlas, centre + new Vector2(lensX, LensY) * unit, Part(tier, 192, 0, 32, 32),
                Color.White * alpha, 0f, new Vector2(16 * tier), unit / tier, SpriteEffects.None, 0f);
    }
}
