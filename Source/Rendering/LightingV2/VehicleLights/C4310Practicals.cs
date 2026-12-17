#if CLIENT
using System;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Weather;

namespace Vostok.Rendering.LightingV2;

internal static partial class LightingParts
{
    private static C4310Practicals signalReceiver;
    static partial void InstallPractical(ref IPracticalV2 part)
    {
        signalReceiver=new C4310Practicals(C4310PortProfile.Load(ModAssets.Root),new C4310GameScene()); part=signalReceiver;
    }
    // Optional single-owner worksite signal, same scene/game thread. Not connected to any generic V1 effect stream.
    internal static bool PublishWorkSignal(WeatherGrid scene,double opticalNow,in C4310WorkPulse pulse) =>
        signalReceiver!=null && signalReceiver.TryPublishForCurrentScene(scene,opticalNow,pulse);
    internal static void ForgetWorkSignals(C4310Practicals owner) {if(ReferenceEquals(signalReceiver,owner))signalReceiver=null;}
}

// One staging call per DrawMap. All arrays belong to this round/device-scoped adapter. No native lamp,
// render target, SpriteBatch, texture, wire messages or entity is ever created here.
internal sealed class C4310Practicals : IPracticalV2, IFormattable
{
    private const int TruckCapacity=32, LampCapacity=16, FaceCapacity=512;
    private struct Memory { internal object Entity; internal C4310LampCircuit Circuit; }
    private readonly Memory[] memory=new Memory[TruckCapacity];
    private readonly C4310Observation[] inputs=new C4310Observation[TruckCapacity];
    private readonly LightEmitter[] lamps=new LightEmitter[LampCapacity];
    private readonly LightFace[] geometry=new LightFace[FaceCapacity];
    private readonly Vector4[] cabBounds=new Vector4[TruckCapacity];
    private readonly bool[] verified=new bool[LampCapacity];
    private readonly C4310PortProfile profile;
    private readonly IC4310Scene scene;
    internal readonly C4310WorkSignals Signals=new(); // opt-in, light-only, zero producers in base game
    private LightView last;
    private LightInventory cached;
    private C4310Coverage report;
    private bool sampled,disposed;
    private readonly int ownerThread=Environment.CurrentManagedThreadId;
    internal bool TryPublishForCurrentScene(WeatherGrid grid,double now,in C4310WorkPulse pulse) =>
        Environment.CurrentManagedThreadId==ownerThread && !disposed && sampled && !cached.Overflow && last.Path!=LightPath.NativeLdr &&
        ReferenceEquals(last.Grid,grid) && Math.Abs(now-last.Seconds)<=.25 && Signals.TryPublish(grid,now,pulse);
    internal C4310Coverage Coverage => report;
    // Cold diagnostics only. "reason" returns static strings, "status" formats counters on command, not on DrawMap.
    public string ToString(string format,IFormatProvider provider)
    {
        if(format!="status")return report.Block switch {
            C4310Block.None=>"practicals ready", C4310Block.MissingGeometry=>"C4310 missing verified cab geometry",
            C4310Block.StalePose=>"C4310 draw pose not current",C4310Block.MovingHatch=>"C4310 hatch topology not covered",
            C4310Block.InvalidFace=>"C4310 projected optical face invalid",C4310Block.AmbiguousOverlap=>"C4310 cab domains overlap",
            C4310Block.Capacity=>"C4310 inventory capacity",C4310Block.DuplicateEntity=>"C4310 duplicate entity",
            C4310Block.Disposed=>"C4310 collector disposed",_=>"C4310 invalid frame" };
        return $"C4310: {ToString("reason",provider)}; profile={report.Profile}; trucks={report.Trucks}; authored={report.VerifiedEmitted}, historical={report.HistoricalEmitted}, nativePorts={report.NativePorts}, missingPorts={report.MissingPorts}, absentHealth={report.MissingElectrical}, absentDrive={report.MissingDrive}, invalidMount={report.WrongSide}, budgetCulled={report.BudgetCulled}, workSignals={report.WorkSignals}, signalDrops={Signals.Dropped}";
    }
    internal C4310Practicals(C4310PortProfile profile,IC4310Scene scene) { this.profile=profile; this.scene=scene; }

    public LightInventory Collect(in LightView view, Span<LightEmitter> output, Span<LightFace> faces)
    {
        if(disposed) { report.Block=C4310Block.Disposed; return Denied(1); }
        if(sampled && view.Frame==last.Frame && ReferenceEquals(view.Grid,last.Grid))
        {
            // A resized, rebased or changed lease with the same serial is not another integration step.
            if(view.Width!=last.Width || view.Height!=last.Height || view.Path!=last.Path || view.Quality!=last.Quality ||
               view.OriginX!=last.OriginX || view.OriginY!=last.OriginY || view.Uv00!=last.Uv00 || view.UvDu!=last.UvDu ||
               view.UvDv!=last.UvDv || view.ZoneLbrt!=last.ZoneLbrt || view.Seconds!=last.Seconds || view.DeltaSeconds!=last.DeltaSeconds) { report.Block=C4310Block.InvalidFrame; cached=Denied(1); }
            return Copy(output,faces);
        }
        float step=view.DeltaSeconds;
        if(sampled && ReferenceEquals(view.Grid,last.Grid) && view.Frame>last.Frame && view.Seconds>=last.Seconds)
            step=(float)Math.Min(step,view.Seconds-last.Seconds); // paused optical clock, even across a new draw serial
        if(sampled && (!ReferenceEquals(view.Grid,last.Grid) || view.Frame<last.Frame || view.Seconds<last.Seconds)) {
            Array.Clear(memory); Signals.Reset(); Array.Clear(inputs);
        }
        last=view; sampled=true; report=new() { Profile=profile.Status };
        if(view.Path==LightPath.NativeLdr) { cached=new(0,0,LightFeatures.None,0,false); return cached; }
        if(!C4310Domain.TryView(view,out var domain) || view.Quality is <LightQuality.Low or >LightQuality.Ultra)
        { report.Block=C4310Block.InvalidFrame; return cached=Denied(1); }
        int found=scene.Read(view,domain,profile,inputs,ref report);
        if(found<0 || found>inputs.Length) { report.Block=C4310Block.Capacity; return cached=Denied(Math.Max(1,report.Skipped)); }
        // Stable owner/socket IDs, and stable face order. Reordering engine ItemList or XML mount order does not change exposure.
        for(int i=1;i<found;i++) {
            var v=inputs[i]; int j=i;
            while(j>0 && inputs[j-1].Id>v.Id) { inputs[j]=inputs[j-1]; j--; } inputs[j]=v;
        }
        int nf=0,nl=0,limit=view.Limits.Lamps; var feat=LightFeatures.None;
        for(int i=0;i<found;i++)
        {
            ref readonly var o=ref inputs[i];
            if(o.Id==0 || o.Entity==null || i>0 && o.Id==inputs[i-1].Id) { report.DuplicateIds++; return Reject(C4310Block.DuplicateEntity); }
            if(o.Block!=C4310Block.None || profile.Status!=C4310ProfileStatus.Pinned) {
                var reason=o.Block==C4310Block.None ? C4310Block.MissingGeometry : o.Block;
                switch(reason){case C4310Block.StalePose:report.StalePose++;break;case C4310Block.MovingHatch:report.MovingHatch++;break;
                    default:report.MissingGeometry++;break;}
                return Reject(reason);
            }
            if(nf>geometry.Length-profile.Faces.Length) { report.CapacityRefused++; return Reject(C4310Block.Capacity); }
            if(profile.Faces.Length==0 || !WriteFaces(o.Pose,profile.Faces,geometry.AsSpan(nf))) {report.InvalidFaces++;return Reject(C4310Block.InvalidFace);}
            Vector2 lo=new(float.MaxValue), hi=new(float.MinValue);
            for(int j=nf;j<nf+profile.Faces.Length;j++) {
                ref readonly var f=ref geometry[j];lo=Vector2.Min(lo,Vector2.Min(f.A,Vector2.Min(f.B,f.C)));
                hi=Vector2.Max(hi,Vector2.Max(f.A,Vector2.Max(f.B,f.C)));
            }
            // ABI faces carry no vehicle-owner side channel. Never mix overlapping cabs into a fictitious shared room.
            for(int j=0;j<i;j++) {var a=cabBounds[j]; if(hi.X>=a.X && hi.Y>=a.Y && lo.X<=a.Z && lo.Y<=a.W) {
                report.InvalidFaces++;return Reject(C4310Block.AmbiguousOverlap);
            }}
            cabBounds[i]=new(lo.X,lo.Y,hi.X,hi.Y);
            nf+=profile.Faces.Length; feat|=LightFeatures.CabGeometry;
        }
        // No partial geometry or partially integrated electrical step if even one observed chassis failed validation.
        ReclaimUnseen(found);
        for(int i=0;i<found;i++)
        {
            ref readonly var o=ref inputs[i];
            int slot=Slot(o.Entity);
            if(slot<0) {report.CapacityRefused++; return Reject(C4310Block.Capacity);}
            ref var m=ref memory[slot]; m.Entity=o.Entity;
            int native=profile.Present & o.NativePorts;
            int active=o.AllowEmission && float.IsFinite(o.Inputs.ElectricalHealth) ? profile.Present & ~native : 0;
            if(!o.Inputs.HasDrive) active &= ~((1<<(int)C4310Port.Reverse)|(1<<(int)C4310Port.BrakeLeft)|
                (1<<(int)C4310Port.BrakeRight)|(1<<(int)C4310Port.Exhaust));
            report.NativePorts+=System.Numerics.BitOperations.PopCount((uint)native);
            report.MissingPorts+=(int)C4310Port.Count-System.Numerics.BitOperations.PopCount((uint)profile.Present);
            if((active & profile.Verified)!=0) feat|=LightFeatures.VehicleSockets;
            m.Circuit.Step(view.Frame, step, o.Inputs, active);
            foreach(var mount in profile.Mounts) {
                if((active & 1<<(int)mount.Port)==0) continue;
                if(!C4310Photometry.Describe(o.Id,mount,o.Inputs,o.Pose,view.Seconds,m.Circuit.Heat(mount.Port),out var light)) {report.NotContributing++;continue;}
                if(!domain.Covers(light)) {report.OutsideDomain++;continue;}
                if(!MatchesSide(light,geometry.AsSpan(0,nf))) {report.WrongSide++;continue;}
                Insert(light,mount.Verified,limit,ref nl);
            }
        }
        for(int i=0;i<C4310WorkSignals.Capacity;i++) if(Signals.TryRead(i,view,out var signal)) {
            if(!domain.Covers(signal)) report.OutsideDomain++;
            else if(!MatchesSide(signal,geometry.AsSpan(0,nf))) report.WrongSide++;
            else Insert(signal,false,limit,ref nl);
        }
        for(int i=0;i<nl;i++) {
            if(lamps[i].Kind==PracticalKind.SignalLight) report.WorkSignals++;
            else if(verified[i]) report.VerifiedEmitted++; else report.HistoricalEmitted++;
        }
        cached=new(nl,nf,feat,report.Skipped,false); return Copy(output,faces);
    }
    private LightInventory Reject(C4310Block block) { report.Block=block; Array.Clear(inputs); Array.Clear(memory); return cached=Denied(Math.Max(1,report.Skipped)); }
    private static LightInventory Denied(int skipped)=>new(0,0,LightFeatures.None,skipped,true);
    private LightInventory Copy(Span<LightEmitter> output,Span<LightFace> faces)
    {
        if(cached.Overflow) return cached;
        if(output.Length<cached.Emitters || faces.Length<cached.Faces) {report.CapacityRefused++;return Reject(C4310Block.Capacity);}
        lamps.AsSpan(0,cached.Emitters).CopyTo(output); geometry.AsSpan(0,cached.Faces).CopyTo(faces); return cached;
    }
    private int Slot(object entity)
    {
        int empty=-1;
        for(int i=0;i<memory.Length;i++) {if(ReferenceEquals(memory[i].Entity,entity)) return i; if(empty<0 && memory[i].Entity==null) empty=i;}
        return empty;
    }
    private void ReclaimUnseen(int n)
    {
        for(int i=0;i<memory.Length;i++) if(memory[i].Entity!=null) {
            bool seen=false;for(int j=0;j<n;j++)if(ReferenceEquals(inputs[j].Entity,memory[i].Entity)) {seen=true;break;}
            if(!seen) memory[i]=default;
        }
        Array.Clear(inputs,n,inputs.Length-n); // release removed entities; never inherit heat on game ID reuse
    }
    private static int Priority(PracticalKind k) => k switch {
        PracticalKind.LowBeam or PracticalKind.HighBeam=>0, PracticalKind.Brake=>1,PracticalKind.Reverse=>2,
        PracticalKind.CabLamp=>3, PracticalKind.RoofBeacon=>4, PracticalKind.SignalLight=>5, PracticalKind.Tail=>6,
        PracticalKind.Instruments=>7,_=>8 };
    private void Insert(in LightEmitter l,bool isVerified,int limit,ref int count)
    {
        int at=0, rank=Priority(l.Kind);
        for(;at<count;at++) {
            int other=Priority(lamps[at].Kind);
            if(other>rank || other==rank && lamps[at].Id>l.Id) break;
        }
        if(count==limit) { report.BudgetCulled++; if(at==limit)return; } else count++;
        for(int j=count-1;j>at;j--) { lamps[j]=lamps[j-1]; verified[j]=verified[j-1]; }
        lamps[at]=l;verified[at]=isVerified;
    }
    internal static bool MatchesSide(in LightEmitter light,ReadOnlySpan<LightFace> faces)
    {
        bool cabin=false; Vector2 p=light.Position;
        for(int i=0;i<faces.Length;i++) {
            ref readonly var f=ref faces[i]; if(Cross(f.A,f.B,p)<0 || Cross(f.B,f.C,p)<0 || Cross(f.C,f.A,p)<0)continue;
            // Do not nudge an unverified port through a wall/through an aperture to make it appear.
            if(f.Material is FaceClass.Steel or FaceClass.Glass)return false;
            cabin |= f.Material==FaceClass.CabinAir;
        }
        return cabin==(light.Side==OpticSide.Cabin);
    }
    private static double Cross(Vector2 a,Vector2 b,Vector2 p)=>((double)b.X-a.X)*((double)p.Y-a.Y)-((double)b.Y-a.Y)*((double)p.X-a.X);
    internal static bool WriteFaces(in C4310DrawPose pose,ReadOnlySpan<C4310FaceDef> defs,Span<LightFace> to)
    {
        if(to.Length<defs.Length) return false;
        for(int i=0;i<defs.Length;i++) {
            ref readonly var f=ref defs[i];var a=pose.Point(f.A);var b=pose.Point(f.B);var c=pose.Point(f.C);
            Vector2 ab=b-a, ac=c-a;float twice=ab.X*ac.Y-ab.Y*ac.X;
            if(!float.IsFinite(twice) || MathF.Abs(twice)<=1e-8f) return false;
            if(twice<0f)(b,c)=(c,b);
            // No pinned normal texture: physical flat sheet. Never synthesize a bump from image luma.
            to[i]=new(a,b,c,f.Class,Vector3.UnitZ,f.Roughness,f.Transmission);
        }
        return true;
    }
    public void Dispose()
    {
        if(disposed)return;
        disposed=true; sampled=false; Array.Clear(inputs);Array.Clear(memory);Array.Clear(geometry);Array.Clear(lamps);
        LightingParts.ForgetWorkSignals(this); Signals.Close();last=default;cached=Denied(1);
    }
}
#endif
