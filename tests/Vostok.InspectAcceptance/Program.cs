using System;
using System.IO;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Vostok.Contracts;
using Vostok.Diagnostics;
using Vostok.Vehicles;

internal static class InspectAcceptance
{
    static void Check(bool ok,string m){if(!ok)throw new InvalidOperationException(m);}
    static object Meter()
    {
        foreach(byte r in new byte[]{0,128,249,250,254,255})
        foreach(byte g in new byte[]{0,128,249,250,254,255})
        foreach(byte b in new byte[]{0,128,249,250,254,255})
        {
            Check(Math.Abs(InspectorMetrics.Luma(r,g,b)-(.2126*r+.7152*g+.0722*b)/255)<1e-10,"Y prime codes");
            Check(InspectorMetrics.White(r,g,b)==(Math.Min(r,Math.Min(g,b))>=250),"white != all channels >=250");
            Check(InspectorMetrics.AnyHigh(r,g,b)==(Math.Max(r,Math.Max(g,b))>=250),"near-white in one channel");
            Check(InspectorMetrics.Clipped(r,g,b)==(Math.Max(r,Math.Max(g,b))==255),"any-channel hard clipping");
        }
        var box=new InspectorFrame();box.Begin(null,InspectorFrame.Bit(InspectLayer.Snow),87);
        Check(box.Wants(InspectLayer.Snow)&&!box.Wants(InspectLayer.Truck)&&box.Number==87,"layer mask/frame");
        var l=new InspectLine(InspectMark.SnowVelocity,7,10,-8,12,-7,4);
        for(int i=0;i<InspectorFrame.LinesPerLayer+17;i++)box.Line(in l);
        Check(box.Lines(InspectLayer.Snow).Length==InspectorFrame.LinesPerLayer&&box.Dropped(InspectLayer.Snow)==17,"bounded layer");
        box.Seal();Check(!box.Wants(InspectLayer.Snow)&&box.Lines(InspectLayer.Snow).Length!=0,"sealed frame");
        box.Begin(null,InspectorFrame.All,88);var bad=l with {Value=double.NaN};box.Line(in bad);
        Check(box.Lines(InspectLayer.Snow).Length==0&&box.Dropped(InspectLayer.Snow)==1,"stale frame/NaN");
        box.Clear();long before=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<8192;i++){if(box.Wants(InspectLayer.Snow))box.Line(in l);}
        long bytes=GC.GetAllocatedBytesForCurrentThread()-before;
        Check(bytes==0&&box.Lines(InspectLayer.Snow).Length==0,"disabled inspector produced geometry");
        return new {rgb_triplets=216,capacity_per_layer=InspectorFrame.LinesPerLayer,overflow_samples_rejected=17,
            disabled_calls=8192,disabled_current_thread_bytes=bytes,scope="actual frame/meter, no GPU readback, not in-game F8"};
    }

    static object RoadCamera()
    {
        float maxX=0,maxY=0,maxStep=0;int samples=0;var p=new Vector2(30,8);const float dt=1f/60;
        var lead=new TruckRideLead();
        foreach(float roll in new float[]{0,.35f,1.3f,-.7f})
        {
            lead.Reset();var limits=TruckRideLead.ViewBounds(17,11,roll);Vector2 old=default;
            for(int i=0;i<360;i++)
            {
                var v=new Vector2(i<135?11:-9,i<135?1.4f:-.7f);p+=v*dt;
                var z=lead.Advance(724,0,p,v,limits,dt);var d=Vector2.Distance(z,old);maxStep=MathF.Max(maxStep,d);old=z;
                float rotatedX=MathF.Abs(z.X*MathF.Cos(roll))+MathF.Abs(z.Y*MathF.Sin(roll));
                float rotatedY=MathF.Abs(z.X*MathF.Sin(roll))+MathF.Abs(z.Y*MathF.Cos(roll));
                Check(float.IsFinite(d)&&d<.4f&&rotatedX<=.18f*17+.001f&&rotatedY<=.12f*11+.001f,
                    "road lead escaped rolled viewport / discontinuity");
                maxX=MathF.Max(maxX,MathF.Abs(z.X));maxY=MathF.Max(maxY,MathF.Abs(z.Y));
                if(i==130)Check(z.X>0,"forward lead absent");
                if(i==359)Check(z.X<0,"reverse lead absent");samples++;
            }
            var prev=lead.Offset;
            Check(lead.Advance(724,0,p,new Vector2(-9,-.7f),limits,0)==prev,"paused lead changed");
            Check(lead.Advance(724,1,p,new Vector2(-9,0),limits,dt)==Vector2.Zero,"seat change did not reset");
            lead.Advance(724,1,p,Vector2.One,limits,dt);
            Check(lead.Advance(724,1,p+new Vector2(23000,0),Vector2.One,limits,dt)==Vector2.Zero,"camera cut did not reset");
            lead.Advance(724,1,p+new Vector2(23000,0),Vector2.One,limits,dt);
            Check(lead.Advance(22,1,p+new Vector2(23000,0),Vector2.One,limits,dt)==Vector2.Zero,"new vehicle inherited lead");
        }
        return new {samples,viewport_m=new[]{17,11},roll_rad=new[]{0f,.35f,1.3f,-.7f},max_abs_x_m=maxX,
            max_abs_y_m=maxY,max_adjacent_lead_m=maxStep,scope="production client prediction kernel; camera eligibility/ordering requires live game"};
    }
    static void Main(string[] args)
    {
        Check(args.Length==1,"supply JSON output path");
        File.WriteAllText(args[0],JsonSerializer.Serialize(new{meter=Meter(),camera=RoadCamera()}));
        Console.WriteLine("PASS inspector 216 threshold triplets, bounded frame/modes, disabled allocation; road camera rolls, reversals, pause, seat/owner/cut resets.");
    }
}
