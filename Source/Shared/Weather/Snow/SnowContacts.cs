using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Collision;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Diagnostics;

namespace Vostok.Weather.Snow;

internal readonly record struct WheelSnowLoad(
    float HalfLength,
    float Width,
    float Force,
    float Seconds,
    float Sinkage,
    float Slip,
    float ShearWork,
    float Travel,
    float PlowWork,
    Vec2 Normal,
    float TangentX = float.NaN,
    bool ResolvedTyre = false,
    float TyreRadius = .596f,
    SnowPayload[] Collection = null,
    int Axle = 0);

public readonly struct SnowVehicleSurface
{
    public readonly int Support;
    public readonly float Bottom, Top, Density, Crush, Modulus, Cohesion, Friction, Compaction, AheadDepth, Crust;

    public SnowVehicleSurface(int support, float bottom, float top, float density, float crush, float modulus, float cohesion, float friction, float aheadDepth = 0f, float crust = 0f)
    {
        Support = support;
        Bottom = bottom;
        Top = top;
        Density = density;
        Crush = crush;
        Modulus = modulus;
        Cohesion = cohesion;
        Friction = friction;
        Compaction = SnowMaterial.CompactionMetric(density);
        AheadDepth = aheadDepth;
        Crust = crust;
    }
}

internal readonly struct FootStage1Telemetry
{
    internal readonly Vec2 Sole;
    internal readonly Vec2 Heel;
    internal readonly Vec2 Toe;
    internal readonly Vec2 Velocity;
    internal readonly float StanceWeight;
    internal readonly float Sinkage;
    internal readonly float GroundY;
    internal readonly float BearingY;
    internal readonly float HBack;
    internal readonly float HTread;
    internal readonly float HFront;
    internal readonly bool OnGround;

    internal FootStage1Telemetry(
        Vec2 sole, Vec2 heel, Vec2 toe, Vec2 velocity,
        float stanceWeight, float sinkage, float groundY, float bearingY,
        float hBack, float hTread, float hFront, bool onGround)
    {
        Sole = sole;
        Heel = heel;
        Toe = toe;
        Velocity = velocity;
        StanceWeight = stanceWeight;
        Sinkage = sinkage;
        GroundY = groundY;
        BearingY = bearingY;
        HBack = hBack;
        HTread = hTread;
        HFront = hFront;
        OnGround = onGround;
    }
}

internal static partial class SnowContacts
{
    internal static int TeardownErrors { get; private set; }
    internal static readonly object SupportMarker = new();
    internal const Category PassengerCategories = Physics.CollisionCharacter | Physics.CollisionItem | Physics.CollisionItemBlocking;

    private const double ChunkExpireSeconds = 5.0;
    private const float NominalBootLength = 0.25f;

    private readonly record struct ChunkKey(Submarine Frame, int Bucket);
    private readonly record struct NativeImpulse(float Normal, Vector2 Tangent, int Chain, double BoundTotal, bool Incomplete)
    {
        internal float ChainImpulse => (float)BoundTotal;
    }

    // One bounded, reusable ledger for confirmed native support reactions.
    // Contacts from the same chain may arrive in disjoint callbacks: comparing
    // individual hits against an incumbent would make the chosen layer depend
    // on Farseer's callback ordering.
    internal sealed class NativeChainTotals<TKey> where TKey : class
    {
        private readonly int limit;
        private readonly Dictionary<(TKey Body, int Chain), double> entries;
        internal NativeChainTotals(int limit)
        {
            this.limit = limit;
            entries = new(limit);
        }

        internal void Clear() => entries.Clear();

        internal bool Add(TKey body, int chain, float impulse, ref int chosen, ref double chosenTotal)
        {
            var key = (body, chain);
            ref double total = ref CollectionsMarshal.GetValueRefOrNullRef(entries, key);
            double sum;
            if (Unsafe.IsNullRef(ref total))
            {
                if (entries.Count >= limit) return false;
                entries.Add(key, sum = impulse);
            }
            else sum = total += impulse;

            if (chosen < 0 || sum > chosenTotal || (sum == chosenTotal && chain < chosen))
            {
                chosen = chain;
                chosenTotal = sum;
            }
            return true;
        }
    }

    private sealed class SupportFixtureMeta
    {
        internal readonly Submarine Frame;
        internal readonly bool OneWay;
        internal readonly int Chain;
        internal readonly uint TopologyEpoch;
        internal SupportFixtureMeta(Submarine frame, bool oneWay, int chain, uint topologyEpoch)
        { Frame = frame; OneWay = oneWay; Chain = chain; TopologyEpoch = topologyEpoch; }
    }

    private sealed class BearingChunk
    {
        internal Body Body;
        internal readonly List<Fixture> Fixtures = new(4);
        internal ulong LastSectionStamp;
        internal bool Settling;
        internal readonly SnowBearingHistory Applied = new();
        internal SnowField Source;
        internal SnowTopology Layout;
        internal uint LastNativeStep;
        internal double LastTouchedAt;
        internal Vector2 LastFrameOffset;
    }

    private static World boundWorld;
    private static readonly Dictionary<ChunkKey, BearingChunk> chunks = new(32);
    private static readonly List<ChunkKey> expiredChunks = new(16);
    private static readonly Dictionary<Body, NativeImpulse> contactForces = new(1024);
    private static readonly NativeChainTotals<Body> nativeChainForces = new(4096);
    private static readonly Dictionary<Character, CharacterState> characters = new(256);
    private static readonly List<Character> staleCharacters = new(256);

    internal static long SupportBuilds { get; private set; }
    internal static int NativeLoadedBodies => contactForces.Count;
#if CLIENT
    internal static Action<Character, Limb, Vec2, float, float, float, float, float, float, bool, bool> FootAudioObserver;
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool OwnsSupportBody(Body body) => body != null && ReferenceEquals(body.UserData, SupportMarker);

    internal static bool ExemptCharacter(Character character, AnimController anim) =>
        anim == null || anim.Frozen || anim.IsClimbing || anim.InWater || WeatherBov.IsSeated(character) ||
        character?.SelectedItem?.GetComponent<Controller>()?.IsAttachedUser(character) == true ||
        character?.SelectedSecondaryItem?.GetComponent<Controller>()?.IsAttachedUser(character) == true;

    internal static void ReleaseSupport()
    {
        if (boundWorld != null)
        {
            boundWorld.ContactManager.PreSolve -= OnPreSolve;
            boundWorld.ContactManager.PostSolve -= OnPostSolve;
            foreach (BearingChunk chunk in chunks.Values)
            {
                if (chunk.Body != null)
                {
                    // Farseer teardown: native world may already have cleared this body during round transition.
                    try { boundWorld.Remove(chunk.Body); }
                    catch (Exception ex) { TeardownErrors++; ModLog.RateLimited("snowcontacts.teardown.body", $"Farseer body teardown skipped: {ex.GetType().Name}"); }
                    chunk.Body = null;
                }
                chunk.Fixtures.Clear();
            }
            boundWorld = null;
        }
        chunks.Clear();
        contactForces.Clear();
        nativeChainForces.Clear();
    }

    // Advance on every attempted native step, even if a Harmony patch skips
    // the original. A producer may only sweep adjacent, observed native ticks.
    private static uint nativeContactStep;
    internal static uint NativeStep => nativeContactStep;
    internal static void BeginNativeStep()
    {
        nativeContactStep = unchecked(nativeContactStep + 1);
        contactForces.Clear();
        nativeChainForces.Clear();
    }

    internal static void ClearCharacters()
    {
        characters.Clear();
        staleCharacters.Clear();
#if CLIENT
        SnowFootVisuals.Clear();
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ResolveBodyOwner(Body body, out Character character, out Limb limb, out Item item)
    {
        character = null;
        limb = null;
        item = null;
        object ud = body.UserData is PhysicsBody pb ? pb.UserData : body.UserData;
        switch (ud)
        {
            case Limb l:
                limb = l;
                character = l.character;
                break;
            case Character ch:
                character = ch;
                break;
            case Item it:
                item = it;
                break;
        }
    }

    private static bool ShouldIgnoreSupport(Body body, out Character character, out Submarine frame)
    {
        frame = null;
        ResolveBodyOwner(body, out character, out Limb limb, out Item item);
        if (limb != null)
        {
            if (character == null || character.Removed || ExemptCharacter(character, character.AnimController)) return true;
            frame = character.Submarine;
            return !character.IsKnockedDownOrRagdolled && character.CanMove;
        }
        if (character != null)
        {
            if (character.Removed || ExemptCharacter(character, character.AnimController)) return true;
            frame = character.Submarine;
            return false;
        }
        if (item != null)
        {
            if (item.Removed || item.InWater || item.ParentInventory != null || WeatherBov.IsVehicle(item)) return true;
            frame = item.Submarine;
            return false;
        }
        return false;
    }

    private static void OnPreSolve(Contact contact, ref Manifold oldManifold)
    {
        Fixture a = contact.FixtureA, b = contact.FixtureB;
        bool aSnow = OwnsSupportBody(a?.Body);
        bool bSnow = OwnsSupportBody(b?.Body);
        if (aSnow == bSnow) return;

        Fixture snowFix = aSnow ? a : b;
        Body otherBody = (aSnow ? b : a)?.Body;
        if (otherBody == null || ShouldIgnoreSupport(otherBody, out Character character, out Submarine otherSub))
        {
            contact.Enabled = false;
            return;
        }

        SupportFixtureMeta meta = snowFix.UserData as SupportFixtureMeta;
        if (meta != null && meta.Frame != otherSub)
        {
            contact.Enabled = false;
            return;
        }

        if (contact.Manifold.PointCount == 0) return;
        contact.GetWorldManifold(out Vector2 normal, out FixedArray2<Vector2> _);
        Vector2 towardsBody = aSnow ? normal : -normal;
        if (towardsBody.Y < -0.18f)
        {
            contact.Enabled = false;
            return;
        }

        if (character?.AnimController is { } anim)
        {
            if (meta != null && meta.OneWay && anim.IgnorePlatforms)
            {
                contact.Enabled = false;
                return;
            }
            if (!character.IsKnockedDownOrRagdolled && character.CanMove)
            {
                if (otherBody.LinearVelocity.Y > 0.25f && towardsBody.Y < 0.75f)
                {
                    contact.Enabled = false;
                    return;
                }
                contact.Friction = 0.05f;
                contact.Restitution = 0f;
                return;
            }
        }

        contact.Friction = 0.46f;
        contact.Restitution = 0f;
    }

    private static void OnPostSolve(Contact contact, ContactVelocityConstraint impulse)
    {
        Fixture a = contact.FixtureA, b = contact.FixtureB;
        if (impulse.pointCount <= 0 || a == null || b == null || SnowRuntime.Field == null) return;
        if (impulse.normal.Y > 0.35f) Accumulate(b.Body, a, impulse, 1f);
        else if (impulse.normal.Y < -0.35f) Accumulate(a.Body, b, impulse, -1f);
    }

    private static void Accumulate(Body body, Fixture support, ContactVelocityConstraint impulse, float sign)
    {
        if (body == null || body.BodyType != BodyType.Dynamic) return;
        if ((support.CollisionCategories & (Physics.CollisionWall | Physics.CollisionLevel |
            Physics.CollisionPlatform | Physics.CollisionStairs)) == 0) return;

        ResolveBodyOwner(body, out Character character, out _, out Item item);
        if (character != null)
        {
            if (!WeatherService.InZone(character.WorldPosition)) return;
        }
        else if (item is not { Removed: false, InWater: false, ParentInventory: null } ||
                 WeatherBov.IsVehicle(item) || !WeatherService.InZone(item.WorldPosition))
        {
            return;
        }

        float normal = 0f, tangent = 0f;
        for (int k = 0; k < impulse.pointCount; k++)
        {
            normal += impulse.points[k].normalImpulse;
            tangent += impulse.points[k].tangentImpulse;
        }
        if (!(normal > 0f) || !float.IsFinite(normal + tangent)) return;
        Vector2 shear = new Vector2(impulse.normal.Y, -impulse.normal.X) * (tangent * sign);
        ref NativeImpulse slot = ref CollectionsMarshal.GetValueRefOrAddDefault(contactForces, body, out bool exists);
        int chain = exists ? slot.Chain : -1;
        double boundImpulse = exists ? slot.BoundTotal : 0d;
        bool incomplete = exists && slot.Incomplete;
        if (!incomplete && support.UserData is SupportFixtureMeta meta && meta.Chain >= 0 &&
            meta.TopologyEpoch == SnowRuntime.Field.TopologyEpoch &&
            !nativeChainForces.Add(body, meta.Chain, normal, ref chain, ref boundImpulse))
        {
            // At the guard bound keep the body's real total reaction, but do
            // not claim an exact chain if one of its impulses is unbooked.
            incomplete = true;
            chain = -1;
            boundImpulse = 0d;
        }
        slot = new NativeImpulse(slot.Normal + normal, slot.Tangent + shear, chain, boundImpulse, incomplete);
    }

    internal static void UpdateSupport(float dt)
    {
        SnowField field = SnowRuntime.Field;
        if (field == null || !WeatherService.Config.SnowSupport || !(SnowRuntime.Ready || SnowRuntime.RenderReady) || GameMain.World == null || GameMain.World.IsLocked)
            return;

        if (!ReferenceEquals(boundWorld, GameMain.World))
        {
            ReleaseSupport();
            boundWorld = GameMain.World;
            boundWorld.ContactManager.PreSolve += OnPreSolve;
            boundWorld.ContactManager.PostSolve += OnPostSolve;
        }

        double now = Timing.TotalTime;
        float upm = WeatherService.UnitsPerMetre;
        float invUpm = 1f / upm;
        float chunkW = MathF.Max(2.0f, SnowTuning.ColliderChunkWidth);
        float invChunkW = 1f / chunkW;

        IReadOnlyList<Character> people = Character.CharacterList;
        for (int i = 0; i < people.Count; i++)
        {
            Character c = people[i];
            if (c.Removed || !c.Enabled || ExemptCharacter(c, c.AnimController) || !WeatherService.InZone(c.WorldPosition))
                continue;
            Vector2 frameOffset = (c.Submarine?.Position ?? Vector2.Zero) - WeatherMap.Frame;
            Vec2 localPos = WeatherMap.Local(c.WorldPosition);

            int centerBucket = (int)MathF.Floor(localPos.X * invChunkW);
            // Occupied first: an empty neighbor can then continue this actual seam.
            bool anyRebuilt = EnsureChunk(field, c.Submarine, frameOffset, centerBucket, now, upm, chunkW);
            anyRebuilt |= EnsureChunk(field, c.Submarine, frameOffset, centerBucket - 1, now, upm, chunkW, preload: true);
            anyRebuilt |= EnsureChunk(field, c.Submarine, frameOffset, centerBucket + 1, now, upm, chunkW, preload: true);

            bool localControl = WeatherService.Authority
#if CLIENT
                || ReferenceEquals(c, Character.Controlled)
#endif
                ;

            if (!localControl || !c.IsHumanoid) continue;
            AnimController anim = c.AnimController;
            if (anim.Stairs != null) continue;
            if (anim.Collider?.FarseerBody is { Enabled: true } && !c.IsKnockedDownOrRagdolled && c.CanMove)
            {
                float bottom = (ConvertUnits.ToDisplayUnits(anim.GetColliderBottom().Y) + frameOffset.Y) * invUpm;
                float floor = (ConvertUnits.ToDisplayUnits(anim.FloorY) + frameOffset.Y) * invUpm;
                int id = field.ContactColumn(new Vec2(localPos.X, bottom), .38f, !WeatherService.Authority);
                bool macroMismatch = false;
                if (id >= 0)
                {
                    // The controller raycasts the installed line, not the next field target.
                    // A rut edge can be lower than both its neighbours during a rebuild.
                    float ground = field.Topology.Nodes[id].GroundAt(localPos.X);
                    for (int b = centerBucket - 1; b <= centerBucket + 1; b++)
                        if (chunks.TryGetValue(new ChunkKey(c.Submarine, b), out BearingChunk active) &&
                            active.Applied.TryFloor(localPos.X, ground, out float appliedY))
                        {
                            macroMismatch = MathF.Abs(appliedY - floor) > .095f;
                            break;
                        }
                }
                if (anyRebuilt || macroMismatch)
                    anim.ForceRefreshFloorY();
            }
            ResistMotion(field, c, frameOffset, upm, dt, !WeatherService.Authority);
        }

        IReadOnlyList<Item> entities = Item.ItemList;
        for (int i = 0; i < entities.Count; i++)
        {
            Item item = entities[i];
            if (item == null || item.Removed || item.ParentInventory != null || item.InWater) continue;
            PhysicsBody pb = item.body;
            if (pb == null || !pb.Enabled) continue;
            Body fb = pb.FarseerBody;
            if (fb == null || !fb.Enabled || fb.BodyType != BodyType.Dynamic) continue;
            if (WeatherBov.IsVehicle(item) || !WeatherService.InZone(item.WorldPosition)) continue;

            Vec2 localPos = WeatherMap.Local(item.WorldPosition);
            if (!field.SampleUnderfoot(localPos, 0.95f, out float vd, out _, out _, out _, out _) || vd < 0.08f) continue;

            Vector2 frameOffset = (item.Submarine?.Position ?? Vector2.Zero) - WeatherMap.Frame;
            EnsureChunk(field, item.Submarine, frameOffset, (int)MathF.Floor(localPos.X * invChunkW), now, upm, chunkW);

            if (WeatherService.Authority && fb.Awake)
                ApplyItemSnowDamping(field, fb, frameOffset, upm, dt);
        }

        expiredChunks.Clear();
        foreach (KeyValuePair<ChunkKey, BearingChunk> kv in chunks)
            if (now - kv.Value.LastTouchedAt > ChunkExpireSeconds)
                expiredChunks.Add(kv.Key);
        for (int i = 0; i < expiredChunks.Count; i++)
        {
            if (chunks.Remove(expiredChunks[i], out BearingChunk chunk))
            {
                if (chunk.Body != null)
                {
                    // Farseer teardown: native world may already have cleared this body during round transition.
                    try { boundWorld.Remove(chunk.Body); }
                    catch (Exception ex) { TeardownErrors++; ModLog.RateLimited("snowcontacts.teardown.body", $"Farseer body teardown skipped: {ex.GetType().Name}"); }
                    chunk.Body = null;
                }
                chunk.Fixtures.Clear();
            }
        }
    }

    private static bool warmOccupied;
    private static readonly Func<Fixture, bool> warmOccupant = fixture =>
    {
        if (fixture.IsSensor || fixture.Body == null || !fixture.Body.Enabled || fixture.Body.BodyType == BodyType.Static)
            return true;
        warmOccupied = true; return false;
    };

    // Cold streaming only. A Farseer broadphase query covers every actual body
    // extent in the proposed ribbon plus a native step of possible travel.
    // Other frames/categories may veto a preload; a false veto is safe.
    private static bool VacantForPreload(ReadOnlySpan<Vec2> target, ReadOnlySpan<float> bed, float scale, Vector2 position)
    {
        Vector2 lo = new(float.PositiveInfinity), hi = new(float.NegativeInfinity);
        for (int i = 0; i < target.Length; i++)
        {
            lo.X = MathF.Min(lo.X, target[i].X); hi.X = MathF.Max(hi.X, target[i].X);
            lo.Y = MathF.Min(lo.Y, MathF.Min(bed[i], target[i].Y));
            hi.Y = MathF.Max(hi.Y, MathF.Max(bed[i], target[i].Y));
        }
        Vector2 travel = new(Settings.MaxTranslation + 2f * Settings.LinearSlop);
        AABB bounds = new(position + lo * scale - travel, position + hi * scale + travel);
        warmOccupied = false;
        boundWorld.QueryAABB(warmOccupant, ref bounds);
        return !warmOccupied;
    }

    private static bool TrySeamShift(BearingChunk adjacent, Vec2 p, float ground, float roof, out float delta)
    {
        delta = 0f;
        if (adjacent == null || !adjacent.Applied.TryFloor(p.X, ground, out float applied)) return false;
        delta = MathF.Min(roof, applied) - p.Y;
        return true;
    }

    private static float Taper(float offset, float distance, float slope) =>
        MathF.CopySign(MathF.Max(0, MathF.Abs(offset) - slope * distance), offset);

    internal static float PreloadShift(bool hasLeft, float l, bool hasRight, float h, float distance, float width, float slope)
    {
        if (distance <= 0f) return hasLeft ? l : Taper(h, width, slope);
        if (distance >= width) return hasRight ? h : Taper(l, width, slope);
        // Where two full tapers cannot fit, use the direct connecting grade.
        // Never allow an opposed edge to move an already matched endpoint.
        if (hasLeft && hasRight && MathF.Abs(l) + MathF.Abs(h) >= slope * width)
            return l + (h - l) * (distance / width);
        float dl = Taper(l, distance, slope), dr = Taper(h, width-distance, slope);
        return MathF.Min(0, MathF.Min(dl,dr)) + MathF.Max(0, MathF.Max(dl,dr));
    }

    // Empty space may start at its real roof without lifting anybody. If the
    // installed neighboring bucket is still settling, continue its ACTUAL
    // edge height and taper that difference off inside this run only.
    private static bool PreloadFromSeams(Span<Vec2> target, ReadOnlySpan<float> bed, ReadOnlySpan<float> roof,
        ReadOnlySpan<int> starts, ReadOnlySpan<int> counts, int runs, Submarine frame, int bucket)
    {
        chunks.TryGetValue(new(frame, bucket - 1), out var left);
        chunks.TryGetValue(new(frame, bucket + 1), out var right);
        float slope = Math.Clamp(SnowTuning.MaxPassableSlope, .20f, .60f);
        bool pending = false;
        for (int r = 0; r < runs; r++)
        {
            int a = starts[r], b = a + counts[r] - 1;
            bool hasLeft = TrySeamShift(left, target[a], bed[a], roof[a], out float l);
            bool hasRight = TrySeamShift(right, target[b], bed[b], roof[b], out float h);
            float width = target[b].X - target[a].X;
            if (l == 0f && h == 0f) continue;
            for (int i = a; i <= b; i++)
            {
                Vec2 p = target[i];
                float delta = PreloadShift(hasLeft, l, hasRight, h, p.X - target[a].X, width, slope);
                // Even at a concave substrate kink the visible roof wins.
                float y = MathF.Min(roof[i], MathF.Max(MathF.Min(p.Y, bed[i] - .01f), p.Y + delta));
                pending |= y != p.Y;
                target[i] = new(p.X, y);
            }
        }
        return pending;
    }

    private static bool EnsureChunk(SnowField field, Submarine frame, Vector2 frameOffset, int bucket, double now, float upm, float chunkW, bool preload = false)
    {
        ChunkKey key = new(frame, bucket);
        ref BearingChunk chunk = ref CollectionsMarshal.GetValueRefOrAddDefault(chunks, key, out bool exists);
        if (!exists) chunk = new BearingChunk();
        chunk.LastTouchedAt = now;

        float leftX = bucket * chunkW;
        float rightX = leftX + chunkW;
        ulong stamp = field.SurfaceStamp(leftX - 2.0f, rightX + 2.0f);

        bool offsetChanged = Vector2.DistanceSquared(chunk.LastFrameOffset, frameOffset) > 1.0f;
        if (boundWorld.IsLocked) return false;
        // Profile stamps are field-local: a baseline swap may reuse the same numeric stamp.
        bool sameSource = ReferenceEquals(chunk.Source, field) && ReferenceEquals(chunk.Layout, field.Topology);
        if (exists && (chunk.LastNativeStep == nativeContactStep ||
            (sameSource && chunk.LastSectionStamp == stamp && !chunk.Settling)))
        {
            if (offsetChanged && chunk.Body != null)
            {
                chunk.Body.Position = ConvertUnits.ToSimUnits(-frameOffset);
                chunk.LastFrameOffset = frameOffset;
            }
            return false;
        }

        Span<Vec2> runPoints = stackalloc Vec2[768];
        Span<float> runGround = stackalloc float[runPoints.Length];
        Span<float> visibleY = stackalloc float[runPoints.Length];
        Span<int> runStarts = stackalloc int[32];
        Span<int> runCounts = stackalloc int[32];
        Span<bool> runOneWay = stackalloc bool[32];
        Span<int> runChains = stackalloc int[32];
        Span<Vec2> prevGhosts = stackalloc Vec2[32];
        Span<Vec2> nextGhosts = stackalloc Vec2[32];

        int pointCount = SnowBearingProfile.ExtractRuns(
            field, leftX, rightX,
            runPoints, runGround, runStarts, runCounts, runOneWay,
            prevGhosts, nextGhosts, out int runCount, runChains, visibleY);

        chunk.LastSectionStamp = stamp;
        chunk.Settling = false;
        chunk.Source = field;
        chunk.Layout = field.Topology;
        chunk.LastNativeStep = nativeContactStep;
        chunk.LastFrameOffset = frameOffset;

        if (pointCount < 3 || runCount == 0)
        {
            ClearChunkFixtures(chunk);
            chunk.Applied.Clear();
            return true;
        }

        // Clip the target before choosing mutate-in-place vs replacement. A new
        // run, changed one-way flag, moved seam or new epoch cannot skip the limit.
        int refined = chunk.Applied.Refine(runPoints, runGround, visibleY, runStarts, runCounts, runCount,
            2.001f * Settings.LinearSlop / ConvertUnits.ToSimUnits(upm));
        if (refined > 0)
        {
            pointCount = refined; runPoints = chunk.Applied.Refined; runGround = chunk.Applied.RefinedGround;
            visibleY = chunk.Applied.RefinedVisible; runStarts = chunk.Applied.RefinedStarts;
            runCounts = chunk.Applied.RefinedCounts;
        }
        bool coldVacant = !exists && preload && VacantForPreload(runPoints[..pointCount], runGround,
            ConvertUnits.ToSimUnits(upm), ConvertUnits.ToSimUnits(-frameOffset));
        chunk.Settling = coldVacant
            ? PreloadFromSeams(runPoints, runGround, visibleY, runStarts, runCounts, runCount, frame, bucket)
            : chunk.Applied.Limit(runPoints, runGround, runStarts, runCounts, runCount, visibleY);
        if (chunk.Settling)
        {
            for (int r = 0; r < runCount; r++)
            {
                int lo = runStarts[r], hi = lo + runCounts[r] - 1;
                prevGhosts[r] = TransitionGhost(prevGhosts[r], runPoints[lo], runPoints[lo + 1]);
                nextGhosts[r] = TransitionGhost(nextGhosts[r], runPoints[hi], runPoints[hi - 1]);
            }
        }

        if (chunk.Body == null)
        {
            Body body = boundWorld.CreateBody(ConvertUnits.ToSimUnits(-frameOffset), 0f, BodyType.Static);
            body.UserData = SupportMarker;
            body.FixedRotation = true;
            chunk.Body = body;
        }
        else
        {
            if (TryUpdateAppliedFixtures(chunk.Body, chunk.Fixtures, runPoints, runStarts, runCounts, runOneWay, prevGhosts, nextGhosts, runCount, upm,
                ConvertUnits.ToSimUnits(-frameOffset), offsetChanged, runChains, field.TopologyEpoch))
            {
                chunk.Applied.Remember(runPoints[..pointCount], runGround[..pointCount], runStarts[..runCount], runCounts[..runCount]);
                return false;
            }
            if (offsetChanged) chunk.Body.Position = ConvertUnits.ToSimUnits(-frameOffset);
            ClearChunkFixtures(chunk);
        }

        int fixturesAdded = BuildBearingFixtures(
            chunk.Body, runPoints, runStarts, runCounts, runOneWay, prevGhosts, nextGhosts,
            runCount, frame, upm, chunk.Fixtures, runChains, field.TopologyEpoch);

        if (fixturesAdded == runCount)
            chunk.Applied.Remember(runPoints[..pointCount], runGround[..pointCount], runStarts[..runCount], runCounts[..runCount]);
        else
            chunk.Applied.Clear(); // Never inherit a profile not installed by Farseer.
        if (fixturesAdded == 0)
        {
            ClearChunkFixtures(chunk);
            return true;
        }

        SupportBuilds++;
        return true;
    }

    // Ghosts determine edge normals, not collidable height. Preserve their
    // original X; never extrapolate the settling line above the target ghost.
    internal static Vec2 TransitionGhost(Vec2 target, Vec2 end, Vec2 neighbor)
    {
        float y = end.Y + (target.X - end.X) * ((neighbor.Y - end.Y) / (neighbor.X - end.X));
        return new(target.X, MathF.Min(target.Y, y));
    }

    internal static bool TryUpdateAppliedFixtures(Body body, List<Fixture> fixtures, ReadOnlySpan<Vec2> points,
        ReadOnlySpan<int> starts, ReadOnlySpan<int> counts, ReadOnlySpan<bool> oneWay, ReadOnlySpan<Vec2> prev, ReadOnlySpan<Vec2> next,
        int runs, float upm, Vector2 position, bool moved,
        ReadOnlySpan<int> runChains = default, uint topologyEpoch = 0)
    {
        if (body?.World == null || body.World.IsLocked || fixtures.Count != runs) return false;
        float scale = ConvertUnits.ToSimUnits(upm);
        float minDistSq = 4f * Settings.LinearSlop * Settings.LinearSlop;

        for (int r = 0; r < runs; r++)
        {
            if (fixtures[r].Shape is not ChainShape s || s.Vertices.Count != counts[r] ||
                fixtures[r].UserData is not SupportFixtureMeta m || m.OneWay != oneWay[r] ||
                (r < runChains.Length && (m.Chain != runChains[r] || m.TopologyEpoch != topologyEpoch))) return false;
            int start = starts[r], count = counts[r];
            Vertices verts = s.Vertices;
            for (int k = 0; k < count; k++)
            {
                Vec2 p = points[start + k];
                if (!float.IsFinite(p.X + p.Y) || p.X * scale != verts[k].X) return false;
            }
        }

        for (int r = 0; r < runs; r++)
        {
            ChainShape s = (ChainShape)fixtures[r].Shape;
            Vertices verts = s.Vertices;
            int start = starts[r];
            for (int k = 0; k < verts.Count; k++)
            {
                Vector2 v = verts[k];
                float y = points[start + k].Y * scale;
                if (y == v.Y) continue;
                verts[k] = new Vector2(v.X, y);
                moved = true;
            }
            s.PrevVertex = ResolveGhost(prev[r], verts[0], verts[1], scale, minDistSq);
            s.NextVertex = ResolveGhost(next[r], verts[^1], verts[^2], scale, minDistSq);
        }
        if (moved) body.SetTransformIgnoreContacts(ref position, 0f);
        return true;
    }

    private static void ClearChunkFixtures(BearingChunk chunk)
    {
        if (chunk.Body == null || chunk.Fixtures.Count == 0)
        {
            chunk.Fixtures.Clear();
            return;
        }
        for (int i = chunk.Fixtures.Count - 1; i >= 0; i--)
        {
            // Farseer teardown: fixture may already have been destroyed alongside its parent body.
            try { chunk.Body.Remove(chunk.Fixtures[i]); }
            catch (Exception ex) { TeardownErrors++; ModLog.RateLimited("snowcontacts.teardown.fixture", $"Farseer fixture teardown skipped: {ex.GetType().Name}"); }
        }
        chunk.Fixtures.Clear();
    }

    internal static int BuildBearingFixtures(
        Body body, ReadOnlySpan<Vec2> runPoints, ReadOnlySpan<float> runGroundY,
        ReadOnlySpan<int> runStarts, ReadOnlySpan<int> runCounts, ReadOnlySpan<bool> runOneWay,
        int runCount, Submarine frame, float upm) =>
        BuildBearingFixtures(body, runPoints, runStarts, runCounts, runOneWay,
            ReadOnlySpan<Vec2>.Empty, ReadOnlySpan<Vec2>.Empty, runCount, frame, upm, null);

    internal static int BuildBearingFixtures(
        Body body, ReadOnlySpan<Vec2> runPoints, ReadOnlySpan<int> runStarts, ReadOnlySpan<int> runCounts,
        ReadOnlySpan<bool> runOneWay, ReadOnlySpan<Vec2> prevGhosts, ReadOnlySpan<Vec2> nextGhosts,
        int runCount, Submarine frame, float upm, List<Fixture> outFixtures,
        ReadOnlySpan<int> runChains = default, uint topologyEpoch = 0)
    {
        int fixturesAdded = 0;
        bool hasGhosts = prevGhosts.Length >= runCount && nextGhosts.Length >= runCount;
        float scale = ConvertUnits.ToSimUnits(upm);
        float minDistSq = 4f * Settings.LinearSlop * Settings.LinearSlop;

        for (int r = 0; r < runCount; r++)
        {
            int start = runStarts[r], count = runCounts[r];
            if (count < 3) continue;

            Vertices verts = new(count);
            for (int i = 0; i < count; i++)
            {
                Vec2 pt = runPoints[start + i];
                if (!float.IsFinite(pt.X + pt.Y)) break;
                Vector2 simPt = new(pt.X * scale, pt.Y * scale);
                if (verts.Count > 0 && Vector2.DistanceSquared(verts[^1], simPt) <= minDistSq) break;
                verts.Add(simPt);
            }
            if (verts.Count != count) continue;

            ChainShape shape = new(verts, createLoop: false)
            {
                PrevVertex = ResolveGhost(hasGhosts ? prevGhosts[r] : new Vec2(float.NaN, float.NaN), verts[0], verts[1], scale, minDistSq),
                NextVertex = ResolveGhost(hasGhosts ? nextGhosts[r] : new Vec2(float.NaN, float.NaN), verts[^1], verts[^2], scale, minDistSq)
            };

            Fixture fix = body.CreateFixture(shape, Physics.CollisionWall, PassengerCategories);
            fix.UserData = new SupportFixtureMeta(frame, runOneWay[r],
                r < runChains.Length ? runChains[r] : -1, topologyEpoch);
            fix.Friction = 0.46f;
            fix.Restitution = 0f;
            outFixtures?.Add(fix);
            fixturesAdded++;
        }
        return fixturesAdded;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector2 ResolveGhost(Vec2 ghost, Vector2 end, Vector2 neighbor, float scale, float minDistSq)
    {
        if (!float.IsFinite(ghost.X + ghost.Y)) return end + (end - neighbor);
        Vector2 g = new(ghost.X * scale, ghost.Y * scale);
        return Vector2.DistanceSquared(g, end) > minDistSq ? g : end + (end - neighbor);
    }

    private static void ApplyItemSnowDamping(SnowField field, Body body, Vector2 offset, float upm, float dt)
    {
        if (body == null || !body.Enabled || body.BodyType != BodyType.Dynamic || !body.Awake || !(dt > 0f) ||
            !ReadBodySole(body, offset, upm, out Vec2 sole, out _, out _, out _, clampToBoot: false)) return;
        float vx = body.LinearVelocity.X;
        if (MathF.Abs(vx) < 0.06f) return;
        if (!field.SampleUnderfoot(sole, 0.45f, out float baseDepth, out _, out float comp, out float gy, out _)) return;

        float immersed = (gy + baseDepth) - sole.Y;
        if (!(immersed > 0.04f)) return;
        float factor = MathF.Exp(-Math.Clamp(immersed * (2.6f - comp * 1.4f), 0.15f, 2.2f) * dt);
        body.LinearVelocity = new Vector2(vx * factor, body.LinearVelocity.Y);
    }

    internal static float SinkageAt(Character character, Vec2 point)
    {
        if (character != null)
            return characters.TryGetValue(character, out CharacterState st) ? st.AvgSinkage : 0f;
        if (SnowRuntime.Field is { } field)
        {
            int id = field.FindCover(point, 0.28f, includePrediction: false);
            if (id >= 0) return MathF.Max(0f, field.Depth(id) - field.TreadDepth(id));
        }
        return 0f;
    }

    internal static bool TryFootState(Character character, LimbType limbType, out Vec2 sole, out SnowFooting footing)
    {
        sole = default;
        footing = SnowFooting.Bare;
        if (!TryGetFootTrack(character, limbType, out FootTrack track) || !track.Valid) return false;
        sole = track.Sole;
        footing = track.Footing;
        return true;
    }

#if CLIENT && VOSTOK_DIAG
    internal static int ObservedLoadedBootNode(Character character, LimbType limbType, SnowField field)
    {
        if (field == null || !TryGetFootTrack(character, limbType, out FootTrack track) ||
            !track.Valid || !track.OnGround || track.NormalForce <= 0 ||
            (uint)track.DiagnosticNode >= (uint)field.Count) return -1;
        return field.Topology.Nodes[track.DiagnosticNode].ChainId == track.Chain ? track.DiagnosticNode : -1;
    }
#endif

    internal static bool TryFootStage1Telemetry(Character character, LimbType limbType, out FootStage1Telemetry telemetry)
    {
        telemetry = default;
        if (!TryGetFootTrack(character, limbType, out FootTrack track) || !track.Valid) return false;
        telemetry = new FootStage1Telemetry(
            track.Sole, track.Heel, track.Toe, track.LastVelocity,
            track.StanceWeight, track.Sinkage, track.GroundY, track.BearingY,
            track.HBack, track.HTread, track.HFront, track.OnGround);
        return true;
    }

    internal static bool TryFootTelemetry(Character character, LimbType limbType, out string phase, out float stanceWeight, out float sinkage, out int gaitSteps, out int registeredSteps)
    {
        phase = "Airborne"; stanceWeight = 0f; sinkage = 0f; gaitSteps = 0; registeredSteps = 0;
        if (!TryGetFootTrack(character, limbType, out FootTrack track)) return false;
        stanceWeight = track.StanceWeight;
        sinkage = track.Sinkage;
        phase = track.Valid ? track.Support.Name : "Invalid";
        gaitSteps = track.Support.Contacts;
        registeredSteps = track.Support.Prints;
        return track.Valid;
    }

    internal static bool TryFootKinematics(
        Character character, LimbType limbType,
        out Vec2 heel, out Vec2 toe, out Vec2 vel, out float forceN, out float shearN, out float sinkage, out string phase)
    {
        heel = toe = vel = default;
        forceN = shearN = sinkage = 0f;
        phase = "Airborne";
        if (!TryGetFootTrack(character, limbType, out FootTrack track) || !track.Valid) return false;
        heel = track.Heel;
        toe = track.Toe;
        vel = track.LastVelocity;
        forceN = track.NormalForce;
        shearN = track.ShearForce;
        sinkage = track.Sinkage;
        phase = track.Support.Name;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetFootTrack(Character character, LimbType limbType, out FootTrack track)
    {
        track = default;
        if (character == null || limbType is not (LimbType.LeftFoot or LimbType.RightFoot) ||
            !characters.TryGetValue(character, out CharacterState st)) return false;
        track = limbType == LimbType.LeftFoot ? st.Left : st.Right;
        if (!track.Valid || track.Chain < 0 || SnowRuntime.Field is not { } field) return true;
        bool predicted = !WeatherService.Authority;
        int i = field.ContactColumn(track.Sole, .24f, predicted);
        if (i < 0 || field.Topology.Nodes[i].ChainId != track.Chain) return true;
        var snow = field.Strata(i, predicted);
        float scale = field.Topology.Nodes[i].InvNormalY;
        track.HBack = field.VisualBack(i) * scale;
        track.HTread = field.VisualTread(i) * scale;
        track.HFront = field.FrontDepth(i);
        track.BearingY = track.GroundY + field.BearingDepth(i);
        track.Sinkage = Math.Clamp(track.GroundY + track.HBack - track.Sole.Y, 0, track.HBack);
        track.Footing = new SnowFooting(track.HBack, snow.Packing, snow.Powder * scale, track.Sinkage);
        return true;
    }

    internal static void StepAll(SnowField field, float dt)
    {
        if (field == null || dt <= 0f || !float.IsFinite(dt)) return;
        bool localOnly = !WeatherService.Authority;
        float upm = WeatherService.UnitsPerMetre;

        IReadOnlyList<Character> list = Character.CharacterList;
        for (int i = 0; i < list.Count; i++)
        {
            Character c = list[i];
            if (c.Removed || !c.Enabled || !c.IsHumanoid || ExemptCharacter(c, c.AnimController) || !WeatherService.InZone(c.WorldPosition))
            {
                characters.Remove(c);
                continue;
            }
            ref CharacterState st = ref CollectionsMarshal.GetValueRefOrAddDefault(characters, c, out _);
            StepCharacter(field, c, ref st, dt, upm, localOnly);
        }

        if (!localOnly) StepDynamicItems(field, dt, upm);

        staleCharacters.Clear();
        foreach (KeyValuePair<Character, CharacterState> kv in characters)
            if (kv.Key.Removed || !kv.Key.Enabled) staleCharacters.Add(kv.Key);
        for (int i = 0; i < staleCharacters.Count; i++)
            characters.Remove(staleCharacters[i]);
    }

    private static void StepDynamicItems(SnowField field, float dt, float upm)
    {
        float invDt = 1f / dt;
        foreach (KeyValuePair<Body, NativeImpulse> pair in contactForces)
        {
            Body body = pair.Key;
            ResolveBodyOwner(body, out _, out _, out Item item);
            if (item is not { Removed: false, InWater: false, ParentInventory: null } || WeatherBov.IsVehicle(item)) continue;
            Vector2 offset = (item.Submarine?.Position ?? Vector2.Zero) - WeatherMap.Frame;
            if (!ReadBodySole(body, offset, upm, out Vec2 sole, out _, out _, out float span, clampToBoot: false)) continue;
            float loadForce = pair.Value.Normal * invDt;
            if (!(loadForce > 0f)) continue;
            if (field.ContactColumn(sole, 0, false) < 0) continue;
            float vx = body.LinearVelocity.X;
            float width = Math.Clamp(span * .64f, .085f, .36f);
            field.StampProne(sole, span * .5f, loadForce / (width * span), 0, vx, dt, false, false);
        }
    }

    internal static bool ReadBodySole(Body body, Vector2 frameOffsetDisplay, float upm, out Vec2 soleCenter, out Vec2 heel, out Vec2 toe, out float length, bool clampToBoot = true)
    {
        soleCenter = heel = toe = default;
        length = NominalBootLength;
        if (body == null || body.FixtureList == null || body.FixtureList.Count == 0) return false;

        float invUpm = 1f / upm;
        float simToMetres = ConvertUnits.ToDisplayUnits(1f) * invUpm;
        float offX = frameOffsetDisplay.X * invUpm;
        float offY = frameOffsetDisplay.Y * invUpm;

        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity, minY = float.PositiveInfinity;
        float leftLowY = float.PositiveInfinity, rightLowY = float.PositiveInfinity;
        bool any = false;

        for (int f = 0; f < body.FixtureList.Count; f++)
        {
            Fixture fix = body.FixtureList[f];
            if (fix.IsSensor) continue;
            switch (fix.Shape)
            {
                case PolygonShape poly:
                    Vertices verts = poly.Vertices;
                    for (int v = 0; v < verts.Count; v++)
                    {
                        Vector2 wp = body.GetWorldPoint(verts[v]);
                        float x = wp.X * simToMetres + offX;
                        float y = wp.Y * simToMetres + offY;
                        if (x < minX) { minX = x; leftLowY = y; }
                        else if (MathF.Abs(x - minX) < 0.02f && y < leftLowY) leftLowY = y;
                        if (x > maxX) { maxX = x; rightLowY = y; }
                        else if (MathF.Abs(x - maxX) < 0.02f && y < rightLowY) rightLowY = y;
                        if (y < minY) minY = y;
                        any = true;
                    }
                    break;
                case CircleShape circle:
                    Vector2 cp = body.GetWorldPoint(circle.Position);
                    float r = circle.Radius * simToMetres;
                    float cx = cp.X * simToMetres + offX;
                    float cy = cp.Y * simToMetres + offY;
                    minX = MathF.Min(minX, cx - r);
                    maxX = MathF.Max(maxX, cx + r);
                    minY = MathF.Min(minY, cy - r);
                    leftLowY = MathF.Min(leftLowY, cy - r * 0.7f);
                    rightLowY = MathF.Min(rightLowY, cy - r * 0.7f);
                    any = true;
                    break;
            }
        }

        if (!any || !float.IsFinite(minX + maxX + minY)) return false;

        float span = maxX - minX;
        float midX = (minX + maxX) * 0.5f;
        float clampedHalf = clampToBoot ? Math.Clamp(span * 0.55f, 0.09f, 0.16f) : Math.Clamp(span * 0.5f, 0.06f, 1.40f);
        length = clampedHalf * 2f;
        soleCenter = new Vec2(midX, minY);
        float maxPitchLift = clampToBoot ? 0.11f : 0.16f;
        float pitch = Math.Clamp(rightLowY - leftLowY, -maxPitchLift, maxPitchLift) * 0.5f;
        float soleHeight = clampToBoot ? minY + MathF.Abs(pitch) : minY;
        heel = new Vec2(midX - clampedHalf, soleHeight - pitch);
        toe = new Vec2(midX + clampedHalf, soleHeight + pitch);
        return true;
    }

    internal static bool IntersectsCover(SnowField field, Body body, Vec2 localCenter, float rotation, float scale, in WeatherRect view)
    {
        if (field == null || body == null) return false;
        float bottomY = localCenter.Y;
        float cos = MathF.Cos(rotation), sin = MathF.Sin(rotation);
        bool foundShape = false;
        if (body.FixtureList != null)
        {
            for (int f = 0; f < body.FixtureList.Count; f++)
            {
                Fixture fix = body.FixtureList[f];
                if (fix.IsSensor) continue;
                switch (fix.Shape)
                {
                    case PolygonShape poly:
                        Vertices verts = poly.Vertices;
                        for (int v = 0; v < verts.Count; v++)
                        {
                            Vector2 lv = verts[v];
                            float wy = localCenter.Y + (lv.X * sin + lv.Y * cos) * scale;
                            if (!foundShape || wy < bottomY) { bottomY = wy; foundShape = true; }
                        }
                        break;
                    case CircleShape circle:
                        Vector2 cp = circle.Position;
                        float cy = localCenter.Y + (cp.X * sin + cp.Y * cos) * scale - circle.Radius * scale;
                        if (!foundShape || cy < bottomY) { bottomY = cy; foundShape = true; }
                        break;
                }
            }
        }
        Vec2 probe = new Vec2(localCenter.X, bottomY);
        if (!view.Contains(localCenter.X, localCenter.Y) && !view.Contains(probe.X, probe.Y)) return false;
        int id = field.FindCover(probe, 0.35f, includePrediction: true);
        if (id < 0) return false;
        float topY = field.TopAt(id, probe.X, includePrediction: true);
        float groundY = field.GroundAt(id, probe.X);
        return topY - groundY >= 0.025f && probe.Y <= topY + 0.18f;
    }

    internal static bool LoadVehicleSurface(SnowField field, Vec2 point, float halfLength, float width, float normalForce, float dt, float slipSpeed, float sinkage)
    {
        if (field == null || !float.IsFinite(sinkage) || sinkage <= 0f) return false;
        return field.StampWheel(point, halfLength, width, normalForce, 0f, slipSpeed, sinkage, dt, tracked: halfLength > 0.42f, predicted: false, out _) > 0f;
    }

    internal static bool RollVehicleWheel(SnowField field, Vec2 ground, in WheelSnowLoad load, bool prediction, out SnowPayload pickup)
    {
        pickup = default;
        if (field == null || !float.IsFinite(load.Sinkage + load.HalfLength + load.Force + load.Seconds +
            load.Slip + load.ShearWork + load.Travel + load.PlowWork + load.Normal.Y) ||
            load.Sinkage <= 0f || load.Force <= 0f || load.Seconds <= 0f)
            return false;
        // Resolved tyres carry arc length and normal force, not an X-axis
        // projection. Only the displacement is projected into the field.
        float half = load.ResolvedTyre ? load.HalfLength : MathF.Max(0.06f, load.HalfLength * Math.Clamp(load.Normal.Y, 0.25f, 1f));
        float horizontalTravel = load.Travel * (float.IsFinite(load.TangentX) ? load.TangentX : Math.Clamp(load.Normal.Y, 0f, 1f));
        float velX = horizontalTravel / load.Seconds;
        return field.StampWheel(ground, half, load.Width, load.Force, velX, load.TangentX < 0f ? -load.Slip : load.Slip, load.Sinkage, load.Seconds,
            tracked: false, predicted: prediction, out pickup,
            plowWork: load.PlowWork, shearWork: load.ShearWork, resolvedTyre: load.ResolvedTyre, tyreRadius: load.TyreRadius, collection: load.Collection, axle: load.Axle) > 0f;
    }

    internal static void ReleaseTireChunk(SnowField field, Vec2 origin, Vec2 velocity, float spin, ref SnowPayload payload) =>
        field?.ReleaseTireChunk(origin, velocity, spin, ref payload);

#if CLIENT
    internal static void PredictClientVehicle(SnowField field, Vec2 point, float halfLength, float width, float sinkage, float slipSpeed, float force, float dt)
    {
        if (field == null || !float.IsFinite(sinkage) || sinkage <= 0f) return;
        field.StampWheel(point, MathF.Max(0.06f, halfLength), MathF.Max(0.22f, width), force, 0f, slipSpeed, sinkage, dt, tracked: halfLength > 0.42f, predicted: true, out _);
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / MathF.Max(1e-5f, e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}