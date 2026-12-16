using Vostok.Core;
using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles.Input;

internal static class VehicleSmokeChannel
{
    private const string Id = "vostok.vehicles.smoke.volumes.v2";
    private const int ChunkSize = 32;
    private const int MaximumClouds = VehicleStore.MaximumSlots * (int)(VehicleTacticalSpec.MaximumSmokeSeconds / VehicleTacticalSpec.MinimumSmokeInterval + 1);
    private const int MaximumAge = (int)(VehicleTacticalSpec.MaximumSmokeSeconds * 100);
    private static bool active;
#if SERVER
    private static double nextSend;
    private static uint sequence;
    private static readonly OwnerStateStore<Client, SnapshotDelivery> recipients = new();
    private static int[] visible = new int[64];
#else
    private static readonly HashSet<uint> identities = new();
    private static readonly ChunkedSnapshot<SmokeVolume> pending = new(ChunkSize, MaximumClouds);
#endif

    internal static void ResetConnection()
    {
        VehicleSmokeSystem.Reset();
#if SERVER
        nextSend = 0; recipients.Clear();
#else
        pending.Reset(); identities.Clear();
#endif
    }

    internal static void Initialize()
    {
        active = true;
        ResetConnection();
#if SERVER
        VostokNet.ReceiveFrame(Id, Ignore);
#else
        VostokNet.ReceiveFrame(Id, Receive);
#endif
    }

    internal static void Dispose() { active = false; ResetConnection(); }

    internal static void Update()
    {
        VehicleSmokeSystem.Prune();
#if SERVER
        if (!active || GameMain.Server == null || Timing.TotalTime < nextSend) return;
        nextSend = Timing.TotalTime + .5;
        uint tick = unchecked(++sequence);
        ReadOnlySpan<SmokeVolume> clouds = VehicleSmokeSystem.Volumes;
        double now = Timing.TotalTime;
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
            if (visible.Length < clouds.Length) Array.Resize(ref visible, Math.Max(clouds.Length, checked(visible.Length * 2)));
            int total = 0; ulong hash = 14695981039346656037UL;
            float reach = VehicleProjectileCatalog.MaximumSensorDisplayReach + ViewInterest.MaximumViewRadius;
            for (int i = 0; i < clouds.Length; i++)
            {
                ref readonly SmokeVolume cloud = ref clouds[i];
                if (VehicleViewChannel.InterestDistanceSquared(client, VehicleSmokeSystem.Center(in cloud, now)) > reach * reach) continue;
                visible[total++] = i; hash = (hash ^ cloud.Id) * 1099511628211UL;
            }
            hash = (hash ^ (uint)total) * 1099511628211UL;
            if (!recipients.GetOrAdd(client).Due(hash, now, 2)) continue;
            int offset = 0;
            do
            {
                int count = Math.Min(ChunkSize, total - offset);
                IWriteMessage message = VostokNet.StartFrame();
                message.WriteUInt32(tick); message.WriteUInt32((uint)total); message.WriteUInt32((uint)offset); message.WriteByte((byte)count);
                for (int i = offset; i < offset + count; i++)
                {
                    ref readonly SmokeVolume cloud = ref clouds[visible[i]];
                    message.WriteUInt32(cloud.Id); message.WriteUInt16(cloud.Owner); message.WriteSingle(cloud.Center.X); message.WriteSingle(cloud.Center.Y);
                    message.WriteUInt16((ushort)Math.Clamp((int)((now - cloud.Created) * 100), 0, MaximumAge));
                    message.WriteUInt16((ushort)cloud.Radius); message.WriteUInt16((ushort)(cloud.Duration * 100));
                }
                VostokNet.SendFrame(Id, message, client.Connection);
                offset += count;
            } while (offset < total);
        }
#endif
    }
#if SERVER
    private static void Ignore(IReadMessage message, Client client) { }
#else
    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition < 104) return;
        uint tick = message.ReadUInt32(), total = message.ReadUInt32(), offset = message.ReadUInt32();
        int count = message.ReadByte();
        if (count > ChunkSize || total > MaximumClouds || offset > total || message.LengthBits - message.BitPosition != count * 160) return;
        Span<SmokeVolume> clouds = stackalloc SmokeVolume[ChunkSize];
        double now = Timing.TotalTime;
        for (int i = 0; i < count; i++)
        {
            uint id = message.ReadUInt32(); ushort owner = message.ReadUInt16(); float x = message.ReadSingle(), y = message.ReadSingle();
            ushort age = message.ReadUInt16(), radius = message.ReadUInt16(), duration = message.ReadUInt16();
            if (id == 0 || !float.IsFinite(x) || !float.IsFinite(y) || MathF.Abs(x) > 10000000 || MathF.Abs(y) > 10000000 ||
                radius is < 50 or > 1500 || duration is < 500 or > MaximumAge || age > duration) return;
            clouds[i] = new SmokeVolume { Id = id, Owner = owner, Center = new(x, y), Radius = radius,
                Duration = duration / 100f, Created = -age / 100f, Active = true };
        }
        if (!pending.Accept(tick, (int)total, (int)offset, clouds[..count], out ReadOnlySpan<SmokeVolume> snapshot, now - VehicleNetworkTiming.OneWayDelay)) return;
        identities.Clear();
        for (int i = 0; i < snapshot.Length; i++) if (!identities.Add(snapshot[i].Id)) return;
        VehicleSmokeSystem.Replace(snapshot, pending.ReceivedAt);
    }
#endif
}
