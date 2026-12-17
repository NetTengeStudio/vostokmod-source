using System.Reflection;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
// Export real CPU-computed full-screen vertex layout, subpixel phases and rolled world matrices.
// Numerical tests recover their independent analytic contour from O,B1,B2, not this output.
internal static class GeometryFixtures {
    internal static void Emit(Assembly mod,string dir) {
        const string ns="Vostok.Rendering.LightingV2.";const BindingFlags f=BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Instance|BindingFlags.Static;
        var quad=(VertexPositionTexture[])mod.GetType(ns+"LightingGpuV2",true).GetField("corners",f).GetValue(null);
        var decl=VertexPositionTexture.VertexDeclaration;var elems=decl.GetVertexElements();
        if(quad.Length!=4||decl.VertexStride!=20||elems.Length!=2||elems[0].Offset!=0||elems[0].VertexElementFormat!=VertexElementFormat.Vector3||
           elems[1].Offset!=12||elems[1].VertexElementFormat!=VertexElementFormat.Vector2)throw new Exception("compiled host fullscreen vertex ABI");
        using(var file=new BinaryWriter(File.Create(Path.Combine(dir,"quad.p3t2"))))foreach(var v in quad) {
            file.Write(v.Position.X);file.Write(v.Position.Y);file.Write(v.Position.Z);file.Write(v.TextureCoordinate.X);file.Write(v.TextureCoordinate.Y);
        }
        var offsets=(Vector2[])mod.GetType(ns+"ShadowStage",true).GetField("Samples",f).GetValue(null);
        var views=new List<object>();var lv=mod.GetType(ns+"LightView",true);var ctor=lv.GetConstructors(f).Single(c=>c.GetParameters().Length>1);
        var proj=mod.GetType(ns+"ShadowGeometry",true).GetMethod("Project",f);var pt=ctor.GetParameters();
        foreach(var (w,h,zoom,roll) in new[]{(173,113,1.27,.13),(129,191,.87,-.102)})
        foreach(double phase in new[]{0.0,.31,.72}) {
            float co=(float)Math.Cos(roll),si=(float)Math.Sin(roll);var u=new Vector2(co,si)*(float)(w/(21*zoom));var v=new Vector2(si,-co)*(float)(h/(21*zoom));var o=new Vector2((float)(phase/21),.11f)-.5f*(u+v);
            object[] args=pt.Select(p=>p.ParameterType.IsValueType?Activator.CreateInstance(p.ParameterType):null).ToArray();
            args[0]=(ulong)1;args[1]=w;args[2]=h;args[5]=o;args[6]=u;args[7]=v;args[8]=new Vector4(-24,-24,24,24);var l=ctor.Invoke(args);
            object[] call={l,Matrix.Identity};if(!(bool)proj.Invoke(null,call))throw new Exception("actual production matrix rejected valid view");
            var m=(Matrix)call[1];views.Add(new{w,h,phase,origin=new[]{o.X,o.Y},du=new[]{u.X,u.Y},dv=new[]{v.X,v.Y},
                matrix=new[]{new[]{m.M11,m.M12,m.M13,m.M14},new[]{m.M21,m.M22,m.M23,m.M24},new[]{m.M31,m.M32,m.M33,m.M34},new[]{m.M41,m.M42,m.M43,m.M44}}});
        }
        File.WriteAllText(Path.Combine(dir,"geometry.json"),JsonSerializer.Serialize(new{views,offsets=offsets.Select(v=>new[]{v.X,v.Y})}));
    }
}
