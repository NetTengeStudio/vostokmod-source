using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Rotorcraft;
using Microsoft.Xna.Framework.Input;

namespace Vostok.Vehicles;

internal static class VehicleWeaponInputSender
{
    private static ushort activeItemId;
    private static OwnedSequence8 sequence;
    private static byte selectedMode;
    private static bool previousBDown;
    private static bool previousMouseDown;
    private static double nextAutomaticShot;

    internal static void Reset()
    {
        activeItemId = 0;
        sequence.Reset();
        previousBDown = false;
        previousMouseDown = false;
        nextAutomaticShot = 0;
    }

    internal static bool Request(Item item, byte mode, bool fire)
    {
        Character character = Character.Controlled;
        if (item?.body is not { Enabled: true } || character is not { IsDead: false } || mode > VostokVehicleWeaponComponent.Slots ||
            VostokVehicleRiderComponent.WeaponOperator(item) != character) return false;
        sbyte aim = VehicleGeometry.For(item).Gun.AimFromElevation(Plugin.GetLocalGunElevation(item.ID));
        if (GameMain.NetworkMember == null) return Plugin.AcceptLocalWeaponCommand(character, item.ID, mode, fire, aim);
        VehicleWeaponPacket packet = new(item.ID, sequence.Next(item.ID, character.ID), mode, fire, aim);
        VehicleWeaponChannel.Send(in packet);
        return true;
    }

    internal static void RequestStore(Item item, RotorcraftRuntime rotor, StoreSelection selection)
    {
        if (VostokVehicleRiderComponent.WeaponOperator(item) != Character.Controlled || !AircraftStores.Selectable(rotor.Spec.Stores, selection)) return;
        if (VehicleTacticalChannel.TrySend(item, VehicleTacticalCommand.SelectStore, (float)selection, out uint commandSequence) && GameMain.NetworkMember != null)
            rotor.Stores.SelectionChoice.Request((byte)selection, commandSequence, Character.Controlled.ID);
    }

    private static void StoreTrigger(Item item, RotorcraftRuntime rotor, bool beltKey, bool clicked)
    {
        StoresSpec stores = rotor.Spec.Stores;
        if (VehicleClientSettings.WeaponSelect.IsHit()) RequestStore(item, rotor, AircraftStores.Next(stores, rotor.Stores.DisplayedSelection));
        StoreSelection selected = rotor.Stores.DisplayedSelection;
        bool pointer = !VehicleUiInput.PointerBlocked;
        switch (selected)
        {
            case StoreSelection.Cannon:
                if (beltKey) VehicleTacticalChannel.Send(item, VehicleTacticalCommand.SelectBelt);
                if (pointer && PlayerInput.PrimaryMouseButtonHeld() && Timing.TotalTime >= nextAutomaticShot)
                {
                    nextAutomaticShot = Timing.TotalTime + VehicleTacticalState.TriggerLease * .4;
                    VehicleTacticalChannel.Send(item, VehicleTacticalCommand.Automatic);
                }
                break;
            case StoreSelection.Missiles:
                if (clicked) VehicleTacticalChannel.Send(item, VehicleTacticalCommand.Launcher);
                break;
            case StoreSelection.Rockets:
                if (pointer && PlayerInput.PrimaryMouseButtonHeld() && Timing.TotalTime >= nextAutomaticShot)
                {
                    nextAutomaticShot = Timing.TotalTime + AircraftStores.TriggerLease * .4;
                    VehicleTacticalChannel.Send(item, VehicleTacticalCommand.StoreTrigger);
                }
                break;
        }
    }

    internal static void Update(Item item, Controller gunner)
    {
        Character character = Character.Controlled;
        if (Screen.Selected != GameMain.GameScreen || item?.body is not { Enabled: true } ||
            character is not { IsDead: false } ||
            gunner?.User != character)
        {
            Reset();
            return;
        }
        if (VehicleUiInput.KeyboardBlocked)
        {
            previousBDown = VehicleClientSettings.Ammunition.IsDown();
            previousMouseDown = PlayerInput.PrimaryMouseButtonDown();
            return;
        }

        VostokVehicleWeaponComponent weapon = item.GetComponent<VostokVehicleWeaponComponent>();
        VehicleGeometry geometry = VehicleGeometry.For(item);
        bool bDown = VehicleClientSettings.Ammunition.IsDown();
        bool changed = bDown && !previousBDown;
        previousBDown = bDown;
        bool mouseDown = PlayerInput.PrimaryMouseButtonDown();
        bool clicked = !VehicleUiInput.PointerBlocked && mouseDown && !previousMouseDown;
        previousMouseDown = mouseDown;
        if (item.GetComponent<VostokVehicleComponent>()?.Rotor is { } rotor)
        {
            StoreTrigger(item, rotor, changed, clicked);
            return;
        }
        if (geometry.WeaponKind == VehicleWeaponKind.Automatic)
        {
            if (changed) VehicleTacticalChannel.Send(item, VehicleTacticalCommand.SelectBelt);
            if (PlayerInput.PrimaryMouseButtonHeld() && !VehicleUiInput.PointerBlocked && Timing.TotalTime >= nextAutomaticShot)
            {
                nextAutomaticShot = Timing.TotalTime + VehicleTacticalState.TriggerLease * .4;
                VehicleTacticalChannel.Send(item, VehicleTacticalCommand.Automatic);
            }
            return;
        }
        if (activeItemId != item.ID)
        {
            activeItemId = item.ID;
            selectedMode = VehiclePresentationChannel.TryGet(item.ID, out VehiclePresentationState state)
                ? state.WeaponMode
                : weapon?.CurrentMode ?? (byte)1;
            if (selectedMode == 0) selectedMode = weapon?.FirstLoadedMode() ?? 1;
        }
        if (changed) selectedMode = (byte)((selectedMode + 1) % (VostokVehicleWeaponComponent.Slots + 1));
        if (clicked && selectedMode == 0 && weapon?.FirstLoadedMode() is > 0 and var loaded)
        {
            selectedMode = loaded;
            changed = true;
        }

        bool fire = clicked && selectedMode != 0;
        if (!changed && !fire) { return; }
        if (!VehicleTurretAim.TrySample(item, gunner, out sbyte aim)) { aim = 0; }

        if (GameMain.NetworkMember == null)
        {
            Plugin.AcceptLocalWeaponCommand(character, item.ID, selectedMode, fire, aim);
        }
        else
        {
            VehicleWeaponPacket packet = new(item.ID, sequence.Next(item.ID, character.ID), selectedMode, fire, aim);
            VehicleWeaponChannel.Send(in packet);
        }
    }
}
