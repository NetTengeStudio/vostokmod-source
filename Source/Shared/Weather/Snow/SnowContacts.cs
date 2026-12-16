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
    float TyreRadius = .596f);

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

internal static class SnowContacts
{
    internal static readonly object SupportMarker = new();
    internal const Category PassengerCategories = Physics.CollisionCharacter | Physics.CollisionItem | Physics.CollisionItemBlocking;

    private const double ChunkExpireSeconds = 5.0;
    private const float NominalBootLength = 0.25f;

    internal struct ProneLanding
    {
        internal bool Supported { get; private set; }
        private float detachedTime, peakDownSpeed;

        internal float Sample(bool touching, float clearance, float downSpeed, float impulseSpeed, float dt)
        {
            const float releaseHeight = 0.06f;
            if (!touching)
            {
                detachedTime = clearance > releaseHeight ? detachedTime + dt : 0f;
                if (detachedTime >= MathF.Sqrt(2f * releaseHeight / SnowMaterial.Gravity)) Supported = false;
                if (!Supported) peakDownSpeed = MathF.Max(peakDownSpeed, downSpeed);
                return 0f;
            }
            float speed = Supported ? 0f : MathF.Max(peakDownSpeed, MathF.Max(downSpeed, impulseSpeed));
            Supported = true;
            detachedTime = peakDownSpeed = 0f;
            return speed >= 0.8f ? speed : 0f;
        }
    }

    private readonly record struct ChunkKey(Submarine Frame, int Bucket);
    private readonly record struct NativeImpulse(float Normal, Vector2 Tangent);

    private sealed class SupportFixtureMeta
    {
        internal readonly Submarine Frame;
        internal readonly bool OneWay;
        internal SupportFixtureMeta(Submarine frame, bool oneWay) { Frame = frame; OneWay = oneWay; }
    }

    private sealed class BearingChunk
    {
        internal Body Body;
        internal readonly List<Fixture> Fixtures = new(4);
        internal ulong LastSectionStamp;
        internal bool Settling;
        internal double UpdatedAt = double.NegativeInfinity;
        internal double LastTouchedAt;
        internal Vector2 LastFrameOffset;
    }

    // A new stamp requires unloading. A brief velocity spike, a seam in the
    // support fixtures or animation jitter must not advance the contact centre.
    internal enum BootPhase : byte { Airborne, Touchdown, Planted, LiftOff }

    // One state per anatomical foot. A new polygon or an unloaded sample is
    // never a new step. All durations are in simulation seconds, distances in m.
    internal struct BootSupport
    {
        internal BootPhase Phase;
        internal float AnchorX;
        internal int Contacts, Prints;
        internal bool Stamp;
        internal readonly bool Planted => Phase is BootPhase.Touchdown or BootPhase.Planted;
        private float sincePrint, lastPrintX, flightTime, peakDescent;
        private bool swing;
        internal float ImpactSpeed;
        internal Vec2 Plant, Axis;
        internal float Duration, Remaining, Load;

        internal void BeginLoading(Vec2 plant, Vec2 axis, float load, float packing)
        {
            Plant = plant;
            Axis = axis;
            Load = Math.Clamp(load, .1f, 1);
            Duration = Remaining = Math.Clamp(.075f + .020f * packing - .015f * ImpactSpeed, .05f, .10f);
        }

        internal float Integrate(SnowField field, float vx, float dt, bool predicted)
        {
            float step = MathF.Min(Remaining, dt);
            if (!(step > 0) || !Planted) return 0;
            Remaining -= step;
            return field.StampFootContinuous(Plant, Plant, Plant - Axis, Plant + Axis,
                Load, ImpactSpeed, vx, step, predicted, byte.MaxValue, Duration / 3f);
        }

        internal bool Sample(float x, float clearance, float vx, float vy, bool grounded,
            bool inBand, bool raised, bool impact, bool braking, float dt = 1f / 60f)
        {
            Stamp = false;
            sincePrint += dt;
            if (!grounded) flightTime += dt;
            else if (flightTime < .05f) flightTime = peakDescent = 0;
            float speed = MathF.Abs(vx);
            bool clear = raised || clearance > .085f || flightTime >= .05f;
            bool unloading = !grounded || !inBand || clear || vy > .30f || (speed > 1.85f && !braking);
            if (Planted)
            {
                if (!unloading)
                {
                    Phase = BootPhase.Planted;
                    return true;
                }
                Remaining = 0;
                Phase = BootPhase.LiftOff;
                swing = clear;
                if (!grounded) peakDescent = MathF.Max(0, -vy);
                return false;
            }

            // Require a true swing before rearming. Sliding along a flat deck,
            // a single missing column or a toe rocking in its cavity cannot arm it.
            swing |= clear || (vy > .22f && clearance > .045f);
            if (!grounded) peakDescent = MathF.Max(peakDescent, -vy);
            if (Phase == BootPhase.LiftOff && swing) Phase = BootPhase.Airborne;
            if (Phase != BootPhase.Airborne || !grounded || !inBand || raised ||
                clearance > .052f || vy > .16f || (speed > 1.45f && !impact && !braking))
                return false;

            Phase = BootPhase.Touchdown;
            AnchorX = x;
            Contacts++;
            ImpactSpeed = MathF.Max(-vy, peakDescent);
            bool jump = flightTime > .105f && ImpactSpeed > .80f;
            float soleSpan = SnowTuning.FootKernelHalfWidth * 2.65f; // geometric footprint clearance (~0.345m)
            float minSwingInterval = 0.20f; // minimum biomechanical gait swing period
            bool separated = MathF.Abs(lastPrintX - x) >= soleSpan || jump;
            Stamp = Prints == 0 || (sincePrint >= minSwingInterval && separated);
            if (Stamp)
            {
                Prints++;
                lastPrintX = x;
                sincePrint = 0;
            }
            flightTime = peakDescent = 0;
            swing = false;
            return true;
        }
    }

    private struct FootTrack
    {
        internal bool Valid, Loaded, OnGround;
        internal BootSupport Support;
        internal SnowPayload Carry;
        internal float StanceWeight, Sinkage, GroundY, BearingY, HBack, HTread, HFront;
        internal Vec2 Sole, PrevSole, Heel, Toe, LastVelocity;
        internal SnowFooting Footing;
    }

    private sealed class CharacterState
    {
        internal FootTrack Left, Right;
        internal float AvgSinkage, PrevDir;
        internal bool WasOnGround;
        internal ProneLanding Landing;

        internal void Reset()
        {
            Left = default;
            Right = default;
            AvgSinkage = 0f;
            PrevDir = 0f;
            WasOnGround = false;
            Landing = default;
        }
    }

    private readonly struct PronePatch
    {
        internal readonly Vec2 Sole;
        internal readonly float Half, Area, Vx;
        internal PronePatch(Vec2 sole, float half, float area, float vx) { Sole = sole; Half = half; Area = area; Vx = vx; }
    }

    private static World boundWorld;
    private static readonly Dictionary<ChunkKey, BearingChunk> chunks = new(32);
    private static readonly List<ChunkKey> expiredChunks = new(16);
    private static readonly Dictionary<Body, NativeImpulse> contactForces = new(128);
    private static readonly Dictionary<Character, CharacterState> characters = new(64);
    private static readonly Stack<CharacterState> characterPool = new(64);
    private static readonly List<Character> staleCharacters = new(32);

    static SnowContacts()
    {
        for (int i = 0; i < 32; i++) characterPool.Push(new CharacterState());
    }

    private static CharacterState RentCharacterState() =>
        characterPool.Count > 0 ? characterPool.Pop() : new CharacterState();

    private static void ReturnCharacterState(CharacterState state)
    {
        if (state == null) return;
        state.Reset();
        if (characterPool.Count < 64) characterPool.Push(state);
    }

    private static void RemoveCharacter(Character c)
    {
        if (characters.Remove(c, out CharacterState st)) ReturnCharacterState(st);
    }

    internal static long SupportBuilds { get; private set; }
    internal static int NativeLoadedBodies => contactForces.Count;
#if CLIENT
    internal static Action<Character, Limb, Vec2, float, float, float, float, float, float, bool, bool> FootAudioObserver;
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool OwnsSupportBody(Body body) => body != null && ReferenceEquals(body.UserData, SupportMarker);

    internal static bool ExemptCharacter(Character character, AnimController anim) =>
        anim == null || anim.IsClimbing || anim.InWater || WeatherBov.IsSeated(character) ||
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
                    try { boundWorld.Remove(chunk.Body); } catch { }
                    chunk.Body = null;
                }
                chunk.Fixtures.Clear();
            }
            boundWorld = null;
        }
        chunks.Clear();
        contactForces.Clear();
    }

    internal static void BeginNativeStep() => contactForces.Clear();

    internal static void ClearCharacters()
    {
        foreach (CharacterState st in characters.Values) ReturnCharacterState(st);
        characters.Clear();
        staleCharacters.Clear();
    }

    internal static void ScaleMovementInDeepSnow(Character __instance, ref Vector2 __result)
    {
        if (__instance == null || __instance.Removed || !__instance.IsHumanoid || !WeatherService.Active || !SnowRuntime.Ready) return;
        if (MathF.Abs(__result.X) < 0.05f) return;
        AnimController anim = __instance.AnimController;
        if (anim == null || !anim.OnGround || anim.InWater || anim.IsClimbing || anim.Stairs != null || ExemptCharacter(__instance, anim)) return;
        SnowField field = SnowRuntime.Field;
        if (field == null) return;

        Vec2 localFoot = WeatherMap.Local(WeatherService.FootPoint(__instance));
        if (!field.SampleUnderfoot(localFoot, 0.55f, out _, out float tread, out float comp, out _, out _)) return;
        __result.X *= TrailSpeedScale(tread, comp);
    }

    internal static float TrailSpeedScale(float tread, float compaction) =>
        Math.Clamp(1f - 0.40f * MathF.Max(0f, tread - 0.14f) * Math.Clamp(1f - 0.74f * compaction, 0.22f, 1f), 0.56f, 1f);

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
        ref NativeImpulse slot = ref CollectionsMarshal.GetValueRefOrAddDefault(contactForces, body, out _);
        slot = new NativeImpulse(slot.Normal + normal, slot.Tangent + shear);
    }

    internal static void UpdateSupport(float dt)
    {
        SnowField field = SnowRuntime.Field;
        if (field == null || !WeatherService.Config.SnowSupport || !SnowRuntime.Ready || GameMain.World == null || GameMain.World.IsLocked)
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
#if CLIENT
        bool remoteClient = !WeatherService.Authority;
        Character controlled = Character.Controlled;
        Vector2 camPos = GameMain.GameScreen?.Cam?.Position ?? controlled?.WorldPosition ?? Vector2.Zero;
        const float maxDistSq = 2800f * 2800f;
#endif
        for (int i = 0; i < people.Count; i++)
        {
            Character c = people[i];
            if (c.Removed || !c.Enabled || ExemptCharacter(c, c.AnimController) || !WeatherService.InZone(c.WorldPosition))
                continue;
#if CLIENT
            if (remoteClient && !ReferenceEquals(c, controlled) && Vector2.DistanceSquared(c.WorldPosition, camPos) > maxDistSq)
                continue;
#endif
            Vector2 frameOffset = (c.Submarine?.Position ?? Vector2.Zero) - WeatherMap.Frame;
            Vec2 localPos = WeatherMap.Local(c.WorldPosition);

            int centerBucket = (int)MathF.Floor(localPos.X * invChunkW);
            bool anyRebuilt = false;
            for (int b = centerBucket - 1; b <= centerBucket + 1; b++)
                if (EnsureChunk(field, c.Submarine, frameOffset, b, now, upm, chunkW)) anyRebuilt = true;

            bool localControl = WeatherService.Authority
#if CLIENT
                || ReferenceEquals(c, controlled)
#endif
                ;

            if (!c.IsKnockedDownOrRagdolled && c.CanMove &&
                c.AnimController is { InWater: false, IsClimbing: false, Stairs: null, Collider.FarseerBody: { Enabled: true } colBody } anim)
            {
                float colBottomLocalY = (ConvertUnits.ToDisplayUnits(anim.GetColliderBottom().Y) + frameOffset.Y) * invUpm;
                if (SnowBearingProfile.TrySampleBearingAt(field, localPos.X, colBottomLocalY, out float bearingY, out float gy, out float bearThick))
                {
                    float animFloorLocalY = (ConvertUnits.ToDisplayUnits(anim.FloorY) + frameOffset.Y) * invUpm;
                    bool approachingLanding = !anim.OnGround && colBottomLocalY <= bearingY + 0.38f && colBottomLocalY >= gy - 0.25f;
                    if (anyRebuilt || approachingLanding || (bearThick >= SnowBearingProfile.MinActiveBearingHeight && MathF.Abs(bearingY - animFloorLocalY) > 0.045f))
                        anim.ForceRefreshFloorY();

                    float buried = bearingY - colBottomLocalY;
                    bool genuineTunnel = (!anim.OnGround && bearThick >= 0.34f && buried > 0.30f) || (bearThick >= 0.48f && buried > 0.42f);
                    if (localControl && genuineTunnel && colBottomLocalY >= gy - 0.28f)
                    {
                        float liftMetres = MathF.Min(MathF.Max(0f, buried - 0.12f), 0.08f);
                        if (liftMetres > 0.005f)
                        {
                            float liftSim = ConvertUnits.ToSimUnits(liftMetres * upm);
                            colBody.Position = new Vector2(colBody.Position.X, colBody.Position.Y + liftSim);
                            if (colBody.LinearVelocity.Y < 0f)
                                colBody.LinearVelocity = new Vector2(colBody.LinearVelocity.X, 0f);
                            anim.ForceRefreshFloorY();
                        }
                    }
                }
            }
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
                    try { boundWorld.Remove(chunk.Body); } catch { }
                    chunk.Body = null;
                }
                chunk.Fixtures.Clear();
            }
        }
    }

    private static bool EnsureChunk(SnowField field, Submarine frame, Vector2 frameOffset, int bucket, double now, float upm, float chunkW)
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
        if (chunk.LastSectionStamp == stamp && (!chunk.Settling || chunk.UpdatedAt == now))
        {
            if (offsetChanged && chunk.Body != null)
            {
                chunk.Body.Position = ConvertUnits.ToSimUnits(-frameOffset);
                chunk.LastFrameOffset = frameOffset;
            }
            return false;
        }

        Span<Vec2> runPoints = stackalloc Vec2[256];
        Span<int> runStarts = stackalloc int[32];
        Span<int> runCounts = stackalloc int[32];
        Span<bool> runOneWay = stackalloc bool[32];
        Span<Vec2> prevGhosts = stackalloc Vec2[32];
        Span<Vec2> nextGhosts = stackalloc Vec2[32];

        int pointCount = SnowBearingProfile.ExtractRuns(
            field, leftX, rightX,
            runPoints, Span<float>.Empty, runStarts, runCounts, runOneWay,
            prevGhosts, nextGhosts, out int runCount);

        chunk.LastSectionStamp = stamp;
        chunk.Settling = false;
        chunk.UpdatedAt = now;
        chunk.LastFrameOffset = frameOffset;

        if (pointCount < 3 || runCount == 0)
        {
            ClearChunkFixtures(chunk);
            return true;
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
            if (UpdateBearingFixtures(chunk.Body, chunk.Fixtures, runPoints, runStarts, runCounts, runOneWay, prevGhosts, nextGhosts, runCount, upm,
                ConvertUnits.ToSimUnits(-frameOffset), offsetChanged, out chunk.Settling)) return false;
            if (offsetChanged) chunk.Body.Position = ConvertUnits.ToSimUnits(-frameOffset);
            ClearChunkFixtures(chunk);
        }

        int fixturesAdded = BuildBearingFixtures(
            chunk.Body, runPoints, runStarts, runCounts, runOneWay, prevGhosts, nextGhosts,
            runCount, frame, upm, chunk.Fixtures);

        if (fixturesAdded == 0)
        {
            ClearChunkFixtures(chunk);
            return true;
        }

        SupportBuilds++;
        return true;
    }

    internal static bool UpdateBearingFixtures(Body body, List<Fixture> fixtures, ReadOnlySpan<Vec2> points,
        ReadOnlySpan<int> starts, ReadOnlySpan<int> counts, ReadOnlySpan<bool> oneWay, ReadOnlySpan<Vec2> prev, ReadOnlySpan<Vec2> next,
        int runs, float upm, Vector2 position, bool moved, out bool settling)
    {
        settling = false;
        if (body?.World == null || body.World.IsLocked || fixtures.Count != runs) return false;
        float scale = ConvertUnits.ToSimUnits(upm);
        float xEps = 0.0001f * scale;
        float yEps = 0.00045f * scale;
        float minStep = -0.012f * scale;
        float maxStep = 0.002f * scale;
        float minDistSq = 4f * Settings.LinearSlop * Settings.LinearSlop;

        for (int r = 0; r < runs; r++)
        {
            if (fixtures[r].Shape is not ChainShape s || s.Vertices.Count != counts[r] ||
                fixtures[r].UserData is not SupportFixtureMeta m || m.OneWay != oneWay[r]) return false;
            int start = starts[r], count = counts[r];
            Vertices verts = s.Vertices;
            for (int k = 0; k < count; k++)
            {
                Vec2 p = points[start + k];
                if (!float.IsFinite(p.X + p.Y) || MathF.Abs(p.X * scale - verts[k].X) > xEps) return false;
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
                float dy = points[start + k].Y * scale - v.Y;
                if (MathF.Abs(dy) < yEps) continue;
                float change = Math.Clamp(dy, minStep, maxStep);
                verts[k] = new Vector2(v.X, v.Y + change);
                settling |= change != dy;
                moved = true;
            }
            s.PrevVertex = Ghost(prev[r], s.PrevVertex, verts[0], verts[1], scale, xEps, minStep, maxStep, minDistSq, ref settling);
            s.NextVertex = Ghost(next[r], s.NextVertex, verts[^1], verts[^2], scale, xEps, minStep, maxStep, minDistSq, ref settling);
        }
        if (moved) body.SetTransformIgnoreContacts(ref position, 0f);
        return true;
    }

    private static Vector2 Ghost(Vec2 p, Vector2 previous, Vector2 end, Vector2 neighbor, float scale, float xEps, float minStep, float maxStep, float minDistSq, ref bool settling)
    {
        Vector2 g = new(p.X * scale, p.Y * scale);
        if (!float.IsFinite(g.X + g.Y) || Vector2.DistanceSquared(g, end) <= minDistSq) return end + (end - neighbor);
        if (MathF.Abs(g.X - previous.X) > xEps) return g;
        float dy = g.Y - previous.Y;
        float step = Math.Clamp(dy, minStep, maxStep);
        settling |= step != dy;
        return new Vector2(g.X, previous.Y + step);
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
            try { chunk.Body.Remove(chunk.Fixtures[i]); } catch { }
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
        int runCount, Submarine frame, float upm, List<Fixture> outFixtures)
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
                if (!float.IsFinite(pt.X + pt.Y)) continue;
                Vector2 simPt = new(pt.X * scale, pt.Y * scale);
                if (verts.Count > 0 && Vector2.DistanceSquared(verts[^1], simPt) <= minDistSq) continue;
                verts.Add(simPt);
            }
            if (verts.Count < 3) continue;

            ChainShape shape = new(verts, createLoop: false)
            {
                PrevVertex = ResolveGhost(hasGhosts ? prevGhosts[r] : new Vec2(float.NaN, float.NaN), verts[0], verts[1], scale, minDistSq),
                NextVertex = ResolveGhost(hasGhosts ? nextGhosts[r] : new Vec2(float.NaN, float.NaN), verts[^1], verts[^2], scale, minDistSq)
            };

            Fixture fix = body.CreateFixture(shape, Physics.CollisionWall, PassengerCategories);
            fix.UserData = new SupportFixtureMeta(frame, runOneWay[r]);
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
        phase = track.Valid ? track.Support.Phase.ToString() : "Invalid";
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
        forceN = track.StanceWeight * 900f;
        sinkage = track.Sinkage;
        phase = track.Support.Phase.ToString();
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetFootTrack(Character character, LimbType limbType, out FootTrack track)
    {
        track = default;
        if (character == null || limbType is not (LimbType.LeftFoot or LimbType.RightFoot) ||
            !characters.TryGetValue(character, out CharacterState st)) return false;
        track = limbType == LimbType.LeftFoot ? st.Left : st.Right;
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
                RemoveCharacter(c);
                continue;
            }
#if CLIENT
            if (localOnly && !ReferenceEquals(c, Character.Controlled) && GameMain.GameScreen?.Cam is { } cam &&
                Vector2.DistanceSquared(c.WorldPosition, cam.Position) > 2400f * 2400f)
            {
                RemoveCharacter(c);
                continue;
            }
#endif
            ref CharacterState st = ref CollectionsMarshal.GetValueRefOrAddDefault(characters, c, out bool exists);
            if (!exists) st = RentCharacterState();
            StepCharacter(field, c, st, dt, upm, localOnly);
        }

        if (!localOnly) StepDynamicItems(field, dt, upm);

        staleCharacters.Clear();
        foreach (KeyValuePair<Character, CharacterState> kv in characters)
            if (kv.Key.Removed || !kv.Key.Enabled) staleCharacters.Add(kv.Key);
        for (int i = 0; i < staleCharacters.Count; i++)
            RemoveCharacter(staleCharacters[i]);
    }

    private static void StepCharacter(SnowField field, Character c, CharacterState st, float dt, float upm, bool localOnly)
    {
        AnimController anim = c.AnimController;
        if (anim == null) return;

        Vector2 offset = (c.Submarine?.Position ?? Vector2.Zero) - WeatherMap.Frame;
        Vector2 subVel = c.Submarine?.Velocity ?? Vector2.Zero;

        Limb torsoLimb = null, leftFoot = null, rightFoot = null;
        Limb[] limbs = anim.Limbs;
        if (limbs == null) return;
        for (int i = 0; i < limbs.Length; i++)
        {
            Limb l = limbs[i];
            if (l == null) continue;
            switch (l.type)
            {
                case LimbType.Torso: torsoLimb = l; break;
                case LimbType.LeftFoot: leftFoot = l; break;
                case LimbType.RightFoot: rightFoot = l; break;
            }
        }

        Body torso = torsoLimb?.body?.FarseerBody;
        bool horizontal = torso != null && MathF.Abs(MathF.Sin(torso.Rotation)) > 0.85f;
        if (c.IsKnockedDownOrRagdolled || c.IsRagdolled || !c.CanMove || c.IsDead || horizontal)
        {
            st.Left = st.Right = default;
            ProcessProneBody(field, limbs, st, offset, subVel, dt, upm, localOnly);
            st.WasOnGround = st.Landing.Supported;
            st.PrevDir = anim.Dir;
            return;
        }

        st.Landing.Sample(anim.OnGround, float.PositiveInfinity,
            MathF.Max(0f, -(anim.Collider?.LinearVelocity.Y ?? 0f)), 0f, dt);

        bool dirFlipped = st.PrevDir != 0f && MathF.Sign(anim.Dir) != MathF.Sign(st.PrevDir);
        bool landedNow = !st.WasOnGround && anim.OnGround;
        float colliderVx = anim.Collider?.LinearVelocity.X ?? 0f;
        bool brakingOrTurning = dirFlipped || (MathF.Abs(colliderVx) > 0.85f &&
            (MathF.Abs(anim.TargetMovement.X) < 0.05f || MathF.Sign(anim.TargetMovement.X) != MathF.Sign(colliderVx)));

        bool hasLeft = TryReadLimbSole(leftFoot, offset, upm, out Vec2 lSole, out Vec2 lHeel, out Vec2 lToe);
        bool hasRight = TryReadLimbSole(rightFoot, offset, upm, out Vec2 rSole, out Vec2 rHeel, out Vec2 rToe);

        ProcessFootContinuous(field, c, anim, leftFoot, ref st.Left,
            hasLeft, lSole, lHeel, lToe, hasRight, rSole.Y,
            colliderVx, brakingOrTurning, landedNow, subVel, dt, localOnly);

        ProcessFootContinuous(field, c, anim, rightFoot, ref st.Right,
            hasRight, rSole, rHeel, rToe, hasLeft, lSole.Y,
            colliderVx, brakingOrTurning, landedNow, subVel, dt, localOnly);

        st.PrevDir = anim.Dir;
        st.WasOnGround = anim.OnGround;

        float sink = MathF.Max(st.Left.Loaded ? st.Left.Sinkage : 0f, st.Right.Loaded ? st.Right.Sinkage : 0f);
        float sinkRate = sink > st.AvgSinkage ? 16f : 7.5f;
        st.AvgSinkage += (sink - st.AvgSinkage) * (1f - MathF.Exp(-dt * sinkRate));
    }

    private static bool TryReadLimbSole(Limb foot, Vector2 offset, float upm, out Vec2 sole, out Vec2 heel, out Vec2 toe)
    {
        sole = heel = toe = default;
        if (foot == null || foot.Removed || foot.IsSevered || foot.body?.FarseerBody is not { Enabled: true } body) return false;
        return ReadBodySole(body, offset, upm, out sole, out heel, out toe, out _);
    }

    private static bool ProcessFootContinuous(
        SnowField field, Character c, AnimController anim, Limb foot, ref FootTrack track,
        bool hasSole, Vec2 sole, Vec2 heel, Vec2 toe, bool hasOtherFoot, float otherFootY,
        float colliderVx, bool brakingOrTurning, bool landedNow, Vector2 subVel, float dt, bool localOnly)
    {
        if (!hasSole || foot?.body?.FarseerBody is not { Enabled: true } body)
        {
            track = default;
            return false;
        }

        Vector2 vSim = body.LinearVelocity + subVel;
        Vec2 prevSole = track.Valid ? track.Sole : sole;
        Vec2 footVel = track.Valid && (sole - prevSole).LengthSquared() < 0.16f
            ? (sole - prevSole) / dt : new Vec2(vSim.X, vSim.Y);
        float downSpeed = MathF.Max(0f, -footVel.Y);

        bool hasField = field.SampleUnderfoot(sole, 0.55f, out float fBaseDepth, out float fTreadDepth, out float fComp, out float fGroundY, out _);
        if (!hasField || fBaseDepth < SnowField.MinRenderDepth)
        {
            BootSupport missing = track.Support;
            missing.Sample(sole.X, 0, footVel.X, footVel.Y, anim.OnGround, false,
                hasOtherFoot && sole.Y > otherFootY + .08f, false, false, dt);
            track = new FootTrack
            {
                Support = missing,
                Valid = true,
                PrevSole = prevSole,
                Sole = sole,
                Heel = heel,
                Toe = toe,
                LastVelocity = footVel,
                GroundY = fGroundY,
                BearingY = fGroundY,
                OnGround = anim.OnGround,
                Footing = SnowFooting.Bare
            };
#if CLIENT
#if CLIENT && SNOW_RD
            using (Diagnostics.FrameCosts.SnowAudio.Measure())
#endif
            FootAudioObserver?.Invoke(c, foot, sole, 0f, 0f, 0f, 0f, colliderVx, downSpeed, false, false);
#endif
            return false;
        }

        float bankTopY = fGroundY + fBaseDepth;
        float bearingY = SnowBearingProfile.TrySampleBearingAt(field, sole.X, sole.Y, out float macroBearY, out _, out _)
            ? macroBearY : fGroundY + SnowBearingProfile.RawBearingThickness(fBaseDepth, fTreadDepth, fComp);

        // Separate airborne swing phase from true stance support using sole height vs H_bearing, vy, and contact hysteresis.
        float clearance = sole.Y - bearingY;
        float absVx = MathF.Abs(footVel.X);
        float absColliderVx = MathF.Abs(colliderVx);
        bool inSnowBand = sole.Y <= bankTopY + 0.04f && sole.Y >= fGroundY - 0.18f;
        BootSupport support = track.Support;
        bool wasLocked = support.Planted;
        bool hardLanding = landedNow && downSpeed > .75f;
        bool raised = hasOtherFoot && absColliderVx > .32f &&
            otherFootY < sole.Y - (wasLocked ? .078f : .052f);
        bool stanceLocked = support.Sample(sole.X, clearance, footVel.X, footVel.Y,
            anim.OnGround, inSnowBand, raised, hardLanding, brakingOrTurning, dt);
        hardLanding = support.Stamp && (hardLanding || support.ImpactSpeed > 1.65f);

        float wSlip = 1f - SmoothStep(SnowTuning.StanceSlipLow, SnowTuning.StanceSlipHigh, absVx);
        if (hardLanding || downSpeed > 0.80f) wSlip = MathF.Max(wSlip, Math.Clamp(0.75f + downSpeed * 0.15f, 0.75f, 1f));
        if (brakingOrTurning) wSlip = MathF.Max(wSlip, 0.85f);

        float wLow = hasOtherFoot ? SmoothStep(-0.04f, 0.03f, otherFootY - sole.Y) : 1f;
        float moveFactor = SmoothStep(0.15f, 0.60f, absColliderVx);
        float stanceWeight = stanceLocked
            ? Math.Clamp(MathF.Max(0.46f, wSlip * (1f + (wLow - 1f) * moveFactor)), 0f, 1f)
            : 0f;

        if (support.Stamp)
        {
            // Capture the sole once. Subsequent samples integrate pressure about this anchor.
            // There is no moving stamp during stance, even at low frame rates.
            float half = SnowTuning.FootKernelHalfWidth;
            float pitch = MathF.Abs(toe.X - heel.X) > .03f
                ? Math.Clamp((toe.Y - heel.Y) / (toe.X - heel.X), -.14f, .14f) : 0f;
            Vec2 axis = new(half, pitch * half);
            float speed = MathF.Max(downSpeed, support.ImpactSpeed);
            float load = hardLanding ? 1f : .76f + .19f * stanceWeight;
            Vec2 plant = new(support.AnchorX, MathF.Min(sole.Y, bearingY));
            support.BeginLoading(plant, axis, load, fComp);
            if (hardLanding || absColliderVx > .18f || speed > .38f)
            {
                float side = MathF.Abs(pitch) > .035f ? -MathF.Sign(pitch) : -MathF.Sign(colliderVx);
                field.EmitBootImpact(plant + axis * side, colliderVx, speed, fComp, hardLanding);
            }
        }
        bool predictLocal = localOnly
#if CLIENT
            && ReferenceEquals(c, Character.Controlled)
#endif
            ;
        SnowPayload carry = track.Carry;
        if ((!localOnly || predictLocal) && support.Remaining > 0 && stanceLocked)
        {
            float drop = support.Integrate(field, colliderVx, dt, predicted: predictLocal);
            if (!localOnly && drop > 0) Intro.IntroDirectorServer.RecordTread(c, drop);
            field.SampleUnderfoot(sole, .55f, out fBaseDepth, out fTreadDepth, out fComp, out fGroundY, out _);
            bankTopY = fGroundY + fBaseDepth;
        }
        // Deep-snow swept-volume excavation & forward carry during immersed swing/push (zero false air trenches)
        if ((!localOnly || predictLocal) && track.Valid && inSnowBand && anim.OnGround &&
            (fBaseDepth >= 0.22f || carry.Mass > 0.0) && sole.Y < bankTopY - 0.035f)
        {
            field.SweepFootCarry(prevSole, sole, footVel, dt, ref carry, predicted: predictLocal);
        }
        else if (carry.Mass > 0.0)
        {
            // Foot cleared the drift: release any residual snow cleanly at toe (or clear local predicted carry budget)
            if (!localOnly)
                field.DepositPayload(sole, 0.26f, ref carry, -1, 0.16f);
            else
                carry = default;
        }

        float fFrontDepth = fTreadDepth + (fBaseDepth - fTreadDepth) * SnowTuning.FrontLipRatio;
        float sinkage = Math.Clamp(bankTopY - sole.Y, 0f, MathF.Max(0f, fBaseDepth));

        if (SnowLiveTrace.SampleStep && (!localOnly
#if CLIENT
            || ReferenceEquals(c, Character.Controlled)
#endif
            ))
        {
            SnowLiveTrace.Write("limb.contact",
                $"actor={c.ID} limb={foot.type} sw={stanceWeight:F2} lock={stanceLocked} soleY={sole.Y:F3} bearY={bearingY:F3} diff={clearance:F3} hB={fBaseDepth:F3} hT={fTreadDepth:F3} hF={fFrontDepth:F3} onG={anim.OnGround}");
        }

        track = new FootTrack
        {
            Valid = true,
            Loaded = inSnowBand && stanceLocked,
            Support = support,
            Carry = carry,
            StanceWeight = stanceWeight,
            Sinkage = sinkage,
            PrevSole = prevSole,
            Sole = sole,
            Heel = heel,
            Toe = toe,
            LastVelocity = footVel,
            GroundY = fGroundY,
            BearingY = bearingY,
            HBack = fBaseDepth,
            HTread = fTreadDepth,
            HFront = fFrontDepth,
            OnGround = anim.OnGround,
            Footing = new SnowFooting(fBaseDepth, fComp, fBaseDepth * (1f - fComp), sinkage)
        };
#if CLIENT
#if CLIENT && SNOW_RD
        using (Diagnostics.FrameCosts.SnowAudio.Measure())
#endif
        FootAudioObserver?.Invoke(c, foot, sole, stanceWeight, fBaseDepth, fComp, sinkage, colliderVx, downSpeed, inSnowBand, landedNow);
#endif
        return inSnowBand && stanceWeight > 0.25f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ProneLimbWidth(LimbType type) => type switch
    {
        LimbType.Head => 0.19f,
        LimbType.Torso => 0.34f,
        LimbType.Waist => 0.30f,
        LimbType.LeftThigh or LimbType.RightThigh => 0.16f,
        LimbType.LeftLeg or LimbType.RightLeg => 0.12f,
        LimbType.LeftArm or LimbType.RightArm => 0.11f,
        LimbType.LeftFoot or LimbType.RightFoot => 0.10f,
        _ => 0f
    };

    private static void ProcessProneBody(
        SnowField field, Limb[] limbs, CharacterState st, Vector2 offset, Vector2 subVel,
        float dt, float upm, bool localOnly)
    {
        Span<PronePatch> patches = stackalloc PronePatch[12];
        int count = 0, largest = 0;
        float area = 0f, mass = 0f, momentumY = 0f, normalImpulse = 0f;
        float clearance = float.PositiveInfinity;

        for (int i = 0; i < limbs.Length; i++)
        {
            Limb limb = limbs[i];
            if (limb == null || limb.Removed || limb.IsSevered || limb.body?.FarseerBody is not { Enabled: true } body) continue;
            mass += body.Mass;
            momentumY += body.Mass * body.LinearVelocity.Y;

            float width = ProneLimbWidth(limb.type);
            if (width <= 0f || count >= patches.Length) continue;
            if (!ReadBodySole(body, offset, upm, out Vec2 sole, out _, out _, out float span, clampToBoot: false)) continue;
            if (!field.SampleUnderfoot(sole, 0.35f, out float fBase, out float fTread, out _, out float fGy, out _)) continue;

            float topY = fGy + MathF.Max(fTread, fBase);
            if (fBase >= SnowField.MinRenderDepth) clearance = MathF.Min(clearance, sole.Y - topY);
            if (fBase < SnowField.MinRenderDepth || sole.Y > topY + 0.025f || sole.Y < fGy - 0.06f) continue;

            float patchArea = span * width * (MathF.PI * 0.25f);
            patches[count] = new PronePatch(sole, span * 0.5f, patchArea, body.LinearVelocity.X + subVel.X);
            if (patchArea > patches[largest].Area) largest = count;
            count++;
            area += patchArea;
            if (contactForces.TryGetValue(body, out NativeImpulse impulse)) normalImpulse += impulse.Normal;
        }

        if (!(mass > 0f)) return;
        float down = MathF.Max(0f, -momentumY / mass);
        float impactSpeed = st.Landing.Sample(count != 0, clearance, down, normalImpulse / mass - SnowMaterial.Gravity * dt, dt);
        if (count == 0) return;

        float pressure = mass * SnowMaterial.Gravity / area;
        float impulsePerArea = mass * impactSpeed / area;
        for (int i = 0; i < count; i++)
        {
            PronePatch patch = patches[(largest + i) % count];
            field.StampProne(patch.Sole, patch.Half, pressure, impulsePerArea, patch.Vx, dt, localOnly, i == 0);
        }
        st.AvgSinkage = field.SampleUnderfoot(patches[largest].Sole, 0.35f, out float back, out float tread, out _, out _, out _) ? back - tread : 0f;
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
            if (field.FindCover(sole, 0.32f, includePrediction: false) < 0) continue;
            float vx = body.LinearVelocity.X;
            float plowBoost = MathF.Min(0.22f, MathF.Abs(vx) * 0.08f);
            field.StampBody(sole, MathF.Max(0.14f, span * 0.5f), Math.Clamp(loadForce / 1100f + plowBoost, 0.28f, 0.96f), vx, predicted: false);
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
            plowWork: load.PlowWork, shearWork: load.ShearWork, resolvedTyre: load.ResolvedTyre, tyreRadius: load.TyreRadius) > 0f;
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