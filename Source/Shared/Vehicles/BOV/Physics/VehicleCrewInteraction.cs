using Barotrauma;
using HarmonyLib;

namespace Vostok.Vehicles.Physics;

internal static class VehicleCrewInteraction
{
    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(Item), nameof(Item.Use)),
            prefix: new HarmonyMethod(typeof(VehicleCrewInteraction), nameof(Use)));
        harmony.Patch(AccessTools.Method(typeof(Item), nameof(Item.SecondaryUse)),
            prefix: new HarmonyMethod(typeof(VehicleCrewInteraction), nameof(Secondary)));
    }
    private static bool Allowed(Item item, Character actor) =>
        !VehicleBoardingService.IsBoarding(actor) &&
        (!VostokVehicleRiderComponent.TryGetSeat(actor, out Item vehicle, out _) || item == vehicle);
    private static bool Use(Item __instance, Character user) => Allowed(__instance, user);
    private static bool Secondary(Item __instance, Character character) => Allowed(__instance, character);
}
