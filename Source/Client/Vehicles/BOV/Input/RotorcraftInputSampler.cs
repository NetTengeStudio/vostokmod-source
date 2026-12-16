using Barotrauma;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Rotorcraft;

namespace Vostok.Vehicles;

internal static class RotorcraftInputSampler
{
    private static Item sampledVehicle;
    private static Character sampledOperator;
    private static bool unaugmented, gearDown = true;
    private static byte salvo;
    private static uint sequence;
    private static float ejectHeld, gearHeld;
    private static bool emergencyGear;
    internal const float EjectHoldSeconds = 1.2f, EmergencyGearHoldSeconds = 1.5f;

    internal static bool Flying(Item vehicle, out int seat)
        => VehicleRotorChannel.CanFly(vehicle, Character.Controlled, out seat);

    internal static bool TrySample(Item vehicle, RotorcraftRuntime runtime, out PilotInput input)
    {
        input = default;
        if (runtime.CinematicControlled || !Flying(vehicle, out _)) { sampledVehicle = null; sampledOperator = null; return false; }
        if (!ReferenceEquals(sampledVehicle, vehicle) || !ReferenceEquals(sampledOperator, Character.Controlled))
        {
            sampledVehicle = vehicle; sampledOperator = Character.Controlled;
            unaugmented = false; gearDown = runtime.GearDown; ejectHeld = gearHeld = 0f; salvo = runtime.Stores.Salvo;
            emergencyGear = false;
        }
        bool airborne = !runtime.Report.WeightOnWheels;
        if (runtime.State.Gear.EmergencyUsed) emergencyGear = false;
        input.GearDown = gearDown;
        input.EmergencyGear = emergencyGear;
        input.Unaugmented = unaugmented;
        input.Salvo = salvo;
        if (VehicleUiInput.KeyboardBlocked) { input.Hover = !unaugmented; return true; }
        input.Stick = (PlayerInput.KeyDown(InputType.Right) ? 1f : 0f) - (PlayerInput.KeyDown(InputType.Left) ? 1f : 0f);
        input.Collective = (PlayerInput.KeyDown(InputType.Up) ? 1f : 0f) - (PlayerInput.KeyDown(InputType.Down) ? 1f : 0f);
        input.Pedal = (VehicleClientSettings.PedalRight.IsDown() ? 1f : 0f) - (VehicleClientSettings.PedalLeft.IsDown() ? 1f : 0f);
        input.TurnAround = VehicleClientSettings.TurnAround.IsDown();
        bool brake = VehicleClientSettings.Brake.IsDown();
        input.Brake = brake && !airborne;
        if (VehicleClientSettings.LandingGear.IsHit() && (airborne || !gearDown)) gearDown = !gearDown;
        gearHeld = VehicleClientSettings.LandingGear.IsDown() ? gearHeld + (float)Timing.Step : 0f;
        if (gearHeld >= EmergencyGearHoldSeconds && !runtime.State.Gear.EmergencyUsed) { emergencyGear = true; gearDown = true; }
        input.GearDown = gearDown;
        input.EmergencyGear = emergencyGear;
        if (VehicleClientSettings.Stabilization.IsHit()) unaugmented = !unaugmented;
        input.Unaugmented = unaugmented;
        input.Hover = !unaugmented;
        Flying(vehicle, out int seat);
        if (seat == 0)
        {
            StoresSpec stores = runtime.Spec.Stores;
            if (VehicleClientSettings.Ammunition.IsHit() && stores.Has(StoreKind.Rockets))
            {
                salvo = (byte)((salvo + 1) % stores.SalvoSizes.Length);
                if (GameMain.NetworkMember != null) runtime.Stores.SalvoChoice.Request(salvo, sequence + 1, Character.Controlled.ID);
            }
            bool pointer = !VehicleUiInput.PointerBlocked;
            input.Rockets = pointer && PlayerInput.PrimaryMouseButtonHeld();
            input.Cannon = pointer && PlayerInput.SecondaryMouseButtonHeld() && !OperatorPresent(vehicle);
        }
        input.Salvo = salvo;
        return true;
    }

    internal static byte Salvo => salvo;

    private static bool OperatorPresent(Item vehicle) => VostokVehicleRiderComponent.Occupant(vehicle, 1) is { IsDead: false, IsIncapacitated: false };

    internal static bool EjectRequested(float dt)
    {
        ejectHeld = VehicleClientSettings.Eject.IsDown() && !VehicleUiInput.KeyboardBlocked ? ejectHeld + dt : 0f;
        if (ejectHeld < EjectHoldSeconds) return false;
        ejectHeld = float.NegativeInfinity;
        return true;
    }

    internal static float EjectProgress => ejectHeld > 0f ? ejectHeld / EjectHoldSeconds : 0f;

    internal static void SampleLocal(Item vehicle, RotorcraftRuntime runtime)
    {
        if (!TrySample(vehicle, runtime, out PilotInput input)) return;
        vehicle.GetComponent<VostokVehicleComponent>()?.AcceptRotorInput(Character.Controlled, ++sequence, in input);
    }

    internal static uint NextSequence() => ++sequence;
}
