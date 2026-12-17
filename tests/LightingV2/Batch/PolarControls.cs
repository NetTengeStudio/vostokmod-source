using System;
using System.IO;
using Microsoft.Xna.Framework;
using Vostok.Rendering.LightingV2;
internal static class PolarControls {
    internal static void Emit(string dir) {
        const int n=512; const float range=8;
        var polar=new ShadowPolar(n); var row=new Vector4[n]; Vector2 src=Vector2.Zero;
        ShadowEdge edge=new(new Vector2(1.7f,-3.5f),new Vector2(1.7f,3.5f));
        ShadowEdge pane=new(new Vector2(1.7f,-3.5f),new Vector2(1.7f,3.5f),1,.6f);
        ShadowEdge far=new(new Vector2(3.2f,-3.5f),new Vector2(3.2f,3.5f));
        var cases=new (string,ShadowEdge[])[]{("open",Array.Empty<ShadowEdge>()),("sealed",new[]{edge}),("pane",new[]{pane}),("second",new[]{pane,far}),("tip",new[]{new ShadowEdge(new Vector2(1.7f,-3.5f),new Vector2(1.7f,0f))})};
        var roof=new[]{new ShadowEdge(new Vector2(-20,5.12f),new Vector2(20,-4.88f))};
        if(!polar.Build(new Vector2(0,-1.8f),range,roof,row))throw new Exception("roof row");
        using(var file=new BinaryWriter(File.Create(Path.Combine(dir,"polar-roof.float4")))){foreach(var p in row){file.Write(p.X);file.Write(p.Y);file.Write(p.Z);file.Write(p.W);}}
        foreach(var (name,edges) in cases) {
            if(!polar.Build(src,range,edges,row))throw new Exception("production polar rejected "+name);
            using var bin=new BinaryWriter(File.Create(Path.Combine(dir,"polar-"+name+".float4")));
            foreach(var p in row){bin.Write(p.X);bin.Write(p.Y);bin.Write(p.Z);bin.Write(p.W);}
            if(name=="open" && row[0]!=new Vector4(1,1,0,1) || name=="sealed" && row[0].X is <.20f or >.22f || name=="pane" && row[0].Z!=.6f || name=="second" && (row[0].Z!=.6f || row[0].X is <.39f or >.41f))throw new Exception("unexpected real ordered polar crossings: "+name);
        }
        foreach(float invalid in new[]{float.NaN,float.PositiveInfinity,-2f,0f}) {
            if(polar.Build(src,invalid,Array.Empty<ShadowEdge>(),row)||Array.Exists(row,p=>p!=Vector4.Zero))throw new Exception("invalid source left trusted data");
        }
        var bad=new ShadowEdge(new Vector2(-1,0),new Vector2(1,0));if(polar.Build(src,8,new[]{bad},row)||Array.Exists(row,p=>p!=Vector4.Zero))throw new Exception("source on interface");
    }
}
