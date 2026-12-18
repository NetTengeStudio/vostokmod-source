using System;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using static Vostok.Vehicles.TruckDashboardCalibration;

namespace Vostok.Vehicles;

internal sealed class TruckDashboardControls : IDisposable
{
    // Same order as Switch.* nodes 10..16 in the exported BOV.
    private enum Part { Heater, Lights, Brake, Key, Door, Winch, Horn }
    private static readonly VehicleControl[] Keys =
    [
        VehicleClientSettings.Heater, VehicleClientSettings.Lamps, VehicleClientSettings.Parking,
        VehicleClientSettings.Ignition, VehicleClientSettings.Hatch, VehicleClientSettings.Smoke, VehicleClientSettings.Horn
    ];
    private readonly Vostok.Core.SoundCue click = new("Content/Sound/Meteo/relay.ogg");
    private readonly DashboardToggle[] toggles = new DashboardToggle[2];
    private readonly DashboardSpring[] stops = new DashboardSpring[7];
    private readonly double[] pressedUntil = new double[7], predictedUntil = new double[2];
    private readonly bool[] predicted = new bool[2];
    internal readonly float[] AngleOrTravel = new float[7], Heat = new float[15];
    private int hover = -1;
    private bool down, low, attached, previousDoor, previousWinch, seeded;
    private float lastDetent;
    private string hint, lastAction;
    private KeyOrMouse lastKey;

    public void Dispose() => click.Release();
    internal void Reset()
    {
        hover = -1;
        down = true;
        low = seeded = false;
        Array.Clear(stops);
        Array.Clear(toggles);
        Array.Clear(pressedUntil);
        Array.Clear(predictedUntil);
        Array.Clear(Heat);
        click.Stop();
    }

    internal static Rectangle ClampToScreen(Rectangle rect, int margin = 8)
    {
        int sw = GameMain.GraphicsWidth, sh = GameMain.GraphicsHeight;
        if (sw <= margin * 2 || sh <= margin * 2) return rect;
        int w = Math.Min(rect.Width, sw - margin * 2);
        int h = Math.Min(rect.Height, sh - margin * 2);
        int x = Math.Clamp(rect.X, margin, sw - w - margin);
        int y = Math.Clamp(rect.Y, margin, sh - h - margin);
        return new Rectangle(x, y, w, h);
    }

    internal void UpdateInput(Item owner, Rectangle dock, TruckDashboard4310 gpu)
    {
        bool held = PlayerInput.PrimaryMouseButtonDown(), pressed = held && !down;
        down = held;
        hover = -1;
        if (dock.IsEmpty || Vostok.Inv.InvUi.Active || VehicleUiInput.PointerBlocked || Cinematics.CinematicClient.BlocksInput ||
            Character.Controlled is not { AllowInput: true, IsDead: false, Removed: false, IsIncapacitated: false,
                IsRagdolled: false, CanInteract: true } driver || driver.Stun > 0 ||
            !VostokVehicleRiderComponent.TryGetSeat(driver, out Item current, out int seat) || current != owner || seat != 0 ||
            C4310Hatches.For(owner) is not { } doors) return;

        Vector2 mouse = PlayerInput.MousePosition;
        hover = gpu.Pick(mouse, dock);
        if (hover < 0 || !pressed || Keys[hover].IsDown()) return;
        var cab = doors.Cabin;
        if (hover < 2)
        {
            bool enabled = !(hover == 0 ? cab.Requested : cab.Lights);
            if (C4310HatchChannel.Switch(driver, doors, hover == 0 ? C4310Switch.Heater : C4310Switch.Lights, enabled))
            {
                predicted[hover] = enabled;
                predictedUntil[hover] = Timing.TotalTime + .32;
            }
            return;
        }
        pressedUntil[hover] = Timing.TotalTime + .095;
        switch ((Part)hover)
        {
            case Part.Brake: C4310HatchChannel.Switch(driver, doors, C4310Switch.Parking, !cab.Parking); break;
            case Part.Horn: C4310HatchChannel.Switch(driver, doors, C4310Switch.Horn, true); break;
            case Part.Door: C4310HatchChannel.Request(driver, doors, doors.InsideLeaf(seat), true, default); break;
            case Part.Key: VehicleIgnitionChannel.Request(owner, !owner.GetComponent<VostokVehicleComponent>().IgnitionOn); break;
            case Part.Winch:
                if (Screen.Selected?.Cam is { } cam) VehicleTowChannel.SendWinchToggle(owner, cam.ScreenToWorld(mouse));
                break;
        }
    }

    // The presentation packet carries rim speeds but no range bit. Only identify
    // a range near a matching, engaged ratio. Keep the last reading across shifts.
    private void ReadRange(VostokVehicleComponent truck, in Truck4310Signals s, ulong wheels)
    {
        var drive = truck.Spec.Drivetrain;
        float reduction = truck.Spec.Wheeled.LowRangeRatio;
        if (s.Stale || s.Gear is null or <= 0 || s.Rpm is null or <= 0 || reduction <= 1f) { low = false; return; }
        if (s.Rpm <= drive.IdleRpm * 1.08f || wheels == 0 || drive.SprocketRadius <= 0) return;
        float rim = 0f;
        for (int i = 0; i < WheelDriveline.Axles; i++)
            rim += MathF.Abs(WheelDriveline.Speed(wheels, i));
        rim /= WheelDriveline.Axles;
        if (rim < .5f) return;
        float direct = rim * drive.ForwardGearRatio(s.Gear.Value) * drive.FinalDrive * (30f / MathF.PI) / drive.SprocketRadius;
        float ratio = s.Rpm.Value / direct;
        float margin = MathF.Min(.12f, (reduction - 1f) * .35f);
        if (MathF.Abs(ratio - 1f) <= margin) low = false;
        else if (MathF.Abs(ratio - reduction) <= margin * reduction) low = true;
    }

    internal void Advance(Item owner, VostokVehicleComponent truck, in Truck4310Signals s, ulong wheels,
        VehicleIgnitionState ignition, float dt)
    {
        var cab = truck.Interaction.Cabin;
        bool open = truck.Interaction.Hatches is { } doors && doors.OpenMask != 0;
        bool starting = ignition == VehicleIgnitionState.Starting, running = ignition == VehicleIgnitionState.Running;
        bool oilWarning = starting || s.Engine || (running && s.LowOil);
        attached = false;
        foreach (var t in VehicleTowService.Tethers)
            if (t.BuiltIn && t.A == owner) { attached = true; break; }
        ReadRange(truck, in s, wheels);
        double now = Timing.TotalTime;
        if (seeded && previousDoor != open) pressedUntil[4] = now + .095;
        if (seeded && previousWinch != attached) pressedUntil[5] = now + .095;
        previousDoor = open;
        previousWinch = attached;
        for (int i = 0; i < 2; i++)
        {
            bool actual = i == 0 ? cab.Requested : cab.Lights;
            if (actual == predicted[i]) predictedUntil[i] = 0;
            bool target = now < predictedUntil[i] ? predicted[i] : actual;
            float travel = toggles[i].Step(target, dt, out bool snap);
            AngleOrTravel[i] = (1 - 2 * travel) * (47 * Radians);
            if (snap) click.Play(.33f);
        }
        float detent = starting ? 1.65f : running ? .91f : 0;
        if (seeded && detent != lastDetent) click.Play(.19f);
        lastDetent = detent;
        AngleOrTravel[3] = -stops[3].Step(detent, dt, 7.2f, .69f, .08f);
        for (int i = 2; i < 7; i++)
        {
            if (i == 3) continue;
            bool held = now < pressedUntil[i] || (hover == i && down) ||
                (i == 2 && cab.Parking) || (i == 6 && cab.Honking);
            AngleOrTravel[i] = -.005f * Math.Clamp(stops[i].Step(held ? 1 : 0, dt, 10.1f, .64f), -.09f, 1.09f);
        }
        bool cold = cab.Ready && float.IsFinite(cab.Temperature) && cab.Temperature < 0;
        ReadOnlySpan<bool> lit = [starting || running, cab.Lit, cab.Fan, low, cold,
            cab.Requested, attached, s.Brake, open, oilWarning, s.Fire, cab.Parking,
            oilWarning, s.LowFuel, s.Hot];
        for (int i = 0; i < lit.Length; i++)
            Heat[i] = DashboardFilament.Step(Heat[i], lit[i], starting, seeded ? dt : 1);
        seeded = true;
    }

    internal void Tooltip(SpriteBatch batch, VostokVehicleComponent truck, in Truck4310Signals s,
        VehicleIgnitionState ignition, float reveal)
    {
        if (hover < 0) return;
        bool starting = ignition == VehicleIgnitionState.Starting, running = ignition == VehicleIgnitionState.Running;
        var cab = truck.Interaction.Cabin;
        bool ru = VehicleClientSettings.Russian;
        string action = (Part)hover switch
        {
            Part.Heater => cab.Requested && !cab.Fan ? (ru ? "Печка · нет питания" : "Heater · no power") : (ru ? "Печка" : "Heater"),
            Part.Lights => cab.Lights && !cab.Lit ? (ru ? "Фары · ожидание" : "Lights · standby") : (ru ? "Фары" : "Lights"),
            Part.Brake => ru ? "Ручник" : "Parking brake",
            Part.Key => starting ? (ru ? "Стартер" : "Cranking") : running ? (ru ? "Заглушить" : "Stop engine") :
                s.Fuel == 0 ? (ru ? "Нет топлива" : "No fuel") : truck.Ignition.Retry ? (ru ? "Повторить пуск" : "Retry") : (ru ? "Пуск" : "Start"),
            Part.Door => ru ? "Дверь кабины" : "Cab door",
            Part.Winch => attached ? (ru ? "Отцепить трос" : "Unhook") : (ru ? "Зацепить трос" : "Hook winch"),
            _ => ru ? "Сигнал" : "Horn"
        };
        if (lastAction != action || lastKey != Keys[hover].Value)
        {
            lastAction = action;
            lastKey = Keys[hover].Value;
            hint = $"[{lastKey}]  {action}";
        }
        Vector2 cursor = PlayerInput.MousePosition;
        int w = (int)(210 * GUI.Scale), h = (int)(29 * GUI.Scale);
        Rectangle tooltip = ClampToScreen(new Rectangle((int)cursor.X - w / 2, (int)cursor.Y - h - 16, w, h));
        Plate(batch, tooltip, hint, reveal);
    }

    private static readonly Color Ivory = new(228, 223, 201);
    private static readonly Color Enamel = new(25, 27, 27), Steel = new(97, 98, 91);

    private static void Bezel(SpriteBatch batch, Rectangle rect, float reveal)
    {
        batch.Draw(GUI.WhiteTexture, rect, Steel * reveal);
        rect.Height--;
        batch.Draw(GUI.WhiteTexture, rect, Color.Black * reveal);
        rect.Inflate(-1, -1);
        batch.Draw(GUI.WhiteTexture, rect, Enamel * reveal);
    }

    internal static void Plate(SpriteBatch batch, Rectangle rect, string text, float reveal)
    {
        if (rect.Width < 6 || rect.Height < 5) return;
        Bezel(batch, rect, reveal);
        Letter(batch, rect, text, Ivory * reveal, .67f);
    }

    private static void Letter(SpriteBatch batch, Rectangle rect, string text, Color color, float height)
    {
        var font = GameSmallFont.Instance;
        Vector2 size = font.Measure(text, 1);
        float scale = MathF.Min(rect.Width * .91f / MathF.Max(1, size.X), rect.Height * height / MathF.Max(1, size.Y));
        Vector2 pos = new(MathF.Round(rect.X + (rect.Width - size.X * scale) * .5f),
            MathF.Round(rect.Y + (rect.Height - size.Y * scale) * .5f));
        font.Draw(batch, text, pos, color, scale);
    }
}
