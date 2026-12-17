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
    private static SnowJournal journal;
    private static SnowAudit audit;
    private static uint generation;
    private static int firstPeer;
    private static bool separateDatagrams;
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
        try { SnowDatagrams.Attach(harmony); separateDatagrams=true; }
        catch(Exception e) { ModLog.Once("Snow UDP boundaries unavailable: "+e.Message); }
        VostokNet.ReceiveSpan(SnowLink.Channel,SnowLink.Mtu,ReceiveSnow);
    }
    private static byte[] initial;
    private static int historyBytes;
    private static readonly List<byte[]> history=new();
    internal static void StartSnowHistory(float? depthOverride=null)
    {
        if(!hybridEnabled || SnowRuntime.Field is not { } field) return;
        journal?.Dispose(); audit?.Dispose();
        journal=new SnowJournal(field);
        journal.InitWeatherRevision(WeatherService.Director.Revision);
        audit=new SnowAudit(field);
        initial=audit.Initial(WeatherService.Director.Seed,WeatherService.Current.Wind.X,depthOverride);
        history.Clear();
        historyBytes=0;
    }
    private static void StopPublisher()
    {
        journal?.Dispose(); audit?.Dispose();
        journal=null; audit=null; initial=null; history.Clear();
        subscribers.Clear(); immediate.Clear();
    }

    private static void ReceiveSnow(Client sender,uint nonce,uint sequenceNumber,ReadOnlySpan<byte> payload)
    {
        if(!WeatherService.Active || sender.Connection==null || !peers.TryGetValue(sender,out var peer) ||
           peer.Link is not { } link || !peer.Hybrid || !peer.ClientAckedEpoch) return;
        var r=new WireReader(payload);
        var type=(SnowMessage)r.U8();
        if(r.U32()!=WeatherService.Epoch || r.U32()!=link.Generation) return;
        uint tick=r.U32(), seq=r.U32();
        if(r.Failed) return;
        double now=Timing.TotalTime;
        if(type==SnowMessage.Ack && r.End) { link.Ack(seq,now,sender.Ping); return; }
        if(type==SnowMessage.Ready && r.End && tick>=peer.JoinTick && tick<=journal.Tick)
        { peer.FieldSynced=true; link.FrameWait=Math.Min(seq,50000u)/1000d; return; }
        if(type==SnowMessage.Reset && r.End && now>=peer.NextResync)
        { peer.NextResync=now+3; peer.ForceFull=seq==1; peer.ResetField(); return; }
        if(type!=SnowMessage.Nack || now<peer.NextNack ||
           seq==0 || unchecked((int)(seq-peer.LastNack))<=0) return;
        int n=r.U8();
        if(n>128 || r.Failed || (n==0 ? r.Remaining is <8 or >960 || r.Remaining%8!=0 : r.Remaining!=4*n)) return;
        if(!audit.Versions.TryGetValue(tick,out var version))
        {
            if(tick<=journal.Tick && now>=peer.NextResync) { peer.NextResync=now+3; peer.ForceFull=true; peer.ResetField(); }
            return;
        }
        Span<int> pages=stackalloc int[n];
        for(int i=0;i<n;i++)
        {
            int id=(int)r.U32();
            if((uint)id>=(uint)blocksField.Pages || (i>0 && pages[..i].Contains(id)) ||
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

    // Primary HOT (primary=true) ALWAYS bypasses the Token Bucket so local/near visual snow has 0 ms queue delay,
    // and keeps a 1400 B reserve in link.Tokens so background Log/Fix packets are never starved by intense 6x6 wheel traffic.
    // Redundant copies (primary=false) respect both peer tokens and global server cap.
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
        SnowDatagrams.SendingHot=separateDatagrams;
        try { VostokNet.SendBytes(SnowLink.Channel,client.Connection,payload,DeliveryMethod.Unreliable,false); }
        finally { SnowDatagrams.SendingHot=false; }
    }

    // Invoked at the end of World.Step, never in the 20 Hz entity update branch.
    internal static void EndSnowTick()
    {
        if(!hybridEnabled || SnowRuntime.Field is not { } activeField) return;
        if(journal!=null && activeField.Journal!=journal) StopPublisher();
        if(journal==null && blocksField!=activeField) return;
        subscribers.Clear();
        foreach(var pair in peers)
            if(pair.Key.Connection!=null && pair.Value.Hybrid && pair.Value.ClientAckedEpoch &&
                pair.Value.Epoch==WeatherService.Epoch) subscribers.Add((pair.Key,pair.Value));
        if(subscribers.Count==0 && initial==null) { if(journal!=null) StopPublisher(); return; }
        if(journal==null)
        {
            journal=new SnowJournal(blocksField);
            journal.InitWeatherRevision(WeatherService.Director.Revision);
            audit=new SnowAudit(blocksField);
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
            if(journal.Hot.Count==0) continue;
            var observer=client.Character?.WorldPosition ?? client.SpectatePos;
            float x=observer.HasValue ? WeatherMap.Local(observer.Value).X : 0;
            WireWriter w=null; bool edge=false;
            Vec2 tile=default;
            foreach(var cmd in journal.Hot)
            {
                if(observer.HasValue && MathF.Abs(cmd.Point.X-x)>27+cmd.Radius) continue;
                if(w==null)
                {
                    short tx=(short)Math.Clamp(MathF.Round(cmd.Point.X/256),short.MinValue,short.MaxValue);
                    short ty=(short)Math.Clamp(MathF.Round(cmd.Point.Y/256),short.MinValue,short.MaxValue);
                    tile=new Vec2(tx*256,ty*256);
                    w=RentHotWriter(hotPoolIndex++);
                    w.U8((byte)SnowMessage.Hot); w.U32(link.Epoch); w.U32(link.Generation);
                    w.U32(journal.Tick); w.U32(unchecked((uint)(ushort)tx|((uint)(ushort)ty<<16)));
                }
                cmd.WriteNear(w,tile);
                edge|=cmd.Op is SnowOp.Gate or SnowOp.Scatter or SnowOp.Dig;
                if(w.Length+SnowImpulse.Bytes>SnowLink.Mtu) break;
            }
            if(w!=null) immediate.Add(new ImmediateHot(client,link,w,edge ? -1 : 0));
        }
        int activeHotPeers=immediate.Count;
        // 1. Primary HOT bypasses Token Bucket unconditionally (0 ms queue delay, 0 B GC)
        for(int i=0;i<activeHotPeers;i++)
        {
            var item=immediate[i];
            SendHot(item.Client,item.Link,item.Writer.Span,ref budget,primary:true);
        }
        // 2. Adaptive redundant copies strictly bounded by ServerCap & per-peer tokens
        if(separateDatagrams && budget>96)
        {
            for(int k=1;k<4 && budget>96;k++)
            {
                for(int i=0;i<activeHotPeers && budget>96;i++)
                {
                    var item=immediate[i];
                    int copies=item.Link.Copies(item.Client.Ping,item.Copies<0,activeHotPeers);
                    int wireSize=item.Writer.Length+47;
                    if(k<copies && item.Link.Tokens>=wireSize+(item.Link.Backlog>0 ? 768 : 384) && budget>=wireSize)
                        SendHot(item.Client,item.Link,item.Writer.Span,ref budget,primary:false);
                }
            }
        }

        var completed=journal.FinishView();
        if(!completed.IsEmpty)
        {
            var version=audit.Publish(journal.Tick,completed);
            if(initial!=null)
            {
                historyBytes+=version.Payload.Length;
                if(historyBytes>256*1024 || journal.Tick>7200) { initial=null; history.Clear(); }
                else history.Add(version.Payload);
            }
            byte[] snapshot=null;
            foreach(var (_,peer) in subscribers)
            {
                if(peer.Link?.Overloaded==true) peer.ResetField();
                if(peer.Link==null)
                {
                    if(++generation==0) generation++;
                    peer.Link=new SnowLink(WeatherService.Epoch,generation);
                    peer.JoinTick=journal.Tick;
                    if(initial!=null && !peer.ForceFull && history.Count<=15)
                    {
                        peer.Link.Enqueue(SnowMessage.Snapshot,journal.Tick,initial);
                        uint end=0;
                        foreach(var page in history) peer.Link.Enqueue(SnowMessage.Log,end+=SnowJournal.Interval,page);
                    }
                    else
                    {
                        snapshot??=peer.ForceFull
                            ? SnowAudit.Snapshot(activeField,WeatherService.Director.Seed)
                            : audit.SnapshotLatest(WeatherService.Director.Seed,journal.Tick);
                        peer.Link.Enqueue(SnowMessage.Snapshot,journal.Tick,snapshot);
                    }
                }
                else peer.Link.Enqueue(SnowMessage.Log,journal.Tick,version.Payload);
            }
        }
        // Multi-chunk round-robin within strict ServerCap (<= 120 KB/s): accelerates Late-Join without starving HOT
        VostokSnowShovel.ShovelNet.Flush();
        bool sentAny=true;
        int rounds=0;
        while(sentAny && budget>47 && rounds<4)
        {
            sentAny=false; rounds++;
            for(int j=0;j<subscribers.Count && budget>47;j++)
            {
                var (client,peer)=subscribers[(start+j)%subscribers.Count];
                bool allowBurst=(!peer.FieldSynced || (peer.Link!=null && peer.Link.Backlog>6)) && subscribers.Count<=4;
                byte[] packet=peer.Link?.Poll(Timing.TotalTime,client.Ping,budget,allowBurst);
                if(packet==null) continue;
                sentAny=true;
                budget-=packet.Length+47;
                VostokNet.SendBytes(SnowLink.Channel,client.Connection,packet,DeliveryMethod.Unreliable,false);
            }
        }
    }
#else
    private static SnowLink snowLink;
    private static SnowReplica replica;
    private static uint latestGeneration,requestId,joinTarget;
    private static bool requestFull;
    private static double nextNack,nextReady,lastPacket;
    private static readonly Dictionary<uint,byte[]> logPages=new();
    private static readonly Queue<(SnowMessage Kind,uint Tick,byte[] Data)> completedPages=new();
    private static double lastDrawTime;
    private static bool adoptPending;
    private static readonly HashSet<(uint,ushort)> presented=new();
    private static readonly Queue<(uint,ushort)> presentationOrder=new();
    internal static bool LiveSnow => clientFieldSynced && replica?.Loaded==true && clientReplicaField==SnowRuntime.Field;
    internal static SnowField ConfirmedField => replica?.Confirmed;
    internal static bool ReplicaBusy => replica?.Replaying==true || replica?.Waiting==true;
    internal static uint VerifiedTick => replica?.Waiting==true && replica.Tick>=SnowJournal.Interval ? replica.Tick-SnowJournal.Interval : replica?.Tick ?? 0;
    internal static string Progress => $"gen={latestGeneration} part={snapshotParts}/{snapshotTotal} pending={logPages.Count+completedPages.Count} waiting={replica?.Waiting} drift={replica?.Difference} draws={DrawSamples} rxToDrawP95={DrawP95():F3} error={recovery}";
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
        nextReady=nextNack=lastPacket=0; requestId=0;
    }
    private static void SendControl(WireWriter packet) =>
        VostokNet.SendBytes(SnowLink.Channel,packet.Span,DeliveryMethod.Unreliable,false);

    private static void ReceiveSnow(ReadOnlySpan<byte> payload)
    {
        if(!hybridEnabled || !Ready || !WeatherService.Active || SnowRuntime.ReplicaTarget is not { } field) return;
        var r=new WireReader(payload);
        var kind=(SnowMessage)r.U8(); uint epoch=r.U32(),gen=r.U32(),tick=r.U32(),id=r.U32();
        if(r.Failed || epoch!=WeatherService.Epoch || gen==0 || kind is not
           (SnowMessage.Hot or SnowMessage.Log or SnowMessage.Snapshot or SnowMessage.Fix or SnowMessage.Leaves)) return;
        if(snowLink==null || snowLink.Generation!=gen || clientReplicaField!=field)
        {
            if(latestGeneration!=0 && unchecked((int)(gen-latestGeneration))<=0) return;
            ClearReplica();
            latestGeneration=gen; requestFull=false;
            snapshotParts=snapshotTotal=0;
            snowLink=new SnowLink(epoch,gen);
            clientReplicaField=field=SnowRuntime.BeginReplica();
            clientFieldHash=field.Topology.LayoutHash; clientFieldGen=gen;
            replica=new SnowReplica(field);
        }
        lastPacket=Timing.TotalTime;
        ReceivedBytes+=payload.Length+47;
        if(kind==SnowMessage.Hot)
        {
            if(r.Remaining%8!=0 || (replica.Loaded && tick<replica.Tick)) return;
            var tile=new Vec2(unchecked((short)id)*256,unchecked((short)(id>>16))*256);
            while(!r.End)
            {
                var cmd=SnowImpulse.ReadNear(ref r,tile,(byte)(tick%SnowJournal.Interval));
                if(r.Failed || cmd.Frame!=tick%SnowJournal.Interval) return;
                if(!presented.Add((tick,cmd.Index))) continue;
                presentationOrder.Enqueue((tick,cmd.Index));
                if(presentationOrder.Count>8192) presented.Remove(presentationOrder.Dequeue());
                if(firstStamp==0) firstStamp=System.Diagnostics.Stopwatch.GetTimestamp();
                // A HOT preview is presentation, not an input to the first
                // full baseline. Never derive a correction against empty
                // staging heights (it would survive Adopt as a false rut).
                if (clientFieldSynced) { field.Present(cmd,tick); FastStamps++; }
                else if (SnowRuntime.RenderReady) { SnowRuntime.Field.Present(cmd,tick); FastStamps++; }
            }
            return;
        }
        try
        {
            if(kind==SnowMessage.Snapshot)
            {
                var probe=r;
                uint first=probe.U32();
                snapshotParts=Math.Max(snapshotParts,(int)(id-first+1));
                snapshotTotal=(int)(probe.U32()+SnowLink.Chunk-1)/SnowLink.Chunk;
            }
            byte[] data=snowLink.Receive(kind,tick,id,ref r);
            SendControl(snowLink.Header(SnowMessage.Ack,tick,id));
            if(data==null) return;
            if(completedPages.Count>=1024) throw new InvalidDataException("Snow receive backlog");
            completedPages.Enqueue((kind,tick,data));
        }
        catch(Exception e) when(e is InvalidDataException or ArgumentException or IOException or InvalidOperationException)
        {
            recovery=e.Message;
            ModLog.Once("Snow fragment recovery: "+e.Message);
            RestartSnow(true);
        }
    }

    // Only the historical field is advanced here. No mutation of the live
    // physics field from a render callback. Stop after one 12-tick span.
    internal static void EndSnowDraw()
    {
        lastDrawTime=Timing.TotalTime;
        if(clientFieldSynced) ProcessBackground();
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
                        joinTarget=tick; adoptPending=true; break;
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
            ModLog.Once("Snow replica recovery: "+e.Message);
            RestartSnow(true);
        }
    }
    private static void RestartSnow(bool full=false)
    {
        requestFull=full;
        if(snowLink!=null) SendControl(snowLink.Header(SnowMessage.Reset,0,full ? 1u : 0u));
        ClearReplica(); nextProbe=0;
    }
    private static void ControlTick()
    {
        if(snowLink==null) return;
        double now=Timing.TotalTime;
        if(lastPacket==0) lastPacket=now;
        double silenceLimit=clientFieldSynced ? 10.0 : 15.0;
        if(!WeatherService.Clock.Frozen && now-lastPacket>silenceLimit) { RestartSnow(); return; }
        // Loading and minimised clients can have no drawing callbacks.
        if(!clientFieldSynced || now-lastDrawTime>.10) ProcessBackground();
        if(replica==null || !replica.Loaded || clientReplicaField!=SnowRuntime.ReplicaTarget) return;
        if(adoptPending && !replica.Replaying && !replica.Waiting && replica.Tick>=joinTarget)
        {
            // The synchronized clock already includes half the measured RTT.
            float lagSeconds = (float)Math.Clamp(WeatherService.Clock.Seconds - replica.Seconds, 0.0, .25);
            clientReplicaField.Adopt(replica.Confirmed,clientFieldSynced,replica.Tick,lagSeconds);
            adoptPending=false; clientFieldSynced=clientFieldSynced || SnowRuntime.CommitReplica(clientReplicaField);
        }
        if(clientFieldSynced && now>=nextReady)
        {
            nextReady=now+1;
            SendControl(snowLink.Header(SnowMessage.Ready,replica.Tick,(uint)(frameWait*1000)));
        }
        if(!replica.Waiting || now<nextNack) return;
        if(nextNack==0) requestId++;
        nextNack=now+Math.Max(.25,WeatherService.Clock.Latency+.10);
        // A retransmitted request has the same ID. The FIX/Leaves outbox
        // already retransmits lost fragments until acknowledged.
        var request=snowLink.Header(SnowMessage.Nack,replica.Tick,requestId);
        int[] ids=replica.NeedLeaves ? Array.Empty<int>() : replica.Needed;
        request.U8((byte)ids.Length);
        if(ids.Length==0) request.Raw(replica.Hints);
        foreach(int page in ids) request.U32((uint)page);
        SendControl(request);
    }
#endif
}
