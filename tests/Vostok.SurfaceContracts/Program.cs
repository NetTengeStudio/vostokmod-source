using System;
using System.Globalization;
using FarseerPhysics;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Vehicles;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Vostok.Weather;
using Vostok.Weather.Snow;

internal static class SurfaceContracts
{
    private const float Step = 1f / 60;
    private static int failures;
    private static void Check(bool ok, string description)
    {
        if (!ok) failures++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + description);
    }

    private static SnowField Field(float length, float slope)
    {
        var grid = new WeatherGrid(new WeatherRect(-2,-3,length+2,length*slope+3), .125f, 600000);
        float rise = slope * length;
        grid.PaintConvex([new Vec2(0,-1),new Vec2(length,rise-1),new Vec2(length,rise),new Vec2(0,0)], snowSurfaceId:1);
        grid.Seal();
        var field = new SnowField(SnowTopology.Build(grid));
        field.Initialize(.4f,160);
        return field;
    }

    private static void Surface()
    {
        using var atlas = new SnowProfileAtlas(null);
        using var mesh = new SnowChainMesh(null);
        int mismatch = 0, sampled = 0;
        for (int j = 16; j < 91; ++j)
        {
            var small = Field((j + .5f) / 25f,0);
            atlas.Bind(small.Topology);
            mesh.Build(small.Topology,atlas,small);
            if (mesh.VertexCount == 0) throw new InvalidOperationException($"Missing segment at span {j}");
            ++sampled;
            Vector4 segment = mesh.CpuVertices[0].SegRangeAndAtlas;
            // A too-long mesh gets clipped at chunk end. Use the actual bed
            // length to count the texels sampled per metre on that segment.
            float length = small.Topology.ChainSegments(0)[0].ArcLength;
            if (MathF.Abs(length * segment.Z - small.Count) >= .001f) ++mismatch;
        }
        Check(sampled == 75 && mismatch == 0, $"half-cell spans with mesh/field count mismatch={mismatch}/{sampled}");

        foreach (float grade in new float[] { 0,16.7f,28.3f })
        {
            float slope = MathF.Tan(grade * MathF.PI / 180);
            var field = Field(100,slope);
            atlas.Bind(field.Topology);
            atlas.SyncFromField(field);
            mesh.Build(field.Topology,atlas,field);
            int i = SnowProfileAtlas.MaxNodesPerRow;
            var node = field.Topology.Nodes[i];
            var bed = new Vec2(node.X,node.GroundY);
            double Mass()
            {
                double m = field.Flights.Mass + field.Flights.Exported;
                for(int j=0;j<field.Count;j++) m+=field.Mass(j);
                return m;
            }
            double start = Mass(), carried = 0;
            float old = field.HBack[i];
            float Cut(bool prediction)
            {
                float drop = field.StampWheel(bed,.38f,.72f,31392,0,0,.26f,Step,false,prediction,out var payload,
                    resolvedTyre:true);
                carried += payload.Mass;
                return drop;
            }
#if !BASE_API
            field.BeginProfileTick();
#endif
            float drop = Cut(false);
            float tread = field.HTread[i];
            Check(drop > .1f && old-field.HBack[i] >= (old-tread)*.9f,
                $"grade={grade} plastic drop back={old-field.HBack[i]:F5} tread={old-tread:F5}");
            int seam = 2*atlas.Width + SnowProfileAtlas.PadTexels;
            float At(float phase)
            {
#if BASE_API
                // The baseline uploads the latest field regardless of draw fraction.
                atlas.SyncFromField(field);
#else
                atlas.SyncFromField(field,null,phase);
#endif
                return atlas.CpuAtlasData[seam].ToVector4().Y / node.InvNormalY;
            }
            float startY = At(0), midY = At(.5f), endY = At(1);
            Check(MathF.Abs(startY-old)<.0005f && MathF.Abs(midY-(old+tread)*.5f)<.0005f
                && MathF.Abs(endY-tread)<.0005f && field.HTread[i]==tread,
                $"grade={grade} atlas phases 0/.5/1={startY:F5}/{midY:F5}/{endY:F5}, support={tread:F5}");
            At(.75f);
#if !BASE_API
            field.BeginProfileTick();
#endif
            atlas.SyncFromField(field,new WeatherRect(-1,-1,1,1));
            atlas.SyncFromField(field,new WeatherRect(node.X-1,node.GroundY-1,node.X+1,node.GroundY+1));
            int a = i + SnowProfileAtlas.PadTexels;
            int b = seam;
            var left = atlas.CpuAtlasData[a].ToVector4();
            var right = atlas.CpuAtlasData[b].ToVector4();
            Check(left == right && MathF.Abs(right.Y - tread * node.InvNormalY) < .0005f,
                $"grade={grade} seam and re-entry, atlas Y={right.Y:F5}");
            var copy = new SnowField(field.Topology);
            for (int p=0;p<field.Pages;p++) copy.RestorePage(p,field.CapturePage(p));
            for (int j=0;j<120;j++) { field.StepGravity(default,Step); copy.StepGravity(default,Step); }
            double error = Mass()+carried-start;
            Check(field.HTread.AsSpan().SequenceEqual(copy.HTread) && field.HBack.AsSpan().SequenceEqual(copy.HBack)
                && field.HTread[i] < old-.1f && Math.Abs(error)<1e-6,
                $"grade={grade} 120 ticks unload/snapshot tread={field.HTread[i]:F5} mass error={error:G5}");

            var original = new SnowField(field.Topology);
            original.Initialize(.4f,160);
            field.Adopt(original,false,0);
            Cut(true);
            float predicted = field.DisplayHeight(i,true);
            for(int j=0;j<36;j++) field.StepClientPredictionDecay(Step);
            float drift = field.DisplayHeight(i,true)-predicted;
            Check(MathF.Abs(drift)<.0001f, $"grade={grade} delayed first LOG at tick zero, rise={drift:F6}");
            for(int j=0;j<240;j++) field.StepClientPredictionDecay(Step);
            Check(!field.HasActivePrediction,"timeout clears rejected contact");
        }
    }

    private static void Suspension()
    {
        var spring = new WheelSpring { Rest=.52f,MaxTravel=.8f,BumpLength=.17f,Support=1 };
        WheelSupportSolver.SetRates(ref spring,3200,3200,1.55f,1,.6f,.78f,3.5f,9.81f,4);
        float Force(float length) { spring.Length=length; return spring.Load(0,-1,1f/3200,Step); }
        float lower=Force(.519999f), upper=Force(.520001f);
        Check(lower>0 && MathF.Abs(upper-lower)<10, $"touchdown -1m/s across 2um {lower:F2}/{upper:F2} N");
        float part = Force(.53f);
        Check(part>0 && part<upper, $"partial contact at 10mm gap={part:F2} N");
        Check(Force(.55f)==0 && spring.Load(0,1,1f/3200,Step)==0, "free droop, no tensile force");
        var world = new World(new Vector2(0,-9.81f));
        var ground = new Body { BodyType=BodyType.Static };
        world.Add(ground,false);
        ground.CreateFixture(new EdgeShape(new Vector2(20,0),new Vector2(-20,0)){Radius=0},Category.Cat1,Category.All);
        var chassis = new Body {BodyType=BodyType.Dynamic};
        var other = new World(world.Gravity);
        other.Add(chassis,false);
        chassis.Position=new Vector2(0,1.45f);
        chassis.Mass=9600;
        chassis.Inertia=48000;
        var state = new TrackedDriveState();
        state.Reset();
        var spec = SnowDrive.Spec();
        var damage = new VehicleDamageState(1,1,1,1,1);
        WheeledDynamics.Step(chassis,1,1,false,world,in spec,in damage,new GroundProbe(),0,1,Step,ref state,out var telemetry,false,1);
        Check(telemetry.TotalLoad==0,$"foreign Farseer world load={telemetry.TotalLoad:F2} N");
#if !BASE_API
        WheelContact[] contacts = [new WheelContact {Load=30000, Compression=.14f}];
        float Height(byte mask,float alpha) =>
            TruckVisualPose.SuspensionOffset(0,contacts,mask,0,.52f,.10f,100,2,alpha);
        Check(Height(1,0)==2 && MathF.Abs(Height(1,.5f)+1)<.0001f && MathF.Abs(Height(1,1)+4)<.0001f
            && Height(0,.5f)==6 && Height(0,1)==10,"local wheel interpolation through contact and lift-off");
        float packed=TruckVisualPose.SuspensionOffset(1,default,0,255UL<<8,.52f,.10f,100,0,1);
        Check(MathF.Abs(packed+42)<.0001f,"replica decodes packed compression on correct axle");
#endif
    }

    private static int Main()
    {
        CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
        ConvertUnits.SetDisplayUnitToSimUnitRatio(100);
        Suspension();
        Surface();
        return failures==0 ? 0 : 1;
    }
}
