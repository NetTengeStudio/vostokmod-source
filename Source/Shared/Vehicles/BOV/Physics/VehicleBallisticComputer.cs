using System;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal readonly struct VehicleFireSolution
{
    internal readonly float Elevation, FlightSeconds, MissMetres;
    internal VehicleFireSolution(float elevation, float flightSeconds, float missMetres)
    { Elevation = elevation; FlightSeconds = flightSeconds; MissMetres = missMetres; }
}

internal enum VehicleTrajectory : byte { Direct, Low, High }

internal readonly struct VehicleBulletTrajectory
{
    internal readonly float Speed, Drag, Mach, Range;
    internal VehicleBulletTrajectory(float velocity, float drag, float range, float powderFactor)
    { Speed = VehicleWorldScale.FlightSpeed(velocity) * powderFactor; Drag = VehicleWorldScale.FlightDragPerMetre(drag);
      Mach = ProjectileAerodynamics.ReferenceMach(velocity); Range = VehicleWorldScale.FlightDistance(range); }
}

internal static class VehicleBallisticComputer
{
    private const float Tolerance = .02f, AngularProbe = .001f;
    private const int BracketIntervals = 32, Refinements = 28;

    private readonly struct Round
    {
        internal readonly VehicleProjectileSpec Shell;
        internal readonly bool Bullet;
        internal readonly float Speed, Lifetime, Range, Step, Drag, Mach;
        internal Round(in VehicleProjectileSpec shell)
        { Shell = shell; Bullet = false; Speed = shell.MuzzleVelocityMetersPerSecond; Lifetime = shell.LifetimeSeconds; Range = shell.MaximumRangeMetres; Step = VehicleBallistics.FixedStepSeconds; Drag = Mach = 0f; }
        internal Round(in VehicleBulletTrajectory bullet)
        { Shell = default; Bullet = true; Speed = bullet.Speed; Lifetime = 8f; Range = bullet.Range; Step = VehicleBulletBallistics.MaximumStep; Drag = bullet.Drag; Mach = bullet.Mach; }
        internal void Advance(ref Vector2 position, ref Vector2 velocity, in VehicleAir air)
        {
            if (!Bullet) VehicleBallistics.IntegrateFixed(ref position, ref velocity, in Shell, in air, Step, out _, out _);
            else VehicleBulletBallistics.Step(ref position, ref velocity, Drag, Mach, Step, in air);
        }
    }

    internal static Vector2 Predict(in VehicleProjectileSpec spec, Vector2 muzzle, Vector2 inheritedVelocity, Vector2 barrelDirection, in VehicleAir air, float seconds)
    {
        if (!float.IsFinite(seconds) || seconds < 0f || seconds > VehicleBallistics.MaximumFlightSeconds || !Finite(muzzle) || !Finite(inheritedVelocity) || !Finite(barrelDirection)) return muzzle;
        Round round = new(in spec);
        Vector2 position = muzzle, velocity = inheritedVelocity + barrelDirection * round.Speed;
        int steps = (int)MathF.Floor(seconds / round.Step);
        for (int i = 0; i < steps; i++) round.Advance(ref position, ref velocity, in air);
        float remainder = seconds - steps * round.Step;
        if (remainder > 0f) { Vector2 start = position; round.Advance(ref position, ref velocity, in air); position = Vector2.Lerp(start, position, remainder / round.Step); }
        return position;
    }

    internal static bool Solve(in VehicleProjectileSpec spec, Vector2 mountMetres, float muzzleLengthMetres, Vector2 inheritedVelocity,
        Vector2 measuredTargetMetres, Vector2 measuredTargetVelocity, float chassisAngle, float facing, in VehicleAir air,
        out VehicleFireSolution solution, VehicleGunGeometry gun, VehicleTrajectory trajectory = VehicleTrajectory.Direct, float angularVelocity = 0f)
    {
        Round round = new(in spec);
        return SolveRound(in round, mountMetres, muzzleLengthMetres, 0f, inheritedVelocity, measuredTargetMetres, measuredTargetVelocity,
            chassisAngle, facing, angularVelocity, in air, gun, trajectory, out solution);
    }

    internal static bool SolveBullet(in VehicleBulletTrajectory bullet, Vector2 mountMetres, float muzzleLengthMetres, float muzzleDropMetres,
        Vector2 inheritedVelocity, Vector2 target, Vector2 targetVelocity, float chassisAngle, float facing, float angularVelocity,
        in VehicleAir air, VehicleGunGeometry gun, out VehicleFireSolution solution)
    {
        Round round = new(in bullet);
        return SolveRound(in round, mountMetres, muzzleLengthMetres, muzzleDropMetres, inheritedVelocity, target, targetVelocity,
            chassisAngle, facing, angularVelocity, in air, gun, VehicleTrajectory.Direct, out solution);
    }

    private readonly struct Problem
    {
        internal readonly Vector2 Mount, Inherited, Target, TargetVelocity;
        internal readonly float Length, Drop, Chassis, Facing, AzimuthCosine, AngularVelocity;
        internal readonly VehicleGunGeometry Gun;
        internal Problem(Vector2 mount, float length, float drop, Vector2 inherited, Vector2 target, Vector2 targetVelocity, float chassis, float facing, float angularVelocity, VehicleGunGeometry gun)
        { Mount = mount; Length = length; Drop = drop; Inherited = inherited; Target = target; TargetVelocity = targetVelocity; Chassis = chassis; Facing = facing < 0f ? -1f : 1f; AzimuthCosine = facing; AngularVelocity = angularVelocity; Gun = gun; }
    }

    private static bool SolveRound(in Round round, Vector2 mount, float length, float drop, Vector2 inherited, Vector2 target, Vector2 targetVelocity,
        float chassis, float facing, float angularVelocity, in VehicleAir air, VehicleGunGeometry gun, VehicleTrajectory trajectory, out VehicleFireSolution solution)
    {
        solution = default;
        if (gun == null || !Finite(mount) || !Finite(inherited) || !Finite(target) || !Finite(targetVelocity) || !air.IsValid || !float.IsFinite(chassis) ||
            !float.IsFinite(facing) || !float.IsFinite(angularVelocity) || !float.IsFinite(length) || length < 0f || !float.IsFinite(drop) ||
            !float.IsFinite(round.Speed) || round.Speed <= 0f || !float.IsFinite(round.Lifetime) || round.Lifetime < round.Step || round.Lifetime > VehicleBallistics.MaximumFlightSeconds ||
            !(round.Range > 0f) || Vector2.DistanceSquared(mount, target) > round.Range * round.Range) return false;
        float azimuthCosine = Math.Clamp(facing, -1f, 1f);
        facing = facing < 0f ? -1f : 1f;
        float horizontal = -(target.X - mount.X) * facing, vertical = target.Y - mount.Y;
        if (horizontal <= length + .05f) return false;
        float split = MathF.Atan(MathF.Tan(MathF.PI / 4f + chassis * facing) * MathF.Abs(azimuthCosine));
        float low = trajectory == VehicleTrajectory.High ? MathF.Max(split, -gun.DepressionLimit) : -gun.DepressionLimit;
        float high = trajectory == VehicleTrajectory.Low ? MathF.Min(split, gun.ElevationLimit) : gun.ElevationLimit;
        if (!(low < high)) return false;
        Problem problem = new(mount, length, drop, inherited, target, targetVelocity, chassis, azimuthCosine, angularVelocity, gun);
        float seed = MathF.Atan2(vertical, horizontal) + chassis * facing;
        float speed2 = round.Speed * round.Speed;
        float gravity = VehicleBallistics.GravityMetersPerSecondSquared * (!round.Bullet ? round.Shell.GravityScale : 1f);
        float discriminant = speed2 * speed2 - gravity * (gravity * horizontal * horizontal + 2f * vertical * speed2);
        if (gravity > .0001f && discriminant >= 0f)
            seed = MathF.Atan((speed2 + (trajectory == VehicleTrajectory.High ? 1f : -1f) * MathF.Sqrt(discriminant)) / (gravity * horizontal)) + chassis * facing;
        seed = Math.Clamp(MathF.Atan(MathF.Tan(seed) * MathF.Abs(azimuthCosine)), low, high);
        float angle = seed;
        for (int i = 0; i < 10; i++)
        {
            if (!Intercept(in round, in problem, angle, in air, out float error, out float time)) break;
            if (MathF.Abs(error) <= Tolerance) { solution = new(angle, time, MathF.Abs(error)); return true; }
            float da = angle + AngularProbe <= high ? AngularProbe : -AngularProbe;
            if (!Intercept(in round, in problem, angle + da, in air, out float probe, out _)) break;
            float slope = (probe - error) / da;
            if (!float.IsFinite(slope) || MathF.Abs(slope) < .001f) break;
            float correction = Math.Clamp(error / slope, -.15f, .15f);
            float next = Math.Clamp(angle - correction, low, high);
            if (MathF.Abs(next - angle) < 1e-6f) break;
            angle = next;
        }
        bool previousValid = false, found = false;
        float previousAngle = low, previousError = 0f, nearest = float.MaxValue;
        for (int i = 0; i <= BracketIntervals; i++)
        {
            angle = low + (high - low) * i / BracketIntervals;
            bool valid = Intercept(in round, in problem, angle, in air, out float error, out float time);
            if (valid && MathF.Abs(error) <= Tolerance && MathF.Abs(angle - seed) < nearest)
            { solution = new(angle, time, MathF.Abs(error)); nearest = MathF.Abs(angle - seed); found = true; }
            if (valid && previousValid && error * previousError < 0f)
            {
                float left = previousAngle, right = angle, le = previousError, re = error;
                for (int j = 0; j < Refinements; j++)
                {
                    float share = Math.Clamp(-le / (re - le), .1f, .9f);
                    float mid = left + (right - left) * share;
                    if (!Intercept(in round, in problem, mid, in air, out float me, out float mt)) break;
                    if (MathF.Abs(me) <= Tolerance)
                    {
                        if (MathF.Abs(mid - seed) < nearest) { solution = new(mid, mt, MathF.Abs(me)); nearest = MathF.Abs(mid - seed); found = true; }
                        break;
                    }
                    if (le * me <= 0f) { right = mid; re = me; } else { left = mid; le = me; }
                }
            }
            previousValid = valid; previousAngle = angle; previousError = error;
        }
        return found;
    }

    private static bool Intercept(in Round round, in Problem p, float elevation, in VehicleAir air, out float error, out float time)
    {
        error = time = 0f;
        Vector2 direction = p.Gun.BarrelDirectionProjected(p.Chassis, p.AzimuthCosine, elevation);
        Vector2 down = p.Facing > 0f ? new(-direction.Y, direction.X) : new(direction.Y, -direction.X);
        Vector2 offset = direction * p.Length + down * p.Drop;
        Vector2 position = p.Mount + offset;
        Vector2 velocity = p.Inherited + new Vector2(-offset.Y, offset.X) * p.AngularVelocity + direction * round.Speed;
        float before = -(position.X - p.Target.X) * p.Facing;
        if (before >= 0f) return false;
        int steps = (int)MathF.Ceiling(round.Lifetime / round.Step);
        float travelled = 0f;
        for (int i = 0; i < steps; i++)
        {
            Vector2 start = position;
            round.Advance(ref position, ref velocity, in air);
            float endTime = MathF.Min((i + 1) * round.Step, round.Lifetime);
            float span = endTime - i * round.Step;
            if (span < round.Step) position = Vector2.Lerp(start, position, span / round.Step);
            float travel = Vector2.Distance(start, position);
            float after = -(position.X - p.Target.X - p.TargetVelocity.X * endTime) * p.Facing;
            if (after >= 0f)
            {
                float share = -before / (after - before);
                if (travelled + travel * share > round.Range) return false;
                time = i * round.Step + span * share;
                error = start.Y + (position.Y - start.Y) * share - p.Target.Y - p.TargetVelocity.Y * time;
                return float.IsFinite(error) && float.IsFinite(time);
            }
            travelled += travel;
            if (!Finite(position) || !Finite(velocity) || travelled > round.Range) return false;
            before = after;
        }
        return false;
    }

    private static bool Finite(Vector2 value) => float.IsFinite(value.X) && float.IsFinite(value.Y);
}
