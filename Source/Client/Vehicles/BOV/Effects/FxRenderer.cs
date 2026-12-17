using System;
using Barotrauma;
using Barotrauma.Particles;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles.Effects;

internal static class FxRenderer
{
    private const float LightMapGain = .7f, RefractStrength = .012f, MinConcussion = .01f;
    private static readonly Vector2 SkyLight = new(-.35f, .94f);
    private static Effect effect;
    private static EffectTechnique truckFlow;
    private static readonly EffectTechnique[] Techniques = new EffectTechnique[(int)FxShader.Haze + 1];
    private static EffectParameter transform, time, low, high, emissive, opacity, light, refract, concussion, sprite;
    private static SpriteBatch batch;
    private static DynamicVertexBuffer vertexBuffer;
    private static IndexBuffer indexBuffer;
    private static RenderTarget2D alphaTarget, alphaResolved, additiveTarget, refracted, concussed;
    private static BlendState straightAlpha;
    private static FxBatchBuilder builder;
    private static Matrix camera;
    private static bool alphaReady, additiveReady, distortionReady;
    private static int frameWidth, frameHeight;

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(GameScreen), nameof(GameScreen.DrawMap),
            [typeof(GraphicsDevice), typeof(SpriteBatch), typeof(double)]),
            prefix: new HarmonyMethod(typeof(FxRenderer), nameof(Prepare)) { priority = Priority.High });
        harmony.Patch(AccessTools.Method(typeof(ParticleManager), nameof(ParticleManager.Draw)),
            postfix: new HarmonyMethod(typeof(FxRenderer), nameof(Composite)));
    }

    private static readonly RenderTargetSnapshot PreparedTargets = new();

    private static void Prepare(GraphicsDevice graphics)
    {
        alphaReady = additiveReady = distortionReady = false;
        FxParticleSystem particles = VehicleFx.Particles;
        if (particles == null || (particles.Count == 0 && TruckPlumes.Count == 0) || Screen.Selected is not GameScreen screen || !FxCatalog.Loaded) return;
        RenderTargetSnapshot bindings = PreparedTargets;
        bindings.Capture(graphics);
        Viewport viewport = graphics.Viewport;
        BlendState blend = graphics.BlendState;
        DepthStencilState depth = graphics.DepthStencilState;
        RasterizerState raster = graphics.RasterizerState;
        SamplerState sampler = graphics.SamplerStates[0];
        Texture texture = graphics.Textures[0];
        try
        {
            EnsureResources(graphics, particles.Maximum + TruckPlumes.Budget);
            int width = GameMain.GraphicsWidth, height = GameMain.GraphicsHeight;
            int quality = VehicleClientSettings.EffectsQuality;
            EnsureTargets(graphics, width, height, quality);
            camera = screen.Cam.Transform;
            int quads = builder.Build(particles.Active, camera, width, height);
            int flow = TruckPlumes.Build(builder.Vertices.AsSpan(quads * 4), camera, width, height, Math.Clamp((float)Timing.Alpha, 0, 1));
            if (quads + flow == 0) return;
            vertexBuffer.SetData(builder.Vertices, 0, (quads + flow) * 4, SetDataOptions.Discard);
            graphics.SetVertexBuffer(vertexBuffer);
            graphics.Indices = indexBuffer;
            graphics.DepthStencilState = DepthStencilState.None;
            graphics.RasterizerState = RasterizerState.CullNone;
            graphics.SamplerStates[0] = SamplerState.LinearClamp;
            graphics.Textures[0] = null;
            effect.CurrentTechnique = Techniques[(int)FxShader.Flash];
            time.SetValue((float)(Timing.TotalTime % 1000));
            light.SetValue(SkyLight);
            refract.SetValue(RefractStrength);
            transform.SetValue(camera * Matrix.CreateOrthographicOffCenter(0, width, height, 0, 0, 1));
            alphaReady = Layer(graphics, FxLayer.Alpha, alphaTarget, Color.Transparent, straightAlpha);
            if (flow > 0)
            {
                if (!alphaReady)
                {
                    graphics.SetRenderTarget(alphaTarget);
                    graphics.Clear(Color.Transparent);
                    graphics.BlendState = straightAlpha;
                }
                effect.CurrentTechnique = truckFlow;
                truckFlow.Passes[0].Apply();
                graphics.DrawIndexedPrimitives(PrimitiveType.TriangleList, quads * 4, 0, flow * 2);
                alphaReady = true;
            }
            additiveReady = Layer(graphics, FxLayer.Additive, additiveTarget, Color.Black, BlendState.Additive);
            distortionReady = quality > 0 && HasLayer(FxLayer.Distortion);
            frameWidth = width; frameHeight = height;
            if (alphaReady) Resolve(graphics, width, height);
        }
        finally
        {
            graphics.Textures[0] = null;
            bindings.Restore(graphics);
            graphics.Viewport = viewport;
            graphics.BlendState = blend; graphics.DepthStencilState = depth; graphics.RasterizerState = raster;
            graphics.SamplerStates[0] = sampler; graphics.Textures[0] = texture;
            graphics.SetVertexBuffer(null);
            graphics.Indices = null;
        }
    }

    private static bool HasLayer(FxLayer layer)
    {
        for (int i = 0; i < (int)FxEffect.Count; i++)
            if (builder.Count((FxEffect)i) > 0 && FxCatalog.Get((FxEffect)i).Layer == layer) return true;
        return false;
    }

    private static bool Layer(GraphicsDevice graphics, FxLayer layer, RenderTarget2D target, Color? clear, BlendState blend)
    {
        bool drawn = false;
        for (int i = 0; i < (int)FxEffect.Count; i++)
        {
            int count = builder.Count((FxEffect)i);
            if (count == 0) continue;
            ref readonly FxRecipe recipe = ref FxCatalog.Get((FxEffect)i);
            if (recipe.Layer != layer) continue;
            if (!drawn)
            {
                if (clear is { } color) { graphics.SetRenderTarget(target); graphics.Clear(color); }
                graphics.BlendState = blend;
                drawn = true;
            }
            effect.CurrentTechnique = Techniques[(int)recipe.Shader];
            low.SetValue(recipe.Low);
            high.SetValue(recipe.High);
            emissive.SetValue(recipe.Emissive);
            opacity.SetValue(recipe.Opacity);
            effect.CurrentTechnique.Passes[0].Apply();
            graphics.DrawIndexedPrimitives(PrimitiveType.TriangleList, builder.Start((FxEffect)i) * 4, 0, count * 2);
        }
        return drawn;
    }

    private static void Resolve(GraphicsDevice graphics, int width, int height)
    {
        graphics.SetRenderTarget(alphaResolved);
        graphics.Clear(Color.Transparent);
        effect.CurrentTechnique = effect.Techniques["Resolve"];
        transform.SetValue(Matrix.CreateOrthographicOffCenter(0, alphaResolved.Width, alphaResolved.Height, 0, 0, 1));
        batch.Begin(SpriteSortMode.Immediate, BlendState.Opaque, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone, effect);
        batch.Draw(alphaTarget, new Rectangle(0, 0, alphaResolved.Width, alphaResolved.Height), Color.White);
        batch.End();
        effect.CurrentTechnique = Techniques[(int)FxShader.Flash];
    }

    private static void Composite(SpriteBatch spriteBatch, bool inWater, bool? inSub, ParticleBlendState blendState, bool? background)
    {
        if (inSub.HasValue || background == true) return;
        bool lightMap = inWater && blendState == ParticleBlendState.Additive;
        if (inWater && !lightMap) return;
        RenderTarget2D target = blendState == ParticleBlendState.Additive ? (additiveReady ? additiveTarget : null) : (alphaReady ? alphaResolved : null);
        if (target == null) return;
        Matrix inverse = Matrix.Invert(camera);
        Vector2 x = Vector2.TransformNormal(Vector2.UnitX, inverse), y = Vector2.TransformNormal(Vector2.UnitY, inverse);
        spriteBatch.Draw(target, Vector2.Transform(Vector2.Zero, inverse), null, lightMap ? Color.White * LightMapGain : Color.White,
            MathF.Atan2(x.Y, x.X), Vector2.Zero,
            new Vector2(x.Length() * GameMain.GraphicsWidth / target.Width, y.Length() * GameMain.GraphicsHeight / target.Height),
            SpriteEffects.None, 0);
    }

    internal static Texture2D Refract(GraphicsDevice graphics, Texture2D scene)
    {
        if (!distortionReady || scene == null || effect == null || scene.Width != frameWidth || scene.Height != frameHeight) return scene;
        if (refracted == null || refracted.Width != scene.Width || refracted.Height != scene.Height)
        {
            refracted?.Dispose();
            refracted = new RenderTarget2D(graphics, scene.Width, scene.Height, false, SurfaceFormat.Color, DepthFormat.None);
        }
        // Return a resolved texture. Downstream passes must never capture this discard target as their destination.
        using var pass = Vostok.Rendering.GraphicsPass.Capture(graphics);
        graphics.SetRenderTarget(refracted);
        batch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
        try { batch.Draw(scene, Vector2.Zero, Color.White); }
        finally { batch.End(); }
        effect.CurrentTechnique = Techniques[(int)FxShader.Flash];
        transform.SetValue(camera * Matrix.CreateOrthographicOffCenter(0, frameWidth, frameHeight, 0, 0, 1));
        time.SetValue((float)(Timing.TotalTime % 1000));
        refract.SetValue(RefractStrength);
        sprite.SetValue(scene);
        graphics.SetVertexBuffer(vertexBuffer);
        graphics.Indices = indexBuffer;
        graphics.DepthStencilState = DepthStencilState.None;
        graphics.RasterizerState = RasterizerState.CullNone;
        try { Layer(graphics, FxLayer.Distortion, refracted, null, straightAlpha); }
        finally
        {
            sprite.SetValue((Texture2D)null);
            graphics.SetVertexBuffer(null);
        }
        return refracted;
    }

    internal static Texture2D Concuss(GraphicsDevice graphics, Texture2D scene, float strength)
    {
        if (strength < MinConcussion || scene == null) return scene;
        EnsureEffect(graphics);
        if (concussed == null || concussed.Width != scene.Width || concussed.Height != scene.Height)
        {
            concussed?.Dispose();
            concussed = new RenderTarget2D(graphics, scene.Width, scene.Height, false, SurfaceFormat.Color, DepthFormat.None);
        }
        using var pass = Vostok.Rendering.GraphicsPass.Capture(graphics);
        graphics.SetRenderTarget(concussed);
        effect.CurrentTechnique = effect.Techniques["Concussion"];
        transform.SetValue(Matrix.CreateOrthographicOffCenter(0, concussed.Width, concussed.Height, 0, 0, 1));
        concussion.SetValue(Math.Min(1f, strength));
        time.SetValue((float)(Timing.TotalTime % 1000));
        batch.Begin(SpriteSortMode.Immediate, BlendState.Opaque, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone, effect);
        try { batch.Draw(scene, new Rectangle(0, 0, concussed.Width, concussed.Height), Color.White); }
        finally
        {
            batch.End();
            effect.CurrentTechnique = Techniques[(int)FxShader.Flash];
        }
        return concussed;
    }

    private static void EnsureEffect(GraphicsDevice graphics)
    {
        if (effect == null)
        {
            Effect program = VehicleGpuEffect.Load(graphics, VehicleFx.Directory, "vehicle_fx");
            try
            {
                truckFlow = program.Techniques["TruckFlow"] ?? throw new InvalidOperationException("missing truck flow");
                Techniques[(int)FxShader.Flash] = program.Techniques["Particle"];
                Techniques[(int)FxShader.Flame] = program.Techniques["FlameParticle"];
                Techniques[(int)FxShader.Smoke] = program.Techniques["SmokeParticle"];
                Techniques[(int)FxShader.Spark] = program.Techniques["SparkParticle"];
                Techniques[(int)FxShader.Debris] = program.Techniques["DebrisParticle"];
                Techniques[(int)FxShader.Shock] = program.Techniques["ShockParticle"];
                Techniques[(int)FxShader.Haze] = program.Techniques["HazeParticle"];
                for (int i = 0; i < Techniques.Length; i++)
                    if (Techniques[i] == null) throw new InvalidOperationException($"Missing vehicle_fx technique for {(FxShader)i}");
            }
            catch
            {
                Array.Clear(Techniques, 0, Techniques.Length);
                program.Dispose();
                throw;
            }
            effect = program;
            transform = effect.Parameters["MatrixTransform"]; time = effect.Parameters["Time"];
            low = effect.Parameters["LowColor"]; high = effect.Parameters["HighColor"]; emissive = effect.Parameters["Emissive"];
            opacity = effect.Parameters["Opacity"]; light = effect.Parameters["LightDirection"]; refract = effect.Parameters["RefractStrength"];
            concussion = effect.Parameters["ConcussionStrength"]; sprite = effect.Parameters["SpriteTexture"];
        }
        batch ??= new SpriteBatch(graphics);
    }

    private static void EnsureResources(GraphicsDevice graphics, int maximum)
    {
        EnsureEffect(graphics);
        straightAlpha ??= new BlendState
        {
            ColorSourceBlend = Blend.SourceAlpha, ColorDestinationBlend = Blend.InverseSourceAlpha,
            AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.InverseSourceAlpha
        };
        if (builder?.Vertices.Length != maximum * 4)
        {
            builder = new FxBatchBuilder(maximum);
            vertexBuffer?.Dispose();
            vertexBuffer = new DynamicVertexBuffer(graphics, typeof(VertexPositionColorTexture), maximum * 4, BufferUsage.WriteOnly);
            var indices = new short[maximum * 6];
            for (int q = 0; q < maximum; q++)
            {
                int v = q * 4, i = q * 6;
                indices[i] = (short)v; indices[i + 1] = (short)(v + 1); indices[i + 2] = (short)(v + 2);
                indices[i + 3] = (short)v; indices[i + 4] = (short)(v + 2); indices[i + 5] = (short)(v + 3);
            }
            indexBuffer?.Dispose();
            indexBuffer = new IndexBuffer(graphics, IndexElementSize.SixteenBits, indices.Length, BufferUsage.WriteOnly);
            indexBuffer.SetData(indices);
        }
    }

    private static void EnsureTargets(GraphicsDevice graphics, int width, int height, int quality)
    {
        int alphaDivisor = quality >= 2 ? 1 : 2;
        int alphaWidth = Math.Max(1, width / alphaDivisor), alphaHeight = Math.Max(1, height / alphaDivisor);
        if (alphaTarget == null || alphaTarget.Width != alphaWidth || alphaTarget.Height != alphaHeight)
        {
            alphaTarget?.Dispose(); alphaResolved?.Dispose();
            alphaTarget = new RenderTarget2D(graphics, alphaWidth, alphaHeight);
            alphaResolved = new RenderTarget2D(graphics, alphaWidth, alphaHeight);
        }
        if (additiveTarget == null || additiveTarget.Width != width || additiveTarget.Height != height)
        {
            additiveTarget?.Dispose();
            additiveTarget = new RenderTarget2D(graphics, width, height);
        }
    }

    internal static void Reset() => alphaReady = additiveReady = distortionReady = false;

    internal static void Dispose()
    {
        Reset();
        alphaTarget?.Dispose(); alphaResolved?.Dispose(); additiveTarget?.Dispose(); refracted?.Dispose(); concussed?.Dispose();
        alphaTarget = alphaResolved = additiveTarget = refracted = concussed = null;
        Array.Clear(Techniques, 0, Techniques.Length);
        effect?.Dispose(); effect = null; truckFlow = null;
        batch?.Dispose(); batch = null;
        straightAlpha?.Dispose(); straightAlpha = null;
        vertexBuffer?.Dispose(); vertexBuffer = null;
        indexBuffer?.Dispose(); indexBuffer = null;
        builder = null;
    }
}
