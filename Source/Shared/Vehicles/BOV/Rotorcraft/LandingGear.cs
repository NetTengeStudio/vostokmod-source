using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

[Flags]
internal enum GearFault : byte { None = 0, TyreBurst = 1, StrutBroken = 2, Jammed = 4, DamperLeak = 8, CastorDamperFailed = 16 }

[Flags]
internal enum GearLock : byte { None = 0, Down = 1, Up = 2 }

internal enum GearLight : byte { Off, Green, Red }

[Flags]
internal enum GearEvents : ushort
{
    None = 0, Touchdown = 1, Bottomed = 2, TyreBurst = 4, StrutBroken = 8, DownLocked = 16, UpLocked = 32, Unlocked = 64,
    Emergency = 128, Collapse = 256, Resonance = 512, Skid = 1024
}

internal readonly struct OleoStrut
{
    internal const float StopStiffnessRatio = 12f, OvertravelShare = .35f;
    internal readonly float Travel, GasColumn, Preload, Polytropic, CompressionDamping, ReboundDamping, OrificeKnee, StaticStroke, StaticLoad, UltimateLoad;

    internal OleoStrut(float travel, float compressionRatio, float staticShare, float polytropic, float dampingRatio, float reboundFactor,
        float orificeKnee, float ultimateFactor, float staticLoad)
    {
        if (!(compressionRatio > 1f) || !(staticShare is > 0f and < 1f) || !(staticLoad > 0f)) throw new InvalidDataException("Oleo strut needs a compression ratio above one and a static load");
        Travel = travel; Polytropic = polytropic; OrificeKnee = orificeKnee; StaticLoad = staticLoad;
        GasColumn = travel * compressionRatio / (compressionRatio - 1f);
        StaticStroke = staticShare * travel;
        Preload = staticLoad * MathF.Pow((GasColumn - StaticStroke) / GasColumn, polytropic);
        float stiffness = polytropic * staticLoad / (GasColumn - StaticStroke);
        CompressionDamping = 2f * dampingRatio * MathF.Sqrt(stiffness * staticLoad / RotorcraftFlightModel.Gravity);
        ReboundDamping = CompressionDamping * reboundFactor;
        UltimateLoad = ultimateFactor * staticLoad;
    }

    internal float StaticStiffness => Polytropic * StaticLoad / (GasColumn - StaticStroke);
    internal float StopStiffness => StaticStiffness * StopStiffnessRatio;
    internal float MaximumStroke => Travel * (1f + OvertravelShare);

    internal float GasForce(float stroke, float pressureShare)
    {
        float within = Math.Clamp(stroke, 0f, Travel);
        float force = Preload * pressureShare * MathF.Pow(GasColumn / (GasColumn - within), Polytropic);
        return stroke > Travel ? force + (stroke - Travel) * StopStiffness : force;
    }

    internal float Stiffness(float stroke)
    {
        float within = Math.Clamp(stroke, 0f, Travel);
        float gas = Polytropic * Preload * MathF.Pow(GasColumn / (GasColumn - within), Polytropic) / (GasColumn - within);
        return stroke > Travel ? gas + StopStiffness : gas;
    }

    internal float DampingForce(float rate, float share)
    {
        float coefficient = rate >= 0f ? CompressionDamping : ReboundDamping;
        return coefficient * share * rate * (1f + MathF.Abs(rate) / OrificeKnee);
    }
}

internal readonly struct GearTyre
{
    internal const float RimStiffnessRatio = 20f, BurstRimShare = .5f, BurstRolling = .25f, BurstSideShare = .45f;
    internal readonly float Radius, RimRadius, Stiffness, RollingResistance, SideFriction, BrakeFriction, BurstLoad, StaticDeflection, Width;

    internal GearTyre(float radius, float rimShare, float staticDeflection, float rolling, float side, float brake, float burstFactor, float staticLoad, float width)
    {
        Radius = radius; RimRadius = radius * rimShare; RollingResistance = rolling; SideFriction = side; BrakeFriction = brake;
        StaticDeflection = staticDeflection * (Radius - RimRadius);
        if (!(width > 0) || !float.IsFinite(width)) throw new InvalidDataException("Landing gear tyre width must be finite and positive");
        Width = width;
        Stiffness = staticLoad / StaticDeflection;
        BurstLoad = burstFactor * staticLoad;
    }

    internal float Sidewall => Radius - RimRadius;

    internal float Force(float deflection, bool burst)
    {
        if (!(deflection > 0f)) return 0f;
        float rim = Stiffness * RimStiffnessRatio;
        if (burst)
        {
            float flat = deflection - Sidewall * (1f - BurstRimShare);
            return flat > 0f ? flat * rim : 0f;
        }
        return deflection <= Sidewall ? deflection * Stiffness : Sidewall * Stiffness + (deflection - Sidewall) * rim;
    }

    internal float CoupledForce(float deflection, bool burst, float compliance)
    {
        if (!(compliance > 0f)) return Force(deflection, burst);
        if (!(deflection > 0f)) return 0f;
        float rim = Stiffness * RimStiffnessRatio;
        if (burst) return MathF.Max(0f, (deflection - Sidewall * (1f - BurstRimShare)) * rim / (1f + rim * compliance));
        float force = deflection * Stiffness / (1f + Stiffness * compliance);
        return deflection - compliance * force <= Sidewall ? force :
            (Sidewall * Stiffness + (deflection - Sidewall) * rim) / (1f + rim * compliance);
    }
}

internal readonly struct GearLeg
{
    internal readonly Vector3 Mount, Hinge;
    internal readonly Core.GearRig Rig;
    internal readonly OleoStrut Strut;
    internal readonly GearTyre Tyre;
    internal readonly float RetractAngle, Mass, CastorTrail, CastorDamping, CastorLimit, CastorInertia;
    internal readonly bool Castors;

    internal GearLeg(Vector3 mount, Vector3 hinge, OleoStrut strut, GearTyre tyre, float retractAngle, float mass, bool castors, float trail, float castorDamping, float castorLimit, Core.GearRig rig = null)
    {
        Rig = rig;
        if (rig != null && !rig.Fits(-strut.StaticStroke, strut.MaximumStroke - strut.StaticStroke)) throw new System.IO.InvalidDataException("Gear travel exceeds measured arm geometry");
        Mount = mount; Hinge = hinge; Strut = strut; Tyre = tyre; RetractAngle = retractAngle; Mass = mass; Castors = castors;
        CastorTrail = trail; CastorDamping = castorDamping; CastorLimit = castorLimit;
        CastorInertia = .5f * mass * .2f * tyre.Radius * tyre.Radius + mass * .2f * trail * trail;
    }

    internal float Travel => Strut.Travel;
    internal float WheelRadius => Tyre.Radius;
    internal float StaticLoad => Tyre.Stiffness*Tyre.StaticDeflection;
}

internal sealed class GearSystemSpec
{
    internal readonly bool Retractable;
    internal readonly float Seconds, UnlockSeconds, EmergencySeconds, PressureSeconds, PumpRotorShare, ActuatorShare, CollapseSeconds, SquatStroke, CentringRate;
    internal readonly float LagHinge, LagDamping, BladeInertia, BladeFirstMoment;

    internal GearSystemSpec(XElement e, RotorSpec rotor)
    {
        Retractable = (string)e.Attribute("retractable") == "true";
        Seconds = Retractable ? VehicleModelData.Number(e, "seconds", 1, 30) : 0f;
        UnlockSeconds = VehicleModelData.Number(e, "unlockSeconds", .05f, 3);
        EmergencySeconds = VehicleModelData.Number(e, "emergencySeconds", 1, 30);
        PressureSeconds = VehicleModelData.Number(e, "pressureSeconds", .05f, 10);
        PumpRotorShare = VehicleModelData.Number(e, "pumpRotorShare", .1f, 1);
        ActuatorShare = VehicleModelData.Number(e, "actuatorLoadShare", 0, 2);
        CollapseSeconds = VehicleModelData.Number(e, "collapseSeconds", .1f, 10);
        SquatStroke = VehicleModelData.Number(e, "squatStrokeMetres", .002f, .2f);
        CentringRate = VehicleModelData.Number(e, "castorCentringPerSecond", .1f, 20);
        XElement lag = VehicleModelData.Child(e, "GroundResonance");
        LagHinge = VehicleModelData.Number(lag, "lagHingeMetres", .01f, 2);
        LagDamping = VehicleModelData.Number(lag, "lagDampingRatio", 0, 2);
        BladeInertia = rotor.Inertia / (rotor.Rotors * rotor.Blades);
        BladeFirstMoment = 1.5f * BladeInertia / rotor.Radius;
    }

    internal float LagFrequencyShare => MathF.Sqrt(LagHinge * BladeFirstMoment / BladeInertia);
}

internal struct GearLegState
{
    internal float SnowSinkage;
    internal float WheelAngle, WheelRate, Position, Stroke, Castor, CastorRate, Peak, LockTimer, Load, RollSpeed, BrakeHeat;
    internal GearFault Faults;
    internal GearLock Locks;

    internal readonly bool Has(GearFault fault) => (Faults & fault) != 0;
    internal readonly bool DownLocked => (Locks & GearLock.Down) != 0;
    internal readonly bool UpLocked => (Locks & GearLock.Up) != 0;
}

[InlineArray(LandingGearModel.MaximumLegs)]
internal struct GearLegStates
{
    private GearLegState first;
}

internal struct LandingGearState
{
    internal GearLegStates Legs;
    internal GroundResonanceState Resonance;
    internal float Pressure, EmergencyCharge;
    internal bool Selector, EmergencyUsed;
    internal GearEvents Events;

    internal static LandingGearState Extended(GearLeg[] legs)
    {
        LandingGearState state = new() { Selector = true };
        for (int i = 0; i < legs.Length; i++) state.Legs[i] = new GearLegState { Position = 1f, Locks = GearLock.Down, Stroke = legs[i].Strut.StaticStroke };
        return state;
    }
}

internal struct GearContactInput
{
    internal Attitude Attitude;
    internal Vector3 Velocity, AngularVelocity, MassCenter;
    internal Vector2 Position;
    internal float Brake, Dt, NormalShift, NormalCompliance;
}

internal static class LandingGearModel
{
    internal const int MaximumLegs = 6, SolveIterations = 22;
    internal const float ProbeAbove = .6f, ProbeBelow = .45f;
    internal const float RollingSpeed = .05f, SkidSpeed = .12f, CastorCentred = .09f, BrakeHeatCapacity = 6900f, BrakeCooling = .02f, SkidRatio = .9f;
    internal const float LockHysteresis = .002f, BrokenLegDamage = .35f, BurstTyreDamage = .05f;

    internal static Vector3 StrutAxis(in GearLeg leg, float position) => StrokeTangent(in leg, position, leg.Strut.StaticStroke);

    internal static Vector3 StrokeTangent(in GearLeg leg, float position, float stroke)
    {
        Vector3 tangent = Vector3.UnitY;
        if (leg.Rig != null)
        {
            tangent = leg.Rig.StrokeTangent(stroke-leg.Strut.StaticStroke);
            tangent.X = -tangent.X;
        }
        return Retract(tangent, leg.RetractAngle * (1f - Math.Clamp(position, 0f, 1f)));
    }

    internal static Vector3 WheelCentre(in GearLeg leg, float position, float stroke)
    {
        float swing = leg.RetractAngle * (1f - Math.Clamp(position, 0f, 1f));
        float displacement = stroke - leg.Strut.StaticStroke;
        Vector3 extended = leg.Mount + Vector3.UnitY * displacement;
        if (leg.Rig != null)
        {
            Vector3 wheel = leg.Rig.WheelAt(displacement);
            Vector3 delta=wheel-leg.Rig.Wheel;
            extended=leg.Mount+new Vector3(-delta.X,delta.Y,delta.Z);
        }
        return leg.Hinge + Retract(extended - leg.Hinge, swing);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 Retract(Vector3 v, float angle)
    {
        float c = MathF.Cos(angle), s = MathF.Sin(angle);
        return new Vector3(v.X * c + v.Y * s, -v.X * s + v.Y * c, v.Z);
    }

    internal static bool ProbeSegment(in GearLeg leg, in GearLegState state, Attitude attitude, Vector3 massCenter, Vector2 centre, float above, float below,
        out Vector2 top, out Vector2 bottom, out Vector2 axis)
    {
        top = bottom = axis = default;
        if (state.Position <= 0f) return false;
        Vector3 axis3 = attitude.ToWorld(StrutAxis(leg, state.Position));
        axis = new Vector2(axis3.X, axis3.Y);
        if (axis.LengthSquared() < .01f) return false;
        axis.Normalize();
        Vector3 offset = attitude.ToWorld(WheelCentre(leg, state.Position, 0f) - massCenter);
        Vector2 wheel = centre + new Vector2(offset.X, offset.Y);
        Vector3 compressed = attitude.ToWorld(WheelCentre(leg, state.Position, leg.Strut.MaximumStroke) - massCenter);
        top = centre + new Vector2(compressed.X, compressed.Y) + axis * above;
        bottom = wheel - axis * (leg.WheelRadius + below);
        return true;
    }

    internal static float SeatingLift(GearLeg[] legs, in LandingGearState state, Attitude attitude, Vector3 massCenter, Vector2 position, ReadOnlySpan<GearSample> samples)
    {
        float lift = 0f;
        for (int i = 0; i < legs.Length; i++)
        {
            ref readonly GearLeg leg = ref legs[i];
            ref readonly GearLegState legState = ref state.Legs[i];
            if (!samples[i].Hit || legState.Position < 1f || legState.Has(GearFault.StrutBroken)) continue;
            Vector3 n = new(samples[i].Normal, 0f);
            if (!(n.Y > SeatingSlope)) continue;
            Vector3 settled = new Vector3(position, 0f) + attitude.ToWorld(WheelCentre(leg, 1f, leg.Strut.StaticStroke) - massCenter);
            float excess = Vector3.Dot(new Vector3(samples[i].Point, 0f) - settled + n * leg.Tyre.Radius, n) - leg.Tyre.StaticDeflection;
            excess -= GearSurfaceContact.StaticSinkage(in leg, in samples[i]);
            if (excess > 0f) lift = MathF.Max(lift, excess / n.Y);
        }
        return lift;
    }

    private const float SeatingSlope = .5f;

    internal static void StaticLoads(ReadOnlySpan<Vector3> mounts, float weight, Span<float> loads)
    {
        double a00 = 0, a01 = 0, a02 = 0, a11 = 0, a12 = 0, a22 = 0;
        for (int i = 0; i < mounts.Length; i++)
        {
            double x = mounts[i].X, z = mounts[i].Z;
            a00 += 1; a01 += x; a02 += z; a11 += x * x; a12 += x * z; a22 += z * z;
        }
        double det = a00 * (a11 * a22 - a12 * a12) - a01 * (a01 * a22 - a12 * a02) + a02 * (a01 * a12 - a11 * a02);
        if (!(Math.Abs(det) > 1e-9)) throw new InvalidDataException("Landing gear legs are collinear and cannot carry the airframe");
        double l0 = weight * (a11 * a22 - a12 * a12) / det;
        double l1 = -weight * (a01 * a22 - a02 * a12) / det;
        double l2 = weight * (a01 * a12 - a11 * a02) / det;
        for (int i = 0; i < mounts.Length; i++)
        {
            float load = (float)(l0 + l1 * mounts[i].X + l2 * mounts[i].Z);
            if (!(load > 0f)) throw new InvalidDataException("The centre of mass lies outside the landing gear footprint");
            loads[i] = load;
        }
    }

    internal static PayloadMoments Payload(GearLeg[] legs, in LandingGearState state)
    {
        Vector3 first = Vector3.Zero, inertia = Vector3.Zero, products = Vector3.Zero;
        for (int i = 0; i < legs.Length; i++)
        {
            ref readonly GearLeg leg = ref legs[i];
            ref readonly GearLegState legState = ref state.Legs[i];
            Vector3 actual = .5f * (leg.Hinge + WheelCentre(leg, legState.Position, legState.Stroke));
            Vector3 nominal = .5f * (leg.Hinge + leg.Mount);
            Accumulate(actual, leg.Mass, ref first, ref inertia, ref products);
            Accumulate(nominal, -leg.Mass, ref first, ref inertia, ref products);
        }
        return new PayloadMoments(0f, first, inertia, products);
    }

    private static void Accumulate(Vector3 r, float m, ref Vector3 first, ref Vector3 inertia, ref Vector3 products)
    {
        first += r * m;
        inertia += new Vector3(r.Y * r.Y + r.Z * r.Z, r.X * r.X + r.Z * r.Z, r.X * r.X + r.Y * r.Y) * m;
        products -= new Vector3(r.X * r.Y, r.X * r.Z, r.Y * r.Z) * m;
    }

    internal static float Extension(GearLeg[] legs, in LandingGearState state)
    {
        float lowest = 1f;
        for (int i = 0; i < legs.Length; i++) lowest = MathF.Min(lowest, state.Legs[i].Position);
        return lowest;
    }

    internal static GearLight Light(in GearLegState leg)
    {
        if (leg.DownLocked && !leg.Has(GearFault.StrutBroken)) return GearLight.Green;
        if (leg.UpLocked) return GearLight.Off;
        return GearLight.Red;
    }

    internal static bool Squat(GearLeg[] legs, in LandingGearState state, float squatStroke)
    {
        for (int i = 0; i < legs.Length; i++)
            if (state.Legs[i].Stroke > squatStroke && state.Legs[i].Load > 0f) return true;
        return false;
    }

    internal static void Actuate(GearSystemSpec system, GearLeg[] legs, ref LandingGearState state, bool selectDown, bool emergency, float hydraulics, float rotorShare,
        float integrity, float dt)
    {
        if (!(dt > 0f)) return;
        float pump = Math.Clamp(rotorShare / system.PumpRotorShare, 0f, 1f);
        float target = Math.Clamp(hydraulics, 0f, 1f) * pump * pump * (3f - 2f * pump);
        state.Pressure += (target - state.Pressure) * (1f - MathF.Exp(-dt / system.PressureSeconds));
        if (!system.Retractable) { state.Selector = true; return; }
        state.Selector = selectDown;
        selectDown |= Squat(legs, in state, system.SquatStroke);
        if (emergency && !state.EmergencyUsed && selectDown)
        {
            state.EmergencyUsed = true; state.EmergencyCharge = 1f; state.Events |= GearEvents.Emergency;
        }
        float pneumatic = state.EmergencyCharge > 0f ? 1f : 0f;
        state.EmergencyCharge = MathF.Max(0f, state.EmergencyCharge - dt / system.EmergencySeconds);
        for (int i = 0; i < legs.Length; i++)
        {
            ref readonly GearLeg leg = ref legs[i];
            ref GearLegState legState = ref state.Legs[i];
            if (integrity <= 0f) legState.Faults |= GearFault.StrutBroken;
            float drive = MathF.Max(state.Pressure, selectDown ? pneumatic : 0f);
            float direction = selectDown ? 1f : -1f;
            bool atTarget = selectDown ? legState.DownLocked || legState.Position >= 1f : legState.UpLocked || legState.Position <= 0f;
            if (!selectDown && leg.Castors && MathF.Abs(legState.Castor) > CastorCentred) atTarget = true;
            if (!atTarget && !legState.Has(GearFault.Jammed))
            {
                if ((legState.Locks & (selectDown ? GearLock.Up : GearLock.Down)) != 0)
                {
                    if (pneumatic > 0f && selectDown) legState.LockTimer = system.UnlockSeconds;
                    else if (drive > .2f) legState.LockTimer += dt;
                    if (legState.LockTimer >= system.UnlockSeconds)
                    {
                        legState.Locks = GearLock.None; legState.LockTimer = 0f; state.Events |= GearEvents.Unlocked;
                    }
                }
                else if (drive > 0f)
                {
                    float speed = (selectDown && pneumatic > 0f ? MathF.Max(1f / system.Seconds, 1f / system.EmergencySeconds) : 1f / system.Seconds) * MathF.Sqrt(drive);
                    legState.Position = Math.Clamp(legState.Position + direction * speed * dt, 0f, 1f);
                }
            }
            if (!legState.DownLocked && legState.Load > 0f)
            {
                float capacity = system.ActuatorShare * leg.StaticLoad * MathF.Max(state.Pressure, pneumatic);
                if (legState.Load > capacity)
                {
                    float excess = MathF.Min(1f, (legState.Load - capacity) / leg.StaticLoad);
                    legState.Position = MathF.Max(0f, legState.Position - excess * dt / system.CollapseSeconds);
                    state.Events |= GearEvents.Collapse;
                }
            }
            if (legState.Position >= 1f - LockHysteresis && !legState.DownLocked && !legState.Has(GearFault.StrutBroken) && (selectDown || legState.Load > 0f))
            {
                legState.Position = 1f; legState.Locks = GearLock.Down; legState.LockTimer = 0f; state.Events |= GearEvents.DownLocked;
            }
            else if (legState.Position <= LockHysteresis && !legState.UpLocked && !selectDown)
            {
                legState.Position = 0f; legState.Locks = GearLock.Up; legState.LockTimer = 0f; state.Events |= GearEvents.UpLocked;
            }
            if (legState.Load <= 0f && leg.Castors)
            {
                float centring = system.CentringRate * dt;
                legState.Castor = MathF.Abs(legState.Castor) <= centring ? 0f : legState.Castor - MathF.Sign(legState.Castor) * centring;
                legState.CastorRate = 0f;
            }
            legState.BrakeHeat = MathF.Max(0f, legState.BrakeHeat * (1f - MathF.Min(1f, BrakeCooling * dt)));
        }
    }

    internal static Vector3 Contact(in GearLeg leg, ref GearLegState legState, in GearSample sample, in GearContactInput input, out Vector3 arm,
        out float overload, ref GearEvents events)
    {
        overload = 0f;
        float dt = input.Dt;
        Attitude attitude = input.Attitude;
        bool burst = legState.Has(GearFault.TyreBurst), broken = legState.Has(GearFault.StrutBroken);
        float previous = legState.Stroke;
        if (!sample.Hit || legState.Position <= 0f || broken)
        {
            float extended = broken ? leg.Strut.MaximumStroke : RelaxStroke(in leg.Strut, previous, StrutGas(in legState), StrutDamping(in legState), dt);
            legState.Stroke = extended;
            legState.Load = 0f; legState.RollSpeed = 0f; legState.Peak = 0f; legState.SnowSinkage = 0;
            arm = attitude.ToWorld(WheelCentre(leg, legState.Position, extended) - input.MassCenter);
            return Vector3.Zero;
        }
        Vector3 n = new(sample.Normal, 0f);
        Vector3 normalBody = attitude.ToBody(n);
        float normal = SolveNormal(in leg, in legState, in sample, in input, out float stroke, out float deflection);
        Vector3 compressed = WheelCentre(leg, legState.Position, stroke);
        deflection -= normal * input.NormalCompliance;
        legState.Stroke = stroke;
        arm = attitude.ToWorld(compressed - input.MassCenter) - n * MathF.Max(0f, leg.Tyre.Radius - MathF.Max(0f, deflection));
        if (!(normal > 0f))
        {
            legState.Load = 0f; legState.RollSpeed = 0f; legState.Peak = 0f; legState.SnowSinkage = 0;
            return Vector3.Zero;
        }
        if (legState.Load <= 0f) events |= GearEvents.Touchdown;
        if (stroke > leg.Strut.Travel)
        {
            overload = GearContactEnergy.Observe(ref legState.Peak, GearContactEnergy.Overload(stroke, leg.Strut.Travel, OleoStrut.StopStiffnessRatio));
            if (overload > 0f) events |= GearEvents.Bottomed;
        }
        else legState.Peak = 0f;
        float loadShare=MathF.Max(.01f,Vector3.Dot(StrokeTangent(in leg,legState.Position,stroke),normalBody));
        if (normal*loadShare > leg.Strut.UltimateLoad)
        {
            legState.Faults |= GearFault.StrutBroken; legState.Locks = GearLock.None; events |= GearEvents.StrutBroken;
            overload += BrokenLegDamage;
            normal = leg.Strut.UltimateLoad/loadShare;
        }
        if (!burst && deflection > leg.Tyre.Sidewall && normal > leg.Tyre.BurstLoad)
        {
            legState.Faults |= GearFault.TyreBurst; events |= GearEvents.TyreBurst;
            overload += BurstTyreDamage;
        }
        legState.Load = normal;
        float snowScale = sample.MaterialScale > 0 ? sample.MaterialScale : 1;
        float nativeLoad = normal * snowScale;
        float nativeRadius = leg.Tyre.Radius * snowScale, nativeWidth = leg.Tyre.Width * snowScale;
        legState.SnowSinkage = sample.Material.Present ? sample.Material.Sinkage(nativeRadius, nativeWidth, nativeLoad, out _) / snowScale : 0;
        Vector3 pointVelocity = input.Velocity + Vector3.Cross(input.AngularVelocity, arm) - new Vector3(sample.SurfaceVelocity, 0f);
        Vector3 tangent = new(n.Y, -n.X, 0f);
        Vector3 lateral = Vector3.UnitZ;
        float vt = Vector3.Dot(pointVelocity, tangent), vz = pointVelocity.Z;
        Vector3 heading = attitude.ToWorld(new Vector3(MathF.Cos(legState.Castor), 0f, MathF.Sin(legState.Castor)));
        float hx = Vector3.Dot(heading, tangent), hz = heading.Z;
        float length = MathF.Sqrt(hx * hx + hz * hz);
        if (length < 1e-4f) { hx = 1f; hz = 0f; } else { hx /= length; hz /= length; }
        float vRoll = vt * hx + vz * hz, vSide = -vt * hz + vz * hx;
        float grip = MathF.Max(.05f, sample.Grip);
        float rolling = (burst ? GearTyre.BurstRolling : leg.Tyre.RollingResistance) * MathF.Max(.2f, sample.Rolling);
        if (sample.Material.Present)
        {
            float sink = legState.SnowSinkage * snowScale;
            float area = 2 * nativeWidth * DeformableSurface.HalfPatch(nativeRadius, sink);
            grip = sample.Material.Friction + sample.Material.Cohesion * area / nativeLoad;
            rolling += sample.Material.RollingForce(nativeWidth, sink) / nativeLoad;
        }
        float brake = Math.Clamp(input.Brake, 0f, 1f) * leg.Tyre.BrakeFriction;
        float longitudinalLimit = grip * normal, sideLimit = leg.Tyre.SideFriction * grip * (burst ? GearTyre.BurstSideShare : 1f) * normal;
        // Tighter static parking stiction when braked on snow/slopes prevents slow creep
        float rollBand = brake > .25f ? .015f : RollingSpeed;
        float fRoll = -(rolling * normal + brake * longitudinalLimit) * MathF.Tanh(vRoll / rollBand);
        float sideShare = leg.Castors ? 0f : 1f;
        float fSide = -sideLimit * MathF.Tanh(vSide / SkidSpeed) * sideShare;
        float ellipse = MathF.Sqrt(Square(fRoll / MathF.Max(1e-3f, longitudinalLimit)) + Square(fSide / MathF.Max(1e-3f, sideLimit)));
        if (ellipse > 1f) { fRoll /= ellipse; fSide /= ellipse; }
        if (ellipse > SkidRatio && MathF.Abs(vRoll) + MathF.Abs(vSide) > 1f) events |= GearEvents.Skid;
        if (leg.Castors) StepCastor(in leg, ref legState, normal, vRoll, vSide, sideLimit, dt);
        legState.RollSpeed = vRoll;
        legState.BrakeHeat += MathF.Abs(brake * longitudinalLimit * MathF.Tanh(vRoll / rollBand) * vRoll) * dt / BrakeHeatCapacity;
        // Visco-plastic snow compaction squeeze damping absorbs touchdown bounce on deep soft snow
        float snowDamp = 0f;
        if (sample.Material.Present && legState.SnowSinkage > .005f)
        {
            float vNormal = Vector3.Dot(pointVelocity, n);
            if (vNormal < -.03f)
            {
                float softness = MathF.Max(.15f, 1f - sample.Material.Compaction);
                snowDamp = MathF.Min(normal * .38f, -vNormal * normal * .22f * softness);
            }
        }
        float ft = fRoll * hx - fSide * hz, fz = fRoll * hz + fSide * hx;
        return n * (normal + snowDamp) + tangent * ft + lateral * fz;
    }

    internal static float NormalLoad(in GearLeg leg, in GearLegState state, in GearSample sample, in GearContactInput input)
    {
        if (!sample.Hit || state.Position <= 0f || state.Has(GearFault.StrutBroken)) return 0;
        return SolveNormal(in leg, in state, in sample, in input, out _, out _);
    }

    private static float SolveNormal(in GearLeg leg, in GearLegState state, in GearSample sample, in GearContactInput input, out float stroke, out float deflection)
    {
        Vector3 n = new(sample.Normal, 0);
        Vector3 normalBody = input.Attitude.ToBody(n);
        Vector3 zero = new Vector3(input.Position, 0) + input.Attitude.ToWorld(WheelCentre(leg, state.Position, 0) - input.MassCenter);
        float baseline = Vector3.Dot(new Vector3(sample.Point, 0) - zero + n * leg.Tyre.Radius, n) + input.NormalShift;
        stroke = SolveStroke(in leg, in state, baseline, normalBody, state.Stroke, input.Dt, input.NormalCompliance);
        deflection = baseline - Vector3.Dot(WheelCentre(leg, state.Position, stroke) - WheelCentre(leg, state.Position, 0), normalBody);
        return leg.Tyre.CoupledForce(deflection, state.Has(GearFault.TyreBurst), input.NormalCompliance);
    }

    private static void StepCastor(in GearLeg leg, ref GearLegState legState, float normal, float vRoll, float vSide, float sideLimit, float dt)
    {
        float speed = MathF.Sqrt(vRoll * vRoll + vSide * vSide);
        float aligning = -sideLimit * MathF.Tanh(vSide / SkidSpeed) * leg.CastorTrail;
        float stiffness = sideLimit * leg.CastorTrail * MathF.Max(speed, RollingSpeed) / SkidSpeed;
        float damping = leg.CastorDamping * (legState.Has(GearFault.CastorDamperFailed) ? .02f : 1f);
        float inertia = MathF.Max(1e-3f, leg.CastorInertia);
        float rate = (inertia * legState.CastorRate + dt * aligning) / (inertia + dt * damping + dt * dt * stiffness);
        legState.CastorRate = float.IsFinite(rate) ? rate : 0f;
        legState.Castor = Math.Clamp(legState.Castor + legState.CastorRate * dt, -leg.CastorLimit, leg.CastorLimit);
        if (MathF.Abs(legState.Castor) >= leg.CastorLimit) legState.CastorRate = 0f;
    }

    private static float StrutGas(in GearLegState state) => state.Has(GearFault.DamperLeak) ? .55f : 1f;
    private static float StrutDamping(in GearLegState state) => state.Has(GearFault.DamperLeak) ? .3f : 1f;

    private static float RelaxStroke(in OleoStrut strut, float previous, float gas, float damping, float dt)
    {
        if (!(previous > 0f)) return 0f;
        float low = 0f, high = previous;
        if (Residual(in strut, low, previous, gas, damping, dt) <= 0f) return 0f;
        for (int i = 0; i < SolveIterations; i++)
        {
            float mid = .5f * (low + high);
            if (Residual(in strut, mid, previous, gas, damping, dt) > 0f) low = mid; else high = mid;
        }
        return .5f * (low + high);
    }

    private static float SolveStroke(in GearLeg leg, in GearLegState legState, float baseline, Vector3 normal, float previous, float dt, float compliance)
    {
        float gas = StrutGas(in legState), damping = StrutDamping(in legState);
        bool burst = legState.Has(GearFault.TyreBurst);
        float low = 0f, high = leg.Strut.MaximumStroke;
        if (TyreResidual(in leg, low, baseline, normal, legState.Position, previous, gas, damping, burst, dt, compliance) <= 0f) return 0f;
        if (TyreResidual(in leg, high, baseline, normal, legState.Position, previous, gas, damping, burst, dt, compliance) >= 0f) return high;
        for (int i = 0; i < SolveIterations; i++)
        {
            float mid = .5f * (low + high);
            if (TyreResidual(in leg, mid, baseline, normal, legState.Position, previous, gas, damping, burst, dt, compliance) > 0f) low = mid; else high = mid;
        }
        return .5f * (low + high);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float TyreResidual(in GearLeg leg, float stroke, float baseline, Vector3 normal, float position, float previous, float gas, float damping, bool burst, float dt, float compliance)
    {
        float deflection = baseline - Vector3.Dot(WheelCentre(leg, position, stroke) - WheelCentre(leg, position, 0f), normal);
        float share = MathF.Max(0f, Vector3.Dot(StrokeTangent(in leg, position, stroke), normal));
        return leg.Tyre.CoupledForce(deflection, burst, compliance) * share - leg.Strut.GasForce(stroke, gas) - leg.Strut.DampingForce((stroke - previous) / dt, damping);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Residual(in OleoStrut strut, float stroke, float previous, float gas, float damping, float dt) =>
        -strut.GasForce(stroke, gas) - strut.DampingForce((stroke - previous) / dt, damping);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Square(float v) => v * v;

    internal static void AdvanceWheel(in GearLeg leg, ref GearLegState state, float dt)
    {
        if (state.Load > 0f) state.WheelRate = state.RollSpeed / leg.Tyre.Radius;
        else
        {
            float drag = leg.Tyre.RollingResistance * RotorcraftFlightModel.Gravity * dt / leg.Tyre.Radius;
            state.WheelRate -= MathF.Sign(state.WheelRate) * MathF.Min(MathF.Abs(state.WheelRate), drag);
        }
        state.WheelAngle = MathHelper.WrapAngle(state.WheelAngle + state.WheelRate * dt);
    }

    internal static bool Hit(GearLeg[] legs, ref LandingGearState state, Vector3 bodyPoint, float severity)
    {
        if (!(severity > 0f) || legs.Length == 0) return false;
        int nearest = 0;
        float best = float.MaxValue;
        for (int i = 0; i < legs.Length; i++)
        {
            float distance = Vector3.DistanceSquared(bodyPoint, WheelCentre(legs[i], state.Legs[i].Position, state.Legs[i].Stroke));
            if (distance < best) { best = distance; nearest = i; }
        }
        ref GearLegState leg = ref state.Legs[nearest];
        GearFault before = leg.Faults;
        if (severity >= .12f) leg.Faults |= GearFault.TyreBurst;
        if (severity >= .25f && legs[nearest].Castors) leg.Faults |= GearFault.CastorDamperFailed;
        if (severity >= .3f) leg.Faults |= GearFault.Jammed;
        if (severity >= .45f) leg.Faults |= GearFault.DamperLeak;
        if (severity >= .7f) { leg.Faults |= GearFault.StrutBroken; leg.Locks = GearLock.None; }
        GearFault added = leg.Faults & ~before;
        if ((added & GearFault.TyreBurst) != 0) state.Events |= GearEvents.TyreBurst;
        if ((added & GearFault.StrutBroken) != 0) state.Events |= GearEvents.StrutBroken;
        return added != 0;
    }

    internal static void Repair(GearLeg[] legs, ref LandingGearState state)
    {
        for (int i = 0; i < legs.Length; i++)
        {
            ref GearLegState leg = ref state.Legs[i];
            leg.Faults = GearFault.None;
            if (leg.Position >= 1f) leg.Locks = GearLock.Down;
        }
        state.EmergencyUsed = false;
        state.Resonance = default;
    }

    internal static GearFault AllFaults(GearLeg[] legs, in LandingGearState state)
    {
        GearFault faults = GearFault.None;
        for (int i = 0; i < legs.Length; i++) faults |= state.Legs[i].Faults;
        return faults;
    }
}
