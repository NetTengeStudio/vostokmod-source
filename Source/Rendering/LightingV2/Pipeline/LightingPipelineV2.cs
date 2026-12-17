#if CLIENT
using System;
using System.Reflection;
using System.Threading;
using Barotrauma;
using Barotrauma.Lights;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Weather;

namespace Vostok.Rendering.LightingV2;

// Frame-local S0/S1/S2/S3. Neither the device nor any native RT is owned here.
// A failure after publication is *not* recoverable as a native-looking partial frame.
internal static class LightingPipelineV2
{
    enum Phase {Idle, Candidate, Staged, Sky, Multiply, Resolved, Frozen, Aborted}
    static Phase phase;
    static readonly LightingStateV2 state=new();
    static readonly LightEmitter[] emitters=new LightEmitter[16];
    static readonly LightFace[] faces=new LightFace[8192];
    static LightingGpuV2 gpu;
    static IPracticalV2 practical;
    static IShadowV2 shadow;
    static IAirV2 air;
    static WeatherPainter preparedPainter;
    static GraphicsDevice device;
    static GameScreen outer,screen;
    static GameSession session;
    static Submarine station;
    static SpriteBatch batch;
    static Camera camera;
    static RenderTarget2D map,los,background,final;
    static LightView view;
    static Matrix transform;
    static Vector2 drawFrame;
    static bool layout, inside, seen, tried, bloom, generationAttempted, critical, quarantined;
    static int drawDepth,width,height,retry;
    static int count,skipped;
    static LightQuality generationQuality;
    static VisualSettings.LightingRequest config;
    static LightFeatures features;
    static float ev,beta,threshold,nativeMapScale;
    internal readonly record struct NativeSampler(TextureFilter Filter,TextureAddressMode U,TextureAddressMode V);
    static NativeSampler nativeSampler;
    static double previousTime=double.NaN;
    static ulong frame;
    static string reason="not prepared",warned,receivedRoute="no completed draw";
    internal readonly record struct Completion(ulong Serial,LightPath Path,LightQuality Quality,LightFeatures Features,int Lamps,int Skipped,float Exposure,int OwnedSubmissions,long PrivateRtBytes,int NativeMapWidth,int NativeMapHeight,NativeSampler NativeMultiplySampler);
    internal static Completion LastCompleted {get;private set;}
    internal static ulong Frame=>frame;
    internal static LightPath Path=>Committed && gpu!=null ? gpu.Path : LightPath.NativeLdr;
    internal static LightFeatures Features=>Committed?features:LightFeatures.None;
    internal static LightQuality RequestedQuality=>VisualSettings.LightingV2.Quality;
    internal static LightQuality EffectiveQuality=>generationQuality;
    internal static long TargetBytes=>gpu?.Targets?.Bytes??0;
    internal static string LastReason=>reason;
    internal static bool Committed=>phase is Phase.Sky or Phase.Multiply or Phase.Resolved or Phase.Frozen;
    internal static bool Staged=>phase==Phase.Staged;
    internal static bool DrawFlakes=>!Committed||config.Flakes;
    internal static bool IsCompleted(ulong f)=>phase==Phase.Frozen && frame==f && !inside && drawDepth==1 && SameReceiver();
    // Source may already be a legitimate distortion/refraction output, not renderTargetFinal.
    // Once this serial was resolved, never add V1 display bloom back on top of it.
    internal static bool SkipLegacyBloom(GraphicsDevice g)=>phase==Phase.Resolved && inside && drawDepth==1 && frame==view.Frame && ReferenceEquals(device,g);
    internal static string Samplers()=>gpu?.DescribeSamplers()??"No authenticated device/bundle; native LOS sampler not measured.";
    internal static string Status()=>
        $"requested={VisualSettings.LightingV2.Enabled}/{RequestedQuality}; pool={(gpu!=null?gpu.Path.ToString():"none")}/{generationQuality}; frame={frame} route={receivedRoute}; detail={reason}; privateRT={TargetBytes} B; last completed={LastCompleted}. practical={(practical as IFormattable)?.ToString("status",System.Globalization.CultureInfo.InvariantCulture)??"N/A"}. GPU time N/A.";
    internal static void RecordLayout(bool valid){layout=valid;}
    internal static void Install(Harmony owner)
    {
        if(!layout){Rejected("unknown final/water/LOS layout",true);return;} // do not even add the V2 Draw hook
        var draw=AccessTools.DeclaredMethod(typeof(GameScreen),nameof(GameScreen.Draw),new[]{typeof(double),typeof(GraphicsDevice),typeof(SpriteBatch)});
        if(draw==null)throw new MissingMethodException("GameScreen.Draw");
        ModuleHost.Patch(owner,draw,
            prefix:new HarmonyMethod(typeof(LightingPipelineV2),nameof(BeginDraw)){priority=Priority.First+200},
            finalizer:new HarmonyMethod(typeof(LightingPipelineV2),nameof(FinishDraw)){priority=Priority.Last-200});
        LightingParts.ReadFlake=Lease;
        ModuleHost.OnRelease(()=>{Release();LightingParts.ReadFlake=null;});
    }
    static void BeginDraw(GameScreen __instance,GraphicsDevice graphics)
    {
        if(++drawDepth!=1){if(Committed)Fail("nested GameScreen.Draw after handoff");phase=Phase.Aborted;return;}
        outer=__instance;seen=false;inside=false;phase=Phase.Idle;
    }
    static Exception FinishDraw(Exception __exception)
    {
        if(drawDepth>0 && --drawDepth==0){if(__exception!=null)Abort();else Invalidate();outer=null;inside=false;}
        return __exception;
    }
    internal static bool BeginMap(GameScreen s,GraphicsDevice graphics,SpriteBatch b)
    {
        if(inside){
            if(Committed)Fail("nested DrawMap after sky handoff");
            phase=Phase.Aborted;return false;
        }
        inside=true;
        bool eligible=!seen&&drawDepth==1&&ReferenceEquals(s,outer); seen=true;
        Invalidate();
        if(++frame==0)frame=1;
        screen=s;batch=b;session=GameMain.GameSession;station=Submarine.MainSub;
        config=VisualSettings.LightingV2;
        if(!eligible || !config.Enabled||!layout||quarantined||gpu==null||!NamedMap()||b==null||LightingNativeState.BatchActive(b) ||
           !ReferenceEquals(graphics,device)||!ReferenceEquals(s,GameMain.GameScreen)||!ReferenceEquals(s,Screen.Selected)||
           !ReferenceEquals(graphics,b.GraphicsDevice)||!ReferenceEquals(device,GameMain.Instance?.GraphicsDevice)||
           graphics.RenderTargetCount!=0||!FullViewport(graphics)||session is not{IsRunning:true}||
           config.Quality!=generationQuality || config.Retry!=retry || !gpu.Targets.Valid())return true;
        phase=Phase.Candidate;
        return true;
    }
    static bool NamedMap()
    {
        if(!WeatherService.Active||WeatherService.Grid==null||Submarine.MainSub?.Info?.Name is not string name)return false;
        var ids=WeatherService.Config?.Maps;if(ids==null)return false;
        // A global '*' weather setting is not permission to replace light on ordinary submarines.
        for(int i=0;i<ids.Length;i++)if(string.Equals(name,ids[i],StringComparison.OrdinalIgnoreCase))return true;
        return false;
    }
    static void Rejected(string why,bool warn)
    {
        reason=why;
        if(warn && warned!=why){warned=why;ModLog.Warning("Lighting V2: "+why+"; native/V1 remains available.");}
    }
    // Called at round start/update on the render thread, never in DrawMap. No probing/readbacks,
    // allocations or file access on steady draws or a repeated failure with the same generation key.
    internal static void Warm(GraphicsDevice g,WeatherPainter painter)
    {
        if(inside||drawDepth!=0||!ReferenceEquals(Thread.CurrentThread,GameMain.MainThread))return;
        if(!VisualSettings.LightingV2.Enabled){if(device!=null)Release();reason="disabled";return;}
        if(!NamedMap()||g is not {IsDisposed:false,RenderTargetCount:0})return;
        var c=VisualSettings.LightingV2;int w=GameMain.GraphicsWidth,h=GameMain.GraphicsHeight;
        if(w<1||h<1)return;
        if(!layout){Rejected("unknown final/water/LOS layout",true);return;}
        bool key=ReferenceEquals(g,device)&&w==width&&h==height&&c.Quality==generationQuality&&c.Retry==retry&&ReferenceEquals(preparedPainter,painter);
        if(key && generationAttempted && (gpu==null || gpu.Targets.Valid()))return;
        if(!key || generationAttempted) {
            Release();
            device=g;width=w;height=h;generationQuality=c.Quality;retry=c.Retry;preparedPainter=painter;
            device.DeviceResetting+=Loss;device.Disposing+=Loss;
        }
        if(painter==null){reason="waiting for weather effect";return;}
        generationAttempted=true;
        try{
            if(!LightingExtraBindings.FlakeReady(painter))throw new NotSupportedException("production ApertureFlakes extension unavailable");
            if(!LightingOwnersV2.Exclusive())throw new NotSupportedException("unknown render-hook owner");
            practical=LightingParts.Practical();shadow=LightingParts.Shadow();air=LightingParts.Air();
            if(practical==null||shadow==null||air==null)throw new NotSupportedException("incomplete typed stage set");
            gpu=new(g,w,h,c.Quality);reason="generation prepared; no completed frame yet";warned=null;
        }catch(Exception e) when(LightingGpuV2.Recoverable(e)){ClearOwned();Rejected(e.Message,true);}
    }
    static void Loss(object sender,EventArgs e){if(ReferenceEquals(sender,device)){Release();reason="device lost; leases invalid";}}
    static void ClearOwned(){
        gpu?.Dispose();gpu=null;practical?.Dispose();practical=null;shadow?.Dispose();shadow=null;air?.Dispose();air=null;
    }
    internal static void Release()
    {
        bool was=inside && critical;
        Invalidate();critical=was;
        if(was)phase=Phase.Aborted;
        LastCompleted=default;quarantined=false;receivedRoute="no completed draw";
        var g=device;device=null;preparedPainter=null;if(g!=null){g.DeviceResetting-=Loss;g.Disposing-=Loss;}
        ClearOwned();generationAttempted=false;previousTime=double.NaN;ev=0;reason="released";
    }
    static void Invalidate()
    {
        phase=Phase.Idle;tried=critical=false;camera=null;session=null;screen=null;station=null;batch=null;map=los=background=final=null;view=default;
        features=LightFeatures.None;count=skipped=0;
    }
    internal static void Abort()
    {
        var g=device;
        if(critical)quarantined=true;
        if(gpu!=null && g is {IsDisposed:false,RenderTargetCount:1}){
            // Abort only the owned output or the attested native attachment of this already failed handoff. Never rebind or replay a Discard RT.
            g.GetRenderTargets(one);bool owned=one[0].RenderTarget is Texture2D t&&(gpu.Targets.Owns(t)||(critical&&(ReferenceEquals(t,background)||ReferenceEquals(t,final))));one[0]=default;
            if(owned)g.SetRenderTarget(null);
        }
        Invalidate();phase=Phase.Aborted;inside=false;receivedRoute="aborted (not a native fallback frame)";
    }
    static readonly RenderTargetBinding[] one=new RenderTargetBinding[1];
    static bool FullViewport(GraphicsDevice g){var p=g.Viewport;return p.X==0&&p.Y==0&&p.Width==width&&p.Height==height&&
        p.MinDepth==0 && p.MaxDepth==1 && width==GameMain.GraphicsWidth && height==GameMain.GraphicsHeight;}
    static bool Good(RenderTarget2D t,int w,int h)=>t is {IsDisposed:false,IsContentLost:false,Format:SurfaceFormat.Color}&&
        t.Width==w&&t.Height==h&&ReferenceEquals(t.GraphicsDevice,device);
    static bool SameReceiver()
    {
        if(gpu==null||device.IsDisposed||!FullViewport(device)||drawDepth!=1||frame!=view.Frame||!NamedMap()||
           !ReferenceEquals(screen,GameMain.GameScreen)||!ReferenceEquals(screen,Screen.Selected)||!ReferenceEquals(screen,outer)||
           !ReferenceEquals(GameMain.GameSession,session)||!ReferenceEquals(Submarine.MainSub,station)||
           !ReferenceEquals(WeatherService.Grid,view.Grid)||!ReferenceEquals(preparedPainter,WeatherClient.Painter)||!ReferenceEquals(camera,screen?.Cam)||camera==null||camera.Transform!=transform||
           WeatherMap.DrawFrame!=drawFrame||!ReferenceEquals(screen.renderTargetFinal,final)||!ReferenceEquals(screen.renderTargetBackground,background)||
           !Good(background,width,height)||!Good(final,width,height)||GameMain.LightManager is not {LightingEnabled:true} lm||
           GameSettings.CurrentConfig.Graphics.LightMapScale!=nativeMapScale || device.PresentationParameters.BackBufferFormat!=SurfaceFormat.Color ||
           !ReferenceEquals(lm.LightMap,map)||!ReferenceEquals(lm.LosTexture,los)||map==null||!Good(map,map.Width,map.Height)||!Good(los,map.Width,map.Height)||
           !gpu.Targets.Valid())return false;
        var z=view.Grid.Bounds;
        return z.Left==view.ZoneLbrt.X&&z.Bottom==view.ZoneLbrt.Y&&z.Right==view.ZoneLbrt.Z&&z.Top==view.ZoneLbrt.W;
    }
    static bool TryView(Camera cam,out LightView result)
    {
        result=default;var o=WeatherMap.DrawFrame;double units=WeatherService.UnitsPerMetre;
        if(!LightingCoordinatesV2.TryBasis(cam.Transform,o,width,height,units,out var uv0,out var du,out var dv))return false;
        var grid=WeatherService.Grid;var z=grid.Bounds;
        if(!float.IsFinite(z.Left)||!float.IsFinite(z.Bottom)||!float.IsFinite(z.Right)||!float.IsFinite(z.Top)||z.Left>=z.Right||z.Bottom>=z.Top)return false;
        var min=Vector2.Min(Vector2.Min(uv0,uv0+du),Vector2.Min(uv0+dv,uv0+du+dv));var max=Vector2.Max(Vector2.Max(uv0,uv0+du),Vector2.Max(uv0+dv,uv0+du+dv));
        if(min.X>=z.Right||min.Y>=z.Top||max.X<=z.Left||max.Y<=z.Bottom)return false;
        double seconds=WeatherService.Clock.Seconds;if(!double.IsFinite(seconds))return false;
        float dt=WeatherService.Clock.Frozen||!double.IsFinite(previousTime)?0:(float)Math.Clamp(seconds-previousTime,0,.25);
        result=new(frame,width,height,o.X/units,o.Y/units,uv0,du,dv,new(z.Left,z.Bottom,z.Right,z.Top),seconds,dt,generationQuality,gpu.Path,WeatherService.Current,WeatherService.Sun,grid);
        return true;
    }
    internal static void ObserveNativeLightCall()
    {
        if(critical)Fail("native illumination was redrawn after handoff");
        if(phase==Phase.Staged){tried=true;phase=Phase.Aborted;Rejected("multiple native light-map passes",false);}
    }
    internal static bool Stage(GraphicsDevice g,Camera cam,LightManager lm)
    {
        if(critical)Fail("second native light-map pass after commit");
        if(tried){phase=Phase.Aborted;return false;}
        if(phase!=Phase.Candidate)return false;
        tried=true;
        if(!ReferenceEquals(g,device)||g.RenderTargetCount!=0||!FullViewport(g)||LightingNativeState.BatchActive(batch)||!ReferenceEquals(cam,screen.Cam)||
           !LightingExtraBindings.FlakeReady(WeatherClient.Painter)||!LightingOwnersV2.Exclusive()){Rejected("unsupported receiver or additional hook owner",true);return false;}
        camera=cam;transform=cam.Transform;drawFrame=WeatherMap.DrawFrame;
        final=screen.renderTargetFinal;background=screen.renderTargetBackground;map=lm.LightMap;los=lm.LosTexture;
        float scale=nativeMapScale=GameSettings.CurrentConfig.Graphics.LightMapScale;
        if(!float.IsFinite(scale)||scale<=0||!Good(map,(int)(width*scale),(int)(height*scale))||!TryView(cam,out view)||!SameReceiver()||
           final==background||map==final||map==background||los==map||los==final||los==background||
           map.MultiSampleCount!=device.PresentationParameters.MultiSampleCount||map.DepthStencilFormat!=device.PresentationParameters.DepthStencilFormat||
           map.RenderTargetUsage!=RenderTargetUsage.DiscardContents||los.MultiSampleCount!=0||los.DepthStencilFormat!=DepthFormat.None||
           final.MultiSampleCount!=0||final.DepthStencilFormat!=DepthFormat.None||final.RenderTargetUsage!=RenderTargetUsage.DiscardContents)
            return false;
        try{
            if(!LightingOwnersV2.LegacyCompatible(in view)){Rejected("supplemental weather light belongs to V1",false);return false;}
            gpu.BeginFrame();
            using(state.Save(g,true)){
                var inv=practical.Collect(in view,emitters.AsSpan(0,view.Limits.Lamps),faces);
                if(inv.Overflow||inv.Emitters<0||inv.Emitters>view.Limits.Lamps||inv.Faces<0||inv.Faces>faces.Length){Rejected((practical as IFormattable)?.ToString("reason",System.Globalization.CultureInfo.InvariantCulture)??"unresolved geometry/capacity",false);return false;}
                count=inv.Emitters;skipped=inv.Skipped;var lamps=emitters.AsSpan(0,count);
                if(!shadow.Prepare(gpu,in view,lamps,faces.AsSpan(0,inv.Faces)) ||
                   shadow.Polar is not {IsDisposed:false,Format:SurfaceFormat.Vector4} polar||polar.Width!=view.Limits.AngularBins||polar.Height!=view.Limits.Lamps||
                   !ReferenceEquals(polar.GraphicsDevice,g)||!air.Prepare(gpu,in view,lamps,polar)){Rejected("shadow/air geometry or optical field unavailable",false);return false;}
                bloom=config.Bloom && VisualSettings.BloomEnabled && VisualSettings.BloomIntensity>0 && view.Limits.BloomLevels>0;
                threshold=Math.Clamp(.8f*VisualSettings.BloomThreshold,.15f,1.5f);beta=Math.Clamp(.24f*VisualSettings.BloomIntensity,0,1);
                features=inv.Available | LightFeatures.LinearPower|LightFeatures.Mask|LightFeatures.PolarShadow|LightFeatures.Sky;
                if(config.Medium)features|=LightFeatures.Scattering;if(bloom)features|=LightFeatures.Bloom;
                float flux=0;for(int i=0;i<count;i++)flux+=Vector3.Dot(emitters[i].Power,new Vector3(.2126f,.7152f,.0722f));
                ev=LightingComposeV2.Adapt(ev,flux,view.DeltaSeconds,config.AutoExposure,config.FixedEv);
            }
            if(!SameReceiver())return false;
            previousTime=view.Seconds;phase=Phase.Staged;return true;
        }catch(Exception e)when(LightingGpuV2.Recoverable(e)){phase=Phase.Aborted;quarantined=true;Rejected(e.Message,true);return false;}
        finally{Array.Clear(faces);}
    }
    internal static bool Present(SpriteBatch b,RenderTarget2D bg,ref bool writeAttempted)
    {
        if(phase!=Phase.Staged)return false;
        if(!ReferenceEquals(batch,b)||!LightingNativeState.BatchActive(b)||LightingNativeState.BatchMode(b)!=SpriteSortMode.BackToFront||!ReferenceEquals(bg,background)||
           !SameReceiver()||!gpu.IsSole(background)||!LightingOwnersV2.Exclusive()||!LightingOwnersV2.LegacyCompatible(in view)){phase=Phase.Aborted;return false;}
        using(state.Save(device,false)){
            gpu.Fx(FxV2.ArcticAtmosphere).Parameters["SkyTex"].SetValue(gpu.Target(BufV2.Sky));
            phase=Phase.Sky;critical=writeAttempted=true; // The following native write cannot be undone if submission fails.
            gpu.Full(FxV2.ArcticAtmosphere,"PresentSky",gpu.SkyOver);
        }
        return true;
    }
    internal static bool Capture(Texture2D selected)
    {
        if(phase!=Phase.Sky){if(critical)Fail("lost/repeated S2 after native write");return false;}
        if(!SameReceiver()||LightingNativeState.BatchActive(batch)||!ReferenceEquals(selected,map)||!gpu.IsSole(final)||
           !ReferenceEquals(device.BlendState,CustomBlendStates.Multiplicative)||!ReferenceEquals(device.DepthStencilState,DepthStencilState.None)||
           !ReferenceEquals(device.SamplerStates[0],SamplerState.LinearWrap)||!LightingOwnersV2.Exclusive())Fail("S2 native multiply/receiver identity");
        phase=Phase.Multiply;
        using(state.Save(device,false)){
            gpu.Copy(final,gpu.Target(BufV2.SceneAlbedo)); // bind private output; detach original Discard exactly once
            gpu.Copy(gpu.Target(BufV2.SceneAlbedo),gpu.Target(BufV2.NativeLit)); // stays bound for the engine quad
        }
        return true; // Caller selects the published scene map with GraphicsQuad.UseBasicEffect. The original Render remains in IL.
    }
    internal static bool Resolve(SpriteBatch b)
    {
        if(critical && phase!=Phase.Multiply)Fail("lighting branch or generation changed after sky handoff");
        if(phase!=Phase.Multiply)return false;
        if(!ReferenceEquals(b,batch)||LightingNativeState.BatchActive(b)||!SameReceiver()||!gpu.IsSole(gpu.Target(BufV2.NativeLit))||
           !ReferenceEquals(device.Textures[0],WeatherLight.SceneMap(map))||!ReferenceEquals(device.BlendState,CustomBlendStates.Multiplicative))Fail("S3 incomplete native multiply/receiver");
        var effective=device.SamplerStates[0];nativeSampler=new(effective.Filter,effective.AddressU,effective.AddressV);
        using(state.Save(device,false)){
            gpu.Bind(BufV2.DirectLight); // unbind completed NativeLit; never resume a private Discard for accumulation
            device.Clear(Color.Transparent);
            if(config.Direct)shadow.Shade(gpu,in view,emitters.AsSpan(0,count));
            LightingComposeV2.Draw(gpu,in view,in config,ev,bloom,threshold,beta);
            if(!SameReceiver()||!gpu.IsSole(gpu.Target(BufV2.Display))||!LightingOwnersV2.Exclusive())Fail("S3 changed receiver before handoff");
            gpu.Copy(gpu.Target(BufV2.Display),final); // full viewport Opaque, no target restore
        }
        phase=Phase.Resolved;reason="resolved pre-LOS";return true;
    }
    static bool Lease(GraphicsDevice g,out Texture2D mask,out LightView v){
        v=default;mask=null;
        if(phase!=Phase.Sky||!inside||!ReferenceEquals(g,device)||!SameReceiver()||!gpu.IsSole(final))return false;
        mask=gpu.Target(BufV2.CabMask);v=view;return true;
    }
    internal static void EndMap(bool ok)
    {
        if(!ok){Abort();return;}
        if(critical && phase!=Phase.Resolved)Fail("incomplete V2 handoff at EndMap");
        inside=false;
        if(phase!=Phase.Resolved){receivedRoute=WeatherLight.Composited?"intact V1":"native";Invalidate();return;}
        if(!SameReceiver()||device.RenderTargetCount!=0){Abort();return;}
        phase=Phase.Frozen;critical=false;receivedRoute="V2";
        LastCompleted=new(frame,gpu.Path,generationQuality,features,count,skipped,ev,gpu.DrawCalls,TargetBytes,map.Width,map.Height,nativeSampler);
#if SNOW_RD
        var sink=LightingInspectionV2.Sink;
        if(GameMain.Client==null&&GameMain.NetworkMember==null && sink?.Wants(frame)==true){
            for(int i=0;i<14;i++){
                var kind=(BufV2)i;if(!bloom && kind is BufV2.Bright or BufV2.Down or BufV2.Up)continue;
                sink.Buffer(frame,kind,gpu.Target(kind),gpu.Path,features);
            }
        }
#endif
    }
    static void Fail(string why){reason=why;phase=Phase.Aborted;quarantined=true;throw new InvalidOperationException("V2 aborted frame: "+why);}
}
#endif
