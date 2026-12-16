using Vostok.Core;
using System;
using System.Collections.Generic;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Service;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Input;

internal static class VehicleTowChannel
{
    private const string CommandId = "vostok.vehicles.tow.command.v1", StateId = "vostok.vehicles.tow.state.v2";
    private static bool active;
    private const int ChunkSize = 16;
    private struct Snapshot { internal ushort Cable, A, B; internal uint GenerationA, GenerationB; internal float Length, AX, AY, BX, BY; internal byte Tension; }
#if SERVER
    private static uint stateSequence;
    private static double sendAt;
    private static readonly OwnerStateStore<Client, SnapshotDelivery> recipients = new();
    private static Snapshot[] outgoing = new Snapshot[ChunkSize];
    private static Vector2[] centres = new Vector2[ChunkSize];
    private static float[] radii = new float[ChunkSize];
    private static int[] visible = new int[ChunkSize];
#else
    private static uint sequence;
    private static readonly ChunkedSnapshot<Snapshot> pending = new(ChunkSize, VehicleStore.MaximumSlots);
    private static readonly HashSet<ushort> cables = new();
#endif
    internal static void Initialize()
    {
        active = true;
#if SERVER
        stateSequence = 0;
        sendAt = 0; recipients.Clear();
        VostokNet.ReceiveFrame(CommandId, ReceiveCommand);
        VostokNet.ReceiveFrame(StateId, Ignore);
#else
        sequence = 0; pending.Reset(); cables.Clear();
        VostokNet.ReceiveFrame(CommandId, Ignore);
        VostokNet.ReceiveFrame(StateId, ReceiveState);
#endif
    }
    internal static void Dispose() { active = false; ResetConnection(); }
    internal static void ResetConnection()
    {
        VehicleTowService.Reset();
#if SERVER
        sendAt = 0; recipients.Clear();
#else
        pending.Reset(); cables.Clear();
#endif
    }
    internal static void Update()
    {
#if SERVER
        if (!active || GameMain.Server == null || Timing.TotalTime < sendAt) return;
        sendAt = Timing.TotalTime + .25;
        int count = 0;
        foreach (var tether in VehicleTowService.Tethers)
        {
            if (tether.Cable is not { Removed: false } || tether.A is not { Removed: false }) continue;
            VehicleStorage.Ensure(ref outgoing, count + 1); VehicleStorage.Ensure(ref centres, count + 1);
            VehicleStorage.Ensure(ref radii, count + 1); VehicleStorage.Ensure(ref visible, count + 1);
            Vector2 a = VehicleAccessGeometry.World(tether.A, tether.AnchorA);
            Vector2 b = tether.B == null ? tether.Cable.WorldPosition : VehicleAccessGeometry.World(tether.B, tether.AnchorB);
            float distance = Vector2.Distance(a, b);
            float length = tether.B == null ? tether.Cable.GetComponent<VostokVehicleTowCableComponent>().LengthMetres : tether.Length;
            centres[count] = (a + b) * .5f; radii[count] = distance * .5f + VehicleTowAnchor.Sag(distance, length);
            outgoing[count++] = new Snapshot { Cable = tether.Cable.ID, A = tether.A.ID, B = tether.B?.ID ?? 0,
                GenerationA = tether.GenerationA, GenerationB = tether.GenerationB, Length = tether.Length,
                AX = tether.AnchorA.X, AY = tether.AnchorA.Y, BX = tether.AnchorB.X, BY = tether.AnchorB.Y,
                Tension = (byte)Math.Clamp((int)(tether.Tension * 255), 0, 255) };
        }
        uint tick = ++stateSequence;
        var connected = GameMain.Server.ConnectedClients;
        for (int i = recipients.Count - 1; i >= 0; i--)
        {
            bool present = false;
            for (int c = 0; c < connected.Count; c++) if (ReferenceEquals(recipients.OwnerAt(i), connected[c])) { present = true; break; }
            if (!present) recipients.RemoveAt(i);
        }
        foreach (Client client in connected)
        {
            if (client.Connection == null || !VehicleConfigChannel.IsVerified(client)) continue;
            int total = 0; ulong hash = 14695981039346656037UL;
            void Mix(uint value) => hash = (hash ^ value) * 1099511628211UL;
            for (int i = 0; i < count; i++)
            {
                if (VehicleViewChannel.InterestDistanceSquared(client, centres[i]) > (radii[i] + ViewInterest.MaximumViewRadius) * (radii[i] + ViewInterest.MaximumViewRadius)) continue;
                visible[total++] = i;
                ref readonly Snapshot v = ref outgoing[i];
                Mix(v.Cable); Mix(v.A); Mix(v.B); Mix(v.GenerationA); Mix(v.GenerationB);
                Mix(BitConverter.SingleToUInt32Bits(v.Length)); Mix(BitConverter.SingleToUInt32Bits(v.AX)); Mix(BitConverter.SingleToUInt32Bits(v.AY));
                Mix(BitConverter.SingleToUInt32Bits(v.BX)); Mix(BitConverter.SingleToUInt32Bits(v.BY)); Mix(v.Tension);
            }
            Mix((uint)total);
            if (!recipients.GetOrAdd(client).Due(hash, Timing.TotalTime, 1)) continue;
            int offset = 0;
            do
            {
                int length = Math.Min(ChunkSize, total - offset);
                IWriteMessage message = VostokNet.StartFrame();
                message.WriteUInt32(tick); message.WriteUInt32((uint)total); message.WriteUInt32((uint)offset); message.WriteByte((byte)length);
                for (int i = offset; i < offset + length; i++)
                {
                    ref readonly Snapshot v = ref outgoing[visible[i]];
                    message.WriteUInt16(v.Cable); message.WriteUInt16(v.A); message.WriteUInt16(v.B);
                    message.WriteUInt32(v.GenerationA); message.WriteUInt32(v.GenerationB);
                    message.WriteSingle(v.Length); message.WriteSingle(v.AX); message.WriteSingle(v.AY);
                    message.WriteSingle(v.BX); message.WriteSingle(v.BY); message.WriteByte(v.Tension);
                }
                VostokNet.SendFrame(StateId, message, client.Connection);
                offset += length;
            } while (offset < total);
        }
#endif
    }
#if SERVER
    private static void Ignore(IReadMessage message, Client client) { }
    private static void ReceiveCommand(IReadMessage message, Client client)
    {
        if (!active || !VehicleConfigChannel.IsVerified(client) || message.BitPosition < 0 || message.LengthBits - message.BitPosition != 96) return;
        ushort cable = message.ReadUInt16(), vehicle = message.ReadUInt16(); uint epoch = message.ReadUInt32(), tick = message.ReadUInt32();
        if (epoch == 0 || epoch != Plugin.VehicleGeneration(vehicle) || Entity.FindEntityByID(cable) is not Item rope ||
            Entity.FindEntityByID(vehicle) is not Item target) return;
        VehicleTowService.Select(client.Character, target, rope, tick);
    }
#else
    private static void Ignore(IReadMessage message) { }
    private static void ReceiveState(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition < 104) return;
        uint tick = message.ReadUInt32(), total = message.ReadUInt32(), offset = message.ReadUInt32();
        int count = message.ReadByte();
        if (count > ChunkSize || total > VehicleStore.MaximumSlots || offset > total || message.LengthBits - message.BitPosition != count * 280) return;
        Span<Snapshot> data = stackalloc Snapshot[ChunkSize];
        for (int i = 0; i < count; i++)
        {
            ref Snapshot v = ref data[i];
            v.Cable = message.ReadUInt16(); v.A = message.ReadUInt16(); v.B = message.ReadUInt16();
            v.GenerationA = message.ReadUInt32(); v.GenerationB = message.ReadUInt32();
            v.Length = message.ReadSingle(); v.AX = message.ReadSingle(); v.AY = message.ReadSingle();
            v.BX = message.ReadSingle(); v.BY = message.ReadSingle(); v.Tension = message.ReadByte();
            if (v.Cable == 0 || v.A == 0 || v.A == v.B || v.GenerationA == 0 || (v.B == 0 ? v.GenerationB != 0 : v.GenerationB == 0) || !float.IsFinite(v.Length) || v.Length is < 0 or > 40 ||
                !float.IsFinite(v.AX) || !float.IsFinite(v.AY) || !float.IsFinite(v.BX) || !float.IsFinite(v.BY) ||
                MathF.Abs(v.AX) > 5000 || MathF.Abs(v.AY) > 5000 || MathF.Abs(v.BX) > 5000 || MathF.Abs(v.BY) > 5000) return;
            for (int j = 0; j < i; j++) if (data[j].Cable == v.Cable) return;
        }
        if (!pending.Accept(tick, (int)total, (int)offset, data[..count], out ReadOnlySpan<Snapshot> snapshot)) return;
        cables.Clear();
        for (int i = 0; i < snapshot.Length; i++) if (!cables.Add(snapshot[i].Cable)) return;
        VehicleStorage.Ensure(ref VehicleTowService.Tethers, snapshot.Length);
        VehicleTowService.Reset();
        for (int i = 0; i < snapshot.Length; i++)
        {
            ref readonly Snapshot v = ref snapshot[i];
            if (Entity.FindEntityByID(v.Cable) is not Item cable || cable.GetComponent<VostokVehicleTowCableComponent>() == null ||
                Entity.FindEntityByID(v.A) is not Item a || !a.HasTag(Plugin.VehicleTagId) ||
                v.B != 0 && (Entity.FindEntityByID(v.B) is not Item b || !b.HasTag(Plugin.VehicleTagId))) continue;
            Item endpointB = Entity.FindEntityByID(v.B) as Item;
            var trackedA = a.GetComponent<VostokVehicleComponent>(); var trackedB = endpointB?.GetComponent<VostokVehicleComponent>();
            if (trackedA?.Tactical.HasSnapshot != true || trackedA.Tactical.Epoch != v.GenerationA ||
                endpointB != null && (trackedB?.Tactical.HasSnapshot != true || trackedB.Tactical.Epoch != v.GenerationB)) continue;
            VehicleTowService.Tethers[i] = new VehicleTowService.Tether { Cable = cable, A = a, B = Entity.FindEntityByID(v.B) as Item,
                GenerationA = v.GenerationA, GenerationB = v.GenerationB,
                AnchorA = new(v.AX, v.AY), AnchorB = new(v.BX, v.BY), Length = v.Length, Tension = v.Tension / 255f };
        }
    }
    internal static void Send(Item target, Item cable)
    {
        if (GameMain.NetworkMember == null) { VehicleTowService.Select(Character.Controlled, target, cable, ++sequence); return; }
        if (!active || !VehicleConfigChannel.IsReady || target.GetComponent<VostokVehicleComponent>() is not { } tracked ||
            !tracked.Tactical.HasSnapshot || !VostokNet.IsClientConnected) return;
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteUInt16(cable.ID); message.WriteUInt16(target.ID); message.WriteUInt32(tracked.Tactical.Epoch); message.WriteUInt32(++sequence);
        VostokNet.SendFrame(CommandId, message);
    }
#endif
}
