using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal readonly struct FuselageBox
{
    internal readonly float HalfLength, HalfWidth;

    internal FuselageBox(AirframeSpec airframe)
    {
        HalfLength = .5f * airframe.Length;
        HalfWidth = .5f * airframe.Width;
    }
}

internal static class RotorcraftGroundSettling
{
    internal const float FlatPlateDrag = 1.17f;

    internal static Vector3 RotationalDrag(Vector3 omegaBody, float density, in FuselageBox box, Vector3 flatPlate)
    {
        float length = 2f * box.HalfLength, width = 2f * box.HalfWidth;
        float pitch = density * FlatPlateDrag * flatPlate.Y * length * length * length / 64f;
        float yaw = density * FlatPlateDrag * flatPlate.Z * length * length * length / 64f;
        float roll = density * FlatPlateDrag * box.HalfLength * 2f * width * width * width * width / 64f;
        return -new Vector3(roll * MathF.Abs(omegaBody.X) * omegaBody.X, yaw * MathF.Abs(omegaBody.Y) * omegaBody.Y, pitch * MathF.Abs(omegaBody.Z) * omegaBody.Z);
    }
}
