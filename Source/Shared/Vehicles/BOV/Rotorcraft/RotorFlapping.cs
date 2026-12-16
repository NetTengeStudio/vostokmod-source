using System;

namespace Vostok.Vehicles.Rotorcraft;

internal static class RotorFlapping
{
    internal static float Advance(float angle, float forcing, float stiffness, float seconds, float dt, float stop)
    {
        double value = Math.Clamp(angle, -stop, stop), derivative = forcing - stiffness * value;
        if (derivative == 0 || dt <= 0) return (float)value;
        double duration = dt / (double)seconds, limit = derivative > 0 ? stop : -stop;
        double travel = (limit - value) / derivative;
        if (travel <= 0) return (float)limit;
        if (stiffness < 0 && duration >= Math.Log(1 - stiffness * travel) / -stiffness) return (float)limit;
        double exponent = -stiffness * duration;
        double response = Math.Abs(exponent) < .001
            ? duration * (1 + exponent * (.5 + exponent * (1d / 6 + exponent / 24)))
            : (Math.Exp(exponent) - 1) / -stiffness;
        return (float)Math.Clamp(value + derivative * response, -stop, stop);
    }
}
