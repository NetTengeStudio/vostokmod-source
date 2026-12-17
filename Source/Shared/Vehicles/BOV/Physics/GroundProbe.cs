using System;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using FarseerPhysics.Collision.Shapes;

namespace Vostok.Vehicles.Physics;

internal sealed class GroundProbe
{
    private const Category Surfaces = Category.Cat1 | Category.Cat3 | Category.Cat4 | Category.Cat6 | Category.Cat8 | Category.Cat9;
    private readonly Func<Fixture, Vector2, Vector2, float, float> callback;
    private readonly Func<Fixture, bool> overlap;
    private readonly Func<Fixture, bool> wheelOverlap;
    private Vector2 wheelAnchor;
    private float wheelRadius, wheelTravel, wheelLength;
    private bool obstacle;
    private Body ignored;
    private Body hit;
    private Fixture hitFixture;
    private Vector2 point;
    private Vector2 normal;
    private Vector2 supportUp;
    private float fraction;
    private Submarine vehicleFrame, queryFrame, supportFrame;
    private Vector2 surfacePoint;
    private readonly Body[] supportBodies = new Body[TrackedLayout.MaxRoadWheels];
    private readonly Vector2[] supportPoints = new Vector2[TrackedLayout.MaxRoadWheels];
    private readonly Fixture[] supportFixtures = new Fixture[TrackedLayout.MaxRoadWheels];
    internal readonly Vostok.Weather.Snow.TyreColumn[] TyreColumns =
        new Vostok.Weather.Snow.TyreColumn[WheelDriveline.Axles * Vostok.Weather.Snow.TyreColumn.Capacity];
    // Transient spans: body references and contact points live in the support's
    // own Farseer frame. They are never cached by the driveline or transmitted.
    internal ReadOnlySpan<Body> WheelSupports => supportBodies;
    internal ReadOnlySpan<Vector2> WheelSupportPoints => supportPoints;
    internal Body SupportBody(int index) => supportBodies[index];
    internal Fixture SupportFixture(int index) => supportFixtures[index];
    internal Vector2 SurfacePoint => surfacePoint;
    internal Body SurfaceBody => hit;
    internal Fixture SurfaceFixture => hitFixture;
    internal Vector2 SurfaceVelocity => hit.GetLinearVelocityFromWorldPoint(surfacePoint) +
        (supportFrame?.Velocity ?? Vector2.Zero) - (vehicleFrame?.Velocity ?? Vector2.Zero);

    internal void RecordSupport(int index)
    { supportBodies[index] = hit; supportPoints[index] = surfacePoint; supportFixtures[index] = hitFixture; }

    internal void ReleaseSupport(int index) { supportBodies[index] = null; supportFixtures[index] = null; }

    internal void Clear()
    {
        Array.Clear(supportBodies, 0, supportBodies.Length);
        Array.Clear(supportFixtures);
        ignored = hit = null; hitFixture = null;
        vehicleFrame = queryFrame = supportFrame = null;
    }

    internal void ApplyReaction(int index, Vector2 force)
    {
        if (force == Vector2.Zero) return;
        Body body = supportBodies[index];
        if (body is { Enabled: true, BodyType: BodyType.Dynamic }) body.ApplyForce(-force, supportPoints[index]);
    }

    internal GroundProbe() { callback = OnFixture; overlap = OnOverlap; wheelOverlap = OnWheel; }

    internal bool CastWheel(World world, Body vehicle, Vector2 anchor, Vector2 up, float radius, float travel,
        out float length, out Vector2 contactPoint, out Vector2 contactNormal)
    {
        ignored = vehicle; hit = null; hitFixture = null; point = normal = default;
        supportUp = up; wheelRadius = radius; wheelTravel = travel; wheelLength = float.PositiveInfinity;
        vehicleFrame = (VehicleCollisionPolicy.Owner(vehicle.UserData) as Item)?.Submarine;
        Vector2 worldOffset = vehicleFrame?.SimPosition ?? Vector2.Zero;
        Vector2 end = anchor - up * travel;
        Vector2 start = anchor + up * radius;
        Vector2 minimum = Vector2.Min(start, end) - new Vector2(radius);
        Vector2 maximum = Vector2.Max(start, end) + new Vector2(radius);
        for (int i = -1; i < Submarine.Loaded.Count; i++)
        {
            if (i >= 0 && !VehicleFrames.Overlaps(i, minimum + worldOffset, maximum + worldOffset)) continue;
            queryFrame = i < 0 ? null : Submarine.Loaded[i];
            Vector2 offset = worldOffset - (queryFrame?.SimPosition ?? Vector2.Zero);
            wheelAnchor = anchor + offset;
            var bounds = new FarseerPhysics.Collision.AABB(minimum + offset, maximum + offset);
            world.QueryAABB(wheelOverlap, ref bounds);
        }
        length = wheelLength; contactPoint = point; contactNormal = normal;
        return hit != null;
    }

    private bool OnWheel(Fixture fixture)
    {
        if (!Accepts(fixture)) return true;
        Body body = fixture.Body;
        float length = wheelLength;
        Vector2 contact = default, outward = default;
        bool found = false;
        switch (fixture.Shape)
        {
            case PolygonShape polygon:
                for (int i = 0; i < polygon.Vertices.Count; i++)
                    found |= WheelSweep.Segment(wheelAnchor, supportUp, wheelRadius + polygon.Radius, wheelTravel,
                        body.GetWorldPoint(polygon.Vertices[i]), body.GetWorldPoint(polygon.Vertices[(i + 1) % polygon.Vertices.Count]),
                        ref length, ref contact, ref outward);
                break;
            case EdgeShape edge:
            {
                Vector2 a = body.GetWorldPoint(edge.Vertex1), b = body.GetWorldPoint(edge.Vertex2);
                found = WheelSweep.Segment(wheelAnchor, supportUp, wheelRadius + edge.Radius, wheelTravel, a, b, ref length, ref contact, ref outward);
                found |= WheelSweep.Segment(wheelAnchor, supportUp, wheelRadius + edge.Radius, wheelTravel, b, a, ref length, ref contact, ref outward);
                break;
            }
            case CircleShape circle:
                found = WheelSweep.Vertex(wheelAnchor, supportUp, wheelRadius + circle.Radius, wheelTravel,
                    body.GetWorldPoint(circle.Position), ref length, ref contact, ref outward);
                contact += outward * circle.Radius;
                break;
            case ChainShape chain:
                for (int i = 1; i < chain.Vertices.Count; i++)
                {
                    Vector2 a = body.GetWorldPoint(chain.Vertices[i - 1]), b = body.GetWorldPoint(chain.Vertices[i]);
                    found |= WheelSweep.Segment(wheelAnchor, supportUp, wheelRadius + chain.Radius, wheelTravel, a, b, ref length, ref contact, ref outward);
                    found |= WheelSweep.Segment(wheelAnchor, supportUp, wheelRadius + chain.Radius, wheelTravel, b, a, ref length, ref contact, ref outward);
                }
                break;
        }
        if (!found) return true;
        wheelLength = length; hit = body; hitFixture = fixture; surfacePoint = contact; supportFrame = FrameOf(fixture);
        point = contact + (supportFrame?.SimPosition ?? Vector2.Zero) - (vehicleFrame?.SimPosition ?? Vector2.Zero);
        normal = outward;
        return true;
    }

    internal bool HasObstacle(World world, Body vehicle, Vector2 minimum, Vector2 maximum)
    {
        ignored = vehicle;
        obstacle = false;
        vehicleFrame = (vehicle.UserData as Item)?.Submarine;
        Vector2 worldOffset = vehicleFrame?.SimPosition ?? Vector2.Zero;
        for (int i = -1; i < Submarine.Loaded.Count && !obstacle; i++)
        {
            if (i >= 0 && !VehicleFrames.Overlaps(i, minimum + worldOffset, maximum + worldOffset)) continue;
            queryFrame = i < 0 ? null : Submarine.Loaded[i];
            Vector2 offset = worldOffset - (queryFrame?.SimPosition ?? Vector2.Zero);
            var bounds = new FarseerPhysics.Collision.AABB(minimum + offset, maximum + offset);
            world.QueryAABB(overlap, ref bounds);
        }
        return obstacle;
    }

    private bool OnOverlap(Fixture fixture)
    {
        if (!Accepts(fixture)) return true;
        obstacle = true;
        return false;
    }

    internal bool Cast(World world, Body vehicle, Vector2 start, Vector2 end, Vector2 expectedUp,
        out Body surface, out Fixture surfaceFixture, out Vector2 contactPoint, out Vector2 contactNormal)
    {
        ignored = vehicle;
        hit = null;
        hitFixture = null;
        point = default;
        normal = default;
        supportUp = expectedUp;
        fraction = 1f;
        vehicleFrame = (vehicle.UserData as Item)?.Submarine;
        Vector2 worldOffset = vehicleFrame?.SimPosition ?? Vector2.Zero;
        for (int i = -1; i < Submarine.Loaded.Count; i++)
        {
            if (i >= 0 && !VehicleFrames.Reaches(i, start + worldOffset, end + worldOffset)) continue;
            queryFrame = i < 0 ? null : Submarine.Loaded[i];
            Vector2 frameOffset = queryFrame?.SimPosition ?? Vector2.Zero;
            world.RayCast(callback, start + worldOffset - frameOffset, end + worldOffset - frameOffset, Surfaces);
        }
        surface = hit;
        surfaceFixture = hitFixture;
        contactPoint = point;
        contactNormal = normal;
        return hit != null;
    }

    private bool Accepts(Fixture fixture)
    {
        if (fixture == null || fixture.IsSensor || WeatherBridge.IsSnowSupport(fixture.Body.UserData) || !fixture.Body.Enabled || fixture.Body == ignored ||
            ignored?.UserData != null && ReferenceEquals(fixture.Body.UserData, ignored.UserData) ||
            (fixture.CollisionCategories & Surfaces) == Category.None ||
            (fixture.CollidesWith & (Barotrauma.Physics.CollisionWall | Barotrauma.Physics.CollisionItem)) == Category.None ||
            fixture.UserData is Hull || fixture.Body.UserData is Hull || fixture.Body.UserData is Submarine or Character or Limb) return false;
        if (VehicleCollisionPolicy.Owner(fixture.Body.UserData) is Item peer &&
            VehicleCollisionPolicy.Owner(ignored?.UserData) is Item own && !VehicleCollisionPolicy.VehiclesCollide(own, peer)) return false;
        Submarine frame = FrameOf(fixture);
        return frame == queryFrame && !(fixture.Body.UserData is Item target && (target.Removed || target.ParentInventory != null));
    }

    private static Submarine FrameOf(Fixture fixture) => fixture.Body.UserData switch
    {
        Item item => item.Submarine,
        Structure structure => structure.Submarine,
        _ => null
    };

    private float OnFixture(Fixture fixture, Vector2 hitPoint, Vector2 hitNormal, float hitFraction)
    {
        if (!Accepts(fixture) || !Rotorcraft.SupportSurface.Accepts(hitNormal, supportUp)) return -1f;
        Submarine frame = FrameOf(fixture);
        if (hitFraction < fraction)
        {
            hit = fixture.Body;
            hitFixture = fixture;
            surfacePoint = hitPoint;
            supportFrame = frame;
            point = hitPoint + (frame?.SimPosition ?? Vector2.Zero) - (vehicleFrame?.SimPosition ?? Vector2.Zero);
            normal = hitNormal;
            fraction = hitFraction;
        }
        return hitFraction;
    }
}
