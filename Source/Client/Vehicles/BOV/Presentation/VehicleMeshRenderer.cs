using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading.Tasks;
using BitOperations = System.Numerics.BitOperations;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Damage;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

internal static partial class VehicleMeshRenderer
{
    private const int SectionKind = 0, GunBarrelKind = 2, WheelKind = 3, GunMantletKind = 4;
    private const int EngineKind = 5, HatchKind = 6, ExcludedDamageKind = 7, TrackBeltKind = 9, ExhaustKind = 12;
    private const int MaxIndexedVertices = ushort.MaxValue, ForsythCacheSize = 32, MaxTrackLinks = 128;
    private const int MaxDamageHolesPerPart = 32, MaxActiveDamageMarks = 128, MaxNonLocalModelUploadsPerFrame = 1;
    private const int MaxPooledTargets = 96, MaxTargetExtent = 3072;
    private const long MaxPooledBytes = 288L * 1024 * 1024;
    private const uint PoolIdleEvictFrames = 600u;
    private const double ResourceRetrySeconds = 1.0;
    private const float AcquireDistance = 7000f, ReleaseDistance = 7600f, HullShade = 1.0f, TrackShade = .72f;
    private const byte FlagVertexAlbedo = 1, FlagWheelFixed = 2, FlagWheelSnow = 4, FlagSnowArch = 8, FlagBodySnow = 16, FlagRotorDisc = 32;

    private enum RenderOutcome : byte { Deferred, Cached, Rendered }

    private struct CabinOverlayEntry
    {
        internal Texture2D Texture;
        internal Vector2 DrawPos, Origin, Scale;
        internal Color Color;
        internal float Rotation, Depth;
    }

    private sealed class CabinOverlayQueue
    {
        private CabinOverlayEntry[] items = new CabinOverlayEntry[32];
        private int count;

        internal void Clear() => count = 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Enqueue(Texture2D tex, Vector2 pos, Vector2 origin, Vector2 scale, Color color, float rot, float depth)
        {
            if (count == items.Length) Array.Resize(ref items, items.Length * 2);
            items[count++] = new CabinOverlayEntry { Texture = tex, DrawPos = pos, Origin = origin, Scale = scale, Color = color, Rotation = rot, Depth = depth };
        }

        internal void Flush(SpriteBatch batch, bool editing)
        {
            if (editing || count <= 0) { count = 0; return; }
            for (int i = 0; i < count; i++)
            {
                ref readonly CabinOverlayEntry e = ref items[i];
                if (e.Texture is { IsDisposed: false })
                    batch.Draw(e.Texture, e.DrawPos, null, e.Color, e.Rotation, e.Origin, e.Scale, SpriteEffects.None, e.Depth);
            }
            count = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MeshVertex : IVertexType
    {
        internal Vector3 Position, Normal;
        internal Vector2 UV;
        internal Color Occlusion;
        internal float BeltOrRoof;
        private static readonly VertexDeclaration Declaration = new(
            new VertexElement(0, VertexElementFormat.Vector3, VertexElementUsage.Position, 0),
            new VertexElement(12, VertexElementFormat.Vector3, VertexElementUsage.Normal, 0),
            new VertexElement(24, VertexElementFormat.Vector2, VertexElementUsage.TextureCoordinate, 0),
            new VertexElement(32, VertexElementFormat.Color, VertexElementUsage.Color, 0),
            new VertexElement(36, VertexElementFormat.Single, VertexElementUsage.TextureCoordinate, 1));
        VertexDeclaration IVertexType.VertexDeclaration => Declaration;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompiledCommand
    {
        internal Matrix World, WorldViewProjection;
        internal Vector4 Tint, MaterialParams, RotorBlur, RotorAnglesA, RotorAnglesB;
        internal Vector3 ThermalColor;
        internal Vector2 WheelPivot, WheelSpin;
        internal float WheelRadius, WorldMinZ, WorldMaxZ, BodySnowMelt;
        internal int SortKey, Wheel, Count;
        internal Part Part;
        internal VertexBuffer Buffer;
        internal Texture2D Albedo;
        internal byte Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActiveHoleMark { internal float X, Y, Radius; internal bool GunAttached; }

    private struct RenderPassState
    {
        internal VertexBuffer Buffer;
        internal IndexBuffer Indices;
        internal Texture2D Albedo;
        internal Matrix World;
        internal Vector4 Tint, MaterialParams, RotorBlur, RotorAnglesA, RotorAnglesB;
        internal Vector3 ThermalColor;
        internal Vector2 WheelPivot, WheelSpin;
        internal float WheelRadius, BodySnowMelt;
        internal int SnowWheel;
        internal byte Flags;
        internal bool HasWorld, HasTint, HasMaterialParams, HasThermalColor, HasWheelParams, HasBodySnowMelt, HasRotorBlur;
        private bool hasFlags;
        internal static RenderPassState Create() => new() { SnowWheel = -1 };

        // Effect parameters survive technique and vehicle changes. The first draw must
        // write both true and false, irrespective of how the previous pass ended.
        internal byte ChangeFlags(byte next)
        {
            byte changed = hasFlags ? (byte)(next ^ Flags) : byte.MaxValue;
            Flags = next;
            hasFlags = true;
            return changed;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void ResetBindings() { Buffer = null; Indices = null; }
    }

    private ref struct GraphicsStateGuard
    {
        private readonly GraphicsDevice graphics;
        private readonly RenderTargetSnapshot targets;
        private readonly Viewport viewport;
        private readonly Rectangle scissor;
        private readonly BlendState blend;
        private readonly Color blendFactor;
        private readonly DepthStencilState depth;
        private readonly RasterizerState raster;
        private readonly SamplerState sampler0, sampler1, sampler2;
        private readonly Texture texture0, texture1, texture2;
        private readonly IndexBuffer indices;
        private bool active;

        internal GraphicsStateGuard(GraphicsDevice graphics, RenderTargetSnapshot targets)
        {
            this.graphics = graphics; this.targets = targets; targets.Capture(graphics);
            viewport = graphics.Viewport; scissor = graphics.ScissorRectangle;
            blend = graphics.BlendState; blendFactor = graphics.BlendFactor; depth = graphics.DepthStencilState; raster = graphics.RasterizerState;
            sampler0 = graphics.SamplerStates[0]; sampler1 = graphics.SamplerStates[1]; sampler2 = graphics.SamplerStates[2];
            texture0 = graphics.Textures[0]; texture1 = graphics.Textures[1]; texture2 = graphics.Textures[2]; indices = graphics.Indices; active = true;
        }

        public void Dispose()
        {
            if (!active) return;
            active = false;
            targets.Restore(graphics);
            graphics.Viewport = viewport; graphics.ScissorRectangle = scissor;
            graphics.BlendState = blend; graphics.BlendFactor = blendFactor; graphics.DepthStencilState = depth; graphics.RasterizerState = raster;
            graphics.SamplerStates[0] = sampler0; graphics.SamplerStates[1] = sampler1; graphics.SamplerStates[2] = sampler2;
            graphics.Textures[0] = texture0; graphics.Textures[1] = texture1; graphics.Textures[2] = texture2;
            graphics.SetVertexBuffer(null); graphics.Indices = indices;
        }
    }

    // Geometry writes depth and can use MSAA. The straight-alpha conversion only
    // writes one RGBA sample per pixel, so its outputs never need a depth buffer.
    private readonly record struct TargetSpec(int Width, int Height, bool Mips, int Samples, DepthFormat Depth)
    {
        internal static TargetSpec From(RenderTarget2D rt) =>
            new(rt.Width, rt.Height, rt.LevelCount > 1, rt.MultiSampleCount, rt.DepthStencilFormat);

        internal TargetSpec Supported => this with
        {
            Mips = Mips && deviceSupportsMips,
            Samples = Math.Min(Samples, deviceMaxMsaa)
        };

        // GPU storage estimate, excluding driver alignment. A multisampled surface
        // has a separate resolved texture. Single-sample color is counted just once.
        internal long StorageBytes()
        {
            long pixels = (long)Width * Height;
            long bytes = pixels * 4;
            if (Mips)
            {
                int w = Width, h = Height;
                while (w > 1 || h > 1)
                {
                    w = Math.Max(1, w / 2);
                    h = Math.Max(1, h / 2);
                    bytes += (long)w * h * 4;
                }
            }
            if (Samples > 1) bytes += pixels * Samples * 4;
            if (Depth != DepthFormat.None) bytes += pixels * Math.Max(1, Samples) * 4;
            return bytes;
        }
    }

    private readonly record struct PicturePass(TargetSpec Output, int GeometrySamples, bool Thermal)
    {
        internal bool ResolveAlpha => Output.Depth == DepthFormat.None;
        internal TargetSpec Raster => ResolveAlpha
            ? new(Output.Width, Output.Height, false, GeometrySamples, DepthFormat.Depth24)
            : Output;

        internal static PicturePass Plan(int width, int height, int quality, bool truck, bool translucent, bool thermal)
        {
            int requested = thermal ? (quality >= 2 ? 2 : 0)
                : quality <= 0 ? 0 : truck || quality == 1 ? 2 : 4;
            int samples = Math.Min(requested, deviceMaxMsaa);
            bool mips = !thermal && quality > 0 && samples == 0 && deviceSupportsMips;
            return new(new(width, height, mips, translucent ? 0 : samples,
                translucent ? DepthFormat.None : DepthFormat.Depth24), samples, thermal);
        }
    }

    private static bool Usable(RenderTarget2D rt, GraphicsDevice device) =>
        rt is { IsDisposed: false, IsContentLost: false } && ReferenceEquals(rt.GraphicsDevice, device);

    private sealed class RenderTargetPool
    {
        private struct Entry
        {
            internal RenderTarget2D Target;
            internal TargetSpec Spec;
            internal uint LastUsedFrame;
            internal long Bytes;
        }

        private readonly List<Entry> entries = new(MaxPooledTargets);
        private long totalBytes;

        internal bool Ensure(GraphicsDevice graphics, ref RenderTarget2D target, TargetSpec spec)
        {
            spec = spec.Supported;
            if (Usable(target, graphics) && TargetSpec.From(target) == spec) return false;
            Return(ref target);
            target = Rent(graphics, spec);
            return true;
        }

        internal RenderTarget2D Rent(GraphicsDevice graphics, TargetSpec spec)
        {
            spec = spec.Supported;
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                Entry e = entries[i];
                if (!Usable(e.Target, graphics))
                {
                    SwapRemove(i);
                    if (!e.Target.IsDisposed) e.Target.Dispose();
                    continue;
                }
                if (e.Spec == spec) { SwapRemove(i); return e.Target; }
            }
            return CreateTarget(graphics, spec);
        }

        internal void Warm(GraphicsDevice graphics, TargetSpec spec, int count)
        {
            spec = spec.Supported;
            foreach (Entry entry in entries)
                if (entry.Spec == spec && Usable(entry.Target, graphics)) count--;
            while (count-- > 0)
            {
                RenderTarget2D rt = CreateTarget(graphics, spec.Supported);
                Return(ref rt);
            }
        }

        internal void Return(ref RenderTarget2D target)
        {
            RenderTarget2D rt = target;
            target = null;
            if (rt == null || rt.IsDisposed) return;
            if (!Usable(rt, resourceDevice)) { rt.Dispose(); return; }

            // Index by what the driver actually created, including after a fallback.
            TargetSpec spec = TargetSpec.From(rt);
            long bytes = spec.StorageBytes();
            if (bytes > MaxPooledBytes) { rt.Dispose(); return; }

            while (entries.Count > 0 && (entries.Count >= MaxPooledTargets || totalBytes + bytes > MaxPooledBytes)) EvictOldest(frameClock);
            entries.Add(new Entry { Target = rt, Spec = spec, LastUsedFrame = frameClock, Bytes = bytes });
            totalBytes += bytes;
        }

        internal void TrimIdle(uint currentFrame)
        {
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                Entry e = entries[i];
                if (!Usable(e.Target, resourceDevice) || unchecked(currentFrame - e.LastUsedFrame) > PoolIdleEvictFrames)
                {
                    SwapRemove(i);
                    if (!e.Target.IsDisposed) e.Target.Dispose();
                }
            }
        }

        internal void Clear()
        {
            for (int i = 0; i < entries.Count; i++) if (!entries[i].Target.IsDisposed) entries[i].Target.Dispose();
            entries.Clear();
            totalBytes = 0;
        }

        internal static RenderTarget2D CreateTarget(GraphicsDevice graphics, TargetSpec spec)
        {
            while (true)
            {
                try
                {
                    RenderTarget2D rt = new(graphics, spec.Width, spec.Height, spec.Mips, SurfaceFormat.Color,
                        spec.Depth, spec.Samples, RenderTargetUsage.DiscardContents);
                    if (rt.MultiSampleCount < spec.Samples) deviceMaxMsaa = rt.MultiSampleCount;
                    if (spec.Mips && rt.LevelCount <= 1) deviceSupportsMips = false;
                    return rt;
                }
                catch (Exception ex) when ((spec.Samples > 0 || spec.Mips) &&
                    ex is ArgumentException or NotSupportedException or InvalidOperationException)
                {
                    if (spec.Samples > 0) deviceMaxMsaa = 0;
                    else deviceSupportsMips = false;
                    spec = spec.Supported;
                }
            }
        }

        private void EvictOldest(uint currentFrame)
        {
            int oldest = 0;
            uint maxAge = unchecked(currentFrame - entries[0].LastUsedFrame);
            for (int i = 1; i < entries.Count; i++)
            {
                uint age = unchecked(currentFrame - entries[i].LastUsedFrame);
                if (age > maxAge) { maxAge = age; oldest = i; }
            }
            RenderTarget2D rt = entries[oldest].Target;
            SwapRemove(oldest);
            if (!rt.IsDisposed) rt.Dispose();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SwapRemove(int index)
        {
            totalBytes -= entries[index].Bytes;
            int last = entries.Count - 1;
            if (index != last) entries[index] = entries[last];
            entries.RemoveAt(last);
        }
    }

    private sealed class ShadowTargetPool
    {
        private readonly List<RenderTarget2D> entries = new(8);
        private const int MaxEntries = 12;

        internal RenderTarget2D Rent(GraphicsDevice graphics, int resolution)
        {
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                RenderTarget2D rt = entries[i];
                if (!Usable(rt, graphics))
                {
                    entries.RemoveAt(i);
                    if (!rt.IsDisposed) rt.Dispose();
                    continue;
                }
                if (rt.Width == resolution && rt.Height == resolution)
                {
                    entries.RemoveAt(i);
                    return rt;
                }
            }
            return new RenderTarget2D(graphics, resolution, resolution, false, SurfaceFormat.Single, DepthFormat.Depth24, 0, RenderTargetUsage.DiscardContents);
        }

        internal void Return(ref RenderTarget2D target, GraphicsDevice ownerDevice)
        {
            RenderTarget2D rt = target;
            target = null;
            if (rt == null || rt.IsDisposed) return;
            if (!Usable(rt, ownerDevice) || entries.Count >= MaxEntries) { rt.Dispose(); return; }
            entries.Add(rt);
        }

        internal void Clear()
        {
            for (int i = 0; i < entries.Count; i++) if (!entries[i].IsDisposed) entries[i].Dispose();
            entries.Clear();
        }
    }

    private sealed class PreparedPart
    {
        internal string TextureName;
        internal Vector3 Pivot, Min, Max;
        internal int Kind, Wheel, Count, Section = -1, Blade = -1, VertexCount, IndexCount, BaseVertex, StartIndex;
        internal float Alpha, WheelRadius;
        internal bool VertexAlbedo, IsIndexed;
        internal MeshVertex[] Source, TempVertices;
        internal ushort[] TempIndices;
    }

    private sealed class PreparedModelData
    {
        internal TruckLenses Lenses;
        internal readonly List<PreparedPart> Parts = new();
        internal readonly Dictionary<string, VehicleTextureMips.PreparedTexture> DecodedTextures = new(StringComparer.Ordinal);
        internal MeshVertex[] PackedVertices;
        internal ushort[] PackedIndices;
    }

    private sealed class Part : IDisposable
    {
        internal VertexBuffer Buffer;
        internal IndexBuffer Indices;
        internal int VertexCount, IndexCount, BaseVertex, StartIndex;
        internal bool OwnsBuffers = true;
        internal Texture2D Texture;
        internal Vector3 Pivot;
        internal int Kind, Wheel, Count, Section = -1, Blade = -1, SortKey;
        internal float Alpha, WheelRadius;
        internal bool VertexAlbedo;
        internal MeshVertex[] Source;
        internal Vector3 Min, Max;
        public void Dispose() { if (OwnsBuffers) { Buffer?.Dispose(); Indices?.Dispose(); } }
    }

    private sealed class Model : IDisposable
    {
        internal TruckLenses Lenses;
        internal readonly List<Part> Parts = new();
        internal readonly Dictionary<string, Texture2D> Textures = new(StringComparer.Ordinal);
        internal VertexBuffer SharedBuffer;
        internal IndexBuffer SharedIndices;
        internal VehiclePicture Picture;
        public void Dispose()
        {
            for (int i = 0; i < Parts.Count; i++) Parts[i].Dispose();
            SharedBuffer?.Dispose(); SharedIndices?.Dispose();
            foreach (Texture2D texture in Textures.Values) texture.Dispose();
        }
    }

    private sealed class Frame : IDisposable
    {
        internal Item Owner;
        internal bool Wrecked;
        internal VehicleGeometry Geometry;
        internal VostokVehicleComponent Tracked;
        internal VostokVehicleVisualComponent Visual;
        internal VehiclePicture Picture;
        // Layer zero is always the primary picture, including with occupied seats.
        // Ghosts also own exactly one layer and use the same release path.
        internal readonly RenderTarget2D[] ColorLayers = new RenderTarget2D[VehicleSeats.Max + 1];
        internal RenderTarget2D Target { get => ColorLayers[0]; set => ColorLayers[0] = value; }
        internal RenderTarget2D Heat, Shadow;
        internal readonly float[] CabinPlanes = new float[VehicleSeats.Max];
        internal float CabinSpriteDepth;
        internal readonly byte[] CabinBands = new byte[VehicleSeats.Max];
        internal int CabinCount;
        internal float EngineTemperature, BarrelTemperature;
        internal TruckLenses Lenses => boundModel?.Lenses;
        private Model boundModel;
        internal WheelSnowVisuals Snow;
        internal readonly Vector4[] TyrePicture = new Vector4[3];
        internal Vector4 BodySnow;
        internal float EngineMelt, BarrelMelt, VehicleIcing;
        internal bool FootprintValid, LightReady;
        internal Vector4 FootprintBounds;
        internal readonly Vector4[] LocalLightPos = new Vector4[4];
        internal readonly Vector4[] LocalLightCol = new Vector4[4];
        internal int LocalLightCount;
        internal readonly float[] TrackThrown = new float[2];
        internal readonly bool[] TrackThrownFlag = new bool[2];
        internal int Charred;
        internal Matrix LightProjection;
        internal Vector3 LightDirection, LightColor, Ambient, SkyAmbient, GroundBounce;
        internal readonly List<DrawCommand> Commands = new();
        internal int ShadowResolution, ResolutionDivisor;
        internal bool Ready, Supersampled;
        internal uint LastRenderedFrame;
        internal double RetryAt;
        internal ulong ShadowSignature, RenderedSignature, HeatSignature;
        internal uint DecalRevision, ModuleRevision;
        internal bool DamagePrepared, AddOnsKnown;
        internal ulong AddOnLost, AddOnDamaged;
        internal readonly Dictionary<Part, VertexBuffer> TrackBuffers = new();
        internal readonly Dictionary<Part, MeshVertex[]> TrackVertices = new();
        internal readonly Dictionary<Part, Vector4[]> TrackPoses = new();
        internal readonly Dictionary<Part, Vector4[]> DamageHoles = new();
        internal readonly Dictionary<Part, int> HoleCounts = new();
        internal readonly ulong[] TrackSideSignature = new ulong[2];

        internal bool HasPicture
        {
            get
            {
                if (!Ready) return false;
                for (int i = 0; i <= CabinCount; i++)
                    if (!Usable(ColorLayers[i], resourceDevice)) return false;
                return true;
            }
        }

        internal void BindModel(Model model)
        {
            if (ReferenceEquals(boundModel, model)) return;
            // Parts are reference keys. A new LOD can have the same decal revision
            // and wheel phase but completely different part buffers.
            if (boundModel != null) ReleaseParts();
            boundModel = model;
            DamagePrepared = false;
            ShadowSignature = RenderedSignature = HeatSignature = 0;
        }

        private void ReleaseParts()
        {
            Commands.Clear();
            DamageHoles.Clear();
            HoleCounts.Clear();
            foreach (VertexBuffer buffer in TrackBuffers.Values) buffer?.Dispose();
            TrackBuffers.Clear();
            TrackVertices.Clear();
            TrackPoses.Clear();
            Array.Clear(TrackSideSignature);
        }

        internal bool EnsureLayers(GraphicsDevice graphics, TargetSpec spec)
        {
            bool replaced = false;
            for (int i = 0; i <= CabinCount; i++)
                replaced |= TargetPool.Ensure(graphics, ref ColorLayers[i], spec);
            for (int i = CabinCount + 1; i < ColorLayers.Length && ColorLayers[i] != null; i++)
                TargetPool.Return(ref ColorLayers[i]);
            return replaced;
        }

        public void Dispose()
        {
            Ready = false;
            for (int i = 0; i < ColorLayers.Length; i++) TargetPool.Return(ref ColorLayers[i]);
            TargetPool.Return(ref Heat);
            ShadowPool.Return(ref Shadow, resourceDevice);
            ReleaseParts();
            boundModel = null;
            Tracked = null; Visual = null;
        }
    }

    private readonly struct Candidate(Item item, VehicleGeometry geometry, VostokVehicleComponent tracked, bool wrecked, int modelKey, float priority, int cost)
    {
        internal readonly Item Item = item;
        internal readonly VehicleGeometry Geometry = geometry;
        internal readonly VostokVehicleComponent Tracked = tracked;
        internal readonly bool Wrecked = wrecked;
        internal readonly int ModelKey = modelKey, Cost = cost;
        internal readonly float Priority = priority;
    }

    private sealed class PriorityComparer : IComparer<Candidate>
    {
        internal static readonly PriorityComparer Instance = new();
        public int Compare(Candidate x, Candidate y) { int p = y.Priority.CompareTo(x.Priority); return p != 0 ? p : x.ModelKey.CompareTo(y.ModelKey); }
    }

    private static readonly Color[] SolidWhitePixel = { Color.White };
    private static readonly float[] ForsythCacheWeights = BuildForsythCacheWeights();
    private static readonly float[] ForsythValenceWeights = BuildForsythValenceWeights();
    private static readonly CabinOverlayQueue CabinOverlays = new();

    private static GraphicsDevice resourceDevice;
    private static bool deviceSupportsMips = true;
    private static int deviceMaxMsaa = 4;
    private sealed class StagedUpload
    {
        internal PreparedModelData Data;
        internal Model Model;
        internal KeyValuePair<string, VehicleTextureMips.PreparedTexture>[] Textures;
        internal int NextTexture;
    }

    private static readonly Dictionary<(VehicleGeometry, bool, bool), Model> Models = new();
    private static readonly Dictionary<(VehicleGeometry, bool, bool), Task<PreparedModelData>> PendingLoads = new();
    private static readonly Dictionary<(VehicleGeometry, bool, bool), StagedUpload> StagedUploads = new();
    private static readonly Dictionary<VehicleGeometry, string> LodPaths = new();
    private static readonly HashSet<(VehicleGeometry Geometry, bool Wrecked)> Failed = new();
    private static readonly Dictionary<VehicleGeometry, float> PictureReach = new();
    private static readonly OwnedResourceCache<Item, Frame> Frames = new();
    private static readonly List<Candidate> Candidates = new();
    private static readonly RenderTargetPool TargetPool = new();
    private static readonly ShadowTargetPool ShadowPool = new();
    // Scratch targets are shared by all layers. They never enter a frame or the
    // output pool, even when their dimensions and sample counts happen to match.
    private struct StagingSlot { internal RenderTarget2D Target; internal uint LastUsed; }
    private static readonly StagingSlot[] StagingCache = new StagingSlot[4];

    private static RenderTarget2D AcquireStaging(GraphicsDevice graphics, TargetSpec spec)
    {
        spec = spec.Supported;
        int free = -1, oldest = 0;
        uint oldestAge = 0;
        for (int i = 0; i < StagingCache.Length; i++)
        {
            ref StagingSlot slot = ref StagingCache[i];
            if (!Usable(slot.Target, graphics))
            {
                if (free < 0) free = i;
                continue;
            }
            if (TargetSpec.From(slot.Target) == spec)
            {
                slot.LastUsed = frameClock;
                return slot.Target;
            }
            uint age = unchecked(frameClock - slot.LastUsed);
            if (age >= oldestAge) { oldestAge = age; oldest = i; }
        }
        ref StagingSlot next = ref StagingCache[free >= 0 ? free : oldest];
        if (next.Target is { IsDisposed: false }) next.Target.Dispose();
        next = default;
        next.Target = RenderTargetPool.CreateTarget(graphics, spec);
        next.LastUsed = frameClock;
        return next.Target;
    }

    private static void TrimStaging(bool all)
    {
        foreach (ref StagingSlot slot in StagingCache.AsSpan())
        {
            if (slot.Target == null) continue;
            if (!all && Usable(slot.Target, resourceDevice) && unchecked(frameClock - slot.LastUsed) <= PoolIdleEvictFrames) continue;
            if (!slot.Target.IsDisposed) slot.Target.Dispose();
            slot = default;
        }
    }

    private static readonly RenderTargetSnapshot PreparedTargets = new();
    private static FrameWorkBudget workBudget;
    private static readonly VertexPositionTexture[] PictureQuad =
    {
        new(new Vector3(-1f, 1f, 0f), new Vector2(0f, 0f)),
        new(new Vector3(1f, 1f, 0f), new Vector2(1f, 0f)),
        new(new Vector3(-1f, -1f, 0f), new Vector2(0f, 1f)),
        new(new Vector3(1f, -1f, 0f), new Vector2(1f, 1f))
    };
    private static BlendState straightAlpha;
    private static Effect pictureAlphaEffect;
    private static EffectParameter pictureAlphaInput;
    private static CompiledCommand[] commandScratch = new CompiledCommand[64];
    private static uint frameClock;
    private static int frameModelUploads;
    private static bool roundWarmPending = true;

    private static float[] BuildForsythCacheWeights()
    {
        float[] w = new float[ForsythCacheSize];
        w[0] = w[1] = w[2] = .75f;
        const float inv = 1f / (ForsythCacheSize - 3);
        for (int i = 3; i < ForsythCacheSize; i++) { float t = 1f - (i - 3) * inv; w[i] = t * MathF.Sqrt(t); }
        return w;
    }

    private static float[] BuildForsythValenceWeights()
    {
        float[] w = new float[65];
        for (int v = 1; v < w.Length; v++) w[v] = 2f / MathF.Sqrt(v);
        return w;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float GetBaseReach(VehicleGeometry geometry) =>
        PictureReach.TryGetValue(geometry, out float reach) ? MathF.Max(reach, geometry.DrawRadius) : geometry.DrawRadius;

    internal static float DrawRadius(Item item) => GetBaseReach(VehicleGeometry.For(item));

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(
            AccessTools.Method(typeof(GameScreen), nameof(GameScreen.DrawMap), new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(double) }),
            prefix: new HarmonyMethod(typeof(VehicleMeshRenderer), nameof(Prepare)) { priority = Priority.First });
        // Flush vehicle cabin slices inside Batch B (Submarine.DrawPaintedColors prefix, same BackToFront batch as DrawCharacters)
        // so seated/interior crew sit between back & front cabin slices while disembarked/foreground characters draw IN FRONT of the helicopter!
        harmony.Patch(
            AccessTools.Method(typeof(Submarine), nameof(Submarine.DrawPaintedColors), new[] { typeof(SpriteBatch), typeof(bool), typeof(Predicate<MapEntity>), typeof(float) }),
            prefix: new HarmonyMethod(typeof(VehicleMeshRenderer), nameof(FlushCabinOverlays)) { priority = Priority.First });
        harmony.Patch(
            AccessTools.Method(typeof(Submarine), nameof(Submarine.DrawFront), new[] { typeof(SpriteBatch), typeof(bool), typeof(Predicate<MapEntity>) }),
            prefix: new HarmonyMethod(typeof(VehicleMeshRenderer), nameof(FlushCabinOverlays)) { priority = Priority.First });
    }

    private static void FlushCabinOverlays(SpriteBatch spriteBatch, bool editing)
    {
        if (!editing) Effects.FxRenderer.CompositeBehindTruck(spriteBatch);
        CabinOverlays.Flush(spriteBatch, editing);
        // Draw cabin-seated characters inside the same BackToFront batch so even characters
        // with DeformSprite or DrawLast=true sort strictly behind the steel door & window frame.
        if (!editing && Screen.Selected is GameScreen gs && gs.Cam is { } cam)
            VehicleBoardingOcclusion.DrawCabinCharacters(spriteBatch, cam);
    }

    internal static float CabinSpriteDepth(Item vehicle) =>
        Frames.TryGet(vehicle, out Frame frame) && frame.CabinCount > 0 ? frame.CabinSpriteDepth : vehicle.GetDrawDepth();

    internal static int CabinBand(Item vehicle, int seat) =>
        (uint)seat < VehicleSeats.Max && Frames.TryGet(vehicle, out Frame frame) && frame.HasPicture &&
        frame.CabinCount > 0 && frame.CabinBands[seat] != byte.MaxValue ? frame.CabinBands[seat] : -1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureGraphicsDevice(GraphicsDevice graphics)
    {
        if (ReferenceEquals(resourceDevice, graphics)) return;
        Dispose();
        resourceDevice = graphics;
        deviceSupportsMips = true;
        deviceMaxMsaa = 4;
    }

    private static readonly SamplerState AnisoWrap = new()
    {
        Filter = TextureFilter.Anisotropic,
        AddressU = TextureAddressMode.Wrap,
        AddressV = TextureAddressMode.Wrap,
        MaxAnisotropy = 8
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HashVertex(in MeshVertex v)
    {
        ref byte b = ref Unsafe.As<MeshVertex, byte>(ref Unsafe.AsRef(in v));
        ulong h = ((Unsafe.ReadUnaligned<ulong>(ref b) + 0x9E3779B97F4A7C15UL) * 0xBF58476D1CE4E5B9UL)
            ^ ((Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref b, 8)) + 0xBF58476D1CE4E5B9UL) * 0x94D049BB133111EBUL)
            ^ ((Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref b, 16)) + 0x94D049BB133111EBUL) * 0x9E3779B97F4A7C15UL)
            ^ ((Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref b, 24)) + 0x517CC1B727220A95UL) * 0xBF58476D1CE4E5B9UL)
            ^ ((Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref b, 32)) + 0x2545F4914F6CDD1DUL) * 0x94D049BB133111EBUL);
        h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
        return (uint)(h ^ (h >> 32));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SameVertex(in MeshVertex a, in MeshVertex b)
    {
        ref byte pa = ref Unsafe.As<MeshVertex, byte>(ref Unsafe.AsRef(in a));
        ref byte pb = ref Unsafe.As<MeshVertex, byte>(ref Unsafe.AsRef(in b));
        if (Vector256.IsHardwareAccelerated)
            return Vector256.LoadUnsafe(ref pa) == Vector256.LoadUnsafe(ref pb)
                && Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pa, 32)) == Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pb, 32));
        return ((Unsafe.ReadUnaligned<ulong>(ref pa) ^ Unsafe.ReadUnaligned<ulong>(ref pb))
            | (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pa, 8)) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pb, 8)))
            | (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pa, 16)) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pb, 16)))
            | (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pa, 24)) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pb, 24)))
            | (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pa, 32)) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pb, 32)))) == 0UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeBounds(Vector3 pivot, ReadOnlySpan<MeshVertex> vertices, out Vector3 min, out Vector3 max, out float wheelRadius)
    {
        if (vertices.IsEmpty) { min = max = pivot; wheelRadius = 0f; return; }
        if (Vector128.IsHardwareAccelerated)
        {
            ref MeshVertex first = ref MemoryMarshal.GetReference(vertices);
            Vector128<float> vMin = Vector128.LoadUnsafe(ref Unsafe.As<Vector3, float>(ref first.Position));
            Vector128<float> vMax = vMin;
            for (int i = 1; i < vertices.Length; i++)
            {
                Vector128<float> p = Vector128.LoadUnsafe(ref Unsafe.As<Vector3, float>(ref Unsafe.Add(ref first, i).Position));
                vMin = Vector128.Min(vMin, p);
                vMax = Vector128.Max(vMax, p);
            }
            min = new Vector3(vMin.GetElement(0), vMin.GetElement(1), vMin.GetElement(2));
            max = new Vector3(vMax.GetElement(0), vMax.GetElement(1), vMax.GetElement(2));
        }
        else
        {
            min = max = vertices[0].Position;
            for (int i = 1; i < vertices.Length; i++) { Vector3 p = vertices[i].Position; min = Vector3.Min(min, p); max = Vector3.Max(max, p); }
        }
        wheelRadius = MathF.Max(MathF.Max(MathF.Abs(min.X - pivot.X), MathF.Abs(max.X - pivot.X)), MathF.Max(MathF.Abs(min.Y - pivot.Y), MathF.Abs(max.Y - pivot.Y)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputePartBounds(Part part, ReadOnlySpan<MeshVertex> vertices) =>
        ComputeBounds(part.Pivot, vertices, out part.Min, out part.Max, out part.WheelRadius);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ValenceScore(int v) => v < ForsythValenceWeights.Length ? ForsythValenceWeights[v] : 2f / MathF.Sqrt(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UpdateVertexScore(int v, int slot, int[] valence, int[] offsets, int[] adj, byte[] emitted, float[] vScore, float[] tScore)
    {
        int val = valence[v];
        float s = val <= 0 ? -1f : (slot >= 0 ? ForsythCacheWeights[slot] : 0f) + ValenceScore(val);
        float delta = s - vScore[v];
        if (delta == 0f) return;
        vScore[v] = s;
        if (val <= 0) return;
        for (int a = offsets[v], endA = offsets[v + 1]; a < endA; a++)
            if (emitted[adj[a]] == 0) tScore[adj[a]] += delta;
    }

    private static void OptimizeVertexCache(MeshVertex[] unique, int uniqueCount, ushort[] indices, int start, int indexCount)
    {
        int triCount = indexCount / 3;
        if (triCount <= 3 || uniqueCount <= 4) return;

        int[] valence = ArrayPool<int>.Shared.Rent(uniqueCount), offsets = ArrayPool<int>.Shared.Rent(uniqueCount + 1);
        int[] adj = ArrayPool<int>.Shared.Rent(indexCount), cachePos = ArrayPool<int>.Shared.Rent(uniqueCount);
        float[] vScore = ArrayPool<float>.Shared.Rent(uniqueCount), tScore = ArrayPool<float>.Shared.Rent(triCount);
        byte[] emitted = ArrayPool<byte>.Shared.Rent(triCount);
        ushort[] optIndices = ArrayPool<ushort>.Shared.Rent(indexCount);
        MeshVertex[] optUnique = ArrayPool<MeshVertex>.Shared.Rent(uniqueCount);
        try
        {
            Array.Clear(valence, 0, uniqueCount);
            Array.Clear(emitted, 0, triCount);
            for (int i = 0; i < indexCount; i++) valence[indices[start + i]]++;

            int running = 0;
            for (int v = 0; v < uniqueCount; v++)
            {
                offsets[v] = cachePos[v] = running;
                int val = valence[v];
                running += val;
                vScore[v] = val == 0 ? -1f : ValenceScore(val);
            }
            offsets[uniqueCount] = running;

            for (int t = 0; t < triCount; t++)
            {
                int b = start + t * 3;
                ushort i0 = indices[b], i1 = indices[b + 1], i2 = indices[b + 2];
                adj[cachePos[i0]++] = adj[cachePos[i1]++] = adj[cachePos[i2]++] = t;
                tScore[t] = vScore[i0] + vScore[i1] + vScore[i2];
            }

            Array.Fill(cachePos, -1, 0, uniqueCount);
            Span<int> cache = stackalloc int[ForsythCacheSize];
            int cacheCount = 0, scanCursor = 0, outPos = 0;

            for (int step = 0; step < triCount; step++)
            {
                int bestTri = -1;
                float bestScore = -1f;
                for (int c = 0; c < cacheCount; c++)
                    for (int a = offsets[cache[c]], endA = offsets[cache[c] + 1]; a < endA; a++)
                    {
                        int t = adj[a];
                        if (emitted[t] == 0 && tScore[t] > bestScore) { bestScore = tScore[t]; bestTri = t; }
                    }
                if (bestTri < 0) { while (scanCursor < triCount && emitted[scanCursor] != 0) scanCursor++; bestTri = scanCursor; }

                emitted[bestTri] = 1;
                int tb = start + bestTri * 3;
                for (int k = 0; k < 3; k++)
                {
                    ushort idx = indices[tb + k];
                    optIndices[outPos++] = idx;
                    int v = idx;
                    valence[v]--;
                    int shiftFrom = cachePos[v];
                    if (shiftFrom < 0)
                    {
                        shiftFrom = Math.Min(cacheCount, ForsythCacheSize - 1);
                        if (cacheCount == ForsythCacheSize)
                        {
                            int evicted = cache[ForsythCacheSize - 1];
                            cachePos[evicted] = -1;
                            UpdateVertexScore(evicted, -1, valence, offsets, adj, emitted, vScore, tScore);
                        }
                        else cacheCount++;
                    }
                    for (int m = shiftFrom; m > 0; m--) { int moved = cache[m - 1]; cache[m] = moved; cachePos[moved] = m; }
                    cache[0] = v; cachePos[v] = 0;
                }
                for (int c = 0; c < cacheCount; c++) UpdateVertexScore(cache[c], c, valence, offsets, adj, emitted, vScore, tScore);
            }

            Array.Fill(cachePos, -1, 0, uniqueCount);
            int nextVert = 0;
            for (int i = 0; i < indexCount; i++)
            {
                ushort oldIdx = optIndices[i];
                int newIdx = cachePos[oldIdx];
                if (newIdx < 0) { newIdx = nextVert++; cachePos[oldIdx] = newIdx; optUnique[newIdx] = unique[oldIdx]; }
                indices[start + i] = (ushort)newIdx;
            }
            Array.Copy(optUnique, 0, unique, 0, nextVert);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(valence); ArrayPool<int>.Shared.Return(offsets); ArrayPool<int>.Shared.Return(adj);
            ArrayPool<int>.Shared.Return(cachePos); ArrayPool<float>.Shared.Return(vScore); ArrayPool<float>.Shared.Return(tScore);
            ArrayPool<byte>.Shared.Return(emitted); ArrayPool<ushort>.Shared.Return(optIndices); ArrayPool<MeshVertex>.Shared.Return(optUnique);
        }
    }

    private static int DeduplicateAndOptimize(
        ReadOnlySpan<MeshVertex> triangles, int start, int alignedLength,
        int[] table, int tableSize, int tableMask, MeshVertex[] unique, ushort[] indices, out int uniqueCount)
    {
        Array.Clear(table, 0, tableSize);
        uniqueCount = 0;
        int end = start;
        while (end < alignedLength && uniqueCount <= MaxIndexedVertices - 3)
        {
            for (int corner = 0; corner < 3; corner++)
            {
                ref readonly MeshVertex v = ref triangles[end + corner];
                int slot = (int)(HashVertex(in v) & (uint)tableMask);
                ushort index;
                while (true)
                {
                    int entry = table[slot];
                    if (entry == 0) { index = (ushort)uniqueCount; unique[uniqueCount++] = v; table[slot] = index + 1; break; }
                    if (SameVertex(in unique[entry - 1], in v)) { index = (ushort)(entry - 1); break; }
                    slot = (slot + 1) & tableMask;
                }
                indices[end + corner] = index;
            }
            end += 3;
        }
        OptimizeVertexCache(unique, uniqueCount, indices, start, end - start);
        return end;
    }

    private delegate void EmitIndexedChunk(bool first, MeshVertex[] unique, int uniqueCount, ushort[] indices, int startIndex, int indexCount);
    private delegate void EmitSplitGroup(bool first, int group, ReadOnlySpan<MeshVertex> verts);

    private static void IndexChunks(ReadOnlySpan<MeshVertex> triangles, EmitIndexedChunk emit)
    {
        int aligned = triangles.Length - (triangles.Length % 3);
        if (aligned < 3) { emit(true, null, 0, null, 0, 0); return; }

        int maxUnique = Math.Min(aligned, MaxIndexedVertices);
        int tableSize = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(maxUnique * 2, 64, 1 << 17));
        int[] table = ArrayPool<int>.Shared.Rent(tableSize);
        MeshVertex[] unique = ArrayPool<MeshVertex>.Shared.Rent(maxUnique);
        ushort[] indices = ArrayPool<ushort>.Shared.Rent(aligned);
        try
        {
            int start = 0;
            bool first = true;
            while (start < aligned)
            {
                int end = DeduplicateAndOptimize(triangles, start, aligned, table, tableSize, tableSize - 1, unique, indices, out int uCount);
                emit(first, unique, uCount, indices, start, end - start);
                first = false;
                start = end;
            }
        }
        finally { ArrayPool<int>.Shared.Return(table); ArrayPool<MeshVertex>.Shared.Return(unique); ArrayPool<ushort>.Shared.Return(indices); }
    }

    private static void Index(GraphicsDevice graphics, Model model, Part part, MeshVertex[] triangles) => Index(graphics, model, part, triangles.AsSpan());

    private static void Index(GraphicsDevice graphics, Model model, Part part, ReadOnlySpan<MeshVertex> triangles)
    {
        IndexChunks(triangles, (first, unique, uCount, indices, start, iCount) =>
        {
            if (iCount == 0) { part.Count = part.VertexCount = part.IndexCount = 0; part.Min = part.Max = part.Pivot; part.WheelRadius = 0f; return; }
            Part piece = first ? part : new Part
            {
                Kind = part.Kind,
                Wheel = part.Wheel,
                Pivot = part.Pivot,
                Alpha = part.Alpha,
                Texture = part.Texture,
                VertexAlbedo = part.VertexAlbedo,
                Section = part.Section,
                Blade = part.Blade
            };
            if (!first) model.Parts.Add(piece);
            ComputePartBounds(piece, unique.AsSpan(0, uCount));
            piece.Count = piece.IndexCount = iCount; piece.VertexCount = uCount;
            piece.BaseVertex = piece.StartIndex = 0; piece.OwnsBuffers = true;
            piece.Buffer = new VertexBuffer(graphics, typeof(MeshVertex), uCount, BufferUsage.WriteOnly);
            piece.Buffer.SetData(unique, 0, uCount);
            piece.Indices = new IndexBuffer(graphics, IndexElementSize.SixteenBits, iCount, BufferUsage.WriteOnly);
            piece.Indices.SetData(indices, start, iCount);
        });
    }

    private static void IndexCpu(List<PreparedPart> parts, PreparedPart part, ReadOnlySpan<MeshVertex> triangles)
    {
        IndexChunks(triangles, (first, unique, uCount, indices, start, iCount) =>
        {
            if (iCount == 0) { part.Count = part.VertexCount = part.IndexCount = 0; part.Min = part.Max = part.Pivot; part.WheelRadius = 0f; return; }
            PreparedPart piece = first ? part : new PreparedPart
            {
                Kind = part.Kind,
                Wheel = part.Wheel,
                Pivot = part.Pivot,
                Alpha = part.Alpha,
                TextureName = part.TextureName,
                VertexAlbedo = part.VertexAlbedo,
                Section = part.Section,
                Blade = part.Blade
            };
            if (!first) parts.Add(piece);
            ComputeBounds(piece.Pivot, unique.AsSpan(0, uCount), out piece.Min, out piece.Max, out piece.WheelRadius);
            piece.Count = piece.IndexCount = iCount; piece.VertexCount = uCount; piece.IsIndexed = true;
            piece.TempVertices = new MeshVertex[uCount]; Array.Copy(unique, 0, piece.TempVertices, 0, uCount);
            piece.TempIndices = new ushort[iCount]; Array.Copy(indices, start, piece.TempIndices, 0, iCount);
        });
    }

    private static void SplitGroups(ReadOnlySpan<MeshVertex> triangles, ReadOnlySpan<int> owners, int groups, EmitSplitGroup emit)
    {
        Span<int> counts = stackalloc int[groups + 1];
        Span<int> offsets = stackalloc int[groups + 1];
        counts.Clear();
        for (int t = 0; t < owners.Length; t++) counts[Math.Clamp(owners[t] + 1, 0, groups)]++;
        int totalVerts = 0;
        for (int g = 0; g <= groups; g++) { offsets[g] = totalVerts; totalVerts += counts[g] * 3; }
        if (totalVerts == 0) return;

        MeshVertex[] scratch = ArrayPool<MeshVertex>.Shared.Rent(totalVerts);
        try
        {
            for (int t = 0; t < owners.Length; t++)
            {
                int slot = Math.Clamp(owners[t] + 1, 0, groups), dst = offsets[slot], src = t * 3;
                scratch[dst] = triangles[src]; scratch[dst + 1] = triangles[src + 1]; scratch[dst + 2] = triangles[src + 2];
                offsets[slot] = dst + 3;
            }
            bool first = true;
            int cursor = 0;
            for (int group = -1; group < groups; group++)
            {
                int vc = counts[group + 1] * 3;
                if (vc == 0) continue;
                emit(first, group, scratch.AsSpan(cursor, vc));
                first = false;
                cursor += vc;
            }
        }
        finally { ArrayPool<MeshVertex>.Shared.Return(scratch); }
    }

    private static void PartitionCpu(List<PreparedPart> parts, PreparedPart part, ReadOnlySpan<MeshVertex> triangles, Rotorcraft.AirframeSection[] sections)
    {
        int triCount = triangles.Length / 3;
        int[] owners = ArrayPool<int>.Shared.Rent(triCount);
        Span<float> cuts3 = stackalloc float[sections.Length];
        for (int s = 0; s < sections.Length; s++) cuts3[s] = sections[s].MeshCut * 3f;
        try
        {
            for (int t = 0; t < triCount; t++)
            {
                int b = t * 3;
                float x3 = triangles[b].Position.X + triangles[b + 1].Position.X + triangles[b + 2].Position.X, best = float.NegativeInfinity;
                int owner = -1;
                for (int s = 0; s < cuts3.Length; s++) if (x3 >= cuts3[s] && cuts3[s] > best) { best = cuts3[s]; owner = s; }
                owners[t] = owner;
            }
            SplitCpu(parts, part, triangles, owners.AsSpan(0, triCount), sections.Length, false);
        }
        finally { ArrayPool<int>.Shared.Return(owners); }
    }

    private static void PartitionBladesCpu(List<PreparedPart> parts, PreparedPart part, ReadOnlySpan<MeshVertex> triangles, Rotorcraft.RotorcraftSpec spec)
    {
        Rotorcraft.RotorSpec rotor = spec.RotorAt(part.Wheel);
        float phase = rotor.BladePhase(part.Wheel);
        RotorDiscFrame frame = spec.MeshDiscAt(part.Wheel);
        Vector3 pivot3 = part.Pivot * 3f, left = frame.Left, forward = frame.Forward;
        int triCount = triangles.Length / 3;
        int[] owners = ArrayPool<int>.Shared.Rent(triCount);
        try
        {
            for (int t = 0; t < triCount; t++)
            {
                int b = t * 3;
                Vector3 c3 = triangles[b].Position + triangles[b + 1].Position + triangles[b + 2].Position - pivot3;
                Vector3 phys = new(-c3.X, c3.Y, c3.Z);
                owners[t] = rotor.NearestBlade(MathF.Atan2(Vector3.Dot(phys, left), -Vector3.Dot(phys, forward)) - phase);
            }
            SplitCpu(parts, part, triangles, owners.AsSpan(0, triCount), rotor.Blades, true);
        }
        finally { ArrayPool<int>.Shared.Return(owners); }
    }

    private static void SplitCpu(List<PreparedPart> parts, PreparedPart part, ReadOnlySpan<MeshVertex> triangles, ReadOnlySpan<int> owners, int groups, bool blades)
    {
        SplitGroups(triangles, owners, groups, (first, group, verts) =>
        {
            PreparedPart target = first ? part : new PreparedPart
            { Kind = part.Kind, Wheel = part.Wheel, Pivot = part.Pivot, Alpha = part.Alpha, TextureName = part.TextureName, VertexAlbedo = part.VertexAlbedo };
            if (!first) parts.Add(target);
            if (blades) target.Blade = group; else target.Section = group;
            target.Count = target.VertexCount = target.IndexCount = verts.Length;
            IndexCpu(parts, target, verts);
        });
    }

    private static void Split(GraphicsDevice graphics, Model model, Part part, MeshVertex[] triangles, int[] owners, int groups, bool blades) =>
        Split(graphics, model, part, triangles.AsSpan(), owners.AsSpan(0, triangles.Length / 3), groups, blades);

    private static void Split(GraphicsDevice graphics, Model model, Part part, ReadOnlySpan<MeshVertex> triangles, ReadOnlySpan<int> owners, int groups, bool blades)
    {
        SplitGroups(triangles, owners, groups, (first, group, verts) =>
        {
            Part target = first ? part : new Part
            { Kind = part.Kind, Wheel = part.Wheel, Pivot = part.Pivot, Alpha = part.Alpha, Texture = part.Texture, VertexAlbedo = part.VertexAlbedo };
            if (!first) model.Parts.Add(target);
            if (blades) target.Blade = group; else target.Section = group;
            target.Count = target.VertexCount = target.IndexCount = verts.Length;
            Index(graphics, model, target, verts);
        });
    }

    private static (string File, bool Lod) ResolveMeshPath(VehicleGeometry geometry, bool wrecked)
    {
        string file = wrecked ? geometry.WreckMeshFile ?? geometry.MeshFile : geometry.MeshFile;
        if (string.IsNullOrEmpty(file)) throw new InvalidDataException("missing mesh file: " + geometry.Name);
        if (!wrecked && VehicleClientSettings.MeshQuality < 2)
        {
            if (!LodPaths.TryGetValue(geometry, out string reduced))
            {
                string dir = Path.GetDirectoryName(file);
                string candidate = string.IsNullOrEmpty(dir) ? "model_lod.bovmesh" : Path.Combine(dir, "model_lod.bovmesh");
                LodPaths[geometry] = reduced = File.Exists(candidate) ? candidate : null;
            }
            if (reduced != null) return (reduced, true);
        }
        return (file, false);
    }

    private static PreparedModelData PrepareModelCpu(string file, VehicleGeometry geometry)
    {
        PreparedModelData data = new();
        C4310Attachments attachments = geometry.Name == "c4310" && Path.GetFileName(file) is "model.bovmesh" or "model_lod.bovmesh" ? new() : null;
        string texDir = Path.GetDirectoryName(geometry.MeshFile);
        using (BinaryReader reader = new(File.OpenRead(file)))
        {
            int partCount = VehicleMeshContract.ReadHeader(reader), totalVertices = 0;
            for (int i = 0; i < partCount; i++)
            {
                VehicleMeshPartHeader header = VehicleMeshContract.ReadPart(reader, i, ref totalVertices);
                string texName = header.Texture;
                if (texName != "@solid" && !data.DecodedTextures.ContainsKey(texName))
                {
                    byte[] raw = File.ReadAllBytes(string.IsNullOrEmpty(texDir) ? texName : Path.Combine(texDir, texName));
                    data.DecodedTextures.Add(texName, VehicleTextureMips.DecodeCpu(raw));
                }

                float partAlpha = header.Alpha;
                if (geometry.Name == "c4310" && partAlpha >= 0.99f)
                {
                    if (texName.Contains("c4310_glass", StringComparison.OrdinalIgnoreCase)) partAlpha = 0.24f;
                    else if (texName.Contains("kamaz6520_glass", StringComparison.OrdinalIgnoreCase)) partAlpha = 0.34f;
                }
                PreparedPart part = new()
                {
                    Kind = header.Kind,
                    Wheel = header.Index,
                    Pivot = new Vector3(header.Pivot.X, header.Pivot.Y, header.Pivot.Z),
                    Alpha = partAlpha,
                    Count = header.Vertices,
                    VertexCount = header.Vertices,
                    IndexCount = header.Vertices,
                    TextureName = texName,
                    VertexAlbedo = texName == "@solid"
                };
                data.Parts.Add(part);

                bool keepSource = part.Kind == TrackBeltKind;
                MeshVertex[] rented = keepSource ? null : ArrayPool<MeshVertex>.Shared.Rent(part.Count);
                MeshVertex[] buffer = keepSource ? new MeshVertex[part.Count] : rented;
                try
                {
                    for (int v = 0; v < part.Count; v++)
                    {
                        VehicleMeshVertex vtx = VehicleMeshContract.ReadVertex(reader);
                        buffer[v] = new MeshVertex
                        {
                            Position = new(vtx.Position.X, vtx.Position.Y, vtx.Position.Z),
                            Normal = new(vtx.Normal.X, vtx.Normal.Y, vtx.Normal.Z),
                            UV = new(vtx.UV.X, vtx.UV.Y),
                            Occlusion = new Color { PackedValue = vtx.Occlusion }
                        };
                    }
                    ReadOnlySpan<MeshVertex> span = buffer.AsSpan(0, part.Count);
                if (attachments != null && i == 0) data.Lenses = TruckLenses.Read(span);
                    if (keepSource) { ComputeBounds(part.Pivot, span, out part.Min, out part.Max, out part.WheelRadius); part.Source = buffer; }
                    else if (part.Kind == SectionKind && geometry.Rotorcraft?.Sections is { Length: > 0 } sections) PartitionCpu(data.Parts, part, span, sections);
                    else if (part.Kind == MeshArticulation.RotorBlade && geometry.Rotorcraft is { } rotorcraft) PartitionBladesCpu(data.Parts, part, span, rotorcraft);
                    else if (attachments?.Index(data.Parts, part, span) != true) IndexCpu(data.Parts, part, span);
                }
                finally { if (rented != null) ArrayPool<MeshVertex>.Shared.Return(rented); }
            }
            VehicleMeshContract.ReadEnd(reader);
        }

        int totalV = 0, totalI = 0;
        ReadOnlySpan<PreparedPart> prepared = CollectionsMarshal.AsSpan(data.Parts);
        for (int i = 0; i < prepared.Length; i++)
            if (prepared[i].IsIndexed && prepared[i].VertexCount > 0 && prepared[i].IndexCount > 0) { totalV += prepared[i].VertexCount; totalI += prepared[i].IndexCount; }

        if (totalV > 0 && totalI > 0)
        {
            data.PackedVertices = new MeshVertex[totalV];
            data.PackedIndices = new ushort[totalI];
            int vc = 0, ic = 0;
            for (int i = 0; i < prepared.Length; i++)
            {
                PreparedPart p = prepared[i];
                if (!p.IsIndexed || p.TempVertices == null) continue;
                p.BaseVertex = vc; p.StartIndex = ic;
                Array.Copy(p.TempVertices, 0, data.PackedVertices, vc, p.VertexCount);
                Array.Copy(p.TempIndices, 0, data.PackedIndices, ic, p.IndexCount);
                vc += p.VertexCount; ic += p.IndexCount;
                p.TempVertices = null; p.TempIndices = null;
            }
            if (geometry.Name == "c4310") PrepareRoof(prepared, data.PackedVertices, data.PackedIndices);
        }
        return data;
    }

    private static void PrepareRoof(ReadOnlySpan<PreparedPart> parts, Span<MeshVertex> vertices, ReadOnlySpan<ushort> indices)
    {
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        foreach (ref readonly MeshVertex v in vertices)
        {
            lo = Vector3.Min(lo, v.Position);
            hi = Vector3.Max(hi, v.Position);
        }
        var roof = new TruckSnowRoof(lo, hi);
        foreach (var part in parts)
        {
            if (!part.IsIndexed || part.Kind is not (SectionKind or HatchKind)) continue;
            var section = vertices.Slice(part.BaseVertex, part.VertexCount);
            var triangles = indices.Slice(part.StartIndex, part.IndexCount);
            for (int i = 0; i < triangles.Length; i += 3)
                roof.Cover(section[triangles[i]].Position, section[triangles[i + 1]].Position, section[triangles[i + 2]].Position);
        }
        foreach (var part in parts)
        {
            if (!part.IsIndexed || part.Kind == TrackBeltKind) continue;
            bool exposed = (part.Kind is SectionKind or HatchKind) && TruckSnowRoof.Receives(part.TextureName, part.Alpha);
            foreach (ref MeshVertex v in vertices.Slice(part.BaseVertex, part.VertexCount))
                v.BeltOrRoof = exposed ? roof.Encode(v.Position) : -1f;
        }
    }

    private static bool TryStepUpload(GraphicsDevice graphics, VehicleGeometry geometry, (VehicleGeometry, bool, bool) key, bool wrecked, PreparedModelData data, out Model finished)
    {
        finished = null;
        if (!StagedUploads.TryGetValue(key, out StagedUpload staged))
        {
            var texArr = new KeyValuePair<string, VehicleTextureMips.PreparedTexture>[data.DecodedTextures.Count];
            int ti = 0;
            foreach (var kv in data.DecodedTextures) texArr[ti++] = kv;
            staged = new StagedUpload { Data = data, Model = new Model(), Textures = texArr, NextTexture = 0 };
            StagedUploads.Add(key, staged);
        }

        long budgetTicks = (long)(System.Diagnostics.Stopwatch.Frequency * 0.0012); // 1.2ms max GPU upload slice per frame
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            while (staged.NextTexture < staged.Textures.Length)
            {
                var kvp = staged.Textures[staged.NextTexture++];
                staged.Model.Textures.Add(kvp.Key, VehicleTextureMips.Upload(graphics, kvp.Value));
                if (staged.NextTexture < staged.Textures.Length &&
                    System.Diagnostics.Stopwatch.GetTimestamp() - t0 >= budgetTicks)
                    return false;
            }
            StagedUploads.Remove(key);
            finished = FinalizeUploadedModel(graphics, geometry, key, wrecked, staged.Data, staged.Model);
            return true;
        }
        catch
        {
            StagedUploads.Remove(key);
            staged.Model?.Dispose();
            throw;
        }
    }

    private static Model UploadPreparedModel(GraphicsDevice graphics, VehicleGeometry geometry, (VehicleGeometry, bool, bool) key, bool wrecked, PreparedModelData data)
    {
        Model model = new();
        try
        {
            foreach (KeyValuePair<string, VehicleTextureMips.PreparedTexture> kvp in data.DecodedTextures)
                model.Textures.Add(kvp.Key, VehicleTextureMips.Upload(graphics, kvp.Value));
            return FinalizeUploadedModel(graphics, geometry, key, wrecked, data, model);
        }
        catch { model.Dispose(); throw; }
    }

    private static Model FinalizeUploadedModel(GraphicsDevice graphics, VehicleGeometry geometry, (VehicleGeometry, bool, bool) key, bool wrecked, PreparedModelData data, Model model)
    {
        try
        {
            if (data.PackedVertices is { Length: > 0 } && data.PackedIndices is { Length: > 0 })
            {
                model.SharedBuffer = new VertexBuffer(graphics, typeof(MeshVertex), data.PackedVertices.Length, BufferUsage.WriteOnly);
                model.SharedBuffer.SetData(data.PackedVertices);
                model.SharedIndices = new IndexBuffer(graphics, IndexElementSize.SixteenBits, data.PackedIndices.Length, BufferUsage.WriteOnly);
                model.SharedIndices.SetData(data.PackedIndices);
            }
            model.Lenses = data.Lenses;
            ReadOnlySpan<PreparedPart> srcParts = CollectionsMarshal.AsSpan(data.Parts);
            for (int i = 0; i < srcParts.Length; i++)
            {
                PreparedPart src = srcParts[i];
                if (!model.Textures.TryGetValue(src.TextureName, out Texture2D tex))
                {
                    tex = new Texture2D(graphics, 1, 1); tex.SetData(SolidWhitePixel); model.Textures.Add(src.TextureName, tex);
                }
                Part part = new()
                {
                    Kind = src.Kind,
                    Wheel = src.Wheel,
                    Pivot = src.Pivot,
                    Alpha = src.Alpha,
                    Count = src.Count,
                    VertexCount = src.VertexCount,
                    IndexCount = src.IndexCount,
                    Section = src.Section,
                    Blade = src.Blade,
                    Texture = tex,
                    VertexAlbedo = src.VertexAlbedo,
                    Min = src.Min,
                    Max = src.Max,
                    WheelRadius = src.WheelRadius,
                    Source = src.Source
                };
                if (src.IsIndexed && src.IndexCount > 0)
                { part.Buffer = model.SharedBuffer; part.Indices = model.SharedIndices; part.BaseVertex = src.BaseVertex; part.StartIndex = src.StartIndex; part.OwnsBuffers = false; }
                else if (src.Source is { Length: > 0 })
                { part.Buffer = new VertexBuffer(graphics, typeof(MeshVertex), src.Source.Length, BufferUsage.WriteOnly); part.Buffer.SetData(src.Source); }
                model.Parts.Add(part);
            }

            if (geometry.IsRotorcraft) { AddRotorDiscs(graphics, model, geometry); AddStores(graphics, model, geometry); }
            var texIds = new Dictionary<Texture2D, int>(model.Textures.Count);
            int nextTexId = 0;
            ReadOnlySpan<Part> parts = CollectionsMarshal.AsSpan(model.Parts);
            for (int i = 0; i < parts.Length; i++)
            {
                Part p = parts[i];
                int texId = 0;
                if (p.Texture != null && !texIds.TryGetValue(p.Texture, out texId)) texIds.Add(p.Texture, texId = nextTexId++);
                p.SortKey = (texId << 8) | ((p.Kind & 0x3F) << 2) | (p.VertexAlbedo ? 1 : 0);
            }

            model.Picture = Enclose(model, geometry);
            if (!model.Picture.Valid) throw new InvalidDataException("mesh has no bounds: " + geometry.Name);
            Models.Add(key, model);
            if (!wrecked || !PictureReach.ContainsKey(geometry)) PictureReach[geometry] = model.Picture.ReachMetres / (geometry.NominalScale * .01f);
            return model;
        }
        catch { model.Dispose(); throw; }
    }

    private static Model Load(GraphicsDevice graphics, VehicleGeometry geometry) => LoadModel(graphics, geometry, false);

    private static Model LoadModel(GraphicsDevice graphics, VehicleGeometry geometry, bool wrecked)
    {
        EnsureGraphicsDevice(graphics);
        (string file, bool lod) = ResolveMeshPath(geometry, wrecked);
        var key = (geometry, lod, wrecked);
        if (Models.TryGetValue(key, out Model existing)) return existing;
        PreparedModelData data = PendingLoads.Remove(key, out Task<PreparedModelData> task)
            ? task.GetAwaiter().GetResult()
            : PrepareModelCpu(file, geometry);
        return UploadPreparedModel(graphics, geometry, key, wrecked, data);
    }

    // Keep the task closure off the cache-hit path, including every wheel pose update.
    private static Task<PreparedModelData> ScheduleModel(string file, VehicleGeometry geometry) =>
        Task.Run(() => PrepareModelCpu(file, geometry));

    private static bool TryAcquireModel(GraphicsDevice graphics, VehicleGeometry geometry, bool wrecked, bool isLocal, out Model model)
    {
        EnsureGraphicsDevice(graphics);
        (string file, bool lod) = ResolveMeshPath(geometry, wrecked);
        var key = (geometry, lod, wrecked);
        if (Models.TryGetValue(key, out model)) return true;
        if (StagedUploads.TryGetValue(key, out StagedUpload staged))
        {
            if (TryStepUpload(graphics, geometry, key, wrecked, staged.Data, out model))
            {
                frameModelUploads++;
                return true;
            }
            model = null;
            return false;
        }
        if (!PendingLoads.TryGetValue(key, out Task<PreparedModelData> task))
        {
            PendingLoads.Add(key, ScheduleModel(file, geometry));
            if (!wrecked && geometry.WreckMeshFile != null)
            {
                (string wFile, bool wLod) = ResolveMeshPath(geometry, true);
                var wKey = (geometry, wLod, true);
                if (!Models.ContainsKey(wKey) && !PendingLoads.ContainsKey(wKey) && !StagedUploads.ContainsKey(wKey))
                    PendingLoads.Add(wKey, ScheduleModel(wFile, geometry));
            }
            model = null; return false;
        }
        if (!task.IsCompleted) { model = null; return false; }
        if (!task.IsFaulted && !isLocal && frameModelUploads >= MaxNonLocalModelUploadsPerFrame) { model = null; return false; }
        PendingLoads.Remove(key);
        PreparedModelData prepared = task.GetAwaiter().GetResult();
        if (TryStepUpload(graphics, geometry, key, wrecked, prepared, out model))
        {
            frameModelUploads++;
            return true;
        }
        model = null;
        return false;
    }

    private static VehiclePicture Enclose(Model model, VehicleGeometry geometry)
    {
        float units = geometry.NominalScale * .01f;
        ReadOnlySpan<Part> src = CollectionsMarshal.AsSpan(model.Parts);
        PicturePart[] parts = new PicturePart[src.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            Part p = src[i];
            bool hinged = p.Kind == HatchKind && (uint)p.Wheel < (uint)geometry.SeatCount;
            parts[i] = new PicturePart(new MeshArticulation.PartShape(p.Kind, p.Wheel, p.Pivot, p.Min, p.Max), TurretPart(p, geometry),
                hinged, hinged ? geometry.Seats[p.Wheel].Hinge : default, hinged ? geometry.Seats[p.Wheel].SlideTravel : 0f);
        }
        return VehiclePicture.Enclose(parts, new PictureRig(new Vector3(geometry.Gun.MountX * units, geometry.Gun.MountHeight * units, 0f),
            geometry.Gun.ElevationLimit, geometry.Gun.DepressionLimit, geometry.IsRotorcraft));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SupportsMesh(VehicleGeometry geometry, bool wrecked, bool turning) =>
        geometry.MeshFile != null && (geometry.Renderer == "mesh" || turning || (wrecked && geometry.WreckMeshFile != null));

    private static bool ContainsCandidate(Item item, int count)
    {
        ReadOnlySpan<Candidate> span = CollectionsMarshal.AsSpan(Candidates);
        for (int i = 0; i < count; i++) if (ReferenceEquals(span[i].Item, item)) return true;
        return false;
    }

    private static void Collect(Item item, VostokVehicleComponent tracked, Vector2? viewCenter, Rectangle view, float camZoom)
    {
        if (item is not { Removed: false, body.Enabled: true }) return;
        Frames.TryGet(item, out Frame frame);
        VehicleGeometry geometry = frame?.Geometry ?? tracked?.Spec.Geometry ?? VehicleGeometry.For(item);
        bool wrecked = VehicleCollisionPolicy.IsWreck(item);
        if (!SupportsMesh(geometry, wrecked, VehicleClientSettings.MeshTurning) || Failed.Contains((geometry, wrecked))) return;

        Vector2 pos = item.WorldPosition, listener = viewCenter ?? pos;
        float distSq = Vector2.DistanceSquared(listener, pos);
        float baseAcquire = geometry.IsRotorcraft ? MathF.Max(AcquireDistance, 16000f) : AcquireDistance;
        float reach = frame is { Ready: true } ? MathF.Max(ReleaseDistance, baseAcquire) : baseAcquire;
        bool isLocal = item.ID == VehicleOptics.LocalVehicleId;
        // Retain the entire warm set until it is complete. A distant vehicle
        // evicted after warm-up must never restart the round's loading pass.
        bool warming = roundWarmPending && frame is not { Ready: true };
        if (!isLocal && !roundWarmPending && distSq > reach * reach) return;
        Frames.Retain(item);

        float scaledRadius = GetBaseReach(geometry) * item.Scale;
        if (!isLocal && !warming && !FrameCulling.ViewportReaches(in view, pos, scaledRadius)) return;
        if (frame != null && Timing.TotalTime < frame.RetryAt) return;

        uint age = frame != null ? Math.Min(unchecked(frameClock - frame.LastRenderedFrame), 60u) : 60u;
        float speedSq = item.body.LinearVelocity.LengthSquared();
        if (!isLocal && frame is { Ready: true } && speedSq < 4f)
        {
            float px = scaledRadius * 2f * camZoom;
            if (age < (px < 90f ? 3u : px < 180f ? 2u : px < 280f ? 1u : 0u)) return;
        }

        int modelKey = HashCode.Combine(RuntimeHelpers.GetHashCode(geometry), wrecked);
        float priority = ((scaledRadius * scaledRadius) / (distSq + 10000f)) * (1f + Math.Min(speedSq * .02f, 2f)) * (1f + age * .15f);
        if (!float.IsFinite(priority)) priority = 0f;
        int cost = wrecked ? 1 : (geometry.CrewVisibleSeated || VehicleOptics.ThermalEnabled ? 3 : 2);
        Candidates.Add(new Candidate(item, geometry, tracked, wrecked, modelKey, priority, cost));
    }

    private static void Prepare(GraphicsDevice graphics)
    {
        CabinOverlays.Clear();
        VehicleBoardingOcclusion.BeginFrame();
        if (graphics == null || Screen.Selected is not GameScreen) return;
        EnsureGraphicsDevice(graphics);
        if (roundWarmPending) PrewarmRound(graphics);
        frameClock++;
        frameModelUploads = 0;
        Frames.Begin();
        Candidates.Clear();

        Camera cam = GameMain.GameScreen?.Cam;
        float camZoom = cam?.Zoom > 0f ? cam.Zoom : 1f;
        Vector2? viewCenter = cam != null ? cam.WorldViewCenter : GameMain.SoundManager?.ListenerPosition is { } loc ? new Vector2(loc.X, loc.Y) : null;
        Rectangle view = cam?.WorldView ?? Rectangle.Empty;

        for (int i = 0, n = Plugin.VehicleSlotCount; i < n; i++)
        {
            Item item = Plugin.VehicleAt(i);
            if (item == null) continue;
            VostokVehicleComponent tracked = Frames.TryGet(item, out Frame cached) && cached.Tracked != null && !item.Removed && ReferenceEquals(cached.Tracked.Item, item)
                ? cached.Tracked : item.GetComponent<VostokVehicleComponent>();
            if (tracked != null) Collect(item, tracked, viewCenter, view, camZoom);
        }
        int vehicleCount = Candidates.Count;
        foreach (VehicleWreckComponent wreck in VehicleWreckComponent.All)
            if (wreck?.Owner is { } owner && !ContainsCandidate(owner, vehicleCount)) Collect(owner, null, viewCenter, view, camZoom);

        Frames.End();
        if ((frameClock & 63u) == 0u) { TargetPool.TrimIdle(frameClock); TrimStaging(false); }

        int count = Candidates.Count;
        if (count == 0) { if (roundWarmPending) roundWarmPending = HasUnreadyRoundVehicles(); return; }

        using GraphicsStateGuard stateGuard = new(graphics, PreparedTargets);
        Vostok.Diagnostics.SnowLiveTrace.RenderState("vehicle.prepare.before", graphics);
        try
        {
            int localId = VehicleOptics.LocalVehicleId, write = 0;
            for (int i = 0; i < count; i++)
            {
                Candidate c = Candidates[i];
                if (c.Item.ID == localId) RenderCandidate(graphics, PreparedTargets, in c);
                else Candidates[write++] = c;
            }
            if ((count = write) == 0) { if (roundWarmPending) roundWarmPending = HasUnreadyRoundVehicles(); return; }

            int baseBudget = VehicleClientSettings.MeshQuality == 0 ? 2 : VehicleClientSettings.MeshQuality == 1 ? 4 : 8;
            int costBudget = baseBudget * 2, unready = 0;
            for (int i = 0; i < count; i++)
            {
                if (Frames.TryGet(Candidates[i].Item, out Frame known) && known.HasPicture) continue;
                if (unready != i) (Candidates[unready], Candidates[i]) = (Candidates[i], Candidates[unready]);
                unready++;
            }

            if (unready > 1) Candidates.Sort(0, unready, PriorityComparer.Instance);
            int urgentDone = 0, spentCost = 0;
            for (int i = 0; i < unready; i++)
            {
                if (urgentDone > 0 && spentCost + Candidates[i].Cost > costBudget) break;
                Candidate c = Candidates[i];
                RenderOutcome outcome = RenderCandidate(graphics, PreparedTargets, in c);
                if (outcome == RenderOutcome.Rendered) { spentCost += c.Cost; urgentDone++; }
                else if (outcome == RenderOutcome.Cached) urgentDone++;
            }

            int readyCount = count - unready, remainingUnits = Math.Max(0, baseBudget - urgentDone);
            if (readyCount > 0 && remainingUnits > 0)
            {
                if (readyCount > 1) Candidates.Sort(unready, readyCount, PriorityComparer.Instance);
                int slice = Math.Min(readyCount, remainingUnits * 2), selCount = 0;
                Span<int> sel = slice <= 64 ? stackalloc int[slice] : new int[slice];
                workBudget.Begin(slice, remainingUnits);
                while (workBudget.Take(out int idx)) sel[selCount++] = unready + idx;
                for (int i = 1; i < selCount; i++)
                {
                    int idx = sel[i], key = Candidates[idx].ModelKey, j = i - 1;
                    while (j >= 0 && Candidates[sel[j]].ModelKey > key) { sel[j + 1] = sel[j]; j--; }
                    sel[j + 1] = idx;
                }
                for (int i = 0; i < selCount; i++) { Candidate c = Candidates[sel[i]]; RenderCandidate(graphics, PreparedTargets, in c); }
            }
        }
        finally
        {
            Candidates.Clear();
            Vostok.Diagnostics.SnowLiveTrace.RenderState("vehicle.prepare.after", graphics);
            if (roundWarmPending) roundWarmPending = HasUnreadyRoundVehicles();
        }
    }

    private static bool psoWarmed;

    /// <summary>
    /// Pre-loads shaders, pre-uploads active bovc4310 models, pre-populates pooled Color/Cabin/Shadow/Staging RTs,
    /// and warms DX11 pipeline states. Measure cold-start cost separately.
    /// </summary>
    internal static void PrewarmRound(GraphicsDevice graphics)
    {
        if (graphics == null || graphics.IsDisposed) return;
        EnsureGraphicsDevice(graphics);

        bool anyTruck = false;
        string pkgRoot = null;
        for (int i = 0, n = Plugin.VehicleSlotCount; i < n; i++)
        {
            Item item = Plugin.VehicleAt(i);
            if (item is not { Removed: false, body.Enabled: true }) continue;
            if (item.Prefab.Identifier != "bovc4310") continue;
            anyTruck = true;
            pkgRoot ??= VehicleModelCatalog.PackageRoot(item.Prefab.ContentPackage.Dir);
            VehicleGeometry geometry = VehicleGeometry.For(item);
            if (Failed.Contains((geometry, false))) continue;
            try
            {
                Model model = LoadModel(graphics, geometry, false);
                if (model != null)
                {
                    int quality = VehicleClientSettings.MeshQuality;
                    int divisor = quality <= 0 ? 2 : 1;
                    int width = PictureResolution.Extent(model.Picture.Width, divisor);
                    int height = PictureResolution.Extent(model.Picture.Height, divisor);
                    var pass = PicturePass.Plan(width, height, quality, true, false, false);
                    TargetPool.Warm(graphics, pass.Output, 3);
                    int shadowQuality = VehicleClientSettings.ShadowQuality;
                    if (shadowQuality > 0)
                    {
                        int shadowRes = PictureResolution.ShadowExtent(width, height, shadowQuality, 0);
                        RenderTarget2D sh = ShadowPool.Rent(graphics, shadowRes);
                        ShadowPool.Return(ref sh, graphics);
                    }
                }
            }
            catch (Exception ex)
            {
                Vostok.Core.ModLog.Once($"PrewarmRound skipped for {geometry.Name}: {ex.Message}");
            }
        }

        if (!anyTruck) return;

        EnsureSurface(graphics, pkgRoot);
        if (!psoWarmed && surface?.Effect is { IsDisposed: false } && pictureAlphaEffect is { IsDisposed: false })
        {
            psoWarmed = true;
            using GraphicsStateGuard guard = new(graphics, PreparedTargets);
            try
            {
                RenderTarget2D tinyColor = TargetPool.Rent(graphics, new TargetSpec(64, 64, false, 0, DepthFormat.Depth24));
                RenderTarget2D tinyResolve = TargetPool.Rent(graphics, new TargetSpec(64, 64, false, 0, DepthFormat.None));
                RenderTarget2D tinyShadow = ShadowPool.Rent(graphics, 64);
                try
                {
                    straightAlpha ??= new BlendState { ColorSourceBlend = Blend.SourceAlpha, ColorDestinationBlend = Blend.InverseSourceAlpha, AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.InverseSourceAlpha };
                    MeshVertex[] tri =
                    {
                        new() { Position = new(-0.1f, -0.1f, 0f), Normal = Vector3.UnitZ, UV = Vector2.Zero, Occlusion = Color.White },
                        new() { Position = new(0.1f, -0.1f, 0f), Normal = Vector3.UnitZ, UV = Vector2.UnitX, Occlusion = Color.White },
                        new() { Position = new(0f, 0.1f, 0f), Normal = Vector3.UnitZ, UV = Vector2.UnitY, Occlusion = Color.White }
                    };
                    graphics.RasterizerState = RasterizerState.CullNone;
                    graphics.DepthStencilState = DepthStencilState.Default;
                    graphics.BlendState = straightAlpha;
                    graphics.SetRenderTarget(tinyShadow);
                    graphics.Clear(Color.White);
                    surface.Effect.CurrentTechnique = surface.DepthTechnique;
                    surface.World.SetValue(Matrix.Identity);
                    surface.WorldViewProjection.SetValue(Matrix.Identity);
                    surface.Albedo?.SetValue(tinyResolve);
                    surface.DepthTechnique.Passes[0].Apply();
                    graphics.DrawUserPrimitives(PrimitiveType.TriangleList, tri, 0, 1);

                    graphics.SetRenderTarget(tinyColor);
                    graphics.Clear(Color.Transparent);
                    surface.Effect.CurrentTechnique = surface.SurfaceTechnique;
                    surface.ShadowMap?.SetValue(tinyShadow);
                    surface.ShadowEnabled?.SetValue(0f);
                    surface.Tint?.SetValue(new Vector4(1f, 1f, 1f, 0.5f));
                    surface.MaterialParams?.SetValue(new Vector4(0.05f, 0.06f, 0.96f, 0.14f));
                    surface.SurfaceTechnique.Passes[0].Apply();
                    graphics.DrawUserPrimitives(PrimitiveType.TriangleList, tri, 0, 1);

                    graphics.SetRenderTarget(tinyResolve);
                    graphics.BlendState = BlendState.Opaque;
                    graphics.DepthStencilState = DepthStencilState.None;
                    graphics.SamplerStates[0] = SamplerState.PointClamp;
                    pictureAlphaInput?.SetValue(tinyColor);
                    pictureAlphaEffect.CurrentTechnique.Passes[0].Apply();
                    graphics.DrawUserPrimitives(PrimitiveType.TriangleStrip, PictureQuad, 0, 2);
                    pictureAlphaInput?.SetValue((Texture2D)null);
                }
                finally
                {
                    TargetPool.Return(ref tinyColor);
                    TargetPool.Return(ref tinyResolve);
                    ShadowPool.Return(ref tinyShadow, graphics);
                }
            }
            catch (Exception ex) { Vostok.Core.ModLog.Once($"PSO warm-up failed: {ex.Message}"); }
        }
    }

    private static RenderOutcome RenderCandidate(GraphicsDevice graphics, RenderTargetSnapshot targets, in Candidate candidate)
    {
        Item item = candidate.Item;
        using var cost = item.Prefab.Identifier == "bovc4310" ? Diagnostics.FrameCosts.Truck.Measure() :
            candidate.Tracked?.Rotor != null ? Diagnostics.FrameCosts.Helicopter.Measure() : default;
        VehicleGeometry geometry = candidate.Geometry;
        VostokVehicleComponent tracked = candidate.Tracked;
        bool wrecked = candidate.Wrecked, isLocal = item.ID == VehicleOptics.LocalVehicleId;
        Frames.TryGet(item, out Frame frame);

        try
        {
            if (!TryAcquireModel(graphics, geometry, wrecked, isLocal, out Model model)) return RenderOutcome.Deferred;
            if (frame != null && frame.Wrecked != wrecked)
                Frames.Replace(item, frame = new Frame { Owner = item, Wrecked = wrecked, Geometry = geometry, Tracked = tracked });

            int quality = VehicleClientSettings.MeshQuality;
            bool isWheeledTruck = item.Prefab.Identifier == "bovc4310";
            float zoom = GameMain.GameScreen?.Cam?.Zoom ?? 1f;
            int divisor = isWheeledTruck
                ? (quality <= 0 ? 2 : 1)
                : PictureResolution.Select(item.Scale / geometry.NominalScale * zoom, frame?.ResolutionDivisor ?? 0);
            int width = PictureResolution.Extent(model.Picture.Width, divisor), height = PictureResolution.Extent(model.Picture.Height, divisor);

            float ssThresh = frame?.Supersampled == true ? 0.62f : 0.72f;
            bool supersample = !isWheeledTruck && Vostok.Core.VisualSettings.AllowVehicleSupersampling && quality >= 2 && (isLocal || zoom >= ssThresh) && width * 2 <= MaxTargetExtent && height * 2 <= MaxTargetExtent;
            if (supersample) { width *= 2; height *= 2; }

            if (frame == null) Frames.Replace(item, frame = new Frame { Owner = item, Wrecked = wrecked, Geometry = geometry, Tracked = tracked });
            frame.BindModel(model);
            frame.Supersampled = supersample; frame.Geometry = geometry; frame.Tracked = tracked;
            if (frame.Visual == null || frame.Visual.Removed) frame.Visual = item.GetComponent<VostokVehicleVisualComponent>();
            frame.Picture = model.Picture; frame.ResolutionDivisor = divisor; frame.Ready = false;

            item.body.UpdateDrawPosition();
            // The color target is built before Item.Draw. Register against
            // this frame's interpolated transform before hashing the wheel poses.
            if (tracked?.Spec.Wheeled != null && frame.Visual != null)
                frame.Visual.MeshMotion.RegisterSnowContacts(item, in tracked.Spec);
            if (tracked != null)
            {
                PrepareDamage(graphics, model, item, tracked, geometry, frame);
                if (!geometry.IsRotorcraft) PrepareTracks(graphics, model, item, tracked, geometry, frame);
            }
            ulong signature = PrepareSurface(graphics, model, item, tracked, frame, width, height, out bool translucent);
            translucent &= pictureAlphaEffect != null;
            PrepareCabin(item, tracked, geometry, frame);
            PicturePass color = PicturePass.Plan(width, height, quality, isWheeledTruck, translucent, false);
            ulong colorKey = Mix(signature, (uint)color.GeometrySamples);
            bool didGpu = frame.EnsureLayers(graphics, color.Output) || frame.RenderedSignature != colorKey;
            if (didGpu)
            {
                Render(graphics, model, geometry, frame.EngineTemperature, frame.BarrelTemperature,
                    frame, frame.Target, geometryMsaa: color.GeometrySamples);
                frame.RenderedSignature = colorKey;
            }
            if (VehicleOptics.ThermalEnabled)
            {
                PicturePass heat = PicturePass.Plan(width, height, quality, isWheeledTruck, translucent, true);
                ulong heatKey = Mix(Mix(signature, (uint)heat.GeometrySamples),
                    Bits(MathF.Round(frame.EngineTemperature), MathF.Round(frame.BarrelTemperature)));
                if (TargetPool.Ensure(graphics, ref frame.Heat, heat.Output) || frame.HeatSignature != heatKey)
                {
                    Render(graphics, model, geometry, frame.EngineTemperature, frame.BarrelTemperature,
                        frame, frame.Heat, true, heat.GeometrySamples);
                    frame.HeatSignature = heatKey;
                    didGpu = true;
                }
            }
            else
            {
                TargetPool.Return(ref frame.Heat);
                frame.HeatSignature = 0;
            }

            frame.Ready = true; frame.LastRenderedFrame = frameClock;
            ReportFirstPicture(item, model, frame);
            return didGpu ? RenderOutcome.Rendered : RenderOutcome.Cached;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            targets.Restore(graphics);
            if (error is InvalidDataException or FileNotFoundException or DirectoryNotFoundException) Failed.Add((geometry, wrecked));
            Frames.Replace(item, new Frame { Owner = item, Wrecked = wrecked, Geometry = geometry, Tracked = tracked, RetryAt = Timing.TotalTime + ResourceRetrySeconds });
            Vostok.Core.ModLog.Error($"mesh render failed for {geometry.Name} ({item.ID}): {error.Message}");
            return RenderOutcome.Deferred;
        }
    }

    private static void PrepareCabin(Item item, VostokVehicleComponent tracked, VehicleGeometry geometry, Frame frame)
    {
        Span<Vector3> seats = stackalloc Vector3[VehicleSeats.Max];
        Span<byte> indices = stackalloc byte[VehicleSeats.Max];
        int occupied = 0;
        bool movingPlane = false;
        if (geometry.CrewVisibleSeated)
        {
            ulong traversing = tracked?.Interaction.HasTraversal == true ? VehicleBoardingService.ActiveSeatMask(item) : 0UL;
            float scale = geometry.NominalScale * .01f;
            for (int seat = 0, n = Math.Min(geometry.SeatCount, VehicleSeats.Max); seat < n; seat++)
                if ((seat < 64 && ((traversing >> seat) & 1UL) != 0UL) || VostokVehicleRiderComponent.Occupant(item, seat) is { Removed: false })
                {
                    indices[occupied] = (byte)seat;
                    Vector2 local = VostokVehicleRiderComponent.SeatLocal(item, seat);
                    Vector3 point = new Vector3(local.X, local.Y, geometry.Seats[seat].SeatDepth) * scale;
                    if (tracked?.Interaction.Cabin != null && (traversing & (1UL << seat)) != 0)
                    {
                        movingPlane = true;
                    var actor = VehicleBoardingService.Traversing(item, seat);
                        point = VehicleBoardingOcclusion.TruckPlane(item, actor, seat, point);
                    }
                    seats[occupied++] = point;
                }
        }

        Span<float> planes = stackalloc float[VehicleSeats.Max];
        Span<byte> bands = stackalloc byte[VehicleSeats.Max];
        int count = 0;
        if (occupied > 0) { Matrix orientation = Orientation(item, tracked, null); count = CabinDepth.Plan(seats[..occupied], in orientation, planes, bands, movingPlane); }

        Span<byte> mapped = stackalloc byte[VehicleSeats.Max];
        mapped.Fill(byte.MaxValue);
        for (int i = 0; i < occupied; i++) mapped[indices[i]] = bands[i];

        if (count != frame.CabinCount || !planes[..count].SequenceEqual(frame.CabinPlanes.AsSpan(0, count)) || !mapped.SequenceEqual(frame.CabinBands))
            frame.RenderedSignature = 0;
        planes[..count].CopyTo(frame.CabinPlanes);
        mapped.CopyTo(frame.CabinBands);
        frame.CabinCount = count;

    }

    private static Vector3 SeatPosition(Item item, VehicleGeometry geometry, int seat)
    {
        Vector2 local = VostokVehicleRiderComponent.SeatLocal(item, seat);
        return new Vector3(local.X, local.Y, geometry.Seats[seat].SeatDepth) * (geometry.NominalScale * .01f);
    }

    private static void Temperatures(Item item, VostokVehicleComponent tracked, out float engine, out float barrel)
    {
        engine = tracked?.EngineTemperatureC ?? 30f; barrel = tracked?.BarrelTemperatureC ?? 30f;
        if (VehiclePresentationChannel.TryGet(item.ID, out VehiclePresentationState state)) { engine = state.EngineTemperatureC; barrel = state.BarrelTemperatureC; }
    }

    private static void PrepareDamage(GraphicsDevice graphics, Model model, Item item, VostokVehicleComponent tracked, Frame frame) =>
        PrepareDamage(graphics, model, item, tracked, frame.Geometry ?? VehicleGeometry.For(item), frame);

    private static void PrepareDamage(GraphicsDevice graphics, Model model, Item item, VostokVehicleComponent tracked, VehicleGeometry geometry, Frame frame)
    {
        VehicleModuleState modules = tracked.Modules;
        if (GameMain.NetworkMember != null && VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote)) modules = remote;
        ObserveAddOns(item, tracked, modules, frame);

        uint repairHash = 2166136261u;
        ReadOnlySpan<VehicleDamageMark> marks = tracked.Decals.Marks;
        for (int n = 0; n < marks.Length; n++) repairHash = (repairHash ^ ((uint)n * 2u + (modules.Health(marks[n].Module) >= .98f ? 1u : 0u))) * 16777619u;
        if (frame.DamagePrepared && frame.DecalRevision == tracked.Decals.Revision && frame.ModuleRevision == repairHash) return;

        frame.DamagePrepared = true; frame.DecalRevision = tracked.Decals.Revision; frame.ModuleRevision = repairHash;
        float units = geometry.NominalScale * .01f;
        Span<ActiveHoleMark> active = stackalloc ActiveHoleMark[Math.Min(marks.Length, MaxActiveDamageMarks)];
        int activeCount = 0;
        for (int n = 0; n < marks.Length && activeCount < active.Length; n++)
        {
            ref readonly VehicleDamageMark m = ref marks[n];
            if (!m.Penetration || modules.Health(m.Module) >= .98f) continue;
            active[activeCount++] = new ActiveHoleMark { X = m.Local.X * units, Y = m.Local.Y * units, Radius = MathF.Max(.025f, m.Size * units * .8f), GunAttached = m.GunAttached };
        }

        bool anyChanged = false;
        ReadOnlySpan<Part> parts = CollectionsMarshal.AsSpan(model.Parts);
        for (int p = 0; p < parts.Length; p++)
        {
            Part part = parts[p];
            if (part.Kind is WheelKind or HatchKind or ExcludedDamageKind or TrackBeltKind) continue;

            ref int prevCount = ref CollectionsMarshal.GetValueRefOrAddDefault(frame.HoleCounts, part, out _);
            if (activeCount == 0 && prevCount == 0) continue;

            ref Vector4[] holes = ref CollectionsMarshal.GetValueRefOrAddDefault(frame.DamageHoles, part, out _);
            holes ??= new Vector4[MaxDamageHolesPerPart];
            int count = 0;
            bool partChanged = false;
            if (activeCount > 0)
            {
                bool isGun = part.Kind is GunBarrelKind or GunMantletKind;
                float minX = part.Min.X, maxX = part.Max.X, minY = part.Min.Y, maxY = part.Max.Y, pivX = part.Pivot.X, pivY = part.Pivot.Y;
                for (int n = 0; n < activeCount && count < holes.Length; n++)
                {
                    ref readonly ActiveHoleMark m = ref active[n];
                    if (m.GunAttached != isGun) continue;
                    float hx = isGun ? pivX - m.X : -m.X, hy = isGun ? pivY + m.Y : -m.Y, r = m.Radius;
                    if (hx + r < minX || hx - r > maxX || hy + r < minY || hy - r > maxY) continue;
                    Vector4 hole = new(hx, hy, r, 0f);
                    if (count >= prevCount || holes[count] != hole) partChanged = true;
                    holes[count++] = hole;
                }
            }
            if (prevCount != count) { partChanged = true; if (prevCount > count) Array.Clear(holes, count, prevCount - count); prevCount = count; }
            anyChanged |= partChanged;
        }
        if (anyChanged) frame.RenderedSignature = frame.HeatSignature = 0;
    }

    private static void ObserveAddOns(Item item, VostokVehicleComponent tracked, VehicleModuleState modules, Frame frame)
    {
        ulong lost = modules.AddOnLost, damaged = modules.AddOnDamaged;
        if (frame.AddOnsKnown && (lost & ~frame.AddOnLost) is var fresh and not 0) VehicleAddOnDebris.Shed(item, tracked, fresh);
        frame.AddOnLost = lost; frame.AddOnDamaged = damaged; frame.AddOnsKnown = true;
    }

    private static float AdvanceThrown(Item item, Frame frame, bool rightSide) =>
        AdvanceThrown(item, frame.Tracked ?? item.GetComponent<VostokVehicleComponent>(), frame, rightSide);

    private static float AdvanceThrown(Item item, VostokVehicleComponent tracked, Frame frame, bool rightSide)
    {
        VehicleModuleState modules = tracked?.Modules;
        if (GameMain.NetworkMember != null && VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote)) modules = remote;
        if (modules == null) return 0f;

        int side = rightSide ? 1 : 0;
        bool thrown = modules.Health(rightSide ? VehicleModuleId.RightTrack : VehicleModuleId.LeftTrack) <= .05f;
        float dt = Math.Clamp((float)Timing.Step, 1f / 240f, .1f), target = thrown ? 1f : 0f, value = frame.TrackThrown[side];
        value = value < target ? MathF.Min(target, value + dt * (1f / 1.5f)) : MathF.Max(target, value - dt * (1f / .9f));
        if (thrown && !frame.TrackThrownFlag[side] && frame.Ready) VehicleTrackThrownEffects.Play(item, rightSide);
        frame.TrackThrownFlag[side] = thrown;
        return frame.TrackThrown[side] = value;
    }

    private static void PrepareTracks(GraphicsDevice graphics, Model model, Item item, Frame frame) =>
        PrepareTracks(graphics, model, item, frame.Tracked ?? item.GetComponent<VostokVehicleComponent>(), frame.Geometry ?? VehicleGeometry.For(item), frame);

    private static void PrepareTracks(GraphicsDevice graphics, Model model, Item item, VostokVehicleComponent tracked, VehicleGeometry geometry, Frame frame)
    {
        VostokVehicleVisualComponent presentation = frame.Visual is { Removed: false } ? frame.Visual : frame.Visual = item.GetComponent<VostokVehicleVisualComponent>();
        if (presentation == null) return;

        ref readonly TrackVisualMotion motion = ref presentation.MeshMotion;
        int links = geometry.LinkCount;
        float units = geometry.NominalScale * .01f, invLinks = links > 0 ? 1f / links : 0f, sign = geometry.Sprocket.X >= geometry.Idler.X ? 1f : -1f;
        float invLinkPitch = geometry.LinkPitch != 0f ? 1f / geometry.LinkPitch : 0f;
        Span<TrackSegment> segments = stackalloc TrackSegment[TrackGeometry.MaxSegmentCount];
        Span<Vector2> points = stackalloc Vector2[MaxTrackLinks];
        Span<float> angles = stackalloc float[MaxTrackLinks], factors = stackalloc float[MaxTrackLinks];
        Span<bool> sideAdvanced = stackalloc bool[2];
        Span<float> sideThrown = stackalloc float[2];

        ulong wheelHash = Mix(14695981039346656037UL, BitConverter.SingleToUInt32Bits(MathF.Round(motion.TrackTension * 500f)));
        if (motion.WheelOffsets != null)
            for (int i = 0; i < motion.WheelOffsets.Length; i++)
                wheelHash = Mix(wheelHash, BitConverter.SingleToUInt32Bits(MathF.Round(motion.WheelOffsets[i] * 250f)));
        if (motion.InterWheelOffsets != null)
            for (int i = 0; i < motion.InterWheelOffsets.Length; i++)
                wheelHash = Mix(wheelHash, BitConverter.SingleToUInt32Bits(MathF.Round(motion.InterWheelOffsets[i] * 250f)));

        ReadOnlySpan<Part> parts = CollectionsMarshal.AsSpan(model.Parts);
        for (int p = 0; p < parts.Length; p++)
        {
            Part part = parts[p];
            if (part.Kind != TrackBeltKind) continue;
            if (links is < 1 or > MaxTrackLinks) throw new InvalidDataException("too many track links");
            if (part.Source == null || part.Count <= 0) continue;

            ref Vector4[] poses = ref CollectionsMarshal.GetValueRefOrAddDefault(frame.TrackPoses, part, out _);
            ref VertexBuffer tbuf = ref CollectionsMarshal.GetValueRefOrAddDefault(frame.TrackBuffers, part, out _);
            bool rebuilt = false;
            if (poses == null || tbuf == null || tbuf.IsDisposed)
            {
                ref MeshVertex[] verts = ref CollectionsMarshal.GetValueRefOrAddDefault(frame.TrackVertices, part, out _);
                if (verts == null || verts.Length != part.Count * links)
                {
                    verts = new MeshVertex[part.Count * links];
                    for (int link = 0; link < links; link++)
                    {
                        int baseIdx = link * part.Count;
                        for (int v = 0; v < part.Count; v++) { MeshVertex vtx = part.Source[v]; vtx.BeltOrRoof = link; verts[baseIdx + v] = vtx; }
                    }
                }
                if (tbuf != null && !tbuf.IsDisposed) tbuf.Dispose();
                tbuf = new VertexBuffer(graphics, typeof(MeshVertex), verts.Length, BufferUsage.WriteOnly);
                tbuf.SetData(verts);
                poses ??= new Vector4[MaxTrackLinks];
                rebuilt = true;
            }

            bool rightSide = part.Pivot.Z > 0f;
            int side = rightSide ? 1 : 0;
            if (!sideAdvanced[side]) { sideAdvanced[side] = true; sideThrown[side] = AdvanceThrown(item, tracked, frame, rightSide); }
            float thrown = sideThrown[side];
            float rawPhase = motion.PhaseForSide(rightSide, geometry);
            ulong sideSig = Mix(Mix(wheelHash, BitConverter.SingleToUInt32Bits(MathF.Round(rawPhase * 200f))), BitConverter.SingleToUInt32Bits(MathF.Round(thrown * 500f)));
            if (!rebuilt && sideSig == frame.TrackSideSignature[side]) continue;
            frame.TrackSideSignature[side] = sideSig;

            int segCount = TrackGeometry.Build(geometry, motion.WheelOffsets, motion.InterWheelOffsets, (1f - motion.TrackTension) * 4f, segments, out float length, rightSide);
            float spacing = length * invLinks, phase = rawPhase * invLinkPitch * spacing;
            float ground = float.MinValue, groundAngle = 0f;

            for (int link = 0; link < links; link++)
            {
                TrackGeometry.Evaluate(segments, segCount, length, link * spacing + phase, out points[link], out angles[link]);
                if (points[link].Y > ground) { ground = points[link].Y; groundAngle = angles[link]; }
            }

            if (thrown <= 0f)
            {
                for (int link = 0; link < links; link++)
                { (float sa, float ca) = MathF.SinCos(angles[link]); poses[link] = new Vector4(points[link].X * units, -points[link].Y * units, ca, -sa); }
                continue;
            }

            float ribbon = length * .44f, hopScale = geometry.BeltRadius * .95f;
            for (int link = 0; link < links; link++)
            {
                float order = link * invLinks, f = Math.Clamp(thrown * 1.75f - order * .75f, 0f, 1f);
                factors[link] = f = f * f * (3f - 2f * f);
                Vector2 laid = new(geometry.Sprocket.X + sign * (.1f + order) * ribbon, ground + 1.5f + MathF.Sin(order * MathF.PI) * .45f * f);
                Vector2 pt = Vector2.Lerp(points[link], laid, f);
                pt.Y -= MathF.Sin(f * MathF.PI) * hopScale * (1f - order * .45f);
                points[link] = pt;
            }
            for (int link = 0; link < links; link++)
            {
                float f = factors[link], angle = angles[link];
                float targetAngle = links > 2 && link > 0 && link + 1 < links
                    ? MathF.Atan2(points[link + 1].Y - points[link - 1].Y, points[link + 1].X - points[link - 1].X) + MathF.Sin(link * 2.1f + 1f) * .14f * f
                    : groundAngle + MathF.Sin(link * 2.1f + 1f) * .18f * f;
                (float sa, float ca) = MathF.SinCos(MathHelper.WrapAngle(angle + MathHelper.WrapAngle(targetAngle - angle) * f));
                poses[link] = new Vector4(points[link].X * units, -points[link].Y * units, ca, -sa);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DrawGeometry(GraphicsDevice graphics, in DrawCommand command) => DrawGeometry(graphics, command.Part, command.Count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DrawGeometry(GraphicsDevice graphics, Part part, int count)
    {
        if (part.Indices != null && part.Kind != TrackBeltKind)
        {
            int tri = part.IndexCount / 3;
            if (tri <= 0) return;
            graphics.Indices = part.Indices;
            graphics.DrawIndexedPrimitives(PrimitiveType.TriangleList, part.BaseVertex, part.StartIndex, tri);
        }
        else if (count >= 3) graphics.DrawPrimitives(PrimitiveType.TriangleList, 0, count / 3);
    }

    private static void Render(
        GraphicsDevice graphics, Model model, VehicleGeometry shading, float engineTemperature, float barrelTemperature,
        Frame frame, RenderTarget2D target, bool thermal = false, int geometryMsaa = 0)
    {
        if (surface == null) throw new InvalidOperationException("surface shader not ready");

        int cmdCount = frame.Commands.Count;
        if (commandScratch.Length < cmdCount) Array.Resize(ref commandScratch, Math.Max(cmdCount, commandScratch.Length * 2));

        VehiclePicture picture = frame.Picture;
        Matrix viewProj = Matrix.CreateLookAt(new Vector3(0f, picture.Centre, 18f), new Vector3(0f, picture.Centre, 0f), Vector3.Up)
            * Matrix.CreateOrthographic(picture.Width / VehiclePicture.PixelsPerMetre, picture.Height / VehiclePicture.PixelsPerMetre, .1f, 40f);

        int layers = !thermal && frame.CabinCount > 0 ? frame.CabinCount + 1 : 0;
        int[] rentedOpaque = cmdCount > 256 ? ArrayPool<int>.Shared.Rent(cmdCount) : null;
        int[] rentedTranslucent = cmdCount > 256 ? ArrayPool<int>.Shared.Rent(cmdCount) : null;
        Span<int> opaqueIdx = rentedOpaque != null ? rentedOpaque.AsSpan(0, cmdCount) : stackalloc int[cmdCount];
        Span<int> translucentIdx = rentedTranslucent != null ? rentedTranslucent.AsSpan(0, cmdCount) : stackalloc int[cmdCount];

        RenderTarget2D staging = null;
        try
        {
            float charredFactor = frame.Charred == 0 ? 0f : .22f + .78f * (1f - MathF.Exp(-frame.Charred * .22f));
            CompileCommands(frame, in viewProj, engineTemperature, barrelTemperature, thermal, layers > 0, shading.IsRotorcraft, charredFactor,
                opaqueIdx, translucentIdx, out int opaqueCount, out int translucentCount);

            for (int i = 1; i < opaqueCount; i++)
            {
                int keyIdx = opaqueIdx[i], key = commandScratch[keyIdx].SortKey, j = i - 1;
                while (j >= 0 && commandScratch[opaqueIdx[j]].SortKey > key) { opaqueIdx[j + 1] = opaqueIdx[j]; j--; }
                opaqueIdx[j + 1] = keyIdx;
            }

            straightAlpha ??= new BlendState { ColorSourceBlend = Blend.SourceAlpha, ColorDestinationBlend = Blend.InverseSourceAlpha, AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.InverseSourceAlpha };

            graphics.RasterizerState = RasterizerState.CullNone;
            graphics.SamplerStates[0] = AnisoWrap;
            surface.Effect.CurrentTechnique = surface.SurfaceTechnique;
            surface.LightViewProjection.SetValue(frame.LightProjection);
            bool hasShadow = frame.Shadow is { IsDisposed: false };
            Texture2D shadowMap = hasShadow ? frame.Shadow : (model.Parts.Count > 0 ? model.Parts[0].Texture : null);
            if (shadowMap != null) surface.ShadowMap.SetValue(shadowMap);
            surface.LightDirection.SetValue(frame.LightDirection);
            surface.LightColor.SetValue(frame.LightColor);
            surface.AmbientColor.SetValue(frame.Ambient);
            surface.SkyAmbient?.SetValue(frame.SkyAmbient);
            surface.GroundBounce?.SetValue(frame.GroundBounce);
            surface.EyePosition.SetValue(new Vector3(0f, 1f, 18f));
            surface.ShadowEnabled.SetValue(hasShadow ? 1f : 0f);
            surface.ShadowQuality.SetValue((float)VehicleClientSettings.ShadowQuality);
            surface.ShadowTexel.SetValue(new Vector2(1f / Math.Max(1, frame.ShadowResolution)));
            surface.LightSize.SetValue(150f);
            surface.NormalBias.SetValue(.003f);
            surface.Thermal.SetValue(thermal ? 1f : 0f);
            surface.Charred.SetValue(charredFactor);
            surface.GroundHeight.SetValue(VehicleGroundShading.Height(shading.SweepLower, shading.NominalScale));
            surface.OcclusionHeight.SetValue(VehicleGroundShading.Occlusion(shading.HullHeight, shading.NominalScale));
            if (frame.Snow != null)
            {
                surface.SnowArches.SetValue(frame.Snow.Arches);
                surface.WheelSnowField?.SetValue(frame.Snow.EnsureTexture(graphics));
            }
            surface.BodySnow?.SetValue(frame.BodySnow);
            surface.VehicleIcing?.SetValue(frame.VehicleIcing);
            surface.LocalLightPos?.SetValue(frame.LocalLightPos);
            surface.LocalLightCol?.SetValue(frame.LocalLightCol);

            Vector2 defaultSlice = new(-10000f, 10000f);
            surface.DepthSlice.SetValue(defaultSlice);

            RenderPassState state = RenderPassState.Create();
            ReadOnlySpan<int> opaqueSpan = opaqueIdx[..opaqueCount], translucentSpan = translucentIdx[..translucentCount];

            if (pictureAlphaEffect != null && translucentCount > 0)
                staging = AcquireStaging(graphics, new TargetSpec(target.Width, target.Height, false, Math.Max(geometryMsaa, target.MultiSampleCount), DepthFormat.Depth24));

            if (layers > 0)
            {
                Vector2 firstSlice = CabinDepth.Slice(frame.CabinPlanes, frame.CabinCount, 0);
                bool cullZ = firstSlice.X < -1000f && firstSlice.X <= firstSlice.Y;
                for (int layer = 0; layer < layers; layer++)
                {
                    Vector2 slice = layer == 0 ? firstSlice : CabinDepth.Slice(frame.CabinPlanes, frame.CabinCount, layer);
                    graphics.SetRenderTarget(staging ?? frame.ColorLayers[layer]);
                    graphics.Clear(Color.Transparent);
                    state.ResetBindings();
                    surface.DepthSlice.SetValue(slice);
                    RenderBucket(graphics, frame, opaqueSpan, false, DepthStencilState.Default, straightAlpha, ref state, cullZ, slice.X, slice.Y);
                    RenderBucket(graphics, frame, translucentSpan, false, DepthStencilState.DepthRead, straightAlpha, ref state, cullZ, slice.X, slice.Y);
                    if (staging != null) ResolvePicture(graphics, staging, frame.ColorLayers[layer]);
                }
            }
            else
            {
                graphics.SetRenderTarget(staging ?? target);
                graphics.Clear(Color.Transparent);
                state.ResetBindings();
                RenderBucket(graphics, frame, opaqueSpan, thermal, DepthStencilState.Default, straightAlpha, ref state, false, 0f, 0f);
                RenderBucket(graphics, frame, translucentSpan, thermal, DepthStencilState.DepthRead, straightAlpha, ref state, false, 0f, 0f);
                if (staging != null) ResolvePicture(graphics, staging, target);
            }
            surface.DepthSlice.SetValue(defaultSlice);
        }
        finally
        {
            if (rentedOpaque != null) ArrayPool<int>.Shared.Return(rentedOpaque);
            if (rentedTranslucent != null) ArrayPool<int>.Shared.Return(rentedTranslucent);
        }
    }

    private static void ResolvePicture(GraphicsDevice graphics, Texture2D premultiplied, RenderTarget2D target)
    {
        graphics.Textures[0] = null;
        graphics.SetRenderTarget(target);
        graphics.BlendState = BlendState.Opaque;
        graphics.DepthStencilState = DepthStencilState.None;
        graphics.SamplerStates[0] = SamplerState.PointClamp;
        pictureAlphaInput.SetValue(premultiplied);
        pictureAlphaEffect.CurrentTechnique.Passes[0].Apply();
        graphics.DrawUserPrimitives(PrimitiveType.TriangleStrip, PictureQuad, 0, 2);
        pictureAlphaInput.SetValue((Texture2D)null);
        graphics.Textures[0] = null;
        graphics.SamplerStates[0] = AnisoWrap;
        surface.Effect.CurrentTechnique = surface.SurfaceTechnique;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector4 ResolveMaterial(Part part, bool wrecked, bool aircraft, float snowCover, float snowMelt, float icing, float charred)
    {
        float metallic, roughness, clearcoat, detailScale;
        if (part.Alpha < .995f && part.Kind != (int)VehicleMeshPartKind.RotorDisc)
        {
            metallic = .05f; roughness = .05f; clearcoat = .96f; detailScale = .12f;
        }
        else if (part.Kind == WheelKind || part.Kind == (int)VehicleMeshPartKind.GearWheel)
        {
            metallic = 0f; roughness = .85f; clearcoat = .06f; detailScale = 1f;
        }
        else if (part.Kind is GunBarrelKind or GunMantletKind or EngineKind or ExhaustKind
            or (int)VehicleMeshPartKind.MachineGun or (int)VehicleMeshPartKind.RotorHub
            or (int)VehicleMeshPartKind.GearShockInner or (int)VehicleMeshPartKind.GearActuatorInner)
        {
            metallic = .84f; roughness = .28f; clearcoat = .16f; detailScale = .85f;
        }
        else if (part.Kind == TrackBeltKind)
        {
            metallic = .65f; roughness = .52f; clearcoat = .08f; detailScale = 1.15f;
        }
        else
        {
            metallic = aircraft ? .14f : .22f; roughness = aircraft ? .42f : .48f;
            clearcoat = aircraft ? .28f : .26f; detailScale = .75f;
        }

        if (wrecked)
        {
            roughness = Math.Clamp(roughness + .28f, .45f, .96f);
            metallic *= .45f;
            clearcoat = 0f;
        }
        if (charred > .01f)
        {
            float c = Math.Clamp(charred, 0f, 1f);
            metallic *= 1f - c * .65f;
            roughness = Math.Clamp(roughness + c * .36f, MathF.Min(roughness, .98f), .98f);
            clearcoat *= 1f - c;
        }

        float effIce = icing * (1f - Math.Clamp(snowMelt * 1.15f, 0f, 1f));
        if (effIce > .01f)
        {
            roughness = MathHelper.Lerp(roughness, .14f, effIce * .55f);
            clearcoat = MathF.Max(clearcoat, Math.Clamp(.35f + effIce * .58f, 0f, .95f));
            detailScale = MathHelper.Lerp(detailScale, .92f, effIce * .35f);
        }

        float effSnow = snowCover * (1f - Math.Clamp(snowMelt, 0f, 1f));
        if (effSnow > .01f)
        {
            metallic *= 1f - effSnow * .78f;
            roughness = MathHelper.Lerp(roughness, .91f, effSnow * .75f);
            clearcoat *= 1f - effSnow * .85f;
            detailScale = MathHelper.Lerp(detailScale, 1.35f, effSnow * .65f);
        }

        return new Vector4(metallic, roughness, clearcoat, detailScale);
    }

    private static void CompileCommands(
        Frame frame, in Matrix viewProj, float engineTemperature, float barrelTemperature, bool thermal, bool needZBounds, bool aircraft, float charred,
        Span<int> opaqueIdx, Span<int> translucentIdx, out int opaqueCount, out int translucentCount)
    {
        opaqueCount = translucentCount = 0;
        bool hasSnow = frame.Snow != null, hasBodySnow = frame.BodySnow.X > .01f, hasPrevWorld = false;
        bool truck = frame.Geometry?.Name == "c4310";
        Matrix prevWorld = default, prevWvp = default;
        Vector3 barrelCol = thermal ? VehicleThermalMask.HeatColor(barrelTemperature).ToVector3() : default;
        Vector3 engineCol = thermal ? VehicleThermalMask.HeatColor(engineTemperature).ToVector3() : default;
        Vector3 ambientCol = thermal ? VehicleThermalMask.HeatColor(10f + (engineTemperature - 10f) * .12f).ToVector3() : default;
        float engineMelt = frame.EngineMelt, barrelMelt = frame.BarrelMelt, bodySnowCover = frame.BodySnow.X, icing = frame.VehicleIcing;

        ReadOnlySpan<DrawCommand> commands = CollectionsMarshal.AsSpan(frame.Commands);
        for (int c = 0; c < commands.Length; c++)
        {
            ref readonly DrawCommand command = ref commands[c];
            Part part = command.Part;
            float alpha = part.Alpha * command.Fade, shade = part.Kind == TrackBeltKind ? TrackShade : HullShade;
            bool wheel = part.Kind == WheelKind;
            bool rotorDisc = part.Kind == MeshArticulation.RotorDisc;
            bool bodySnow = hasBodySnow && alpha >= .99f && !wheel && !rotorDisc && part.Kind is not (TrackBeltKind or SteeringRimKind);
            byte flags = (byte)((part.VertexAlbedo ? FlagVertexAlbedo : 0) | (wheel ? FlagWheelFixed : 0) |
                (wheel && hasSnow && (uint)part.Wheel < WheeledSnow.Axles ? FlagWheelSnow : 0) |
                (part.Kind == SectionKind && hasSnow ? FlagSnowArch : 0) |
                (bodySnow ? FlagBodySnow : 0) | (rotorDisc ? FlagRotorDisc : 0));

            Matrix wvp;
            if (hasPrevWorld && command.World == prevWorld) wvp = prevWvp;
            else { prevWorld = command.World; wvp = prevWvp = command.World * viewProj; hasPrevWorld = true; }

            float partMelt = part.Kind is EngineKind or ExhaustKind ? engineMelt
                : part.Kind is GunBarrelKind or GunMantletKind ? barrelMelt
                : part.Kind == MeshArticulation.RotorBlade || part.Kind == (int)VehicleMeshPartKind.RotorHub ? MathF.Max(engineMelt * .3f, command.RotorBlur.X * .85f)
                : engineMelt * .22f;

            ref CompiledCommand dst = ref commandScratch[c];
            dst.BodySnowMelt = partMelt;
            dst.World = command.World;
            dst.WorldViewProjection = wvp;
            dst.Tint = new Vector4(shade, shade, shade, alpha);
            dst.MaterialParams = ResolveMaterial(part, frame.Wrecked, aircraft, bodySnow && !truck ? bodySnowCover : 0f, partMelt, rotorDisc || truck ? 0f : icing, charred);
            dst.RotorBlur = command.RotorBlur; dst.RotorAnglesA = command.RotorAnglesA; dst.RotorAnglesB = command.RotorAnglesB;
            dst.ThermalColor = thermal ? (part.Kind == GunBarrelKind ? barrelCol : part.Kind is EngineKind or ExhaustKind ? engineCol : ambientCol) : default;
            if (wheel) { (float sinS, float cosS) = MathF.SinCos(-command.Spin); dst.WheelPivot = new(part.Pivot.X, part.Pivot.Y); dst.WheelSpin = new(cosS, sinS); dst.WheelRadius = part.WheelRadius; }
            dst.SortKey = part.SortKey; dst.Wheel = part.Wheel; dst.Count = command.Count;
            dst.Part = part; dst.Buffer = command.Buffer; dst.Albedo = part.Texture; dst.Flags = flags;

            if (needZBounds && part.Kind != TrackBeltKind && part.Min != part.Max)
            {
                Matrix m = command.World;
                Vector3 ctr = (part.Min + part.Max) * .5f, ext = (part.Max - part.Min) * .5f;
                float cz = ctr.X * m.M13 + ctr.Y * m.M23 + ctr.Z * m.M33 + m.M43;
                float rz = ext.X * MathF.Abs(m.M13) + ext.Y * MathF.Abs(m.M23) + ext.Z * MathF.Abs(m.M33) + .05f;
                dst.WorldMinZ = cz - rz; dst.WorldMaxZ = cz + rz;
            }
            else { dst.WorldMinZ = float.NegativeInfinity; dst.WorldMaxZ = float.PositiveInfinity; }

            if (command.Translucent) translucentIdx[translucentCount++] = c; else opaqueIdx[opaqueCount++] = c;
        }
    }

    private static void RenderBucket(
        GraphicsDevice graphics, Frame frame, ReadOnlySpan<int> indices, bool thermal,
        DepthStencilState depthState, BlendState blendState, ref RenderPassState state,
        bool cullZ, float sliceMinZ, float sliceMaxZ)
    {
        if (indices.IsEmpty) return;
        graphics.DepthStencilState = depthState;
        graphics.BlendState = blendState;

        for (int i = 0; i < indices.Length; i++)
        {
            ref readonly CompiledCommand cmd = ref commandScratch[indices[i]];
            if (cullZ && (cmd.WorldMaxZ < sliceMinZ || cmd.WorldMinZ > sliceMaxZ)) continue;

            Part part = cmd.Part;
            bool indexed = part.Indices != null && part.Kind != TrackBeltKind;
            int triCount = indexed ? part.IndexCount / 3 : cmd.Count / 3;
            if (cmd.Buffer == null || triCount <= 0) continue;

            if (!ReferenceEquals(state.Buffer, cmd.Buffer)) { state.Buffer = cmd.Buffer; graphics.SetVertexBuffer(state.Buffer); }
            if (indexed && !ReferenceEquals(state.Indices, part.Indices)) { state.Indices = part.Indices; graphics.Indices = state.Indices; }
            if (!state.HasWorld || cmd.World != state.World) { state.HasWorld = true; state.World = cmd.World; surface.World.SetValue(state.World); surface.WorldViewProjection.SetValue(cmd.WorldViewProjection); }
            if (!ReferenceEquals(state.Albedo, cmd.Albedo)) { state.Albedo = cmd.Albedo; surface.Albedo.SetValue(state.Albedo); }
            if (!state.HasTint || cmd.Tint != state.Tint) { state.HasTint = true; state.Tint = cmd.Tint; surface.Tint.SetValue(state.Tint); }
            if (!state.HasMaterialParams || cmd.MaterialParams != state.MaterialParams) { state.HasMaterialParams = true; state.MaterialParams = cmd.MaterialParams; surface.MaterialParams?.SetValue(state.MaterialParams); }

            byte diff = state.ChangeFlags(cmd.Flags);
            if (diff != 0)
            {
                if ((diff & FlagVertexAlbedo) != 0) surface.VertexAlbedo.SetValue((cmd.Flags & FlagVertexAlbedo) != 0 ? 1f : 0f);
                if ((diff & FlagWheelFixed) != 0) surface.WheelFixed.SetValue((cmd.Flags & FlagWheelFixed) != 0 ? 1f : 0f);
                if ((diff & FlagWheelSnow) != 0) surface.WheelSnowEnabled.SetValue((cmd.Flags & FlagWheelSnow) != 0 ? 1f : 0f);
                if ((diff & FlagSnowArch) != 0) surface.SnowArchEnabled.SetValue((cmd.Flags & FlagSnowArch) != 0 ? 1f : 0f);
                if ((diff & FlagBodySnow) != 0) surface.BodySnowEnabled?.SetValue((cmd.Flags & FlagBodySnow) != 0 ? 1f : 0f);
            }
            if ((cmd.Flags & FlagBodySnow) != 0 && (!state.HasBodySnowMelt || state.BodySnowMelt != cmd.BodySnowMelt))
            {
                state.HasBodySnowMelt = true; state.BodySnowMelt = cmd.BodySnowMelt;
                surface.BodySnow?.SetValue(new Vector4(frame.BodySnow.X, frame.BodySnow.Y, Math.Clamp(cmd.BodySnowMelt + frame.BodySnow.Z, 0f, 1f), frame.BodySnow.W));
            }
            if (!state.HasRotorBlur || cmd.RotorBlur != state.RotorBlur || cmd.RotorAnglesA != state.RotorAnglesA || cmd.RotorAnglesB != state.RotorAnglesB)
            {
                state.HasRotorBlur = true; state.RotorBlur = cmd.RotorBlur;
                state.RotorAnglesA = cmd.RotorAnglesA; state.RotorAnglesB = cmd.RotorAnglesB;
                surface.RotorBlur?.SetValue(state.RotorBlur);
                surface.RotorAnglesA?.SetValue(state.RotorAnglesA); surface.RotorAnglesB?.SetValue(state.RotorAnglesB);
            }
            if ((cmd.Flags & FlagWheelSnow) != 0 && state.SnowWheel != cmd.Wheel) { state.SnowWheel = cmd.Wheel; surface.WheelSnowRow?.SetValue(cmd.Wheel * (1f / 3f)); surface.WheelSnowBins?.SetValue(frame.Snow.Bins(cmd.Wheel)); surface.WheelSnowProfile?.SetValue(frame.Snow.Profile(cmd.Wheel)); }
            if ((cmd.Flags & FlagWheelFixed) != 0 && (!state.HasWheelParams || cmd.WheelPivot != state.WheelPivot || cmd.WheelSpin != state.WheelSpin || cmd.WheelRadius != state.WheelRadius))
            {
                state.HasWheelParams = true; state.WheelPivot = cmd.WheelPivot; state.WheelSpin = cmd.WheelSpin; state.WheelRadius = cmd.WheelRadius;
                surface.WheelPivot.SetValue(state.WheelPivot); surface.WheelSpin.SetValue(state.WheelSpin); surface.WheelRadius.SetValue(state.WheelRadius);
            }
            if (thermal && (!state.HasThermalColor || cmd.ThermalColor != state.ThermalColor))
            { state.HasThermalColor = true; state.ThermalColor = cmd.ThermalColor; surface.ThermalColor.SetValue(state.ThermalColor); }

            SetPlateMask(frame, part);
            // DX11 handles both paths in Surface. OpenGL uses the same cutoff in a dedicated technique.
            EffectTechnique technique = cmd.RotorBlur.W > .005f ? surface.RotorTechnique : surface.SurfaceTechnique;
            if (surface.Effect.CurrentTechnique != technique) surface.Effect.CurrentTechnique = technique;
            EffectPassCollection passes = technique.Passes;
            for (int ep = 0; ep < passes.Count; ep++)
            {
                passes[ep].Apply();
                if (indexed) graphics.DrawIndexedPrimitives(PrimitiveType.TriangleList, part.BaseVertex, part.StartIndex, triCount);
                else graphics.DrawPrimitives(PrimitiveType.TriangleList, 0, triCount);
            }
        }
    }

    private const int ContactSegments = 96;
    private static readonly VertexPositionColorTexture[] contact = new VertexPositionColorTexture[ContactSegments * 6];

    internal static void ProjectContact(GraphicsDevice graphics, Effect effect, Item item, Vector2 station)
    {
        if (!Frames.TryGet(item, out Frame frame) || !frame.HasPicture ||
            Weather.SnowRuntime.Field is not { } field) return;
        var texture = frame.Target;
        const float units = Weather.WeatherService.UnitsPerMetre;
        Vector2 origin = PictureOrigin(frame);
        Vector2 scale = PictureScale(frame, item.Scale / frame.Geometry.NominalScale) / units;
        Vector2 centre = (item.body.DrawPosition - station) / units;
        Matrix rotation = Matrix.CreateRotationZ(item.body.DrawRotation);
        float ground = frame.Geometry.SweepLower * item.Scale / units;
        int written = 0, previousChain = -1;
        VertexPositionColorTexture upper = default, lower = default;
        for (int k = 0; k <= ContactSegments; k++)
        {
            float u = k / (float)ContactSegments;
            Vector2 probe = centre + Vector2.TransformNormal(new Vector2(
                (u * texture.Width - origin.X) * scale.X, ground), rotation);
            // Reject gaps and disconnected decks. Bind to the visible front
            // profile rather than transforming a flat shadow with chassis pitch.
            if (!field.TopUnder(probe.X, probe.Y + .65f, 1.65f, out _, out int node) ||
                !Weather.WeatherClient.TryReadPackedSnowCover(field, node, probe.X, out var profile))
            {
                previousChain = -1;
                continue;
            }
            ref readonly var n = ref field.Topology.Nodes[node];
            float bed = profile.GroundY;
            float top = profile.FrontY;
            float gap = MathF.Max(0, probe.Y - top);
            float depth = MathF.Min(top - bed, .16f + .12f * gap);
            if (depth <= .002f || gap >= .85f) { previousChain = -1; continue; }
            var a = new VertexPositionColorTexture(new Vector3(probe.X, top, 0), Color.White,
                new Vector2(u, gap / .85f));
            var b = new VertexPositionColorTexture(new Vector3(probe.X, top - depth, 0), Color.White, new Vector2(u, 1));
            if (previousChain == n.ChainId && MathF.Abs(top - upper.Position.Y) < .24f)
            {
                contact[written++] = upper; contact[written++] = lower; contact[written++] = a;
                contact[written++] = a; contact[written++] = lower; contact[written++] = b;
            }
            previousChain = n.ChainId;
            upper = a;
            lower = b;
        }
        if (written == 0) return;
        effect.Parameters["InputTexture"].SetValue(texture);
        effect.CurrentTechnique = effect.Techniques["Contact"];
        effect.CurrentTechnique.Passes[0].Apply();
        graphics.DrawUserPrimitives(PrimitiveType.TriangleList, contact, 0, written / 3);
    }

    internal static bool Draw(SpriteBatch batch, Item item, float depth, Color color, bool thermal = false)
    {
        if (item?.body == null || !Frames.TryGet(item, out Frame frame) || !frame.HasPicture) return false;

        VehicleGeometry geometry = frame.Geometry ?? VehicleGeometry.For(item);
        float drawDepth = depth < 0f ? item.GetDrawDepth() : depth;

        Vector2 drawPos = new(item.body.DrawPosition.X, -item.body.DrawPosition.Y), origin = PictureOrigin(frame), scale = PictureScale(frame, item.Scale / geometry.NominalScale);
        float rot = -item.body.DrawRotation;
        Texture2D mainTex = thermal && Usable(frame.Heat, resourceDevice) ? frame.Heat : frame.Target;
        if (!thermal && geometry.IsRotorcraft && Vostok.Diagnostics.SnowLiveTrace.SampleFrame)
            Vostok.Diagnostics.SnowLiveTrace.Write("aircraft.sprite", $"item={item.ID} x={drawPos.X:F1} y={-drawPos.Y:F1} slices={frame.CabinCount + 1} size={mainTex.Width}x{mainTex.Height} lost={(mainTex is RenderTarget2D rt && rt.IsContentLost)}");
        if (!thermal && geometry.IsRotorcraft && Vostok.Diagnostics.GpuPipelineProbe.Capturing && GameMain.GameScreen?.Cam is { } camera)
            Vostok.Diagnostics.GpuPipelineProbe.CaptureAircraft(item, mainTex,
                frame.CabinCount > 0 ? frame.ColorLayers[frame.CabinCount] : null, color,
                camera.WorldToScreen(new Vector2(drawPos.X, -drawPos.Y)));
        if (!thermal && (geometry.IsRotorcraft || geometry.Name == "c4310" && frame.CabinCount > 0) && Screen.Selected is GameScreen)
        {
            // Render rotorcraft back & front slices together in Batch B (after Pass 0 Snow, sorted with DrawCharacters, before Pass 1 Snow).
            // Seated crew inside cabin get depth ~0.5494 (between slice 0 at 0.55 and front slice at 0.5488);
            // disembarked crew on the pad have depth ~0.10..0.15 and emerge cleanly in front of the door & fuselage!
            frame.CabinSpriteDepth = drawDepth;
            CabinOverlays.Enqueue(mainTex, drawPos, origin, scale, color, rot, drawDepth);
            if (frame.CabinCount > 0)
            {
                for (int layer = 1; layer <= frame.CabinCount; layer++)
                    if (frame.ColorLayers[layer] is { IsDisposed: false } sl)
                        CabinOverlays.Enqueue(sl, drawPos, origin, scale, color, rot, VehicleDrawLayers.CabinSurface(drawDepth, layer, frame.CabinCount));
            }
            return true;
        }

        batch.Draw(mainTex, drawPos, null, color, rot, origin, scale, SpriteEffects.None, drawDepth);

        if (!thermal && frame.CabinCount > 0)
        {
            for (int layer = 1; layer <= frame.CabinCount; layer++)
                if (frame.ColorLayers[layer] is { IsDisposed: false } sl)
                    CabinOverlays.Enqueue(sl, drawPos, origin, scale, color, rot, VehicleDrawLayers.CabinSurface(drawDepth, layer, frame.CabinCount));
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector2 PictureOrigin(Frame frame) => PictureResolution.Origin(frame.Picture.Width, frame.Picture.Height, frame.Picture.Centre, frame.Target.Width, frame.Target.Height);

    private static bool TyreScreenPose(Frame f, Item item, int axle, out Vector2 hub, out float radius)
    {
        Vector4 p = f.TyrePicture[axle];
        float pixels = VehiclePicture.PixelsPerMetre / f.Geometry.NominalScale;
        hub = PicturePoint(item, new Vector2(p.X, p.Y) * pixels);
        radius = p.W * pixels * item.Scale;
        return radius > 2f;
    }

    internal static bool ReadTyreBottom(Item item, int axle, SpriteBatch probeBatch, out Vector2 bottom, out string detail)
    {
        bottom = default; detail = "no tyre pose";
        if (item == null || !Frames.TryGet(item, out Frame f) || !f.HasPicture || f.Target is not { } tex || !TyreScreenPose(f, item, axle, out Vector2 hub, out float r)) return false;
        float rot = item.body.DrawRotation;
        (float s, float c) = MathF.SinCos(rot);
        Vector2 origin = PictureOrigin(f), scale = PictureScale(f, item.Scale / f.Geometry.NominalScale);
        Vector2 Pixel(float drop) { Vector2 d = hub - new Vector2(0, drop) - item.body.DrawPosition; return origin + new Vector2((d.X * c + d.Y * s) / scale.X, (d.X * s - d.Y * c) / scale.Y); }
        Vector2 a = Pixel(.62f * r), b = Pixel(1.34f * r);
        Rectangle rect = new(Math.Max(0, (int)MathF.Floor(MathF.Min(a.X, b.X)) - 1), Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, b.Y)) - 1), 0, 0);
        rect.Width = Math.Min(tex.Width, (int)MathF.Ceiling(MathF.Max(a.X, b.X)) + 2) - rect.X;
        rect.Height = Math.Min(tex.Height, (int)MathF.Ceiling(MathF.Max(a.Y, b.Y)) + 2) - rect.Y;
        detail = FormattableString.Invariant($"r={r:F2} hub={hub.X:F2},{hub.Y:F2} rect={rect.X},{rect.Y},{rect.Width}x{rect.Height} target={tex.Width}x{tex.Height} msaa={tex.MultiSampleCount} slices={f.CabinCount + 1}");
        if (rect.Width <= 0 || rect.Height <= 0) return false;

        Color[] raw = ArrayPool<Color>.Shared.Rent(rect.Width * rect.Height);
        try
        {
            float last = float.NaN;
            GraphicsDevice device = tex.GraphicsDevice;
            using RenderTarget2D crop = new(device, rect.Width, rect.Height, false, SurfaceFormat.Color, DepthFormat.None);
            using (Rendering.GraphicsPass.Capture(device))
            {
                device.SetRenderTarget(crop);
                device.Clear(Color.Transparent);
                probeBatch.Begin(SpriteSortMode.Deferred, straightAlpha, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
                try
                {
                    for (int layer = 0; layer <= f.CabinCount; layer++)
                        if (f.ColorLayers[layer] is { IsDisposed: false } image)
                            probeBatch.Draw(image, Vector2.Zero, rect, Color.White);
                }
                finally { probeBatch.End(); }
            }
            crop.GetData(raw, 0, rect.Width * rect.Height);
            for (float d = .62f * r; d <= 1.34f * r; d += .25f)
            {
                Vector2 px = Pixel(d);
                int x = (int)px.X - rect.X, y = (int)px.Y - rect.Y;
                if ((uint)x < rect.Width && (uint)y < rect.Height && raw[y * rect.Width + x].A >= 128) last = d;
            }
            detail += FormattableString.Invariant($" last={last:F2}");
            if (!float.IsFinite(last) || last >= 1.33f * r) return false;
            bottom = hub - new Vector2(0, last);
            return true;
        }
        finally { ArrayPool<Color>.Shared.Return(raw); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector2 PictureScale(Frame frame, float scale) => PictureResolution.Scale(frame.Picture.Width, frame.Picture.Height, frame.Target.Width, frame.Target.Height, scale);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector2 PicturePoint(Item item, Vector2 local) { (float s, float c) = MathF.SinCos(item.body.DrawRotation); return PicturePoint(item.body.DrawPosition, item.Scale, c, s, local); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector2 PicturePoint(Vector2 drawPos, float itemScale, float c, float s, Vector2 local)
    { float lx = local.X * itemScale, ly = local.Y * itemScale; return new Vector2(drawPos.X + lx * c - ly * s, drawPos.Y + lx * s + ly * c); }

    internal static bool DrawHud(SpriteBatch batch, ushort id, Vector2 center, float scale, Color color)
    {
        if (Entity.FindEntityByID(id) is not Item { Removed: false, body: not null } item ||
            !Frames.TryGet(item, out Frame frame) || !frame.HasPicture) return false;

        VehicleGeometry geometry = frame.Geometry ?? VehicleGeometry.For(item);
        float rot = -item.body.DrawRotation;
        Vector2 origin = PictureOrigin(frame), picScale = PictureScale(frame, scale / geometry.NominalScale);
        if (frame.CabinCount > 0)
        {
            for (int layer = 0; layer <= frame.CabinCount; layer++)
                if (frame.ColorLayers[layer] is { IsDisposed: false } sl)
                    batch.Draw(sl, center, null, color, rot, origin, picScale, SpriteEffects.None, 0f);
        }
        else batch.Draw(frame.Target, center, null, color, rot, origin, picScale, SpriteEffects.None, 0f);
        return true;
    }

    internal static Vector2 ProjectHud(ushort id, Vector2 center, Vector2 local, float scale, float fallbackDirection, VehicleModuleId module = VehicleModuleId.Count)
    {
        if (Entity.FindEntityByID(id) is not Item { Removed: false, body: not null } item)
            return center + new Vector2(local.X * fallbackDirection, local.Y) * scale;
        Frames.TryGet(item, out Frame frame);
        VostokVehicleComponent tracked = frame?.Tracked != null && ReferenceEquals(frame.Tracked.Item, item) ? frame.Tracked : item.GetComponent<VostokVehicleComponent>();
        if (tracked == null) return center + new Vector2(local.X * fallbackDirection, local.Y) * scale;

        VehicleGeometry geometry = tracked.Spec.Geometry;
        Vector3 socket = new(local.X, -local.Y, 0f);
        if (module is VehicleModuleId.GunBarrel or VehicleModuleId.GunMantlet)
        {
            VostokVehicleVisualComponent visual = frame?.Visual is { Removed: false } ? frame.Visual : item.GetComponent<VostokVehicleVisualComponent>();
            float along = module == VehicleModuleId.GunBarrel ? geometry.Gun.MuzzleDistance * .5f - VehicleRecoil.Tube(item) : 0f;
            (float sinE, float cosE) = MathF.SinCos(visual?.MeshMotion.GunElevation ?? 0f);
            socket = new(geometry.Gun.TrunnionX - cosE * along, geometry.Gun.TrunnionHeight + sinE * along, 0f);
        }

        bool turretAttached = module is VehicleModuleId.Turret or VehicleModuleId.GunBarrel or VehicleModuleId.GunMantlet
            or VehicleModuleId.Hatch or VehicleModuleId.Optics or VehicleModuleId.Gunner or VehicleModuleId.Commander;
        if (turretAttached && module is VehicleModuleId.Gunner or VehicleModuleId.Commander)
        {
            int seat = module == VehicleModuleId.Gunner ? 1 : 2;
            Vector2 hatch = geometry.Hatches[seat];
            socket = new(hatch.X, hatch.Y - (seat == 2 ? 50f * (1f - tracked.Tactical.HatchFraction) : 60f),
                geometry.WidthMetres * 100f / geometry.NominalScale * (seat == 2 ? .22f : -.22f));
        }
        socket = VehiclePoseSockets.Transform(item, socket, turretAttached);

        (float s, float c) = MathF.SinCos(-item.body.DrawRotation);
        float px = socket.X * scale, py = -socket.Y * scale;
        return new Vector2(center.X + px * c - py * s, center.Y + px * s + py * c);
    }

    internal static void Dispose()
    {
        ResetFrames();
        foreach (var st in StagedUploads.Values) st.Model?.Dispose();
        StagedUploads.Clear();
        PendingLoads.Clear();
        foreach (Model model in Models.Values) model.Dispose();
        Models.Clear(); LodPaths.Clear(); PictureReach.Clear();
        surface?.Effect.Dispose(); surface = null;
        straightAlpha?.Dispose(); straightAlpha = null;
        pictureAlphaEffect?.Dispose(); pictureAlphaEffect = null; pictureAlphaInput = null;
        resourceDevice = null;
    }

    internal static void ResetFrames()
    {
        CabinOverlays.Clear();
        VehicleBoardingOcclusion.BeginFrame();
        Frames.Dispose();
        TargetPool.Clear();
        ShadowPool.Clear();
        TrimStaging(true);
        psoWarmed = false;
        Candidates.Clear();
        workBudget = default;
        Failed.Clear();
        roundWarmPending = true;
        ResetDiagnostics();
    }

    private static bool HasUnreadyRoundVehicles()
    {
        bool turning = VehicleClientSettings.MeshTurning;
        for (int i = 0, n = Plugin.VehicleSlotCount; i < n; i++)
        {
            Item item = Plugin.VehicleAt(i);
            if (item is not { Removed: false, body.Enabled: true }) continue;
            VehicleGeometry geometry = Frames.TryGet(item, out Frame frame) && frame.Geometry != null ? frame.Geometry : VehicleGeometry.For(item);
            bool wrecked = VehicleCollisionPolicy.IsWreck(item);
            if (!SupportsMesh(geometry, wrecked, turning) || Failed.Contains((geometry, wrecked))) continue;
            if (resourceDevice == null || frame is not { Ready: true }) return true;
        }
        return false;
    }

    internal static bool AreRoundModelsReady() => !roundWarmPending || !(roundWarmPending = HasUnreadyRoundVehicles());
}
