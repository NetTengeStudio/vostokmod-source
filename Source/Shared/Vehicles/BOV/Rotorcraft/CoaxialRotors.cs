using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal struct CoaxialSplit
{
    internal float UpperThrust, LowerThrust, UpperTorque, LowerTorque, UpperConing, LowerConing, DifferentialTilt, Clearance;

    internal readonly float YawMoment => LowerTorque - UpperTorque;
}

internal static class CoaxialRotors
{
    internal const float InducedPowerFactor = 1.15f, ProbeShare = .25f, ScheduleInflow = .02f, MinimumSchedule = .05f;

    internal static float BladeThrust(RotorSpec rotor, float solidity, float pitch, float mu, float lambda)
    {
        float mu2 = mu * mu;
        return MathF.Max(0f, .5f * solidity * rotor.LiftSlope * (pitch * (1f / 3f + .5f * mu2) - .125f * rotor.Twist * mu2 - .5f * lambda));
    }

    internal static float Coning(RotorSpec rotor, float pitch, float mu, float lambda) =>
        rotor.LockNumber * (pitch * .125f * (1f + mu * mu) + rotor.Twist * .1f * (1f + 5f / 6f * mu * mu) - lambda / 6f);

    internal static float YawSchedule(RotorSpec rotor, in RotorFlow flow, float collective, float rotorSpeed, float density, float upperShare, float lowerShare,
        Vector3 omegaBody, float forwardMu, float lateralMu)
    {
        float probe = rotor.DifferentialCollective * ProbeShare;
        float plus = Split(rotor, in flow, collective, probe, rotorSpeed, density, upperShare, lowerShare, omegaBody, forwardMu, lateralMu).YawMoment;
        float minus = Split(rotor, in flow, collective, -probe, rotorSpeed, density, upperShare, lowerShare, omegaBody, forwardMu, lateralMu).YawMoment;
        float sensitivity = (plus - minus) / (2f * probe);
        float reference = MinimumSchedule * density * rotor.Area * rotor.TipSpeed * rotor.TipSpeed * rotor.Radius * .5f * rotor.Solidity * rotor.LiftSlope * ScheduleInflow;
        float schedule = sensitivity / MathF.Sqrt(sensitivity * sensitivity + reference * reference);
        return float.IsFinite(schedule) ? schedule : 1f;
    }

    internal static CoaxialSplit Split(RotorSpec rotor, in RotorFlow flow, float collective, float differential, float rotorSpeed, float density,
        float upperShare, float lowerShare, Vector3 omegaBody, float forwardMu, float lateralMu)
    {
        CoaxialSplit split = default;
        float tipSpeed = rotorSpeed * rotor.Radius;
        float half = .5f * rotor.Solidity;
        float mu = flow.AdvanceRatio, climb = flow.ClimbRatio, induced = MathF.Max(0f, flow.InflowRatio - climb);
        float upperInflow = climb + induced * (1f - rotor.WakeShare * lowerShare), lowerInflow = climb + induced * (1f + rotor.WakeShare * upperShare);
        float upperPitch = collective - differential, lowerPitch = collective + differential;
        float upperThrust = BladeThrust(rotor, half, upperPitch, mu, upperInflow) * upperShare;
        float lowerThrust = BladeThrust(rotor, half, lowerPitch, mu, lowerInflow) * lowerShare;
        float sum = upperThrust + lowerThrust;
        if (sum > 0f)
        {
            split.UpperThrust = flow.Thrust * upperThrust / sum;
            split.LowerThrust = flow.Thrust * lowerThrust / sum;
        }
        if (tipSpeed > 1f)
        {
            float thrustScale = density * rotor.Area * tipSpeed * tipSpeed, torqueScale = thrustScale * rotor.Radius;
            float profile = half * rotor.ProfileDrag * .125f * (1f + 4.65f * mu * mu);
            float upperCoefficient = split.UpperThrust / thrustScale, lowerCoefficient = split.LowerThrust / thrustScale;
            split.UpperTorque = torqueScale * (upperCoefficient * (climb + InducedPowerFactor * (upperInflow - climb)) + profile * upperShare);
            split.LowerTorque = torqueScale * (lowerCoefficient * (climb + InducedPowerFactor * (lowerInflow - climb)) + profile * lowerShare);
            float residual = flow.Torque - split.UpperTorque - split.LowerTorque, shares = upperShare + lowerShare;
            if (float.IsFinite(residual) && shares > 0f)
            {
                split.UpperTorque += residual * upperShare / shares;
                split.LowerTorque += residual * lowerShare / shares;
            }
        }
        split.UpperConing = Coning(rotor, upperPitch, mu, upperInflow);
        split.LowerConing = Coning(rotor, lowerPitch, mu, lowerInflow);
        float speed = MathF.Max(1f, rotorSpeed);
        float meanConing = .5f * (split.UpperConing + split.LowerConing);
        float blowback = 4f / 3f * meanConing / (1f + .5f * (forwardMu * forwardMu + lateralMu * lateralMu));
        float lateral = 2f * (omegaBody.Z / speed + blowback * forwardMu);
        float longitudinal = 2f * (omegaBody.X / speed + blowback * lateralMu);
        split.DifferentialTilt = MathF.Sqrt(lateral * lateral + longitudinal * longitudinal);
        split.Clearance = rotor.Separation + rotor.Radius * (split.UpperConing - split.LowerConing - split.DifferentialTilt);
        return split;
    }
}
