using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class FarseerContactFrame
{
    internal static void Applied(Contact contact, Body owner, out Vector2 normal, out FixedArray2<Vector2> points, out Vector2 center)
    {
        ref Sweep first = ref contact.FixtureA.Body._sweep;
        ref Sweep second = ref contact.FixtureB.Body._sweep;
        first.GetTransform(out Transform a, 0f);
        second.GetTransform(out Transform b, 0f);
        ContactSolver.WorldManifold.Initialize(ref contact.Manifold, ref a, contact.FixtureA.Shape.Radius,
            ref b, contact.FixtureB.Shape.Radius, out normal, out points);
        center = contact.FixtureA.Body == owner ? first.C0 : second.C0;
    }
}
