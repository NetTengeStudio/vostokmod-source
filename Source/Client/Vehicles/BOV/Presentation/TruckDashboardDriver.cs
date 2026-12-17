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
    private Texture2D face, hands;
    private GraphicsDevice lastDevice;
    private string lastRoot;
    private bool failed;
    private Truck4310Motion needles;
    private object captionFont;
    private KeyOrMouse ignitionKey;
    private string startLabel, retryLabel, stopLabel;
    private bool captionRu;
    private int captionWidth;
    private float captionScale, gearAdvance;

    internal void Reset() => needles = default;

    internal void Prepare(GraphicsDevice device, string vehicleRoot)
    {
        if (device == null || device.IsDisposed) return;
        // The global VehicleCrewHud directory can refer to another package.
        // Our authored textures belong to Vostok, not whichever vehicle loaded last.
        string root = Vostok.Core.ModAssets.Root;
        bool embedded = !string.IsNullOrEmpty(root);
        if (!embedded) root = vehicleRoot;
        if (string.IsNullOrEmpty(root)) return;
        if (ReferenceEquals(device, lastDevice) && string.Equals(root, lastRoot, StringComparison.Ordinal)
            && (failed || (Live(face, device) && Live(hands, device)))) return;

        Dispose();
        lastDevice = device;
        lastRoot = root;
        string folder = embedded ? Path.Combine(root, "Content", "Vehicles", "UI", "Truck")
                                 : Path.Combine(root, "UI", "Truck");
        try
        {
            face = Read(device, Path.Combine(folder, "c4310.png"), 2048, 992);
            hands = Read(device, Path.Combine(folder, "c4310-hands.png"), 512, 192);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // A missing, corrupt or incompatible atlas cannot trigger disk I/O or
            // logging on every frame. Retry on package/device change or new view.
            Release(ref face); Release(ref hands);
            failed = true;
            Vostok.Core.ModLog.Error("BOV: C-4310 instrument set unavailable in " + folder + ": " + ex.Message);
        }
    }

    private static bool Live(Texture2D t, GraphicsDevice device) =>
        t is { IsDisposed: false } && !ReferenceEquals(t, TextureLoader.PlaceHolderTexture) &&
        ReferenceEquals(t.GraphicsDevice, device);

    private static Texture2D Read(GraphicsDevice device, string path, int width, int height)
    {
        using var stream = File.OpenRead(path);
        Texture2D t = TextureLoader.FromStream(stream, path, compress: false, handleExceptions: false);
        if (Live(t, device) && t.Width == width && t.Height == height) return t;
        Release(ref t);
        throw new InvalidDataException("Unexpected instrument atlas: " + path);
    }

    private static void Release(ref Texture2D texture)
    {
        if (texture is { IsDisposed: false } && !ReferenceEquals(texture, TextureLoader.PlaceHolderTexture)) texture.Dispose();
        texture = null;
    }

    public void Dispose()
    {
        Release(ref face); Release(ref hands);
        lastDevice = null; lastRoot = null; failed = false; captionFont = null; captionWidth = 0;
        Reset();
    }

    private static Truck4310Signals ReadSignals(Item owner, VostokVehicleComponent tracked)
    {
        float a = owner.body.Rotation;
        Vector2 axis = new(-MathF.Cos(a) * owner.body.Dir, -MathF.Sin(a) * owner.body.Dir);
        float speed = Vector2.Dot(owner.body.LinearVelocity, axis) * 3.6f;
        bool fire = VehicleMotionChannel.IsBurning(owner);
        var tank = owner.GetComponent<VostokVehicleFuelComponent>();
        if (GameMain.NetworkMember != null)
        {
            bool fresh = VehiclePresentationChannel.TryGet(owner.ID, out VehiclePresentationState remote);
            bool fault = VehicleModuleChannel.TryGet(owner.ID, out VehicleModuleState modules) &&
                         modules.Health(VehicleModuleId.Engine) < .35f;
            // Presentation uses 255 for both "full" and "no tank". Require the
            // component before interpreting this byte. Body speed is independent.
            return Truck4310Signals.Create(speed, fresh, remote.EngineRpm, remote.Gear, remote.Brake,
                fresh && tank != null, remote.FuelPercent / 255f, fresh ? remote.EngineTemperatureC : null,
                fault, fire, !fresh);
        }

        bool drive = Plugin.TryGetVehicleTelemetry(owner.ID, out VehicleTelemetry local);
        // Fraction clamps invalid save values. Reject invalid inputs before
        // evaluating it so corrupt data cannot light a false reserve warning.
        bool validTank = tank != null && float.IsFinite(tank.Fuel) && tank.Fuel >= 0f &&
                         float.IsFinite(tank.Capacity) && tank.Capacity > 0f;
        return Truck4310Signals.Create(speed, drive, local.EngineRpm, local.Gear, local.Brake > .5f,
            validTank, validTank ? tank.Fraction : float.NaN, tracked.EngineTemperatureC,
            tracked.Modules.Health(VehicleModuleId.Engine) < .35f, fire, false);
    }

    internal void Draw(SpriteBatch batch, Item owner, VostokVehicleComponent tracked, float reveal)
    {
        if (!float.IsFinite(reveal) || reveal <= 0f) return;
        int w = GameMain.GraphicsWidth, h = GameMain.GraphicsHeight;
        float scale = GUI.Scale * VehicleClientSettings.HudScale;
        int inv = HUDLayoutSettings.InventoryTopY;
        Rectangle dock = TruckDashboard4310.Layout(w, h, scale, inv);
        if (dock.Width <= 0 || dock.Height <= 0) return;
        bool russian = VehicleClientSettings.Russian;
        Truck4310Signals raw = ReadSignals(owner, tracked);
        Truck4310Signals shown = needles.Sample(in raw, Timing.TotalTime);
        float night = TruckDashboardCalibration.Night(WeatherService.Active, WeatherService.Sun.Altitude);
        if (Live(face, batch.GraphicsDevice) && Live(hands, batch.GraphicsDevice))
            TruckDashboard4310.Draw(batch, face, hands, dock, in shown, night, reveal, raw.LowFuel, raw.Hot);
        DrawStatus(batch, dock, in raw, russian, reveal, owner, tracked);
    }

    // Game feedback, deliberately outside the reproduction. "Brake" denotes an
    // applied service brake, never the (P) parking-brake or pneumatic lamps.
    private void DrawStatus(SpriteBatch batch, Rectangle dock, in Truck4310Signals raw, bool ru, float reveal,
        Item item, VostokVehicleComponent truck)
    {
        var font = GameSmallFont.Instance;
        // Recompute only when the actual HUD font or layout changes. Native
        // font sizes vary with DPI, even for the same instrument-panel width.
        var key = VehicleClientSettings.Ignition.Value;
        if (captionWidth != dock.Width || captionRu != ru || !ReferenceEquals(ignitionKey, key) ||
            !ReferenceEquals(GUIStyle.SmallFont.Value, captionFont))
        {
            captionWidth = dock.Width; captionRu = ru; captionFont = GUIStyle.SmallFont.Value;
            ignitionKey = key;
            startLabel = (ru ? "Пуск: " : "Start: ") + key;
            retryLabel = (ru ? "Повторить пуск: " : "Retry: ") + key;
            stopLabel = (ru ? "Заглушить: " : "Stop: ") + key;
            Vector2 gear = font.Measure(ru ? "КПП" : "GEAR", 1f);
            Vector2 brake = font.Measure(ru ? "Тормоз" : "Brake", 1f);
            Vector2 engine = font.Measure(ru ? "Двигатель" : "Engine fault", 1f);
            Vector2 fire = font.Measure(ru ? "Пожар" : "Fire", 1f);
            Vector2 missing = font.Measure(ru ? "Нет данных" : "Data missing", 1f);
            float line = MathF.Max(1f, MathF.Max(MathF.Max(gear.Y, brake.Y), MathF.Max(engine.Y, MathF.Max(fire.Y, missing.Y))));
            gearAdvance = gear.X + line * .45f;
            float widest = MathF.Max((gearAdvance + font.Measure("16", 1f).X) / .17f,
                MathF.Max(MathF.Max(brake.X / .17f, engine.X / .20f), MathF.Max(fire.X / .14f, missing.X / .21f)));
            widest = MathF.Max(widest, MathF.Max(font.Measure(retryLabel, 1f).X, font.Measure(ru ? "Нет топлива" : "No fuel", 1f).X) / .36f);
            captionScale = MathF.Min(TruckDashboardCalibration.CaptionScale(dock.Width),
                MathF.Min(dock.Width / MathF.Max(widest, 1f), (TruckDashboardCalibration.CaptionHeight(dock.Width) - 3) / line));
        }
        float scale = captionScale;
        var at = new Vector2(dock.X + 4f, dock.Bottom + 1f);
        Color text = new Color(228, 226, 204) * reveal;
        Color alert = new Color(255, 195, 139) * reveal;
        if (raw.Gear.HasValue)
        {
            Label(batch, font, at, ru ? "КПП" : "GEAR", text, scale);
            Label(batch, font, at + new Vector2(scale * gearAdvance, 0), GearText(raw.Gear.Value), text, scale);
        }
        if (raw.Brake) Label(batch, font, at + new Vector2(.19f * dock.Width, 0), ru ? "Тормоз" : "Brake", text, scale);
        if (raw.Engine) Label(batch, font, at + new Vector2(.38f * dock.Width, 0), ru ? "Двигатель" : "Engine fault", alert, scale);
        else if (!raw.Fire && !raw.Stale)
        {
            var state = VehicleIgnitionChannel.Presentation(item, truck.Ignition);
            var modules = GameMain.NetworkMember == null ? truck.Modules :
                VehicleModuleChannel.TryGet(item.ID, out var remote) ? remote : null;
            bool dead = modules?.Health(VehicleModuleId.Electrical) <= .08f;
            string label = state == VehicleIgnitionState.Running ? stopLabel :
                state == VehicleIgnitionState.Starting ? ru ? "Стартер…" : "Cranking…" :
                raw.Fuel == 0 ? ru ? "Нет топлива" : "No fuel" :
                dead ? ru ? "Нет питания" : "No power" : truck.Ignition.Retry ? retryLabel : startLabel;
            Label(batch, font, at + new Vector2(.38f * dock.Width, 0), label,
                dead || raw.Fuel == 0 || truck.Ignition.Retry ? alert : text, scale);
        }
        if (raw.Fire) Label(batch, font, at + new Vector2(.60f * dock.Width, 0), ru ? "Пожар" : "Fire", alert, scale);
        if (raw.Stale || !raw.Rpm.HasValue || !raw.Temperature.HasValue || !raw.Fuel.HasValue || !raw.Speed.HasValue)
            Label(batch, font, at + new Vector2(.76f * dock.Width, 0), ru ? "Нет данных" : "Data missing", alert, scale);
    }

    private static void Label(SpriteBatch batch, GameSmallFont font, Vector2 at, string text, Color color, float scale)
    {
        font.Draw(batch, text, at + Vector2.One, Color.Black * (color.A / 255f), scale);
        font.Draw(batch, text, at, color, scale);
    }

    private static string GearText(sbyte value) => value switch
    {
        < 0 => "R", 0 => "N", 1 => "1", 2 => "2", 3 => "3", 4 => "4", 5 => "5", 6 => "6",
        7 => "7", 8 => "8", 9 => "9", 10 => "10", 11 => "11", 12 => "12", 13 => "13",
        14 => "14", 15 => "15", 16 => "16", _ => "—"
    };
}
