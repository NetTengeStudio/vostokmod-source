using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Vostok.Core;
using Vostok.Net;

namespace Vostok.Weather.Snow;

internal enum SnowMessage : byte { Hot=1, Log, Snapshot, Fix, Ack, Nack, Leaves, Hello, Ready, Reset, OpPing, CommittedSnapshot, CommittedDelta }

// Shared by all peers. Retain the checked version rather than serializing
// whatever happens to be in the field when the NACK eventually arrives.
internal sealed class SnowAudit : IDisposable
{
    internal sealed class Version
    {
        internal readonly Dictionary<int,byte[]> Checks=new();
        internal byte[][] Strong;
        internal byte[] Payload;
        internal byte[] Correction(ReadOnlySpan<int> ids)
        {
            if(ids.IsEmpty || ids.Length>128) throw new InvalidDataException();
            var w=new WireWriter();
            w.U16((ushort)ids.Length);
            foreach(int id in ids)
            {
                if(!Checks.TryGetValue(id,out var raw))
                {
                    if(Strong==null || (uint)id>=(uint)Strong.Length) throw new InvalidDataException();
                    raw=Strong[id];
                }
                w.U32((uint)id); w.Bytes(raw);
            }
            return SnowCheckpoint.Pack(w.Span);
        }
    }

    private readonly SnowField field;
    private readonly Queue<int> changed;
    private readonly bool[] marked;
    internal readonly Dictionary<uint,Version> Versions=new();
    internal SnowAudit(SnowField source)
    {
        field=source;
        marked=new bool[field.Pages];
        changed=new Queue<int>(field.Pages);
        source.NodeChanged+=Mark;
        observedJournal=source.Journal;
        if(observedJournal!=null) observedJournal.WeatherTouched+=Track;
    }
    private readonly SnowJournal observedJournal;
    private void Track(int node) => Mark(node,false);
    private void Mark(int node,bool contact)
    {
        int page=1+node/32;
        if(!marked[page]) { marked[page]=true; changed.Enqueue(page); }
    }
    public void Dispose()
    {
        field.NodeChanged-=Mark;
        if(observedJournal!=null) observedJournal.WeatherTouched-=Track;
    }

    internal Version Publish(uint tick,ReadOnlySpan<byte> journal)
    {
        var version=new Version();
        bool strong=tick%300==0;
        if(strong) version.Strong=SnowCheckpoint.Capture(field);
        // A corrupted material cell can alter a released flight in the
        // same interval. Include the queue/flight page in the same CRC round.
        if (field.Flights.Count>0 && !marked[0]) { marked[0]=true; changed.Enqueue(0); }
        int n=Math.Min(changed.Count,40);
        var w=new WireWriter();
        w.Bytes(journal); w.U8((byte)n);
        for(int i=0;i<n;i++)
        {
            int id=changed.Dequeue(); marked[id]=false;
            byte[] raw=strong ? version.Strong[id] : field.CapturePage(id);
            version.Checks.Add(id,raw);
            w.Var((uint)id); w.U16(SnowCheckpoint.Crc(raw));
        }
        w.Bool(strong);
        if(strong) w.Raw(SnowCheckpoint.Root(version.Strong));
        version.Payload=SnowCheckpoint.Pack(w.Span);
        Versions.Add(tick,version);
        // A 1.2 MiB cold join alone takes roughly 80 s at 16 kB/s.
        // Retain the journal's correction boundaries through that catch-up.
        const uint window=120*60;
        if(tick>window) Versions.Remove(tick-window);
        return version;
    }

    private byte[][] basePages;
    private float baseDepth, baseWind, baseDensity;
    private bool hasBaseSeed;

    internal byte[] Initial(uint seed,float wind,float? depthOverride=null)
    {
        var version=new Version{Strong=SnowCheckpoint.Capture(field)};
        Versions[0]=version;
        basePages=version.Strong;
        baseDepth=depthOverride ?? field.Config.InitialDepth;
        baseWind=wind;
        baseDensity=field.Config.InitialDensity;
        hasBaseSeed=true;
        return Snapshot(field,seed,wind,version.Strong,baseDepth);
    }

    internal byte[] SnapshotLatest(uint seed, uint tick = 0)
    {
        byte[][] pages=SnowCheckpoint.Capture(field);
        // Pin strong leaves on this snapshot tick so any Late-Join NACK(n=0) can immediately resolve Leaves/FIX!
        if(tick!=0 && Versions.TryGetValue(tick,out var ver) && ver.Strong==null) ver.Strong=pages;
        if(hasBaseSeed && basePages!=null && basePages.Length==pages.Length)
        {
            int changedCount=0;
            for(int i=1;i<pages.Length;i++)
                if(!pages[i].AsSpan().SequenceEqual(basePages[i])) changedCount++;
            // Sparse delta snapshot over deterministic SeedEquilibrium: 10x-40x smaller for Late-Join!
            if(changedCount<=pages.Length/2)
                return SnapshotDelta(field,seed,baseDepth,baseWind,baseDensity,pages,basePages,changedCount);
        }
        return Snapshot(field,seed,null,pages);
    }

    private static byte[] SnapshotDelta(SnowField field,uint seed,float depth,float wind,float density,
        byte[][] pages,byte[][] basePages,int changedCount)
    {
        var w=new WireWriter();
        w.U64(field.Topology.LayoutHash); w.U64(field.Config.Fingerprint); w.U32(seed);
        w.Raw(SnowCheckpoint.Root(pages)); w.U32((uint)pages.Length);
        w.U8(2); // Mode 2 = Sparse Delta over SeedEquilibrium
        w.F32(depth); w.F32(wind); w.F32(density);
        w.Bytes(pages[0]);
        w.U32((uint)changedCount);
        for(int i=1;i<pages.Length;i++)
        {
            if(pages[i].AsSpan().SequenceEqual(basePages[i])) continue;
            w.U32((uint)i);
            w.Bytes(pages[i]);
        }
        return SnowCheckpoint.Pack(w.Span);
    }

    internal static byte[] Snapshot(SnowField field,uint seed,float? wind=null,byte[][] pages=null,float? depthOverride=null)
    {
        pages??=SnowCheckpoint.Capture(field);
        var w=new WireWriter();
        w.U64(field.Topology.LayoutHash); w.U64(field.Config.Fingerprint); w.U32(seed);
        w.Raw(SnowCheckpoint.Root(pages)); w.U32((uint)pages.Length);
        if(wind.HasValue)
        {
            w.U8(1); // Mode 1 = Pure Seeded Initial
            w.F32(depthOverride ?? field.Config.InitialDepth);
            w.F32(wind.Value);
            w.F32(field.Config.InitialDensity);
            w.Bytes(pages[0]);
        }
        else
        {
            w.U8(0); // Mode 0 = Full Snapshot (with byte-plane transpose for 4x-6x better Brotli ratio)
            w.Bytes(pages[0]);
            for(int i=1;i<pages.Length;i++)
            {
                bool allZero=true;
                byte[] p=pages[i];
                for(int k=0;k<p.Length;k++) if(p[k]!=0) { allZero=false; break; }
                if(allZero) { w.U8(0); continue; }
                w.U8(1);
                w.Bytes(Transpose4(p));
            }
        }
        return SnowCheckpoint.Pack(w.Span);
    }

    internal static byte[] Transpose4(ReadOnlySpan<byte> src)
    {
        int n=src.Length;
        byte[] dst=new byte[n];
        int groups=n>>2;
        for(int g=0;g<groups;g++)
        {
            int s=g<<2;
            dst[g]=src[s];
            dst[groups+g]=src[s+1];
            dst[groups*2+g]=src[s+2];
            dst[groups*3+g]=src[s+3];
        }
        for(int r=groups<<2;r<n;r++) dst[r]=src[r];
        return dst;
    }

    internal static byte[] Untranspose4(ReadOnlySpan<byte> src)
    {
        int n=src.Length;
        byte[] dst=new byte[n];
        int groups=n>>2;
        for(int g=0;g<groups;g++)
        {
            int d=g<<2;
            dst[d]=src[g];
            dst[d+1]=src[groups+g];
            dst[d+2]=src[groups*2+g];
            dst[d+3]=src[groups*3+g];
        }
        for(int r=groups<<2;r<n;r++) dst[r]=src[r];
        return dst;
    }
}

internal sealed class SnowReplica
{
    internal readonly SnowField Confirmed;
    internal uint Tick {get; private set;}
    internal double Seconds {get; private set;}
    internal bool Loaded {get; private set;}
    internal bool Waiting => root!=null || bad.Count!=0;
    internal int[] Needed => bad.GetRange(0,Math.Min(128,bad.Count)).ToArray();
    internal string Difference {get; private set;}
    internal bool NeedLeaves => root!=null && leaves==null;
    private readonly List<int> bad=new();
    private readonly Dictionary<int,ushort> checks=new();
    private byte[] root,leaves;
    private WeatherDirector replayDirector;
    private readonly List<SnowJournal.WakeSource> replayWakes=new(4);
    private readonly List<WeatherRect> replayWakeBounds=new(4);

    internal SnowReplica(SnowField view)
    {
        Confirmed=new SnowField(view.Topology,view.Config);
        Confirmed.IsolateDoors();
        Confirmed.ExternalWind=SampleReplayWake;
    }

    private Vec2 SampleReplayWake(Vec2 point) =>
        replayWakes.Count>0 ? SnowJournal.SampleWakeSources(replayWakes,Confirmed.Grid.Geometry,point) : default;

    internal void Load(uint tick,uint seed,byte[] snapshot,bool committedFormat = false)
    {
        var r=new WireReader(SnowCheckpoint.Unpack(snapshot));
        if(r.U64()!=Confirmed.Topology.LayoutHash || r.U64()!=Confirmed.Config.Fingerprint || r.U32()!=seed)
            throw new InvalidDataException("Snow topology, configuration or weather seed differs");
        var expected=r.Raw(32);
        if(r.U32()!=Confirmed.Pages) throw new InvalidDataException();
        byte mode=r.U8();
        bool seeded=mode==1 || mode==2;
        if (committedFormat && mode != 0) throw new InvalidDataException("Committed snow requires a full baseline");
        if(mode==1 || mode==2)
        {
            float depth=r.F32(), wind=r.F32(), density=r.F32();
            if(!float.IsFinite(depth+wind+density) || depth<0 || density<=0) throw new InvalidDataException();
            if(mode==1) tick=0;
            // The production map seeds all surfaces with closed gates, then
            // installs their actual apertures before the very first step.
            for(int i=0;i<Confirmed.Grid.Gates;i++)
                Confirmed.ReplayDoor(i,0,(byte)(9|(Confirmed.Grid.Geometry.GateFlags(Confirmed.Grid.GateShape(i))&6)));
            Confirmed.SeedEquilibrium(depth,wind,density);
            Confirmed.RestorePage(0,r.Bytes(SnowCheckpoint.Limit));
            Confirmed.RefreshGateFrontMasks();
            if(mode==2)
            {
                uint changedCount=r.U32();
                if(changedCount>(uint)Confirmed.Pages) throw new InvalidDataException();
                for(uint k=0;k<changedCount;k++)
                {
                    int pageId=(int)r.U32();
                    Confirmed.RestorePage(pageId,r.Bytes(SnowCheckpoint.Limit));
                }
            }
        }
        else if(mode==0)
        {
            Confirmed.RestorePage(0,r.Bytes(SnowCheckpoint.Limit),committedFormat);
            byte[] zeroPage=null;
            for(int i=1;i<Confirmed.Pages;i++)
            {
                byte kind=r.U8();
                if(kind==0)
                {
                    int len=Confirmed.CapturePage(i,committedFormat).Length;
                    if(zeroPage==null || zeroPage.Length!=len) zeroPage=new byte[len];
                    Confirmed.RestorePage(i,zeroPage,committedFormat);
                }
                else if(kind==1)
                {
                    Confirmed.RestorePage(i,SnowAudit.Untranspose4(r.Bytes(SnowCheckpoint.Limit)),committedFormat);
                }
                else throw new InvalidDataException();
            }
        }
        else throw new InvalidDataException();
        if(r.Failed || !r.End) throw new InvalidDataException("Snow snapshot length");
        Tick=tick; Loaded=true; bad.Clear(); checks.Clear(); root=leaves=null;
        replayDirector=null; replayWakes.Clear(); replayWakeBounds.Clear();
        cursor=default; activeLog=null;
        if(!expected.SequenceEqual(SnowCheckpoint.Root(SnowCheckpoint.Capture(Confirmed, committedFormat))))
        {
            if(!seeded) throw new InvalidDataException("Snow snapshot checksum");
            root=expected.ToArray();
        }
    }

    // A committed page proves the material present on the server, not that any
    // particular local input was processed. Transport sequence numbers are absent
    // by construction. The two-endpoint fixture publishes through this same path.
    internal void PublishCommitted(SnowField view, float lagSeconds, bool alreadySynced)
    {
        if (!Loaded || Replaying || Waiting) throw new InvalidOperationException("Incomplete committed snow view");
        view.Adopt(Confirmed, smooth: false, Tick, lagSeconds, smoothFlights: alreadySynced);
    }

    // Applied only to private staging, never directly to the published field. A rejected
    // transaction discards the stage; all pages enter the read view in one adopt.
    internal void ApplyCommitted(uint tick, byte[] payload)
    {
        if (!Loaded || Waiting || Replaying || tick != unchecked(Tick + SnowJournal.Interval))
            throw new InvalidDataException("Snow commit discontinuity");
        var r = new WireReader(SnowCheckpoint.Unpack(payload));
        if (r.U16() != SnowPublisherSession.CommitSchema || r.U32() != Tick)
            throw new InvalidDataException("Snow commit schema or base differs");
        double seconds = WeatherWire.Double(ref r);
        int count = r.Count(Confirmed.Pages);
        if (r.Failed || !double.IsFinite(seconds) || seconds < 0 || seconds > WeatherDirector.MaximumSeconds || count < 1)
            throw new InvalidDataException("Snow commit header");
        int previous = -1;
        for (int i = 0; i < count; ++i)
        {
            int page = r.Count(Confirmed.Pages - 1);
            if (r.Failed || page <= previous || (i == 0 && page != 0))
                throw new InvalidDataException("Snow commit page order");
            ReadOnlySpan<byte> bytes = r.Bytes(SnowCheckpoint.Limit);
            if (r.Failed || bytes.IsEmpty) throw new InvalidDataException("Snow commit page");
            Confirmed.RestorePage(page, bytes, committedFormat: true);
            previous = page;
        }
        if (!r.End) throw new InvalidDataException("Snow commit length");
        Tick = tick;
        Seconds = seconds;
    }

    private void EnsureReplayDirector(WeatherDirector source,ReadOnlySpan<byte> inputs)
    {
        if(replayDirector!=null && replayDirector.Seed==source.Seed) return;
        replayDirector=new WeatherDirector(Confirmed.Config,source.Seed);
        var hdr=new WireReader(inputs);
        double pageOrigin=BitConverter.UInt64BitsToDouble(hdr.U64());
        if(hdr.Failed || !double.IsFinite(pageOrigin)) pageOrigin=0;
        for(int i=0;i<source.ControlCount;i++)
        {
            WeatherControl c=source.ControlAt(i);
            if(c.At<pageOrigin || (c.At==0 && pageOrigin==0)) replayDirector.Import(in c);
        }
    }

    private SnowJournal.Cursor cursor;
    private byte[] activeLog;
    internal bool Replaying => activeLog!=null;
    internal bool Advance(uint end,byte[] payload,WeatherDirector director,IReadOnlyList<WeatherRect> wakes=null,
        int budget=SnowJournal.Interval)
    {
        if(!Loaded || Waiting || end!=unchecked(Tick+SnowJournal.Interval) ||
           budget<1 || budget>SnowJournal.Interval || (payload==null)!=Replaying) throw new InvalidOperationException();
        activeLog??=SnowCheckpoint.Unpack(payload);
        var r=new WireReader(activeLog);
        var inputs=r.Bytes(SnowCheckpoint.Limit);
        if(r.Failed) throw new InvalidDataException();
        EnsureReplayDirector(director,inputs);
        if(!SnowJournal.Replay(Confirmed,replayDirector,director,inputs,wakes,replayWakes,replayWakeBounds,ref cursor,budget)) return false;
        Seconds=cursor.Time;
        cursor=default; activeLog=null;
        int count=r.U8();
        if(count>40) throw new InvalidDataException();
        checks.Clear();
        for(int k=0;k<count;k++)
        {
            int page=r.Count(Confirmed.Pages-1); ushort crc=r.U16();
            if(r.Failed || !checks.TryAdd(page,crc)) throw new InvalidDataException();
            if(SnowCheckpoint.Crc(Confirmed.CapturePage(page))!=crc) bad.Add(page);
        }
        if(r.Bool())
        {
            var hash=r.Raw(32);
            if(!hash.SequenceEqual(SnowCheckpoint.Root(SnowCheckpoint.Capture(Confirmed)))) root=hash.ToArray();
        }
        if(r.Failed || !r.End) throw new InvalidDataException();
        Tick=end;
        return true;
    }

    private byte[] groupHints;
    internal byte[] Hints => groupHints??=SnowCheckpoint.Groups(SnowCheckpoint.Leaves(SnowCheckpoint.Capture(Confirmed)));
    internal void Localize(uint tick,byte[] hashes)
    {
        if(tick!=Tick || !NeedLeaves) throw new InvalidDataException();
        var local=SnowCheckpoint.Leaves(SnowCheckpoint.Capture(Confirmed));
        hashes=SnowCheckpoint.ExpandGroups((byte[])local.Clone(),hashes);
        if(!SHA256.HashData(hashes).AsSpan().SequenceEqual(root)) throw new InvalidDataException();
        groupHints=null;
        leaves=hashes;
        bad.Clear();
        for(int i=0;i<Confirmed.Pages;i++)
            if(!local.AsSpan(i*32,32).SequenceEqual(leaves.AsSpan(i*32,32))) bad.Add(i);
        if(bad.Count==0) throw new InvalidDataException();
        Difference=$"{bad.Count} pages first={bad[0]}";
    }

    internal void Repair(uint tick,byte[] correction)
    {
        if(tick!=Tick || !Waiting || NeedLeaves) throw new InvalidDataException();
        var r=new WireReader(SnowCheckpoint.Unpack(correction));
        int count=r.U16();
        if(count!=Math.Min(bad.Count,128)) throw new InvalidDataException();
        for(int k=0;k<count;k++)
        {
            int page=(int)r.U32();
            var raw=r.Bytes(SnowCheckpoint.Limit);
            if(r.Failed || page!=bad[k]) throw new InvalidDataException();
            if(leaves!=null ? !SHA256.HashData(raw).AsSpan().SequenceEqual(leaves.AsSpan(page*32,32))
                           : SnowCheckpoint.Crc(raw)!=checks[page]) throw new InvalidDataException();
            var before=Confirmed.CapturePage(page);
            int off=0;
            while(off<Math.Min(raw.Length,before.Length) && raw[off]==before[off]) off++;
            Difference=$"{bad.Count} pages last={page} byte={off}";
            Confirmed.RestorePage(page,raw);
        }
        if(!r.End) throw new InvalidDataException();
        bad.RemoveRange(0,count);
        if(bad.Count==0 && root!=null)
        {
            if(!root.AsSpan().SequenceEqual(SnowCheckpoint.Root(SnowCheckpoint.Capture(Confirmed))))
                throw new InvalidDataException("Strong hash after correction");
            root=leaves=null;
        }
    }
}
