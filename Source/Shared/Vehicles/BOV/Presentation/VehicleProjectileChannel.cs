using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleProjectileChannel
{
    private const string NetworkId = "vostok.vehicles.flight.v3";
    private static bool active;
    internal const string EpochTag = "bovflightepoch_";
#if SERVER
    private static ulong eventClock;
#endif
#if CLIENT
    private struct State { internal ProjectileMotionReceipt Receipt; internal bool Bound; internal double Received; }
    private const double StateLifetime = 2;
    private static readonly EntityStateStore<Item, State> States = new();
#endif
    internal static void Initialize()
    {
        active = true; Reset();
#if SERVER
        VostokNet.ReceiveFrame(NetworkId, Ignore);
#else
        VostokNet.ReceiveFrame(NetworkId, Receive);
#endif
    }
    internal static void Reset()
    {
#if CLIENT
        States.Clear();
#endif
    }
    internal static void Dispose() { active = false; Reset(); }
    internal static void Remove(Item item)
    {
#if CLIENT
        int slot = States.Index(item.ID, item);
        if (slot >= 0) States.RemoveAt(slot);
#endif
    }
#if SERVER
    private const float NearInterest = 6000f, FarInterest = 18000f;
    private static readonly byte[] FarSteps = new byte[ushort.MaxValue + 1];
    private static void Ignore(IReadMessage message, Client client) { }
    internal static void Send(Item item, ulong epoch, in ProjectileMotion motion, bool reliable = false)
    {
        if (!active || GameMain.Server == null || item == null || epoch == 0 || !motion.Valid) return;
        ulong clock = eventClock = Math.Max(eventClock + 1, (ulong)DateTime.UtcNow.Ticks);
        bool always = motion.Stopped || reliable;
        byte step = ++FarSteps[item.ID];
        Vector2 world = FarseerPhysics.ConvertUnits.ToDisplayUnits(motion.Position);
        Span<byte> packet = stackalloc byte[ProjectileMotionWire.Bytes];
        ProjectileMotionWire.Write(packet, item.ID, epoch, clock, in motion);
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < clients.Count; i++)
        {
            Client client = clients[i];
            if (client?.Connection == null || !VehicleConfigChannel.IsVerified(client)) continue;
            if (!always)
            {
                float interest = Input.VehicleViewChannel.InterestDistanceSquared(client, world);
                if (interest > FarInterest * FarInterest || interest > NearInterest * NearInterest && step % 3 != 0) continue;
            }
            IWriteMessage message = VostokNet.StartFrame();
            for (int b = 0; b < packet.Length; b++) message.WriteByte(packet[b]);
            VostokNet.SendFrame(NetworkId, message, client.Connection);
        }
    }
#else
    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition != ProjectileMotionWire.Bytes * 8) return;
        Span<byte> packet = stackalloc byte[ProjectileMotionWire.Bytes];
        for (int b = 0; b < packet.Length; b++) packet[b] = message.ReadByte();
        if (!ProjectileMotionWire.Read(packet, out ushort id, out ulong epoch, out ulong clock, out ProjectileMotion motion)) return;
        if (Entity.FindEntityByID(id) is not Item { Removed: false } owner) return;
        ref State state = ref States.Upsert(id, owner);
        if (!state.Bound)
        {
            ulong expected = VehicleEntityEpoch.Read(owner, EpochTag);
            if (expected == 0) return;
            state.Receipt = new ProjectileMotionReceipt(expected); state.Bound = true;
        }
        if (!state.Receipt.Accept(epoch, clock, in motion)) return;
        state.Received = Timing.TotalTime;
    }
    internal static bool TryGet(Item item, ref ulong clock, out ProjectileMotion motion)
    {
        motion = default;
        if (item == null) return false;
        int slot = States.Index(item.ID, item);
        if (slot < 0) return false;
        ref State state = ref States.At(slot);
        if (state.Receipt.Clock <= clock || !state.Receipt.Motion.Stopped && Timing.TotalTime - state.Received > StateLifetime) return false;
        clock = state.Receipt.Clock; motion = state.Receipt.Motion;
        return true;
    }
#endif
}
