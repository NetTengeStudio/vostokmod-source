using System;
using System.Collections.Generic;
using System.IO;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;
using Vostok.Core;
using Vostok.Net;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

internal static partial class WeatherNetwork
{
    private static readonly bool hybridEnabled = Environment.GetEnvironmentVariable("VOSTOK_SNOW_NET16")!="0";
    private const byte SnowFallbackOffer = 25, SnowFallbackAck = 26, SnowFallbackPublished = 27, SnowFallbackFailure = 28;
    internal enum SnowFallbackReason : byte { Oversize = 1, Backlog = 2, NoProgress = 3, Restart = 4 }
    internal enum SnowFallbackPhase : byte { None, Offered, Streaming, Published, Failed }

    // One replacement of a recoverable V2 generation per round. An exact payload
    // above the fixed transport cap cannot become sendable by retrying it.
    internal static bool SnowFallbackRequired(SnowFallbackReason reason, ref byte retries)
    {
        if (reason == SnowFallbackReason.Oversize || retries >= 1) return true;
        retries++;
        return false;
    }
    internal static SnowFallbackPhase ConfirmSnowFallback(SnowFallbackPhase phase, bool published,
        uint generation, uint sentGeneration, bool sentComplete)
    {
        if (!published && generation==0 && phase==SnowFallbackPhase.Offered)
            return SnowFallbackPhase.Streaming;
        if (published && generation!=0 && generation==sentGeneration && sentComplete && phase==SnowFallbackPhase.Streaming)
            return SnowFallbackPhase.Published;
        return phase;
    }

    internal static bool SnowFallbackJoinReady(SnowFallbackPhase phase, bool sentComplete) =>
        sentComplete && phase is SnowFallbackPhase.None or SnowFallbackPhase.Published;
#if SERVER
    private static uint generation, nextFallbackOffer;
    private static int firstPeer;
    private static readonly List<(Client Client,Peer Peer)> subscribers=new();
    private readonly struct ImmediateHot
    {
        internal readonly Client Client;
        internal readonly SnowLink Link;
        internal readonly WireWriter Writer;
        internal ImmediateHot(Client client,SnowLink link,WireWriter writer)
        { Client=client; Link=link; Writer=writer; }
    }
    private static readonly List<ImmediateHot> immediate=new();
    private static readonly List<WireWriter> hotWriterPool=new();

    private static WireWriter RentHotWriter(int index)
    {
        while(hotWriterPool.Count<=index) hotWriterPool.Add(new WireWriter(SnowLink.Mtu));
        WireWriter w=hotWriterPool[index];
        w.Clear();
        return w;
    }

    private static void AttachHybrid(Harmony harmony)
    {
        if(!hybridEnabled) return;
        // No global Lidgren transpiler: authoritative state rides ReliableOrdered on SnowLink.Channel,
        // cosmetic HOT impulses ride Unreliable separately on ChannelRegistry.SnowHotChannel.
        VostokNet.ReceiveSpan(SnowLink.Channel, SnowLink.Mtu, ReceiveSnow);
    }

    internal static void StartSnowHistory(float? depthOverride=null)
    {
        if(!hybridEnabled || SnowRuntime.Field is not { } field) return;
        TransitionPublisherEpoch(field, SnowRuntime.TopologyEpoch, depthOverride);
    }

    private static void StopPublisher()
    {
        SnowPublisherSession prev = publisher;
        publisher = null;
        prev?.Dispose();
        subscribers.Clear();
        immediate.Clear();
    }

    private static void FailCommittedSnow(Client client, Peer peer, SnowFallbackReason reason, double now)
    {
        peer.ResetField();
        if (!SnowFallbackRequired(reason, ref peer.CommittedRetries))
        {
            peer.NextSnapshot=now+3.0;
            return;
        }

        if (++nextFallbackOffer == 0) ++nextFallbackOffer;
        peer.FallbackOfferId=nextFallbackOffer;
        peer.Fallback=SnowFallbackPhase.Offered;
        peer.FallbackReason=reason;
        peer.FallbackDeadline=now+20.0;
        peer.NextFallbackOffer=now;
        peer.FallbackSends=0;
        ModLog.RateLimited("snow.commit.downgrade",
            $"Committed snow unavailable for {client.Name} ({reason}); offering legacy snow for this round");
    }

    private static void ProgressSnowFallback(Client client, Peer peer, double now)
    {
        if (peer.Fallback is not (SnowFallbackPhase.Offered or SnowFallbackPhase.Streaming)) return;
        if (now >= peer.FallbackDeadline)
        {
            peer.Fallback=SnowFallbackPhase.Failed;
            peer.FieldSynced=false;
            Header(SnowFallbackFailure);
            writer.U32(peer.RoundTicket);
            writer.U32(peer.FallbackOfferId);
            writer.U8((byte)peer.FallbackReason);
            VostokNet.SendBytes(WeatherWire.Channel,client.Connection,writer.Span,DeliveryMethod.Reliable,false);
            ModLog.RateLimited("snow.commit.fallback-blocked",
                $"Snow synchronization blocked for {client.Name}: legacy mode not confirmed before timeout ({peer.FallbackReason})");
            return;
        }
        if (peer.Fallback != SnowFallbackPhase.Offered || now < peer.NextFallbackOffer || peer.FallbackSends >= 3) return;
        peer.FallbackSends++;
        peer.NextFallbackOffer=now+5.0;
        Header(SnowFallbackOffer);
        writer.U32(peer.RoundTicket);
        writer.U32(peer.FallbackOfferId);
        writer.U8((byte)peer.FallbackReason);
        VostokNet.SendBytes(WeatherWire.Channel,client.Connection,writer.Span,DeliveryMethod.Reliable,false);
    }

    private static void ReceiveSnow(Client sender,uint nonce,uint sequenceNumber,ReadOnlySpan<byte> payload)
    {
        SnowPublisherSession pub = publisher;
        if(pub==null || pub.IsDisposed || !WeatherService.Active || sender?.Connection==null ||
           !peers.TryGetValue(sender,out var peer) || peer.Link is not { } link || !peer.Hybrid || !peer.ClientAckedEpoch) return;
        if(SnowRuntime.Field is not { } activeField || !pub.Matches(activeField, WeatherService.Epoch, SnowRuntime.TopologyEpoch)) return;
        var r=new WireReader(payload);
        var type=(SnowMessage)r.U8();
        if(r.U32()!=WeatherService.Epoch || r.U32()!=link.Generation) return;
        uint tick=r.U32(), seq=r.U32();
        if(r.Failed) return;
        double now=Timing.TotalTime;
        if(type==SnowMessage.Ack && r.End)
        {
            int backlog=link.Backlog;
            link.Ack(seq,now,sender.Ping);
            if(link.Backlog<backlog) peer.CommittedProgressAt=now;
            return;
        }
        if(type==SnowMessage.Ready && r.End && tick>=peer.JoinTick && tick<=pub.Journal.Tick)
        {
            if(!peer.FieldSynced) peer.CommittedProgressAt=now;
            peer.FieldSynced=true;
            link.FrameWait=Math.Min(seq,50000u)/1000d;
            return;
        }
        if(type==SnowMessage.Reset && r.End && now>=peer.NextResync)
        { peer.NextResync=now+3; FailCommittedSnow(sender,peer,SnowFallbackReason.Restart,now); return; }
        // Committed clients recover with a fresh actual baseline. V1 replay controls are
        // still supported by the client when it connects to an older publisher.
    }

    private static void SendHot(Client client,SnowLink link,ReadOnlySpan<byte> payload,ref int budget)
    {
        int bytes=47+payload.Length;
        const int StateReserve=1400;
        if(link.Tokens < bytes + StateReserve || budget < bytes) return;
        link.Tokens-=bytes;
        budget-=bytes;
        VostokNet.SendBytes(ChannelRegistry.SnowHotChannel, client.Connection, payload, DeliveryMethod.Unreliable, false);
    }

    // Invoked at the end of World.Step, never in the 20 Hz entity update branch.
    internal static void EndSnowTick()
    {
        if(!hybridEnabled || SnowRuntime.Field is not { } activeField) return;
        SnowPublisherSession pub = publisher;
        if(pub!=null && !pub.Matches(activeField, WeatherService.Epoch, SnowRuntime.TopologyEpoch))
        {
            StopPublisher();
            pub = null;
        }
        subscribers.Clear();
        foreach(var pair in peers)
            if(pair.Key.Connection!=null && pair.Value.Hybrid && pair.Value.ClientAckedEpoch &&
                pair.Value.Epoch==WeatherService.Epoch) subscribers.Add((pair.Key,pair.Value));
        if(subscribers.Count==0)
        {
            pub?.Journal.FinishView();
            return;
        }
        if(pub==null)
        {
            TransitionPublisherEpoch(activeField, SnowRuntime.TopologyEpoch);
            pub = publisher;
            if(pub==null) return;
        }
        int budget=SnowLink.ServerCap;
        int start=(firstPeer++ & int.MaxValue)%Math.Max(1,subscribers.Count);
        immediate.Clear();
        int hotPoolIndex=0;
        for(int j=0;j<subscribers.Count;j++)
        {
            var (client,peer)=subscribers[(start+j)%subscribers.Count];
            if(peer.Link is not { } link) continue;
            link.Refill();
            if(pub.Journal.Hot.Count==0) continue;
            var observer=client.Character?.WorldPosition ?? client.SpectatePos;
            float x=observer.HasValue ? WeatherMap.Local(observer.Value).X : 0;
            WireWriter w=null;
            Vec2 tile=default;
            foreach(var cmd in pub.Journal.Hot)
            {
                if(observer.HasValue && MathF.Abs(cmd.Point.X-x)>27+cmd.Radius) continue;
                if(w==null)
                {
                    short tx=(short)Math.Clamp(MathF.Round(cmd.Point.X/256),short.MinValue,short.MaxValue);
                    short ty=(short)Math.Clamp(MathF.Round(cmd.Point.Y/256),short.MinValue,short.MaxValue);
                    tile=new Vec2(tx*256,ty*256);
                    w=RentHotWriter(hotPoolIndex++);
                    w.U8((byte)SnowMessage.Hot); w.U32(link.Epoch); w.U32(link.Generation);
                    w.U32(pub.Journal.Tick); w.U32(unchecked((uint)(ushort)tx|((uint)(ushort)ty<<16)));
                }
                cmd.WriteNear(w,tile);
                if(w.Length+SnowImpulse.Bytes>SnowLink.Mtu) break;
            }
            if(w!=null) immediate.Add(new ImmediateHot(client,link,w));
        }
        if (!pub.Journal.FinishView().IsEmpty)
        {
            uint tick=pub.Journal.Tick;
            double now=Timing.TotalTime;
            bool needDelta=false, needSnapshot=false;
            foreach(var (client,peer) in subscribers)
            {
                if(peer.Link?.Overloaded==true)
                    FailCommittedSnow(client,peer,SnowFallbackReason.Backlog,now);
                else if(peer.Link is { } active && (!peer.FieldSynced || active.Backlog>0) && now-peer.CommittedProgressAt>=20.0)
                    FailCommittedSnow(client,peer,SnowFallbackReason.NoProgress,now);
                if(!peer.Hybrid) continue;
                if(peer.Link!=null) needDelta=true;
                else if(now>=peer.NextSnapshot) needSnapshot=true;
            }
            if (needDelta || needSnapshot)
            {
                byte[] delta = pub.CaptureCommitted(tick, pub.Journal.TickTime, needDelta);
                foreach(var (client,peer) in subscribers)
                {
                    if(!peer.Hybrid) continue;
                    if(peer.Link!=null && delta!=null)
                    {
                        if(!SnowLink.FitsEmptyOutbox(delta.Length) || !peer.Link.Enqueue(SnowMessage.CommittedDelta,tick,delta))
                            FailCommittedSnow(client,peer,SnowFallbackReason.Backlog,now);
                        continue;
                    }
                    if(now<peer.NextSnapshot) continue;
                    byte[] snapshot = pub.GetOrBuildSnapshot(tick, WeatherService.Director.Seed, forceFull: true);
                    if(!SnowLink.FitsEmptyOutbox(snapshot.Length))
                    {
                        FailCommittedSnow(client,peer,SnowFallbackReason.Oversize,now);
                        continue;
                    }
                    // A new generation can only start from actual material at this boundary.
                    if(++generation==0) generation++;
                    peer.Link=new SnowLink(WeatherService.Epoch,generation);
                    peer.JoinTick=tick;
                    peer.FieldSynced=false;
                    peer.CommittedProgressAt=now;
                    if(!peer.Link.Enqueue(SnowMessage.CommittedSnapshot,tick,snapshot))
                        FailCommittedSnow(client,peer,SnowFallbackReason.Backlog,now);
                }
            }
        }
        // Pace reliable authoritative SnowLink chunks strictly to 1 chunk/peer/tick inside ServerCap
        // so late-join snapshots never burst-flood Lidgren channel 0 or head-of-line block IntroDirector/vanilla doors.
        for(int j=0;j<subscribers.Count && budget>47;j++)
        {
            var (client,peer)=subscribers[(start+j)%subscribers.Count];
            bool allowBurst=(!peer.FieldSynced) && subscribers.Count<=2;
            byte[] packet=peer.Link?.Poll(Timing.TotalTime,client.Ping,budget,allowBurst);
            if(packet!=null)
            {
                budget-=packet.Length+47;
                VostokNet.SendBytes(SnowLink.Channel,client.Connection,packet,DeliveryMethod.Reliable,false);
            }

        }
        // Cosmetic contacts never outspend the authoritative lane or queue a retry.
        foreach (var item in immediate)
            SendHot(item.Client,item.Link,item.Writer.Span,ref budget);
    }
#else
    internal enum SnowSyncState : byte { Detached = 0, SyncingSnapshot = 1, CatchingUp = 2, Live = 3, Resyncing = 4, LegacySyncing = 5, Legacy = 6, LegacyBlocked = 7 }
    internal static SnowSyncState SyncState { get; private set; } = SnowSyncState.Detached;

    private static SnowLink snowLink;
    private static SnowReplica replica;
    private static uint latestGeneration,latestGenerationEpoch,requestId,joinTarget,committedModeEpoch;
    internal static bool UsesCommittedSnow => WeatherService.Epoch != 0 && committedModeEpoch == WeatherService.Epoch;
    private static uint fallbackModeEpoch, fallbackModeOffer, legacyPublishedGeneration;
    private static bool legacyFallbackBlocked;
    private static bool UsesLegacyFallback => fallbackModeEpoch != 0 && fallbackModeEpoch == WeatherService.Epoch;

    private static void ReceiveSnowFallback(ref WireReader reader, uint epoch, bool failed)
    {
        uint ticket=reader.U32(), offer=reader.U32();
        var reason=(SnowFallbackReason)reader.U8();
        if(reader.Failed || !reader.End || ticket!=roundTicket || offer==0 ||
           reason is <SnowFallbackReason.Oversize or >SnowFallbackReason.Restart) return;
        if(UsesLegacyFallback && offer!=fallbackModeOffer) return;
        if(!UsesLegacyFallback)
        {
            fallbackModeEpoch=epoch; fallbackModeOffer=offer; committedModeEpoch=0;
            legacyPublishedGeneration=0;
            ClearReplica(); // The already published SnowRuntime.Field remains visible.
            SyncState=SnowSyncState.LegacySyncing;
            recovery=$"Legacy snow fallback ({reason})";
            ModLog.RateLimited("snow.commit.fallback-client", recovery);
        }
        if (failed)
        {
            legacyFallbackBlocked=true;
            clientFieldSynced=false;
            SyncState=SnowSyncState.LegacyBlocked;
            recovery=$"Legacy snow synchronization blocked ({reason})";
            ModLog.RateLimited("snow.commit.fallback-client-blocked", recovery);
        }
        else if(!legacyFallbackBlocked) SendFallbackReceipt(SnowFallbackAck, 0);
    }

    private static void SendFallbackReceipt(byte type, uint fieldGeneration)
    {
        writer.Clear(); writer.U8(type); writer.U32(roundTicket); writer.U32(fallbackModeEpoch);
        writer.U32(fallbackModeOffer); writer.U32(fieldGeneration);
        VostokNet.SendBytes(WeatherWire.Channel,writer.Span,DeliveryMethod.Reliable,false);
    }
    private static bool requestFull;
    private static double nextNack,nextReady,lastPacket,lastAckSentAt;
    private static uint pendingAckSeq,pendingAckTick;
    private static int pendingAckCount, completedBytes, pendingLogBytes;
    private static readonly Dictionary<uint,byte[]> logPages=new();
    private static readonly Queue<(SnowMessage Kind,uint Tick,byte[] Data)> completedPages=new();
    private static double lastDrawTime;
    private static bool adoptPending;
    private static readonly HashSet<(uint,ushort)> presented=new();
    private static readonly Queue<(uint,ushort)> presentationOrder=new();
    internal static bool LiveSnow => SyncState == SnowSyncState.Live && clientFieldSynced && replica?.Loaded==true && clientReplicaField==SnowRuntime.Field;
    internal static SnowField ConfirmedField => replica?.Confirmed;
    internal static bool ReplicaBusy => replica?.Replaying==true || replica?.Waiting==true;
    internal static uint VerifiedTick => replica?.Waiting==true && replica.Tick>=SnowJournal.Interval ? replica.Tick-SnowJournal.Interval : replica?.Tick ?? 0;
    internal static string Progress => $"state={SyncState} gen={latestGeneration} part={snapshotParts}/{snapshotTotal} pending={logPages.Count+completedPages.Count} waiting={replica?.Waiting} drift={replica?.Difference} draws={DrawSamples} rxToDrawP95={DrawP95():F3} error={recovery}";
    private static int snapshotParts,snapshotTotal;
    private static string recovery;
    internal static int FastStamps {get; private set;}
    internal static int Repairs {get; private set;}
    internal static long ReceivedBytes {get; private set;}
    private static long firstStamp;
    private static double frameWait=8;
    private static readonly double[] drawTimes=new double[1024];
    private static int drawHead;
    internal static int DrawSamples => Math.Min(drawHead,drawTimes.Length);
    internal static double DrawP95()
    {
        if(DrawSamples==0) return 0;
        var samples=drawTimes.AsSpan(0,DrawSamples).ToArray();
        Array.Sort(samples);
        return samples[(int)Math.Ceiling(samples.Length*.95)-1];
    }
    internal static void BeginSnowDraw()
    {
        if(firstStamp==0) return;
        double ms=(System.Diagnostics.Stopwatch.GetTimestamp()-firstStamp)*1000d/System.Diagnostics.Stopwatch.Frequency;
        drawTimes[drawHead++%drawTimes.Length]=ms;
        frameWait+=.15*(Math.Clamp(ms,0,50)-frameWait);
        firstStamp=0;
    }
    internal static void ResetSnowCounters()
    {
        ReceivedBytes=0; recovery=null; snapshotParts=snapshotTotal=0; requestFull=false;
    }
    private static void ClearHybrid()
    {
        // The last published field stays visible until a complete replacement is adopted.
        if (clientReplicaField != SnowRuntime.Field) clientReplicaField?.ClearPresentation();
        completedPages.Clear(); completedBytes=pendingLogBytes=0; adoptPending=false; lastDrawTime=0;
        firstStamp=drawHead=0;
        FastStamps=Repairs=0;
        snowLink=null; replica=null; logPages.Clear(); presented.Clear(); presentationOrder.Clear();
        nextReady=nextNack=lastPacket=lastAckSentAt=0; requestId=0;
        pendingAckSeq=pendingAckTick=0; pendingAckCount=0;
        SyncState = SnowSyncState.Detached;
    }
    private static void SendControl(WireWriter packet) =>
        VostokNet.SendBytes(SnowLink.Channel,packet.Span,DeliveryMethod.Reliable,false);

    private static void FlushPendingAck(double now)
    {
        if (snowLink == null || pendingAckCount <= 0) return;
        SendControl(snowLink.Header(SnowMessage.Ack, pendingAckTick, pendingAckSeq));
        pendingAckCount = 0;
        lastAckSentAt = now;
    }

    private static void ReceiveSnowHot(ReadOnlySpan<byte> payload)
    {
        // Strict channel boundary: unreliable HOT channel may NEVER create snowLink/replica or advance generations.
        if (!hybridEnabled || UsesLegacyFallback || !Ready || !WeatherService.Active || payload.Length < SnowLink.HeaderSize) return;
        var r = new WireReader(payload);
        var kind = (SnowMessage)r.U8();
        uint epoch = r.U32(), gen = r.U32(), tick = r.U32(), id = r.U32();
        if (r.Failed || kind != SnowMessage.Hot || epoch != WeatherService.Epoch || gen == 0) return;
        if (snowLink == null || snowLink.Generation != gen || replica == null) return;
        if (SnowRuntime.ReplicaTarget is not { } field || !ReferenceEquals(clientReplicaField, field)) return;
        ReceivedBytes += payload.Length + 47;
        if (r.Remaining % 8 != 0 || (replica.Loaded && tick < replica.Tick)) return;
        var tile = new Vec2(unchecked((short)id) * 256, unchecked((short)(id >> 16)) * 256);
        while (!r.End)
        {
            var cmd = SnowImpulse.ReadNear(ref r, tile, (byte)(tick % SnowJournal.Interval));
            if (r.Failed || cmd.Frame != tick % SnowJournal.Interval) return;
            if (!presented.Add((tick, cmd.Index))) continue;
            presentationOrder.Enqueue((tick, cmd.Index));
            if (presentationOrder.Count > 8192) presented.Remove(presentationOrder.Dequeue());
            if (firstStamp == 0) firstStamp = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!clientFieldSynced) continue;
            if (UsesCommittedSnow)
            {
                int node = field.FindGround(cmd.Point, 1.5f, 1.5f);
                if (node >= 0) field.EmitRemoteDepression(node, cmd.Depth);
            }
            else field.Present(cmd, tick);
            FastStamps++;
            // Do not write a new generation's effects onto the old published field while catching up.
        }
    }

    private static void ReceiveSnow(ReadOnlySpan<byte> payload)
    {
        if(!hybridEnabled || UsesLegacyFallback || !Ready || !WeatherService.Active || SnowRuntime.ReplicaTarget is not { } field) return;
        var r=new WireReader(payload);
        var kind=(SnowMessage)r.U8(); uint epoch=r.U32(),gen=r.U32(),tick=r.U32(),id=r.U32();
        // Authoritative state channel strictly rejects cosmetic HOT packets.
        bool committedPacket = kind is SnowMessage.CommittedSnapshot or SnowMessage.CommittedDelta;
        if(r.Failed || epoch!=WeatherService.Epoch || gen==0 || kind is not
           (SnowMessage.Log or SnowMessage.Snapshot or SnowMessage.Fix or SnowMessage.Leaves or
            SnowMessage.CommittedSnapshot or SnowMessage.CommittedDelta) ||
           (UsesCommittedSnow && !committedPacket)) return;
        if(snowLink==null || snowLink.Generation!=gen || clientReplicaField!=field)
        {
            if (kind == SnowMessage.CommittedDelta) return;
            if(latestGenerationEpoch!=epoch) { latestGenerationEpoch=epoch; latestGeneration=0; }
            if(latestGeneration!=0 && unchecked((int)(gen-latestGeneration))<=0) return;
            // Acquire replica target BEFORE mutating latestGeneration so a transient null never deadlocks this generation.
            SnowField nextField = SnowRuntime.BeginReplica();
            if(nextField==null) return;
            ClearReplica();
            latestGeneration=gen; requestFull=false;
            if(committedPacket) committedModeEpoch=epoch;
            snapshotParts=snapshotTotal=0;
            snowLink=new SnowLink(epoch,gen,reliableTransport:true);
            clientReplicaField=field=nextField;
            clientFieldHash=field.Topology.LayoutHash; clientFieldGen=gen;
            replica=new SnowReplica(field);
            SyncState = SnowSyncState.SyncingSnapshot;
        }
        double now = Timing.TotalTime;
        lastPacket=now;
        ReceivedBytes+=payload.Length+47;
        try
        {
            if(kind is SnowMessage.Snapshot or SnowMessage.CommittedSnapshot)
            {
                var probe=r;
                uint first=probe.U32();
                uint totalBytes=probe.U32();
                if(!probe.Failed && totalBytes>0 && totalBytes<=SnowCheckpoint.Limit)
                {
                    int part=unchecked((int)(id-first+1));
                    if(part>0) snapshotParts=Math.Max(snapshotParts,part);
                    snapshotTotal=(int)(((ulong)totalBytes+SnowLink.Chunk-1)/SnowLink.Chunk);
                }
                if(SyncState == SnowSyncState.Detached) SyncState = SnowSyncState.SyncingSnapshot;
            }
            byte[] data=snowLink.Receive(kind,tick,id,ref r,now);
            // Batched cumulative ACK: flush every 4 chunks or immediately upon logical message completion.
            if (pendingAckCount == 0 || unchecked((int)(id - pendingAckSeq)) > 0)
            {
                pendingAckSeq = id;
                pendingAckTick = tick;
            }
            pendingAckCount++;
            if (data != null || pendingAckCount >= 4) FlushPendingAck(now);
            if(data==null) return;
            if(completedPages.Count>=1024 || data.Length > SnowLink.MaxInboxBytes-completedBytes-pendingLogBytes)
                throw new InvalidDataException("Snow receive backlog");
            completedPages.Enqueue((kind,tick,data));
            completedBytes+=data.Length;
        }
        catch(Exception e) when(e is InvalidDataException or ArgumentException or IOException or InvalidOperationException)
        {
            recovery=e.Message;
            ModLog.RateLimited("snow.rx.recover", "Snow fragment recovery: "+e.Message);
            RestartSnow(true);
        }
    }

    // Only record frame-present timestamp here; replica advancement runs on fixed ControlTick cadence (not FPS).
    internal static void EndSnowDraw()
    {
        lastDrawTime=Timing.TotalTime;
    }
    private static void ProcessBackground()
    {
        if(replica==null || clientReplicaField!=SnowRuntime.ReplicaTarget || !WeatherService.Active) return;
        try
        {
            int drained=0;
            while(drained<8 && completedPages.TryDequeue(out var page))
            {
                drained++;
                var (kind,tick,data)=page;
                completedBytes-=data.Length;
                switch(kind)
                {
                    case SnowMessage.Snapshot:
                    case SnowMessage.CommittedSnapshot:
                        replica.Load(tick,WeatherService.Director.Seed,data,kind == SnowMessage.CommittedSnapshot);
                        joinTarget=tick; adoptPending=true;
                        SyncState = SnowSyncState.CatchingUp;
                        if (kind == SnowMessage.CommittedSnapshot && replica.Waiting)
                            throw new InvalidDataException("Committed snow baseline is not exact");
                        break;
                    case SnowMessage.CommittedDelta:
                        replica.ApplyCommitted(tick,data);
                        adoptPending=true;
                        break;
                    case SnowMessage.Log:
                        if(logPages.Count>=1024) throw new InvalidDataException("Snow journal backlog");
                        if((!replica.Loaded || tick>replica.Tick) && logPages.TryAdd(tick,data)) pendingLogBytes+=data.Length;
                        break;
                    case SnowMessage.Leaves:
                        if(replica.NeedLeaves && tick==replica.Tick) { replica.Localize(tick,data); nextNack=0; }
                        break;
                    case SnowMessage.Fix:
                        if(replica.Waiting && !replica.NeedLeaves && tick==replica.Tick)
                        { replica.Repair(tick,data); Repairs++; adoptPending=true; nextNack=0; }
                        break;
                }
            }
            byte[] log=null;
            if(replica.Loaded && !replica.Waiting && (replica.Replaying ||
                logPages.Remove(replica.Tick+SnowJournal.Interval,out log)))
            {
                if (log != null) pendingLogBytes-=log.Length;
                int budget=!clientFieldSynced || logPages.Count>=3 ? SnowJournal.Interval :
                    logPages.Count>0 ? 6 : 4;
                if(replica.Advance(replica.Tick+SnowJournal.Interval,log,WeatherService.Director,null,budget))
                {
                    adoptPending=true;
                    if(!replica.Confirmed.Flights.Impacts.IsEmpty)
                        WeatherClient.Particles.AddLandings(replica.Confirmed.Flights.Impacts);
                }
            }
            if(!replica.Waiting) nextNack=0;
        }
        catch(Exception e) when(e is InvalidDataException or ArgumentException or IOException or InvalidOperationException)
        {
            recovery=e.Message;
            ModLog.RateLimited("snow.replica.recover", "Snow replica recovery: "+e.Message);
            RestartSnow(true);
        }
    }
    private static void RestartSnow(bool full=false)
    {
        requestFull=full;
        if(snowLink!=null) SendControl(snowLink.Header(SnowMessage.Reset,0,full ? 1u : 0u));
        ClearReplica();
        SyncState = SnowSyncState.Resyncing;
        nextProbe=0;
    }
    private static void ControlTick()
    {
        if(snowLink==null) return;
        double now=Timing.TotalTime;
        if(pendingAckCount>0 && now-lastAckSentAt>=0.08) FlushPendingAck(now);
        if(lastPacket==0) lastPacket=now;
        double silenceLimit=clientFieldSynced ? 10.0 : 15.0;
        bool alive = WeatherService.Clock.Frozen || now - lastPacket <= silenceLimit;
        if(clientReplicaField != null) clientReplicaField.LinkAlive = alive;
        if(!alive) { RestartSnow(); return; }
        if(!WeatherService.Clock.Frozen && snowLink.PruneExpired(now, silenceLimit)>0 && !clientFieldSynced)
        {
            RestartSnow(true);
            return;
        }
        // Advance replica strictly on fixed update cadence, independent of rendering FPS.
        ProcessBackground();
        if(replica==null || !replica.Loaded || clientReplicaField!=SnowRuntime.ReplicaTarget) return;
        if(adoptPending && !replica.Replaying && !replica.Waiting && replica.Tick>=joinTarget)
        {
            // Strict LayoutHash gate before entering Live.
            ulong runtimeHash = SnowRuntime.LayoutHash;
            if (runtimeHash == 0 || clientFieldHash != runtimeHash)
            {
                ModLog.RateLimited("snow.layout.mismatch", $"Blocked SnowSyncState.Live due to LayoutHash mismatch (replica={clientFieldHash:X16}, runtime={runtimeHash:X16})", error: true);
                RestartSnow(true);
                return;
            }
            float lagSeconds = (float)Math.Clamp(WeatherService.Clock.Seconds - replica.Seconds, 0.0, .25);
            // A transport acknowledgement is not proof of an applied foot or wheel contact.
            if (UsesCommittedSnow) replica.PublishCommitted(clientReplicaField, lagSeconds, clientFieldSynced);
            else clientReplicaField.Adopt(replica.Confirmed, clientFieldSynced, replica.Tick, lagSeconds);
            adoptPending=false;
            clientFieldSynced=clientFieldSynced || SnowRuntime.CommitReplica(clientReplicaField);
            if(clientFieldSynced) SyncState = SnowSyncState.Live;
        }
        if(clientFieldSynced && now>=nextReady)
        {
            nextReady=now+1;
            SendControl(snowLink.Header(SnowMessage.Ready,replica.Tick,(uint)(frameWait*1000)));
        }
        if(!replica.Waiting || now<nextNack) return;
        if(nextNack==0) requestId++;
        nextNack=now+Math.Max(.25,WeatherService.Clock.Latency+.10);
        var request=snowLink.Header(SnowMessage.Nack,replica.Tick,requestId);
        int[] ids=replica.NeedLeaves ? Array.Empty<int>() : replica.Needed;
        request.U8((byte)ids.Length);
        if(ids.Length==0) request.Raw(replica.Hints);
        foreach(int page in ids) request.U32((uint)page);
        SendControl(request);
    }
#endif
}
