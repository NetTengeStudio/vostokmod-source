using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Rendering;

namespace Vostok.Weather;

// All positions are station metres, Y up. Cached irradiance is independent of
// the camera. Only material coverage and the final receivers use LightMap UVs.
public sealed class SkyLightRenderer : IDisposable
{
    private const int Columns = 1536, Rows = 960;
    private readonly GraphicsDevice device;
    private readonly RasterizerState clipField = new() { CullMode = CullMode.None, ScissorTestEnable = true };
    private Rectangle activeField;
    private const int DiffusionSteps = 12;
    private readonly Effect effect;
    private readonly SkyShadowMesh mesh;
    internal readonly StationLights Lights;
    private readonly VertexPositionColorTexture[] quad = new VertexPositionColorTexture[4];
    private readonly BlendState[] channel = new BlendState[4];
    private readonly BlendState sum = new() {
        ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.One,
        AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.One
    };
    private readonly BlendState multiply = new() {
        ColorSourceBlend = Blend.DestinationColor, ColorDestinationBlend = Blend.SourceColor,
        ColorWriteChannels = ColorWriteChannels.Red | ColorWriteChannels.Green | ColorWriteChannels.Blue
    };
    private readonly BlendState under = new() {
        ColorSourceBlend = Blend.InverseDestinationAlpha, ColorDestinationBlend = Blend.One,
        AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.Zero
    };
    private readonly BlendState barrier = new() {
        ColorWriteChannels = ColorWriteChannels.Green | ColorWriteChannels.Blue | ColorWriteChannels.Alpha
    };
    // The short-lived disc target is free for the resolved RGBA8 image
    // after the last celestial disc. No second compressed lamp image.
    private RenderTarget2D diffuse, scratch, directions, discOrResolve, material, illumination, lampPower;
    private RenderTarget2D stagedMap;
    private bool stale;
    private WeatherGrid bound;
    private uint revision;
    private Vector4 field, worldX, worldY;
    private Matrix projection;
    private int width, height;

    public SkyLightRenderer(GraphicsDevice graphics, byte[] shader)
    {
        device = graphics;
        try {
            effect = new Effect(graphics, shader);
            // Reject stale binaries before replacing any native light. In
            // particular LampBatch and NativeClear change the old MGFX ABI.
            foreach (string key in new[] { "MatrixTransform", "Direction", "Pixel", "CrossTerms", "GroundAxis",
                "Cell", "Window", "SkyU", "SkyV", "DisplayRange", "RoomAmbient", "StationX", "StationY",
                "ZoneBounds", "NativeClear", "Extinction", "Reach", "Sky", "Sun", "Moon",
                "InputTexture", "Lamps", "Emitters", "Materials", "BallisticVisibility", "RadialDepth" })
                if (effect.Parameters[key] == null) throw new InvalidOperationException("Missing skylight parameter: " + key);
            foreach (string key in new[] { "Shadow", "Barrier", "Solid", "Contact", "LampBatch", "Integrate",
                "Scatter", "Disc", "Visibility", "Resolve", "Copy", "Background" })
                if (effect.Techniques[key] == null || effect.Techniques[key].Passes.Count == 0)
                    throw new InvalidOperationException("Missing skylight technique: " + key);
            mesh = new SkyShadowMesh(graphics);
            Lights = new StationLights(graphics);
            for (int i = 0; i < 4; i++) channel[i] = new BlendState { ColorWriteChannels = (ColorWriteChannels)(1 << i) };
            for (int i = 0; i < 4; i++) {
                Vector2 uv = new(i & 1, i >> 1);
                quad[i] = new VertexPositionColorTexture(new Vector3(uv.X * 2 - 1, 1 - uv.Y * 2, 0), Color.White, uv);
            }
            device.DeviceResetting += Reset;
        } catch { Dispose(); throw; }
    }

    internal bool Usable(GraphicsDevice graphics) =>
        !stale && ReferenceEquals(device, graphics) && !effect.IsDisposed && Lights.Ready;
    internal bool Staged(RenderTarget2D map) =>
        !stale && ReferenceEquals(stagedMap, map) && Usable(device) && Valid(map) &&
        Valid(lampPower) && Valid(discOrResolve) && Valid(material) && Valid(illumination);
    private static bool Valid(RenderTarget2D target) => target is { IsDisposed: false, IsContentLost: false };
    internal bool HasZoneLight => !stale && bound != null && Valid(illumination) && Valid(lampPower);
    internal RenderTarget2D IlluminationTarget => illumination;
    internal RenderTarget2D MaterialTarget => material;
    internal RenderTarget2D LocalTarget => lampPower;
    internal RenderTarget2D GiTarget => diffuse;
    internal Vector4 LastLightWindow => new(1, 1, 0, 0);
    internal Vector4 LastZoneClip => field;
    internal Vector4 DiffuseWindow => new(worldX.X / field.Z, -worldY.Y / field.W,
        (worldX.Z - field.X) / field.Z, (field.Y + field.W - worldY.Z) / field.W);
    internal Vector2 Cross => new(worldX.Y / field.Z, -worldY.X / field.W);
    public long GpuBytes => 20L * (Columns * Rows + (long)width * height) + mesh.GpuBytes + Lights.GpuBytes;

    private bool Ensure(ref RenderTarget2D target, int w, int h, SurfaceFormat format = SurfaceFormat.Color)
    {
        if (target is { IsDisposed: false, IsContentLost: false } && target.Width == w && target.Height == h && target.Format == format) return false;
        target?.Dispose();
        target = new RenderTarget2D(device, w, h, false, format, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
        if (target.Format != format || !Valid(target))
            throw new NotSupportedException("Skylight target unavailable: " + format);
        return true;
    }

    private void Unbind()
    {
        for (int i = 0; i < 6; i++) device.Textures[i] = null;
    }

    private void Target(RenderTarget2D target, BlendState blend)
    {
        Unbind();
        device.SetRenderTarget(target);
        device.RasterizerState = RasterizerState.CullNone;
        device.DepthStencilState = DepthStencilState.None;
        device.BlendState = blend;
    }

    private void FieldTarget(RenderTarget2D target, BlendState blend)
    {
        Target(target,blend);
        device.RasterizerState = clipField;
        device.ScissorRectangle = activeField;
    }

    private void Pass(string name)
    {
        effect.CurrentTechnique = effect.Techniques[name];
        effect.CurrentTechnique.Passes[0].Apply();
    }

    private void Full(string name, Texture2D input)
    {
        effect.Parameters["InputTexture"].SetValue(input);
        Pass(name);
        device.DrawUserPrimitives(PrimitiveType.TriangleStrip, quad, 0, 2);
    }

    private void Cast(int component, Vector2 toward)
    {
        device.BlendState = channel[component];
        effect.Parameters["Direction"].SetValue(toward);
        Pass("Shadow");
        mesh.DrawShadowEdges();
    }

    // Integrate the upper hemisphere. Each channel accumulates the union
    // of all blockers along one ray, so overlapping walls never add energy.
    private void Hemisphere(float pitch)
    {
        Matrix ortho = Matrix.CreateOrthographicOffCenter(field.X, field.X + field.Z,
            field.Y, field.Y + field.W, 0, -1);
        effect.Parameters["MatrixTransform"].SetValue(ortho);
        effect.Parameters["Cell"].SetValue(new Vector4(1f / Columns, 1f / Rows, pitch, MathF.Exp(-pitch / 1.5f)));
        const int groups = 4;
        for (int g = 0; g < groups; g++) {
            FieldTarget(directions, BlendState.Opaque);
            device.Clear(Color.White);
            for (int j = 0; j < 4; j++) {
                float a = ((g + j * groups + .5f) / (groups * 4) - .5f) * MathF.PI;
                Cast(j, new Vector2(MathF.Sin(a), MathF.Cos(a)));
            }
            FieldTarget(diffuse, g == 0 ? BlendState.Opaque : sum);
            Full("Integrate", directions);
        }
        // RG = ballistic and scattered sky. Alpha is the open-cell flag.
        // Preserve R inside solid caps so wall facades receive smooth hemisphere sky
        // while G, B and A are cleared to prevent any transport through walls.
        device.BlendState = barrier;
        Pass("Barrier");
        mesh.DrawWallCaps();
        // Four-connected transport cannot step diagonally through a corner.
        for (int step = 0; step < DiffusionSteps; step += 2) {
            FieldTarget(scratch, BlendState.Opaque);
            Full("Scatter", diffuse);
            (scratch, diffuse) = (diffuse, scratch);
        }
    }

    private void Disc(Vec2 source, float power, float projectedLength, float angularRadius, int component)
    {
        if (power <= 0 || source.Y <= 0) return;
        Vector2 dir = new(source.X, source.Y);
        Target(discOrResolve, BlendState.Opaque);
        device.Clear(Color.White);
        Vector2 tangent = new(-dir.Y, dir.X);
        // The apparent angular radius grows when the celestial direction
        // is nearly perpendicular to the station plane. Four chord samples.
        float radius = MathF.Min(.03f, angularRadius / MathF.Max(.1f, projectedLength));
        for (int k = 0; k < 4; k++)
            Cast(k, Vector2.Normalize(dir + tangent * ((k - 1.5f) * .5f * radius)));
        Target(illumination, channel[component]);
        Full("Disc", discOrResolve);
    }

    // Called in the Harmony prefix, before vanilla selects and draws lamps.
    // Allocate and render every view-dependent resource before suppressing
    // anything. The engine is free to replace its LightMap on resize: the
    // NativeAmbient hook then rejects this staging, leaving that frame native.
    internal void Stage(RenderTarget2D map, WeatherGrid grid, in WeatherRect view, Matrix transform,
        float units, in SkyLightEnvironment light, float extinction)
    {
#if SNOW_RD
        using var cost = Diagnostics.FrameCosts.LightCollect.Measure();
#endif
        stagedMap = null;
        width = map.Width;
        height = map.Height;
        using var pass = GraphicsPass.Capture(device, 6);
        Lights.BeginFrame(grid, view);
        Matrix world = Matrix.CreateScale(units, -units, 1) * transform;
        Matrix inv = Matrix.Invert(world);
        worldX = new Vector4(width * inv.M11, height * inv.M21, inv.M41, 0);
        worldY = new Vector4(width * inv.M12, height * inv.M22, inv.M42, 0);
        projection = world * Matrix.CreateOrthographicOffCenter(0, width, height, 0, 0, -1);
        float dx = MathF.Abs(worldX.X) + MathF.Abs(worldX.Y), dy = MathF.Abs(worldY.X) + MathF.Abs(worldY.Y);
        float cx = worldX.Z + .5f * (worldX.X + worldX.Y), cy = worldY.Z + .5f * (worldY.X + worldY.Y);
        if (!float.IsFinite(cx + cy + dx + dy)) throw new ArgumentException("Nonfinite station transform");
        // Preserve the lattice phase on every pan. Only views wider than
        // the entire cache require a coarser integral number of centimetres.
        float pitch = MathF.Max(.125f, MathF.Ceiling(100 * MathF.Max((dx + 12) / Columns, (dy + 12) / Rows)) * .01f);
        float w = Columns * pitch, h = Rows * pitch;
        bool dirty = !ReferenceEquals(grid, bound) || revision != grid.LightGeometry.Revision;
        if (dirty) mesh.Upload(grid);
        float border = (DiffusionSteps + 4)*pitch;
        float reachX = MathF.Abs(cx - field.X - .5f*w) + .5f*dx;
        float reachY = MathF.Abs(cy - field.Y - .5f*h) + .5f*dy;
        dirty |= field.Z != w || field.W != h ||
            reachX + (activeField.Width == Columns ? 3f : border) > .5f*activeField.Width*pitch ||
            reachY + (activeField.Height == Rows ? 3f : border) > .5f*activeField.Height*pitch;
        dirty |= Ensure(ref diffuse, Columns, Rows, SurfaceFormat.HalfVector4);
        dirty |= Ensure(ref scratch, Columns, Rows, SurfaceFormat.HalfVector4);
        dirty |= Ensure(ref directions, Columns, Rows);
        Ensure(ref illumination, width, height);
        Ensure(ref discOrResolve, width, height);
        Ensure(ref material, width, height);
        Ensure(ref lampPower, width, height, SurfaceFormat.HalfVector4);
        effect.Parameters["Reach"].SetValue(mesh.Reach + w + h);
        if (dirty)
        {
            field = new Vector4(MathF.Round((cx - .5f*w) / pitch) * pitch,
                MathF.Round((cy - .5f*h) / pitch) * pitch,w,h);
            int halfX = Math.Min(Columns/2,32*(int)MathF.Ceiling((.5f*dx/pitch+80)/32));
            int halfY = Math.Min(Rows/2,32*(int)MathF.Ceiling((.5f*dy/pitch+80)/32));
            activeField = new Rectangle(Columns/2-halfX,Rows/2-halfY,2*halfX,2*halfY);
            Hemisphere(pitch);
        }
        bound = grid;
        revision = grid.LightGeometry.Revision;
        effect.Parameters["Window"].SetValue(DiffuseWindow);
        effect.Parameters["CrossTerms"].SetValue(Cross);
        effect.Parameters["MatrixTransform"].SetValue(projection);
        var zone = grid.Bounds;
        const float feather = .35f;
        bool mixed = !zone.Contains(cx - .5f * dx - feather, cy - .5f * dy - feather) ||
            !zone.Contains(cx + .5f * dx + feather, cy + .5f * dy + feather);
        effect.Parameters["ZoneBounds"].SetValue(mixed ? new Vector4(zone.Left, zone.Bottom, zone.Right, zone.Top) : Vector4.Zero);
        effect.Parameters["StationX"].SetValue(worldX);
        effect.Parameters["StationY"].SetValue(worldY);
        effect.Parameters["Extinction"].SetValue(MathF.Max(0, extinction));
        effect.Parameters["GroundAxis"].SetValue(new Vector2(world.M11 / width, world.M12 / height) * .067f);
        effect.Parameters["Pixel"].SetValue(new Vector2(1f / width, 1f / height));

        Target(material, BlendState.Opaque);
        device.Clear(new Color(0, 0, 255, 0));
        Cast(2, Vector2.UnitY);
        device.BlendState = channel[0];
        Pass("Solid");
        mesh.DrawWallCaps();
        device.BlendState = channel[1];
        mesh.DrawRoomHulls();
        device.BlendState = channel[3];
        foreach (var truck in WeatherLightHalos.Trucks)
            Vehicles.VehicleMeshRenderer.ProjectContact(device, effect, truck, WeatherMap.DrawFrame);

        Target(illumination, BlendState.Opaque);
        effect.Parameters["Materials"].SetValue(material);
        Full("Visibility", diffuse);
        Disc(light.SunDirection, light.Sunlight.Luma, light.SunIncidence.X, .00465f, 1);
        Disc(light.MoonDirection, light.Moonlight.Luma, light.MoonIncidence.X, .00452f, 2);
        Unbind();
        stagedMap = map;
    }

    private static Vector3 Rgb(LightColor c) => new(c.R, c.G, c.B);

    internal bool CompositeWithLightMap(RenderTarget2D map, in SkyLightEnvironment light, Color nativeAmbient)
    {
#if SNOW_RD
        using var cost = Diagnostics.FrameCosts.LightResolve.Measure();
#endif
        if (!Staged(map)) return false;
        stagedMap = null;
        using var pass = GraphicsPass.Capture(device, 6);
        try {
            Target(lampPower, sum);
            device.Clear(Color.Transparent);
            Lights.Draw(device, effect);
            Target(discOrResolve, BlendState.Opaque);
            effect.Parameters["Lamps"].SetValue(map);
            effect.Parameters["Emitters"].SetValue(lampPower);
            const float neutral = 1f / WeatherPainter.LightMapGain;
            effect.Parameters["DisplayRange"].SetValue(new Vector2(.56f * neutral, .97f * neutral));
            // Resolve attenuates the room contribution by .34. Keep the configured
            // floor in LightMap units, independent of the exterior engine clear.
            float floor = WeatherService.Config?.IndoorDarkFloor ?? .002f;
            effect.Parameters["RoomAmbient"].SetValue(new Vector3(.85f, .96f, 1.15f) * (floor / .34f));
            effect.Parameters["NativeClear"].SetValue(nativeAmbient.ToVector3());
            effect.Parameters["Materials"].SetValue(material);
            // Environment decomposes one metered exterior amplitude into
            // three shares. Match the old unobstructed exposure ONCE, before
            // independent visibility/transport; never square their sum per pixel.
            float a = light.Ambient.Luma, s = light.Sunlight.Luma, m = light.Moonlight.Luma;
            float calibration = (a+s+m) / MathF.Sqrt(MathF.Max(1e-12f, a*a+s*s+m*m));
            effect.Parameters["Sky"].SetValue(Rgb(light.Ambient) * calibration);
            effect.Parameters["Sun"].SetValue(Rgb(light.Sunlight) * calibration);
            effect.Parameters["Moon"].SetValue(Rgb(light.Moonlight) * calibration);
            Full("Resolve", illumination);
            // Native RT has DiscardContents; never bind it while incomplete.
            effect.Parameters["Lamps"].SetValue((Texture2D)null);
            Target(map, BlendState.Opaque);
            Full("Copy", discOrResolve);
            return true;
        } finally {
            effect.Parameters["Lamps"].SetValue((Texture2D)null);
            effect.Parameters["Emitters"].SetValue((Texture2D)null);
            effect.Parameters["InputTexture"].SetValue((Texture2D)null);
            Unbind();
        }
    }

    internal void RestoreCoverage(RenderTarget2D world)
    {
#if SNOW_RD
        using var cost = Diagnostics.FrameCosts.LightPresent.Measure();
#endif
        // This destination is a native DiscardContents scene target.
        // Save its state in place: no change of RT or temporary image.
        using var pass = GraphicsPass.CaptureInPlace(device, 6);
        device.BlendState = channel[3];
        device.DepthStencilState = DepthStencilState.None;
        device.RasterizerState = RasterizerState.CullNone;
        try { Full("Copy", world); }
        finally { effect.Parameters["InputTexture"].SetValue((Texture2D)null); Unbind(); }
    }

    internal void PreserveCoverage()
    {
        device.BlendState = multiply;
        device.SamplerStates[0] = SamplerState.LinearClamp;
    }

    internal void DrawSkyBehind(Texture2D sky, WeatherRect area)
    {
#if SNOW_RD
        using var cost = Diagnostics.FrameCosts.LightPresent.Measure();
#endif
        using var pass = GraphicsPass.CaptureInPlace(device, 6);
        device.BlendState = under;
        device.DepthStencilState = DepthStencilState.None;
        device.RasterizerState = RasterizerState.CullNone;
        effect.Parameters["SkyU"].SetValue((worldX - new Vector4(0, 0, area.Left, 0)) / (area.Right - area.Left));
        effect.Parameters["SkyV"].SetValue((worldY - new Vector4(0, 0, area.Top, 0)) / (area.Bottom - area.Top));
        effect.Parameters["BallisticVisibility"].SetValue(illumination);
        effect.Parameters["Materials"].SetValue(material);
        try { Full("Background", sky); }
        finally {
            effect.Parameters["BallisticVisibility"].SetValue((Texture2D)null);
            effect.Parameters["InputTexture"].SetValue((Texture2D)null);
            Unbind();
        }
    }

    private void Reset(object sender, EventArgs args)
    {
        // Device reset can lose VB and atlas contents without changing
        // WeatherGeometry.Revision. Rebuild the whole owner next prefix.
        stale = true;
        bound = null;
        stagedMap = null;
    }
    public void Dispose()
    {
        stale = true;
        stagedMap = null;
        bound = null;
        device.DeviceResetting -= Reset;
        Lights?.Dispose();
        mesh?.Dispose();
        effect?.Dispose();
        diffuse?.Dispose(); scratch?.Dispose(); directions?.Dispose(); discOrResolve?.Dispose();
        material?.Dispose(); illumination?.Dispose(); lampPower?.Dispose();
        foreach (var state in channel) state?.Dispose();
        multiply.Dispose(); sum.Dispose(); under.Dispose(); barrier.Dispose(); clipField.Dispose();
    }
}
