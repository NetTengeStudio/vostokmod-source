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
    private const byte HybridHello=23;
#if SERVER
    private static uint generation;
    private static int firstPeer;
    private static readonly List<(Client Client,Peer Peer)> subscribers=new();
    private readonly struct ImmediateHot
    {
        internal readonly Client Client;
        internal readonly SnowLink Link;
        internal readonly WireWriter Writer;
        internal readonly int Copies;
        internal ImmediateHot(Client client,SnowLink link,WireWriter writer,int copies)
        { Client=client; Link=link; Writer=writer; Copies=copies; }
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
        if(type==SnowMessage.Ack && r.End) { link.Ack(seq,now,sender.Ping); return; }
        if(type==SnowMessage.OpPing && r.End)
        {
            if(unchecked((int)(seq-peer.ReceivedOpSeq))>0) peer.ReceivedOpSeq=seq;
            return;
        }
        if(type==SnowMessage.Ready && r.End && tick>=peer.JoinTick && tick<=pub.Journal.Tick)
        { peer.FieldSynced=true; link.FrameWait=Math.Min(seq,50000u)/1000d; return; }
        if(type==SnowMessage.Reset && r.End && now>=peer.NextResync)
        { peer.NextResync=now+3; peer.ForceFull=seq==1; peer.ResetField(); return; }
        if(type!=SnowMessage.Nack || now<peer.NextNack ||
           seq==0 || unchecked((int)(seq-peer.LastNack))<=0) return;
        int n=r.U8();
        if(n>128 || r.Failed || (n==0 ? r.Remaining is <8 or >960 || r.Remaining%8!=0 : r.Remaining!=4*n)) return;
        if(!pub.Audit.Versions.TryGetValue(tick,out var version))
        {
            if(tick<=pub.Journal.Tick && now>=peer.NextResync) { peer.NextResync=now+3; peer.ForceFull=true; peer.ResetField(); }
            return;
        }
        Span<int> pages=stackalloc int[n];
        for(int i=0;i<n;i++)
        {
            int id=(int)r.U32();
            if((uint)id>=(uint)pub.Field.Pages || (i>0 && pages[..i].Contains(id)) ||
                (version.Strong==null && !version.Checks.ContainsKey(id))) return;
            pages[i]=id;
        }
        if(n==0 && version.Strong==null) return;
        if(n==0)
        {
            var groups=SnowCheckpoint.MissingGroups(SnowCheckpoint.Leaves(version.Strong),r.Raw(r.Remaining));
            if(groups==null) return;
            link.Enqueue(SnowMessage.Leaves,tick,groups);
        }
        else link.Enqueue(SnowMessage.Fix,tick,version.Correction(pages));
        peer.NextNack=now+.10; peer.LastNack=seq;
    }

    private static void SendHot(Client client,SnowLink link,ReadOnlySpan<byte> payload,ref int budget,bool primary)
    {
        int bytes=47+payload.Length;
        if(!primary && (link.Tokens<bytes || budget<bytes)) return;
        if(primary)
        {
            const float LogReserve=1400f;
            if(link.Tokens>LogReserve) link.Tokens=MathF.Max(LogReserve,link.Tokens-bytes);
        }
        else link.Tokens=MathF.Max(0f,link.Tokens-bytes);
        budget=Math.Max(0,budget-bytes);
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
        if(subscribers.Count==0 && (pub==null || !pub.HasInitialHistory)) { if(pub!=null) StopPublisher(); return; }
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
            WireWriter w=null; bool edge=false;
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
                edge|=cmd.Op is SnowOp.Gate or SnowOp.Scatter or SnowOp.Dig;
                if(w.Length+SnowImpulse.Bytes>SnowLink.Mtu) break;
            }
            if(w!=null) immediate.Add(new ImmediateHot(client,link,w,edge ? -1 : 0));
        }
        int activeHotPeers=immediate.Count;
        // 1. Primary cosmetic HOT bypasses Token Bucket unconditionally (0 ms queue delay, 0 B GC)
        for(int i=0;i<activeHotPeers;i++)
        {
            var item=immediate[i];
            SendHot(item.Client,item.Link,item.Writer.Span,ref budget,primary:true);
        }

        var completed=pub.Journal.FinishView();
        if(!completed.IsEmpty)
        {
            var version=pub.Audit.Publish(pub.Journal.Tick,completed);
            pub.AppendHistory(pub.Journal.Tick,version.Payload);
            uint weatherSeed=WeatherService.Director.Seed;
            uint tick=pub.Journal.Tick;
            foreach(var (_,peer) in subscribers)
            {
                if(peer.Link?.Overloaded==true) peer.ResetField();
                if(peer.Link==null)
                {
                    if(++generation==0) generation++;
                    peer.Link=new SnowLink(WeatherService.Epoch,generation);
                    peer.JoinTick=tick;
                    if(pub.HasInitialHistory && !peer.ForceFull && pub.History.Count<=15)
                    {
                        bool enqueued=peer.Link.Enqueue(SnowMessage.Snapshot,tick,pub.InitialSnapshot);
                        uint end=0;
                        foreach(var page in pub.History)
                        {
                            if(!enqueued) break;
                            enqueued=peer.Link.Enqueue(SnowMessage.Log,end+=SnowJournal.Interval,page);
                        }
                        if(!enqueued) peer.ResetField();
                    }
                    else
                    {
                        // Cache keyed strictly by (tick, forceFull) so full and delta joiners never share a buffer.
                        byte[] snapshot=pub.GetOrBuildSnapshot(tick,weatherSeed,peer.ForceFull);
                        if(!peer.Link.Enqueue(SnowMessage.Snapshot,tick,snapshot)) peer.ResetField();
                    }
                }
                else
                {
                    peer.Link.Enqueue(SnowMessage.Log,tick,version.Payload);
                    if(peer.ReceivedOpSeq!=peer.SentAckedOpSeq && peer.PendingAckOpSeq==0)
                    {
                        peer.PendingAckOpSeq=peer.ReceivedOpSeq;
                        peer.PendingAckOpTick=SnowLink.ConfirmationTick(tick);
                    }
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
            if(peer.PendingAckOpSeq!=0 && peer.FieldSynced && peer.Link!=null &&
               unchecked((int)(pub.Journal.Tick-peer.PendingAckOpTick))>=0)
            {
                var ackPkt=peer.Link.Header(SnowMessage.OpPing,peer.PendingAckOpTick,peer.PendingAckOpSeq);
                VostokNet.SendBytes(SnowLink.Channel,client.Connection,ackPkt.Span,DeliveryMethod.Reliable,false);
                peer.SentAckedOpSeq=peer.PendingAckOpSeq;
                peer.PendingAckOpSeq=0;
            }
        }
    }
#else
    internal enum SnowSyncState : byte { Detached = 0, SyncingSnapshot = 1, CatchingUp = 2, Live = 3, Resyncing = 4 }
    internal static SnowSyncState SyncState { get; private set; } = SnowSyncState.Detached;

    private static SnowLink snowLink;
    private static SnowReplica replica;
    private static uint latestGeneration,latestGenerationEpoch,requestId,joinTarget;
    private static bool requestFull;
    private static double nextNack,nextReady,lastPacket,lastAckSentAt,nextOpPingAt;
    private static uint pendingAckSeq,pendingAckTick,lastSentOpSeq,pendingAckedOpSeq,pendingAckedOpTick;
    private static int pendingAckCount;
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
        clientReplicaField?.ClearPresentation();
        completedPages.Clear(); adoptPending=false; lastDrawTime=0;
        firstStamp=drawHead=0;
        FastStamps=Repairs=0;
        snowLink=null; replica=null; logPages.Clear(); presented.Clear(); presentationOrder.Clear();
        nextReady=nextNack=lastPacket=lastAckSentAt=nextOpPingAt=0; requestId=0;
        pendingAckSeq=pendingAckTick=lastSentOpSeq=pendingAckedOpSeq=pendingAckedOpTick=0; pendingAckCount=0;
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
        if (!hybridEnabled || !Ready || !WeatherService.Active || payload.Length < SnowLink.HeaderSize) return;
        var r = new WireReader(payload);
        var kind = (SnowMessage)r.U8();
        uint epoch = r.U32(), gen = r.U32(), tick = r.U32(), id = r.U32();
        if (r.Failed || kind != SnowMessage.Hot || epoch != WeatherService.Epoch || gen == 0) return;
        if (snowLink == null || snowLink.Generation != gen || replica == null) return;
        if (SnowRuntime.ReplicaTarget is not { } field || !ReferenceEquals(clientReplicaField, field)) return;
        lastPacket = Timing.TotalTime;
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
            if (clientFieldSynced) { field.Present(cmd, tick); FastStamps++; }
            else if (SnowRuntime.RenderReady) { SnowRuntime.Field.Present(cmd, tick); FastStamps++; }
        }
    }

    private static void ReceiveSnow(ReadOnlySpan<byte> payload)
    {
        if(!hybridEnabled || !Ready || !WeatherService.Active || SnowRuntime.ReplicaTarget is not { } field) return;
        var r=new WireReader(payload);
        var kind=(SnowMessage)r.U8(); uint epoch=r.U32(),gen=r.U32(),tick=r.U32(),id=r.U32();
        // Authoritative state channel strictly rejects cosmetic HOT packets.
        if(r.Failed || epoch!=WeatherService.Epoch || gen==0 || kind is not
           (SnowMessage.Log or SnowMessage.Snapshot or SnowMessage.Fix or SnowMessage.Leaves or SnowMessage.OpPing)) return;
        if(snowLink==null || snowLink.Generation!=gen || clientReplicaField!=field)
        {
            if(latestGenerationEpoch!=epoch) { latestGenerationEpoch=epoch; latestGeneration=0; }
            if(latestGeneration!=0 && unchecked((int)(gen-latestGeneration))<=0) return;
            // Acquire replica target BEFORE mutating latestGeneration so a transient null never deadlocks this generation.
            SnowField nextField = SnowRuntime.BeginReplica();
            if(nextField==null) return;
            ClearReplica();
            latestGeneration=gen; requestFull=false;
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
        if(kind==SnowMessage.OpPing)
        {
            if(r.End && unchecked((int)(id-pendingAckedOpSeq))>0)
            {
                pendingAckedOpSeq=id;
                pendingAckedOpTick=tick;
            }
            return;
        }
        try
        {
            if(kind==SnowMessage.Snapshot)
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
            if(completedPages.Count>=1024) throw new InvalidDataException("Snow receive backlog");
            completedPages.Enqueue((kind,tick,data));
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
                switch(kind)
                {
                    case SnowMessage.Snapshot:
                        replica.Load(tick,WeatherService.Director.Seed,data);
                        joinTarget=tick; adoptPending=true;
                        SyncState = SnowSyncState.CatchingUp;
                        break;
                    case SnowMessage.Log:
                        if(logPages.Count>=1024) throw new InvalidDataException("Snow journal backlog");
                        if(!replica.Loaded || tick>replica.Tick) logPages.TryAdd(tick,data);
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
        if(clientFieldSynced && clientReplicaField!=null && snowLink!=null && now>=nextOpPingAt)
        {
            uint latestOp=clientReplicaField.LatestClientOpSeq;
            if(latestOp!=lastSentOpSeq)
            {
                lastSentOpSeq=latestOp;
                nextOpPingAt=now+0.10;
                SendControl(snowLink.Header(SnowMessage.OpPing,replica?.Tick ?? 0,latestOp));
            }
        }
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
            uint? causalAckOp = pendingAckedOpSeq!=0 && replica.Tick>=pendingAckedOpTick ? pendingAckedOpSeq : null;
            clientReplicaField.Adopt(replica.Confirmed,clientFieldSynced,replica.Tick,lagSeconds,causalAckOp);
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
