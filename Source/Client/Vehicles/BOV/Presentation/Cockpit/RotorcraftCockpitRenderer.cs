using System;
using Vostok.Vehicles.Cockpit;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class RotorcraftCockpitRenderer
{
    private static readonly DialBand[] RotorBands = [new(0f, 90f, CockpitInk.Warning), new(90f, 95f, CockpitInk.Caution), new(95f, 105f, CockpitInk.Normal), new(105f, 110f, CockpitInk.Caution), new(110f, 120f, CockpitInk.Warning)];
    private static readonly DialBand[] NgBands = [new(60f, 101f, CockpitInk.Normal), new(101f, 105f, CockpitInk.Caution), new(105f, 110f, CockpitInk.Warning)];
    private static readonly DialBand[] TotBands = [new(300f, 900f, CockpitInk.Normal), new(900f, 990f, CockpitInk.Caution), new(990f, 1100f, CockpitInk.Warning)];
    private static readonly DialBand[] TorqueBands = [new(0f, 100f, CockpitInk.Normal), new(100f, 110f, CockpitInk.Caution), new(110f, 150f, CockpitInk.Warning)];
    private static readonly DialBand[] SpeedBands = [new(0f, 300f, CockpitInk.Normal), new(300f, 400f, CockpitInk.Warning)];
    private static readonly DialBand[] None = [];
    private const float CombinerShare = .35f;
    private static readonly string[] RotorScale = ["0", "20", "40", "60", "80", "100", "120"], NgScale = ["0", "", "", "", "", "", "", "", "", "", "110"];
    private static readonly string[] TotScale = ["0", "", "4", "", "8", "", "11"], TorqueScale = ["0", "50", "100", "150"], SpeedScale = ["0", "100", "200", "300", "400"];
    private static readonly string[] VerticalScale = ["-30", "-15", "0", "15", "30"], GScale = ["-1", "0", "1", "2", "3", "4"];

    internal static void Draw(in CockpitCanvas canvas, RotorcraftCockpitModel m, in CockpitLayout layout)
    {
        float u = canvas.U;
        CockpitCanvas c = canvas.With(canvas.Alpha, canvas.Offset + m.Cabin.Panel * u);
        if (m.Station == CockpitStation.Pilot)
        {
            Hud(in canvas, m, layout[CockpitRegion.Hud]);
            Engines(in c, m, layout[CockpitRegion.LeftPanel]);
            Warnings(in c, m, layout[CockpitRegion.CentrePanel]);
            Standby(in c, m, layout[CockpitRegion.RightPanel]);
            Display(in c, m, layout[CockpitRegion.RightDisplay], 0);
        }
        else
        {
            Display(in c, m, layout[CockpitRegion.LeftDisplay], 0);
            Display(in c, m, layout[CockpitRegion.RightDisplay], 1);
            Repeater(in c, m, layout[CockpitRegion.Annunciator]);
            if (m.Station != CockpitStation.Engineer) Strip(in c, m, layout[CockpitRegion.Strip]);
        }
        Voice(in canvas, m, layout);
    }

    private static string T(RotorcraftCockpitModel m, Word word) => CockpitText.Get(word, m.Russian);

    private static void Hud(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect hud)
    {
        float power = m.Power;
        if (power <= .02f || hud.Empty) return;
        ref readonly RotorcraftCockpitInputs i = ref m.Inputs;
        var g = new HudGeometry(in hud);
        float a = power * .95f, u = c.U;
        CockpitInk ink = CockpitInk.Symbol;
        Vector2 sway = m.Cabin.Panel * (CombinerShare * u) + new Vector2(0f, (m.GForce - 1f) * 3f * u);
        CockpitCanvas s = c.With(c.Alpha, c.Offset + sway);
        CockpitRect clip = hud.Inset(26f * u);
        for (int deg = -30; deg <= 30; deg += 5)
        {
            float length = deg == 0 ? hud.Width * .9f : deg % 10 == 0 ? 70f * u : 40f * u, gap = deg == 0 ? 30f * u : 18f * u;
            Vector2 l0 = g.Pitched(i.Pitch, i.Bank, deg, -gap - length * .5f), l1 = g.Pitched(i.Pitch, i.Bank, deg, -gap);
            Vector2 r0 = g.Pitched(i.Pitch, i.Bank, deg, gap), r1 = g.Pitched(i.Pitch, i.Bank, deg, gap + length * .5f);
            if (deg < 0)
            {
                if (Inside(in clip, l0) || Inside(in clip, l1)) s.Dashed(l0, l1, ink, 4f, CockpitTokens.Stroke, a);
                if (Inside(in clip, r0) || Inside(in clip, r1)) s.Dashed(r0, r1, ink, 4f, CockpitTokens.Stroke, a);
            }
            else
            {
                s.Clip(in clip, l0, l1, ink, CockpitTokens.Stroke, a);
                s.Clip(in clip, r0, r1, ink, CockpitTokens.Stroke, a);
            }
            if (deg != 0 && Inside(in clip, l0) && Inside(in clip, r1))
            {
                string label = CockpitNumbers.Of(Math.Abs(deg));
                s.Text(label, l0 - new Vector2(4f * u, 0f), CockpitType.Caption, ink, TextAlign.Right, a, true);
                s.Text(label, r1 + new Vector2(4f * u, 0f), CockpitType.Caption, ink, TextAlign.Left, a, true);
            }
        }
        Vector2 w = g.Centre;
        s.Line(w + new Vector2(-34f, 0f) * u, w + new Vector2(-12f, 0f) * u, ink, CockpitTokens.Bold, a);
        s.Line(w + new Vector2(-12f, 0f) * u, w + new Vector2(-6f, 8f) * u, ink, CockpitTokens.Bold, a);
        s.Line(w + new Vector2(-6f, 8f) * u, w + new Vector2(0f, 0f) * u, ink, CockpitTokens.Bold, a);
        s.Line(w + new Vector2(0f, 0f) * u, w + new Vector2(6f, 8f) * u, ink, CockpitTokens.Bold, a);
        s.Line(w + new Vector2(6f, 8f) * u, w + new Vector2(12f, 0f) * u, ink, CockpitTokens.Bold, a);
        s.Line(w + new Vector2(12f, 0f) * u, w + new Vector2(34f, 0f) * u, ink, CockpitTokens.Bold, a);
        if (float.IsFinite(m.FlightPath))
        {
            Vector2 fpm = g.FlightPathMarker(i.Pitch, i.Bank, m.FlightPath, m.Drift);
            if (Inside(in clip, fpm))
            {
                s.Circle(fpm, 7f * u, ink, CockpitTokens.Stroke, a);
                s.Line(fpm + new Vector2(-19f, 0f) * u, fpm + new Vector2(-7f, 0f) * u, ink, CockpitTokens.Stroke, a);
                s.Line(fpm + new Vector2(7f, 0f) * u, fpm + new Vector2(19f, 0f) * u, ink, CockpitTokens.Stroke, a);
                s.Line(fpm + new Vector2(0f, -7f) * u, fpm + new Vector2(0f, -14f) * u, ink, CockpitTokens.Stroke, a);
            }
        }
        HeadingTape(in s, m, hud, a);
        SpeedTape(in s, m, hud, a);
        AltitudeTape(in s, m, hud, a);
        float slipX = Math.Clamp(MathHelper.ToDegrees(i.Sideslip) / 15f, -1f, 1f) * 40f * u;
        Vector2 slip = new(hud.Centre.X, hud.Bottom - 34f * u);
        s.Line(slip + new Vector2(-46f * u, 0f), slip + new Vector2(46f * u, 0f), CockpitInk.SymbolDim, CockpitTokens.Hairline, a);
        s.Line(slip + new Vector2(-8f * u, -7f * u), slip + new Vector2(-8f * u, 7f * u), ink, CockpitTokens.Hairline, a);
        s.Line(slip + new Vector2(8f * u, -7f * u), slip + new Vector2(8f * u, 7f * u), ink, CockpitTokens.Hairline, a);
        s.Disc(slip + new Vector2(slipX, 0f), 5f * u, ink, a);
        float gNow = m.Gauges.Value((int)RotorGauge.LoadFactor);
        s.Text(T(m, Word.LoadFactor) + " " + m.Text[0].Format(gNow, 1), new Vector2(hud.X + 30f * u, hud.Y + 30f * u), CockpitType.Label,
            i.LoadLimit > 0f && gNow > i.LoadLimit * .9f ? CockpitInk.Warning : ink, TextAlign.Left, a);
        string mode = i.Hover ? T(m, Word.Hover) : T(m, Word.Manual);
        s.Text(mode, new Vector2(hud.X + 30f * u, hud.Bottom - 52f * u), CockpitType.Label, ink, TextAlign.Left, a);
        if (!i.Augmented) s.Text(T(m, Word.SasOff), new Vector2(hud.X + 30f * u, hud.Bottom - 34f * u), CockpitType.Label, CockpitInk.Caution, TextAlign.Left, a);
        WeaponSymbology(in s, m, hud, in g, a);
        if (m.Alerts.MasterWarning)
        {
            int alert = Worst(m, AlertLevel.Warning);
            if (alert >= 0 && CockpitTokens.FlashOn(m.Clock))
            {
                var frame = new CockpitRect(hud.Centre.X - 110f * u, hud.Y + hud.Height * .62f, 220f * u, 30f * u);
                s.Frame(in frame, CockpitInk.Warning, CockpitTokens.Bold, a);
                s.Fitted(T(m, RotorcraftCockpitModel.AlertWord((RotorAlert)alert)), frame.Inset(3f * u), CockpitType.Value, CockpitInk.Warning, TextAlign.Centre, a);
            }
        }
    }

    private static bool Inside(in CockpitRect r, Vector2 p) => r.Contains(p);

    private static void HeadingTape(in CockpitCanvas s, RotorcraftCockpitModel m, CockpitRect hud, float a)
    {
        float u = s.U, heading = MathHelper.ToDegrees(m.Inputs.Heading), ppd = 4f * u;
        float y = hud.Y + 18f * u, cx = hud.Centre.X, half = hud.Width * .32f;
        int first = (int)MathF.Floor((heading - half / ppd) / 5f) * 5;
        for (int d = first; d <= heading + half / ppd; d += 5)
        {
            float x = cx + (d - heading) * ppd;
            if (MathF.Abs(x - cx) > half) continue;
            bool major = d % 10 == 0;
            s.Line(new Vector2(x, y), new Vector2(x, y + (major ? 9f : 5f) * u), CockpitInk.Symbol, CockpitTokens.Hairline, a);
            if (major && d % 30 == 0) s.Text(CockpitNumbers.Of(((d % 360) + 360) % 360), new Vector2(x, y + 10f * u), CockpitType.Caption, CockpitInk.Symbol, TextAlign.Centre, a);
        }
        var box = new CockpitRect(cx - 24f * u, y - 16f * u, 48f * u, 15f * u);
        s.Fill(in box, CockpitInk.Shadow, .5f * a);
        s.Frame(in box, CockpitInk.Symbol, CockpitTokens.Hairline, a);
        s.Fitted(m.Text[1].Format((heading % 360f + 360f) % 360f), box, CockpitType.Label, CockpitInk.Symbol, TextAlign.Centre, a);
    }

    private static void SpeedTape(in CockpitCanvas s, RotorcraftCockpitModel m, CockpitRect hud, float a)
    {
        float u = s.U;
        float kmh = m.Gauges.Value((int)RotorGauge.Airspeed);
        float x = hud.X + 70f * u, cy = hud.Y + hud.Height * .42f, ppk = 1.6f * u, half = hud.Height * .3f;
        for (int v = (int)MathF.Floor((kmh - half / ppk) / 10f) * 10; v <= kmh + half / ppk; v += 10)
        {
            if (v < 0) continue;
            float y = cy - (v - kmh) * ppk;
            bool major = v % 50 == 0;
            s.Line(new Vector2(x, y), new Vector2(x - (major ? 10f : 5f) * u, y), CockpitInk.Symbol, CockpitTokens.Hairline, a);
            if (major) s.Text(CockpitNumbers.Of(v), new Vector2(x - 13f * u, y), CockpitType.Caption, CockpitInk.Symbol, TextAlign.Right, a, true);
        }
        var box = new CockpitRect(x - 52f * u, cy - 9f * u, 48f * u, 18f * u);
        s.Fill(in box, CockpitInk.Shadow, .6f * a);
        s.Frame(in box, CockpitInk.Symbol, CockpitTokens.Hairline, a);
        s.Fitted(m.Text[8].Format(kmh), box, CockpitType.Label, kmh > m.Inputs.NeverExceed * 3.6f ? CockpitInk.Warning : CockpitInk.Symbol, TextAlign.Right, a);
        s.Text(T(m, Word.Airspeed), new Vector2(box.Centre.X, box.Bottom + 3f * u), CockpitType.Caption, CockpitInk.SymbolDim, TextAlign.Centre, a);
    }

    private static void AltitudeTape(in CockpitCanvas s, RotorcraftCockpitModel m, CockpitRect hud, float a)
    {
        float u = s.U;
        float altitude = m.Gauges.Value((int)RotorGauge.Altitude);
        float x = hud.Right - 70f * u, cy = hud.Y + hud.Height * .42f, ppm = 1.2f * u, half = hud.Height * .3f;
        for (int v = (int)MathF.Floor((altitude - half / ppm) / 20f) * 20; v <= altitude + half / ppm; v += 20)
        {
            float y = cy - (v - altitude) * ppm;
            bool major = v % 100 == 0;
            s.Line(new Vector2(x, y), new Vector2(x + (major ? 10f : 5f) * u, y), CockpitInk.Symbol, CockpitTokens.Hairline, a);
            if (major) s.Text(CockpitNumbers.Of(v), new Vector2(x + 13f * u, y), CockpitType.Caption, CockpitInk.Symbol, TextAlign.Left, a, true);
        }
        var box = new CockpitRect(x + 4f * u, cy - 9f * u, 52f * u, 18f * u);
        s.Fill(in box, CockpitInk.Shadow, .6f * a);
        s.Frame(in box, CockpitInk.Symbol, CockpitTokens.Hairline, a);
        s.Fitted(m.Text[15].Format(altitude), box, CockpitType.Label, CockpitInk.Symbol, TextAlign.Left, a);
        float vs = m.Gauges.Value((int)RotorGauge.Vertical);
        float caret = cy - Math.Clamp(vs / 10f, -1f, 1f) * 60f * u;
        float vx = x + 64f * u;
        s.Line(new Vector2(vx, cy - 60f * u), new Vector2(vx, cy + 60f * u), CockpitInk.SymbolDim, CockpitTokens.Hairline, a);
        s.Line(new Vector2(vx, cy), new Vector2(vx, caret), CockpitInk.Symbol, CockpitTokens.Bold, a);
        s.Text(m.Text[16].Format(vs, 1), new Vector2(vx, cy + 64f * u), CockpitType.Caption, CockpitInk.Symbol, TextAlign.Centre, a);
        bool radar = m.Gauges.Valid((int)RotorGauge.RadarAltitude) && float.IsFinite(m.Inputs.RadarAltitude);
        var rbox = new CockpitRect(x - 2f * u, cy + 44f * u, 60f * u, 18f * u);
        if (radar)
        {
            float r = m.Gauges.Value((int)RotorGauge.RadarAltitude);
            string text = r < 100f ? "R" + m.Text[17].Format(r, 1) : "R" + m.Text[17].Format(MathF.Round(r / 5f) * 5f);
            bool low = r < 15f && m.Inputs.ClimbRate < -1f;
            s.Frame(in rbox, low ? CockpitInk.Caution : CockpitInk.Symbol, CockpitTokens.Hairline, a);
            s.Fitted(text, rbox, CockpitType.Label, low ? CockpitInk.Caution : CockpitInk.Symbol, TextAlign.Centre, a);
            if (r < 60f)
            {
                Vector2 c0 = new(rbox.Centre.X, rbox.Bottom + 26f * u);
                s.Arc(c0, 18f * u, -MathF.PI * .5f, -MathF.PI * .5f + MathF.Tau * Math.Clamp(r / 60f, 0f, 1f), CockpitInk.Symbol, CockpitTokens.Stroke, a);
            }
        }
        else s.Fitted("R ---", rbox, CockpitType.Label, CockpitInk.SymbolDim, TextAlign.Centre, a);
    }

    private static void WeaponSymbology(in CockpitCanvas s, RotorcraftCockpitModel m, CockpitRect hud, in HudGeometry g, float a)
    {
        ref readonly RotorcraftCockpitInputs i = ref m.Inputs;
        float u = s.U;
        Vector2 los = g.Centre + new Vector2(MathHelper.ToDegrees(i.SensorYaw), -MathHelper.ToDegrees(i.SensorElevation)) * g.PixelsPerDegree;
        CockpitRect clip = hud.Inset(26f * u);
        if (clip.Contains(los))
        {
            s.Line(los + new Vector2(-9f, -9f) * u, los + new Vector2(-4f, -4f) * u, CockpitInk.Symbol, CockpitTokens.Stroke, a);
            s.Line(los + new Vector2(9f, -9f) * u, los + new Vector2(4f, -4f) * u, CockpitInk.Symbol, CockpitTokens.Stroke, a);
            s.Line(los + new Vector2(-9f, 9f) * u, los + new Vector2(-4f, 4f) * u, CockpitInk.Symbol, CockpitTokens.Stroke, a);
            s.Line(los + new Vector2(9f, 9f) * u, los + new Vector2(4f, 4f) * u, CockpitInk.Symbol, CockpitTokens.Stroke, a);
        }
        Word weapon = i.Selected switch { StoreSelection.Missiles => Word.Missiles, StoreSelection.Rockets => Word.Rockets, _ => m.GunWord };
        int left = i.Selected switch { StoreSelection.Missiles => i.MissilesLeft, StoreSelection.Rockets => i.RocketsLeft, _ => i.GunReady };
        Vector2 at = new(hud.Right - 30f * u, hud.Bottom - 52f * u);
        s.Text(T(m, weapon) + " " + m.Text[18].Format(left), at, CockpitType.Label, CockpitInk.Symbol, TextAlign.Right, a);
        WeaponWindow window = m.Window;
        Word state = window switch
        {
            WeaponWindow.InRange => Word.InRange, WeaponWindow.TooClose => Word.TooClose, WeaponWindow.TooFar => Word.TooFar,
            WeaponWindow.Empty => Word.Empty, WeaponWindow.Blocked => i.Selected == StoreSelection.Cannon ? Word.OutOfArc : Word.Fail, _ => Word.NoTarget
        };
        s.Text(T(m, state), at + new Vector2(0f, 18f * u), CockpitType.Label, window == WeaponWindow.InRange ? CockpitInk.Symbol : CockpitInk.Caution, TextAlign.Right, a);
        if (i.FlareCapacity > 0 || i.ChaffCapacity > 0)
        {
            bool low = !i.CountermeasuresOperable || i.Flares * 4 <= i.FlareCapacity || i.Chaff * 4 <= i.ChaffCapacity;
            s.Text(T(m, Word.Flares) + " " + m.Text[35].Format(i.Flares) + "  " + T(m, Word.Chaff) + " " + m.Text[36].Format(i.Chaff), at - new Vector2(0f, 18f * u),
                CockpitType.Label, low ? CockpitInk.Caution : CockpitInk.Symbol, TextAlign.Right, a);
        }
        if (window == WeaponWindow.InRange && i.Selected != StoreSelection.Cannon)
        {
            var frame = new CockpitRect(g.Centre.X - 40f * u, g.Centre.Y + 26f * u, 80f * u, 18f * u);
            if (CockpitTokens.FlashOn(m.Clock)) s.Frame(in frame, CockpitInk.Symbol, CockpitTokens.Stroke, a);
            s.Fitted(T(m, Word.Launch), frame, CockpitType.Label, CockpitInk.Symbol, TextAlign.Centre, a);
        }
        if (float.IsFinite(i.TargetRange))
            s.Text(T(m, Word.Range) + " " + m.Text[19].Format(i.TargetRange / VehicleWorldScale.Range), new Vector2(hud.Right - 30f * u, hud.Y + 30f * u), CockpitType.Label, CockpitInk.Symbol, TextAlign.Right, a);
    }

    private static void Engines(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect r)
    {
        if (r.Empty) return;
        c.Panel(in r, T(m, Word.Engine1) + " / " + T(m, Word.Engine2));
        float u = c.U;
        GaugeBank g = m.Gauges;
        bool powered = m.Powered;
        float phase = m.Inputs.RotorPhase * 4f;
        Vector2 o = r.Position;
        c.Dial(o + new Vector2(80f, 128f) * u, 66f * u, g.Shaken((int)RotorGauge.Rotor, m.Shake, phase), 0f, 120f, RotorBands, 6, T(m, Word.Rotor),
            m.Text[20].Format(g.Value((int)RotorGauge.Rotor)), true, 1f, CockpitInk.Needle, 135f, 270f, RotorScale);
        SmallDial(in c, m, o + new Vector2(200f, 70f) * u, RotorGauge.Ng0, 0f, 110f, NgBands, Word.Engine1, 21, true, phase);
        SmallDial(in c, m, o + new Vector2(290f, 70f) * u, RotorGauge.Ng1, 0f, 110f, NgBands, Word.Engine2, 22, true, phase);
        SmallDial(in c, m, o + new Vector2(200f, 176f) * u, RotorGauge.Tot0, 0f, 1100f, TotBands, Word.Tot, 23, powered, phase);
        SmallDial(in c, m, o + new Vector2(290f, 176f) * u, RotorGauge.Tot1, 0f, 1100f, TotBands, Word.Tot, 24, powered, phase);
        SmallDial(in c, m, o + new Vector2(388f, 70f) * u, RotorGauge.Torque, 0f, 150f, TorqueBands, Word.Torque, 25, powered, phase);
        float bx = r.X + 350f * u, by = r.Y + 128f * u, bw = 20f * u, bh = 84f * u;
        OilBar(in c, m, new CockpitRect(bx, by, bw, bh), RotorGauge.OilPressure0, 0f, 8f, Word.OilPressure, "1");
        OilBar(in c, m, new CockpitRect(bx + 26f * u, by, bw, bh), RotorGauge.OilPressure1, 0f, 8f, Word.OilPressure, "2");
        OilBar(in c, m, new CockpitRect(bx + 60f * u, by, bw, bh), RotorGauge.OilTemperature0, -50f, 150f, Word.OilTemperature, "1");
        OilBar(in c, m, new CockpitRect(bx + 86f * u, by, bw, bh), RotorGauge.OilTemperature1, -50f, 150f, Word.OilTemperature, "2");
        c.Text(EngineMode(m, m.Inputs.Mode0), o + new Vector2(200f, 116f) * u, CockpitType.Caption, ModeInk(m.Inputs.Mode0), TextAlign.Centre);
        if (m.Inputs.Engines > 1) c.Text(EngineMode(m, m.Inputs.Mode1), o + new Vector2(290f, 116f) * u, CockpitType.Caption, ModeInk(m.Inputs.Mode1), TextAlign.Centre);
    }

    private static string EngineMode(RotorcraftCockpitModel m, TurboshaftMode mode) => mode switch
    {
        TurboshaftMode.Running => m.Russian ? "РАБОТА" : "RUN", TurboshaftMode.Cranking => m.Russian ? "ПРОКРУТ" : "CRANK", TurboshaftMode.LightOff => m.Russian ? "РОЗЖИГ" : "LIGHT",
        TurboshaftMode.Stopping => m.Russian ? "ОСТАНОВ" : "STOP", TurboshaftMode.Failed => T(m, Word.Fail), _ => T(m, Word.Off)
    };

    private static CockpitInk ModeInk(TurboshaftMode mode) => mode switch
    {
        TurboshaftMode.Running => CockpitInk.Normal, TurboshaftMode.Failed => CockpitInk.Warning, TurboshaftMode.Off => CockpitInk.Dim, _ => CockpitInk.Caution
    };

    private static void SmallDial(in CockpitCanvas c, RotorcraftCockpitModel m, Vector2 centre, RotorGauge gauge, float min, float max, DialBand[] bands, Word label, int slot, bool alive, float phase)
    {
        GaugeBank g = m.Gauges;
        bool valid = g.Valid((int)gauge);
        float value = g.Shaken((int)gauge, m.Shake, phase);
        string readout = valid ? m.Text[slot].Format(g.Value((int)gauge)) : "---";
        c.Dial(centre, 40f * c.U, value, min, max, bands, 4, T(m, label), readout, alive && valid, 1f);
    }

    private static void OilBar(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect bar, RotorGauge gauge, float min, float max, Word word, string index)
    {
        GaugeBank g = m.Gauges;
        float value = g.Value((int)gauge);
        bool valid = g.Valid((int)gauge) && m.Powered;
        CockpitInk ink = gauge is RotorGauge.OilPressure0 or RotorGauge.OilPressure1 ? value < 2f ? CockpitInk.Warning : CockpitInk.Normal : value > 115f ? CockpitInk.Warning : CockpitInk.Normal;
        c.Bar(in bar, (value - min) / (max - min), valid ? ink : CockpitInk.Faint, true);
        c.Text(index, new Vector2(bar.Centre.X, bar.Bottom + 2f * c.U), CockpitType.Caption, CockpitInk.Dim, TextAlign.Centre);
        if (index == "1") c.Text(T(m, word), new Vector2(bar.Right + 3f * c.U, bar.Y - 12f * c.U), CockpitType.Caption, CockpitInk.Dim, TextAlign.Centre);
    }

    private static void Warnings(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect r)
    {
        if (r.Empty) return;
        c.Panel(in r, null);
        float u = c.U;
        bool flash = CockpitTokens.FlashOn(m.Clock);
        bool powered = m.Powered;
        var warn = new CockpitRect(r.X + 10f * u, r.Y + 8f * u, 120f * u, 28f * u);
        var caution = new CockpitRect(r.Right - 130f * u, r.Y + 8f * u, 120f * u, 28f * u);
        c.Tile(in warn, T(m, Word.MasterWarning), AlertLevel.Warning, powered && m.Alerts.MasterWarning, flash);
        c.Tile(in caution, T(m, Word.MasterCaution), AlertLevel.Caution, powered && m.Alerts.MasterCaution, flash);
        Gear(in c, m, new CockpitRect(warn.Right + 10f * u, r.Y + 6f * u, caution.X - warn.Right - 20f * u, 32f * u));
        float tileW = (r.Width - 20f - 4f * 6f * u) / 5f, tileH = 20f * u, top = r.Y + 44f * u;
        tileW = (r.Width - 20f * u - 24f * u) / 5f;
        int column = 0, row = 0;
        for (int alert = 0; alert < m.Alerts.Count; alert++)
        {
            ref readonly AlertSpec spec = ref m.Alerts.Spec(alert);
            if (spec.Level == AlertLevel.Advisory) continue;
            var tile = new CockpitRect(r.X + 10f * u + column * (tileW + 6f * u), top + row * (tileH + 4f * u), tileW, tileH);
            bool lit = powered && (m.Alerts.Lit >> alert & 1) != 0;
            bool fresh = (m.Alerts.Unacknowledged >> alert & 1) != 0;
            c.Tile(in tile, T(m, RotorcraftCockpitModel.AlertWord((RotorAlert)alert)), spec.Level, lit, lit && (!fresh || flash));
            if (++column == 5) { column = 0; row++; }
        }
        float y = top + (row + 1) * (tileH + 4f * u) + 4f * u;
        var advisory = new CockpitRect(r.X + 10f * u, y, r.Width - 20f * u, 18f * u);
        int shown = 0;
        for (int alert = 0; alert < m.Alerts.Count; alert++)
        {
            if (m.Alerts.Spec(alert).Level != AlertLevel.Advisory || !powered || (m.Alerts.Lit >> alert & 1) == 0) continue;
            var tile = new CockpitRect(advisory.X + shown * (tileW + 6f * u), advisory.Y, tileW, advisory.Height);
            c.Tile(in tile, T(m, RotorcraftCockpitModel.AlertWord((RotorAlert)alert)), AlertLevel.Advisory, true, false);
            shown++;
        }
        float by = advisory.Bottom + 8f * u;
        GaugeBank g = m.Gauges;
        Readout(in c, m, new Vector2(r.X + 14f * u, by), Word.Hydraulics, g.Valid((int)RotorGauge.Hydraulics) && powered ? m.Text[26].Format(g.Value((int)RotorGauge.Hydraulics), 1) + " MPa" : "---",
            g.Value((int)RotorGauge.Hydraulics) < 12f ? CockpitInk.Caution : CockpitInk.Ink);
        Readout(in c, m, new Vector2(r.X + 190f * u, by), Word.Bus, m.Text[27].Format(g.Value((int)RotorGauge.Bus), 1) + " V",
            m.Volts < 26f ? CockpitInk.Caution : CockpitInk.Ink);
        Readout(in c, m, new Vector2(r.X + 350f * u, by), Word.Apu, m.Inputs.AuxiliaryRunning ? T(m, Word.Ready) : T(m, Word.Off), m.Inputs.AuxiliaryRunning ? CockpitInk.Normal : CockpitInk.Dim);
    }

    private static void Readout(in CockpitCanvas c, RotorcraftCockpitModel m, Vector2 at, Word word, string value, CockpitInk ink)
    {
        float w = c.Text(T(m, word), at, CockpitType.Caption, CockpitInk.Dim);
        c.Text(value, at + new Vector2(w + 6f * c.U, -1f * c.U), CockpitType.Label, ink);
    }

    private static void Gear(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect box)
    {
        ref readonly RotorcraftCockpitInputs i = ref m.Inputs;
        float u = c.U;
        int legs = Math.Max(1, i.GearLegs);
        float lamp = MathF.Min(14f * u, box.Height * .45f);
        c.Text(T(m, Word.Gear), new Vector2(box.Centre.X, box.Y), CockpitType.Caption, CockpitInk.Dim, TextAlign.Centre);
        for (int leg = 0; leg < legs; leg++)
        {
            float x = box.Centre.X + (leg - (legs - 1) * .5f) * lamp * 2.2f;
            Vector2 centre = new(x, box.Bottom - lamp * .6f);
            GearLight light = (GearLight)(i.GearLights >> (2 * leg) & 3);
            CockpitInk ink = light switch { GearLight.Green => CockpitInk.Normal, GearLight.Red => CockpitInk.Warning, _ => CockpitInk.Face };
            c.Disc(centre, lamp * .5f, light == GearLight.Off ? CockpitInk.Face : ink, m.Powered ? 1f : .2f);
            c.Circle(centre, lamp * .5f, CockpitInk.PanelEdge, CockpitTokens.Hairline);
        }
        if (i.EmergencyGearUsed) c.Text(T(m, Word.Emergency), new Vector2(box.Right, box.Y), CockpitType.Caption, CockpitInk.Caution, TextAlign.Right);
    }

    private static void Standby(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect r)
    {
        if (r.Empty) return;
        c.Panel(in r, null);
        float u = c.U;
        GaugeBank g = m.Gauges;
        Vector2 o = r.Position;
        float phase = m.Inputs.RotorPhase * 5f;
        c.Dial(o + new Vector2(64f, 72f) * u, 52f * u, g.Shaken((int)RotorGauge.Airspeed, m.Shake, phase), 0f, 400f, SpeedBands, 4, T(m, Word.Airspeed),
            m.Text[28].Format(g.Value((int)RotorGauge.Airspeed)), true, 1f, CockpitInk.Needle, 135f, 270f, SpeedScale);
        c.Dial(o + new Vector2(180f, 72f) * u, 52f * u, g.Shaken((int)RotorGauge.Vertical, m.Shake, phase), -30f, 30f, None, 4, T(m, Word.Vertical),
            m.Text[29].Format(g.Value((int)RotorGauge.Vertical), 1), true, 1f, CockpitInk.Needle, 180f, 180f, VerticalScale);
        StandbyHorizon(in c, m, o + new Vector2(296f, 72f) * u, 50f * u);
        Compass(in c, m, o + new Vector2(410f, 72f) * u, 46f * u);
        float fx = r.X + 14f * u, fy = r.Y + 140f * u;
        float fuel = g.Value((int)RotorGauge.Fuel);
        bool fuelValid = g.Valid((int)RotorGauge.Fuel) && m.Powered;
        float share = m.Inputs.FuelCapacityKg > 0f ? fuel / m.Inputs.FuelCapacityKg : 0f;
        c.Text(T(m, Word.Fuel), new Vector2(fx, fy), CockpitType.Caption, CockpitInk.Dim);
        c.Bar(new CockpitRect(fx, fy + 14f * u, 150f * u, 12f * u), share, !fuelValid ? CockpitInk.Faint : share < RotorcraftCockpitModel.BingoShare ? CockpitInk.Warning : share < RotorcraftCockpitModel.LowFuelShare ? CockpitInk.Caution : CockpitInk.Normal);
        c.Text(fuelValid ? m.Text[30].Format(fuel) + " kg" : "---", new Vector2(fx + 156f * u, fy + 12f * u), CockpitType.Label, CockpitInk.Ink);
        float flow = g.Value((int)RotorGauge.FuelFlow);
        Readout(in c, m, new Vector2(fx, fy + 36f * u), Word.FuelFlow, fuelValid ? m.Text[31].Format(flow) + " kg/h" : "---", CockpitInk.Ink);
        Readout(in c, m, new Vector2(fx, fy + 56f * u), Word.Endurance, fuelValid ? m.Text[32].Clock(m.EnduranceSeconds) : "--:--", CockpitInk.Ink);
        float groundSpeed = m.Inputs.Velocity.Length();
        float range = m.RangeMetres(groundSpeed) / 1000f;
        Readout(in c, m, new Vector2(fx + 200f * u, fy + 56f * u), Word.Range, fuelValid && float.IsFinite(range) && groundSpeed > 5f ? m.Text[33].Format(range) + " km" : "---", CockpitInk.Ink);
        float gValue = g.Value((int)RotorGauge.LoadFactor);
        c.Dial(o + new Vector2(410f, 176f) * u, 40f * u, gValue, -1f, 4f, None, 5, T(m, Word.LoadFactor), m.Text[34].Format(gValue, 1), m.Powered && g.Valid((int)RotorGauge.LoadFactor), 1f,
            CockpitInk.Needle, 135f, 270f, GScale);
    }

    private static void StandbyHorizon(in CockpitCanvas c, RotorcraftCockpitModel m, Vector2 centre, float radius)
    {
        float u = c.U;
        c.Disc(centre, radius, CockpitInk.Sky);
        float pitchPixels = MathHelper.ToDegrees(m.StandbyPitch) * radius / 40f;
        (float s, float k) = MathF.SinCos(-m.StandbyBank);
        Vector2 along = new(k, s), down = new(-s, k);
        int rows = Math.Max(4, (int)(radius / (1.5f * u)));
        for (int row = -rows; row < rows; row++)
        {
            float y = (row + .5f) * radius / rows;
            float half = MathF.Sqrt(MathF.Max(0f, radius * radius - y * y));
            Ground(in c, centre, y, half, down, pitchPixels, radius / rows);
        }
        c.Line(centre + new Vector2(-radius * .5f, 0f), centre + new Vector2(-radius * .15f, 0f), CockpitInk.Caution, CockpitTokens.Bold);
        c.Line(centre + new Vector2(radius * .15f, 0f), centre + new Vector2(radius * .5f, 0f), CockpitInk.Caution, CockpitTokens.Bold);
        c.Circle(centre, radius, CockpitInk.PanelEdge, CockpitTokens.Bold);
        c.Text(T(m, Word.StandbyHorizon), centre + new Vector2(0f, radius + 3f * u), CockpitType.Caption, CockpitInk.Dim, TextAlign.Centre);
        if (m.GyroSpin < RotorcraftCockpitModel.GyroUsable) c.Flag(centre + new Vector2(-radius * .6f, radius * .2f), radius * .5f);
    }

    private static void Ground(in CockpitCanvas c, Vector2 centre, float y, float half, Vector2 down, float horizon, float height)
    {
        float left = -half * down.X + y * down.Y - horizon, right = half * down.X + y * down.Y - horizon;
        if (left > 0f && right > 0f) Fill(in c, centre, y, -half, half, height);
        else if (left > 0f || right > 0f)
        {
            float split = Math.Clamp((horizon - y * down.Y) / down.X, -half, half);
            if (left > 0f) Fill(in c, centre, y, -half, split, height);
            else Fill(in c, centre, y, split, half, height);
        }
    }

    private static void Fill(in CockpitCanvas c, Vector2 centre, float y, float x0, float x1, float height)
    {
        if (x1 <= x0) return;
        c.Fill(new CockpitRect(centre.X + x0, centre.Y + y - height * .5f, x1 - x0, height + .5f), CockpitInk.Ground);
    }

    private static void Compass(in CockpitCanvas c, RotorcraftCockpitModel m, Vector2 centre, float radius)
    {
        float u = c.U;
        c.Disc(centre, radius, CockpitInk.Face);
        float heading = m.CompassHeading;
        for (int d = 0; d < 360; d += 10)
        {
            float angle = MathHelper.ToRadians(d) - heading - MathF.PI * .5f;
            Vector2 dir = CockpitCanvas.Polar(angle);
            bool major = d % 30 == 0;
            c.Line(centre + dir * radius * (major ? .72f : .82f), centre + dir * radius * .92f, CockpitInk.Ink, CockpitTokens.Hairline);
            if (d % 90 == 0) c.Text(d switch { 0 => "N", 90 => "E", 180 => "S", _ => "W" }, centre + dir * radius * .52f, CockpitType.Caption, CockpitInk.Ink, TextAlign.Centre, 1f, true);
        }
        c.Line(centre - new Vector2(0f, radius * .98f), centre - new Vector2(0f, radius * .7f), CockpitInk.Caution, CockpitTokens.Bold);
        c.Circle(centre, radius, CockpitInk.PanelEdge, CockpitTokens.Stroke);
        c.Text(T(m, Word.Compass), centre + new Vector2(0f, radius + 3f * u), CockpitType.Caption, CockpitInk.Dim, TextAlign.Centre);
    }

    private static void Repeater(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect r)
    {
        if (r.Empty || !m.Powered) return;
        Span<byte> order = stackalloc byte[6];
        int count = m.Alerts.Ordered(order);
        bool flash = CockpitTokens.FlashOn(m.Clock);
        float u = c.U, w = (r.Width - 5f * 4f * u) / 6f;
        for (int k = 0; k < count; k++)
        {
            int alert = order[k];
            var tile = new CockpitRect(r.X + k * (w + 4f * u), r.Y, w, 22f * u);
            bool fresh = (m.Alerts.Unacknowledged >> alert & 1) != 0;
            c.Tile(in tile, T(m, RotorcraftCockpitModel.AlertWord((RotorAlert)alert)), m.Alerts.Spec(alert).Level, true, !fresh || flash);
        }
    }

    private static void Strip(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect r)
    {
        if (r.Empty) return;
        ref readonly RotorcraftCockpitInputs i = ref m.Inputs;
        float u = c.U;
        c.Fill(in r, CockpitInk.Glass, .8f * m.Power);
        c.Frame(in r, CockpitInk.GlassEdge, CockpitTokens.Hairline);
        if (m.Power <= .05f) return;
        float slot = r.Width / 3f;
        for (int k = 0; k < 3; k++)
        {
            var selection = (StoreSelection)k;
            if (!Selectable(in i, selection)) continue;
            var box = new CockpitRect(r.X + k * slot + 3f * u, r.Y + 3f * u, slot - 6f * u, r.Height - 6f * u);
            bool selected = i.Selected == selection;
            if (selected) c.Frame(in box, CockpitInk.Selected, CockpitTokens.Stroke, m.Power);
            int left = selection switch { StoreSelection.Missiles => i.MissilesLeft, StoreSelection.Rockets => i.RocketsLeft, _ => i.GunReady };
            Word word = selection switch { StoreSelection.Missiles => Word.Missiles, StoreSelection.Rockets => Word.Rockets, _ => m.GunWord };
            c.Fitted(T(m, word) + "  " + m.Text[35 + k].Format(left), box, CockpitType.Value, selected ? CockpitInk.Selected : CockpitInk.Dim, TextAlign.Centre, m.Power);
        }
    }

    private static bool Selectable(in RotorcraftCockpitInputs i, StoreSelection selection) => selection switch
    {
        StoreSelection.Missiles => i.MissileName != null, StoreSelection.Rockets => i.RocketName != null, _ => i.GunFitted
    };

    private static void Display(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect display, int index)
    {
        if (display.Empty) return;
        ref MfdState state = ref m.Displays.Displays[index];
        uint lit = m.Inputs.Selected switch
        {
            StoreSelection.Missiles => 1u << (int)MfdAction.SelectMissiles, StoreSelection.Rockets => 1u << (int)MfdAction.SelectRockets, _ => 1u << (int)MfdAction.SelectCannon
        };
        var frame = new MfdFrameState(in state, m.Displays, m.Station, m.Russian, m.Displays.Focus == index, m.HoverDisplay == index ? m.HoverButton : -1, m.Power, m.Clock, lit, m.Inputs.GunFixed);
        CockpitRect content = MfdFrame.Draw(in c, in display, in frame, out float alpha);
        MfdFrame.Off(in c, MfdGeometry.Screen(in display), m.Russian, m.Power);
        if (alpha <= .02f) return;
        MfdFrame.Title(in c, in content, state.Page, m.Russian, alpha);
        CockpitRect body = new(content.X, content.Y + 22f * c.U, content.Width, content.Height - 22f * c.U);
        switch (state.Page)
        {
            case MfdPage.Flight: FlightPage(in c, m, body, alpha, m.PageText[index]); break;
            case MfdPage.Weapons: WeaponsPage(in c, m, body, alpha, m.PageText[index]); break;
            case MfdPage.Optics: OpticsPage(in c, m, body, alpha, m.PageText[index]); break;
            case MfdPage.Radar: MfdFrame.Absent(in c, in body, Word.NotFitted, m.Russian, alpha); break;
            case MfdPage.Defense: DefensePage(in c, m, body, alpha, m.PageText[index]); break;
            case MfdPage.Systems: SystemsPage(in c, m, body, alpha, m.PageText[index]); break;
            case MfdPage.Map: MapPage(in c, m, body, alpha, m.PageText[index]); break;
            default: CrewPage(in c, m, body, alpha, m.PageText[index]); break;
        }
    }

    private static void FlightPage(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect r, float a, Readout[] t)
    {
        ref readonly RotorcraftCockpitInputs i = ref m.Inputs;
        float u = c.U, radius = MathF.Min(r.Width * .3f, r.Height * .38f);
        Vector2 centre = new(r.Centre.X, r.Y + r.Height * .45f);
        CockpitCanvas faded = c.With(c.Alpha * a, c.Offset);
        float pitchPixels = MathHelper.ToDegrees(i.Pitch) * radius / 35f;
        (float s, float k) = MathF.SinCos(-i.Bank);
        Vector2 down = new(-s, k);
        faded.Disc(centre, radius, CockpitInk.Sky);
        int rows = Math.Max(4, (int)(radius / (1.5f * u)));
        for (int row = -rows; row < rows; row++)
        {
            float y = (row + .5f) * radius / rows;
            float half = MathF.Sqrt(MathF.Max(0f, radius * radius - y * y));
            Ground(in faded, centre, y, half, down, pitchPixels, radius / rows);
        }
        faded.Line(centre + new Vector2(-radius * .55f, 0f), centre + new Vector2(-radius * .15f, 0f), CockpitInk.Caution, CockpitTokens.Bold);
        faded.Line(centre + new Vector2(radius * .15f, 0f), centre + new Vector2(radius * .55f, 0f), CockpitInk.Caution, CockpitTokens.Bold);
        faded.Circle(centre, radius, CockpitInk.GlassEdge, CockpitTokens.Stroke);
        GaugeBank g = m.Gauges;
        faded.Text(T(m, Word.Airspeed), new Vector2(r.X, centre.Y - 22f * u), CockpitType.Caption, CockpitInk.Dim);
        faded.Text(t[0].Format(g.Value((int)RotorGauge.Airspeed)), new Vector2(r.X, centre.Y - 8f * u), CockpitType.Value, CockpitInk.Ink);
        faded.Text(T(m, Word.Altitude), new Vector2(r.Right, centre.Y - 22f * u), CockpitType.Caption, CockpitInk.Dim, TextAlign.Right);
        faded.Text(t[1].Format(g.Value((int)RotorGauge.Altitude)), new Vector2(r.Right, centre.Y - 8f * u), CockpitType.Value, CockpitInk.Ink, TextAlign.Right);
        faded.Text(T(m, Word.Vertical) + " " + t[2].Format(g.Value((int)RotorGauge.Vertical), 1), new Vector2(r.Right, centre.Y + 18f * u), CockpitType.Label, CockpitInk.Ink, TextAlign.Right);
        bool radar = g.Valid((int)RotorGauge.RadarAltitude) && float.IsFinite(i.RadarAltitude);
        faded.Text(T(m, Word.RadarAltitude) + " " + (radar ? t[3].Format(g.Value((int)RotorGauge.RadarAltitude)) : "---"), new Vector2(r.Right, centre.Y + 36f * u), CockpitType.Label, CockpitInk.Ink, TextAlign.Right);
        faded.Text(T(m, Word.Heading) + " " + t[4].Format((MathHelper.ToDegrees(i.Heading) % 360f + 360f) % 360f), new Vector2(centre.X, centre.Y + radius + 6f * u), CockpitType.Label, CockpitInk.Ink, TextAlign.Centre);
        faded.Text(T(m, Word.GroundSpeed) + " " + t[5].Format(i.Velocity.Length() * 3.6f), new Vector2(r.X, centre.Y + 18f * u), CockpitType.Label, CockpitInk.Ink);
    }

    private static void WeaponsPage(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect r, float a, Readout[] t)
    {
        ref readonly RotorcraftCockpitInputs i = ref m.Inputs;
        float u = c.U;
        CockpitCanvas f = c.With(c.Alpha * a, c.Offset);
        Word selectedWord = i.Selected switch { StoreSelection.Missiles => Word.Missiles, StoreSelection.Rockets => Word.Rockets, _ => m.GunWord };
        string selectedName = i.Selected switch { StoreSelection.Missiles => i.MissileName, StoreSelection.Rockets => i.RocketName, _ => i.GunName };
        f.Text(T(m, Word.Selected) + ": " + T(m, selectedWord) + (selectedName != null ? "  " + selectedName : ""), new Vector2(r.X, r.Y), CockpitType.Label, CockpitInk.Selected);
        Vector2 hub = new(r.Centre.X, r.Y + r.Height * .38f);
        float span = r.Width * .46f;
        f.Line(hub - new Vector2(span, 0f), hub + new Vector2(span, 0f), CockpitInk.Dim, CockpitTokens.Bold);
        f.Line(hub - new Vector2(0f, 28f * u), hub + new Vector2(0f, 46f * u), CockpitInk.Ink, 5f);
        int count = m.StationCount;
        int leftIndex = 0, rightIndex = 0, leftTotal = 0, rightTotal = 0;
        for (int s = 0; s < count; s++) { if (m.Stations[s].Side < 0f) leftTotal++; else rightTotal++; }
        for (int s = 0; s < count; s++)
        {
            ref readonly StationReadout st = ref m.Stations[s];
            int index = st.Side < 0f ? leftIndex++ : rightIndex++;
            int total = st.Side < 0f ? leftTotal : rightTotal;
            float x = hub.X + (st.Side < 0f ? -1f : 1f) * span * (index + 1f) / (total + 1f);
            float boxWidth = MathF.Min(44f * u, span / (total + 1f) * .86f);
            var box = new CockpitRect(x - boxWidth * .5f, hub.Y + 6f * u, boxWidth, 30f * u);
            bool live = st.Loaded && st.Rounds > 0;
            bool chosen = st.Loaded && (st.Kind == StoreKind.Missiles ? i.Selected == StoreSelection.Missiles : i.Selected == StoreSelection.Rockets);
            f.Fill(in box, chosen ? CockpitInk.Selected : CockpitInk.Face, chosen ? .25f : 1f);
            f.Frame(in box, !st.Loaded ? CockpitInk.Faint : live ? (chosen ? CockpitInk.Selected : CockpitInk.Normal) : CockpitInk.Caution, CockpitTokens.Stroke);
            f.Fitted(st.Loaded ? t[0 + Math.Min(7, s)].Format(st.Rounds) : "—", box, CockpitType.Value, st.Loaded ? CockpitInk.Ink : CockpitInk.Faint);
            if (st.Loaded) f.Fitted(st.Kind == StoreKind.Missiles ? T(m, Word.Missiles) : T(m, Word.Rockets), new CockpitRect(box.X - 6f * u, box.Bottom + 1f * u, box.Width + 12f * u, 12f * u), CockpitType.Caption, CockpitInk.Dim);
        }
        float y = r.Y + r.Height * .66f;
        if (i.GunFitted)
        {
            string gun = (i.GunBeltCode ?? "") + "  " + t[8].Format(i.GunReady) + " / " + t[9].Format(i.GunReserve);
            f.Text(T(m, m.GunWord) + "  " + gun, new Vector2(r.X, y), CockpitType.Label, i.Selected == StoreSelection.Cannon ? CockpitInk.Selected : CockpitInk.Ink);
            f.Bar(new CockpitRect(r.X, y + 18f * u, r.Width * .45f, 8f * u), i.GunHeat, i.GunHeat > .8f ? CockpitInk.Warning : i.GunHeat > .5f ? CockpitInk.Caution : CockpitInk.Normal);
            f.Text(T(m, Word.Heat), new Vector2(r.X + r.Width * .46f, y + 15f * u), CockpitType.Caption, CockpitInk.Dim);
            string status = i.GunReload > 0f ? T(m, Word.Reloading) : i.GunSwitch > 0f ? T(m, Word.Belt) : i.GunAligned ? T(m, Word.InArc) : T(m, Word.OutOfArc);
            f.Text(status, new Vector2(r.Right, y + 15f * u), CockpitType.Caption, i.GunAligned && i.GunReload <= 0f ? CockpitInk.Normal : CockpitInk.Caution, TextAlign.Right);
        }
        y += 40f * u;
        if (i.Selected == StoreSelection.Rockets)
            f.Text(T(m, Word.Salvo) + " " + (i.SalvoSize >= i.RocketsLeft * 2 ? T(m, Word.All) : t[10].Format(i.SalvoSize)), new Vector2(r.X, y), CockpitType.Label, CockpitInk.Ink);
        if (i.Selected == StoreSelection.Missiles && i.MissileCooldown > 0f)
            f.Text(T(m, Word.Cooldown) + " " + t[11].Format(i.MissileCooldown, 1), new Vector2(r.X, y), CockpitType.Label, CockpitInk.Caution);
        WeaponWindow window = m.Window;
        Word word = window switch
        {
            WeaponWindow.InRange => Word.InRange, WeaponWindow.TooClose => Word.TooClose, WeaponWindow.TooFar => Word.TooFar,
            WeaponWindow.Empty => Word.Empty, WeaponWindow.Blocked => Word.Fail, _ => Word.NoTarget
        };
        f.Text(T(m, Word.Window) + ": " + T(m, word), new Vector2(r.Right, y), CockpitType.Label, window == WeaponWindow.InRange ? CockpitInk.Normal : CockpitInk.Caution, TextAlign.Right);
        if (i.SoloPilot) f.Text(T(m, Word.Pilot), new Vector2(r.Right, r.Y), CockpitType.Caption, CockpitInk.Caution, TextAlign.Right);
    }

    private static Word LockWord(in RotorcraftCockpitInputs i) => i.LockPhase switch
    {
        Combat.TrackPhase.Tracking => Word.Track,
        Combat.TrackPhase.Acquiring => Word.Acquiring,
        Combat.TrackPhase.Coasting => Word.Occluded,
        Combat.TrackPhase.Lost => i.LockFailure switch
        {
            Combat.TrackLoss.OperatorLost => Word.OperatorLost,
            Combat.TrackLoss.TargetRemoved => Word.TargetRemoved,
            Combat.TrackLoss.OutOfRange => Word.OutOfRange,
            Combat.TrackLoss.OutOfArc => Word.OutOfArc,
            Combat.TrackLoss.Damaged => Word.OpticsFault,
            _ => Word.Lost
        },
        _ => Word.NoTarget
    };

    private static void OpticsPage(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect r, float a, Readout[] t)
    {
        ref readonly RotorcraftCockpitInputs i = ref m.Inputs;
        float u = c.U;
        CockpitCanvas f = c.With(c.Alpha * a, c.Offset);
        float az = MathF.Max(.1f, i.SensorAzimuthLimit), up = MathF.Max(.05f, i.SensorElevationLimit), down = MathF.Max(.05f, i.SensorDepressionLimit);
        float width = r.Width * .9f, height = MathF.Min(r.Height * .55f, width * (up + down) / (2f * az));
        var field = new CockpitRect(r.Centre.X - width * .5f, r.Y + 4f * u, width, height);
        f.Frame(in field, CockpitInk.Dim, CockpitTokens.Hairline);
        float zeroY = field.Y + field.Height * up / (up + down);
        f.Dashed(new Vector2(field.X, zeroY), new Vector2(field.Right, zeroY), CockpitInk.Faint, 3f, CockpitTokens.Hairline);
        f.Dashed(new Vector2(field.Centre.X, field.Y), new Vector2(field.Centre.X, field.Bottom), CockpitInk.Faint, 3f, CockpitTokens.Hairline);
        Vector2 los = new(field.Centre.X + Math.Clamp(i.SensorYaw / az, -1f, 1f) * field.Width * .5f,
            zeroY - Math.Clamp(i.SensorElevation, -down, up) / (up + down) * field.Height);
        bool healthy = i.SensorHealth >= .25f;
        f.Line(los - new Vector2(8f * u, 0f), los + new Vector2(8f * u, 0f), healthy ? CockpitInk.Selected : CockpitInk.Warning, CockpitTokens.Stroke);
        f.Line(los - new Vector2(0f, 8f * u), los + new Vector2(0f, 8f * u), healthy ? CockpitInk.Selected : CockpitInk.Warning, CockpitTokens.Stroke);
        if (i.TargetKnown) f.Circle(los, 11f * u, CockpitInk.Normal, CockpitTokens.Stroke);
        float y = field.Bottom + 10f * u;
        f.Text(T(m, Word.Azimuth) + " " + t[0].Format(MathHelper.ToDegrees(i.SensorYaw), 1) + "°   " + T(m, Word.Elevation) + " " + t[1].Format(MathHelper.ToDegrees(i.SensorElevation), 1) + "°",
            new Vector2(r.X, y), CockpitType.Label, CockpitInk.Ink);
        Word mode = i.OpticMode switch { 1 => Word.WhiteHot, 2 => Word.BlackHot, 3 => Word.LowLight, 4 => Word.Thermal, _ => Word.Tv };
        f.Text(T(m, Word.Sensor) + " " + T(m, mode) + "   " + T(m, Word.Zoom) + " " + t[2].Format(i.Zoom, 1) + "×", new Vector2(r.X, y + 18f * u), CockpitType.Label, CockpitInk.Ink);
        f.Text(T(m, LockWord(in i)) + (float.IsFinite(i.TargetRange) ? "   " + T(m, Word.Range) + " " + t[3].Format(i.TargetRange / VehicleWorldScale.Range) + " m" : ""),
            new Vector2(r.X, y + 36f * u), CockpitType.Label, i.TargetKnown ? CockpitInk.Normal : CockpitInk.Dim);
        if (i.LockPhase is Combat.TrackPhase.Acquiring or Combat.TrackPhase.Tracking or Combat.TrackPhase.Coasting)
            f.Bar(new CockpitRect(r.X, y + 58f * u, r.Width * .5f, 8f * u), i.LockPhase == Combat.TrackPhase.Acquiring ? Math.Clamp(i.LockProgress, 0f, 1f) : 1f,
                i.LockPhase == Combat.TrackPhase.Coasting ? CockpitInk.Caution : CockpitInk.Normal);
        if (i.SensorHealth < 1f)
            f.Text((healthy ? T(m, Word.Sensor) : T(m, Word.OpticsFault)) + " " + t[4].Format(MathF.Round(i.SensorHealth * 100f)) + "%", new Vector2(r.Right, y + 54f * u),
                CockpitType.Label, healthy ? CockpitInk.Caution : CockpitInk.Warning, TextAlign.Right);
    }

    private static void DefensePage(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect r, float a, Readout[] t)
    {
        CockpitCanvas f = c.With(c.Alpha * a, c.Offset);
        ref readonly RotorcraftCockpitInputs i = ref m.Inputs;
        float u = c.U, y = r.Y + 6f * u;
        Dispenser(in f, m, r, ref y, Word.Flares, i.Flares, i.FlareCapacity, t[22]);
        Dispenser(in f, m, r, ref y, Word.Chaff, i.Chaff, i.ChaffCapacity, t[23]);
        if (!i.CountermeasuresOperable && (i.FlareCapacity > 0 || i.ChaffCapacity > 0))
            f.Text(T(m, Word.Fail), new Vector2(r.X, y + 4f * u), CockpitType.Label, CockpitInk.Warning);
    }

    private static void Dispenser(in CockpitCanvas f, RotorcraftCockpitModel m, CockpitRect r, ref float y, Word word, int rounds, int capacity, Readout count)
    {
        if (capacity <= 0) return;
        float u = f.U;
        bool usable = m.Inputs.CountermeasuresOperable && rounds > 0;
        CockpitInk ink = rounds <= 0 ? CockpitInk.Warning : !usable || rounds * 4 <= capacity ? CockpitInk.Caution : CockpitInk.Normal;
        f.Text(T(m, word), new Vector2(r.X, y), CockpitType.Label, CockpitInk.Ink);
        f.Text(count.Format(rounds), new Vector2(r.Right, y - 4f * u), CockpitType.Large, ink, TextAlign.Right);
        f.Bar(new CockpitRect(r.X, y + 22f * u, r.Width, 6f * u), (float)rounds / capacity, ink);
        f.Text(T(m, rounds <= 0 ? Word.Empty : usable ? Word.Ready : Word.Fail), new Vector2(r.X, y + 32f * u), CockpitType.Caption, rounds <= 0 || !usable ? ink : CockpitInk.Dim);
        y += 58f * u;
    }

    private static readonly VehicleModuleIdArray SystemModules = new();

    private sealed class VehicleModuleIdArray
    {
        internal readonly Physics.VehicleModuleId[] Ids =
        [
            Physics.VehicleModuleId.UpperRotor, Physics.VehicleModuleId.LowerRotor, Physics.VehicleModuleId.Engine, Physics.VehicleModuleId.SecondEngine,
            Physics.VehicleModuleId.Transmission, Physics.VehicleModuleId.Hydraulics, Physics.VehicleModuleId.Electrical, Physics.VehicleModuleId.FuelTank,
            Physics.VehicleModuleId.LandingGear, Physics.VehicleModuleId.Optics, Physics.VehicleModuleId.Stores, Physics.VehicleModuleId.Radio
        ];
    }

    private static void SystemsPage(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect r, float a, Readout[] t)
    {
        ref readonly RotorcraftCockpitInputs i = ref m.Inputs;
        CockpitCanvas f = c.With(c.Alpha * a, c.Offset);
        float u = c.U;
        float column = r.Width * .5f, rowH = MathF.Min(18f * u, r.Height * .62f / 6f);
        for (int k = 0; k < SystemModules.Ids.Length; k++)
        {
            float health = m.Health(SystemModules.Ids[k]);
            float x = r.X + (k / 6) * column, y = r.Y + (k % 6) * rowH;
            CockpitInk ink = health < .25f ? CockpitInk.Warning : health < .7f ? CockpitInk.Caution : CockpitInk.Normal;
            string name = i.Arrangement == RotorArrangement.Conventional && k < 2 ? T(m, k == 0 ? Word.MainRotor : Word.TailRotor) : VehicleModuleText.Name(SystemModules.Ids[k], m.Russian);
            f.Fitted(name, new CockpitRect(x, y, column * .55f, rowH), CockpitType.Caption, CockpitInk.Ink, TextAlign.Left);
            f.Bar(new CockpitRect(x + column * .57f, y + rowH * .3f, column * .36f, rowH * .4f), health, ink);
        }
        float top = r.Y + 6f * rowH + 8f * u;
        float radius = MathF.Min(r.Width * .14f, (r.Bottom - top) * .42f);
        Vector2 upper = new(r.X + radius + 4f * u, top + radius), lower = new(upper.X + 2.4f * radius, upper.Y);
        bool conventional = i.Arrangement == RotorArrangement.Conventional;
        Blades(in f, upper, radius, i.UpperBlades, i.FullBlades, T(m, conventional ? Word.MainRotor : Word.Upper));
        Blades(in f, lower, radius, i.LowerBlades, i.FullSecondaryBlades, T(m, conventional ? Word.TailRotor : Word.Lower));
        float tx = lower.X + radius * 1.4f;
        if (i.Burning) f.Text(T(m, Word.Fire), new Vector2(tx, top), CockpitType.Value, CockpitInk.Warning);
        int lost = System.Numerics.BitOperations.PopCount(i.LostSections);
        f.Text(T(m, Word.Detached) + ": " + t[0].Format(lost), new Vector2(tx, top + 22f * u), CockpitType.Label, lost > 0 ? CockpitInk.Warning : CockpitInk.Dim);
        f.Text(conventional ? T(m, Word.Rpm) + " " + t[1].Format(i.SecondaryRpm) : T(m, Word.Clearance) + " " + (float.IsFinite(i.Clearance) ? t[1].Format(i.Clearance, 2) + " m" : "---"), new Vector2(tx, top + 40f * u), CockpitType.Label,
            i.Separation > 0f && i.Clearance < i.Separation * RotorcraftCockpitModel.ClearanceShare ? CockpitInk.Warning : CockpitInk.Ink);
        f.Text(T(m, Word.Resonance) + " " + t[2].Format(i.Resonance, 2), new Vector2(tx, top + 58f * u), CockpitType.Label, i.Resonance > .25f ? CockpitInk.Caution : CockpitInk.Ink);
    }

    private static void Blades(in CockpitCanvas f, Vector2 centre, float radius, byte mask, byte full, string label)
    {
        int blades = System.Numerics.BitOperations.PopCount(full);
        for (int b = 0; b < blades; b++)
        {
            Vector2 dir = CockpitCanvas.Polar(b * MathF.Tau / Math.Max(1, blades) - MathF.PI * .5f);
            bool present = (mask >> b & 1) != 0;
            if (present) f.Line(centre, centre + dir * radius, CockpitInk.Normal, 3f);
            else f.Dashed(centre, centre + dir * radius, CockpitInk.Warning, 3f, CockpitTokens.Hairline);
        }
        f.Disc(centre, radius * .12f, CockpitInk.Ink);
        f.Text(label, centre + new Vector2(0f, radius + 2f * f.U), CockpitType.Caption, CockpitInk.Dim, TextAlign.Centre);
    }

    private static void MapPage(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect r, float a, Readout[] t)
    {
        ref readonly RotorcraftCockpitInputs i = ref m.Inputs;
        CockpitCanvas f = c.With(c.Alpha * a, c.Offset);
        float u = c.U, radius = MathF.Min(r.Width, r.Height) * .45f;
        Vector2 centre = r.Centre;
        f.Circle(centre, radius, CockpitInk.Dim, CockpitTokens.Hairline);
        f.Circle(centre, radius * .5f, CockpitInk.Faint, CockpitTokens.Hairline);
        float heading = i.Heading;
        for (int d = 0; d < 360; d += 30)
        {
            Vector2 dir = CockpitCanvas.Polar(MathHelper.ToRadians(d) - heading - MathF.PI * .5f);
            f.Line(centre + dir * radius * .93f, centre + dir * radius, CockpitInk.Dim, CockpitTokens.Hairline);
            if (d % 90 == 0) f.Text(d switch { 0 => "N", 90 => "E", 180 => "S", _ => "W" }, centre + dir * radius * 1.08f, CockpitType.Caption, CockpitInk.Ink, TextAlign.Centre, 1f, true);
        }
        f.Line(centre + new Vector2(0f, -10f * u), centre + new Vector2(0f, 8f * u), CockpitInk.Ink, CockpitTokens.Bold);
        f.Line(centre + new Vector2(-9f * u, -1f * u), centre + new Vector2(9f * u, -1f * u), CockpitInk.Ink, CockpitTokens.Bold);
        Vector2 track = i.Velocity;
        if (track.LengthSquared() > 1f)
        {
            float scale = Math.Clamp(track.Length() / 80f, .1f, 1f) * radius;
            f.Line(centre, centre + new Vector2(0f, -scale), CockpitInk.Normal, CockpitTokens.Stroke);
        }
        float range = 3000f;
        f.Text(t[0].Format(range / 2000f, 1) + " km", centre + new Vector2(radius * .5f + 3f * u, 0f), CockpitType.Caption, CockpitInk.Faint);
        if (i.TargetKnown && float.IsFinite(i.TargetRange))
        {
            Vector2 dir = CockpitCanvas.Polar(-MathF.PI * .5f + i.SensorYaw);
            Vector2 target = centre + dir * Math.Clamp(i.TargetRange / (range * VehicleWorldScale.Range), 0f, 1f) * radius;
            f.Dashed(centre, target, CockpitInk.Selected, 3f, CockpitTokens.Hairline);
            f.Circle(target, 6f * u, CockpitInk.Warning, CockpitTokens.Stroke);
        }
    }

    private static void CrewPage(in CockpitCanvas c, RotorcraftCockpitModel m, CockpitRect r, float a, Readout[] t)
    {
        CockpitCanvas f = c.With(c.Alpha * a, c.Offset);
        float u = c.U, y = r.Y;
        for (int seat = 0; seat < m.CrewCount; seat++)
        {
            bool aboard = m.CrewNames[seat] != null;
            Word role = m.CrewRoles[seat] switch { Core.VehicleSeatRole.Driver => Word.Pilot, Core.VehicleSeatRole.Gunner => Word.Operator,
                Core.VehicleSeatRole.Engineer => Word.Engineer, Core.VehicleSeatRole.Commander => Word.Commander, _ => Word.Loader };
            f.Text(T(m, role), new Vector2(r.X, y), CockpitType.Caption, CockpitInk.Dim);
            f.Fitted(aboard ? m.CrewNames[seat] : T(m, Word.Vacant), new CockpitRect(r.X, y + 12f * u, r.Width, 18f * u), CockpitType.Label, aboard ? CockpitInk.Ink : CockpitInk.Faint);
            y += 36f * u;
        }
        f.Text(T(m, Word.Troops) + ": " + CockpitNumbers.Of(m.Passengers) + " / " + CockpitNumbers.Of(m.PassengerCapacity), new Vector2(r.X, y), CockpitType.Label, CockpitInk.Normal);
        ref readonly RotorcraftCockpitInputs i = ref m.Inputs;
        bool overweight = i.MaximumTakeoffMassKg > 0f && i.GrossMassKg > i.MaximumTakeoffMassKg;
        f.Text(T(m, Word.GrossMass) + ": " + t[0].Format(i.GrossMassKg) + " kg", new Vector2(r.X, y + 27f * u), CockpitType.Label, overweight ? CockpitInk.Caution : CockpitInk.Normal);
        if (i.MaximumTakeoffMassKg > 0f)
            f.Text(T(m, Word.MassLimit) + ": " + t[1].Format(i.MaximumTakeoffMassKg) + " kg", new Vector2(r.X, y + 47f * u), CockpitType.Caption, CockpitInk.Dim);
    }

    private static void Voice(in CockpitCanvas c, RotorcraftCockpitModel m, in CockpitLayout layout)
    {
        if (m.VoiceAlert < 0) return;
        CockpitRect r = layout[CockpitRegion.Annunciator];
        if (r.Empty) r = layout[CockpitRegion.Hud];
        float u = c.U;
        string text = T(m, RotorcraftCockpitModel.AlertWord((RotorAlert)m.VoiceAlert));
        Vector2 at = new(r.Centre.X, r.Bottom + 8f * u);
        Vector2 size = c.Measure(text, CockpitType.Value);
        c.Fill(new CockpitRect(at.X - size.X * .5f - 8f * u, at.Y - 2f * u, size.X + 16f * u, size.Y + 4f * u), CockpitInk.Shadow, .6f);
        c.Text(text, at, CockpitType.Value, m.Alerts.Spec(m.VoiceAlert).Level == AlertLevel.Warning ? CockpitInk.Warning : CockpitInk.Caution, TextAlign.Centre);
    }

    private static int Worst(RotorcraftCockpitModel m, AlertLevel level)
    {
        ulong lit = m.Alerts.Unacknowledged;
        for (int alert = 0; alert < m.Alerts.Count; alert++)
            if ((lit >> alert & 1) != 0 && m.Alerts.Spec(alert).Level == level) return alert;
        return -1;
    }
}
