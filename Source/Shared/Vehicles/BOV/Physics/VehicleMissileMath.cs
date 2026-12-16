using System;
using Vostok.Vehicles.Combat;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal enum VehicleMissileGuidance : byte
{
    None = 0,
    Wire = 1,
    Beam = 2,
    Homing = 3,
    Radio = 4
}

internal enum MissileFuze : byte { Contact, Overfly, Proximity }

internal readonly struct VehicleMissileSpec
{
    internal readonly VehicleMissileGuidance Guidance;
    internal readonly float CruiseSpeed, BurnSeconds;
    internal readonly float ThrustTime;
    internal readonly float MaximumLateral;
    internal readonly float ControlRange;
    internal readonly float ProximityFuze;
    internal readonly float GatherSeconds;
    internal readonly MissileFuze Fuze;
    internal readonly float MinimumLaunchRange;
    internal readonly bool ProximityGroundTargets;
    internal readonly CommandGuidanceSpec Command;

    internal bool Guided => Guidance != VehicleMissileGuidance.None;
    internal bool Commanded => Guidance is VehicleMissileGuidance.Wire or VehicleMissileGuidance.Beam or VehicleMissileGuidance.Radio;
    internal bool Motor => CruiseSpeed > 1f && BurnSeconds > 0f;
    internal float Overfly => Command.Overfly;

    internal VehicleMissileSpec(VehicleMissileGuidance guidance, float cruiseSpeed, float burnSeconds, float maximumG,
        float controlRangeMetres, float loopHertz, float damping, float overflyMetres, float proximityMetres, float gatherSeconds, float worldScale,
        float autopilotSeconds = .08f, float noiseMilliradians = -1f, float noiseMetres = -1f, float reacquireSeconds = .5f,
        MissileFuze fuze = MissileFuze.Overfly, float minimumLaunchRangeMetres = 0f, bool proximityGroundTargets = false)
    {
        float scale = float.IsFinite(worldScale) && worldScale > 0f ? worldScale : 1f, speed = MathF.Sqrt(scale);
        Guidance = guidance;
        CruiseSpeed = MathF.Max(1f, cruiseSpeed) * speed;
        BurnSeconds = MathF.Max(0f, burnSeconds) * speed;
        ThrustTime = MathF.Min(.35f, MathF.Max(.02f, burnSeconds) * .25f) * speed;
        MaximumLateral = MathF.Max(.5f, maximumG) * VehicleBallistics.GravityMetersPerSecondSquared;
        ControlRange = MathF.Max(1f, controlRangeMetres) * scale;
        ProximityFuze = MathF.Max(0f, proximityMetres) * scale;
        GatherSeconds = MathF.Max(0f, gatherSeconds) * speed;
        Fuze = fuze;
        MinimumLaunchRange = MathF.Max(0f, minimumLaunchRangeMetres) * scale;
        ProximityGroundTargets = proximityGroundTargets;
        CommandLink link = guidance switch
        {
            VehicleMissileGuidance.Wire => CommandLink.Wire,
            VehicleMissileGuidance.Radio => CommandLink.Radio,
            VehicleMissileGuidance.Beam => CommandLink.LaserBeam,
            _ => CommandLink.None
        };
        float angular = noiseMilliradians >= 0f ? noiseMilliradians * .001f : link == CommandLink.LaserBeam ? 0f : .00015f;
        float linear = noiseMetres >= 0f ? noiseMetres : link == CommandLink.LaserBeam ? .25f : .05f;
        Command = new CommandGuidanceSpec(link, MathF.Max(.1f, loopHertz) * MathHelper.TwoPi / speed, damping, MathF.Max(.005f, autopilotSeconds) * speed,
            MaximumLateral, angular, linear * scale, ControlRange, GatherSeconds, MathF.Max(0f, reacquireSeconds) * speed, MathF.Max(0f, overflyMetres) * scale);
    }
}

internal readonly struct VehicleHomingSpec
{
    internal readonly Combat.SeekerSpec Seeker;
    internal readonly Combat.HomingSpec Homing;
    internal readonly Combat.AttackProfile Profile;
    internal VehicleHomingSpec(in Combat.SeekerSpec seeker, in Combat.HomingSpec homing, Combat.AttackProfile profile) { Seeker = seeker; Homing = homing; Profile = profile; }
}

internal readonly struct VehicleSightLine
{
    internal readonly Vector2 Origin, Direction;
    internal readonly bool Valid;
    internal VehicleSightLine(Vector2 origin, Vector2 direction)
    {
        float length = direction.Length();
        Valid = length > 1e-5f && float.IsFinite(length) && float.IsFinite(origin.X) && float.IsFinite(origin.Y);
        Origin = origin; Direction = Valid ? direction / length : Vector2.UnitX;
    }
}

internal static class VehicleMissileMath
{
    internal static bool LaunchEnvelope(in VehicleMissileSpec spec, Vector2 muzzle, Vector2 forward, in VehicleSightLine sight, Vector2 target)
    {
        if (!spec.Guided || !sight.Valid || !float.IsFinite(forward.X) || !float.IsFinite(forward.Y)) return false;
        float length = forward.Length(), range = Vector2.Distance(muzzle, target);
        if (!(length > 1e-5f) || !float.IsFinite(range) || range < MathF.Max(spec.MinimumLaunchRange, spec.CruiseSpeed * spec.GatherSeconds) || range > spec.ControlRange) return false;
        float alignment = Vector2.Dot(forward / length, sight.Direction);
        if (!(alignment > 0f)) return false;
        float available = MathF.Max(0f, range / spec.CruiseSpeed - spec.GatherSeconds);
        float angle = MathF.Acos(Math.Clamp(alignment, -1f, 1f));
        return angle <= spec.MaximumLateral / spec.CruiseSpeed * available;
    }

    internal static void Propel(ref Vector2 velocity, float age, in VehicleMissileSpec spec, Vector2 launchDirection, float dt)
    {
        if (!spec.Motor || !(dt > 0f) || !float.IsFinite(dt) || age >= spec.BurnSeconds) return;
        float speed = velocity.Length();
        Vector2 along = speed > 1e-4f ? velocity / speed : launchDirection;
        float gain = 1f - MathF.Exp(-dt / spec.ThrustTime);
        velocity += along * ((spec.CruiseSpeed - speed) * gain);
    }

    internal const float IgnitionShare = .02f, TailOffShare = .08f;

    internal static float MotorGlow(float age, float burnSeconds)
    {
        if (!(burnSeconds > 0f) || !float.IsFinite(age) || age < 0f || age >= burnSeconds) return 0f;
        float share = age / burnSeconds;
        return Math.Clamp(share / IgnitionShare, 0f, 1f) * Math.Clamp((1f - share) / TailOffShare, 0f, 1f);
    }

    internal static bool OverflyFires(in VehicleMissileSpec spec, float clearanceBelow) =>
        spec.Fuze == MissileFuze.Overfly && spec.ProximityFuze > 0f && clearanceBelow >= 0f && clearanceBelow <= spec.ProximityFuze;

    internal static float ClosestApproach(Vector2 from, Vector2 to, Vector2 target, Vector2 targetMotion, out float fraction)
    {
        Vector2 offset = from - target, relative = to - from - targetMotion;
        float length = relative.LengthSquared();
        fraction = length > 1e-12f ? Math.Clamp(-Vector2.Dot(offset, relative) / length, 0f, 1f) : 0f;
        return (offset + relative * fraction).Length();
    }
}
