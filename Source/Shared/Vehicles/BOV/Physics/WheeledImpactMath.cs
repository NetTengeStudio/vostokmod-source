using System;

namespace Vostok.Vehicles.Physics;

internal static class WheeledImpactMath
{
    internal static float EnergyShare(float ownInverseMass, float peerInverseMass) =>
        ownInverseMass > 0 && float.IsFinite(ownInverseMass) && peerInverseMass >= 0 && float.IsFinite(peerInverseMass)
            ? (float)(ownInverseMass / ((double)ownInverseMass + peerInverseMass)) : 0;

    internal static float DissipatedEnergy(float impulse, float closingSpeed, float safeSpeed)
    {
        if (!float.IsFinite(impulse) || !float.IsFinite(closingSpeed) || !float.IsFinite(safeSpeed) ||
            !(impulse > 0) || !(safeSpeed >= 0) || closingSpeed <= safeSpeed) return 0;
        double speed = closingSpeed;
        double energy = .5 * impulse * (speed - (double)safeSpeed * safeSpeed / speed);
        return (float)Math.Min(energy, float.MaxValue);
    }
}
