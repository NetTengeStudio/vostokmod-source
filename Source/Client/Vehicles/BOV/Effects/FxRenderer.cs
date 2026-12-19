using System;
using Barotrauma;
using Barotrauma.Particles;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Vehicles.Physics;
using Vostok.Weather;

namespace Vostok.Vehicles.Effects;

internal static class FxRenderer
{
    private const float LightMapGain = .7f, RefractStrength = .012f, MinConcussion = .01f;
    private static readonly Vector2 SkyLight = new(-.35f, .94f);
    private static Effect effect;
    private static EffectTechnique truckFlow, truckLightBeam, truckLampLens;
    private static readonly EffectTechnique[] Techniques = new EffectTechnique[(int)FxShader.Haze + 1];
    private static EffectParameter transform, time, low, high, emissive, opacity, light, refract, concussion, sprite;
    private static SpriteBatch batch;
    private static DynamicVertexBuffer vertexBuffer;
    private static IndexBuffer indexBuffer;
    private static RenderTarget2D alphaTarget, alphaResolved, backAlphaTarget, backAlphaResolved, additiveTarget, refracted, concussed;
    private static BlendState straightAlpha, additiveRgbOnly;
    private static FxBatchBuilder builder;
    private static Matrix camera;
    private static bool alphaReady, backAlphaReady, additiveReady, distortionReady;
    private static int frameWidth, frameHeight;
    private static readonly VertexPositionColorTexture[] LightVertices = new VertexPositionColorTexture[256];
    private static readonly short[] LightIndices = BuildQuadIndices(64);

    private static short[] BuildQuadIndices(int quads)
    {
        var idx = new short[quads * 6];
        for (int q = 0; q < quads; q++)
        {
            int v = q * 4, i = q * 6;
            idx[i] = (short)v; idx[i + 1] = (short)(v + 1); idx[i + 2] = (short)(v + 2);
            idx[i + 3] = (short)v; idx[i + 4] = (short)(v + 2); idx[i + 5] = (short)(v + 3);
        }
        return idx;
    }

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
        alphaReady = backAlphaReady = additiveReady = distortionReady = false;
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
            int frontFlow = TruckPlumes.Build(builder.Vertices.AsSpan(quads * 4), camera, width, height, Math.Clamp((float)Timing.Alpha, 0, 1), behindLayer: false);
            int backStart = quads + frontFlow;
            int backFlow = TruckPlumes.Build(builder.Vertices.AsSpan(backStart * 4), camera, width, height, Math.Clamp((float)Timing.Alpha, 0, 1), behindLayer: true);
            int totalQuads = quads + frontFlow + backFlow;
            if (totalQuads == 0) return;
            vertexBuffer.SetData(builder.Vertices, 0, totalQuads * 4, SetDataOptions.Discard);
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
            if (frontFlow > 0)
            {
                if (!alphaReady)
                {
                    graphics.SetRenderTarget(alphaTarget);
                    graphics.Clear(Color.Transparent);
                    graphics.BlendState = straightAlpha;
                }
                effect.CurrentTechnique = truckFlow;
                truckFlow.Passes[0].Apply();
                graphics.DrawIndexedPrimitives(PrimitiveType.TriangleList, quads * 4, 0, frontFlow * 2);
                alphaReady = true;
            }
            if (backFlow > 0)
            {
                graphics.SetRenderTarget(backAlphaTarget);
                graphics.Clear(Color.Transparent);
                graphics.BlendState = straightAlpha;
                effect.CurrentTechnique = truckFlow;
                truckFlow.Passes[0].Apply();
                graphics.DrawIndexedPrimitives(PrimitiveType.TriangleList, backStart * 4, 0, backFlow * 2);
                backAlphaReady = true;
            }
            additiveReady = Layer(graphics, FxLayer.Additive, additiveTarget, Color.Transparent, BlendState.Additive);
            distortionReady = quality > 0 && HasLayer(FxLayer.Distortion);
            frameWidth = width; frameHeight = height;
            if (alphaReady) Resolve(graphics, alphaTarget, alphaResolved);
            if (backAlphaReady) Resolve(graphics, backAlphaTarget, backAlphaResolved);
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

    private static void Resolve(GraphicsDevice graphics, RenderTarget2D source, RenderTarget2D destination)
    {
        graphics.SetRenderTarget(destination);
        graphics.Clear(Color.Transparent);
        effect.CurrentTechnique = effect.Techniques["Resolve"];
        transform.SetValue(Matrix.CreateOrthographicOffCenter(0, destination.Width, destination.Height, 0, 0, 1));
        batch.Begin(SpriteSortMode.Immediate, BlendState.Opaque, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone, effect);
        batch.Draw(source, new Rectangle(0, 0, destination.Width, destination.Height), Color.White);
        batch.End();
        effect.CurrentTechnique = Techniques[(int)FxShader.Flash];
    }

    internal static void CompositeBehindTruck(SpriteBatch spriteBatch)
    {
        if (!backAlphaReady || backAlphaResolved == null || backAlphaResolved.IsDisposed) return;
        Matrix inverse = Matrix.Invert(camera);
        Vector2 x = Vector2.TransformNormal(Vector2.UnitX, inverse), y = Vector2.TransformNormal(Vector2.UnitY, inverse);
        Vector2 origin = Vector2.Transform(Vector2.Zero, inverse);
        float angle = MathF.Atan2(x.Y, x.X);
        Vector2 scale = new(x.Length() * GameMain.GraphicsWidth / backAlphaResolved.Width, y.Length() * GameMain.GraphicsHeight / backAlphaResolved.Height);
        // Depth 0.56 places far-side wheel snow & rear exhaust strictly BEHIND the truck hull/wheels (~0.55).
        spriteBatch.Draw(backAlphaResolved, origin, null, Color.White, angle, Vector2.Zero, scale, SpriteEffects.None, 0.56f);
    }

    internal static void DrawTruckLightVolumetrics(GraphicsDevice graphics, Camera cam, in WeatherState weather)
    {
        ReadOnlySpan<Item> trucks = WeatherLightHalos.Trucks;
        if (trucks.IsEmpty || cam == null || !FxCatalog.Loaded) return;
        EnsureEffect(graphics);
        if (truckLightBeam == null || truckLampLens == null) return;
        EnsureResources(graphics, Math.Max(64, (VehicleFx.Particles?.Maximum ?? 512) + TruckPlumes.Budget));

        float night = TruckDashboardCalibration.Night(WeatherService.Active, WeatherService.Sun.Altitude);
        float weatherScatter = Math.Clamp(weather.Extinction * 12f + weather.Snowfall * .72f + weather.Drifting * .34f, 0, 1);
        float beamVisibility = (.28f + .72f * night) * (.58f + .68f * weatherScatter);
        int beamQuads = 0, lensQuads = 0;
        const int maxBeamQuads = 32;
        int lensBase = maxBeamQuads * 4;

        foreach (Item truck in trucks)
        {
            var tracked = truck.GetComponent<VostokVehicleComponent>();
            if (tracked?.Interaction.Cabin is not { Lit: true } cab || truck.Condition <= 0 || truck.InWater ||
                truck.body is not { Enabled: true }) continue;
            if (WeatherLightHalos.NativeOwns(truck, out _)) continue;
            var (sin, cos) = MathF.SinCos(truck.body.DrawRotation);
            Vector2 drawFwd = new(cos, -sin), drawRight = new(sin, cos);
            float frontFacing = MathF.Abs(MathF.Sin(VehicleMeshRenderer.TruckHeading(truck, true)));
            bool braking = cab.Parking || (Plugin.TryGetVehicleTelemetry(truck.ID, out VehicleTelemetry tel) && tel.Brake > 0.2f);
            float tailBoost = braking ? 1.55f : 1.0f;

            for (int side = -1; side <= 1; side += 2)
            {
                if (VehicleMeshRenderer.TryHeadlight(truck, side, in weather, out var head))
                {
                    Vector2 lens = new(head.Origin.X, -head.Origin.Y);
                    float projection = head.Axis.Length();
                    if (projection > .12f && beamQuads < maxBeamQuads)
                    {
                        Vector2 axis = new Vector2(head.Axis.X, -head.Axis.Y) / projection;
                        // Positive local y points towards the road on both sides.
                        Vector2 down = new Vector2(-axis.Y, axis.X) * MathF.Sign(Vector2.Dot(axis, drawFwd));
                        AddBeamQuad(ref beamQuads, lens, axis, down, in head,
                            beamVisibility * head.Intensity * Math.Clamp((projection - .12f) / .42f, 0f, 1f));
                    }
                    if (head.Lens > .002f && lensQuads < 32)
                    {
                        float radius = .43f * head.Pixels;
                        AddLensQuad(lensBase, ref lensQuads, lens, drawFwd, drawRight,
                            radius * (.60f + .40f * frontFacing), radius,
                            new Color(1f, .81f, .52f, head.Lens * (.64f + .28f * night)), 0f);
                    }
                }

                Vector3 tailSocket = new(754f, 160f, 204f * side);
                if (!VehicleMeshRenderer.IsC4310PointOccluded(truck, tailSocket, true) &&
                    VehicleMeshRenderer.TryProjectTruck3D(truck, tailSocket, true, out Vector2 tailWorld, out _))
                {
                    Vector2 tailDraw = new(tailWorld.X, -tailWorld.Y);
                    if (lensQuads < 32)
                    {
                        float r = 34f * (truck.Scale / 0.5f) * (0.75f + 0.35f * night) * (braking ? 1.18f : 1f);
                        AddLensQuad(lensBase, ref lensQuads, tailDraw, -drawFwd, drawRight,
                            rx: r * (0.45f + 0.55f * frontFacing), ry: r,
                            color: new Color(1.0f, 0.14f, 0.08f, Math.Clamp((0.68f + 0.32f * night) * tailBoost * 0.78f, 0f, 1f)),
                            kind: 1f);
                    }
                }
            }
        }

        if (beamQuads == 0 && lensQuads == 0) return;

        BlendState prevBlend = graphics.BlendState;
        DepthStencilState prevDepth = graphics.DepthStencilState;
        RasterizerState prevRaster = graphics.RasterizerState;
        try
        {
            graphics.BlendState = additiveRgbOnly;
            graphics.DepthStencilState = DepthStencilState.None;
            graphics.RasterizerState = RasterizerState.CullNone;
            Viewport vp = graphics.Viewport;
            transform.SetValue(cam.Transform * Matrix.CreateOrthographicOffCenter(0, vp.Width, vp.Height, 0, 0, 1));
            time.SetValue((float)(Timing.TotalTime % 1000));
            light.SetValue(new Vector2(weather.Wind.X * .05f, weatherScatter));

            if (beamQuads > 0)
            {
                effect.CurrentTechnique = truckLightBeam;
                truckLightBeam.Passes[0].Apply();
                graphics.DrawUserIndexedPrimitives(PrimitiveType.TriangleList, LightVertices, 0, beamQuads * 4, LightIndices, 0, beamQuads * 2);
            }
            if (lensQuads > 0)
            {
                effect.CurrentTechnique = truckLampLens;
                truckLampLens.Passes[0].Apply();
                graphics.DrawUserIndexedPrimitives(PrimitiveType.TriangleList, LightVertices, lensBase, lensQuads * 4, LightIndices, 0, lensQuads * 2);
            }
        }
        finally
        {
            graphics.BlendState = prevBlend;
            graphics.DepthStencilState = prevDepth;
            graphics.RasterizerState = prevRaster;
        }
    }

    private static void AddBeamQuad(ref int count, Vector2 origin, Vector2 axis, Vector2 down,
        in VehicleMeshRenderer.Headlight head, float gain)
    {
        int i = count++ * 4;
        float range = head.Range, width = .30f + .36f * range;
        Vector2 span = down * (width * head.Pixels);
        Vector2 end = origin + axis * (range * head.Pixels * head.Axis.Length());
        Color warm = new(1f, .82f, .56f, Math.Clamp(gain, 0, 1));
        // Rectangular metric domain avoids a diagonal UV seam across a trapezoid.
        // ParticleVS multiplies z by four.
        float z = range * .25f;
        LightVertices[i] = new(new Vector3(origin - span, z), warm, new Vector2(0, -width));
        LightVertices[i+1] = new(new Vector3(origin + span, z), warm, new Vector2(0, width));
        LightVertices[i+2] = new(new Vector3(end + span, z), warm, new Vector2(range, width));
        LightVertices[i+3] = new(new Vector3(end - span, z), warm, new Vector2(range, -width));
    }

    // RenderLightMap calls ParticleManager.Draw with this batch already in
    // world space. Deposit irradiance before compositing snow and atmosphere.
    private static void DrawTruckIrradiance(SpriteBatch batch)
    {
        var tex = Barotrauma.Lights.LightSource.LightTexture;
        if (tex == null) return;
        WeatherState weather = WeatherService.Current;
        Vector2 pivot = new(tex.Width * .5f, tex.Height * .5f);
        foreach (var truck in WeatherLightHalos.Trucks)
        {
            if (truck.Removed || WeatherLightHalos.NativeOwns(truck, out _)) continue;
            for (int side = -1; side <= 1; side += 2)
            {
                if (!VehicleMeshRenderer.TryHeadlight(truck, side, in weather, out var head)) continue;
                float proj = head.Axis.Length();
                float angle = MathF.Atan2(-head.Axis.Y, head.Axis.X);
                for (int i = 0; i < 4; i++)
                {
                    float d = i switch { 0 => .55f, 1 => 2.45f, 2 => 5.25f, _ => 9f };
                    if (d >= head.Range) break;
                    float energy = head.Intensity * (i == 0 ? .14f : .28f) * MathF.Exp(-d * (.05f + .10f * head.Scatter))
                        / (1f + .023f * d * d);
                    Vector2 p = head.Origin + head.Axis * (d * head.Pixels);
                    Vector2 scale = new Vector2((1.1f + d * .8f) * proj + .45f, .75f + d * .21f) * head.Pixels / pivot;
                    batch.Draw(tex, new Vector2(p.X, -p.Y), null, new Color(1f, .79f, .51f, energy),
                        angle, pivot, scale, SpriteEffects.None, 0f);
                }
            }
        }
    }

    private static void AddLensQuad(int baseVertex, ref int quadCount, Vector2 center, Vector2 axisX, Vector2 axisY,
        float rx, float ry, Color color, float kind)
    {
        int v = baseVertex + quadCount++ * 4;
        Vector2 dx = axisX * rx, dy = axisY * ry;
        LightVertices[v]     = new(new Vector3(center - dx - dy, kind), color, new Vector2(0f, 0f));
        LightVertices[v + 1] = new(new Vector3(center + dx - dy, kind), color, new Vector2(1f, 0f));
        LightVertices[v + 2] = new(new Vector3(center + dx + dy, kind), color, new Vector2(1f, 1f));
        LightVertices[v + 3] = new(new Vector3(center - dx + dy, kind), color, new Vector2(0f, 1f));
    }

    private static void Composite(SpriteBatch spriteBatch, bool inWater, bool? inSub, ParticleBlendState blendState, bool? background)
    {
        if (inSub.HasValue || background == true) return;
        bool lightMap = inWater && blendState == ParticleBlendState.Additive;
        if (inWater && !lightMap) return;
        if (lightMap && !WeatherLightHalos.Trucks.IsEmpty) DrawTruckIrradiance(spriteBatch);
        RenderTarget2D target = blendState == ParticleBlendState.Additive ? (additiveReady ? additiveTarget : null) : (alphaReady ? alphaResolved : null);
        if (target == null) return;
        Matrix inverse = Matrix.Invert(camera);
        Vector2 x = Vector2.TransformNormal(Vector2.UnitX, inverse), y = Vector2.TransformNormal(Vector2.UnitY, inverse);
        Vector2 origin = Vector2.Transform(Vector2.Zero, inverse);
        float angle = MathF.Atan2(x.Y, x.X);
        Vector2 scale = new(x.Length() * GameMain.GraphicsWidth / target.Width, y.Length() * GameMain.GraphicsHeight / target.Height);
        if (blendState == ParticleBlendState.Additive && !lightMap && additiveRgbOnly != null)
        {
            // Keep renderTarget.a untouched so emissive sky underlay (InverseDestinationAlpha)
            // never turns black during explosions, fires, muzzle flashes, or sparks.
            spriteBatch.End();
            spriteBatch.Begin(SpriteSortMode.Immediate, additiveRgbOnly, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone, null, camera);
            spriteBatch.Draw(target, origin, null, Color.White, angle, Vector2.Zero, scale, SpriteEffects.None, 0);
            spriteBatch.End();
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Additive, null, DepthStencilState.None, null, null, camera);
            return;
        }
        spriteBatch.Draw(target, origin, null, lightMap ? Color.White * LightMapGain : Color.White,
            angle, Vector2.Zero, scale, SpriteEffects.None, 0);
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
                truckLightBeam = program.Techniques["TruckLightBeam"];
                truckLampLens = program.Techniques["TruckLampLens"];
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
        additiveRgbOnly ??= new BlendState
        {
            ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.One,
            AlphaSourceBlend = Blend.Zero, AlphaDestinationBlend = Blend.One,
            ColorWriteChannels = ColorWriteChannels.Red | ColorWriteChannels.Green | ColorWriteChannels.Blue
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
            backAlphaTarget?.Dispose(); backAlphaResolved?.Dispose();
            alphaTarget = new RenderTarget2D(graphics, alphaWidth, alphaHeight);
            alphaResolved = new RenderTarget2D(graphics, alphaWidth, alphaHeight);
            backAlphaTarget = new RenderTarget2D(graphics, alphaWidth, alphaHeight);
            backAlphaResolved = new RenderTarget2D(graphics, alphaWidth, alphaHeight);
        }
        if (additiveTarget == null || additiveTarget.Width != width || additiveTarget.Height != height)
        {
            additiveTarget?.Dispose();
            additiveTarget = new RenderTarget2D(graphics, width, height);
        }
    }

    internal static void Reset() => alphaReady = backAlphaReady = additiveReady = distortionReady = false;

    internal static void Dispose()
    {
        Reset();
        alphaTarget?.Dispose(); alphaResolved?.Dispose(); backAlphaTarget?.Dispose(); backAlphaResolved?.Dispose();
        additiveTarget?.Dispose(); refracted?.Dispose(); concussed?.Dispose();
        alphaTarget = alphaResolved = backAlphaTarget = backAlphaResolved = additiveTarget = refracted = concussed = null;
        Array.Clear(Techniques, 0, Techniques.Length);
        effect?.Dispose(); effect = null; truckFlow = null; truckLightBeam = null; truckLampLens = null;
        batch?.Dispose(); batch = null;
        straightAlpha?.Dispose(); straightAlpha = null;
        additiveRgbOnly?.Dispose(); additiveRgbOnly = null;
        vertexBuffer?.Dispose(); vertexBuffer = null;
        indexBuffer?.Dispose(); indexBuffer = null;
        builder = null;
    }
}
