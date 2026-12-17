using System;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Weather;

namespace Vostok.Rendering;

internal static class VostokPostProcess
{
    private static PostProcessPipeline pipeline;

    internal static Texture2D Apply(GraphicsDevice graphics, Texture2D source)
    {
        if (graphics == null || graphics.IsDisposed || source == null || source.IsDisposed) return source;
        BloomSettings settings = BloomSettings.FromVisualSettings();
        return settings.IsActive ? Apply(graphics, source, in settings) : source;
    }

    internal static Texture2D Apply(GraphicsDevice graphics, Texture2D source, in BloomSettings settings)
    {
        if (graphics == null || graphics.IsDisposed || source == null || source.IsDisposed || !settings.IsActive)
            return source;

        pipeline ??= new PostProcessPipeline(new BloomPass());
        return pipeline.Execute(graphics, source, in settings);
    }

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
        Threshold = Math.Clamp(threshold, 0.15f, 1.50f);
        Knee = Math.Clamp(knee, 0.08f, 0.55f);
        Intensity = Math.Clamp(intensity, 0f, 1.15f);
        Radius = Math.Clamp(radius, 0.25f, 2.0f);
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
            catch (Exception ex)
            {
                pass.OnDeviceResetting();
                if (++runtimeErrors >= MaxRuntimeErrors)
                {
                    disabled = true;
                    DisposePasses();
                    ModLog.Error("postprocess disabled after gpu errors: " + ex.Message);
                }
                else
                {
                    ModLog.Error("postprocess gpu error: " + ex.Message);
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
    private EffectParameter texelSize, bloomParams, sceneTex, bloomTex, scaleWeight;

    internal bool IsLoaded => effect != null && !effect.IsDisposed;

    internal void Load(GraphicsDevice graphics)
    {
        Dispose();
        string profile = OperatingSystem.IsWindows() ? "dx11" : "opengl";
        string path = ModAssets.Resolve("Shaders/vostok_post_" + profile + ".mgfxo");
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            throw new FileNotFoundException("shader file not found", path);

        Effect fx = new(graphics, File.ReadAllBytes(path));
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
        fx.Techniques[name] ?? throw new InvalidDataException("missing technique " + name);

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
        texelSize = bloomParams = sceneTex = bloomTex = scaleWeight = null;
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
    private SurfaceFormat? mipFormat;
    private int width, height, activeMips;
    private bool usedHalfFloat;

    internal int ActiveMipLevels => activeMips;
    internal RenderTarget2D Output { get; private set; }
    internal RenderTarget2D Mip(int i) => mips[i];
    internal ref readonly Vector2 TexelSize(int i) => ref texelSizes[i];

    internal void EnsureSize(GraphicsDevice graphics, int w, int h)
    {
        int desiredMips = Math.Clamp(VisualSettings.BloomMipCount, 2, MaxMipLevels);
        bool wantHalf = VisualSettings.BloomUseHalfFloat;
        if (IsValid(w, h, desiredMips, wantHalf)) return;
        DisposeTargets();

        Output = new RenderTarget2D(graphics, w, h, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
        int mw = w, mh = h;
        activeMips = desiredMips;
        usedHalfFloat = wantHalf;
        for (int i = 0; i < activeMips; i++)
        {
            mw = Math.Max(4, mw >> 1);
            mh = Math.Max(4, mh >> 1);
            RenderTargetUsage usage = i < activeMips - 1 ? RenderTargetUsage.PreserveContents : RenderTargetUsage.DiscardContents;
            mips[i] = CreateMip(graphics, mw, mh, usage, wantHalf);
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

    private RenderTarget2D CreateMip(GraphicsDevice graphics, int w, int h, RenderTargetUsage usage, bool wantHalf)
    {
        if (!wantHalf)
            return new RenderTarget2D(graphics, w, h, false, SurfaceFormat.Color, DepthFormat.None, 0, usage);
        if (mipFormat.HasValue)
            return new RenderTarget2D(graphics, w, h, false, mipFormat.Value, DepthFormat.None, 0, usage);

        try
        {
            RenderTarget2D rt = new(graphics, w, h, false, SurfaceFormat.HalfVector4, DepthFormat.None, 0, usage);
            mipFormat = SurfaceFormat.HalfVector4;
            return rt;
        }
        catch
        {
            mipFormat = SurfaceFormat.Color;
            return new RenderTarget2D(graphics, w, h, false, SurfaceFormat.Color, DepthFormat.None, 0, usage);
        }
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

    public void Dispose()
    {
        DisposeTargets();
        mipFormat = null;
    }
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

        if (!shader.IsLoaded)
        {
            try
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
            catch (Exception ex)
            {
                fatal = true;
                ModLog.Error("postprocess shader failed: " + ex.Message);
                Dispose();
                return false;
            }
        }

        targets.EnsureSize(graphics, width, height);
        return true;
    }

    public Texture2D Execute(GraphicsDevice graphics, FullscreenQuad quad, Texture2D input, in BloomSettings settings)
    {
        using var guard = GraphicsPass.Capture(graphics, 2);
        bool bound = false;

        try
        {
            Texture2D bloomSrc = FilterSnow(input);
            Vector4 bloomVec = settings.ToVector4();
            Vector2 srcTexel = new(1f / Math.Max(1, bloomSrc.Width), 1f / Math.Max(1, bloomSrc.Height));

            shader.SetBloomParams(in bloomVec);
            graphics.DepthStencilState = DepthStencilState.None;
            graphics.RasterizerState = RasterizerState.CullNone;
            graphics.SamplerStates[0] = SamplerState.LinearClamp;
            graphics.SamplerStates[1] = SamplerState.LinearClamp;
            bound = quad.Bind(graphics);

            graphics.SetRenderTarget(targets.Mip(0));
            graphics.BlendState = BlendState.Opaque;
            shader.SetTexelSize(in srcTexel);
            shader.SetScene(bloomSrc);
            shader.DrawPrefilter(graphics, quad, bound);

            int mipCount = targets.ActiveMipLevels;
            for (int i = 1; i < mipCount; i++)
            {
                graphics.SetRenderTarget(targets.Mip(i));
                shader.SetTexelSize(in targets.TexelSize(i - 1));
                shader.SetScene(targets.Mip(i - 1));
                shader.DrawDownsample(graphics, quad, bound);
            }

            graphics.BlendState = merge;
            for (int i = mipCount - 1; i > 0; i--)
            {
                graphics.SetRenderTarget(targets.Mip(i - 1));
                // The source is already the average of all coarser levels.
                // Merge by sample count, not addition: DC gain stays exactly
                // one with 2, 3 or 4 mips, including the 8-bit low tier.
                int samples = mipCount - i;
                shader.SetScaleWeight(samples / (samples + 1f));
                shader.SetTexelSize(in targets.TexelSize(i));
                shader.SetScene(targets.Mip(i));
                shader.DrawUpsample(graphics, quad, bound);
            }

            graphics.SetRenderTarget(targets.Output);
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
        return filtered != null && !filtered.IsDisposed ? filtered : source;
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