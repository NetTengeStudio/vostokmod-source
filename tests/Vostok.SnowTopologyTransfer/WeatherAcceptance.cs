using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

internal static class WeatherAcceptance
{
    const int Capacity=6144; const float Dt=1f/60;
    static readonly WeatherState Storm=new(){Snowfall=.85f,Drifting=.8f,WindSpeed=12,Wind=new Vec2(12,-.2f),
        Gustiness=.6f,Temperature=-24,Humidity=.7f,Cloud=.8f};
    static void Check(bool ok,string s){if(!ok)throw new InvalidOperationException(s);}
    static SnowField Field(bool upper,bool room)
    {
        var g=new WeatherGrid(new WeatherRect(-24,-8,24,16),.2f,150000);
        void Deck(float y,ulong id,float left,float right)=>g.PaintConvex(
            [new(left,y-.4f),new(right,y-.4f),new(right,y),new(left,y)],snowSurfaceId:id,snowOwner:94);
        Deck(-3,411,-18,18);if(upper)Deck(3.2f,412,-8,10);
        if(room)
        {
            g.Paint(new WeatherRect(-4,-2,4,3),false,true);
            g.Paint(new WeatherRect(-4.4f,-2.4f,-4,3.4f),true,false);
            g.Paint(new WeatherRect(4,-2.4f,4.4f,3.4f),true,false);
            g.Paint(new WeatherRect(-4,-2.4f,4,-2),true,false);
            g.Paint(new WeatherRect(-4,3,4,3.4f),true,false);
        }
        g.Seal();var f=new SnowField(SnowTopology.Build(g));f.Initialize(.07f,160);
        // Prescribed optical lift on synthetic surfaces, not a meteorology claim.
        Array.Fill(f.Airborne,.88f);return f;
    }
    static bool Cabin(double x,double y)=>x> -3.8&&x<3.8&&y> -1.8&&y<2.8;
    static object Shelter()
    {
        const double ox=512,oy=-256,drawX=ox+.375,drawY=oy+.625;const uint seed=935;
        int reserve=Math.Min(768,Capacity/12);
        var control=new SnowVolume(Capacity-reserve,seed);control.SetOrigin(ox,oy);
        using var fieldParticles=new WeatherParticles(Capacity,seed);fieldParticles.SetOrigin(ox,oy);
        var field=Field(false,true);var pv=new SnowParticle[Capacity];var candidates=new SnowParticle[Capacity];
        int physicalOnly=0,apertureOnly=0,both=0,passed=0;
        var ids=new HashSet<long>();double mass=field.TotalMass;
        for(int tick=0;tick<96;tick++)
        {
            var v=new WeatherRect(-11,-9,21,11);
            fieldParticles.Step(Storm,tick<48?tick*Dt:2e6-tick,Dt,Capacity,v,field,null);control.Advance(Storm,Dt,Capacity-reserve,v,null);
            int n=fieldParticles.Collect(Storm,v,Capacity,pv,drawX,drawY);
            int m=control.Collect(v,candidates,drawX,drawY);ids.Clear();
            foreach(var p in pv.AsSpan(0,n))
            {
                if(p.Layer==2)continue;
                Check(!Cabin(p.WorldX-drawX,p.WorldY-drawY)&&!Cabin(p.Position.X,p.Position.Y),"flake inside sealed physical/projected receiver");
                Check(ids.Add(p.StableId),"duplicate accepted ID");passed++;
            }
            foreach(var p in candidates.AsSpan(0,m))
            {
                bool a=Cabin(p.WorldX-drawX,p.WorldY-drawY),b=Cabin(p.Position.X,p.Position.Y);
                if(a||b)Check(!ids.Contains(p.StableId),"blocked raw particle survived mask");
                if(a&&!b)physicalOnly++;if(b&&!a)apertureOnly++;if(a&&b)both++;
            }
        }
        Check(physicalOnly>30&&apertureOnly>30&&both>30&&passed>1000&&mass==field.TotalMass,"insufficient shelter controls / cosmetic mass mutation");
        return new {seed,steps=96,sim_origin_W_m=new[]{ox,oy},interpolated_draw_origin_W_m=new[]{drawX,drawY},
            raw_physical_only_blocked=physicalOnly,raw_aperture_only_blocked=apertureOnly,raw_both_blocked=both,visible=passed,
            unchanged_terrain_mass_kg_per_m=mass,scope="WeatherParticles vs unmasked source volume; cabin inner rectangle is an independent geometry oracle"};
    }
    static object RoofSwap()
    {
        var a=Field(true,false);var b=Field(false,false);using var bank=new WeatherParticles(Capacity,54);
        var v=new WeatherRect(-14,-4,14,9);var buffer=new SnowParticle[Capacity];
        for(int i=0;i<80;i++)bank.Step(Storm,i*Dt,Dt,Capacity,v,a,null);
        int n=bank.Collect(Storm,v,Capacity,buffer);var roof=new HashSet<long>();var lower=new HashSet<long>();
        foreach(var p in buffer.AsSpan(0,n))if(p.Layer==2){if(p.WorldY>3)roof.Add(p.StableId);else if(p.WorldY<0)lower.Add(p.StableId);}
        // Zero-dt topology change. No dynamic step, the lower co-X deck
        // survives. Deleting the upper support must not transfer its identity.
        bank.Step(Storm,615.0,0,Capacity,v,b,null);int m=bank.Collect(Storm,v,Capacity,buffer);
        int kept=0,reused=0;
        foreach(var p in buffer.AsSpan(0,m))if(p.Layer==2){if(lower.Contains(p.StableId))kept++;if(roof.Contains(p.StableId))reused++;}
        Check(roof.Count>10&&lower.Count>10&&kept>10&&reused==0,$"topology provenance: roof={roof.Count} lower={lower.Count} kept={kept} crossed={reused}");
        return new {seed=54,old_upper=roof.Count,old_lower=lower.Count,retained_lower=kept,old_upper_ids_on_new_lower=reused,
            domain="cosmetic near-ground drift IDs, no terrain mass transfer or camera reset"};
    }
    internal static void Run(string path)
    {
        var document=new {shelter=Shelter(),roof=RoofSwap()};
        File.WriteAllText(path,JsonSerializer.Serialize(document));
        Console.WriteLine("PASS separate physical shelter + projected aperture, interpolated origin, no cosmetic mass mutation, two co-X supports/removal.");
    }
}
