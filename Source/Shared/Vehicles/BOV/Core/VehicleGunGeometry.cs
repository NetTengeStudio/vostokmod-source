using System;
using System.Xml.Linq;
using Microsoft.Xna.Framework;
namespace Vostok.Vehicles.Core;
internal sealed partial class VehicleGunGeometry
{
    internal static readonly VehicleGunGeometry None = new();
    private VehicleGunGeometry() { }
    internal readonly float MountX, MountHeight, TrunnionX, TrunnionHeight, MuzzleDistance, CollisionThickness;
    internal readonly float MountZ, TrunnionZ;
    internal Vector3 Mount => new(MountX,MountHeight,MountZ);
    internal Vector3 Trunnion => new(TrunnionX,TrunnionHeight,TrunnionZ);
    internal readonly float ElevationLimit, DepressionLimit, MaximumElevationSpeed, MaximumElevationAcceleration;
    internal readonly bool Fixed;
    internal VehicleGunGeometry(XElement e)
    {
        MountX = VehicleModelData.Number(e,"mountX"); MountHeight = VehicleModelData.Number(e,"mountHeight");
        TrunnionX = VehicleModelData.Number(e,"trunnionX"); TrunnionHeight = VehicleModelData.Number(e,"trunnionHeight");
        MountZ = e.Attribute("mountZ") == null ? 0 : VehicleModelData.Number(e,"mountZ");
        TrunnionZ = e.Attribute("trunnionZ") == null ? 0 : VehicleModelData.Number(e,"trunnionZ");
        MuzzleDistance = VehicleModelData.Number(e,"muzzleDistance",1); CollisionThickness = VehicleModelData.Number(e,"collisionThickness",1);
        Fixed = (string)e.Attribute("fixed") == "true";
        ElevationLimit = VehicleModelData.Number(e,"elevationLimit",0f,1.3f); DepressionLimit = VehicleModelData.Number(e,"depressionLimit",0f,1.3f);
        MaximumElevationSpeed = VehicleModelData.Number(e,"maximumSpeed",Fixed ? 0f : .001f,5); MaximumElevationAcceleration = VehicleModelData.Number(e,"maximumAcceleration",Fixed ? 0f : .001f,10);
        if (Fixed && (ElevationLimit != 0f || DepressionLimit != 0f || MaximumElevationSpeed != 0f || MaximumElevationAcceleration != 0f))
            throw new System.IO.InvalidDataException("A fixed gun cannot have traverse or elevation authority");
    }

    internal Vector3 ModelPoint(Vector3 restPoint,float yaw,float elevation)
    {
        if (Fixed) yaw = 0f;
        float pitch=ClampElevation(elevation), cp=MathF.Cos(pitch), sp=MathF.Sin(pitch), cy=MathF.Cos(yaw), sy=MathF.Sin(yaw);
        Vector3 point=restPoint-Trunnion;
        float x=point.X*cp+point.Y*sp+TrunnionX-MountX;
        float y=-point.X*sp+point.Y*cp+TrunnionHeight;
        float z=point.Z+TrunnionZ-MountZ;
        return new Vector3(x*cy+z*sy+MountX,y,-x*sy+z*cy+MountZ);
    }

    internal Vector3 ModelMuzzle(float yaw,float elevation,float along,float drop,float depth=0) =>
        ModelPoint(Trunnion+new Vector3(-along,-drop,depth),yaw,elevation);

    internal Vector3 BodyDirection(float yaw,float elevation)
    {
        if (Fixed) yaw = 0f;
        float pitch=ClampElevation(elevation), c=MathF.Cos(pitch);
        return new Vector3(c*MathF.Cos(yaw),MathF.Sin(pitch),c*MathF.Sin(yaw));
    }
    internal float ElevationFromAim(sbyte aim)
    {
        int value = Math.Clamp((int)aim, -127, 127);
        return value >= 0
            ? value * (ElevationLimit / 127f)
            : value * (DepressionLimit / 127f);
    }

    internal sbyte AimFromElevation(float elevation)
    {
        if (!float.IsFinite(elevation)) { return 0; }
        elevation = MathHelper.Clamp(elevation, -DepressionLimit, ElevationLimit);
        float limit = elevation >= 0f ? ElevationLimit : DepressionLimit;
        if (!(limit > 0f)) return 0;
        return (sbyte)Math.Clamp((int)MathF.Round(elevation * (127f / limit)), -127, 127);
    }

    internal float ClampElevation(float elevation)
    {
        if (!float.IsFinite(elevation)) { return 0f; }
        elevation = MathHelper.WrapAngle(elevation);
        if (elevation >= -DepressionLimit && elevation <= ElevationLimit) { return elevation; }
        float elevationDistance = MathF.Abs(MathHelper.WrapAngle(elevation - ElevationLimit));
        float depressionDistance = MathF.Abs(MathHelper.WrapAngle(elevation + DepressionLimit));
        return elevationDistance <= depressionDistance ? ElevationLimit : -DepressionLimit;
    }

    internal Vector2 WorldMountPivot(Vector2 vehicleWorldPosition, float chassisRotation,
        float direction, float scale)
    {
        if (!float.IsFinite(chassisRotation) || !float.IsFinite(scale) || scale <= 0f ||
            !float.IsFinite(vehicleWorldPosition.X) || !float.IsFinite(vehicleWorldPosition.Y))
        {
            return vehicleWorldPosition;
        }
        float dir = direction < 0f ? -1f : 1f;
        float cosine = MathF.Cos(chassisRotation);
        float sine = MathF.Sin(chassisRotation);
        Vector2 local = new(TrunnionX * dir * scale, TrunnionHeight * scale);
        return vehicleWorldPosition + new Vector2(
            local.X * cosine - local.Y * sine,
            local.X * sine + local.Y * cosine);
    }

    internal Vector2 DrawTrunnionPivot(Vector2 drawCenter, float bodyAngle, bool mirrored, float scale)
    {
        if (!float.IsFinite(bodyAngle) || !float.IsFinite(scale) || scale <= 0f ||
            !float.IsFinite(drawCenter.X) || !float.IsFinite(drawCenter.Y))
        {
            return drawCenter;
        }
        float cosine = MathF.Cos(bodyAngle);
        float sine = MathF.Sin(bodyAngle);
        Vector2 local = new((mirrored ? -TrunnionX : TrunnionX) * scale,
            -TrunnionHeight * scale);
        return drawCenter + new Vector2(
            local.X * cosine - local.Y * sine,
            local.X * sine + local.Y * cosine);
    }

    internal float ElevationToTarget(Vector2 vehicleWorldPosition, float chassisRotation,
        float direction, float scale, Vector2 targetWorldPosition)
    {
        if (!float.IsFinite(targetWorldPosition.X) || !float.IsFinite(targetWorldPosition.Y)) { return 0f; }
        float dir = direction < 0f ? -1f : 1f;
        Vector2 pivot = WorldMountPivot(vehicleWorldPosition, chassisRotation, dir, scale);
        Vector2 target = targetWorldPosition - pivot;
        if (target.LengthSquared() <= 0.000001f) { return 0f; }
        float cosine = MathF.Cos(chassisRotation);
        float sine = MathF.Sin(chassisRotation);
        float localX = (target.X * cosine + target.Y * sine) * dir;
        float localY = -target.X * sine + target.Y * cosine;
        return ClampElevation(MathF.Atan2(localY, -localX));
    }

    internal Vector2 BarrelDirectionProjected(float chassisRotation, float azimuthCosine, float elevation)
    {
        Vector2 local = new(-azimuthCosine * MathF.Cos(ClampElevation(elevation)), MathF.Sin(ClampElevation(elevation)));
        if (local.LengthSquared() < .0001f) local = new(azimuthCosine < 0f ? 1f : -1f, 0f);
        return Vector2.Normalize(Vector2.Transform(local, Matrix.CreateRotationZ(chassisRotation)));
    }

    internal Vector2 BarrelDirection(float chassisRotation, float direction, float elevation)
    {
        float dir = direction < 0f ? -1f : 1f;
        elevation = ClampElevation(elevation);
        float barrelAngle = chassisRotation - elevation * dir;
        return new Vector2(-MathF.Cos(barrelAngle) * dir, -MathF.Sin(barrelAngle) * dir);
    }

    internal Vector2 MuzzleWorld(Vector2 vehicleWorldPosition, float chassisRotation,
        float direction, float scale, float elevation)
    {
        Vector2 pivot = WorldMountPivot(vehicleWorldPosition, chassisRotation, direction, scale);
        return pivot + BarrelDirection(chassisRotation, direction, elevation) * (MuzzleDistance * scale);
    }

    internal float TurretBodyDrawRotation(float bodyAngle)
        => float.IsFinite(bodyAngle) ? bodyAngle : 0f;

    internal void AdvanceElevationServo(ref float current, ref float velocity, float target, float deltaTime)
    {
        if (Fixed) { current = 0f; velocity = 0f; return; }
        if (!float.IsFinite(current) || !float.IsFinite(velocity))
        {
            current = 0f;
            velocity = 0f;
        }
        if (!float.IsFinite(deltaTime) || deltaTime <= 0f) { return; }
        target = ClampElevation(target);
        float dt = MathF.Min(deltaTime, 0.1f);
        float error = target - current;
        if (MathF.Abs(error) <= 0.000001f && MathF.Abs(velocity) <= MaximumElevationAcceleration * dt)
        {
            current = target;
            velocity = 0f;
            return;
        }
        float stoppingSpeed = MathF.Sqrt(MathF.Max(0f, 2f * MaximumElevationAcceleration * MathF.Abs(error)));
        float desiredSpeed = MathF.Sign(error) * MathF.Min(MaximumElevationSpeed, stoppingSpeed);
        velocity = MoveTowards(velocity, desiredSpeed, MaximumElevationAcceleration * dt);
        float next = current + velocity * dt;
        if (error == 0f || (target - next) * error <= 0f)
        {
            current = target;
            velocity = 0f;
        }
        else
        {
            current = MathHelper.Clamp(next, -DepressionLimit, ElevationLimit);
        }
    }

    private static float MoveTowards(float current, float target, float maximumDelta)
    {
        float delta = target - current;
        if (MathF.Abs(delta) <= maximumDelta) { return target; }
        return current + MathF.Sign(delta) * maximumDelta;
    }
}
