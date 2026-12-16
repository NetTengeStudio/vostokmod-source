using FarseerPhysics.Dynamics;

namespace Vostok.Vehicles.Physics;

internal static class VehicleFixtureFilter
{
    internal static void SetCategories(Fixture fixture, Category categories)
    {
        if (fixture.Body != null && fixture.CollisionCategories != categories) fixture.CollisionCategories = categories;
    }
}
