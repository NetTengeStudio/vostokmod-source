using System;
using System.IO;
using System.Runtime.InteropServices;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Rendering;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

/// <summary>
/// 64-byte GPU particle quad vertex for AirPowder (Mist/Spray/Spindrift) and AirClods (Crust shards / Clods).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct SnowVertex : IVertexType
{
    public static readonly VertexDeclaration Declaration = new(
        new VertexElement(0, VertexElementFormat.Vector4, VertexElementUsage.Position, 0),
        new VertexElement(16, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 0),
        new VertexElement(32, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 1),
        new VertexElement(48, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 2));

    public Vector4 Position; // x, -y, 0, 1
    public Vector4 Material; // particle uv.x, uv.y, alpha/comp, seed
    public Vector4 Detail;   // r, len, stain, solidity
    public Vector4 Relief;   // form, 0, 0, 0

    VertexDeclaration IVertexType.VertexDeclaration => Declaration;
}

/// <summary>
/// Unified GPU renderer for the reconstructed VostokMod snow pipeline:
///   - ChainCover (Pass 0 back snow &amp; recessed cavities, Pass 1 selective foreground collar)
///     driven by paired 2-row HalfVector4 SnowProfileAtlas + static SnowChainMesh + CoverAlbedo + LightMapTex
///   - AirPowder &amp; AirClods (3-tier contact VFX + SnowFlights slabs/clods/grains)
///   - Powder (Mi-8 rotor outwash)
/// </summary>
internal sealed class SnowSurfaceRenderer : IDisposable
{
    internal const string MaterialAsset = "Content/Weather/SnowSurfaceTex.png";
    internal const string FallbackMaterialAsset = "Content/Weather/Snow/crystal-albedo.png";
    private const int VertexBytes = 64, RotorVertexBytes = 80;

    private struct RotorVertex : IVertexType
    {
        private static readonly VertexDeclaration Declaration = new(
            new VertexElement(0, VertexElementFormat.Vector4, VertexElementUsage.Position, 0),
            new VertexElement(16, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 0),
            new VertexElement(32, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 1),
            new VertexElement(48, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 2),
            new VertexElement(64, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 3));

        public Vector4 Position, Material, Detail, Relief, Shadow;
        VertexDeclaration IVertexType.VertexDeclaration => Declaration;
    }

    private readonly GraphicsDevice device;
    // Straight material colour, separate coverage. NonPremultiplied uses
    // SrcAlpha for alpha as well and would square thin crystal coverage,
    // allowing the sky behind fully lit flakes to shine through twice.
    internal readonly BlendState MaterialBlend = new() {
        ColorSourceBlend = Blend.SourceAlpha, ColorDestinationBlend = Blend.InverseSourceAlpha,
        AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.InverseSourceAlpha
    };
    private readonly SnowProfileAtlas profileAtlas;
    private readonly SnowChainMesh chainMesh;
    private Effect snowEffect;
    private EffectTechnique rotorTech, chainCoverTech, airPowderTech, airClodsTech;
    private EffectParameter matrixParam, sunParam, skyParam, pixelParam, maskParam, passLayerParam, snowQualityParam;
    private EffectParameter moonParam, visibilityParam, lightWindowParam;
    private EffectParameter frontSkirtParam, albedoParam, atlasInfoParam, profileParam, lightMapParamsParam, emitterTexParam;

    internal const int PowderCapacity = 6 * (14 * SnowFlights.Capacity + SnowParticles.Capacity);
    internal const int ClodCapacity = 6 * (8 * SnowFlights.Capacity + SnowParticles.Capacity);
    private SnowVertex[] powderVertices = new SnowVertex[PowderCapacity];
    private SnowVertex[] clodVertices = new SnowVertex[ClodCapacity];
    private readonly RotorVertex[] rotorVertices = new RotorVertex[6 * SnowParticles.Capacity];
    private Texture2D albedo;
    private DynamicVertexBuffer rotorBuffer, powderBuffer, clodBuffer;
    private int rotorCount;
    private uint rotorStamp;
    private bool rotorPrepared;
    private WeatherRect rotorView;
    private float rotorPixel, rotorFraction;
    private Vector2 lastSunDir = new(0.45f, 0.88f);
    private float lastDirectSun = 0.6f;
    private Vector3 lastSkyTint = new(0.75f, 0.84f, 0.94f);
    private RenderTarget2D filteredBloom;
    private SpriteBatch copyScene;
    private SnowField preparedField;
    private ulong coverSequence, preparedCover;
    private uint preparedEpoch, preparedRevision;
    private Vector3 preparedFrontSkirt;
    private WeatherRect preparedCoverView;

    internal long UploadedBytes { get; private set; }
    internal long SectionsBuilt => chainMesh?.QuadCount ?? 0;
    internal long SlicesBuilt => profileAtlas?.UploadedRows ?? 0;
    internal SnowParticles Particles { get; set; }
    internal bool HasCoverMaterial => chainCoverTech != null && profileParam != null && atlasInfoParam != null;

    internal void InvalidateCoverFrame()
    {
        preparedCover = 0;
        preparedField = null;
    }

    internal void PrepareCoverFrame(SnowField snow, in WeatherRect view)
    {
        InvalidateCoverFrame();
        if (snow == null || !HasCoverMaterial || snow.Topology is not { } topo || topo.Chains.Length == 0) return;
        uint epoch = snow.TopologyEpoch, revision = snow.Revision;
        // Uploads change no render target or vertex binding. Keep the
        // existing pipeline/sampler state scoped before native light staging.
        using var pass = GraphicsPass.CaptureInPlace(device, 4);
        if (profileAtlas.Texture is { } previousTexture)
            for (int slot = 0; slot < 4; slot++)
                if (ReferenceEquals(device.Textures[slot], previousTexture)) device.Textures[slot] = null;
        profileAtlas.Bind(topo);
        chainMesh.Build(topo, profileAtlas, snow);
        long prevAtlasBytes = profileAtlas.UploadedBytes;
        profileAtlas.SyncFromField(snow, view, chainMesh);
        UploadedBytes += profileAtlas.UploadedBytes - prevAtlasBytes;
        if (chainMesh.QuadCount == 0 || !ResourcesReady() || snow.TopologyEpoch != epoch || snow.Revision != revision) return;

        preparedFrontSkirt = new Vector3(SnowTuning.FrontLipRatio, SnowTuning.FrontSkirtOpaque, SnowTuning.FrontSkirtFadeEnd);
        preparedField = snow;
        preparedEpoch = epoch;
        preparedRevision = revision;
        preparedCoverView = view;
        if (++coverSequence == 0) coverSequence = 1;
        preparedCover = coverSequence;
    }

    private bool ResourcesReady() => profileAtlas.Texture is { IsDisposed: false } &&
        chainMesh.VertexBuffer is { IsDisposed: false } && chainMesh.IndexBuffer is { IsDisposed: false };

    internal bool CoverFrameReady(SnowField snow) => preparedCover != 0 && ReferenceEquals(preparedField, snow) &&
        snow.TopologyEpoch == preparedEpoch && snow.Revision == preparedRevision && ResourcesReady();

    internal bool TryReadPackedCover(SnowField snow, int support, float x, out PackedSnowCover sample)
    {
        sample = default;
        if (!CoverFrameReady(snow) || !snow.Supported(support) || x < preparedCoverView.Left || x > preparedCoverView.Right)
            return false;
        int chain = snow.Topology.Nodes[support].ChainId;
        return chainMesh.DrawSpanOverlaps(chain, preparedCoverView) &&
            chainMesh.TrySamplePackedProfile(profileAtlas, snow, chain, x, preparedFrontSkirt.X, out sample);
    }

    internal SnowSurfaceRenderer(GraphicsDevice device, byte[] shaderBytes)
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));
        try
        {
            profileAtlas = new SnowProfileAtlas(device);
            chainMesh = new SnowChainMesh(device);
            snowEffect = new Effect(device, shaderBytes);
            rotorTech = snowEffect.Techniques["Powder"] ?? throw new InvalidOperationException("Snow Powder technique missing");
            chainCoverTech = snowEffect.Techniques["ChainCover"] ?? throw new InvalidOperationException("Snow ChainCover technique missing");
            airPowderTech = snowEffect.Techniques["AirPowder"] ?? throw new InvalidOperationException("Snow AirPowder technique missing");
            airClodsTech = snowEffect.Techniques["AirClods"] ?? throw new InvalidOperationException("Snow AirClods technique missing");
            matrixParam = Param("MatrixTransform");
            sunParam = Param("Sun");
            moonParam = Param("Moon");
            visibilityParam = Param("SkyVisibilityTex");
            lightWindowParam = Param("SnowLightWindow");
            skyParam = Param("Sky");
            pixelParam = snowEffect.Parameters["PixelMetres"];
            maskParam = Param("MaterialPass");
            passLayerParam = snowEffect.Parameters["PassLayer"];
            snowQualityParam = snowEffect.Parameters["SnowQuality"];
            frontSkirtParam = snowEffect.Parameters["FrontSkirtParams"];
            albedoParam = Param("CoverAlbedo");
            atlasInfoParam = Param("AtlasInfo");
            profileParam = Param("SnowProfile");
            lightMapParamsParam = Param("LightMapParams");
            emitterTexParam = Param("LightMapTex");
            rotorBuffer = new DynamicVertexBuffer(device, typeof(RotorVertex), rotorVertices.Length, BufferUsage.WriteOnly);
            EnsureVertexBuffer(ref powderBuffer, PowderCapacity);
            EnsureVertexBuffer(ref clodBuffer, ClodCapacity);
            LoadAlbedo();
        }
        catch { Dispose(); throw; }
        device.DeviceResetting += OnReset;
    }

    private EffectParameter Param(string name) =>
        snowEffect.Parameters[name] ?? throw new InvalidOperationException("Snow material parameter missing: " + name);

    /// <summary>
    /// Safe atomic hot-reload of snow shader + crystal-albedo.png on the GPU thread.
    /// Stages and validates new GPU resources first; rolls back untouched on any error.
    /// </summary>
    internal bool TryReloadMaterial(byte[] shaderBytes, out string error)
    {
        error = null;
        if (shaderBytes == null || shaderBytes.Length < 32 ||
            shaderBytes[0] != (byte)'M' || shaderBytes[1] != (byte)'G' || shaderBytes[2] != (byte)'F' || shaderBytes[3] != (byte)'X')
        {
            error = "Invalid MGFX header";
            return false;
        }
        if (shaderBytes[4] != 8)
        {
            error = $"Incompatible MGFX version {shaderBytes[4]} (Barotrauma requires MGFX v8)";
            return false;
        }
        Effect stagedEffect = null;
        Texture2D stagedAlbedo = null;
        try
        {
            stagedEffect = new Effect(device, shaderBytes);
            EffectTechnique nRotor = stagedEffect.Techniques["Powder"] ?? throw new InvalidOperationException("Missing Powder technique");
            EffectTechnique nChainCover = stagedEffect.Techniques["ChainCover"] ?? throw new InvalidOperationException("Missing ChainCover technique");
            EffectTechnique nAirPowder = stagedEffect.Techniques["AirPowder"] ?? throw new InvalidOperationException("Missing AirPowder technique");
            EffectTechnique nAirClods = stagedEffect.Techniques["AirClods"] ?? throw new InvalidOperationException("Missing AirClods technique");
            EffectParameter nMat = stagedEffect.Parameters["MatrixTransform"] ?? throw new InvalidOperationException("Missing MatrixTransform");
            EffectParameter nSun = stagedEffect.Parameters["Sun"] ?? throw new InvalidOperationException("Missing Sun");
            EffectParameter nMoon = stagedEffect.Parameters["Moon"] ?? throw new InvalidOperationException("Missing Moon");
            EffectParameter nVisibility = stagedEffect.Parameters["SkyVisibilityTex"] ?? throw new InvalidOperationException("Missing SkyVisibilityTex");
            EffectParameter nWindow = stagedEffect.Parameters["SnowLightWindow"] ?? throw new InvalidOperationException("Missing SnowLightWindow");
            EffectParameter nSky = stagedEffect.Parameters["Sky"] ?? throw new InvalidOperationException("Missing Sky");
            EffectParameter nPix = stagedEffect.Parameters["PixelMetres"];
            EffectParameter nMask = stagedEffect.Parameters["MaterialPass"] ?? throw new InvalidOperationException("Missing MaterialPass");
            EffectParameter nPass = stagedEffect.Parameters["PassLayer"];
            EffectParameter nQual = stagedEffect.Parameters["SnowQuality"];
            EffectParameter nFrontSkirt = stagedEffect.Parameters["FrontSkirtParams"];
            EffectParameter nAlb = stagedEffect.Parameters["CoverAlbedo"] ?? throw new InvalidOperationException("Missing CoverAlbedo");
            EffectParameter nAtlasInfo = stagedEffect.Parameters["AtlasInfo"] ?? throw new InvalidOperationException("Missing AtlasInfo");
            EffectParameter nProfile = stagedEffect.Parameters["SnowProfile"] ?? throw new InvalidOperationException("Missing SnowProfile");
            EffectParameter nLmParams = stagedEffect.Parameters["LightMapParams"] ?? throw new InvalidOperationException("Missing LightMapParams");
            EffectParameter nLmTex = stagedEffect.Parameters["LightMapTex"] ?? throw new InvalidOperationException("Missing LightMapTex");

            stagedAlbedo = BuildAlbedoTexture();

            Effect oldEffect = snowEffect;
            Texture2D oldAlbedo = albedo;

            snowEffect = stagedEffect;
            rotorTech = nRotor;
            chainCoverTech = nChainCover;
            airPowderTech = nAirPowder;
            airClodsTech = nAirClods;
            matrixParam = nMat;
            sunParam = nSun;
            moonParam = nMoon;
            visibilityParam = nVisibility;
            lightWindowParam = nWindow;
            skyParam = nSky;
            pixelParam = nPix;
            maskParam = nMask;
            passLayerParam = nPass;
            snowQualityParam = nQual;
            frontSkirtParam = nFrontSkirt;
            albedoParam = nAlb;
            atlasInfoParam = nAtlasInfo;
            profileParam = nProfile;
            lightMapParamsParam = nLmParams;
            emitterTexParam = nLmTex;
            albedo = stagedAlbedo;
            InvalidateCoverFrame();

            stagedEffect = null;
            stagedAlbedo = null;
            oldEffect?.Dispose();
            oldAlbedo?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            stagedEffect?.Dispose();
            stagedAlbedo?.Dispose();
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Bakes grayscale crystal-albedo.png into a full-range packed RGBA Polar Material Map:
    ///   R = contrast-stretched granular height [0..1]
    ///   G = Sobel tangent-space micro-normal X * 0.5 + 0.5
    ///   B = Sobel tangent-space micro-normal Y * 0.5 + 0.5
    ///   A = high-frequency angular fracture / crystal facet sparkle mask [0..1]
    /// Shared identically by production SnowSurfaceRenderer and offline SnowVerify DX11 harness.
    /// </summary>
    internal static Color[] BakePolarMaterialPixels(Color[] sourcePixels, int width)
    {
        int n = width * width;
        float[] h = new float[n];
        float minL = 1f, maxL = 0f;
        for (int i = 0; i < n; i++)
        {
            float l = sourcePixels[i].R * (1f / 255f);
            h[i] = l;
            if (l < minL) minL = l;
            if (l > maxL) maxL = l;
        }
        float invSpan = 1f / MathF.Max(0.04f, maxL - minL);
        for (int i = 0; i < n; i++)
        {
            float stretched = Math.Clamp((h[i] - minL) * invSpan, 0f, 1f);
            // Gentle S-curve gives crisp tactile grain pits & ridges without clipping midtones
            h[i] = stretched * stretched * (3f - 2f * stretched);
        }

        Color[] packed = new Color[n];
        int mask = width - 1;
        const float normalGain = 2.65f;
        for (int y = 0; y < width; y++)
        {
            int ym = (y - 1) & mask;
            int yp = (y + 1) & mask;
            int rowM = ym * width, row0 = y * width, rowP = yp * width;
            for (int x = 0; x < width; x++)
            {
                int xm = (x - 1) & mask;
                int xp = (x + 1) & mask;

                float tl = h[rowM + xm], tc = h[rowM + x], tr = h[rowM + xp];
                float ml = h[row0 + xm], mc = h[row0 + x], mr = h[row0 + xp];
                float bl = h[rowP + xm], bc = h[rowP + x], br = h[rowP + xp];

                // Tileable Sobel gradient -> tangent-space micro-normal (nx, ny, nz)
                float gx = (tr + 2f * mr + br) - (tl + 2f * ml + bl);
                float gy = (bl + 2f * bc + br) - (tl + 2f * tc + tr);
                float nx = -gx * normalGain;
                float ny = -gy * normalGain;
                float invLen = 1f / MathF.Sqrt(nx * nx + ny * ny + 1f);
                nx *= invLen;
                ny *= invLen;

                // High-frequency ridge / crystalline facet mask (Laplacian peak + gradient magnitude)
                float avgNbr = (tl + tc + tr + ml + mr + bl + bc + br) * 0.125f;
                float lap = MathF.Max(0f, mc - avgNbr) * 4.5f;
                float grad = MathF.Sqrt(gx * gx + gy * gy) * 1.15f;
                float fracture = Math.Clamp(lap * 0.70f + grad * 0.55f + mc * 0.18f, 0f, 1f);

                packed[row0 + x] = new Color(
                    (byte)Math.Clamp((int)MathF.Round(mc * 255f), 0, 255),
                    (byte)Math.Clamp((int)MathF.Round((nx * 0.5f + 0.5f) * 255f), 0, 255),
                    (byte)Math.Clamp((int)MathF.Round((ny * 0.5f + 0.5f) * 255f), 0, 255),
                    (byte)Math.Clamp((int)MathF.Round(fracture * 255f), 0, 255));
            }
        }
        return packed;
    }

    internal static void DownsamplePolarMip(Color[] src, int width, Color[] dst)
    {
        int next = width / 2;
        for (int y = 0; y < next; y++)
        for (int x = 0; x < next; x++)
        {
            int s = (y * width + x) * 2;
            Color c00 = src[s], c10 = src[s + 1], c01 = src[s + width], c11 = src[s + width + 1];
            int r = (c00.R + c10.R + c01.R + c11.R + 2) >> 2;
            int a = (c00.A + c10.A + c01.A + c11.A + 2) >> 2;
            // Renormalize averaged tangent-space micro-normals across mip levels
            float nx = ((c00.G + c10.G + c01.G + c11.G) * (0.25f / 255f)) * 2f - 1f;
            float ny = ((c00.B + c10.B + c01.B + c11.B) * (0.25f / 255f)) * 2f - 1f;
            float nz = MathF.Sqrt(MathF.Max(0.05f, 1f - nx * nx - ny * ny));
            float inv = 1f / MathF.Sqrt(nx * nx + ny * ny + nz * nz);
            nx *= inv;
            ny *= inv;
            dst[y * next + x] = new Color(
                (byte)r,
                (byte)Math.Clamp((int)MathF.Round((nx * 0.5f + 0.5f) * 255f), 0, 255),
                (byte)Math.Clamp((int)MathF.Round((ny * 0.5f + 0.5f) * 255f), 0, 255),
                (byte)a);
        }
    }

    private Texture2D BuildAlbedoTexture()
    {
        string path = ModAssets.Resolve(MaterialAsset);
        if (!File.Exists(path)) path = ModAssets.Resolve(FallbackMaterialAsset);
        using FileStream file = File.OpenRead(path);
        using Texture2D source = Texture2D.FromStream(device, file);
        int width = source.Width;
        if (width != 512 || source.Height != width) throw new InvalidDataException("Invalid snow albedo dimensions");
        Color[] raw = new Color[width * width];
        source.GetData(raw);
        Color[] pixels = BakePolarMaterialPixels(raw, width);
        Texture2D result = new(device, width, width, true, SurfaceFormat.Color);
        try
        {
            result.SetData(0, null, pixels, 0, pixels.Length);
            for (int level = 1; width > 1; level++)
            {
                int next = width / 2;
                Color[] nextPixels = new Color[next * next];
                DownsamplePolarMip(pixels, width, nextPixels);
                pixels = nextPixels;
                width = next;
                result.SetData(level, null, pixels, 0, width * width);
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private void LoadAlbedo()
    {
        if (albedo is { IsDisposed: false }) return;
        albedo = BuildAlbedoTexture();
    }

    private void OnReset(object sender, EventArgs e)
    {
        InvalidateCoverFrame();
        profileAtlas?.ResetGpu();
        chainMesh?.ResetGpu();
        rotorBuffer?.Dispose(); rotorBuffer = null;
        powderBuffer?.Dispose(); powderBuffer = null;
        clodBuffer?.Dispose(); clodBuffer = null;
        filteredBloom?.Dispose(); filteredBloom = null;
        albedo?.Dispose(); albedo = null;
        rotorPrepared = false;
    }

    internal void Draw(SnowField snow, in WeatherRect view, in WeatherState state, Vector2 sunDirection,
        Vector3 skyTint, Matrix transform, float units, float pixelsPerMetre, bool mask = false, float passLayer = 0f,
        bool debugPass1Highlight = false)
    {
        if (!CoverFrameReady(snow) || view.Left != preparedCoverView.Left || view.Right != preparedCoverView.Right ||
            view.Bottom != preparedCoverView.Bottom || view.Top != preparedCoverView.Top) return;

#if SNOW_RD
        using var sectionCost = Diagnostics.FrameCosts.SnowDraw.Measure();
#endif
        LoadAlbedo();

        using var pass = GraphicsPass.CaptureInPlace(device, 4);
        float daylight = Math.Clamp((sunDirection.Y + .03f) / .20f, 0f, 1f);
        float directSun = daylight * (1f - Math.Clamp(state.Cloud, 0f, 1f));
        lastSunDir = sunDirection;
        lastDirectSun = directSun;
        lastSkyTint = skyTint;
        float pixelMetres = 1f / MathF.Max(1f, pixelsPerMetre);

        Viewport vp = device.Viewport;
        matrixParam.SetValue(Matrix.CreateScale(units, units, 1f) * transform *
            Matrix.CreateOrthographicOffCenter(0, vp.Width, vp.Height, 0, 0, 1));
        skyParam.SetValue(new Vector4(skyTint, 1f));
        pixelParam?.SetValue(pixelMetres);
        maskParam.SetValue(mask ? 1f : 0f);
        passLayerParam?.SetValue(passLayer);
        snowQualityParam?.SetValue(VisualSettings.SnowShaderDetailMode);
        frontSkirtParam?.SetValue(new Vector4(preparedFrontSkirt, debugPass1Highlight ? 1f : 0f));
        atlasInfoParam.SetValue(new Vector4(
            1f / SnowProfileAtlas.AtlasWidth,
            1f / Math.Max(1, profileAtlas.Height),
            SnowProfileAtlas.PadTexels,
            SnowTopology.NodeSpacing));
        profileParam.SetValue(profileAtlas.Texture);
        albedoParam.SetValue(albedo);

        // Treat the map, visibility and celestial directions as one frame.
        // Never reuse a previous round's map during a mask pass or disabled lighting.
        RenderTarget2D lightMap = !mask && GameMain.LightManager is { LightingEnabled: true } lights
            ? WeatherLight.SceneMap(lights.LightMap) : null;
        bool hasLm = lightMap is { IsDisposed: false, IsContentLost: false };
        var skyRenderer = WeatherLight.Renderer;
        var visibility = skyRenderer?.IlluminationTarget;
        bool shadowed = hasLm && WeatherLight.Composited && skyRenderer is { HasZoneLight: true } &&
                        visibility is { IsDisposed: false, IsContentLost: false };
        var environment = WeatherLight.FrameLight;
        float diffuse = shadowed ? environment.Ambient.Luma : 0f;
        float beam = shadowed ? environment.Sunlight.Luma : directSun * .22f;
        sunParam.SetValue(shadowed
            ? new Vector4(environment.SunDirection.X, environment.SunDirection.Y, beam, 1f)
            : new Vector4(sunDirection.X, sunDirection.Y, beam, 1f));
        moonParam.SetValue(shadowed
            ? new Vector4(environment.MoonDirection.X, environment.MoonDirection.Y, environment.Moonlight.Luma, diffuse)
            : Vector4.Zero);
        emitterTexParam.SetValue(shadowed ? skyRenderer.LocalTarget : albedo);
        visibilityParam.SetValue(shadowed ? (Texture2D)visibility : albedo);
        lightWindowParam.SetValue(shadowed ? skyRenderer.LastLightWindow : Vector4.Zero);
        lightMapParamsParam.SetValue(new Vector4(transform.M11 * units / vp.Width, transform.M12 * units / vp.Height,
            -transform.M21 * units / vp.Width, -transform.M22 * units / vp.Height));

        device.BlendState = MaterialBlend;
        device.DepthStencilState = DepthStencilState.None;
        device.RasterizerState = RasterizerState.CullNone;
        snowEffect.CurrentTechnique = chainCoverTech;
        chainCoverTech.Passes[0].Apply();

        IndexBuffer previous = device.Indices;
        try
        {
            chainMesh.DrawVisible(in view);
        }
        finally
        {
            device.SetVertexBuffer(null);
            device.Indices = previous;
            emitterTexParam.SetValue((Texture2D)null);
            visibilityParam.SetValue((Texture2D)null);
            for (int slot = 0; slot < 4; slot++) device.Textures[slot] = null;
        }
    }

    internal void DrawContactEffects(SnowField snow, in WeatherRect view, Matrix transform, float units, float pixels, bool mask = false)
    {
        SnowParticles activeParticles = SnowTuning.EnableContactParticles ? Particles : null;
        if (snow == null || (snow.Flights.Count == 0 && (activeParticles?.Count ?? 0) == 0)) return;
        if (airPowderTech == null || airClodsTech == null) return;
        float pixelSize = 1f / MathF.Max(1f, pixels);

        BuildContactParticles(snow.Flights, activeParticles, in view, pixelSize,
            ref powderVertices, out int powderCount, ref clodVertices, out int clodCount);
        if (powderCount == 0 && clodCount == 0) return;

        LoadAlbedo();
        using var pass = GraphicsPass.CaptureInPlace(device, 4);
        Viewport vp = device.Viewport;
        matrixParam.SetValue(Matrix.CreateScale(units, units, 1f) * transform *
            Matrix.CreateOrthographicOffCenter(0, vp.Width, vp.Height, 0, 0, 1));
        var renderer = WeatherLight.Renderer;
        bool lit = !mask && WeatherLight.Composited && renderer?.HasZoneLight == true &&
            GameMain.LightManager is { LightingEnabled: true, LightMap: { IsDisposed: false, IsContentLost: false } };
        var env = WeatherLight.FrameLight;
        sunParam.SetValue(lit
            ? new Vector4(env.SunDirection.X, env.SunDirection.Y, env.Sunlight.Luma, 1f)
            : new Vector4(lastSunDir.X, lastSunDir.Y, lastDirectSun, 1f));
        moonParam.SetValue(lit ? new Vector4(env.MoonDirection.X, env.MoonDirection.Y, env.Moonlight.Luma, env.Ambient.Luma) : Vector4.Zero);
        lightWindowParam.SetValue(lit ? renderer.LastLightWindow : Vector4.Zero);
        emitterTexParam.SetValue(lit ? renderer.LocalTarget : albedo);
        visibilityParam.SetValue(lit ? renderer.IlluminationTarget : albedo);
        skyParam.SetValue(new Vector4(lastSkyTint, 1f));
        lightMapParamsParam.SetValue(new Vector4(transform.M11 * units / vp.Width, transform.M12 * units / vp.Height,
            -transform.M21 * units / vp.Width, -transform.M22 * units / vp.Height));
        pixelParam?.SetValue(pixelSize);
        maskParam.SetValue(mask ? 1f : 0f);
        albedoParam.SetValue(albedo);
        device.BlendState = MaterialBlend;
        device.DepthStencilState = DepthStencilState.None;
        device.RasterizerState = RasterizerState.CullNone;

        try
        {
            if (powderCount > 0)
            {
                EnsureVertexBuffer(ref powderBuffer, powderCount);
                powderBuffer.SetData(powderVertices, 0, powderCount, SetDataOptions.Discard);
                UploadedBytes += powderCount * (long)VertexBytes;
                snowEffect.CurrentTechnique = airPowderTech;
                airPowderTech.Passes[0].Apply();
                device.SetVertexBuffer(powderBuffer);
                device.DrawPrimitives(PrimitiveType.TriangleList, 0, powderCount / 3);
            }
            if (clodCount > 0)
            {
                EnsureVertexBuffer(ref clodBuffer, clodCount);
                clodBuffer.SetData(clodVertices, 0, clodCount, SetDataOptions.Discard);
                UploadedBytes += clodCount * (long)VertexBytes;
                snowEffect.CurrentTechnique = airClodsTech;
                airClodsTech.Passes[0].Apply();
                device.SetVertexBuffer(clodBuffer);
                device.DrawPrimitives(PrimitiveType.TriangleList, 0, clodCount / 3);
            }
        }
        finally
        {
            device.SetVertexBuffer(null);
            device.Textures[0] = null;
            device.Textures[1] = null;
            device.Textures[2] = null;
            device.Textures[3] = null;
        }
    }

    /// <summary>
    /// Builds 64-byte GPU particle quads directly from SnowFlights and SnowParticles
    /// for procedural AirPowder (fine grains/sparkles/cold mist) and AirClods (cohesive crumbs/slabs).
    /// </summary>
    internal static void BuildContactParticles(SnowFlights flights, SnowParticles particles, in WeatherRect view,
        float pixelSize, ref SnowVertex[] powderVerts, out int powderCount, ref SnowVertex[] clodVerts, out int clodCount)
    {
        powderCount = 0;
        clodCount = 0;
        float lead = flights?.RenderLead ?? 0f;

        if (flights != null && flights.Count > 0)
        {
            foreach (int id in flights.Active)
            {
                ref readonly SnowFlights.Flight fl = ref flights.At(id);
                if (fl.AwaitingDeposit) continue;
                Vec2 pos = flights.PositionAt(id, lead);
                Vec2 ext = SnowFlights.HalfExtents(in fl);
                float reach = .2f + pixelSize * 3f;
                if (pos.X + reach < view.Left || pos.X - reach > view.Right || pos.Y + reach < view.Bottom || pos.Y - reach > view.Top)
                    continue;

#if SNOW_RD && VOSTOK_DIAG
                if (!fl.Resting) Diagnostics.InEngineDiagHost.SnowSeries.Point(2, pos);
#endif
                float angle = flights.AngleAt(id, lead);
                float comp = SnowMaterial.CompactionMetric(fl.Payload.Density);
                float seed = (fl.Serial & 1023u) * 0.73f;
                float spd = fl.Velocity.Length();
                float velAng = spd > 0.1f ? MathF.Atan2(fl.Velocity.Y, fl.Velocity.X) : angle;
                Vec2 velDir = spd > 0.1f ? fl.Velocity / spd : new Vec2(0f, -1f);
                Vec2 velPerp = new(-velDir.Y, velDir.X);

                if (fl.Fragment is SnowFlights.FragmentStage.Grains or SnowFlights.FragmentStage.Crushed)
                {
                    // Scale projected coverage with the material actually in
                    // flight. A residual film on a beam is not a fresh spray.
                    float coverage = MathF.Cbrt((float)fl.Payload.Volume) / pixelSize;
                    float opacity = Math.Clamp((coverage - .35f) / 2.4f, 0, 1);
                    opacity *= opacity * (3 - 2 * opacity);
                    if (opacity <= 0) continue;
                    if (fl.Resting)
                    {
                        float r = MathF.Min(ext.X, MathF.Cbrt((float)fl.Payload.Volume) * .5f);
                        EmitRotatedQuad(ref powderVerts, ref powderCount, pos, r, Math.Min(r, ext.Y),
                            angle, opacity * .85f, seed, fl.Payload.Stain, .8f, .72f);
                        continue;
                    }
                    int subCount = Math.Clamp((int)MathF.Ceiling(coverage * 1.65f), 1, 10);
                    float spreadAlong = Math.Clamp(0.070f + spd * 0.026f, 0.070f, 0.19f);
                    float spreadAcross = Math.Clamp(ext.X * 1.45f + 0.042f, 0.052f, 0.14f);

                    for (int g = 0; g < subCount; g++)
                    {
                        uint h1 = fl.Serial * 2654435761u + (uint)g * 747796405u;
                        uint h2 = h1 * 2246822519u + 3266489917u;
                        float u = WeatherNoise.Unit(h1);
                        float v = WeatherNoise.Unit(h2);
                        float along = (u - 0.5f) * 2f * spreadAlong;
                        float across = (v - 0.5f) * 2f * spreadAcross;
                        Vec2 gPos = pos + velDir * along + velPerp * across;
                        float size = pixelSize * (1.25f + 1.12f * WeatherNoise.Unit(h1 ^ 0x7f4a7c15u));
                        EmitRotatedQuad(ref powderVerts, ref powderCount, gPos, size, size * (.76f + .20f * v),
                            velAng + u * 5.2f, opacity * (.72f + .26f * v), seed + g * 7.3f, fl.Payload.Stain, .40f, .72f);
                    }

                    // Subtle soft dust veil tying the granular curtain together without any hard edge
                    float veilR = Math.Clamp(spreadAcross * 1.15f, 0.045f, 0.11f);
                    EmitRotatedQuad(ref powderVerts, ref powderCount, pos, MathF.Max(veilR, spreadAlong * 0.85f), veilR * 0.85f,
                        velAng, opacity * .13f, seed + 41.1f, fl.Payload.Stain, 0.08f, 0.22f);
                }
                else
                {
                    // Spin a porous cluster around its physical centre. No mass-sized sprite.
                    int chips = Math.Clamp(3 + (int)(ext.X * 60f), 4, 8);
                    (float sin, float cos) = MathF.SinCos(angle);
                    for (int g = 0; g < chips; g++)
                    {
                        uint key = fl.Serial * 1597334677u + (uint)g * 3812015801u;
                        float u = WeatherNoise.Unit(key), v = WeatherNoise.Unit(key ^ 0x9E3779B9u);
                        float x = (u - .5f) * Math.Clamp(3f * ext.X, .044f, .21f);
                        float y = (v - .5f) * Math.Clamp(3f * ext.Y, .04f, .15f);
                        Vec2 grain = pos + new Vec2(x * cos - y * sin, x * sin + y * cos);
                        float size = pixelSize * (2.05f + .92f * v);
                        EmitRotatedQuad(ref clodVerts, ref clodCount, grain, size, size * (.76f + .2f * u),
                            angle + u * 4f, comp, seed + g * 3.1f, fl.Payload.Stain, .85f, 1.85f);
                    }
                    EmitRotatedQuad(ref powderVerts, ref powderCount, pos - velDir * .036f, .072f, .043f,
                        velAng, .10f, seed, fl.Payload.Stain, .08f, .22f);
                }
            }
        }

        if (particles == null || particles.Count == 0) return;
        foreach (int id in particles.Active)
        {
            SnowParticles.Item p = particles.Sample(id);
            if (p.LegacyRotor) continue;
            float life = Math.Clamp(p.Age / MathF.Max(0.05f, p.Lifetime), 0f, 1f);
            float alpha = p.Opacity * (1f - life * life) * (p.Kind == SnowParticles.Kind.Mist ? MathF.Min(1f, 0.35f + p.Age * 6f) : 1f);
            if (alpha < 0.015f) continue;

            float minRad = p.Kind == SnowParticles.Kind.Mist ? pixelSize * 2.2f
                : p.Kind == SnowParticles.Kind.Clod ? pixelSize * 1.65f : pixelSize * 1.40f;
            float maxRad = p.Kind == SnowParticles.Kind.Mist
                ? MathF.Max(minRad, MathF.Max(pixelSize * 8.0f, 0.24f))
                : p.Kind == SnowParticles.Kind.Clod
                    ? MathF.Max(minRad, MathF.Max(pixelSize * 5.2f, 0.048f))
                    : MathF.Max(minRad, MathF.Max(pixelSize * 3.8f, 0.036f));
            float rad = Math.Clamp(p.Radius, minRad, maxRad);
            float len = Math.Clamp(p.Length, rad, MathF.Max(rad, rad * 2.15f));
            if (p.Position.X + len * 1.5f < view.Left || p.Position.X - len * 1.5f > view.Right ||
                p.Position.Y + len * 1.5f < view.Bottom || p.Position.Y - len * 1.5f > view.Top)
                continue;

#if SNOW_RD && VOSTOK_DIAG
            Diagnostics.InEngineDiagHost.SnowSeries.Point(p.ArchKey != 0 ? 3 :
                p.Kind == SnowParticles.Kind.Clod ? 5 : 6, p.Position);
#endif
            if (p.Kind == SnowParticles.Kind.Clod)
            {
                EmitRotatedQuad(ref clodVerts, ref clodCount, p.Position, MathF.Min(len, MathF.Max(rad, 5.5f * pixelSize)), MathF.Min(rad, MathF.Max(minRad, 4.8f * pixelSize)), p.Angle,
                    p.Solidity, p.Seed, p.Stain, p.Solidity, p.ShattersLeft > 0 ? 2.0f : 1.0f);
            }
            else if (p.Kind == SnowParticles.Kind.Mist)
            {
                bool spindrift = p.Length > p.Radius * 2.2f;
                if (spindrift)
                {
                    float spd = p.Velocity.Length();
                    float ang = spd > 0.08f ? MathF.Atan2(p.Velocity.Y, p.Velocity.X) : p.Angle;
                    float grow = 0.92f + life * 0.42f;
                    EmitRotatedQuad(ref powderVerts, ref powderCount, p.Position, len * grow, rad * 0.95f * grow, ang,
                        alpha, p.Seed, p.Stain, p.Solidity, 0.2f);
                }
                else
                {
                    float grow = 1f + life * 0.48f;
                    EmitRotatedQuad(ref powderVerts, ref powderCount, p.Position, rad * 1.35f * grow, rad * 1.10f * grow, p.Angle,
                        alpha, p.Seed, p.Stain, p.Solidity, 0.2f);
                }
            }
            else
            {
                float spd = p.Velocity.Length();
                float ang = spd > 0.1f ? MathF.Atan2(p.Velocity.Y, p.Velocity.X) : p.Angle;
                float size = rad;
                EmitRotatedQuad(ref powderVerts, ref powderCount, p.Position, size, size * .82f, ang + p.Angle,
                    alpha, p.Seed, p.Stain, p.Solidity, p.Kind == SnowParticles.Kind.Sparkle ? 0.88f : 0.72f);
            }
        }
    }

    private static void EmitRotatedQuad(ref SnowVertex[] verts, ref int count, Vec2 center, float rx, float ry,
        float angle, float matZ, float seed, float stain, float solidity, float form)
    {
        if (verts.Length - count < 6) throw new InvalidOperationException("Snow quad budget exceeded");
        float ca = MathF.Cos(angle), sa = MathF.Sin(angle);
        Vec2 ax = new(ca * rx, sa * rx);
        Vec2 ay = new(-sa * ry, ca * ry);

        Vec2 p0 = center - ax - ay;
        Vec2 p1 = center + ax - ay;
        Vec2 p2 = center - ax + ay;
        Vec2 p3 = center + ax + ay;

        Vector4 det = new(rx, ry, stain, solidity);
        Vector4 rel = new(form, 0f, 0f, 0f);
        SnowVertex v0 = new() { Position = new Vector4(p0.X, -p0.Y, 0f, 1f), Material = new Vector4(-1f, 0f, matZ, seed), Detail = det, Relief = rel };
        SnowVertex v1 = new() { Position = new Vector4(p1.X, -p1.Y, 0f, 1f), Material = new Vector4(1f, 0f, matZ, seed), Detail = det, Relief = rel };
        SnowVertex v2 = new() { Position = new Vector4(p2.X, -p2.Y, 0f, 1f), Material = new Vector4(-1f, 1f, matZ, seed), Detail = det, Relief = rel };
        SnowVertex v3 = new() { Position = new Vector4(p3.X, -p3.Y, 0f, 1f), Material = new Vector4(1f, 1f, matZ, seed), Detail = det, Relief = rel };

        verts[count++] = v0; verts[count++] = v2; verts[count++] = v1;
        verts[count++] = v1; verts[count++] = v2; verts[count++] = v3;
    }

    private void EnsureVertexBuffer(ref DynamicVertexBuffer buffer, int required)
    {
        if (buffer != null && !buffer.IsDisposed && !buffer.IsContentLost && buffer.VertexCount >= required) return;
        buffer?.Dispose();
        buffer = new DynamicVertexBuffer(device, SnowVertex.Declaration, Math.Max(256, required), BufferUsage.WriteOnly);
    }

    // Existing rotor outwash keeps its compiled powder technique and its scene slot.
    internal void DrawRotor(in WeatherRect view, in WeatherState state, Vector2 sunDirection, Vector3 skyTint,
        Matrix transform, float units, float pixelsPerMetre, bool mask = false)
    {
        if (Particles is not { Count: > 0 } p || !p.HasRotorParticles) return;
        bool moved = !rotorPrepared || view.Left < rotorView.Left || view.Right > rotorView.Right ||
            view.Bottom < rotorView.Bottom || view.Top > rotorView.Top;
        if (moved) rotorView = new WeatherRect(view.Left - 1.5f, view.Bottom - 1.5f, view.Right + 1.5f, view.Top + 1.5f);
        float pixel = 1f / MathF.Max(1f, pixelsPerMetre);
        if (moved || rotorStamp != p.Revision || rotorFraction != p.RenderFraction || !mask && MathF.Abs(pixel - rotorPixel) > .001f ||
            rotorBuffer is { IsContentLost: true })
        {
            rotorCount = 0;
            foreach (int id in p.Active)
            {
                SnowParticles.Item piece = p.Sample(id);
                if (!piece.LegacyRotor) continue;
                float reach = MathF.Max(piece.Radius, piece.Length) * 1.6f;
                if (!rotorView.Overlaps(new WeatherRect(piece.Position.X - reach, piece.Position.Y - reach,
                    piece.Position.X + reach, piece.Position.Y + reach))) continue;
                float lifeT = Math.Clamp(piece.Age / MathF.Max(.05f, piece.Lifetime), 0f, 1f);
                float alpha = piece.Opacity * Math.Clamp(piece.Age * 16f, 0f, 1f) * (1f - lifeT * lifeT);
                if (alpha < .01f) continue;
                if (piece.Kind == SnowParticles.Kind.Mist)
                {
                    float r = MathF.Min(0.34f, MathF.Max(piece.Radius, pixel * 2.0f));
                    float speed = piece.Velocity.Length();
                    Vec2 dir = speed > 0.12f ? piece.Velocity / speed : Vec2.UnitX;
                    Vec2 perp = new(-dir.Y, dir.X);
                    float len = MathF.Min(0.98f, MathF.Max(piece.Length, r * 2.0f));
                    EmitRotorQuad(piece.Position - dir * (len * 0.55f), piece.Position + dir * (len * 0.55f),
                        perp * (r * 0.78f), alpha, piece.Seed,
                        new Vector4(r * 0.78f, len, piece.Stain, piece.Solidity), 0.0f);
                }
                else
                {
                    float r = MathF.Min(0.042f, MathF.Max(piece.Radius, 1.4f * pixel));
                    float speed = piece.Velocity.Length();
                    Vec2 dir = speed > .08f ? piece.Velocity / speed : Vec2.UnitY;
                    float len = MathF.Min(r * 2.4f, MathF.Max(r * 1.4f, piece.Length * (.75f + .25f * MathF.Min(1f, speed * .25f))));
                    EmitRotorQuad(piece.Position - dir * (len - r), piece.Position + dir * r,
                        new Vec2(-dir.Y, dir.X) * r, alpha, piece.Seed,
                        new Vector4(r, len, piece.Stain, piece.Solidity), -5f);
                }
            }
            if (rotorCount > 0)
            {
                if (rotorBuffer == null || rotorBuffer.IsDisposed || rotorBuffer.IsContentLost || rotorBuffer.VertexCount < rotorCount)
                {
                    rotorBuffer?.Dispose();
                    rotorBuffer = new DynamicVertexBuffer(device, typeof(RotorVertex), rotorVertices.Length, BufferUsage.WriteOnly);
                }
                rotorBuffer.SetData(rotorVertices, 0, rotorCount, SetDataOptions.Discard);
                UploadedBytes += rotorCount * (long)RotorVertexBytes;
            }
            rotorPrepared = true;
            rotorStamp = p.Revision;
            rotorFraction = p.RenderFraction;
            rotorPixel = pixel;
        }
        if (rotorCount == 0) return;
        using var pass = GraphicsPass.CaptureInPlace(device, 1);
        Viewport vp = device.Viewport;
        matrixParam.SetValue(Matrix.CreateScale(units, units, 1f) * transform * Matrix.CreateOrthographicOffCenter(0, vp.Width, vp.Height, 0, 0, 1));
        sunParam.SetValue(new Vector4(sunDirection, Math.Clamp(1f - state.Cloud, 0f, 1f), 1f));
        skyParam.SetValue(new Vector4(skyTint, 1f));
        maskParam.SetValue(mask ? 1f : 0f);
        device.BlendState = MaterialBlend;
        device.DepthStencilState = DepthStencilState.None;
        device.RasterizerState = RasterizerState.CullNone;
        try
        {
            snowEffect.CurrentTechnique = rotorTech;
            rotorTech.Passes[0].Apply();
            device.SetVertexBuffer(rotorBuffer);
            device.DrawPrimitives(PrimitiveType.TriangleList, 0, rotorCount / 3);
        }
        finally { device.SetVertexBuffer(null); }
    }

    private void EmitRotorQuad(Vec2 tail, Vec2 head, Vec2 halfWidth, float alpha, float seed, Vector4 detail, float form)
    {
        RotorVertex bl = RotorPoint(tail - halfWidth, -1f, 0f, alpha, seed, detail, form);
        RotorVertex br = RotorPoint(tail + halfWidth, 1f, 0f, alpha, seed, detail, form);
        RotorVertex tl = RotorPoint(head - halfWidth, -1f, 1f, alpha, seed, detail, form);
        RotorVertex tr = RotorPoint(head + halfWidth, 1f, 1f, alpha, seed, detail, form);
        rotorVertices[rotorCount++] = bl;
        rotorVertices[rotorCount++] = tl;
        rotorVertices[rotorCount++] = br;
        rotorVertices[rotorCount++] = br;
        rotorVertices[rotorCount++] = tl;
        rotorVertices[rotorCount++] = tr;
    }

    private static RotorVertex RotorPoint(Vec2 point, float u, float v, float alpha, float seed, Vector4 detail, float form) =>
        new() { Position = new Vector4(point.X, -point.Y, 0f, 1f), Material = new Vector4(u, v, alpha, seed),
            Detail = detail, Relief = new Vector4(form, 0f, 0f, 0f), Shadow = Vector4.One };

    // Bloom consumes a scene copy in the same native slot as the original snow mask.
    internal RenderTarget2D BloomSource(RenderTarget2D source, SnowField snow, in WeatherRect view,
        in WeatherState state, Vector2 sunDirection, Vector3 skyTint, Matrix transform, float units,
        float pixelsPerMetre, bool drawSnow, bool needCopy, WeatherPainter weather = null)
    {
        if (source == null || (!drawSnow && !needCopy)) return source;
        if (filteredBloom == null || filteredBloom.IsDisposed || filteredBloom.Width != source.Width ||
            filteredBloom.Height != source.Height || filteredBloom.Format != source.Format)
        {
            filteredBloom?.Dispose();
            filteredBloom = new RenderTarget2D(device, source.Width, source.Height, false, source.Format,
                DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
        }
        copyScene ??= new SpriteBatch(device);
        using (GraphicsPass.Capture(device, 6))
        {
            device.SetRenderTarget(filteredBloom);
            copyScene.Begin(SpriteSortMode.Immediate, BlendState.Opaque, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
            try { copyScene.Draw(source, new Rectangle(0, 0, source.Width, source.Height), Color.White); }
            finally { copyScene.End(); }
            if (drawSnow && snow != null)
            {
                Draw(snow, view, state, sunDirection, skyTint, transform, units, pixelsPerMetre, mask: true, passLayer: 0f);
                Draw(snow, view, state, sunDirection, skyTint, transform, units, pixelsPerMetre, mask: true, passLayer: 1f);
                Draw(snow, view, state, sunDirection, skyTint, transform, units, pixelsPerMetre, mask: true, passLayer: 2f);
                DrawContactEffects(snow, view, transform, units, pixelsPerMetre, mask: true);
                DrawRotor(view, state, sunDirection, skyTint, transform, units, pixelsPerMetre, mask: true);
            }
            if (needCopy && weather != null) weather.DrawBloomMask(filteredBloom, state, transform, units, pixelsPerMetre);
        }
        return filteredBloom;
    }

    public void Dispose()
    {
        device.DeviceResetting -= OnReset;
        OnReset(device, EventArgs.Empty);
        profileAtlas?.Dispose();
        chainMesh?.Dispose();
        copyScene?.Dispose();
        MaterialBlend.Dispose();
        snowEffect?.Dispose();
    }
}
