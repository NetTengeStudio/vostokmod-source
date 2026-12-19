using Vostok.Core;
using System;
using System.Collections.Generic;
using Vostok.Vehicles.Core;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Rotorcraft;

namespace Vostok.Vehicles.Input;

internal static class VehicleRotorChannel
{
    private const string InputId = "vostok.vehicles.rotorinput.v4", StateId = "vostok.vehicles.rotor.v14";
    internal const uint IntervalTicks = 3u;
#if SERVER
    private const uint DistantIntervalTicks = 30u;
    internal const uint FarEverySends = 2u, DistantEverySends = 10u;
    private static uint sendSlot;

    internal static bool ShouldSendForPeer(uint slot, int peerIndex, uint everySends) =>
        everySends <= 1u || unchecked(slot + (uint)peerIndex) % everySends == 0u;
#endif
    private const float NearSquared = 6000f * 6000f, DistantSquared = 14000f * 14000f;
    private static bool active;
    internal const int PayloadBudget = 1024, MaximumEntries = (PayloadBudget - 4) / (6 + RotorcraftWire.StateBytes);
#if SERVER
    private sealed class ClientSnapshots
    {
        internal readonly Dictionary<ushort, SnapshotSendGate> Entities = new();
        internal readonly List<ushort> Expired = new();
        internal uint SeenAt;
    }
    private static readonly Dictionary<Client, ClientSnapshots> Snapshots = new();
    private static readonly List<Client> ExpiredClients = new();
#endif

    internal static void Initialize()
    {
        Dispose();
        active = true;
#if SERVER
        VostokNet.ReceiveFrame(InputId, ReceiveInput);
        VostokNet.ReceiveFrame(StateId, Ignore);
#else
        VostokNet.ReceiveFrame(InputId, Ignore);
        VostokNet.ReceiveFrame(StateId, ReceiveState);
#endif
    }

    internal static void Dispose()
    {
        active = false;
#if SERVER
        sendSlot = 0;
        Snapshots.Clear(); ExpiredClients.Clear();
#endif
    }

    internal static bool CanFly(Item vehicle, Character pilot) => CanFly(vehicle, pilot, out _);

    internal static bool CanFly(Item vehicle, Character pilot, out int seat)
    {
        seat = -1;
        if (pilot is not { Removed: false, IsDead: false, IsIncapacitated: false } || vehicle is not { Removed: false, Condition: > 0f } ||
            !VostokVehicleRiderComponent.TryGetSeat(pilot, out Item seated, out seat) || seated != vehicle ||
            vehicle.GetComponent<VostokVehicleComponent>() is not { Rotor: not null } tracked) return false;
        if (seat == 0) return tracked.Modules.Condition(VehicleModuleId.Driver) < VehicleModuleCondition.Disabled;
        return seat == 1 && tracked.Modules.Condition(VehicleModuleId.Gunner) < VehicleModuleCondition.Disabled &&
            (tracked.Modules.Condition(VehicleModuleId.Driver) >= VehicleModuleCondition.Disabled ||
                VostokVehicleRiderComponent.Occupant(vehicle, 0) is not { IsDead: false, IsIncapacitated: false });
    }

#if SERVER
    private static void Ignore(IReadMessage message, Client client) { }

    private static void ReceiveInput(IReadMessage message, Client client)
    {
        if (!active || !VehicleConfigChannel.IsVerified(client) || message.BitPosition < 0 ||
            message.LengthBits - message.BitPosition != (16 + RotorcraftWire.InputBytes) * 8) return;
        ushort itemId = message.ReadUInt16();
        uint epoch = message.ReadUInt32();
        uint sequence = message.ReadUInt32();
        ushort actor = message.ReadUInt16(); uint ownerEpoch = message.ReadUInt32();
        Span<byte> bytes = stackalloc byte[RotorcraftWire.InputBytes];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = message.ReadByte();
        if (!RotorcraftWire.ReadInput(bytes, out PilotInput input, out float lever)) return;
        if (actor == 0 || client.Character?.ID != actor || epoch == 0 || epoch != Plugin.VehicleGeneration(itemId) || client.Character is not { IsDead: false, Removed: false, IsIncapacitated: false } pilot || Entity.FindEntityByID(itemId) is not Item vehicle ||
            vehicle.GetComponent<VostokVehicleComponent>() is not { Rotor: { } runtime } tracked || !CanFly(vehicle, pilot)) return;
        if (!tracked.AcceptRotorInput(pilot, sequence, in input, ownerEpoch)) return;
        if (!input.Hover) runtime.Control.Lever = lever;
    }

    private static byte[] encodedRotorScratch = new byte[16 * RotorcraftWire.StateBytes];
    private static Item[] encodedRotorItems = new Item[16];
    private static uint[] encodedRotorGens = new uint[16];

    internal static void SendFleet(VehicleFleet fleet, uint tick)
    {
        if (!active || GameMain.Server == null) return;
        var clients = GameMain.Server.ConnectedClients;
        if (clients.Count == 0 || fleet.SlotCount == 0) return;

        // Encode-Once rotor states before client fan-out loop
        int rotorCount = 0;
        for (int j = 0; j < fleet.SlotCount; j++)
        {
            if (!fleet.IsActive(j) || fleet.ItemAt(j) is not { Removed: false } item ||
                item.GetComponent<VostokVehicleComponent>() is not { Rotor: { } runtime } tracked) continue;
            if (rotorCount >= encodedRotorItems.Length)
            {
                int next = encodedRotorItems.Length * 2;
                Array.Resize(ref encodedRotorItems, next);
                Array.Resize(ref encodedRotorGens, next);
                Array.Resize(ref encodedRotorScratch, next * RotorcraftWire.StateBytes);
            }
            encodedRotorItems[rotorCount] = item;
            encodedRotorGens[rotorCount] = fleet.HandleAt(j);
            RotorcraftWire.WriteState(encodedRotorScratch.AsSpan(rotorCount * RotorcraftWire.StateBytes, RotorcraftWire.StateBytes), runtime, tracked.Ignition.Requested);
            rotorCount++;
        }
        if (rotorCount == 0) return;

        uint slot = sendSlot++;
        for (int c = 0; c < clients.Count; c++)
        {
            Client client = clients[c];
            if (client?.Connection == null) continue;
            if (!Snapshots.TryGetValue(client, out ClientSnapshots cache)) { cache = new(); Snapshots.Add(client, cache); }
            cache.SeenAt = tick;
            if (!VehicleConfigChannel.IsVerified(client)) { cache.Entities.Clear(); continue; }
            IWriteMessage message = null;
            int count = 0;
            for (int r = 0; r < rotorCount; r++)
            {
                Item item = encodedRotorItems[r];
                if (!cache.Entities.TryGetValue(item.ID, out SnapshotSendGate gate)) { gate = new(RotorcraftWire.StateBytes); cache.Entities.Add(item.ID, gate); }
                gate.SeenAt = tick;
                float distance = VehicleViewChannel.InterestDistanceSquared(client, item.WorldPosition);
                bool aboard = client.Character != null && VostokVehicleRiderComponent.TryGetSeat(client.Character, out Item seated, out _) && seated == item;
                if (!aboard && distance > NearSquared && !ShouldSendForPeer(slot, c, distance > DistantSquared ? DistantEverySends : FarEverySends)) continue;
                uint generation = encodedRotorGens[r];
                ReadOnlySpan<byte> bytes = encodedRotorScratch.AsSpan(r * RotorcraftWire.StateBytes, RotorcraftWire.StateBytes);
                if (!gate.ShouldSend(generation, tick, bytes, 2 * DistantIntervalTicks, 2 * DistantIntervalTicks)) continue;
                message ??= VostokNet.StartFrame();
                if (count == 0) { message.WriteUInt32(tick); }
                message.WriteUInt16(item.ID);
                message.WriteUInt32(generation);
                for (int i = 0; i < bytes.Length; i++) message.WriteByte(bytes[i]);
                count++;
                if (count == MaximumEntries)
                {
                    VostokNet.SendFrame(StateId, message, client.Connection, DeliveryMethod.Unreliable);
                    message = null; count = 0;
                }
            }
            if (message != null) VostokNet.SendFrame(StateId, message, client.Connection, DeliveryMethod.Unreliable);
            cache.Expired.Clear();
            foreach (var pair in cache.Entities) if (pair.Value.SeenAt != tick) cache.Expired.Add(pair.Key);
            foreach (ushort id in cache.Expired) cache.Entities.Remove(id);
        }
        ExpiredClients.Clear();
        foreach (var pair in Snapshots) if (pair.Value.SeenAt != tick) ExpiredClients.Add(pair.Key);
        foreach (Client client in ExpiredClients) Snapshots.Remove(client);
    }
#else
    private static void Ignore(IReadMessage message) { }

    private static void ReceiveState(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0) return;
        int remaining = message.LengthBits - message.BitPosition - 32;
        int record = (6 + RotorcraftWire.StateBytes) * 8;
        if (remaining <= 0 || remaining % record != 0) return;
        uint tick = message.ReadUInt32();
        Span<byte> bytes = stackalloc byte[RotorcraftWire.StateBytes];
        for (int r = remaining / record; r > 0; r--)
        {
            ushort id = message.ReadUInt16();
            uint epoch = message.ReadUInt32();
            for (int i = 0; i < bytes.Length; i++) bytes[i] = message.ReadByte();
            if (Entity.FindEntityByID(id) is not Item item || item.GetComponent<VostokVehicleComponent>() is not { Rotor: { } runtime } tracked) continue;
            if (!runtime.CanAcceptRemote(epoch, tick)) continue;
            if (RotorcraftInputSampler.Flying(item, out _) && !RotorcraftWire.IsCinematic(bytes))
            {
                if (Reconcile(runtime, bytes)) runtime.AcceptedRemote(epoch, tick);
            }
            else if (RotorcraftWire.ReadState(bytes, runtime, item.body?.Rotation ?? 0f, tracked.Steering.Heading, out bool master))
            {
                runtime.AcceptedRemote(epoch, tick);
                tracked.Ignition.Remote(!master ? VehicleIgnitionState.Off : runtime.State.Power.Starting || !runtime.State.Power.AnyRunning
                    ? VehicleIgnitionState.Starting : VehicleIgnitionState.Running);
            }
        }
    }

    private static RotorcraftRuntime shadow;

    private static bool Reconcile(RotorcraftRuntime runtime, ReadOnlySpan<byte> bytes)
    {
        if (shadow?.Spec != runtime.Spec) shadow = new RotorcraftRuntime(runtime.Spec, 1);
        if (!RotorcraftWire.ReadState(bytes, shadow, 0f, 0f, out _)) return false;
        runtime.Reconcile(shadow);
        return true;
    }

    internal static void SendInput(Item vehicle, in PilotInput input, float lever, uint sequence, bool reliable = false)
    {
        if (!active || !VehicleConfigChannel.IsReady || vehicle is not { Removed: false } || Character.Controlled is not { Removed: false, IsDead: false } actor ||
            vehicle.GetComponent<VostokVehicleComponent>() is not { Tactical.HasSnapshot: true, Rotor: not null } tracked || !VostokNet.IsClientConnected) return;
        Span<byte> bytes = stackalloc byte[RotorcraftWire.InputBytes];
        RotorcraftWire.WriteInput(bytes, in input, lever);
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteUInt16(vehicle.ID);
        message.WriteUInt32(tracked.Tactical.Epoch);
        message.WriteUInt32(sequence);
        message.WriteUInt16(actor.ID); message.WriteUInt32(tracked.Rotor.Stores.SalvoEpoch);
        for (int i = 0; i < bytes.Length; i++) message.WriteByte(bytes[i]);
        VostokNet.SendFrame(InputId, message, reliable ? DeliveryMethod.Reliable : DeliveryMethod.Unreliable);
    }
#endif
}
