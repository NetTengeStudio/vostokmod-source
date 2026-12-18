using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Rotorcraft;

internal struct RotorcraftControls
{
    internal float Collective, Longitudinal, Lateral, Pedal, WheelBrake;
    internal bool GearDown, EmergencyGear;
}

internal struct RotorcraftDamage
{
    internal float UpperRotor, LowerRotor, Hydraulics, Gearbox, Airframe, Tail, Gear, UpperBlades, LowerBlades;
    internal static RotorcraftDamage Intact => new() { UpperRotor = 1, LowerRotor = 1, Hydraulics = 1, Gearbox = 1, Airframe = 1, Tail = 1, Gear = 1,
        UpperBlades = 1, LowerBlades = 1 };
}

internal struct RotorcraftEnvironment
{
    internal float Density;
    internal Vector2 Wind;
    internal float GroundClearance;
    internal bool Master, RotorBrake;
    internal EngineCondition First, Second;
    internal Vector3 PayloadFirstMoment, PayloadInertia, PayloadProducts, StoresDragCentre;
    internal float StoresDragArea, StoresSideArea, Icing;
}

internal struct GearSample
{
    internal DeformableSurface Material;
    internal float MaterialScale;
    internal bool Hit;
    internal Vector2 Point, Normal, SurfaceVelocity;
    internal float Grip, Rolling;
    internal byte Surface;
}

internal struct RotorcraftState
{
    internal Attitude Attitude;
    internal Vector3 AngularVelocity;
    internal RotorcraftPowertrain Power;
    internal RotorcraftControls Servo;
    internal float Induced, TailInduced, FlapLongitudinal, FlapLateral, VortexClock, Buffet;
    internal RotorFlow Flow, TailFlow;
    internal LandingGearState Gear;

    internal static RotorcraftState Parked(float screenTilt, float heading, GearLeg[] legs) => new()
    {
        Attitude = Attitude.FromAngles(screenTilt, 0f, heading), Gear = LandingGearState.Extended(legs)
    };

    internal static RotorcraftState Parked(RotorcraftSpec spec) => Parked(0f, 0f, spec.Gear);
}

internal struct RotorcraftReport
{
    internal Vector2 Force;
    internal Vector3 Moment;
    internal float GearLoad, Airspeed, LoadFactor, RotorTorqueRatio, GearDamage, Resonance;
    internal GearContactForces GearForces;
    internal bool WeightOnWheels;
    internal Vector3 Vibration;
    internal GearEvents GearEvents;
    internal CoaxialSplit Coaxial;
    internal float Overstress;
}

internal static class RotorcraftFlightModel
{
    internal const float Gravity = 9.81f;
    private const float ServoSeconds = .06f, DamagedServoSeconds = .45f, WakeSkewLimit = 1.2f, WakeFactor = 1.6f, StandardDensity = 1.225f, SeizureDeceleration = 25f;
    private const float CentrifugalOnset = .1f;

    internal static void CoastWreck(RotorcraftSpec spec, ref RotorcraftState state, RotorcraftDamage damage, float density, float dt)
    {
        if (!(dt > 0f) || !float.IsFinite(dt) || !(density > 0f) || !float.IsFinite(density)) return;
        state.Flow = RotorAerodynamics.Coast(spec.Rotor, state.Power.RotorSpeed, 0f, density);
        state.Induced = 0f;
        float blades = spec.Rotor.BladeShare(in damage);
        if (spec.TailRotor is { } tail)
        {
            state.TailFlow = RotorAerodynamics.Coast(tail.Rotor, state.Power.RotorSpeed * tail.DriveRatio, 0, density);
            state.TailFlow.Power *= Math.Clamp(damage.LowerBlades, 0, 1);
            state.TailInduced = 0;
        }
        state.Power.Step(spec.Engines, spec.Rotor, false, false, state.Flow.Torque * blades +
            (state.Power.RotorSpeed > .5f ? state.TailFlow.Power / state.Power.RotorSpeed : 0), density / StandardDensity,
            default, default, 0f, dt, blades, spec.TailInertia(damage.LowerBlades));
        state.Power.RotorSpeed = MathF.Max(0f, state.Power.RotorSpeed - SeizureDeceleration * dt);
    }

    internal static void Step(RotorcraftSpec spec, ref RotorcraftState state, in RotorcraftControls command, in RotorcraftEnvironment environment,
        RotorcraftDamage damage, ReadOnlySpan<GearSample> gear, float mass, Vector2 position, Vector2 velocity, float dt, out RotorcraftReport report, bool destroyed = false)
    {
        report = default;
        if (!(dt > 0f) || !float.IsFinite(dt) || !(mass > 0f) || !state.Attitude.IsFinite) return;
        RotorSpec rotor = spec.Rotor;
        AirframeSpec airframe = spec.Airframe;
        RotorcraftMass distribution = RotorcraftMass.Compose(airframe, mass, environment.PayloadFirstMoment, environment.PayloadInertia, environment.PayloadProducts);
        if (!destroyed) ActuateServos(ref state.Servo, in command, damage.Hydraulics, dt);
        RotorcraftControls servo = state.Servo;
        Attitude attitude = state.Attitude;
        Vector3 omega = state.AngularVelocity;
        Vector3 omegaBody = attitude.ToBody(omega);
        float density = MathF.Max(.05f, environment.Density);
        Vector3 air = new(velocity.X - environment.Wind.X, velocity.Y - environment.Wind.Y, 0f);
        Vector3 airBody = attitude.ToBody(air) - Vector3.Cross(omegaBody, distribution.Center);
        float rotorSpeed = state.Power.RotorSpeed;
        float tau = rotor.FlapTimeConstant(rotorSpeed);
        float health = rotor.Health(in damage);
        float collective = rotor.CollectiveMinimum + Math.Clamp(servo.Collective, 0f, 1f) * (rotor.CollectiveMaximum - rotor.CollectiveMinimum);
        Vector3 hubVelocity = airBody + Vector3.Cross(omegaBody, rotor.Hub);
        Vector3 disc = DiscNormal(rotor.ShaftTilt + state.FlapLongitudinal, rotor.ShaftLateral + state.FlapLateral);
        float normal = Vector3.Dot(hubVelocity, disc);
        Vector3 inPlane = hubVelocity - disc * normal;
        float clearance = environment.GroundClearance - rotor.Separation * .5f;
        float icing = Math.Clamp(environment.Icing, 0f, 1f);
        RotorFlow flow;
        if (destroyed) { flow = RotorAerodynamics.Coast(rotor, rotorSpeed, inPlane.Length(), density); state.Induced = 0f; }
        else RotorAerodynamics.Solve(rotor, collective, rotorSpeed, inPlane.Length(), normal, density, clearance, dt, ref state.Induced, out flow, icing);
        float blades = rotor.BladeShare(in damage);
        float thrustScale = health * health * (2f - health) * blades * (1f - .10f * icing);
        flow.Thrust *= thrustScale;
        float extraProfile = flow.ProfilePower * (.65f * icing);
        flow.ProfilePower += extraProfile;
        float healthPenalty = (1f + 1.5f * (1f - health)) * blades;
        flow.Power = (flow.Power + extraProfile) * healthPenalty;
        flow.Torque = rotorSpeed > .5f ? flow.Power / rotorSpeed : 0f;
        state.VortexClock += dt * (1.1f + .9f * flow.VortexRing);
        float fluctuation = flow.VortexRing * .22f * (MathF.Sin(state.VortexClock * 6.1f) * .6f + MathF.Sin(state.VortexClock * 2.3f + 1.7f) * .4f);
        flow.Thrust *= 1f + fluctuation;
        state.Flow = flow;

        float tipSpeed = MathF.Max(1f, rotorSpeed * rotor.Radius);
        float muX = Vector3.Dot(inPlane, Vector3.UnitX) / tipSpeed, muZ = Vector3.Dot(inPlane, Vector3.UnitZ) / tipSpeed;
        float stiffness = 1f - .5f * (muX * muX + muZ * muZ);
        float blowback = 2f * (4f * collective / 3f - flow.InflowRatio);
        float transverseRoll = flow.TransverseFlow * .018f * rotor.RotationDirection * MathF.Sign(muX);
        float aerodynamic = FlapAuthority(rotorSpeed / rotor.NominalSpeed);
        float longitudinal = aerodynamic * (stiffness * ((destroyed ? 0f : servo.Longitudinal * rotor.CyclicLongitudinal) + tau * omegaBody.Z) - muX * blowback);
        float lateral = aerodynamic * (stiffness * ((destroyed ? 0f : servo.Lateral * rotor.CyclicLateral) + tau * omegaBody.X) + muZ * blowback + transverseRoll);
        state.FlapLongitudinal = RotorFlapping.Advance(state.FlapLongitudinal, longitudinal, stiffness, tau, dt, rotor.FlapStop);
        state.FlapLateral = RotorFlapping.Advance(state.FlapLateral, lateral, stiffness, tau, dt, rotor.FlapStop);
        disc = DiscNormal(rotor.ShaftTilt + state.FlapLongitudinal, rotor.ShaftLateral + state.FlapLateral);

        float stiffening = rotorSpeed / rotor.NominalSpeed;
        stiffening *= stiffening;
        Vector3 thrust = destroyed ? -disc * (normal * MathF.Abs(normal) * .5f * density * rotor.Area * rotor.Solidity * blades * RotorcraftGroundSettling.FlatPlateDrag) : disc * flow.Thrust;
        Vector3 moment = Vector3.Cross(rotor.Hub, thrust);
        if (!destroyed) moment += Vector3.Cross(DiscNormal(rotor.ShaftTilt, rotor.ShaftLateral), disc) * (rotor.HubStiffness * stiffening * health);
        Vector3 force = thrust;
        if (rotor.Arrangement == RotorArrangement.Coaxial)
        {
            float upperShare = RotorShare(damage.UpperRotor, damage.UpperBlades), lowerShare = RotorShare(damage.LowerRotor, damage.LowerBlades);
            float schedule = CoaxialRotors.YawSchedule(rotor, in flow, collective, rotorSpeed, density, upperShare, lowerShare, omegaBody, muX, muZ);
            CoaxialSplit coaxial = destroyed ? default : CoaxialRotors.Split(rotor, in flow, collective, servo.Pedal * rotor.DifferentialCollective * schedule, rotorSpeed, density,
                upperShare, lowerShare, omegaBody, muX, muZ);
            float coaxialDamping = 2f * MathF.Abs(flow.Torque) / MathF.Max(1f, rotorSpeed);
            moment.Y += coaxial.YawMoment - coaxialDamping * omegaBody.Y;
            report.Coaxial = coaxial;
        }
        else
        {
            AntitorqueRotor.Solve(spec.TailRotor, rotor, in flow, disc, airBody, omegaBody, rotorSpeed, servo.Pedal, density,
                damage.LowerRotor, damage.LowerBlades, dt, destroyed, ref state.TailInduced, out state.TailFlow,
                out Vector3 tailForce, out Vector3 tailMoment);
            force += tailForce;
            moment += tailMoment;
            if (!destroyed) moment -= disc * (rotor.RotationDirection * flow.Torque);
        }
        AddAirframe(airframe, damage.Airframe, damage.Tail, density, airBody, omegaBody, flow, destroyed ? 0f : servo.Pedal, ref force, ref moment);
        AddStores(in environment, density, airBody, ref force, ref moment);
        moment += RotorcraftGroundSettling.RotationalDrag(omegaBody, density, new FuselageBox(airframe), airframe.FlatPlate);
        moment -= Vector3.Cross(distribution.Center, force);

        Vector3 forceWorld = attitude.ToWorld(force);
        Vector3 momentWorld = attitude.ToWorld(moment);
        float aerodynamicLoad = Vector3.Dot(force, Vector3.UnitY) / (mass * Gravity);
        report.Overstress = MathF.Max(0f, MathF.Abs(aerodynamicLoad) - airframe.LoadFactorLimit) / airframe.LoadFactorLimit * dt;
        Vector3 linearVelocity = new(velocity.X, velocity.Y, 0f);
        if (!destroyed) LandingGearModel.Actuate(spec.GearSystem, spec.Gear, ref state.Gear, command.GearDown, command.EmergencyGear, damage.Hydraulics,
            rotorSpeed / rotor.NominalSpeed, damage.Gear, dt);
        float gearLoad = 0f;
        GearContactInput contactInput = new()
        {
            Attitude = attitude, Velocity = linearVelocity, AngularVelocity = omega, MassCenter = distribution.Center, Position = position,
            Brake = servo.WheelBrake, Dt = dt
        };
        GearEvents events = GearEvents.None;
        Span<Vector2> normalResponse = stackalloc Vector2[spec.Gear.Length];
        GearContactSolve.Predict(spec.Gear, state.Gear, gear, contactInput, mass, distribution.Inertia, forceWorld, momentWorld, normalResponse);
        Vector3 gearMoment = Vector3.Zero;
        Vector3 frictionForce = Vector3.Zero, frictionMoment = Vector3.Zero;
        Span<Vector3> frictionForces = stackalloc Vector3[spec.Gear.Length];
        Span<float> previousHeat = stackalloc float[spec.Gear.Length];
        for (int i = 0; i < spec.Gear.Length; i++)
        {
            GearSample sample = i < gear.Length ? gear[i] : default;
            contactInput.NormalShift = normalResponse[i].X;
            contactInput.NormalCompliance = normalResponse[i].Y;
            previousHeat[i] = state.Gear.Legs[i].BrakeHeat;
            Vector3 contact = LandingGearModel.Contact(in spec.Gear[i], ref state.Gear.Legs[i], in sample, in contactInput, out Vector3 arm, out float overload, ref events);
            Vector3 contactNormal = new(sample.Normal, 0f);
            Vector3 friction = contact - contactNormal * Vector3.Dot(contact, contactNormal);
            frictionForces[i] = friction;
            frictionForce += friction;
            frictionMoment += Vector3.Cross(arm, friction);
            LandingGearModel.AdvanceWheel(in spec.Gear[i], ref state.Gear.Legs[i], dt);
            report.GearDamage += overload;
            report.GearForces[i] = new Vector2(contact.X, contact.Y);
            forceWorld += contact;
            Vector3 legMoment = Vector3.Cross(arm, contact);
            momentWorld += legMoment;
            gearMoment += legMoment;
            gearLoad += MathF.Max(0f, Vector3.Dot(contact, new Vector3(sample.Normal, 0f)));
        }
        Vector3 freeForce = forceWorld - frictionForce, freeMoment = momentWorld - frictionMoment;
        InertiaSolver contactInertia = distribution.Inertia.Factor();
        Vector2 freeVelocity = velocity + (new Vector2(freeForce.X, freeForce.Y) / mass - new Vector2(0, Gravity)) * dt;
        Vector3 freeRate = omega + contactInertia.WorldRate(in attitude, freeMoment) * dt;
        float frictionShare = ContactDissipation.Scale(freeVelocity, freeRate, mass, attitude, contactInertia,
            new Vector2(frictionForce.X, frictionForce.Y), frictionMoment, dt);
        if (frictionShare < 1f)
        {
            float removed = 1f - frictionShare;
            forceWorld -= frictionForce * removed;
            momentWorld -= frictionMoment * removed;
            gearMoment -= frictionMoment * removed;
            for (int i = 0; i < spec.Gear.Length; i++)
            {
                Vector3 friction = frictionForces[i] * removed;
                report.GearForces[i] -= new Vector2(friction.X, friction.Y);
                ref GearLegState leg = ref state.Gear.Legs[i];
                leg.BrakeHeat = previousHeat[i] + (leg.BrakeHeat - previousHeat[i]) * frictionShare;
            }
        }
        report.GearDamage += Resonate(spec, ref state.Gear, in distribution, attitude, attitude.ToBody(gearMoment), mass, rotorSpeed, damage, dt,
            ref momentWorld, out report.Resonance, ref events);
        report.GearEvents = events | state.Gear.Events;
        state.Gear.Events = GearEvents.None;

        float collectiveLead = destroyed ? 0f : Math.Clamp((command.Collective - servo.Collective) * 1.4f, -.25f, .35f);
        state.Power.Step(spec.Engines, rotor, environment.Master && !destroyed, environment.RotorBrake && !destroyed,
            flow.Torque + (rotorSpeed > .5f ? state.TailFlow.Power / rotorSpeed : 0), density / StandardDensity,
            destroyed ? default : environment.First, destroyed ? default : environment.Second,
            destroyed ? 0f : damage.Gearbox, dt, blades, spec.TailInertia(damage.LowerBlades), collectiveLead);
        if (destroyed || damage.Gearbox <= 0f) state.Power.RotorSpeed = MathF.Max(0f, state.Power.RotorSpeed - SeizureDeceleration * dt);
        if (!destroyed && spec.TailRotor is { } driven)
        {
            float acceleration = (state.Power.RotorSpeed - rotorSpeed) / dt;
            float mainInertia = rotor.Inertia * Math.Clamp(blades, 1f / Math.Max(1, rotor.Blades), 1f);
            float tailInertia = driven.Rotor.Inertia * Math.Clamp(damage.LowerBlades, 1f / Math.Max(1, driven.Rotor.Blades), 1f);
            Vector3 momentumRate = (disc * (mainInertia * rotor.RotationDirection) +
                driven.Axis * (tailInertia * driven.DriveRatio * driven.Rotor.RotationDirection)) * acceleration;
            momentWorld -= attitude.ToWorld(momentumRate);
        }
        RigidBodyRotation.Integrate(ref state.Attitude, ref state.AngularVelocity, in distribution.Inertia, momentWorld, dt);

        float lift = Vector3.Dot(forceWorld, Vector3.UnitY);
        report.Force = new Vector2(forceWorld.X, forceWorld.Y);
        report.Moment = momentWorld;
        report.GearLoad = gearLoad;
        report.WeightOnWheels = gearLoad > mass * Gravity * .05f;
        report.Airspeed = air.Length();
        report.LoadFactor = Vector3.Dot(forceWorld, attitude.Up) / (mass * Gravity);
        report.RotorTorqueRatio = (flow.Torque * rotorSpeed + state.TailFlow.Power) / MathF.Max(1f, spec.Engines.TransmissionLimitWatts);
        report.Vibration = Vibration(rotor, in state, in flow, health, report.Airspeed, lift, mass, icing);
        report.Vibration.Y += report.Resonance;
    }

    internal static float Download(AirframeSpec airframe, float density, float inducedVelocity)
    {
        float wake = inducedVelocity * WakeFactor;
        return .5f * density * airframe.DownloadArea * wake * wake;
    }

    internal static float RotorShare(float health, float blades)
    {
        health = Math.Clamp(health, 0f, 1f);
        return health * health * (2f - health) * Math.Clamp(blades, 0f, 1f);
    }

    internal static float FlapAuthority(float speedShare)
    {
        float square = speedShare * speedShare;
        return Math.Clamp(square * (1f + CentrifugalOnset * CentrifugalOnset) / (square + CentrifugalOnset * CentrifugalOnset), 0f, 1f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector3 DiscNormal(float longitudinal, float lateral) => new RotorDiscFrame(longitudinal, lateral).Up;

    private static void ActuateServos(ref RotorcraftControls servo, in RotorcraftControls command, float hydraulics, float dt)
    {
        float seconds = ServoSeconds + (DamagedServoSeconds - ServoSeconds) * (1f - Math.Clamp(hydraulics, 0f, 1f));
        float gain = 1f - MathF.Exp(-dt / seconds);
        float authority = .35f + .65f * Math.Clamp(hydraulics * 2f, 0f, 1f);
        servo.Collective += (Math.Clamp(command.Collective, 0f, 1f) - servo.Collective) * gain;
        servo.Longitudinal += (Math.Clamp(command.Longitudinal, -authority, authority) - servo.Longitudinal) * gain;
        servo.Lateral += (Math.Clamp(command.Lateral, -authority, authority) - servo.Lateral) * gain;
        servo.Pedal += (Math.Clamp(command.Pedal, -authority, authority) - servo.Pedal) * gain;
        servo.WheelBrake = command.WheelBrake;
    }

    internal static void AddAirframe(AirframeSpec airframe, float integrity, float tailIntegrity, float density, Vector3 airBody, Vector3 omegaBody, in RotorFlow flow, float pedal,
        ref Vector3 force, ref Vector3 moment)
    {
        float q = .5f * density;
        Vector3 plate = airframe.FlatPlate * (1f + .6f * (1f - Math.Clamp(integrity, 0f, 1f)));
        force.X -= q * plate.X * MathF.Abs(airBody.X) * airBody.X;
        force.Y -= q * plate.Y * MathF.Abs(airBody.Y) * airBody.Y;
        force.Z -= q * plate.Z * MathF.Abs(airBody.Z) * airBody.Z;
        float forward = MathF.Max(0f, airBody.X);
        float skew = MathF.Sqrt(airBody.X * airBody.X + airBody.Z * airBody.Z) / MathF.Max(1f, flow.HoverInduced);
        force.Y -= Download(airframe, density, flow.InducedVelocity * Smooth(1f - skew / WakeSkewLimit));
        if (forward > 1f)
        {
            float dynamic = q * forward * forward;
            float alpha = MathF.Atan2(-airBody.Y, forward);
            float stall = airframe.WingStallDegrees * MathF.PI / 180f;
            float wingAlpha = Math.Clamp(alpha + airframe.WingIncidence, -stall, stall);
            force.Y += dynamic * airframe.WingArea * airframe.WingLiftSlope * wingAlpha;
            float tailAlpha = alpha + airframe.StabilizerIncidence + omegaBody.Z * airframe.StabilizerArm / forward;
            float tailHealth = Math.Clamp(tailIntegrity, 0f, 1f);
            float tailLift = dynamic * airframe.StabilizerArea * tailHealth * airframe.TailSlope * Math.Clamp(tailAlpha, -stall, stall);
            moment.Z -= airframe.StabilizerArm * tailLift;
            force.Y += tailLift;
            float sideslip = MathF.Atan2(airBody.Z, forward) + omegaBody.Y * airframe.FinArm / forward;
            float finForce = -dynamic * airframe.FinArea * tailHealth * airframe.TailSlope * Math.Clamp(sideslip - pedal * airframe.RudderAuthority, -stall, stall);
            force.Z += finForce;
            moment.Y += airframe.FinArm * finForce;
        }
    }

    internal static void AddStores(in RotorcraftEnvironment environment, float density, Vector3 airBody, ref Vector3 force, ref Vector3 moment)
    {
        float q = .5f * density;
        Vector3 drag = new(-q * environment.StoresDragArea * MathF.Abs(airBody.X) * airBody.X, 0f,
            -q * environment.StoresSideArea * MathF.Abs(airBody.Z) * airBody.Z);
        force += drag;
        moment += Vector3.Cross(environment.StoresDragCentre, drag);
    }

    private static float Resonate(RotorcraftSpec spec, ref LandingGearState gear, in RotorcraftMass distribution, Attitude attitude, Vector3 gearMomentBody,
        float mass, float rotorSpeed, RotorcraftDamage damage, float dt, ref Vector3 momentWorld, out float amplitude, ref GearEvents events)
    {
        amplitude = 0f;
        GearSystemSpec system = spec.GearSystem;
        RotorSpec rotor = spec.Rotor;
        float kPitch = 0f, cPitch = 0f, kRoll = 0f, cRoll = 0f, ground = 0f, pitchLimit = float.MaxValue, rollLimit = float.MaxValue, reference = 0f;
        int loaded = 0;
        for (int i = 0; i < spec.Gear.Length; i++)
        {
            ref readonly GearLeg leg = ref spec.Gear[i];
            ref readonly GearLegState legState = ref gear.Legs[i];
            reference += leg.Strut.StaticLoad * leg.Strut.Travel;
            if (!(legState.Load > 0f)) continue;
            loaded++;
            float motionShare=LandingGearModel.StrokeTangent(in leg,legState.Position,legState.Stroke).Y;
            float leverage=MathF.Max(.0001f,motionShare*motionShare);
            float strut = leg.Strut.Stiffness(legState.Stroke)/leverage, tyre = leg.Tyre.Stiffness;
            float k = strut * tyre / (strut + tyre), c = leg.Strut.CompressionDamping/leverage;
            Vector3 r = leg.Mount - distribution.Center;
            kPitch += k * r.X * r.X; cPitch += c * r.X * r.X;
            kRoll += k * r.Z * r.Z; cRoll += c * r.Z * r.Z;
            ground = MathF.Max(ground, -(r.Y - leg.Tyre.Radius));
            float unload = MathF.Max(legState.Stroke*motionShare, 1e-3f) + legState.Load / tyre;
            if (MathF.Abs(r.X) > .1f) pitchLimit = MathF.Min(pitchLimit, unload / MathF.Abs(r.X));
            if (MathF.Abs(r.Z) > .1f) rollLimit = MathF.Min(rollLimit, unload / MathF.Abs(r.Z));
        }
        if (loaded < 2 || !(kRoll > 0f) || !(kPitch > 0f))
        {
            gear.Resonance = new GroundResonanceState { PreviousPitchMoment = gearMomentBody.Z, PreviousRollMoment = gearMomentBody.X };
            return 0f;
        }
        float hub = rotor.Hub.Y - distribution.Center.Y + ground, hub2 = hub * hub;
        InertiaTensor inertia = distribution.Inertia;
        float pitchInertia = inertia.Diagonal.Z + mass * ground * ground, rollInertia = inertia.Diagonal.X + mass * ground * ground;
        var input = new GroundResonanceInput
        {
            MassX = pitchInertia / hub2, StiffnessX = kPitch / hub2, DampingX = cPitch / hub2, LimitX = pitchLimit < float.MaxValue ? pitchLimit * hub : 0f,
            MassY = rollInertia / hub2, StiffnessY = kRoll / hub2, DampingY = cRoll / hub2, LimitY = rollLimit < float.MaxValue ? rollLimit * hub : 0f,
            RotorSpeed = rotorSpeed * rotor.RotationDirection, RotorCount = rotor.Rotors, Blades = rotor.Blades, BladeInertia = system.BladeInertia, BladeFirstMoment = system.BladeFirstMoment,
            LagFrequencyShare = system.LagFrequencyShare,
            LagDamping0 = system.LagDamping * Math.Clamp(damage.UpperRotor, 0f, 1f), LagDamping1 = system.LagDamping * Math.Clamp(damage.LowerRotor, 0f, 1f),
            Excitation = new Vector2(-(gearMomentBody.Z - gear.Resonance.PreviousPitchMoment), gearMomentBody.X - gear.Resonance.PreviousRollMoment) / hub
        };
        float energy = GroundResonance.Step(ref gear.Resonance, in input, dt, out Vector2 hubForce);
        gear.Resonance.PreviousPitchMoment = gearMomentBody.Z;
        gear.Resonance.PreviousRollMoment = gearMomentBody.X;
        Vector3 armHub = rotor.Hub - distribution.Center;
        momentWorld += attitude.ToWorld(Vector3.Cross(armHub, new Vector3(hubForce.X, 0f, hubForce.Y)));
        amplitude = MathF.Max(input.LimitX > 0f ? MathF.Abs(gear.Resonance.X) / input.LimitX : 0f, input.LimitY > 0f ? MathF.Abs(gear.Resonance.Y) / input.LimitY : 0f);
        if (!(energy > 0f)) return 0f;
        events |= GearEvents.Resonance;
        return energy / MathF.Max(1f, reference);
    }

    private static Vector3 Vibration(RotorSpec rotor, in RotorcraftState state, in RotorFlow flow, float health, float airspeed, float lift, float mass, float icing)
    {
        float speedRatio = state.Power.RotorSpeed / rotor.NominalSpeed;
        float loading = Math.Clamp(flow.Thrust / MathF.Max(1f, mass * Gravity), 0f, 2f);
        float transition = flow.TransverseFlow * .55f + MathF.Exp(-MathF.Pow((airspeed - 1.4f * MathF.Max(1f, flow.HoverInduced)) / MathF.Max(1f, flow.HoverInduced), 2f)) * .25f;
        float highSpeed = MathF.Max(0f, flow.AdvanceRatio - .25f) * 3f;
        float blade = speedRatio * (.15f + .35f * loading) * (1f + transition + highSpeed + flow.StallFraction * 2f + flow.VortexRing * 2.5f);
        float imbalance = speedRatio * ((1f - health) * 2.2f + icing * icing * .45f);
        float buffet = flow.VortexRing + flow.StallFraction + flow.TransverseFlow * .18f;
        return new Vector3(blade, imbalance, buffet);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
