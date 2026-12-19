using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Input;

internal static class VehicleSeatChannel
{
    private const string NetworkId = "vostok.vehicles.seat.v5";
    private static bool active;
#if SERVER
    private struct Request
    {
        internal Client Client;
        internal ushort Character, Sequence;
        internal bool Received;
    }
    private static readonly Request[] Requests = new Request[64];
#endif
#if CLIENT
    private static ushort pendingItem;
    private static ushort pendingCharacter;
    private static byte pendingSeat;
    private static ushort requestSequence, requestCharacter, requestItem;
    private static byte requestSeat;
    private static bool hasRequest;
    private static double lastRequestTime;
    private static Character exitActor;
    private static Item exitTruck;
    private static NetworkConnection exitConnection;
    private static IWriteMessage exitFrame;
#endif

    internal static void Initialize()
    {
        active = true;
#if SERVER
        VostokNet.ReceiveFrame(NetworkId, Receive);
#else
        VostokNet.ReceiveFrame(NetworkId, Receive);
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
        Array.Clear(Requests, 0, Requests.Length);
#endif
#if CLIENT
        pendingItem = 0;
        pendingCharacter = requestCharacter = requestItem = 0;
        hasRequest = false;
        ClearExit();
#endif
    }

    internal static bool IsNewer(ushort incoming, ushort previous)
    {
        ushort distance = unchecked((ushort)(incoming - previous));
        return distance != 0 && distance < 32768;
    }
    internal static void RemoveItem(ushort itemId)
    {
#if CLIENT
        if (pendingItem == itemId) pendingItem = pendingCharacter = 0;
        if (exitTruck?.ID == itemId) ClearExit();
        if (requestItem == itemId) { requestItem = requestCharacter = 0; hasRequest = false; }
#endif
    }

#if SERVER
    private static int RequestSlot(Client client)
    {
        int empty = -1;
        for (int i = 0; i < Requests.Length; i++)
        {
            if (ReferenceEquals(Requests[i].Client, client)) return i;
            if (empty < 0 && Requests[i].Client == null) empty = i;
        }
        if (empty < 0)
        {
            var clients = GameMain.Server.ConnectedClients;
            for (int i = 0; i < Requests.Length; i++)
            {
                bool connected = false;
                for (int c = 0; c < clients.Count; c++)
                    if (ReferenceEquals(Requests[i].Client, clients[c])) { connected = true; break; }
                if (!connected) { Requests[i] = default; if (empty < 0) empty = i; }
            }
        }
        if (empty >= 0) Requests[empty].Client = client;
        return empty;
    }
    private static void Receive(IReadMessage message, Client client)
    {
        if (!active || client?.Connection == null || !VehicleConfigChannel.IsVerified(client) ||
            message.BitPosition < 0 || message.LengthBits - message.BitPosition != 56) { return; }
        ushort itemId = message.ReadUInt16();
        ushort characterId = message.ReadUInt16();
        ushort sequence = message.ReadUInt16();
        byte seat = message.ReadByte();
        if (itemId == 0 || seat >= Core.VehicleSeats.Max && seat != Core.VehicleSeats.Exit && seat != Core.VehicleSeats.Deck ||
            client.Character is not { IsDead: false, Removed: false } user || user.ID != characterId) return;
        bool exited = false;
        int requestIndex = RequestSlot(client);
        if (requestIndex < 0) return;
        ref Request previous = ref Requests[requestIndex];
        if (!previous.Received || previous.Character != characterId || IsNewer(sequence, previous.Sequence))
        {
            previous.Character = characterId; previous.Sequence = sequence; previous.Received = true;
            bool wasSeated = VostokVehicleRiderComponent.TryGetSeat(user, out Item previousVehicle, out _) && previousVehicle.ID == itemId;
            if (seat == Core.VehicleSeats.Deck) Plugin.BeginBoarding(user, itemId, Core.VehicleSeats.Deck);
            else if (seat == Core.VehicleSeats.Exit)
            {
                // A displaced intent must not cancel an approach to a different
                // vehicle made authoritative while this request was in flight.
                if (!VehicleApproachService.TryGetVehicle(user, out Item approaching) || approaching.ID == itemId)
                    exited = Plugin.AcceptSeatCommand(client, itemId, Core.VehicleSeats.Exit) && wasSeated && !VehicleBoardingService.IsEmerging(user);
            }
            else Plugin.AcceptSeatCommand(client, itemId, seat);
        }
        byte actual = VostokVehicleRiderComponent.TryGetSeat(user, out Item ride, out int occupied) && ride.ID == itemId
            ? (byte)occupied : Core.VehicleSeats.Exit;
        IWriteMessage reply = VostokNet.StartFrame();
        if (!Plugin.CaptureCrew(itemId, out uint revision, out Core.VehicleCrewRoster roster))
        {
            revision = 1;
            roster = default;
            actual = Core.VehicleSeats.Exit;
        }
        reply.WriteUInt16(itemId);
        reply.WriteUInt16(characterId);
        reply.WriteUInt16(sequence);
        reply.WriteByte(actual);
        reply.WriteByte(exited ? (byte)1 : (byte)0);
        Vector2 exitPosition = exited ? user.WorldPosition : Vector2.Zero;
        Vector2 exitVelocity = exited ? user.AnimController.Collider.LinearVelocity +
            (user.Submarine?.Velocity ?? Vector2.Zero) : Vector2.Zero;
        reply.WriteSingle(exitPosition.X); reply.WriteSingle(exitPosition.Y);
        reply.WriteSingle(exitVelocity.X); reply.WriteSingle(exitVelocity.Y);
        reply.WriteUInt32(revision);
        VehicleCrewRosterWire.Write(in roster, reply);
        VostokNet.SendFrame(NetworkId, reply, client.Connection);
    }
#else
    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition < 232) return;
        ushort itemId = message.ReadUInt16();
        ushort characterId = message.ReadUInt16();
        ushort sequence = message.ReadUInt16();
        byte seat = message.ReadByte();
        byte exited = message.ReadByte();
        Vector2 exitPosition = new(message.ReadSingle(), message.ReadSingle());
        Vector2 exitVelocity = new(message.ReadSingle(), message.ReadSingle());
        uint revision = message.ReadUInt32();
        if (!VehicleCrewRosterWire.TryRead(message, out Core.VehicleCrewRoster roster) || message.LengthBits != message.BitPosition) return;
        Character character = Character.Controlled;
        if (seat >= roster.Count && seat != Core.VehicleSeats.Exit || exited > 1 || exited == 1 && seat != Core.VehicleSeats.Exit ||
            !float.IsFinite(exitPosition.X) || !float.IsFinite(exitPosition.Y) ||
            !float.IsFinite(exitVelocity.X) || !float.IsFinite(exitVelocity.Y) ||
            character is not { Removed: false, IsDead: false } ||
            !hasRequest || character.ID != characterId || characterId != requestCharacter ||
            sequence != requestSequence || itemId != requestItem ||
            Entity.FindEntityByID(itemId) is not Item { Removed: false } vehicle || !vehicle.HasTag(Plugin.VehicleTagId))
        {
            return;
        }
        bool seated = seat < roster.Count;
        if (seated && roster[seat] != characterId || !seated && roster.Contains(characterId)) return;
        // The reply settles the command even if the independently published
        // roster has already superseded its payload.
        hasRequest = false;
        bool usable = VehicleCrewStateChannel.AcceptSnapshot(itemId, revision, in roster) ||
            VehicleCrewStateChannel.NewerSnapshotConfirmsSeat(itemId, revision, characterId, seat);
        if (usable && exited == 1) VostokVehicleRiderComponent.ApplyServerExit(character, exitPosition, exitVelocity);
    }

    internal static void Send(ushort itemId, byte seat)
    {
        if (!active || itemId == 0 || seat >= Core.VehicleSeats.Max && seat != Core.VehicleSeats.Exit && seat != Core.VehicleSeats.Deck ||
            !VostokNet.IsClientConnected) { return; }
        Character character = Character.Controlled;
        if (character == null) return;
        double now = Timing.TotalTime;
        if (seat == Core.VehicleSeats.Exit &&
            Entity.FindEntityByID(itemId) is Item { Removed: false } truck && C4310Passage.IsTruck(truck))
        {
            if (hasRequest && requestCharacter == character.ID && requestItem == itemId && requestSeat == seat) return;
            NetworkConnection connection = GameMain.Client?.ClientPeer?.ServerConnection;
            if (connection == null) return;
            if (exitActor != character || exitTruck != truck || !ReferenceEquals(exitConnection, connection))
            {
                exitActor = character; exitTruck = truck; exitConnection = connection; exitFrame = null;
            }
            if (pendingCharacter == character.ID) pendingItem = pendingCharacter = 0;
            PumpExit();
            return;
        }
        // Do not admit a second seat intent while Exit is waiting to reach
        // this connection. The stored frame owns the next sequence.
        if (exitActor == character) return;
        if (hasRequest && now - lastRequestTime > 1.25)
        {
            hasRequest = false;
        }
        if (hasRequest) return;
        if (!VehicleConfigChannel.IsReady)
        {
            pendingItem = itemId;
            pendingSeat = seat;
            pendingCharacter = character.ID;
            return;
        }
        SendCommand(itemId, character.ID, seat, now);
    }

    // X is an explicit superseding command, not another boarding attempt. It
    // can address the pending truck before the server has published a seat or a
    // traversal. A later sequence fences a delayed entry on the server and a
    // delayed entry reply on this client.
    internal static bool CancelPendingTruck(Character character)
    {
        if (!active || !VostokNet.IsClientConnected || character == null) return false;
        // The confirmation may arrive before the approach or traversal event.
        // Keep the last outbound entry as the fallback target across that gap.
        if (requestCharacter == character.ID && requestSeat != Core.VehicleSeats.Exit &&
            Entity.FindEntityByID(requestItem) is Item { Removed: false } sent && C4310Passage.IsTruck(sent))
        {
            if (pendingCharacter == character.ID) pendingItem = pendingCharacter = 0;
            Send(requestItem, Core.VehicleSeats.Exit);
            return true;
        }

        // The configuration handshake held the selection locally. Since it
        // never went onto the wire, cancelling it requires no server command.
        if (pendingCharacter == character.ID && pendingSeat != Core.VehicleSeats.Exit &&
            Entity.FindEntityByID(pendingItem) is Item { Removed: false } queued && C4310Passage.IsTruck(queued))
        {
            pendingItem = pendingCharacter = 0;
            return true;
        }
        return false;
    }

    private static void SendCommand(ushort itemId, ushort characterId, byte seat, double now)
    {
        ushort next = unchecked((ushort)(requestSequence + 1));
        if (VostokNet.TrySendFrameResult(NetworkId, CommandFrame(itemId, characterId, next, seat)) != SendResult.Sent) return;
        RecordSent(itemId, characterId, next, seat, now);
    }

    private static IWriteMessage CommandFrame(ushort itemId, ushort characterId, ushort sequence, byte seat)
    {
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteUInt16(itemId);
        message.WriteUInt16(characterId);
        message.WriteUInt16(sequence);
        message.WriteByte(seat);
        return message;
    }

    private static void RecordSent(ushort itemId, ushort characterId, ushort next, byte seat, double now)
    {
        requestCharacter = characterId;
        requestItem = itemId;
        requestSeat = seat;
        requestSequence = next;
        hasRequest = true;
        lastRequestTime = now;
    }

    private static void ClearExit()
    {
        exitActor = null; exitTruck = null; exitConnection = null; exitFrame = null;
    }

    // Retry the same command, not the key edge, on the ordinary input tick.
    // The local config ack and the transport can become ready on different ticks.
    internal static void PumpExit()
    {
        if (exitTruck == null) return;
        if (!active || exitActor is not { IsDead: false, Removed: false } || exitActor != Character.Controlled ||
            exitTruck.Removed || !ReferenceEquals(exitTruck, Entity.FindEntityByID(exitTruck.ID)) ||
            !ReferenceEquals(exitConnection, GameMain.Client?.ClientPeer?.ServerConnection))
        { ClearExit(); return; }
        if (!VehicleConfigChannel.IsReady || !VostokNet.IsClientConnected) return;

        ushort next = unchecked((ushort)(requestSequence + 1));
        exitFrame ??= CommandFrame(exitTruck.ID, exitActor.ID, next, Core.VehicleSeats.Exit);
        SendResult sent = VostokNet.TrySendFrameResult(NetworkId, exitFrame);
        if (sent == SendResult.Sent)
        {
            RecordSent(exitTruck.ID, exitActor.ID, next, Core.VehicleSeats.Exit, Timing.TotalTime);
            ClearExit();
        }
        else if (sent is SendResult.Closing or SendResult.ProtocolMismatch or SendResult.Invalid or SendResult.Oversized)
        {
            ClearExit();
        }
    }

    internal static void FlushPending()
    {
        PumpExit();
        ushort item = pendingItem;
        byte seat = pendingSeat;
        bool sameCharacter = pendingCharacter != 0 && Character.Controlled?.ID == pendingCharacter;
        pendingItem = pendingCharacter = 0;
        if (item != 0 && sameCharacter && Entity.FindEntityByID(item) is Item { Removed: false })
            Send(item, seat);
    }
#endif
}
