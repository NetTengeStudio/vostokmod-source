using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal static class TargetAcquisition
{
    internal static bool Targetable(SignatureKind kind) => kind is SignatureKind.GroundVehicle or SignatureKind.Rotorcraft or SignatureKind.Infantry or SignatureKind.Structure;

    internal static uint Select(SignatureField field, Vector2 origin, Vector2 direction, float coneRadians, float range, ushort exclude)
    {
        float norm = direction.LengthSquared();
        if (!float.IsFinite(norm) || norm <= 1e-6f || !float.IsFinite(coneRadians) || coneRadians < 0f || coneRadians > MathF.PI) return 0;
        direction /= MathF.Sqrt(norm);
        float best = float.MaxValue, cosine = MathF.Cos(coneRadians);
        uint handle = 0;
        foreach (int index in field.Query(origin, range))
        {
            ref readonly TargetSignature signature = ref field[index];
            if (exclude != 0 && signature.Entity == exclude || !Targetable(signature.Kind) || signature.Handle == 0) continue;
            Vector2 line = signature.Position - origin;
            float distance2 = line.LengthSquared();
            if (!(distance2 > 1e-6f)) continue;
            float along = Vector2.Dot(line, direction);
            if (along < cosine * MathF.Sqrt(distance2)) continue;
            float offAxis2 = MathF.Max(0f, distance2 - along * along);
            if (offAxis2 < best || offAxis2 == best && signature.Handle < handle)
            {
                best = offAxis2;
                handle = signature.Handle;
            }
        }
        return handle;
    }
}
