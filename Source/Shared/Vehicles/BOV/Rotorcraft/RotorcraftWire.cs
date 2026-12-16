using System;
using System.Buffers.Binary;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal static class RotorcraftWire
{
    internal const int InputBytes = 7, StoresAt = 28, PhaseAt = StoresAt + AircraftStores.MaximumStations + 1, BladesAt = PhaseAt + 4, GearAt = BladesAt + 2,
        GearBytes = 34, PoseAt = GearAt + GearBytes, PoseBytes = 12, CountermeasuresAt = PoseAt + PoseBytes, CountermeasureStateBytes = CountermeasuresAt + CountermeasureState.WireBytes,
        HoldAt = CountermeasureStateBytes, HoldBytes = 56, WheelAt = HoldAt + HoldBytes, WheelBytes = LandingGearModel.MaximumLegs * 4 + 4, LifeAt = WheelAt + WheelBytes, LifeBytes = 2,
        ChoiceAt = LifeAt + LifeBytes, ChoiceBytes = 20, TailAt = ChoiceAt + ChoiceBytes, TailBytes = 8, StateBytes = TailAt + TailBytes,
        LegacySightBytes = 7, LegacyTrackingBytes = 26,
        WheelStateBytes = LifeAt,
        PoseStateBytes = CountermeasuresAt,
        GearStateBytes = PoseAt, PreviousStateBytes = GearAt, LegacyStateBytes = BladesAt;
    internal const int GearVersion = 1;
    private const int PositionBits = 8, StrokeBits = 8, CastorBits = 8, FaultBits = 5, LockBits = 2, HeatBits = 6, PressureBits = 7, ChargeBits = 6, ResonanceBits = 6;
    private const float HeatRange = 630f, ResonanceRange = 2f;
    private const float RateStep = 1f / 300f, SpeedStep = 1f / 1000f, FlapStep = 1f / 360f, InducedStep = .25f, ThrustStep = 1000f;

    [Flags]
    private enum InputFlags : byte { Hover = 1, TurnAround = 2, Brake = 4, Unaugmented = 8, GearDown = 16, EmergencyGear = 32 }

    [Flags]
    private enum WeaponFlags : byte { Rockets = 1, Cannon = 2 }

    private const int SalvoShift = 2;

    [Flags]
    private enum StateFlags : byte { Master = 1, WeightOnWheels = 2, Auxiliary = 4, Hover = 8, Unaugmented = 16, GearDown = 32, Ejected = 64, Cinematic = 128 }
    internal static bool IsCinematic(ReadOnlySpan<byte> bytes) => bytes.Length >= StoresAt && ((StateFlags)bytes[26] & StateFlags.Cinematic) != 0;

    internal static void WriteInput(Span<byte> bytes, in PilotInput input, float lever)
    {
        bytes[0] = (byte)Signed(input.Stick);
        bytes[1] = (byte)Signed(input.Collective);
        bytes[2] = (byte)Signed(input.Pedal);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[3..], (ushort)Units(lever, 1f / ushort.MaxValue, 0f, ushort.MaxValue));
        bytes[5] = (byte)((input.Hover ? InputFlags.Hover : 0) | (input.TurnAround ? InputFlags.TurnAround : 0) | (input.Brake ? InputFlags.Brake : 0) |
            (input.Unaugmented ? InputFlags.Unaugmented : 0) | (input.GearDown ? InputFlags.GearDown : 0) | (input.EmergencyGear ? InputFlags.EmergencyGear : 0));
        bytes[6] = (byte)((input.Rockets ? WeaponFlags.Rockets : 0) | (input.Cannon ? WeaponFlags.Cannon : 0) | (WeaponFlags)(Math.Min(input.Salvo, (byte)7) << SalvoShift));
    }

    internal static bool ReadInput(ReadOnlySpan<byte> bytes, out PilotInput input, out float lever)
    {
        input = default; lever = 0f;
        if (bytes.Length != InputBytes || (bytes[6] & ~0x1f) != 0 || (bytes[5] & ~0x3f) != 0) return false;
        input.Stick = Unsigned(bytes[0]); input.Collective = Unsigned(bytes[1]); input.Pedal = Unsigned(bytes[2]);
        lever = BinaryPrimitives.ReadUInt16LittleEndian(bytes[3..]) / (float)ushort.MaxValue;
        InputFlags flags = (InputFlags)bytes[5];
        input.Hover = (flags & InputFlags.Hover) != 0; input.TurnAround = (flags & InputFlags.TurnAround) != 0;
        input.Brake = (flags & InputFlags.Brake) != 0; input.Unaugmented = (flags & InputFlags.Unaugmented) != 0;
        input.GearDown = (flags & InputFlags.GearDown) != 0;
        input.EmergencyGear = (flags & InputFlags.EmergencyGear) != 0;
        WeaponFlags weapons = (WeaponFlags)bytes[6];
        input.Rockets = (weapons & WeaponFlags.Rockets) != 0; input.Cannon = (weapons & WeaponFlags.Cannon) != 0;
        input.Salvo = (byte)(bytes[6] >> SalvoShift);
        return true;
    }

    internal static void WriteState(Span<byte> bytes, RotorcraftRuntime runtime, bool master)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[ChoiceAt..], runtime.Stores.SelectionOwner);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[(ChoiceAt + 2)..], runtime.Stores.SelectionSequence);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[(ChoiceAt + 6)..], runtime.Stores.SalvoOwner);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[(ChoiceAt + 8)..], runtime.Stores.SalvoSequence);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[(ChoiceAt + 12)..], runtime.Stores.SelectionEpoch);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[(ChoiceAt + 16)..], runtime.Stores.SalvoEpoch);
        runtime.Countermeasures.Write(bytes.Slice(CountermeasuresAt, CountermeasureState.WireBytes));
        WriteHold(bytes.Slice(HoldAt, HoldBytes), in runtime.Control);
        WriteWheels(bytes.Slice(WheelAt, WheelBytes), runtime.Spec.Gear.Length, in runtime.State.Gear, runtime.Stores.NextMissile, runtime.Stores.NextRocket);
        bytes[LifeAt] = (byte)runtime.Lifecycle.Phase;
        bytes[LifeAt + 1] = (byte)Math.Clamp((int)MathF.Round((runtime.Accelerometer.LoadFactor - Accelerometer.MinimumLoad) / (Accelerometer.MaximumLoad - Accelerometer.MinimumLoad) * 255f), 0, 255);
        ref readonly RotorcraftState state = ref runtime.State;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[TailAt..], (ushort)Units(state.TailInduced, .01f, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[(TailAt + 2)..], (ushort)Units(state.TailFlow.Power, 100, 0, ushort.MaxValue));
        BinaryPrimitives.WriteInt16LittleEndian(bytes[(TailAt + 4)..], Quantize(state.TailFlow.Thrust, 10));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[(TailAt + 6)..], Angle(runtime.TailPhase));
        Vector3 rates = state.AngularVelocity;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, Angle(state.Attitude.DepthTilt));
        BinaryPrimitives.WriteInt16LittleEndian(bytes[2..], Quantize(rates.X, RateStep));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[4..], (ushort)Units(state.Power.RotorSpeed, SpeedStep, 0f, ushort.MaxValue));
        bytes[6] = Fraction(state.Power.Engine0.GasGenerator, 1.25f);
        bytes[7] = Fraction(state.Power.Engine1.GasGenerator, 1.25f);
        bytes[8] = (byte)((int)state.Power.Engine0.Mode | (int)state.Power.Engine1.Mode << 4);
        bytes[9] = Fraction(state.Power.Auxiliary, 1f);
        bytes[10] = Fraction(state.Servo.Collective, 1f);
        bytes[11] = (byte)Signed(state.Servo.Longitudinal);
        bytes[12] = (byte)Signed(state.Servo.Lateral);
        bytes[13] = (byte)Signed(state.Servo.Pedal);
        bytes[14] = (byte)(sbyte)Units(state.FlapLongitudinal, FlapStep, -127f, 127f);
        bytes[15] = (byte)(sbyte)Units(state.FlapLateral, FlapStep, -127f, 127f);
        bytes[16] = Fraction(LandingGearModel.Extension(runtime.Spec.Gear, in state.Gear), 1f);
        bytes[17] = (byte)Units(state.Flow.InducedVelocity, InducedStep, 0f, byte.MaxValue);
        bytes[18] = Fraction(state.Flow.VortexRing, 1f);
        bytes[19] = Fraction(state.Flow.StallFraction, 1f);
        bytes[20] = Fraction(runtime.Report.Vibration.X, 4f);
        bytes[21] = Fraction(runtime.Report.Vibration.Y, 4f);
        bytes[22] = Fraction(runtime.Report.Vibration.Z, 4f);
        bytes[23] = Fraction(runtime.Report.RotorTorqueRatio, 1.5f);
        bytes[24] = (byte)Units(state.Flow.Thrust, ThrustStep, 0f, byte.MaxValue);
        bytes[25] = Fraction(runtime.Control.Lever, 1f);
        bytes[26] = (byte)((master ? StateFlags.Master : 0) | (runtime.Report.WeightOnWheels ? StateFlags.WeightOnWheels : 0) |
            (state.Power.AuxiliaryRunning ? StateFlags.Auxiliary : 0) | (runtime.Control.Hovering ? StateFlags.Hover : 0) |
            (runtime.Input.Unaugmented ? StateFlags.Unaugmented : 0) | (runtime.GearDown ? StateFlags.GearDown : 0) | (runtime.Ejected ? StateFlags.Ejected : 0) |
            (runtime.Cinematic.Active ? StateFlags.Cinematic : 0));
        bytes[27] = Fraction(state.Flow.GroundEffect, 1.5f);
        runtime.Stores.Rounds.AsSpan().CopyTo(bytes[StoresAt..]);
        bytes[StoresAt + AircraftStores.MaximumStations] = AircraftStores.PackSelector(runtime.Stores.Salvo, runtime.Stores.Selected);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[PhaseAt..], Angle(runtime.RotorPhase));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[(PhaseAt + 2)..], (ushort)Units(runtime.Report.Airspeed, .1f, 0f, ushort.MaxValue));
        bytes[BladesAt] = runtime.UpperBlades;
        bytes[BladesAt + 1] = runtime.LowerBlades;
        WriteGear(bytes.Slice(GearAt, GearBytes), runtime.Spec.Gear, in state.Gear, runtime.Report.Resonance);
        WritePose(bytes.Slice(PoseAt, PoseBytes), in state.Attitude, rates);
    }

    internal static void WriteGear(Span<byte> bytes, GearLeg[] legs, in LandingGearState gear, float resonance)
    {
        bytes.Clear();
        var writer = new BitWriter(bytes[..^2]);
        writer.Write(GearVersion, 4);
        writer.Write((uint)legs.Length, 3);
        writer.Write(gear.Selector);
        writer.Write(gear.EmergencyUsed);
        writer.WriteQuantized(gear.EmergencyCharge, 0f, 1f, ChargeBits);
        writer.WriteQuantized(gear.Pressure, 0f, 1f, PressureBits);
        writer.WriteQuantized(resonance, 0f, ResonanceRange, ResonanceBits);
        for (int i = 0; i < legs.Length; i++)
        {
            ref readonly GearLegState leg = ref gear.Legs[i];
            writer.WriteQuantized(leg.Position, 0f, 1f, PositionBits);
            writer.WriteQuantized(leg.Stroke, 0f, legs[i].Strut.MaximumStroke, StrokeBits);
            writer.WriteQuantized(leg.Castor, -MathF.PI, MathF.PI, CastorBits);
            writer.Write((uint)leg.Faults, FaultBits);
            writer.Write((uint)leg.Locks, LockBits);
            writer.WriteQuantized(leg.BrakeHeat, 0f, HeatRange, HeatBits);
            writer.Write(leg.Load > 0f);
        }
        writer.Flush();
        BitPacking.WriteCrc16(bytes);
    }

    internal static bool ReadGear(ReadOnlySpan<byte> bytes, GearLeg[] legs, ref LandingGearState gear, out float resonance)
    {
        resonance = 0f;
        if (bytes.Length != GearBytes || !BitPacking.Crc16Matches(bytes)) return false;
        var reader = new BitReader(bytes[..^2]);
        if (reader.Read(4) != GearVersion || reader.Read(3) != (uint)legs.Length) return false;
        LandingGearState next = gear;
        next.Selector = reader.ReadBool();
        next.EmergencyUsed = reader.ReadBool();
        next.EmergencyCharge = reader.ReadQuantized(0f, 1f, ChargeBits);
        next.Pressure = reader.ReadQuantized(0f, 1f, PressureBits);
        float amplitude = reader.ReadQuantized(0f, ResonanceRange, ResonanceBits);
        for (int i = 0; i < legs.Length; i++)
        {
            ref GearLegState leg = ref next.Legs[i];
            leg.Position = reader.ReadQuantized(0f, 1f, PositionBits);
            leg.Stroke = reader.ReadQuantized(0f, legs[i].Strut.MaximumStroke, StrokeBits);
            leg.Castor = reader.ReadQuantized(-MathF.PI, MathF.PI, CastorBits);
            uint faults = reader.Read(FaultBits), locks = reader.Read(LockBits);
            if (locks == 3u || !legs[i].Castors && (faults & (uint)GearFault.CastorDamperFailed) != 0) return false;
            leg.Faults = (GearFault)faults;
            leg.Locks = (GearLock)locks;
            leg.BrakeHeat = reader.ReadQuantized(0f, HeatRange, HeatBits);
            bool loaded = reader.ReadBool();
            if (!loaded) leg.Load = 0f;
            else if (!(leg.Load > 0f)) leg.Load = legs[i].StaticLoad;
        }
        if (reader.Overrun) return false;
        for (int i = legs.Length; i < LandingGearModel.MaximumLegs; i++) next.Legs[i] = default;
        gear = next;
        resonance = amplitude;
        return true;
    }

    internal static void LegacyGear(GearLeg[] legs, ref LandingGearState gear, float extension, bool selector)
    {
        gear = LandingGearState.Extended(legs);
        gear.Selector = selector;
        for (int i = 0; i < legs.Length; i++)
        {
            ref GearLegState leg = ref gear.Legs[i];
            leg.Position = extension;
            leg.Locks = extension >= 1f ? GearLock.Down : extension <= 0f ? GearLock.Up : GearLock.None;
        }
    }

    internal static bool ReadState(ReadOnlySpan<byte> bytes, RotorcraftRuntime runtime, float screenTilt, float heading, out bool master)
    {
        master = false;
        byte full = RotorBlades.Full(runtime.Spec.Rotor.Blades), secondFull = RotorBlades.Full(runtime.Spec.RotorAt(1).Blades);
        bool choices = bytes.Length == StateBytes || bytes.Length == TailAt;
        bool complete = choices || bytes.Length == ChoiceAt || bytes.Length == WheelStateBytes;
        bool counterOnly = bytes.Length == CountermeasureStateBytes;
        bool legacy = bytes.Length == LegacyStateBytes, previous = bytes.Length == PreviousStateBytes, gearOnly = bytes.Length == GearStateBytes, poseOnly = bytes.Length == PoseStateBytes;
        if (!complete && !counterOnly && !legacy && !previous && !gearOnly && !poseOnly || !legacy && ((bytes[BladesAt] & ~full) != 0 || (bytes[BladesAt + 1] & ~secondFull) != 0) || (bytes[8] & 0xf) > (int)TurboshaftMode.Failed || bytes[8] >> 4 > (int)TurboshaftMode.Failed ||
            !StoresFit(bytes[StoresAt..], runtime.Spec.Stores)) return false;
        CountermeasureState countermeasures = CountermeasureState.Filled(runtime.Spec.Countermeasures);
        if ((complete || counterOnly) && !CountermeasureState.Read(bytes.Slice(CountermeasuresAt, CountermeasureState.WireBytes), runtime.Spec.Countermeasures, out countermeasures)) return false;
        FlightControlState hold = runtime.Control;
        if (complete && !ReadHold(bytes.Slice(HoldAt, HoldBytes), out hold)) return false;
        ref RotorcraftState state = ref runtime.State;
        float depth = Angle(BinaryPrimitives.ReadUInt16LittleEndian(bytes));
        const float angleTolerance = MathF.Tau / ushort.MaxValue;
        if (MathF.Abs(depth) > MathF.PI * .5f + angleTolerance) return false;
        Attitude attitude = Attitude.FromAngles(screenTilt, depth, heading);
        Vector3 angularVelocity = new(BinaryPrimitives.ReadInt16LittleEndian(bytes[2..]) * RateStep, state.AngularVelocity.Y, state.AngularVelocity.Z);
        if ((complete || counterOnly || poseOnly) && !ReadPose(bytes.Slice(PoseAt, PoseBytes), out attitude, ref angularVelocity)) return false;
        LandingGearState gear = state.Gear;
        float resonance = 0f;
        if (!legacy && !previous && !ReadGear(bytes.Slice(GearAt, GearBytes), runtime.Spec.Gear, ref gear, out resonance)) return false;
        if (complete && !ReadWheels(bytes.Slice(WheelAt, WheelBytes), runtime.Spec.Gear.Length, ref gear)) return false;
        if (complete) { runtime.Stores.NextMissile = bytes[WheelAt + WheelBytes - 4]; runtime.Stores.NextRocket = bytes[WheelAt + WheelBytes - 3]; }
        RotorcraftPhase phase = RotorcraftPhase.Alive;
        float load = 1f;
        if (bytes.Length >= ChoiceAt)
        {
            if (bytes[LifeAt] > (byte)RotorcraftPhase.Sleeping) return false;
            phase = (RotorcraftPhase)bytes[LifeAt];
            load = Accelerometer.MinimumLoad + bytes[LifeAt + 1] / 255f * (Accelerometer.MaximumLoad - Accelerometer.MinimumLoad);
        }
        if (runtime.Lifecycle.Phase != phase) runtime.Lifecycle = new RotorcraftLifecycle { Phase = phase };
        runtime.Accelerometer.Observe(load);
        runtime.Countermeasures = countermeasures;
        runtime.Control = hold;
        runtime.RotorPhase = Angle(BinaryPrimitives.ReadUInt16LittleEndian(bytes[PhaseAt..]));
        runtime.Report.Airspeed = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(PhaseAt + 2)..]) * .1f;
        state.Attitude = attitude;
        state.AngularVelocity = angularVelocity;
        state.Power.RotorSpeed = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]) * SpeedStep;
        state.Power.Engine0.GasGenerator = bytes[6] / 255f * 1.25f;
        state.Power.Engine1.GasGenerator = bytes[7] / 255f * 1.25f;
        state.Power.Engine0.Mode = (TurboshaftMode)(bytes[8] & 0xf);
        state.Power.Engine1.Mode = (TurboshaftMode)(bytes[8] >> 4);
        state.Power.Auxiliary = bytes[9] / 255f;
        state.Servo.Collective = bytes[10] / 255f;
        state.Servo.Longitudinal = Unsigned(bytes[11]);
        state.Servo.Lateral = Unsigned(bytes[12]);
        state.Servo.Pedal = Unsigned(bytes[13]);
        state.FlapLongitudinal = (sbyte)bytes[14] * FlapStep;
        state.FlapLateral = (sbyte)bytes[15] * FlapStep;
        bool gearDown = ((StateFlags)bytes[26] & StateFlags.GearDown) != 0;
        if (legacy || previous) LegacyGear(runtime.Spec.Gear, ref gear, bytes[16] / 255f, gearDown);
        state.Gear = gear;
        runtime.Report.Resonance = resonance;
        state.Flow.InducedVelocity = bytes[17] * InducedStep;
        state.Flow.VortexRing = bytes[18] / 255f;
        state.Flow.StallFraction = bytes[19] / 255f;
        runtime.Report.Vibration = new Vector3(bytes[20] / 255f * 4f, bytes[21] / 255f * 4f, bytes[22] / 255f * 4f);
        runtime.Report.RotorTorqueRatio = bytes[23] / 255f * 1.5f;
        state.Flow.Thrust = bytes[24] * ThrustStep;
        runtime.Control.Lever = bytes[25] / 255f;
        StateFlags flags = (StateFlags)bytes[26];
        master = (flags & StateFlags.Master) != 0;
        state.Power.MasterOn = master;
        runtime.Report.WeightOnWheels = (flags & StateFlags.WeightOnWheels) != 0;
        state.Power.AuxiliaryRunning = (flags & StateFlags.Auxiliary) != 0;
        runtime.Control.Hovering = (flags & StateFlags.Hover) != 0;
        runtime.Input.Unaugmented = (flags & StateFlags.Unaugmented) != 0;
        runtime.GearDown = (flags & StateFlags.GearDown) != 0;
        runtime.Ejected = (flags & StateFlags.Ejected) != 0;
        runtime.RemoteCinematic = (flags & StateFlags.Cinematic) != 0;
        state.Flow.GroundEffect = bytes[27] / 255f * 1.5f;
        runtime.Control.Lever = bytes[25] / 255f;
        bytes.Slice(StoresAt, AircraftStores.MaximumStations).CopyTo(runtime.Stores.Rounds);
        AircraftStores.UnpackSelector(bytes[StoresAt + AircraftStores.MaximumStations], runtime.Spec.Stores, out byte salvo, out StoreSelection selected);
        runtime.Stores.SelectionOwner = choices ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[ChoiceAt..]) : (ushort)0;
        runtime.Stores.SelectionSequence = choices ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[(ChoiceAt + 2)..]) : 0;
        runtime.Stores.SalvoOwner = choices ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[(ChoiceAt + 6)..]) : (ushort)0;
        runtime.Stores.SalvoSequence = choices ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[(ChoiceAt + 8)..]) : 0;
        runtime.Stores.SelectionEpoch = choices ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[(ChoiceAt + 12)..]) : 0;
        runtime.Stores.SalvoEpoch = choices ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[(ChoiceAt + 16)..]) : 0;
        state.TailInduced = bytes.Length == StateBytes ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[TailAt..]) * .01f : 0;
        runtime.TailPhase = bytes.Length == StateBytes ? Angle(BinaryPrimitives.ReadUInt16LittleEndian(bytes[(TailAt + 6)..])) : 0;
        state.TailFlow = bytes.Length == StateBytes ? new RotorFlow
        {
            Power = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(TailAt + 2)..]) * 100f,
            Thrust = BinaryPrimitives.ReadInt16LittleEndian(bytes[(TailAt + 4)..]) * 10f
        } : default;
        runtime.Stores.Salvo = salvo;
        runtime.Stores.Selected = selected;
        runtime.UpperBlades = legacy ? full : bytes[BladesAt];
        runtime.LowerBlades = legacy ? secondFull : bytes[BladesAt + 1];
        return true;
    }

    private static void WriteWheels(Span<byte> bytes, int count, in LandingGearState state, int nextMissile, int nextRocket)
    {
        bytes.Clear();
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes[(i * 4)..], Angle(state.Legs[i].WheelAngle));
            BinaryPrimitives.WriteInt16LittleEndian(bytes[(i * 4 + 2)..], (short)Math.Clamp(MathF.Round(state.Legs[i].WheelRate * 4f), short.MinValue, short.MaxValue));
        }
        bytes[^4] = (byte)nextMissile; bytes[^3] = (byte)nextRocket;
        BitPacking.WriteCrc16(bytes);
    }

    private static bool ReadWheels(ReadOnlySpan<byte> bytes, int count, ref LandingGearState state)
    {
        if (!BitPacking.Crc16Matches(bytes)) return false;
        if (bytes[^4] > AircraftStores.MaximumStations || bytes[^3] > AircraftStores.MaximumStations) return false;
        for (int i = count * 4; i < WheelBytes - 4; i++) if (bytes[i] != 0) return false;
        for (int i = 0; i < count; i++)
        {
            state.Legs[i].WheelAngle = Angle(BinaryPrimitives.ReadUInt16LittleEndian(bytes[(i * 4)..]));
            state.Legs[i].WheelRate = BinaryPrimitives.ReadInt16LittleEndian(bytes[(i * 4 + 2)..]) * .25f;
        }
        return true;
    }

    internal static int LegacyLength(int version) => version switch
    {
        10 => TailAt,
        9 => ChoiceAt + 12,
        8 => ChoiceAt,
        7 => WheelStateBytes + LegacySightBytes + LegacyTrackingBytes,
        6 => CountermeasureStateBytes + LegacySightBytes,
        5 or 4 => PoseStateBytes + LegacySightBytes,
        3 => GearStateBytes + LegacySightBytes,
        2 => PreviousStateBytes + LegacySightBytes,
        1 => LegacyStateBytes + LegacySightBytes,
        _ => -1
    };

    internal static int Migrate(ReadOnlySpan<byte> legacy, int version, Span<byte> current)
    {
        int length = LegacyLength(version);
        if (length < 0 || legacy.Length != length) return -1;
        if (version is 9 or 10) { current.Clear(); legacy.CopyTo(current); return StateBytes; }
        if (version == 8) { legacy.CopyTo(current); return length; }
        legacy[..PhaseAt].CopyTo(current);
        int tail = PhaseAt + LegacySightBytes;
        if (version == 7)
        {
            int tracking = CountermeasureStateBytes + LegacySightBytes;
            legacy[tail..tracking].CopyTo(current[PhaseAt..]);
            legacy[(tracking + LegacyTrackingBytes)..].CopyTo(current[(tracking - LegacySightBytes)..]);
            return length - LegacySightBytes - LegacyTrackingBytes;
        }
        legacy[tail..].CopyTo(current[PhaseAt..]);
        return length - LegacySightBytes;
    }

    private static void WriteHold(Span<byte> bytes, in FlightControlState control)
    {
        bytes.Clear();
        ReadOnlySpan<float> values = [control.HoverPosition, control.HoverHeight, control.HoverTilt, control.HoverAssist, control.LiftIntegral,
            control.TrimLongitudinal, control.TrimLateral, control.TrimPedal, control.CommandTilt, control.HeldTilt, control.Stick, control.Pedal, control.HoverHeading];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(bytes[(i * 4)..], values[i]);
        bytes[52] = (byte)((control.HoldingPosition ? 1 : 0) | (control.CapturingPosition ? 2 : 0) | (control.CommandKnown ? 4 : 0) |
            (control.CapturingHeight ? 8 : 0) | (control.Landed ? 16 : 0) | (control.HoldingHeading ? 32 : 0));
        BitPacking.WriteCrc16(bytes);
    }

    private static bool ReadHold(ReadOnlySpan<byte> bytes, out FlightControlState control)
    {
        control = default;
        if (bytes.Length != HoldBytes || !BitPacking.Crc16Matches(bytes) || (bytes[52] & ~63) != 0 || bytes[53] != 0) return false;
        Span<float> v = stackalloc float[13];
        for (int i = 0; i < v.Length; i++)
        { v[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes[(i * 4)..]); if (!float.IsFinite(v[i])) return false; }
        if (MathF.Abs(v[2]) > MathF.PI || v[3] < 0f || v[3] > 1f || MathF.Abs(v[5]) > 1f || MathF.Abs(v[6]) > 1f || MathF.Abs(v[7]) > 1f ||
            MathF.Abs(v[8]) > MathF.PI || MathF.Abs(v[9]) > MathF.PI || MathF.Abs(v[10]) > 1f || MathF.Abs(v[11]) > 1f) return false;
        control.HoverPosition = v[0]; control.HoverHeight = v[1]; control.HoverTilt = v[2]; control.HoverAssist = v[3]; control.LiftIntegral = v[4];
        control.TrimLongitudinal = v[5]; control.TrimLateral = v[6]; control.TrimPedal = v[7]; control.CommandTilt = v[8]; control.HeldTilt = v[9]; control.Stick = v[10]; control.Pedal = v[11]; control.HoverHeading = v[12];
        control.HoldingPosition = (bytes[52] & 1) != 0; control.CapturingPosition = (bytes[52] & 2) != 0; control.CommandKnown = (bytes[52] & 4) != 0;
        control.CapturingHeight = (bytes[52] & 8) != 0; control.Landed = (bytes[52] & 16) != 0; control.HoldingHeading = (bytes[52] & 32) != 0;
        return true;
    }

    private static void WritePose(Span<byte> bytes, in Attitude attitude, Vector3 rates)
    {
        Matrix matrix = new(attitude.Forward.X, attitude.Forward.Y, attitude.Forward.Z, 0f,
            attitude.Up.X, attitude.Up.Y, attitude.Up.Z, 0f, attitude.Left.X, attitude.Left.Y, attitude.Left.Z, 0f, 0f, 0f, 0f, 1f);
        Quaternion q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(matrix));
        BinaryPrimitives.WriteInt16LittleEndian(bytes, Quantize(q.X, 1f / short.MaxValue));
        BinaryPrimitives.WriteInt16LittleEndian(bytes[2..], Quantize(q.Y, 1f / short.MaxValue));
        BinaryPrimitives.WriteInt16LittleEndian(bytes[4..], Quantize(q.Z, 1f / short.MaxValue));
        BinaryPrimitives.WriteInt16LittleEndian(bytes[6..], Quantize(q.W, 1f / short.MaxValue));
        BinaryPrimitives.WriteInt16LittleEndian(bytes[8..], Quantize(rates.Y, RateStep));
        BinaryPrimitives.WriteInt16LittleEndian(bytes[10..], Quantize(rates.Z, RateStep));
    }

    private static bool ReadPose(ReadOnlySpan<byte> bytes, out Attitude attitude, ref Vector3 rates)
    {
        Quaternion q = new(BinaryPrimitives.ReadInt16LittleEndian(bytes) / (float)short.MaxValue,
            BinaryPrimitives.ReadInt16LittleEndian(bytes[2..]) / (float)short.MaxValue,
            BinaryPrimitives.ReadInt16LittleEndian(bytes[4..]) / (float)short.MaxValue,
            BinaryPrimitives.ReadInt16LittleEndian(bytes[6..]) / (float)short.MaxValue);
        float norm = q.LengthSquared();
        attitude = default;
        if (MathF.Abs(norm - 1f) > 8f / short.MaxValue) return false;
        q = Quaternion.Normalize(q);
        attitude = new Attitude { Forward = Vector3.Transform(Vector3.UnitX, q), Up = Vector3.Transform(Vector3.UnitY, q), Left = Vector3.Transform(Vector3.UnitZ, q) };
        rates.Y = BinaryPrimitives.ReadInt16LittleEndian(bytes[8..]) * RateStep;
        rates.Z = BinaryPrimitives.ReadInt16LittleEndian(bytes[10..]) * RateStep;
        return true;
    }

    private static bool StoresFit(ReadOnlySpan<byte> stores, StoresSpec spec)
    {
        for (int i = 0; i < AircraftStores.MaximumStations; i++)
        {
            int capacity = i < spec.Stations.Length && spec.Stations[i].Loaded ? spec.Stations[i].Type.Rounds : 0;
            if (stores[i] > capacity) return false;
        }
        return AircraftStores.UnpackSelector(stores[AircraftStores.MaximumStations], spec, out _, out _);
    }

    private static sbyte Signed(float value) => (sbyte)Units(value, 1f / 127f, -127f, 127f);
    private static float Unsigned(byte value) => Math.Clamp((sbyte)value / 127f, -1f, 1f);
    private static byte Fraction(float value, float range) => (byte)Units(value, range / byte.MaxValue, 0f, byte.MaxValue);
    private static short Quantize(float value, float step) => (short)Units(value, step, short.MinValue + 1f, short.MaxValue);
    private static float Units(float value, float step, float minimum, float maximum) =>
        MathF.Round(Math.Clamp(float.IsFinite(value) ? value / step : 0f, minimum, maximum));
    private static ushort Angle(float angle) => (ushort)Math.Clamp((int)MathF.Round((MathHelper.WrapAngle(angle) + MathF.PI) * (65535 / (2 * MathF.PI))), 0, 65535);
    private static float Angle(ushort value) => value * (2 * MathF.PI / 65535) - MathF.PI;
}
