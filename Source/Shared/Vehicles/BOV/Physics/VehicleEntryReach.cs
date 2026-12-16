using System;

namespace Vostok.Vehicles.Physics;

internal enum VehicleEntryVerdict : byte { InReach, Approach, TooFar, ClimbBlocked }

internal readonly struct VehicleEntryFrame
{
    internal readonly float FrontExtent, RearExtent, Scale;
    internal readonly bool FrontClimb, RearClimb;

    internal VehicleEntryFrame(float frontExtent, float rearExtent, bool rearClimb, float scale, bool frontClimb = true)
    {
        FrontExtent = frontExtent; RearExtent = rearExtent; FrontClimb = frontClimb; RearClimb = rearClimb; Scale = MathF.Max(.01f, scale);
    }
}

internal static class VehicleEntryReach
{
    internal const float EndReach = 210f, EndInset = 205f, GroundLow = -240f, GroundHigh = 650f;
    internal const float DoorReach = 230f, DoorAbove = 420f, DoorBelow = 240f;
    internal const float DriverReach = 140f, CrewReach = 280f;
    internal const float ApproachMargin = .7f, MaximumApproach = 1400f;

    internal static VehicleEntryVerdict Ground(in VehicleEntryFrame frame, float startX, float startY, out float targetX)
    {
        targetX = startX;
        if (!frame.FrontClimb && !frame.RearClimb) return VehicleEntryVerdict.ClimbBlocked;
        if (startY < GroundLow || startY > GroundHigh) return VehicleEntryVerdict.TooFar;
        float frontLow = frame.FrontExtent - EndReach, frontHigh = frame.FrontExtent + EndInset;
        float rearLow = frame.RearExtent - EndInset, rearHigh = frame.RearExtent + EndReach;
        bool front = startX >= frontLow && startX <= frontHigh, rear = startX >= rearLow && startX <= rearHigh;
        if (front && frame.FrontClimb || rear && frame.RearClimb) return VehicleEntryVerdict.InReach;
        float frontTarget = frame.FrontClimb ? Inside(startX, frontLow, frontHigh) : float.NaN;
        float rearTarget = frame.RearClimb ? Inside(startX, rearLow, rearHigh) : float.NaN;
        targetX = float.IsNaN(frontTarget) ? rearTarget : float.IsNaN(rearTarget) || MathF.Abs(frontTarget - startX) <= MathF.Abs(rearTarget - startX) ? frontTarget : rearTarget;
        if (MathF.Abs(targetX - startX) * frame.Scale > MaximumApproach) return VehicleEntryVerdict.TooFar;
        return VehicleEntryVerdict.Approach;
    }

    internal static VehicleEntryVerdict Door(in VehicleEntryFrame frame, float startX, float startY, float sillX, float sillY, out float targetX)
    {
        targetX = startX;
        if (startY > sillY + DoorAbove || startY < sillY - DoorBelow) return VehicleEntryVerdict.TooFar;
        float reach = DoorReach / frame.Scale;
        if (MathF.Abs(startX - sillX) <= reach) return VehicleEntryVerdict.InReach;
        targetX = sillX + MathF.Sign(startX - sillX) * reach * ApproachMargin;
        return MathF.Abs(targetX - startX) * frame.Scale > MaximumApproach ? VehicleEntryVerdict.TooFar : VehicleEntryVerdict.Approach;
    }

    internal static VehicleEntryVerdict Hatch(in VehicleEntryFrame frame, float startX, float hatchX, bool driver, out float targetX)
    {
        targetX = startX;
        float reach = (driver ? DriverReach : CrewReach) / frame.Scale;
        if (MathF.Abs(startX - hatchX) <= reach) return VehicleEntryVerdict.InReach;
        targetX = hatchX + MathF.Sign(startX - hatchX) * reach * ApproachMargin;
        return VehicleEntryVerdict.Approach;
    }

    private static float Inside(float x, float low, float high)
    {
        float inset = (high - low) * (1f - ApproachMargin) * .5f;
        return Math.Clamp(x, low + inset, high - inset);
    }
}
