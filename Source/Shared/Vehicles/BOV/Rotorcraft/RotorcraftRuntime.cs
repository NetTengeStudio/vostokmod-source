using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal sealed class RotorcraftRuntime
{
    internal const float InputLease = .4f;
    internal readonly RotorcraftSpec Spec;
    internal RotorcraftState State;
    internal RotorcraftMass Mass;
    internal FlightControlState Control;
    internal PilotInput Input;
    internal CinematicFlightLease Cinematic;
    internal bool RemoteCinematic;
    internal bool CinematicControlled => Cinematic.Active || RemoteCinematic;
    internal RotorcraftReport Report;
    internal RotorcraftImpact PendingImpact;
    internal RotorcraftWreckState Wreck;
    internal RotorcraftLifecycle Lifecycle;
    internal RestMotion RestMotion;
    internal Accelerometer Accelerometer;
    internal float RotorPhase, TailPhase;

    internal float PhaseAt(int index) => index == 1 && Spec.TailRotor != null ? TailPhase : RotorPhase * Spec.RotationRatio(index);

#if CLIENT
    private Attitude previousPresentation, currentPresentation, interpolatedPresentation;
    private float interpolationFraction = float.NaN;
    private bool presentationSampled;
    internal Attitude PresentationAttitude(float fraction)
    {
        if (!presentationSampled) return State.Attitude;
        if (interpolationFraction == fraction) return interpolatedPresentation;
        Attitude attitude = new()
        {
            Forward = Vector3.Lerp(previousPresentation.Forward, currentPresentation.Forward, fraction),
            Up = Vector3.Lerp(previousPresentation.Up, currentPresentation.Up, fraction)
        };
        attitude.Orthonormalize();
        interpolationFraction = fraction;
        return interpolatedPresentation = attitude;
    }
#endif

    internal void AdvanceRotorPhase(float dt)
    {
#if CLIENT
        previousPresentation = presentationSampled ? currentPresentation : State.Attitude;
        currentPresentation = State.Attitude;
        presentationSampled = true;
        interpolationFraction = float.NaN;
#endif
        float advance = State.Power.RotorSpeed * dt;
        RotorPhase = (RotorPhase + advance) % MathF.Tau;
        if (Spec.TailRotor != null) TailPhase = MathHelper.WrapAngle(TailPhase + advance * Spec.RotationRatio(1));
    }
    private float worldScale = 1f;
    internal float WorldScale
    {
        get => worldScale;
        set
        {
            if (!(value > 0f) || !float.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
            worldScale = value;
        }
    }
    internal void SyncWorldScale(float itemScale, float nominalScale) => WorldScale = itemScale / nominalScale;

    internal Vector3 WorldOffset(Vector3 point) => State.Attitude.ToWorld(point - Mass.Center) * WorldScale;
    internal Vector3 WorldModelOffset(Vector3 point) => WorldOffset(point-Spec.Airframe.CenterOfMass);
    internal float LowestWheelOffset
    {
        get
        {
            float lowest = 0f;
            for (int i = 0; i < Spec.Gear.Length; i++)
            {
                ref readonly GearLeg leg = ref Spec.Gear[i];
                ref readonly GearLegState state = ref State.Gear.Legs[i];
                Vector3 wheel = State.Attitude.ToWorld(LandingGearModel.WheelCentre(leg, state.Position, state.Stroke) - Mass.Center);
                lowest = MathF.Min(lowest, wheel.Y - leg.WheelRadius);
            }
            return lowest;
        }
    }

    internal RotorcraftTurbulence Turbulence;
    internal readonly AircraftStoresState Stores = new();
    internal CountermeasureState Countermeasures;
    internal float InputAge = float.MaxValue, ExpectedTilt, WrittenTiltRate, RemoteAge;
    private Attitude remoteAttitude;
    private Vector3 remoteAngularVelocity;
    internal ushort InputOwner;
    internal uint InputSequence, Revision, LostSections, GearHits, BladeClashes;
    internal float GearHealth = 1f, DiagnosticClock, RotorIcing;
    internal QuietClock ParkedQuiet;
    internal uint RemoteTick, RemoteEpoch;
    internal bool RemoteTickKnown;
    internal Vector2 LastPosition, LastVelocity;
    internal float LastStep;
    internal bool Synced, Seated, Tracked, MassBound, GearDown = true, Ejected, SectionsObserved, AutomationAvailable = true;
    internal byte UpperBlades, LowerBlades;

    internal byte Blades(int rotor) => rotor == 0 ? UpperBlades : LowerBlades;

    internal void SetBlades(int rotor, byte mask)
    {
        mask &= RotorBlades.Full(Spec.RotorAt(rotor).Blades);
        if (Blades(rotor) == mask) return;
        if (rotor == 0) UpperBlades = mask; else LowerBlades = mask;
        Revision++;
    }

    internal RotorcraftRuntime(RotorcraftSpec spec, uint seed)
    {
        Spec = spec;
        State = RotorcraftState.Parked(spec);
        Turbulence.Seed(seed);
        Stores.Fill(spec.Stores);
        Countermeasures = CountermeasureState.Filled(spec.Countermeasures);
        UpperBlades = RotorBlades.Full(spec.Rotor.Blades);
        LowerBlades = RotorBlades.Full(spec.RotorAt(1).Blades);
        PayloadMoments payload = Payload;
        Mass = RotorcraftMass.Compose(spec.Airframe, spec.Airframe.EmptyMassKg + spec.Airframe.FuelMassKg + payload.Mass,
            payload.FirstMoment, payload.Inertia, payload.Products);
    }

    internal PayloadMoments Payload => PayloadMoments.Sum(PayloadMoments.Sum(AircraftStores.Payload(Spec.Stores, Stores), AirframeSections.Detached(Spec.Sections, LostSections)),
        LandingGearModel.Payload(Spec.Gear, in State.Gear));

    internal bool HasPilot => InputAge < InputLease;
    private const float PoseReckonSeconds = .25f;

    internal bool CanAcceptRemote(uint epoch, uint tick)
    {
        if (epoch == 0) return false;
        if (!RemoteTickKnown) return true;
        if (epoch != RemoteEpoch) return unchecked((short)((epoch >> 16) - (RemoteEpoch >> 16))) > 0;
        return unchecked((int)(tick - RemoteTick)) > 0;
    }

    internal void AcceptedRemote(uint epoch, uint tick)
    {
        RemoteEpoch = epoch; RemoteTick = tick; RemoteTickKnown = true;
        CaptureRemotePose();
    }

    internal void CaptureRemotePose()
    {
        remoteAttitude = State.Attitude;
        remoteAngularVelocity = State.AngularVelocity;
        RemoteAge = 0f;
    }

    internal void FollowRemote(float bodyTilt, float heading, float dt)
    {
        if (!RemoteTickKnown) State.Attitude = Attitude.FromAngles(bodyTilt, 0f, heading);
        else
        {
            RemoteAge += dt;
            State.Attitude = remoteAttitude;
            State.Attitude.Integrate(remoteAngularVelocity, MathF.Min(RemoteAge, PoseReckonSeconds));
        }
        Synced = false;
    }

    internal void Reconcile(RotorcraftRuntime authority)
    {
        const float RotorCorrection = .25f, GasGeneratorCorrection = .3f;
        ref RotorcraftPowertrain local = ref State.Power;
        ref readonly RotorcraftPowertrain remote = ref authority.State.Power;
        local.RotorSpeed += (remote.RotorSpeed - local.RotorSpeed) * RotorCorrection;
        local.Engine0.Mode = remote.Engine0.Mode;
        local.Engine1.Mode = remote.Engine1.Mode;
        local.Engine0.GasGenerator += (remote.Engine0.GasGenerator - local.Engine0.GasGenerator) * GasGeneratorCorrection;
        local.Engine1.GasGenerator += (remote.Engine1.GasGenerator - local.Engine1.GasGenerator) * GasGeneratorCorrection;
        State.Attitude = authority.State.Attitude;
        State.AngularVelocity = authority.State.AngularVelocity;
        GearDown = authority.GearDown;
        State.Gear.Pressure = authority.State.Gear.Pressure;
        State.Gear.Selector = authority.State.Gear.Selector;
        State.Gear.EmergencyUsed = authority.State.Gear.EmergencyUsed;
        State.Gear.EmergencyCharge = authority.State.Gear.EmergencyCharge;
        for (int i = 0; i < Spec.Gear.Length; i++)
        {
            ref GearLegState leg = ref State.Gear.Legs[i];
            ref readonly GearLegState source = ref authority.State.Gear.Legs[i];
            leg.WheelAngle = source.WheelAngle; leg.WheelRate = source.WheelRate;
            leg.Position = source.Position; leg.Locks = source.Locks; leg.Faults = source.Faults; leg.BrakeHeat = source.BrakeHeat;
        }
        Ejected = authority.Ejected;
        UpperBlades = authority.UpperBlades;
        LowerBlades = authority.LowerBlades;
        Control = authority.Control;
        RemoteCinematic = authority.RemoteCinematic;
        State.TailInduced = authority.State.TailInduced;
        State.TailFlow = authority.State.TailFlow;
        RotorPhase = authority.RotorPhase;
        TailPhase = authority.TailPhase;
        authority.Stores.Rounds.AsSpan().CopyTo(Stores.Rounds);
        Stores.NextMissile = authority.Stores.NextMissile; Stores.NextRocket = authority.Stores.NextRocket;
        Stores.ReconcileChoices(authority.Stores);
        Countermeasures = authority.Countermeasures;
    }

    internal bool Accept(ushort owner, uint sequence, in PilotInput input, uint? ownerEpoch = null)
    {
        if (owner == 0 || ownerEpoch.HasValue && ownerEpoch.Value != Stores.SalvoEpoch ||
            owner == InputOwner && unchecked((int)(sequence - InputSequence)) <= 0) return false;
        InputOwner = owner; InputSequence = sequence; Input = input; InputAge = 0f;
        if (input.GearDown != GearDown && (input.GearDown || !Report.WeightOnWheels)) { GearDown = input.GearDown; Revision++; }
        Input.GearDown = GearDown;
        return true;
    }

    internal PilotInput CurrentInput()
    {
        if (HasPilot) return Input;
        return new PilotInput { GearDown = GearDown, Hover = State.Power.AnyRunning, Brake = Report.WeightOnWheels };
    }

    internal void Resync(float screenTilt, float tiltRate, float heading)
    {
        State.Attitude = Attitude.FromAngles(screenTilt, 0f, heading);
        State.AngularVelocity = new Vector3(0f, 0f, tiltRate);
        Synced = true;
    }

    internal void AttachBody(float bodyTilt, float bodyRate)
    {
        ExpectedTilt = bodyTilt; WrittenTiltRate = bodyRate; Synced = true;
    }

    internal void FoldContacts(float bodyTilt, float bodyRate)
    {
        RigidBodyRotation.FoldContacts(ref State.Attitude, ref State.AngularVelocity, ref ExpectedTilt, ref WrittenTiltRate, bodyTilt, bodyRate);
    }

    internal float WriteTilt(float bodyTilt, float dt)
    {
        float rate = State.AngularVelocity.Z;
        ExpectedTilt = MathHelper.WrapAngle(bodyTilt + rate * dt);
        WrittenTiltRate = rate;
        return rate;
    }
}
