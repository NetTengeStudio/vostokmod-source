using System;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Weather;
#if CLIENT && SNOW_RD
using Barotrauma;
using Vostok.Contracts;
#endif

namespace Vostok.Rendering;

internal static class VostokPostProcess
{
    private static PostProcessPipeline pipeline;

    internal static Texture2D Apply(GraphicsDevice graphics, Texture2D source)
    {
        if (LightingV2.LightingPipelineV2.SkipLegacyBloom(graphics) || !CanStart(graphics, source)) return source;
        BloomSettings settings = BloomSettings.FromVisualSettings();
        var result = settings.IsActive ? Run(graphics, source, in settings) : source;
#if CLIENT && SNOW_RD
        // Disabled/unsupported/failed bloom is absent, not a second copy of
        // another stage under a different label. The sink reports it as N/A.
        var sink = SceneInspection.Sink;
        if (sink?.Wants(InspectLayer.Light) == true && !ReferenceEquals(result, source) && result is RenderTarget2D
            { IsDisposed: false, IsContentLost: false, Format: SurfaceFormat.Color })
            sink.Target(InspectPass.PostBloomScene, result);
#endif
        return result;
    }

    internal static Texture2D Apply(GraphicsDevice graphics, Texture2D source, in BloomSettings settings)
    {
        return !LightingV2.LightingPipelineV2.SkipLegacyBloom(graphics) && settings.IsActive && CanStart(graphics, source) ? Run(graphics, source, in settings) : source;
    }

    // The audited DrawMap boundary has already unbound renderTargetFinal.
    // Never leave/rebind a foreign DiscardContents target to run this chain.
    private static bool CanStart(GraphicsDevice graphics, Texture2D source) =>
        graphics is { IsDisposed: false, RenderTargetCount: 0 } &&
        source is { IsDisposed: false, Format: SurfaceFormat.Color } &&
        source is not RenderTarget2D { IsContentLost: true } && ReferenceEquals(graphics, source.GraphicsDevice);

    private static Texture2D Run(GraphicsDevice graphics, Texture2D source, in BloomSettings settings)
    {
        pipeline ??= new PostProcessPipeline(new BloomPass());
        return pipeline.Execute(graphics, source, in settings);
    }

#if CLIENT && SNOW_RD
    // Inspector calls this only after a successful, audited outer DrawMap.
    // The engine retained its ACTUAL final Color RT (LOS + any native grain
    // and positional distortion). The final screen effects and speech/UI were
    // submitted to the backbuffer, not to this resource. No copy/readback.
    internal static void PublishPostLos(GameScreen screen)
    {
        var sink = SceneInspection.Sink;
        if (sink?.Wants(InspectLayer.Light) != true) return;
        if (screen == null || !ReferenceEquals(screen, GameMain.GameScreen) ||
            screen.renderTargetFinal is not { IsDisposed: false, IsContentLost: false, Format: SurfaceFormat.Color } scene ||
            scene.GraphicsDevice is not { IsDisposed: false, RenderTargetCount: 0 } graphics ||
            !ReferenceEquals(graphics, GameMain.Instance?.GraphicsDevice) ||
            scene.Width != GameMain.GraphicsWidth || scene.Height != GameMain.GraphicsHeight) return;
        sink.Target(InspectPass.PostLosScene, scene);
    }
#endif

    internal static void ResetFailureState() => pipeline?.ResetFailureState();

    internal static void Dispose()
    {
        pipeline?.Dispose();
        pipeline = null;
    }
}

internal readonly struct BloomSettings
{
    internal bool Enabled { get; }
    internal float Threshold { get; }
    internal float Knee { get; }
    internal float Intensity { get; }
    internal float Radius { get; }
    internal bool IsActive => Enabled && Intensity > 0f;

    internal BloomSettings(bool enabled, float threshold, float knee, float intensity, float radius)
    {
        Enabled = enabled;
        Threshold = float.IsFinite(threshold) ? Math.Clamp(threshold, .15f, 1.50f) : .78f;
        Knee = float.IsFinite(knee) ? Math.Clamp(knee, .08f, .55f) : Threshold * .45f;
        Intensity = float.IsFinite(intensity) ? Math.Clamp(intensity, 0f, 1.15f) : 0f;
        Radius = float.IsFinite(radius) ? Math.Clamp(radius, .25f, 2f) : 1f;
    }

    internal static BloomSettings FromVisualSettings()
    {
        if (!VisualSettings.BloomEnabled || VisualSettings.BloomIntensity <= 0.002f) return default;
        float threshold = Math.Clamp(0.78f * VisualSettings.BloomThreshold, 0.15f, 1.50f);
        return new BloomSettings(
            true,
            threshold,
            threshold * 0.45f,
            0.32f * VisualSettings.BloomIntensity,
            VisualSettings.BloomRadius);
    }

    internal Vector4 ToVector4() => new(Threshold, Knee, Intensity, Radius);
}

internal interface IPostProcessPass : IDisposable
{
    bool EnsureResources(GraphicsDevice graphics, int width, int height, out bool fatal);
    Texture2D Execute(GraphicsDevice graphics, FullscreenQuad quad, Texture2D input, in BloomSettings settings);
    void OnDeviceResetting();
}

internal sealed class PostProcessPipeline : IDisposable
{
    private const int MaxRuntimeErrors = 3;

    private readonly IPostProcessPass[] passes;
    private readonly FullscreenQuad quad = new();
    private GraphicsDevice boundDevice;
    private bool disabled;
    private int runtimeErrors;

    internal PostProcessPipeline(params IPostProcessPass[] passes) => this.passes = passes ?? Array.Empty<IPostProcessPass>();

    internal Texture2D Execute(GraphicsDevice graphics, Texture2D source, in BloomSettings settings)
    {
        BindDevice(graphics);
        if (disabled || passes.Length == 0) return source;

        quad.EnsureInitialized(graphics);
        Texture2D current = source;

        for (int i = 0; i < passes.Length; i++)
        {
            IPostProcessPass pass = passes[i];
            if (!pass.EnsureResources(graphics, current.Width, current.Height, out bool fatal))
            {
                if (fatal)
                {
                    disabled = true;
                    DisposePasses();
                }
                return current;
            }

            try
            {
                Texture2D next = pass.Execute(graphics, quad, current, in settings);
                if (next != null && !next.IsDisposed) current = next;
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                pass.OnDeviceResetting();
                if (++runtimeErrors >= MaxRuntimeErrors)
                {
                    disabled = true;
                    DisposePasses();
                    ModLog.Warning("Post-LOS bloom disabled after GPU failures; displaying the unmodified input: " + ex.Message);
                }
                return source;
            }
        }

        runtimeErrors = 0;
        return current;
    }

    internal void ResetFailureState()
    {
        disabled = false;
        runtimeErrors = 0;
    }

    private void BindDevice(GraphicsDevice graphics)
    {
        if (ReferenceEquals(boundDevice, graphics)) return;
        DetachDevice();
        DisposePasses();
        quad.Dispose();

        boundDevice = graphics;
        boundDevice.DeviceResetting += OnDeviceResetting;
        boundDevice.Disposing += OnDeviceDisposing;
        disabled = false;
        runtimeErrors = 0;
    }

    private void OnDeviceResetting(object sender, EventArgs e)
    {
        for (int i = 0; i < passes.Length; i++) passes[i].OnDeviceResetting();
        ResetFailureState();
    }

    private void OnDeviceDisposing(object sender, EventArgs e)
    {
        DetachDevice();
        DisposePasses();
        quad.Dispose();
    }

    private void DetachDevice()
    {
        if (boundDevice == null) return;
        boundDevice.DeviceResetting -= OnDeviceResetting;
        boundDevice.Disposing -= OnDeviceDisposing;
        boundDevice = null;
    }

    private void DisposePasses()
    {
        for (int i = 0; i < passes.Length; i++) passes[i].Dispose();
    }

    public void Dispose()
    {
        DetachDevice();
        DisposePasses();
        quad.Dispose();
        disabled = false;
        runtimeErrors = 0;
    }
}

internal sealed class FullscreenQuad : IDisposable
{
    private static readonly VertexPositionTexture[] Vertices =
    {
        new(new Vector3(-1f,  1f, 0f), new Vector2(0f, 0f)),
        new(new Vector3( 1f,  1f, 0f), new Vector2(1f, 0f)),
        new(new Vector3(-1f, -1f, 0f), new Vector2(0f, 1f)),
        new(new Vector3( 1f, -1f, 0f), new Vector2(1f, 1f))
    };

    private VertexBuffer vb;
    private bool vbFailed;

    internal void EnsureInitialized(GraphicsDevice graphics)
    {
        if (vbFailed || (vb != null && !vb.IsDisposed)) return;
        try
        {
            vb = new VertexBuffer(graphics, typeof(VertexPositionTexture), Vertices.Length, BufferUsage.WriteOnly);
            vb.SetData(Vertices);
        }
        catch
        {
            vbFailed = true;
            vb?.Dispose();
            vb = null;
        }
    }

    internal bool Bind(GraphicsDevice graphics)
    {
        if (vb == null || vb.IsDisposed) return false;
        graphics.SetVertexBuffer(vb);
        return true;
    }

    internal void Draw(GraphicsDevice graphics, bool bound)
    {
        if (bound) graphics.DrawPrimitives(PrimitiveType.TriangleStrip, 0, 2);
        else graphics.DrawUserPrimitives(PrimitiveType.TriangleStrip, Vertices, 0, 2);
    }

    internal static void Unbind(GraphicsDevice graphics)
    {
        if (graphics != null && !graphics.IsDisposed) graphics.SetVertexBuffer(null);
    }

    public void Dispose()
    {
        vb?.Dispose();
        vb = null;
        vbFailed = false;
    }
}

internal sealed class BloomShader : IDisposable
{
    private Effect effect;
    private EffectTechnique prefilter, downsample, upsample, composite;
    private EffectPass[] prefilterPasses, downsamplePasses, upsamplePasses, compositePasses;
    private EffectParameter texelSize, bloomParams, sceneTex, bloomTex, scaleWeight, roundoff;

    internal bool IsLoaded => effect != null && !effect.IsDisposed;

    internal void Load(GraphicsDevice graphics)
    {
        Dispose();
        string profile = OperatingSystem.IsWindows() ? "dx11" : "opengl";
        Effect fx = new(graphics, WeatherClient.LoadEffect("vostok_post", profile));
        try
        {
            prefilter = GetTech(fx, "Prefilter");
            downsample = GetTech(fx, "Downsample");
            upsample = GetTech(fx, "Upsample");
            composite = GetTech(fx, "Composite");

            prefilterPasses = GetPasses(prefilter);
            downsamplePasses = GetPasses(downsample);
            upsamplePasses = GetPasses(upsample);
            compositePasses = GetPasses(composite);

            texelSize = GetParam(fx, "TexelSize");
            bloomParams = GetParam(fx, "BloomParams");
            sceneTex = GetParam(fx, "SceneTexture");
            bloomTex = GetParam(fx, "BloomTexture");
            scaleWeight = GetParam(fx, "ScaleWeight");
            roundoff = GetParam(fx, "BloomRoundoff");
            if (roundoff.ParameterClass != EffectParameterClass.Scalar || roundoff.ParameterType != EffectParameterType.Single)
                throw new InvalidDataException("BloomRoundoff must be scalar float.");
            effect = fx;
        }
        catch
        {
            fx.Dispose();
            ClearRefs();
            throw;
        }
    }

    internal void SetBloomParams(in Vector4 v) => bloomParams.SetValue(v);
    internal void SetTexelSize(in Vector2 v) => texelSize.SetValue(v);
    internal void SetScene(Texture2D tex) => sceneTex.SetValue(tex);
    internal void SetBloom(Texture2D tex) => bloomTex.SetValue(tex);
    internal void SetScaleWeight(float weight) => scaleWeight.SetValue(weight);
    internal void SetRoundoff(float error) => roundoff.SetValue(error);

    internal void DrawPrefilter(GraphicsDevice g, FullscreenQuad q, bool b) => Draw(g, prefilter, prefilterPasses, q, b);
    internal void DrawDownsample(GraphicsDevice g, FullscreenQuad q, bool b) => Draw(g, downsample, downsamplePasses, q, b);
    internal void DrawUpsample(GraphicsDevice g, FullscreenQuad q, bool b) => Draw(g, upsample, upsamplePasses, q, b);
    internal void DrawComposite(GraphicsDevice g, FullscreenQuad q, bool b) => Draw(g, composite, compositePasses, q, b);

    internal void ClearBindings(GraphicsDevice graphics)
    {
        if (effect != null && !effect.IsDisposed)
        {
            sceneTex?.SetValue((Texture2D)null);
            bloomTex?.SetValue((Texture2D)null);
        }
        if (graphics != null && !graphics.IsDisposed)
        {
            graphics.Textures[0] = null;
            graphics.Textures[1] = null;
        }
    }

    private void Draw(GraphicsDevice g, EffectTechnique tech, EffectPass[] passes, FullscreenQuad quad, bool bound)
    {
        effect.CurrentTechnique = tech;
        for (int i = 0; i < passes.Length; i++)
        {
            passes[i].Apply();
            quad.Draw(g, bound);
        }
    }

    private static EffectTechnique GetTech(Effect fx, string name) =>
        fx.Techniques[name] is { Passes.Count: 1 } technique ? technique :
            throw new InvalidDataException("Expected one pass in bloom technique " + name);

    private static EffectParameter GetParam(Effect fx, string name) =>
        fx.Parameters[name] ?? throw new InvalidDataException("missing param " + name);

    private static EffectPass[] GetPasses(EffectTechnique tech)
    {
        EffectPass[] arr = new EffectPass[tech.Passes.Count];
        for (int i = 0; i < arr.Length; i++) arr[i] = tech.Passes[i];
        return arr;
    }

    private void ClearRefs()
    {
        prefilter = downsample = upsample = composite = null;
        prefilterPasses = downsamplePasses = upsamplePasses = compositePasses = null;
        texelSize = bloomParams = sceneTex = bloomTex = scaleWeight = roundoff = null;
    }

    public void Dispose()
    {
        effect?.Dispose();
        effect = null;
        ClearRefs();
    }
}

internal sealed class BloomTargets : IDisposable
{
    internal const int MaxMipLevels = 4;

    private readonly RenderTarget2D[] mips = new RenderTarget2D[MaxMipLevels];
    private readonly Vector2[] texelSizes = new Vector2[MaxMipLevels];
    private int width, height, activeMips;
    private bool usedHalfFloat;

    internal int ActiveMipLevels => activeMips;
    internal float Roundoff {
        get {
            // In normalized image units: half a storage quantum on prefilter;
            // then at most another half on each downsample and three halves
            // on each weighted merge (source, weight, destination rounding).
            float quantum = usedHalfFloat ? 1f / 1024 : 1f / 255;
            return quantum * (.5f + 2 * (activeMips - 1));
        }
    }
    internal RenderTarget2D Output { get; private set; }
    internal RenderTarget2D Mip(int i) => mips[i];
    internal ref readonly Vector2 TexelSize(int i) => ref texelSizes[i];

    internal void EnsureSize(GraphicsDevice graphics, int w, int h)
    {
        int desiredMips = Math.Clamp(VisualSettings.BloomMipCount, 2, MaxMipLevels);
        bool wantHalf = VisualSettings.BloomUseHalfFloat;
        if (IsValid(w, h, desiredMips, wantHalf)) return;
        DisposeTargets();

        Output = Create(graphics, w, h, SurfaceFormat.Color, RenderTargetUsage.DiscardContents);
        int mw = w, mh = h;
        activeMips = desiredMips;
        usedHalfFloat = wantHalf;
        for (int i = 0; i < activeMips; i++)
        {
            mw = Math.Max(4, mw >> 1);
            mh = Math.Max(4, mh >> 1);
            RenderTargetUsage usage = i < activeMips - 1 ? RenderTargetUsage.PreserveContents : RenderTargetUsage.DiscardContents;
            mips[i] = Create(graphics, mw, mh, wantHalf ? SurfaceFormat.HalfVector4 : SurfaceFormat.Color, usage);
            texelSizes[i] = new Vector2(1f / mw, 1f / mh);
        }

        width = w;
        height = h;
    }

    private bool IsValid(int w, int h, int desiredMips, bool wantHalf)
    {
        if (width != w || height != h || activeMips != desiredMips || usedHalfFloat != wantHalf || Output == null || Output.IsDisposed || Output.IsContentLost) return false;
        for (int i = 0; i < activeMips; i++)
            if (mips[i] == null || mips[i].IsDisposed || mips[i].IsContentLost) return false;
        return true;
    }

    private static RenderTarget2D Create(GraphicsDevice graphics, int w, int h, SurfaceFormat format, RenderTargetUsage usage)
    {
        RenderTarget2D rt = new(graphics, w, h, false, format, DepthFormat.None, 0, usage);
        if (rt.Format == format && !rt.IsContentLost) return rt;
        rt.Dispose();
        throw new NotSupportedException("Required bloom surface unavailable: " + format);
    }

    internal bool Owns(Texture2D tex) {
        if (ReferenceEquals(tex, Output)) return true;
        for (int i = 0; i < activeMips; i++)
            if (ReferenceEquals(tex, mips[i])) return true;
        return false;
    }

    internal void DisposeTargets()
    {
        Output?.Dispose();
        Output = null;
        for (int i = 0; i < MaxMipLevels; i++)
        {
            mips[i]?.Dispose();
            mips[i] = null;
            texelSizes[i] = default;
        }
        width = height = activeMips = 0;
    }

    public void Dispose() => DisposeTargets();
}

internal sealed class BloomPass : IPostProcessPass
{
    private readonly BloomShader shader = new();
    private readonly BloomTargets targets = new();
    private BlendState merge;

    public bool EnsureResources(GraphicsDevice graphics, int width, int height, out bool fatal)
    {
        fatal = false;
        if (width < 16 || height < 16) return false;

        try
        {
            if (!shader.IsLoaded)
            {
                shader.Load(graphics);
                merge ??= new BlendState
                {
                    ColorSourceBlend = Blend.One,
                    ColorDestinationBlend = Blend.InverseSourceAlpha,
                    AlphaSourceBlend = Blend.One,
                    AlphaDestinationBlend = Blend.InverseSourceAlpha
                };
            }
            targets.EnsureSize(graphics, width, height);
            return true;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            fatal = true;
            ModLog.Warning("Post-LOS bloom unavailable; displaying the unmodified input: " + ex.Message);
            Dispose();
            return false;
        }
    }

    public Texture2D Execute(GraphicsDevice graphics, FullscreenQuad quad, Texture2D input, in BloomSettings settings)
    {
        if (targets.Owns(input) || GraphicsPass.IsCurrentTarget(graphics, input)) return input;
        using var guard = GraphicsPass.Capture(graphics, 2);
        bool bound = false;

        try
        {
            Texture2D bloomSrc = FilterSnow(input);
            Vector4 bloomVec = settings.ToVector4();
            Vector2 srcTexel = new(1f / Math.Max(1, bloomSrc.Width), 1f / Math.Max(1, bloomSrc.Height));

            shader.SetBloomParams(in bloomVec);
            shader.SetRoundoff(targets.Roundoff);
            graphics.DepthStencilState = DepthStencilState.None;
            graphics.RasterizerState = RasterizerState.CullNone;
            graphics.SamplerStates[0] = SamplerState.LinearClamp;
            graphics.SamplerStates[1] = SamplerState.LinearClamp;
            bound = quad.Bind(graphics);

            Target(graphics, targets.Mip(0));
            graphics.BlendState = BlendState.Opaque;
            shader.SetTexelSize(in srcTexel);
            shader.SetScene(bloomSrc);
            shader.DrawPrefilter(graphics, quad, bound);

            int mipCount = targets.ActiveMipLevels;
            for (int i = 1; i < mipCount; i++)
            {
                Target(graphics, targets.Mip(i));
                shader.SetTexelSize(in targets.TexelSize(i - 1));
                shader.SetScene(targets.Mip(i - 1));
                shader.DrawDownsample(graphics, quad, bound);
            }

            graphics.BlendState = merge;
            for (int i = mipCount - 1; i > 0; i--)
            {
                Target(graphics, targets.Mip(i - 1));
                // The source is already the average of all coarser levels.
                // Merge by sample count, not addition: DC gain stays exactly
                // one with 2, 3 or 4 mips, including the 8-bit low tier.
                int samples = mipCount - i;
                shader.SetScaleWeight(samples / (samples + 1f));
                shader.SetTexelSize(in targets.TexelSize(i));
                shader.SetScene(targets.Mip(i));
                shader.DrawUpsample(graphics, quad, bound);
            }

            Target(graphics, targets.Output);
            graphics.BlendState = BlendState.Opaque;
            shader.SetTexelSize(new Vector2(1f / Math.Max(1, input.Width), 1f / Math.Max(1, input.Height)));
            shader.SetScene(input);
            shader.SetBloom(targets.Mip(0));
            shader.DrawComposite(graphics, quad, bound);

            return targets.Output;
        }
        finally
        {
            shader.ClearBindings(graphics);
            if (bound) FullscreenQuad.Unbind(graphics);
        }
    }

    private static Texture2D FilterSnow(Texture2D source)
    {
        if (source is not RenderTarget2D rt) return source;
        Texture2D filtered = SnowBloomBridge.FilterBloomSource(rt);
        return filtered != null && !filtered.IsDisposed && ReferenceEquals(filtered.GraphicsDevice, source.GraphicsDevice) &&
            filtered.Format == source.Format && filtered.Width == source.Width && filtered.Height == source.Height &&
            filtered is not RenderTarget2D { IsContentLost: true } ? filtered : source;
    }

    private static void Target(GraphicsDevice graphics, RenderTarget2D target)
    {
        // The last downsample input becomes the first upsample destination.
        // Unbind explicitly; do not rely on D3D auto-unbind or GL feedback behavior.
        graphics.Textures[0] = null;
        graphics.Textures[1] = null;
        graphics.SetRenderTarget(target);
    }

    public void OnDeviceResetting() => targets.DisposeTargets();

    public void Dispose()
    {
        targets.Dispose();
        shader.Dispose();
        merge?.Dispose();
        merge = null;
    }
}
