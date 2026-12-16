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
    private static bool hasRequest;
    private static double lastRequestTime;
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
        pendingCharacter = 0;
        hasRequest = false;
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
            else if (seat == Core.VehicleSeats.Exit) exited = Plugin.AcceptSeatCommand(client, itemId, Core.VehicleSeats.Exit) && wasSeated;
            else Plugin.AcceptSeatCommand(client, itemId, seat);
        }
        byte actual = Core.VehicleSeats.Exit;
        if (client.Character != null && Entity.FindEntityByID(itemId) is Item vehicle && vehicle.HasTag(Plugin.VehicleTagId))
            for (int i = 0; i < Core.VehicleGeometry.For(vehicle).SeatCount; i++)
                if (VostokVehicleRiderComponent.ControllerForSeat(vehicle, i)?.User == client.Character) { actual = (byte)i; break; }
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
        if (!VehicleCrewStateChannel.AcceptSnapshot(itemId, revision, in roster) &&
            !VehicleCrewStateChannel.NewerSnapshotConfirmsSeat(itemId, revision, characterId, seat)) return;
        hasRequest = false;
        if (seated) character.SelectedItem = vehicle;
        else if (character.SelectedItem == vehicle) character.SelectedItem = null;
        if (exited == 1) VostokVehicleRiderComponent.ApplyServerExit(character, exitPosition, exitVelocity);
    }

    internal static void Send(ushort itemId, byte seat)
    {
        if (!active || itemId == 0 || seat >= Core.VehicleSeats.Max && seat != Core.VehicleSeats.Exit && seat != Core.VehicleSeats.Deck ||
            !VostokNet.IsClientConnected) { return; }
        double now = Timing.TotalTime;
        if (hasRequest && now - lastRequestTime > 1.25)
        {
            hasRequest = false;
        }
        if (hasRequest) return;
        if (!VehicleConfigChannel.IsReady)
        {
            pendingItem = itemId;
            pendingSeat = seat;
            pendingCharacter = Character.Controlled?.ID ?? 0;
            return;
        }
        IWriteMessage message = VostokNet.StartFrame();
        requestCharacter = Character.Controlled?.ID ?? 0;
        if (requestCharacter == 0) return;
        requestItem = itemId;
        requestSequence++;
        hasRequest = true;
        lastRequestTime = now;
        message.WriteUInt16(itemId);
        message.WriteUInt16(requestCharacter);
        message.WriteUInt16(requestSequence);
        message.WriteByte(seat);
        VostokNet.SendFrame(NetworkId, message);
    }

    internal static void FlushPending()
    {
        ushort item = pendingItem;
        byte seat = pendingSeat;
        bool sameCharacter = pendingCharacter != 0 && Character.Controlled?.ID == pendingCharacter;
        pendingItem = pendingCharacter = 0;
        if (item != 0 && sameCharacter && Entity.FindEntityByID(item) is Item { Removed: false }) Send(item, seat);
    }
#endif
}
