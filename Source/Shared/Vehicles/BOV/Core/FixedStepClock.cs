using System;

namespace Vostok.Vehicles.Core;

internal struct FixedStepClock
{
    internal double Remainder;

    internal void Add(float seconds)
    {
        if (float.IsFinite(seconds) && seconds > 0f) Remainder += seconds;
    }

    internal bool Take(float step)
    {
        if (!(step > 0f) || !float.IsFinite(step) || Remainder < step) return false;
        Remainder -= step;
        return true;
    }

    internal void Reset() => Remainder = 0;
}
