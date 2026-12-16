using System;
using System.Buffers.Binary;

namespace Vostok.Vehicles.Rotorcraft;

internal static class RotorcraftSave
{
    private const int ExtraFloats = 17, Version = 11;

    private static int Length(int stateBytes) => 2 + stateBytes + ExtraFloats * 4 + AircraftStores.MaximumStations * 8;

    internal static string Write(RotorcraftRuntime runtime, bool master)
    {
        int stateBytes = RotorcraftWire.StateBytes, extrasAt = 2 + stateBytes, heatAt = extrasAt + ExtraFloats * 4;
        Span<byte> bytes = stackalloc byte[Length(stateBytes)];
        bytes[0] = Version;
        bytes[1] = (byte)((runtime.Wreck.FuelBurning ? 1 : 0) | (runtime.Wreck.Initialized ? 2 : 0) |
            (runtime.Control.Turning ? 4 : 0) | (runtime.Control.TurnHeld ? 8 : 0) | (runtime.Control.Hovering ? 16 : 0) | (runtime.Wreck.IgnitionPending ? 32 : 0) | (runtime.Control.CapturingHeight ? 64 : 0) | (runtime.Control.Landed ? 128 : 0));
        RotorcraftWire.WriteState(bytes.Slice(2, stateBytes), runtime, master);
        ref readonly RotorcraftPowertrain power = ref runtime.State.Power;
        ref readonly FlightControlState control = ref runtime.Control;
        ReadOnlySpan<float> extras = [power.Engine0.Timer, power.Engine1.Timer, power.GovernorIntegral, power.TransmissionStress,
            runtime.State.AngularVelocity.Y, runtime.State.AngularVelocity.Z, runtime.State.Induced, runtime.State.VortexClock,
            runtime.State.Buffet, control.TurnTarget, control.TrimLongitudinal, control.TrimLateral, control.LiftIntegral,
            control.HeldTilt, control.HoverHeight, control.HoverTilt, control.HoverAssist];
        for (int i = 0; i < extras.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(bytes[(extrasAt + i * 4)..], extras[i]);
        for (int i = 0; i < AircraftStores.MaximumStations; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes[(heatAt + i * 8)..], runtime.Wreck.Temperature[i]);
            BinaryPrimitives.WriteSingleLittleEndian(bytes[(heatAt + i * 8 + 4)..], runtime.Wreck.Timer[i]);
        }
        return Convert.ToHexString(bytes);
    }

    internal static bool Restore(string value, RotorcraftRuntime runtime, float screenTilt, float heading, out bool master)
    {
        master = false;
        if (value == null || value.Length < 4) return false;
        byte[] bytes;
        try { bytes = Convert.FromHexString(value); }
        catch (FormatException) { return false; }
        int stateBytes = bytes[0] == Version ? RotorcraftWire.StateBytes : RotorcraftWire.LegacyLength(bytes[0]);
        if (stateBytes < 0 || bytes.Length != Length(stateBytes) || (bytes[0] < 5 && (bytes[1] & ~63) != 0)) return false;
        int extrasAt = 2 + stateBytes, heatAt = extrasAt + ExtraFloats * 4;
        Span<float> extras = stackalloc float[ExtraFloats];
        for (int i = 0; i < extras.Length; i++)
        {
            extras[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(extrasAt + i * 4));
            if (!float.IsFinite(extras[i]) || MathF.Abs(extras[i]) > 1000000f) return false;
        }
        if (extras[0] < 0f || extras[1] < 0f || MathF.Abs(extras[2]) > .25f || extras[3] < 0f ||
            (bytes[0] >= 5 ? MathF.Abs(extras[12]) > RotorcraftFlightModel.Gravity : extras[12] is < 0f or > 1f) || extras[16] is < 0f or > 1f) return false;
        RotorcraftWreckState wreck = new() { FuelBurning = (bytes[1] & 1) != 0, Initialized = (bytes[1] & 2) != 0, IgnitionPending = (bytes[1] & 32) != 0 };
        for (int i = 0; i < AircraftStores.MaximumStations; i++)
        {
            float temperature = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(heatAt + i * 8));
            float timer = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(heatAt + i * 8 + 4));
            if (!float.IsFinite(temperature) || temperature is < -100f or > 1600f || !float.IsFinite(timer) ||
                timer < -1f || timer > runtime.Spec.Wreck.CookoffInterval) return false;
            wreck.Temperature[i] = temperature; wreck.Timer[i] = timer;
        }
        Span<byte> state = stackalloc byte[RotorcraftWire.StateBytes];
        int length = bytes[0] == Version ? stateBytes : RotorcraftWire.Migrate(bytes.AsSpan(2, stateBytes), bytes[0], state);
        if (bytes[0] == Version) bytes.AsSpan(2, stateBytes).CopyTo(state);
        if (length < 0 || !RotorcraftWire.ReadState(state[..length], runtime, screenTilt, heading, out master)) return false;
        runtime.State.Power.Engine0.Timer = extras[0]; runtime.State.Power.Engine1.Timer = extras[1];
        runtime.State.Power.GovernorIntegral = extras[2]; runtime.State.Power.TransmissionStress = extras[3];
        runtime.State.AngularVelocity.Y = extras[4]; runtime.State.AngularVelocity.Z = extras[5];
        runtime.State.Induced = extras[6]; runtime.State.VortexClock = extras[7]; runtime.State.Buffet = extras[8];
        runtime.Control.TurnTarget = extras[9]; runtime.Control.TrimLongitudinal = extras[10]; runtime.Control.TrimLateral = extras[11];
        runtime.Control.LiftIntegral = bytes[0] >= 5 ? extras[12] : 0f; runtime.Control.HeldTilt = extras[13]; runtime.Control.HoverHeight = extras[14];
        runtime.Control.HoverTilt = extras[15]; runtime.Control.HoverAssist = extras[16];
        runtime.Control.Turning = (bytes[1] & 4) != 0; runtime.Control.TurnHeld = (bytes[1] & 8) != 0; runtime.Control.Hovering = (bytes[1] & 16) != 0;
        runtime.Control.CapturingHeight = bytes[0] >= 5 && (bytes[1] & 64) != 0;
        runtime.Control.Landed = bytes[0] >= 5 && (bytes[1] & 128) != 0;
        runtime.Wreck = wreck;
        runtime.ExpectedTilt = screenTilt;
        runtime.Synced = true;
        runtime.Stores.SelectionOwner = runtime.Stores.SalvoOwner = 0;
        runtime.Stores.SelectionSequence = runtime.Stores.SalvoSequence = 0;
        runtime.Stores.SelectionEpoch = runtime.Stores.SalvoEpoch = 0;
        runtime.Stores.SelectionChoice.Reset((byte)runtime.Stores.Selected);
        runtime.Stores.SalvoChoice.Reset(runtime.Stores.Salvo);
        runtime.Control.HoldingPosition = runtime.Control.HoldingHeading = false; runtime.Control.CapturingPosition = true;
        return true;
    }
}
