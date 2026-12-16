using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

[Flags]
internal enum TruckWarnings : byte { None = 0, Brake = 1, Fuel = 2, Hot = 4, Engine = 8, Fire = 16, Stale = 32 }

internal struct TruckDashboardState
{
    internal float Speed, Rpm, Fuel, Temperature, Reveal, GearMotion, Warning;
    internal sbyte Gear;
    internal TruckWarnings Warnings;
    internal bool Driver, Russian;
}

internal static class TruckDashboard
{
    internal const float Width = 1040f, Height = 224f;
    internal const float SpeedX = 209f, RpmX = 414f, MainY = 112f, MainRadius = 85f;
    internal const float FuelX = 612f, TemperatureX = 755f, SmallY = 105f, SmallRadius = 53f;
    internal const float SpeedMaximum = 100f, RpmMaximum = 3000f, RpmDanger = 2800f, TemperatureMinimum = 40f, TemperatureMaximum = 120f;
    internal const float HotTemperature = 105f, FuelReserve = .1f;
    internal const float StartAngle = 2.35619449f, SweepAngle = 4.71238898f;
    internal const float GearX = 36f, GearY = 74f, DigitWidth = 25f, DigitHeight = 44f, SegmentThickness = 5f, DigitPitch = 33f;
    internal const float LampX = 886f, LampStepX = 68f, LampY = 52f, LampStepY = 60f, LampSize = 50f;
    internal const float NeedleCellWidth = 192f, NeedleCellHeight = 24f, NeedlePivot = 36f, NeedleShadowY = 32f;
    internal const float HubX = 200f, HubSize = 40f, LampCell = 128f, LampSheetY = 64f;
    private const float NeedleScale = .5f, ShadowShift = 2.2f;
    private static readonly Color Lit = new(255, 176, 62), Ghost = new(255, 176, 62, 20);
    private static readonly byte[] Segments = [0x3F, 0x06, 0x5B, 0x4F, 0x66, 0x6D, 0x7D, 0x07, 0x7F, 0x6F];
    private const byte SegmentN = 0x54, SegmentR = 0x50;
    private static readonly Color PassengerInk = new(228, 226, 204);

    internal static Rectangle Layout(int width, int height, float guiScale, int inventoryTop, bool driver)
    {
        if (width <= 0 || height <= 0 || !float.IsFinite(guiScale)) return Rectangle.Empty;
        float unit = MathF.Min(Math.Clamp(guiScale, .6f, 2f), MathF.Min(width * .88f / Width, height * .215f / Height));
        int panelHeight = (int)MathF.Round((driver ? Height : 32f) * unit);
        int bottom = inventoryTop > height / 2 && inventoryTop < height ? inventoryTop - 8 : height - 12;
        int panelWidth = (int)MathF.Round((driver ? Width : 440f) * unit);
        return new Rectangle((width - panelWidth) / 2, Math.Max(0, bottom - panelHeight), panelWidth, panelHeight);
    }

    internal static float NeedleAngle(float fraction) => StartAngle + SweepAngle * Math.Clamp(fraction, 0f, 1f);

    internal static void Draw(SpriteBatch batch, Texture2D panel, Texture2D parts, Texture2D white, IVehicleDisplayFont font,
        Rectangle dock, in TruckDashboardState state)
    {
        if (dock.Width <= 0 || dock.Height <= 0) return;
        float u = dock.Width / (state.Driver ? Width : 440f);
        float reveal = Math.Clamp(state.Reveal, 0f, 1f);
        Vector2 origin = new(dock.X, dock.Y + (1f - reveal) * dock.Height);
        if (!state.Driver)
        {
            batch.Draw(white, new Rectangle(dock.X, (int)origin.Y, dock.Width, dock.Height), new Color(18, 20, 19) * (.92f * reveal));
            font.Draw(batch, state.Russian ? "ПАССАЖИР · К-4310" : "PASSENGER · C-4310", origin + new Vector2(14, 6) * u, PassengerInk * reveal, u * .8f);
            return;
        }
        batch.Draw(panel, origin, null, Color.White * reveal, 0f, Vector2.Zero, new Vector2(Width / panel.Width, Height / panel.Height) * u, SpriteEffects.None, 0f);
        DrawGear(batch, white, origin, u, state.Gear, reveal);
        DrawLamps(batch, parts, origin, u, state.Warnings, state.Warning, reveal);
        Needle(batch, parts, origin + new Vector2(SpeedX, MainY) * u, MainRadius, u, state.Speed / SpeedMaximum, reveal);
        Needle(batch, parts, origin + new Vector2(RpmX, MainY) * u, MainRadius, u, state.Rpm / RpmMaximum, reveal);
        Needle(batch, parts, origin + new Vector2(FuelX, SmallY) * u, SmallRadius, u, state.Fuel, reveal);
        Needle(batch, parts, origin + new Vector2(TemperatureX, SmallY) * u, SmallRadius, u,
            (state.Temperature - TemperatureMinimum) / (TemperatureMaximum - TemperatureMinimum), reveal);
    }

    internal static byte GearSegments(int gear, int digit)
    {
        if (gear < 0) return digit == 0 ? (byte)0 : SegmentR;
        if (gear == 0) return digit == 0 ? (byte)0 : SegmentN;
        int tens = gear / 10;
        if (digit == 0) return tens == 0 ? (byte)0 : Segments[tens % 10];
        return Segments[gear % 10];
    }

    private static void DrawGear(SpriteBatch batch, Texture2D white, Vector2 origin, float u, int gear, float reveal)
    {
        for (int digit = 0; digit < 2; digit++)
        {
            byte mask = GearSegments(gear, digit);
            Vector2 at = origin + new Vector2(GearX + digit * DigitPitch, GearY) * u;
            for (int segment = 0; segment < 7; segment++)
            {
                Rectangle rect = SegmentRect(at, u, segment);
                bool on = (mask >> segment & 1) != 0;
                batch.Draw(white, rect, (on ? Lit : Ghost) * reveal);
            }
        }
    }

    private static Rectangle SegmentRect(Vector2 at, float u, int segment)
    {
        float w = DigitWidth, h = DigitHeight, t = SegmentThickness, g = .8f, mid = (h - t) * .5f;
        (float x, float y, float sw, float sh) = segment switch
        {
            0 => (t + g, 0f, w - 2 * t - 2 * g, t),
            1 => (w - t, t + g, t, mid - t - 2 * g + t * .5f),
            2 => (w - t, mid + t + g - t * .5f, t, mid - t - 2 * g + t * .5f),
            3 => (t + g, h - t, w - 2 * t - 2 * g, t),
            4 => (0f, mid + t + g - t * .5f, t, mid - t - 2 * g + t * .5f),
            5 => (0f, t + g, t, mid - t - 2 * g + t * .5f),
            _ => (t + g, mid, w - 2 * t - 2 * g, t)
        };
        int left = (int)MathF.Round(at.X + x * u), top = (int)MathF.Round(at.Y + y * u);
        return new Rectangle(left, top, Math.Max(1, (int)MathF.Round(at.X + (x + sw) * u) - left), Math.Max(1, (int)MathF.Round(at.Y + (y + sh) * u) - top));
    }

    private static void DrawLamps(SpriteBatch batch, Texture2D parts, Vector2 origin, float u, TruckWarnings warnings, float pulse, float reveal)
    {
        float light = .82f + .18f * Math.Clamp(pulse, 0f, 1f);
        float cell = LampCell * .5f * u;
        for (int i = 0; i < 6; i++)
        {
            if (((byte)warnings & (1 << i)) == 0) continue;
            Vector2 centre = origin + new Vector2(LampX + (i & 1) * LampStepX, LampY + (i >> 1) * LampStepY) * u;
            Rectangle target = new((int)MathF.Round(centre.X - cell * .5f), (int)MathF.Round(centre.Y - cell * .5f), (int)MathF.Round(cell), (int)MathF.Round(cell));
            batch.Draw(parts, target, new Rectangle((int)(i * LampCell), (int)LampSheetY, (int)LampCell, (int)LampCell), Color.White * (light * reveal));
        }
    }

    private static void Needle(SpriteBatch batch, Texture2D parts, Vector2 centre, float radius, float u, float fraction, float opacity)
    {
        float angle = NeedleAngle(fraction), scale = u * NeedleScale * radius / MainRadius;
        Vector2 pivot = new(NeedlePivot, NeedleCellHeight * .5f);
        Vector2 shadow = new Vector2(ShadowShift, ShadowShift * 1.35f) * (u * radius / MainRadius);
        batch.Draw(parts, centre + shadow, new Rectangle(0, (int)NeedleShadowY, (int)NeedleCellWidth, (int)NeedleCellHeight), Color.White * (.55f * opacity), angle, pivot, scale, SpriteEffects.None, 0f);
        batch.Draw(parts, centre, new Rectangle(0, 0, (int)NeedleCellWidth, (int)NeedleCellHeight), Color.White * opacity, angle, pivot, scale, SpriteEffects.None, 0f);
        batch.Draw(parts, centre, new Rectangle((int)HubX, 0, (int)HubSize, (int)HubSize), Color.White * opacity, 0f, new Vector2(HubSize * .5f), scale, SpriteEffects.None, 0f);
    }
}
