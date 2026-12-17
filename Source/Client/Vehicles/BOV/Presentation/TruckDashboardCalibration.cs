using System;

namespace Vostok.Vehicles;

// The dashboard is a read-only instrument, not a second simulation. A missing
// sample has no hand; parked 0 rpm and an empty tank are valid measurements.
internal struct Truck4310Signals
{
    internal float? Speed, Rpm, Fuel, Temperature;
    internal sbyte? Gear;
    internal bool Brake, Engine, Fire, Stale;

    internal static Truck4310Signals Create(float bodySpeedKmh, bool hasDrive, float rpm, sbyte gear, bool brake,
        bool hasFuel, float fraction, float? engineC, bool engineFault, bool fire, bool remoteMiss)
    {
        return new Truck4310Signals
        {
            Speed = float.IsFinite(bodySpeedKmh) ? MathF.Abs(bodySpeedKmh) : null,
            Rpm = hasDrive && float.IsFinite(rpm) && rpm >= 0f ? rpm : null,
            Gear = hasDrive ? gear : null,
            Brake = hasDrive && brake,
            Fuel = hasFuel && float.IsFinite(fraction) && fraction >= 0f && fraction <= 1f ? fraction : null,
            Temperature = engineC.HasValue && float.IsFinite(engineC.Value) ? engineC : null,
            Engine = engineFault,
            Fire = fire,
            Stale = remoteMiss
        };
    }

    // Thresholds apply to the unfiltered measurement, not to the damped hand.
    internal readonly bool LowFuel => Fuel is >= 0f and <= .125f;
    internal readonly bool Hot => Temperature is > 98f && float.IsFinite(Temperature.Value);
}

// All angles are clockwise from +X in screen space. Both large original gauges
// compress the first interval; these are digitised dial marks, not a bench
// calibration of a production instrument.
internal static class TruckDashboardCalibration
{
    internal const int Width = 1280, Height = 496;
    internal const float SmallPivot = 24f, SmallMask = 13f, SmallTip = 45.4f;
    internal const float SpeedX = 540f, RpmX = 736f, MainY = 182f;
    internal const float FuelX = 449f, FuelY = 344f, TemperatureX = 920f, TemperatureY = 251f;
    internal const float LensOffset = 16f, LensY = -32f;
    internal const float Radians = MathF.PI / 180f;

    internal static float Speed(float kmh) => kmh <= 20f
        ? 151f + MathF.Max(0f, kmh) * 1.35f
        : 178f + (MathF.Min(kmh, 120f) - 20f) * 2.3f;

    internal static float Rpm(float rpm) => rpm <= 500f
        ? 162.5f + MathF.Max(0f, rpm) * .035f
        : 180f + (MathF.Min(rpm, 4000f) - 500f) * .06f;

    internal static float Fuel(float fraction) => 229f + 82f * Math.Clamp(fraction, 0f, 1f);
    internal static float Temperature(float celsius) => Fuel((celsius - 40f) / 80f);

    internal static float Night(bool active, float solarAltitudeRadians) =>
        active && float.IsFinite(solarAltitudeRadians)
            ? 1f - Math.Clamp((solarAltitudeRadians / Radians + 4f) / 14f, 0f, 1f) : 0f;

    internal static float CaptionScale(int width) => Math.Clamp(width / 800f, .67f, 1.5f);
    internal static int CaptionHeight(int width) => (int)MathF.Ceiling(25f * CaptionScale(width)) + 2;

    internal static (int X, int Y, int Width, int Height) Dock(int width, int height, float scale, int inventoryTop)
    {
        if (width <= 0 || height <= 0 || !float.IsFinite(scale) || scale <= 0f) return default;
        int bottom = inventoryTop > 0 && inventoryTop < height ? inventoryTop - 8 : height - 12;
        if (bottom < 1) return default;
        float cap = MathF.Min(width * .86f, MathF.Min(bottom, height * .30f) * Width / Height);
        int w = (int)MathF.Floor(MathF.Min(800f * Math.Clamp(scale, .65f, 2f), cap));
        int h = (int)MathF.Round(w * (Height / (float)Width));
        int y = bottom - h - CaptionHeight(w);
        return w > 0 && h > 0 && y >= 0 ? ((width - w) / 2, y, w, h) : default;
    }

    internal static (int X, int Y, int Width, int Height) Source(int width) => width switch
    {
        < 590 => (1280, 298, 512, 198),
        < 898 => (1280, 0, 768, 298),
        _ => (0, 0, Width, Height)
    };
}

// Exact solution of a critically damped needle for a held input over dt.
// A new owner, a missing sample or a long gap re-seeds from the real sensor
// rather than sweeping from a made-up zero or the last vehicle's reading.
internal struct Truck4310Motion
{
    private struct Axis
    {
        private float value, velocity;
        private bool valid;

        internal float? Read(float? target, float dt, float omega)
        {
            if (!target.HasValue || !float.IsFinite(target.Value)) { this = default; return null; }
            float next = target.Value;
            if (!valid || dt < 0f || dt > .3f || !float.IsFinite(dt))
            {
                value = next; velocity = 0f; valid = true;
            }
            else if (dt > 0f)
            {
                float error = value - next, drift = velocity + error * omega;
                float decay = MathF.Exp(-omega * dt);
                value = next + (error + drift * dt) * decay;
                velocity = (velocity - omega * drift * dt) * decay;
            }
            return value;
        }
    }

    private Axis speed, rpm, fuel, temperature;
    private double last;

    internal Truck4310Signals Sample(in Truck4310Signals raw, double now)
    {
        float dt = (float)(now - last);
        last = now;
        Truck4310Signals shown = raw;
        shown.Speed = speed.Read(raw.Speed, dt, 24f);
        shown.Rpm = rpm.Read(raw.Rpm, dt, 28f);
        shown.Fuel = fuel.Read(raw.Fuel, dt, 7f);
        shown.Temperature = temperature.Read(raw.Temperature, dt, 9f);
        return shown;
    }
}
