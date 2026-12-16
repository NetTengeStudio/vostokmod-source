using System;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Rendering;

namespace Vostok.Weather {
    /// <summary>
    /// Geometry, diffuse visibility and directional coverage are station-space fields.
    /// Only the presentation pass, native wall mask and local light scissors follow the camera.
    /// </summary>
    public sealed class SkyLightRenderer : IDisposable {
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct WorldQuadVertex : IVertexType {
            public Vector4 Position; // xy = world pos (m), zw = 0
            public Vector4 Param;
            public static readonly VertexDeclaration Declaration = new(
                new VertexElement(0, VertexElementFormat.Vector4, VertexElementUsage.Position, 0),
                new VertexElement(16, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 0));
            VertexDeclaration IVertexType.VertexDeclaration => Declaration;
        }

        private const float SdfMaxDistMetres = 12.0f;
        private static readonly int[] GiStridesHigh = { 1, 2, 4, 8, 12, 4, 1 };
        private static readonly int[] GiStridesMed  = { 1, 2, 4, 8, 2, 1 };
        private static readonly int[] GiStridesLow  = { 1, 2, 4, 6, 2, 1 };

        private readonly GraphicsDevice device;
        private SpriteBatch batch;
        private Effect effect;
        private SkyShadowMesh mesh;
        private BlendState writeRedOnly, writeGreenOnly, writeBlueOnly, writeAlphaOnly, additiveRgbBlend, screenBlend;
        private RasterizerState scissorRasterizer;

        private RenderTarget2D materialRT;       // native LightMap res (PointClamp wall/room mask)
        private RenderTarget2D resolvedLightMap; // native LightMap res (final composite output)
        private RenderTarget2D illumination;     // DirectSoft: 1/2 LM High, 1/3 Med, 1/4 Low
        private RenderTarget2D localRT;          // Local area lights: matches illumination res
        private RenderTarget2D sdfMask;          // SdfWindow: conservative wall/room mask
        private RenderTarget2D sdfPing, sdfPong; // SdfWindow: 16-bit packed JFA coordinates
        private RenderTarget2D sdfRT;            // SdfWindow: R=sqrt(d/12m), G=room, B=solid
        private RenderTarget2D discSamples; // one independent caster union per channel
        private RenderTarget2D worldLight;  // station-space sky, sun and moon visibility
        private RenderTarget2D giPing, giPong;   // 1/2 SdfWindow: WB-MRP bounce + sky spill
        private RenderTarget2D giResult;

        private readonly RenderTargetBinding[][] targetChecks = new RenderTargetBinding[9][];
        private WeatherGrid bound;
        private uint revision;
        private bool sdfReady, directReady, materialReady, giReady, hasActiveLocalLights;

        // Cached transforms & parameters for zero-redundant-pass incremental updates
        private Matrix preparedTransform;
        private float preparedUnits, preparedVisScale;
        private int preparedLmW, preparedLmH, preparedSdfW, preparedSdfH;
        private SkyProjection projection;
        private Vector4 preparedSdfWorldRect => projection.Bounds;
        private Vector4 preparedSdfWindow => projection.Window;
        private float preparedCellM;
        private Vector2 preparedSun, preparedMoon;
        private Vector3 preparedAmbientCol, preparedSunCol, preparedMoonCol;
        private bool preparedInZone;

        public uint VisibilityBuilds { get; private set; }
        public uint GeometryUploads { get; private set; }
        public uint AmbientDraws { get; private set; }
        public uint DirectionalBuilds { get; private set; }
        public uint AmbientTileBuilds => 0;
        public uint AmbientWorkRevision => revision;
        public long GpuBytes =>
            Bytes(materialRT) + Bytes(resolvedLightMap) + Bytes(illumination) + Bytes(localRT) +
            Bytes(sdfMask) + Bytes(sdfPing) + Bytes(sdfPong) + Bytes(sdfRT) + Bytes(discSamples) + Bytes(worldLight) +
            Bytes(giPing) + Bytes(giPong) + (mesh?.GpuBytes ?? 0);

        internal bool HasZoneLight => preparedInZone && directReady && materialReady;
        internal RenderTarget2D IlluminationTarget => illumination;
        internal RenderTarget2D MaterialTarget => materialRT;
        internal RenderTarget2D LocalTarget => localRT;
        internal RenderTarget2D GiTarget => giResult;
        internal bool UsesNativeMaterialTarget => true;
        internal bool UsesVhasRt => true;
        internal Vector4 LastSdfBounds => preparedSdfWindow;
        internal int AmbientStaleTiles => 0;
        internal Vector4 LastZoneClip { get; private set; }
        internal Vector4 LastLightWindow { get; private set; } = new(1f, 1f, 0f, 0f);
        internal int LastAmbientLod => 0;
        internal int LastAmbientTiles => 0;
        internal int LastAmbientVertices => 0;

        private readonly VertexPositionColorTexture[] fullscreenQuad = new VertexPositionColorTexture[4];
        private readonly WorldQuadVertex[] singleLightQuad = new WorldQuadVertex[4];
        private static long Bytes(RenderTarget2D target) => target == null || target.IsDisposed ? 0 : (long)target.Width * target.Height * 4;

        private readonly EffectParameter matrix, inputTexture, lampTexture, localTexture, materialTexture, giTexture, pointTexture;
        private readonly EffectParameter shadowDirection, shadowReach, transfer, ambient, sun, moon;
        private readonly EffectParameter lightWindow, zoneClip, zoneU, zoneV, texelSize;
        private readonly EffectParameter sdfWorldRect, sdfTexel, sdfWindowParam, sdfCross;
        private readonly EffectParameter sunParams, traceParams, jfaStepParams, giTexel;
        private readonly EffectParameter localLightPosRange, localLightColor, shaftParams;
        private readonly EffectTechnique shadowTech, capTech, matWallTech, matRoomTech, sdfWallTech;
        private readonly EffectTechnique sdfSeedTech, jfaStepTech, jfaResolveTech;
        private readonly EffectTechnique transferTech, skyTech, discTech, directSoftTech, giSeedTech, giPropagateTech;
        private readonly EffectTechnique localLightTech, resolveTech, combineTech, volumetricShaftTech;

        public SkyLightRenderer(GraphicsDevice device, byte[] shader) {
            this.device = device ?? throw new ArgumentNullException(nameof(device));
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            try {
                batch = new SpriteBatch(device);
                effect = new Effect(device, shader);
                mesh = new SkyShadowMesh(device);

                writeRedOnly = WriteChannels(ColorWriteChannels.Red);
                writeGreenOnly = WriteChannels(ColorWriteChannels.Green);
                writeBlueOnly = WriteChannels(ColorWriteChannels.Blue);
                writeAlphaOnly = WriteChannels(ColorWriteChannels.Alpha);
                additiveRgbBlend = new BlendState {
                    ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.One,
                    AlphaSourceBlend = Blend.Zero, AlphaDestinationBlend = Blend.One
                };
                screenBlend = new BlendState {
                    ColorSourceBlend = Blend.InverseDestinationColor, ColorDestinationBlend = Blend.One,
                    AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.One
                };
                scissorRasterizer = new RasterizerState { CullMode = CullMode.None, ScissorTestEnable = true };

                matrix = Required("MatrixTransform");
                inputTexture = Required("InputTexture");
                lampTexture = effect.Parameters["LampTexture"];
                localTexture = effect.Parameters["LocalTexture"];
                materialTexture = effect.Parameters["MaterialTexture"];
                giTexture = effect.Parameters["GiTexture"];
                pointTexture = effect.Parameters["PointTexture"];
                shadowDirection = Required("ShadowDirection");
                shadowReach = Required("ShadowReach");
                transfer = effect.Parameters["Transfer"];
                ambient = Required("AmbientColor");
                sun = Required("SunColor");
                moon = Required("MoonColor");
                lightWindow = Required("LightWindow");
                zoneClip = effect.Parameters["ZoneClip"];
                zoneU = effect.Parameters["ZoneU"];
                zoneV = effect.Parameters["ZoneV"];
                texelSize = effect.Parameters["LightTexel"];
                sdfWorldRect = effect.Parameters["SdfWorldRect"];
                sdfTexel = effect.Parameters["SdfTexel"];
                sdfWindowParam = effect.Parameters["SdfWindow"];
                sdfCross = Required("SdfCross");
                sunParams = effect.Parameters["SunParams"];
                transferTech = effect.Techniques["Transfer"];
                skyTech = effect.Techniques["DiffuseSky"];
                discTech = effect.Techniques["DiscResolve"];
                traceParams = effect.Parameters["TraceParams"];
                jfaStepParams = effect.Parameters["JfaStepParams"];
                giTexel = effect.Parameters["GiTexel"];
                localLightPosRange = effect.Parameters["LocalLightPosRange"];
                localLightColor = effect.Parameters["LocalLightColor"];
                shaftParams = effect.Parameters["ShaftParams"];

                shadowTech = effect.Techniques["Shadow"];
                capTech = effect.Techniques["Occluder"];
                matWallTech = effect.Techniques["MaterialWall"];
                matRoomTech = effect.Techniques["MaterialRoom"];
                sdfWallTech = effect.Techniques["SdfWall"];
                sdfSeedTech = effect.Techniques["SdfSeed"];
                jfaStepTech = effect.Techniques["JfaStep"];
                jfaResolveTech = effect.Techniques["JfaResolve"];
                directSoftTech = effect.Techniques["DirectSoft"];
                giSeedTech = effect.Techniques["GiSeed"];
                giPropagateTech = effect.Techniques["GiPropagate"];
                localLightTech = effect.Techniques["LocalLight"];
                resolveTech = effect.Techniques["Resolve"];
                combineTech = effect.Techniques["ResolveCombine"];
                volumetricShaftTech = effect.Techniques["VolumetricShaft"];
            } catch { Dispose(); throw; }
            device.DeviceReset += Reset;
        }

        private static BlendState WriteChannels(ColorWriteChannels channels) => new() {
            ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.Zero,
            AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.Zero, ColorWriteChannels = channels
        };

        private EffectParameter Required(string name) => effect.Parameters[name] ?? throw new InvalidOperationException("Sky-light shader parameter missing: " + name);
        private static Vector3 Colour(LightColor c) => new(c.R, c.G, c.B);
        private static Vector2 Source(LightColor colour, Vec2 direction) => colour.Luma > 0.002f && direction.Y > 0 ? Vector2.Normalize(new Vector2(direction.X, direction.Y)) : Vector2.Zero;

        private void Validate(float units) {
            if (effect == null) throw new ObjectDisposedException(nameof(SkyLightRenderer));
            if (!float.IsFinite(units) || units <= 0) throw new ArgumentOutOfRangeException(nameof(units));
        }

        private void SafeTargets() {
            int count = device.RenderTargetCount;
            if (count >= targetChecks.Length) throw new InvalidOperationException("Too many render targets");
            RenderTargetBinding[] targets = targetChecks[count] ??= new RenderTargetBinding[count];
            device.GetRenderTargets(targets);
            try {
                for (int i = 0; i < count; i++)
                    if (targets[i].RenderTarget is RenderTarget2D target && target.RenderTargetUsage == RenderTargetUsage.DiscardContents)
                        throw new InvalidOperationException("Prepare sky visibility before drawing into a discard render target");
            } finally { Array.Clear(targets); }
        }

        private void Target(ref RenderTarget2D target, int width, int height, SurfaceFormat format = SurfaceFormat.Color) {
            if (target != null && !target.IsDisposed && !target.IsContentLost && target.Width == width && target.Height == height && target.Format == format) return;
            target?.Dispose();
            target = new RenderTarget2D(device, width, height, false, format, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
        }

        private void UnbindAllSamplers() {
            inputTexture.SetValue((Texture2D)null);
            lampTexture?.SetValue((Texture2D)null);
            localTexture?.SetValue((Texture2D)null);
            materialTexture?.SetValue((Texture2D)null);
            giTexture?.SetValue((Texture2D)null);
            pointTexture?.SetValue((Texture2D)null);
            for (int i = 0; i < 6; i++) device.Textures[i] = null;
        }

        private void DrawFullscreenPass(int rtW, int rtH, EffectTechnique tech) {
            matrix.SetValue(Matrix.CreateOrthographicOffCenter(0, rtW, rtH, 0, 0, -1));
            fullscreenQuad[0] = new VertexPositionColorTexture(new Vector3(0, 0, 0), Color.White, new Vector2(0, 0));
            fullscreenQuad[1] = new VertexPositionColorTexture(new Vector3(rtW, 0, 0), Color.White, new Vector2(1, 0));
            fullscreenQuad[2] = new VertexPositionColorTexture(new Vector3(0, rtH, 0), Color.White, new Vector2(0, 1));
            fullscreenQuad[3] = new VertexPositionColorTexture(new Vector3(rtW, rtH, 0), Color.White, new Vector2(1, 1));
            effect.CurrentTechnique = tech;
            tech.Passes[0].Apply();
            device.DrawUserPrimitives(PrimitiveType.TriangleStrip, fullscreenQuad, 0, 2);
        }

        private Matrix BuildSdfOrtho(in Vector4 sdfWorld) =>
            Matrix.CreateOrthographicOffCenter(sdfWorld.X, sdfWorld.X + sdfWorld.Z, sdfWorld.Y, sdfWorld.Y + sdfWorld.W, 0f, -1f);

        private void BuildDistanceField(in Vector4 sdfWorld, float cellM) {
            int sw = sdfRT.Width, sh = sdfRT.Height;
            Matrix sdfProj = BuildSdfOrtho(in sdfWorld);
            sdfWorldRect?.SetValue(sdfWorld);
            sdfTexel?.SetValue(new Vector4(1f / sw, 1f / sh, cellM, SdfMaxDistMetres));

            device.DepthStencilState = DepthStencilState.None;
            device.RasterizerState = RasterizerState.CullNone;

            // 1. Rasterize conservative thin-axis walls (R) & room hulls (G) into sdfMask
            UnbindAllSamplers();
            device.SetRenderTarget(sdfMask);
            device.Clear(Color.Transparent);
            matrix.SetValue(sdfProj);

            device.BlendState = writeRedOnly;
            effect.CurrentTechnique = sdfWallTech;
            sdfWallTech.Passes[0].Apply();
            mesh.DrawWallCaps();

            device.BlendState = writeGreenOnly;
            effect.CurrentTechnique = matRoomTech;
            matRoomTech.Passes[0].Apply();
            mesh.DrawRoomHulls();

            // 2. SdfSeed: pack wall pixels' 16-bit UV into RGBA8 sdfPing
            device.SetRenderTarget(sdfPing);
            device.BlendState = BlendState.Opaque;
            pointTexture?.SetValue(sdfMask);
            DrawFullscreenPass(sw, sh, sdfSeedTech);

            // 3. JFA+1 Jump Flooding passes (pure RGBA8 PointClamp, 0 float-RT dependency!)
            RenderTarget2D readRt = sdfPing;
            RenderTarget2D writeRt = sdfPong;
            int startStep = VisualSettings.JfaStartStep;
            for (int step = startStep; step >= 1; step >>= 1) {
                UnbindAllSamplers();
                device.SetRenderTarget(writeRt);
                device.BlendState = BlendState.Opaque;
                materialTexture?.SetValue(readRt);
                jfaStepParams?.SetValue(new Vector4(step / (float)sw, step / (float)sh, 0f, 0f));
                DrawFullscreenPass(sw, sh, jfaStepTech);
                (readRt, writeRt) = (writeRt, readRt);
            }
            // Extra +1 pass (JFA+1, Rong & Tan 2006) kills Voronoi edge errors
            UnbindAllSamplers();
            device.SetRenderTarget(writeRt);
            device.BlendState = BlendState.Opaque;
            materialTexture?.SetValue(readRt);
            jfaStepParams?.SetValue(new Vector4(1f / sw, 1f / sh, 0f, 0f));
            DrawFullscreenPass(sw, sh, jfaStepTech);
            readRt = writeRt;

            // 4. JfaResolve: smooth hardware-bilinear-filterable sqrt(dist/12m) in R, room in G, solid in B
            UnbindAllSamplers();
            device.SetRenderTarget(sdfRT);
            device.BlendState = BlendState.Opaque;
            materialTexture?.SetValue(readRt);
            pointTexture?.SetValue(sdfMask);
            DrawFullscreenPass(sw, sh, jfaResolveTech);
            VisibilityBuilds++;
            // Reuse JFA scratch once distance reconstruction has finished.
            UnbindAllSamplers();
            device.SetRenderTarget(sdfPing);
            inputTexture.SetValue(sdfRT);
            traceParams.SetValue(new Vector4(0f, 0f, VisualSettings.SdfSkySteps, 0f));
            DrawFullscreenPass(sw, sh, skyTech);
            UnbindAllSamplers();
            device.SetRenderTarget(worldLight);
            inputTexture.SetValue(sdfPing);
            transfer.SetValue(Vector4.UnitX);
            DrawFullscreenPass(worldLight.Width, worldLight.Height, transferTech);
            AmbientDraws++;
        }

        private void ProjectDisc(Vector2 direction, float radius, BlendState output) {
            UnbindAllSamplers();
            device.SetRenderTarget(discSamples);
            device.Clear(direction == Vector2.Zero ? Color.Transparent : Color.White);
            device.DepthStencilState = DepthStencilState.None;
            device.RasterizerState = RasterizerState.CullNone;
            if (direction != Vector2.Zero) {
                matrix.SetValue(BuildSdfOrtho(preparedSdfWorldRect));
                // Filter the union of solids and silhouettes. Without the solid
                // pass the back edge of a wall becomes a thin secondary emitter.
                device.BlendState = BlendState.Opaque;
                effect.CurrentTechnique = capTech;
                capTech.Passes[0].Apply();
                mesh.DrawWallCaps();
                shadowReach.SetValue(mesh.Reach);
                effect.CurrentTechnique = shadowTech;
                Vector2 tangent = new(-direction.Y * radius, direction.X * radius);
                // Symmetric quadrature over the projected disc. Overlapping casters
                // clear a sample once, regardless of polygon ordering or overlap.
                DrawRay(direction - tangent * .65f, writeRedOnly);
                DrawRay(direction - tangent * .125f, writeGreenOnly);
                DrawRay(direction + tangent * .125f, writeBlueOnly);
                DrawRay(direction + tangent * .65f, writeAlphaOnly);
                DirectionalBuilds++;
            }
            device.SetRenderTarget(worldLight);
            device.BlendState = output;
            inputTexture.SetValue(discSamples);
            texelSize.SetValue(new Vector4(1f / discSamples.Width, 1f / discSamples.Height, 0f, 0f));
            DrawFullscreenPass(worldLight.Width, worldLight.Height, discTech);
        }

        private void DrawRay(Vector2 direction, BlendState channel) {
            shadowDirection.SetValue(Vector2.Normalize(direction));
            device.BlendState = channel;
            shadowTech.Passes[0].Apply();
            mesh.DrawShadowEdges();
        }

        private void BindProjection() {
            sdfWindowParam.SetValue(projection.Window);
            sdfCross.SetValue(projection.Cross);
        }

        private void PresentVisibility() {
            UnbindAllSamplers();
            device.SetRenderTarget(illumination);
            device.BlendState = BlendState.Opaque;
            device.DepthStencilState = DepthStencilState.None;
            device.RasterizerState = RasterizerState.CullNone;
            inputTexture.SetValue(worldLight);
            BindProjection();
            DrawFullscreenPass(illumination.Width, illumination.Height, directSoftTech);
        }

        private void RenderNativeMaterial(Matrix transform, float units) {
            UnbindAllSamplers();
            device.SetRenderTarget(materialRT);
            device.Clear(Color.Transparent);
            Matrix proj = Matrix.CreateScale(units, -units, 1f) * transform *
                          Matrix.CreateOrthographicOffCenter(0, materialRT.Width, materialRT.Height, 0, 0, -1);
            matrix.SetValue(proj);
            device.DepthStencilState = DepthStencilState.None;
            device.RasterizerState = RasterizerState.CullNone;

            // Exact 1:1 native LightMap resolution wall (R) & room (G) masks (ZERO camera lag, ZERO halos!)
            device.BlendState = writeRedOnly;
            effect.CurrentTechnique = matWallTech;
            matWallTech.Passes[0].Apply();
            mesh.DrawWallCaps();

            device.BlendState = writeGreenOnly;
            effect.CurrentTechnique = matRoomTech;
            matRoomTech.Passes[0].Apply();
            mesh.DrawRoomHulls();
        }

        private bool RenderLocalLights(in WeatherRect view, Matrix transform, float units, int lmW, int lmH) {
            UnbindAllSamplers();
            device.SetRenderTarget(localRT);
            device.Clear(Color.Black);
            if (localLightTech == null || localLightPosRange == null || localLightColor == null) return false;

            ReadOnlySpan<WeatherLightHalos.LocalLightDesc> lights = WeatherLightHalos.CollectLights(in view);
            if (lights.IsEmpty) return false;

            int rtW = localRT.Width, rtH = localRT.Height;
            Matrix worldToRt = Matrix.CreateScale(units, -units, 1f) * transform *
                               Matrix.CreateScale(rtW / (float)lmW, rtH / (float)lmH, 1f);
            Matrix proj = worldToRt * Matrix.CreateOrthographicOffCenter(0, rtW, rtH, 0, 0, -1);
            Rectangle prevScissor = device.ScissorRectangle;
            int maxLights = Math.Min(lights.Length, VisualSettings.MaxShadowedLocalLights);

            sdfWorldRect?.SetValue(preparedSdfWorldRect);
            sdfTexel?.SetValue(new Vector4(1f / sdfRT.Width, 1f / sdfRT.Height, preparedCellM, SdfMaxDistMetres));
            traceParams?.SetValue(new Vector4(VisualSettings.SdfDirectSteps, VisualSettings.SdfLocalSteps, VisualSettings.SdfSkySteps, 0f));

            bool anyDrawn = false;
            try {
                device.DepthStencilState = DepthStencilState.None;
                device.BlendState = additiveRgbBlend;
                device.RasterizerState = scissorRasterizer;
                matrix.SetValue(proj);
                inputTexture.SetValue(sdfRT);

                for (int i = 0; i < maxLights; i++) {
                    ref readonly var lt = ref lights[i];
                    float r = lt.Radius;
                    Vector2 c0 = Vector2.Transform(new Vector2(lt.Position.X - r, lt.Position.Y - r), worldToRt);
                    Vector2 c1 = Vector2.Transform(new Vector2(lt.Position.X + r, lt.Position.Y - r), worldToRt);
                    Vector2 c2 = Vector2.Transform(new Vector2(lt.Position.X - r, lt.Position.Y + r), worldToRt);
                    Vector2 c3 = Vector2.Transform(new Vector2(lt.Position.X + r, lt.Position.Y + r), worldToRt);
                    int sx0 = Math.Clamp((int)MathF.Floor(MathF.Min(MathF.Min(c0.X, c1.X), MathF.Min(c2.X, c3.X))) - 2, 0, rtW);
                    int sx1 = Math.Clamp((int)MathF.Ceiling(MathF.Max(MathF.Max(c0.X, c1.X), MathF.Max(c2.X, c3.X))) + 2, 0, rtW);
                    int sy0 = Math.Clamp((int)MathF.Floor(MathF.Min(MathF.Min(c0.Y, c1.Y), MathF.Min(c2.Y, c3.Y))) - 2, 0, rtH);
                    int sy1 = Math.Clamp((int)MathF.Ceiling(MathF.Max(MathF.Max(c0.Y, c1.Y), MathF.Max(c2.Y, c3.Y))) + 2, 0, rtH);
                    if (sx1 <= sx0 || sy1 <= sy0) continue;

                    device.ScissorRectangle = new Rectangle(sx0, sy0, sx1 - sx0, sy1 - sy0);
                    localLightPosRange.SetValue(new Vector4(lt.Position.X, lt.Position.Y, r, lt.SourceDisc));
                    localLightColor.SetValue(new Vector4(lt.ColorGain, lt.CoreBoost));

                    singleLightQuad[0] = new WorldQuadVertex { Position = new Vector4(lt.Position.X - r, lt.Position.Y - r, 0, 1) };
                    singleLightQuad[1] = new WorldQuadVertex { Position = new Vector4(lt.Position.X + r, lt.Position.Y - r, 0, 1) };
                    singleLightQuad[2] = new WorldQuadVertex { Position = new Vector4(lt.Position.X - r, lt.Position.Y + r, 0, 1) };
                    singleLightQuad[3] = new WorldQuadVertex { Position = new Vector4(lt.Position.X + r, lt.Position.Y + r, 0, 1) };

                    effect.CurrentTechnique = localLightTech;
                    localLightTech.Passes[0].Apply();
                    device.DrawUserPrimitives(PrimitiveType.TriangleStrip, singleLightQuad, 0, 2);
                    anyDrawn = true;
                }
            } finally {
                device.ScissorRectangle = prevScissor;
                device.RasterizerState = RasterizerState.CullNone;
                UnbindAllSamplers();
            }
            return anyDrawn;
        }

        private void RenderWbMrpGi(Vector3 ambCol, Vector3 sunCol, Vector3 moonCol) {
            int gw = giPing.Width, gh = giPing.Height;
            device.DepthStencilState = DepthStencilState.None;
            device.RasterizerState = RasterizerState.CullNone;
            device.BlendState = BlendState.Opaque;

            ambient.SetValue(ambCol);
            sun.SetValue(preparedSun == Vector2.Zero ? Vector3.Zero : sunCol);
            moon.SetValue(preparedMoon == Vector2.Zero ? Vector3.Zero : moonCol);
            sdfWorldRect?.SetValue(preparedSdfWorldRect);
            sdfTexel?.SetValue(new Vector4(1f / sdfRT.Width, 1f / sdfRT.Height, preparedCellM, SdfMaxDistMetres));
            UnbindAllSamplers();
            device.SetRenderTarget(giPing);
            inputTexture.SetValue(sdfRT);
            giTexture.SetValue(worldLight);
            DrawFullscreenPass(gw, gh, giSeedTech);

            // 2. WB-MRP multi-scale wall-blocked propagation passes (0.000% leak across 1-tile walls!)
            int[] strides = VisualSettings.EffectiveTier switch {
                VisualQualityTier.Low => GiStridesLow,
                VisualQualityTier.Medium => GiStridesMed,
                _ => GiStridesHigh
            };
            float giCellM = preparedCellM * (sdfRT.Width / (float)gw);
            RenderTarget2D readRt = giPing;
            RenderTarget2D writeRt = giPong;

            for (int i = 0; i < strides.Length; i++) {
                int st = strides[i];
                float distM = st * giCellM;
                float decay = MathF.Exp(-distM * 0.15f);
                UnbindAllSamplers();
                device.SetRenderTarget(writeRt);
                inputTexture.SetValue(sdfRT);
                giTexture?.SetValue(readRt);
                jfaStepParams?.SetValue(new Vector4(0f, 0f, st / (float)gw, st / (float)gh));
                giTexel?.SetValue(new Vector4(1f / gw, 1f / gh, distM, decay));
                DrawFullscreenPass(gw, gh, giPropagateTech);
                (readRt, writeRt) = (writeRt, readRt);
            }
            giResult = readRt;
            UnbindAllSamplers();
        }

        public void Prepare(WeatherGrid grid, Matrix transform, float units, int width, int height, in SkyLightEnvironment light) {
            Validate(units);
            if (grid == null) throw new ArgumentNullException(nameof(grid));
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));

            int sdfW = VisualSettings.SdfWidth, sdfH = (VisualSettings.SdfHeight + 1) & ~1;
            int giW = Math.Max(64, sdfW / 2), giH = Math.Max(36, sdfH / 2);
            float visScale = VisualSettings.SkyVisibilityScale;
            int visW = Math.Max(120, (int)MathF.Round(width * visScale));
            int visH = Math.Max(68, (int)MathF.Round(height * visScale));

            var next = new SkyProjection(transform, units, width, height, sdfW, sdfH, in projection);
            Vector4 sdfWorld = next.Bounds;
            float cellM = next.Pitch;
            Vector2 solar = Source(light.Sunlight, light.SunDirection);
            Vector2 lunar = Source(light.Moonlight, light.MoonDirection);
            bool geometryChanged = !ReferenceEquals(bound, grid) || revision != grid.LightGeometry.Revision;
            bool sdfDirty = geometryChanged || !sdfReady || preparedSdfW != sdfW || preparedSdfH != sdfH ||
                            preparedSdfWorldRect != sdfWorld || sdfRT == null || sdfRT.IsContentLost;
            sdfDirty |= worldLight == null || worldLight.IsContentLost;
            bool sunDirty = sdfDirty || preparedSun != solar;
            bool moonDirty = sdfDirty || preparedMoon != lunar;
            bool camDirty = preparedTransform != transform || preparedUnits != units || preparedLmW != width || preparedLmH != height;
            if (!sunDirty && !moonDirty && !camDirty && directReady && preparedVisScale == visScale &&
                illumination != null && !illumination.IsContentLost && localRT != null && !localRT.IsContentLost)
                return;
            if (camDirty || geometryChanged) materialReady = false;
            directReady = false;
            if (sdfDirty) sdfReady = false;
            SafeTargets();
            using (GraphicsPass.Capture(device, 6)) {
                if (geometryChanged) {
                    mesh.Upload(grid.LightGeometry, grid.Bounds, grid.SnowHulls);
                    GeometryUploads++;
                    bound = grid;
                    revision = grid.LightGeometry.Revision;
                    materialReady = false;
                }

                Target(ref illumination, visW, visH);
                Target(ref localRT, visW, visH);
                Target(ref sdfMask, sdfW, sdfH);
                Target(ref sdfPing, sdfW, sdfH);
                Target(ref sdfPong, sdfW, sdfH);
                Target(ref sdfRT, sdfW, sdfH);
                int samples = VisualSettings.IsLowTier ? 2 : 3;
                Target(ref discSamples, sdfW * samples, sdfH * samples);
                Target(ref worldLight, sdfW * samples, sdfH * samples);
                Target(ref giPing, giW, giH);
                Target(ref giPong, giW, giH);

                preparedSdfW = sdfW; preparedSdfH = sdfH;
                projection = next;
                preparedCellM = cellM;
                preparedTransform = transform;
                preparedUnits = units;
                preparedLmW = width; preparedLmH = height;
                preparedVisScale = visScale;
                preparedSun = solar; preparedMoon = lunar;
                LastLightWindow = new Vector4(1f, 1f, 0f, 0f);

                if (sunDirty || moonDirty) {
                    // Invalidate before writing. A failed pass must never publish a partial field.
                    sdfReady = giReady = false;
                    if (sdfDirty) BuildDistanceField(in sdfWorld, cellM);
                    if (sunDirty) ProjectDisc(solar, .039f, writeGreenOnly);
                    if (moonDirty) ProjectDisc(lunar, .048f, writeBlueOnly);
                    // Remove the solid interiors after filtering. Thickness belongs
                    // to the SDF only, so the cap shader reads XY and never extrudes.
                    UnbindAllSamplers();
                    device.SetRenderTarget(worldLight);
                    device.BlendState = BlendState.Opaque;
                    matrix.SetValue(BuildSdfOrtho(sdfWorld));
                    effect.CurrentTechnique = capTech;
                    capTech.Passes[0].Apply();
                    mesh.DrawWallCaps();
                    sdfReady = true;
                }
                PresentVisibility();
                directReady = true;
                UnbindAllSamplers();
            }
        }

        public void Composite(WeatherGrid grid, in WeatherRect view, Matrix transform, in SkyLightEnvironment light, float units) {
            Validate(units);
            if (grid == null || !grid.Bounds.Overlaps(view) || light.Ambient.Luma + light.Sunlight.Luma + light.Moonlight.Luma <= 0) return;
            int width = device.Viewport.Width, height = device.Viewport.Height;
            if (!ReferenceEquals(bound, grid) || revision != grid.LightGeometry.Revision || !sdfReady || !directReady || illumination == null || illumination.IsContentLost)
                throw new InvalidOperationException("Sky visibility must be prepared before lightmap composition");
            using (GraphicsPass.Capture(device, 6)) {
                matrix.SetValue(transform * Matrix.CreateOrthographicOffCenter(0, width, height, 0, 0, -1));
                inputTexture.SetValue(illumination);
                lightWindow.SetValue(LastLightWindow);
                ambient.SetValue(Colour(light.Ambient));
                sun.SetValue(preparedSun == Vector2.Zero ? Vector3.Zero : Colour(light.Sunlight));
                moon.SetValue(preparedMoon == Vector2.Zero ? Vector3.Zero : Colour(light.Moonlight));
                effect.CurrentTechnique = resolveTech;
                batch.Begin(SpriteSortMode.Immediate, screenBlend, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone, effect);
                try {
                    WeatherRect bounds = grid.Bounds;
                    batch.Draw(illumination, new Vector2(bounds.Left * units, -bounds.Top * units), null, Color.White, 0, Vector2.Zero,
                        new Vector2((bounds.Right - bounds.Left) * units / illumination.Width, (bounds.Top - bounds.Bottom) * units / illumination.Height), SpriteEffects.None, 0);
                } finally { batch.End(); UnbindAllSamplers(); }
            }
        }

        internal bool CompositeWithLightMap(RenderTarget2D lightMap, WeatherGrid grid, in WeatherRect view, Matrix transform, in SkyLightEnvironment light, float units) {
            Validate(units);
            if (lightMap == null || lightMap.IsDisposed || grid == null) return false;
            if (combineTech == null || lampTexture == null || zoneClip == null) return false;

            int width = lightMap.Width, height = lightMap.Height;
            bool overlapsZone = grid.Bounds.Overlaps(view);
            preparedInZone = overlapsZone;

            Vector3 ambCol = Colour(light.Ambient);
            Vector3 sunCol = Colour(light.Sunlight);
            Vector3 moonCol = Colour(light.Moonlight);

            if (overlapsZone) {
                Prepare(grid, transform, units, width, height, light);
            } else {
                sdfReady = directReady = giReady = materialReady = false;
                preparedSun = Source(light.Sunlight, light.SunDirection);
                preparedMoon = Source(light.Moonlight, light.MoonDirection);
                if (illumination == null || illumination.IsDisposed || illumination.IsContentLost) {
                    Target(ref illumination, 16, 16);
                    Target(ref materialRT, 16, 16);
                    Target(ref localRT, 16, 16);
                    Target(ref giPing, 16, 16);
                    giResult = giPing;
                    using (GraphicsPass.Capture(device)) {
                        device.SetRenderTarget(illumination); device.Clear(new Color(255, 255, 255, 0));
                        device.SetRenderTarget(materialRT); device.Clear(Color.Transparent);
                        device.SetRenderTarget(localRT); device.Clear(Color.Black);
                        device.SetRenderTarget(giPing); device.Clear(Color.Black);
                    }
                }
            }

            Target(ref resolvedLightMap, width, height, lightMap.Format);
            if (overlapsZone) {
                bool matSizeChanged = materialRT == null || materialRT.IsDisposed || materialRT.Width != width || materialRT.Height != height || materialRT.IsContentLost;
                Target(ref materialRT, width, height);
                if (matSizeChanged) materialReady = false;
            }

            Vector4 clipRect;
            if (overlapsZone) {
                WeatherRect bounds = grid.Bounds;
                Vector2 p0 = Vector2.Transform(new Vector2(bounds.Left * units, -bounds.Top * units), transform);
                Vector2 p1 = Vector2.Transform(new Vector2(bounds.Right * units, -bounds.Bottom * units), transform);
                float invW = 1f / MathF.Max(1f, width), invH = 1f / MathF.Max(1f, height);
                clipRect = new Vector4(MathF.Min(p0.X, p1.X) * invW, MathF.Min(p0.Y, p1.Y) * invH, MathF.Max(p0.X, p1.X) * invW, MathF.Max(p0.Y, p1.Y) * invH);
            } else {
                clipRect = new Vector4(-10f, -10f, -10f, -10f);
            }

            Matrix inverse = Matrix.Invert(transform);
            WeatherRect zone = grid.Bounds;
            float invZoneW = 1f / MathF.Max(.001f, (zone.Right - zone.Left) * units);
            float invZoneH = 1f / MathF.Max(.001f, (zone.Top - zone.Bottom) * units);
            Vector3 worldU = new(width * inverse.M11 * invZoneW, height * inverse.M21 * invZoneW, (inverse.M41 - zone.Left * units) * invZoneW);
            Vector3 worldV = new(-width * inverse.M12 * invZoneH, -height * inverse.M22 * invZoneH, (-inverse.M42 - zone.Bottom * units) * invZoneH);

            using (GraphicsPass.Capture(device, 6)) {
                if (overlapsZone) {
                    if (!materialReady) RenderNativeMaterial(transform, units);
                    materialReady = true;

                    // 2. Scissored SDF soft-shadowed local lights
                    hasActiveLocalLights = RenderLocalLights(in view, transform, units, width, height);

                    // Station-space GI survives camera-only updates.
                    bool colorsChanged = Vector3.DistanceSquared(preparedAmbientCol, ambCol) > 1e-6f ||
                                         Vector3.DistanceSquared(preparedSunCol, sunCol) > 1e-6f ||
                                         Vector3.DistanceSquared(preparedMoonCol, moonCol) > 1e-6f;
                    if (!giReady || colorsChanged || giResult == null || giResult.IsContentLost) {
                        RenderWbMrpGi(ambCol, sunCol, moonCol);
                        preparedAmbientCol = ambCol; preparedSunCol = sunCol; preparedMoonCol = moonCol;
                        giReady = true;
                    }
                }

                // 4. Final ResolveCombine into resolvedLightMap -> blit to Barotrauma LightMap
                UnbindAllSamplers();
                device.SetRenderTarget(resolvedLightMap);
                device.BlendState = BlendState.Opaque;
                device.DepthStencilState = DepthStencilState.None;
                device.RasterizerState = RasterizerState.CullNone;

                inputTexture.SetValue(illumination);
                lampTexture.SetValue(lightMap);
                localTexture?.SetValue(localRT);
                materialTexture?.SetValue(materialRT);
                giTexture?.SetValue(giResult ?? giPing);
                texelSize?.SetValue(new Vector4(1f / width, 1f / height, 1f / illumination.Width, 1f / illumination.Height));
                lightWindow.SetValue(LastLightWindow);
                BindProjection();
                zoneClip.SetValue(clipRect);
                zoneU?.SetValue(worldU);
                zoneV?.SetValue(new Vector4(worldV, zone.Top - zone.Bottom));
                LastZoneClip = clipRect;
                ambient.SetValue(ambCol);
                sun.SetValue(preparedSun == Vector2.Zero ? Vector3.Zero : sunCol);
                moon.SetValue(preparedMoon == Vector2.Zero ? Vector3.Zero : moonCol);

                DrawFullscreenPass(width, height, combineTech);
                UnbindAllSamplers();

                device.SetRenderTarget(lightMap);
                batch.Begin(SpriteSortMode.Immediate, BlendState.Opaque, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
                try { batch.Draw(resolvedLightMap, new Rectangle(0, 0, width, height), Color.White); } finally { batch.End(); }
                device.Textures[0] = null;
            }
            return true;
        }

        /// <summary>
        /// Draws shadow-gated additive Henyey-Greenstein frost-air volumetric light shafts inside open doorways/hatches
        /// and subtle warm Mie frost haze around live burning barrels (runs in DrawLitAtmosphere AFTER LightMap multiply).
        /// </summary>
        internal void DrawVolumetricShafts(int screenW, int screenH, in WeatherState state, double seconds) {
            if (!preparedInZone || volumetricShaftTech == null || !sdfReady || !directReady || !materialReady) return;
            if (illumination == null || illumination.IsDisposed || materialRT == null || materialRT.IsDisposed || localRT == null || localRT.IsDisposed) return;

            bool hasBeam = preparedSun != Vector2.Zero || preparedMoon != Vector2.Zero;
            if (!hasBeam && !hasActiveLocalLights) return;

            float density = Math.Clamp(0.14f + state.Snowfall * 0.60f + state.Drifting * 0.58f + state.Extinction * 16f, 0.12f, 1.0f);
            float detailMode = VisualSettings.VolumetricShaftMode >= 2 ? 1f : 0f;

            using (GraphicsPass.Capture(device, 6)) {
                device.BlendState = additiveRgbBlend;
                device.DepthStencilState = DepthStencilState.None;
                device.RasterizerState = RasterizerState.CullNone;

                inputTexture.SetValue(illumination);
                localTexture?.SetValue(localRT);
                materialTexture?.SetValue(materialRT);
                lightWindow.SetValue(LastLightWindow);
                BindProjection();
                sun.SetValue(preparedSun == Vector2.Zero ? Vector3.Zero : preparedSunCol);
                moon.SetValue(preparedMoon == Vector2.Zero ? Vector3.Zero : preparedMoonCol);
                sunParams?.SetValue(new Vector4(preparedSun.X, preparedSun.Y, 0.050f, preparedSun != Vector2.Zero ? 1f : 0f));
                shaftParams?.SetValue(new Vector4(density, (float)(seconds % 6000.0), detailMode, 1f));

                DrawFullscreenPass(screenW, screenH, volumetricShaftTech);
                UnbindAllSamplers();
            }
        }

        public void Draw(WeatherGrid grid, in WeatherRect view, Matrix transform, LightColor sky, float units) => Draw(grid, view, transform, SkyLightEnvironment.Diffuse(sky), units);
        public void Draw(WeatherGrid grid, in WeatherRect view, Matrix transform, in SkyLightEnvironment light, float units) {
            Validate(units);
            if (grid == null || !grid.Bounds.Overlaps(view) || light.Ambient.Luma + light.Sunlight.Luma + light.Moonlight.Luma <= 0) return;
            Prepare(grid, transform, units, device.Viewport.Width, device.Viewport.Height, light);
            Composite(grid, view, transform, light, units);
        }

        private void Reset(object sender, EventArgs args) { bound = null; sdfReady = directReady = materialReady = giReady = false; }

        public void Dispose() {
            device.DeviceReset -= Reset;
            batch?.Dispose(); batch = null;
            effect?.Dispose(); effect = null;
            mesh?.Dispose(); mesh = null;
            writeRedOnly?.Dispose(); writeRedOnly = null;
            writeGreenOnly?.Dispose(); writeGreenOnly = null;
            additiveRgbBlend?.Dispose(); additiveRgbBlend = null;
            screenBlend?.Dispose(); screenBlend = null;
            scissorRasterizer?.Dispose(); scissorRasterizer = null;
            materialRT?.Dispose(); materialRT = null;
            resolvedLightMap?.Dispose(); resolvedLightMap = null;
            illumination?.Dispose(); illumination = null;
            localRT?.Dispose(); localRT = null;
            sdfMask?.Dispose(); sdfMask = null;
            sdfPing?.Dispose(); sdfPing = null;
            sdfPong?.Dispose(); sdfPong = null;
            sdfRT?.Dispose(); sdfRT = null;
            discSamples?.Dispose(); discSamples = null;
            worldLight?.Dispose(); worldLight = null;
            writeBlueOnly?.Dispose(); writeBlueOnly = null;
            writeAlphaOnly?.Dispose(); writeAlphaOnly = null;
            giPing?.Dispose(); giPing = null;
            giPong?.Dispose(); giPong = null;
            giResult = null;
            bound = null;
        }
    }
}
