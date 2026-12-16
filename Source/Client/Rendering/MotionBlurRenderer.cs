using System;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Motion;

namespace Vostok.Rendering;

public readonly struct MotionBlurShadow
{
    public readonly Vec2 Offset;
    public readonly float Opacity;

    public MotionBlurShadow(Vec2 offset, float opacity)
    {
        Offset = float.IsFinite(offset.X) && float.IsFinite(offset.Y) ? offset : default;
        Opacity = float.IsFinite(opacity) ? Math.Clamp(opacity, 0f, 1f) : 0f;
    }
}

public sealed class MotionBlurRenderer : IDisposable
{
    private const float Inv255 = 1f / 255f;
    private static readonly float[] SrgbToLinear = BuildSrgbLut();
    private static readonly BlendState PremultipliedAlphaBlend = new()
    {
        ColorSourceBlend = Blend.One,
        ColorDestinationBlend = Blend.InverseSourceAlpha,
        AlphaSourceBlend = Blend.One,
        AlphaDestinationBlend = Blend.InverseSourceAlpha
    };

    private readonly GraphicsDevice device;
    private readonly Effect effect;
    private readonly EffectPass pass;
    private readonly EffectParameter image, source, textureSize, tint, count, sampleX, sampleY, shadowParameter;
    private readonly Vector4[] rowsX = new Vector4[MotionShutter.MaxSamples];
    private readonly Vector4[] rowsY = new Vector4[MotionShutter.MaxSamples];
    private readonly VertexPositionTexture[] vertices = new VertexPositionTexture[4];

    private Texture2D lastTexture;
    private Rectangle lastRegion;
    private float invTexW, invTexH;
    private uint lastColor;
    private Vec2 lastShadowOffset;
    private float lastShadowOpacity = float.NaN;
    private int lastCount = -1;
    private bool hasColor, disposed, drawing;

    public GraphicsDevice Device => device;
    public long DrawCalls { get; private set; }
    public long SamplePixels { get; private set; }
    public int LastSamples { get; private set; }
    public float LastTravel { get; private set; }
    internal bool IsDisposed => disposed;

    private static float[] BuildSrgbLut()
    {
        float[] lut = new float[256];
        for (int i = 0; i < 256; i++)
        {
            float f = i * Inv255;
            lut[i] = f <= 0.04045f ? f * (1f / 12.92f) : MathF.Pow((f + 0.055f) * (1f / 1.055f), 2.4f);
        }
        return lut;
    }

    public MotionBlurRenderer(GraphicsDevice device, byte[] shader)
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));
        effect = new Effect(device, shader ?? throw new ArgumentNullException(nameof(shader)));
        try
        {
            EffectParameter RequireParameter(string name) =>
                effect.Parameters[name] ?? throw new InvalidDataException("Motion shader parameter absent: " + name);

            image = RequireParameter("xImage");
            source = RequireParameter("xSource");
            textureSize = RequireParameter("xTextureSize");
            tint = RequireParameter("xTint");
            count = RequireParameter("xCount");
            sampleX = RequireParameter("xSampleX");
            sampleY = RequireParameter("xSampleY");
            shadowParameter = RequireParameter("xShadow");

            EffectTechnique technique = effect.Techniques["MotionExposure"]
                ?? throw new InvalidDataException("MotionExposure technique is absent.");
            if (technique.Passes.Count == 0)
                throw new InvalidDataException("MotionExposure technique has no passes.");

            effect.CurrentTechnique = technique;
            pass = technique.Passes[0];

            if (sampleX.Elements.Count != MotionShutter.MaxSamples || sampleY.Elements.Count != MotionShutter.MaxSamples)
                throw new InvalidDataException("Motion shader sample budget differs from MotionShutter.");

            device.DeviceResetting += OnDeviceResetting;
        }
        catch
        {
            effect.Dispose();
            throw;
        }
    }

    private void OnDeviceResetting(object sender, EventArgs e)
    {
        lastTexture = null;
        lastCount = -1;
        lastShadowOpacity = float.NaN;
        hasColor = false;
    }

    public bool Draw<T>(Texture2D texture, Rectangle region, Color color, in T path, in MotionShutter shutter,
        Vec2 origin, SpriteBatch batch = null, Matrix? transform = null, MotionBlurShadow shadow = default, Action flush = null) where T : IMotionPath2D
    {
        if (disposed) throw new ObjectDisposedException(nameof(MotionBlurRenderer));
        if (device.IsDisposed) throw new ObjectDisposedException(nameof(GraphicsDevice));
        if (drawing) throw new InvalidOperationException("Motion blur renderer is not reentrant.");
        if (batch is { IsDisposed: true } || !SpriteBatchPause.Supported(batch) || batch?.GetCurrentEffect() != null) return false;

        Matrix matrix = transform ?? SpriteBatchPause.MatrixOf(batch);
        if (matrix.M13 != 0f || matrix.M14 != 0f || matrix.M23 != 0f || matrix.M24 != 0f || matrix.M43 != 0f || matrix.M44 != 1f ||
            !float.IsFinite(matrix.M11) || !float.IsFinite(matrix.M12) ||
            !float.IsFinite(matrix.M21) || !float.IsFinite(matrix.M22) ||
            !float.IsFinite(matrix.M41) || !float.IsFinite(matrix.M42))
            return false;

        var view = new Affine2(matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.M41, matrix.M42);
        Span<MotionExposureTap> taps = stackalloc MotionExposureTap[MotionShutter.MaxSamples];
        MotionFootprint footprint = MotionExposure.Build(path, shutter, origin, view, taps);
        int samples = footprint.Samples;
        LastSamples = samples;
        LastTravel = footprint.Travel;
        if (samples <= 0) return false;
        if (samples > MotionShutter.MaxSamples)
            throw new InvalidOperationException("Motion exposure sample count exceeds shader budget.");

        if (texture == null || texture.IsDisposed || !ReferenceEquals(texture.GraphicsDevice, device) ||
            region.Width < 1 || region.Height < 1 || region.X < 0 || region.Y < 0 ||
            region.Width > texture.Width - region.X || region.Height > texture.Height - region.Y)
            throw new ArgumentException("Motion source texture or atlas region is invalid.", nameof(texture));

        Viewport viewport = device.Viewport;
        if (viewport.Width <= 0 || viewport.Height <= 0) return false;
        if (!float.IsFinite(footprint.Left) || !float.IsFinite(footprint.Top) ||
            !float.IsFinite(footprint.Right) || !float.IsFinite(footprint.Bottom))
            return false;

        bool hasShadow = shadow.Opacity > 0f;
        float left = footprint.Left;
        float top = footprint.Top;
        float right = footprint.Right;
        float bottom = footprint.Bottom;
        if (hasShadow)
        {
            if (shadow.Offset.X < 0f) left += shadow.Offset.X; else right += shadow.Offset.X;
            if (shadow.Offset.Y < 0f) top += shadow.Offset.Y; else bottom += shadow.Offset.Y;
        }

        left = MathF.Max(0f, MathF.Floor(left));
        top = MathF.Max(0f, MathF.Floor(top));
        right = MathF.Min(viewport.Width, MathF.Ceiling(right));
        bottom = MathF.Min(viewport.Height, MathF.Ceiling(bottom));
        if (!(right > left && bottom > top)) return true;

        drawing = true;
        try
        {
            flush?.Invoke();
            using var pause = new SpriteBatchPause(batch);
            using var state = GraphicsPass.Capture(device);

            ReadOnlySpan<MotionExposureTap> activeTaps = taps.Slice(0, samples);
            Span<Vector4> rx = rowsX.AsSpan(0, samples);
            Span<Vector4> ry = rowsY.AsSpan(0, samples);
            for (int i = 0; i < samples; i++)
            {
                ref readonly MotionExposureTap tap = ref activeTaps[i];
                rx[i] = new Vector4(tap.X.X, tap.X.Y, tap.X.Z, tap.X.W);
                ry[i] = new Vector4(tap.Y.X, tap.Y.Y, tap.Y.Z, tap.Y.W);
            }

            float xScale = 2f / viewport.Width;
            float yScale = -2f / viewport.Height;
            float ndcL = left * xScale - 1f;
            float ndcR = right * xScale - 1f;
            float ndcT = top * yScale + 1f;
            float ndcB = bottom * yScale + 1f;
            vertices[0] = new(new(ndcL, ndcT, 0f), new(left, top));
            vertices[1] = new(new(ndcR, ndcT, 0f), new(right, top));
            vertices[2] = new(new(ndcL, ndcB, 0f), new(left, bottom));
            vertices[3] = new(new(ndcR, ndcB, 0f), new(right, bottom));

            bool textureChanged = !ReferenceEquals(lastTexture, texture);
            if (textureChanged)
            {
                lastTexture = texture;
                invTexW = 1f / texture.Width;
                invTexH = 1f / texture.Height;
                image.SetValue(texture);
                textureSize.SetValue(new Vector2(texture.Width, texture.Height));
            }
            if (textureChanged || lastRegion != region)
            {
                lastRegion = region;
                source.SetValue(new Vector4(region.Left * invTexW, region.Top * invTexH, region.Right * invTexW, region.Bottom * invTexH));
            }
            if (!hasColor || lastColor != color.PackedValue)
            {
                hasColor = true;
                lastColor = color.PackedValue;
                tint.SetValue(new Vector4(SrgbToLinear[color.R], SrgbToLinear[color.G], SrgbToLinear[color.B], color.A * Inv255));
            }
            if (lastShadowOpacity != shadow.Opacity || (hasShadow && lastShadowOffset != shadow.Offset))
            {
                lastShadowOpacity = shadow.Opacity;
                lastShadowOffset = shadow.Offset;
                shadowParameter.SetValue(new Vector4(shadow.Offset.X, shadow.Offset.Y, shadow.Opacity, 0f));
            }
            if (lastCount != samples)
            {
                lastCount = samples;
                count.SetValue(samples);
            }
            sampleX.SetValue(rowsX);
            sampleY.SetValue(rowsY);

            device.BlendState = PremultipliedAlphaBlend;
            device.DepthStencilState = DepthStencilState.None;
            device.RasterizerState = RasterizerState.CullNone;
            device.SamplerStates[0] = SamplerState.PointClamp;
            pass.Apply();
            device.DrawUserPrimitives(PrimitiveType.TriangleStrip, vertices, 0, 2);

            DrawCalls++;
            float footprintArea = MathF.Max(0f, footprint.Right - footprint.Left) * MathF.Max(0f, footprint.Bottom - footprint.Top);
            SamplePixels += (long)MathF.Ceiling(footprintArea) * samples;
            return true;
        }
        finally
        {
            drawing = false;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        if (drawing) throw new InvalidOperationException("Cannot dispose an active motion pass.");
        disposed = true;
        device.DeviceResetting -= OnDeviceResetting;
        lastTexture = null;
        effect.Dispose();
    }
}

public static class MotionBlur
{
    private static MotionBlurRenderer renderer;
    private static bool unavailable;

    public static bool Enabled { get; set; } = true;
    public static MotionShutter Shutter { get; set; } = MotionShutter.Default;
    public static MotionBlurRenderer Renderer => renderer;

    public static void Initialize(GraphicsDevice device, byte[] shader)
    {
        var next = new MotionBlurRenderer(device, shader);
        MotionBlurRenderer previous = renderer;
        try
        {
            previous?.Dispose();
        }
        catch
        {
            next.Dispose();
            throw;
        }
        renderer = next;
        unavailable = false;
    }

    private static MotionBlurRenderer Acquire(GraphicsDevice device)
    {
        if (unavailable || device == null || device.IsDisposed) return null;
        MotionBlurRenderer current = renderer;
        if (current != null && !current.IsDisposed && ReferenceEquals(current.Device, device)) return current;

        string path = OperatingSystem.IsWindows() ? "Shaders/motionblur_dx11.mgfxo" : "Shaders/motionblur_opengl.mgfxo";
        try
        {
            path = ModAssets.Resolve(path);
            Initialize(device, File.ReadAllBytes(path));
            return renderer;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            unavailable = true;
            ModLog.Error($"motion blur shader unavailable: {path}: {error.Message}");
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Draw<T>(SpriteBatch batch, Texture2D texture, Rectangle region, Color tint, in T path, Vec2 origin, MotionBlurShadow shadow = default) where T : IMotionPath2D =>
        Draw(batch, texture, region, tint, in path, origin, Shutter, shadow);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Draw<T>(SpriteBatch batch, Texture2D texture, Rectangle region, Color tint, in T path, Vec2 origin, MotionShutter shutter, MotionBlurShadow shadow = default) where T : IMotionPath2D =>
        Enabled && batch is { IsDisposed: false } && Acquire(batch.GraphicsDevice) is { } active &&
        active.Draw(texture, region, tint, in path, in shutter, origin, batch, shadow: shadow);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Draw<T>(GraphicsDevice device, Texture2D texture, Rectangle region, Color tint, in T path, Vec2 origin, MotionBlurShadow shadow = default, Action flush = null) where T : IMotionPath2D =>
        Enabled && Acquire(device) is { } active &&
        active.Draw(texture, region, tint, in path, Shutter, origin, shadow: shadow, flush: flush);

    public static void Release()
    {
        renderer?.Dispose();
        renderer = null;
        unavailable = false;
    }
}