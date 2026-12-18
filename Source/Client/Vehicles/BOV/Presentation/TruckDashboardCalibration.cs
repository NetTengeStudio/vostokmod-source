using System;

namespace Vostok.Vehicles;

// The dashboard is a read-only instrument, not a second simulation. A missing
// sample has no hand; parked 0 rpm and an empty tank are valid measurements.
internal struct Truck4310Signals
{
    internal float? Speed, Rpm, Fuel, Temperature, OilPressure, AirPressure, BrakeAir1, BrakeAir2, Amps;
    internal sbyte? Gear;
    internal bool Brake, Engine, Fire, Stale;

    internal static Truck4310Signals Create(float bodySpeedKmh, bool hasDrive, float rpm, sbyte gear, bool brake,
        bool hasFuel, float fraction, float? engineC, bool engineFault, bool fire, bool remoteMiss,
        float? oilPressure = null, float? airPressure = null, float? brakeAir1 = null, float? brakeAir2 = null, float? amps = null)
    {
        return new Truck4310Signals
        {
            Speed = float.IsFinite(bodySpeedKmh) ? MathF.Abs(bodySpeedKmh) : null,
            Rpm = hasDrive && float.IsFinite(rpm) && rpm >= 0f ? rpm : null,
            Gear = hasDrive ? gear : null,
            Brake = hasDrive && brake,
            Fuel = hasFuel && float.IsFinite(fraction) && fraction >= 0f && fraction <= 1f ? fraction : null,
            Temperature = engineC.HasValue && float.IsFinite(engineC.Value) ? engineC : null,
            OilPressure = oilPressure.HasValue && float.IsFinite(oilPressure.Value) ? oilPressure : null,
            AirPressure = airPressure.HasValue && float.IsFinite(airPressure.Value) ? airPressure : null,
            BrakeAir1 = brakeAir1.HasValue && float.IsFinite(brakeAir1.Value) ? brakeAir1 : null,
            BrakeAir2 = brakeAir2.HasValue && float.IsFinite(brakeAir2.Value) ? brakeAir2 : null,
            Amps = amps.HasValue && float.IsFinite(amps.Value) ? amps : null,
            Engine = engineFault,
            Fire = fire,
            Stale = remoteMiss
        };
    }

    // Thresholds apply to the unfiltered measurement, not to the damped hand.
    internal readonly bool LowFuel => Fuel is >= 0f and <= .125f;
    internal readonly bool Hot => Temperature is > 98f && float.IsFinite(Temperature.Value);
    internal readonly bool LowOil => OilPressure is >= 0f and < .8f;
}

// All angles are clockwise from +X in screen space. Both large original gauges
// compress the first interval; these are digitised dial marks, not a bench
// calibration of a production instrument.
internal static class TruckDashboardCalibration
{
    internal const int Width = 1280, Height = 496;
    internal const float SideMargin = .23f, VerticalMargin = .115f;
    internal const float SmallPivot = 24f, SmallMask = 13f, SmallTip = 45.4f;
    internal const float SpeedX = 540f, RpmX = 736f, MainY = 182f;
    internal const float LeftAirX = 166f, LeftAirY = 328f, RightAirX = 1101f, TopY = 319f, BottomY = 337f;
    internal const float OilX = 351f, OilY = 251f, FuelX = 449f, FuelY = 344f;
    internal const float AmpX = 819f, AmpY = 344f, TemperatureX = 920f, TemperatureY = 251f;
    internal const float LensOffset = 16f, LensY = -32f;
    internal const float Radians = MathF.PI / 180f;

    internal static float Speed(float kmh) => kmh <= 20f
        ? 152f + MathF.Max(0f, kmh) * 1.3f
        : 178f + (MathF.Min(kmh, 120f) - 20f) * 2.3f;

    internal static float Rpm(float rpm) => rpm <= 500f
        ? 163f + MathF.Max(0f, rpm) * .034f
        : 180f + (MathF.Min(rpm, 4000f) - 500f) * .06f;

    internal static float Fuel(float fraction) => 229.5f + 80f * Math.Clamp(fraction, 0f, 1f);
    internal static float Temperature(float celsius) => Fuel((celsius - 40f) / 80f);
    internal static float Oil(float kgfCm2) => Fuel(kgfCm2 / 10f);
    internal static float Amps(float amperes) => Fuel((amperes + 50f) / 100f);
    internal static float LeftAir(float kgfCm2) => 135f + 45f * Math.Clamp(kgfCm2, 0f, 6f);
    // Opposed semicircles have separate bearings on the two zero marks.
    internal static float BrakeCircuitTop(float kgfCm2) => 180f + 18f * Math.Clamp(kgfCm2, 0f, 10f);
    internal static float BrakeCircuitBottom(float kgfCm2) => 180f - 18f * Math.Clamp(kgfCm2, 0f, 10f);

    internal static float Night(bool active, float solarAltitudeRadians) =>
        active && float.IsFinite(solarAltitudeRadians)
            ? 1f - Math.Clamp((solarAltitudeRadians / Radians + 4f) / 14f, 0f, 1f) : 0f;

    internal static (int X, int Y, int Width, int Height) Dock(int width, int height, float scale, int inventoryTop)
    {
        if (width <= 0 || height <= 0 || !float.IsFinite(scale) || scale <= 0f) return default;
        int bottom = inventoryTop > 0 && inventoryTop < height ? inventoryTop - 8 : height;
        if (bottom < 1) return default;
        float cap = MathF.Min(width * .68f, height * .29f * Width / Height);
        int w = (int)MathF.Floor(MathF.Min(800f * Math.Clamp(scale, .65f, 2f), cap));
        w = Math.Min(w, (int)MathF.Floor(bottom * (Width / (1.24f * Height))));
        int h = (int)MathF.Round(w * (Height / (float)Width));
        int y = bottom - h - (int)MathF.Round(h * VerticalMargin);
        return w > 0 && h > 0 && y >= 0 ? ((width - w) / 2, y, w, h) : default;
    }
}

// Exact step response of y'' + 2*z*w*y' + w²*y = w²*x + r*z*w*x'.
// A change of input adds the corresponding impulse to velocity. The remaining
// homogeneous solution uses the actual sample interval, including low frame rates.
internal struct DashboardSpring
{
    private float position, velocity, previous;
    private bool ready;
    internal readonly bool Ready => ready;

    internal float Step(float target, float dt, float f, float z, float r = 0)
    {
        if (!ready || dt < 0 || dt > .3f || !float.IsFinite(dt))
        {
            ready = true;
            previous = position = target;
            velocity = 0;
            return target;
        }
        float w = 2 * MathF.PI * f, decay = z * w;
        velocity += r * decay * (target - previous);
        previous = target;
        float error = position - target;
        float wd = w * MathF.Sqrt(MathF.Max(0, 1 - z * z));
        float a = MathF.Exp(-decay * dt);
        float b = a * (wd < .001f ? dt : MathF.Sin(wd * dt) / wd);
        float c = a * MathF.Cos(wd * dt);
        position = target + c * error + b * (velocity + decay * error);
        velocity = c * velocity - b * (decay * velocity + w * w * error);
        return position;
    }

    internal float? Read(float? input, float dt, float f, float z, float r)
    {
        if (input is not float value || !float.IsFinite(value)) { this = default; return null; }
        return Step(value, dt, f, z, r);
    }
}

internal static class DashboardFilament
{
    internal static float Step(float heat, bool lit, bool starting, float dt)
    {
        float equilibrium = lit ? (starting ? .78f : 1f) : 0f;
        // 95% of the temperature step in 100 ms, cooling in 180 ms.
        float rate = equilibrium > heat ? 30f : 16.65f;
        return dt > .3f || dt < 0 || !float.IsFinite(dt) ? equilibrium :
            equilibrium + (heat - equilibrium) * MathF.Exp(-rate * dt);
    }
}

internal struct DashboardToggle
{
    private float initial, position, goal, elapsed;
    private bool ready;
    private const float Breakover = .055f;

    internal float Step(bool on, float dt, out bool click)
    {
        click = false;
        float target = on ? 1 : 0;
        if (!ready || !float.IsFinite(dt) || dt < 0 || dt > .3f)
        {
            ready = true;
            elapsed = 1;
            return goal = position = target;
        }
        if (target != goal)
        {
            initial = position;
            goal = target;
            elapsed = 0;
        }
        click = elapsed < Breakover && elapsed + dt >= Breakover;
        elapsed += dt;
        if (elapsed >= .19f) return position = target;
        float delta = goal - initial;
        if (elapsed < Breakover)
        {
            float u = elapsed / Breakover;
            return position = initial + delta * .5f * u * u;
        }
        // Match speed at the cam crest. Underdamped release into the stop.
        float t = elapsed - Breakover;
        float deflection = -.5f * MathF.Cos(57 * t) + (1f / Breakover - 23f) / 57 * MathF.Sin(57 * t);
        return position = Math.Clamp(goal + delta * MathF.Exp(-46 * t) * deflection, -.06f, 1.06f);
    }
}

internal struct Truck4310Motion
{
    private DashboardSpring speed, rpm, fuel, temperature, oil, air, brakeAir1, brakeAir2, amps, tank;
    private double last;
    private float phase;

    internal Truck4310Signals Sample(in Truck4310Signals raw, double now, float slope = 0)
    {
        float dt = (float)(now - last);
        last = now;
        Truck4310Signals shown = raw;
        shown.Speed = speed.Read(raw.Speed, dt, 3.8f, 1, .05f);
        bool spinning = rpm.Ready;
        shown.Rpm = rpm.Read(raw.Rpm, dt, 4.5f, .84f, .14f);
        if (spinning && shown.Rpm is > 500 && dt is > 0 and < .3f)
        {
            phase = (phase + dt * shown.Rpm.Value * (MathF.PI / 60)) % (2 * MathF.PI);
            shown.Rpm += 4.2f * MathF.Sin(phase) + 1.6f * MathF.Sin(phase * 2);
        }
        // A change of inclination excites the float. At rest it returns to the measured fraction.
        float head = MathF.Sin(slope);
        float slosh = head - tank.Step(head, dt, .85f, .38f);
        shown.Fuel = fuel.Read(raw.Fuel, dt, 1.12f, .75f, .03f);
        if (shown.Fuel is float level) shown.Fuel = Math.Clamp(level + slosh * level * (1 - level) * .19f, 0f, 1f);
        shown.Temperature = temperature.Read(raw.Temperature, dt, 1.42f, 1f, 0);
        shown.OilPressure = oil.Read(raw.OilPressure, dt, 2.15f, .91f, .11f);
        shown.AirPressure = air.Read(raw.AirPressure, dt, .94f, 1f, .015f);
        shown.BrakeAir1 = brakeAir1.Read(raw.BrakeAir1, dt, 1.66f, .92f, .09f);
        shown.BrakeAir2 = brakeAir2.Read(raw.BrakeAir2, dt, 1.48f, .94f, .06f);
        shown.Amps = amps.Read(raw.Amps, dt, 3.2f, .68f, .19f);
        return shown;
    }
}
