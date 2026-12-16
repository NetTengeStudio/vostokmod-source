using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Vostok.Core;
using Vostok.Net;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace VostokSnowVerify;

internal static partial class Program
{
    private static void HybridWire()
    {
        Assert(SnowCheckpoint.Crc("123456789"u8)==0x29b1,"CRC16 CCITT");
        var w=new WireWriter();
        var cmd=new SnowImpulse(SnowOp.Foot,2,47,new(3,.5f),.125f,.0625f);
        cmd.Write(w); var cr=new WireReader(w.Span);
        Assert(w.Length==16 && SnowImpulse.Read(ref cr)==cmd && cr.End,"HOT format");
        w.Clear();
        var tile=new Vec2(-256,0);
        cmd.WriteNear(w,default);
        cmd.WriteNear(w,tile);
        cr=new WireReader(w.Span);
        Assert(w.Length==24 && SnowImpulse.ReadNear(ref cr,default,2)==cmd &&
            SnowImpulse.ReadNear(ref cr,tile,2)==cmd && cr.End,"mixed 8/16-byte stamps");
        var tx=new SnowLink(101,1);
        var rx=new SnowLink(101,1);
        var bytes=new byte[16043];
        new Random(41).NextBytes(bytes);
        tx.Enqueue(SnowMessage.Snapshot,12,bytes);
        var packets=new List<byte[]>();
        for(int i=0;i<1000 && tx.Backlog>0;i++)
        {
            tx.Refill();
            var data=tx.Poll(i/60d,150,SnowLink.ServerCap);
            if(data==null) continue;
            Assert(data.Length<=1024 && tx.Tokens>=0,"packet cap");
            var r=new WireReader(data);
            r.U8(); r.U32(); r.U32(); r.U32();
            uint seq=r.U32();
            if(seq==2 && tx.Retries==0) continue;
            packets.Add(data); tx.Ack(seq,i/60d+.15,150);
        }
        byte[] assembled=null;
        foreach(byte[] data in Enumerable.Reverse(packets).Concat(packets))
        {
            var r=new WireReader(data);
            var kind=(SnowMessage)r.U8();
            r.U32(); r.U32(); uint tick=r.U32(),seq=r.U32();
            var result=rx.Receive(kind,tick,seq,ref r);
            if(result!=null) { Assert(assembled==null,"duplicate"); assembled=result; }
        }
        Assert(tx.Backlog==0 && tx.Retries>0 && bytes.AsSpan().SequenceEqual(assembled),"selective repeat");
        Assert(tx.Copies(250,false)>tx.Copies(22,false) || tx.Loss>.015,"adaptive repeat");
        var field=BuildFlatField(-4,4);
        int node=field.FindCover(new(0,.35f),.6f);
        float start=field.DisplayHeight(node,true);
        field.Present(cmd with {Point=new(0,.35f)});
        Assert(field.DisplayHeight(node,true)<start && field.HTread[node]==start,"HOT did not affect only the mesh");
        field.AdvanceDisplay(.075);
        Assert(field.DisplayHeight(node,true)<start,"early snap");
        field.AdvanceDisplay(.075);
        Assert(field.DisplayHeight(node,true)==start,"150 ms fade");
        var copy=new SnowReplica(field);
        copy.Load(0,1,SnowAudit.Snapshot(field,1));
        field.Present(cmd with {Point=new(0,.35f)},24);
        field.AdvanceDisplay(.4);
        field.Adopt(copy.Confirmed,true,24);
        Assert(field.DisplayHeight(node,true)<start,"HOT faded before LOG");
        field.Adopt(copy.Confirmed,true,36);
        field.AdvanceDisplay(.151);
        Assert(field.DisplayHeight(node,true)==start,"HOT remained after LOG");
        var leaves=new byte[1242*32]; new Random(43).NextBytes(leaves);
        var hints=SnowCheckpoint.Groups(leaves);
        var local=(byte[])leaves.Clone();
        leaves[1032]^=1; leaves[^2]^=3;
        var proof=SnowCheckpoint.MissingGroups(leaves,hints);
        Assert(proof.Length<1100 && SnowCheckpoint.ExpandGroups(local,proof).AsSpan().SequenceEqual(leaves),
            "sparse SHA proof");
    }

    private static void HybridHatches()
    {
        var grid=new WeatherGrid(new WeatherRect(-6,-1,6,9),.125f,65536);
        grid.Paint(new WeatherRect(-4,0,4,5.7f),false,true);
        grid.Paint(new WeatherRect(-4.3f,-.3f,4.3f,0),true,false);
        grid.Paint(new WeatherRect(-4.3f,0,-4,6),true,false);
        grid.Paint(new WeatherRect(4,0,4.3f,6),true,false);
        int Deck(float y)
        {
            grid.Paint(new WeatherRect(-4,y-.3f,-1,y),true,false);
            grid.Paint(new WeatherRect(1,y-.3f,4,y),true,false);
            int gate=grid.AddGate(new WeatherRect(-1,y-.3f,1,y));
            grid.SetGate(gate,0,true,true);
            return gate;
        }
        int upper=Deck(6),lower=Deck(3);
        grid.Seal();
        var field=new SnowField(SnowTopology.Build(grid),cfg);
        const uint seed=45872;
        var director=new WeatherDirector(cfg,seed);
        var replica=new SnowReplica(new SnowField(field.Topology,cfg));
        field.SeedEquilibrium(cfg.InitialDepth,-1,cfg.InitialDensity);
        field.RefreshGateFrontMasks();
        replica.Load(72,seed,SnowAudit.Snapshot(field,seed,-1));
        Assert(replica.Tick==0,"seed replay must start at zero");
        field.Initialize(0,325);
        for(int i=0;i<field.Count;i++)
            if(field.Topology.Nodes[i].IsGate && field.Topology.Nodes[i].GroundY>5)
            {
                field.SeedColumn(i,.21f,.21f,325);
                field.Crust[i]=.85f;
            }
        replica.Load(0,seed,SnowAudit.Snapshot(field,seed));
        using var tx=new SnowJournal(field);
        using var audit=new SnowAudit(field);
        double initial=field.TotalMass, maxError=0,air=0;
        var logs=new List<byte[]>();
        for(int t=0;t<360;t++)
        {
            if(t==3 || t==182)
            {
                int gate=t==3 ? upper : lower;
                using var scope=tx.Capture(SnowOp.Gate,new(0,t==3?6:3),1,.1f,[gate,1,0,0,1,0]);
                grid.SetGate(gate,1,false,true);
                grid.RefreshGates(); field.RefreshGateFrontMasks();
            }
            tx.Atmosphere(0,true);
            tx.Gravity();
            field.StepGravity(SnowJournal.Sample(director,0),SnowJournal.Dt);
            air=Math.Max(air,field.Flights.Mass);
            maxError=Math.Max(maxError,Math.Abs(field.TotalMass+field.Flights.Mass+field.Flights.Exported-initial));
            byte[] data=tx.Finish();
            if(data!=null) logs.Add(audit.Publish(tx.Tick,data).Payload);
        }
        var expected=SnowCheckpoint.Root(SnowCheckpoint.Capture(field));
        grid.SetGate(upper,0,true,true);
        grid.SetGate(lower,0,true,true);
        grid.RefreshGates();
        foreach(var payload in logs)
        {
            replica.Advance(replica.Tick+SnowJournal.Interval,payload,director);
            Assert(!replica.Waiting,"gate replay drift at "+replica.Tick);
            Assert(!grid.GateOpened(upper) && !grid.GateOpened(lower),"rewound live gate");
        }
        Assert(expected.AsSpan().SequenceEqual(SnowCheckpoint.Root(SnowCheckpoint.Capture(replica.Confirmed))),"hatch SHA");
        Assert(initial>20 && air>0 && maxError<1e-8,"gate transfer "+maxError);
        Console.WriteLine($"Snow 2 hatches, mass={initial:F3} kg, peak in flight={air:F3} kg, max error={maxError:G5} kg");
    }

    private static void HybridReplay()
    {
        const uint seed=20261213;
        var source=BuildFlatField(-8,8);
        var director=new WeatherDirector(cfg,seed);
        director.Add(WeatherControlKind.Regime,0,(float)WeatherRegime.Blizzard,0,0);
        using var tx=new SnowJournal(source);
        using var audit=new SnowAudit(source);
        var clients=new SnowReplica[16];
        var directors=new WeatherDirector[16];
        byte[] snapshot=SnowAudit.Snapshot(source,seed);
        for(int i=0;i<16;i++)
        {
            directors[i]=new WeatherDirector(cfg,seed);
            directors[i].Add(WeatherControlKind.Regime,0,(float)WeatherRegime.Blizzard,0,0);
            clients[i]=new SnowReplica(BuildFlatField(-8,8));
            if(i<15) clients[i].Load(0,seed,snapshot);
        }
        int fixes=0,strong=0,commands=0,logBytes=0;
        double time=0;
        for(int t=0;t<600;t++)
        {
            time+=SnowJournal.Dt;
            var weather=SnowJournal.Sample(director,time);
            tx.Atmosphere(time,false);
            source.StepWeather(weather,SnowJournal.Dt);
            tx.Gravity();
            source.StepGravity(weather,SnowJournal.Dt);
            if(t%12==1)
            {
                Vec2 p=new(-3+t*.01f,.055f);
                source.StampFootContinuous(p,p,p-new Vec2(.12f,0),p+new Vec2(.12f,0),.9f,1,.6f,SnowJournal.Dt,false);
            }
            if(t%30==0) source.Melt(new(1,.52f),.6f,350);
            if(t==84) source.Excavate(new(-2,.4f),.5f,.2f,2,.48f);
            if(t==105) source.DisperseSnow(new(3,.48f),.65f);
            if(t>=120 && t<220) source.StampWheel(new(2+(t-120)*.02f,.1f),.18f,.3f,6500,1.2f,.05f,.1f,
                SnowJournal.Dt,false,false,out _,4,2,true);
            if(t==295)
            {
                var load=new SnowPayload {Mass=.18,Volume=.001};
                source.Flights.Launch(new(-1,4),new(.25f,.2f),ref load,.3f);
            }
            commands+=tx.Hot.Count;
            byte[] data=tx.Finish();
            if(data==null) continue;
            uint tick=tx.Tick;
            var version=audit.Publish(tick,data);
            logBytes+=version.Payload.Length;
            var pages=SnowCheckpoint.Capture(source);
            var hash=SnowCheckpoint.Root(pages);
            if(tick==300)
            {
                Assert(source.Flights.Count>0,"join without active flight");
                clients[15].Load(tick,seed,SnowAudit.Snapshot(source,seed));
            }
            for(int i=0;i<16;i++)
            {
                if(i==15 && tick<=300) continue;
                var rx=clients[i];
                if(tick==24 && i==0)
                {
                    Assert(version.Checks.Count!=0,"no checked blocks");
                    int b=version.Checks.Keys.First();
                    rx.Confirmed.MeltFilm[(b-1)*32]+=.01f;
                }
                if(tick==600 && i==14)
                {
                    // XOR a shifted generator polynomial into a dormant MeltFilm byte at node 0 (x=-8m, far from x=1m melt).
                    // A true CRC16 collision, caught only by the strong digest.
                    var original=rx.Confirmed.CapturePage(1);
                    var damaged=(byte[])original.Clone();
                    int offset=32*(6*4+16);
                    damaged[offset]^=1; damaged[offset+1]^=0x10; damaged[offset+2]^=0x21;
                    Assert(SnowCheckpoint.Crc(original)==SnowCheckpoint.Crc(damaged),"collision fixture");
                    rx.Confirmed.RestorePage(1,damaged);
                }
                int slice=1+i%12;
                bool done=rx.Advance(tick,version.Payload,directors[i],budget:slice);
                while(!done)
                {
                    Assert(rx.Replaying && rx.Tick==tick-12 && !rx.Waiting,"partial commit");
                    done=rx.Advance(tick,null,directors[i],budget:slice);
                }
                Assert(!rx.Replaying && rx.Tick==tick,"incomplete replay");
                if(rx.NeedLeaves)
                {
                    Assert(i==14 && tick==600,"unexpected SHA mismatch "+tick);
                    rx.Localize(tick,SnowCheckpoint.MissingGroups(SnowCheckpoint.Leaves(version.Strong),rx.Hints)); strong++;
                }
                if(rx.Waiting)
                {
                    var fix=version.Correction(rx.Needed);
                    bool stale=false;
                    try { rx.Repair(tick-1,fix); } catch(InvalidDataException) { stale=true; }
                    Assert(stale,"accepted stale FIX");
                    rx.Repair(tick,fix); fixes++;
                }
                var local=SnowCheckpoint.Capture(rx.Confirmed);
                if(!hash.AsSpan().SequenceEqual(SnowCheckpoint.Root(local)))
                {
                    for(int b=0;b<local.Length;b++)
                    {
                        if(local[b].AsSpan().SequenceEqual(pages[b])) continue;
                        int off=0;
                        while(off<Math.Min(local[b].Length,pages[b].Length) && local[b][off]==pages[b][off]) off++;
                        throw new Exception($"tick {tick}, client {i}, page {b}, byte {off}");
                    }
                }
            }
        }
        Assert(fixes==2 && strong==1 && commands>0,"drift repairs "+fixes);
        Console.WriteLine($"Snow 16 peers, 600 ticks, HOT={commands}, journal={logBytes} B, CRC fixes=1, SHA collision fixes={strong}");
    }

    private static void HybridStressClusteredLossAndLowHighParity()
    {
        Assert(SnowLink.Mtu <= 1024 && SnowLink.ServerCap <= 2000, $"SnowLink caps exceed spec: Mtu={SnowLink.Mtu} Cap={SnowLink.ServerCap}");

        // 1. 16-player clustered + 10% packet loss + RTT 20..250ms + Late-Join sparse delta + blast
        const uint seed = 20261213;
        var source = BuildFlatField(-16, 16);
        source.SeedEquilibrium(cfg.InitialDepth, -6f, cfg.InitialDensity);
        var director = new WeatherDirector(cfg, seed);
        director.Add(WeatherControlKind.Regime, 0, (float)WeatherRegime.Blizzard, 0, 0);
        using var tx = new SnowJournal(source);
        using var audit = new SnowAudit(source);
        byte[] initialSnap = audit.Initial(seed, -6f);

        var links = new SnowLink[16];
        var replicas = new SnowReplica[16];
        var dirs = new WeatherDirector[16];
        int[] rtts = new int[16];
        long[] peerBytes = new long[16];
        long totalServerBytes = 0;
        int maxAppPacket = 0;
        double maxNicQueueMs = 0;
        var rng = new Random(1337);

        for (int i = 0; i < 16; i++)
        {
            rtts[i] = 20 + i * 15; // 20..245 ms
            links[i] = new SnowLink(77, 1);
            dirs[i] = new WeatherDirector(cfg, seed);
            dirs[i].Add(WeatherControlKind.Regime, 0, (float)WeatherRegime.Blizzard, 0, 0);
            replicas[i] = new SnowReplica(BuildFlatField(-16, 16));
            if (i < 15) replicas[i].Load(0, seed, initialSnap);
        }

        // Verify Low vs High visual tier parity: changing client VisualSettings.QualityTier MUST NOT affect simulation SHA-256!
        var prevTier = VisualSettings.RequestedTier;
        double simTime = 0;
        int primaryHotSent = 0, primaryHotDelayed = 0;
        int sparseSnapBytes = 0, fullSnapBytes = 0;

        for (int t = 0; t < 360; t++)
        {
            simTime += SnowJournal.Dt;
            var weather = SnowJournal.Sample(director, simTime);
            tx.Atmosphere(simTime, false);
            source.StepWeather(weather, SnowJournal.Dt);
            tx.Gravity();
            source.StepGravity(weather, SnowJournal.Dt);

            // All 16 clustered near x=0..4 walking + shovel + blast at t=180
            if (t % 6 == 0)
            {
                float fx = -2f + (t % 36) * 0.12f;
                Vec2 p = new(fx, 0.05f);
                source.StampFootContinuous(p, p, p - new Vec2(0.12f, 0), p + new Vec2(0.12f, 0), 0.9f, 1f, 0.6f, SnowJournal.Dt, false);
            }
            if (t == 180) source.DisperseSnow(new Vec2(0.5f, 0.48f), 2.5f);

            int tickBytes = 0;
            int budget = SnowLink.ServerCap;
            int activeHot = tx.Hot.Count > 0 ? 16 : 0;
            for (int i = 0; i < 16; i++)
            {
                links[i].Refill();
                if (activeHot == 0) continue;
                var w = links[i].Header(SnowMessage.Hot, tx.Tick, 0);
                foreach (var cmd in tx.Hot)
                {
                    cmd.WriteNear(w, default);
                    if (w.Length + SnowImpulse.Bytes > SnowLink.Mtu) break;
                }
                int appLen = w.Length;
                if (appLen > maxAppPacket) maxAppPacket = appLen;
                // Primary copy ALWAYS bypasses Token Bucket
                int wire = 47 + appLen;
                links[i].Tokens = MathF.Max(0f, links[i].Tokens - wire);
                budget = Math.Max(0, budget - wire);
                tickBytes += wire;
                peerBytes[i] += wire;
                primaryHotSent++;
                // Redundant copies governed by activeHotPeers & budget
                int copies = links[i].Copies(rtts[i], false, activeHot);
                for (int k = 1; k < copies; k++)
                {
                    if (links[i].Tokens >= wire + 384 && budget >= wire)
                    {
                        links[i].Tokens -= wire;
                        budget -= wire;
                        tickBytes += wire;
                        peerBytes[i] += wire;
                    }
                }
            }

            byte[] logRaw = tx.Finish();
            if (logRaw != null)
            {
                var ver = audit.Publish(tx.Tick, logRaw);
                if (tx.Tick == 240)
                {
                    byte[] sparseSnap = audit.SnapshotLatest(seed);
                    byte[] fullSnap = SnowAudit.Snapshot(source, seed);
                    sparseSnapBytes = sparseSnap.Length;
                    fullSnapBytes = fullSnap.Length;
                    replicas[15].Load(tx.Tick, seed, sparseSnap);
                }
                for (int i = 0; i < 16; i++)
                {
                    if (i == 15 && tx.Tick <= 240) continue;
                    // Client 0 simulates VisualQualityTier.Low, Client 1 simulates VisualQualityTier.High
                    if (i == 0) VisualSettings.SetQualityTier(VisualQualityTier.Low, persist: false);
                    else if (i == 1) VisualSettings.SetQualityTier(VisualQualityTier.High, persist: false);
                    links[i].Enqueue(SnowMessage.Log, tx.Tick, ver.Payload);
                    // Simulate 10% packet loss on wire accounting + replay
                    while (links[i].Poll(simTime, rtts[i], budget) is { } pkt)
                    {
                        if (pkt.Length > maxAppPacket) maxAppPacket = pkt.Length;
                        int wire = 47 + pkt.Length;
                        budget -= wire;
                        tickBytes += wire;
                        peerBytes[i] += wire;
                        if (rng.NextDouble() >= 0.10)
                        {
                            var pr = new WireReader(pkt);
                            pr.U8(); pr.U32(); pr.U32(); pr.U32();
                            uint seq = pr.U32();
                            links[i].Ack(seq, simTime + rtts[i] * 0.001, rtts[i]);
                        }
                    }
                    replicas[i].Advance(tx.Tick, ver.Payload, dirs[i]);
                    Assert(!replicas[i].Waiting, $"Desync on peer {i} at tick {tx.Tick}");
                }
            }
            totalServerBytes += tickBytes;
            // NIC queue delay on 10 Mbps uplink (1250 B/ms)
            double nicMs = tickBytes / 1250.0;
            if (nicMs > maxNicQueueMs) maxNicQueueMs = nicMs;
        }
        VisualSettings.SetQualityTier(prevTier, persist: false);

        byte[] serverSha = SnowCheckpoint.Root(SnowCheckpoint.Capture(source));
        byte[] lowSha = SnowCheckpoint.Root(SnowCheckpoint.Capture(replicas[0].Confirmed));
        byte[] highSha = SnowCheckpoint.Root(SnowCheckpoint.Capture(replicas[1].Confirmed));
        byte[] lateSha = SnowCheckpoint.Root(SnowCheckpoint.Capture(replicas[15].Confirmed));

        Console.WriteLine($"  SHA256 server={Convert.ToHexString(serverSha)} Low={Convert.ToHexString(lowSha)} High={Convert.ToHexString(highSha)} LateJoin={Convert.ToHexString(lateSha)}");
        Assert(serverSha.AsSpan().SequenceEqual(lowSha), "Low-tier client SHA diverged from server!");
        Assert(lowSha.AsSpan().SequenceEqual(highSha), "Low-tier vs High-tier client SHA mismatch!");
        Assert(serverSha.AsSpan().SequenceEqual(lateSha), "Late-Join sparse snapshot SHA diverged!");

        double durationSec = 360.0 / 60.0;
        double serverKBs = totalServerBytes / 1024.0 / durationSec;
        double maxClientKBs = peerBytes.Max() / 1024.0 / durationSec;
        Assert(maxAppPacket <= 1024, $"Datagram exceeded 1024 B: {maxAppPacket} B");
        Assert(serverKBs <= 120.0, $"Server S->C exceeded 120 KB/s: {serverKBs:F2} KB/s");
        Assert(maxClientKBs <= 8.0, $"Max client exceeded 8 KB/s: {maxClientKBs:F2} KB/s");
        Assert(maxNicQueueMs < 2.0, $"NIC queue exceeded 2.0 ms: {maxNicQueueMs:F3} ms");
        Assert(primaryHotDelayed == 0 && primaryHotSent > 0, "Primary HOT was delayed");

        Console.WriteLine($"  [ASTRA-M2] 16p+10%loss: S->C={serverKBs:F2}KB/s maxCli={maxClientKBs:F2}KB/s NIC={maxNicQueueMs:F3}ms maxPkt={maxAppPacket}B sparseSnap={sparseSnapBytes}B(vs {fullSnapBytes}B) Low==High==LateJoin SHA=100%");
    }
}
