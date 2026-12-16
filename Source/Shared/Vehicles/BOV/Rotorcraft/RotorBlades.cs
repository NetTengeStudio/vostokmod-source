using System;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using Vector2 = Microsoft.Xna.Framework.Vector2;
using Vector3 = Microsoft.Xna.Framework.Vector3;

namespace Vostok.Vehicles.Rotorcraft;

internal static class RotorBlades
{
    internal static byte Full(int blades) => (byte)((1 << blades) - 1);

    internal static int Count(byte mask) => System.Numerics.BitOperations.PopCount(mask);

    internal static float Share(byte mask, int blades) => Count(mask) / (float)blades;

    internal static Vector2 Unbalance(byte mask, int blades, float phase)
    {
        Vector2 sum = Vector2.Zero;
        float pitch = MathF.Tau / blades;
        for (int blade = 0; blade < blades; blade++)
            if ((mask >> blade & 1) != 0) sum += new Vector2(MathF.Cos(phase + blade * pitch), MathF.Sin(phase + blade * pitch));
        return sum;
    }

    internal static Vector3 CentrifugalForce(RotorSpec rotor, in RotorDiscFrame disc, byte mask, float phase, float speed)
    {
        Vector2 shape = rotor.Unbalance(mask);
        float cosine = MathF.Cos(phase), sine = MathF.Sin(phase);
        Vector2 sum = new(shape.X * cosine - shape.Y * sine, shape.X * sine + shape.Y * cosine);
        float magnitude = RotorcraftImpactMath.BladeMass(rotor) * rotor.Radius * .5f * speed * speed;
        return (-disc.Forward * sum.X + disc.Left * sum.Y) * magnitude;
    }

    internal static int Nearest(float meshAngle, int blades)
    {
        float pitch = MathF.Tau / blades;
        int index = (int)MathF.Round(meshAngle / pitch) % blades;
        return index < 0 ? index + blades : index;
    }
}
