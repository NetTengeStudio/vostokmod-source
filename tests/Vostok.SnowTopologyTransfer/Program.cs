using System;
using System.Linq;
using System.Reflection;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

internal static class TopologyTransferChecks
{
    private readonly record struct Deck(float L,float R,float Y,ulong Id,int Owner,float Slope=0);
    private static SnowField Field(params Deck[] decks)
    {
        var grid=new WeatherGrid(new WeatherRect(-12,-5,12,10),.125f,32000);
        foreach (var d in decks)
        {
            float y=d.Y+(d.R-d.L)*d.Slope;
            grid.PaintConvex([new(d.L,d.Y-1),new(d.R,y-1),new(d.R,y),new(d.L,d.Y)],
                snowSurfaceId:d.Id,snowOwner:d.Owner);
        }
        grid.Seal();
        return new SnowField(SnowTopology.Build(grid));
    }
    private static double Ledger(SnowField f)=>f.TotalMass+f.Flights.Mass+f.Flights.Exported;
    private static void Near(double a,double b,double e,string s)
    { if (!double.IsFinite(a+b) || Math.Abs(a-b)>e) throw new Exception($"{s}: {a:R} vs {b:R}, tolerance {e}"); }
    private static void Check(bool test,string s) { if (!test) throw new Exception(s); }
    private static void Paint(SnowField f)
    {
        foreach (var ch in f.Topology.Chains)
        for (int i=ch.NodeStart;i<ch.NodeStart+ch.NodeCount;i++)
        {
            var n=f.Topology.Nodes[i];
            float h=.36f+.09f*MathF.Cos(n.X);
            f.SeedColumn(i,h,h*.65f,180);
            f.ActiveCompaction[i]=.32f; f.Crust[i]=.15f; f.Stain[i]=.61f; f.MeltFilm[i]=.12f;
        }
    }
    private static void Main(string[] args)
    {
        if(args.Length==2 && args[0]=="--weather-capture"){WeatherAcceptance.Run(args[1]);return;}
        if(args.Length!=0)throw new ArgumentException("Expected no args or --weather-capture OUT.json");
        float halfTie=0.4599999785423279f;
        Check(SnowTopology.SegmentColumns(halfTie,1)==11 &&
              (int)MathF.Round(halfTie/SnowTopology.NodeSpacing)==12,"half-tie atlas regression");
        Console.WriteLine($"PASS atlas / topology count at span {halfTie:R}: 11 (old renderer 12)");
        var a=new Deck(-3,2,0,500, -91);
        var old=Field(a); Paint(old);
        Check(old.Count>=100,"missing test fixture");
        double initial=Ledger(old);
        var extended=Field(a with { L=-3.11f, R=2.14f });
        extended.TransferFrom(old,default);
        Near(Ledger(extended),initial,1e-8,"extension budget");
        Near(extended.TotalMass,initial,1e-8,"all original area retained");
        Near(extended.CompactedMass.Sum(),old.CompactedMass.Sum(),1e-8,"packed ledger");
        int fresh=0,common=0;
        for(int i=0;i<extended.Count;i++)
        {
            var n=extended.Topology.Nodes[i];
            if (n.RightX<a.L || n.LeftX>a.R) {Near(extended.Mass(i),0,1e-10,"unoccupied extension");fresh++;}
            if (n.LeftX>a.L && n.RightX<a.R)
            {Near(extended.HTread[i]/extended.HBack[i],.65,1e-5,"rut cross section");
             Near(extended.Stain[i],.61,1e-5,"tracer");common++;}
        }
        Check(fresh>1 && common>90,"inadequate samples");
        Console.WriteLine($"PASS extension remesh: {old.Count}->{extended.Count}; empty={fresh}, common={common}, field mass error={extended.TotalMass-initial:E2}");
        var replace=Field(a with {Id=501});
        Check(old.Topology.LayoutHash==replace.Topology.LayoutHash && !replace.Topology.SameSupports(old.Topology),"wire-hash alias fixture");
        replace.TransferFrom(old,default);
        Near(replace.TotalMass,0,1e-9,"same shape index is not identity");
        Near(Ledger(replace),initial,1e-7,"missing support mass accounted");
        Check(replace.Flights.Mass>0,"removed mass must fall, not clone onto replacement");
        var elevated=Field(a with {Y=.2f}); elevated.TransferFrom(old,default);
        Near(elevated.TotalMass,0,1e-9,"same id, wrong face");
        Near(Ledger(elevated),initial,1e-7,"wrong face budget");
        Console.WriteLine($"PASS replaced fixture and raised deck: no borrowed snow; falling={replace.Flights.Mass:F6}, exported={replace.Flights.Exported:F6}");

        // Both surfaces exist in the same scene. A world-space rebase moves
        // only the terrain owner; the untouched station-owned bed stays put.
        var lower=new Deck(-6,2,0,600,-1);
        var upper=new Deck(-1,5,2,601,23);
        var mixed=Field(lower,upper);
        int lowerCount=0,upperCount=0;
        for(int i=0;i<mixed.Count;i++)
        {
            var n=mixed.Topology.Nodes[i]; bool station=n.StationOwned;
            float b=station?.3f:.6f; mixed.SeedColumn(i,b,station?.21f:.48f,station?150:300);
            mixed.Stain[i]=station?.1f:.8f;
            if(station) lowerCount++; else upperCount++;
        }
        Check(lowerCount>60 && upperCount>60,"two represented decks");
        var rebased=Field(upper with {L=upper.L+.5f,R=upper.R+.5f,Y=upper.Y+.125f},lower);
        rebased.TransferFrom(mixed,new(.5f,.125f));
        int both=0,stableBeds=0;
        for(int i=0;i<rebased.Count;i++) if(rebased.Mass(i)>.01)
        {
            bool isLower=rebased.Topology.Nodes[i].StationOwned;
            Near(rebased.Stain[i],isLower?.1:.8,1e-5,"deck crossover");
            float x=rebased.Topology.Nodes[i].X;
            if (isLower && x is > -5 and < -3 || !isLower && x is > 1 and < 3)
            { Near(rebased.HBack[i],isLower?.3:.6,1e-4,"wrong owner rebase"); stableBeds++; }
            Check(rebased.HBack[i]<=(isLower?.30001f:.60001f),"overlapping material on rebase");
            both++;
        }
        Check(stableBeds>80,"station and terrain interiors tested");
        Near(Ledger(rebased),Ledger(mixed),1e-7,"two-deck rebase budget");
        Console.WriteLine($"PASS stacked station/terrain + reordered fixtures: {lowerCount}/{upperCount} original nodes, {both} receiving");

        var wheel=Field(new Deck(-5,5,0,701,-4)); wheel.Initialize(.48f,155);
        double start=Ledger(wheel),pickup=0; float maxDrop=0;
        for (int t=0;t<240;t++)
        {
            float drop=wheel.StampWheel(new(0,0),.32f,.72f,30000,0,0,.24f,1f/60,
                false,false,out var grains,resolvedTyre:true);
            pickup+=grains.Mass; maxDrop=MathF.Max(maxDrop,drop);
        }
        int center=wheel.FindGround(new(0,0),.04f,.04f);
        Check(maxDrop>0 && center>=0 && wheel.HTread[center]<.48f,"tyre did not form rut");
        double packed=wheel.CompactedMass.Sum(); float tread=wheel.HTread[center],back=wheel.HBack[center];
        for(int j=0;j<20;j++)
        {
            var copy=Field(new Deck(-5,5,0,701,-4)); copy.TransferFrom(wheel,default); wheel=copy;
            Near(wheel.HTread[center],tread,1e-7,"parked tyre tread drift");
            Near(wheel.HBack[center],back,1e-7,"parked tyre back drift");
        }
        Near(wheel.CompactedMass.Sum(),packed,1e-7,"parked compaction drift");
        Near(Ledger(wheel)+pickup,start,1e-7,"parked tyre budget");
        Console.WriteLine($"PASS parked resolved tyre: 240 ticks + 20 rebuilds, back/tread {back:F5}/{tread:F5}, ledger error {Ledger(wheel)+pickup-start:E2}");

        // A complete last-valid publication is available to rendering AND the truck;
        // the network's private target can change underneath it without replacing it.
        SnowRoundHarness.Start(17);
        wheel=SnowRoundHarness.Publish(wheel);
        var bridgeOwner=new object();
        Vostok.Vehicles.WeatherBridge.PublishSnow(bridgeOwner, static _ => default);
        Vostok.Vehicles.WeatherBridge.PublishWheelLoad(bridgeOwner,
            static (Microsoft.Xna.Framework.Vector2 _, in WheelSnowLoad load, out SnowPayload pickup) => pickup=default);
        var bed = new Microsoft.Xna.Framework.Vector2(wheel.Topology.Nodes[center].X*100, wheel.Topology.Nodes[center].GroundY*100);
        float WheelDepth()
        {
            Span<TyreColumn> cols=stackalloc TyreColumn[TyreColumn.Capacity];
            int n=Vostok.Vehicles.WeatherBridge.ReadTyre(bed,.596f,cols,out int node);
            for(int i=0;i<n;++i) if(cols[i].Node==node) return cols[i].Depth;
            return 0;
        }
        bool BellyHere() => Vostok.Vehicles.WeatherBridge.ReadBelly(bed+new Microsoft.Xna.Framework.Vector2(0,5),out _,out _);
        Near(WheelDepth(),tread,1e-6,"published tyre missing before resync");
        Check(BellyHere(),"published belly missing before resync");
        var first=SnowRuntime.BeginReplica();
        first.SeedColumn(center,.07f,.06f,190);
        Near(SnowRuntime.Field.HTread[center],tread,1e-7,"partial legacy block became visible");
        var second=SnowRuntime.BeginReplica();
        Check(!SnowRuntime.CommitReplica(first) && ReferenceEquals(SnowRuntime.Field,wheel),"stale generation published");
        var wireSource=new SnowField(wheel.Topology); wireSource.Initialize(.15f,180);
        wireSource.SeedColumn(center,.15f,.12f,180);
        using var tx=new SnowFieldReplication(wireSource,true);
        using var rx=new SnowFieldReplication(second,false);
        for(int i=tx.BlockCount-1;i>=0;i--)
        {
            var bytes=tx.WireBlock(i);
            Check(rx.ReadBlock(bytes,out int id,out _,emitRemoteVfx:false)==SnowFieldReplication.Outcome.Applied && id==i,"legacy read");
            Check(rx.ReadBlock(bytes,out _,out _,emitRemoteVfx:false)==SnowFieldReplication.Outcome.Stale,"duplicate");
            Check(ReferenceEquals(SnowRuntime.PublishedField,wheel) && SnowRuntime.RenderReady,"partial blocks leaked");
            Near(WheelDepth(),tread,1e-6,"resync dropped tyre support");
            Check(BellyHere(),"resync dropped belly support");
        }
        Check(SnowRuntime.CommitReplica(second) && ReferenceEquals(SnowRuntime.Field,second),"baseline requires draw callback");
        Near(SnowRuntime.Field.HTread[center],.12,.0002,"baseline not visible");
        Console.WriteLine($"PASS no-render generation switch: {tx.BlockCount} reverse-ordered material blocks + duplicates; stale baseline refused");

        Near(WheelDepth(),.12,.0002,"tyre did not swap with rendered baseline");
        var staleRound=SnowRuntime.BeginReplica();
        SnowRoundHarness.Start(18);
        Check(!SnowRuntime.RenderReady && WheelDepth()==0 && !BellyHere() && !SnowRuntime.CommitReplica(staleRound),
            "old round leaked support or staged material");
        Vostok.Vehicles.WeatherBridge.Release(bridgeOwner);
        Console.WriteLine("PASS truck resync: tyre+belly kept old published round; complete field swapped; old epoch rejected");

        // Replay verification uses the production full checkpoint and root,
        // not an approximate wire hash. Only config fingerprint/limits are
        // read in a full snapshot; it does not run the weather director.
        var cfg=(WeatherConfig)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WeatherConfig));
        var authority=new SnowField(wheel.Topology,cfg); authority.TransferFrom(wheel,default);
        var replica=new SnowReplica(authority);
        var bytesFull=SnowAudit.Snapshot(authority,123u);
        replica.Load(72u,123u,bytesFull);
        Check(replica.Loaded && !replica.Waiting && replica.Tick==72,"replay full checkpoint");
        Check(SnowCheckpoint.Root(SnowCheckpoint.Capture(replica.Confirmed)).SequenceEqual(
            SnowCheckpoint.Root(SnowCheckpoint.Capture(authority))),"checkpoint checksum diverged");
        Console.WriteLine($"PASS full hybrid checkpoint after remesh: {authority.Pages} pages, same strong root, no render calls");

    }
}
