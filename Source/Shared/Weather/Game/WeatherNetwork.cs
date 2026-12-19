using System;
using System.Collections.Generic;
using System.Text;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;
using Vostok.Core;
using Vostok.Diagnostics;
using Vostok.Net;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

internal static partial class WeatherNetwork
{
    private const byte MaterialHello = 21, TransferFrame = 22;
    private const byte FieldSnapshotChunk = 30, FieldDeltaBatch = 31;
    private const int FieldPacketBytes = 976;

    internal static void Diagnostics(out int pending, out long retries)
    {
        pending = 0;
        retries = 0;
#if SERVER
        foreach (var pair in peers)
        {
            Peer peer = pair.Value;
            if (peer.Hybrid)
            {
                pending += peer.Link?.Backlog ?? 0;
                retries += peer.Link?.Retries ?? 0;
                continue;
            }
            if (!peer.FieldSynced && publisher?.Blocks is { } blocks)
                pending += Math.Max(0, blocks.BlockCount - peer.FieldSnapshotCursor);
            pending += peer.FieldUrgent.Count + peer.FieldDirty.Count;
        }
#endif
    }

    private static readonly WireWriter writer = new(WeatherWire.MaximumPacket);
    internal static bool Ready => WeatherService.Synchronized;
    private static void Header(byte type) { writer.Clear(); writer.U8(type); writer.U32(WeatherService.Epoch); }

    internal static void PublishDepthPreset(float? depth = null)
    {
#if SERVER
        if (SnowRuntime.Field is { } field)
            TransitionPublisherEpoch(field, SnowRuntime.TopologyEpoch, depth);
        else
            RetirePublisher();
#endif
    }

    internal static void Impacts(ReadOnlySpan<SnowLanding> impacts)
    {
#if CLIENT
        WeatherClient.Particles.AddLandings(impacts);
#else
        if (peers.Count == 0) return;
        foreach (var pair in peers)
        {
            Client client = pair.Key;
            Peer peer = pair.Value;
            if (client.Connection == null || !peer.PublishedForJoin || peer.Epoch != WeatherService.Epoch) continue;
            var observer = client.Character?.WorldPosition ?? client.SpectatePos;
            Vec2 point = observer.HasValue ? WeatherMap.Local(observer.Value) : default;
            Header(15);
            int countPosition = writer.Length;
            writer.U8(0);
            byte count = 0;
            foreach (ref readonly SnowLanding impact in impacts)
            {
                if (count == SnowFlights.ImpactCapacity || writer.Length + 28 > FieldPacketBytes) break;
                if (observer.HasValue && (MathF.Abs(point.X - impact.Position.X) > 90 || MathF.Abs(point.Y - impact.Position.Y) > 60)) continue;
                writer.F32(impact.Position.X); writer.F32(impact.Position.Y);
                writer.F32(impact.Normal.X); writer.F32(impact.Normal.Y);
                writer.F32(impact.Radius); writer.F32(impact.Strength); writer.U32(impact.Seed);
                count++;
            }
            if (count == 0) continue;
            writer.Buffer[countPosition] = count;
            VostokNet.SendBytes(WeatherWire.Channel, client.Connection, writer.Span, DeliveryMethod.Unreliable, false);
        }
#endif
    }

    internal static void BloodDrop(Vec2 point, Vec2 velocity)
    {
#if CLIENT
        WeatherClient.BloodDrop(point, velocity, WeatherService.Clock.Seconds);
#else
        Header(7); writer.F32(point.X); writer.F32(point.Y); writer.F32(velocity.X); writer.F32(velocity.Y);
        WeatherWire.Double(writer, WeatherService.Clock.Seconds);
        Broadcast(point);
#endif
    }

#if CLIENT
    private static double nextProbe, snowReceivedAt, nextGeometryRebuild;
    private static uint roundTicket = unchecked((uint)Guid.NewGuid().GetHashCode());
    private static readonly int[] flightStreamSlots = new int[SnowFlights.Capacity];
    private static readonly SnowFlights.Flight[] flightStreamItems = new SnowFlights.Flight[SnowFlights.Capacity];
    private static SnowFieldReplication clientFieldReplica;
    private static SnowField clientReplicaField;
    private static ulong clientFieldHash;
    private static uint clientFieldGen;
    private static bool[] clientSnapshotReceived;
    private static int clientSnapshotReceivedCount;
    private static bool clientFieldSynced;

    internal static bool SnowReady => Ready && clientFieldSynced && clientReplicaField != null && clientReplicaField == SnowRuntime.ReplicaTarget;
    internal static SnowFieldReplication ClientReplica => clientFieldReplica;
    internal static uint ClientGeneration => clientFieldGen;
    internal static bool FieldSynced => clientFieldSynced;

    private static void Receive(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        byte type = reader.U8();
        uint epoch = reader.U32();
        if (type == 4)
        {
            string message = reader.Text(4096);
            if (!reader.Failed && reader.End) ModLog.Message("Weather: " + message);
            return;
        }
        if (!WeatherService.Active) return;

        if (type is 0 or 1)
        {
            if (reader.Failed || reader.Remaining < 4 || (Ready && epoch != WeatherService.Epoch)) return;
            var ticket = new WireReader(payload[^4..]);
            if (ticket.U32() != roundTicket) return;
            bool initial = !Ready;
            WeatherReceiveResult result = WeatherService.ApplyState(payload[..^4]);
            if (result == WeatherReceiveResult.ConfigurationMismatch) ModLog.Once("Weather configuration differs from server");
            if (SnowLiveTrace.Active && (initial || result != WeatherReceiveResult.Accepted))
                SnowLiveTrace.Write("net.weather.state", $"packet={type} epoch={epoch} result={result} bytes={payload.Length}");
            if (result != WeatherReceiveResult.Accepted) { nextProbe = 0; return; }
            if (initial) ResetSnow();
            return;
        }

        if (!Ready || epoch != WeatherService.Epoch) return;
        if (type is SnowFallbackOffer or SnowFallbackFailure)
        {
            ReceiveSnowFallback(ref reader, epoch, type == SnowFallbackFailure);
            return;
        }
        if (legacyFallbackBlocked && type is TransferFrame or 20 or FieldSnapshotChunk or FieldDeltaBatch) return;

        if ((snowLink!=null || UsesCommittedSnow) && type is TransferFrame or 20 or FieldSnapshotChunk or FieldDeltaBatch) return;
        if (type == TransferFrame)
        {
            ulong layout = reader.U64();
            uint generation = reader.U32();
            if (!SnowReady || layout != clientFieldHash || generation != clientFieldGen || SnowRuntime.Field != clientReplicaField) return;
            float lag = (float)Math.Clamp(WeatherService.Clock.Latency * .5, 0, .12);
            if (!clientReplicaField.Flights.ReadStream(ref reader, lag)) return;
            ReadDeltas(ref reader);
            return;
        }

        if (type == 20)
        {
            uint flightSeq = reader.U32();
            float serverClock = reader.F32();
            int count = reader.U8();
            bool complete = reader.Bool();
            if (reader.Failed || !SnowReady || SnowRuntime.Field == null || count > 32 || !float.IsFinite(serverClock)) return;
            for (int i = 0; i < count; i++)
            {
                int slot = reader.U8();
                uint serial = reader.U32();
                byte frag = reader.U8();
                float px = reader.F32(), py = reader.F32(), vx = reader.F32(), vy = reader.F32();
                float angle = reader.F32(), spin = reader.F32(), width = reader.F32(), aspect = reader.F32();
                float mass = reader.F32(), volume = reader.F32();
                byte stain = reader.U8();
                if (reader.Failed || slot >= SnowFlights.Capacity || frag > (byte)SnowFlights.FragmentStage.Crushed ||
                    !float.IsFinite(px + py + vx + vy + angle + spin + width + aspect + mass + volume) ||
                    mass <= 0f || volume <= 0f || width <= 0f || aspect <= 0f) return;
                flightStreamSlots[i] = slot;
                flightStreamItems[i] = new SnowFlights.Flight
                {
                    Position = new Vec2(px, py),
                    Velocity = new Vec2(vx, vy),
                    Payload = new SnowPayload { Mass = mass, Volume = volume, Stain = stain / 255f },
                    Width = width, Aspect = aspect, Angle = angle, Spin = spin, Serial = serial,
                    Fragment = (SnowFlights.FragmentStage)frag, Resting = false
                };
            }
            float lag = (float)Math.Clamp(WeatherService.Clock.Latency * .5, 0.0, .12);
            SnowRuntime.Field.Flights.ApplyStream(flightSeq, lag, flightStreamSlots.AsSpan(0, count), flightStreamItems.AsSpan(0, count), complete);
            return;
        }

        if (type == 15)
        {
            int count = reader.U8();
            if (reader.Failed || !SnowReady || count < 1 || count > SnowFlights.ImpactCapacity) return;
            Span<SnowLanding> impacts = stackalloc SnowLanding[SnowFlights.ImpactCapacity];
            for (int i = 0; i < count; i++)
            {
                var point = new Vec2(reader.F32(), reader.F32());
                var normal = new Vec2(reader.F32(), reader.F32());
                float radius = reader.F32(), strength = reader.F32();
                uint seed = reader.U32();
                if (!float.IsFinite(point.X + point.Y + normal.X + normal.Y + radius + strength) || radius <= 0 || radius > 1 || strength is <= 0 or > 1 ||
                    normal.Y < .2f || normal.LengthSquared() is < .98f or > 1.02f || !WeatherService.Grid.Bounds.Contains(point.X, point.Y)) return;
                impacts[i] = new SnowLanding(point, normal, radius, strength, seed);
            }
            WeatherClient.Particles.AddLandings(impacts[..count]);
            return;
        }

        if (type == 2)
        {
            uint sequence = reader.U32();
            double seconds = WeatherWire.Double(ref reader), echo = WeatherWire.Double(ref reader);
            bool frozen = reader.Bool();
            if (!reader.Failed && reader.End) WeatherService.SynchronizeClock(epoch, sequence, seconds, Timing.TotalTime - echo, frozen);
            return;
        }

        if (type == 7)
        {
            var point = new Vec2(reader.F32(), reader.F32());
            var velocity = new Vec2(reader.F32(), reader.F32());
            if (!float.IsFinite(point.X + point.Y + velocity.X + velocity.Y)) return;
            double born = WeatherWire.Double(ref reader);
            if (!reader.Failed && reader.End && double.IsFinite(born)) WeatherClient.BloodDrop(point, velocity, born);
            return;
        }

        if (type is FieldSnapshotChunk or FieldDeltaBatch)
            ReceiveFieldPacket(type, ref reader);
    }

    private static void ReceiveFieldPacket(byte type, ref WireReader reader)
    {
        if (UsesLegacyFallback && clientFieldReplica == null && type != FieldSnapshotChunk) return;
        ulong topoHash = reader.U64();
        uint fieldGen = reader.U32();
        if (reader.Failed || fieldGen == 0) return;

        SnowField field = SnowRuntime.ReplicaTarget;
        SnowTopology topo = SnowRuntime.Topology;
        if (field == null || topo == null) return;

        if (topoHash != topo.LayoutHash)
        {
            if (Timing.TotalTime >= nextGeometryRebuild)
            {
                nextGeometryRebuild = Timing.TotalTime + 2.0;
                WeatherMap.Dirty();
                WeatherMap.Rebuild();
                field = SnowRuntime.ReplicaTarget;
                topo = SnowRuntime.Topology;
            }
            if (field == null || topo == null || topoHash != topo.LayoutHash)
            {
                ModLog.Once($"[WeatherNet] Topology hash mismatch (server={topoHash:X16}, client={topo?.LayoutHash ?? 0UL:X16})");
                return;
            }
        }

        if (!ReferenceEquals(clientReplicaField, field) || clientFieldHash != topoHash || fieldGen > clientFieldGen)
        {
            clientFieldReplica?.Dispose();
            clientReplicaField = field = SnowRuntime.BeginReplica();
            clientFieldHash = topoHash;
            clientFieldGen = fieldGen;
            clientFieldReplica = new SnowFieldReplication(field, publish: false);
            clientSnapshotReceived = new bool[clientFieldReplica.BlockCount];
            clientSnapshotReceivedCount = 0;
            clientFieldSynced = false;
        }
        else if (fieldGen < clientFieldGen)
        {
            return;
        }

        if (type == FieldSnapshotChunk)
        {
            snowReceivedAt = Timing.TotalTime;
            uint totalBlocks = reader.U32();
            int count = reader.U8();
            if (reader.Failed || totalBlocks != (uint)clientFieldReplica.BlockCount || count > 64) return;
            if (clientSnapshotReceived == null || clientSnapshotReceived.Length != (int)totalBlocks)
            {
                clientSnapshotReceived = new bool[totalBlocks];
                clientSnapshotReceivedCount = 0;
            }
            for (int i = 0; i < count; i++)
            {
                int len = reader.U16();
                ReadOnlySpan<byte> blk = reader.Raw(len);
                if (reader.Failed || len < 13) return;
                var outcome = clientFieldReplica.ReadBlock(blk, out int blkId, out _, forceReplace: false, emitRemoteVfx: false);
                if (outcome == SnowFieldReplication.Outcome.Invalid) return;
                if ((uint)blkId < (uint)clientSnapshotReceived.Length && !clientSnapshotReceived[blkId])
                {
                    clientSnapshotReceived[blkId] = true;
                    clientSnapshotReceivedCount++;
                }
            }
            if (!reader.End) return;
            if (totalBlocks == 0 || clientSnapshotReceivedCount >= (int)totalBlocks)
            {
                clientFieldSynced = clientFieldSynced || SnowRuntime.CommitReplica(clientReplicaField);
                if (UsesLegacyFallback && clientFieldSynced && legacyPublishedGeneration != fieldGen)
                {
                    legacyPublishedGeneration=fieldGen;
                    SyncState=SnowSyncState.Legacy;
                    SendFallbackReceipt(SnowFallbackPublished, fieldGen);
                }
            }
            return;
        }

        ReadDeltas(ref reader);
    }

    private static void ReadDeltas(ref WireReader reader)
    {
        int deltaCount = reader.U8();
        if (reader.Failed || deltaCount < 1 || deltaCount > 64) return;
        for (int i = 0; i < deltaCount; i++)
        {
            int len = reader.U16();
            ReadOnlySpan<byte> blk = reader.Raw(len);
            if (reader.Failed || len < 13) return;
            var outcome = clientFieldReplica.ReadBlock(blk, out _, out _, forceReplace: false, emitRemoteVfx: true);
            if (outcome == SnowFieldReplication.Outcome.Invalid) return;
        }
    }

    internal static void Tick()
    {
        if (!WeatherService.Active || WeatherService.Authority || GameMain.Client == null) return;
        ControlTick();
        if (Ready && snowLink==null && !UsesLegacyFallback && !SnowReady && Timing.TotalTime - snowReceivedAt > 4.0)
        {
            snowReceivedAt = Timing.TotalTime;
            if(latestGeneration!=0)
            {
                var old=new SnowLink(WeatherService.Epoch,latestGeneration);
                SendControl(old.Header(SnowMessage.Reset,0,requestFull ? 1u : 0u));
            }
            else
            {
                Header(6);
                VostokNet.SendBytes(WeatherWire.Channel, writer.Span, DeliveryMethod.Unreliable, false);
            }
        }
        if (Timing.TotalTime < nextProbe) return;
        bool synchronized = Ready && !WeatherService.NeedsSnapshot;
        nextProbe = Timing.TotalTime + (synchronized ? (SnowReady ? 1.5 : 0.25) : 0.15);
        // Old servers ignore this opt-in and still receive an unchanged clock probe.
        if (!SnowReady && snowLink==null)
        {
            writer.Clear();
            writer.U8(MaterialHello);
            writer.U32(roundTicket);
            VostokNet.SendBytes(WeatherWire.Channel, writer.Span, DeliveryMethod.Unreliable, false);
        }
        if (hybridEnabled && Ready && !UsesLegacyFallback && snowLink==null)
        {
            ulong layout = SnowRuntime.ReplicaTarget?.Topology.LayoutHash ?? 0;
            writer.Clear(); WeatherWire.WriteCommittedSnowHello(writer, roundTicket, layout);
            VostokNet.SendBytes(WeatherWire.Channel, writer.Span, DeliveryMethod.Unreliable, false);
            if (!UsesCommittedSnow)
            {
                // Older servers only understand V1. New servers deliberately keep
                // older peers on the legacy view rather than send unknown replay ops.
                writer.Clear(); writer.U8(WeatherWire.ReplaySnowHello); writer.U32(roundTicket);
                writer.U64(layout);
                VostokNet.SendBytes(WeatherWire.Channel, writer.Span, DeliveryMethod.Unreliable, false);
            }
        }
        writer.Clear();
        writer.U8(0);
        writer.U32(roundTicket);
        writer.U32(synchronized ? WeatherService.Epoch : 0);
        writer.U32(synchronized ? WeatherService.Director.Revision : uint.MaxValue);
        WeatherWire.Double(writer, Timing.TotalTime);
        VostokNet.SendBytes(WeatherWire.Channel, writer.Span, DeliveryMethod.Unreliable, false);
    }

    internal static void Command(string[] args)
    {
        if (args.Length > 8) throw new ArgumentException("Too many weather command arguments");
        if (args.Length > 0 && args[0] == "quality") { WeatherCommands.Execute(args); return; }
        writer.Clear(); writer.U8(1); writer.U8((byte)args.Length);
        for (int i = 0; i < args.Length; i++) { if (args[i].Length > 128) throw new ArgumentException("Weather argument too long"); writer.Text(args[i]); }
        VostokNet.SendBytes(WeatherWire.Channel, writer.Span, DeliveryMethod.Reliable);
    }

    private static void ResetSnow() { ClearReplica(); snowReceivedAt = Timing.TotalTime; }
    internal static void Changed() { }

    internal static void TerrainChanged(bool sameLayout)
    {
        if (!sameLayout || clientReplicaField != SnowRuntime.ReplicaTarget)
        { ClearReplica(); nextProbe = 0; snowReceivedAt = Timing.TotalTime - 4.0; }
    }

    private static void ClearReplica()
    {
        ClearHybrid();
        clientFieldReplica?.Dispose();
        clientFieldReplica = null;
        clientReplicaField = null;
        clientFieldHash = 0;
        clientFieldGen = 0;
        clientSnapshotReceived = null;
        clientSnapshotReceivedCount = 0;
        clientFieldSynced = false;
        snowReceivedAt = Timing.TotalTime - 10.0;
    }

    internal static void Reset()
    {
        latestGeneration = latestGenerationEpoch = committedModeEpoch = 0;
        fallbackModeEpoch = fallbackModeOffer = legacyPublishedGeneration = 0;
        legacyFallbackBlocked = false;
        ResetSnowCounters();
        roundTicket = unchecked(roundTicket + 1);
        if (roundTicket == 0) roundTicket = 1;
        nextProbe = nextGeometryRebuild = 0;
        ResetSnow();
    }

    internal static void Attach(Harmony harmony)
    {
        VostokNet.ReceiveSpan(WeatherWire.Channel, WeatherWire.MaximumPacket, Receive);
        if (hybridEnabled)
        {
            VostokNet.ReceiveSpan(SnowLink.Channel, SnowLink.Mtu, ReceiveSnow);
            VostokNet.ReceiveSpan(ChannelRegistry.SnowHotChannel, SnowLink.Mtu, ReceiveSnowHot);
        }
        VostokSnowShovel.ShovelNet.Attach();
    }
    internal static void Release() => Reset();
#else
    private sealed class Peer
    {
        internal RequestSession Requests;
        internal uint Epoch, Revision, RoundTicket, ProbeSequence, FlightSequence;
        internal double NextCommand, NextFlights, NextResync, NextSnapshot, NextDirty;
        internal int FlightCursor;
        internal bool HadFlights;
        internal uint MaterialTicket,HybridTicket,JoinTick,LastNack;
        internal double NextNack;
        internal SnowLink Link;
        internal bool ForceFull;
        internal SnowFallbackPhase Fallback;
        internal SnowFallbackReason FallbackReason;
        internal uint FallbackOfferId;
        internal byte CommittedRetries, FallbackSends;
        internal double CommittedProgressAt, FallbackDeadline, NextFallbackOffer;
        internal bool Hybrid => hybridEnabled && RoundTicket!=0 && RoundTicket==HybridTicket && Fallback==SnowFallbackPhase.None;
        internal bool CanStreamLegacy => !Hybrid && Fallback is not (SnowFallbackPhase.Offered or SnowFallbackPhase.Failed);
        internal bool PublishedForJoin => SnowFallbackJoinReady(Fallback, FieldSynced);
        internal bool Material => RoundTicket != 0 && RoundTicket == MaterialTicket;
        internal ulong FieldTopologyHash;
        internal uint FieldGeneration;
        internal int FieldSnapshotCursor;
        internal bool FieldSynced;
        internal bool ClientAckedEpoch;
        internal readonly HashSet<int> FieldUrgent = new();
        internal readonly HashSet<int> FieldDirty = new();

        internal void ResetRoundSnowMode()
        {
            Fallback=SnowFallbackPhase.None;
            FallbackOfferId=0;
            CommittedRetries=FallbackSends=0;
            CommittedProgressAt=FallbackDeadline=NextFallbackOffer=0;
        }

        internal void ResetField()
        {
            if(Fallback==SnowFallbackPhase.Published)
            {
                Fallback=SnowFallbackPhase.Streaming;
                FallbackDeadline=Timing.TotalTime+120.0;
            }
            Link=null; JoinTick=LastNack=0; NextNack=0;
            FieldTopologyHash = 0;
            FieldGeneration = 0;
            FieldSnapshotCursor = 0;
            FieldSynced = false;
            FieldUrgent.Clear();
            FieldDirty.Clear();
            NextFlights = 0;
            NextSnapshot = 0;
            NextDirty = 0;
            HadFlights = false;
            FlightCursor = 0;
        }
    }

    private const double SnowRefreshInterval = 0.25, FlightSyncInterval = 0.05, SnapshotInterval = 0.033, DirtyInterval = 0.10;

    private static readonly Dictionary<Client, Peer> peers = new();
    private static readonly List<int> fieldBatchScratch = new(64);
    private static bool changed;
    private static uint sequence;
    private static SnowPublisherSession publisher;
    private static ulong fieldTopologyHash;
    private static uint fieldGeneration;
    private static double nextFieldRefresh;

    internal static bool SnowReady => true;
    internal static bool HasWeatherReadyPeers()
    {
        uint epoch = WeatherService.Epoch;
        foreach (var pair in peers)
        {
            Peer peer = pair.Value;
            if (pair.Key?.Connection != null && peer.RoundTicket != 0 && peer.Epoch == epoch && peer.ClientAckedEpoch)
                return true;
        }
        return false;
    }

    internal static bool IsClientEpochSynced(Client client) =>
        client?.Connection != null &&
        peers.TryGetValue(client, out Peer peer) &&
        peer.RoundTicket != 0 &&
        peer.Epoch == WeatherService.Epoch &&
        peer.ClientAckedEpoch;

    internal static bool IsClientReady(Client client)
    {
        if (client == null) return false;
        if (GameMain.Server != null && client.Connection == GameMain.Server.OwnerConnection)
            return WeatherService.Synchronized && SnowRuntime.Ready;
        return peers.TryGetValue(client, out Peer peer) && peer.Epoch == WeatherService.Epoch && peer.PublishedForJoin;
    }

    private static Barotrauma.PluginClientDisconnectedDelegate onDisconnect;
    internal static void Attach(Harmony harmony)
    {
        AttachHybrid(harmony);
        VostokNet.ReceiveSpan(WeatherWire.Channel, 2048, Receive);
        VostokSnowShovel.ShovelNet.Attach();
        onDisconnect = Disconnect;
        VostokServices.Hooks?.RegisterHook(onDisconnect);
    }

    private static void Disconnect(Client client)
    {
        if (client == null) return;
        VostokSnowShovel.ShovelNet.Forget(client);
        if (!peers.Remove(client) || peers.Count != 0) return;
        RetirePublisher();
    }

    private static void Broadcast(Vec2 point)
    {
        foreach (var pair in peers)
        {
            Client client = pair.Key;
            if (client.Connection == null || pair.Value.Epoch != WeatherService.Epoch) continue;
            var observer = client.Character?.WorldPosition ?? client.SpectatePos;
            if (observer.HasValue && MathF.Abs(WeatherMap.Local(observer.Value).X - point.X) > 100) continue;
            VostokNet.SendBytes(WeatherWire.Channel, client.Connection, writer.Span, DeliveryMethod.Unreliable, false);
        }
    }

    private static bool IsConnectedClient(Client client)
    {
        if (client == null || GameMain.Server?.ConnectedClients is not { } connected) return false;
        for (int i = 0; i < connected.Count; i++)
            if (ReferenceEquals(connected[i], client)) return true;
        return false;
    }

    private static void Receive(Client sender, uint nonce, uint sequenceNumber, ReadOnlySpan<byte> payload)
    {
        if (!WeatherService.Active || sender?.Connection == null || payload.Length == 0) return;
        if (!peers.TryGetValue(sender, out Peer peer))
        {
            if (!IsConnectedClient(sender)) return;
            peers.Add(sender, peer = new Peer());
        }
        if (!peer.Requests.Accept(sender.Connection, nonce, sequenceNumber, payload[0] != 1, out bool connectionChanged)) return;
        if (connectionChanged) { peer.Epoch = peer.RoundTicket = peer.ProbeSequence = peer.MaterialTicket = peer.HybridTicket = 0; peer.ClientAckedEpoch = peer.ForceFull = false; peer.NextResync = peer.NextCommand = 0; peer.ResetRoundSnowMode(); peer.ResetField(); }

        var reader = new WireReader(payload);
        byte type = reader.U8();
        if (type == 0)
        {
            uint ticket = reader.U32(), epoch = reader.U32(), revision = reader.U32();
            double echo = WeatherWire.Double(ref reader);
            if (reader.Failed || !reader.End || !double.IsFinite(echo) || ticket == 0 ||
                (peer.RoundTicket != 0 && unchecked((int)(sequenceNumber - peer.ProbeSequence)) <= 0)) return;
            bool newRound = ticket != peer.RoundTicket;
            peer.RoundTicket = ticket;
            peer.ProbeSequence = sequenceNumber;
            if(newRound) { peer.ForceFull=false; peer.ResetRoundSnowMode(); }
            if (newRound || epoch != WeatherService.Epoch)
            {
                peer.ResetField();
                peer.ClientAckedEpoch = false;
            }
            else
            {
                peer.ClientAckedEpoch = true;
            }
            if (newRound || epoch != WeatherService.Epoch || revision > WeatherService.Director.Revision || peer.Epoch != epoch)
                SendState(sender, peer, true);
            else if (revision != WeatherService.Director.Revision) { peer.Revision = revision; SendState(sender, peer, false); }
            Header(2); writer.U32(++sequence); WeatherWire.Double(writer, WeatherService.Clock.Seconds); WeatherWire.Double(writer, echo); writer.Bool(WeatherService.Clock.Frozen);
            VostokNet.SendBytes(WeatherWire.Channel, sender.Connection, writer.Span, DeliveryMethod.Unreliable, false);
            return;
        }

        if (type is SnowFallbackAck or SnowFallbackPublished)
        {
            uint ticket=reader.U32(), epoch=reader.U32(), offer=reader.U32(), generation=reader.U32();
            if(reader.Failed || !reader.End || ticket!=peer.RoundTicket || epoch!=WeatherService.Epoch ||
               peer.Epoch!=epoch || !peer.ClientAckedEpoch || offer==0 || offer!=peer.FallbackOfferId) return;
            SnowFallbackPhase next=ConfirmSnowFallback(peer.Fallback,type==SnowFallbackPublished,generation,peer.FieldGeneration,peer.FieldSynced);
            if(next!=peer.Fallback)
            {
                peer.Fallback=next;
                if(next==SnowFallbackPhase.Streaming)
                {
                    peer.FallbackDeadline=Timing.TotalTime+120.0;
                    peer.ResetField();
                }
            }
            return;
        }

        if(type==WeatherWire.CommittedSnowHello && hybridEnabled && peer.Fallback==SnowFallbackPhase.None)
        {
            if(WeatherWire.ReadCommittedSnowHello(ref reader, out uint ticket, out ulong hash) &&
               peer.RoundTicket==ticket && peer.HybridTicket!=ticket)
            {
                ulong serverHash = SnowRuntime.Field?.Topology.LayoutHash ?? 0UL;
                if(serverHash != 0 && serverHash == hash)
                {
                    peer.HybridTicket=ticket; peer.ForceFull=false; peer.ResetField();
                }
                else if(serverHash != 0 && hash != 0)
                {
                    ModLog.RateLimited("weather.hybrid.layout",
                        $"Rejected CommittedHello from {sender.Name}: LayoutHash mismatch (client={hash:X16}, server={serverHash:X16})");
                }
            }
            return;
        }
        if (type == MaterialHello)
        {
            uint ticket = reader.U32();
            if (!reader.Failed && reader.End && ticket != 0 && ticket != peer.MaterialTicket)
            {
                peer.MaterialTicket = ticket;
                if (peer.Fallback==SnowFallbackPhase.None && !peer.Hybrid && peer.RoundTicket == ticket) peer.ResetField();
            }
            return;
        }

        if (type == 6)
        {
            uint epoch = reader.U32();
            if (!reader.Failed && reader.End && peer.Fallback==SnowFallbackPhase.None && !peer.Hybrid &&
                epoch == WeatherService.Epoch && Timing.TotalTime >= peer.NextResync)
            {
                // A legacy discovery probe must not restart an already negotiated V2 generation.
                // V2 recovery uses the generation-bound control and bounded retry policy instead.
                peer.NextResync = Timing.TotalTime + 1.5;
                peer.ForceFull = true;
                peer.ResetField();
            }
            return;
        }

        if (type != 1 || Timing.TotalTime < peer.NextCommand) return;
        peer.NextCommand = Timing.TotalTime + 0.2;
        int count = reader.U8();
        if (count < 1 || count > 8) return;
        var args = new string[count];
        for (int i = 0; i < count; i++) args[i] = reader.Text(128);
        if (reader.Failed || !reader.End) return;
        bool read = args[0] is "dump" or "forecast" or "replica" || (args[0] == "temp" && args.Length == 1) || (args[0] == "cold" && args.Length == 2 && args[1] == "status");
        string message;
        if (!read && !Access.Gm(sender)) message = "Для изменения погоды нужны полномочия ConsoleCommands";
        else { try { message = WeatherCommands.Execute(args, sender.Character); } catch (Exception error) { message = error.Message; } }
        foreach (string part in ReplyParts(message)) { Header(4); writer.Text(part); VostokNet.SendBytes(WeatherWire.Channel, sender.Connection, writer.Span, DeliveryMethod.Reliable); }
    }

    private static IEnumerable<string> ReplyParts(string message)
    {
        var part = new StringBuilder();
        int bytes = 0;
        foreach (string line in message.Split('\n'))
        {
            string piece = line + "\n";
            int size = Encoding.UTF8.GetByteCount(piece);
            if (bytes + size > 3000 && part.Length > 0) { yield return part.ToString().TrimEnd('\n'); part.Clear(); bytes = 0; }
            part.Append(piece);
            bytes += size;
        }
        if (part.Length > 0) yield return part.ToString().TrimEnd('\n');
    }

    private static void SendState(Client client, Peer peer, bool snapshot)
    {
        WeatherService.WriteState(writer, snapshot, peer.Revision);
        writer.U32(peer.RoundTicket);
        VostokNet.SendBytes(WeatherWire.Channel, client.Connection, writer.Span, DeliveryMethod.Reliable);
        peer.Revision = WeatherService.Director.Revision;
        peer.Epoch = WeatherService.Epoch;
    }

    internal static void Changed() => changed = true;

    internal static void RetirePublisher()
    {
        StopPublisher();
        fieldTopologyHash = 0;
        nextFieldRefresh = 0;
        foreach (Peer peer in peers.Values) peer.ResetField();
    }

    internal static void TransitionPublisherEpoch(SnowField newField, uint topologyEpoch, float? depthOverride = null)
    {
        if (newField == null)
        {
            RetirePublisher();
            return;
        }
        StopPublisher();
        var next = new SnowPublisherSession(
            newField,
            WeatherService.Epoch,
            topologyEpoch,
            WeatherService.Director?.Seed ?? 0u,
            WeatherService.Director?.Revision ?? 0u,
            WeatherService.Current.Wind.X,
            depthOverride,
            committedTransport: true);
        publisher = next;
        fieldTopologyHash = next.LayoutHash;
        if (++fieldGeneration == 0) fieldGeneration = 1;
        nextFieldRefresh = 0;
        foreach (Peer peer in peers.Values)
            peer.ResetField();
    }

    internal static void TerrainChanged(bool sameLayout)
    {
        if (sameLayout) publisher?.Blocks.InvalidateAll();
        nextFieldRefresh = 0;
    }

    internal static void Tick()
    {
        if (GameMain.Server == null || !WeatherService.Active || SnowRuntime.Field == null || peers.Count == 0) return;
        SnowField field = SnowRuntime.Field;
        double now = Timing.TotalTime;

        foreach (var pair in peers)
        {
            Client client = pair.Key;
            Peer peer = pair.Value;
            if (client.Connection == null || peer.RoundTicket == 0) continue;
            if (changed) SendState(client, peer, peer.Epoch != WeatherService.Epoch);
            if(peer.ClientAckedEpoch && peer.Epoch==WeatherService.Epoch) ProgressSnowFallback(client,peer,now);
        }
        changed = false;

        SnowPublisherSession pub = publisher;
        if (pub == null || !pub.Matches(field, WeatherService.Epoch, SnowRuntime.TopologyEpoch))
        {
            TransitionPublisherEpoch(field, SnowRuntime.TopologyEpoch);
            pub = publisher;
            if (pub == null) return;
        }

        bool legacy = false;
        foreach (var pair in peers) if (pair.Value.CanStreamLegacy) { legacy = true; break; }
        if (!legacy) return;
        var fieldBlocks = pub.Blocks;
        bool due = now >= nextFieldRefresh;
        bool contact = fieldBlocks.ContactPending;
        if (due || contact)
        {
            if (due) nextFieldRefresh = now + SnowRefreshInterval;
            fieldBlocks.Refresh(contactsOnly: !due);
            IReadOnlyList<int> updates = fieldBlocks.Updated;
            if (updates.Count > 0)
            {
                foreach (var pair in peers)
                {
                    Client client = pair.Key;
                    Peer peer = pair.Value;
                    if (peer.Hybrid || client.Connection == null || peer.Epoch != WeatherService.Epoch) continue;
                    if (peer.FieldTopologyHash != fieldTopologyHash || peer.FieldGeneration != fieldGeneration) continue;
                    var observer = client.Character?.WorldPosition ?? client.SpectatePos;
                    bool hasObserver = observer.HasValue;
                    float obsX = hasObserver ? WeatherMap.Local(observer.Value).X : 0f;
                    for (int i = 0; i < updates.Count; i++)
                    {
                        int blk = updates[i];
                        if (!peer.FieldSynced && blk >= peer.FieldSnapshotCursor) continue;
                        if (fieldBlocks.WasLastContact(blk) && (!hasObserver || MathF.Abs(fieldBlocks.BlockCenterX(blk) - obsX) <= 64f))
                        {
                            peer.FieldUrgent.Add(blk);
                            peer.FieldDirty.Remove(blk);
                        }
                        else if (!peer.FieldUrgent.Contains(blk))
                        {
                            peer.FieldDirty.Add(blk);
                        }
                    }
                }
            }
        }

        foreach (var pair in peers)
        {
            Client client = pair.Key;
            Peer peer = pair.Value;
            if (!peer.CanStreamLegacy || client.Connection == null || peer.RoundTicket == 0 || peer.Epoch != WeatherService.Epoch || !peer.ClientAckedEpoch) continue;

            if (peer.FieldTopologyHash != fieldTopologyHash || peer.FieldGeneration != fieldGeneration)
            {
                peer.ResetField();
                peer.FieldTopologyHash = fieldTopologyHash;
                peer.FieldGeneration = fieldGeneration;
            }

            if (!peer.FieldSynced)
            {
                if (now >= peer.NextSnapshot)
                {
                    peer.NextSnapshot = now + SnapshotInterval;
                    SendFieldSnapshotChunks(client, peer, maxPackets: 2);
                }
            }
            else if (peer.PublishedForJoin)
            {
                int flightCount = pub.Field.Flights.Count;
                if (peer.Material && flightCount <= 16)
                {
                    if ((flightCount > 0 && now >= peer.NextFlights) || (flightCount == 0 && peer.HadFlights))
                        SendTransferFrame(client, peer, pub.Field.Flights, now);
                }
                else if (now >= peer.NextFlights) SendFlights(client, peer, now);
                if (peer.FieldUrgent.Count > 0) SendFieldDeltaSet(client, peer, peer.FieldUrgent, maxPackets: 2);
                else if (peer.FieldDirty.Count > 0 && now >= peer.NextDirty)
                {
                    peer.NextDirty = now + DirtyInterval;
                    SendFieldDeltaSet(client, peer, peer.FieldDirty, maxPackets: 1);
                }
            }
        }
    }

    private static void SendFieldSnapshotChunks(Client client, Peer peer, int maxPackets)
    {
        if (publisher?.Blocks is not { } fieldBlocks) return;
        int totalBlocks = fieldBlocks.BlockCount;
        if (totalBlocks == 0)
        {
            Header(FieldSnapshotChunk);
            writer.U64(fieldTopologyHash);
            writer.U32(fieldGeneration);
            writer.U32(0);
            writer.U8(0);
            VostokNet.SendBytes(WeatherWire.Channel, client.Connection, writer.Span, DeliveryMethod.Reliable);
            peer.FieldSynced = true;
            return;
        }

        for (int p = 0; p < maxPackets && peer.FieldSnapshotCursor < totalBlocks; p++)
        {
            Header(FieldSnapshotChunk);
            writer.U64(fieldTopologyHash);
            writer.U32(fieldGeneration);
            writer.U32((uint)totalBlocks);
            int countPos = writer.Length;
            writer.U8(0);
            byte count = 0;

            while (peer.FieldSnapshotCursor < totalBlocks && count < 64)
            {
                ReadOnlySpan<byte> wire = fieldBlocks.WireBlock(peer.FieldSnapshotCursor, peer.Material);
                if (writer.Length + 2 + wire.Length > FieldPacketBytes && count > 0) break;
                writer.U16((ushort)wire.Length);
                writer.Raw(wire);
                peer.FieldSnapshotCursor++;
                count++;
            }

            if (count == 0) break;
            writer.Buffer[countPos] = count;
            VostokNet.SendBytes(WeatherWire.Channel, client.Connection, writer.Span, DeliveryMethod.Reliable);
        }

        if (peer.FieldSnapshotCursor >= totalBlocks)
            peer.FieldSynced = true;
    }

    private static void SendFieldDeltaSet(Client client, Peer peer, HashSet<int> set, int maxPackets)
    {
        if (publisher?.Blocks is not { } fieldBlocks) return;
        for (int p = 0; p < maxPackets && set.Count > 0; p++)
        {
            Header(FieldDeltaBatch);
            writer.U64(fieldTopologyHash);
            writer.U32(fieldGeneration);
            int countPos = writer.Length;
            writer.U8(0);
            fieldBatchScratch.Clear();

            foreach (int blk in set)
            {
                if (fieldBatchScratch.Count >= 64) break;
                ReadOnlySpan<byte> wire = fieldBlocks.WireBlock(blk, peer.Material);
                if (writer.Length + 2 + wire.Length > FieldPacketBytes && fieldBatchScratch.Count > 0) break;
                writer.U16((ushort)wire.Length);
                writer.Raw(wire);
                fieldBatchScratch.Add(blk);
            }

            if (fieldBatchScratch.Count == 0) break;
            writer.Buffer[countPos] = (byte)fieldBatchScratch.Count;
            VostokNet.SendBytes(WeatherWire.Channel, client.Connection, writer.Span, DeliveryMethod.Reliable);
            for (int i = 0; i < fieldBatchScratch.Count; i++)
                set.Remove(fieldBatchScratch[i]);
        }
    }

    // Publish the full flight pool and the nearby changed columns in one
    // ordered delivery, including the empty frame after the final landing.
    private static void SendTransferFrame(Client client, Peer peer, SnowFlights flights, double now)
    {
        if (publisher?.Blocks is not { } fieldBlocks) return;
        peer.NextFlights = now + FlightSyncInterval;
        Header(TransferFrame);
        writer.U64(fieldTopologyHash);
        writer.U32(fieldGeneration);
        flights.WriteStream(writer, ++peer.FlightSequence);
        int countAt = writer.Length;
        writer.U8(0);
        fieldBatchScratch.Clear();
        foreach (int block in peer.FieldUrgent)
        {
            var data = fieldBlocks.WireBlock(block);
            if (fieldBatchScratch.Count >= 64 || writer.Length + data.Length + 2 > FieldPacketBytes) break;
            writer.U16((ushort)data.Length);
            writer.Raw(data);
            fieldBatchScratch.Add(block);
        }
        writer.Buffer[countAt] = (byte)fieldBatchScratch.Count;
        VostokNet.SendBytes(WeatherWire.Channel, client.Connection, writer.Span, DeliveryMethod.Reliable);
        foreach (int block in fieldBatchScratch) peer.FieldUrgent.Remove(block);
        peer.HadFlights = flights.Count != 0;
    }

    private static void SendFlights(Client client, Peer peer, double now)
    {
        SnowFlights flights = SnowRuntime.Field?.Flights;
        if (flights == null) return;
        var observer = client.Character?.WorldPosition ?? client.SpectatePos;
        bool hasObserver = observer.HasValue;
        float observerX = hasObserver ? WeatherMap.Local(observer.Value).X : 0f;
        int airborneCount = flights.Count - flights.Resting;
        if (airborneCount <= 0 && !peer.HadFlights) return;

        peer.NextFlights = now + FlightSyncInterval;
        Header(20);
        writer.U32(++peer.FlightSequence);
        writer.F32((float)Timing.TotalTime);
        int countPosition = writer.Length; writer.U8(0);
        int completePosition = writer.Length; writer.Bool(true);
        byte count = 0;

        ReadOnlySpan<int> active = flights.Active;
        int total = active.Length;
        int cursor = total > 0 ? peer.FlightCursor % total : 0;
        bool startedFromZero = cursor == 0;
        bool broken = false;
        int scanned = 0;
        for (; scanned < total; scanned++)
        {
            int slot = active[(cursor + scanned) % total];
            ref readonly SnowFlights.Flight flight = ref flights.At(slot);
            if (flight.Resting || flight.Payload.Mass <= 0) continue;
            if (hasObserver && MathF.Abs(flight.Position.X - observerX) > 100f) continue;
            if (count >= 24 || writer.Length + 47 > 1024) { broken = true; break; }
            writer.U8((byte)slot); writer.U32(flight.Serial); writer.U8((byte)flight.Fragment);
            writer.F32(flight.Position.X); writer.F32(flight.Position.Y);
            writer.F32(flight.Velocity.X); writer.F32(flight.Velocity.Y);
            writer.F32(flight.Angle); writer.F32(flight.Spin); writer.F32(flight.Width); writer.F32(flight.Aspect);
            writer.F32((float)flight.Payload.Mass); writer.F32((float)flight.Payload.Volume);
            writer.U8((byte)Math.Clamp(flight.Payload.Stain * 255f, 0f, 255f));
            count++;
        }

        bool complete = startedFromZero && !broken;
        peer.FlightCursor = (!broken || total == 0) ? 0 : (cursor + scanned) % total;
        if (count == 0 && !peer.HadFlights) return;
        writer.Buffer[countPosition] = count;
        writer.Buffer[completePosition] = (byte)(complete ? 1 : 0);
        VostokNet.SendBytes(WeatherWire.Channel, client.Connection, writer.Span, DeliveryMethod.Unreliable, false);
        peer.HadFlights = count > 0 || broken;
    }

    internal static void Reset()
    {
        peers.Clear();
        changed = true;
        sequence = fieldGeneration = 0;
        RetirePublisher();
    }

    internal static void Release()
    {
        if (onDisconnect != null) { VostokServices.Hooks?.DeregisterHook(onDisconnect); onDisconnect = null; }
        Reset();
    }
#endif
}
