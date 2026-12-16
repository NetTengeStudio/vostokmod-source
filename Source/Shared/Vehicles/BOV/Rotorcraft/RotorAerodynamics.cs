using System;
using System.Runtime.CompilerServices;

namespace Vostok.Vehicles.Rotorcraft;

internal struct RotorFlow
{
    internal float Thrust, Power, Torque, ThrustCoefficient, InflowRatio, InducedVelocity, AdvanceRatio;
    internal float GroundEffect, VortexRing, TipMach, StallFraction, HoverInduced, ProfilePower, ClimbRatio;
    internal float TransverseFlow;
}

internal static class RotorAerodynamics
{
    internal const float SoundSpeed = 340.3f;
    private const int NewtonIterations = 6;
    private const float AdvancingShare = .4f, ProutyDivergence = 12.5f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float TipLossFactor(RotorSpec rotor, float thrustCoefficient)
    {
        float ct = MathF.Max(0f, thrustCoefficient);
        return Math.Clamp(1f - MathF.Sqrt(2f * ct) / MathF.Max(2, rotor.Blades), .88f, .99f);
    }

    private static float ProfilePower(RotorSpec rotor, float tipSpeed, float mu, float density, float tipMach, float stall)
    {
        float divergence = MathF.Max(0f, tipMach - rotor.DragDivergenceMach);
        float drag = rotor.ProfileDrag * (1f + 3f * stall * stall) + AdvancingShare * ProutyDivergence * divergence * divergence * divergence;
        return density * rotor.Area * tipSpeed * tipSpeed * tipSpeed * rotor.Solidity * drag * .125f * (1f + 4.65f * mu * mu);
    }

    internal static RotorFlow Coast(RotorSpec rotor, float omega, float inPlaneSpeed, float density)
    {
        float tipSpeed = omega * rotor.Radius;
        if (!(tipSpeed > 1f) || !(density > 0f)) return default;
        float mu = MathF.Abs(inPlaneSpeed) / tipSpeed, mach = (tipSpeed + MathF.Abs(inPlaneSpeed)) / SoundSpeed;
        float power = ProfilePower(rotor, tipSpeed, mu, density, mach, 0f);
        return new RotorFlow { Power = power, ProfilePower = power, Torque = power / omega, AdvanceRatio = mu, TipMach = mach };
    }

    internal static float BladeElementThrust(RotorSpec rotor, float collective, float mu, float lambda)
    {
        float mu2 = mu * mu;
        float raw = .5f * rotor.Solidity * rotor.LiftSlope * (collective * (1f / 3f + .5f * mu2) - .125f * rotor.Twist * mu2 - .5f * lambda);
        if (!(raw > 0f)) return raw;
        float b = TipLossFactor(rotor, raw);
        float b2 = b * b;
        return .5f * rotor.Solidity * rotor.LiftSlope * (collective * (b2 * b / 3f + .5f * b * mu2) - .125f * b2 * b2 * rotor.Twist * mu2 - .5f * b2 * lambda);
    }

    internal static float CollectiveForThrust(RotorSpec rotor, float thrust, float tipSpeed, float density, float mu, float lambda)
    {
        if (!(tipSpeed > 1f) || !(density > 0f)) return rotor.CollectiveMinimum;
        float coefficient = MathF.Max(0f, thrust) / (density * rotor.Area * tipSpeed * tipSpeed);
        float mu2 = mu * mu;
        float stallLimit = rotor.Solidity * rotor.StallLoading * MathF.Max(.35f, 1f - 1.4f * mu2);
        if (coefficient > stallLimit) coefficient = stallLimit + 4f * (coefficient - stallLimit);
        float b = TipLossFactor(rotor, coefficient);
        float b2 = b * b;
        return (2f * coefficient / (rotor.Solidity * rotor.LiftSlope) + .125f * b2 * b2 * rotor.Twist * mu2 + .5f * b2 * lambda) / (b2 * b / 3f + .5f * b * mu2);
    }

    internal static float GroundEffectFactor(float heightOverRadius, float forwardOverInduced)
    {
        if (!(heightOverRadius > 0f) || heightOverRadius > 4f) return 1f;
        float ratio = 1f / (4f * MathF.Max(.3f, heightOverRadius));
        float speed = forwardOverInduced * forwardOverInduced;
        return 1f - ratio * ratio / (1f + speed);
    }

    internal static float VortexRingInduced(float descentOverHover)
    {
        // C1-smooth universal inflow across normal descent, Johnson empirical VRS, and windmill-brake autorotation.
        float x = Math.Clamp(descentOverHover, -3.5f, 0f);
        float descent = -x;
        float momentum = .5f * (descent + MathF.Sqrt(descent * descent + 4f));
        float xc = Math.Clamp(x, -2f, 0f);
        float xc2 = xc * xc;
        float empirical = 1f - 1.125f * xc - 1.372f * xc2 - 1.718f * xc2 * xc - .655f * xc2 * xc2;
        if (descent >= 2f)
        {
            // Windmill brake momentum solution: v_i / v_h = 0.5 * (descent - sqrt(descent^2 - 4))
            float windmill = .5f * (descent - MathF.Sqrt(MathF.Max(0f, descent * descent - 4f)));
            float wbBlend = Smooth((descent - 1.75f) / .65f);
            return empirical + (windmill - empirical) * wbBlend;
        }
        float vrsIn = Smooth((descent - .15f) / .25f);
        float vrsVal = momentum + (empirical - momentum) * vrsIn;
        if (descent > 1.75f)
        {
            float windmillEdge = 1f; // limit of windmill brake as descent -> 2+
            float wbBlend = Smooth((descent - 1.75f) / .65f);
            vrsVal += (windmillEdge - vrsVal) * wbBlend;
        }
        return vrsVal;
    }

    internal const float VortexRingCentre = .95f, VortexRingHalfWidth = .65f, VortexRingOnset = VortexRingCentre - VortexRingHalfWidth;

    internal static float SustainableDescent(float inducedFactor, float spareOverIdeal)
    {
        if (!(spareOverIdeal > 0f) || !(inducedFactor > 0f)) return 0f;
        const int Steps = 64;
        float previous = 0f;
        for (int i = 1; i <= Steps; i++)
        {
            float descent = VortexRingOnset * i / Steps;
            if (inducedFactor * (VortexRingInduced(-descent) - 1f) - descent > spareOverIdeal) return previous;
            previous = descent;
        }
        return previous;
    }

    internal static float VortexRingSeverity(float descentOverHover, float forwardOverHover)
    {
        float axial = 1f - MathF.Abs(descentOverHover + VortexRingCentre) / VortexRingHalfWidth;
        if (axial <= 0f) return 0f;
        float lateral = Smooth(1f - (forwardOverHover - .25f) / .55f);
        return axial * lateral;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    internal static void Solve(RotorSpec rotor, float collective, float omega, float inPlaneSpeed, float normalSpeed, float density,
        float heightAboveGround, float dt, ref float inducedState, out RotorFlow flow, float icing = 0f)
    {
        flow = default;
        float tipSpeed = omega * rotor.Radius;
        if (!(tipSpeed > 1f) || !(density > 0f))
        {
            inducedState *= MathF.Exp(-dt * 4f);
            flow.InducedVelocity = inducedState;
            return;
        }
        float mu = MathF.Abs(inPlaneSpeed) / tipSpeed;
        float lambdaClimb = normalSpeed / tipSpeed;
        float ge = 1f;
        float free = MathF.Max(.001f, inducedState / tipSpeed);
        float thrustCoefficient = 0f;
        for (int i = 0; i < NewtonIterations; i++)
        {
            float lambda = lambdaClimb + free;
            float root = MathF.Sqrt(mu * mu + lambda * lambda) + 1e-5f;
            thrustCoefficient = MathF.Max(0f, BladeElementThrust(rotor, collective, mu, lambdaClimb + ge * free));
            float hoverRatio = MathF.Sqrt(MathF.Max(1e-6f, thrustCoefficient * .5f));
            ge = GroundEffectFactor(heightAboveGround / rotor.Radius, mu / MathF.Max(.005f, hoverRatio));
            float residual = free - thrustCoefficient / (2f * root);
            float b = TipLossFactor(rotor, thrustCoefficient);
            float derivativeThrust = -.25f * b * b * rotor.Solidity * rotor.LiftSlope * ge;
            float derivative = 1f - (derivativeThrust / (2f * root) - thrustCoefficient * lambda / (2f * root * root * root));
            float next = free - residual / (MathF.Abs(derivative) > 1e-4f ? derivative : 1f);
            free = Math.Clamp(next, .0005f, .5f);
        }
        float lambdaInduced = ge * free;
        float hoverInduced = tipSpeed * MathF.Sqrt(MathF.Max(1e-6f, thrustCoefficient * .5f));
        float descentRatio = normalSpeed / MathF.Max(.5f, hoverInduced);
        float forwardRatio = MathF.Abs(inPlaneSpeed) / MathF.Max(.5f, hoverInduced);
        float vortex = 0f;
        if (descentRatio < 0f)
        {
            float axialShare = Smooth(1f - (forwardRatio - .4f) / .65f);
            float empirical = VortexRingInduced(descentRatio) * hoverInduced * ge / tipSpeed;
            lambdaInduced += (empirical - lambdaInduced) * axialShare;
            vortex = VortexRingSeverity(descentRatio, forwardRatio);
        }
        // Effective Translational Lift (ETL) transverse flow cue peaks around forwardRatio ~ 1.0..1.7
        float etlEnvelope = Smooth((forwardRatio - .45f) / .75f) * (1f - Smooth((forwardRatio - 1.65f) / 1.15f));
        float lagSeconds = .849f / (4f * MathF.Max(.02f, lambdaInduced + MathF.Max(0f, lambdaClimb) + .5f * mu) * omega);
        float target = lambdaInduced * tipSpeed;
        inducedState += (target - inducedState) * (1f - MathF.Exp(-dt / MathF.Max(.02f, lagSeconds)));
        float lambdaUsed = lambdaClimb + inducedState / tipSpeed;
        thrustCoefficient = MathF.Max(0f, BladeElementThrust(rotor, collective, mu, lambdaUsed));
        float iceFactor = 1f - .28f * Math.Clamp(icing, 0f, 1f);
        float stallLimit = rotor.Solidity * rotor.StallLoading * iceFactor * MathF.Max(.35f, 1f - 1.4f * mu * mu);
        float stall = 0f;
        if (thrustCoefficient > stallLimit)
        {
            stall = MathF.Min(1f, (thrustCoefficient - stallLimit) / (.25f * stallLimit));
            thrustCoefficient = stallLimit + (thrustCoefficient - stallLimit) * .25f;
        }
        float tipMach = (tipSpeed + MathF.Abs(inPlaneSpeed)) / SoundSpeed;
        float discPower = density * rotor.Area * tipSpeed * tipSpeed * tipSpeed;
        float inducedPart = thrustCoefficient * (lambdaClimb + rotor.InducedFactor * rotor.InterferenceFactor * inducedState / tipSpeed);
        flow.ThrustCoefficient = thrustCoefficient;
        flow.Thrust = thrustCoefficient * density * rotor.Area * tipSpeed * tipSpeed;
        flow.ProfilePower = ProfilePower(rotor, tipSpeed, mu, density, tipMach, stall);
        flow.Power = discPower * inducedPart + flow.ProfilePower;
        flow.ClimbRatio = lambdaClimb;
        flow.Torque = flow.Power / omega;
        flow.InflowRatio = lambdaUsed;
        flow.InducedVelocity = inducedState;
        flow.AdvanceRatio = mu;
        flow.GroundEffect = ge;
        flow.VortexRing = vortex;
        flow.TipMach = tipMach;
        flow.StallFraction = stall;
        flow.HoverInduced = hoverInduced;
        flow.TransverseFlow = etlEnvelope;
    }
}
