using System;
using System.IO;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal sealed class TruckDashboardView : GUIComponent, IDisposable
{
    private readonly TruckMotion motion = new();
    private readonly TruckDashboardDriver civilian = new();
    private Item owner;
    private int seat;
    private Texture2D panel, parts, white;
    private bool russian, warned;
    private string directory;
    private sbyte gear;
    private string passengerText;
    private KeyOrMouse heaterKey, exitKey;
    private int shownTemperature, shownSeat;
    private byte shownFlags;
    private bool shownRussian;

    private void DrawPassenger(SpriteBatch batch, C4310Cabin cab, float reveal)
    {
        if (cab == null || reveal <= 0f) return;
        bool ru = VehicleClientSettings.Russian;
        int temp = cab.Ready && float.IsFinite(cab.Temperature) ? (int)MathF.Round(cab.Temperature) : int.MinValue;
        if (passengerText == null || shownSeat != seat || shownRussian != ru || shownFlags != cab.Flags ||
            shownTemperature != temp || heaterKey != VehicleClientSettings.Heater.Value || exitKey != VehicleClientSettings.Exit.Value)
        {
            shownSeat = seat; shownRussian = ru; shownFlags = cab.Flags; shownTemperature = temp;
            heaterKey = VehicleClientSettings.Heater.Value; exitKey = VehicleClientSettings.Exit.Value;
            string state = cab.Fan ? (ru ? "обдув" : "on") : cab.Requested ? (ru ? "нет питания" : "no power") : (ru ? "выкл" : "off");
            string degrees = temp == int.MinValue ? "—" : $"{temp} °C";
            string place = seat < 2 ? (ru ? $"К-4310   {degrees}   [{heaterKey}] Печка  {state}" : $"C-4310   {degrees}   [{heaterKey}] Heater  {state}")
                : (ru ? "К-4310   Кузов" : "C-4310   Body");
            passengerText = place + (ru ? $"    [{exitKey}] Выйти" : $"    [{exitKey}] Exit");
        }
        Rectangle r = TruckDashboardControls.ClampToScreen(TruckDashboard.Layout(GameMain.GraphicsWidth, GameMain.GraphicsHeight,
            GUI.Scale * VehicleClientSettings.HudScale, HUDLayoutSettings.InventoryTopY, false));
        TruckDashboardControls.Plate(batch, r, passengerText, reveal);
    }

    internal TruckDashboardView(RectTransform rect) : base(null, rect) { CanBeFocused = false; }
    internal void Prepare(Item item, int station, string modDirectory)
    {
        if (owner != item || seat != station) { motion.Dispose(); civilian.Reset(); owner = item; seat = station; }
        if (item.Prefab.Identifier == "bovc4310" &&
            item.GetComponent<VostokVehicleComponent>() is { } truck && truck.Spec.Geometry.Seats[station].Role == VehicleSeatRole.Driver)
        {
            civilian.Prepare(GameMain.Instance?.GraphicsDevice, modDirectory, item, truck);
        }
        directory = modDirectory;
        if (!motion.Start() && !warned) { warned = true; Vostok.Core.ModLog.Error("BOV: Vostok MotionBridge v1 is unavailable; truck instruments are shown without animation."); }
    }

    internal void ReleaseOwner() { motion.Dispose(); civilian.Reset(); owner = null; }

    protected override void Draw(SpriteBatch batch)
    {
        if (Screen.Selected != GameMain.GameScreen || GUI.DisableHUD || !VehicleCrewScreen.OwnsWorld ||
            owner is not { Removed: false, Condition: > 0, body: { Enabled: true } } ||
            Character.Controlled is not { IsDead: false, Removed: false } character ||
            !VostokVehicleRiderComponent.TryGetSeat(character, out Item seated, out int station) || seated != owner || station != seat) return;
        if (owner.Prefab.Identifier == "bovc4310")
        {
            var truck = owner.GetComponent<VostokVehicleComponent>();
            if (truck == null) return;
            if (truck.Spec.Geometry.Seats[seat].Role == VehicleSeatRole.Driver)
                civilian.Draw(batch, truck, motion.Value(0));
            else DrawPassenger(batch, truck.Interaction.Cabin, motion.Value(0));
            return;
        }
        if (VehicleHudPrimitives.Initialize(batch.GraphicsDevice) is { } error) Vostok.Core.ModLog.Error(error);
        Ensure(batch.GraphicsDevice);
        if (panel == null || parts == null) return;
        var tracked = owner.GetComponent<VostokVehicleComponent>();
        bool driver = tracked.Spec.Geometry.Seats[seat].Role == VehicleSeatRole.Driver;
        TruckDashboardState state = new() { Driver = driver, Russian = VehicleClientSettings.Russian };
        float angle = owner.body.Rotation;
        state.Speed = MathF.Abs(Vector2.Dot(owner.body.LinearVelocity, new Vector2(-MathF.Cos(angle) * owner.body.Dir, -MathF.Sin(angle) * owner.body.Dir))) * 3.6f;
        bool brake;
        if (GameMain.NetworkMember != null)
        {
            if (VehiclePresentationChannel.TryGet(owner.ID, out VehiclePresentationState remote))
            { state.Rpm = remote.EngineRpm; state.Fuel = remote.FuelPercent / 255f; state.Temperature = remote.EngineTemperatureC; state.Gear = remote.Gear; brake = remote.Brake; }
            else { state.Warnings |= TruckWarnings.Stale; brake = false; }
        }
        else
        {
            Plugin.TryGetVehicleTelemetry(owner.ID, out VehicleTelemetry local);
            state.Rpm = local.EngineRpm; state.Gear = local.Gear; brake = local.Brake > .5f;
            state.Fuel = owner.GetComponent<VostokVehicleFuelComponent>()?.Fraction ?? 0f;
            state.Temperature = tracked.EngineTemperatureC;
        }
        if (brake) state.Warnings |= TruckWarnings.Brake;
        if (state.Fuel < TruckDashboard.FuelReserve && (state.Warnings & TruckWarnings.Stale) == 0) state.Warnings |= TruckWarnings.Fuel;
        if (state.Temperature > TruckDashboard.HotTemperature) state.Warnings |= TruckWarnings.Hot;
        VehicleModuleState modules = GameMain.NetworkMember != null && VehicleModuleChannel.TryGet(owner.ID, out VehicleModuleState received) ? received : tracked.Modules;
        if (modules.Health(VehicleModuleId.Engine) < .35f) state.Warnings |= TruckWarnings.Engine;
        if (VehicleMotionChannel.IsBurning(owner)) state.Warnings |= TruckWarnings.Fire;
        if (gear != state.Gear) { gear = state.Gear; motion.Kick(6, -12f); }
        motion.Set(1, state.Speed); motion.Set(2, state.Rpm); motion.Set(3, state.Fuel, 1); motion.Set(4, state.Temperature, 1);
        motion.Set(5, state.Warnings != TruckWarnings.None ? 1f : 0f, 2); motion.Set(6, 1f, 2);
        state.Speed = motion.Value(1); state.Rpm = motion.Value(2); state.Fuel = motion.Value(3); state.Temperature = motion.Value(4);
        state.Reveal = motion.Value(0); state.Warning = motion.Value(5); state.GearMotion = motion.Value(6);
        Rectangle dock = TruckDashboard.Layout(GameMain.GraphicsWidth, GameMain.GraphicsHeight, GUI.Scale * VehicleClientSettings.HudScale,
            HUDLayoutSettings.InventoryTopY, driver);
        TruckDashboard.Draw(batch, panel, parts, white, GameSmallFont.Instance, dock, in state);
    }

    private void Ensure(GraphicsDevice device)
    {
        bool ru = VehicleClientSettings.Russian;
        if (panel is { IsDisposed: false } && panel.GraphicsDevice == device && ru == russian) return;
        panel?.Dispose(); parts?.Dispose(); white?.Dispose(); panel = parts = white = null; russian = ru;
        string path = Path.Combine(directory, "UI", "Truck", ru ? "panel-ru.png" : "panel-en.png");
        if (!File.Exists(path)) { Vostok.Core.ModLog.Error("BOV: missing truck instrument panel: " + path); return; }
        string partsPath = Path.Combine(directory, "UI", "Truck", "parts.png");
        if (!File.Exists(partsPath)) { Vostok.Core.ModLog.Error("BOV: missing truck instrument parts: " + partsPath); return; }
        panel = TextureLoader.FromFile(path);
        parts = TextureLoader.FromFile(partsPath);
        white = new Texture2D(device, 1, 1); white.SetData(new[] { Color.White });
    }

    public void Dispose() { ReleaseOwner(); civilian.Dispose(); panel?.Dispose(); parts?.Dispose(); white?.Dispose(); panel = parts = white = null; RectTransform.Parent = null; }
}
