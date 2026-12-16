using System;
using System.Buffers;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleBlastStun
{
    internal const float MaximumSeconds = 2.4f;

    internal static float Seconds(float distance, float reach, float strength) =>
        Math.Clamp(strength * VehicleBallistics.ExplosionFalloff(distance, reach) * 2.2f, 0f, MaximumSeconds);

    internal static void Apply(Vector2 position, float reach, float strength)
    {
        if (GameMain.NetworkMember?.IsClient == true || !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(reach) || !float.IsFinite(strength) || reach <= 0 || strength <= 0) return;
        int count = Character.CharacterList.Count;
        if (count == 0) return;
        Character[] targets = ArrayPool<Character>.Shared.Rent(count);
        try
        {
            Character.CharacterList.CopyTo(targets, 0);
            for (int i = 0; i < count; i++)
            {
                Character character = targets[i];
                if (character == null || character.Removed || character.IsDead || VostokVehicleRiderComponent.Enclosed(character)) continue;
                Vector2 target = VostokVehicleRiderComponent.Exposed(character) && character.AnimController?.GetLimb(LimbType.Head) is { } head
                    ? head.WorldPosition : character.WorldPosition;
                float distance = Vector2.Distance(target, position);
                if (Seconds(distance, reach, strength) < .15f) continue;
                float seconds = Seconds(distance, reach, strength * VehicleBlastField.Transmission(position, target));
                if (seconds < .15f) continue;
                character.SetStun(MathF.Max(character.Stun, seconds));
            }
        }
        finally { ArrayPool<Character>.Shared.Return(targets, clearArray: true); }
    }
}
