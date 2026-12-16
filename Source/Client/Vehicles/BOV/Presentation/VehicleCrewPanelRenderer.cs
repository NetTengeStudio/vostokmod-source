using System;
using Vostok.Vehicles.Cockpit;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal interface ICrewSilhouette
{
    void Draw(SpriteBatch sb, Vector2 topLeft, Vector2 size, in VehicleHudSnapshot state, VehicleHudAnimation animation, Color color, out Vector2 center, out float scale);
    Vector2 Project(Vector2 center, Vector2 local, float scale, in VehicleHudSnapshot state, VehicleModuleId module);
}

internal readonly struct CrewPanelContext
{
    internal readonly SpriteBatch Batch;
    internal readonly IVehicleDisplayFont Font;
    internal readonly ICrewSilhouette Silhouette;
    internal readonly Texture2D Atlas;
    internal readonly bool Russian;
    internal readonly double Clock;
    internal readonly string FireComputerKey, IgnitionKey;
    internal readonly string[] ModuleNames, ModuleCodes;

    internal CrewPanelContext(SpriteBatch batch, IVehicleDisplayFont font, ICrewSilhouette silhouette, Texture2D atlas, bool russian, double clock, string fireComputerKey, string ignitionKey,
        string[] moduleNames, string[] moduleCodes)
    {
        Batch = batch; Font = font; Silhouette = silhouette; Atlas = atlas; Russian = russian; Clock = clock; FireComputerKey = fireComputerKey; IgnitionKey = ignitionKey; ModuleNames = moduleNames; ModuleCodes = moduleCodes;
    }
}

internal sealed class VehicleCrewPanelRenderer
{
    internal const int BaseWidth = 1040, BaseHeight = 224;
    internal const float TextHeight = 13f;
    private static readonly Vector2[] Circle = CreateCircle();
    private static readonly Rectangle ApIcon = new(0, 256, 64, 128), HeIcon = new(64, 256, 64, 128);
    private static readonly Color Back = new(5, 9, 11, 225);
    private static readonly Color Amber = new(225, 178, 75), Text = new(238, 237, 219);
    private static readonly Color Muted = new(151, 158, 150), Good = new(73, 205, 108);
    private static readonly Color Warn = new(235, 169, 55), Bad = new(220, 64, 51), Hit = new(170, 77, 30);
    private float opacity, textUnit;

    internal void Draw(in CrewPanelContext c, Rectangle dock, in VehicleHudSnapshot state, in VehicleHudLabels labels, VehicleHudAnimation animation)
    {
        if (dock.Width < 1 || dock.Height < 1) return;
        float u = dock.Width / (float)BaseWidth;
        float entry = CockpitTokens.EaseOut(animation.SeatEntry);
        opacity = animation.Opacity * (.35f + .65f * entry);
        if (opacity <= .005f) return;
        float fontHeight = c.Font.Measure("0", 1f).Y;
        textUnit = TextHeight * u / MathF.Max(1f, fontHeight);
        SpriteBatch sb = c.Batch;
        if (state.HitFlash > .01f)
        {
            float flash = MathF.Min(.4f, state.HitFlash) * opacity;
            VehicleHudPrimitives.Line(sb, new Vector2(dock.Left, dock.Top), new Vector2(dock.Right, dock.Top), Hit * flash, 3 * u);
            VehicleHudPrimitives.Line(sb, new Vector2(dock.Left, dock.Bottom), new Vector2(dock.Right, dock.Bottom), Hit * flash, 3 * u);
            VehicleHudPrimitives.Line(sb, new Vector2(dock.Left, dock.Top), new Vector2(dock.Left, dock.Bottom), Hit * flash, 3 * u);
            VehicleHudPrimitives.Line(sb, new Vector2(dock.Right, dock.Top), new Vector2(dock.Right, dock.Bottom), Hit * flash, 3 * u);
        }
        for (int line = 3; line < dock.Height; line += 4)
            VehicleHudPrimitives.Line(sb, new Vector2(dock.Left, dock.Top + line), new Vector2(dock.Right, dock.Top + line), new Color(2, 12, 5) * (.16f * opacity), 1);
        Vector2 origin = new(dock.X, dock.Y + ((1 - animation.Opacity) * 12 + (1 - entry) * 14) * u);
        Drive(in c, origin, in state, in labels, animation, u);
        Silhouette(in c, origin + new Vector2(300, 15) * u, in state, animation, u);
        if (labels.Driver.Length > 0) Crew(in c, origin + new Vector2(310, 193) * u, 0, labels.Driver, state.Driver, in state, u);
        if (labels.Gunner.Length > 0) Crew(in c, origin + new Vector2(450, 193) * u, 1, labels.Gunner, state.Gunner, in state, u);
        if (labels.Commander.Length > 0) Crew(in c, origin + new Vector2(590, 193) * u, 2, labels.Commander, state.Commander, in state, u);
        if (state.TroopCapacity > 0) Troops(in c, origin + new Vector2(730, 193) * u, in state, u);
        AmmoRings(in c, origin + new Vector2(791, 71) * u, in state, in labels, animation, u);
    }

    private void Troops(in CrewPanelContext c, Vector2 p, in VehicleHudSnapshot state, float u)
    {
        Color color = state.TroopsAboard > 0 ? Good : Muted;
        for (int i = 0; i < 3; i++) Arc(c.Batch, p + new Vector2(i * 6 - 1, 4 - i % 2) * u, 3.5f * u, 0, 96, color, Math.Max(1, 1.5f * u));
        Centered(in c, p + new Vector2(56, 0) * u, c.Russian ? "ДЕСАНТ" : "TROOPS", color);
        Centered(in c, p + new Vector2(56, 16) * u, VehicleCrewHudCache.FormatCount(state.TroopsAboard) + " / " + VehicleCrewHudCache.FormatCount(state.TroopCapacity), Text);
    }

    private void Drive(in CrewPanelContext c, Vector2 origin, in VehicleHudSnapshot state, in VehicleHudLabels labels, VehicleHudAnimation animation, float u)
    {
        Vector2 speed = origin + new Vector2(90, 88) * u;
        float dialMaximum = VehicleHudPlan.DialScale(state.DialMaxSpeedKmh, 6, out _, out _);
        Dial(c.Batch, in c, speed, 72 * u, animation.Speed / dialMaximum, animation.SpeedVelocity / dialMaximum, Amber, true, in state, u);
        Centered(in c, speed + new Vector2(0, -9) * u, VehicleCrewHudCache.FormatSpeedKmh(animation.Speed), Text);
        GearDigit(in c, speed + new Vector2(0, 24) * u, in state, animation, u);
        Vector2 rpm = origin + new Vector2(220, 84) * u;
        float rpmValue = animation.RpmShaken(state.RedlineRpm);
        Dial(c.Batch, in c, rpm, 45 * u, rpmValue / MathF.Max(1, state.RedlineRpm), animation.RpmVelocity / MathF.Max(1, state.RedlineRpm),
            animation.Rpm > state.RedlineRpm * .93f ? Bad : Good, false, in state, u);
        Centered(in c, rpm, VehicleCrewHudCache.FormatRpm(animation.Rpm), Text);
        SmallGauge(in c, origin + new Vector2(184, 149) * u, labels.Fuel, animation.Fuel, u);
        SmallGauge(in c, origin + new Vector2(252, 149) * u, labels.Hull, animation.Hull, u);
        if (!state.DriverSeatShown()) return;
        string status = state.Starting ? (c.Russian ? "ЗАПУСК…" : "STARTING…") :
            c.IgnitionKey + (state.Running ? (c.Russian ? " — ЗАГЛУШИТЬ" : " — STOP ENGINE") : (c.Russian ? " — ЗАПУСК ДВИГАТЕЛЯ" : " — START ENGINE"));
        Color color = state.Starting ? Color.Lerp(Amber, Text, .5f + .5f * MathF.Sin((float)c.Clock * 8f)) : Good;
        Centered(in c, origin + new Vector2(152, 202) * u, status, color, .8f);
    }

    private void GearDigit(in CrewPanelContext c, Vector2 at, in VehicleHudSnapshot state, VehicleHudAnimation animation, float u)
    {
        float roll = CockpitTokens.EaseOut(animation.GearRoll);
        Color color = Color.Lerp(Amber, Text, animation.GearPulse);
        float travel = 12f * u;
        if (roll < 1f)
            Centered(in c, at - new Vector2(0, travel * roll), VehicleCrewHudCache.FormatGear(animation.PreviousGear), color, 1f, 1f - roll);
        Centered(in c, at + new Vector2(0, travel * (1f - roll)), VehicleCrewHudCache.FormatGear(state.Gear), color, 1f, roll);
    }

    private void Dial(SpriteBatch sb, in CrewPanelContext c, Vector2 centre, float radius, float fraction, float velocity, Color color, bool speed, in VehicleHudSnapshot state, float u)
    {
        Arc(sb, centre, radius, 0, 96, Back, Math.Max(3, 9 * u));
        Arc(sb, centre, radius, 34, 110, Muted, Math.Max(1, u));
        float limit = speed ? 1f : 1.08f;
        float end = 34 + 76 * (float.IsFinite(fraction) ? Math.Clamp(fraction, 0, limit) : 0);
        if (!speed) Arc(sb, centre, radius - 5 * u, 105, 110, Bad * .55f, Math.Max(1, 2 * u));
        Arc(sb, centre, radius - 5 * u, 34, MathF.Min(end, 110), color, Math.Max(2, 3 * u));
        int ticks = 6;
        float step = 0f;
        if (speed) VehicleHudPlan.DialScale(state.DialMaxSpeedKmh, 6, out ticks, out step);
        for (int i = 0; i <= ticks; i++)
        {
            Vector2 d = ArcPoint(34 + i * 76f / ticks);
            VehicleHudPrimitives.Line(sb, centre + d * (radius - 8 * u), centre + d * (radius - 15 * u), Text * opacity, Math.Max(1, u));
            if (speed) Centered(in c, centre + d * (radius - 25 * u), VehicleCrewHudCache.FormatCount((byte)Math.Clamp((int)MathF.Round(step * i), 0, 255)), Muted, .85f);
        }
        float shutter = Math.Clamp(velocity * 76f / 90f, -2.5f, 2.5f);
        for (int sample = 1; sample <= 3; sample++)
        {
            Vector2 ghost = ArcPoint(Math.Clamp(end - shutter * sample / 3f, 34, 110 + 76 * (limit - 1f)));
            VehicleHudPrimitives.Line(sb, centre + ghost * (radius * .5f), centre + ghost * (radius - 17 * u), color * ((.12f - sample * .025f) * opacity), Math.Max(1, 2 * u));
        }
        Vector2 needle = ArcPoint(end);
        VehicleHudPrimitives.Line(sb, centre + needle * (radius * .5f), centre + needle * (radius - 17 * u), color * opacity, Math.Max(2, 3 * u));
    }

    private void SmallGauge(in CrewPanelContext c, Vector2 centre, string name, float value, float u)
    {
        Arc(c.Batch, centre, 22 * u, 0, 96, Back, Math.Max(2, 7 * u));
        Arc(c.Batch, centre, 22 * u, 0, 96 * Math.Clamp(value, 0, 1), Health(value), Math.Max(2, 3 * u));
        if (value < .15f)
        {
            float blink = .5f + .5f * MathF.Sin((float)c.Clock * 6f);
            Arc(c.Batch, centre, 26 * u, 0, 96, Bad * (.35f * blink), Math.Max(1, u));
        }
        Centered(in c, centre, name, Text, .85f);
    }

    private void Silhouette(in CrewPanelContext c, Vector2 p, in VehicleHudSnapshot state, VehicleHudAnimation animation, float u)
    {
        SpriteBatch sb = c.Batch;
        c.Silhouette.Draw(sb, p + new Vector2(22, 8) * u, new Vector2(352, 100) * u, in state, animation, new Color(100, 205, 125) * opacity, out Vector2 center, out float s);
        int highlighted = WorstModule(in state);
        if (highlighted < 0 && state.Crew) highlighted = state.Seat == 0 ? (int)VehicleModuleId.Driver : state.Seat == 1 ? (int)VehicleModuleId.Gunner : (int)VehicleModuleId.Commander;
        if (state.Zones != null)
            for (int i = 0; i < state.Zones.Length; i++)
            {
                ref readonly VehicleHitZone zone = ref state.Zones[i];
                if (zone.Module is VehicleModuleId.LeftTrack or VehicleModuleId.RightTrack) continue;
                Vector2 local = zone.Module == VehicleModuleId.GunBarrel ? state.Vehicle.BarrelMidpoint(animation.Elevation) : new(-zone.Bounds.Center.X, zone.Bounds.Center.Y);
                ModuleNode(in c, center, local, zone.Module, (int)zone.Module == highlighted, s, in state, animation, u);
            }
        if (state.Vehicle.RoadWheels > 0) TrackStatus(in c, center, s, in state, animation, u);
        Span<byte> cells = stackalloc byte[64];
        int count = VehicleHudPlan.ModuleGrid(state.PresentModules, VehicleModuleState.ModuleCount, cells);
        for (int i = 0; i < count; i++)
        {
            var id = (VehicleModuleId)cells[i];
            Vector2 cell = p + new Vector2(38 + (i % VehicleHudPlan.GridColumns) * VehicleHudPlan.CellWidth, 127 + (i / VehicleHudPlan.GridColumns) * VehicleHudPlan.RowHeight) * u;
            Color color = animation.ModuleColor(id);
            float hit = animation.ModuleHit(id);
            if (hit > 0f) color = Color.Lerp(color, Color.White, .6f * hit);
            Centered(in c, cell, c.ModuleCodes[(int)id], color, .72f);
            Vector2 start = cell + new Vector2(-13, 9) * u;
            VehicleHudPrimitives.Line(sb, start, start + new Vector2(26, 0) * u, Back * opacity, 2 * u);
            VehicleHudPrimitives.Line(sb, start, start + new Vector2(26 * animation.ModuleHealth(id), 0) * u, color * opacity, 2 * u);
        }
    }

    private void TrackStatus(in CrewPanelContext c, Vector2 center, float s, in VehicleHudSnapshot state, VehicleHudAnimation animation, float u)
    {
        Vector2 trackStart = c.Silhouette.Project(center, new(state.Vehicle.TrackStartX, state.Vehicle.GroundY), s, in state, VehicleModuleId.Count);
        Vector2 trackEnd = c.Silhouette.Project(center, new(state.Vehicle.TrackEndX, state.Vehicle.GroundY), s, in state, VehicleModuleId.Count);
        VehicleHudPrimitives.Line(c.Batch, trackStart, trackEnd, animation.ModuleColor(VehicleModuleId.LeftTrack) * opacity, 2.5f * u);
        VehicleHudPrimitives.Line(c.Batch, trackStart + new Vector2(0, 5 * u), trackEnd + new Vector2(0, 5 * u), animation.ModuleColor(VehicleModuleId.RightTrack) * opacity, 2.5f * u);
        if (animation.ModuleHealth(VehicleModuleId.LeftTrack) <= 0f || animation.ModuleHealth(VehicleModuleId.RightTrack) <= 0f)
        {
            Vector2 mid = (trackStart + trackEnd) * .5f + new Vector2(0, 2.5f * u);
            float blink = .5f + .5f * MathF.Sin((float)c.Clock * 7f);
            VehicleHudPrimitives.Line(c.Batch, mid - new Vector2(6, 6) * u, mid + new Vector2(6, 6) * u, Bad * (opacity * blink), 2 * u);
            VehicleHudPrimitives.Line(c.Batch, mid - new Vector2(6, -6) * u, mid + new Vector2(6, -6) * u, Bad * (opacity * blink), 2 * u);
        }
    }

    private void ModuleNode(in CrewPanelContext c, Vector2 center, Vector2 local, VehicleModuleId id, bool highlight, float scale, in VehicleHudSnapshot state, VehicleHudAnimation animation, float u)
    {
        SpriteBatch sb = c.Batch;
        Vector2 point = c.Silhouette.Project(center, local, scale, in state, id);
        Color color = animation.ModuleColor(id);
        float hit = animation.ModuleHit(id);
        if (hit > 0f)
        {
            float wave = 1f - hit;
            Arc(sb, point, (4f + 14f * wave) * u, 0, 96, color * hit, Math.Max(1, 1.5f * u));
        }
        float health = animation.ModuleHealth(id);
        if (health < .25f)
        {
            float pulse = .5f + .5f * MathF.Sin((float)c.Clock * (6f + 6f * (1f - health)));
            Arc(sb, point, (6f + 2f * pulse) * u, 0, 96, Bad * (.6f * pulse), Math.Max(1, u));
        }
        Arc(sb, point, (highlight ? 5 : 2.8f) * u, 0, 96, Back, (highlight ? 6 : 4) * u);
        Arc(sb, point, (highlight ? 5 : 2.8f) * u, 0, 96, color, 1.4f * u);
        if (!highlight) return;
        Vector2 label = center + new Vector2(0, state.Vehicle.ViewBounds.Y - 25) * scale;
        VehicleHudPrimitives.Line(sb, point, label + new Vector2(0, 8 * u), color * (.45f * opacity), u);
        Centered(in c, label, c.ModuleNames[(int)id], color, .8f);
    }

    private void AmmoRings(in CrewPanelContext c, Vector2 p, in VehicleHudSnapshot state, in VehicleHudLabels labels, VehicleHudAnimation animation, float u)
    {
        SpriteBatch sb = c.Batch;
        VehicleHudVehicle vehicle = state.Vehicle;
        for (int i = 0; i < 3; i++)
        {
            Vector2 centre = p + new Vector2(i * 83, 0) * u;
            byte count = state.Count(i);
            float selection = animation.AmmoSelection(i), pop = animation.AmmoPop(i);
            Color color = Color.Lerp(count > 0 ? Text : Muted, Amber, selection);
            float radius = (31f + 3f * pop) * u;
            Arc(sb, centre, radius, 0, 96, Back, Math.Max(3, 8 * u));
            Arc(sb, centre, radius, 0, 96, color, Math.Max(1, u * (1f + selection)));
            if (c.Atlas != null)
                sb.Draw(c.Atlas, new Rectangle((int)(centre.X - 7 * u), (int)(centre.Y - 21 * u), P(14, u), P(29, u)), vehicle.Explosive[i] ? HeIcon : ApIcon, color * opacity);
            Centered(in c, centre + new Vector2(0, 17) * u, VehicleCrewHudCache.FormatCount(count), count > 0 ? color : Bad);
            Centered(in c, centre + new Vector2(0, 45) * u, vehicle.Codes[i], color);
        }
        Vector2 reload = p + new Vector2(83, 88) * u;
        bool ready = state.Mode != 0 && state.HasReadyRound && state.Cooldown >= .995f;
        Arc(sb, reload, 13 * u, 0, 96, Back, Math.Max(2, 5 * u));
        Arc(sb, reload, 13 * u, 0, 96 * animation.Reload, ready ? Good : Amber, Math.Max(2, 3 * u));
        if (animation.ReadyFlash > 0f)
            Arc(sb, reload, (13f + 10f * (1f - animation.ReadyFlash)) * u, 0, 96, Good * animation.ReadyFlash, Math.Max(1, 2 * u));
        string status = state.Mode == 0 ? labels.Safe : state.ReserveFeeding ? (c.Russian ? "ПЕРЕКЛАДКА" : "RESERVE FEED") :
            !state.HasReadyRound ? (c.Russian ? "НЕТ ВЫСТРЕЛА" : "NO READY ROUND") : state.Cooldown >= .995f ? labels.Ready : labels.Reloading;
        Centered(in c, reload + new Vector2(0, 25) * u, status, state.Mode == 0 ? Muted : ready ? Good : Amber);
        Centered(in c, reload + new Vector2(0, 47) * u, vehicle.Magazine(state.Ready, state.ReadyCapacity, state.Reserve, c.Russian), Good, .8f);
    }

    private void Crew(in CrewPanelContext c, Vector2 p, int seat, string role, string name, in VehicleHudSnapshot state, float u)
    {
        Color color = state.Seat == seat ? Amber : (state.CrewMask & (1 << seat)) != 0 ? Good : Muted;
        Arc(c.Batch, p + new Vector2(5, 4) * u, 5 * u, 0, 96, color, Math.Max(1, 2 * u));
        VehicleHudPrimitives.Line(c.Batch, p + new Vector2(-4, 17) * u, p + new Vector2(5, 10) * u, color * opacity, Math.Max(2, 3 * u));
        VehicleHudPrimitives.Line(c.Batch, p + new Vector2(5, 10) * u, p + new Vector2(14, 17) * u, color * opacity, Math.Max(2, 3 * u));
        Centered(in c, p + new Vector2(72, 0) * u, role, color);
        Centered(in c, p + new Vector2(72, 16) * u, name, Text);
    }

    private static int WorstModule(in VehicleHudSnapshot state)
    {
        int worst = -1;
        float hp = .75f;
        if (!state.HasModules || state.Modules == null) return worst;
        for (int i = 0; i < VehicleModuleState.ModuleCount; i++)
        {
            if ((state.PresentModules >> i & 1) == 0) continue;
            float value = state.Modules.Health((VehicleModuleId)i);
            if (value < hp) { hp = value; worst = i; }
        }
        return worst;
    }

    private void Arc(SpriteBatch sb, Vector2 c, float radius, int first, float end, Color color, float width)
    {
        color *= opacity;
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
        int whole = (int)MathF.Floor(step);
        return Vector2.Lerp(Circle[((whole % 96) + 96) % 96], Circle[(((whole + 1) % 96) + 96) % 96], step - whole);
    }

    private void Centered(in CrewPanelContext c, Vector2 point, string text, Color color, float size = 1f, float alpha = 1f)
    {
        if (string.IsNullOrEmpty(text) || alpha <= .01f) return;
        float scale = textUnit * size;
        Vector2 extent = c.Font.Measure(text, scale);
        Vector2 at = point - extent * .5f;
        c.Font.Draw(c.Batch, text, new Vector2(MathF.Round(at.X), MathF.Round(at.Y)), color * (opacity * alpha), scale);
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

internal static class VehicleHudSnapshotExtensions
{
    internal static bool DriverSeatShown(this in VehicleHudSnapshot state) => state.Role == VehicleSeatRole.Driver && state.Crew;
}
