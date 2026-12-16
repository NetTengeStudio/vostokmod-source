using System;
using Barotrauma;

namespace Vostok.Vehicles.Physics;

internal static class VehicleDeckPassage
{
    private const float HoldSeconds = .25f;
    private static readonly double[] HeldUntil = new double[ushort.MaxValue + 1];
    private static readonly ushort[] HeldVehicle = new ushort[ushort.MaxValue + 1];

    internal static bool Allows(Character character, Item vehicle, bool supported)
    {
        if (character is not { Removed: false, IsDead: false, AnimController: HumanoidAnimController anim } ||
            vehicle?.body is not { Enabled: true } body) return false;
        double now = Timing.TotalTime;
        bool held = HeldVehicle[character.ID] == vehicle.ID && now <= HeldUntil[character.ID];
        bool crouching = anim.Crouching || character.IsKeyDown(InputType.Crouch);
        if (!VehicleDeckPassageRule.Opens(crouching, held, supported, body.LinearVelocity.Length(), body.AngularVelocity)) return false;
        HeldVehicle[character.ID] = vehicle.ID;
        HeldUntil[character.ID] = now + HoldSeconds;
        return true;
    }

    internal static void Reset()
    {
        Array.Clear(HeldUntil);
        Array.Clear(HeldVehicle);
    }
}
