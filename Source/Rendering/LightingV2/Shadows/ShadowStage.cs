#if CLIENT
using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Weather;

namespace Vostok.Rendering.LightingV2;

internal static partial class LightingParts
{
    static partial void InstallShadow(ref IShadowV2 part) => part=new ShadowStage();
}
internal static partial class LightingExtraBindings
{
    static partial void Shadow(FxV2 fx,string tech,ref string textures,ref string values)
    {
        if (fx!=FxV2.ShadowMask2D) return;
        if (tech=="Zone") textures+=" SampleLoTex@0:PC SampleHiTex@1:PC";
        if (tech=="ShadowDebug") values+=" DebugSide:1";
    }
}

// Staging and shade write only the L2 private targets; neither borrows player LOS
// nor reads a finished game pixel back to the CPU. Native multiplication stays in L2.
internal sealed class ShadowStage : IShadowV2
{
    // Eight actual subpixel positions in screen pixels (origin at pixel centre).
    internal static readonly Vector2[] Samples = [new(1f/16,-3f/16),new(-1f/16,3f/16),
        new(5f/16,1f/16),new(-3f/16,-5f/16),new(-5f/16,5f/16),new(-7f/16,-1f/16),new(3f/16,7f/16),new(7f/16,-7f/16)];
    private static readonly ColorWriteChannels[] Channels=[ColorWriteChannels.Red,ColorWriteChannels.Green,ColorWriteChannels.Blue,ColorWriteChannels.Alpha];
    private readonly ShadowGeometry scene=new();
    private readonly ShadowEdge[] previousEdges=new ShadowEdge[ShadowGeometry.MaxEdges];
    private readonly LightEmitter[] previous=new LightEmitter[16];
    private readonly bool[] previousInvalid=new bool[16];
    private GraphicsDevice device;
    private DynamicVertexBuffer vertices;
    private Texture2D texture,flat;
    private readonly BlendState[] select=new BlendState[4];
    private BlendState addRgb;
    private ShadowPolar kernel;
    private Vector4[] payload;
    private int capacity,edgeCount=-1,lastCount;
    private WeatherGrid oldGrid;
    private uint geomRevision,snowRevision;
    private double oldX,oldY;
    private bool ready,disposed;
    private LightView prepared;
    public Texture2D Polar=>ready ? texture : null;

    private void Drop()
    {
        ready=false; oldGrid=null; prepared=default; lastCount=0;edgeCount=-1;
        vertices?.Dispose();vertices=null; texture?.Dispose();texture=null;flat?.Dispose();flat=null;
        foreach (var b in select) b?.Dispose();
        Array.Clear(select);addRgb?.Dispose();addRgb=null;kernel=null;payload=null;capacity=0;device=null;
    }
    private void Ensure(GraphicsDevice d,LightLimits limits)
    {
        if (d==device && kernel?.Bins==limits.AngularBins && capacity==limits.Lamps &&
            texture is {IsDisposed:false} && flat is {IsDisposed:false} && vertices is {IsDisposed:false}) return;
        Drop();
        try
        {
            device=d;capacity=limits.Lamps;
            kernel=new ShadowPolar(limits.AngularBins);
            payload=new Vector4[capacity*kernel.Bins];
            texture=new Texture2D(d,kernel.Bins,capacity,false,SurfaceFormat.Vector4);
            flat=new Texture2D(d,1,1,false,SurfaceFormat.Color);flat.SetData(new[]{new Color(128,128,255,255)});
            vertices=new DynamicVertexBuffer(d,VertexPositionTexture.VertexDeclaration,3*ShadowGeometry.MaxTriangles,BufferUsage.WriteOnly);
            for (int i=0;i<4;i++) select[i]=new BlendState{ColorSourceBlend=Blend.One,ColorDestinationBlend=Blend.Zero,
                AlphaSourceBlend=Blend.One,AlphaDestinationBlend=Blend.Zero,ColorWriteChannels=Channels[i]};
            addRgb=new BlendState{ColorSourceBlend=Blend.One,ColorDestinationBlend=Blend.One,ColorBlendFunction=BlendFunction.Add,
                AlphaSourceBlend=Blend.Zero,AlphaDestinationBlend=Blend.One,AlphaBlendFunction=BlendFunction.Add,
                ColorWriteChannels=ColorWriteChannels.Red|ColorWriteChannels.Green|ColorWriteChannels.Blue};
            if (texture.Format!=SurfaceFormat.Vector4 || flat.Format!=SurfaceFormat.Color) throw new InvalidOperationException("V2 optical data formats changed");
        }
        catch { Drop(); throw; }
    }
    internal static bool Valid(in LightEmitter l)
    {
        if (!ShadowPolar.Finite(l.Position)||!ShadowPolar.Finite(l.Aim)||!ShadowPolar.Finite(l.Power)||
            !float.IsFinite(l.Range)||l.Range<=0||l.Range>10000||!float.IsFinite(l.Radius)||l.Radius<=0||l.Radius>l.Range||
            !float.IsFinite(l.Height)||l.Height<0||l.Height>l.Range||!float.IsFinite(l.InnerCos)||!float.IsFinite(l.OuterCos)||
            l.InnerCos<l.OuterCos||l.InnerCos>1||l.OuterCos< -1||
            Math.Abs(l.Aim.LengthSquared()-1)>0.01f || (l.Side!=OpticSide.Exterior && l.Side!=OpticSide.Cabin)) return false;
        return l.Power.X>=0&&l.Power.Y>=0&&l.Power.Z>=0&&l.Power.X<=65504&&l.Power.Y<=65504&&l.Power.Z<=65504;
    }
    private static void Frame(Effect e,in LightView v)
    {
        e.Parameters["Uv00"].SetValue(v.Uv00);e.Parameters["UvDu"].SetValue(v.UvDu);e.Parameters["UvDv"].SetValue(v.UvDv);
    }
    private bool UpdateRows(in LightView v,ReadOnlySpan<LightEmitter> lamps)
    {
        var grid=v.Grid;
        var active=scene.Edges.AsSpan(0,scene.EdgeCount);
        uint snow=SnowRuntime.Field.Revision;
        bool common=oldGrid!=grid || oldX!=v.OriginX || oldY!=v.OriginY || geomRevision!=grid.LightGeometry.Revision ||
            snowRevision!=snow || edgeCount!=active.Length || !active.SequenceEqual(previousEdges.AsSpan(0,Math.Max(0,edgeCount)));
        bool upload=false;
        for (int i=0;i<capacity;i++)
        {
            var row=payload.AsSpan(i*kernel.Bins,kernel.Bins);
            if (i>=lamps.Length)
            {
                if (edgeCount<0 || i<lastCount) { row.Clear(); upload=true; }
                continue;
            }
            ref readonly var l=ref lamps[i];
            if (common || i>=lastCount || l.Id!=previous[i].Id || l.Position!=previous[i].Position ||
                l.Range!=previous[i].Range || scene.InSolid[i]!=previousInvalid[i])
            {
                if (scene.InSolid[i]) row.Clear();
                else kernel.Build(l.Position,l.Range,active,row); // failed interface/origin => invalid row
                upload=true;
            }
            previous[i]=l;previousInvalid[i]=scene.InSolid[i];
        }
        if (upload)
        {
            // Previous frame's data might still be a PS SRV. Never update a bound data surface.
            for (int i=0;i<16;i++) if (ReferenceEquals(device.Textures[i],texture)) device.Textures[i]=null;
            texture.SetData(payload);
        }
        if (common) active.CopyTo(previousEdges);
        edgeCount=active.Length;oldX=v.OriginX;oldY=v.OriginY;oldGrid=grid;geomRevision=grid.LightGeometry.Revision;snowRevision=snow;lastCount=lamps.Length;
        // IShadowV2 cannot change the producer's accepted inventory. Do not claim an
        // operational emitter with unknown transport (source inside/on a blocker).
        for (int i=0;i<lastCount;i++) if (payload[i*kernel.Bins].W==0) return false;
        return true;
    }
    private void Geometry(ILightGpu gpu,Effect fx,Matrix transform,BlendState blend,bool normals)
    {
        string technique=normals?"NormalGeometry":"MaskGeometry";
        fx.Parameters["WorldToClip"].SetValue(transform);
        for (int priority=0;priority<=5;priority++)
        for (int i=0;i<scene.BatchCount;i++)
        {
            ref readonly var b=ref scene.Batches[i];
            if (b.Count==0 || b.Mat.Priority!=priority) continue;
            if (normals)
            {
                fx.Parameters["NormalTex"].SetValue(b.Mat.Map??flat);
                fx.Parameters["Payload"].SetValue(new Vector4((int)b.Mat.Class/255f,b.Mat.Rough,b.Mat.Map==null?0:1,b.Mat.Hand));
                fx.Parameters["FaceN"].SetValue(b.Mat.N);fx.Parameters["Tangent"].SetValue(b.Mat.T);
            }
            else fx.Parameters["Payload"].SetValue(b.Mat.Mask);
            LightingGpuV2.ApplyGeometry(gpu,FxV2.ShadowMask2D,technique,blend);
            device.RasterizerState=RasterizerState.CullNone;device.DepthStencilState=DepthStencilState.None;
            device.SetVertexBuffer(vertices);
            device.DrawPrimitives(PrimitiveType.TriangleList,b.StartVertex,b.Count);
        }
    }
    private void Clear(Color colour) { device.BlendState=BlendState.Opaque;device.Clear(colour); }
    private Vector4 Row(int i,float radius,in LightView v)=>new((i+.5f)/capacity,1f/kernel.Bins,radius,v.Limits.PenumbraTaps);
    public bool Prepare(ILightGpu gpu,in LightView view,ReadOnlySpan<LightEmitter> lamps,ReadOnlySpan<LightFace> faces)
    {
        ready=false;
        if (disposed || gpu?.Device==null||view.Path==LightPath.NativeLdr||view.Grid==null||
            !double.IsFinite(view.OriginX)||!double.IsFinite(view.OriginY)||!ShadowGeometry.Project(in view,out Matrix clip)||
            lamps.Length>view.Limits.Lamps || faces.Length>ShadowGeometry.MaxFaces) return false;
        for (int i=0;i<lamps.Length;i++)
        {
            if (!Valid(lamps[i])) return false;
            for (int j=0;j<i;j++) if(lamps[j].Id==lamps[i].Id) return false;
        }
        // Validate the world material/transport set before writing even the private mask.
        if (!scene.Gather(gpu.Device,in view,lamps,faces)) return false;
        Ensure(gpu.Device,view.Limits); if (!UpdateRows(in view,lamps)) return false;
        device.SetVertexBuffer(null);
        if (scene.TriangleCount>0) vertices.SetData(scene.Vertices,0,3*scene.TriangleCount,SetDataOptions.Discard);
        Effect fx=gpu.Fx(FxV2.ShadowMask2D);
        for (int s=0;s<Samples.Length;s++)
        {
            if ((s&3)==0) { gpu.Bind(s==0?BufV2.ShadowView:BufV2.NormalMaterial);Clear(Color.Transparent); }
            Matrix jitter=clip;
            jitter.M41-=2*Samples[s].X/view.Width;jitter.M42+=2*Samples[s].Y/view.Height;
            Geometry(gpu,fx,jitter,select[s&3],false);
        }
        gpu.Bind(BufV2.CabMask);
        Frame(fx,in view);fx.Parameters["ZoneLbrt"].SetValue(view.ZoneLbrt);
        fx.Parameters["SampleLoTex"].SetValue(gpu.Target(BufV2.ShadowView));fx.Parameters["SampleHiTex"].SetValue(gpu.Target(BufV2.NormalMaterial));
        gpu.Full(FxV2.ShadowMask2D,"Zone",BlendState.Opaque);
        // Temporary sample buffers are no longer needed. Rebinding Discard is safe:
        // both are now cleared/fully overwritten. Never read and write the same target.
        gpu.Bind(BufV2.NormalMaterial);Clear(new Color(128,128,255,(int)FaceClass.Air));
        Geometry(gpu,fx,clip,BlendState.Opaque,true);
        gpu.Bind(BufV2.ShadowView);
        Frame(fx,in view);fx.Parameters["RegionTex"].SetValue(gpu.Target(BufV2.CabMask));fx.Parameters["PolarTex"].SetValue(texture);
        if (lamps.Length>0)
        {
            ref readonly var l=ref lamps[0];
            fx.Parameters["LampPosRange"].SetValue(new Vector4(l.Position,l.Height,l.Range));
            fx.Parameters["AtlasRow"].SetValue(Row(0,l.Radius,in view));fx.Parameters["DebugSide"].SetValue((float)l.Side);
        }
        else
        {
            fx.Parameters["LampPosRange"].SetValue(new Vector4(0,0,0,1));fx.Parameters["AtlasRow"].SetValue(Row(0,.04f,in view));fx.Parameters["DebugSide"].SetValue(0f);
        }
        gpu.Full(FxV2.ShadowMask2D,"ShadowDebug",BlendState.Opaque);
        prepared=view;ready=true;return true;
    }
    public void Shade(ILightGpu gpu,in LightView view,ReadOnlySpan<LightEmitter> lamps)
    {
        if (!ready||disposed||gpu?.Device!=device||prepared!=view||lamps.Length!=lastCount||
            !lamps.SequenceEqual(previous.AsSpan(0,lastCount))) throw new InvalidOperationException("V2 stale direct-light lease");
        gpu.Bind(BufV2.DirectLight);Clear(Color.Transparent);
        Effect fx=gpu.Fx(FxV2.DeferredLight2D);
        Frame(fx,in view);fx.Parameters["RegionTex"].SetValue(gpu.Target(BufV2.CabMask));fx.Parameters["NormalTex"].SetValue(gpu.Target(BufV2.NormalMaterial));
        fx.Parameters["AlbedoTex"].SetValue(gpu.Target(BufV2.SceneAlbedo));fx.Parameters["PolarTex"].SetValue(texture);
        for (int i=0;i<lamps.Length;i++)
        {
            ref readonly var l=ref lamps[i];
            fx.Parameters["LampPosRange"].SetValue(new Vector4(l.Position,l.Height,l.Range));fx.Parameters["AtlasRow"].SetValue(Row(i,l.Radius,in view));
            fx.Parameters["LampAxisCone"].SetValue(new Vector4(l.Aim,l.InnerCos,l.OuterCos));fx.Parameters["LampPowerSide"].SetValue(new Vector4(l.Power,(float)l.Side));
            gpu.Full(FxV2.DeferredLight2D,"Light",addRgb);
        }
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed=true;Drop();Array.Clear(scene.Batches);
    }
}
#endif
