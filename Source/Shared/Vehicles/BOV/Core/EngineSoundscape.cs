using System;

namespace Vostok.Vehicles.Core;

internal readonly struct EngineRpmBand
{
    internal readonly float Rpm, LogRpm, Gain;
    internal EngineRpmBand(float rpm, float gain)
    { Rpm = rpm; LogRpm = MathF.Log(rpm); Gain = gain; }
}

internal readonly struct EngineBlend
{
    internal readonly int First, Second;
    internal readonly float FirstGain, SecondGain, Tonal, Texture;
    internal EngineBlend(int first, int second, float firstGain, float secondGain, float tonal, float texture)
    { First = first; Second = second; FirstGain = firstGain; SecondGain = secondGain; Tonal = tonal; Texture = texture; }

    internal float Gain(int band) => band == First ? FirstGain : band == Second ? SecondGain : 0;
}

internal static class EngineSoundscape
{
    internal static EngineBlend Evaluate(ReadOnlySpan<EngineRpmBand> bands, float rpm, float fuelRack, float shaftLoad, float integrity)
    {
        if (bands.IsEmpty || !(rpm > 0)) return default;
        int first = 0;
        while (first + 1 < bands.Length && bands[first + 1].Rpm <= rpm) first++;
        int second = Math.Min(first + 1, bands.Length - 1);
        float fraction = first == second ? 0 : Math.Clamp((MathF.Log(rpm) - bands[first].LogRpm) / (bands[second].LogRpm - bands[first].LogRpm), 0, 1);
        float turning = Math.Clamp(rpm / bands[0].Rpm, 0, 1);
        float firing = MathF.Sqrt(Math.Clamp(fuelRack * integrity, 0, 1));
        float structure = MathF.Sqrt(Math.Clamp(MathF.Abs(shaftLoad), 0, 1));
        return new EngineBlend(first, second, MathF.Sqrt(1 - fraction) * turning, MathF.Sqrt(fraction) * turning,
            .35f + .65f * firing, .5f + .5f * structure);
    }
}
