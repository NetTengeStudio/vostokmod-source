using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal struct PilotInput
{
    internal float Stick, Collective, Pedal;
    internal bool Hover, TurnAround, Brake, Unaugmented, GearDown, EmergencyGear, Rockets, Cannon;
    internal byte Salvo;
}

internal struct FlightControlState
{
    internal float Lever, TurnTarget, TrimLongitudinal, TrimLateral, TrimPedal, LiftIntegral, HeldTilt, HoverHeight, HoverPosition, HoverHeading, HoverTilt, HoverAssist, Stick, Pedal, CommandTilt;
    internal StopPlan HorizontalPlan, VerticalPlan;
    internal bool LeverHeld;
    internal bool CommandKnown, Turning, TurnHeld, Hovering, CapturingHeight, CapturingPosition, HoldingPosition, HoldingHeading, Landed;
}

internal static class RotorcraftFlightControl
{
    internal const float RotorSpeedFloor = .96f;
    private const float HoverRateGain = 1.5f, HoverRateIntegral = .15f, HoverHeightGain = .25f, VerticalAuthority = .5f * RotorcraftFlightModel.Gravity, PlanAuthority = .75f, TrimRate = .25f, TrimLimit = .6f, TurnSlowdown = .6f, TurnMinimumRate = .15f, TurnDone = .02f, BankSpeed = 15f, UnaugmentedDamping = .3f, StickDeadband = .05f, HoldSpeed = 14f;

    internal static bool AutomationAvailable(FlightControlSpec spec, float hydraulics) =>
        hydraulics >= spec.AutomationHydraulics;

    private static float BladeLift(RotorSpec rotor, in RotorcraftDamage damage, float icing)
    {
        return RotorcraftFlightModel.RotorShare(rotor.Health(in damage), rotor.BladeShare(in damage)) * (1f - .10f * Math.Clamp(icing, 0f, 1f));
    }

    private static float Lever(RotorSpec rotor, float pitch) => Math.Clamp((pitch - rotor.CollectiveMinimum) / (rotor.CollectiveMaximum - rotor.CollectiveMinimum), 0f, 1f);

    private static float LiftCollective(RotorSpec rotor, in RotorcraftState state, in RotorcraftEnvironment environment, in RotorcraftDamage damage, float mass, float acceleration)
    {
        float lift = BladeLift(rotor, damage, environment.Icing);
        float tip = state.Power.RotorSpeed * rotor.Radius;
        float density = MathF.Max(.05f, environment.Density);
        float thrust = mass * (RotorcraftFlightModel.Gravity + acceleration) / MathF.Max(.05f, lift * state.Attitude.Up.Y);
        return Lever(rotor, RotorAerodynamics.CollectiveForThrust(rotor, thrust, tip, density, state.Flow.AdvanceRatio, state.Flow.InflowRatio));
    }

    private static float PoweredCollective(RotorcraftSpec vehicle, in RotorcraftState state, in RotorcraftEnvironment environment, in RotorcraftDamage damage)
    {
        float thrust = PoweredThrust(vehicle, in state, in environment, in damage);
        if (!(thrust > 0f)) return 0f;
        RotorSpec rotor = vehicle.Rotor;
        return Lever(rotor, RotorAerodynamics.CollectiveForThrust(rotor, thrust, state.Power.RotorSpeed * rotor.Radius, MathF.Max(.05f, environment.Density), state.Flow.AdvanceRatio, state.Flow.InflowRatio));
    }

    private static float RotorPowerAvailable(RotorcraftSpec vehicle, in RotorcraftState state, in RotorcraftEnvironment environment, in RotorcraftDamage damage)
    {
        float ratio = state.Power.RotorSpeed / vehicle.Rotor.NominalSpeed;
        float readiness = Math.Clamp((ratio - vehicle.Controls.AutomationRotorShare) / (RotorSpeedFloor - vehicle.Controls.AutomationRotorShare), 0f, 1f);
        float available = state.Power.AvailableRotorPower(vehicle.Engines, environment.Density / 1.225f, environment.First, environment.Second, damage.Gearbox) * readiness;
        available = MathF.Max(0, available - MathF.Max(0, state.TailFlow.Power));
        float health = vehicle.Rotor.Health(in damage);
        float penalty = (1f + 1.5f * (1f - health)) * vehicle.Rotor.BladeShare(in damage);
        return available > 0f && penalty > 0f ? available / penalty : 0f;
    }

    private static float InflowVelocity(RotorSpec rotor, in RotorcraftState state) =>
        MathF.Max(.5f, state.Flow.ClimbRatio * state.Power.RotorSpeed * rotor.Radius + rotor.InducedFactor * rotor.InterferenceFactor * state.Induced);

    private static float PoweredThrust(RotorcraftSpec vehicle, in RotorcraftState state, in RotorcraftEnvironment environment, in RotorcraftDamage damage)
    {
        RotorSpec rotor = vehicle.Rotor;
        float available = RotorPowerAvailable(vehicle, in state, in environment, in damage);
        if (!(available > 0f)) return 0f;
        float tip = state.Power.RotorSpeed * rotor.Radius;
        float density = MathF.Max(.05f, environment.Density);
        float mu = state.Flow.AdvanceRatio;
        float profile = density * rotor.Area * tip * tip * tip * rotor.Solidity * rotor.ProfileDrag * .125f * (1f + 4.65f * mu * mu);
        profile = MathF.Max(profile, state.Flow.ProfilePower);
        return MathF.Max(0f, available - profile) / InflowVelocity(rotor, in state);
    }

    private static float HoldSpare(RotorcraftSpec vehicle, in RotorcraftState state, in RotorcraftEnvironment environment, in RotorcraftDamage damage, float mass, out float holdThrust)
    {
        float lift = BladeLift(vehicle.Rotor, damage, environment.Icing) * MathF.Max(0f, state.Attitude.Up.Y);
        holdThrust = lift > 0f ? (mass * RotorcraftFlightModel.Gravity + RotorcraftFlightModel.Download(vehicle.Airframe, MathF.Max(.05f, environment.Density), state.Flow.InducedVelocity)) / lift : 0f;
        if (!(lift > 0f) || !(state.Flow.Thrust > 0f)) return 0f;
        float climb = state.Flow.ClimbRatio * state.Power.RotorSpeed * vehicle.Rotor.Radius;
        float induced = MathF.Max(0f, state.Flow.Power - state.Flow.ProfilePower - state.Flow.Thrust * climb);
        float holdPower = state.Flow.ProfilePower + induced * MathF.Pow(holdThrust / state.Flow.Thrust, 1.5f);
        return RotorPowerAvailable(vehicle, in state, in environment, in damage) - holdPower;
    }

    internal static float LiftReserve(RotorcraftSpec vehicle, in RotorcraftState state, in RotorcraftEnvironment environment, in RotorcraftDamage damage, float mass)
    {
        float spare = HoldSpare(vehicle, in state, in environment, in damage, mass, out float holdThrust);
        if (!(spare > 0f) || !(holdThrust > 0f)) return 0f;
        float excess = spare * 2f / (3f * InflowVelocity(vehicle.Rotor, in state)) * RotorcraftFlightModel.Gravity / holdThrust;
        return PlanAuthority * Math.Clamp(excess, 0f, VerticalAuthority);
    }

    internal static float DescentLimit(RotorcraftSpec vehicle, in RotorcraftState state, in RotorcraftEnvironment environment, in RotorcraftDamage damage, float mass, float braking)
    {
        float touchdown = vehicle.Controls.TouchdownRate;
        float height = MathF.Max(0f, environment.GroundClearance - vehicle.HubAboveWheels);
        float spare = HoldSpare(vehicle, in state, in environment, in damage, mass, out float holdThrust);
        float ideal = holdThrust * state.Flow.HoverInduced;
        RotorSpec rotor = vehicle.Rotor;
        float sustainable = ideal > 0f ? RotorAerodynamics.SustainableDescent(rotor.InducedFactor * rotor.InterferenceFactor, spare / ideal) * state.Flow.HoverInduced : 0f;
        if (!(braking > 0f)) return MathF.Max(touchdown, MathF.Min(sustainable, touchdown));
        float lag = braking / HoverRateGain;
        float arrest = MathF.Sqrt(lag * lag + touchdown * touchdown + 2f * braking * height) - lag;
        return MathF.Max(touchdown, MathF.Min(arrest, sustainable));
    }

    internal static float Follow(float current, float target, float seconds, float dt) =>
        current + (Math.Clamp(target, -1f, 1f) - current) * (1f - MathF.Exp(-dt / MathF.Max(1e-3f, seconds)));

    internal static float Shape(float value, float expo) => value * (1f - expo) + value * value * value * expo;

    internal static RotorcraftControls Command(RotorcraftSpec vehicle, ref FlightControlState control, in PilotInput pilot, in RotorcraftState state,
        in RotorcraftEnvironment environment, in RotorcraftDamage damage, float mass, Vector2 velocity, Vector2 position, bool weightOnWheels, float dt, CinematicFlightTarget guidance = default)
    {
        float altitude = position.Y;
        FlightControlSpec spec = vehicle.Controls;
        RotorcraftControls command = default;
        control.Stick = Follow(control.Stick, pilot.Stick, spec.StickSeconds, dt);
        control.Pedal = Follow(control.Pedal, pilot.Pedal, spec.PedalSeconds, dt);
        PilotInput input = pilot;
        input.Unaugmented |= !AutomationAvailable(spec, damage.Hydraulics);
        input.Stick = Shape(control.Stick, spec.Expo);
        input.Pedal = Shape(control.Pedal, spec.Expo);
        Attitude attitude = state.Attitude;
        Vector3 rates = attitude.ToBody(state.AngularVelocity);
        float pilotLever = Math.Clamp(input.Collective, -1f, 1f) * spec.CollectiveRate * dt;
        bool guidanceTakeoff = guidance.Active && !guidance.Landing && (guidance.Velocity.Y > .05f || guidance.Acceleration.Y > .05f);
        if (weightOnWheels && input.Collective <= 0f && !guidanceTakeoff) control.Landed = true;
        if (input.Collective > StickDeadband || guidanceTakeoff) control.Landed = false;
        bool takeoff = input.Hover && weightOnWheels && (input.Collective > 0f || guidanceTakeoff);
        bool hovering = input.Hover && !pilot.Unaugmented && !control.Landed && (!weightOnWheels || takeoff);
        if (hovering && !control.Hovering)
        {
            control.LiftIntegral = 0f;
            control.HoverHeight = altitude;
            control.HoverPosition = position.X;
            control.VerticalPlan = control.HorizontalPlan = default;
            control.HoverHeading = attitude.Heading; control.HoldingHeading = true;
            control.CapturingPosition = true;
            control.HoldingPosition = false;
        }
        control.Hovering = hovering;
        if (hovering)
        {
            float demand = Math.Clamp(input.Collective, -1f, 1f);
            bool guided = guidance.Active && !input.Unaugmented;
            bool moving = guided || MathF.Abs(demand) > StickDeadband;
            float rise = LiftReserve(vehicle, in state, in environment, in damage, mass), fall = PlanAuthority * VerticalAuthority;
            float descent = DescentLimit(vehicle, in state, in environment, in damage, mass, rise);
            ref StopPlan plan = ref control.VerticalPlan;
            if (!plan.Known || control.LeverHeld && !moving)
            {
                control.HoverHeight = altitude;
                plan.Begin(velocity.Y, 0f);
            }
            control.LeverHeld = moving;
            if (moving)
            {
                float target = guided ? Math.Clamp(guidance.Velocity.Y, -descent, spec.ClimbRate) : demand * (demand > 0f ? spec.ClimbRate : descent);
                float gentle = MathF.Max(rise, spec.TouchdownRate * HoverRateGain);
                float limit = target > plan.Speed ? gentle : plan.Speed > 0f ? fall : plan.Speed > -spec.TouchdownRate ? gentle : rise;
                float next = plan.Speed + Math.Clamp(target - plan.Speed, -limit * dt, limit * dt);
                plan.Acceleration = guided ? Math.Clamp(guidance.Acceleration.Y, -fall, rise) : (next - plan.Speed) / dt;
                plan.Speed = next;
                control.HoverHeight = altitude;
                control.CapturingHeight = true;
            }
            else
            {
                float limit = plan.Speed < 0f ? MathF.Max(rise, spec.TouchdownRate * HoverRateGain) : fall;
                plan.Step(ref control.HoverHeight, limit, limit * HoverRateGain, limit * HoverRateGain, dt);
                if (plan.Settled) control.CapturingHeight = false;
            }
            float wanted = Math.Clamp(plan.Speed + (moving ? 0f : (control.HoverHeight - altitude) * HoverHeightGain), -descent, spec.ClimbRate);
            float rateError = wanted - velocity.Y;
            float ceiling = PoweredCollective(vehicle, in state, in environment, damage);
            float requestedAcceleration = plan.Acceleration + HoverRateGain * rateError + control.LiftIntegral;
            float acceleration = Math.Clamp(requestedAcceleration, -VerticalAuthority, VerticalAuthority);
            float requested = LiftCollective(vehicle.Rotor, in state, in environment, damage, mass, acceleration);
            if ((guided || !control.CapturingHeight) && (requested < ceiling || rateError < 0f) && (requested > 0f || rateError > 0f) &&
                (requestedAcceleration < VerticalAuthority || rateError < 0f) &&
                (requestedAcceleration > -VerticalAuthority || rateError > 0f))
                control.LiftIntegral = Math.Clamp(control.LiftIntegral + HoverRateIntegral * rateError * dt,
                    -RotorcraftFlightModel.Gravity, RotorcraftFlightModel.Gravity);
            control.Lever = Math.Clamp(requested, 0f, ceiling);
        }
        else
        {
            control.CapturingHeight = false;
            control.VerticalPlan = default;
            control.LiftIntegral = 0f;
            control.Lever = Math.Clamp(control.Lever + (input.Hover && control.Landed ? -spec.CollectiveRate * dt : pilotLever), 0f, 1f);
        }
        command.Collective = control.Lever;
        command.GearDown = input.GearDown;
        command.EmergencyGear = input.EmergencyGear;
        command.WheelBrake = input.Brake && weightOnWheels ? 1f : 0f;

        float heading = attitude.Heading;
        if (input.TurnAround && !control.TurnHeld && !control.Turning)
        {
            control.TurnTarget = MathF.Round((heading + MathF.PI) / MathF.PI) * MathF.PI;
            control.Turning = true;
        }
        control.TurnHeld = input.TurnAround;
        if (MathF.Abs(input.Pedal) > .05f) control.Turning = false;
        float yawRate = input.Pedal * spec.YawRate;
        float bank = 0f;
        if (control.Turning)
        {
            float error = MathHelper.WrapAngle(control.TurnTarget - heading);
            if (MathF.Abs(error) < TurnDone) control.Turning = false;
            else
            {
                yawRate = -MathF.Sign(error) * spec.YawRate * Math.Clamp(MathF.Abs(error) / TurnSlowdown, TurnMinimumRate, 1f);
                bank = MathF.Sign(yawRate) * spec.MaximumBank * Math.Clamp(MathF.Abs(velocity.X) / BankSpeed, 0f, 1f);
            }
        }
        if (hovering && !input.Unaugmented)
        {
            if (guidance.Active)
            {
                control.HoverHeading = guidance.Heading;
                control.HoldingHeading = true;
                control.Turning = false;
                yawRate = -Math.Clamp(MathHelper.WrapAngle(guidance.Heading - heading) * spec.YawGain, -spec.YawRate, spec.YawRate);
                bank = MathF.Sign(yawRate) * MathF.Min(spec.MaximumBank, MathF.Atan2(MathF.Abs(velocity.X * yawRate), RotorcraftFlightModel.Gravity));
            }
            else if (control.Turning || MathF.Abs(input.Pedal) > StickDeadband)
            { control.HoverHeading = heading; control.HoldingHeading = false; }
            else
            {
                if (!control.HoldingHeading) { control.HoverHeading = heading; control.HoldingHeading = true; }
                yawRate = -Math.Clamp(MathHelper.WrapAngle(control.HoverHeading - heading) * spec.YawGain, -spec.YawRate, spec.YawRate);
            }
        }
        else control.HoldingHeading = false;
        bool grounded = weightOnWheels && command.Collective < .3f;
        if (!grounded) control.TrimPedal = Math.Clamp(control.TrimPedal + TrimRate * spec.YawGain * (yawRate - rates.Y) * dt, -TrimLimit, TrimLimit);
        else control.TrimPedal = 0f;
        command.Pedal = grounded && MathF.Abs(input.Pedal) < .05f && !control.Turning
            ? 0f : Math.Clamp(control.TrimPedal + spec.YawGain * (yawRate - rates.Y), -1f, 1f);

        bool stickFree = MathF.Abs(input.Stick) < StickDeadband;
        if (!stickFree || weightOnWheels) control.HeldTilt = -attitude.ScreenTilt;
        float speedShare = Smooth(MathF.Abs(velocity.X) / HoldSpeed);
        float tilt = stickFree ? Math.Clamp(control.HeldTilt, -spec.MaximumTilt, spec.MaximumTilt) * speedShare
            : Math.Clamp(input.Stick, -1f, 1f) * spec.MaximumTilt;
        if (hovering && !input.Unaugmented)
        {
            float assistTarget = Smooth((1f - MathF.Abs(input.Stick)) / (1f - StickDeadband));
            float seconds = assistTarget < control.HoverAssist ? spec.AssistReleaseSeconds : spec.AssistReturnSeconds;
            control.HoverAssist += (assistTarget - control.HoverAssist) * (1f - MathF.Exp(-dt / seconds));
            float planLimit = PlanAuthority * RotorcraftFlightModel.Gravity * MathF.Tan(spec.HoverTiltLimit);
            if (!stickFree || weightOnWheels || !control.HorizontalPlan.Known)
            {
                control.HoverPosition = position.X;
                control.HorizontalPlan.Begin(velocity.X, control.CommandKnown ? RotorcraftFlightModel.Gravity * MathF.Tan(control.CommandTilt) : 0f);
            }
            if (stickFree && !weightOnWheels && !control.HorizontalPlan.Settled)
            {
                float travelled = position.X;
                control.HorizontalPlan.Step(ref travelled, planLimit, spec.PlanJerk, spec.SettleJerk, dt);
                control.HoverPosition = position.X;
            }
            control.HoldingPosition = stickFree && !weightOnWheels && control.HorizontalPlan.Settled;
            control.CapturingPosition = !control.HoldingPosition;
            float targetSpeed = guidance.Active ? Math.Clamp(guidance.Velocity.X, -vehicle.Airframe.NeverExceedSpeed, vehicle.Airframe.NeverExceedSpeed) :
                stickFree ? Math.Clamp(control.HorizontalPlan.Speed + (control.HoverPosition - position.X) * spec.HoverPositionGain, -HoldSpeed, HoldSpeed) : 0f;
            float speedError = targetSpeed - velocity.X;
            float feedforward = MathF.Atan((guidance.Active ? guidance.Acceleration.X : control.HorizontalPlan.Acceleration) / RotorcraftFlightModel.Gravity);
            float requestedTilt = feedforward + control.HoverTilt + spec.HoverSpeedGain * speedError;
            if ((guidance.Active || control.HoldingPosition) && (MathF.Abs(requestedTilt) < spec.HoverTiltLimit || MathF.Sign(speedError) != MathF.Sign(requestedTilt)))
                control.HoverTilt = Math.Clamp(control.HoverTilt + spec.HoverDriftIntegral * speedError * dt, -spec.HoverTiltLimit, spec.HoverTiltLimit);
            float assistTilt = Math.Clamp(requestedTilt, -spec.HoverTiltLimit, spec.HoverTiltLimit);
            if (stickFree) tilt = 0f;
            tilt += assistTilt * control.HoverAssist;
        }
        else
        {
            control.HoverTilt = control.HoverAssist = 0f;
            control.HoldingPosition = control.CapturingPosition = false;
            control.HorizontalPlan = default;
        }
        if (weightOnWheels && command.Collective < .3f && MathF.Abs(input.Stick) < .05f)
        {
            control.CommandKnown = false;
            command.Longitudinal = command.Lateral = 0f;
            control.TrimLongitudinal = control.TrimLateral = 0f;
            return command;
        }
        if (input.Unaugmented)
        {
            control.CommandKnown = false;
            Vector3 push = attitude.ToBody(new Vector3(MathF.Sin(tilt), 0f, 0f)) / MathF.Max(.05f, MathF.Sin(spec.MaximumTilt));
            command.Longitudinal = Math.Clamp(push.X + UnaugmentedDamping * spec.RateGain * rates.Z, -1f, 1f);
            command.Lateral = Math.Clamp(-push.Z + UnaugmentedDamping * spec.RateGain * rates.X, -1f, 1f);
            return command;
        }
        if (!control.CommandKnown) { control.CommandTilt = -attitude.ScreenTilt; control.CommandKnown = true; }
        float slew = spec.AttitudeRate * dt;
        control.CommandTilt += Math.Clamp(tilt - control.CommandTilt, -slew, slew);
        tilt = control.CommandTilt;
        Vector3 desired = new(MathF.Sin(tilt) * MathF.Cos(bank), MathF.Cos(tilt) * MathF.Cos(bank), MathF.Sin(bank));
        Vector3 errorBody = attitude.ToBody(attitude.UpError(desired));
        float rollRate = Math.Clamp(spec.AttitudeGain * errorBody.X, -spec.AttitudeRate, spec.AttitudeRate);
        float pitchRate = Math.Clamp(spec.AttitudeGain * errorBody.Z, -spec.AttitudeRate, spec.AttitudeRate);
        if (!weightOnWheels)
        {
            control.TrimLongitudinal = Math.Clamp(control.TrimLongitudinal - TrimRate * errorBody.Z * dt, -TrimLimit, TrimLimit);
            control.TrimLateral = Math.Clamp(control.TrimLateral - TrimRate * errorBody.X * dt, -TrimLimit, TrimLimit);
        }
        command.Longitudinal = Math.Clamp(control.TrimLongitudinal - spec.RateGain * (pitchRate - rates.Z), -1f, 1f);
        command.Lateral = Math.Clamp(control.TrimLateral - spec.RateGain * (rollRate - rates.X), -1f, 1f);
        return command;
    }

    private static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
