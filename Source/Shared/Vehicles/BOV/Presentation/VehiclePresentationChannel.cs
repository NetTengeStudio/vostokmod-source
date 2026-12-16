using Vostok.Core;
using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

internal static class VehiclePresentationChannel
{
    internal static int Capacity => slots.Length;
    private const string NetworkId = "vostok.vehicles.presentation.v18";
    private const int RecordBits = 304;
    private const int WheeledBits = 112;
    private const int MaximumMessageBytes = 1024;
    private static readonly int LuaHeaderBytes = 2 + 1 + System.Text.Encoding.UTF8.GetByteCount(NetworkId);
    private static readonly int VehiclesPerPacket = (MaximumMessageBytes - LuaHeaderBytes - 1) / ((RecordBits + WheeledBits) / 8);
    private const double StateTimeout = 3.2;

    private static CompactPresentationSlot[] slots = new CompactPresentationSlot[VehicleStore.InitialCapacity];
    private static readonly ushort[] slotPlusOneByItemId = new ushort[1 << 16];
    private static int activeCount;
    private static bool active;
#if SERVER
    private struct ServerSnapshot : IEquatable<ServerSnapshot>
    {
        internal ulong Packed, Compressions, Detail, WheelSnow, WheelSpeeds;
        internal bool Wheeled;
        internal uint Surfaces;
        internal ushort EngineTemperature, BarrelTemperature, Transmission, Magazine, Powertrain;
        internal byte Phase, Soot;
        public readonly bool Equals(ServerSnapshot other) => Packed == other.Packed && Phase == other.Phase && Soot == other.Soot &&
            Compressions == other.Compressions && Detail == other.Detail && Surfaces == other.Surfaces && WheelSnow == other.WheelSnow && WheelSpeeds == other.WheelSpeeds && Wheeled == other.Wheeled &&
            EngineTemperature == other.EngineTemperature && BarrelTemperature == other.BarrelTemperature && Transmission == other.Transmission && Magazine == other.Magazine && Powertrain == other.Powertrain;
        internal readonly void Write(IWriteMessage message, byte sequence)
        {
            message.WriteUInt64(Packed | ((ulong)sequence << 16));
            message.WriteByte(Phase);
            message.WriteUInt64(Compressions);
            for (int i = 0; i < 7; i++) message.WriteByte((byte)(Detail >> (i * 8)));
            message.WriteUInt32(Surfaces);
            message.WriteByte((byte)(Detail >> 56));
            message.WriteUInt16(EngineTemperature); message.WriteUInt16(BarrelTemperature); message.WriteUInt16(Transmission); message.WriteUInt16(Magazine);
            message.WriteByte((byte)(Soot | (Wheeled ? 128 : 0)));
            if (Wheeled)
            {
                for (int i = 0; i < 6; i++) message.WriteByte((byte)(WheelSnow >> (i * 8)));
                for (int i = 0; i < 6; i++) message.WriteByte((byte)(WheelSpeeds >> (i * 8)));
                message.WriteUInt16(Powertrain);
            }
        }
    }
    private struct Recipient
    {
        internal Client Client;
        internal SlotMask Visible;
    }
    private static ServerSnapshot[] ServerStates = new ServerSnapshot[VehicleStore.InitialCapacity];
    private static readonly Recipient[] Recipients = new Recipient[64];
    private static double nextHeartbeat;
    private static readonly SlotMask Available = new(), Changed = new();
#endif

    internal static void Initialize()
    {
        active = true;
        ResetRound();
#if SERVER
        VostokNet.ReceiveFrame(NetworkId, ReceiveDummy);
#else
        VostokNet.ReceiveFrame(NetworkId, Receive);
#endif
    }

    internal static void Dispose()
    {
        active = false;
        ResetRound();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ResetRound()
    {
#if SERVER
        Array.Clear(ServerStates, 0, ServerStates.Length);
        Array.Clear(Recipients, 0, Recipients.Length);
        nextHeartbeat = 0;
#endif
        int count = activeCount;
        for (int i = 0; i < count; i++)
        {
            ushort itemId = (ushort)slots[i].PackedState;
            if (itemId != 0)
            {
                slotPlusOneByItemId[itemId] = 0;
            }
            slots[i] = default;
        }
        activeCount = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RemoveItem(ushort itemId)
    {
        if (itemId == 0) { return; }
        int slotPlusOne = slotPlusOneByItemId[itemId];
        if (slotPlusOne == 0) { return; }

        int index = slotPlusOne - 1;
        int lastIndex = --activeCount;
        slotPlusOneByItemId[itemId] = 0;

        if (index != lastIndex && lastIndex >= 0)
        {
            CompactPresentationSlot moved = slots[lastIndex];
            slots[index] = moved;
            ushort movedItemId = (ushort)moved.PackedState;
            if (movedItemId != 0)
            {
                slotPlusOneByItemId[movedItemId] = (ushort)(index + 1);
            }
        }

        if (lastIndex >= 0)
        {
            slots[lastIndex] = default;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool UpsertSlot(ulong packedState, byte phase, ulong compressions, sbyte turretAim,
        byte engineLoadByte, byte fuelPercent, byte packedWeaponMode, byte rounds1, byte rounds2, byte rounds3, double now,
        uint packedSurfaces = 0, byte contactMask = 0, ushort engineTemperature = 1100, ushort barrelTemperature = 1100, ushort transmission = 0, ushort magazine = 0, byte soot = 0, ulong wheelSnow = 0, ulong wheelSpeeds = 0, ushort powertrain = 0)
    {
        ushort itemId = (ushort)packedState;
        if (itemId == 0 || turretAim == sbyte.MinValue || !VehiclePresentationCodec.ValidSurfaces(packedSurfaces) ||
            soot > 12 || engineTemperature > 11000 || barrelTemperature > 11000 || ((wheelSnow | wheelSpeeds) >> 48) != 0) { return false; }

        VehiclePresentationCodec.UnpackWeaponModeAndCooldown(packedWeaponMode, out byte mode, out _);
        if (mode > 3 || !VehiclePresentationCodec.ValidMagazine(magazine, rounds1 + rounds2 + rounds3)) { return false; }

        byte incomingSequence = (byte)(packedState >> 16);
        int slotPlusOne = slotPlusOneByItemId[itemId];
        int index;

        if (slotPlusOne != 0)
        {
            index = slotPlusOne - 1;
            ref CompactPresentationSlot existing = ref slots[index];
            if (existing.PackedState != 0 && now - existing.ReceivedAt <= StateTimeout)
            {
                byte previousSequence = (byte)(existing.PackedState >> 16);
                if (!Sequence8.IsNewer(incomingSequence, previousSequence))
                {
                    return false;
                }
            }
        }
        else
        {
            index = activeCount++;
            VehicleStorage.Ensure(ref slots, activeCount);
            slotPlusOneByItemId[itemId] = (ushort)(index + 1);
        }

        ref CompactPresentationSlot target = ref slots[index];
        target.PackedState = packedState;
        target.PackedCompressions = compressions;
        target.WheelSnow = wheelSnow;
        target.WheelSpeeds = wheelSpeeds;
        target.Powertrain = powertrain;
        target.EngineLoad = engineLoadByte;
        target.PackedSurfaces = packedSurfaces;
        target.ContactMask = contactMask; target.Soot = soot;
        target.EngineTemperature = engineTemperature;
        target.BarrelTemperature = barrelTemperature;
        target.Transmission = transmission; target.Magazine = magazine;
        target.ReceivedAt = now;
        target.Phase = phase;
        target.TurretAim = turretAim;
        target.FuelPercent = fuelPercent;
        target.PackedWeaponModeAndCooldown = packedWeaponMode;
        target.Rounds1 = rounds1;
        target.Rounds2 = rounds2;
        target.Rounds3 = rounds3;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGet(ushort itemId, out VehiclePresentationState state)
        => TryGetAtTime(itemId, Timing.TotalTime, out state);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetAtTime(ushort itemId, double now, out VehiclePresentationState state)
    {
        if (!active && activeCount == 0 || itemId == 0)
        {
            state = default;
            return false;
        }

        int slotPlusOne = slotPlusOneByItemId[itemId];
        if (slotPlusOne == 0)
        {
            state = default;
            return false;
        }

        ref readonly CompactPresentationSlot slot = ref slots[slotPlusOne - 1];
        if (slot.PackedState == 0 || now - slot.ReceivedAt > StateTimeout)
        {
            state = default;
            return false;
        }

        return VehiclePresentationCodec.TryUnpackSlot(in slot, out state);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetAge(ushort itemId, out float age)
    {
        age = float.PositiveInfinity;
        if (!active && activeCount == 0 || itemId == 0) { return false; }

        int slotPlusOne = slotPlusOneByItemId[itemId];
        if (slotPlusOne == 0) { return false; }

        ref readonly CompactPresentationSlot slot = ref slots[slotPlusOne - 1];
        if (slot.PackedState == 0) { return false; }

        double elapsed = Timing.TotalTime - slot.ReceivedAt;
        if (elapsed < 0.0 || elapsed > StateTimeout) { return false; }
        age = (float)elapsed;
        return true;
    }

#if SERVER
    private static void ReceiveDummy(IReadMessage message, Client client) { }

    internal static void SendFleet(VehicleFleet fleet, byte sequence)
    {
        if (!active || fleet == null || GameMain.Server == null || fleet.SlotCount == 0) return;
        bool heartbeat = Timing.TotalTime >= nextHeartbeat;
        if (heartbeat) nextHeartbeat = Timing.TotalTime + 1.2;
        VehicleStorage.Ensure(ref ServerStates, fleet.SlotCount);
        Available.Clear(); Changed.Clear();
        for (int i = 0; i < fleet.SlotCount; i++)
        {
            if (!fleet.IsActive(i) || fleet.ItemAt(i) is not { Removed: false, body: { Enabled: true } } item) continue;
            Available.Add(i);
            VehicleTelemetry state = fleet.StateAt(i);
            ServerSnapshot snapshot = new()
            {
                Packed = VehiclePresentationCodec.Pack(item.ID, 0, in state),
                Compressions = state.PackedCompressions,
                WheelSnow = state.WheelSnow, WheelSpeeds = state.WheelSpeeds, Powertrain = state.Powertrain, Wheeled = item.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled != null,
                Phase = VehiclePresentationCodec.PackTrackPhase(fleet.TrackPhaseAt(i) / Core.VehicleGeometry.For(item).LinkPitch),
                Detail = (byte)fleet.TurretAimAt(i) |
                    ((ulong)(byte)Math.Clamp((int)MathF.Round(state.EngineLoad * byte.MaxValue), 0, byte.MaxValue) << 8) |
                    ((ulong)state.FuelPercent << 16) | ((ulong)fleet.PackedWeaponModeAndCooldownAt(i) << 24) |
                    ((ulong)fleet.RoundsAt(i, 1) << 32) | ((ulong)fleet.RoundsAt(i, 2) << 40) |
                    ((ulong)fleet.RoundsAt(i, 3) << 48) | ((ulong)state.ContactMask << 56),
                Surfaces = state.PackedSurfaces,
                EngineTemperature = VehicleThermalModel.Pack(state.EngineTemperatureC),
                BarrelTemperature = VehicleThermalModel.Pack(state.BarrelTemperatureC),
                Transmission = fleet.TransmissionAt(i), Magazine = fleet.MagazineAt(i), Soot = item.GetComponent<VostokVehicleComponent>()?.SootLevel ?? 0
            };
            if (heartbeat || !snapshot.Equals(ServerStates[i])) Changed.Add(i);
            ServerStates[i] = snapshot;
        }
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < Recipients.Length; i++)
        {
            if (Recipients[i].Client == null) continue;
            bool connected = false;
            for (int c = 0; c < clients.Count; c++)
                if (ReferenceEquals(Recipients[i].Client, clients[c])) { connected = true; break; }
            if (!connected) Recipients[i] = default;
        }
        for (int c = 0; c < clients.Count; c++)
        {
            Client client = clients[c];
            if (client?.Connection == null || !VehicleConfigChannel.IsVerified(client)) continue;
            int recipientIndex = -1, empty = -1;
            for (int i = 0; i < Recipients.Length; i++)
            {
                if (ReferenceEquals(Recipients[i].Client, client)) { recipientIndex = i; break; }
                if (empty < 0 && Recipients[i].Client == null) empty = i;
            }
            if (recipientIndex < 0)
            {
                if (empty < 0) continue;
                recipientIndex = empty; Recipients[empty] = new Recipient { Client = client, Visible = new SlotMask() };
            }
            ref Recipient recipient = ref Recipients[recipientIndex];
            for (int first = 0; first < fleet.SlotCount; first += VehiclesPerPacket)
            {
                ulong selected = 0;
                for (int i = first; i < Math.Min(first + VehiclesPerPacket, fleet.SlotCount); i++)
                {
                    bool visible = Available.Contains(i) && VisibleTo(fleet.ItemAt(i), client);
                    if (visible && (Changed.Contains(i) || !recipient.Visible.Contains(i))) selected |= 1UL << (i - first);
                    if (visible) recipient.Visible.Add(i); else recipient.Visible.Remove(i);
                }
                int count = System.Numerics.BitOperations.PopCount(selected);
                if (count == 0) continue;
                IWriteMessage message = VostokNet.StartFrame();
                message.WriteByte((byte)count);
                while (selected != 0)
                {
                    int offset = System.Numerics.BitOperations.TrailingZeroCount(selected);
                    ServerStates[first + offset].Write(message, sequence);
                    selected &= selected - 1;
                }
                VostokNet.SendFrame(NetworkId, message, client.Connection);
            }
        }
    }
    private static bool VisibleTo(Item item, Client client) => item is { Removed: false, body.Enabled: true } && client != null &&
        (item.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled == null ||
         client.Character != null && VostokVehicleRiderComponent.TryGetSeat(client.Character, out Item seated, out _) && seated == item ||
         VehicleViewChannel.InterestDistanceSquared(client, item.WorldPosition) <= 14000f * 14000f);
#else
    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition < 8) { return; }
        int count = message.ReadByte();
        int remaining = message.LengthBits - message.BitPosition;
        if (count == 0 || count > VehiclesPerPacket || remaining < count * RecordBits || remaining > count * (RecordBits + WheeledBits)) return;
        double now = Timing.TotalTime;
        Span<CompactPresentationSlot> pending = stackalloc CompactPresentationSlot[VehiclesPerPacket];
        for (int i = 0; i < count; i++)
        {
            if (message.LengthBits - message.BitPosition < RecordBits) return;
            ulong packed = message.ReadUInt64();
            byte phase = message.ReadByte();
            ulong compressions = message.ReadUInt64();
            sbyte turretAim = unchecked((sbyte)message.ReadByte());
            byte engineLoadByte = message.ReadByte();
            byte fuelPercent = message.ReadByte();
            byte packedWeaponMode = message.ReadByte();
            byte rounds1 = message.ReadByte();
            byte rounds2 = message.ReadByte();
            byte rounds3 = message.ReadByte();
            uint surfaces = message.ReadUInt32();
            byte contactMask = message.ReadByte();
            ushort engineTemperature = message.ReadUInt16(), barrelTemperature = message.ReadUInt16(), transmission = message.ReadUInt16();
            ushort magazine = message.ReadUInt16();
            byte flags = message.ReadByte();
            ulong wheelSnow = 0, wheelSpeeds = 0;
            ushort powertrain = 0;
            if ((flags & 128) != 0)
            {
                if (message.LengthBits - message.BitPosition < WheeledBits) return;
                for (int k = 0; k < 6; k++) wheelSnow |= (ulong)message.ReadByte() << (k * 8);
                for (int k = 0; k < 6; k++) wheelSpeeds |= (ulong)message.ReadByte() << (k * 8);
                powertrain = message.ReadUInt16();
            }
            byte soot = (byte)(flags & 127);
            if (Math.Min(7, System.Numerics.BitOperations.PopCount((uint)contactMask)) != (int)(packed >> 61) || turretAim == sbyte.MinValue) return;
            pending[i] = new CompactPresentationSlot { PackedState = packed, Phase = phase, PackedCompressions = compressions,
                TurretAim = turretAim, EngineLoad = engineLoadByte, FuelPercent = fuelPercent, PackedWeaponModeAndCooldown = packedWeaponMode,
                Rounds1 = rounds1, Rounds2 = rounds2, Rounds3 = rounds3, PackedSurfaces = surfaces, ContactMask = contactMask,
                EngineTemperature = engineTemperature, BarrelTemperature = barrelTemperature, Transmission = transmission, Magazine = magazine,
                Soot = soot, WheelSnow = wheelSnow, WheelSpeeds = wheelSpeeds, Powertrain = powertrain };
            if (!VehiclePresentationCodec.TryUnpackSlot(in pending[i], out _)) return;
        }
        if (message.BitPosition != message.LengthBits) return;
        for (int i = 0; i < count; i++)
        {
            ref readonly CompactPresentationSlot value = ref pending[i];
            UpsertSlot(value.PackedState, value.Phase, value.PackedCompressions, value.TurretAim, value.EngineLoad, value.FuelPercent,
                value.PackedWeaponModeAndCooldown, value.Rounds1, value.Rounds2, value.Rounds3, now, value.PackedSurfaces, value.ContactMask,
                value.EngineTemperature, value.BarrelTemperature, value.Transmission, value.Magazine, value.Soot, value.WheelSnow, value.WheelSpeeds, value.Powertrain);
        }
    }
#endif
}
