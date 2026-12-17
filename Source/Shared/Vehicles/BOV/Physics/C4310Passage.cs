using System;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Animation;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Physics;

internal static class C4310Passage
{
    internal static bool IsTruck(Item vehicle) =>
        vehicle?.Prefab?.Identifier == "bovc4310" && VehicleGeometry.For(vehicle) is { Name: "c4310", SeatCount: 10 };

    internal static bool IsRear(VehicleGeometry geometry, int seat) =>
        seat is >= 2 and < 10 && geometry is { Name: "c4310", VehiclePrefab: "bovc4310", SeatCount: 10 } &&
        geometry.Seats[seat] is { Entry: VehicleEntryKind.Door, Role: VehicleSeatRole.Passenger };

    internal static bool Stationary(Item vehicle) =>
        vehicle is { Removed: false, Condition: > 0, Scale: > 0, body: { Enabled: true } body } &&
        body.LinearVelocity.LengthSquared() <= .04f && MathF.Abs(body.AngularVelocity) <= .12f &&
        MathF.Cos(body.Rotation) > .5f && vehicle.GetComponent<VostokVehicleComponent>() is { } truck &&
        truck.Steering.Aligned && MathF.Abs(truck.Steering.YawRate) <= .1f && truck.Modules.Health(VehicleModuleId.Hatch) > .1f;

    internal static bool Panel(Item vehicle, VehicleWorldClearance clearance)
    {
        C4310Leaf rear = C4310Leaf.At(C4310Leaf.Side(2, vehicle.body.Dir < 0));
        float units = 100f / VehicleGeometry.For(vehicle).NominalScale;
        return clearance.FitsPanel(VehicleAccessGeometry.World(vehicle, rear.Centre * units), vehicle.body.Rotation,
            rear.HalfSweep * (units * .01f * vehicle.Scale));
    }

    private static float Radius(Item vehicle, Character worker) =>
        ConvertUnits.ToDisplayUnits(worker.AnimController.collider[0].Width * .5f + worker.AnimController.collider[0].Radius + .12f) / vehicle.Scale;

    internal static bool Outside(Item vehicle, Character worker, Vector2 position)
    {
        float x = VehicleAccessGeometry.Local(vehicle, position).X, radius = Radius(vehicle, worker);
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        return x + radius <= geometry.FrontExtent || x - radius >= geometry.RearExtent;
    }

    // Ground queries hit the rigid bed. Tyres can rest higher on a packed
    // layer. Keep the dry tolerance and account only for measured cover on
    // the low side. A missing raycast, wall or step still fails separately.
    internal static bool GroundMatches(Vector2 ground, Vector2 up, float offset)
    {
        const float tolerance = 14f;
        if (MathF.Abs(offset) <= tolerance) return true;
        return offset < 0 && WeatherBridge.ReadBelly(ground + up * 2f, out var cover) &&
            -offset <= tolerance + ConvertUnits.ToDisplayUnits(cover.Depth);
    }

    private static bool Floor(Item vehicle, VehicleWorldClearance path, float x, float height, out Vector2 ground)
    {
        Vector2 centre = VehicleAccessGeometry.World(vehicle, new(x, VehicleClimbPlan.GroundLocal(vehicle)));
        Vector2 up = VehicleCrewPoses.Up(vehicle.body.Rotation);
        Vector2 span = up * (height * vehicle.Scale * .5f);
        bool hit = path.Floor(centre + span, centre - span, up, out float fraction);
        ground = centre + span * (1f - 2f * fraction);
        return hit && GroundMatches(ground, up, Vector2.Dot(ground - centre, up));
    }

    internal static bool RearPath(Item vehicle, Character worker, int seat, Vector2 start, VehicleWorldClearance path, bool sweep)
    {
        float height = VehicleClimbPlan.MeasureHeight(vehicle, worker);
        float end = VehicleAccessGeometry.HatchLocal(vehicle, (byte)seat).X + height * .1f;
        int n = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(end - start.X) * vehicle.Scale / 20f));
        if (sweep && !Panel(vehicle, path)) return false;
        for (int i = 0; i <= n; i++)
        {
            float x = MathHelper.Lerp(start.X, end, i / (float)n);
            if (!Floor(vehicle, path, x, height, out var support) ||
                MathF.Abs(VehicleAccessGeometry.Local(vehicle, support).Y - (start.Y - height)) * vehicle.Scale > 8f) return false;
        }
        return true;
    }

    internal static bool RearExit(Item vehicle, Character worker, byte seat, out Vector2 exit, float held)
    {
        exit = default;
        if (!IsRear(VehicleGeometry.For(vehicle), seat)) return false;
        var path = new VehicleWorldClearance(worker, vehicle, VehicleBoardingService.Skin);
        float x = VehicleGeometry.For(vehicle).RearExtent + Radius(vehicle, worker) + 4f / vehicle.Scale;
        float height = VehicleClimbPlan.MeasureHeight(vehicle, worker);
        if (!Floor(vehicle, path, x, height, out var floor)) return false;
        exit = floor + VehicleCrewPoses.Up(vehicle.body.Rotation) * (height * vehicle.Scale);
        Vector2 start = VehicleAccessGeometry.Local(vehicle, exit);
        if (!new VehicleWorldClearance(worker).Fits(exit, vehicle.body.Rotation, 0) ||
            !RearPath(vehicle, worker, seat, start, path, held != 1)) return false;
        var plan = new VehicleClimbPlan(vehicle, worker, start, seat, true);
        Span<Vector2> points = stackalloc Vector2[7];
        int samples = (int)MathF.Ceiling(plan.Duration(true) * 12f);
        Vector2 from = exit;
        for (int i = 1; i <= samples; i++)
        {
            float t = 1f - i / (float)samples;
            plan.Evaluate(vehicle, t, out Vector2 root, points, true, held);
            Vector2 to = VehicleAccessGeometry.World(vehicle, root);
            if (!path.CanMove(from, to, vehicle.body.Rotation, plan.ColliderIndex(t, true))) return false;
            from = to;
        }
        return true;
    }

    internal static bool SafeLanding(Item vehicle, Character worker, Vector2 position)
    {
        float height = VehicleClimbPlan.MeasureHeight(vehicle, worker);
        var path = new VehicleWorldClearance(worker, vehicle);
        float x = VehicleAccessGeometry.Local(vehicle, position).X;
        return Outside(vehicle, worker, position) && Floor(vehicle, path, x, height, out Vector2 floor) &&
            Vector2.DistanceSquared(floor + VehicleCrewPoses.Up(vehicle.body.Rotation) * (height * vehicle.Scale), position) <= 8f * 8f &&
            new VehicleWorldClearance(worker).Fits(position, vehicle.body.Rotation, 0);
    }

    internal static void Recover(Item vehicle, Character worker, int seat, Vector2 original)
    {
        if (vehicle?.body == null || !(vehicle.Scale > 0) || worker is not { Removed: false, AnimController.Collider: not null }) return;
        if (SafeLanding(vehicle, worker, worker.WorldPosition)) return;
        var path = new VehicleWorldClearance(worker, vehicle);
        var clearance = new VehicleWorldClearance(worker);
        float height = VehicleClimbPlan.MeasureHeight(vehicle, worker), radius = Radius(vehicle, worker);
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        for (int i = -1; i < 10; i++)
        {
            bool front = (seat < 2) == (i < 5);
            float x = i < 0 ? VehicleAccessGeometry.Local(vehicle, original).X : front
                ? geometry.FrontExtent - radius - (4f + i * 18f) / vehicle.Scale
                : geometry.RearExtent + radius + (4f + i * 18f) / vehicle.Scale;
            if (i < 0 && (MathF.Abs(x) > MathF.Max(-geometry.FrontExtent, geometry.RearExtent) + 180f / vehicle.Scale ||
                !Outside(vehicle, worker, original))) continue;
            if (!Floor(vehicle, path, x, height, out Vector2 floor)) continue;
            Vector2 position = floor + VehicleCrewPoses.Up(vehicle.body.Rotation) * (height * vehicle.Scale);
            if (!clearance.Fits(position, vehicle.body.Rotation, 0) || !path.HasLineOfSight(worker.WorldPosition, position)) continue;
            worker.TeleportTo(position);
            return;
        }
    }
}
