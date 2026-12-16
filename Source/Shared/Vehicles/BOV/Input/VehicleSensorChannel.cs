using Vostok.Core;
using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles.Input;

internal static class VehicleSensorChannel
{
    private const string StateId = "vostok.vehicles.sensors.v4";
    internal const uint IntervalTicks = 3u;
    private const uint FarIntervalTicks = 12u, RepeatTicks = 12u, HeartbeatTicks = 120u;
    private const float NearSquared = 7000f * 7000f, InterestSquared = 20000f * 20000f;
    private const byte PublicKind = 1, CrewKind = 2;
    private static bool active;
#if SERVER
    private sealed class Gates
    {
        internal readonly Dictionary<ushort, SnapshotSendGate> Public = new(), Crew = new();
        internal readonly List<ushort> Expired = new();
        internal uint SeenAt;
    }
    private static readonly Dictionary<Client, Gates> Clients = new();
    private static readonly List<Client> ExpiredClients = new();
    private static readonly byte[] PublicBuffer = new byte[SensorWire.PublicBytes], CrewBuffer = new byte[SensorWire.CrewBytes];
#else
    private static readonly EntityStateStore<Item, SnapshotClock> publicClocks = new(), crewClocks = new();
#endif

    internal static void Initialize()
    {
        Dispose();
        active = true;
#if SERVER
        VostokNet.ReceiveFrame(StateId, Ignore);
#else
        VostokNet.ReceiveFrame(StateId, Receive);
#endif
    }

    internal static void Dispose()
    {
        active = false;
        ResetRound();
    }

    internal static void ResetRound()
    {
#if SERVER
        Clients.Clear(); ExpiredClients.Clear();
#else
        publicClocks.Clear(); crewClocks.Clear();
#endif
    }

    internal static void RemoveItem(ushort itemId)
    {
#if !SERVER
        int index = publicClocks.Slot(itemId);
        if (index >= 0) publicClocks.RemoveAt(index);
        index = crewClocks.Slot(itemId);
        if (index >= 0) crewClocks.RemoveAt(index);
#endif
    }

#if SERVER
    private static void Ignore(IReadMessage message, Client client) { }

    internal static void SendFleet(VehicleFleet fleet, uint tick)
    {
        if (!active || GameMain.Server == null) return;
        var clients = GameMain.Server.ConnectedClients;
        for (int c = 0; c < clients.Count; c++)
        {
            Client client = clients[c];
            if (client?.Connection == null) continue;
            if (!Clients.TryGetValue(client, out Gates gates)) { gates = new Gates(); Clients.Add(client, gates); }
            gates.SeenAt = tick;
            if (!VehicleConfigChannel.IsVerified(client)) { gates.Public.Clear(); gates.Crew.Clear(); continue; }
            Item seated = client.Character != null && VostokVehicleRiderComponent.TryGetSeat(client.Character, out Item ridden, out _) ? ridden : null;
            for (int j = 0; j < fleet.SlotCount; j++)
            {
                if (!fleet.IsActive(j) || fleet.ItemAt(j) is not { Removed: false } item || item.GetComponent<VostokVehicleComponent>() is not { } tracked) continue;
                SensorSuite suite = tracked.Sensors;
                if (!suite.Spec.Any) continue;
                uint generation = fleet.HandleAt(j);
                bool aboard = seated == item;
                float distance = VehicleViewChannel.InterestDistanceSquared(client, item.WorldPosition);
                if (aboard || distance <= InterestSquared && (distance <= NearSquared || tick % FarIntervalTicks == 0))
                {
                    if (!gates.Public.TryGetValue(item.ID, out SnapshotSendGate gate)) { gate = new SnapshotSendGate(SensorWire.PublicBytes); gates.Public.Add(item.ID, gate); }
                    gate.SeenAt = tick;
                    SensorWire.WritePublic(PublicBuffer, suite);
                    if (gate.ShouldSend(generation, tick, PublicBuffer, RepeatTicks, HeartbeatTicks)) Send(client, item.ID, generation, tick, PublicKind, PublicBuffer);
                }
                if (!aboard) continue;
                if (!gates.Crew.TryGetValue(item.ID, out SnapshotSendGate crew)) { crew = new SnapshotSendGate(SensorWire.CrewBytes); gates.Crew.Add(item.ID, crew); }
                crew.SeenAt = tick;
                Array.Clear(CrewBuffer);
                int length = SensorWire.WriteCrew(CrewBuffer, suite);
                if (crew.ShouldSend(generation, tick, CrewBuffer, RepeatTicks, HeartbeatTicks)) Send(client, item.ID, generation, tick, CrewKind, CrewBuffer.AsSpan(0, length));
            }
            Expire(gates.Public, gates.Expired, tick);
            Expire(gates.Crew, gates.Expired, tick);
        }
        ExpiredClients.Clear();
        foreach (var pair in Clients) if (pair.Value.SeenAt != tick) ExpiredClients.Add(pair.Key);
        foreach (Client client in ExpiredClients) Clients.Remove(client);
    }

    private static void Expire(Dictionary<ushort, SnapshotSendGate> gates, List<ushort> expired, uint tick)
    {
        expired.Clear();
        foreach (var pair in gates) if (tick - pair.Value.SeenAt > HeartbeatTicks) expired.Add(pair.Key);
        foreach (ushort id in expired) gates.Remove(id);
    }

    private static void Send(Client client, ushort id, uint generation, uint tick, byte kind, ReadOnlySpan<byte> payload)
    {
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteUInt16(id); message.WriteUInt32(generation); message.WriteUInt32(tick); message.WriteByte(kind);
        message.WriteUInt16((ushort)payload.Length);
        for (int i = 0; i < payload.Length; i++) message.WriteByte(payload[i]);
        VostokNet.SendFrame(StateId, message, client.Connection, DeliveryMethod.Unreliable);
    }
#else
    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition < 104) return;
        ushort id = message.ReadUInt16(); uint generation = message.ReadUInt32(), tick = message.ReadUInt32();
        byte kind = message.ReadByte(); int length = message.ReadUInt16();
        if (length > SensorWire.CrewBytes || message.LengthBits - message.BitPosition != length * 8) return;
        Span<byte> payload = stackalloc byte[length];
        for (int i = 0; i < length; i++) payload[i] = message.ReadByte();
        if (generation == 0 || Entity.FindEntityByID(id) is not Item item ||
            item.GetComponent<VostokVehicleComponent>() is not { } tracked || !tracked.Tactical.HasSnapshot || generation != tracked.Tactical.Epoch) return;
        SensorSuite suite = tracked.Sensors;
        bool operating = VehicleSensorSystem.LocalOperator(item);
        if (kind == PublicKind)
        {
            if (length != SensorWire.PublicBytes) return;
            float yaw = suite.Sight.Yaw, elevation = suite.Sight.Elevation;
            if (!SensorWire.AcceptPublic(payload, suite, ref publicClocks.Upsert(id, item), tick)) return;
            if (operating && MathF.Abs(suite.Sight.Yaw - yaw) < SnapAngle && MathF.Abs(suite.Sight.Elevation - elevation) < SnapAngle)
            { suite.Sight.Yaw = yaw; suite.Sight.Elevation = elevation; }
            return;
        }
        if (kind != CrewKind) return;
        float command = suite.Sight.Command, zoom = suite.Sight.Zoom;
        bool commanded = suite.Sight.Commanded;
        if (!SensorWire.AcceptCrew(payload, suite, ref crewClocks.Upsert(id, item), tick)) return;
        if (operating && !suite.Track.Active && suite.CuedTrack == 0) { suite.Sight.Command = command; suite.Sight.Commanded = commanded; suite.Sight.Zoom = zoom; }
    }

    private const float SnapAngle = .035f;
#endif
}
