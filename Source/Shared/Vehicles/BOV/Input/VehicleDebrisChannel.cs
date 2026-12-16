using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Rotorcraft;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Input;

internal static class VehicleDebrisChannel
{
    private const string StateId = "vostok.vehicles.debris.state.v4";
    private const int RecordBytes = 47, MaximumEntries = (1024 - 5) / RecordBytes;
    private static bool active;
#if SERVER
    private static uint sequence;
    private static double sendAt;
#endif
    internal static void Initialize()
    {
        active = true;
        Reset();
#if SERVER
        VostokNet.ReceiveFrame(StateId, Ignore);
#else
        VostokNet.ReceiveFrame(StateId, Receive);
#endif
    }
    internal static void Dispose() { active = false; Reset(); }
    internal static void Reset()
    {
        foreach (VehicleWreckComponent wreck in VehicleWreckComponent.All) wreck.SnapshotClock = default;
#if SERVER
        sequence = 0;
        sendAt = 0;
#endif
    }
    internal static void Update()
    {
#if SERVER
        if (!active || GameMain.Server == null || Timing.TotalTime < sendAt) return;
        sendAt = Timing.TotalTime + 1.0;
        Span<Snapshot> data = stackalloc Snapshot[MaximumEntries];
        int count = 0;
        uint tick = ++sequence;
        foreach (VehicleWreckComponent wreck in VehicleWreckComponent.All)
        {
            if (wreck.Owner is not { Removed: false, body: not null } owner) continue;
            wreck.EnsureIdentity();
            data[count++] = new Snapshot { Id = owner.ID, Identity = wreck.Identity, WorldPosition = owner.WorldPosition,
                Yaw = VehicleTacticalChannel.Angle(wreck.PoseYaw),
                Pitch = wreck.PosePitch, Age = (ushort)Math.Clamp((int)wreck.WreckAgeSeconds, 0, 65535),
                Section = wreck is VostokVehicleSectionWreckComponent, Rotation = wreck is VostokVehicleSectionWreckComponent section ? section.Rotation : default,
                Rates = wreck is VostokVehicleSectionWreckComponent rotating ? rotating.Rates : default };
            if (count < data.Length) continue;
            Send(data, tick);
            count = 0;
        }
        if (count > 0) Send(data[..count], tick);
#endif
    }
    private struct Snapshot { internal ushort Id, Yaw, Age; internal ulong Identity; internal Vector2 WorldPosition; internal float Pitch; internal bool Section; internal Quaternion Rotation; internal Vector3 Rates; }
#if SERVER
    private const float DebrisInterestSquared = 18000f * 18000f;
    private static void Send(ReadOnlySpan<Snapshot> data, uint tick)
    {
        var clients = GameMain.Server.ConnectedClients;
        for (int c = 0; c < clients.Count; c++)
        {
            Client client = clients[c];
            if (client?.Connection == null || !VehicleConfigChannel.IsVerified(client)) continue;
            int visibleCount = 0;
            uint visibleMask = 0;
            for (int i = 0; i < data.Length; i++)
            {
                if (VehicleViewChannel.InterestDistanceSquared(client, data[i].WorldPosition) > DebrisInterestSquared) continue;
                visibleMask |= 1u << i;
                visibleCount++;
            }
            if (visibleCount == 0) continue;
            IWriteMessage message = VostokNet.StartFrame();
            message.WriteByte((byte)visibleCount); message.WriteUInt32(tick);
            for (int i = 0; i < data.Length; i++)
            {
                if ((visibleMask & (1u << i)) == 0) continue;
                ref readonly Snapshot s = ref data[i];
                message.WriteUInt16(s.Id); message.WriteUInt64(s.Identity); message.WriteUInt16(s.Yaw);
                message.WriteSingle(s.Pitch); message.WriteUInt16(s.Age); message.WriteByte(s.Section ? (byte)1 : (byte)0);
                message.WriteSingle(s.Rotation.X); message.WriteSingle(s.Rotation.Y); message.WriteSingle(s.Rotation.Z); message.WriteSingle(s.Rotation.W);
                message.WriteSingle(s.Rates.X); message.WriteSingle(s.Rates.Y); message.WriteSingle(s.Rates.Z);
            }
            VostokNet.SendFrame(StateId, message, client.Connection);
        }
    }
    private static void Ignore(IReadMessage message, Client client) { }
#else
    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition < 40) return;
        int count = message.ReadByte(); uint tick = message.ReadUInt32();
        if (count > MaximumEntries || message.LengthBits - message.BitPosition != count * RecordBytes * 8) return;
        Span<Snapshot> data = stackalloc Snapshot[MaximumEntries];
        for (int i = 0; i < count; i++)
        {
            ref Snapshot s = ref data[i];
            s.Id = message.ReadUInt16(); s.Identity = message.ReadUInt64(); s.Yaw = message.ReadUInt16(); s.Pitch = message.ReadSingle(); s.Age = message.ReadUInt16();
            byte kind = message.ReadByte();
            s.Section = kind == 1;
            s.Rotation = new Quaternion(message.ReadSingle(), message.ReadSingle(), message.ReadSingle(), message.ReadSingle());
            s.Rates = new Vector3(message.ReadSingle(), message.ReadSingle(), message.ReadSingle());
            if (kind > 1 || s.Section && !SectionMotion.TryRotation(s.Rotation, s.Rates, out _) ||
                !s.Section && (s.Rotation != default(Quaternion) || s.Rates != Vector3.Zero)) return;
            if (s.Id == 0 || s.Identity == 0 || !float.IsFinite(s.Pitch) || MathF.Abs(s.Pitch) > VehicleWreckComponent.PitchLimit) return;
            for (int j = 0; j < i; j++) if (data[j].Id == s.Id) return;
        }
        for (int i = 0; i < count; i++)
        {
            ref Snapshot s = ref data[i];
            if (Entity.FindEntityByID(s.Id) is not Item item || item.GetComponent<VehicleWreckComponent>() is not { } wreck) continue;
            if (s.Section != (wreck is VostokVehicleSectionWreckComponent) || wreck.Identity != s.Identity || !wreck.SnapshotClock.Accept(tick)) continue;
            if (s.Section)
            {
                if (wreck is not VostokVehicleSectionWreckComponent section || !SectionMotion.TryRotation(s.Rotation, s.Rates, out Attitude attitude)) continue;
                section.ReceiveMotion(attitude, s.Rates);
            }
            else { wreck.PoseYaw = VehicleTacticalChannel.Angle(s.Yaw); wreck.PosePitch = s.Pitch; }
            wreck.WreckAgeSeconds = s.Age;
        }
    }
#endif
}
