using System;
using System.Collections.Generic;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Rendering;

namespace Vostok.Weather;

// Unified World-Space JFA-SDF + Continuous Wide-Cone Sky Hemisphere + IQ Soft Penumbra + Entity Contact Shadows.
// All world positions are station metres, +Y up. Zero angular fan-rays, zero scissor dark borders, 0 B/frame hot path.
public sealed class SkyLightRenderer : IDisposable
{
    private const int SdfW = 1024, SdfH = 640;
    private const int DiffusionSteps = 20;
    private const int WallSkinSteps = 20;
    private const int MaxEntityContacts = 128;

    private readonly GraphicsDevice device;
    private readonly Effect effect;
    private readonly SkyShadowMesh mesh;
    internal readonly StationLights Lights;

    private readonly VertexPositionColorTexture[] quad = new VertexPositionColorTexture[4];
    private readonly VertexPositionColorTexture[] contactVerts = new VertexPositionColorTexture[MaxEntityContacts * 4];
    private readonly short[] contactIndices = new short[MaxEntityContacts * 6];
    private readonly BlendState[] channel = new BlendState[4];
    private readonly BlendState sum = new() {
        ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.One,
        AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.One
    };
    private readonly BlendState barrier = new() {
        ColorWriteChannels = ColorWriteChannels.Green | ColorWriteChannels.Blue | ColorWriteChannels.Alpha
    };
    private readonly BlendState contactAlphaAdd = new() {
        ColorSourceBlend = Blend.Zero, ColorDestinationBlend = Blend.One,
        AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.One,
        ColorWriteChannels = ColorWriteChannels.Alpha
    };
    private readonly BlendState alphaOnlyOpaque = new() {
        ColorSourceBlend = Blend.Zero, ColorDestinationBlend = Blend.One,
        AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.Zero,
        ColorWriteChannels = ColorWriteChannels.Alpha
    };
    private readonly BlendState multiplyKeepAlpha = new() {
        ColorSourceBlend = Blend.DestinationColor, ColorDestinationBlend = Blend.SourceColor,
        ColorBlendFunction = BlendFunction.Add,
        AlphaSourceBlend = Blend.Zero, AlphaDestinationBlend = Blend.One,
        AlphaBlendFunction = BlendFunction.Add
    };
    private readonly BlendState underlaySky = new() {
        ColorSourceBlend = Blend.InverseDestinationAlpha, ColorDestinationBlend = Blend.One,
        ColorBlendFunction = BlendFunction.Add,
        AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.Zero,
        AlphaBlendFunction = BlendFunction.Add
    };
    internal BlendState MultiplyKeepAlpha => multiplyKeepAlpha;

    private RenderTarget2D sdfA, sdfB, sdfDist;
    private RenderTarget2D diffuse, scratch, discOrResolve, material, illumination, lampPower;
    private RenderTarget2D stagedMap;
    private SurfaceFormat sdfWorkFormat = SurfaceFormat.Vector4;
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
            foreach (string key in new[] {
                "MatrixTransform", "Direction", "Pixel", "GroundAxis",
                "Cell", "SkyU", "SkyV", "FieldRect", "FieldInv", "SunDir", "MoonDir",
                "DisplayRange", "ExposureEV", "RoomAmbient", "StationX", "StationY",
                "Extinction", "Sky", "Sun", "Moon",
                "InputTexture", "Lamps", "Emitters", "Materials", "RadialDepth", "SdfInput", "SdfField" })
                if (effect.Parameters[key] == null) throw new InvalidOperationException("Missing skylight parameter: " + key);

            if (effect.Parameters["ExposureEV"].ParameterClass != EffectParameterClass.Scalar ||
                effect.Parameters["ExposureEV"].ParameterType != EffectParameterType.Single)
                throw new InvalidOperationException("Skylight ExposureEV must be scalar float.");

            foreach (string key in new[] {
                "SdfSeed", "JfaStep", "SdfDistance", "SdfHemisphere", "WallSkin", "SdfDirect", "SoftContact",
                "Barrier", "Solid", "Contact", "LampBatch", "Scatter", "Resolve", "Copy", "BackdropRadiance",
                "SceneAlpha", "BackdropUnderlay" })
                if (effect.Techniques[key] == null || effect.Techniques[key].Passes.Count == 0)
                    throw new InvalidOperationException("Missing skylight technique: " + key);

            mesh = new SkyShadowMesh(graphics);
            Lights = new StationLights(graphics);
            for (int i = 0; i < 4; i++)
                channel[i] = new BlendState { ColorWriteChannels = (ColorWriteChannels)(1 << i) };

            for (int i = 0; i < 4; i++) {
                Vector2 uv = new(i & 1, i >> 1);
                quad[i] = new VertexPositionColorTexture(new Vector3(uv.X * 2 - 1, 1 - uv.Y * 2, 0), Color.White, uv);
            }
            for (int i = 0; i < MaxEntityContacts; i++) {
                int k = i * 6;
                short a = (short)(i * 4);
                contactIndices[k] = a;
                contactIndices[k + 1] = contactIndices[k + 3] = (short)(a + 1);
                contactIndices[k + 2] = contactIndices[k + 4] = (short)(a + 2);
                contactIndices[k + 5] = (short)(a + 3);
            }
            device.DeviceResetting += Reset;
        } catch { Dispose(); throw; }
    }

    internal bool Usable(GraphicsDevice graphics) =>
        !stale && ReferenceEquals(device, graphics) && !effect.IsDisposed && Lights.Ready;
    internal bool Staged(RenderTarget2D map) =>
        !stale && ReferenceEquals(stagedMap, map) && Usable(device) && Valid(map) &&
        Valid(lampPower) && Valid(discOrResolve) && Valid(material) && Valid(illumination) && Valid(sdfDist);
    private static bool Valid(RenderTarget2D target) => target is { IsDisposed: false, IsContentLost: false };
    internal bool HasZoneLight => !stale && bound != null && Valid(illumination) && Valid(lampPower) && Valid(material) && Valid(discOrResolve) && Valid(sdfDist);
    internal RenderTarget2D ResolvedMap => discOrResolve;
    internal RenderTarget2D IlluminationTarget => illumination;
    internal RenderTarget2D MaterialTarget => material;
    internal RenderTarget2D LocalTarget => lampPower;
    internal RenderTarget2D GiTarget => diffuse;
    internal Vector4 LastLightWindow => new(1, 1, 0, 0);
    internal Vector4 LastZoneClip => field;
    internal Vector4 DiffuseWindow => new(worldX.X / field.Z, -worldY.Y / field.W,
        (worldX.Z - field.X) / field.Z, (field.Y + field.W - worldY.Z) / field.W);
    internal Vector2 Cross => new(worldX.Y / field.Z, -worldY.X / field.W);
    public long GpuBytes => 56L * (SdfW * SdfH) + 20L * ((long)width * height) + mesh.GpuBytes + Lights.GpuBytes;

    private bool Ensure(ref RenderTarget2D target, int w, int h, SurfaceFormat format = SurfaceFormat.Color)
    {
        if (target is { IsDisposed: false, IsContentLost: false } && target.Width == w && target.Height == h && target.Format == format) return false;
        target?.Dispose();
        target = new RenderTarget2D(device, w, h, false, format, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
        if (target.Format != format || !Valid(target))
            throw new NotSupportedException("Skylight target unavailable: " + format);
        return true;
    }

    private bool EnsureSdfTarget(ref RenderTarget2D target)
    {
        if (target is { IsDisposed: false, IsContentLost: false } && target.Width == SdfW && target.Height == SdfH && target.Format == sdfWorkFormat) return false;
        target?.Dispose();
        try {
            target = new RenderTarget2D(device, SdfW, SdfH, false, sdfWorkFormat, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
            if (target.Format == sdfWorkFormat && Valid(target)) return true;
        } catch (Exception ex) { ModLog.RateLimited("skylight.sdf.fallback", $"Preferred SDF format {sdfWorkFormat} unavailable, falling back to HalfVector4: {ex.Message}"); }
        target?.Dispose();
        sdfWorkFormat = SurfaceFormat.HalfVector4;
        target = new RenderTarget2D(device, SdfW, SdfH, false, sdfWorkFormat, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
        if (target.Format != sdfWorkFormat || !Valid(target))
            throw new NotSupportedException("Skylight SDF target unavailable");
        return true;
    }

    private void Unbind()
    {
        for (int i = 0; i < 7; i++) device.Textures[i] = null;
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

    private void RebuildSdfAndHemisphere(float pitch)
    {
        Matrix ortho = Matrix.CreateOrthographicOffCenter(field.X, field.X + field.Z, field.Y, field.Y + field.W, 0, -1);
        effect.Parameters["MatrixTransform"].SetValue(ortho);
        effect.Parameters["Cell"].SetValue(new Vector4(1f / SdfW, 1f / SdfH, pitch, MathF.Exp(-pitch / 3.4f)));
        effect.Parameters["GroundAxis"].SetValue(new Vector2(field.Z, field.W));
        effect.Parameters["FieldRect"].SetValue(field);

        // 1. Seed solid wall caps into sdfA (cleared to transparent = no seed).
        Target(sdfA, BlendState.Opaque);
        device.Clear(Color.Transparent);
        Pass("SdfSeed");
        mesh.DrawWallCaps();

        // 2. 10-pass Jump Flooding Algorithm (step = 512 .. 1) in exact world metric space.
        RenderTarget2D src = sdfA, dst = sdfB;
        for (int step = 512; step >= 1; step >>= 1) {
            Target(dst, BlendState.Opaque);
            effect.Parameters["Direction"].SetValue(new Vector2(step / (float)SdfW, step / (float)SdfH));
            effect.Parameters["SdfInput"].SetValue(src);
            Pass("JfaStep");
            device.DrawUserPrimitives(PrimitiveType.TriangleStrip, quad, 0, 2);
            (src, dst) = (dst, src);
        }

        // 3. Finalize continuous linear-filterable world-space metric SDF.
        Target(sdfDist, BlendState.Opaque);
        effect.Parameters["SdfInput"].SetValue(src);
        Pass("SdfDistance");
        device.DrawUserPrimitives(PrimitiveType.TriangleStrip, quad, 0, 2);
        effect.Parameters["SdfInput"].SetValue((Texture2D)null);

        // 4. Continuous 64-cone upper hemisphere (8 additive batches x 8 wide cones = mathematically 0 fan spokes, 0 roof leaks!).
        Target(diffuse, BlendState.Opaque);
        effect.Parameters["SdfField"].SetValue(sdfDist);
        effect.Parameters["FieldInv"].SetValue(new Vector4(1f / field.Z, 1f / field.W, pitch, 0f));
        Pass("SdfHemisphere");
        device.DrawUserPrimitives(PrimitiveType.TriangleStrip, quad, 0, 2);

        device.BlendState = sum;
        for (int b = 1; b < 8; b++) {
            effect.Parameters["FieldInv"].SetValue(new Vector4(1f / field.Z, 1f / field.W, pitch, (float)b));
            Pass("SdfHemisphere");
            device.DrawUserPrimitives(PrimitiveType.TriangleStrip, quad, 0, 2);
        }

        // 5. Seal solid walls (preserve R exterior facade sky; clear G, B, A to block wall bleed).
        device.BlendState = barrier;
        Pass("Barrier");
        mesh.DrawWallCaps();

        // 6. Smooth 4-connected doorway/interior radiosity bounce diffusion (strictly sealed by a == 0).
        for (int step = 0; step < DiffusionSteps; step += 2) {
            Target(scratch, BlendState.Opaque);
            Full("Scatter", diffuse);
            (scratch, diffuse) = (diffuse, scratch);
        }

        // 7. Smooth exterior-skin wall illumination (channel R only; keeps a == 0 so zero dark wall cores & zero indoor leak!).
        for (int step = 0; step < WallSkinSteps; step++) {
            Target(scratch, BlendState.Opaque);
            Full("WallSkin", diffuse);
            (scratch, diffuse) = (diffuse, scratch);
        }
    }

    private void EmitContactQuad(ref int count, float cx, float cy, float halfW, float halfH, float strength)
    {
        if (count >= MaxEntityContacts || strength <= 0.01f) return;
        int v = count * 4;
        Color col = new Color((byte)255, (byte)255, (byte)255, (byte)Math.Clamp((int)(strength * 255f + 0.5f), 0, 255));
        contactVerts[v]     = new VertexPositionColorTexture(new Vector3(cx - halfW, cy + halfH, 0f), col, new Vector2(-1f, -1f));
        contactVerts[v + 1] = new VertexPositionColorTexture(new Vector3(cx + halfW, cy + halfH, 0f), col, new Vector2( 1f, -1f));
        contactVerts[v + 2] = new VertexPositionColorTexture(new Vector3(cx - halfW, cy - halfH, 0f), col, new Vector2(-1f,  1f));
        contactVerts[v + 3] = new VertexPositionColorTexture(new Vector3(cx + halfW, cy - halfH, 0f), col, new Vector2( 1f,  1f));
        count++;
    }

    private void ProjectEntityContacts(WeatherGrid grid, in WeatherRect view, float units)
    {
        int count = 0;
        Vector2 origin = WeatherMap.DrawFrame;
        float invUnits = 1f / units;
        float padLeft = view.Left - 2f, padRight = view.Right + 2f;
        float padBottom = view.Bottom - 2f, padTop = view.Top + 2f;

        // 1. Soft grounded contact shadows beneath every visible character (grounds them into snow & decks!).
        var chars = Character.CharacterList;
        for (int i = 0; i < chars.Count && count < MaxEntityContacts; i++) {
            Character c = chars[i];
            if (c == null || c.Removed || !c.Enabled || !c.IsVisible || c.InvisibleTimer > 0f || c.InWater) continue;
            Limb lf = c.AnimController?.GetLimb(LimbType.LeftFoot);
            Limb rf = c.AnimController?.GetLimb(LimbType.RightFoot);
            Vector2 footWorld;
            if (lf is { Removed: false, IsSevered: false } && rf is { Removed: false, IsSevered: false }) {
                footWorld = new Vector2((lf.WorldPosition.X + rf.WorldPosition.X) * 0.5f, MathF.Min(lf.WorldPosition.Y, rf.WorldPosition.Y) - 6f);
            } else if (lf is { Removed: false, IsSevered: false }) {
                footWorld = lf.WorldPosition - new Vector2(0f, 6f);
            } else if (rf is { Removed: false, IsSevered: false }) {
                footWorld = rf.WorldPosition - new Vector2(0f, 6f);
            } else {
                footWorld = c.DrawPosition - new Vector2(0f, 68f);
            }
            float fx = (footWorld.X - origin.X) * invUnits;
            float fy = (footWorld.Y - origin.Y) * invUnits;
            if (fx < padLeft || fx > padRight || fy < padBottom || fy > padTop) continue;

            float groundY = fy;
            float heightAbove = 0f;
            bool grounded = c.AnimController?.OnGround == true;
            if (SnowRuntime.Ready && SnowRuntime.Surface(new Vec2(fx, fy), 0.40f, 1.8f, out _, out float snowTop)) {
                float dh = fy - snowTop;
                if (dh >= -0.35f && dh < 1.35f) {
                    groundY = snowTop;
                    heightAbove = MathF.Max(0f, dh);
                    grounded = true;
                }
            }
            if (!grounded) {
                var wallSample = grid.Geometry.Sample(new Vec2(fx, fy - 0.15f), 1.25f);
                if (wallSample.Distance < 1.15f && wallSample.Normal.Y > 0.35f) {
                    heightAbove = MathF.Max(0f, wallSample.Distance);
                    groundY = fy - heightAbove;
                    grounded = true;
                }
            }
            if (!grounded) continue;
            float att = Math.Clamp(1f - heightAbove / 1.2f, 0f, 1f);
            float scale = Math.Clamp(c.AnimController?.Collider?.Radius * invUnits * 2.2f ?? 0.62f, 0.45f, 1.35f);
            EmitContactQuad(ref count, fx, groundY + 0.03f, scale * (1f + 0.35f * heightAbove), 0.24f * (1f + 0.25f * heightAbove), 0.72f * att * att);
        }

        // 2. Soft grounded contact shadows under outdoor props (barrels, crates, deck equipment).
        IReadOnlyList<MapEntity> visible = Submarine.visibleEntities ?? MapEntity.MapEntityList;
        for (int i = 0; i < visible.Count && count < MaxEntityContacts; i++) {
            if (visible[i] is not Item { Removed: false, ParentInventory: null, InWater: false } item) continue;
            if (WeatherBov.IsVehicle(item)) continue;
            Rectangle wr = item.WorldRect;
            if (wr.Width < 26 || wr.Height < 26 || wr.Width > 420 || wr.Height > 420) continue;
            if (item.GetComponent<Barotrauma.Items.Components.Door>() != null ||
                item.GetComponent<Barotrauma.Items.Components.Ladder>() != null ||
                item.GetComponent<Barotrauma.Items.Components.Wire>() != null) continue;
            bool isDynamic = item.body is { Enabled: true, FarseerBody.BodyType: FarseerPhysics.BodyType.Dynamic };
            if (!isDynamic && !item.Prefab.Identifier.Value.Contains("barrel", StringComparison.OrdinalIgnoreCase) &&
                !item.Prefab.Identifier.Value.Contains("crate", StringComparison.OrdinalIgnoreCase)) continue;

            float cx = (wr.X + wr.Width * 0.5f - origin.X) * invUnits;
            float bottomY = (wr.Y - wr.Height - origin.Y) * invUnits;
            if (cx < padLeft || cx > padRight || bottomY < padBottom || bottomY > padTop) continue;
            float hw = Math.Clamp(wr.Width * 0.5f * invUnits * 1.18f, 0.22f, 1.6f);
            float hh = Math.Clamp(wr.Height * 0.22f * invUnits, 0.12f, 0.32f);
            EmitContactQuad(ref count, cx, bottomY + 0.02f, hw, hh, 0.58f);
        }

        if (count > 0) {
            device.BlendState = contactAlphaAdd;
            device.RasterizerState = RasterizerState.CullNone;
            device.DepthStencilState = DepthStencilState.None;
            Pass("SoftContact");
            device.DrawUserIndexedPrimitives(PrimitiveType.TriangleList, contactVerts, 0, count * 4, contactIndices, 0, count * 2);
        }
    }

    internal void Stage(RenderTarget2D map, WeatherGrid grid, in WeatherRect view, Matrix transform,
        float units, in SkyLightEnvironment light, float extinction, float cloud = 0f)
    {
#if SNOW_RD
        using var cost = Diagnostics.FrameCosts.LightCollect.Measure();
#endif
        stagedMap = null;
        width = map.Width;
        height = map.Height;
        using var pass = GraphicsPass.Capture(device, 7);
        Lights.BeginFrame(grid, view);

        Matrix world = Matrix.CreateScale(units, -units, 1) * transform;
        Matrix inv = Matrix.Invert(world);
        worldX = new Vector4(width * inv.M11, height * inv.M21, inv.M41, 0);
        worldY = new Vector4(width * inv.M12, height * inv.M22, inv.M42, 0);
        projection = world * Matrix.CreateOrthographicOffCenter(0, width, height, 0, 0, -1);

        float dx = MathF.Abs(worldX.X) + MathF.Abs(worldX.Y), dy = MathF.Abs(worldY.X) + MathF.Abs(worldY.Y);
        float cx = worldX.Z + .5f * (worldX.X + worldX.Y), cy = worldY.Z + .5f * (worldY.X + worldY.Y);
        if (!float.IsFinite(cx + cy + dx + dy)) throw new ArgumentException("Nonfinite station transform");

        // High-density 1024x640 world-space SDF cache around viewport (4x sharper shadows & zero roof leaks!).
        float pitch = MathF.Max(.0625f, MathF.Ceiling(100f * MathF.Max((dx + 22f) / SdfW, (dy + 18f) / SdfH)) * .01f);
        float w = SdfW * pitch, h = SdfH * pitch;

        bool dirty = !ReferenceEquals(grid, bound) || revision != grid.LightGeometry.Revision;
        if (dirty) mesh.Upload(grid);

        float reachX = MathF.Abs(cx - (field.X + .5f * w)) + .5f * dx;
        float reachY = MathF.Abs(cy - (field.Y + .5f * h)) + .5f * dy;
        dirty |= field.Z != w || field.W != h || reachX + 6f > .5f * w || reachY + 6f > .5f * h;

        dirty |= EnsureSdfTarget(ref sdfA);
        dirty |= EnsureSdfTarget(ref sdfB);
        dirty |= Ensure(ref sdfDist, SdfW, SdfH, SurfaceFormat.HalfVector4);
        dirty |= Ensure(ref diffuse, SdfW, SdfH, SurfaceFormat.HalfVector4);
        dirty |= Ensure(ref scratch, SdfW, SdfH, SurfaceFormat.HalfVector4);

        Ensure(ref illumination, width, height, SurfaceFormat.HalfVector4);
        Ensure(ref discOrResolve, width, height);
        Ensure(ref material, width, height);
        Ensure(ref lampPower, width, height, SurfaceFormat.HalfVector4);

        effect.Parameters["Reach"]?.SetValue(mesh.Reach + w + h);
        if (dirty) {
            field = new Vector4(
                MathF.Round((cx - .5f * w) / pitch) * pitch,
                MathF.Round((cy - .5f * h) / pitch) * pitch,
                w, h);
            RebuildSdfAndHemisphere(pitch);
        }

        bound = grid;
        revision = grid.LightGeometry.Revision;

        effect.Parameters["Window"]?.SetValue(DiffuseWindow);
        effect.Parameters["CrossTerms"]?.SetValue(Cross);
        effect.Parameters["MatrixTransform"].SetValue(projection);
        effect.Parameters["FieldRect"].SetValue(field);
        effect.Parameters["FieldInv"].SetValue(new Vector4(1f / field.Z, 1f / field.W, pitch, 0f));
        effect.Parameters["Cell"].SetValue(new Vector4(1f / SdfW, 1f / SdfH, pitch, MathF.Exp(-pitch / 3.4f)));

        var zone = grid.Bounds;
        effect.Parameters["ZoneBounds"]?.SetValue(new Vector4(zone.Left, zone.Bottom, zone.Right, zone.Top));
        effect.Parameters["StationX"].SetValue(worldX);
        effect.Parameters["StationY"].SetValue(worldY);
        effect.Parameters["Extinction"].SetValue(MathF.Max(0, extinction));
        effect.Parameters["GroundAxis"].SetValue(new Vector2(world.M11 / width, world.M12 / height) * .067f);
        effect.Parameters["Pixel"].SetValue(new Vector2(1f / width, 1f / height));

        // 1. Screen-space receiver mask: R = solid structure walls, G = sealed OpticalRooms (for weather shelter ONLY, never light!),
        // B = underground bedrock massif, A = contact shadows.
        Target(material, BlendState.Opaque);
        device.Clear(Color.Transparent);
        device.BlendState = channel[0];
        Pass("Solid");
        mesh.DrawStructureWallCaps();
        device.BlendState = channel[1];
        Pass("Solid");
        mesh.DrawRoomHulls();
        device.BlendState = channel[2];
        Pass("Solid");
        mesh.DrawBedrock();
        device.BlendState = channel[3];
        foreach (var truck in WeatherLightHalos.Trucks)
            Vehicles.VehicleMeshRenderer.ProjectContact(device, effect, truck, WeatherMap.DrawFrame);
        ProjectEntityContacts(grid, in view, units);

        // 2. Per-frame continuous IQ-SDF soft sun/moon penumbra + smooth cone-traced sky gather (single pass!).
        float sunSoftnessK = MathHelper.Lerp(15.0f, 4.2f, Math.Clamp(cloud, 0f, 1f));
        effect.Parameters["SunDir"].SetValue(new Vector4(light.SunDirection.X, light.SunDirection.Y, light.Sunlight.Luma, sunSoftnessK));
        effect.Parameters["MoonDir"].SetValue(new Vector4(light.MoonDirection.X, light.MoonDirection.Y, light.Moonlight.Luma, 10.0f));

        Target(illumination, BlendState.Opaque);
        effect.Parameters["Materials"].SetValue(material);
        effect.Parameters["SdfField"].SetValue(sdfDist);
        Full("SdfDirect", diffuse);

        effect.Parameters["SdfField"].SetValue((Texture2D)null);
        Unbind();
        stagedMap = map;
    }

    private static Vector3 Rgb(LightColor c) => new(c.R, c.G, c.B);

    internal bool CompositeWithLightMap(RenderTarget2D map, in SkyLightEnvironment light, bool drawEmitters = true)
    {
#if SNOW_RD
        using var cost = Diagnostics.FrameCosts.LightResolve.Measure();
#endif
        if (!Staged(map)) return false;
        stagedMap = null;
        using var pass = GraphicsPass.Capture(device, 7);
        try {
            Target(lampPower, sum);
            device.Clear(Color.Transparent);
            if (drawEmitters) Lights.Draw(device, effect);

            Target(discOrResolve, BlendState.Opaque);
            effect.Parameters["Lamps"].SetValue(map);
            effect.Parameters["Emitters"].SetValue(lampPower);
            effect.Parameters["SdfField"].SetValue(sdfDist);
            effect.Parameters["Materials"].SetValue(material);
            // Calibrated HDR headroom in Barotrauma's 2x LightMap (0.485 * 2 = 0.97 ceiling -> mathematically zero whiteout clip).
            effect.Parameters["DisplayRange"].SetValue(new Vector2(.28f, .485f));
            effect.Parameters["ExposureEV"].SetValue(VisualSettings.SupplementalLightEV);
            float floor = WeatherService.Config?.IndoorDarkFloor ?? WeatherConfig.DefaultIndoorFloor;
            effect.Parameters["RoomAmbient"].SetValue(new Vector3(.85f, .96f, 1.15f) * (floor / .34f));

            float a = light.Ambient.Luma, s = light.Sunlight.Luma, m = light.Moonlight.Luma;
            float calibration = (a + s + m) / MathF.Sqrt(MathF.Max(1e-12f, a * a + s * s + m * m));
            effect.Parameters["Sky"].SetValue(Rgb(light.Ambient) * calibration);
            effect.Parameters["Sun"].SetValue(Rgb(light.Sunlight) * calibration);
            effect.Parameters["Moon"].SetValue(Rgb(light.Moonlight) * calibration);
            Full("Resolve", illumination);
            return true;
        } finally {
            effect.Parameters["Lamps"].SetValue((Texture2D)null);
            effect.Parameters["Emitters"].SetValue((Texture2D)null);
            effect.Parameters["SdfField"].SetValue((Texture2D)null);
            effect.Parameters["InputTexture"].SetValue((Texture2D)null);
            Unbind();
        }
    }

    internal void PresentBackdrop(Texture2D sky, WeatherRect area, ref bool writeAttempted)
    {
        using var pass = GraphicsPass.CaptureInPlace(device, 7);
        device.BlendState = BlendState.Opaque;
        device.DepthStencilState = DepthStencilState.None;
        device.RasterizerState = RasterizerState.CullNone;
        effect.Parameters["SkyU"].SetValue((worldX - new Vector4(0, 0, area.Left, 0)) / (area.Right - area.Left));
        effect.Parameters["SkyV"].SetValue((worldY - new Vector4(0, 0, area.Top, 0)) / (area.Bottom - area.Top));
        try {
            effect.Parameters["InputTexture"].SetValue(sky);
            Pass("BackdropRadiance");
            writeAttempted = true;
            device.DrawUserPrimitives(PrimitiveType.TriangleStrip, quad, 0, 2);
        }
        finally { effect.Parameters["InputTexture"].SetValue((Texture2D)null); Unbind(); }
    }

    internal void RestoreSceneAlpha(RenderTarget2D mainScene, RenderTarget2D damageable)
    {
        if (!Valid(mainScene) || !Valid(damageable)) return;
        using var pass = GraphicsPass.CaptureInPlace(device, 7);
        device.BlendState = alphaOnlyOpaque;
        device.DepthStencilState = DepthStencilState.None;
        device.RasterizerState = RasterizerState.CullNone;
        try {
            effect.Parameters["InputTexture"].SetValue(mainScene);
            effect.Parameters["Lamps"].SetValue(damageable);
            Pass("SceneAlpha");
            device.DrawUserPrimitives(PrimitiveType.TriangleStrip, quad, 0, 2);
        }
        finally {
            effect.Parameters["InputTexture"].SetValue((Texture2D)null);
            effect.Parameters["Lamps"].SetValue((Texture2D)null);
            Unbind();
        }
    }

    internal void UnderlayBackdrop(Texture2D sky, WeatherRect area)
    {
        if (sky == null || sky.IsDisposed || !Valid(material) || !Valid(illumination)) return;
        using var pass = GraphicsPass.CaptureInPlace(device, 7);
        device.BlendState = underlaySky;
        device.DepthStencilState = DepthStencilState.None;
        device.RasterizerState = RasterizerState.CullNone;
        effect.Parameters["SkyU"].SetValue((worldX - new Vector4(0, 0, area.Left, 0)) / (area.Right - area.Left));
        effect.Parameters["SkyV"].SetValue((worldY - new Vector4(0, 0, area.Top, 0)) / (area.Bottom - area.Top));
        try {
            effect.Parameters["InputTexture"].SetValue(sky);
            effect.Parameters["Materials"].SetValue(material);
            effect.Parameters["Lamps"].SetValue(illumination);
            Pass("BackdropUnderlay");
            device.DrawUserPrimitives(PrimitiveType.TriangleStrip, quad, 0, 2);
        }
        finally {
            effect.Parameters["InputTexture"].SetValue((Texture2D)null);
            effect.Parameters["Materials"].SetValue((Texture2D)null);
            effect.Parameters["Lamps"].SetValue((Texture2D)null);
            Unbind();
        }
    }

    private void Reset(object sender, EventArgs args)
    {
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
        sdfA?.Dispose(); sdfB?.Dispose(); sdfDist?.Dispose();
        diffuse?.Dispose(); scratch?.Dispose(); discOrResolve?.Dispose();
        material?.Dispose(); illumination?.Dispose(); lampPower?.Dispose();
        foreach (var state in channel) state?.Dispose();
        sum.Dispose(); barrier.Dispose(); contactAlphaAdd.Dispose();
        alphaOnlyOpaque.Dispose(); multiplyKeepAlpha.Dispose(); underlaySky.Dispose();
    }
}
