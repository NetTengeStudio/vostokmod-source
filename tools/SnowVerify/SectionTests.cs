using System;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace VostokSnowVerify;

internal static partial class Program
{
    private static void InspectSection(SnowField f,string operation)
    {
        int seams=0;
        for(int i=1;i<f.Count;i++)
        {
            ref readonly var n=ref f.Topology.Nodes[i];
            if(n.LocalIndex==0 || !f.Supported(i) || !f.Supported(i-1)) continue;
            if((i&31)==0) seams++;
            float dx=n.X-f.Topology.Nodes[i-1].X;
            float b=f.Depth(i), t=f.TreadDepth(i), p=f.FrontDepth(i);
            float peak=MathF.Max(MathF.Abs(b-f.Depth(i-1)),MathF.Abs(t-f.TreadDepth(i-1)));
            if(!float.IsFinite(b+t+p) || t<0 || p<t || b<p || dx<=0 || dx>.061f ||
               peak>.04f && peak/dx>MathF.Tan(58*MathF.PI/180))
                throw new Exception($"{operation} x={n.X:R} block={i>>5} angle={MathF.Atan2(peak,dx)*180/MathF.PI:F2} B/T/F={b}/{t}/{p}");
            for(int r=1;r<=2 && n.LocalIndex>=r && n.LocalIndex+r<f.Topology.Chains[n.ChainId].NodeCount;r++)
            {
                float a=b-f.Depth(i-r),z=b-f.Depth(i+r);
                if(MathF.Abs(a+z)>.05f*r || a*z>0 && MathF.Min(MathF.Abs(a),MathF.Abs(z))>.018f*r)
                    throw new Exception($"{operation} x={n.X:R} block={i>>5} curvature={a+z:R} span={r}");
            }
        }
        Assert(seams>0,"seam not sampled");
    }

    private static void TestSectionEvents()
    {
        var f=BuildFlatField(-12,12,.50f,128); var cold=CalmCold();
        double initial=f.TotalMass;
        var carry=new SnowPayload();
        float x=f.Topology.Nodes[256].X;
        void Settle(string op)
        {
            for(int i=0;i<60;i++) f.StepGravity(cold,1f/60);
            InspectSection(f,op);
            double dm=f.TotalMass+f.Flights.Mass+f.Flights.Exported+carry.Mass-initial;
            Assert(Math.Abs(dm)<1e-6,$"{op} dM={dm:E4}");
            Console.WriteLine($"  [SECTION] {op} dM={dm:E3}");
        }
        for(int i=0;i<6;i++)
        {
            var sole=new Vec2(x+i*.53f,.24f);
            f.StampFootContinuous(sole,sole,sole-new Vec2(.12f,0),sole+new Vec2(.12f,0),1,1,.8f,.12f,false);
            f.SweepFootCarry(sole,sole+new Vec2(.1f,0),new Vec2(1.6f,0),1f/16,ref carry,false);
        }
        Assert(f.IsBlockActive(7)&&f.IsBlockActive(8),"No cross-block wake");
        Settle("walk");
        var blade=f.Excavate(new(4,.4f),.5f,.19f,3.8,.48f);
        Assert(blade.Mass>0,"empty shovel");
        f.DepositPayload(new(5,.5f),.55f,ref blade);
        carry.Add(blade);
        Settle("shovel");
        for(int axle=0;axle<3;axle++)
        {
            f.StampWheel(new(7,.16f),.24f,.32f,14000,1.3f,.14f,.18f,1f/60,false,false,out var pickup,0,0,true);
            carry.Add(pickup);
            InspectSection(f,$"truck axle {axle}");
        }
        Settle("truck");
        f.DisperseSnow(new(-5,.46f),.85f);
        Settle("blast");
        f.ExternalWind=static p=>new Vec2(MathF.CopySign(22f,p.X),-4f);
        WeatherRect[] wakes=[new(-3,-1,3,2)];
        for(int i=0;i<120;i++) f.StepWeather(cold,.05f,wakes);
        Settle("rotor");
    }

    private static void LateJoinShoulder()
    {
        // Captured at x=168.8678 in MP. The 3 mm and 5 mm edges at the
        // bottom hide a 4 cm depression two cells wide.
        float[] b=[.4843f,.4763f,.4367f,.4051f,.3748f,.3695f,.3726f,.4075f,.4233f,.4504f,.477f];
        float[] t=[.4560f,.4473f,.4043f,.3696f,.3335f,.3276f,.3321f,.3737f,.3922f,.4242f,.456f];
        var f=BuildFlatField(-6,6,.48f,420);
        const int center=128;
        var wake=typeof(SnowField).GetMethod("EnqueueSlump",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance);
        for(int i=0;i<f.Count;i++)
        {
            int k=Math.Clamp(i-center+5,0,b.Length-1);
            f.SeedColumn(i,b[k],t[k],550);
            if(Math.Abs(i-center)<=6) wake.Invoke(f,[i,f.Topology.Nodes[i].ChainId]);
        }
        double initial=f.TotalMass;
        Assert(MathF.Min(f.FrontDepth(center-2),f.FrontDepth(center+2))-f.FrontDepth(center)>.036f,
            "invalid negative control");
        f.StepReposeSlumping();
        Console.WriteLine($"  [SECTION] valley after exchange B={f.Depth(center-2):F5}/{f.Depth(center):F5}/{f.Depth(center+2):F5} F={f.FrontDepth(center-2):F5}/{f.FrontDepth(center):F5}/{f.FrontDepth(center+2):F5} visits={f.SlumpVisits}");
        InspectSection(f,"late join valley");
        Assert(MathF.Min(f.FrontDepth(center-2),f.FrontDepth(center+2))-f.FrontDepth(center)<=.036f,
            "unresolved two-cell valley");
        Assert(Math.Abs(initial-f.TotalMass)<1e-6,"valley mass");
        Console.WriteLine($"  [SECTION] late join valley after one solve {1000*(MathF.Min(f.FrontDepth(center-2),f.FrontDepth(center+2))-f.FrontDepth(center)):F2} mm");
    }

    private static void SectionCosts()
    {
        var g=new WeatherGrid(new WeatherRect(-128,-2,128,8),.5f,262144);
        int[] gates=new int[5];
        for(int i=0;i<5;i++) gates[i]=g.AddGate(new WeatherRect(i*8,4,i*8+2,4.5f));
        g.Seal();
        void Toggle(int k)
        {
            foreach(int gate in gates) g.SetGate(gate,k&1,(k&1)==0,true);
            g.RefreshGates();
        }
        for(int i=0;i<512;i++) Toggle(i);
        var t=System.Diagnostics.Stopwatch.StartNew();
        long bytes=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<4096;i++) Toggle(i);
        bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
        double ms=t.Elapsed.TotalMilliseconds/4096;
        Console.WriteLine($"  [SECTION] 5 gate update mean={ms:F6}ms bytes={bytes}");
        Assert(bytes==0 && ms<.3,"door regression");

        var a=BuildFlatField(-12,12,.5f,125);
        var b=BuildFlatField(-48,48,.5f,125);
        double Loop(SnowField f)
        {
            t.Restart();
            for(int i=0;i<2048;i++)
            {
                var p=new Vec2((i%40)*.04f,.28f);
                f.StampFootContinuous(p,p,p-new Vec2(.12f,0),p+new Vec2(.12f,0),1,0,0,1f/60,false);
            }
            return t.Elapsed.TotalMilliseconds;
        }
        double[] ratios=new double[15];
        for(int i=-5;i<ratios.Length;i++)
        {
            double ratio=(i&1)==0 ? Loop(b)/Loop(a) : 1/(Loop(a)/Loop(b));
            if(i>=0) ratios[i]=ratio;
        }
        Array.Sort(ratios);
        Console.WriteLine($"  [SECTION] local repeated stamps 4x/1x time ratio (median)={ratios[7]:F4}");
        Assert(ratios[7]<1.1,"stamp time grew by >=10%");
    }

    private static void TestSectionRates()
    {
        float[] reference=null;
        float worst=0;
        foreach(int hz in new[]{120,60,30,20})
        {
            var f=BuildFlatField(-4,4,.5f,125);
            var sole=new Vec2(0,.27f);
            for(int k=0;k<hz/2;k++)
                f.StampFootContinuous(sole,sole,sole-new Vec2(.12f,0),sole+new Vec2(.12f,0),1,0,0,1f/hz,false);
            reference??=f.HTread;
            for(int i=0;i<f.Count;i++)
            {
                float err=MathF.Abs(reference[i]-f.HTread[i]);
                if(err>worst && err>.002f) Console.WriteLine($"  [SECTION] x={f.Topology.Nodes[i].X} {hz}Hz {reference[i]} -> {f.HTread[i]}");
                worst=MathF.Max(worst,err);
            }
            float t=f.TreadDepth(100);
            for(int k=0;k<hz;k++)
                f.StampFootContinuous(sole,sole,sole-new Vec2(.12f,0),sole+new Vec2(.12f,0),1,0,0,1f/hz,false);
            Assert(f.TreadDepth(100)==t,"static creep");
        }
        Console.WriteLine($"  [SECTION] 120/60/30/20 Hz pressure error {worst*1000:F4} mm");
        Assert(worst<.002f,"pressure integration exceeds 2 mm");
    }
}
