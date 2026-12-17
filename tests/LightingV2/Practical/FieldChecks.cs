using System; using System.IO; using System.Reflection; using System.Linq;
using Microsoft.Xna.Framework; using Vostok.Core; using Vostok.Weather; using Vostok.Weather.Snow;
using Vostok.Rendering.LightingV2;
class FieldChecks {
 static void Need(bool b,string e) {if(!b)throw new Exception(e);}
 internal static void Run(string[] a) {
    var g=new WeatherGrid(new WeatherRect(-8,-5,8,7),.4f,8192);
    var room=new WeatherRect(-2.024f,-1.03f,2.035f,1.175f);
    g.Paint(room,false,true);g.Paint(new WeatherRect(-2.01f,-1.03f,2.035f,-.57f),true,false);
    g.Paint(new WeatherRect(-2.024f,-1.03f,-1.55f,1.175f),true,false);
    g.Paint(new WeatherRect(1.57f,-1.03f,2.039f,1.175f),true,false);
    g.Paint(new WeatherRect(-2.024f,.74f,-.56f,1.175f),true,false);
    g.Paint(new WeatherRect(.56f,.74f,2.035f,1.175f),true,false);
    int gate=g.AddGate(new WeatherRect(-.59f,.73f,.59f,1.177f));
    var porch=new WeatherRect(-6,2,-3,3.8f);g.Paint(porch,false,true);
    g.Seal();g.SetPenetration(3.2f);
    Need(g.HasRoomAir(room) && !g.HasRoomAir(porch),"actual room / open porch classification");
    var snow=new SnowField(SnowTopology.Build(g)); snow.Initialize(.09f,180);
    double mass=snow.TotalMass;
    var state=new WeatherState{Wind=new Vec2(9,.3f),Visibility=70,Gustiness=.5f,Drifting=.4f,Snowfall=.4f};
    var flow=new WeatherAirflow();flow.PlaceStation(g,state.Wind);flow.Step(state.Wind,.033f);
    var field=new WeatherViewField(); field.Prepare(snow,new WeatherRect(-5,-3,5,4),128,state,flow);
    Need(field.CurrentFor(g,flow),"unprepared field");
    int nRoom=0,leak=0,air=0,edge=0,edgePositive=0,porchTotal=0,porchClear=0;
    for(int y=0;y<field.Height;y++)for(int x=0;x<field.Width;x++){
      float wx=field.Bounds.Left+(x+.5f)*(field.Bounds.Right-field.Bounds.Left)/field.Width;
      float wy=field.Bounds.Top-(y+.5f)*(field.Bounds.Top-field.Bounds.Bottom)/field.Height;
      int v=(int)field.Pixels[y*field.Width+x]&255;
      if(room.Contains(wx,wy)){nRoom++;if(v>0)leak++;}
      if(porch.Contains(wx,wy)) {porchTotal++; if(v>0)porchClear++;}
      if(wx>3&&wx<4&&wy>1&&wy<2&&v>0)air++;
      if(wx>room.Right && wx<room.Right+.33f && wy>-.64f && wy<.61f && g.SegmentClear(new(wx,wy),new(wx,wy))){edge++;if(v>0)edgePositive++;}
    }
    Need(porchTotal>10&&porchTotal==porchClear,"false indoor fog cut on a porch");
    Need(air>10 && nRoom>10&&leak==0&&edge>0&&edgePositive==edge,"shelter/outer edge "+(air,nRoom,leak,edge,edgePositive));
    g.SetGate(gate,true);g.RefreshGates();g.Settle(1);
    Need(!field.CurrentFor(g,flow),"stale after topology");
    field.Prepare(snow,new WeatherRect(-5,-3,5,4),128,state,flow);
    int opened=0;
    for(int y=0;y<field.Height;y++)for(int x=0;x<field.Width;x++){
      float wx=field.Bounds.Left+(x+.5f)*(field.Bounds.Right-field.Bounds.Left)/field.Width;
      float wy=field.Bounds.Top-(y+.5f)*(field.Bounds.Top-field.Bounds.Bottom)/field.Height;
      if(room.Contains(wx,wy) && (field.Pixels[y*field.Width+x]&255)>0)opened++;
    }
    Need(opened>0&&snow.TotalMass==mass,"open and mass conservation");
    var gust=default(AirAtlasV2); Need(AirAtlasV2.Try(field.Bounds,field.Width,field.Height,512,512,out var map) &&
      AirAtlasV2.Try(field.GustBounds,field.GustWidth,field.GustHeight,129,129,out gust),"map");
    Need(Math.Abs((field.Bounds.Top*map.Map.Y+map.Map.W))<1e-5 &&
      Math.Abs(field.GustBounds.Right*gust.Map.X+gust.Map.Z-gust.Window.Z)<1e-5,"map affine");
    var d1=ArcticAirV2.Phase(25300000.125,.095); var d2=ArcticAirV2.Phase(25300000.130,.095);
    Need(d2>d1,"lost long wind phase");
    Console.WriteLine($"PASS actual WeatherGrid/WeatherViewField: {nRoom} sealed, {leak} leakage; {edgePositive}/{edge} exact geometric exterior rim visible, {opened} interior samples admitted after real gate opens. Open pressure-hull porch {porchClear}/{porchTotal}; grid/gust active {field.Width}x{field.Height}/{field.GustWidth}x{field.GustHeight}, station mass unchanged ({mass}), double phase Δ{d2-d1:G4}.");
    long start=GC.GetAllocatedBytesForCurrentThread();
    for(int q=0;q<64;q++)field.Prepare(snow,new WeatherRect(-5,-3,5,4),128,state,flow);
    long allocated=GC.GetAllocatedBytesForCurrentThread()-start;Need(allocated==0,"steady managed allocations "+allocated);
    Console.WriteLine("PASS 64 unchanged-grid production Prepare calls: 0 managed B (not frame GPU timing).");
    if(a.Length==2) {
      // The physical source and the actual filtered presentation bank share a seed, trajectory clock and aperture.
      // Compare IDs, not slot order. No new particles are inserted to meet an image threshold.
      const int cap=2048; const uint seed=7735;const float dt=1f/60;
      g.SetGate(gate,false);g.RefreshGates();g.Settle(2);
      state.Snowfall=.88f;state.Drifting=.65f;state.WindSpeed=state.Wind.Length();state.Temperature=-29;state.Cloud=.87f;
      var view=new WeatherRect(-6,-3,6,5); using var bank=new WeatherParticles(cap,seed);
      var unmasked=new SnowVolume(cap-Math.Min(768,cap/12),seed);
      var actual=new SnowParticle[cap];var raw=new SnowParticle[cap];
      long[] previous=null;
      for(int tick=0;tick<99;tick++){
        bank.Step(state,tick*dt,dt,cap,view,snow,flow); unmasked.Advance(state,dt,unmasked.Capacity,view,flow);
        if(tick<96)continue;
        int n=bank.Collect(state,view,cap,actual), total=unmasked.Collect(view,raw,0,0,_=>1);
        var ids=actual.AsSpan(0,n).ToArray().Select(p=>p.StableId).ToArray();Need(ids.Distinct().Count()==n,"duplicate ID");
        int retainedRaw=0; foreach(var src in raw.AsSpan(0,total))if(Array.IndexOf(ids,src.StableId)>=0)retainedRaw++;
        int common=previous==null?0:previous.Intersect(ids).Count();Need(n>15 && total>=retainedRaw && (previous==null||common>10),"population control");
        using var bw=new BinaryWriter(File.Create(Path.Combine(a[1],$"population-{tick}.bin"))); bw.Write(n);bw.Write(total);bw.Write(total-retainedRaw);bw.Write(common);
        foreach(var p in actual.AsSpan(0,n)){
          bw.Write(p.StableId);bw.Write(p.Relative.X);bw.Write(p.Relative.Y);bw.Write(p.ShutterVector.X);bw.Write(p.ShutterVector.Y);
          bw.Write(p.Size);bw.Write(p.Alpha);bw.Write(p.Layer);bw.Write(p.Variant);
        }
        Console.WriteLine($"PASS WeatherParticles.Collect tick {tick}: candidate atmospheric={total}, rejected identities={total-retainedRaw}, accepted incl drift={n}, common with prior tick={common}.");
        previous=ids;
      }
    }
    var atlas=(Color[])typeof(WeatherPainter).GetMethod("BuildFlakeAtlas",BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,null);
    using var file=new BinaryWriter(File.Create(a[0]));foreach(var px in atlas){file.Write(px.R);file.Write(px.G);file.Write(px.B);file.Write(px.A);}
    Need(atlas.Any(x=>x.A>240) && atlas.Any(x=>x.A==0),"flake material");
    Console.WriteLine($"PASS exported {atlas.Length} texels from actual WeatherPainter.BuildFlakeAtlas.");
 }
}
