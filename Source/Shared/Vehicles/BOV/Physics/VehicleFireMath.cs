using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal readonly struct VehicleTrajectoryReport
{
    internal readonly Vector2 Impact;
    internal readonly float FlightSeconds, ApexAboveMuzzleMetres, ImpactAngleRadians, ImpactSpeed;
    internal readonly bool Landed;

    internal VehicleTrajectoryReport(Vector2 impact, float flightSeconds, float apex, float impactAngle, float impactSpeed, bool landed)
    { Impact = impact; FlightSeconds = flightSeconds; ApexAboveMuzzleMetres = apex; ImpactAngleRadians = impactAngle; ImpactSpeed = impactSpeed; Landed = landed; }
}

internal readonly struct VehicleDispersionReport
{
    internal readonly float RangeSigma;
    internal readonly float FromElevation, FromVelocity, FromWind;
    internal VehicleDispersionReport(float rangeSigma, float fromElevation, float fromVelocity, float fromWind)
    { RangeSigma = rangeSigma; FromElevation = fromElevation; FromVelocity = fromVelocity; FromWind = fromWind; }

    internal float ProbableRange => RangeSigma * .6745f;
    internal float CircularErrorProbable => RangeSigma * 1.1774f;
}

internal static class VehicleFireMath
{
    internal const float ElevationScatterShare = .2f;
    internal const float WindUncertainty = 2.5f;
    private const float MaximumFlightSeconds = VehicleBallistics.MaximumFlightSeconds;

    internal static VehicleTrajectoryReport Trace(in VehicleProjectileSpec spec, Vector2 muzzle, Vector2 direction, Vector2 inheritedVelocity,
        in VehicleAir air, float targetHeight)
    {
        if (direction.LengthSquared() < .0001f) return default;
        direction.Normalize();
        Vector2 position = muzzle, velocity = inheritedVelocity + direction * spec.MuzzleVelocityMetersPerSecond;
        float time = 0, apex = 0;
        float limit = MathF.Min(spec.LifetimeSeconds, MaximumFlightSeconds);
        bool rising = velocity.Y > 0;
        while (time < limit)
        {
            Vector2 before = position;
            VehicleBallistics.IntegrateFixed(ref position, ref velocity, in spec, in air, VehicleBallistics.FixedStepSeconds, out _, out _);
            time += VehicleBallistics.FixedStepSeconds;
            apex = MathF.Max(apex, position.Y - muzzle.Y);
            if (velocity.Y < 0) rising = false;
            if (!rising && before.Y >= targetHeight && position.Y < targetHeight)
            {
                float t = (before.Y - targetHeight) / MathF.Max(1e-6f, before.Y - position.Y);
                Vector2 landing = Vector2.Lerp(before, position, t);
                float angle = MathF.Atan2(-velocity.Y, MathF.Abs(velocity.X));
                return new VehicleTrajectoryReport(landing, time - VehicleBallistics.FixedStepSeconds * (1 - t), apex, angle, velocity.Length(), true);
            }
        }
        return new VehicleTrajectoryReport(position, time, apex, MathF.Atan2(-velocity.Y, MathF.Abs(velocity.X)), velocity.Length(), false);
    }

    internal static int Arc(in VehicleProjectileSpec spec, Vector2 muzzle, Vector2 direction, Vector2 inheritedVelocity,
        in VehicleAir air, float targetHeight, Span<Vector2> points)
    {
        if (points.Length < 2 || direction.LengthSquared() < .0001f) return 0;
        direction.Normalize();
        Vector2 position = muzzle, velocity = inheritedVelocity + direction * spec.MuzzleVelocityMetersPerSecond;
        float limit = MathF.Min(spec.LifetimeSeconds, MaximumFlightSeconds);
        float interval = MathF.Max(VehicleBallistics.FixedStepSeconds, limit / ((points.Length - 1) * 6f));
        int count = 0, stepsPerSample = Math.Max(1, (int)MathF.Round(interval / VehicleBallistics.FixedStepSeconds));
        points[count++] = position;
        bool rising = velocity.Y > 0;
        for (int step = 1; step * VehicleBallistics.FixedStepSeconds < limit && count < points.Length; step++)
        {
            Vector2 before = position;
            VehicleBallistics.IntegrateFixed(ref position, ref velocity, in spec, in air, VehicleBallistics.FixedStepSeconds, out _, out _);
            if (velocity.Y < 0) rising = false;
            if (!rising && before.Y >= targetHeight && position.Y < targetHeight)
            {
                float t = (before.Y - targetHeight) / MathF.Max(1e-6f, before.Y - position.Y);
                points[count++] = Vector2.Lerp(before, position, t);
                return count;
            }
            if (step % stepsPerSample == 0) points[count++] = position;
        }
        return count;
    }

    internal static VehicleDispersionReport Dispersion(in VehicleProjectileSpec spec, Vector2 muzzle, Vector2 direction, Vector2 inheritedVelocity,
        in VehicleAir air, float targetHeight, float elevationShare = 1f)
    {
        VehicleTrajectoryReport baseline = Trace(in spec, muzzle, direction, inheritedVelocity, in air, targetHeight);
        if (!baseline.Landed) return default;
        float sigmaAngle = spec.DispersionRadians * elevationShare;
        Vector2 tilted = Rotate(direction, sigmaAngle);
        float angular = MathF.Abs(Trace(in spec, muzzle, tilted, inheritedVelocity, in air, targetHeight).Impact.X - baseline.Impact.X);
        VehicleProjectileSpec fast = spec.WithVelocityFactor(1 + spec.VelocitySigma);
        float velocity = MathF.Abs(Trace(in fast, muzzle, direction, inheritedVelocity, in air, targetHeight).Impact.X - baseline.Impact.X);
        VehicleAir gusted = air.WithWind(air.Wind + new Vector2(Core.VehicleWorldScale.FlightSpeed(WindUncertainty), 0));
        float windError = MathF.Abs(Trace(in spec, muzzle, direction, inheritedVelocity, in gusted, targetHeight).Impact.X - baseline.Impact.X);
        float sigma = MathF.Sqrt(angular * angular + velocity * velocity + windError * windError);
        return new VehicleDispersionReport(sigma, angular, velocity, windError);
    }

    private static Vector2 Rotate(Vector2 v, float angle)
    {
        float c = MathF.Cos(angle), s = MathF.Sin(angle);
        return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }
}
