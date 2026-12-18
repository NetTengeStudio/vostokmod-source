using System;
using System.IO;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Vostok.Weather;

namespace Vostok.Vehicles;

// Kept separate from the shared wheeled-vehicle presentation: this is only
// reached for bovc4310. All state is local to this HUD instance.
internal sealed class TruckDashboardDriver : IDisposable
{
    private TruckDashboard4310 model;
    private readonly TruckDashboardControls controls = new();
    private GraphicsDevice lastDevice;
    private string lastRoot;
    private bool failed;
    private Truck4310Motion needles;
    private Truck4310Signals signals;
    private VehicleIgnitionState ignition;
    private Rectangle dock;
    private double lastTime;

    internal void Reset()
    {
        needles = default;
        lastTime = double.NaN;
        dock = Rectangle.Empty;
        controls.Reset();
        model?.Reset();
    }

    private void DeviceResetting(object sender, EventArgs args) => Dispose();

    // InventoryTopY also reserves empty space for hidden slots. Only yield the
    // bottom of the screen to slots actually drawn across this driver's console.
    private static int InventoryTop(int width, int height, float scale)
    {
        if (Vostok.Inv.InvUi.Active) return HUDLayoutSettings.InventoryTopY;
        if (Character.Controlled?.Inventory is not CharacterInventory inv ||
            inv.visualSlots is not { } slots || slots.Length != inv.SlotTypes?.Length) return 0;
        var d = TruckDashboardCalibration.Dock(width, height, scale, 0);
        var bounds = TruckDashboard4310.Surround(new Rectangle(d.X, d.Y, d.Width, d.Height));
        int top = height;
        for (int i = 0; i < slots.Length; ++i)
        {
            var slot = slots[i];
            if (slot == null || slot.Disabled || !slot.Rect.Intersects(bounds) ||
                inv.GetItemAt(i) == null || inv.HideSlot(i)) continue;
            int limit = slot.EquipButtonRect.Top;
            top = Math.Min(top, limit > 0 ? Math.Min(slot.Rect.Top, limit) : slot.Rect.Top);
        }
        return top;
    }

    internal void Prepare(GraphicsDevice device, string vehicleRoot, Item owner, VostokVehicleComponent truck)
    {
        if (device == null || device.IsDisposed || owner.body == null || truck?.Interaction.Cabin is not { } cab) return;
        string root = Vostok.Core.ModAssets.Root;
        bool embedded = !string.IsNullOrEmpty(root);
        if (!embedded) root = vehicleRoot;
        if (string.IsNullOrEmpty(root)) return;
        if (!ReferenceEquals(device, lastDevice) || !string.Equals(lastRoot, root, StringComparison.Ordinal))
        {
            Dispose();
            lastDevice = device;
            lastRoot = root;
            device.DeviceResetting += DeviceResetting;
        }
        if (failed) return;
        try
        {
            int width = GameMain.GraphicsWidth, height = GameMain.GraphicsHeight;
            float scale = GUI.Scale * VehicleClientSettings.HudScale;
            var rect = TruckDashboardCalibration.Dock(width, height, scale, InventoryTop(width, height, scale));
            if (rect.Width <= 0 || rect.Height <= 0) { Reset(); return; }
            model ??= new TruckDashboard4310(device, embedded ? Path.Combine(root, "Content", "Vehicles") : root);
            // Pick the pose actually shown to the driver, then pose the new frame.
            controls.UpdateInput(owner, dock, model);
            dock = new Rectangle(rect.X, rect.Y, rect.Width, rect.Height);
            double now = Timing.TotalTime;
            float dt = double.IsFinite(lastTime) && now >= lastTime ? (float)(now - lastTime) : 1f;
            lastTime = now;
            ignition = VehicleIgnitionChannel.Presentation(owner, truck.Ignition);
            signals = ReadSignals(owner, truck, ignition, out ulong wheels, out ulong compression);
            var shown = needles.Sample(in signals, now, owner.body.Rotation);
            controls.Advance(owner, truck, in signals, wheels, ignition, dt);
            float stroke = 0;
            for (int i = 0; i < WheelDriveline.Axles; i++)
                stroke += TruckAxleFrame.Stroke(compression, i, truck.Spec.Suspension.RestLength, truck.Spec.Suspension.ProbeTravel);
            float night = TruckDashboardCalibration.Night(WeatherService.Active, WeatherService.Sun.Altitude);
            float supply = ignition == VehicleIgnitionState.Starting ? .76f : 1f;
            float flood = supply * (cab.Lit ? .18f + night * .98f : .07f + night * .17f);
            model.Render(dock, in shown, controls, night, flood, cab.Fan ? cab.DashboardLight : 0,
                stroke / WheelDriveline.Axles, dt);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            model?.Dispose();
            model = null;
            failed = true;
            Vostok.Core.ModLog.Error("BOV: K-4310 3D instruments unavailable: " + ex);
        }
    }

    public void Dispose()
    {
        if (lastDevice != null) lastDevice.DeviceResetting -= DeviceResetting;
        model?.Dispose();
        model = null;
        lastDevice = null;
        lastRoot = null;
        failed = false;
        controls.Dispose();
        Reset();
    }

    private static Truck4310Signals ReadSignals(Item owner, VostokVehicleComponent tracked, VehicleIgnitionState ignition, out ulong wheels, out ulong compression)
    {
        float a = owner.body.Rotation;
        Vector2 axis = new(-MathF.Cos(a) * owner.body.Dir, -MathF.Sin(a) * owner.body.Dir);
        float speed = Vector2.Dot(owner.body.LinearVelocity, axis) * 3.6f;
        bool fire = VehicleMotionChannel.IsBurning(owner);
        var tank = owner.GetComponent<VostokVehicleFuelComponent>();
        var cab = tracked.Interaction.Cabin;
        bool hasDrive;
        float rpm;
        sbyte gear;
        bool brake;
        bool hasFuel;
        float fuelFrac;
        float? engineC;
        float engineHealth, electricalHealth, brakeDemand;
        bool remoteMiss;

        if (GameMain.NetworkMember != null)
        {
            bool fresh = VehiclePresentationChannel.TryGet(owner.ID, out VehiclePresentationState remote);
            bool hasModules = VehicleModuleChannel.TryGet(owner.ID, out VehicleModuleState modules);
            engineHealth = hasModules ? modules.Health(VehicleModuleId.Engine) : 1f;
            electricalHealth = hasModules ? modules.Health(VehicleModuleId.Electrical) : 1f;
            compression = fresh ? remote.PackedCompressions : 0;
            wheels = fresh ? remote.WheelSpeeds : 0;
            hasDrive = fresh;
            rpm = remote.EngineRpm;
            gear = remote.Gear;
            brake = remote.Brake;
            brakeDemand = brake ? 1f : 0f;
            hasFuel = fresh && tank != null;
            fuelFrac = remote.FuelPercent / 255f;
            engineC = fresh ? remote.EngineTemperatureC : null;
            remoteMiss = !fresh;
        }
        else
        {
            bool drive = Plugin.TryGetVehicleTelemetry(owner.ID, out VehicleTelemetry local);
            bool validTank = tank != null && float.IsFinite(tank.Fuel) && tank.Fuel >= 0f &&
                             float.IsFinite(tank.Capacity) && tank.Capacity > 0f;
            compression = drive ? local.PackedCompressions : 0;
            wheels = drive ? local.WheelSpeeds : 0;
            hasDrive = drive;
            rpm = local.EngineRpm;
            gear = local.Gear;
            brakeDemand = Math.Clamp(local.Brake, 0f, 1f);
            brake = brakeDemand > .5f;
            electricalHealth = tracked.Modules.Health(VehicleModuleId.Electrical);
            hasFuel = validTank;
            fuelFrac = validTank ? tank.Fraction : float.NaN;
            engineC = tracked.EngineTemperatureC;
            engineHealth = tracked.Modules.Health(VehicleModuleId.Engine);
            remoteMiss = false;
        }

        if (ignition == VehicleIgnitionState.Off) rpm = 0f;
        bool running = ignition == VehicleIgnitionState.Running && rpm > 120f;
        bool starting = ignition == VehicleIgnitionState.Starting;
        bool parking = cab?.Parking == true;
        float tempC = engineC ?? 20f;

        // Dashboard estimates. The vehicle feed has no individual pressure or current senders.
        if (!hasDrive || !float.IsFinite(rpm))
            return Truck4310Signals.Create(speed, hasDrive, rpm, gear, brake, hasFuel, fuelFrac,
                engineC, engineHealth < .35f, fire, remoteMiss);

        // Oil pressure (0..10 kgf/cm²): driven by engine RPM, oil viscosity (temperature) and engine health.
        float viscosity = Math.Clamp(1.18f - (tempC - 20f) * 0.0032f, 0.72f, 1.25f);
        float oil = running
            ? Math.Clamp((1.35f + 4.35f * Math.Clamp((rpm - 500f) / 2100f, 0f, 1f)) * viscosity * Math.Clamp(engineHealth, 0.15f, 1f), 0.2f, 8.5f)
            : starting ? 1.1f * engineHealth : 0f;

        // Tyre/receiver air pressure (0..6 kgf/cm²) and dual-circuit brake air (0..10 kgf/cm²).
        float compressor = running ? Math.Clamp(0.85f + 0.15f * (rpm / 2200f), 0.85f, 1.05f) : 0.48f;
        float airReceiver = Math.Clamp(5.2f * compressor - (parking ? 0.35f : 0f) - 0.45f * brakeDemand, 0.5f, 5.8f);
        float brake1 = Math.Clamp(7.6f * compressor - 1.35f * brakeDemand, 1.0f, 8.4f);
        float brake2 = Math.Clamp(7.4f * compressor - (parking ? 1.25f : 0f) - 0.85f * brakeDemand, 1.0f, 8.2f);

        // Ammeter (-50..+50 A): starter draw, alternator charge vs headlights & cab heater load.
        float electricalLoad = (cab?.Lit == true ? 10f : 0f) + (cab?.Fan == true ? 8f : 0f)
            + (cab?.Honking == true ? 5f : 0f);
        float alternator = running ? 16f * Math.Clamp((rpm - 450f) / 1100f, .15f, 1.15f) * electricalHealth : 0f;
        float amps = Math.Clamp(alternator - electricalLoad - (starting ? 34f : 0f), -50f, 50f);

        return Truck4310Signals.Create(speed, hasDrive, rpm, gear, brake,
            hasFuel, fuelFrac, engineC, engineHealth < .35f, fire, remoteMiss,
            oil, airReceiver, brake1, brake2, amps);
    }

    internal void Draw(SpriteBatch batch, VostokVehicleComponent truck, float reveal)
    {
        if (dock.IsEmpty || model?.Picture is not { IsDisposed: false } picture || !float.IsFinite(reveal) || reveal <= 0f) return;
        reveal = MathF.Min(1, reveal);
        batch.Draw(picture, TruckDashboard4310.Surround(dock), Color.White * reveal);
        controls.Tooltip(batch, truck, in signals, ignition, reveal);
    }
}
