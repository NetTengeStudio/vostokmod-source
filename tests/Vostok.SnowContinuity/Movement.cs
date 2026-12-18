#if !BEFORE
using System;
using System.Collections.Generic;
using Vostok.Core;
using Vostok.Weather;

internal static partial class Program
{
    static object Movement()
    {
        const int steps=480;
        var vol=new SnowVolume(Cap,4281);var buf=new SnowParticle[Cap];
        var previous=new Dictionary<long,SnowParticle>();var current=new Dictionary<long,SnowParticle>();
        int births=0,deaths=0,pairs=0,visible=0,quadrants=0,hard=0,ordinary=0,ordinaryTotal=0;
        var zoomCommon=new List<int>();var table=new List<object>();double maxDelta=0,maxShutter=0,maxSpeed=0,maxRatio=0,minOverlap=1,xo=0,yo=0;
        for(int t=0;t<steps;t++)
        {
            // Path in absolute metres. A camera cut is not an origin shift.
            bool remote=t>=220&&t<275,cut=t==220||t==275;
            double x=(remote?23000:0)+15*Math.Sin(.034*t)+2.5*Math.Sin(.123*t),
                   y=(remote?-8000:0)+10*Math.Cos(.031*t);
            if(!remote)quadrants|=1<<((x<0?1:0)+(y<0?2:0));
            bool close=t>=115&&t<135||t>=335&&t<355;
            float w=close?6.5f:(float)(16+3*Math.Sin(.03*t));
            if(t%47==3){xo=Math.Round(x/4)*4;yo=Math.Round(y/4)*4;vol.SetOrigin(xo,yo);}
            var view=View((float)(x-xo),(float)(y-yo),w,.64f*w);
            var wind=Storm;wind.Wind=new Vec2(t<180?19:-22,t<180?-1.4f:2);wind.WindSpeed=wind.Wind.Length();
            vol.Advance(wind,Dt,Cap,view,null);int n=Read(vol,view,buf);current.Clear();int common=0;
            foreach(var p in buf.AsSpan(0,n))
            {
                Need(double.IsFinite(p.WorldX+p.WorldY+p.WorldVx+p.WorldVy)&&view.Contains(p.Position.X,p.Position.Y)
                    &&p.Alpha>0&&p.Alpha<=1,"nonfinite or unprojected sample");
                Need(current.TryAdd(p.StableId,p),"duplicate image/generation identity");
                double speed=Norm(p.WorldVx,p.WorldVy);maxSpeed=Math.Max(speed,maxSpeed);
                Need(speed<32,"speed exceeds stated forcing envelope for this experiment");
                double shutter=Vec2.Distance(p.Position,p.Previous);maxShutter=Math.Max(shutter,maxShutter);
                Need(shutter<=SnowVolume.NearParallax*32*SnowVolume.Shutter+.004,"shutter connects disjoint physical images");
                if(!previous.TryGetValue(p.StableId,out var last))continue;
                double d=Norm(p.WorldX-last.WorldX,p.WorldY-last.WorldY);
                double bound=Dt*Math.Max(speed,Norm(last.WorldVx,last.WorldVy))+.002;
                maxDelta=Math.Max(maxDelta,d);maxRatio=Math.Max(maxRatio,d/bound);
                Need(d<=bound,$"same physical id {p.StableId} snapped: {d}m > {bound}m in tick {t}");
                common++;
            }
            if(t>0)
            {
                int added=current.Count-common,lost=previous.Count-common;
                if(cut)Need(common==0&&added>0&&lost>0,"cut recycled visible IDs across 23 km");
                bool zoom=t is 115 or 135 or 335 or 355;
                if(zoom){Need(common>=20,$"hard zoom replaced all physical trajectories at tick {t}");zoomCommon.Add(common);}
                if(!cut&&!zoom)
                {
                    int denominator=Math.Min(current.Count,previous.Count);double overlap=(double)common/denominator;
                    minOverlap=Math.Min(minOverlap,overlap);ordinary+=common;ordinaryTotal+=denominator;
                    Need(overlap>=.35,$"excessive identity churn at tick {t}: {common}/{denominator}");
                }
                if(t%8==0||cut||zoom)table.Add(new object[]{t,x,y,xo,yo,w,n,common,added,lost});
                births+=added;deaths+=lost;pairs+=common;hard+=cut?1:0;
            }
            (previous,current)=(current,previous);visible+=n;
        }
        Need(quadrants==15&&pairs>20000&&hard==2&&ordinary>=.72*ordinaryTotal,"insufficient coverage");
        return new {seed=4281,ticks=steps,four_quadrants=quadrants==15,view_cuts=hard,hard_zoom_common=zoomCommon,receiver_samples=visible,
            matched_adjacent=pairs,births_after_first_frame=births,deaths,min_ordinary_overlap=minOverlap,
            weighted_ordinary_overlap=(double)ordinary/ordinaryTotal,max_adjacent_world_delta_m=maxDelta,
            max_speed_m_s=maxSpeed,max_projected_shutter_m=maxShutter,
            delta_bound="dt * max(|v_previous|, |v_current|) + 0.002 m; preprojection velocities",
            max_measured_delta_over_per_pair_bound=maxRatio,
            columns="tick, centre_Wx_m, centre_Wy_m, origin_Wx_m, origin_Wy_m, half_width_m, visible, common, births, deaths",
            observations=table};
    }

    static object Rebase()
    {
        var v=new SnowVolume(Cap,1937);var buf=new SnowParticle[Cap];var a=View(5,-3);
        for(int i=0;i<60;i++)v.Advance(Storm,Dt,Cap,a,null);
        int n=Read(v,a,buf);var reference=new Dictionary<long,SnowParticle>();
        foreach(var p in buf.AsSpan(0,n))reference.Add(p.StableId,p);
        int checks=0;double err=0,maxImage=0,time=v.Time;
        // Exact representable origins; the absolute camera is identical.
        foreach((int x,int y) in new[]{(16,-32),(-48,16),(8192,-4096),(-16,32),(0,0)})
        for(int redraw=0;redraw<3;redraw++)
        {
            v.SetOrigin(x,y);var view=View(5-x,-3-y);v.Present(0);int m=Read(v,view,buf);
            Need(m==n&&v.Time==time,"rebase advanced snow or regenerated the bank");
            foreach(var q in buf.AsSpan(0,m))
            {
                Need(reference.TryGetValue(q.StableId,out var p),"rebase changed physical id");
                err=Math.Max(err,Norm(q.WorldX-p.WorldX,q.WorldY-p.WorldY));
                maxImage=Math.Max(maxImage,Norm(q.Position.X+(double)x-p.Position.X,q.Position.Y+(double)y-p.Position.Y));
                Need(q.WorldVx==p.WorldVx&&q.WorldVy==p.WorldVy,"rebase changed velocity");checks++;
            }
        }
        Need(err<=1e-9&&maxImage<=.0011,"rebase changed projected or world position");
        return new {redraws=15,samples=checks,max_world_delta_m=err,max_projected_delta_m=maxImage,simulation_advanced_s=v.Time-time};
    }

    static object Allocation()
    {
        var v=new SnowVolume(Cap,443);var b=new SnowParticle[Cap];var view=View();
        for(int i=0;i<180;i++){v.Advance(Storm,Dt,Cap,view,null);v.Present(.006f);v.Collect(view,b);}
        int total=0;long start=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<300;i++)
        {
            var c=View(i%80*.1f);v.SetOrigin(0,0);v.Advance(Storm,Dt,i<150?Cap:Cap/2,c,null);v.Present(.004f);total+=v.Collect(c,b);
        }
        long bytes=GC.GetAllocatedBytesForCurrentThread()-start;Need(bytes==0&&total>9000,"warm kernel allocated / no samples");
        return new {steps=300,bytes,samples=total,scope="current thread; SnowVolume, no renderer or game"};
    }
}
#endif
