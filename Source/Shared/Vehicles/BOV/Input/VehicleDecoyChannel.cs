using Vostok.Core;
using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Input;

internal static class VehicleDecoyChannel
{
    private const string Id = "vostok.vehicles.decoys.v1";
    private const int ChunkSize = 24;
    private static bool active;
#if SERVER
    private static double nextSend;
    private static uint sequence;
    private static readonly OwnerStateStore<Client, SnapshotDelivery> recipients = new();
    private static int[] visible = new int[64];
#else
    private static readonly HashSet<uint> identities = new();
    private static readonly ChunkedSnapshot<Decoy> pending = new(ChunkSize, Array.MaxLength);
    private static uint windRevision;
    private static bool windKnown;
    private static Vector2 snapshotWind, appliedWind;
#endif

    internal static Vector2 Wind
    {
        get
        {
#if CLIENT
            if (GameMain.NetworkMember?.IsClient == true) return appliedWind;
#endif
            return VehicleFireSupport.AirFlight.Wind;
        }
    }

    internal static void ResetConnection()
    {
        VehicleCombatWorld.Decoys.Clear();
#if SERVER
        nextSend = 0; recipients.Clear();
#else
        pending.Reset(); identities.Clear(); windRevision = 0; windKnown = false; snapshotWind = appliedWind = default;
#endif
    }

    internal static void Initialize()
    {
        active = true; ResetConnection();
#if SERVER
        VostokNet.ReceiveFrame(Id, Ignore);
#else
        VostokNet.ReceiveFrame(Id, Receive);
#endif
    }

    internal static void Dispose() { active = false; ResetConnection(); }

    internal static void Update()
    {
#if SERVER
        if (!active || GameMain.Server == null || Timing.TotalTime < nextSend) return;
        nextSend = Timing.TotalTime + .1;
        uint tick = unchecked(++sequence);
        ReadOnlySpan<Decoy> decoys = VehicleCombatWorld.Decoys.All;
        double now = Timing.TotalTime;
        Vector2 wind = VehicleFireSupport.AirFlight.Wind;
        var connected = GameMain.Server.ConnectedClients;
        for (int i = recipients.Count - 1; i >= 0; i--)
        {
            bool present = false;
            for (int c = 0; c < connected.Count; c++) if (ReferenceEquals(recipients.OwnerAt(i), connected[c])) { present = true; break; }
            if (!present) recipients.RemoveAt(i);
        }
        if (visible.Length < decoys.Length) Array.Resize(ref visible, Math.Max(decoys.Length, checked(visible.Length * 2)));
        float reach = VehicleProjectileCatalog.MaximumSensorDisplayReach + ViewInterest.MaximumViewRadius;
        foreach (Client client in connected)
        {
            if (client.Connection == null || !VehicleConfigChannel.IsVerified(client)) continue;
            int total = 0; ulong hash = 14695981039346656037UL;
            for (int i = 0; i < decoys.Length; i++)
            {
                ref readonly Decoy decoy = ref decoys[i];
                if (VehicleViewChannel.InterestDistanceSquared(client, decoy.Position * 100f) > reach * reach) continue;
                visible[total++] = i; hash = (hash ^ decoy.Id) * 1099511628211UL;
            }
            hash = (hash ^ (uint)total) * 1099511628211UL;
            if (!recipients.GetOrAdd(client).Due(hash, now, .5)) continue;
            int offset = 0;
            do
            {
                int count = Math.Min(ChunkSize, total - offset);
                IWriteMessage message = VostokNet.StartFrame();
                message.WriteUInt32(tick); message.WriteUInt32((uint)total); message.WriteUInt32((uint)offset); message.WriteByte((byte)count);
                message.WriteSingle(wind.X); message.WriteSingle(wind.Y);
                for (int i = offset; i < offset + count; i++)
                {
                    ref readonly Decoy decoy = ref decoys[visible[i]];
                    message.WriteUInt32(decoy.Id); message.WriteUInt16(decoy.Owner); message.WriteByte((byte)decoy.Kind);
                    message.WriteSingle(decoy.Position.X); message.WriteSingle(decoy.Position.Y);
                    message.WriteSingle(decoy.Velocity.X); message.WriteSingle(decoy.Velocity.Y); message.WriteSingle(decoy.Age);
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
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition < 168) return;
        uint tick = message.ReadUInt32(), total = message.ReadUInt32(), offset = message.ReadUInt32();
        int count = message.ReadByte();
        Vector2 wind = new(message.ReadSingle(), message.ReadSingle());
        if (count > ChunkSize || total > Array.MaxLength || offset > total || offset % ChunkSize != 0 || count != Math.Min(ChunkSize, total - offset) || total > 0 && count == 0 || message.LengthBits - message.BitPosition != count * 216 ||
            !float.IsFinite(wind.X) || !float.IsFinite(wind.Y)) return;
        if (windKnown && unchecked((int)(tick - windRevision)) < 0) return;
        if (windKnown && tick == windRevision && wind != snapshotWind) return;
        Span<Decoy> chunk = stackalloc Decoy[ChunkSize];
        for (int i = 0; i < count; i++)
        {
            uint id = message.ReadUInt32(); ushort owner = message.ReadUInt16(); DecoyKind kind = (DecoyKind)message.ReadByte();
            Vector2 position = new(message.ReadSingle(), message.ReadSingle()), velocity = new(message.ReadSingle(), message.ReadSingle());
            float age = message.ReadSingle();
            if (id == 0 || kind is not (DecoyKind.Flare or DecoyKind.Chaff) || !float.IsFinite(position.X) || !float.IsFinite(position.Y) ||
                !float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y) || !float.IsFinite(age) || age < 0f || age >= DecoyField.Spec(kind).LifeSeconds) return;
            chunk[i] = new Decoy { Id = id, Owner = owner, Kind = kind, Position = position, Velocity = velocity, Age = age, Active = true };
        }
        if (!windKnown || tick != windRevision) { windRevision = tick; snapshotWind = wind; windKnown = true; }
        if (!pending.Accept(tick, (int)total, (int)offset, chunk[..count], out ReadOnlySpan<Decoy> snapshot, Timing.TotalTime - VehicleNetworkTiming.OneWayDelay)) return;
        identities.Clear();
        for (int i = 0; i < snapshot.Length; i++) if (!identities.Add(snapshot[i].Id)) return;
        if (VehicleCombatWorld.Decoys.Replace(snapshot, (float)Math.Max(0, Timing.TotalTime - pending.ReceivedAt), snapshotWind)) appliedWind = snapshotWind;
    }
#endif
}
