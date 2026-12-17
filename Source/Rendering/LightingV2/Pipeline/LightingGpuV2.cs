#if CLIENT
using System;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Graphics.PackedVector;
using Vostok.Weather;

namespace Vostok.Rendering.LightingV2;

internal sealed class LightingGpuV2 : ILightGpu, IDisposable
{
    static readonly VertexPositionTexture[] corners={
        new(new Vector3(-1,1,0),new Vector2(0,0)),new(new Vector3(1,1,0),new Vector2(1,0)),
        new(new Vector3(-1,-1,0),new Vector2(0,1)),new(new Vector3(1,-1,0),new Vector2(1,1)) };
    readonly Effect[] effects=new Effect[5];
    readonly LightingEffectSchema[] schemas=new LightingEffectSchema[5];
    readonly LightingStateV2 probeState=new();
    VertexBuffer quad;
    BlendState rgbAdd;
    internal BlendState SkyOver{get;private set;}
    internal Texture2D Black{get;private set;}
    internal LightingTargetsV2 Targets{get;private set;}
    internal LightPath Path{get;private set;}
    internal SurfaceFormat Format{get;private set;}
    public GraphicsDevice Device{get;}
    internal int DrawCalls{get;private set;}
    ulong epoch;
    internal LightingGpuV2(GraphicsDevice device,int w,int h,LightQuality q)
    {
        Device=device;
        if(device.IsDisposed || device.RenderTargetCount!=0 || device.GraphicsProfile!=GraphicsProfile.HiDef ||
           LightingNativeState.PsSlots(device)<16)throw new NotSupportedException("V2 requires an unbound HiDef device with 16 PS slots");
        string backend=LightingEffectSchema.BackendId() switch {0=>"opengl",1=>"dx11",_=>throw new NotSupportedException("V2 backend")};
        try{
            for(int i=0;i<effects.Length;i++){
                var id=(FxV2)i;
                effects[i]=new Effect(device,WeatherClient.LoadEffect("LightingV2/"+id,backend));
                schemas[i]=new(effects[i],id);
            }
            quad=new VertexBuffer(device,VertexPositionTexture.VertexDeclaration,4,BufferUsage.WriteOnly);
            quad.SetData(corners);
            if(VertexPositionTexture.VertexDeclaration.VertexStride!=20)throw new InvalidDataException("V2 vertex stride");
            rgbAdd=new BlendState {ColorSourceBlend=Blend.One,ColorDestinationBlend=Blend.One,ColorWriteChannels=ColorWriteChannels.Red|ColorWriteChannels.Green|ColorWriteChannels.Blue};
            SkyOver=new BlendState {ColorSourceBlend=Blend.One,ColorDestinationBlend=Blend.InverseSourceAlpha,AlphaSourceBlend=Blend.One,AlphaDestinationBlend=Blend.InverseSourceAlpha};
            Black=new Texture2D(device,1,1,false,SurfaceFormat.Color); Black.SetData(new[]{Color.Transparent});
            using(probeState.Save(device,true)){
                BeginFrame();
                ProbeBundle();
                ProbeCopy();
                Exception last=null;
                foreach(var f in new[]{SurfaceFormat.HalfVector4,SurfaceFormat.HdrBlendable}){
                    try{
                        ProbeFloat(f);
                        Targets=new(device,w,h,q,f);Format=f;Path=f==SurfaceFormat.HalfVector4?LightPath.LinearHalf:LightPath.LinearHdrBlendable;
                        break;
                    }catch(Exception e) when(Recoverable(e)){last=e;Targets?.Dispose();Targets=null;}
                }
                if(Targets==null)throw new NotSupportedException("V2 has no proven blendable/readable floating RGBA generation",last);
            }
        }catch{Dispose();throw;}
    }
    internal string DescribeSamplers(){
        var s=new System.Text.StringBuilder("actual sampler bindings (last Apply; can be cold probe only):");
        for(int i=0;i<schemas.Length;i++)foreach(var pass in schemas[i].All){
            s.Append(' ').Append((FxV2)i).Append('/').Append(pass.Technique.Name).Append(':');
            for(int j=0;j<pass.Slots.Length;j++){
                var a=pass.Observed[j];s.Append(pass.Slots[j].Parameter.Name).Append('@').Append(pass.Slots[j].Index).Append('=');
                if(a==null)s.Append("N/A");else s.Append(a.Filter).Append('/').Append(a.AddressU).Append('/').Append(a.AddressV);
                s.Append(';');
            }
        }return s.ToString();
    }
    internal static bool Recoverable(Exception e)=>e is not(OutOfMemoryException or StackOverflowException or AccessViolationException);
    public Effect Fx(FxV2 id)=>effects[(int)id];
    public RenderTarget2D Target(BufV2 id,int level=0)=>Targets.Get(id,level)??throw new InvalidOperationException("V2 unavailable target");
    internal void BeginFrame(){epoch=LightingNativeState.NextKey();DrawCalls=0;}
    internal bool IsSole(Texture2D target)=>Device.RenderTargetCount==1&&GraphicsPass.IsCurrentTarget(Device,target);
    internal void BindExact(RenderTarget2D t){
        if(t is not {IsDisposed:false,IsContentLost:false} || !ReferenceEquals(Device,t.GraphicsDevice))throw new InvalidOperationException("V2 unavailable attachment");
        for(int i=0;i<LightingNativeState.VsSlots(Device);i++)if(ReferenceEquals(Device.VertexTextures[i],t))throw new InvalidOperationException("V2 VS alias");
        for(int i=16;i<LightingNativeState.PsSlots(Device);i++)if(ReferenceEquals(Device.Textures[i],t))throw new InvalidOperationException("V2 foreign PS alias");
        for(int i=0;i<16;i++)Device.Textures[i]=null;
        Device.SetRenderTarget(t);Device.Viewport=new Viewport(0,0,t.Width,t.Height);Device.ScissorRectangle=new Rectangle(0,0,t.Width,t.Height);
    }
    public void Bind(BufV2 id,int level=0)=>BindExact(Target(id,level));
    public void Full(FxV2 fx,string name,BlendState blend)
    {
        var p=schemas[(int)fx][name];if(p.Geometry)throw new InvalidOperationException("V2 geometry required: "+name);
        Apply(p,Fx(fx),blend);DrawQuad();
    }
    internal static void ApplyGeometry(ILightGpu gpu,FxV2 id,string name,BlendState blend)
    {
        if(gpu is not LightingGpuV2 actual)throw new InvalidOperationException("V2 cannot authenticate foreign geometry submission");
        var p=actual.schemas[(int)id][name];if(!p.Geometry)throw new InvalidOperationException("V2 geometry layout");
        actual.Apply(p,actual.Fx(id),blend);actual.DrawCalls++;
    }
    void Apply(LightingEffectSchema.Pass p,Effect fx,BlendState blend)=>p.Apply(fx,Device,blend,epoch);
    void DrawQuad(){Device.SetVertexBuffer(quad);Device.Indices=null;Device.DrawPrimitives(PrimitiveType.TriangleStrip,0,2);DrawCalls++;}
    internal void Copy(Texture2D source,RenderTarget2D dest){
        if(ReferenceEquals(source,dest))throw new InvalidOperationException("V2 copy feedback");
        BindExact(dest);Fx(FxV2.TonemapBloom).Parameters["InputTex"].SetValue(source);
        Full(FxV2.TonemapBloom,"Copy",BlendState.Opaque);
    }
    // Real linked VS+PS and effect.Apply on the active backend. Never probe the
    // scene/cab/LightMap: sentinels, target, binding audit and cold readbacks are private.
    void ProbeBundle(){
        using var target=LightingTargetsV2.New(Device,3,3,SurfaceFormat.Color);
        Texture2D[] inputs=new Texture2D[16];
        try{
            for(int i=0;i<inputs.Length;i++){inputs[i]=new Texture2D(Device,1,1,false,SurfaceFormat.Color);inputs[i].SetData(new[]{new Color(17+i*11,3+i*5,119-i*3,255)});}
            BindExact(target);
            for(int id=0;id<schemas.Length;id++)foreach(var p in schemas[id].All){
                foreach(var s in p.Slots)s.Parameter.SetValue(inputs[s.Index]);
                foreach(var v in p.Values){
                    if(v.ParameterClass==EffectParameterClass.Matrix)v.SetValue(Matrix.Identity);
                    else switch(v.ColumnCount){case 1:v.SetValue(1f);break;case 2:v.SetValue(Vector2.One);break;case 3:v.SetValue(Vector3.One);break;case 4:v.SetValue(Vector4.One);break;}
                }
                Apply(p,effects[id],BlendState.Opaque);DrawQuad();
            }
        }finally{Detach();foreach(var t in inputs)t?.Dispose();}
    }
    void Detach(){for(int i=0;i<16;i++)Device.Textures[i]=null;Device.SetRenderTarget(null);}
    void ProbeCopy(){
        const int w=11,h=7;
        using var pattern=new Texture2D(Device,w,h,false,SurfaceFormat.Color);
        using var discard=LightingTargetsV2.New(Device,w,h,SurfaceFormat.Color);
        using var output=LightingTargetsV2.New(Device,w,h,SurfaceFormat.Color);
        Color[] pixels=new Color[w*h],read=new Color[pixels.Length];
        for(int y=0;y<h;y++)for(int x=0;x<w;x++)pixels[x+w*y]=new Color((x&1)*255,(y&1)*255,(x*29+y*17)&255,(x*13+y*23)&255);
        pattern.SetData(pixels);
        try{
            Copy(pattern,discard);Detach();discard.GetData(read);Check();
            Copy(discard,output);Detach();output.GetData(read);Check();
        }finally{Detach();}
        void Check(){for(int i=0;i<pixels.Length;i++)if(pixels[i]!=read[i])throw new NotSupportedException("V2 unbound Discard RGBA/texel-centre identity failed");}
    }
    void ProbeFloat(SurfaceFormat format){
        using var source=new Texture2D(Device,2,1,false,SurfaceFormat.Vector4);
        source.SetData(new[]{new Vector4(.25f,1.25f,2.25f,.25f),new Vector4(1.25f,2.25f,3.25f,.75f)});
        using var target=LightingTargetsV2.New(Device,3,1,format);
        using var sampled=LightingTargetsV2.New(Device,3,1,format);
        try{
            Copy(source,target);
            Full(FxV2.TonemapBloom,"Copy",rgbAdd);
            Copy(target,sampled);
            Detach();
            // The fork may map HdrBlendable to RGBA16F yet not support its GetData.
            // That path is then rejected, never certified merely by its enum name.
            var result=new HalfVector4[3];sampled.GetData(result);
            if(Vector4.Distance(result[1].ToVector4(),new Vector4(1.5f,3.5f,5.5f,.5f))>.02f ||
               Vector4.Distance(result[0].ToVector4(),new Vector4(.5f,2.5f,4.5f,.25f))>.02f)
                throw new NotSupportedException("V2 FP16 sample/filter/RGB blend/alpha probe");
        }finally{Detach();}
    }
    public void Dispose(){
        Targets?.Dispose();Targets=null;quad?.Dispose();quad=null;Black?.Dispose();Black=null;
        rgbAdd?.Dispose();rgbAdd=null;SkyOver?.Dispose();SkyOver=null;
        for(int i=0;i<effects.Length;i++){effects[i]?.Dispose();effects[i]=null;schemas[i]=null;}
    }
}
#endif
