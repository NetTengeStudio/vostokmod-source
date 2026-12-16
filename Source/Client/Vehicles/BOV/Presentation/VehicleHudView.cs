using System;
using Barotrauma;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal sealed partial class VehicleHudView : GUIComponent
{
    internal const int BaseWidth = 1060, BaseHeight = 260;
    private static readonly Vector2[] Circle = CreateCircle();
    private static readonly string[] SpeedTicks = CreateSpeedTicks();
    private static readonly Rectangle ApIcon = new(0, 256, 64, 128), HeIcon = new(64, 256, 64, 128);
    private static readonly Color Back = new(5, 9, 11, 230);
    private static readonly Color Amber = new(228, 182, 85), Text = new(238, 237, 219);
    private static readonly Color Muted = new(142, 152, 145), Good = new(73, 205, 108);
    private static readonly Color Warn = new(235, 169, 55), Bad = new(220, 64, 51);
    private static readonly Color FrameBorder = new(34, 62, 54);
    private static readonly Color SubBorder = new(26, 48, 42);
    private static readonly Color AccentCyan = new(65, 185, 145);
    private static readonly Color HeaderBg = new(14, 24, 28);
    private static readonly Color SubPanelBg = new(11, 18, 22);

    private static readonly VehicleModuleId[][] ModuleColumns =
    [
        [ VehicleModuleId.HullFront, VehicleModuleId.HullSide, VehicleModuleId.HullRear, VehicleModuleId.Turret, VehicleModuleId.Hatch ],
        [ VehicleModuleId.GunBarrel, VehicleModuleId.GunMantlet, VehicleModuleId.AmmunitionRack, VehicleModuleId.Optics, VehicleModuleId.Radio ],
        [ VehicleModuleId.Engine, VehicleModuleId.Transmission, VehicleModuleId.FuelTank, VehicleModuleId.Electrical, VehicleModuleId.RoadWheels ],
        [ VehicleModuleId.LeftTrack, VehicleModuleId.RightTrack, VehicleModuleId.Driver, VehicleModuleId.Gunner, VehicleModuleId.Commander ]
    ];

    private static readonly string[] ColumnTitlesRu = [ "БРОНЯ", "ВООРУЖЕНИЕ", "СИЛОВАЯ", "ХОД / ЭКИПАЖ" ];
    private static readonly string[] ColumnTitlesEn = [ "ARMOR", "ARMAMENT", "POWER", "RUNNING GEAR" ];

    private VehicleHudSnapshot state;
    private VehicleHudLabels labels;
    private Texture2D atlas;
    private int screenW, screenH, inventoryTop;
    private float guiScale;
    private readonly VehicleHudAnimation animation = new();
    private ushort vehicleId;
    private bool shown;
    internal bool HasVisiblePresentation => vehicleId != 0 && (shown || animation.Opacity > .01f);
    internal void SetShown(bool value) => shown = value;
    internal void ReleaseOwner() { vehicleId = 0; shown = false; animation.ReleaseOwner(); }

    internal VehicleHudView(RectTransform rect) : base(null, rect)
    { CanBeFocused = false; RectTransform.AbsoluteOffset = new Point(0, -8); }

    private readonly GameCrewSilhouette silhouette = new();

    internal void Prepare(ushort id, in VehicleHudSnapshot snapshot, in VehicleHudLabels strings, Texture2D texture, Core.VehicleGeometry geometry)
    { vehicleId = id; state = snapshot; labels = strings; atlas = texture; silhouette.VehicleId = id; silhouette.Geometry = geometry; UpdateLayout(); PrepareMaintenance(); }

    private static int ClearOfInventory(int height, int inventoryTop) =>
        inventoryTop > height / 3 && inventoryTop < height ? height - inventoryTop + HUDLayoutSettings.Padding : 0;

    private void UpdateLayout()
    {
        int w = GameMain.GraphicsWidth, h = GameMain.GraphicsHeight;
        float scale = Math.Clamp(GUI.Scale, 0.7f, 1.65f) * VehicleClientSettings.HudScale;
        int inventory = HUDLayoutSettings.InventoryTopY;
        if (w == screenW && h == screenH && inventory == inventoryTop && MathF.Abs(scale - guiScale) < 0.001f) { return; }
        inventoryTop = inventory;
        screenW = w; screenH = h; guiScale = scale;
        float fit = Math.Clamp(MathF.Min(scale, MathF.Min((w - 340f) / BaseWidth, h / 900f)), .48f, 1.45f);
        RectTransform.NonScaledSize = new Point((int)(BaseWidth * fit), (int)(BaseHeight * fit));
        RectTransform.AbsoluteOffset = new Point(0, -Math.Max(Math.Max(86, (int)(98f * fit)), ClearOfInventory(h, inventory)));
    }

    protected override void Draw(SpriteBatch sb)
    {
        if (Screen.Selected != GameMain.GameScreen || GUI.DisableHUD ||
            Character.Controlled is not { IsDead: false } observer) return;
        if (VostokVehicleRiderComponent.IsSeated(observer) && !VehicleCrewScreen.OwnsWorld) return;
        Rectangle dock = RectTransform.Rect;
        if (dock.Width < 1 || dock.Height < 1) { return; }
        animation.Advance(vehicleId, in state, Timing.TotalTime, shown);

        float u = dock.Width / (float)BaseWidth;
        float opacity = animation.Opacity;
        if (opacity <= 0.005f) return;

        GUI.DrawRectangle(sb, dock, Back * opacity, isFilled: true);
        GUI.DrawRectangle(sb, dock, FrameBorder * opacity, isFilled: false);

        int bracket = (int)(12 * u);
        Color bracketColor = AccentCyan * opacity;
        VehicleHudPrimitives.Line(sb, new Vector2(dock.X, dock.Y), new Vector2(dock.X + bracket, dock.Y), bracketColor, 2 * u);
        VehicleHudPrimitives.Line(sb, new Vector2(dock.X, dock.Y), new Vector2(dock.X, dock.Y + bracket), bracketColor, 2 * u);
        VehicleHudPrimitives.Line(sb, new Vector2(dock.Right, dock.Y), new Vector2(dock.Right - bracket, dock.Y), bracketColor, 2 * u);
        VehicleHudPrimitives.Line(sb, new Vector2(dock.Right, dock.Y), new Vector2(dock.Right, dock.Y + bracket), bracketColor, 2 * u);
        VehicleHudPrimitives.Line(sb, new Vector2(dock.X, dock.Bottom), new Vector2(dock.X + bracket, dock.Bottom), bracketColor, 2 * u);
        VehicleHudPrimitives.Line(sb, new Vector2(dock.X, dock.Bottom), new Vector2(dock.X, dock.Bottom - bracket), bracketColor, 2 * u);
        VehicleHudPrimitives.Line(sb, new Vector2(dock.Right, dock.Bottom), new Vector2(dock.Right - bracket, dock.Bottom), bracketColor, 2 * u);
        VehicleHudPrimitives.Line(sb, new Vector2(dock.Right, dock.Bottom), new Vector2(dock.Right, dock.Bottom - bracket), bracketColor, 2 * u);

        Rectangle headerRect = new(dock.X + 2, dock.Y + 2, dock.Width - 4, (int)(22 * u));
        GUI.DrawRectangle(sb, headerRect, HeaderBg * opacity, isFilled: true);
        VehicleHudPrimitives.Line(sb, new Vector2(dock.X + 2, dock.Y + 24 * u), new Vector2(dock.Right - 2, dock.Y + 24 * u), SubBorder * opacity, 1.5f * u);

        bool ru = VehicleClientSettings.Russian;
        string model = ru ? state.Vehicle.TitleRu : state.Vehicle.Title;
        string headerTitle = (ru ? "БОРТОВОЙ ТЕРМИНАЛ ОБСЛУЖИВАНИЯ — " : "FIELD MAINTENANCE TERMINAL — ") + model;
        DrawText(sb, new Vector2(dock.X + 12 * u, dock.Y + 5 * u), headerTitle, AccentCyan * opacity, u * 0.78f);

        string hullText = (ru ? "КОРПУС: " : "HULL: ") + VehicleCrewHudCache.FormatFuelPercent(animation.Hull);
        DrawCenteredText(sb, new Vector2(dock.X + dock.Width * 0.5f, dock.Y + 11 * u), hullText, Health(animation.Hull), u * 0.85f);

        string rightHeader = (ru ? "ДВС: " : "ENG: ") + VehicleCrewHudCache.Temperature(state.EngineTemperatureC) + "   " +
                             (ru ? "ТОПЛИВО: " : "FUEL: ") + VehicleCrewHudCache.FormatFuelPercent(animation.Fuel);
        DrawTextRight(sb, new Vector2(dock.Right - 12 * u, dock.Y + 5 * u), rightHeader, Text * opacity, u * 0.78f);

        Rectangle leftBox = new(dock.X + (int)(8 * u), dock.Y + (int)(28 * u), (int)(212 * u), (int)(200 * u));
        GUI.DrawRectangle(sb, leftBox, SubPanelBg * opacity, isFilled: true);
        GUI.DrawRectangle(sb, leftBox, SubBorder * opacity, isFilled: false);
        DrawLeftPanel(sb, leftBox, u, ru);

        Rectangle centerBox = new(dock.X + (int)(226 * u), dock.Y + (int)(28 * u), (int)(398 * u), (int)(200 * u));
        GUI.DrawRectangle(sb, centerBox, SubPanelBg * opacity, isFilled: true);
        GUI.DrawRectangle(sb, centerBox, SubBorder * opacity, isFilled: false);
        DrawCenterPanel(sb, centerBox, u, ru);

        Rectangle rightBox = new(dock.X + (int)(630 * u), dock.Y + (int)(28 * u), (int)(422 * u), (int)(200 * u));
        GUI.DrawRectangle(sb, rightBox, SubPanelBg * opacity, isFilled: true);
        GUI.DrawRectangle(sb, rightBox, SubBorder * opacity, isFilled: false);
        DrawRightPanel(sb, rightBox, u, ru);
        DrawMaintenance(sb, rightBox, u, ru);
    }

    private void DrawLeftPanel(SpriteBatch sb, Rectangle box, float u, bool ru)
    {
        string title = ru ? "СИЛОВАЯ УСТАНОВКА" : "POWERTRAIN";
        DrawText(sb, new Vector2(box.X + 10 * u, box.Y + 6 * u), title, Amber * animation.Opacity, u * 0.74f);

        Vector2 speedCenter = new(box.X + 54 * u, box.Y + 54 * u);
        Dial(sb, speedCenter, 32 * u, MathF.Abs(animation.Speed) / state.DialMaxSpeedKmh, Amber, true, u);
        DrawCenteredText(sb, speedCenter + new Vector2(0, -6 * u), VehicleCrewHudCache.FormatSpeedKmh(animation.Speed), Text, u * 0.85f);
        DrawPair(sb, speedCenter + new Vector2(0, 16 * u), ru ? "КПП: " : "GEAR: ", VehicleCrewHudCache.FormatGear(state.Gear),
            Color.Lerp(Amber, Text, animation.GearPulse) * animation.Opacity, u * 0.75f, centered: true);

        Vector2 rpmCenter = new(box.X + 154 * u, box.Y + 54 * u);
        Dial(sb, rpmCenter, 32 * u, animation.Rpm / state.RedlineRpm, animation.Rpm > state.RedlineRpm * .9f ? Bad : Good, false, u);
        DrawCenteredText(sb, rpmCenter + new Vector2(0, -6 * u), VehicleCrewHudCache.FormatRpm(animation.Rpm), Text, u * 0.85f);

        DrawLabeledBar(sb, box.X + 12 * u, box.Y + 104 * u, 130 * u, labels.Fuel, animation.Fuel, u);
        DrawLabeledBar(sb, box.X + 12 * u, box.Y + 132 * u, 130 * u, labels.Hull, animation.Hull, u);

        DrawPair(sb, new Vector2(box.X + 12 * u, box.Y + 166 * u), ru ? "ДВС: " : "ENG: ", VehicleCrewHudCache.Temperature(state.EngineTemperatureC),
            state.EngineTemperatureC > 105f ? Bad * animation.Opacity : Text * (0.85f * animation.Opacity), u * 0.72f);
        DrawPair(sb, new Vector2(box.X + 115 * u, box.Y + 166 * u), ru ? "ОРУД: " : "GUN: ", VehicleCrewHudCache.Temperature(state.BarrelTemperatureC),
            state.BarrelTemperatureC > 180f ? Bad * animation.Opacity : Text * (0.85f * animation.Opacity), u * 0.72f);
    }

    private void DrawCenterPanel(SpriteBatch sb, Rectangle box, float u, bool ru)
    {
        string title = ru ? "КОМПОНОВКА И ЭКИПАЖ" : "LAYOUT & CREW";
        DrawText(sb, new Vector2(box.X + 10 * u, box.Y + 6 * u), title, Amber * animation.Opacity, u * 0.74f);

        silhouette.Draw(sb, new Vector2(box.X + 10 * u, box.Y + 30 * u), new Vector2(378, 110) * u, in state, animation, new Color(100, 205, 125) * animation.Opacity, out Vector2 center, out float s);

        if (state.Zones != null)
        {
            for (int i = 0; i < state.Zones.Length; i++)
            {
                ref readonly VehicleHitZone zone = ref state.Zones[i];
                if (zone.Module is VehicleModuleId.LeftTrack or VehicleModuleId.RightTrack) continue;
                float hp = animation.ModuleHealth(zone.Module);
                if (hp >= 0.90f) continue;
                Vector2 local = new(-zone.Bounds.Center.X, zone.Bounds.Center.Y);
                if (zone.Module == VehicleModuleId.GunBarrel) local = state.Vehicle.BarrelMidpoint(animation.Elevation);
                Vector2 point = silhouette.Project(center, local, s, in state, zone.Module);
                Color color = animation.ModuleColor(zone.Module);
                Arc(sb, point, 3.5f * u, 0, 96, Back, 4 * u);
                Arc(sb, point, 3.5f * u, 0, 96, color, 1.8f * u);
                if (hp < 0.35f)
                {
                    float pulse = 4.2f + 1.6f * MathF.Sin((float)Timing.TotalTime * 7f);
                    Arc(sb, point, pulse * u, 0, 96, Bad * 0.85f, 1.2f * u);
                }
            }
        }

        float trackW = 110 * u;
        float leftHp = animation.ModuleHealth(VehicleModuleId.LeftTrack);
        float rightHp = animation.ModuleHealth(VehicleModuleId.RightTrack);
        DrawTrackRow(sb, box.X + 32 * u, box.Y + 115 * u, trackW, ru ? "Л.ГУС" : "L.TRK", leftHp, u);
        DrawTrackRow(sb, box.X + 218 * u, box.Y + 115 * u, trackW, ru ? "П.ГУС" : "R.TRK", rightHp, u);

        if (labels.Driver.Length > 0) CrewCard(sb, box.X + 14 * u, box.Y + 146 * u, 118 * u, 0, labels.Driver, state.Driver, u);
        if (labels.Gunner.Length > 0) CrewCard(sb, box.X + 140 * u, box.Y + 146 * u, 118 * u, 1, labels.Gunner, state.Gunner, u);
        if (labels.Commander.Length > 0) CrewCard(sb, box.X + 266 * u, box.Y + 146 * u, 118 * u, 2, labels.Commander, state.Commander, u);
    }

    private void DrawRightPanel(SpriteBatch sb, Rectangle box, float u, bool ru)
    {
        string title = ru ? "ДИАГНОСТИКА СИСТЕМ (20 МОДУЛЕЙ)" : "SYSTEMS DIAGNOSTICS (20 MODULES)";
        DrawText(sb, new Vector2(box.X + 10 * u, box.Y + 6 * u), title, Amber * animation.Opacity, u * 0.74f);

        string[] titles = ru ? ColumnTitlesRu : ColumnTitlesEn;
        float colWidth = 98 * u;
        float startX = box.X + 10 * u;
        float startY = box.Y + 28 * u;

        for (int col = 0; col < 4; col++)
        {
            float cx = startX + col * (colWidth + 4 * u);
            DrawText(sb, new Vector2(cx, startY), titles[col], AccentCyan * (0.85f * animation.Opacity), u * 0.68f);

            VehicleModuleId[] modules = ModuleColumns[col];
            for (int row = 0; row < modules.Length; row++)
            {
                VehicleModuleId id = modules[row];
                float my = startY + 16 * u + row * 22 * u;
                float hp = animation.ModuleHealth(id);
                Color color = animation.ModuleColor(id);

                DrawText(sb, new Vector2(cx, my), VehicleHudModuleLabels.Code(id), Text * (0.88f * animation.Opacity), u * 0.68f);

                Vector2 barStart = new(cx + 28 * u, my + 6 * u);
                Vector2 barEnd = new(cx + 66 * u, my + 6 * u);
                VehicleHudPrimitives.Line(sb, barStart, barEnd, Back * animation.Opacity, 3 * u);
                float fill = Math.Clamp(hp, 0f, 1f) * (38 * u);
                if (fill > 0.5f)
                    VehicleHudPrimitives.Line(sb, barStart, new Vector2(barStart.X + fill, barStart.Y), color * animation.Opacity, 3 * u);

                string percentStr = VehicleCrewHudCache.FormatFuelPercent(hp);
                DrawTextRight(sb, new Vector2(cx + colWidth, my), percentStr, color * animation.Opacity, u * 0.66f);
            }
        }

        float ammoY = box.Y + 148 * u;
        VehicleHudPrimitives.Line(sb, new Vector2(box.X + 8 * u, ammoY - 6 * u), new Vector2(box.Right - 8 * u, ammoY - 6 * u), SubBorder * animation.Opacity, 1.5f * u);

        if (state.Vehicle.Class == Core.VehicleClass.Transport) { DrawPassengers(sb, box, ammoY, u, ru); return; }
        DrawWeaponStrip(sb, box, ammoY, u);
    }

    private void DrawPassengers(SpriteBatch sb, Rectangle box, float ammoY, float u, bool ru)
    {
        Color color = (state.TroopsAboard > 0 ? Text : Muted) * animation.Opacity;
        DrawPair(sb, new Vector2(box.X + 22 * u, ammoY + 4 * u), ru ? "ПАССАЖИРЫ" : "PASSENGERS",
            VehicleCrewHudCache.FormatCount(state.TroopsAboard) + " / " + VehicleCrewHudCache.FormatCount(state.TroopCapacity), color, u * 0.72f);
    }

    private void DrawWeaponStrip(SpriteBatch sb, Rectangle box, float ammoY, float u)
    {
        for (int i = 0; i < 3; i++)
        {
            float ax = box.X + 22 * u + i * 85 * u;
            byte count = i == 0 ? state.Ap : i == 1 ? state.He : state.Heat;
            Color color = Color.Lerp(count > 0 ? Text : Muted, Amber, animation.AmmoSelection(i));
            if (atlas != null)
                sb.Draw(atlas, new Rectangle((int)ax, (int)(ammoY + 2 * u), P(11, u), P(22, u)), state.Vehicle.Explosive[i] ? HeIcon : ApIcon, color * animation.Opacity);
            DrawPair(sb, new Vector2(ax + 16 * u, ammoY + 4 * u), state.Vehicle.Pairs[i], VehicleCrewHudCache.FormatCount(count), color * animation.Opacity, u * 0.72f);
        }

        string modeStr = state.Mode == 0 ? labels.Safe : state.Cooldown >= 0.995f ? labels.Ready : labels.Reloading;
        Color modeColor = state.Mode == 0 ? Muted : state.Cooldown >= 0.995f ? Good : Amber;
        DrawTextRight(sb, new Vector2(box.Right - 14 * u, ammoY + 4 * u), modeStr, modeColor * animation.Opacity, u * 0.75f);
    }

    private void DrawLabeledBar(SpriteBatch sb, float x, float y, float width, string label, float value, float u)
    {
        DrawText(sb, new Vector2(x, y), label, Text * (0.9f * animation.Opacity), u * 0.72f);
        string percent = VehicleCrewHudCache.FormatFuelPercent(value);
        DrawTextRight(sb, new Vector2(x + width + 55 * u, y), percent, Health(value) * animation.Opacity, u * 0.72f);

        Vector2 start = new(x, y + 14 * u);
        Vector2 end = new(x + width, y + 14 * u);
        VehicleHudPrimitives.Line(sb, start, end, Back * animation.Opacity, 4 * u);
        float fillWidth = Math.Clamp(value, 0f, 1f) * width;
        if (fillWidth > 0.5f)
        {
            VehicleHudPrimitives.Line(sb, start, new Vector2(x + fillWidth, y + 14 * u), Health(value) * animation.Opacity, 4 * u);
        }
    }

    private void DrawTrackRow(SpriteBatch sb, float x, float y, float width, string name, float hp, float u)
    {
        DrawText(sb, new Vector2(x, y), name, Text * (0.85f * animation.Opacity), u * 0.68f);
        Vector2 start = new(x + 42 * u, y + 5 * u);
        Vector2 end = new(x + 42 * u + width, y + 5 * u);
        VehicleHudPrimitives.Line(sb, start, end, Back * animation.Opacity, 3 * u);
        float fill = Math.Clamp(hp, 0f, 1f) * width;
        if (fill > 0.5f)
            VehicleHudPrimitives.Line(sb, start, new Vector2(start.X + fill, start.Y), Health(hp) * animation.Opacity, 3 * u);
        DrawTextRight(sb, new Vector2(x + 42 * u + width + 30 * u, y), VehicleCrewHudCache.FormatFuelPercent(hp), Health(hp) * animation.Opacity, u * 0.68f);
    }

    private void CrewCard(SpriteBatch sb, float x, float y, float width, int seat, string role, string name, float u)
    {
        Color c = state.Seat == seat ? Amber : (state.CrewMask & (1 << seat)) != 0 ? Good : Muted;
        Rectangle card = new((int)x, (int)y, (int)width, (int)(42 * u));
        GUI.DrawRectangle(sb, card, new Color(8, 14, 17, (int)(180 * animation.Opacity)), isFilled: true);
        GUI.DrawRectangle(sb, card, (c * 0.65f) * animation.Opacity, isFilled: false);

        Vector2 p = new(x + 16 * u, y + 21 * u);
        Arc(sb, p + new Vector2(0, -6 * u), 4 * u, 0, 96, c, 1.8f * u);
        VehicleHudPrimitives.Line(sb, p + new Vector2(-7 * u, 8 * u), p + new Vector2(0, 0), c * animation.Opacity, 2 * u);
        VehicleHudPrimitives.Line(sb, p + new Vector2(0, 0), p + new Vector2(7 * u, 8 * u), c * animation.Opacity, 2 * u);

        DrawText(sb, new Vector2(x + 30 * u, y + 6 * u), role, c * animation.Opacity, u * 0.70f);
        DrawText(sb, new Vector2(x + 30 * u, y + 22 * u), name, Text * animation.Opacity, u * 0.70f);
    }

    private void Dial(SpriteBatch sb, Vector2 c, float radius, float fraction, Color color, bool speed, float u)
    {
        Arc(sb, c, radius, 0, 96, Back, Math.Max(3, 8 * u));
        Arc(sb, c, radius, 34, 110, Muted, Math.Max(1, u));
        float end = 34 + 76 * (float.IsFinite(fraction) ? Math.Clamp(fraction, 0, 1) : 0);
        Arc(sb, c, radius - 4 * u, 34, end, color, Math.Max(2, 3 * u));
        for (int i = 0; i <= 6; i++)
        {
            Vector2 d = Circle[(34 + i * 76 / 6) % 96];
            VehicleHudPrimitives.Line(sb, c + d * (radius - 6 * u), c + d * (radius - 12 * u), Text * animation.Opacity, Math.Max(1, u));
            if (speed) DrawCenteredText(sb, c + d * (radius - 20 * u),
                SpeedTicks[Math.Clamp((int)MathF.Round(state.DialMaxSpeedKmh * i / 6), 0, SpeedTicks.Length - 1)], Muted, u * 0.72f);
        }
        Vector2 needle = ArcPoint(end);
        VehicleHudPrimitives.Line(sb, c + needle * (radius * .45f), c + needle * (radius - 13 * u), color * animation.Opacity, Math.Max(2, 2.5f * u));
    }

    private void Arc(SpriteBatch sb, Vector2 c, float radius, int first, float end, Color color, float width)
    {
        color *= animation.Opacity;
        if (first == 0 && end >= 96f)
        {
            VehicleHudPrimitives.Ring(sb, c, radius, color, width);
            return;
        }
        for (int i = first; i < (int)end; i++)
            VehicleHudPrimitives.Line(sb, c + Circle[i % 96] * radius, c + Circle[(i + 1) % 96] * radius, color, width);
        int last = (int)end;
        if (end > last && last >= first)
            VehicleHudPrimitives.Line(sb, c + Circle[last % 96] * radius, c + ArcPoint(end) * radius, color, width);
    }

    private static Vector2 ArcPoint(float step)
    {
        int whole = (int)step;
        return Vector2.Lerp(Circle[whole % 96], Circle[(whole + 1) % 96], step - whole);
    }

    private void DrawText(SpriteBatch sb, Vector2 point, string text, Color color, float scale)
    {
        if (string.IsNullOrEmpty(text)) return;
        point.X = MathF.Round(point.X);
        point.Y = MathF.Round(point.Y);
        GUIStyle.SmallFont.DrawString(sb, text, point, color, 0f, Vector2.Zero,
            scale, SpriteEffects.None, 0f, forceUpperCase: ForceUpperCase.No);
    }

    private void DrawPair(SpriteBatch sb, Vector2 point, string label, string value, Color color, float scale, bool centered = false)
    {
        Vector2 labelSize = GUIStyle.SmallFont.MeasureString(label) * scale;
        if (centered)
        {
            Vector2 valueSize = GUIStyle.SmallFont.MeasureString(value) * scale;
            point -= new Vector2((labelSize.X + valueSize.X) * .5f, MathF.Max(labelSize.Y, valueSize.Y) * .5f);
        }
        DrawText(sb, point, label, color, scale);
        DrawText(sb, point + Vector2.UnitX * labelSize.X, value, color, scale);
    }

    private static string[] CreateSpeedTicks()
    {
        string[] values = new string[361];
        for (int i = 0; i < values.Length; i++) values[i] = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return values;
    }

    private void DrawTextRight(SpriteBatch sb, Vector2 point, string text, Color color, float scale)
    {
        if (string.IsNullOrEmpty(text)) return;
        Vector2 size = GUIStyle.SmallFont.MeasureString(text) * scale;
        point.X = MathF.Round(point.X - size.X);
        point.Y = MathF.Round(point.Y);
        GUIStyle.SmallFont.DrawString(sb, text, point, color, 0f, Vector2.Zero,
            scale, SpriteEffects.None, 0f, forceUpperCase: ForceUpperCase.No);
    }

    private void DrawCenteredText(SpriteBatch sb, Vector2 point, string text, Color color, float scale)
    {
        if (string.IsNullOrEmpty(text)) return;
        Vector2 size = GUIStyle.SmallFont.MeasureString(text) * scale;
        point.X = MathF.Round(point.X - size.X * 0.5f);
        point.Y = MathF.Round(point.Y - size.Y * 0.5f);
        GUIStyle.SmallFont.DrawString(sb, text, point, color * animation.Opacity, 0f, Vector2.Zero,
            scale, SpriteEffects.None, 0f, forceUpperCase: ForceUpperCase.No);
    }

    private static Vector2[] CreateCircle()
    {
        Vector2[] result = new Vector2[96];
        for (int i = 0; i < result.Length; i++)
        {
            float a = i * MathF.Tau / result.Length - MathF.PI * .5f;
            result[i] = new Vector2(MathF.Cos(a), MathF.Sin(a));
        }
        return result;
    }

    private static Color Health(float value) => value >= .55f
        ? Color.Lerp(Warn, Good, (Math.Clamp(value, .55f, 1f) - .55f) / .45f)
        : Color.Lerp(Bad, Warn, Math.Clamp(value, 0f, .55f) / .55f);

    private static int P(float value, float u) => Math.Max(1, (int)MathF.Round(value * u));
}
