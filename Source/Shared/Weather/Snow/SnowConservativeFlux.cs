using System;

namespace Vostok.Weather.Snow;

/// <summary>Local volume and force-independent geometry limits, in metres along the support.</summary>
internal static class SnowConservativeFlux
{
    // Physical height tolerance; greater than rounding two legacy wire samples.
    internal const float ReposeDeadband = .0006f;

    // Integral of the unit-area compact mound 2 sin²(πu), u in [0,1].
    // Integrate over the receiver's actual cell, not a representative sample.
    private static double MoundIntegral(double u)
    {
        if (u <= 0) return 0;
        if (u >= 1) return 1;
        return u - Math.Sin(2 * Math.PI * u) / (2 * Math.PI);
    }

    internal static double MoundShare(double left, double right, double span) =>
        MoundIntegral(right / span) - MoundIntegral(left / span);

    internal static float ShoulderCap(float bed, float normalY,
        float neighbourTop, float spanX, float repose) =>
        (neighbourTop + spanX * repose - bed) * normalY;
}
