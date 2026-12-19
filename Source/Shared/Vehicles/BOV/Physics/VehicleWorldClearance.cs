using System;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Collision;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using System.Collections.Generic;
using HarmonyLib;

namespace Vostok.Vehicles.Physics;

internal readonly record struct StructuralBedHit(Fixture Fixture, Vector2 WorldPoint, Vector2 Normal, float Fraction);

internal sealed class VehicleWorldClearance
{
    private const Category Obstacles = Barotrauma.Physics.CollisionWall |
        Barotrauma.Physics.CollisionLevel | Barotrauma.Physics.CollisionItemBlocking;
    private readonly Character character;
    private readonly Item ignoredVehicle;
    private readonly float skin;
    private Item visibleEndpoint;
    private Item visibleOrigin;
    private PolygonShape envelope, panel, queryShape;
    private Vector2 halfExtent, panelSize;
    private Submarine frame;
    private Transform queryTransform;
    private bool blocked;
    internal object Blocker { get; private set; }
    private readonly Func<Fixture, bool> overlapCallback, startCallback;
    private readonly Func<Fixture, Vector2, Vector2, float, float> rayCallback, floorCallback, bedCallback;

    internal VehicleWorldClearance(Character character, Item ignoredVehicle = null, float skin = 0)
    {
        this.skin = skin;
        overlapCallback = CheckOverlap; startCallback = CheckRayStart; rayCallback = CheckRay; floorCallback = CheckFloor; bedCallback = CheckBed;
        this.character = character;
        this.ignoredVehicle = ignoredVehicle;
        if (character == null) return;
        RefreshEnvelope();
    }

    private void RefreshEnvelope(int colliderIndex = -1)
    {
        PhysicsBody collider = character.AnimController.Collider;
        if (colliderIndex >= 0 && character.AnimController.collider is { } available && colliderIndex < available.Count)
            collider = available[colliderIndex];
        Vector2 current = VehicleEnvelopeMath.HalfExtent(collider.Width, collider.Height, collider.Radius, skin);
        if (envelope != null && current == halfExtent) return;
        halfExtent = current;
        envelope = Box(current);
    }

    private static PolygonShape Box(Vector2 h) => new(new Vertices(4)
    {
        new(-h.X, -h.Y), new(h.X, -h.Y), new(h.X, h.Y), new(-h.X, h.Y)
    }, 0f);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static object Unwrap(object data) => data is PhysicsBody pb ? pb.UserData : data;

    private bool Relevant(Fixture fixture)
    {
        if (fixture == null || fixture.IsSensor || !fixture.Body.Enabled) return false;
        object owner = Unwrap(fixture.Body.UserData);
        bool wreck = owner is Item wreckItem && VehicleCollisionPolicy.IsWreck(wreckItem);
        if ((fixture.CollisionCategories & Obstacles) == Category.None && !wreck) return false;
        if (owner is Submarine || character != null && (ReferenceEquals(owner, character) || owner is Limb limb && ReferenceEquals(limb.character, character)) ||
            ignoredVehicle != null && ReferenceEquals(owner, ignoredVehicle) || visibleEndpoint != null && ReferenceEquals(owner, visibleEndpoint) ||
            visibleOrigin != null && ReferenceEquals(owner, visibleOrigin)) return false;
        Submarine ownerFrame = owner switch
        {
            Item item => item.Submarine,
            Structure structure => structure.Submarine,
            Limb other => other.character?.Submarine,
            _ => null
        };
        return ownerFrame == frame && (owner is not Item it || it.ParentInventory == null && !it.Removed);
    }

    internal bool Fits(Vector2 worldDisplay, float rotation = 0, int colliderIndex = -1)
    {
        RefreshEnvelope(colliderIndex);
        return FitsBox(worldDisplay, rotation, halfExtent, envelope);
    }

    internal bool FitsPanel(Vector2 worldDisplay, float rotation, Vector2 halfExtentSim)
    {
        if (!float.IsFinite(worldDisplay.X) || !float.IsFinite(worldDisplay.Y) || !float.IsFinite(rotation) ||
            !float.IsFinite(halfExtentSim.X) || !float.IsFinite(halfExtentSim.Y) || halfExtentSim.X <= 0 || halfExtentSim.Y <= 0) return false;
        if (panel == null || panelSize != halfExtentSim) panel = Box(panelSize = halfExtentSim);
        return FitsBox(worldDisplay, rotation, panelSize, panel);
    }

    private bool FitsBox(Vector2 worldDisplay, float rotation, Vector2 extent, PolygonShape shape)
    {
        queryShape = shape;
        Vector2 position = ConvertUnits.ToSimUnits(worldDisplay);
        Vector2 rotatedExtent = VehicleEnvelopeMath.RotatedBounds(extent, rotation);
        blocked = false;
        for (int i = -1; i < Submarine.Loaded.Count && !blocked; i++)
        {
            if (i >= 0 && !VehicleFrames.Overlaps(i, position - rotatedExtent, position + rotatedExtent)) continue;
            frame = i < 0 ? null : Submarine.Loaded[i];
            queryTransform = new Transform(position - (frame?.SimPosition ?? Vector2.Zero), rotation);
            AABB bounds = new(queryTransform.p - rotatedExtent, queryTransform.p + rotatedExtent);
            GameMain.World.QueryAABB(overlapCallback, ref bounds);
        }
        return !blocked;
    }

    internal bool CanMove(Vector2 from, Vector2 to, float rotation, int colliderIndex)
    {
        if (!HasLineOfSight(from, to)) return false;
        int samples = Math.Max(1, (int)MathF.Ceiling(Vector2.Distance(from, to) / 5));
        for (int i = 1; i <= samples; i++)
            if (!Fits(Vector2.Lerp(from, to, i / (float)samples), rotation, colliderIndex)) return false;
        return true;
    }

    private bool CheckOverlap(Fixture fixture)
    {
        if (!Relevant(fixture)) return true;
        fixture.Body.GetTransform(out Transform target);
        for (int child = 0; child < fixture.Shape.ChildCount; child++)
        {
            if (!FarseerPhysics.Collision.Collision.TestOverlap(queryShape, 0, fixture.Shape, child,
                ref queryTransform, ref target)) continue;
            blocked = true; Blocker = Unwrap(fixture.Body.UserData);
            return false;
        }
        return true;
    }

    internal bool HasLineOfSight(Vector2 fromDisplay, Vector2 toDisplay, Item endpoint = null, Item origin = null)
    {
        visibleEndpoint = endpoint;
        visibleOrigin = origin;
        Vector2 from = ConvertUnits.ToSimUnits(fromDisplay), to = ConvertUnits.ToSimUnits(toDisplay);
        if (Vector2.DistanceSquared(from, to) < .000001f) { visibleOrigin = visibleEndpoint = null; return true; }
        blocked = false;
        for (int i = -1; i < Submarine.Loaded.Count && !blocked; i++)
        {
            if (i >= 0 && !VehicleFrames.Reaches(i, from, to)) continue;
            frame = i < 0 ? null : Submarine.Loaded[i];
            Vector2 offset = frame?.SimPosition ?? Vector2.Zero;
            queryTransform = new Transform(from - offset, 0f);
            AABB start = new(queryTransform.p - new Vector2(.001f), queryTransform.p + new Vector2(.001f));
            GameMain.World.QueryAABB(startCallback, ref start);
            if (!blocked) GameMain.World.RayCast(rayCallback, from - offset, to - offset, Obstacles | Barotrauma.Physics.CollisionItem);
        }

        visibleEndpoint = null;
        visibleOrigin = null;
        return !blocked;
    }

    private float floorFraction;
    private Vector2 floorUp;
    private StructuralBedHit bedHit;

    internal bool Floor(Vector2 fromDisplay, Vector2 toDisplay, Vector2 up, out float fraction) =>
        CastFloor(fromDisplay, toDisplay, up, floorCallback, out fraction);

    internal bool StructuralBed(Vector2 fromDisplay, Vector2 toDisplay, Vector2 up, out StructuralBedHit hit)
    {
        bedHit = default;
        bool found = CastFloor(fromDisplay, toDisplay, up, bedCallback, out _);
        hit = bedHit;
        bedHit = default;
        return found;
    }

    private bool CastFloor(Vector2 fromDisplay, Vector2 toDisplay, Vector2 up,
        Func<Fixture, Vector2, Vector2, float, float> filter, out float fraction)
    {
        Vector2 from = ConvertUnits.ToSimUnits(fromDisplay), to = ConvertUnits.ToSimUnits(toDisplay);
        floorFraction = 1f; floorUp = up;
        for (int i = -1; i < Submarine.Loaded.Count; i++)
        {
            if (i >= 0 && !VehicleFrames.Reaches(i, from, to)) continue;
            frame = i < 0 ? null : Submarine.Loaded[i];
            Vector2 offset = frame?.SimPosition ?? Vector2.Zero;
            GameMain.World.RayCast(filter, from - offset, to - offset, Obstacles);
        }
        fraction = floorFraction;
        return floorFraction < 1f;
    }

    private float CheckBed(Fixture fixture, Vector2 point, Vector2 normal, float fraction)
    {
        if (WeatherBridge.IsSnowSupport(fixture.Body.UserData) || fraction >= floorFraction ||
            !Relevant(fixture) || Vector2.Dot(normal, floorUp) < .3f) return -1f;
        floorFraction = fraction;
        Vector2 world = ConvertUnits.ToDisplayUnits(point + (frame?.SimPosition ?? Vector2.Zero));
        bedHit = new StructuralBedHit(fixture, world, normal, fraction);
        return fraction;
    }

    private float CheckFloor(Fixture fixture, Vector2 point, Vector2 normal, float fraction)
    {
        if (!Relevant(fixture) || Vector2.Dot(normal, floorUp) < .3f) return -1f;
        floorFraction = MathF.Min(floorFraction, fraction);
        return fraction;
    }

    private bool CheckRayStart(Fixture fixture)
    {
        if (Relevant(fixture) && fixture.TestPoint(ref queryTransform.p)) { blocked = true; Blocker = Unwrap(fixture.Body.UserData); }
        return !blocked;
    }

    private float CheckRay(Fixture fixture, Vector2 point, Vector2 normal, float fraction)
    {
        if (!Relevant(fixture)) return -1f;
        blocked = true; Blocker = Unwrap(fixture.Body.UserData);
        return 0f;
    }
}
