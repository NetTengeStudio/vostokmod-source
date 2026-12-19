using System;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Animation;
using Vostok.Vehicles.Core;
using Vostok.Weather;

namespace Vostok.Vehicles.Physics;

internal static class C4310Passage
{
    internal static bool IsTruck(Item vehicle) =>
        vehicle?.Prefab?.Identifier == "bovc4310" && VehicleGeometry.For(vehicle) is { Name: "c4310", SeatCount: 10 };
    internal static bool IsRear(VehicleGeometry geometry, int seat) =>
        seat is >= 2 and < 10 && geometry is { Name: "c4310", VehiclePrefab: "bovc4310", SeatCount: 10 };

    internal static bool Stopped(Item vehicle) =>
        vehicle is { Removed: false, Condition: > 0, Scale: > 0, body: { Enabled: true } body } &&
        body.LinearVelocity.LengthSquared() <= .04f && MathF.Abs(body.AngularVelocity) <= .12f &&
        vehicle.GetComponent<VostokVehicleComponent>() is { } truck && MathF.Abs(truck.Steering.YawRate) <= .1f;
    internal static bool Stationary(Item vehicle) => Stopped(vehicle) &&
        MathF.Abs(MathHelper.WrapAngle(vehicle.body.Rotation)) < MathF.PI * .25f &&
        float.IsFinite(VehicleClimbPlan.Yaw(vehicle));

    // Approach the accessible end of the silhouette, never drive a native walking
    // collider towards a target buried in the wheels. The guided gait takes over there.
    internal static VehicleEntryVerdict Reach(Item vehicle, Vector2 start, int seat, out float targetX)
    {
        VehicleGeometry g = VehicleGeometry.For(vehicle);
        float sign = seat < 2 ? -1 : 1;
        float edge = seat < 2 ? g.FrontExtent : g.RearExtent;
        targetX = edge + sign * 72f / vehicle.Scale;
        float distance = (start.X - edge) * sign * vehicle.Scale;
        float doorX = g.Seats[seat].Hatch.X + C4310Transit.DoorOffset(seat, VehicleClimbPlan.Yaw(vehicle));
        if (!float.IsFinite(distance + start.Y + doorX) || distance > vehicle.InteractDistance ||
            distance < -310 && MathF.Abs(start.X - doorX) * vehicle.Scale > 185 ||
            MathF.Abs(start.Y - g.Seats[seat].Hatch.Y) * vehicle.Scale > 275) return VehicleEntryVerdict.TooFar;
        return distance > 110 ? VehicleEntryVerdict.Approach : VehicleEntryVerdict.InReach;
    }

    private static float Radius(Item vehicle, Character worker) =>
        ConvertUnits.ToDisplayUnits(worker.AnimController.collider[0].Width * .5f + worker.AnimController.collider[0].Radius + .12f) / vehicle.Scale;
    internal static bool Outside(Item vehicle, Character worker, Vector2 position)
    {
        float x = VehicleAccessGeometry.Local(vehicle, position).X, radius = Radius(vehicle, worker);
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        return x + radius <= geometry.FrontExtent || x - radius >= geometry.RearExtent;
    }

    internal static bool Panel(Item vehicle, int seat, VehicleWorldClearance clearance)
    {
        var door = C4310Leaf.At(C4310Leaf.Side(seat, vehicle.body.Dir < 0));
        Vector2 centre = door.Centre * C4310CabMotion.Units;
        centre.X += C4310Transit.DoorOffset(seat, VehicleClimbPlan.Yaw(vehicle));
        return clearance.FitsPanel(VehicleAccessGeometry.World(vehicle, centre),
            vehicle.body.Rotation, door.HalfSweep * (2 * vehicle.Scale));
    }

    // Sample the structural bed first. Footing reports vertical metres of snow,
    // including the part the boot sinks through. Its top is not the load-bearing plane.
    private static bool Floor(Item truck, VehicleWorldClearance path, float x, out float y)
    {
        float nominal = VehicleClimbPlan.GroundLocal(truck);
        Vector2 centre = VehicleAccessGeometry.World(truck, new(x, nominal));
        Vector2 up = VehicleCrewPoses.Up(truck.body.Rotation);
        y = 0;
        if (!path.Floor(centre + up * 105, centre - up * 190, up, out float f)) return false;
        float bed = 105 - 295 * f;
        Vector2 ground = centre + up * bed;
        var snow = WeatherService.Footing(ground + Vector2.UnitY * 2f);
        float depth = MathF.Max(0, snow.Depth - snow.Sinkage);
        float offset = bed + depth * WeatherService.UnitsPerMetre * up.Y;
        y = nominal + offset / truck.Scale;
        return float.IsFinite(y) && offset is >= -115 and <= 125;
    }

    internal static bool Capture(Item truck, Character actor, int seat, Vector2 start, float held,
        VehicleWorldClearance path, out Vector2 root, out Vector2 profile)
    {
        root = start;
        profile = default;
        if (!Stationary(truck) || !float.IsFinite(start.X + start.Y) || held < 1 && !Panel(truck, seat, path)) return false;
        float h = VehicleClimbPlan.MeasureHeight(truck, actor);
        float shift = C4310Transit.DoorOffset(seat, VehicleClimbPlan.Yaw(truck));
        float stance = C4310Transit.Stance(seat) + shift, step = C4310Transit.Step(seat) + shift;
        if (!Floor(truck, path, start.X, out float first) || !Floor(truck, path, stance, out float mid) ||
            !Floor(truck, path, step, out float end)) return false;
        root.Y = first + h;
        if (MathF.Abs(start.Y - root.Y) * truck.Scale > 95) return false;
        profile = new(mid, end);
        float prev = first;
        for (int leg = 0; leg < 2; leg++)
        {
            float a = leg == 0 ? start.X : stance, b = leg == 0 ? stance : step;
            float baseY = leg == 0 ? first : mid, next = leg == 0 ? mid : end;
            int samples = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(b - a) * truck.Scale / 22));
            for (int i = 1; i <= samples; i++)
            {
                float t = i / (float)samples;
                if (!Floor(truck, path, MathHelper.Lerp(a, b, t), out float support) ||
                    MathF.Abs(support - prev) * truck.Scale > 34 ||
                    MathF.Abs(support - MathHelper.Lerp(baseY, next, t)) * truck.Scale > 30) return false;
                prev = support;
            }
        }
        return true;
    }

    internal static bool Supported(Item truck, VehicleWorldClearance path, int seat, Vector2 start, float h, Vector2 profile)
    {
        float shift = C4310Transit.DoorOffset(seat, VehicleClimbPlan.Yaw(truck));
        return Floor(truck, path, start.X, out float a) && MathF.Abs(a - start.Y + h) * truck.Scale <= 26 &&
            Floor(truck, path, C4310Transit.Stance(seat) + shift, out float b) && MathF.Abs(b - profile.X) * truck.Scale <= 28 &&
            Floor(truck, path, C4310Transit.Step(seat) + shift, out float c) && MathF.Abs(c - profile.Y) * truck.Scale <= 28;
    }

    internal static bool Exit(Item truck, Character actor, byte seat, out Vector2 exit, float held)
    {
        exit = default;
        var path = new VehicleWorldClearance(actor, truck, VehicleBoardingService.Skin);
        var clearance = new VehicleWorldClearance(actor);
        var g = VehicleGeometry.For(truck);
        float edge = seat < 2 ? g.FrontExtent : g.RearExtent;
        float radius = Radius(truck, actor), height = VehicleClimbPlan.MeasureHeight(truck, actor);
        Span<Vector2> points = stackalloc Vector2[7];
        for (int i = 0; i < 6; i++)
        {
            float x = edge + (seat < 2 ? -1 : 1) * (radius + (6 + i * 18) / truck.Scale);
            var candidate = new Vector2(x, VehicleClimbPlan.GroundLocal(truck) + height);
            if (!Capture(truck, actor, seat, candidate, held, path, out Vector2 start, out Vector2 profile)) continue;
            Vector2 target = VehicleAccessGeometry.World(truck, start);
            if (!clearance.Fits(target, truck.body.Rotation, 0) || !clearance.Fits(target, 0, 0)) continue;
            var plan = new VehicleClimbPlan(truck, actor, start, seat, true, height, null, profile);
            int samples = (int)MathF.Ceiling(plan.Duration(true) * 10);
            plan.Evaluate(truck, 0f, out Vector2 seated, points, true, held);
            Vector2 from = VehicleAccessGeometry.World(truck, seated);
            bool clear = true;
            for (int j = 1; j <= samples; j++)
            {
                float t = j / (float)samples;
                plan.Evaluate(truck, t, out Vector2 root, points, true, held);
                Vector2 to = VehicleAccessGeometry.World(truck, root);
                if (!path.CanMove(from, to, truck.body.Rotation, plan.ColliderIndex(t, true))) { clear = false; break; }
                from = to;
            }
            if (clear) { exit = target; return true; }
        }
        return false;
    }

    internal static bool SafeLanding(Item vehicle, Character worker, Vector2 position)
    {
        float height = VehicleClimbPlan.MeasureHeight(vehicle, worker);
        var path = new VehicleWorldClearance(worker, vehicle);
        Vector2 local = VehicleAccessGeometry.Local(vehicle, position);
        return Outside(vehicle, worker, position) && Floor(vehicle, path, local.X, out float floor) &&
            MathF.Abs(local.Y - height - floor) * vehicle.Scale <= 12 && new VehicleWorldClearance(worker).Fits(position, 0, 0);
    }

    // Recovery only. Normal exits commit the final pose at the sampled landing.
    // Probe vertically even for a wreck resting on its roof.
    internal static bool Recover(Item vehicle, Character worker, int seat, Vector2 original)
    {
        if (vehicle?.body == null || !(vehicle.Scale > 0) || worker is not { Removed: false, AnimController.Collider: not null }) return false;
        if (Stationary(vehicle) && SafeLanding(vehicle, worker, worker.WorldPosition))
        {
            VostokVehicleRiderComponent.DetachForTraversal(worker, vehicle);
            return true;
        }
        var path = new VehicleWorldClearance(worker, vehicle);
        var clearance = new VehicleWorldClearance(worker);
        float h = VehicleClimbPlan.MeasureHeight(vehicle, worker) * vehicle.Scale;
        float radius = Radius(vehicle, worker) * vehicle.Scale;
        var g = VehicleGeometry.For(vehicle);
        float extent = (MathF.Max(-g.FrontExtent, g.RearExtent) * MathF.Abs(MathF.Cos(vehicle.body.Rotation)) +
            g.HullHeight * MathF.Abs(MathF.Sin(vehicle.body.Rotation))) * vehicle.Scale + radius + 8;
        for (int i = -1; i < 22; i++)
        {
            float dir = ((i & 1) == 0) == (seat < 2) ? -1 : 1;
            float x = i < 0 ? original.X : vehicle.WorldPosition.X + dir * vehicle.body.Dir * (extent + 24 * (i / 2));
            if (i < 0 && (MathF.Abs(x - vehicle.WorldPosition.X) < extent || MathF.Abs(x - vehicle.WorldPosition.X) > extent + 160)) continue;
            Vector2 top = new(x, vehicle.WorldPosition.Y + 170), bottom = top - Vector2.UnitY * 640;
            if (!path.Floor(top, bottom, Vector2.UnitY, out float fraction)) continue;
            Vector2 ground = Vector2.Lerp(top, bottom, fraction);
            var snow = WeatherService.Footing(ground + Vector2.UnitY * 2);
            Vector2 position = ground + Vector2.UnitY * (h + 3 + WeatherService.UnitsPerMetre * MathF.Max(0, snow.Depth - snow.Sinkage));
            if (!clearance.Fits(position, 0, 0) || !path.HasLineOfSight(worker.WorldPosition, position)) continue;
            // Release kinematic ownership before restoring the world velocity.
            VostokVehicleRiderComponent.DetachForTraversal(worker, vehicle);
            worker.TeleportTo(position);
            worker.DisableImpactDamageTimer = MathF.Max(worker.DisableImpactDamageTimer, .65f);
            var velocity = -(worker.Submarine?.Velocity ?? Vector2.Zero);
            worker.AnimController.Collider.LinearVelocity = velocity;
            foreach (var limb in worker.AnimController.Limbs)
                if (limb is { Removed: false, IsSevered: false, body: { } body }) body.LinearVelocity = velocity;
            return true;
        }
        return false;
    }
}
