using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Animation;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleBoardingChannel
{
    private const string Id = "vostok.vehicles.boarding.v10";
    private const int TruckBits = 32 + 64 + 8 + 32 + 32 + 32 + 32;
    private static bool active;
    internal static void Initialize()
    {
        active = true;
#if SERVER
        VostokNet.ReceiveFrame(Id, Ignore);
#else
        VostokNet.ReceiveFrame(Id, Receive);
#endif
    }
    internal static void Dispose() { active = false; VostokNet.ReceiveFrame(Id, null); VehicleBoardingService.Reset(); }
    internal static void Publish(Item vehicle, Character worker, byte seat, byte phase, float elapsed, uint revision, Vector2 start, bool onDeck, float standingHeight = 170, bool reverse = false, bool paused = false, bool reliable = true, VehicleDoorFrame? frame = null, Vector2 profile = default, float held = 0, float heading = 0, float tempo = 1, bool rewind = false, uint route = 0)
    {
#if SERVER
        if (!active || GameMain.Server == null || vehicle == null || worker == null) return;
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < clients.Count; i++)
        {
            Client client = clients[i];
            if (client?.Connection == null || !VehicleConfigChannel.IsVerified(client)) continue;
            if (client.Character != worker && (phase == 3 ||
                phase == 0 && VehicleViewChannel.InterestDistanceSquared(client, vehicle.WorldPosition) > 5000 * 5000)) continue;
            IWriteMessage message = VostokNet.StartFrame();
            message.WriteUInt16(vehicle.ID); message.WriteUInt16(worker.ID); message.WriteByte(seat);
            message.WriteByte(VehicleBoardingProtocol.Pack(phase, onDeck, reverse, paused, frame.HasValue, frame.HasValue && frame.Value.Direction < 0)); message.WriteSingle(elapsed); message.WriteUInt32(revision);
            message.WriteSingle(start.X); message.WriteSingle(start.Y); message.WriteSingle(standingHeight);
            if (frame.HasValue)
            {
                message.WriteSingle(frame.Value.Origin.X); message.WriteSingle(frame.Value.Origin.Y); message.WriteSingle(frame.Value.Rotation);
            }
            bool truck = C4310Passage.IsTruck(vehicle);
            if (truck)
            {
                message.WriteUInt32(Plugin.VehicleGeneration(vehicle.ID));
                message.WriteSingle(profile.X); message.WriteSingle(profile.Y);
                message.WriteSingle(heading);
                message.WriteByte((byte)((held == 1 ? 1 : 0) | (rewind ? 2 : 0)));
                message.WriteSingle(tempo);
                message.WriteSingle((float)Timing.TotalTime);
                message.WriteUInt32(route);
            }
            VostokNet.SendFrame(Id, message, client.Connection, !truck || reliable ? DeliveryMethod.Reliable : DeliveryMethod.Unreliable);
        }
#endif
    }
#if SERVER
    private static void Ignore(IReadMessage message, Client client) { }
#else
    private static void Receive(IReadMessage message)
    {
        int bits = message.LengthBits - message.BitPosition;
        bool truck = bits == VehicleBoardingProtocol.AnchoredPayloadBits + TruckBits ||
            bits == VehicleBoardingProtocol.PayloadBits + TruckBits;
        if (truck) bits -= TruckBits;
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || bits != VehicleBoardingProtocol.PayloadBits && bits != VehicleBoardingProtocol.AnchoredPayloadBits) return;
        ushort item = message.ReadUInt16(), character = message.ReadUInt16(); byte seat = message.ReadByte(), packed = message.ReadByte();
        float elapsed = message.ReadSingle(); uint revision = message.ReadUInt32();
        Vector2 start = new(message.ReadSingle(), message.ReadSingle());
        float standingHeight = message.ReadSingle();
        bool anchored = (packed & 32) != 0;
        if (!VehicleBoardingProtocol.Framed(bits, packed)) return;
        VehicleDoorFrame? frame = anchored ? new VehicleDoorFrame(new Vector2(message.ReadSingle(), message.ReadSingle()), message.ReadSingle(), (packed & 64) != 0 ? -1 : 1) : null;
        if (frame.HasValue && !frame.Value.Valid) return;
        Vector2 profile = default;
        byte held = 0;
        float heading = 0, tempo = 1, sent = 0;
        bool rewind = false;
        uint route = 0;
        if (truck)
        {
            uint epoch = message.ReadUInt32();
            profile = new(message.ReadSingle(), message.ReadSingle());
            heading = message.ReadSingle();
            byte flags = message.ReadByte();
            held = (byte)(flags & 1);
            rewind = (flags & 2) != 0;
            tempo = message.ReadSingle();
            sent = message.ReadSingle();
            route = message.ReadUInt32();
            if (flags > 3 || rewind && (packed & 8) == 0 || !float.IsFinite(tempo + sent) ||
                tempo is < .65f or > 1.35f || sent < 0) return;
            if (epoch == 0 || epoch != Plugin.VehicleGeneration(item) || !float.IsFinite(profile.X + profile.Y) ||
                MathF.Abs(profile.X) > 1600 || MathF.Abs(profile.Y) > 1600 || seat >= 10 || !float.IsFinite(heading) || MathF.Abs(heading) > 3.142f) return;
        }
        if (!VehicleBoardingProtocol.Valid(seat, packed, elapsed, start, standingHeight) ||
            Entity.FindEntityByID(item) is not Item { Removed: false } vehicle || !vehicle.HasTag(Plugin.VehicleTagId) || truck != C4310Passage.IsTruck(vehicle) ||
            Entity.FindEntityByID(character) is not Character { Removed: false } worker) return;
        VehicleBoardingService.Receive(vehicle, worker, seat, (byte)(packed & 3), elapsed, revision, start, (packed & 4) != 0, standingHeight, (packed & 8) != 0, (packed & 16) != 0, frame, profile, held, heading, tempo, sent, rewind, route);
    }
#endif
}
