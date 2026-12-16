using Vostok.Vehicles.Core;
namespace Vostok.Vehicles.Physics;
internal static class VehicleCollisionPolicy
{
    internal static object Owner(object data) => data is Barotrauma.PhysicsBody body ? body.UserData : data;
    internal static bool IsWreck(Barotrauma.Item item) => item != null &&
        (item.GetComponent<VehicleWreckComponent>() != null || item.GetComponent<VostokVehicleComponent>() is { } vehicle &&
        (item.Condition <= 0 || vehicle.Tactical.CookoffStage >= 2 ||
        vehicle.Tactical.WreckAge >= VehicleGeometry.For(item).Tactical.WreckClearSeconds));
    internal static bool VehiclesCollide(Barotrauma.Item first, Barotrauma.Item second)
    {
        if (IsWreck(first) || IsWreck(second)) return false;
        var a = first?.GetComponent<VostokVehicleComponent>();
        var b = second?.GetComponent<VostokVehicleComponent>();
        return a == null || b == null || !SharePassage(a.VehicleTeam, b.VehicleTeam);
    }
    internal const float StationarySpeedSquared = .25f;
    internal static bool BlocksCrew(VehicleGeometry geometry) => !geometry.IsRotorcraft;
    internal static FarseerPhysics.Dynamics.Category HullMask(VehicleGeometry geometry, object role)
    {
        FarseerPhysics.Dynamics.Category mask = role is VehicleFixtureRole.Track
            ? Barotrauma.Physics.CollisionCharacter | VehicleFleet.VehicleCollisionCategory | Barotrauma.Physics.CollisionProjectile
            : VehicleFleet.VehicleCollisionMask;
        return BlocksCrew(geometry) ? mask : mask & ~Barotrauma.Physics.CollisionCharacter;
    }
    internal static FarseerPhysics.Dynamics.Category GunMask(VehicleGeometry geometry) => BlocksCrew(geometry)
        ? Barotrauma.Physics.CollisionCharacter | Barotrauma.Physics.CollisionProjectile : Barotrauma.Physics.CollisionProjectile;
    internal static bool SharePassage(Barotrauma.CharacterTeamType first, Barotrauma.CharacterTeamType second) =>
        first is Barotrauma.CharacterTeamType.Team1 or Barotrauma.CharacterTeamType.Team2 && first == second;
    internal static bool WreckContact(FarseerPhysics.Dynamics.Fixture sender, FarseerPhysics.Dynamics.Fixture other,
        FarseerPhysics.Dynamics.Contacts.Contact contact) =>
        Owner(other?.Body?.UserData) is not (Barotrauma.Character or Barotrauma.Limb or Barotrauma.Item);
    internal static short OwnedGroup(int slot) => (uint)slot < short.MaxValue ? (short)(-1 - slot) : (short)0;
    internal static bool GunEnabled(VostokVehicleComponent vehicle) =>
        vehicle != null && vehicle.Item.Condition > 0 && vehicle.Tactical.CookoffStage < 2 &&
        vehicle.Tactical.GunAligned && !vehicle.TurretDetached && !vehicle.Interaction.HasTraversal;
}
