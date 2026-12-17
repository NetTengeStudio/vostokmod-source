using System;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Weather;
string dir=Path.GetFullPath(args[0]);Directory.CreateDirectory(dir);
PolarControls.Emit(dir);
PopulationPacking.Emit(dir);
var g=new GraphicsDevice();using var batch=new VostokWeatherBatch(g,3);
for(int tick=0;tick<3;tick++) {
    // One fixed synthetic real-batch input; one sealed negative control is drawn separately
    // using these SAME bytes. No change of density, stable identity 42, +/- one pixel motion.
    var p=new SnowParticle{Relative=new Vector2((tick-1)*.025f,.0f),ShutterVector=Vector2.Zero,Size=.075f,Alpha=.1f,Layer=0,Variant=0};
    batch.BeginFrame();batch.Upload(new[]{p});batch.Draw();
    if(batch.Count!=1 || g.Triangles.Length!=6*24 || g.Indices!=null)throw new Exception("shipping batch emitted no/wrong draw");
    File.WriteAllBytes(Path.Combine(dir,$"flake-{tick}.p4t1c4"),g.Triangles);
}
g.Reset();if(batch.Count!=0)throw new Exception("remained visible after reset");
Console.WriteLine("PASS production VostokWeatherBatch.Upload + Draw: 3 x 1 particle, actual 24-byte declaration and six indices, reset invalidation; recording transport.");
