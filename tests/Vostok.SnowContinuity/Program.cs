using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Vostok.Core;
using Vostok.Weather;

internal static partial class Program
{
    const int Cap=4096; const uint Seed=73; const float Dt=1f/60;
    static readonly byte[] Layers=[1,0,3];
    static readonly WeatherState Storm=new() { Snowfall=.85f, Drifting=.6f, WindSpeed=17,
        Wind=new Vec2(17,-.4f),Gustiness=.68f, Temperature=-33, Humidity=.72f, Cloud=.86f };
    static WeatherRect View(float x=0,float y=0,float w=15,float h=10)=>new(x-w,y-h,x+w,y+h);
    static void Need(bool b,string why) { if(!b)throw new InvalidOperationException(why); }
    static double Norm(double x,double y)=>Math.Sqrt(x*x+y*y);
    static int Read(SnowVolume v,WeatherRect view,SnowParticle[] buf)
    {
        int n=v.Collect(view,buf);Need(n>0&&n<=buf.Length,"empty/overflowing snow collection");return n;
    }
    static long Key(SnowParticle p) {
#if BEFORE
        return p.Slot;
#else
        return p.StableId;
#endif
    }

    // Same physical wind and final receiver, different view during Advance.
    // Old snapshots have no physical ID or W; report the projected facts only.
    static object Pair(bool shelter=false,bool varied=false)
    {
        var a=new SnowVolume(Cap,Seed);var b=new SnowVolume(Cap,Seed);
        var av=View();var bv=View(2);var pa=new SnowParticle[Cap];var pb=new SnowParticle[Cap];
        WeatherAirflow air=null;
        if(shelter)
        {
            var g=new WeatherGrid(new WeatherRect(-26,-14,26,14),.25f,90000);
            g.Paint(new WeatherRect(-2,-5,-1,4),true,false);g.Seal();
            air=new WeatherAirflow();air.Place(g,Vec2.Zero,Storm.Wind);
            for(int i=0;i<8;i++)air.Step(Storm.Wind,WeatherAirflow.StepSeconds);
        }
        var traces=new List<object>();var measured=new List<object>();
        var diagnostics=new double[3,4];var counts=new int[3];var countA=new int[3];var countB=new int[3];
        var track=new HashSet<long>();
        for(int tick=1;tick<=60;tick++)
        {
            var duringB=varied?(tick<18?View(23000,-8000,7,5):tick<41?View(-21,9,30,19):View(5,-4,9,6)):bv;
            a.Advance(Storm,Dt,Cap,av,air);b.Advance(Storm,Dt,Cap,duringB,air);
            int na=Read(a,av,pa),nb=Read(b,av,pb);
            var ai=new Dictionary<long,SnowParticle>(na);
            if(tick==1)foreach(byte layer in Layers)
                foreach(var p in pa.Take(na).Where(p=>p.Layer==layer&&p.Alpha>.1f)
                                    .OrderBy(p=>p.Relative.LengthSquared()).Take(4)) track.Add(Key(p));
            foreach(var p in pa.AsSpan(0,na))
            {
                if(p.Alpha<=.1f)continue;
                Need(ai.TryAdd(Key(p),p),"duplicate identity in view A");
                if(tick==60)countA[Array.IndexOf(Layers,p.Layer)]++;
            }
            var seen=new HashSet<long>();
            foreach(var q in pb.AsSpan(0,nb))
            {
                if(q.Alpha<=.1f)continue;
                int s=Array.IndexOf(Layers,q.Layer);long id=Key(q);
                Need(s>=0&&seen.Add(id),"duplicate identity/bad layer in view B");
                if(tick==60)countB[s]++;
                if(!ai.TryGetValue(id,out var p))continue;
                if((tick==1||tick%4==0)&&track.Contains(id))
                    traces.Add(new {tick,layer=q.Layer,key=id.ToString(CultureInfo.InvariantCulture),
                        a_projected_m=new[]{p.Position.X,p.Position.Y},b_projected_m=new[]{q.Position.X,q.Position.Y},
#if !BEFORE
                        a_world_m=new[]{p.WorldX,p.WorldY},b_world_m=new[]{q.WorldX,q.WorldY},
                        a_v_m_s=new[]{p.WorldVx,p.WorldVy},b_v_m_s=new[]{q.WorldVx,q.WorldVy},
#endif
                    });
                if(tick!=60)continue;
                counts[s]++;
                diagnostics[s,0]=Math.Max(diagnostics[s,0],Vec2.Distance(q.Position,p.Position));
                float k=q.Layer==1?.63f:q.Layer==3?1.27f:1;
                diagnostics[s,1]=Math.Max(diagnostics[s,1],Vec2.Distance(q.ShutterVector,p.ShutterVector)/(SnowVolume.Shutter*k));
#if !BEFORE
                diagnostics[s,2]=Math.Max(diagnostics[s,2],Norm(q.WorldX-p.WorldX,q.WorldY-p.WorldY));
                diagnostics[s,3]=Math.Max(diagnostics[s,3],Norm(q.WorldVx-p.WorldVx,q.WorldVy-p.WorldVy));
#endif
            }
        }
        for(int s=0;s<3;s++)
        {
            Need(counts[s]>=20&&counts[s]>=.65*Math.Min(countA[s],countB[s]),"insufficient paired coverage");
#if !BEFORE
            Need(diagnostics[s,2]<=1e-8&&diagnostics[s,3]<=1e-8&&diagnostics[s,0]<=1e-5,
                $"camera drove physical history layer {Layers[s]}: {diagnostics[s,2]} m, {diagnostics[s,3]} m/s");
#endif
            measured.Add(new {layer=Layers[s],visible_a=countA[s],visible_b=countB[s],common=counts[s],
                a_only=countA[s]-counts[s],b_only=countB[s]-counts[s],projected_max_m=diagnostics[s,0],
                shutter_inferred_max_m_s=diagnostics[s,1],
#if !BEFORE
                physical_max_m=diagnostics[s,2],physical_max_m_s=diagnostics[s,3],
#endif
            });
        }
        return new {seed=Seed,capacity=Cap,ticks=60,dt_s=Dt,air=shelter?"local grid with wall + curl":"uniform + procedural curl",
#if BEFORE
            identity="Slot; only in identical final view; W/physical ID unavailable",
#else
            identity="StableId; image/generation included",
#endif
            view_history=varied?"A=(0,0) half=15x10; B=(23000,-8000,7x5) then (-21,9,30x19) then (5,-4,9x6)":"A=(0,0), B=(2,0), both half=15x10",collect_centre_m=0,visible_alpha_above=.1,
            layer_order_far_mid_near=measured,trajectory_samples=traces};
    }
    static void Main(string[] args)
    {
        CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
        Need(args.Length==1,"supply JSON output path");
        var data=new {experiment=Pair(),
#if !BEFORE
            spatial_wind=Pair(true),different_zoom_and_cut_history=Pair(true,true),continuous=Movement(),rebase_redraw=Rebase(),warm=Allocation()
#endif
        };
        File.WriteAllText(args[0],JsonSerializer.Serialize(data));
#if BEFORE
        Console.WriteLine("MEASURED frozen source: camera-history paired by Slot, projected samples only.");
#else
        Console.WriteLine("PASS snow: history/physical IDs, spatial wind, four quadrants, cut, zoom, rebase, repeated frame and allocations.");
#endif
    }
}
