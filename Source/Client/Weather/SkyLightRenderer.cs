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
    private readonly BlendState losOverlay = new() {
        ColorSourceBlend = Blend.SourceAlpha, ColorDestinationBlend = Blend.InverseSourceAlpha,
        ColorWriteChannels = ColorWriteChannels.Red | ColorWriteChannels.Green | ColorWriteChannels.Blue
    };
    private readonly BlendState under = new() {
        ColorSourceBlend = Blend.InverseDestinationAlpha, ColorDestinationBlend = Blend.One,
        AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.Zero
    };
    private RenderTarget2D diffuse, scratch, directions, disc, material, illumination, local, resolved;
    private WeatherGrid bound;
    private uint revision;
    private Vector4 field, worldX, worldY;
    private Matrix projection;
    private int width, height;

    public SkyLightRenderer(GraphicsDevice graphics, byte[] shader)
    {
        device = graphics;
        effect = new Effect(graphics, shader);
        mesh = new SkyShadowMesh(graphics);
        Lights = new StationLights(graphics);
        for (int i = 0; i < 4; i++) channel[i] = new BlendState { ColorWriteChannels = (ColorWriteChannels)(1 << i) };
        for (int i = 0; i < 4; i++) {
            Vector2 uv = new(i & 1, i >> 1);
            quad[i] = new VertexPositionColorTexture(new Vector3(uv.X * 2 - 1, 1 - uv.Y * 2, 0), Color.White, uv);
        }
        device.DeviceResetting += Reset;
    }

    internal bool HasZoneLight => bound != null;
    internal RenderTarget2D IlluminationTarget => illumination;
    internal RenderTarget2D MaterialTarget => material;
    internal RenderTarget2D LocalTarget => local;
    internal RenderTarget2D GiTarget => diffuse;
    internal Vector4 LastLightWindow => new(1, 1, 0, 0);
    internal Vector4 LastZoneClip => field;
    internal Vector4 DiffuseWindow => new(worldX.X / field.Z, -worldY.Y / field.W,
        (worldX.Z - field.X) / field.Z, (field.Y + field.W - worldY.Z) / field.W);
    internal Vector2 Cross => new(worldX.Y / field.Z, -worldY.X / field.W);
    public long GpuBytes => (3L * Columns * Rows + 5L * width * height) * 4 + mesh.GpuBytes;

    private bool Ensure(ref RenderTarget2D target, int w, int h)
    {
        if (target is { IsDisposed: false, IsContentLost: false } && target.Width == w && target.Height == h) return false;
        target?.Dispose();
        target = new RenderTarget2D(device, w, h, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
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
        Target(diffuse, BlendState.Opaque);
        device.Clear(Color.Transparent);
        const int groups = 4;
        for (int g = 0; g < groups; g++) {
            Target(directions, BlendState.Opaque);
            device.Clear(Color.White);
            for (int j = 0; j < 4; j++) {
                float a = ((g + j * groups + .5f) / (groups * 4) - .5f) * MathF.PI;
                Cast(j, new Vector2(MathF.Sin(a), MathF.Cos(a)));
            }
            Target(diffuse, sum);
            Full("Integrate", directions);
        }
        // RG = ballistic and scattered sky. Alpha = 1 for open air, 0 inside solid walls.
        device.BlendState = BlendState.Opaque;
        Pass("Barrier");
        mesh.DrawWallCaps();
        // Four-connected transport cannot step diagonally through a corner.
        for (int step = 0; step < 12; step++) {
            Target(scratch, BlendState.Opaque);
            Full("Scatter", diffuse);
            (scratch, diffuse) = (diffuse, scratch);
        }
        // Populate solid walls/slabs strictly from adjacent open-air cells without modifying
        // any open-air cell (a > 0.75). Two shallow passes preserve snow/slab continuity and
        // concrete cross-section depth while preventing horizontal floor-slab light leaks.
        for (int step = 0; step < 2; step++) {
            Target(scratch, BlendState.Opaque);
            Full("WallFill", diffuse);
            (scratch, diffuse) = (diffuse, scratch);
        }
    }

    private void Disc(Vec2 source, float power, int component)
    {
        if (power <= 0 || source.Y <= 0) return;
        Vector2 dir = new(source.X, source.Y);
        Target(disc, BlendState.Opaque);
        device.Clear(Color.White);
        Vector2 tangent = new(-dir.Y, dir.X);
        for (int k = 0; k < 4; k++)
            Cast(k, Vector2.Normalize(dir + tangent * ((k - 1.5f) * .016f)));
        Target(illumination, channel[component]);
        Full("Disc", disc);
    }

    private void Prepare(WeatherGrid grid, Matrix transform, float units, in SkyLightEnvironment light)
    {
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
        if (field.Z != w || field.W != h || MathF.Abs(cx - field.X - .5f * w) + .5f * dx + 3 > .5f * w ||
            MathF.Abs(cy - field.Y - .5f * h) + .5f * dy + 3 > .5f * h) {
            field = new Vector4(MathF.Round((cx - .5f * w) / pitch) * pitch,
                MathF.Round((cy - .5f * h) / pitch) * pitch, w, h);
            dirty = true;
        }
        dirty |= Ensure(ref diffuse, Columns, Rows);
        dirty |= Ensure(ref scratch, Columns, Rows);
        dirty |= Ensure(ref directions, Columns, Rows);
        Ensure(ref illumination, width, height);
        Ensure(ref disc, width, height);
        Ensure(ref material, width, height);
        Ensure(ref local, width, height);
        Ensure(ref resolved, width, height);
        effect.Parameters["Reach"].SetValue(mesh.Reach + w + h);
        if (dirty) Hemisphere(pitch);
        bound = grid;
        revision = grid.LightGeometry.Revision;
        effect.Parameters["Window"].SetValue(DiffuseWindow);
        effect.Parameters["CrossTerms"].SetValue(Cross);
        effect.Parameters["MatrixTransform"].SetValue(projection);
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
        Disc(light.SunDirection, light.Sunlight.Luma, 1);
        Disc(light.MoonDirection, light.Moonlight.Luma, 2);
        Target(local, sum);
        device.Clear(Color.Transparent);
        Lights.Draw(device, effect);
    }

    private static Vector3 Rgb(LightColor c) => new(c.R, c.G, c.B);
    private static Vector3 FloorTint(float floor) => new Vector3(.85f, .96f, 1.15f) * MathF.Max(0f, floor);

    internal bool CompositeWithLightMap(RenderTarget2D map, WeatherGrid grid, in WeatherRect view,
        Matrix transform, in SkyLightEnvironment light, float units, float indoorFloor = .002f)
    {
#if SNOW_RD
        using var cost = Diagnostics.FrameCosts.LightResolve.Measure();
#endif
        using var pass = GraphicsPass.Capture(device, 6);
        width = map.Width;
        height = map.Height;
        Prepare(grid, transform, units, light);
        Target(resolved, BlendState.Opaque);
        effect.Parameters["Lamps"].SetValue(map);
        effect.Parameters["Emitters"].SetValue(local);
        effect.Parameters["Materials"].SetValue(material);
        effect.Parameters["Sky"].SetValue(Rgb(light.Ambient));
        effect.Parameters["Sun"].SetValue(Rgb(light.Sunlight));
        effect.Parameters["Moon"].SetValue(Rgb(light.Moonlight));
        effect.Parameters["IndoorFloor"].SetValue(FloorTint(indoorFloor));
        Full("Resolve", illumination);
        Target(map, BlendState.Opaque);
        Full("Copy", resolved);
        Unbind();
        return true;
    }

    internal void RestoreCoverage(RenderTarget2D world)
    {
#if SNOW_RD
        using var cost = Diagnostics.FrameCosts.LightPresent.Measure();
#endif
        device.BlendState = channel[3];
        device.DepthStencilState = DepthStencilState.None;
        device.RasterizerState = RasterizerState.CullNone;
        Full("Copy", world);
        device.BlendState = BlendState.NonPremultiplied;
        Unbind();
    }

    internal void PreserveCoverage()
    {
        device.BlendState = multiply;
        device.SamplerStates[0] = SamplerState.LinearClamp;
    }

    // Blend surface LOS over the completed sky+scene frame without ever touching alpha,
    // keeping outdoor sky, towers, trusses, ladders and pipes intact while hiding enclosed rooms.
    internal void DrawSight(Texture2D backdrop, Texture2D sight, float opacity, float injury, bool opaque = false, float obstruct = 0f, float indoorFloor = .002f)
    {
#if SNOW_RD
        using var cost = Diagnostics.FrameCosts.LightPresent.Measure();
#endif
        using var pass = GraphicsPass.Capture(device, 6);
        device.DepthStencilState = DepthStencilState.None;
        device.RasterizerState = RasterizerState.CullNone;
        device.BlendState = losOverlay;
        effect.Parameters["Sight"].SetValue(new Vector4(opacity, injury, opaque ? 1f : 0f, obstruct));
        effect.Parameters["IndoorFloor"].SetValue(FloorTint(indoorFloor));
        effect.Parameters["Lamps"].SetValue(sight);
        effect.Parameters["Materials"].SetValue(material);
        effect.Parameters["Emitters"].SetValue(local);
        effect.Parameters["VisibilityMap"].SetValue(illumination);
        Full("Backdrop", backdrop);
        Unbind();
    }

    internal void DrawSkyBehind(Texture2D sky, WeatherRect area)
    {
#if SNOW_RD
        using var cost = Diagnostics.FrameCosts.LightPresent.Measure();
#endif
        using var pass = GraphicsPass.Capture(device, 6);
        device.BlendState = under;
        device.DepthStencilState = DepthStencilState.None;
        device.RasterizerState = RasterizerState.CullNone;
        effect.Parameters["SkyU"].SetValue((worldX - new Vector4(0, 0, area.Left, 0)) / (area.Right - area.Left));
        effect.Parameters["SkyV"].SetValue((worldY - new Vector4(0, 0, area.Top, 0)) / (area.Bottom - area.Top));
        effect.Parameters["Materials"].SetValue(material);
        effect.Parameters["VisibilityMap"].SetValue(illumination);
        Full("Background", sky);
        Unbind();
    }

    private void Reset(object sender, EventArgs args) { bound = null; }
    public void Dispose()
    {
        device.DeviceResetting -= Reset;
        Lights.Dispose();
        mesh.Dispose();
        effect.Dispose();
        diffuse?.Dispose(); scratch?.Dispose(); directions?.Dispose(); disc?.Dispose();
        material?.Dispose(); illumination?.Dispose(); local?.Dispose(); resolved?.Dispose();
        foreach (var state in channel) state.Dispose();
        multiply.Dispose(); sum.Dispose(); under.Dispose(); losOverlay.Dispose();
    }
}
