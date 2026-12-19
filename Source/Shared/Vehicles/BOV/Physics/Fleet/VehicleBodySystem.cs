using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Damage;
using Vostok.Vehicles.Input;
using FarseerPhysics;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleBodySystem
{
    private const uint RamCooldownTicks = 20u;
    private const int CharacterCacheSets = 64;
    private const int CharacterCacheSetMask = CharacterCacheSets - 1;
    private const int CharacterCacheEntries = CharacterCacheSets * 2;
    private struct TruckPassage
    {
        internal uint Tick, Handle;
        internal ushort Actor;
        internal bool Bypass, Moving, CanLand;
        internal float Feet, CapsuleBottom;
    }
    private readonly TruckPassage[] passage = new TruckPassage[1024];

    private const int DefinitionCacheSize = 16;
    private const int DefinitionCacheMask = DefinitionCacheSize - 1;

    private struct CharacterContactCacheEntry
    {
        public uint Tick;
        public ushort VehicleId;
        public ushort CharacterId;
        public byte State;
    }

    private struct DefinitionCacheEntry
    {
        public Identifier Id;
        public VehicleBodyDefinition Definition;
        public bool HasDefinition;
    }

    private static readonly DefinitionCacheEntry[] DefinitionCache = new DefinitionCacheEntry[DefinitionCacheSize];

    private readonly PairStateStore<Item, Item, uint> ramPairs = new();
    private readonly VehicleCrushSystem crush = new();
    private readonly CharacterContactCacheEntry[] characterCache = new CharacterContactCacheEntry[CharacterCacheEntries];
    private readonly Dictionary<ushort, VostokVehicleComponent> trackedById = new();
    private readonly VehicleFleetStore store;
    private uint[] wallImpactTicks = Array.Empty<uint>();

    internal VehicleBodySystem(VehicleFleetStore store)
    {
        this.store = store;
    }

    internal void ConfigureCollision(int index, Item item, ref HotVehicleStepState hot, ref ColdVehicleBindingState cold)
    {
        if (item?.body?.FarseerBody is not { } body) return;
        PhysicsBody physicsBody = item.body;
        if (!TryGetDefinition(item, out VehicleBodyDefinition definition) || definition.Fixtures is not { Length: > 0 })
        {
            return;
        }

        float scale = ConvertUnits.ToSimUnits(item.Scale);
        if (!float.IsFinite(scale) || scale <= 0f) return;

        if (!VehicleMassProperties.Calculate(
            definition.Fixtures, definition.MassKg, scale, physicsBody.Dir,
            out Vector2 authoredCenter, out float authoredInertia))
        {
            return;
        }

        if (cold.GunBody is { } previousGun)
        {
            previousGun.OnCollision -= VehicleCollision;
            previousGun.World?.Remove(previousGun);
            cold.GunBody = null;
        }

        if (cold.HullFixtures is { } previousHulls)
        {
            for (int i = 0; i < previousHulls.Length; i++)
            {
                if (previousHulls[i]?.Body == body) body.Remove(previousHulls[i]);
            }
            cold.HullFixtures = null;
        }

        if (hot.HasOriginalFixtures == 0)
        {
            int originalFixtureCount = body.FixtureList.Count;
            Fixture[] detached = new Fixture[originalFixtureCount];
            for (int i = 0; i < originalFixtureCount; i++)
            {
                detached[i] = body.FixtureList[i];
            }

            cold.OriginalFixtures = detached;
            cold.OriginalCategories = physicsBody.CollisionCategories;
            cold.OriginalCollisionMasks = physicsBody.CollidesWith;
            cold.SavedBodyType = body.BodyType;
            cold.SavedMass = body.Mass;
            cold.SavedGravityScale = body.GravityScale;
            cold.SavedInertia = body.Inertia;
            cold.SavedLocalCenter = body.LocalCenter;
            hot.HasOriginalFixtures = 1;
        }

        hot.OriginalMass = definition.MassKg;
        hot.OriginalInertia = authoredInertia;
        hot.OriginalLocalCenter = authoredCenter;

        if (hot.Spec.Wheeled != null)
        {
            cold.GroundPayload ??= new GroundVehiclePayload(item, definition);
            cold.GroundImpact ??= new GroundVehicleImpact();
        }

        Vector2 linearVelocity = body.LinearVelocity;
        float angularVelocity = body.AngularVelocity;

        body.OnCollision -= VehicleCollision;
        physicsBody.CollisionCategories = Barotrauma.Physics.CollisionWall;
        physicsBody.CollidesWith = VehicleFleet.VehicleCollisionMask;

        if (cold.OriginalFixtures is { } originalFixtures)
        {
            for (int i = 0; i < originalFixtures.Length; i++)
            {
                if (originalFixtures[i]?.Body == body) body.Remove(originalFixtures[i]);
            }
        }

        VostokVehicleComponent tracked = ResolveTracked(item);
        float direction = physicsBody.Dir < 0f ? -1f : 1f;
        bool hasWeapon = hot.Spec.Geometry.WeaponKind != VehicleWeaponKind.None;
        short ownedGroup = hasWeapon ? VehicleCollisionPolicy.OwnedGroup(index) : (short)0;

        Fixture[] created;
        float[] walkableTops;
        if (hot.Spec.Geometry.IsRotorcraft)
        {
            VehicleBodyFixtureSpec[] sourceFixtures = definition.Fixtures;
            Vector2[][] outlines = new Vector2[sourceFixtures.Length][];
            Vector2[] depths = new Vector2[sourceFixtures.Length];
            for (int i = 0; i < outlines.Length; i++)
            {
                outlines[i] = sourceFixtures[i].VerticesDisplay;
                depths[i] = sourceFixtures[i].DepthDisplay;
            }

            cold.RotorHull = new ProjectedHull(
                outlines, depths, Barotrauma.Physics.CollisionWall,
                VehicleCollisionPolicy.HullMask(hot.Spec.Geometry, VehicleFixtureRole.Hull),
                VehicleCollisionPolicy.OwnedGroup(index), VehicleFixtureRole.Hull)
            {
                RollingResistance = hot.Spec.Geometry.Rotorcraft.Airframe.SkinRollingResistance
            };

            int wreckCount = definition.WreckFixtures?.Length ?? 0;
            Vector2[][] wreckOutlines = new Vector2[wreckCount][];
            for (int i = 0; i < wreckCount; i++)
            {
                wreckOutlines[i] = definition.WreckFixtures[i].VerticesDisplay;
            }
            cold.RotorHull.SetWreckOutlines(wreckOutlines);

            created = cold.RotorHull.Fixtures;
            walkableTops = new float[created.Length];
            Array.Fill(walkableTops, float.NaN);
            Matrix orientation = Matrix.CreateRotationY(tracked?.Steering.Heading ?? 0f);
            cold.RotorHull.Update(body, in orientation, scale);
        }
        else
        {
            created = BuildHullFixtures(
                body, definition, in hot, scale, direction,
                wreck: false, turretDetached: false, ownedGroup, out walkableTops);
        }

        cold.HullFixtures = created;
        cold.WalkableTops = walkableTops;
        cold.CollisionDirection = direction;
        cold.CollisionScale = item.Scale;
        cold.CollisionLongitudinal = 1f; // Native fixtures were built in the side plane.
        cold.WreckCollision = false;
        cold.TurretDetached = false;

        RestoreMassProperties(in hot, body);
        body.LinearVelocity = linearVelocity;
        body.AngularVelocity = angularVelocity;
        body.OnCollision += VehicleCollision;
        body.IsBullet = true;

        if (!hasWeapon) return;

        Body gunProxy = new() { BodyType = BodyType.Kinematic, UserData = item };
        GameMain.World.Add(gunProxy, false);
        float gunHalfLength = hot.Spec.Geometry.Gun.MuzzleDistance * scale * 0.5f;
        float gunHalfHeight = hot.Spec.Geometry.Gun.CollisionThickness * scale * 0.5f;
        Fixture gunFixture = gunProxy.CreatePolygon(
            CreateBoxVertices(gunHalfLength, gunHalfHeight),
            0f,
            Barotrauma.Physics.CollisionWall,
            VehicleCollisionPolicy.GunMask(hot.Spec.Geometry));
        gunFixture.CollisionGroup = ownedGroup;
        gunFixture.IsSensor = false;
        gunFixture.Friction = 0.82f;
        gunFixture.Restitution = 0f;
        gunFixture.UserData = VehicleFixtureRole.Gun;
        gunProxy.OnCollision += VehicleCollision;
        cold.GunBody = gunProxy;
        UpdateGunCollision(item, in hot, ref cold, tracked);
    }

    internal static void UpdateGunCollision(Item item, in HotVehicleStepState hot, ref ColdVehicleBindingState cold)
    {
        UpdateGunCollision(item, in hot, ref cold, item?.GetComponent<VostokVehicleComponent>());
    }

    private static void UpdateGunCollision(
        Item item,
        in HotVehicleStepState hot,
        ref ColdVehicleBindingState cold,
        VostokVehicleComponent tracked)
    {
        Body proxy = cold.GunBody;
        if (proxy?.World == null) return;
        if (cold.WreckCollision || item?.body is not { Enabled: true } chassis || !VehicleCollisionPolicy.GunEnabled(tracked))
        {
            if (proxy.Enabled) proxy.Enabled = false;
            return;
        }

        bool wasDisabled = !proxy.Enabled;
        proxy.Enabled = true;

        Vector2 direction = hot.Spec.Geometry.Gun.BarrelDirection(item, hot.TurretPitch);
        Vector2 pivot = hot.Spec.Geometry.Gun.WorldMountPivot(item);
        Vector2 center = ConvertUnits.ToSimUnits(pivot + direction * (hot.Spec.Geometry.Gun.MuzzleDistance * 0.5f * item.Scale)) -
            (item.Submarine?.SimPosition ?? Vector2.Zero);
        float angle = MathF.Atan2(direction.Y, direction.X);

        if (wasDisabled)
        {
            proxy.SetTransform(ref center, angle);
        }
        else if (Vector2.DistanceSquared(proxy.Position, center) > 1e-9f || MathF.Abs(proxy.Rotation - angle) > 1e-7f)
        {
            proxy.SetTransformIgnoreContacts(ref center, angle);
        }

        proxy.LinearVelocity = chassis.FarseerBody.GetLinearVelocityFromWorldPoint(center);
        proxy.AngularVelocity = chassis.AngularVelocity + hot.TurretVelocity * (chassis.Dir < 0f ? -1f : 1f);
    }

    internal static void EnsureWreckCollision(Item vehicle, ref HotVehicleStepState hot, ref ColdVehicleBindingState binding)
    {
        if (vehicle?.body?.FarseerBody is not { } body || binding.HullFixtures == null) return;
        bool wreck = VehicleCollisionPolicy.IsWreck(vehicle);
        if (binding.WreckCollision == wreck) return;
        binding.WreckCollision = wreck;

        if (wreck && binding.GunBody != null)
        {
            binding.GunBody.Enabled = false;
        }

        if (binding.RotorHull != null)
        {
            binding.RotorHull.Wrecked = wreck;
            binding.RotorHull.SetFilters(
                wreck ? Barotrauma.Physics.CollisionItem : Barotrauma.Physics.CollisionWall,
                wreck
                    ? Barotrauma.Physics.DefaultItemCollidesWith
                    : VehicleCollisionPolicy.HullMask(VehicleGeometry.For(vehicle), VehicleFixtureRole.Hull));
            return;
        }

        if (!TryGetDefinition(vehicle, out VehicleBodyDefinition definition)) return;

        float scale = ConvertUnits.ToSimUnits(vehicle.Scale);
        if (!float.IsFinite(scale) || scale <= 0f) return;

        float direction = vehicle.body.Dir < 0f ? -1f : 1f;
        short collisionGroup = binding.HullFixtures.Length > 0 ? binding.HullFixtures[0].CollisionGroup : (short)0;
        Vector2 velocity = body.LinearVelocity;
        float angularVelocity = body.AngularVelocity;

        for (int i = 0; i < binding.HullFixtures.Length; i++)
        {
            if (binding.HullFixtures[i]?.Body == body) body.Remove(binding.HullFixtures[i]);
        }

        binding.HullFixtures = BuildHullFixtures(
            body, definition, in hot, scale, direction,
            wreck, binding.TurretDetached, collisionGroup, out float[] walkableTops);
        binding.WalkableTops = walkableTops;
        binding.CollisionDirection = direction;
        binding.CollisionScale = vehicle.Scale;
        binding.CollisionLongitudinal = 1f;

        RestoreMassProperties(in hot, body);
        body.LinearVelocity = velocity;
        body.AngularVelocity = angularVelocity;
    }

    internal static void EnsureTurretState(Item vehicle, ref HotVehicleStepState hot, ref ColdVehicleBindingState binding)
    {
        if (vehicle?.body?.FarseerBody is not { } body || binding.HullFixtures == null) return;
        VostokVehicleComponent tracked = vehicle.GetComponent<VostokVehicleComponent>();
        bool detached = tracked?.TurretDetached == true;
        if (binding.TurretDetached == detached) return;
        binding.TurretDetached = detached;

        for (int i = 0; i < binding.HullFixtures.Length; i++)
        {
            if (binding.HullFixtures[i]?.UserData is VehicleFixtureRole.Turret)
            {
                binding.HullFixtures[i].IsSensor = detached;
            }
        }

        if (TryGetDefinition(vehicle, out VehicleBodyDefinition definition))
        {
            float mass = definition.MassKg * (detached ? 1f - definition.TurretMassShare : 1f);
            if (VehicleMassProperties.Calculate(
                definition.Fixtures, mass, ConvertUnits.ToSimUnits(vehicle.Scale), vehicle.body.Dir,
                out Vector2 center, out float inertia, detached))
            {
                Vector2 previousCenter = body.WorldCenter;
                Vector2 previousVelocity = body.LinearVelocity;
                float spin = body.AngularVelocity;
                hot.OriginalMass = mass;
                hot.OriginalLocalCenter = center;
                hot.OriginalInertia = inertia;
                RestoreMassProperties(in hot, body);
                Vector2 shift = body.WorldCenter - previousCenter;
                body.LinearVelocity = previousVelocity + new Vector2(-spin * shift.Y, spin * shift.X);
                body.AngularVelocity = spin;
            }
        }

        if (tracked != null && tracked.SeparationImpulse != Vector2.Zero)
        {
            if (detached && float.IsFinite(tracked.SeparationImpulse.X) && float.IsFinite(tracked.SeparationImpulse.Y))
            {
                body.ApplyLinearImpulse(tracked.SeparationImpulse, tracked.SeparationPoint);
            }
            tracked.SeparationImpulse = Vector2.Zero;
        }

        UpdateGunCollision(vehicle, in hot, ref binding, tracked);
    }

    internal static void EnsureCollisionGeometry(Item vehicle, ref HotVehicleStepState hot, ref ColdVehicleBindingState binding, bool predicted = false)
    {
        if (vehicle?.body?.FarseerBody is not { } body) return;
        float scale = vehicle.Scale;
        if (!float.IsFinite(scale) || scale <= 0f) return;

        if (binding.RotorHull != null)
        {
            Rotorcraft.RotorcraftRuntime runtime = vehicle.GetComponent<VostokVehicleComponent>()?.Rotor;
            if (runtime != null)
            {
                Matrix orientation = MeshArticulation.Picture(
                    runtime.State.Attitude.Forward,
                    runtime.State.Attitude.Up,
                    runtime.State.Attitude.Left,
                    predicted ? runtime.ExpectedTilt : body.Rotation);
                binding.RotorHull.Update(body, in orientation, ConvertUnits.ToSimUnits(scale));
            }
            return;
        }

        float direction = vehicle.body.Dir < 0f ? -1f : 1f;
        bool scaleChanged = MathF.Abs(scale - binding.CollisionScale) >= 1e-6f;
        bool truck = hot.Spec.Geometry.Name == "c4310";
        float longitudinal = truck ? vehicle.GetComponent<VostokVehicleComponent>()?.Steering.Projection ?? 1f : 1f;
        bool shapeChanged = direction != binding.CollisionDirection || scaleChanged;
        if (binding.HullFixtures == null || !shapeChanged && longitudinal == binding.CollisionLongitudinal) return;
        var projection = new TruckGroundProjection(longitudinal);
        if (!TryGetDefinition(vehicle, out VehicleBodyDefinition definition)) return;

        float simScale = ConvertUnits.ToSimUnits(scale);
        VehicleBodyFixtureSpec[] shapes = definition.CollisionFixtures(binding.WreckCollision);
        float[] walkableTops = binding.WalkableTops;
        if (walkableTops == null || walkableTops.Length != binding.HullFixtures.Length)
        {
            walkableTops = new float[binding.HullFixtures.Length];
            binding.WalkableTops = walkableTops;
        }

        for (int i = 0; i < shapes.Length && i < binding.HullFixtures.Length; i++)
        {
            if (binding.HullFixtures[i]?.Shape is not PolygonShape polygon) continue;
            ref readonly VehicleBodyFixtureSpec shape = ref shapes[i];
            float stretch = 1f, offset = 0f;
            if (truck)
            {
                float width = hot.Spec.Geometry.WidthMetres;
                if (shape.Role is VehicleFixtureRole.Track && hot.Spec.Wheeled is { } wheeled)
                    width = MathF.Min(width, hot.Spec.Geometry.TrackGaugeMetres + wheeled.ContactWidthMetres);
                float left = shape.XDisplay - shape.WidthDisplay * .5f, right = shape.XDisplay + shape.WidthDisplay * .5f;
                if (shape.VerticesDisplay is { Length: > 0 } outline)
                {
                    left = float.PositiveInfinity; right = float.NegativeInfinity;
                    foreach (Vector2 point in outline) { left = MathF.Min(left, point.X); right = MathF.Max(right, point.X); }
                }
                float breadth = ConvertUnits.ToDisplayUnits(width) / hot.Spec.Geometry.NominalScale;
                projection.Outline((left + right) * .5f, right - left, breadth, out stretch, out offset);
            }
            UpdateShapeVertices(polygon, in shape, simScale, direction, out float top, stretch, offset, projected: truck);
            bool walkable = !binding.WreckCollision &&
                shape.Role is VehicleFixtureRole.Roof or VehicleFixtureRole.Turret or VehicleFixtureRole.Track;
            walkableTops[i] = walkable ? top : float.NaN;
        }

        if (!binding.WreckCollision && hot.Spec.Geometry.SuspensionStop && shapes.Length < binding.HullFixtures.Length &&
            binding.HullFixtures[shapes.Length]?.Shape is PolygonShape stopPolygon)
        {
            UpdateSuspensionStopVertices(stopPolygon, definition, in hot, simScale, in projection, truck);
            walkableTops[shapes.Length] = float.NaN;
        }

        Vector2 bodyPos = body.Position;
        body.SetTransformIgnoreContacts(ref bodyPos, body.Rotation);

        if (scaleChanged && binding.GunBody is { World: not null, FixtureList.Count: > 0 } gun &&
            gun.FixtureList[0].Shape is PolygonShape gunPolygon)
        {
            float halfLength = ConvertUnits.ToSimUnits(hot.Spec.Geometry.Gun.MuzzleDistance * scale * 0.5f);
            float halfHeight = ConvertUnits.ToSimUnits(hot.Spec.Geometry.Gun.CollisionThickness * scale * 0.5f);
            UpdateBoxVertices(gunPolygon, halfLength, halfHeight);
            Vector2 gunPos = gun.Position;
            gun.SetTransformIgnoreContacts(ref gunPos, gun.Rotation);
        }

        if (shapeChanged && binding.GroundPayload != null)
        {
            binding.GroundPayload.Update(vehicle, ref hot);
        }
        else if (shapeChanged && VehicleMassProperties.Calculate(
            definition.Fixtures, hot.OriginalMass, simScale, direction,
            out Vector2 center, out float inertia, binding.TurretDetached))
        {
            hot.OriginalLocalCenter = center;
            hot.OriginalInertia = inertia;
        }

        binding.CollisionDirection = direction;
        binding.CollisionScale = scale;
        binding.CollisionLongitudinal = longitudinal;
        if (shapeChanged) RestoreMassProperties(in hot, body);
        UpdateGunCollision(vehicle, in hot, ref binding);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void EnsureMassProperties(ref HotVehicleStepState hot, Body body)
    {
        if (body == null || body.BodyType != BodyType.Dynamic || hot.HasOriginalFixtures == 0) return;
        float mass = hot.OriginalMass;
        float inertia = hot.OriginalInertia;
        Vector2 center = hot.OriginalLocalCenter;
        if (!float.IsFinite(mass) || mass <= 0f || !float.IsFinite(inertia) || inertia <= 0f ||
            !float.IsFinite(center.X) || !float.IsFinite(center.Y))
        {
            return;
        }

        float massTolerance = MathF.Max(0.001f, mass * 0.000001f);
        float inertiaTolerance = MathF.Max(0.001f, inertia * 0.000001f);
        if (MathF.Abs(body.Mass - mass) <= massTolerance &&
            MathF.Abs(body.Inertia - inertia) <= inertiaTolerance &&
            Vector2.DistanceSquared(body.LocalCenter, center) <= 0.00000001f)
        {
            return;
        }

        Vector2 linearVelocity = body.LinearVelocity;
        Vector2 previousCenter = body.WorldCenter;
        RestoreMassProperties(in hot, body);
        Vector2 movement = body.WorldCenter - previousCenter;
        body.LinearVelocity = linearVelocity + new Vector2(-body.AngularVelocity * movement.Y, body.AngularVelocity * movement.X);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RestoreMassProperties(in HotVehicleStepState hot, Body body)
    {
        float mass = hot.OriginalMass;
        float inertia = hot.OriginalInertia;
        Vector2 center = hot.OriginalLocalCenter;
        if (!float.IsFinite(mass) || mass <= 0f || !float.IsFinite(inertia) || inertia <= 0f ||
            !float.IsFinite(center.X) || !float.IsFinite(center.Y))
        {
            return;
        }

        body.Mass = mass;
        body.LocalCenter = center;
        body.Inertia = inertia;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetDefinition(Item item, out VehicleBodyDefinition definition)
    {
        Identifier id = item.Prefab.Identifier;
        int slot = id.GetHashCode() & DefinitionCacheMask;
        ref DefinitionCacheEntry cached = ref DefinitionCache[slot];
        if (cached.HasDefinition && cached.Id == id)
        {
            definition = cached.Definition;
            return true;
        }

        if (!VehicleProjectileCatalog.TryGetVehicle(id.ToString(), out definition))
        {
            return false;
        }

        cached.Id = id;
        cached.Definition = definition;
        cached.HasDefinition = true;
        return true;
    }

    private static Fixture[] BuildHullFixtures(
        Body body,
        VehicleBodyDefinition definition,
        in HotVehicleStepState hot,
        float scale,
        float direction,
        bool wreck,
        bool turretDetached,
        short collisionGroup,
        out float[] walkableTops)
    {
        VehicleBodyFixtureSpec[] shapes = definition.CollisionFixtures(wreck);
        bool hasStop = !wreck && hot.Spec.Geometry.SuspensionStop;
        int total = shapes.Length + (hasStop ? 1 : 0);
        Fixture[] created = new Fixture[total];
        walkableTops = new float[total];
        VehicleGeometry geometry = hot.Spec.Geometry;
        Category categories = wreck ? Barotrauma.Physics.CollisionItem : Barotrauma.Physics.CollisionWall;

        for (int i = 0; i < shapes.Length; i++)
        {
            ref readonly VehicleBodyFixtureSpec shape = ref shapes[i];
            Vertices vertices = BuildShapeVertices(in shape, scale, direction, out float top);
            Category mask = wreck
                ? Barotrauma.Physics.DefaultItemCollidesWith
                : VehicleCollisionPolicy.HullMask(geometry, shape.Role);
            Fixture fixture = body.CreatePolygon(vertices, 0f, categories, mask);
            bool walkable = !wreck && shape.Role is VehicleFixtureRole.Roof or VehicleFixtureRole.Turret or VehicleFixtureRole.Track;
            walkableTops[i] = walkable ? top : float.NaN;
            fixture.Friction = walkable ? 0.82f : 0.08f;
            fixture.Restitution = 0f;
            fixture.CollisionGroup = collisionGroup;
            fixture.UserData = shape.Role;
            fixture.IsSensor = shape.Role == VehicleFixtureRole.Turret && turretDetached;
            created[i] = fixture;
        }

        if (hasStop)
        {
            Fixture stopFixture = body.CreatePolygon(
                BuildSuspensionStopVertices(definition, in hot, scale),
                0f,
                Barotrauma.Physics.CollisionWall,
                VehicleCollisionPolicy.HullMask(geometry, VehicleFixtureRole.Hull));
            stopFixture.Friction = 0.02f;
            stopFixture.Restitution = 0f;
            stopFixture.CollisionGroup = collisionGroup;
            stopFixture.UserData = VehicleFixtureRole.SuspensionStop;
            created[shapes.Length] = stopFixture;
            walkableTops[shapes.Length] = float.NaN;
        }

        return created;
    }

    private static void UpdateShapeVertices(PolygonShape polygon, in VehicleBodyFixtureSpec shape, float scale, float direction,
        out float top, float stretch, float offset, bool projected)
    {
        Vertices existing = polygon.Vertices;
        if (shape.VerticesDisplay is { Length: >= 3 } poly)
        {
            if (existing == null || existing.Count != poly.Length)
            {
                existing = BuildShapeVertices(in shape, scale, direction, out top);
            }

            bool mirrored = direction < 0f;
            top = float.NegativeInfinity;
            float xScale = mirrored ? -scale : scale;
            for (int v = 0; v < poly.Length; v++)
            {
                Vector2 src = poly[mirrored ? poly.Length - 1 - v : v];
                Vector2 point = new((src.X * stretch + offset) * xScale, src.Y * scale);
                existing[v] = point;
                if (point.Y > top) top = point.Y;
            }
            if (projected) RefreshPlanarPolygon(polygon, existing); else polygon.Vertices = existing;
            return;
        }

        if (existing == null || existing.Count != 4)
        {
            existing = BuildShapeVertices(in shape, scale, direction, out top);
        }

        float halfWidth = shape.WidthDisplay * stretch * scale * 0.5f;
        float halfHeight = shape.HeightDisplay * scale * 0.5f;
        float x = (shape.XDisplay * stretch + offset) * scale * direction;
        float y = shape.YDisplay * scale;
        top = y + halfHeight;
        existing[0] = new Vector2(x - halfWidth, y - halfHeight);
        existing[1] = new Vector2(x + halfWidth, y - halfHeight);
        existing[2] = new Vector2(x + halfWidth, top);
        existing[3] = new Vector2(x - halfWidth, top);
        if (projected) RefreshPlanarPolygon(polygon, existing); else polygon.Vertices = existing;
    }

    private static void UpdateSuspensionStopVertices(PolygonShape polygon, VehicleBodyDefinition definition,
        in HotVehicleStepState hot, float scale, in TruckGroundProjection projection, bool truck)
    {
        Vertices existing = polygon.Vertices;
        if (existing == null || existing.Count != 4)
        {
            existing = BuildSuspensionStopVertices(definition, in hot, scale);
        }

        float lengthScale = scale / ConvertUnits.ToSimUnits(MathF.Max(.01f, hot.Spec.Geometry.NominalScale));
        float contactHeight = hot.Spec.Chassis.ContactHeight * lengthScale;
        float bumpStroke = MathF.Max(hot.Spec.Chassis.SweepSkin, hot.Spec.Suspension.BumpStopLength) * lengthScale;
        float stopBottom = contactHeight - bumpStroke;
        float stopTop = contactHeight;
        float stopHalfWidth = definition.Source.GetAttributeFloat("widthDisplay", 872f) * scale * 0.4f;
        float skidRampHalfWidth = stopHalfWidth * 0.60f;
        if (truck)
        {
            float ratio = lengthScale;
            float underbody = TruckBellyFootprint.Width(hot.Spec.Geometry.WidthMetres,
                hot.Spec.Wheeled.ContactWidthMetres) * ratio;
            stopHalfWidth = projection.Span(2 * stopHalfWidth, underbody) * .5f;
            skidRampHalfWidth = projection.Span(2 * skidRampHalfWidth, underbody) * .5f;
        }
        existing[0] = new Vector2(-skidRampHalfWidth, stopBottom);
        existing[1] = new Vector2(skidRampHalfWidth, stopBottom);
        existing[2] = new Vector2(stopHalfWidth, stopTop);
        existing[3] = new Vector2(-stopHalfWidth, stopTop);
        if (truck) RefreshPlanarPolygon(polygon, existing); else polygon.Vertices = existing;
    }

    private static void RefreshPlanarPolygon(PolygonShape polygon, Vertices vertices)
    {
        // The Farseer Vertices setter rebuilds lists/convex hull. With a
        // positive affine yaw transform the authored convex topology is
        // already valid; reuse the current vertex and normal buffers.
        Span<Vector2> points = stackalloc Vector2[vertices.Count];
        for (int i = 0; i < vertices.Count; i++) points[i] = vertices[i];
        ProjectedHull.SetPolygon(polygon, points);
    }

    private static void UpdateBoxVertices(PolygonShape polygon, float halfWidth, float halfHeight)
    {
        Vertices existing = polygon.Vertices;
        if (existing == null || existing.Count != 4)
        {
            polygon.Vertices = CreateBoxVertices(halfWidth, halfHeight);
            return;
        }

        existing[0] = new Vector2(-halfWidth, -halfHeight);
        existing[1] = new Vector2(halfWidth, -halfHeight);
        existing[2] = new Vector2(halfWidth, halfHeight);
        existing[3] = new Vector2(-halfWidth, halfHeight);
        polygon.Vertices = existing;
    }

    private static Vertices BuildShapeVertices(in VehicleBodyFixtureSpec shape, float scale, float direction, out float top)
    {
        if (shape.VerticesDisplay is { Length: >= 3 } poly)
        {
            bool mirrored = direction < 0f;
            Vertices vertices = new(poly.Length);
            top = float.NegativeInfinity;
            float xScale = mirrored ? -scale : scale;
            for (int v = 0; v < poly.Length; v++)
            {
                Vector2 src = poly[mirrored ? poly.Length - 1 - v : v];
                Vector2 point = new(src.X * xScale, src.Y * scale);
                vertices.Add(point);
                if (point.Y > top) top = point.Y;
            }
            return vertices;
        }

        float halfWidth = shape.WidthDisplay * scale * 0.5f;
        float halfHeight = shape.HeightDisplay * scale * 0.5f;
        float x = shape.XDisplay * scale * direction;
        float y = shape.YDisplay * scale;
        top = y + halfHeight;
        return new Vertices(4)
        {
            new(x - halfWidth, y - halfHeight),
            new(x + halfWidth, y - halfHeight),
            new(x + halfWidth, top),
            new(x - halfWidth, top)
        };
    }

    private static Vertices BuildSuspensionStopVertices(VehicleBodyDefinition definition, in HotVehicleStepState hot, float scale)
    {
        float lengthScale = scale / ConvertUnits.ToSimUnits(MathF.Max(.01f, hot.Spec.Geometry.NominalScale));
        float contactHeight = hot.Spec.Chassis.ContactHeight * lengthScale;
        float bumpStroke = MathF.Max(hot.Spec.Chassis.SweepSkin, hot.Spec.Suspension.BumpStopLength) * lengthScale;
        float stopBottom = contactHeight - bumpStroke;
        float stopTop = contactHeight;
        float stopHalfWidth = definition.Source.GetAttributeFloat("widthDisplay", 872f) * scale * 0.4f;
        float skidRampHalfWidth = stopHalfWidth * 0.60f;
        return new Vertices(4)
        {
            new(-skidRampHalfWidth, stopBottom),
            new(skidRampHalfWidth, stopBottom),
            new(stopHalfWidth, stopTop),
            new(-stopHalfWidth, stopTop)
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vertices CreateBoxVertices(float halfWidth, float halfHeight) => new(4)
    {
        new(-halfWidth, -halfHeight),
        new(halfWidth, -halfHeight),
        new(halfWidth, halfHeight),
        new(-halfWidth, halfHeight)
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private VostokVehicleComponent ResolveTracked(Item item)
    {
        if (store.Vehicles.TryGetHandle(item.ID, out uint handle))
        {
            return store.Refs[VehicleFleetStore.SlotFromHandle(handle)].Tracked;
        }

        if (trackedById.TryGetValue(item.ID, out VostokVehicleComponent cached) && ReferenceEquals(cached.Item, item))
        {
            return cached;
        }

        VostokVehicleComponent resolved = item.GetComponent<VostokVehicleComponent>();
        if (resolved != null) trackedById[item.ID] = resolved;
        return resolved;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object UnwrapUserData(object data) => data is PhysicsBody pb ? pb.UserData : data;

    internal bool PassesTruck(Fixture a, Fixture b)
    {
        if (a.IsSensor || b.IsSensor) return false;
        if (a.UserData is not VehicleFixtureRole) (a, b) = (b, a);
        object owner = UnwrapUserData(b.Body.UserData) ?? b.UserData;
        Character human = owner as Character ?? (owner as Limb)?.character;
        if (human == null || !human.IsHuman || UnwrapUserData(a.Body.UserData) is not Item item ||
            !store.Vehicles.TryGetHandle(item.ID, out uint handle)) return false;
        int slot = VehicleFleetStore.SlotFromHandle(handle);
        if (store.Refs[slot].Tracked?.Interaction.Cabin == null || store.Cold[slot].WreckCollision ||
            !ReferenceEquals(item.body?.FarseerBody, a.Body)) return false;
        ref readonly var pair = ref Passage(handle, item, human, a.Body);
        return pair.Bypass || !pair.Moving && (!pair.CanLand || a.UserData is not VehicleFixtureRole.Roof ||
            owner is Limb && pair.Feet < .38f * item.Scale);
    }

    private ref TruckPassage Passage(uint handle, Item vehicle, Character human, Body chassis)
    {
        int mask = passage.Length - 1;
        int i = ((vehicle.ID * 397) ^ human.ID) & mask;
        for (int probe = 0; probe < passage.Length; probe++, i = (i + 1) & mask)
        {
            ref TruckPassage hit = ref passage[i];
            if (hit.Tick != store.Tick || hit.Handle == 0) break;
            if (hit.Handle == handle && hit.Actor == human.ID) return ref hit;
        }
        // Saturation evicts one entry, never reuse another character's verdict.
        i &= mask;
        ref TruckPassage entry = ref passage[i];
        entry = new TruckPassage { Tick = store.Tick, Handle = handle, Actor = human.ID };
        entry.Bypass = (VostokVehicleRiderComponent.TryGetSeat(human, out Item ride, out _) && ride == vehicle) ||
            (VehicleBoardingService.TryGetVehicle(human, out Item boarding) && boarding == vehicle);
        if (entry.Bypass) return ref entry;
        // Upper bound on closing speed anywhere on the chassis, including pitch.
        float spin = MathF.Abs(chassis.AngularVelocity);
        entry.Moving = spin >= .55f || chassis.LinearVelocity.Length() + spin * (10f * vehicle.Scale) >= 1.60f;
        if (human.AnimController is HumanoidAnimController anim && anim.Collider?.FarseerBody != null)
        {
            // Ragdoll.GetColliderBottom subtracts an extra standing clearance for
            // live characters. The capsule can contact a roof before the feet do.
            Vector2 feet = anim.GetColliderBottom();
            float clearance = !human.IsDead && human.Stun <= 0f && !human.IsIncapacitated
                ? anim.ColliderHeightFromFloor : 0f;
            entry.Feet = chassis.GetLocalPoint(feet).Y;
            entry.CapsuleBottom = chassis.GetLocalPoint(feet + Vector2.UnitY * clearance).Y;
            entry.CanLand = MathF.Max(entry.Feet, entry.CapsuleBottom) >= (.72f - .34f) * vehicle.Scale &&
                !anim.IgnorePlatforms && anim.TargetMovement.Y >= -.1f;
        }
        else entry.Moving = true;
        return ref entry;
    }

    private bool VehicleCollision(Fixture sender, Fixture other, Contact contact)
    {
        if (other == null || sender == null || sender.IsSensor || other.IsSensor) return true;
        if (UnwrapUserData(sender.Body?.UserData) is not Item vehicle ||
            !store.Vehicles.TryGetHandle(vehicle.ID, out uint handle))
        {
            return true;
        }

        object otherData = UnwrapUserData(other.Body?.UserData);
        if (ReferenceEquals(otherData, vehicle)) return false;

        int slot = VehicleFleetStore.SlotFromHandle(handle);
        VostokVehicleComponent tracked = store.Refs[slot].Tracked;
        bool authoritative = VehicleFleetStore.IsAuthoritative;
        Rotorcraft.RotorcraftRuntime rotor = tracked.Rotor;
        if (rotor != null && contact != null)
        {
            RotorcraftContacts.ConfigureHull(vehicle, rotor, other, contact);
        }

        if (VehicleCollisionPolicy.IsWreck(vehicle))
        {
            bool solid = VehicleCollisionPolicy.WreckContact(sender, other, contact);
            if (solid && authoritative && rotor != null)
            {
                RotorcraftContacts.RecordHull(vehicle, rotor, sender, other, contact);
            }
            return solid;
        }

        if (otherData is Item peer && !VehicleCollisionPolicy.VehiclesCollide(vehicle, peer))
        {
            return false;
        }

        Character target = (otherData ?? other.UserData) switch
        {
            Character character => character,
            Limb limb => limb.character,
            _ => null
        };

        VehicleFixtureRole role = sender.UserData is VehicleFixtureRole r ? r : VehicleFixtureRole.Hull;
        bool walkableContact = false;
        if (target != null)
        {
            if (ReferenceEquals(target, store.Refs[slot].Driver?.User)) return false;
            if (tracked.Interaction.Cabin != null && target.IsHuman && contact != null && other.Body != null)
            {
                ref readonly var pair = ref Passage(handle, vehicle, target, sender.Body);
                if (pair.Bypass || !pair.Moving && (!pair.CanLand || role != VehicleFixtureRole.Roof)) return false;
                contact.GetWorldManifold(out Vector2 axis, out FixedArray2<Vector2> hit);
                if (!ReferenceEquals(contact.FixtureA, sender)) axis = -axis;
                Vector2 v = sender.Body.GetLinearVelocityFromWorldPoint(hit[0]);
                float y = sender.Body.GetLocalPoint(hit[0]).Y;
                float bottom = ReferenceEquals(other.Body, target.AnimController?.Collider?.FarseerBody)
                    ? pair.CapsuleBottom : pair.Feet;
                if (role == VehicleFixtureRole.Roof && pair.CanLand && y >= .72f * vehicle.Scale &&
                    bottom >= y - .34f * vehicle.Scale && other.Body.LinearVelocity.Y <= v.Y + .65f &&
                    (axis.Y > .5f || sender.Body.GetLocalVector(axis).Y > .5f))
                {
                    // The standing capsule has almost no friction. The cab front
                    // slopes down to the bumper, unlike the level rear deck.
                    // Give a resting contact enough grip to oppose that slope.
                    if (MathF.Abs(axis.X) > .15f && axis.Y > .5f)
                        contact.Friction = MathF.Max(contact.Friction, MathF.Abs(axis.X) / axis.Y + .12f);
                    return true;
                }
                if (!pair.Moving || sender.Body.LinearVelocity.LengthSquared() < 2.15f * 2.15f &&
                    Vector2.Dot(v, axis) < 1.60f && MathF.Abs(sender.Body.AngularVelocity) < .55f) return false;
                if (crush.IsEntrained(vehicle, tracked, sender, other, target)) return false;
                if (authoritative) crush.Impact(vehicle, sender, other, contact, target, in tracked.ContactDamage);
                return true;
            }

            uint tick = store.Tick;
            int setBase = (((vehicle.ID * 397) ^ target.ID) & CharacterCacheSetMask) << 1;
            ref CharacterContactCacheEntry way0 = ref characterCache[setBase];
            ref CharacterContactCacheEntry way1 = ref characterCache[setBase + 1];
            byte state;
            if (way0.Tick == tick && way0.VehicleId == vehicle.ID && way0.CharacterId == target.ID)
            {
                state = way0.State;
            }
            else if (way1.Tick == tick && way1.VehicleId == vehicle.ID && way1.CharacterId == target.ID)
            {
                state = way1.State;
                (way0, way1) = (way1, way0);
            }
            else
            {
                bool bypass = (VostokVehicleRiderComponent.TryGetSeat(target, out Item ridden, out _) && ridden == vehicle) ||
                    VehicleBoardingService.TraversingOwnHull(target, vehicle) ||
                    (VehicleBoardingService.TryGetVehicle(target, out Item climbed) && climbed == vehicle);
                state = bypass ? (byte)1 : (byte)2;
                way1 = way0;
                way0.Tick = tick;
                way0.VehicleId = vehicle.ID;
                way0.CharacterId = target.ID;
                way0.State = state;
            }

            if (state == 1) return false;

            if (other.Body != null && contact != null)
            {
                if (crush.IsEntrained(vehicle, tracked, sender, other, target)) return false;

                contact.GetWorldManifold(out Vector2 normal, out FixedArray2<Vector2> points);
                if (!ReferenceEquals(contact.FixtureA, sender)) normal = -normal;
                Vector2 localNormal = sender.Body.GetLocalVector(normal);
                float centerHeight = sender.Body.GetLocalPoint(other.Body.WorldCenter).Y;
                float pointHeight = sender.Body.GetLocalPoint(points[0]).Y;
                bool isWalkableRole = role is VehicleFixtureRole.Roof or VehicleFixtureRole.Turret
                    or VehicleFixtureRole.Gun or VehicleFixtureRole.Hull or VehicleFixtureRole.Track;
                bool standingOn = (localNormal.Y > 0.25f || normal.Y > 0.25f) && centerHeight >= pointHeight - 0.30f;

                if (isWalkableRole && VehicleDeckPassage.Allows(target, vehicle, standingOn))
                {
                    way0.State = 1;
                    return false;
                }

                if (isWalkableRole && standingOn)
                {
                    walkableContact = true;
                    if (role != VehicleFixtureRole.Gun) way0.State = 3;
                }
                else if (state == 3 && role != VehicleFixtureRole.Gun)
                {
                    walkableContact = true;
                }
                else
                {
                    ref ColdVehicleBindingState binding = ref store.Cold[slot];
                    if (binding.HullFixtures != null && binding.WalkableTops != null)
                    {
                        int count = Math.Min(binding.HullFixtures.Length, binding.WalkableTops.Length);
                        for (int i = 0; i < count; i++)
                        {
                            if (!ReferenceEquals(binding.HullFixtures[i], sender)) continue;
                            float top = binding.WalkableTops[i];
                            if (float.IsFinite(top))
                            {
                                walkableContact = localNormal.Y > 0.35f &&
                                    centerHeight >= top - 0.20f &&
                                    pointHeight >= top - 0.20f;
                            }
                            break;
                        }
                    }
                }
            }
        }

        if (authoritative)
        {
            if (rotor != null)
            {
                RotorcraftContacts.RecordHull(vehicle, rotor, sender, other, contact);
            }

            GroundVehicleImpact groundImpact = store.Cold[slot].GroundImpact;
            if (target == null)
            {
                groundImpact?.Observe(sender, other, contact);
            }

            if (target != null && !walkableContact)
            {
                crush.Impact(vehicle, sender, other, contact, target, in tracked.ContactDamage);
            }
            else if (groundImpact == null && target == null && otherData is Item targetItem && !targetItem.Removed)
            {
                float vehicleMass = sender.Body.Mass > 0f ? sender.Body.Mass : store.Hot[slot].OriginalMass;
                if (ApplyRamToItem(slot, vehicle, vehicleMass, sender, other, contact, targetItem, rotor == null))
                {
                    return false;
                }
            }
            else if (groundImpact == null && target == null && contact != null && contact.Manifold.PointCount > 0 && other.Body != null)
            {
                ObserveHardWallImpact(slot, vehicle, sender, other, contact);
            }
        }

        return true;
    }

    internal void AfterPhysics(float dt)
    {
        if (!VehicleFleetStore.IsAuthoritative || !float.IsFinite(dt) || dt <= 0f ||
            Screen.Selected is not GameScreen || GameMain.GameSession?.GameMode?.Paused == true)
        {
            return;
        }

        for (int p = ramPairs.Count - 1; p >= 0; p--)
        {
            if (ramPairs.FirstAt(p).Removed || ramPairs.SecondAt(p).Removed || store.Tick - ramPairs.At(p) >= RamCooldownTicks)
            {
                ramPairs.RemoveAt(p);
            }
        }

        for (int i = 0; i < store.Vehicles.SlotCount; i++)
        {
            if (!store.Vehicles.IsActive(i) || store.Refs[i].Item is not { Removed: false } item) continue;
            VostokVehicleComponent tracked = store.Refs[i].Tracked;
            if (tracked.Rotor != null)
            {
                float before = item.Condition;
                RotorcraftContacts.ApplyHull(item, tracked, store.Modules[i]);
                store.Hot[i].LastCondition = ConditionDamageAccounting.ExcludeHandledLoss(
                    store.Hot[i].LastCondition, before, item.Condition);
            }

            if (store.Cold[i].GroundImpact is { } groundImpact)
            {
                float before = item.Condition;
                groundImpact.After(item, tracked, store.Tick);
                store.Hot[i].LastCondition = ConditionDamageAccounting.ExcludeHandledLoss(
                    store.Hot[i].LastCondition, before, item.Condition);
            }

            crush.Collect(item, tracked, in store.Hot[i].Telemetry, store.Tick, dt);
        }

        crush.ApplyCollected(store.Tick, dt);
    }

    private void ObserveHardWallImpact(int slot, Item vehicleItem, Fixture vehicle, Fixture other, Contact contact)
    {
        if (slot >= wallImpactTicks.Length)
        {
            Array.Resize(ref wallImpactTicks, Math.Max(slot + 1, store.Cold.Length));
        }

        uint tick = store.Tick;
        if (tick - wallImpactTicks[slot] < RamCooldownTicks) return;

        contact.GetWorldManifold(out Vector2 normal, out FixedArray2<Vector2> points);
        Vector2 at = contact.Manifold.PointCount > 1 ? (points[0] + points[1]) * 0.5f : points[0];
        Vector2 relative = vehicle.Body.GetLinearVelocityFromWorldPoint(at) - other.Body.GetLinearVelocityFromWorldPoint(at);
        if (!ReferenceEquals(contact.FixtureA, vehicle)) normal = -normal;
        float closing = MathF.Max(0f, Vector2.Dot(relative, normal));
        if (!float.IsFinite(closing) || closing < 3.2f) return;

        wallImpactTicks[slot] = tick;
        float intensity = closing * 22f;
        VehicleImpactChannel.Emit(
            vehicleItem.ID,
            ConvertUnits.ToDisplayUnits(at + (vehicleItem.Submarine?.SimPosition ?? Vector2.Zero)),
            VehicleCosmeticEventKind.Ram,
            VehicleImpactChannel.PackAngle(normal),
            (byte)Math.Clamp((int)intensity, 32, 255));
    }

    private bool ApplyRamToItem(
        int slot,
        Item vehicleItem,
        float vehicleMass,
        Fixture vehicle,
        Fixture other,
        Contact contact,
        Item target,
        bool damageSender)
    {
        if (contact == null || contact.Manifold.PointCount <= 0 || other.Body == null ||
            target.ID == vehicleItem.ID || target.Condition <= 0f)
        {
            return false;
        }

        if (ResolveTracked(target)?.Spec.Wheeled != null) return false;

        contact.GetWorldManifold(out Vector2 normal, out FixedArray2<Vector2> points);
        Vector2 at = contact.Manifold.PointCount > 1 ? (points[0] + points[1]) * 0.5f : points[0];
        Vector2 relative = vehicle.Body.GetLinearVelocityFromWorldPoint(at) - other.Body.GetLinearVelocityFromWorldPoint(at);
        if (!ReferenceEquals(contact.FixtureA, vehicle)) normal = -normal;
        float closing = MathF.Max(0f, Vector2.Dot(relative, normal));
        if (!float.IsFinite(closing) || closing < 0.35f) return false;

        float tangentSq = MathF.Max(0f, relative.LengthSquared() - closing * closing);
        float effectiveSpeedSq = closing * closing + 0.12f * tangentSq;
        if (effectiveSpeedSq < 2.25f || !TryBeginRamPair(vehicleItem, target)) return false;

        float otherMass = other.Body.Mass;
        bool staticTarget = other.Body.BodyType == BodyType.Static || otherMass <= 0f;
        float reducedMass = staticTarget
            ? vehicleMass
            : (vehicleMass * otherMass) / MathF.Max(0.01f, vehicleMass + otherMass);
        float energy = 0.5f * reducedMass * effectiveSpeedSq;

        float targetBefore = target.Condition;
        target.Condition = MathF.Max(0f, targetBefore - Math.Clamp(energy * 0.0025f, 1f, 180f));
        if (store.Vehicles.TryGetHandle(target.ID, out uint targetHandle))
        {
            int targetSlot = VehicleFleetStore.SlotFromHandle(targetHandle);
            store.Hot[targetSlot].LastCondition = ConditionDamageAccounting.ExcludeHandledLoss(
                store.Hot[targetSlot].LastCondition, targetBefore, target.Condition);
        }

        if (damageSender && otherMass > vehicleMass * 0.12f)
        {
            float vehicleBefore = vehicleItem.Condition;
            vehicleItem.Condition = MathF.Max(0f, vehicleBefore - Math.Clamp(energy * 0.00035f, 0f, 45f));
            store.Hot[slot].LastCondition = ConditionDamageAccounting.ExcludeHandledLoss(
                store.Hot[slot].LastCondition, vehicleBefore, vehicleItem.Condition);
        }

        float impulseScale = MathF.Sqrt(MathF.Max(0f, energy)) * 0.55f + MathF.Sqrt(effectiveSpeedSq) * 14f;
        VehicleImpactChannel.Emit(
            vehicleItem.ID,
            ConvertUnits.ToDisplayUnits(at + (vehicleItem.Submarine?.SimPosition ?? Vector2.Zero)),
            VehicleCosmeticEventKind.Ram,
            VehicleImpactChannel.PackAngle(normal),
            (byte)Math.Clamp((int)impulseScale, 24, 255));

        if (!staticTarget && target.Condition <= 0f && vehicleMass > otherMass * 4f && vehicleItem.body?.FarseerBody is { } chassis)
        {
            float retain = 1f - Math.Clamp(otherMass / vehicleMass, 0.02f, 0.25f);
            chassis.LinearVelocity *= retain;
            return true;
        }

        return false;
    }

    private bool TryBeginRamPair(Item vehicle, Item target)
    {
        if (target.ID < vehicle.ID) (vehicle, target) = (target, vehicle);
        int index = ramPairs.GetOrAdd(vehicle, target, out bool added);
        ref uint last = ref ramPairs.At(index);
        if (!added && store.Tick - last < RamCooldownTicks) return false;
        last = store.Tick;
        return true;
    }

    internal void Clear()
    {
        ramPairs.Clear();
        crush.Clear();
        trackedById.Clear();
        Array.Clear(characterCache);
        Array.Clear(passage);
        Array.Clear(wallImpactTicks);
    }

    internal void Release(int index, bool restoreCollision)
    {
        ref HotVehicleStepState hot = ref store.Hot[index];
        ref ColdVehicleBindingState cold = ref store.Cold[index];
        Item item = store.Refs[index].Item;
        if (item != null) trackedById.Remove(item.ID);
        if (index < wallImpactTicks.Length) wallImpactTicks[index] = 0u;
        if (cold.GunBody is { } gunBody)
        {
            gunBody.OnCollision -= VehicleCollision;
            gunBody.World?.Remove(gunBody);
        }
        cold.GunBody = null;
        cold.RotorHull = null;
        cold.GroundPayload = null;
        cold.GroundImpact = null;
        if (!restoreCollision || hot.HasOriginalFixtures == 0 || item is not { Removed: false } || item.body == null)
        {
            cold.HullFixtures = null;
            cold.WalkableTops = null;
            hot.HasOriginalFixtures = 0;
            return;
        }

        Body body = item.body.FarseerBody;
        Vector2 linearVelocity = body.LinearVelocity;
        float angularVelocity = body.AngularVelocity;
        body.BodyType = cold.SavedBodyType;
        body.GravityScale = cold.SavedGravityScale;
        body.IsBullet = false;
        body.OnCollision -= VehicleCollision;
        if (cold.HullFixtures is { } hulls)
        {
            for (int i = 0; i < hulls.Length; i++)
            {
                if (hulls[i]?.Body == body) body.Remove(hulls[i]);
            }
        }
        cold.HullFixtures = null;
        cold.WalkableTops = null;
        hot.HasOriginalFixtures = 0;

        if (cold.OriginalFixtures is not { } detached) return;
        for (int i = 0; i < detached.Length; i++)
        {
            if (detached[i]?.Body == null) body.Add(detached[i], false);
        }
        cold.OriginalFixtures = null;
        item.body.CollisionCategories = cold.OriginalCategories;
        item.body.CollidesWith = cold.OriginalCollisionMasks;
        body.ResetMassData();
        if (float.IsFinite(cold.SavedMass) && cold.SavedMass > 0f && float.IsFinite(cold.SavedInertia) && cold.SavedInertia > 0f)
        {
            body.Mass = cold.SavedMass;
            body.LocalCenter = cold.SavedLocalCenter;
            body.Inertia = cold.SavedInertia;
        }
        body.LinearVelocity = linearVelocity;
        body.AngularVelocity = angularVelocity;
    }
}