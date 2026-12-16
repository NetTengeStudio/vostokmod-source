using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using FarseerPhysics;
using FarseerPhysics.Collision;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Vector2 = Microsoft.Xna.Framework.Vector2;

namespace Vostok.Vehicles.Physics;

[SkipLocalsInit]
internal sealed class VehicleProjectileFlight
{
    [Flags]
    internal enum FlightFlags : ushort
    {
        None = 0,
        PhysicsWasEnabled = 1 << 0,
        WaitingForContact = 1 << 1,
        Controlled = 1 << 2,
        Homing = 1 << 3,
        LinkVisible = 1 << 4
    }

    [Flags]
    internal enum FlightArchetype : byte
    {
        Ballistic = 0,
        Guidance = 1 << 0,
        Fuze = 1 << 1,
        ActiveProtection = 1 << 2
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FlightHot
    {
        internal Vector2 Position, Velocity, Acceleration, LaunchDirection;
        internal float Age, Travelled, Integrity, VisibilityClock;
        internal FixedStepClock Clock;
        internal ushort ColdSlot;
        internal FlightFlags Flags;
        internal FlightArchetype Archetype;
        internal byte Side;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly bool Has(FlightFlags flag) => (Flags & flag) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Set(FlightFlags flag, bool value) => Flags = value ? (Flags | flag) : (Flags & ~flag);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FlightCold
    {
        internal ulong Epoch, PresentationClock;
        internal float ArmingDistanceSim, ProximityRadiusSq;
        internal VehicleProjectileSpec Spec;
        internal VehicleMissileSpec Missile;
        internal VehicleHomingSpec HomingSpec;
        internal Combat.CommandGuidanceState Guidance;
        internal Combat.SeekerState Seeker;
        internal Combat.HomingState Track;
        internal Item Launcher;
        internal VostokVehicleComponent LauncherTracked;
        internal Character GuidanceOwner;
        internal VehicleSeekerVisibility SeekerVisibility;
    }

    internal const uint ProjectileTag = 0x20000u;

    private readonly EntityStateStore<Projectile, FlightHot> flights = new();
    private readonly SweptRaySolver solver = new();
    private SubmarineFrame[] frameBuffer = Array.Empty<SubmarineFrame>();
    private FlightCold[] coldPool = new FlightCold[256];
    private ushort[] coldFree = new ushort[256];
    private int coldTop;
    private int coldFreeCount;
    private double nextBroadcast;
    private bool stepping;

    internal bool HasCapacity => flights.Count < ushort.MaxValue;

    internal bool Owns(Projectile projectile) =>
        projectile?.Item is { } item && flights.Index(item.ID, projectile) >= 0;

    internal float Travelled(Projectile projectile)
    {
        int slot = projectile?.Item is { } item ? flights.Index(item.ID, projectile) : -1;
        return slot >= 0 ? flights.At(slot).Travelled : -1f;
    }

    internal float Integrity(Projectile projectile)
    {
        int slot = projectile?.Item is { } item ? flights.Index(item.ID, projectile) : -1;
        return slot >= 0 ? flights.At(slot).Integrity : 1f;
    }

    internal bool Register(Projectile projectile, in VehicleProjectileSpec spec)
    {
        if (projectile?.Item?.body is not { Enabled: true } body || projectile.Item.ID == 0) return false;

        float rotation = body.Rotation;
        Vector2 position = ConvertUnits.ToSimUnits(projectile.Item.WorldPosition);
        Item launcher = ResolveLauncher(projectile);
        Vector2 inherited = launcher?.body?.FarseerBody is { } chassis
            ? chassis.GetLinearVelocityFromWorldPoint(position - (launcher.Submarine?.SimPosition ?? Vector2.Zero)) +
              (launcher.Submarine?.Velocity ?? Vector2.Zero)
            : projectile.Item.Submarine?.Velocity ?? Vector2.Zero;

        rotation += BallisticRng.ComputeDispersion(projectile, in spec, out float velocityFactor);
        (float sin, float cos) = MathF.SinCos(rotation);
        Vector2 direction = new(cos, sin);
        Vector2 velocity = direction * (spec.MuzzleVelocityMetersPerSecond * velocityFactor) + inherited;

        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) ||
            !float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y)) return false;

        int slot = flights.Index(projectile.Item.ID, projectile);
        if (slot >= 0)
        {
            ref FlightHot existing = ref flights.At(slot);
            ref FlightCold existingCold = ref coldPool[existing.ColdSlot];
            existing.Position = position;
            existing.Velocity = velocity;
            existing.LaunchDirection = direction;
            existingCold.Launcher = launcher;
            existingCold.Spec = spec;
            existingCold.ArmingDistanceSim = spec.ArmingDistanceMetres * VehicleWorldScale.Range;
            existingCold.LauncherTracked = launcher?.GetComponent<VostokVehicleComponent>();
#if SERVER
            VehicleProjectileChannel.Send(projectile.Item, existingCold.Epoch, Motion(in existing, false), reliable: true);
#endif
            return true;
        }

        if (!HasCapacity) return false;

        string prefabId = projectile.Item.Prefab.Identifier.Value;
        VehicleProjectileCatalog.TryGetMissile(prefabId, out VehicleMissileSpec missile);
        VehicleHomingSpec homingSpec = default;
        bool authoritative = IsAuthoritative();
        bool homing = missile.Guidance == VehicleMissileGuidance.Homing &&
                      VehicleProjectileCatalog.TryGetHoming(prefabId, out homingSpec);

        VostokVehicleComponent launchTracked = launcher?.GetComponent<VostokVehicleComponent>();
        FlightFlags flags = FlightFlags.LinkVisible;
        if (body.PhysEnabled) flags |= FlightFlags.PhysicsWasEnabled;
        if (authoritative && missile.Commanded) flags |= FlightFlags.Controlled;
        if (authoritative && homing) flags |= FlightFlags.Homing;

        FlightArchetype archetype = FlightArchetype.Ballistic;
        if (missile.Motor || missile.Guided || (flags & (FlightFlags.Controlled | FlightFlags.Homing)) != 0)
            archetype |= FlightArchetype.Guidance;
        if (authoritative && missile.ProximityFuze > 0f)
            archetype |= FlightArchetype.Fuze;
        if (authoritative && VehicleActiveProtection.Engageable(in spec, missile.Motor))
            archetype |= FlightArchetype.ActiveProtection;

        ushort coldSlot = AllocCold();
        ulong epoch = VehicleEntityEpoch.Ensure(projectile.Item, VehicleProjectileChannel.EpochTag);

        coldPool[coldSlot] = new FlightCold
        {
            Epoch = epoch,
            ArmingDistanceSim = spec.ArmingDistanceMetres * VehicleWorldScale.Range,
            ProximityRadiusSq = missile.ProximityFuze * missile.ProximityFuze,
            Spec = spec,
            Missile = missile,
            HomingSpec = homingSpec,
            Seeker = (flags & FlightFlags.Homing) != 0 ? BallisticGuidancePipeline.Cue(launcher, position, projectile.Item.ID) : default,
            Track = new Combat.HomingState { Profile = homingSpec.Profile },
            Launcher = launcher,
            LauncherTracked = launchTracked,
            GuidanceOwner = launcher == null ? null : VostokVehicleRiderComponent.WeaponOperator(launcher)
        };

        flights.Upsert(projectile.Item.ID, projectile) = new FlightHot
        {
            Position = position,
            Velocity = velocity,
            LaunchDirection = direction,
            Integrity = 1f,
            ColdSlot = coldSlot,
            Flags = flags,
            Archetype = archetype,
            Side = (byte)(launchTracked?.VehicleTeam ?? 0)
        };

        body.FarseerBody.Mass = spec.MassKg;
        body.FarseerBody.LinearVelocity = velocity - (projectile.Item.Submarine?.Velocity ?? Vector2.Zero);
        body.PhysEnabled = false;
#if SERVER
        ref FlightHot added = ref flights.At(flights.Index(projectile.Item.ID, projectile));
        VehicleProjectileChannel.Send(projectile.Item, epoch, Motion(in added, false), reliable: true);
#endif
        return true;
    }

    internal void Step(float dt)
    {
        if (!float.IsFinite(dt) || dt <= 0f || GameMain.World == null ||
            Screen.Selected is not GameScreen || GameMain.GameSession?.GameMode?.Paused == true) return;
        stepping = true;
        try { StepAll(dt); }
        finally { stepping = false; }
    }

    private void StepAll(float dt)
    {
        int total = flights.Count;
        if (total == 0) return;

        bool authoritative = IsAuthoritative();
        double now = Timing.TotalTime;
        bool broadcast = now >= nextBroadcast;
        if (broadcast) nextBroadcast = now + 0.05;

        int loadedCount = Submarine.Loaded.Count;
        if (frameBuffer.Length < loadedCount) Array.Resize(ref frameBuffer, loadedCount);
        SubmarineFrameTable frames = new(frameBuffer, loadedCount);

        for (int i = total - 1; i >= 0; i--)
        {
            ref FlightHot hot = ref flights.At(i);
            ref FlightCold cold = ref coldPool[hot.ColdSlot];
            Projectile projectile = flights.OwnerAt(i);
            Item shell = projectile.Item;
#if CLIENT
            if (!authoritative && shell != null && ApplyNetworkState(ref hot, ref cold, shell))
            {
                Remove(i, false);
                continue;
            }
#endif
            if (shell is not { Removed: false, HiddenInGame: false } || shell.body is not { Enabled: true })
            {
#if SERVER
                if (shell != null) VehicleProjectileChannel.Send(shell, cold.Epoch, Motion(in hot, true));
#endif
                Remove(i, false);
                continue;
            }

            if (!authoritative && hot.Has(FlightFlags.WaitingForContact))
            {
                hot.Age += dt;
                if (hot.Age > cold.Spec.LifetimeSeconds)
                {
                    shell.HiddenInGame = true;
                    Remove(i, false);
                }
                continue;
            }

            hot.Clock.Add(dt);
            ulong frameMask = frames.ComputeTrajectoryMask(hot.Position, hot.Velocity, dt);
            bool stopped = hot.Archetype == FlightArchetype.Ballistic
                ? StepCore<BallisticStepPolicy>(in frames, frameMask, ref hot, ref cold, projectile, shell, authoritative)
                : StepCore<ComplexStepPolicy>(in frames, frameMask, ref hot, ref cold, projectile, shell, authoritative);

#if SERVER
            if (broadcast || stopped)
                VehicleProjectileChannel.Send(shell, cold.Epoch, Motion(in hot, stopped));
#else
            VehicleShellVoices.Report(shell, ConvertUnits.ToDisplayUnits(hot.Position), ConvertUnits.ToDisplayUnits(hot.Velocity),
                cold.Spec.CaliberMeters, cold.Missile.Motor && hot.Age < cold.Missile.BurnSeconds);
#endif
            if (stopped)
            {
                if (authoritative && !shell.Removed && !shell.HiddenInGame) Entity.Spawner?.AddItemToRemoveQueue(shell);
                Remove(i, false);
            }
        }
        Array.Clear(frameBuffer, 0, loadedCount);
    }

    private bool StepCore<TPolicy>(in SubmarineFrameTable frames, ulong frameMask, ref FlightHot hot, ref FlightCold cold, Projectile projectile, Item shell, bool authoritative)
        where TPolicy : struct, IFlightStepPolicy
    {
        bool stopped = false;
        bool transformDirty = false;
        Hull cachedHull = shell.CurrentHull;
        int steps = 0;

        while (steps++ < 32 && hot.Clock.Take(VehicleBallistics.FixedStepSeconds))
        {
            const float step = VehicleBallistics.FixedStepSeconds;
            hot.Age += step;
            if (hot.Age >= cold.Spec.LifetimeSeconds)
            {
                if (authoritative) Entity.Spawner?.AddItemToRemoveQueue(shell);
                else shell.HiddenInGame = true;
                stopped = true;
                break;
            }

            TPolicy.PreIntegrate(ref hot, ref cold, shell, authoritative, step);

            Vector2 worldDisplay = ConvertUnits.ToDisplayUnits(hot.Position);
            if (cachedHull != null || frameMask != 0)
                cachedHull = Hull.FindHull(worldDisplay, cachedHull);

            bool submerged = cachedHull == null || (cachedHull.WaterVolume > 0f && worldDisplay.Y < cachedHull.WorldSurface);
            VehicleAir air = submerged ? VehicleAir.Water : VehicleFireSupport.AirFlight;

            VehicleBallistics.IntegrateFixed(ref hot.Position, ref hot.Velocity, in cold.Spec, in air, step, out Vector2 from, out Vector2 to);

            if (TPolicy.PostIntegrate(solver, in frames, frameMask, ref hot, ref cold, projectile, shell, from, to, step, authoritative, out bool queueDestroy))
            {
                if (queueDestroy) Entity.Spawner?.AddItemToRemoveQueue(shell);
                stopped = true;
                break;
            }

            hot.Travelled += Vector2.Distance(from, to);
            if (hot.Travelled >= cold.Spec.MaximumRangeMetres)
            {
                if (authoritative) Entity.Spawner?.AddItemToRemoveQueue(shell);
                else shell.HiddenInGame = true;
                stopped = true;
                break;
            }

            bool checkStart = steps == 1 || frameMask != 0;
            if (ResolveSweptCollisions(in frames, frameMask, checkStart, ref hot, in cold, projectile, shell, authoritative, from, to, step, out stopped))
            {
                cachedHull = shell.CurrentHull;
                if (stopped) break;
                transformDirty = true;
                if (hot.Has(FlightFlags.WaitingForContact)) break;
                continue;
            }

            transformDirty = true;
        }

        if (transformDirty && !stopped)
        {
            Hull finalHull = (cachedHull != null || frameMask != 0)
                ? Hull.FindHull(ConvertUnits.ToDisplayUnits(hot.Position), cachedHull)
                : null;
            CommitTransform(shell, hot.Position, hot.Velocity, finalHull);
        }

        return stopped;
    }

#if CLIENT
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ApplyNetworkState(ref FlightHot hot, ref FlightCold cold, Item shell)
    {
        if (!VehicleProjectileChannel.TryGet(shell, ref cold.PresentationClock, out ProjectileMotion confirmed)) return false;
        VehicleProjectileTrails.Clip(shell, confirmed.Position);
        hot.Position = confirmed.Position;
        hot.Velocity = confirmed.Velocity;
        hot.Acceleration = confirmed.Acceleration;
        hot.Age = confirmed.Age;
        hot.Travelled = confirmed.Travelled;
        hot.Set(FlightFlags.Controlled, confirmed.Commanded);
        hot.Set(FlightFlags.Homing, confirmed.Homing);
        hot.Set(FlightFlags.WaitingForContact, false);
        hot.Clock.Reset();
        if (!confirmed.Stopped) return false;
        if (shell.body != null && !shell.Removed) SyncTransform(shell, confirmed.Position, confirmed.Velocity);
        shell.HiddenInGame = true;
        return true;
    }
#endif

    private bool ResolveSweptCollisions(in SubmarineFrameTable frames, ulong frameMask, bool checkStart, ref FlightHot hot, in FlightCold cold, Projectile projectile, Item shell, bool authoritative, Vector2 from, Vector2 to, float step, out bool stopped)
    {
        stopped = false;
        bool hadImpact = false;
        Vector2 sweptStart = from;
        float remaining = step;
        int impacts = 0;

        while (solver.Sweep(in frames, frameMask, checkStart || impacts > 0, projectile, cold.Launcher, from, to, out SweptHit hitInfo))
        {
            hadImpact = true;
            remaining *= 1f - hitInfo.Fraction;
#if CLIENT
            VehicleProjectileTrails.Record(sweptStart, hitInfo.Point, cold.Spec.Type, shell);
#endif
            sweptStart = hitInfo.Point;
            hot.Position = hitInfo.Point;

            if (!authoritative)
            {
                hot.Set(FlightFlags.WaitingForContact, true);
                hot.Clock.Reset();
                break;
            }

            SyncTransform(shell, hot.Position, hot.Velocity);
            bool consumed = projectile.HandleProjectileCollision(hitInfo.Fixture, hitInfo.Normal, hot.Velocity);
            if (consumed || shell.Removed || shell.HiddenInGame || !shell.body.Enabled ||
                (!shell.body.FarseerBody.Enabled && !shell.body.FarseerBody.IsBullet))
            {
                stopped = true;
                return true;
            }

            hot.Velocity = shell.body.LinearVelocity + (shell.Submarine?.Velocity ?? Vector2.Zero);
            float speedSq = hot.Velocity.LengthSquared();
            if (speedSq < 0.0001f || ++impacts >= 8)
            {
                stopped = true;
                return true;
            }

            float invSpeed = SweptRaySolver.FastInvSqrt(speedSq);
            float speed = speedSq * invSpeed;
            float separation = MathF.Min(0.001f, speed * remaining);
            hot.Position += hot.Velocity * (invSpeed * separation);
            remaining = MathF.Max(0f, remaining - separation * invSpeed);
            from = hot.Position;
            sweptStart = from;
            to = from + hot.Velocity * remaining;
            hot.Position = to;
            if (remaining <= 0.000001f) break;
        }

#if CLIENT
        VehicleProjectileTrails.Record(sweptStart, hot.Position, cold.Spec.Type, shell);
        if (cold.Missile.Motor && hot.Age < cold.Missile.BurnSeconds)
            VehicleMotorPlume.Trail(shell, sweptStart, hot.Position, hot.Velocity, cold.Spec.CaliberMeters, hot.Age, cold.Missile.BurnSeconds);
#endif
        return hadImpact;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void SyncTransform(Item shell, Vector2 position, Vector2 velocity)
    {
        Hull hull = Hull.FindHull(ConvertUnits.ToDisplayUnits(position), shell.CurrentHull);
        CommitTransform(shell, position, velocity, hull);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CommitTransform(Item shell, Vector2 position, Vector2 velocity, Hull hull)
    {
        Submarine frame = hull?.Submarine;
        shell.CurrentHull = hull;
        shell.Submarine = frame;
        shell.body.Submarine = frame;
        shell.SetTransform(position - (frame?.SimPosition ?? Vector2.Zero), MathF.Atan2(velocity.Y, velocity.X),
            findNewHull: false, setPrevTransform: true);
        shell.body.FarseerBody.LinearVelocity = velocity - (frame?.Velocity ?? Vector2.Zero);
    }

    private static Item ResolveLauncher(Projectile projectile)
    {
        if (projectile.Launcher is { Removed: false } known) return known;
        if (projectile.User is not { Removed: false } user ||
            !VostokVehicleRiderComponent.TryGetSeat(user, out Item seated, out _) ||
            seated is not { Removed: false }) return null;
        projectile.Launcher = seated;
        return seated;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ProjectileMotion Motion(in FlightHot hot, bool stopped) =>
        new(hot.Position, hot.Velocity, hot.Acceleration, hot.Age, hot.Travelled,
            (byte)((stopped ? 1 : 0) | (hot.Has(FlightFlags.Controlled) ? 2 : 0) | (hot.Has(FlightFlags.Homing) ? 4 : 0)));

    internal void Publish(Combat.SignatureField field)
    {
        bool authoritative = IsAuthoritative();
        int count = flights.Count;
        for (int i = 0; i < count; i++)
        {
            ref FlightHot hot = ref flights.At(i);
            if ((hot.Archetype & FlightArchetype.Guidance) == 0) continue;

            ref FlightCold cold = ref coldPool[hot.ColdSlot];
            if (!cold.Missile.Motor && !cold.Missile.Guided) continue;

            Item shell = flights.OwnerAt(i).Item;
            if (shell is not { Removed: false, HiddenInGame: false }) continue;

            bool burning = cold.Missile.Motor && hot.Age < cold.Missile.BurnSeconds;
            field.Add(new Combat.TargetSignature
            {
                Handle = ProjectileTag | shell.ID,
                Entity = shell.ID,
                Generation = cold.Epoch,
                Kind = cold.Missile.Guided ? Combat.SignatureKind.Missile : Combat.SignatureKind.Rocket,
                Side = hot.Side,
                Position = hot.Position,
                Velocity = hot.Velocity,
                SizeMetres = cold.Spec.CaliberMeters * 12f,
                Contrast = burning ? 1f : 0.3f,
                Ultraviolet = burning ? 1f : 0f,
                CrossSection = cold.Missile.Guided ? 0.05f : 0.02f
            });

            if (hot.Has(FlightFlags.Controlled) &&
                cold.Launcher is { Removed: false, Condition: > 0f } &&
                cold.LauncherTracked is { } launcher &&
                (!authoritative ||
                 (cold.GuidanceOwner is { Removed: false, IsDead: false, IsIncapacitated: false } &&
                  VostokVehicleRiderComponent.WeaponOperator(cold.Launcher) == cold.GuidanceOwner &&
                  VehicleMissileSight.Beam(cold.Launcher, launcher, out _))))
            {
                launcher.Sensors.BeamHolders++;
            }
        }
    }

    internal void Retire(Item item)
    {
        int slot = item == null || stepping ? -1 : flights.Slot(item.ID);
        if (slot < 0 || flights.OwnerAt(slot).Item != item) return;
#if SERVER
        ref FlightHot hot = ref flights.At(slot);
        VehicleProjectileChannel.Send(item, coldPool[hot.ColdSlot].Epoch, Motion(in hot, true));
#endif
        Remove(slot, false);
    }

    private void Remove(int index, bool restore)
    {
        FlightHot old = flights.At(index);
        Projectile owner = flights.OwnerAt(index);
#if CLIENT
        VehicleShellVoices.End(owner.Item);
        if (owner.Item != null) VehicleMotorPlume.End(owner.Item);
#endif
        if (restore && owner.Item is { Removed: false, body: { } body })
            body.PhysEnabled = old.Has(FlightFlags.PhysicsWasEnabled);
        FreeCold(old.ColdSlot);
        flights.RemoveAt(index);
    }

    internal void Clear()
    {
        bool authoritative = IsAuthoritative();
        while (flights.Count > 0)
        {
            int last = flights.Count - 1;
            Item shell = flights.OwnerAt(last).Item;
            if (shell is { Removed: false })
            {
                shell.HiddenInGame = true;
                if (shell.body != null) shell.body.PhysEnabled = false;
                if (authoritative) Entity.Spawner?.AddItemToRemoveQueue(shell);
            }
            Remove(last, false);
        }
        Array.Clear(coldPool, 0, coldTop);
        coldTop = 0;
        coldFreeCount = 0;
        solver.Reset();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ushort AllocCold()
    {
        if (coldFreeCount > 0)
            return coldFree[--coldFreeCount];

        if (coldTop == coldPool.Length)
        {
            int nextSize = coldPool.Length * 2;
            Array.Resize(ref coldPool, nextSize);
            Array.Resize(ref coldFree, nextSize);
        }
        return (ushort)coldTop++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void FreeCold(ushort slot)
    {
        coldPool[slot] = default;
        coldFree[coldFreeCount++] = slot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAuthoritative() =>
        GameMain.NetworkMember == null || GameMain.NetworkMember.IsServer;

    private interface IFlightStepPolicy
    {
        static abstract void PreIntegrate(ref FlightHot hot, ref FlightCold cold, Item shell, bool authoritative, float step);
        static abstract bool PostIntegrate(SweptRaySolver solver, in SubmarineFrameTable frames, ulong frameMask, ref FlightHot hot, ref FlightCold cold, Projectile projectile, Item shell, Vector2 from, Vector2 to, float step, bool authoritative, out bool queueDestroy);
    }

    private readonly struct BallisticStepPolicy : IFlightStepPolicy
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void PreIntegrate(ref FlightHot hot, ref FlightCold cold, Item shell, bool authoritative, float step)
        {
            if (!authoritative)
                hot.Velocity += hot.Acceleration * step;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool PostIntegrate(SweptRaySolver solver, in SubmarineFrameTable frames, ulong frameMask, ref FlightHot hot, ref FlightCold cold, Projectile projectile, Item shell, Vector2 from, Vector2 to, float step, bool authoritative, out bool queueDestroy)
        {
            queueDestroy = false;
            return false;
        }
    }

    private readonly struct ComplexStepPolicy : IFlightStepPolicy
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void PreIntegrate(ref FlightHot hot, ref FlightCold cold, Item shell, bool authoritative, float step) =>
            BallisticGuidancePipeline.StepGuidanceAndPropulsion(ref hot, ref cold, shell, authoritative, step);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool PostIntegrate(SweptRaySolver solver, in SubmarineFrameTable frames, ulong frameMask, ref FlightHot hot, ref FlightCold cold, Projectile projectile, Item shell, Vector2 from, Vector2 to, float step, bool authoritative, out bool queueDestroy)
        {
            if (!authoritative || (hot.Archetype & (FlightArchetype.Fuze | FlightArchetype.ActiveProtection)) == 0)
            {
                queueDestroy = false;
                return false;
            }
            return BallisticGuidancePipeline.EvaluateFuzingAndDefence(solver, in frames, frameMask, ref hot, ref cold, projectile, shell, from, to, step, out queueDestroy);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct SubmarineFrame
    {
        internal readonly Submarine Submarine;
        internal readonly Vector2 SimPosition;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal SubmarineFrame(Submarine submarine)
        {
            Submarine = submarine;
            SimPosition = submarine.SimPosition;
        }
    }

    internal readonly ref struct SubmarineFrameTable
    {
        internal readonly ReadOnlySpan<SubmarineFrame> Frames;
        internal readonly int TotalCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal SubmarineFrameTable(Span<SubmarineFrame> storage, int count)
        {
            TotalCount = count;
            ref SubmarineFrame dst = ref MemoryMarshal.GetReference(storage);
            for (int i = 0; i < count; i++)
                Unsafe.Add(ref dst, i) = new SubmarineFrame(Submarine.Loaded[i]);
            Frames = storage[..count];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ulong ComputeTrajectoryMask(Vector2 position, Vector2 velocity, float dt)
        {
            int limit = TotalCount < 64 ? TotalCount : 64;
            if (limit == 0) return 0UL;

            const float pad = 4f;
            Vector2 end = position + velocity * MathF.Min(dt, 0.55f);
            Vector2 min = new(MathF.Min(position.X, end.X) - pad, MathF.Min(position.Y, end.Y) - pad);
            Vector2 max = new(MathF.Max(position.X, end.X) + pad, MathF.Max(position.Y, end.Y) + pad);

            ulong mask = 0UL;
            for (int i = 0; i < limit; i++)
            {
                if (VehicleFrames.Reaches(i, min, max))
                    mask |= 1UL << i;
            }
            return mask;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SweptHit
    {
        internal Fixture Fixture;
        internal Vector2 Point;
        internal Vector2 Normal;
        internal float Fraction;
    }

    [SkipLocalsInit]
    internal sealed class SweptRaySolver
    {
        private const Category SweepMask =
            Barotrauma.Physics.CollisionWall |
            Barotrauma.Physics.CollisionLevel |
            Barotrauma.Physics.CollisionItemBlocking |
            Barotrauma.Physics.CollisionCharacter;

        private readonly Func<Fixture, Vector2, Vector2, float, float> onFixture;
        private readonly Func<Fixture, bool> onStartFixture;

        private Vector2 queryStart, queryOffset, hitNormal, hitPoint;
        private Projectile querying;
        private Body queryBody;
        private Item queryLauncher;
        private Submarine queryFrame;
        private Fixture hit;
        private float closest;
        private bool hasIgnoredBodies;

        internal SweptRaySolver()
        {
            onFixture = OnFixture;
            onStartFixture = OnStartFixture;
        }

        internal void Reset()
        {
            querying = null;
            queryBody = null;
            queryLauncher = null;
            queryFrame = null;
            hit = null;
        }

        internal bool Sweep(in SubmarineFrameTable frames, ulong frameMask, bool checkStart, Projectile projectile, Item launcher, Vector2 from, Vector2 to, out SweptHit result)
        {
            querying = projectile;
            queryBody = projectile.Item.body.FarseerBody;
            queryLauncher = launcher;
            hasIgnoredBodies = projectile.IgnoredBodies is { Count: > 0 };
            hit = null;
            closest = 1f;

            CastFrame(null, Vector2.Zero, from, to, checkStart);
            if (closest == 0f) goto Done;

            ref readonly SubmarineFrame frameBase = ref MemoryMarshal.GetReference(frames.Frames);
            ulong mask = frameMask;
            while (mask != 0UL)
            {
                int idx = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1UL;
                if (VehicleFrames.Reaches(idx, from, to))
                {
                    ref readonly SubmarineFrame frame = ref Unsafe.Add(ref Unsafe.AsRef(in frameBase), idx);
                    CastFrame(frame.Submarine, frame.SimPosition, from, to, checkStart);
                    if (closest == 0f) goto Done;
                }
            }

            if (frames.TotalCount > 64)
            {
                for (int i = 64; i < frames.TotalCount; i++)
                {
                    if (VehicleFrames.Reaches(i, from, to))
                    {
                        ref readonly SubmarineFrame frame = ref Unsafe.Add(ref Unsafe.AsRef(in frameBase), i);
                        CastFrame(frame.Submarine, frame.SimPosition, from, to, checkStart);
                        if (closest == 0f) goto Done;
                    }
                }
            }

        Done:
            bool found = hit != null;
            result = found
                ? new SweptHit { Fixture = hit, Point = hitPoint, Normal = hitNormal, Fraction = closest }
                : default;

            querying = null;
            queryBody = null;
            queryLauncher = null;
            return found;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CastFrame(Submarine frame, Vector2 offset, Vector2 from, Vector2 to, bool checkStart)
        {
            queryFrame = frame;
            queryOffset = offset;
            queryStart = from - offset;
            if (checkStart)
            {
                AABB startBounds = new(queryStart - new Vector2(0.0001f), queryStart + new Vector2(0.0001f));
                GameMain.World.QueryAABB(onStartFixture, ref startBounds);
                if (closest == 0f) return;
            }
            GameMain.World.RayCast(onFixture, queryStart, to - offset, SweepMask);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Relevant(Fixture fixture)
        {
            Body body = fixture.Body;
            if (body == queryBody || !body.Enabled ||
                (fixture.CollisionCategories & SweepMask) == Category.None ||
                (fixture.IsSensor && fixture.UserData is not VehicleFixtureRole.Gun)) return false;

            object bodyData = body.UserData;
            if (bodyData is Submarine or Character ||
                (queryLauncher != null && ReferenceEquals(bodyData, queryLauncher)) ||
                (hasIgnoredBodies && querying.IgnoredBodies.Contains(body))) return false;

            Submarine frame = bodyData switch
            {
                Item item => item.Submarine,
                Structure structure => structure.Submarine,
                Limb limb => limb.character?.Submarine,
                _ => null
            };
            if (frame != queryFrame) return false;
            if (bodyData is Limb hitLimb && querying.ShouldIgnoreCharacterCollision(hitLimb.character)) return false;
            if (bodyData is Item target && (target.ParentInventory != null || target.Removed)) return false;
            return true;
        }

        private bool OnStartFixture(Fixture fixture)
        {
            if (closest == 0f) return false;
            if (!Relevant(fixture) || !fixture.TestPoint(ref queryStart)) return true;

            Body body = fixture.Body;
            Vector2 localStart = body.GetLocalPoint(ref queryStart);
            Vector2 normal = Vector2.UnitY;

            if (fixture.Shape is PolygonShape polygon)
            {
                ReadOnlySpan<Vector2> verts = CollectionsMarshal.AsSpan(polygon.Vertices);
                int count = verts.Length;
                if (count > 0)
                {
                    float best = float.PositiveInfinity;
                    Vector2 bestEdge = Vector2.Zero;
                    ref Vector2 first = ref MemoryMarshal.GetReference(verts);
                    Vector2 a = Unsafe.Add(ref first, count - 1);
                    for (int v = 0; v < count; v++)
                    {
                        Vector2 b = Unsafe.Add(ref first, v);
                        Vector2 edge = b - a;
                        float lenSq = edge.LengthSquared();
                        if (lenSq >= 0.0000001f)
                        {
                            float t = Math.Clamp(Vector2.Dot(localStart - a, edge) / lenSq, 0f, 1f);
                            float distSq = Vector2.DistanceSquared(localStart, a + edge * t);
                            if (distSq < best)
                            {
                                best = distSq;
                                bestEdge = edge;
                            }
                        }
                        a = b;
                    }
                    if (bestEdge != Vector2.Zero)
                    {
                        Vector2 localNormal = new(bestEdge.Y, -bestEdge.X);
                        normal = FastNormalize(body.GetWorldVector(ref localNormal));
                    }
                }
            }
            else if (fixture.Shape is CircleShape circle)
            {
                Vector2 localRadial = localStart - circle.Position;
                if (localRadial.LengthSquared() > 0.0000001f)
                    normal = FastNormalize(body.GetWorldVector(ref localRadial));
            }

            closest = 0f;
            hit = fixture;
            hitPoint = queryStart + queryOffset;
            hitNormal = normal;
            return false;
        }

        private float OnFixture(Fixture fixture, Vector2 point, Vector2 normal, float fraction)
        {
            if (fraction >= closest || !Relevant(fixture)) return -1f;
            closest = fraction;
            hit = fixture;
            hitPoint = point + queryOffset;
            hitNormal = normal;
            return fraction;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static float FastInvSqrt(float x)
        {
            float est = MathF.ReciprocalSqrtEstimate(x);
            return est * MathF.FusedMultiplyAdd(-0.5f * x, est * est, 1.5f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector2 FastNormalize(Vector2 v)
        {
            float lenSq = v.LengthSquared();
            return lenSq > 1e-12f ? v * FastInvSqrt(lenSq) : Vector2.UnitY;
        }
    }

    [SkipLocalsInit]
    private static class BallisticGuidancePipeline
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Combat.SeekerState Cue(Item launcher, Vector2 position, ushort id)
        {
            uint seed = id * 2654435761u ^ 0x5bd1e995u;
            return Combat.SeekerState.Cued(0, position, seed, exclude: launcher?.ID ?? 0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void StepGuidanceAndPropulsion(ref FlightHot hot, ref FlightCold cold, Item shell, bool authoritative, float step)
        {
            if (authoritative) hot.Acceleration = Vector2.Zero;
            else hot.Velocity += hot.Acceleration * step;

            if (authoritative && hot.Has(FlightFlags.Controlled))
            {
                if (cold.GuidanceOwner is not { Removed: false, IsDead: false, IsIncapacitated: false } ||
                    cold.Launcher is not { Removed: false, Condition: > 0f } ||
                    VostokVehicleRiderComponent.WeaponOperator(cold.Launcher) != cold.GuidanceOwner)
                {
                    Combat.CommandGuidance.Lose(ref cold.Guidance);
                }

                bool beamed = VehicleMissileSight.Beam(cold.Launcher, cold.LauncherTracked, out Combat.GuidanceBeam beam);
                hot.VisibilityClock -= step;
                if (hot.VisibilityClock <= 0f)
                {
                    hot.VisibilityClock += VehicleMissileSight.VisibilitySeconds;
                    bool visible = beamed && VehicleMissileSight.LinkClear(cold.Launcher, cold.LauncherTracked, in beam, hot.Position, cold.Missile.Command.Link);
                    hot.Set(FlightFlags.LinkVisible, visible);
                }

                Vector2 command = Combat.CommandGuidance.Step(in cold.Missile.Command, ref cold.Guidance, in beam,
                    beamed && hot.Has(FlightFlags.LinkVisible), hot.Position, hot.Velocity, hot.Age,
                    VehicleBallistics.GravityMetersPerSecondSquared, step);

                hot.Velocity += command * step;
                hot.Acceleration = command;
                if (cold.Guidance.Phase == Combat.GuidancePhase.Lost) hot.Set(FlightFlags.Controlled, false);
            }

            VehicleMissileMath.Propel(ref hot.Velocity, hot.Age, in cold.Missile, hot.LaunchDirection, step);

            if (authoritative && hot.Has(FlightFlags.Homing))
            {
                Vector2 before = hot.Velocity;
                Home(ref hot, ref cold, shell, step);
                hot.Acceleration += (hot.Velocity - before) * (1f / step);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Home(ref FlightHot hot, ref FlightCold cold, Item shell, float step)
        {
            VehicleSeekerVisibility visibility = cold.SeekerVisibility ??= new VehicleSeekerVisibility(shell);
            visibility.Step(step);
            ref readonly Combat.SeekerSpec seeker = ref cold.HomingSpec.Seeker;
            Combat.Seekers.Update(in seeker, ref cold.Seeker, hot.Position, hot.Velocity, VehicleCombatWorld.Targets,
                VehicleCombatWorld.Decoys.All, VehicleCombatWorld.Smoke, step, visibility);
            if (cold.Seeker.Phase != Combat.LockPhase.Locked) return;
            Vector2 point = Combat.Homing.AimPoint(in cold.HomingSpec.Homing, ref cold.Track, hot.Position, hot.Velocity, cold.Seeker.Aim, cold.Seeker.AimVelocity);
            Combat.Homing.Turn(ref hot.Velocity, hot.Position, point, cold.HomingSpec.Homing.TurnRate, step);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool EvaluateFuzingAndDefence(SweptRaySolver solver, in SubmarineFrameTable frames, ulong frameMask, ref FlightHot hot, ref FlightCold cold, Projectile projectile, Item shell, Vector2 from, Vector2 to, float step, out bool queueDestroy)
        {
            queueDestroy = false;
            if ((hot.Archetype & FlightArchetype.Fuze) != 0)
            {
                bool detonated = cold.Missile.Fuze == MissileFuze.Proximity
                    ? EvaluateProximity(solver, in frames, frameMask, ref hot, in cold, projectile, shell, from, to, step)
                    : EvaluateOverfly(solver, in frames, frameMask, ref hot, in cold, projectile, shell);
                if (detonated) return true;
            }

            if ((hot.Archetype & FlightArchetype.ActiveProtection) != 0 && hot.Integrity >= 1f)
            {
                ActiveProtectionOutcome defence = VehicleActiveProtection.TryIntercept(shell, hot.Position, hot.Velocity, cold.Launcher, hot.Age);
                if (defence == ActiveProtectionOutcome.Destroyed)
                {
                    queueDestroy = true;
                    return true;
                }
                if (defence == ActiveProtectionOutcome.Damaged)
                {
                    hot.Integrity = ActiveProtectionSpec.Arena.SurvivorPenetration;
                    hot.Flags &= ~(FlightFlags.Controlled | FlightFlags.Homing);
                    hot.Archetype &= ~FlightArchetype.ActiveProtection;
                    hot.Acceleration = Vector2.Zero;
                }
            }
            return false;
        }

        private static bool EvaluateOverfly(SweptRaySolver solver, in SubmarineFrameTable frames, ulong frameMask, ref FlightHot hot, in FlightCold cold, Projectile projectile, Item shell)
        {
            if (cold.Missile.Fuze != MissileFuze.Overfly || hot.Travelled < cold.ArmingDistanceSim) return false;

            Vector2 below = new(hot.Position.X, hot.Position.Y - cold.Missile.ProximityFuze);
            if (!solver.Sweep(in frames, frameMask, true, projectile, cold.Launcher, hot.Position, below, out SweptHit hitInfo) ||
                hitInfo.Fixture?.Body?.UserData is not Item target || !target.HasTag(Plugin.VehicleTagId)) return false;

            if (!VehicleMissileMath.OverflyFires(in cold.Missile, MathF.Abs(hot.Position.Y - hitInfo.Point.Y))) return false;

            Vector2 strike = new(0f, -hot.Velocity.Length());
            hot.Position = hitInfo.Point;
            SyncTransform(shell, hitInfo.Point, strike);
            projectile.HandleProjectileCollision(hitInfo.Fixture, hitInfo.Normal, strike);
            return true;
        }

        private static bool EvaluateProximity(SweptRaySolver solver, in SubmarineFrameTable frames, ulong frameMask, ref FlightHot hot, in FlightCold cold, Projectile projectile, Item shell, Vector2 from, Vector2 to, float dt)
        {
            if (hot.Travelled < cold.ArmingDistanceSim) return false;

            Combat.SignatureField field = VehicleCombatWorld.Targets;
            float radius = cold.Missile.ProximityFuze;
            float reach = Vector2.Distance(from, to) * 0.5f + radius + field.MaximumVehicleSize * VehicleWorldScale.Range;
            ushort launcherId = cold.Launcher?.ID ?? 0;

            foreach (int index in field.Query((from + to) * 0.5f, reach))
            {
                ref readonly Combat.TargetSignature target = ref field[index];
                if (target.Kind is not (Combat.SignatureKind.GroundVehicle or Combat.SignatureKind.Rotorcraft) || target.Entity == launcherId) continue;
                if ((target.Kind == Combat.SignatureKind.GroundVehicle && !cold.Missile.ProximityGroundTargets) ||
                    target.Generation != Plugin.VehicleGeneration(target.Entity)) continue;

                float distance = VehicleMissileMath.ClosestApproach(from, to, target.Position, target.Velocity * dt, out float fraction);
                if (distance > radius + target.SizeMetres * VehicleWorldScale.Range) continue;

                Vector2 point = Vector2.Lerp(from, to, fraction);
                if (!solver.Sweep(in frames, frameMask, true, projectile, cold.Launcher, point, target.Position, out SweptHit hitInfo) ||
                    VehicleOpticalTracking.EntityOf(hitInfo.Fixture)?.ID != target.Entity ||
                    Vector2.DistanceSquared(point, hitInfo.Point) > cold.ProximityRadiusSq) continue;

                hot.Position = point;
                SyncTransform(shell, point, hot.Velocity);
                return Plugin.DetonateVehicleProjectile(projectile, in cold.Spec);
            }
            return false;
        }
    }

    private static class BallisticRng
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static float ComputeDispersion(Projectile projectile, in VehicleProjectileSpec spec, out float velocityFactor)
        {
            bool howitzer = projectile.Launcher is { Removed: false } launcher && VehicleGeometry.For(launcher).Artillery != null;
            float accuracy = projectile.Launcher?.GetComponent<VostokVehicleComponent>()?.Modules?.ResolvePerformance().GunAccuracy ?? 1f;
            float spread = spec.DispersionRadians * MathF.FusedMultiplyAdd(3f, 1f - Math.Clamp(accuracy, 0f, 1f), 1f) * (howitzer ? VehicleFireMath.ElevationScatterShare : 1f);

            ulong z = ((ulong)projectile.Item.ID * 0x9E3779B97F4A7C15UL) ^ 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;

            const float inv16 = 1f / 65535f;
            float a = (uint)(z & 0xFFFFUL) * inv16;
            float b = (uint)((z >> 16) & 0xFFFFUL) * inv16;
            float c = (uint)((z >> 32) & 0xFFFFUL) * inv16;
            float d = (uint)(z >> 48) * inv16;

            velocityFactor = MathF.FusedMultiplyAdd((c + d - 1f) * spec.VelocitySigma, 2.449f, 1f);
            return (a + b - 1f) * spread * 2.449f;
        }
    }
}