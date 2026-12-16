using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal interface IVehicleTrajectoryProbe
{
    VehicleAir Medium(Vector2 position, in VehicleAir air);
    bool Sweep(Vector2 from, Vector2 to, out Vector2 point);
}

internal readonly struct VehicleTrajectoryResult
{
    internal readonly int Count;
    internal readonly bool Impact;
    internal readonly float Age;

    internal VehicleTrajectoryResult(int count, bool impact, float age)
    { Count = count; Impact = impact; Age = age; }
}

internal static class VehicleRocketPrediction
{
    private readonly struct FreeFlight : IVehicleTrajectoryProbe
    {
        public VehicleAir Medium(Vector2 position, in VehicleAir air) => air;
        public bool Sweep(Vector2 from, Vector2 to, out Vector2 point) { point = default; return false; }
    }

    internal static int Path(in VehicleProjectileSpec shell, in VehicleMissileSpec motor, Vector2 position, Vector2 velocity, in VehicleAir air,
        float seconds, Span<Vector2> points)
    {
        var probe = new FreeFlight();
        return Trace(in shell, in motor, position, velocity, in air, seconds, points, ref probe).Count;
    }

    internal static VehicleTrajectoryResult Trace<TProbe>(in VehicleProjectileSpec shell, in VehicleMissileSpec motor, Vector2 position,
        Vector2 velocity, in VehicleAir air, float seconds, Span<Vector2> points, ref TProbe probe) where TProbe : struct, IVehicleTrajectoryProbe
    {
        if (points.Length == 0 || !(seconds > 0f) || !float.IsFinite(seconds) || seconds > VehicleBallistics.MaximumFlightSeconds ||
            !Finite(position) || !Finite(velocity) || !air.IsValid || motor.Guided ||
            !(shell.LifetimeSeconds > 0f) || !float.IsFinite(shell.LifetimeSeconds) || shell.LifetimeSeconds > VehicleBallistics.MaximumFlightSeconds ||
            !(shell.MaximumRangeMetres > 0f) || !(shell.MassKg > 0f) || !(shell.BallisticCoefficient > 0f)) return default;
        const float dt = VehicleBallistics.FixedStepSeconds;
        float horizon = MathF.Min(seconds, shell.LifetimeSeconds), travelled = 0f, age = 0f;
        int steps = (int)MathF.Ceiling(horizon / dt);
        int every = Math.Max(1, (steps + Math.Max(1, points.Length - 1) - 1) / Math.Max(1, points.Length - 1));
        int count = 1;
        points[0] = position;
        for (int i = 0; i < steps; i++)
        {
            age += dt;
            if (age >= shell.LifetimeSeconds || age > horizon) break;
            VehicleAir medium = probe.Medium(position, in air);
            if (!medium.IsValid) return default;
            VehicleMissileMath.Propel(ref velocity, age, in motor, Vector2.UnitX, dt);
            Vector2 from = position;
            VehicleBallistics.IntegrateFixed(ref position, ref velocity, in shell, in medium, dt, out _, out _);
            if (!Finite(position) || !Finite(velocity)) return default;
            float distance = Vector2.Distance(from, position);
            travelled += distance;
            if (!float.IsFinite(travelled)) return default;
            if (travelled >= shell.MaximumRangeMetres) break;
            if (probe.Sweep(from, position, out Vector2 impact))
            {
                if (!Finite(impact)) return default;
                float share = distance > 0f ? Math.Clamp(Vector2.Distance(from, impact) / distance, 0f, 1f) : 0f;
                return Finish(points, count, impact, true, age - dt + dt * share);
            }
            if ((i + 1) % every == 0 && count < points.Length) points[count++] = position;
        }
        return Finish(points, count, position, false, MathF.Min(age, horizon));
    }

    private static VehicleTrajectoryResult Finish(Span<Vector2> points, int count, Vector2 end, bool impact, float age)
    {
        if (points[count - 1] != end)
        {
            if (count < points.Length) points[count++] = end;
            else points[count - 1] = end;
        }
        return new VehicleTrajectoryResult(count, impact, age);
    }

    private static bool Finite(Vector2 value) => float.IsFinite(value.X) && float.IsFinite(value.Y);
}
