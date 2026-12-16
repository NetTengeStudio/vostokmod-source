using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using FarseerPhysics.Common;
using Microsoft.Xna.Framework;
#if CLIENT
using Microsoft.Xna.Framework.Graphics;
#endif

namespace Vostok.Vehicles;

public sealed class VostokVehicleTurretWreckComponent : VehicleWreckComponent
{
    private readonly bool facingLeft;
    private bool configured;
    private float boundScale;
    private float boundYaw, boundElevation;
    private float yaw, elevation;
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float ModelYaw { get => yaw; set { if (float.IsFinite(value)) yaw = MathHelper.WrapAngle(value); } }
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float GunElevation { get => elevation; set { if (float.IsFinite(value)) elevation = System.Math.Clamp(value, -PitchLimit, PitchLimit); } }
    internal override float PoseYaw { get => ModelYaw; set => ModelYaw = value; }
    internal override float PosePitch { get => GunElevation; set => GunElevation = value; }
    public VostokVehicleTurretWreckComponent(Item item, ContentXElement element) : base(item, element)
    {
        name = "VehicleTurretWreckComponent";
        facingLeft = element.GetAttributeBool("facingleft", false);
        if (facingLeft && System.MathF.Abs(ModelYaw) < .0001f) ModelYaw = System.MathF.PI;
    }
    internal override void ConfigureCollision()
    {
        if (item.body == null || configured && System.MathF.Abs(item.Scale - boundScale) < .000001f &&
            System.MathF.Abs(ModelYaw - boundYaw) < .01f && System.MathF.Abs(GunElevation - boundElevation) < .01f) return;
        configured = true; boundScale = item.Scale; boundYaw = ModelYaw; boundElevation = GunElevation;
        item.body.Dir = facingLeft ? -1 : 1;
        var body = item.body.FarseerBody;
        Vector2 velocity = body.LinearVelocity;
        float angularVelocity = body.AngularVelocity;
        body.OnCollision -= VehicleCollisionPolicy.WreckContact;
        body.OnCollision += VehicleCollisionPolicy.WreckContact;
        float scale = ConvertUnits.ToSimUnits(item.Scale), direction = System.MathF.Cos(ModelYaw);
        if (System.MathF.Abs(direction) < .12f) direction = direction < 0 ? -.12f : .12f;
        VehicleGeometry geometry = VehicleGeometry.For(item);
        VehicleGunGeometry gun = geometry.Gun;
        Vector2 wreckCenter = geometry.WreckCenter;
        float detachedMass = body.Mass, detachedInertia = body.Inertia;
        Vector2 detachedCenter = body.LocalCenter;
        if (VehicleProjectileCatalog.TryGetVehicle(geometry.VehiclePrefab, out VehicleBodyDefinition definition))
        {
            if (VehicleMassProperties.Turret(in definition, scale, out float mass, out Vector2 center, out float inertia))
            {
                float centroidal = inertia - mass * center.LengthSquared();
                detachedMass = mass;
                detachedCenter = new Vector2((center.X - wreckCenter.X * scale) * direction,
                    center.Y - wreckCenter.Y * scale);
                detachedInertia = centroidal + mass * detachedCenter.LengthSquared();
            }
            while (body.FixtureList.Count > 0) body.Remove(body.FixtureList[0]);
            for (int i = 0; i < definition.WreckFixtures.Length; i++)
            {
                ref readonly VehicleBodyFixtureSpec shape = ref definition.WreckFixtures[i];
                if (shape.Role != VehicleFixtureRole.Turret || shape.VerticesDisplay == null) continue;
                Vertices vertices = new(shape.VerticesDisplay.Length);
                for (int v = 0; v < shape.VerticesDisplay.Length; v++)
                {
                    Vector2 point = shape.VerticesDisplay[direction < 0 ? shape.VerticesDisplay.Length - 1 - v : v];
                    vertices.Add(new Vector2((point.X - wreckCenter.X) * direction, point.Y - wreckCenter.Y) * scale);
                }
                body.CreatePolygon(vertices, 0, Barotrauma.Physics.CollisionItem, Barotrauma.Physics.DefaultItemCollidesWith);
            }
        }
        float barrelStart = (gun.TrunnionX - wreckCenter.X) * direction * scale;
        float barrelEnd = barrelStart - System.MathF.Cos(GunElevation) * gun.MuzzleDistance * direction * scale;
        float halfHeight = gun.CollisionThickness * scale * .5f;
        float y = (gun.TrunnionHeight - wreckCenter.Y) * scale;
        Vector2 start = new(barrelStart, y), end = new(barrelEnd, y + System.MathF.Sin(GunElevation) * gun.MuzzleDistance * scale);
        Vector2 span = end - start;
        if (span.LengthSquared() > .000001f && halfHeight > 0)
        {
            Vector2 axis = Vector2.Normalize(span), side = new(-axis.Y, axis.X);
            body.CreatePolygon(new Vertices(4) { start - side * halfHeight, end - side * halfHeight,
                end + side * halfHeight, start + side * halfHeight }, 0,
                Barotrauma.Physics.CollisionItem, Barotrauma.Physics.DefaultItemCollidesWith);
        }
        for (int i = 0; i < body.FixtureList.Count; i++)
        { body.FixtureList[i].Friction = .85f; body.FixtureList[i].Restitution = .06f; }
        body.Mass = detachedMass;
        body.LocalCenter = detachedCenter;
        body.Inertia = detachedInertia;
        body.LinearVelocity = velocity;
        body.AngularVelocity = angularVelocity;
        item.body.FarseerBody.GravityScale = 1;
        item.body.CollisionCategories = Barotrauma.Physics.CollisionItem;
        item.body.CollidesWith = Barotrauma.Physics.DefaultItemCollidesWith;
    }
#if CLIENT
    protected override void DrawFallback(SpriteBatch spriteBatch, float itemDepth, Color? overrideColor)
        => TrackedVisualAssets.DrawDetachedTurret(spriteBatch, item, itemDepth, overrideColor ?? new Color(85, 79, 64));
#endif
}
