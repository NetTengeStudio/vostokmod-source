using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal enum HatchHinge : byte { Front, Rear, Left, Right, Swivel, Door, Leaf, Slide }

internal static class MeshArticulation
{
    internal readonly struct PartShape
    {
        internal readonly int Kind, Wheel;
        internal readonly Vector3 Pivot, Min, Max;
        internal PartShape(int kind, int wheel, Vector3 pivot, Vector3 min, Vector3 max) { Kind = kind; Wheel = wheel; Pivot = pivot; Min = min; Max = max; }
    }

    internal static Matrix About(Vector3 pivot, Matrix rotation) => Matrix.CreateTranslation(-pivot) * rotation * Matrix.CreateTranslation(pivot);

    internal static bool TurnsWithTurret(int kind, bool turretHatch, bool launcher = false, bool sight = false, bool radar = false) =>
        kind is 1 or 2 or 4 or 7 or 11 || kind == 6 && turretHatch ||
        kind is LauncherBody or LauncherRound && launcher || kind == Sight && sight || kind == (int)VehicleMeshPartKind.Radar && radar;

    internal static bool IsAddOn(int kind) => kind is 10 or 11 or 12;

    internal static Matrix Hanging(in PartShape part)
    {
        bool left = (part.Wheel & 1) == 0;
        float angle = (.13f + .05f * ((part.Wheel >> 1) % 3)) * (left ? -1f : 1f);
        Vector3 hinge = new(left ? part.Min.X : part.Max.X, part.Max.Y, (part.Min.Z + part.Max.Z) * .5f);
        return About(hinge, Matrix.CreateRotationZ(angle)) * Matrix.CreateTranslation(0, -.02f, 0);
    }

    internal static Matrix Turret(Vector3 ringCentre, float yaw) => About(ringCentre, Matrix.CreateRotationY(yaw));

    internal static Matrix Launcher(Vector3 pivot, float swing) =>
        Matrix.CreateTranslation(-pivot) * Matrix.CreateRotationZ(-swing) * Matrix.CreateTranslation(pivot);

    internal static Matrix Gun(in PartShape part, float elevation, float recoilMetres)
    {
        float run = part.Kind == 2 ? recoilMetres : 0f;
        return Matrix.CreateTranslation(-part.Pivot) * Matrix.CreateTranslation(run, 0, 0) * Matrix.CreateRotationZ(-elevation) * Matrix.CreateTranslation(part.Pivot);
    }

    internal static float HatchSwing(float opening)
    {
        const float pop = .042f, popEnd = .12f, stop = .82f, rebound = .052f;
        opening = Math.Clamp(opening, 0f, 1f);
        if (opening <= 0f) return 0f;
        if (opening >= 1f) return 1f;
        if (opening <= popEnd)
        {
            float u = opening / popEnd;
            return pop * (u * u * (3f - 2f * u));
        }
        if (opening <= stop)
        {
            float u = (opening - popEnd) / (stop - popEnd);
            // Heavy steel panel acceleration with smooth hinge arrival.
            float s = u * u * (3f - 2f * u);
            float power = 1f - (1f - u) * (1f - u) * (1f - u);
            return pop + (1f - pop) * (s * 0.45f + power * 0.55f);
        }
        float v = (opening - stop) / (1f - stop);
        return Math.Clamp(1f - rebound * MathF.Sin(MathF.PI * v) * (1f - v * 0.6f), 0f, 1f);
    }

    internal const float LidSwing = 1.62f;
    internal const float SwivelTurn = 1.45f, SwivelLift = .045f;

    internal static Matrix Hatch(in PartShape part, float opening, HatchHinge hinge, float slideTravel = 0f)
    {
        float swing = HatchSwing(opening);
        switch (hinge)
        {
            case HatchHinge.Slide:
                return Matrix.CreateTranslation(slideTravel * Math.Clamp(opening, 0f, 1f), 0f, 0f);
            case HatchHinge.Door:
            {
                float angle = (part.Pivot.Y > (part.Min.Y + part.Max.Y) * .5f ? -1f : 1f) * MathF.Sign(part.Pivot.Z) * swing * 1.45f;
                return About(part.Pivot, Matrix.CreateRotationX(angle));
            }
            case HatchHinge.Leaf:
            {
                Vector3 arm = (part.Min + part.Max) * .5f - part.Pivot;
                Vector3 extent = part.Max - part.Min;
                float outward = extent.X > extent.Z ? -arm.X * MathF.Sign(part.Pivot.Z) : arm.Z * MathF.Sign(part.Pivot.X);
                // Full travel passes edge-on so the inner panel is visible in profile.
                const float travel = 108f * MathF.PI / 180f;
                return About(part.Pivot, Matrix.CreateRotationY(MathF.Sign(outward) * swing * travel));
            }
            case HatchHinge.Swivel:
            {
                float lift = SwivelLift * Math.Clamp(opening / .2f, 0, 1);
                float turn = HatchSwing(Math.Clamp((opening - .15f) / .85f, 0, 1));
                return Matrix.CreateTranslation(0, lift, 0) * About(part.Pivot, Matrix.CreateRotationY(-SwivelTurn * turn));
            }
            case HatchHinge.Front: return About(part.Pivot, Matrix.CreateRotationZ(LidSwing * swing));
            case HatchHinge.Rear: return About(part.Pivot, Matrix.CreateRotationZ(-LidSwing * swing));
            default:
            {
                Vector3 arm = (part.Min + part.Max) * .5f - part.Pivot;
                float side = MathF.Abs(part.Pivot.Z) > 1e-4f ? MathF.Sign(part.Pivot.Z) : hinge == HatchHinge.Left ? 1f : -1f;
                float away = -arm.Z + side * arm.Y;
                float sign = MathF.Abs(away) > 1e-4f ? MathF.Sign(away) : side;
                return About(part.Pivot, Matrix.CreateRotationX(sign * LidSwing * swing));
            }
        }
    }

    internal static HatchHinge ParseHinge(string hinge, bool door) => door ? hinge switch
    {
        "sliding" => HatchHinge.Slide,
        "leaf" or "leaf-front" => HatchHinge.Leaf,
        null or "door" or "left" or "right" => HatchHinge.Door,
        _ => throw new System.IO.InvalidDataException("Unknown door hinge: " + hinge)
    } : hinge switch
    {
        null or "front" => HatchHinge.Front,
        "rear" => HatchHinge.Rear,
        "left" => HatchHinge.Left,
        "right" => HatchHinge.Right,
        "swivel" => HatchHinge.Swivel,
        _ => throw new System.IO.InvalidDataException("Unknown hatch hinge: " + hinge)
    };

    internal static Matrix MachineGun(bool mount, Vector3 trunnion, Vector3 axis, float pitch, float yaw, float recoil)
    {
        Matrix turn = About(new Vector3(axis.X, 0, axis.Z), Matrix.CreateRotationY(yaw));
        return mount ? turn : Matrix.CreateTranslation(recoil, 0, 0) * About(trunnion, Matrix.CreateRotationZ(-pitch)) * turn;
    }

    internal const int RotorHub = (int)VehicleMeshPartKind.RotorHub, RotorBlade = (int)VehicleMeshPartKind.RotorBlade, GearLeg = (int)VehicleMeshPartKind.GearLeg, Sight = (int)VehicleMeshPartKind.Sight, RotorDisc = (int)VehicleMeshPartKind.RotorDisc, StoreBody = (int)VehicleMeshPartKind.StoreBody, StoreRound = (int)VehicleMeshPartKind.StoreRound, LauncherBody = (int)VehicleMeshPartKind.LauncherBody, LauncherRound = (int)VehicleMeshPartKind.LauncherRound;

    internal static bool IsRotor(int kind) => kind is RotorHub or RotorBlade or RotorDisc;

    internal static Matrix Rotor(Vector3 pivot, float spin, float flapForward, float flapRight) =>
        About(pivot, Matrix.CreateRotationY(-spin) * new RotorDiscFrame(flapForward, flapRight).MeshRotation);

    internal static Matrix RotorPart(int kind, Vector3 pivot, float spin, float shaftTilt, float flapForward, float flapRight) =>
        kind == RotorHub ? Rotor(pivot, spin, shaftTilt, 0f) : Rotor(pivot, spin, shaftTilt + flapForward, flapRight);

    internal static Matrix RotorInFrame(Vector3 pivot, float spin, in RotorDiscFrame source, in RotorDiscFrame target) =>
        About(pivot, Matrix.Transpose(source.MeshRotation) * Matrix.CreateRotationY(-spin) * target.MeshRotation);

    internal static Matrix Gear(Vector3 hinge, float retractAngle, float extension, float lift = 0f) =>
        Matrix.CreateTranslation(0f, lift, 0f) * About(hinge, Matrix.CreateRotationZ(retractAngle * (1f - Math.Clamp(extension, 0f, 1f))));

    internal static Matrix SightBall(Vector3 pivot, bool head, float yaw, float elevation) =>
        About(pivot, (head ? Matrix.CreateRotationZ(-elevation) : Matrix.Identity) * Matrix.CreateRotationY(-yaw));

    internal static Matrix Radar(Vector3 pivot, float scan) => About(pivot, Matrix.CreateRotationY(-scan));

    internal static Vector3 ModelMetres(Vector3 local, float nominalScale) => new Vector3(-local.X, local.Y, local.Z) * (nominalScale / 100f);

    internal static Vector3 ModelDisplay(Vector3 metres, float nominalScale) => new Vector3(-metres.X, metres.Y, metres.Z) * (100f / nominalScale);

    internal static Matrix Picture(Vector3 forward, Vector3 up, Vector3 left, float screenTilt)
    {
        float c = MathF.Cos(-screenTilt), s = MathF.Sin(-screenTilt);
        Vector3 Turn(Vector3 v) => new(v.X * c - v.Y * s, v.X * s + v.Y * c, -v.Z);
        Vector3 x = Turn(-forward), y = Turn(up), z = Turn(left);
        return new Matrix(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
    }

    internal static float AckermannWheelAngle(float centerlineSteer, float wheelbase, float halfTrack, bool positiveZ)
    {
        float absSteer = MathF.Abs(centerlineSteer);
        if (absSteer < 1e-4f || wheelbase <= 0.1f) return 0f;
        float turnRadius = wheelbase / MathF.Tan(absSteer);
        float sign = MathF.Sign(centerlineSteer);
        bool inner = (sign > 0f) == positiveZ;
        float radial = inner ? MathF.Max(0.45f, turnRadius - halfTrack) : turnRadius + halfTrack;
        return sign * MathF.Atan2(wheelbase, radial);
    }

    internal static Matrix RoadWheel(in PartShape part, float angle, float lift, float steerYaw = 0f) =>
        MathF.Abs(steerYaw) > 1e-4f
            ? Matrix.CreateTranslation(-part.Pivot) * Matrix.CreateRotationZ(-angle) * Matrix.CreateRotationY(steerYaw) * Matrix.CreateTranslation(part.Pivot + new Vector3(0, lift, 0))
            : Matrix.CreateTranslation(-part.Pivot) * Matrix.CreateRotationZ(-angle) * Matrix.CreateTranslation(part.Pivot + new Vector3(0, lift, 0));
}
