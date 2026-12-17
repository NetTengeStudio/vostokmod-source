using System;using System.IO;using System.Collections.Generic;using System.Linq;using Microsoft.Xna.Framework;using Microsoft.Xna.Framework.Graphics;using Vostok.Weather;
internal static class PopulationPacking { internal static void Emit(string d) {var dev=new GraphicsDevice();using var batch=new VostokWeatherBatch(dev,2048);
for(int tick=96;tick<99;tick++) {
 using var b=new BinaryReader(File.OpenRead(Path.Combine(d,$"population-{tick}.bin")));int n=b.ReadInt32();
 for(int k=0;k<3;k++)b.ReadInt32();
 var ps=new SnowParticle[n];var ids=new long[n];
 for(int i=0;i<n;i++){ids[i]=b.ReadInt64();ps[i]=new SnowParticle{Relative=new Vector2(b.ReadSingle(),b.ReadSingle()),ShutterVector=new Vector2(b.ReadSingle(),b.ReadSingle()),Size=b.ReadSingle(),Alpha=b.ReadSingle(),Layer=b.ReadByte(),Variant=b.ReadByte()};}
 batch.BeginFrame();batch.Upload(ps);batch.Draw();if(batch.Count!=n||dev.Triangles.Length!=n*6*24)throw new Exception("incomplete population draw");
 File.WriteAllBytes(Path.Combine(d,$"population-{tick}.p4t1c4"),dev.Triangles);
 // Map triangle runs to truth by their ACTUAL uploaded centre coordinates, not by replicating the emission sorting algorithm.
 var coord=new Dictionary<(float,float),long>();for(int i=0;i<n;i++)coord.Add((ps[i].Relative.X,ps[i].Relative.Y),ids[i]);
 using var record=new BinaryWriter(File.Create(Path.Combine(d,$"population-{tick}.ids")));
 for(int i=0;i<n;i++)record.Write(coord[(BitConverter.ToSingle(dev.Triangles,i*144),BitConverter.ToSingle(dev.Triangles,i*144+4))]);
 Console.WriteLine($"PASS {tick}: {n} actual particle input records -> {dev.Triangles.Length} actual indexed GPU bytes, IDs matched AFTER batch sort.");
}
} }
