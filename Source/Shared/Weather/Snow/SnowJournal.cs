using System;
using System.Collections.Generic;
using System.IO;
using Vostok.Core;
using Vostok.Net;

namespace Vostok.Weather.Snow;

internal enum SnowOp : byte
{
    Foot=1, Wheel, Belly, Body, Prone, Blade, Dig, Deposit, Melt, Scatter, Stain,
    Gate, Vertical, Launch, Clod, Translate, FootCarry,
    WeatherCtrl, Wake, Penetration, FootSweep, WheelSupported, BellyLoaded
}

// Exact inputs go into the checkpoint journal. A compact, idempotent stamp can
// be presented before a missing journal page has been retransmitted.
internal readonly record struct SnowImpulse(SnowOp Op, byte Frame, ushort Index, Vec2 Point, float Radius, float Depth)
{
    internal const int Bytes = 16;
    // The packet tick supplies Frame. Coordinates are relative to a 256 m
    // tile, with lossless fallback for outlying contacts and wide brushes.
    internal void WriteNear(WireWriter w,Vec2 origin)
    {
        float x=MathF.Round((Point.X-origin.X)*128), y=MathF.Round((Point.Y-origin.Y)*128);
        if(Index>255 || MathF.Abs(x)>32767 || MathF.Abs(y)>32767 || Radius>255f/64 || Depth>255f/1024)
        {
            Write(w); return;
        }
        w.U8((byte)(128|(byte)Op)); w.U8((byte)Index);
        w.U16(unchecked((ushort)(short)x)); w.U16(unchecked((ushort)(short)y));
        w.U8((byte)Math.Clamp(MathF.Round(Radius*64),1,255));
        w.U8((byte)Math.Clamp(MathF.Round(Depth*1024),1,255));
    }
    internal static SnowImpulse ReadNear(ref WireReader r,Vec2 origin,byte frame)
    {
        var peek=r;
        if((peek.U8()&128)==0) return Read(ref r);
        var op=(SnowOp)(r.U8()&127); byte id=r.U8();
        return new(op,frame,id,origin+new Vec2(unchecked((short)r.U16())/128f,unchecked((short)r.U16())/128f),
            r.U8()/64f,r.U8()/1024f);
    }
    internal void Write(WireWriter w)
    {
        w.U8((byte)Op); w.U8(Frame); w.U16(Index);
        w.F32(Point.X); w.F32(Point.Y);
        w.U16((ushort)Math.Clamp(MathF.Round(Radius*4096),1,65535));
        w.U16((ushort)Math.Clamp(MathF.Round(Depth*16384),1,65535));
    }
    internal static SnowImpulse Read(ref WireReader r) =>
        new((SnowOp)r.U8(),r.U8(),r.U16(),new(r.F32(),r.F32()),r.U16()/4096f,r.U16()/16384f);
}

internal sealed class SnowJournal : IDisposable
{
    internal readonly struct WakeSource
    {
        internal readonly Vec2 LocalPos;
        internal readonly float RadiusM, HeightM, Wake;
        internal readonly WeatherRect Bounds;
        internal WakeSource(Vec2 localPos, float radiusM, float heightM, float wake, WeatherRect bounds)
        {
            LocalPos = localPos; RadiusM = radiusM; HeightM = heightM; Wake = wake; Bounds = bounds;
        }
    }

    internal static Vec2 SampleWakeSources(List<WakeSource> sources, WeatherGeometry geometry, Vec2 point)
    {
        if (sources == null || sources.Count == 0) return default;
        float vx = 0f, vy = 0f;
        Vec2 target = new(point.X, point.Y + .06f);
        for (int i = 0; i < sources.Count; i++)
        {
            WakeSource s = sources[i];
            var off = new Microsoft.Xna.Framework.Vector2(point.X - s.LocalPos.X, point.Y - s.LocalPos.Y);
            var w = Vostok.Vehicles.Rotorcraft.RotorAirflow.Sample(off, s.RadiusM, s.HeightM, s.Wake);
            if (w.X == 0f && w.Y == 0f) continue;
            if (geometry != null && !geometry.SnowSegmentClear(new Vec2(s.LocalPos.X, s.LocalPos.Y + .12f), target))
                continue;
            vx += w.X; vy += w.Y;
        }
        return new Vec2(vx, vy);
    }

    internal const int Interval=12;
    internal const float Dt=1f/60f;
    private readonly SnowField field;
    private readonly bool runtimeOwnsContactBoundary;
    private readonly WireWriter exact=new(65536);
    internal readonly List<SnowImpulse> Hot=new(256);
    private int depth;
    private byte phase;
    private float pendingDepth;
    private uint syncedWeatherRevision;
    private float syncedPenetration;
    private bool hadActiveWakes;
    internal uint Tick { get; private set; }
    internal double TickTime { get; private set; }
    internal event Action<int> WeatherTouched;
    internal void MarkWeather(int node) => WeatherTouched?.Invoke(node);
    internal void InitWeatherRevision(uint revision) => syncedWeatherRevision = revision;
    internal void SetActualDepth(float actualDepth)
    {
        if (depth == 1 && float.IsFinite(actualDepth))
            pendingDepth = MathF.Max(0f, actualDepth);
    }
    internal SnowJournal(SnowField f, bool runtimeOwnsContactBoundary = false)
    {
        field=f;
        this.runtimeOwnsContactBoundary=runtimeOwnsContactBoundary;
        exact.U64(0);
        exact.U16(0);
        syncedPenetration=-1f;
        f.Journal=this;
        f.Flights.Journal=this;
    }
    public void Dispose()
    {
        if(field.Journal==this) field.Journal=field.Flights.Journal=null;
    }

    // One top-level command may call several other field APIs. Only record
    // the outer operation. Weather, gravity and their internal flights replay locally.
    internal readonly struct Scope : IDisposable
    {
        private readonly SnowJournal owner;
        private readonly int offset, pending;
        private readonly uint revision, air;
        private readonly SnowImpulse impulse;
        internal Scope(SnowJournal j, int start, SnowImpulse stamp)
        {
            owner=j; offset=start; impulse=stamp; pending=j.field.PendingStrips;
            revision=j.field.Revision; air=j.field.Flights.Revision;
            j.depth++;
        }
        public void Dispose()
        {
            var j=owner;
            if(j==null || --j.depth!=0 || offset<0) return;
            if(impulse.Op!=SnowOp.Gate && revision==j.field.Revision && air==j.field.Flights.Revision && pending==j.field.PendingStrips)
                j.exact.Truncate(offset);
            else if(j.pendingDepth>=0.0015f && j.Hot.Count<ushort.MaxValue)
                j.Hot.Add(impulse with { Depth=j.pendingDepth });
        }
    }

    internal Scope Suppress() => new(this,-1,default);
    internal Scope Capture(SnowOp op, Vec2 p, float radius, float drop, ReadOnlySpan<float> args,
        double a=0, double b=0)
    {
        if(depth!=0) return default;
        pendingDepth=drop;
        int offset=exact.Length;
        byte frame=(byte)(Tick%Interval);
        exact.U8((byte)(frame*3+phase)); exact.U8((byte)op);
        exact.F32(p.X); exact.F32(p.Y);
        foreach(float x in args) exact.F32(x);
        if(op is SnowOp.Dig or SnowOp.Deposit or SnowOp.Blade or SnowOp.Launch or SnowOp.Clod or SnowOp.FootCarry)
            exact.U64(BitConverter.DoubleToUInt64Bits(a));
        if(op is SnowOp.Deposit or SnowOp.Blade or SnowOp.Launch or SnowOp.Clod or SnowOp.FootCarry)
            exact.U64(BitConverter.DoubleToUInt64Bits(b));
        return new(this,offset,new(op,frame,(ushort)Hot.Count,p,radius,drop));
    }

    internal void SyncWeatherControls(WeatherDirector director)
    {
        if(director==null || depth!=0) return;
        if(director.Revision<=syncedWeatherRevision) return;
        byte frame=(byte)(Tick%Interval);
        for(int i=0;i<director.ControlCount;i++)
        {
            WeatherControl c=director.ControlAt(i);
            if(c.Revision<=syncedWeatherRevision) continue;
            exact.U8((byte)(frame*3+phase));
            exact.U8((byte)SnowOp.WeatherCtrl);
            WeatherWire.Write(exact,in c);
            syncedWeatherRevision=c.Revision;
        }
    }

    internal void SyncPenetration(float metres)
    {
        if(depth!=0 || !float.IsFinite(metres) || metres<=0f || metres==syncedPenetration) return;
        syncedPenetration=metres;
        byte frame=(byte)(Tick%Interval);
        exact.U8((byte)(frame*3+phase));
        exact.U8((byte)SnowOp.Penetration);
        exact.F32(metres);
    }

    internal void RecordWakes(ReadOnlySpan<WakeSource> wakes)
    {
        if(depth!=0) return;
        if(wakes.IsEmpty && !hadActiveWakes) return;
        hadActiveWakes=!wakes.IsEmpty;
        byte frame=(byte)(Tick%Interval);
        int count=Math.Min(16,wakes.Length);
        exact.U8((byte)(frame*3+phase));
        exact.U8((byte)SnowOp.Wake);
        exact.U8((byte)count);
        for(int i=0;i<count;i++)
        {
            ref readonly var w=ref wakes[i];
            exact.F32(w.LocalPos.X); exact.F32(w.LocalPos.Y);
            exact.F32(w.RadiusM); exact.F32(w.HeightM); exact.F32(w.Wake);
            exact.F32(w.Bounds.Left); exact.F32(w.Bounds.Bottom);
            exact.F32(w.Bounds.Right); exact.F32(w.Bounds.Top);
        }
    }

    private double origin;
    private ushort frozen;
    internal void Atmosphere(double seconds,bool paused)
    {
        int frame=(int)(Tick%Interval);
        if(frame==0) { origin=seconds; TickTime=seconds; }
        else if(!paused) TickTime+=Dt;
        if(paused) frozen|=(ushort)(1<<frame);
        phase=1;
    }
    internal void Gravity()
    {
        phase=2;
        if (!runtimeOwnsContactBoundary) field.BeginContactStep(false);
    }
    internal ReadOnlySpan<byte> FinishView()
    {
        if (!runtimeOwnsContactBoundary) field.CommitContactStep();
        Hot.Clear();
        phase=0;
        if(++Tick%Interval!=0) return default;
        exact.PatchU64(0,BitConverter.DoubleToUInt64Bits(origin));
        exact.PatchU16(8,frozen);
        var packet=exact.Span;
        exact.Truncate(10);
        frozen=0;
        return packet;
    }

    internal byte[] Finish()
    {
        var packet=FinishView();
        return packet.IsEmpty ? null : packet.ToArray();
    }

    // Tick-indexed, seed-driven evaluation. Quantize atmospheric inputs only.
    // The full-resolution FVM and contact solver retain their original precision.
    internal static WeatherState Sample(WeatherDirector director,double seconds)
    {
        WeatherState state=director.Evaluate(seconds);
        static float Q(float x) => MathF.Round(x*65536f)/65536f;
        state.Wind=new(Q(state.Wind.X),Q(state.Wind.Y));
        state.Temperature=Q(state.Temperature); state.Humidity=Q(state.Humidity);
        state.Snowfall=Q(state.Snowfall); state.Drifting=Q(state.Drifting);
        return state;
    }

    internal struct Cursor { internal int Tick,Offset; internal double Time; }
    internal static bool Replay(SnowField f, WeatherDirector director, ReadOnlySpan<byte> data,
        IReadOnlyList<WeatherRect> wakes,ref Cursor cursor,int budget) =>
        Replay(f,director,null,data,wakes,null,null,ref cursor,budget);

    internal static bool Replay(SnowField f, WeatherDirector director, WeatherDirector referenceDirector, ReadOnlySpan<byte> data,
        IReadOnlyList<WeatherRect> wakes,List<WakeSource> wakeSources,List<WeatherRect> wakeBounds,ref Cursor cursor,int budget)
    {
        try { return ReplayBatch(f, director, referenceDirector, data, wakes, wakeSources, wakeBounds, ref cursor, budget); }
        finally { f.CancelContactStep(); }
    }

    private static bool ReplayBatch(SnowField f, WeatherDirector director, WeatherDirector referenceDirector, ReadOnlySpan<byte> data,
        IReadOnlyList<WeatherRect> wakes, List<WakeSource> wakeSources, List<WeatherRect> wakeBounds, ref Cursor cursor, int budget)
    {
        var r=new WireReader(data);
        double time=BitConverter.UInt64BitsToDouble(r.U64()); ushort paused=r.U16();
        if(cursor.Tick!=0)
        {
            time=cursor.Time;
            r=new WireReader(data[cursor.Offset..]);
        }
        if(!double.IsFinite(time) || time<0 || time>WeatherDirector.MaximumSeconds) throw new InvalidDataException();
        int next=r.End ? -1 : r.U8();
        int stop=Math.Min(Interval,cursor.Tick+budget);
        for(int tick=cursor.Tick;tick<stop;tick++)
        {
            bool stopped=(paused&(1<<tick))!=0;
            if(tick>0 && !stopped) time+=Dt;
            WeatherState weather=default;
            for(int stage=0;stage<3;stage++)
            {
                while(next==tick*3+stage)
                {
                    Apply(f,director,referenceDirector,wakeSources,wakeBounds,ref r);
                    if(r.Failed) throw new InvalidDataException();
                    next=r.End ? -1 : r.U8();
                }
                if(stage==0)
                {
                    weather=Sample(director,time);
                    if(!stopped)
                    {
                        IReadOnlyList<WeatherRect> activeWakes=wakeBounds!=null && wakeBounds.Count>0 ? wakeBounds : wakes;
                        f.StepWeather(weather,Dt,activeWakes);
                    }
                }
                if(stage==1)
                {
                    f.StepGravity(weather,Dt);
                    f.BeginContactStep(false);
                }
                if(stage==2) f.CommitContactStep();
            }
        }
        if(r.Failed || (next!=-1 && next<stop*3)) throw new InvalidDataException();
        cursor.Time=time; cursor.Tick=stop;
        // next was read ahead. Include that phase byte when resuming.
        cursor.Offset=data.Length-r.Remaining-(next<0 ? 0 : 1);
        if(stop<Interval) return false;
        if(next!=-1) throw new InvalidDataException();
        return true;
    }

    private static double D(ref WireReader r) => BitConverter.UInt64BitsToDouble(r.U64());
    private static Vec2 V(ref WireReader r) => new(r.F32(),r.F32());
    private static SnowPayload Payload(ref WireReader r) =>
        new(){Stain=r.F32(),Mass=D(ref r),Volume=D(ref r)};
    private static int ContactIndex(ref WireReader r, int count, bool allowMissing = false)
    {
        float value = r.F32();
        if (r.Failed || !float.IsFinite(value) || value != MathF.Truncate(value) ||
            value < (allowMissing ? -1 : 0) || value >= count) throw new InvalidDataException("Snow contact index");
        return (int)value;
    }
    private static void Apply(SnowField f,WeatherDirector director,WeatherDirector referenceDirector,
        List<WakeSource> wakeSources,List<WeatherRect> wakeBounds,ref WireReader r)
    {
        SnowOp op=(SnowOp)r.U8();
        if(op==SnowOp.WeatherCtrl)
        {
            if(!WeatherWire.Read(ref r,out WeatherControl ctrl)) throw new InvalidDataException();
            if(director!=null && ctrl.Revision>director.Revision)
            {
                if(referenceDirector!=null && ctrl.Revision>director.Revision+1)
                {
                    for(int i=0;i<referenceDirector.ControlCount;i++)
                    {
                        WeatherControl prior=referenceDirector.ControlAt(i);
                        if(prior.Revision>director.Revision && prior.Revision<ctrl.Revision)
                            director.Import(in prior);
                    }
                }
                if(ctrl.Revision==director.Revision+1) director.Import(in ctrl);
            }
            return;
        }
        if(op==SnowOp.Penetration)
        {
            float pen=r.F32();
            if(r.Failed || !float.IsFinite(pen) || pen<=0f) throw new InvalidDataException();
            if(f.Grid!=f.Topology.Grid && pen!=f.Grid.Penetration)
            {
                f.Grid.SetPenetration(pen>3f ? .6f : 6f);
                f.Grid.SetPenetration(pen);
            }
            return;
        }
        if(op==SnowOp.Wake)
        {
            int count=r.U8();
            if(count>16 || r.Failed) throw new InvalidDataException();
            wakeSources?.Clear(); wakeBounds?.Clear();
            for(int i=0;i<count;i++)
            {
                Vec2 lp=V(ref r);
                float rm=r.F32(), hm=r.F32(), wk=r.F32();
                var b=new WeatherRect(r.F32(),r.F32(),r.F32(),r.F32());
                if(r.Failed || !float.IsFinite(lp.X+lp.Y+rm+hm+wk+b.Left+b.Bottom+b.Right+b.Top))
                    throw new InvalidDataException();
                wakeSources?.Add(new WakeSource(lp,rm,hm,wk,b));
                wakeBounds?.Add(b);
            }
            return;
        }
        Vec2 p=V(ref r);
        switch(op)
        {
            case SnowOp.Foot:
                f.StampFootContinuous(p,p,V(ref r),V(ref r),r.F32(),r.F32(),r.F32(),r.F32(),false,(byte)r.F32(),r.F32()); break;
            case SnowOp.FootSweep:
            {
                Vec2 previousHeel = V(ref r), previousToe = V(ref r), heel = V(ref r), toe = V(ref r);
                float bootWidth = r.F32(), pressure = r.F32(), descent = r.F32(), slip = r.F32(), distance = r.F32(), dt = r.F32();
                int chain = ContactIndex(ref r, f.Topology.Chains.Length, allowMissing: true);
                f.StampLoadedBootSweep(previousHeel, previousToe, heel, toe, bootWidth, pressure, descent, slip, distance, dt, false, chain);
                break;
            }
            case SnowOp.WheelSupported:
            {
                int center = ContactIndex(ref r, f.Count);
                f.ReplaySupportedTyre(p, center, r.F32(), r.F32(), r.F32(), r.F32(),
                    r.F32(), r.F32(), r.F32(), r.F32(), r.F32(), r.F32(), r.F32());
                break;
            }
            case SnowOp.BellyLoaded:
            {
                int center = ContactIndex(ref r, f.Count);
                f.StampLoadedSkid(p, center, r.F32(), r.F32(), r.F32(), r.F32(), r.F32(), r.F32(), r.F32());
                break;
            }
            case SnowOp.Wheel:
                f.StampWheel(p,r.F32(),r.F32(),r.F32(),r.F32(),r.F32(),r.F32(),r.F32(),
                    r.F32()!=0,false,out _,r.F32(),r.F32(),r.F32()!=0,r.F32()); break;
            case SnowOp.Body: f.StampBody(p,r.F32(),r.F32(),r.F32(),false); break;
            case SnowOp.Belly: f.StampSkid(p,r.F32(),r.F32(),r.F32(),r.F32(),false); break;
            case SnowOp.Prone: f.StampProne(p,r.F32(),r.F32(),r.F32(),r.F32(),r.F32(),false,false); break;
            case SnowOp.Dig:
                float span=r.F32(),cut=r.F32(),y=r.F32();
                f.Excavate(p,span,cut,D(ref r),y); break;
            case SnowOp.Blade:
                int id=(int)r.F32(); Vec2 start=V(ref r),end=V(ref r);
                float depth=r.F32(),lift=r.F32(); double room=D(ref r),work=D(ref r);
                f.CutBlade(id,start,end,p,depth,lift,room,ref work,out _); break;
            case SnowOp.Deposit:
                float spread=r.F32(); int hint=(int)r.F32(); float runout=r.F32();
                var deposit=Payload(ref r); f.DepositPayload(p,spread,ref deposit,hint,runout); break;
            case SnowOp.Melt: f.Melt(p,r.F32(),r.F32()); break;
            case SnowOp.Scatter: f.DisperseSnow(p,r.F32()); break;
            case SnowOp.Stain: f.AddStain(p,r.F32(),r.F32()); break;
            case SnowOp.Translate: f.TranslateAir(p); break;
            case SnowOp.Launch:
            case SnowOp.Clod:
                var velocity=V(ref r); float width=r.F32(),spin=r.F32(),aspect=r.F32();
                var load=Payload(ref r);
                if(op==SnowOp.Clod) f.Flights.LaunchClod(p,velocity,spin,aspect,ref load,width);
                else f.Flights.Launch(p,velocity,ref load,width);
                break;
            case SnowOp.Gate:
                int gate=(int)r.F32(); float open=r.F32(),prior=r.F32();
                bool support=r.F32()!=0,horizontal=r.F32()!=0,flip=r.F32()!=0;
                if((uint)gate>=(uint)f.Grid.Gates) throw new InvalidDataException();
                f.ReplayDoor(gate,open,(byte)((support ? 1 : 0)|(horizontal ? 2 : 0)|(flip ? 4 : 0)|(open<=.10f ? 8 : 0)));
                if(!horizontal && open>prior) f.SpillThroughVerticalDoor(f.Grid.GateBounds(gate),open-prior,open,flip);
                f.Grid.RefreshGates(); f.RefreshGateFrontMasks();
                break;
            case SnowOp.Vertical:
                f.SlumpOpenVerticalDoor(f.Grid.GateBounds((int)r.F32()),r.F32(),r.F32()!=0,r.F32()); break;
            case SnowOp.FootCarry:
                {
                    Vec2 prev = V(ref r);
                    Vec2 vel = V(ref r);
                    float dtCarry = r.F32();
                    var carry = Payload(ref r);
                    f.SweepFootCarry(prev, p, vel, dtCarry, ref carry, false);
                }
                break;
            default: throw new InvalidDataException();
        }
    }
}
