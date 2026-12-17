using System;
using Barotrauma;
using Vostok.Vehicles.Physics;
using HarmonyLib;

namespace Vostok.Vehicles;

internal static class VehicleInputOwnership
{
    private static readonly bool[] Passthrough = BuildPassthrough();

    internal static void Install(Harmony harmony)
    {
        foreach (string method in new[] { nameof(PlayerInput.KeyHit), nameof(PlayerInput.KeyDown) })
            harmony.Patch(AccessTools.Method(typeof(PlayerInput), method, new[] { typeof(InputType) }),
                prefix: new HarmonyMethod(typeof(VehicleInputOwnership), nameof(NativeInput)));
        if (AccessTools.Method(typeof(PlayerInput), "InventoryKeyHit", new[] { typeof(int) }) is { } inventoryKey)
            harmony.Patch(inventoryKey, prefix: new HarmonyMethod(typeof(VehicleInputOwnership), nameof(InventoryInput)));
    }

    private static bool[] BuildPassthrough()
    {
        int maximum = 0;
        foreach (InputType type in Enum.GetValues<InputType>()) maximum = Math.Max(maximum, (int)type);
        var allowed = new bool[maximum + 1];
        foreach (InputType type in new[] { InputType.Up, InputType.Down, InputType.Left, InputType.Right,
                     InputType.InfoTab, InputType.Voice, InputType.RadioVoice, InputType.LocalVoice,
                     InputType.Chat, InputType.RadioChat, InputType.ActiveChat, InputType.ToggleChatMode,
                     InputType.ShowInteractionLabels })
            allowed[(int)type] = true;
        return allowed;
    }

    private static bool Seated() =>
        VehicleUiInput.Mode == VehicleUiMode.World && Character.Controlled is { AllowInput: true } character &&
        VostokVehicleRiderComponent.TryGetSeat(character, out _, out _);

    private static bool NativeInput(InputType inputType, ref bool __result)
    {
        if (inputType == InputType.ActiveChat && !VehicleUiInput.KeyboardBlocked &&
            Character.Controlled is { AllowInput: true } driver &&
            VostokVehicleRiderComponent.TryGetSeat(driver, out Item vehicle, out int seat) && seat == 0 &&
            vehicle.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled != null &&
            VehicleClientSettings.TurnAround.Matches(GameSettings.CurrentConfig.KeyMap.Bindings[inputType]))
        { __result = false; return false; }
        int index = (int)inputType;
        if (index >= 0 && index < Passthrough.Length && Passthrough[index] || !Seated()) return true;
        __result = false; return false;
    }

    private static bool InventoryInput(ref bool __result)
    {
        if (!Seated()) return true;
        __result = false; return false;
    }
}
