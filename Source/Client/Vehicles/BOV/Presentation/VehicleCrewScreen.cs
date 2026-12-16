using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Physics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleCrewScreen
{
    private static Character owner;
    private static bool cursorOwned, previousCursorVisible;

    internal static bool OwnsWorld => !Cinematics.CinematicClient.BlocksInput &&
        Screen.Selected == GameMain.GameScreen &&
        Character.Controlled is { IsDead: false, Removed: false } character &&
        VostokVehicleRiderComponent.TryGetSeat(character, out _, out _) && VehicleUiInput.Mode == VehicleUiMode.World &&
        GameMain.GameSession?.GameMode?.Paused != true;

    private static bool OwnsHud => OwnsWorld && VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item vehicle, out _) &&
        vehicle.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled == null;

    internal static void Install(Harmony harmony)
    {
        Patch(harmony, typeof(CharacterHUD), "Draw", nameof(HudPrefix));
        Patch(harmony, typeof(ItemComponent), "DrawHUD", nameof(ContainerPrefix));
        Patch(harmony, typeof(ItemComponent), "AddToGUIUpdateList", nameof(ContainerPrefix));
        Patch(harmony, typeof(CharacterHUD), "AddToGUIUpdateList", nameof(HudPrefix));
        Patch(harmony, typeof(CharacterHealth), "DrawHUD", nameof(HudPrefix));
        Patch(harmony, typeof(CharacterHealth), "AddToGUIUpdateList", nameof(HealthListPrefix));
    }

    private static void Patch(Harmony harmony, Type type, string method, string prefix)
    {
        var target = AccessTools.Method(type, method) ?? throw new MissingMethodException(type.FullName, method);
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(VehicleCrewScreen), prefix));
    }

    internal static void UpdateOwner()
    {
        if (OwnsHud && GameMain.Instance != null)
        {
            if (!cursorOwned) { previousCursorVisible = GameMain.Instance.IsMouseVisible; cursorOwned = true; }
            GameMain.Instance.IsMouseVisible = VehicleCockpitInput.Cursor;

            GUI.HideCursor = !VehicleCockpitInput.Cursor;
        }
        else RestoreCursor();
        Character next = Character.Controlled is { IsDead: false, Removed: false } character &&
            VostokVehicleRiderComponent.TryGetSeat(character, out _, out _) ? character : null;
        if (ReferenceEquals(next, owner)) return;
        owner = next;
        if (owner == null) return;
        owner.SelectedCharacter = null;
        CharacterHealth.OpenHealthWindow = null;
        owner.Inventory?.ClearInventoryHighlights();
    }

    private static bool ContainerPrefix(ItemComponent __instance) => __instance is not ItemContainer || !OwnsWorld ||
        !VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item vehicle, out _) || !ReferenceEquals(__instance.Item, vehicle);

    private static bool HudPrefix() => !OwnsHud;

    private static bool HealthListPrefix(CharacterHealth __instance)
    {
        if (!OwnsHud) return true;
        if (!ReferenceEquals(__instance, Character.Controlled?.CharacterHealth) || GUI.DisableHUD) return false;
        GUIFrame holder = __instance.healthBarHolder;
        if (holder == null) return false;
        holder.RectTransform.AbsoluteOffset = HUDLayoutSettings.HealthBarArea.Location;
        holder.RectTransform.NonScaledSize = HUDLayoutSettings.HealthBarArea.Size;
        holder.RectTransform.ScreenSpaceOffset = Point.Zero;
        holder.Visible = true;
        holder.CanBeFocused = false;
        holder.AddToGUIUpdateList();
        return false;
    }

    private static void RestoreCursor()
    {
        if (cursorOwned && GameMain.Instance != null) GameMain.Instance.IsMouseVisible = previousCursorVisible;
        cursorOwned = false;
    }

    internal static void Reset() { RestoreCursor(); owner = null; }
}
