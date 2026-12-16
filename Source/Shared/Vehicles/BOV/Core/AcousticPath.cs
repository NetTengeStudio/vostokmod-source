using System;

namespace Vostok.Vehicles.Core;

internal readonly struct SoundOrigin
{
    internal static readonly SoundOrigin Open = default;
    internal readonly ushort Vehicle;
    internal readonly float Opening;

    internal SoundOrigin(ushort vehicle, float opening) { Vehicle = vehicle; Opening = Math.Clamp(opening, 0f, 1f); }
    internal bool Inside => Vehicle != 0;
}

internal readonly struct ListenerPlace
{
    internal readonly ushort Vehicle;
    internal readonly float Opening;
    internal readonly float Hearing, Deafness;

    internal ListenerPlace(ushort vehicle, float opening, float hearing, float deafness)
    { Vehicle = vehicle; Opening = Math.Clamp(opening, 0f, 1f); Hearing = Math.Clamp(hearing, 0f, 1f); Deafness = Math.Clamp(deafness, 0f, 1f); }
}

internal static class AcousticPath
{
    internal const float SealedTransmission = .4f, MuffleBelow = .35f;

    internal static float Hull(float opening) => SealedTransmission + (1f - SealedTransmission) * Math.Clamp(opening, 0f, 1f);

    internal static bool RiderMuffles(bool sealedCabin, bool lowPassed, bool listenerInHull, bool soundInHull, bool sameHull, bool engineSays)
    {
        if (sealedCabin || lowPassed) return true;
        if (!listenerInHull || !soundInHull) return listenerInHull != soundInHull;
        return !sameHull && engineSays;
    }

    internal static float Gain(in ListenerPlace listener, in SoundOrigin origin, out bool muffled)
    {
        float gain = 1f;
        muffled = false;
        bool sameCabin = origin.Inside && origin.Vehicle == listener.Vehicle;
        if (origin.Inside && !sameCabin)
        {
            gain *= Hull(origin.Opening);
            muffled |= origin.Opening < MuffleBelow;
        }
        if (listener.Vehicle != 0 && !sameCabin)
        {
            gain *= Hull(listener.Opening);
            muffled |= listener.Opening < MuffleBelow;
        }
        gain *= listener.Hearing;
        muffled |= listener.Deafness > .3f;
        return gain;
    }
}
