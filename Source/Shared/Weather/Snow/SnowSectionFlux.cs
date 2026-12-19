using System;

namespace Vostok.Weather.Snow;

// Two neighbouring control volumes, metres normal to the supporting bed.
// Only the free face drives gravity. HTread records plastic strain; treating
// its curvature as a force can lift a tyre without importing any snow.
internal readonly struct SnowSectionFlux
{
    internal readonly double Mass;
    internal readonly float BackFrom, TreadFrom, BackTo, TreadTo;

    private SnowSectionFlux(double mass, float backFrom, float treadFrom, float backTo, float treadTo)
    {
        Mass = mass;
        BackFrom = backFrom;
        TreadFrom = treadFrom;
        BackTo = backTo;
        TreadTo = treadTo;
    }

    internal static SnowSectionFlux Transfer(float excessHead, float fromArc, float fromInvNormal,
        float toArc, float toInvNormal, float fromBack, float fromTread, float toBack, float toTread,
        float cap, double donorMass, double mobileMass)
    {
        if (!(excessHead > SnowConservativeFlux.ReposeDeadband && donorMass > 0 && mobileMass > 0 && fromBack > 0 &&
              cap > toBack && fromArc > 0 && toArc > 0)) return default;

        // dV removes dV/arc of bed-normal thickness. Limit the step by
        // the summed vertical compliance of BOTH columns so unequal widths
        // and changes of slope cannot invert the gravitational head.
        double mean = .5 * (fromBack + fromTread);
        double volume = mean * fromArc;
        double compliance = (fromBack / mean) * fromInvNormal / fromArc + toInvNormal / toArc;
        double request = Math.Min(.5 * excessHead / compliance, (cap - toBack) * (double)toArc);
        double moved = Math.Min(Math.Min(mobileMass, donorMass), request * donorMass / volume);
        if (!(moved > 1e-10)) return default;

        double share = moved / donorMass;
        float back = (float)(fromBack * (1 - share));
        float tread = (float)(fromTread * (1 - share));
        float rise = (float)(volume * share / toArc);
        if (!(back < fromBack && toBack + rise > toBack)) return default;
        return new SnowSectionFlux(moved, back, tread, MathF.Min(cap, toBack + rise), toTread + rise);
    }
}
