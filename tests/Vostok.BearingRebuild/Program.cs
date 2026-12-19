using System;
using System.Reflection;
using FarseerPhysics;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

internal static class BearingChecks
{
    const BindingFlags StaticPrivate = BindingFlags.Static | BindingFlags.NonPublic;
    const float Dt = 1f / 60, X = 3.17f;
    static void Check(bool ok, string detail) { if (!ok) throw new Exception(detail); }

    static SnowField Field(float snow, uint epoch)
    {
        var grid = new WeatherGrid(new WeatherRect(-12, -6, 12, 12), .125f, 160000);
        grid.PaintConvex([new(-10,-1), new(10,-1), new(10,0), new(-10,0)], snowSurfaceId:1);
        grid.Seal();
        var field = new SnowField(SnowTopology.Build(grid)) { TopologyEpoch = epoch };
        field.Initialize(snow, 160);
        return field;
    }

    static void Profile()
    {
        // The narrow old valley is not a vertex of the new replacement.
        Check(SnowContacts.PreloadShift(true,-.4f,true,.35f,0f,.3f,.44f)==-.4f &&
              SnowContacts.PreloadShift(true,-.4f,true,.35f,.3f,.3f,.44f)==.35f &&
              MathF.Abs(SnowContacts.PreloadShift(true,-.4f,true,.35f,.15f,.3f,.44f)+.025f)<1e-5f &&
              SnowContacts.PreloadShift(true,-.4f,true,0,.3f,.3f,.44f)==0f, "opposite cold seam overrode installed endpoint");
        var h = new SnowBearingHistory();
        Vec2[] old = [new(0,.40f),new(.43f,.04f),new(1,.40f)];
        h.Remember(old,[0f,0f,0f],[0],[3]);
        Vec2[] merged = [new(0,.70f),new(.65f,.70f),new(1,.70f)];
        float[] bed=[0f,0f,0f], cap=[.70f,.70f,.70f]; int[] starts=[0], counts=[3];
        int n=h.Refine(merged,bed,cap,starts,counts,1,.01001f);
        Check(n==4 && h.Refined[1].X==.43f,"old interior knot lost to a coarse chord");
        Check(h.Limit(h.Refined,h.RefinedGround,h.RefinedStarts,h.RefinedCounts,1,h.RefinedVisible),"transition should be settling");
        float valley=h.Refined[1].Y, left=h.Refined[0].Y, right=h.Refined[n-1].Y;
        Check(MathF.Abs(valley-.042f)<.00001f && MathF.Abs(left-.402f)<.00001f && MathF.Abs(right-.402f)<.00001f,
              $"growing snow dropped a bank or bridged a valley: {left} / {valley} / {right}");
        // Raycast the production CreateFixture output, including both banks.
        var w=new World(Vector2.Zero);
        var body=w.CreateBody(Vector2.Zero,0,BodyType.Static);
        float scale=ConvertUnits.ToSimUnits(100f);
        Check(SnowContacts.BuildBearingFixtures(body,h.Refined,h.RefinedGround,h.RefinedStarts,h.RefinedCounts,[false],1,null,100f)==1,
              "transition fixture rejected");
        w.Step(Dt);
        float Hit(float x) { float y=float.NaN;
            w.RayCast((fix,p,normal,frac)=>{y=p.Y/scale;return frac;},new Vector2(x,1)*scale,new Vector2(x,-.1f)*scale,Barotrauma.Physics.CollisionWall);
            return y; }
        Check(Hit(.001f)>.400f && MathF.Abs(Hit(.43f)-.042f)<.0001f && Hit(.999f)>.400f,"native transition ray lost a bank");
        h.Remember(h.Refined.AsSpan(0,n),h.RefinedGround.AsSpan(0,n),h.RefinedStarts.AsSpan(0,1),h.RefinedCounts.AsSpan(0,1));
        for(int frame=0; frame<345;frame++)
        {
            merged=[new(0,.70f),new(.65f,.70f),new(1,.70f)];
            n=h.Refine(merged,bed,cap,starts,counts,1,.01001f);
            var p=n>0?h.Refined:merged;var g=n>0?h.RefinedGround:bed;var v=n>0?h.RefinedVisible:cap;
            var st=n>0?h.RefinedStarts:starts;var ct=n>0?h.RefinedCounts:counts;
            h.Limit(p,g,st,ct,1,v);
            h.Remember(p.AsSpan(0,ct[0]),g.AsSpan(0,ct[0]),st.AsSpan(0,1),ct.AsSpan(0,1));
            Check(ct[0]<=4 && p[0].Y>=left-.00001f && p[ct[0]-1].Y>=right-.00001f,"banks fell or unbounded knot growth");
        }
        Check(n==0 && MathF.Abs(merged[0].Y-.70f)<.00001f,"obsolete knots did not retire at convergence");
        Console.WriteLine($"native retessellation banks={left:F3}/{right:F3}m, valley={valley:F3}m, temporary knot retired");
        h.Remember([new(0,.40f),new(1,.40f)], [0f,0f], [0],[2]);
        Vec2[] down = [new(0,.20f),new(1,.20f)];
        Check(h.Limit(down,[0f,0f],[0],[2],1,[.65f,.65f]) && MathF.Abs(down[0].Y-.388f)<1e-6f,
              "an intact snow layer sank by more than 12mm");
        down = [new(0,.02f),new(1,.02f)];
        h.Limit(down,[0f,0f],[0],[2],1,[.04f,.04f]);
        Check(down[0].Y == .04f,"drop limiter left invisible midair floor");
        Vec2 ghost = SnowContacts.TransitionGhost(new(2,.41f),new(1,.4f),new(0,0));
        Check(ghost.X==2f && ghost.Y==.41f,"ghost shot above target crest");
        // The upper of two stacked decks cannot be borrowed by a lower/hatch run.
        h.Remember([new(0,3.8f),new(.5f,3.8f),new(1,3.8f)], [3f,3f,3f], [0],[3]);
        Vec2[] lower = [new(0,.9f),new(.5f,.9f),new(1,.9f)];
        h.Limit(lower,[0f,0f,0f],[0],[3],1);
        Check(lower[1].Y == SnowBearingHistory.MaxRise,"stole other deck height");
        h.Clear();
        Vec2[] otherMap = [new(0,14f),new(1,14f)];
        h.Limit(otherMap,[12f,12f],[0],[2],1);
        Check(MathF.Abs(otherMap[0].Y-12.002f)<1e-5f,"new map rose through old world");
        Console.WriteLine($"old interior trough=40mm; new chord at old trough={1000*valley:F3}mm; stacked layers isolated");
    }

#if CLIENT
    // Read the same HalfVector4 cache that is uploaded for ChainCoverPS, not
    // DisplayHeight or a second local copy of the shader packing calculation.
    static Vector4 Packed(SnowProfileAtlas atlas, SnowField f, int id)
    {
        atlas.SyncFromField(f);
        var node = f.Topology.Nodes[id];
        int local = node.LocalIndex;
        var chunk = atlas.Chunks[atlas.ChainChunkStart(node.ChainId) + local / SnowProfileAtlas.MaxNodesPerRow];
        Check(atlas.TryReadPackedRows(f, node.ChainId, chunk.RowIndex * SnowProfileAtlas.RowsPerChunk,
              out var h, out _), "atlas read failed");
        return h[SnowProfileAtlas.PadTexels + local - chunk.NodeOffset].ToVector4();
    }
#endif

    static bool Touching(Body body)
    {
        for(var edge=body.ContactList;edge!=null;edge=edge.Next)
            if(edge.Contact.IsTouching && SnowContacts.OwnsSupportBody(edge.Other)) return true;
        return false;
    }

    static void Main()
    {
        Profile();
        var world = new World(new Vector2(0,-9.81f));
        var t = typeof(SnowContacts);
        t.GetField("boundWorld",StaticPrivate)!.SetValue(null,world);
        var ensure = t.GetMethod("EnsureChunk",StaticPrivate)!;
        float scale = ConvertUnits.ToSimUnits(100f);
        int step = 0;
        bool Ensure(SnowField f,int bucket=0,bool preload=false) => (bool)ensure.Invoke(null,[f,null,Vector2.Zero,bucket,step*(double)Dt,100f,8f,preload])!;
        void Begin() { ++step; SnowContacts.BeginNativeStep(); }
        float Ray(float x)
        {
            float height = float.NaN;
            world.RayCast((fx,p,n,frac) => {
                if (!SnowContacts.OwnsSupportBody(fx.Body)) return -1;
                height = p.Y/scale; return frac;
            },new Vector2(x,2)*scale,new Vector2(x,-.1f)*scale,Barotrauma.Physics.CollisionWall);
            return height;
        }

        var f = Field(.20f,1);
        for (int i=0;i<110;i++) {Begin();Ensure(f);world.Step(Dt);}
#if CLIENT
        int hotNode = f.FindGround(new(X, 0), .1f, .1f);
        float hotX = f.Topology.Nodes[hotNode].X;
        using (var atlas = new SnowProfileAtlas(null))
        {
            atlas.Bind(f.Topology);
            Vector4 before = Packed(atlas, f, hotNode);
            f.Present(new SnowImpulse(SnowOp.Foot,0,1,new(hotX,0),.9f,.12f),20u);
            Begin(); Ensure(f); world.Step(Dt);
            Vector4 actual = Packed(atlas, f, hotNode);
            float ray = Ray(hotX);
            Check(f.DisplayHeight(hotNode,true) < .085f && MathF.Abs(ray-.20f)<.0001f &&
                actual.X == before.X && actual.Y == before.Y && actual.Z > before.Z &&
                actual.X >= actual.Y && ray <= actual.Y+.0001f, "passive HOT split material geometry from bearing");
            Console.WriteLine($"passive HOT: Farseer={ray:F4}, atlas tread={actual.Y:F4}, appearance request={f.DisplayHeight(hotNode,true):F4}, packing {before.Z:F3}->{actual.Z:F3}");
            f.ClearPresentation();
            Check(Packed(atlas,f,hotNode).Z == before.Z, "cosmetic press did not clear");
        }
        // A reliable increase can leave a negative smoothing residual even with no HOT.
        var smooth = Field(.20f,1);
        var more = new SnowField(smooth.Topology) { TopologyEpoch = 1 };
        more.Initialize(.60f,160);
        smooth.Adopt(more,true,21);
        using (var atlas = new SnowProfileAtlas(null))
        {
            atlas.Bind(smooth.Topology);
            Vector4 actual = Packed(atlas, smooth, hotNode);
            Check(smooth.DisplayHeight(hotNode,true)<.205f && actual.Y>.599f && actual.X>=actual.Y &&
                MathF.Abs(actual.Y-smooth.BearingDepth(hotNode))<.0005f, "smooth adoption cut below the new floor");
            Console.WriteLine($"smooth adoption: atlas={actual.Y:F4}, bearing target={smooth.BearingDepth(hotNode):F4}, appearance request={smooth.DisplayHeight(hotNode,true):F4}");
        }
#endif
        float baseY = Ray(X);
        Check(MathF.Abs(baseY-.20f)<.003f,$"missing baseline: {baseY}");
        var foot = world.CreateBody(new Vector2(X,baseY+.14f)*scale,0,BodyType.Dynamic);
        foot.CreateFixture(new CircleShape(.13f*scale,1),Barotrauma.Physics.CollisionCharacter,Barotrauma.Physics.CollisionWall);
        for (int i=0;i<60;i++) world.Step(Dt);
        Check(Touching(foot),$"idle passive passenger did not land y={foot.Position.Y/scale:F5} baseY={baseY} scale={scale} fall={foot.LinearVelocity.Y/scale} contacts={world.ContactCount}");
        var replacement = Field(.82f,2);
        // Same sampler coordinates but a new epoch forces full Farseer replacement.
        Begin(); bool rebuilt = Ensure(replacement);
        float first = Ray(X), maxRise = first-baseY, maxPassengerRise=0;
        Check(rebuilt && first>baseY && first-baseY<=.00201f,$"replacement jumped {first-baseY}");
        for(int i=0;i<32;i++) Ensure(replacement);
        Check(Ray(X)==first,"spent one native step's lift budget per reader");
        Ensure(replacement,-1,true);
        // Left neighbor is empty, but the center edge is still at .202 m.
        // Its first few centimetres must not become an .82 m wall.
        Span<Vec2> seamKnots=stackalloc Vec2[128]; Span<int> seamStarts=stackalloc int[4], seamCounts=stackalloc int[4];
        Span<bool> seamFlags=stackalloc bool[4];
        SnowBearingProfile.ExtractRuns(replacement,-8,0,seamKnots,seamStarts,seamCounts,seamFlags,out int rows);
        Check(rows==1,"missing flat seam");
        float seamX=seamKnots[seamStarts[0]+seamCounts[0]-1].X;
        float matching=Ray(seamX-.001f), centerLip=Ray(seamX+.001f), farEmpty=Ray(-2.2f);
        Check(MathF.Abs(matching-centerLip)<.001f && MathF.Abs(centerLip-first)<.0001f && farEmpty>.815f,
              $"preloaded neighbor ignored settling edge: near={matching}, far={farEmpty}, center={centerLip}");
        Console.WriteLine($"settling stream edge center={centerLip:F4}, adjacent={matching:F4}, far={farEmpty:F3}m");
        float lastFoot = foot.Position.Y/scale;
        world.Step(Dt);
        maxPassengerRise=MathF.Max(maxPassengerRise,foot.Position.Y/scale-lastFoot);
        lastFoot=foot.Position.Y/scale;
        for(int i=0;i<320;i++)
        {
            float previous=Ray(X);
            Begin(); Ensure(replacement); world.Step(Dt);
            float dy=Ray(X)-previous;
            maxRise=MathF.Max(maxRise,dy);
            float actual=foot.Position.Y/scale;
            maxPassengerRise=MathF.Max(maxPassengerRise,actual-lastFoot);lastFoot=actual;
            Check(dy<=.00201f && dy>=-.00001f,$"unbounded correction tick {i}: {dy}");
        }
        Check(MathF.Abs(Ray(X)-.82f)<.003f && maxPassengerRise<.018f && Touching(foot),
              $"idle body lost support or launched: {maxPassengerRise}");
        // A streamed unoccupied neighbor is not a local rebuild below the
        // seated body; preinstall a continuous runway rather than a .818m step.
        Begin(); Ensure(replacement,1,true); world.Step(Dt);
        float leftSeam=Ray(7.98f), rightSeam=Ray(8.10f);
        Check(MathF.Abs(leftSeam-.82f)<.003f && MathF.Abs(rightSeam-leftSeam)<.003f,
            $"empty preload created a physical cliff {leftSeam}->{rightSeam}");
        var occupied=world.CreateBody(new Vector2(-9f,.12f)*scale,0,BodyType.Dynamic);
        occupied.CreateFixture(new CircleShape(.13f*scale,1),Barotrauma.Physics.CollisionCharacter,Barotrauma.Physics.CollisionWall);
        world.Step(Dt);
        Begin();Ensure(replacement,-2,true);world.Step(Dt);
        Check(Ray(-9f)<=.0021f,"preload under another body snapped to full depth");
        Console.WriteLine($"streamed seam={leftSeam:F3}/{rightSeam:F3}m; cold occupied neighbor={Ray(-9f):F3}m");
        // Lower just ONE non-stride column. There was no vertex at this rut edge.
        var cut = Field(.82f,3);
        int id=cut.FindGround(new(X,0),.1f,.1f);
        if(cut.Topology.Nodes[id].LocalIndex%SnowBearingProfile.NodeStride==0) id++;
        float rutX = cut.Topology.Nodes[id].X;
        cut.SeedColumn(id,.04f,.04f,160);
        Begin(); Ensure(cut); world.Step(Dt);
        float visible=cut.BearingDepth(id), rut=Ray(rutX);
        Check(float.IsFinite(rut) && rut<=visible+.0001f,"invisible bearing across fine rut: "+rut);
        var empty=Field(0,4);Begin();Ensure(empty);world.Step(Dt);
        Check(float.IsNaN(Ray(X)),"removed snow/hatch retained a collidable bridge");
        Begin();Ensure(replacement);world.Step(Dt);
        Check(Ray(X)<=.0021f,"newly exposed run borrowed a removed peak");
        Console.WriteLine($"PASS offline Farseer rebuild: {baseY:F3}->{first:F3}m, max upward floor={maxRise*1000:F3}mm/step; max idle-body dy={maxPassengerRise*1000:F3}mm; rut support={rut:F4}m <= tread={visible:F4}m; empty run removed, re-entry bounded. No game executable.");
    }
}
