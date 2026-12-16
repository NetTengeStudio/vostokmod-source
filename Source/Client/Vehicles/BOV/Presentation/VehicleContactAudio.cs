using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using FarseerPhysics.Dynamics;

namespace Vostok.Vehicles;

internal static class VehicleContactAudio
{
    private static readonly ContactSoundGate[] Gates = new ContactSoundGate[ushort.MaxValue + 1];

    internal static bool RagdollImpactPrefix(Ragdoll __instance, float impact, Body body)
    {
        Character character = __instance?.Character;
        if (character == null) return true;
        if (VostokVehicleRiderComponent.IsSeated(character)) return false;
        return Gates[character.ID].Admit(Timing.TotalTime, impact);
    }

    internal static void Reset() => System.Array.Clear(Gates);
}
