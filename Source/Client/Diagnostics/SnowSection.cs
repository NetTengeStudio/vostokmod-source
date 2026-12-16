#if SNOW_RD
using System;
using System.IO;
using System.Collections.Generic;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Barotrauma;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;
namespace Vostok.Diagnostics;

internal static partial class GpuPipelineProbe
{
    private static double[] reference;
    internal static void ReferenceMass(SnowField field)
    {
        reference=new double[field.Count];
        for(int i=0;i<reference.Length;i++) reference[i]=field.Mass(i);
    }

    private static void SnowSection(Camera cam,int w,int h,int cx,int cy,Color[] clean,Color[] mask,bool vehicle)
    {
        if(w<640 || h<360) throw new InvalidDataException("640 x 360 required");
        var field=stage1Pass1Snow;
        int left=Math.Clamp((vehicle?w/2:cx)-320,0,w-640),top=Math.Clamp((vehicle?h/2:cy)-180,0,h-360);
        var origin=new Vector2(left,top);
        Vector2 Screen(Vector2 p)=>cam.WorldToScreen(p)*new Vector2(w/(float)GameMain.GraphicsWidth,h/(float)GameMain.GraphicsHeight)-origin;
        var frame=WeatherMap.DrawFrame;
        float units=WeatherService.UnitsPerMetre;
        float ppm=Screen(frame+Vector2.UnitX*units).X-Screen(frame).X;
        string stem=Path.Combine(activeDir,activeTag);
        void Crop(Color[] pixels,string name)
        {
            Color[] dst=new Color[640*360];
            for(int y=0;y<360;y++) Array.Copy(pixels,(top+y)*w+left,dst,y*640,640);
            for(int i=0;i<dst.Length;i++) dst[i].A=255;
            SavePngAsync(stem+name+".png",640,360,dst);
        }
        Crop(clean,"_raw"); Crop(mask,"_pass1");
        var boxes=new List<float[]>();
        var ch=Character.Controlled;
        if(!vehicle && ch!=null)
        {
            var offset=(ch.Submarine?.Position??Vector2.Zero)-WeatherMap.Frame;
            foreach(var kind in new[]{LimbType.LeftFoot,LimbType.RightFoot})
            {
                var body=ch.AnimController?.GetLimb(kind)?.body?.FarseerBody;
                if(body==null || !SnowContacts.ReadBodySole(body,offset,units,out var sole,out var heel,out var toe,out _,false)) continue;
                var bottom=Screen(frame+new Vector2(sole.X,sole.Y)*units);
                boxes.Add(new[]{bottom.X,bottom.Y,(toe.X-heel.X)*ppm,2*(body.Position.Y*FarseerPhysics.ConvertUnits.ToDisplayUnits(1f)+offset.Y-sole.Y*units)*ppm/units,sole.X,sole.Y});
            }
        }
        var rows=new float[field.Count][];
        for(int i=0;i<rows.Length;i++)
        {
            ref readonly var n=ref field.Topology.Nodes[i];
            var p=Screen(frame+units*new Vector2(n.X,n.GroundY));
            rows[i]=new float[]{n.ChainId,n.X,n.GroundY,field.Depth(i),field.TreadDepth(i),field.FrontDepth(i),
                p.X,p.Y,field.Supported(i)?1:0,(float)field.Mass(i),field.FrontMask[i],field.Crust[i]};
        }
        // Integrated 1D continuity residual. Unresolved vertical sources (flights,
        // shovel, rain) contribute too. Clear the integral at each chain boundary.
        var flux=new double[field.Count];
        if(reference?.Length==field.Count)
            for(int i=0;i<flux.Length;i++)
                flux[i]=(field.Topology.Nodes[i].LocalIndex==0?0:flux[i-1])+reference[i]-field.Mass(i);
        File.WriteAllText(stem+"_section.json",JsonSerializer.Serialize(new{left,top,ppm,boxes,rows,flux}));
    }
}
#endif
