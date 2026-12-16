using System;

namespace Vostok.Vehicles.Core;

internal struct DetectionTrack
{
    private double began;
    private uint frame;
    private bool initialized;
    internal bool Engaged;
    internal float Observe(double age, uint observationFrame)
    {
        if (!initialized || unchecked(observationFrame - frame) > 1)
        { began = age; Engaged = false; initialized = true; }
        frame = observationFrame;
        return (float)Math.Max(0, age - began);
    }
}
