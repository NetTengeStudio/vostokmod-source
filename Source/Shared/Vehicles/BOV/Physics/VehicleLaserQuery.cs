using System;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Collision;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleLaserQuery
{
    private const Category Targets = Barotrauma.Physics.CollisionWall | Barotrauma.Physics.CollisionLevel |
        Barotrauma.Physics.CollisionItemBlocking | Barotrauma.Physics.CollisionCharacter | VehicleFleet.VehicleCollisionCategory;
    private readonly Item vehicle;
    private readonly Item alsoIgnore;
    private readonly bool hitCharacters, projectileParts;
    private readonly Func<Fixture, Vector2, Vector2, float, float> ray;
    private readonly Func<Fixture, bool> start;
    private Submarine frame;
    private Fixture hit;
    private Vector2 point, queryStart;
    private float closest;
    internal Vector2 HitNormal { get; private set; }
    internal static Submarine WorldFrame(Fixture fixture)
    {
        object owner = fixture.Body.UserData is PhysicsBody body ? body.UserData : fixture.Body.UserData;
        return owner switch { Item item => item.Submarine, Structure structure => structure.Submarine,
            Limb limb => limb.character?.Submarine, Character character => character.Submarine, _ => null };
    }

    internal VehicleLaserQuery(Item vehicle, Item alsoIgnore = null, bool hitCharacters = false, bool projectileParts = false)
    { this.vehicle = vehicle; this.alsoIgnore = alsoIgnore; this.hitCharacters = hitCharacters; this.projectileParts = projectileParts; ray = OnRay; start = OnStart; }

    internal bool Measure(Vector2 originMetres, Vector2 direction, float rangeMetres,
        out Vector2 pointMetres, out Fixture surface)
    {
        closest = 1f; hit = null; point = default; HitNormal = -direction;
        if (GameMain.World != null && rangeMetres > 0 && float.IsFinite(rangeMetres) &&
            float.IsFinite(originMetres.X) && float.IsFinite(originMetres.Y) &&
            float.IsFinite(direction.X) && float.IsFinite(direction.Y))
        {
            Vector2 end = originMetres + direction * rangeMetres;
            Cast(null, originMetres, end);
            for (int i = 0; i < Submarine.Loaded.Count; i++)
                if (VehicleFrames.Reaches(i, originMetres, end)) Cast(Submarine.Loaded[i], originMetres, end);
        }
        pointMetres = point; surface = hit;
        return hit != null;
    }

    private void Cast(Submarine sub, Vector2 from, Vector2 to)
    {
        frame = sub;
        Vector2 offset = frame?.SimPosition ?? Vector2.Zero;
        queryStart = from - offset;
        AABB bounds = new(queryStart - new Vector2(.001f), queryStart + new Vector2(.001f));
        GameMain.World.QueryAABB(start, ref bounds);
        GameMain.World.RayCast(ray, from - offset, to - offset, Targets);
    }

    private bool Relevant(Fixture f)
    {
        if (f == null || f.IsSensor && (!projectileParts || f.UserData is not VehicleFixtureRole.Gun) ||
            !f.Body.Enabled || (f.CollisionCategories & Targets) == Category.None) return false;
        object owner = f.Body.UserData is PhysicsBody body ? body.UserData : f.Body.UserData;
        if (owner is Submarine || owner is Character or Limb && !hitCharacters || ReferenceEquals(owner, vehicle) || alsoIgnore != null && ReferenceEquals(owner, alsoIgnore)) return false;
        Submarine sub = owner switch
        {
            Item item => item.Submarine,
            Structure structure => structure.Submarine,
            Limb limb => limb.character?.Submarine,
            Character character => character.Submarine,
            _ => null
        };
        if (sub != frame || owner is Item it && (it.Removed || it.ParentInventory != null)) return false;
        if (owner is Limb l && l.character != null && VostokVehicleRiderComponent.TryGetSeat(l.character, out Item occupied, out _))
            return occupied != vehicle && VostokVehicleRiderComponent.Exposed(l.character);
        if (owner is Character c && VostokVehicleRiderComponent.TryGetSeat(c, out _, out _)) return false;
        return true;
    }

    private bool OnStart(Fixture f)
    {
        if (Relevant(f) && f.TestPoint(ref queryStart)) { closest = 0; hit = f; point = queryStart + (frame?.SimPosition ?? Vector2.Zero); }
        return true;
    }

    private float OnRay(Fixture f, Vector2 p, Vector2 normal, float fraction)
    {
        if (!Relevant(f) || fraction > closest || fraction == closest && hit != null) return -1;
        closest = fraction; hit = f; point = p + (frame?.SimPosition ?? Vector2.Zero); HitNormal = normal;
        return fraction;
    }
}
