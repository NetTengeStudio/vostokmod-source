using System;
using Barotrauma;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleDesignatorHud
{
    private const float ShiftMetres = 5f;
    private static VehicleDesignatorView view;
    private static double pulseAt = double.NegativeInfinity;

    internal static void Pulse() => pulseAt = Timing.TotalTime;

    internal static void Dispose()
    {
        if (view != null) view.RectTransform.Parent = null;
        view = null; pulseAt = double.NegativeInfinity;
    }

    private static string T(string english, string russian) => VehicleClientSettings.Russian ? russian : english;

    internal static void AddToGUIUpdateList()
    {
        if (Screen.Selected != GameMain.GameScreen || GUI.DisableHUD || Character.Controlled is not { IsDead: false } me) return;
        if (VostokVehicleRiderComponent.IsSeated(me) || VehicleFireComputer.IsOpen) return;
        FireMission own = Own(me);
        VostokVehicleDesignatorComponent held = VostokVehicleDesignatorComponent.InHand(me);
        if (own == null && held == null) return;
        if (own != null) HandleKeys(own);
        view ??= new VehicleDesignatorView(new RectTransform(Vector2.One, GUI.Canvas));
        view.AddToGUIUpdateList(order: -90);
    }

    private static FireMission Own(Character me)
    {
        FireMission best = null;
        foreach (FireMission mission in VehicleFireSupport.Book.Missions)
            if (mission.Observer == me.ID && mission.Open && (best == null || mission.Changed > best.Changed)) best = mission;
        return best;
    }

    private static void HandleKeys(FireMission own)
    {
        if (DebugConsole.IsOpen || GUI.KeyboardDispatcher.Subscriber != null) return;
        if (VehicleClientSettings.CorrectLeft.IsHit()) VehicleFireSupportChannel.Correct(own.Id, new Vector2(-ShiftMetres * 100f, 0));
        if (VehicleClientSettings.CorrectRight.IsHit()) VehicleFireSupportChannel.Correct(own.Id, new Vector2(ShiftMetres * 100f, 0));
    }

    internal static void Draw(SpriteBatch batch)
    {
        if (Character.Controlled is not { IsDead: false } me || Screen.Selected?.Cam is not { } cam) return;
        float u = Math.Clamp(GUI.Scale, .7f, 1.65f) * VehicleClientSettings.HudScale;
        VostokVehicleDesignatorComponent held = VostokVehicleDesignatorComponent.InHand(me);
        FireMission own = Own(me);
        double now = Timing.TotalTime;

        if (held != null)
        {
            Vector2 at = PlayerInput.MousePosition;
            Vector2 world = cam.ScreenToWorld(at);
            float metres = Vector2.Distance(me.WorldPosition, world) / 100f;
            bool inRange = metres <= held.RangeMetres;
            float ready = held.Ready;
            Color color = !inRange ? new Color(230, 80, 60) : ready >= 1 ? new Color(120, 235, 150) : new Color(255, 200, 96);
            float flash = (float)Math.Clamp(1 - (now - pulseAt) / .35, 0, 1);
            float radius = (14 + 10 * flash) * u;
            VehicleHudPrimitives.Ring(batch, at, radius, color, Math.Max(1.5f, 1.5f * u));
            foreach (Vector2 d in new[] { Vector2.UnitX, -Vector2.UnitX, Vector2.UnitY, -Vector2.UnitY })
                VehicleHudPrimitives.Line(batch, at + d * (radius + 3 * u), at + d * (radius + 11 * u), color, Math.Max(1.5f, 1.5f * u));
            Text(batch, at + new Vector2(radius + 16 * u, -8 * u), $"{metres:0} m" + (inRange ? "" : T("  OUT OF RANGE", "  ДАЛЬНОСТЬ")), color, u);
            Rectangle bar = new((int)(at.X - radius), (int)(at.Y + radius + 6 * u), (int)(radius * 2), Math.Max(3, (int)(3 * u)));
            GUI.DrawRectangle(batch, bar, new Color(5, 9, 11, 200), isFilled: true);
            GUI.DrawRectangle(batch, new Rectangle(bar.X, bar.Y, (int)(bar.Width * ready), bar.Height), color, isFilled: true);
        }

        foreach (FireMission mission in VehicleFireSupport.Book.Missions)
        {
            if (mission.Observer != me.ID || !mission.Open) continue;
            Vector2 p = cam.WorldToScreen(mission.Aim);
            Color color = mission.State switch
            {
                FireMissionState.Requested => new Color(255, 200, 96),
                FireMissionState.Accepted => new Color(255, 200, 96),
                _ => new Color(120, 235, 150)
            };
            float s = 10 * u;
            VehicleHudPrimitives.Line(batch, p + new Vector2(-s, 0), p + new Vector2(s, 0), color, Math.Max(1.5f, 1.5f * u));
            VehicleHudPrimitives.Line(batch, p + new Vector2(0, -s), p + new Vector2(0, s), color, Math.Max(1.5f, 1.5f * u));
            VehicleHudPrimitives.Ring(batch, p, s * 1.6f, color, Math.Max(1, u));
            string state = mission.State switch
            {
                FireMissionState.Requested => T("WAITING FOR A BATTERY", "ЖДЁТ БАТАРЕЮ"),
                FireMissionState.Accepted => T("BATTERY LAYING", "БАТАРЕЯ НАВОДИТСЯ"),
                FireMissionState.Laid => T("BATTERY READY", "БАТАРЕЯ ГОТОВА"),
                _ => T($"FIRING  {mission.Fired}/{mission.Rounds}", $"ОГОНЬ  {mission.Fired}/{mission.Rounds}")
            };
            Text(batch, p + new Vector2(s * 1.8f, -s), $"#{mission.Id}  {state}", color, u);
            if (!mission.HasImpact) continue;
            Vector2 hit = cam.WorldToScreen(mission.LastImpact);
            Color splash = new(255, 130, 80);
            VehicleHudPrimitives.Ring(batch, hit, 7 * u, splash, Math.Max(1.5f, 1.5f * u));
            float direction = mission.Aim.X < me.WorldPosition.X ? -1f : 1f;
            float miss = mission.LastMiss(direction) / 100f;
            string word = Math.Abs(miss) < .5f ? T("ON TARGET", "В ЦЕЛЬ") : miss > 0 ? T($"OVER {miss:0} m", $"ПЕРЕЛЁТ {miss:0} м") : T($"SHORT {-miss:0} m", $"НЕДОЛЁТ {-miss:0} м");
            Text(batch, hit + new Vector2(10 * u, 4 * u), T("SPLASH  ", "РАЗРЫВ  ") + word, splash, u);
        }
        if (own != null)
        {
            Vector2 corner = new(GameMain.GraphicsWidth * .5f, GameMain.GraphicsHeight - 150 * u);
            Text(batch, corner - new Vector2(190 * u, 0),
                T($"[{VehicleClientSettings.CorrectLeft}] shift left   [{VehicleClientSettings.CorrectRight}] shift right   (5 m)",
                  $"[{VehicleClientSettings.CorrectLeft}] поправка влево   [{VehicleClientSettings.CorrectRight}] вправо   (5 м)"), new Color(190, 200, 192), u);
        }
    }

    private static void Text(SpriteBatch batch, Vector2 position, string text, Color color, float u)
    {
        position = new Vector2(MathF.Round(position.X), MathF.Round(position.Y));
        GUIStyle.SmallFont.DrawString(batch, text, position + Vector2.One, Color.Black * .8f, 0f, Vector2.Zero, u * .85f, SpriteEffects.None, 0f, forceUpperCase: ForceUpperCase.No);
        GUIStyle.SmallFont.DrawString(batch, text, position, color, 0f, Vector2.Zero, u * .85f, SpriteEffects.None, 0f, forceUpperCase: ForceUpperCase.No);
    }

    private sealed class VehicleDesignatorView : GUIComponent
    {
        internal VehicleDesignatorView(RectTransform rect) : base(null, rect) { CanBeFocused = false; }
        protected override void Draw(SpriteBatch spriteBatch) => VehicleDesignatorHud.Draw(spriteBatch);
    }
}
