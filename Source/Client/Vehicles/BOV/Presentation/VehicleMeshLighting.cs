using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Barotrauma;
using Barotrauma.Lights;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Vostok.Weather;
using Vector2 = Microsoft.Xna.Framework.Vector2;
using Vector3 = Microsoft.Xna.Framework.Vector3;
using Vector4 = Microsoft.Xna.Framework.Vector4;

namespace Vostok.Vehicles;

internal static partial class VehicleMeshRenderer
{
    private const int EjectablePartKind = 6;
    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    private readonly struct DrawCommand(Part part, Matrix world, VertexBuffer buffer, int count, float spin = 0f, float fade = 1f, Vector4 rotorBlur = default, Vector4 anglesA = default, Vector4 anglesB = default)
    {
        internal readonly float Fade = fade, Spin = spin;
        internal bool Translucent => Part.Alpha * Fade < .9995f;
        internal readonly Vector4 RotorBlur = rotorBlur, RotorAnglesA = anglesA, RotorAnglesB = anglesB;
        internal readonly Part Part = part;
        internal readonly Matrix World = world;
        internal readonly VertexBuffer Buffer = buffer;
        internal readonly int Count = count;
    }

    private readonly struct LightSample(Vector3 direction, Vector3 color, Vector3 ambient, Vector3 skyAmbient, Vector3 groundBounce)
    {
        internal readonly Vector3 Direction = direction;
        internal readonly Vector3 Color = color;
        internal readonly Vector3 Ambient = ambient;
        internal readonly Vector3 SkyAmbient = skyAmbient;
        internal readonly Vector3 GroundBounce = groundBounce;
    }

    [InlineArray(4)]
    private struct Float4
    {
        private float element0;
    }

    [InlineArray(4)]
    private struct Vector4x4Slots
    {
        private Vector4 element0;
    }

    private ref struct LocalLightAccumulator
    {
        internal Vector3 DirSum;
        internal Vector3 ColorSum;
        internal Vector3 FillSum;
        internal float WeightSum;
        internal float MaxWeight;

        private Float4 topWeights;
        private Vector4x4Slots topPositions;
        private Vector4x4Slots topColors;
        private int topCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Accumulate(
            float dx,
            float dy,
            float distSq,
            float range,
            float invRange,
            float power,
            in Vector3 color,
            float sinR,
            float cosR,
            float toMesh)
        {
            float att = 1f - MathF.Sqrt(distSq) * invRange;
            float w = att * (.45f + .55f * att) * power;
            if (w <= .005f) return;

            float rx = (dx * cosR - dy * sinR) * .01f;
            float ry = (dx * sinR + dy * cosR) * .01f;
            DirSum += Vector3.Normalize(new(rx, ry, -.75f)) * w;
            ColorSum += color * w;
            FillSum += color * (w * .35f);
            WeightSum += w;
            if (w > MaxWeight) MaxWeight = w;

            int slot = topCount < 4 ? topCount++ : FindMinSlot(w);
            if (slot < 0) return;

            topWeights[slot] = w;
            float lx = (-dx * cosR + dy * sinR) * toMesh;
            float ly = (-dx * sinR - dy * cosR) * toMesh;
            float invMeshRange = 1f / MathF.Max(.5f, range * toMesh);
            topPositions[slot] = new Vector4(lx, ly, 2.4f, invMeshRange);
            topColors[slot] = new Vector4(
                color.X * color.X,
                color.Y * color.Y,
                color.Z * color.Z,
                Math.Clamp(power * 1.25f, 0f, 2.2f));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int FindMinSlot(float candidate)
        {
            int minIdx = 0;
            float minW = topWeights[0];
            for (int k = 1; k < 4; k++)
            {
                float wk = topWeights[k];
                if (wk < minW) { minW = wk; minIdx = k; }
            }
            return candidate > minW ? minIdx : -1;
        }

        internal void WriteTo(Frame frame)
        {
            frame.LocalLightCount = topCount;
            for (int k = 0; k < 4; k++)
            {
                frame.LocalLightPos[k] = k < topCount ? topPositions[k] : Vector4.Zero;
                frame.LocalLightCol[k] = k < topCount ? topColors[k] : Vector4.Zero;
            }
        }
    }

    private sealed class SpatialLightIndex
    {
        private const int GridBuckets = 256;
        private const int GridMask = GridBuckets - 1;
        private const int GridThreshold = 48;
        private const float CellSize = 512f;
        private const float InvCellSize = 1f / CellSize;
        private const float MaxGridLightRange = CellSize * 2f;

        private float[] xs = new float[64];
        private float[] ys = new float[64];
        private float[] ranges = new float[64];
        private float[] rangeSqs = new float[64];
        private float[] invRanges = new float[64];
        private float[] powers = new float[64];
        private Vector3[] colors = new Vector3[64];
        private uint[] visitStamps = new uint[64];

        private readonly int[] cellHeads = new int[GridBuckets];
        private int[] nodeLight = new int[256];
        private int[] nodeNext = new int[256];
        private int[] globalLights = new int[32];

        private int count;
        private int paddedCount;
        private int nodeCount;
        private int globalCount;
        private bool useGrid;
        private uint cachedFrame = uint.MaxValue;
        private uint queryStamp;

        internal int Count => count;

        internal void EnsureCurrent(uint clock)
        {
            if (cachedFrame == clock) return;
            cachedFrame = clock;
            count = 0;
            paddedCount = 0;
            useGrid = false;

            if (GameMain.LightManager == null) return;

            Camera cam = GameMain.GameScreen?.Cam;
            bool hasView = cam != null;
            Rectangle view = hasView ? cam.WorldView : Rectangle.Empty;

            // The engine exposes its list as IEnumerable. Iterate the concrete
            // list to avoid boxing its enumerator once on every rendered frame.
            var lights = GameMain.LightManager.Lights;
            if (lights is List<LightSource> list)
            {
                foreach (LightSource light in list) Collect(light);
            }
            else
            {
                foreach (LightSource light in lights) Collect(light);
            }

            void Collect(LightSource light)
            {
                if (!light.Enabled
                    || light.Range <= 1f
                    || light.CurrentBrightness <= 0f
                    || light.Color.A == 0)
                {
                    return;
                }

                Vector2 pos = light.WorldPosition;
                float range = light.Range;
                if (hasView && !FrameCulling.ViewportReaches(in view, pos, range + 1800f)) return;

                EnsureLightCapacity(count + 4);
                int idx = count++;
                xs[idx] = pos.X;
                ys[idx] = pos.Y;
                ranges[idx] = range;
                rangeSqs[idx] = range * range;
                invRanges[idx] = 1f / range;
                powers[idx] = light.CurrentBrightness * (light.Color.A * (1f / 255f));
                colors[idx] = light.Color.ToVector3();
            }

            if (count == 0) return;

            paddedCount = (count + 3) & ~3;
            for (int i = count; i < paddedCount; i++)
                rangeSqs[i] = -1f;

            if (count > GridThreshold)
                BuildGrid();
        }

        internal void Query(Vector2 itemPos, float sinR, float cosR, float toMesh, ref LocalLightAccumulator acc)
        {
            if (count == 0) return;
            if (useGrid) QueryGrid(itemPos, sinR, cosR, toMesh, ref acc);
            else QuerySimd(itemPos, sinR, cosR, toMesh, ref acc);
        }

        private void QuerySimd(Vector2 itemPos, float sinR, float cosR, float toMesh, ref LocalLightAccumulator acc)
        {
            float px = itemPos.X, py = itemPos.Y;

            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<float> vx = Vector128.Create(px);
                Vector128<float> vy = Vector128.Create(py);
                ref float rxRef = ref MemoryMarshal.GetArrayDataReference(xs);
                ref float ryRef = ref MemoryMarshal.GetArrayDataReference(ys);
                ref float rsqRef = ref MemoryMarshal.GetArrayDataReference(rangeSqs);

                for (int i = 0; i < paddedCount; i += 4)
                {
                    nuint offset = (nuint)i;
                    Vector128<float> dx = vx - Vector128.LoadUnsafe(ref rxRef, offset);
                    Vector128<float> dy = vy - Vector128.LoadUnsafe(ref ryRef, offset);
                    Vector128<float> distSq = dx * dx + dy * dy;
                    Vector128<float> rsq = Vector128.LoadUnsafe(ref rsqRef, offset);

                    uint mask = Vector128.ExtractMostSignificantBits(Vector128.LessThan(distSq, rsq));
                    while (mask != 0u)
                    {
                        int lane = BitOperations.TrailingZeroCount(mask);
                        mask &= mask - 1u;
                        int idx = i + lane;
                        float ldx = px - xs[idx];
                        float ldy = py - ys[idx];
                        acc.Accumulate(ldx, ldy, ldx * ldx + ldy * ldy, ranges[idx], invRanges[idx], powers[idx], in colors[idx], sinR, cosR, toMesh);
                    }
                }
                return;
            }

            for (int i = 0; i < count; i++)
                TestSingle(i, px, py, sinR, cosR, toMesh, ref acc);
        }

        private void QueryGrid(Vector2 itemPos, float sinR, float cosR, float toMesh, ref LocalLightAccumulator acc)
        {
            float px = itemPos.X, py = itemPos.Y;
            uint stamp = ++queryStamp;
            if (stamp == 0u)
            {
                Array.Clear(visitStamps, 0, count);
                stamp = ++queryStamp;
            }

            int bucket = HashCell((int)MathF.Floor(px * InvCellSize), (int)MathF.Floor(py * InvCellSize));
            for (int node = cellHeads[bucket]; node >= 0; node = nodeNext[node])
            {
                int idx = nodeLight[node];
                if (visitStamps[idx] == stamp) continue;
                visitStamps[idx] = stamp;
                TestSingle(idx, px, py, sinR, cosR, toMesh, ref acc);
            }

            for (int g = 0; g < globalCount; g++)
                TestSingle(globalLights[g], px, py, sinR, cosR, toMesh, ref acc);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void TestSingle(int idx, float px, float py, float sinR, float cosR, float toMesh, ref LocalLightAccumulator acc)
        {
            float range = ranges[idx];
            float dx = px - xs[idx];
            if (MathF.Abs(dx) >= range) return;
            float dy = py - ys[idx];
            if (MathF.Abs(dy) >= range) return;
            float distSq = dx * dx + dy * dy;
            if (distSq >= rangeSqs[idx]) return;

            acc.Accumulate(dx, dy, distSq, range, invRanges[idx], powers[idx], in colors[idx], sinR, cosR, toMesh);
        }

        private void BuildGrid()
        {
            Array.Fill(cellHeads, -1);
            nodeCount = 0;
            globalCount = 0;
            useGrid = true;

            for (int i = 0; i < count; i++)
            {
                float r = ranges[i];
                if (r > MaxGridLightRange)
                {
                    if (globalCount == globalLights.Length) Array.Resize(ref globalLights, globalLights.Length * 2);
                    globalLights[globalCount++] = i;
                    continue;
                }

                float lx = xs[i], ly = ys[i];
                int cx0 = (int)MathF.Floor((lx - r) * InvCellSize);
                int cx1 = (int)MathF.Floor((lx + r) * InvCellSize);
                int cy0 = (int)MathF.Floor((ly - r) * InvCellSize);
                int cy1 = (int)MathF.Floor((ly + r) * InvCellSize);

                for (int cy = cy0; cy <= cy1; cy++)
                {
                    for (int cx = cx0; cx <= cx1; cx++)
                    {
                        if (nodeCount == nodeLight.Length)
                        {
                            int nextSize = nodeLight.Length * 2;
                            Array.Resize(ref nodeLight, nextSize);
                            Array.Resize(ref nodeNext, nextSize);
                        }

                        int bucket = HashCell(cx, cy);
                        int node = nodeCount++;
                        nodeLight[node] = i;
                        nodeNext[node] = cellHeads[bucket];
                        cellHeads[bucket] = node;
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int HashCell(int cx, int cy) => ((cx * 73856093) ^ (cy * 19349663)) & GridMask;

        private void EnsureLightCapacity(int required)
        {
            if (required <= xs.Length) return;
            int next = xs.Length * 2;
            while (next < required) next *= 2;
            Array.Resize(ref xs, next);
            Array.Resize(ref ys, next);
            Array.Resize(ref ranges, next);
            Array.Resize(ref rangeSqs, next);
            Array.Resize(ref invRanges, next);
            Array.Resize(ref powers, next);
            Array.Resize(ref colors, next);
            Array.Resize(ref visitStamps, next);
        }
    }

    private ref struct DepthPassScope
    {
        private readonly GraphicsDevice graphics;
        private VertexBuffer lastBuffer;
        private Texture2D lastAlbedo;
        private Matrix lastWorld;
        private bool hasWorld, hasFlags, hasWheelSnow, hasBodySnow, hasMelt, hasBelt, lastBelt;
        private float lastMelt;
        private int lastSnowWheel, lastDamageCount;

        internal DepthPassScope(GraphicsDevice graphics, Frame frame, DepthStencilState depthState, out bool hasSnow, out bool hasBody)
        {
            this.graphics = graphics;
            lastBuffer = null;
            lastAlbedo = null;
            lastWorld = default;
            hasWorld = hasFlags = hasWheelSnow = hasBodySnow = hasMelt = hasBelt = lastBelt = false;
            lastMelt = -1f;
            lastSnowWheel = -1;
            lastDamageCount = -1;

            graphics.BlendState = BlendState.Opaque;
            graphics.DepthStencilState = depthState;
            graphics.RasterizerState = RasterizerState.CullNone;
            surface.Effect.CurrentTechnique = surface.DepthTechnique;

            hasSnow = frame.Snow != null;
            hasBody = frame.BodySnow.X > .01f;
            if (hasSnow) surface.WheelSnowField?.SetValue(frame.Snow.EnsureTexture(graphics));
            surface.BodySnow?.SetValue(frame.BodySnow);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void BindWorld(in Matrix world, in Matrix viewProj)
        {
            if (hasWorld && world == lastWorld) return;
            hasWorld = true;
            lastWorld = world;
            surface.World.SetValue(lastWorld);
            Matrix.Multiply(ref lastWorld, ref Unsafe.AsRef(in viewProj), out Matrix wvp);
            surface.WorldViewProjection.SetValue(wvp);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void BindSnow(Frame frame, Part part, bool hasSnow, bool hasBody)
        {
            bool wheel = part.Kind == WheelKind;
            bool wheelSnow = wheel && hasSnow && (uint)part.Wheel < WheeledSnow.Axles;
            bool bodySnow = hasBody && !wheel && part.Kind != TrackBeltKind;

            if (!hasFlags || wheelSnow != hasWheelSnow) { hasWheelSnow = wheelSnow; surface.WheelSnowEnabled.SetValue(wheelSnow ? 1f : 0f); }
            if (!hasFlags || bodySnow != hasBodySnow) { hasBodySnow = bodySnow; surface.BodySnowEnabled?.SetValue(bodySnow ? 1f : 0f); }
            hasFlags = true;

            if (bodySnow)
            {
                float partMelt = part.Kind is EngineKind or ExhaustKind ? frame.EngineMelt
                    : part.Kind is GunBarrelKind or GunMantletKind ? frame.BarrelMelt
                    : frame.EngineMelt * .22f;
                if (!hasMelt || partMelt != lastMelt)
                {
                    hasMelt = true;
                    lastMelt = partMelt;
                    surface.BodySnow?.SetValue(new Vector4(frame.BodySnow.X, frame.BodySnow.Y, Math.Clamp(partMelt + frame.BodySnow.Z, 0f, 1f), frame.BodySnow.W));
                }
            }

            if (wheelSnow)
            {
                if (lastSnowWheel != part.Wheel)
                {
                    lastSnowWheel = part.Wheel;
                    surface.WheelSnowRow?.SetValue(part.Wheel * (1f / 3f));
                    surface.WheelSnowBins?.SetValue(frame.Snow.Bins(part.Wheel));
                    surface.WheelSnowProfile?.SetValue(frame.Snow.Profile(part.Wheel));
                }
                surface.WheelPivot.SetValue(new Vector2(part.Pivot.X, part.Pivot.Y));
                surface.WheelRadius.SetValue(part.WheelRadius);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void BindGeometry(Frame frame, Part part, VertexBuffer buffer)
        {
            if (!ReferenceEquals(lastAlbedo, part.Texture))
            {
                lastAlbedo = part.Texture;
                surface.Albedo.SetValue(lastAlbedo);
            }

            if (!ReferenceEquals(lastBuffer, buffer))
            {
                lastBuffer = buffer;
                graphics.SetVertexBuffer(lastBuffer);
            }

            if (part.Kind == TrackBeltKind && frame.TrackPoses.TryGetValue(part, out Vector4[] poses))
            {
                if (!hasBelt || !lastBelt) { surface.BeltEnabled.SetValue(1f); hasBelt = true; lastBelt = true; }
                surface.BeltZ.SetValue(part.Pivot.Z);
                surface.BeltPoses.SetValue(poses);
            }
            else if (!hasBelt || lastBelt)
            {
                surface.BeltEnabled.SetValue(0f);
                hasBelt = true;
                lastBelt = false;
            }

            int holeCount = frame.HoleCounts.TryGetValue(part, out int count) ? count : 0;
            if (holeCount != lastDamageCount)
            {
                lastDamageCount = holeCount;
                surface.DamageCount.SetValue(holeCount);
            }
            if (holeCount > 0 && frame.DamageHoles.TryGetValue(part, out Vector4[] holes))
                surface.DamageHoles.SetValue(holes);
        }

        public void Dispose()
        {
            if (graphics == null || graphics.IsDisposed) return;
            if (lastBuffer != null) graphics.SetVertexBuffer(null);
            graphics.Textures[0] = null;
            graphics.Textures[1] = null;
            graphics.Textures[2] = null;
        }
    }

    private readonly struct PartFilterContext
    {
        internal readonly VostokVehicleComponent Tracked;
        internal readonly VostokVehicleTurretWreckComponent TurretWreck;
        internal readonly VostokVehicleVisualComponent Visual;
        internal readonly VehicleGeometry Geometry;
        internal readonly Rotorcraft.RotorcraftRuntime Aircraft;
        internal readonly Matrix Orientation;
        internal readonly RotorVisualMotion MainRotor, TailRotor;
        internal readonly Vector3 TrackLo, TrackHi;
        internal readonly uint LostSections;
        internal readonly int Section;
        internal readonly bool IsSectionWreck, IsTurretWreck, TurretDetached, UpperLost, LowerLost;

        internal PartFilterContext(Item item, VostokVehicleComponent tracked, Frame frame)
        {
            Tracked = tracked;
            VehicleWreckComponent wreck = tracked == null ? item.GetComponent<VehicleWreckComponent>() : null;
            TurretWreck = wreck as VostokVehicleTurretWreckComponent;
            var detachedSection = wreck as VostokVehicleSectionWreckComponent;

            IsSectionWreck = detachedSection != null;
            Section = detachedSection?.SectionIndex ?? -1;
            IsTurretWreck = TurretWreck != null;
            TurretDetached = tracked?.TurretDetached == true;
            Aircraft = tracked?.Rotor;
            LostSections = Aircraft?.LostSections ?? 0u;

            if (Aircraft != null)
            {
                VehicleModuleState modules = ResolveModules(item, tracked);
                UpperLost = modules.Health(VehicleModuleId.UpperRotor) <= 0f;
                LowerLost = modules.Health(VehicleModuleId.LowerRotor) <= 0f;
            }
            else
            {
                UpperLost = false;
                LowerLost = false;
            }

            Visual = frame.Visual is { Removed: false } ? frame.Visual : frame.Visual = item.GetComponent<VostokVehicleVisualComponent>();
            Geometry = frame.Geometry ??= VehicleGeometry.For(item);

            float units = Geometry.NominalScale * .01f;
            TrackLo = new Vector3(Geometry.FrontExtent * units, -1f, -Geometry.WidthMetres * .6f);
            TrackHi = new Vector3(Geometry.RearExtent * units, Geometry.HullHeight * units, Geometry.WidthMetres * .6f);

            Matrix orient = detachedSection != null ? detachedSection.Orientation : Orientation(item, tracked, TurretWreck);
            if (TurretWreck != null)
            {
                Vector2 centre = Geometry.WreckCenter * units;
                Vector3 offset = Vector3.Transform(new Vector3(centre, 0f), Matrix.CreateRotationY(TurretWreck.ModelYaw));
                orient *= Matrix.CreateTranslation(-offset);
            }
            Orientation = orient;

            float interp = (float)((Timing.Alpha - 1) * Timing.Step);
            MainRotor = Aircraft == null ? default : new RotorVisualMotion(Aircraft, 0, interp);
            TailRotor = Aircraft == null ? default : new RotorVisualMotion(Aircraft, 1, interp);
        }
    }

    private static readonly Vector3 DefaultLightDirection = Vector3.Normalize(new(.35f, -.75f, -.55f));
    private static readonly Vector3 DefaultAmbient = new(.34f, .37f, .41f);
    private static readonly Vector3 DefaultSkyAmbient = new(.40f, .50f, .64f);
    private static readonly Vector3 DefaultGroundBounce = new(.36f, .40f, .46f);
    private static readonly Vector3 DefaultLightColor = new(.66f, .64f, .62f);

    private static readonly SpatialLightIndex lightIndex = new();
    private static SurfaceBindings surface;
    private static GraphicsDevice surfaceDevice;
    private static EffectPass[] depthPasses;

    private static bool BladesLost(Item item, VostokVehicleComponent tracked, int rotor) =>
        ResolveModules(item, tracked).Health(rotor == 0 ? VehicleModuleId.UpperRotor : VehicleModuleId.LowerRotor) <= 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static VehicleModuleState ResolveModules(Item item, VostokVehicleComponent tracked) =>
        GameMain.NetworkMember != null && VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote) ? remote : tracked.Modules;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpandBounds(Vector3 lo, Vector3 hi, in Matrix m, ref Vector3 min, ref Vector3 max)
    {
        Vector3 c = (lo + hi) * .5f, e = (hi - lo) * .5f, tc = Vector3.Transform(c, m);
        float ex = e.X * MathF.Abs(m.M11) + e.Y * MathF.Abs(m.M21) + e.Z * MathF.Abs(m.M31);
        float ey = e.X * MathF.Abs(m.M12) + e.Y * MathF.Abs(m.M22) + e.Z * MathF.Abs(m.M32);
        float ez = e.X * MathF.Abs(m.M13) + e.Y * MathF.Abs(m.M23) + e.Z * MathF.Abs(m.M33);
        min = Vector3.Min(min, new(tc.X - ex, tc.Y - ey, tc.Z - ez));
        max = Vector3.Max(max, new(tc.X + ex, tc.Y + ey, tc.Z + ez));
    }

    private static bool SurfaceReady(GraphicsDevice graphics) =>
        surface != null
            && ReferenceEquals(surfaceDevice, graphics)
            && surface.Effect is { IsDisposed: false }
            && pictureAlphaEffect is { IsDisposed: false };

    private static void EnsureSurface(GraphicsDevice graphics, string root)
    {
        if (SurfaceReady(graphics)) return;

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(Path.Combine(root, "Shaders")))
            root = ModAssets.Resolve("Content/Vehicles");

        surface = new SurfaceBindings(VehicleGpuEffect.Load(graphics, root, "vehicle_surface"));
        surfaceDevice = graphics;
        depthPasses = CachePasses(surface.DepthTechnique);
        pictureAlphaEffect = VehicleGpuEffect.Load(graphics, root, "vehicle_picture_alpha");
        pictureAlphaInput = pictureAlphaEffect.Parameters["Picture"];
    }

    private static EffectPass[] CachePasses(EffectTechnique tech)
    {
        if (tech == null) return Array.Empty<EffectPass>();
        EffectPass[] arr = new EffectPass[tech.Passes.Count];
        for (int i = 0; i < arr.Length; i++) arr[i] = tech.Passes[i];
        return arr;
    }

    private static void EnsureLightCache() => lightIndex.EnsureCurrent(frameClock);

    private static ulong PrepareSurface(GraphicsDevice graphics, Model model, Item item, VostokVehicleComponent tracked, Frame frame, int width, int height, out bool translucent)
    {
        // ContentPackage.Dir allocates a fresh directory name on every access.
        if (!SurfaceReady(graphics))
            EnsureSurface(graphics, VehicleModelCatalog.PackageRoot(item.Prefab.ContentPackage.Dir));

        PartFilterContext ctx = new(item, tracked, frame);
        BuildDrawCommands(in ctx, CollectionsMarshal.AsSpan(model.Parts), item, frame, out Vector3 minimum, out Vector3 maximum);

        SelectLight(item, frame);
        UpdateSurfaceCondition(item, tracked, in ctx, frame);

        int quality = VehicleClientSettings.ShadowQuality;
        UpdateShadowMap(graphics, item, in ctx, frame, quality, minimum, maximum, width, height);
        return Signature(frame, quality, out translucent);
    }

    private static bool BuildDrawCommands(in PartFilterContext ctx, ReadOnlySpan<Part> parts, Item item, Frame frame, out Vector3 minimum, out Vector3 maximum)
    {
        List<DrawCommand> commands = frame.Commands;
        int previousCount = commands.Count, at = 0;
        Array.Clear(frame.TyrePicture);
        minimum = new Vector3(float.MaxValue);
        maximum = new Vector3(float.MinValue);

        for (int p = 0; p < parts.Length; p++)
        {
            Part part = parts[p];
            int count = part.Count;
            if (count == 0) continue;

            bool turret = TurretPart(part, ctx.Geometry);
            if (!IsPartVisible(in ctx, part, frame, turret)) continue;

            VertexBuffer buffer = part.Buffer;
            if (part.Kind == TrackBeltKind)
            {
                if (!frame.TrackBuffers.TryGetValue(part, out VertexBuffer tracks)
                    || !frame.TrackVertices.TryGetValue(part, out var trackVerts))
                {
                    continue;
                }
                buffer = tracks;
                count = trackVerts.Length;
            }

            if (MeshArticulation.IsRotor(part.Kind) && ctx.Aircraft != null)
            {
                if (!EmitRotorCommand(in ctx, part, buffer, count, commands, ref at, previousCount, out Matrix rotorPose))
                    continue;
                AccumulatePartBounds(in ctx, part, in rotorPose, frame, ref minimum, ref maximum);
                continue;
            }

            Matrix pose = PartPose(part, item, ctx.Tracked, ctx.TurretWreck, ctx.Visual, ctx.Geometry, turret, frame.AddOnDamaged, in ctx.Orientation);
            float spin = part.Kind == WheelKind && ctx.Visual != null ? ctx.Visual.MeshMotion.WheelAngleAt(part.Wheel, part.Pivot.Z > 0f) : 0f;
            PushCommand(commands, ref at, previousCount, new DrawCommand(part, pose, buffer, count, spin));

            if (part.Alpha >= .9995f)
                AccumulatePartBounds(in ctx, part, in pose, frame, ref minimum, ref maximum);
        }

        if (at < previousCount) commands.RemoveRange(at, previousCount - at);
        return at > 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsPartVisible(in PartFilterContext ctx, Part part, Frame frame, bool turret)
    {
        if (ctx.TurretDetached && turret || ctx.IsTurretWreck && !turret) return false;
        if (ctx.IsSectionWreck
            ? part.Section != ctx.Section
            : part.Section >= 0 && (uint)part.Section < 32u && ((ctx.LostSections >> part.Section) & 1u) != 0u)
        {
            return false;
        }
        if (MeshArticulation.IsAddOn(part.Kind) && (uint)part.Wheel < 64u && ((frame.AddOnLost >> part.Wheel) & 1UL) != 0UL)
            return false;

        if (ctx.Aircraft != null)
        {
            if (ctx.Aircraft.Ejected && part.Kind == EjectablePartKind) return false;
            if (part.Kind is MeshArticulation.RotorBlade or MeshArticulation.RotorDisc && (part.Wheel == 0 ? ctx.UpperLost : ctx.LowerLost))
                return false;
            if (part.Blade >= 0 && (uint)part.Blade < 32u && ((ctx.Aircraft.Blades(part.Wheel) >> part.Blade) & 1) == 0)
                return false;
            if (part.Kind == MeshArticulation.StoreRound)
            {
                int station = Rotorcraft.AircraftStoreGeometry.Station(part.Wheel);
                if ((uint)station < (uint)ctx.Aircraft.Stores.Rounds.Length
                    && Rotorcraft.AircraftStoreGeometry.RoundOf(part.Wheel) >= ctx.Aircraft.Stores.Rounds[station])
                {
                    return false;
                }
            }
        }

        if (part.Kind == MeshArticulation.LauncherRound
            && ctx.Tracked != null
            && (uint)part.Wheel < 8u
            && ((ctx.Tracked.Tactical.Launcher.Ready >> part.Wheel) & 1) == 0)
        {
            return false;
        }

        return true;
    }

    private static bool EmitRotorCommand(
        in PartFilterContext ctx,
        Part part,
        VertexBuffer buffer,
        int count,
        List<DrawCommand> commands,
        ref int at,
        int previousCount,
        out Matrix pose)
    {
        RotorVisualMotion motion = part.Wheel == 0 ? ctx.MainRotor : ctx.TailRotor;
        if (part.Kind == MeshArticulation.RotorDisc)
        {
            pose = default;
            if (motion.Blur <= .006f) return false;
            motion.Exposure(ctx.Aircraft, part.Wheel, out Vector4 blur, out Vector4 anglesA, out Vector4 anglesB);
            PushCommand(commands, ref at, previousCount, new DrawCommand(part, RotorPose(part, ctx.Aircraft, ctx.Orientation, 0f), buffer, count, 0f, .99f, blur, anglesA, anglesB));
            return false;
        }

        float rawBlade = part.Kind == MeshArticulation.RotorBlade ? MathF.Max(0f, 1f - motion.Blur * 1.45f) : 1f;
        float fade = part.Kind == MeshArticulation.RotorBlade ? rawBlade * rawBlade : 1f;
        if (fade <= .01f)
        {
            pose = default;
            return false;
        }

        pose = RotorPose(part, ctx.Aircraft, ctx.Orientation, motion.Phase);
        PushCommand(commands, ref at, previousCount, new DrawCommand(part, pose, buffer, count, 0f, fade));
        return part.Alpha * fade >= .9995f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PushCommand(List<DrawCommand> commands, ref int at, int previousCount, in DrawCommand cmd)
    {
        if (at >= previousCount) commands.Add(cmd);
        else commands[at] = cmd;
        at++;
    }

    private static void AccumulatePartBounds(in PartFilterContext ctx, Part part, in Matrix pose, Frame frame, ref Vector3 minimum, ref Vector3 maximum)
    {
        if (part.Kind == WheelKind)
        {
            Vector3 wc = Vector3.Transform(part.Pivot, pose);
            if (ctx.Tracked?.Spec.Wheeled != null && (uint)part.Wheel < (uint)frame.TyrePicture.Length)
            {
                float r = part.WheelRadius * MathF.Sqrt(pose.M12 * pose.M12 + pose.M22 * pose.M22);
                Vector4 old = frame.TyrePicture[part.Wheel];
                if (r > old.W + .01f || r >= old.W - .01f && wc.Z >= old.Z)
                    frame.TyrePicture[part.Wheel] = new Vector4(wc, r);
            }
            float zr = MathF.Max(MathF.Abs(part.Min.Z - part.Pivot.Z), MathF.Abs(part.Max.Z - part.Pivot.Z));
            Vector3 b = new(MathF.Sqrt(part.WheelRadius * part.WheelRadius + zr * zr));
            minimum = Vector3.Min(minimum, wc - b);
            maximum = Vector3.Max(maximum, wc + b);
        }
        else if (part.Kind == TrackBeltKind)
        {
            ExpandBounds(ctx.TrackLo, ctx.TrackHi, in pose, ref minimum, ref maximum);
        }
        else
        {
            ExpandBounds(part.Min, part.Max, in pose, ref minimum, ref maximum);
        }
    }

    private static void UpdateSurfaceCondition(Item item, VostokVehicleComponent tracked, in PartFilterContext ctx, Frame frame)
    {
        if (tracked != null)
        {
            if (GameMain.NetworkMember == null) frame.Charred = tracked.SootLevel;
            else if (VehiclePresentationChannel.TryGet(item.ID, out VehiclePresentationState presentation)) frame.Charred = presentation.Soot;
        }
        if (frame.Wrecked) frame.Charred = Math.Max(frame.Charred, 192);

        Temperatures(item, tracked, out float engineTemp, out float barrelTemp);
        frame.EngineTemperature = engineTemp; frame.BarrelTemperature = barrelTemp;
        frame.EngineMelt = Math.Clamp((engineTemp - 28f) / 65f, 0f, 1f);
        frame.BarrelMelt = Math.Clamp((barrelTemp - 25f) / 80f, 0f, 1f);
        frame.Snow = ctx.Visual?.WheelSnow;
        frame.BodySnow = ctx.Visual?.BodySnow ?? default;

        if (ctx.Aircraft != null)
        {
            frame.VehicleIcing = Math.Clamp(ctx.Aircraft.RotorIcing, 0f, 1f);
        }
        else if (ctx.Geometry.Name == "c4310")
        {
            frame.VehicleIcing = ctx.Visual?.TruckRime ?? 0f;
        }
        else if (WeatherService.Active)
        {
            WeatherState ws = WeatherService.Current;
            float cold = Math.Clamp((-ws.Temperature - 1f) * .08f, 0f, 1f);
            float frost = cold * Math.Clamp(ws.Humidity * .45f + ws.Snowfall * .75f + frame.BodySnow.X * .55f, 0f, 1f);
            frame.VehicleIcing = Math.Clamp(frost * (1f - frame.EngineMelt * .65f), 0f, .85f);
        }
        else
        {
            frame.VehicleIcing = 0f;
        }
    }

    private static void UpdateShadowMap(
        GraphicsDevice graphics,
        Item item,
        in PartFilterContext ctx,
        Frame frame,
        int quality,
        Vector3 minimum,
        Vector3 maximum,
        int width, int height)
    {
        if (quality == 0 || minimum.X > maximum.X || width <= 0 || height <= 0)
        {
            ShadowPool.Return(ref frame.Shadow, resourceDevice);
            frame.ShadowResolution = 0;
            frame.ShadowSignature = 0;
            frame.FootprintValid = false;
            return;
        }

        ulong shadowShape = CoarseShadowShape(frame, quality, item.ID == VehicleOptics.LocalVehicleId);
        ComputeFootprintBounds(ctx.Geometry, frame, minimum, maximum);

        int resolution = PictureResolution.ShadowExtent(width, height, quality, frame.ShadowResolution);
        if (frame.ShadowSignature == shadowShape
            && frame.ShadowResolution == resolution
            && frame.Shadow is { IsDisposed: false, IsContentLost: false })
        {
            return;
        }

        if (frame.Shadow is not { IsDisposed: false } || frame.ShadowResolution != resolution)
        {
            RenderTarget2D replacement = ShadowPool.Rent(graphics, resolution);
            ShadowPool.Return(ref frame.Shadow, resourceDevice);
            frame.Shadow = replacement;
            frame.ShadowResolution = resolution;
        }

        frame.LightProjection = BuildShadowProjection(frame.LightDirection, minimum, maximum, resolution);

        graphics.Textures[0] = null;
        graphics.Textures[1] = null;
        graphics.Textures[2] = null;
        graphics.SetRenderTarget(frame.Shadow);
        graphics.Clear(ClearOptions.Target | ClearOptions.DepthBuffer, Color.White, 1f, 0);
        RenderDepthPass(graphics, frame, in frame.LightProjection, DepthStencilState.Default);
        frame.ShadowSignature = shadowShape;
    }

    private static Matrix BuildShadowProjection(Vector3 lightDirection, Vector3 minimum, Vector3 maximum, int resolution)
    {
        Vector3 center = (minimum + maximum) * .5f;
        float radius = MathF.Max(.5f, (maximum - minimum).Length() * .5f + .15f);
        Vector3 up = MathF.Abs(lightDirection.Y) > .95f ? Vector3.UnitZ : Vector3.Up;
        Matrix lightView = Matrix.CreateLookAt(center - lightDirection * (radius * 2f + 1f), center, up);

        Vector3 lightMin = new(float.MaxValue), lightMax = new(float.MinValue);
        ExpandBounds(minimum, maximum, in lightView, ref lightMin, ref lightMax);

        float extentX = MathF.Max(.25f, MathF.Ceiling((lightMax.X - lightMin.X + .24f) * 4f) * .25f);
        float extentY = MathF.Max(.25f, MathF.Ceiling((lightMax.Y - lightMin.Y + .24f) * 4f) * .25f);
        float invRes = 1f / Math.Max(1, resolution);
        float texelX = extentX * invRes, texelY = extentY * invRes;
        float cx = MathF.Round((lightMin.X + lightMax.X) * .5f / texelX) * texelX;
        float cy = MathF.Round((lightMin.Y + lightMax.Y) * .5f / texelY) * texelY;

        return lightView * Matrix.CreateOrthographicOffCenter(
            cx - extentX * .5f, cx + extentX * .5f,
            cy - extentY * .5f, cy + extentY * .5f,
            MathF.Max(.01f, -lightMax.Z - .1f), -lightMin.Z + .1f);
    }

    private static ulong CoarseShadowShape(Frame frame, int shadowQuality, bool isLocal)
    {
        float rotQ = isLocal ? 32f : 16f, posQ = isLocal ? 40f : 20f, lightQ = isLocal ? 28f : 14f;
        ulong h = FnvOffsetBasis;
        h = Mix(h, (ulong)shadowQuality);
        h = Mix(h, frame.AddOnLost);
        h = Mix(h, ((ulong)frame.DecalRevision << 32) | frame.ModuleRevision);
        h = Mix(h, Pack3(frame.LightDirection.X, frame.LightDirection.Y, frame.LightDirection.Z, lightQ));
        h = Mix(h, ((ulong)((uint)(int)MathF.Round(frame.TrackThrown[0] * 10f) & 0xFFFFu) << 16)
            | ((uint)(int)MathF.Round(frame.TrackThrown[1] * 10f) & 0xFFFFu));
        h = Mix(h, ((ulong)(uint)Math.Clamp((int)MathF.Round(frame.BodySnow.X * 12f), 0, 12) << 24)
            | ((ulong)(uint)Math.Clamp((int)MathF.Round((frame.BodySnow.Y + 1f) * 8f), 0, 16) << 16)
            | ((ulong)(uint)Math.Clamp((int)MathF.Round(frame.BodySnow.Z * 8f), 0, 8) << 8)
            | (uint)Math.Clamp((int)MathF.Round(MathF.Max(frame.EngineMelt, frame.BarrelMelt) * 8f), 0, 8));

        if (frame.Geometry?.Name == "c4310") h = Mix(h, (uint)Math.Clamp((int)MathF.Round(frame.BodySnow.W * 12f), 0, 12));

        if (frame.Snow != null)
        {
            uint snowMask = 0u;
            for (int a = 0; a < WheeledSnow.Axles; a++)
            {
                Vector4 prof = frame.Snow.Profile(a);
                snowMask = (snowMask << 10)
                    | ((uint)Math.Clamp((int)MathF.Round(prof.Y * 15f), 0, 15) << 5)
                    | (uint)Math.Clamp((int)MathF.Round((prof.X + 1f) * 7f), 0, 15);
            }
            h = Mix(h, snowMask);
        }

        ReadOnlySpan<DrawCommand> commands = CollectionsMarshal.AsSpan(frame.Commands);
        for (int i = 0; i < commands.Length; i++)
        {
            ref readonly DrawCommand cmd = ref commands[i];
            if (cmd.Part.Alpha * cmd.Fade < .9995f) continue;
            ref readonly Matrix m = ref cmd.World;
            h = Mix(h, (ulong)(uint)cmd.Part.GetHashCode());
            h = Mix(h, Pack3(m.M11, m.M12, m.M13, rotQ));
            h = Mix(h, Pack3(m.M21, m.M22, m.M23, rotQ));
            h = Mix(h, Pack3(m.M41, m.M42, m.M43, posQ));
        }

        return h == 0 ? 1UL : h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Pack3(float x, float y, float z, float scale) =>
        ((ulong)((uint)(int)MathF.Round(x * scale) & 0xFFFFFu) << 40)
        | ((ulong)((uint)(int)MathF.Round(y * scale) & 0xFFFFFu) << 20)
        | ((uint)(int)MathF.Round(z * scale) & 0xFFFFFu);

    private static void ComputeFootprintBounds(VehicleGeometry geometry, Frame frame, Vector3 minimum, Vector3 maximum)
    {
        frame.FootprintValid = false;
        Vector3 light = frame.LightDirection;
        if (!(light.Y < -.2f)) return;

        float ground = geometry.SweepLower * (geometry.NominalScale * .01f);
        float invY = 1f / light.Y;
        float a = Math.Clamp(light.X * invY, -2.5f, 2.5f);
        float b = Math.Clamp(light.Z * invY, -2.5f, 2.5f);
        Matrix project = new(1f, 0f, 0f, 0f, -a, 0f, -b, 0f, 0f, 0f, 1f, 0f, a * ground, ground, b * ground, 1f);
        Vector3 low = new(float.MaxValue), high = new(float.MinValue);
        ExpandBounds(minimum, maximum, in project, ref low, ref high);

        const float margin = .12f;
        float x0 = low.X - margin, x1 = high.X + margin, z0 = low.Z - margin, z1 = high.Z + margin;
        float spanX = x1 - x0, spanZ = z1 - z0;
        if (!(spanX > .1f) || !(spanZ > .1f) || spanX > 60f || spanZ > 30f) return;

        frame.FootprintBounds = new(x0, z0, x1, z1);
        frame.FootprintValid = true;
    }

    private static void RenderDepthPass(GraphicsDevice graphics, Frame frame, in Matrix viewProj, DepthStencilState depthState)
    {
        EffectPass[] passes = depthPasses ??= CachePasses(surface.DepthTechnique);
        ReadOnlySpan<DrawCommand> commands = CollectionsMarshal.AsSpan(frame.Commands);

        using var scope = new DepthPassScope(graphics, frame, depthState, out bool hasSnow, out bool hasBodySnow);

        for (int i = 0; i < commands.Length; i++)
        {
            ref readonly DrawCommand cmd = ref commands[i];
            if (cmd.Part.Alpha * cmd.Fade < .9995f || cmd.Buffer == null) continue;

            scope.BindWorld(in cmd.World, in viewProj);
            scope.BindSnow(frame, cmd.Part, hasSnow, hasBodySnow);
            scope.BindGeometry(frame, cmd.Part, cmd.Buffer);

            for (int ep = 0; ep < passes.Length; ep++)
            {
                passes[ep].Apply();
                DrawGeometry(graphics, in cmd);
            }
        }
    }

    private static ulong Signature(Frame frame, int shadowQuality, out bool translucent)
    {
        translucent = false;
        ulong wheels = 0;
        var fingerprint = new SurfaceFingerprint();
        ReadOnlySpan<DrawCommand> commands = CollectionsMarshal.AsSpan(frame.Commands);
        Span<Vector4> shutter = stackalloc Vector4[3];

        for (int i = 0; i < commands.Length; i++)
        {
            ref readonly DrawCommand cmd = ref commands[i];
            ReadOnlySpan<Vector4> poses = cmd.Part.Kind == TrackBeltKind && frame.TrackPoses.TryGetValue(cmd.Part, out Vector4[] values)
                ? values
                : ReadOnlySpan<Vector4>.Empty;
            translucent |= cmd.Translucent;
            if (cmd.Part.Kind == WheelKind) wheels = Mix(wheels, BitConverter.SingleToUInt32Bits(cmd.Spin));
            fingerprint.Add((ulong)cmd.Part.GetHashCode(), in cmd.World, cmd.Fade, !cmd.Translucent, poses);
            if (cmd.RotorBlur.W > .005f)
            {
                shutter[0] = cmd.RotorBlur;
                shutter[1] = cmd.RotorAnglesA;
                shutter[2] = cmd.RotorAnglesB;
                fingerprint.Add((ulong)cmd.Part.GetHashCode() ^ 0x524F544FUL, in cmd.World, 0f, false, shutter);
            }
        }

        ulong h = fingerprint.Finish(frame.LightDirection, shadowQuality, frame.DecalRevision, frame.ModuleRevision, out _);
        h = Mix(Mix(h, wheels), frame.ShadowSignature);
        h = Mix(h, frame.AddOnLost);
        h = Mix(h, frame.AddOnDamaged);
        h = Mix(h, Bits(MathF.Round(frame.LightColor.X * 64f), MathF.Round(frame.LightColor.Y * 64f)));
        h = Mix(h, Bits(MathF.Round(frame.LightColor.Z * 64f), MathF.Round(frame.Ambient.X * 64f)));
        h = Mix(h, Bits(MathF.Round(frame.Ambient.Y * 64f), MathF.Round(frame.Ambient.Z * 64f)));
        h = Mix(h, Bits(MathF.Round(frame.SkyAmbient.X * 64f), MathF.Round(frame.SkyAmbient.Y * 64f)));
        h = Mix(h, Bits(MathF.Round(frame.SkyAmbient.Z * 64f), MathF.Round(frame.GroundBounce.X * 64f)));
        h = Mix(h, Bits(MathF.Round(frame.GroundBounce.Y * 64f), MathF.Round(frame.GroundBounce.Z * 64f)));
        h = Mix(h, (ulong)frame.Charred);
        h = Mix(h, frame.DecalRevision);
        h = Mix(h, frame.ModuleRevision);
        if (frame.Snow != null) h = Mix(h, frame.Snow.Revision);
        h = Mix(h, Bits(MathF.Round(frame.BodySnow.X * 64f), MathF.Round(frame.BodySnow.Y * 24f)));
        h = Mix(h, Bits(MathF.Round(frame.BodySnow.Z * 32f), MathF.Round(frame.BodySnow.W * 32f)));
        h = Mix(h, Bits(MathF.Round(frame.EngineMelt * 32f), MathF.Round(frame.BarrelMelt * 32f)));
        h = Mix(h, (ulong)(uint)Math.Clamp((int)MathF.Round(frame.VehicleIcing * 32f), 0, 32));

        for (int li = 0; li < frame.LocalLightCount; li++)
        {
            Vector4 lp = frame.LocalLightPos[li], lc = frame.LocalLightCol[li];
            h = Mix(h, Pack3(lp.X, lp.Y, lp.W, 12f));
            h = Mix(h, Pack3(lc.X * lc.W, lc.Y * lc.W, lc.Z * lc.W, 24f));
        }

        return h == 0 ? 1UL : h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Bits(float a, float b) => ((ulong)BitConverter.SingleToUInt32Bits(a) << 32) | BitConverter.SingleToUInt32Bits(b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix(ulong h, ulong value) => (h ^ value) * FnvPrime;

    private static void SetPlateMask(Frame frame, Part part)
    {
        if (part.Kind == TrackBeltKind && frame.TrackPoses.TryGetValue(part, out Vector4[] poses))
        {
            surface.BeltEnabled.SetValue(1f);
            surface.BeltZ.SetValue(part.Pivot.Z);
            surface.BeltPoses.SetValue(poses);
        }
        else surface.BeltEnabled.SetValue(0f);

        int holeCount = frame.HoleCounts.TryGetValue(part, out int count) ? count : 0;
        surface.DamageCount.SetValue(holeCount);
        if (holeCount > 0 && frame.DamageHoles.TryGetValue(part, out Vector4[] holes))
            surface.DamageHoles.SetValue(holes);
    }

    private static void SelectLight(Item item, Frame frame)
    {
        EnsureLightCache();
        (float sinR, float cosR) = MathF.SinCos(-(item.body?.DrawRotation ?? 0f));

        LocalLightAccumulator local = default;
        if (lightIndex.Count > 0 && item.body != null)
        {
            float meshScale = frame.Geometry != null && frame.Geometry.NominalScale > .01f
                ? MathF.Max(.05f, item.Scale / frame.Geometry.NominalScale)
                : 1f;
            lightIndex.Query(item.WorldPosition, sinR, cosR, .01f / meshScale, ref local);
        }
        local.WriteTo(frame);
        if (frame.Geometry?.Name == "c4310" && item.GetComponent<VostokVehicleComponent>() is { Interaction.Cabin: { DashboardLight: > 0 } cab } cabTruck &&
            frame.LocalLightCount < 4)
        {
            int slot = frame.LocalLightCount++;
            Vector3 cabPos = Vector3.Transform(new Vector3(-2.85f, 1.48f, 0f), Matrix.CreateRotationY(cabTruck.Steering.Heading));
            frame.LocalLightPos[slot] = new Vector4(cabPos.X, cabPos.Y, cabPos.Z + 0.55f, 1f / 2.8f);
            frame.LocalLightCol[slot] = new Vector4(new Vector3(.65f, .34f, .14f) * cab.DashboardLight, .82f);
        }

        LightSample target = EvaluateEnvironmentLight(item, frame, sinR, cosR);
        if (local.WeightSum > 1e-4f)
            target = BlendLocalLights(in target, local.DirSum, local.ColorSum, local.FillSum, local.WeightSum, local.MaxWeight);

        ApplyTemporalLightSmoothing(frame, in target);
    }

    private static LightSample EvaluateEnvironmentLight(Item item, Frame frame, float sinR, float cosR)
    {
        if (!WeatherService.Active)
            return new LightSample(DefaultLightDirection, DefaultLightColor, DefaultAmbient, DefaultSkyAmbient, DefaultGroundBounce);

        Vector2 worldPos = item.WorldPosition;
        float skyExp = WeatherService.SkyAt(worldPos);
        SolarState solar = WeatherService.Sun;
        WeatherState ws = WeatherService.Current;
        LightColor outdoor = WeatherService.OutdoorLight;

        float cloud = Math.Clamp(ws.Cloud, 0f, 1f);
        float lux = WeatherLighting.Brightness(ws.SkyIlluminance);
        float altDeg = solar.Altitude * (180f / MathF.PI);
        float dayFactor = Math.Clamp((altDeg + 4f) / 14f, 0f, 1f);

        var environment = WeatherLighting.Environment(ws, solar, outdoor);
        bool sunlit = environment.Sunlight.Luma >= environment.Moonlight.Luma;
        var key = sunlit ? environment.SunDirection : environment.MoonDirection;
        float worldSx = key.X, worldSy = -MathF.Max(.18f, key.Y);
        Vector3 baseDir = Vector3.Normalize(new Vector3(worldSx * cosR - worldSy * sinR,
            MathF.Min(-.16f, worldSx * sinR + worldSy * cosR), -.52f));

        // The global multiply supplies absolute irradiance. The BRDF only
        // needs chromaticity and the direct-to-hemisphere ratio here.
        LightColor direct = environment.Sunlight + environment.Moonlight;
        float keyShare = direct.Luma / MathF.Max(.001f, direct.Luma + environment.Ambient.Luma);
        Vector3 keyTone = new Vector3(direct.R, direct.G, direct.B) / MathF.Max(.001f, direct.Luma);
        Vector3 baseColor = Vector3.Lerp(new Vector3(.66f,.72f,.80f), keyTone, keyShare) *
            (.72f + .50f * keyShare * skyExp);

        Vector3 outdoorVec = new(outdoor.R, outdoor.G, outdoor.B);
        float outPeak = MathF.Max(.18f, MathF.Max(outdoorVec.X, MathF.Max(outdoorVec.Y, outdoorVec.Z)));
        Vector3 outdoorNorm = outdoorVec / outPeak;
        float fillScale = Math.Clamp(.78f + .18f * MathF.Max(dayFactor, lux), .74f, .96f);
        Vector3 arcticSky = Vector3.Lerp(new Vector3(.64f, .74f, .88f), new Vector3(.72f, .82f, .94f), dayFactor);
        Vector3 skyTone = Vector3.Lerp(arcticSky * fillScale, new Vector3(.82f, .86f, .92f) * fillScale, cloud * .76f);
        skyTone = Vector3.Lerp(skyTone, outdoorNorm * (.84f * fillScale + .10f), .24f);
        Vector3 skyAmbient = Vector3.Lerp(new Vector3(.58f, .60f, .64f), skyTone * (.92f + .08f * cloud), skyExp);

        float snowBounce = EvaluateSnowBounce(worldPos, skyExp, item, frame.Geometry);
        Vector3 groundBounce = (baseColor * .26f + skyAmbient * .74f) * MathF.Sqrt(Math.Clamp(.32f + snowBounce * .82f, .25f, 1.05f));
        Vector3 baseAmbient = skyAmbient * .62f + groundBounce * .38f;

        return new LightSample(baseDir, baseColor, baseAmbient, skyAmbient, groundBounce);
    }

    private static float EvaluateSnowBounce(Vector2 worldPos, float skyExp, Item item, VehicleGeometry geometry)
    {
        Vec2 weatherPoint = WeatherMap.Local(worldPos);
        if (SnowRuntime.Ready
            && SnowRuntime.Surface(weatherPoint, .35f, 36f, out float floor, out float top)
            && WeatherService.Grid.Geometry.SnowSegmentClear(weatherPoint, new Vec2(weatherPoint.X, top + .02f)))
        {
            float height = MathF.Max(0f, weatherPoint.Y - top);
            float drawRadius = geometry != null ? geometry.DrawRadius : 0f;
            float radius = MathF.Max(3.5f, drawRadius * item.Scale / WeatherService.UnitsPerMetre);
            float snowView = (1f - height / MathF.Sqrt(height * height + radius * radius)) * skyExp;
            float snowAlbedo = .84f * (1f - MathF.Exp(-(top - floor) / .055f));
            return snowView * snowAlbedo;
        }

        return skyExp > .5f ? skyExp * .72f * .78f : 0f;
    }

    private static LightSample BlendLocalLights(
        in LightSample env,
        Vector3 dirSum,
        Vector3 colorSum,
        Vector3 fillSum,
        float weightSum,
        float maxWeight)
    {
        float invWeight = 1f / weightSum;
        float blend = Math.Clamp(maxWeight, 0f, .88f);

        Vector3 avgDir = dirSum * invWeight;
        Vector3 keyDir = Vector3.Lerp(env.Direction, avgDir.LengthSquared() > 1e-5f ? Vector3.Normalize(avgDir) : env.Direction, blend);
        Vector3 direction = keyDir.LengthSquared() > 1e-5f ? Vector3.Normalize(keyDir) : env.Direction;

        float lumBoost = 1f + Math.Clamp(weightSum - .6f, 0f, .35f) * .16f;
        Vector3 color = Vector3.Lerp(env.Color, colorSum * invWeight, blend * .45f) * lumBoost;

        Vector3 fillCol = fillSum * (1f / MathF.Max(.35f, weightSum));
        float localMix = Math.Clamp(weightSum * .28f, 0f, .34f);
        Vector3 ambient = Vector3.Lerp(env.Ambient, fillCol * .48f + env.Ambient * .48f, localMix);
        Vector3 skyAmbient = Vector3.Lerp(env.SkyAmbient, fillCol * .40f + env.SkyAmbient * .72f, localMix * .68f);
        Vector3 groundBounce = Vector3.Lerp(env.GroundBounce, fillCol * .38f + env.GroundBounce * .74f, localMix * .72f);

        return new LightSample(direction, color, ambient, skyAmbient, groundBounce);
    }

    private static void ApplyTemporalLightSmoothing(Frame frame, in LightSample target)
    {
        if (!frame.LightReady)
        {
            frame.LightDirection = target.Direction;
            frame.LightColor = target.Color;
            frame.Ambient = target.Ambient;
            frame.SkyAmbient = target.SkyAmbient;
            frame.GroundBounce = target.GroundBounce;
            frame.LightReady = true;
            return;
        }

        float dt = Math.Clamp((float)Timing.Step, 1f / 240f, .1f);
        bool brighter = target.Color.LengthSquared() > frame.LightColor.LengthSquared() * 1.04f;
        float follow = 1f - MathF.Exp(-dt / (brighter ? .16f : .35f));

        Vector3 lerpDir = Vector3.Lerp(frame.LightDirection, target.Direction, follow);
        Vector3 blended = lerpDir.LengthSquared() > 1e-6f ? Vector3.Normalize(lerpDir) : target.Direction;

        bool near = Vector3.DistanceSquared(blended, target.Direction) < 1e-5f
            && Vector3.DistanceSquared(frame.LightColor, target.Color) < 1e-5f
            && Vector3.DistanceSquared(frame.Ambient, target.Ambient) < 1e-5f
            && Vector3.DistanceSquared(frame.SkyAmbient, target.SkyAmbient) < 1e-5f
            && Vector3.DistanceSquared(frame.GroundBounce, target.GroundBounce) < 1e-5f;

        frame.LightDirection = near ? target.Direction : blended;
        frame.LightColor = near ? target.Color : Vector3.Lerp(frame.LightColor, target.Color, follow);
        frame.Ambient = near ? target.Ambient : Vector3.Lerp(frame.Ambient, target.Ambient, follow);
        frame.SkyAmbient = near ? target.SkyAmbient : Vector3.Lerp(frame.SkyAmbient, target.SkyAmbient, follow);
        frame.GroundBounce = near ? target.GroundBounce : Vector3.Lerp(frame.GroundBounce, target.GroundBounce, follow);
    }
}