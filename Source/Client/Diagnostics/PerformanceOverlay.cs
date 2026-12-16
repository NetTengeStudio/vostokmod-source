using System;
using System.Diagnostics;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace Vostok.Diagnostics;

internal static class PerformanceOverlay
{
    private static readonly string[] labels = Enum.GetNames<PerformanceZone>();
    private static readonly string[] rows = new string[24];
    private static readonly float[] bars = new float[64];
    private static readonly bool[] ranked = new bool[PerformanceCapture.Zones];
    private static bool visible, expanded, inspecting, highlighted;
    private static int rowCount, lastWidth, lastHeight;
    private static float lastScale, rowHeight, panelWidth;
    private static Vector2 groundLeft, surfaceRight;
    internal static void Attach(Harmony harmony)
    {
        var draw = ModuleHost.Bind(typeof(PerformanceOverlay), nameof(Draw)); draw.priority = Priority.Last;
        harmony.Patch(AccessTools.Method(typeof(GUI), nameof(GUI.Draw), new[] { typeof(Camera), typeof(SpriteBatch) }), postfix: draw);
    }
    internal static void Show(bool full) { visible = true; expanded = full; Refresh(); }
    internal static void Hide() { visible = inspecting = highlighted = false; }
    internal static void Inspect() { visible = expanded = true; inspecting = !inspecting; Refresh(); }
    internal static void Refresh()
    {
        if (!visible || GUIStyle.SmallFont == null) return;
        PerformanceCapture capture = EngineDiagnostics.Capture; PerformanceSummary summary = EngineDiagnostics.Summary;
        rowCount = 0; highlighted = false;
        rows[rowCount++] = capture?.Running == true ? "Vostok / ЖИВОЙ ПРОФИЛЬ" : "Vostok / ЗАМЕР ОСТАНОВЛЕН";
        rows[rowCount++] = FormattableString.Invariant($"{summary.Fps:F1} FPS  кадр p50/95/99: {summary.P50:F2}/{summary.P95:F2}/{summary.P99:F2} мс");
        double frames = Math.Max(1, summary.Frames);
        var zones = summary.Zones;
        rows[rowCount++] = FormattableString.Invariant($"Update {zones[(int)PerformanceZone.EngineUpdate].TotalMilliseconds / frames:F2}  Render {(zones[(int)PerformanceZone.EngineDraw].TotalMilliseconds - zones[(int)PerformanceZone.DrawPacing].TotalMilliseconds) / frames:F2}  Present {zones[(int)PerformanceZone.Present].TotalMilliseconds / frames:F2} мс");
        rows[rowCount++] = FormattableString.Invariant($"Pacing {zones[(int)PerformanceZone.DrawPacing].TotalMilliseconds / frames:F2}  вне вызовов {summary.UnmeasuredMilliseconds / frames:F2}  длинных {summary.OverBudget}/{summary.Frames}");
        rows[rowCount++] = summary.GpuSamples > 0 ? FormattableString.Invariant($"GPU p50/p99 {summary.GpuP50:F2}/{summary.GpuP99:F2} мс; {summary.GpuSamples} проб") : "GPU: " + PerformanceGpu.Status;
        rows[rowCount++] = FormattableString.Invariant($"Аллокации процесса {summary.Allocated / Math.Max(.001, summary.Seconds) / 1000000:F2} МБ/с  GC {summary.Gen0}/{summary.Gen1}/{summary.Gen2}");
        PerformanceProcessSample cpu = EngineDiagnostics.ProcessSample;
        PerformanceRemoteSample remote = PerformanceTelemetry.Remote;
        double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        bool remoteReady = remote.Status == 1 && now - PerformanceTelemetry.ReceivedAt < 3 && PerformanceTelemetry.RoundTripMilliseconds <= 1000 && remote.Seconds > 0 && cpu.Duration > 0;
        if (remoteReady)
        {
            double local = cpu.CpuMilliseconds / cpu.Seconds(Stopwatch.Frequency);
            bool same = remote.Machine == PerformanceTelemetry.Machine && remote.Process == Environment.ProcessId;
            double combined = local + (same ? 0 : remote.CpuMilliseconds / remote.Seconds);
            rows[rowCount++] = FormattableString.Invariant($"CPU Σ клиент+хост ≈{combined:F0} мс/с  RTT {PerformanceTelemetry.RoundTripMilliseconds:F0} мс");
            rows[rowCount++] = FormattableString.Invariant($"Хост: tick p95/99 {remote.P95:F2}/{remote.P99:F2}  снег {remote.SnowMilliseconds:F2} мс/tick  очередь {remote.Pending}");
        }
        else rows[rowCount++] = remote.Status == 2 ? "Хост: нужны права ConsoleCommands" : remote.Status == 3 ? "Хост: предыдущая запись сохраняется" : "Хост: нет свежего окна; vostok_perf server 60";
        if (expanded && capture != null)
        {
            rows[rowCount++] = "SELF / мс на кадр; время workers суммируется";
            Array.Clear(ranked);
            for (int rank = 0; rank < 5; rank++)
            {
                int best = -1; double largest = 0;
                for (int i = 0; i < zones.Length; i++) if (!ranked[i] && zones[i].SelfMilliseconds > largest) { largest = zones[i].SelfMilliseconds; best = i; }
                if (best < 0) break; ranked[best] = true;
                rows[rowCount++] = FormattableString.Invariant($"{labels[best]}: {largest / frames:F3}  p99 {zones[best].P99Self:F3}  вызовов {zones[best].Calls / frames:F1}");
            }
            long frame = summary.WorstFrame;
            rows[rowCount++] = frame > 0 ? FormattableString.Invariant($"Худший кадр #{frame}: {capture.Frame(frame).Duration * 1000d / capture.Frequency:F2} мс; крупнейший SELF: {summary.Dominant(capture, frame)}") : "Прогрев: полного интервала кадра ещё нет";
            rows[rowCount++] = FormattableString.Invariant($"В кадре: маска {capture.Work(frame, PerformanceCounter.FieldPixels)} px / {capture.Work(frame, PerformanceCounter.FieldColumns)} col; mesh {capture.Work(frame, PerformanceCounter.MeshSections)}; upload {capture.Work(frame, PerformanceCounter.TextureBytes) + capture.Work(frame, PerformanceCounter.VertexBytes)} B");
            rows[rowCount++] = FormattableString.Invariant($"Контекст: материал {capture.Work(frame, PerformanceCounter.MaterialWrites)}; профили {capture.Work(frame, PerformanceCounter.ProfileKnots)}; частицы {capture.Work(frame, PerformanceCounter.ParticleSteps)}; сеть {capture.Work(frame, PerformanceCounter.SentBytes)} B");
            rows[rowCount++] = FormattableString.Invariant($"Потеря истории {capture.OverwrittenEvents}; непривязанных вызовов {capture.InvalidScopes}; отсутствующих хуков {EngineDiagnostics.Missing.Count}");
            if (inspecting) InspectPoint();
        }
        rows[rowCount++] = "vostok_perf: both 60 | spike 33 60 | inspect | stop | off";
        lastWidth = GameMain.GraphicsWidth; lastHeight = GameMain.GraphicsHeight; lastScale = GUI.Scale;
        rowHeight = MathF.Ceiling(GUIStyle.SmallFont.MeasureString("Mg").Y + 3 * GUI.Scale);
        panelWidth = 0;
        for (int i = 0; i < rowCount; i++) panelWidth = MathF.Max(panelWidth, GUIStyle.SmallFont.MeasureString(rows[i]).X);
        panelWidth = MathF.Min(panelWidth + 24 * GUI.Scale, GameMain.GraphicsWidth - 24 * GUI.Scale);
        float textWidth = panelWidth - 24 * GUI.Scale;
        for (int i = 0; i < rowCount; i++)
        {
            string text = rows[i];
            if (GUIStyle.SmallFont.MeasureString(text).X <= textWidth) continue;
            int low = 0, high = text.Length;
            while (low < high) { int middle = (low + high + 1) / 2; if (GUIStyle.SmallFont.MeasureString(text.Substring(0, middle) + "…").X <= textWidth) low = middle; else high = middle - 1; }
            rows[i] = text.Substring(0, low) + "…";
        }
        Array.Clear(bars);
        if (capture != null && capture.Count > 0)
            for (int i = 0; i < capture.Count; i++)
            { int bin = i * bars.Length / capture.Count; bars[bin] = MathF.Max(bars[bin], (float)(capture.Frame(capture.OldestFrame + i).Duration * 1000d / capture.Frequency)); }
    }
    private static void InspectPoint()
    {
        SnowField snow = SnowRuntime.Field; Camera camera = GameMain.GameScreen?.Cam;
        if (snow == null || camera == null) { rows[rowCount++] = "Инспектор: снег этой карты не активен"; return; }
        Vec2 at = WeatherMap.Local(camera.ScreenToWorld(PlayerInput.MousePosition));
        int id = snow.FindGround(at, .5f, snow.MaximumDepth + 2);
        if (id < 0) { rows[rowCount++] = FormattableString.Invariant($"Под курсором {at.X:F2}, {at.Y:F2}: опоры нет"); return; }
        ref readonly SnowTopologyNode ground = ref snow.Topology.Nodes[id];
        rows[rowCount++] = FormattableString.Invariant($"Узел #{id} ch={ground.ChainId} {at.X:F2}, {at.Y:F2}: d={snow.Depth(id):F3}м t={snow.TreadDepth(id):F3}м ρ={snow.Density[id]:F0}");
        rows[rowCount++] = FormattableString.Invariant($"Корка={snow.Crust[id]:F2}; масса={snow.NodeMass(id):F3} кг/м; воздух={snow.Grid.ExposureAt(at.X, at.Y):F2}");
        groundLeft = WeatherMap.World(new Vec2(ground.LeftX, ground.GroundAt(ground.LeftX)));
        surfaceRight = WeatherMap.World(new Vec2(ground.RightX, snow.TopAt(id, ground.RightX, includePrediction: true)));
        highlighted = true;
    }
    private static void Draw(SpriteBatch spriteBatch)
    {
        if (!visible || GUIStyle.SmallFont == null) return;
        using var measured = Performance.Measure(PerformanceZone.Diagnostics);
        try { Render(spriteBatch); }
        catch (Exception error) { Hide(); ModLog.Once("Performance overlay: " + error.Message); }
    }
    private static void Render(SpriteBatch spriteBatch)
    {
        if (lastWidth != GameMain.GraphicsWidth || lastHeight != GameMain.GraphicsHeight || lastScale != GUI.Scale) Refresh();
        float pad = 12 * GUI.Scale, x = GameMain.GraphicsWidth - panelWidth - pad, y = pad;
        int shown = Math.Min(rowCount, Math.Max(4, (int)((GameMain.GraphicsHeight - pad * 2 - 56 * GUI.Scale) / rowHeight)));
        float graphHeight = 40 * GUI.Scale;
        GUI.DrawRectangle(spriteBatch, new Vector2(x, y), new Vector2(panelWidth, shown * rowHeight + graphHeight + pad * 2), new Color(8, 15, 21, 230), true);
        for (int i = 0; i < shown; i++) GUI.DrawString(spriteBatch, new Vector2(x + pad, y + pad + i * rowHeight), rows[i], i == 0 ? Color.LightCyan : Color.White, font: GUIStyle.SmallFont);
        float graphY = y + pad + shown * rowHeight, graphWidth = panelWidth - pad * 2;
        for (int i = 0; i < bars.Length; i++)
        {
            float height = MathF.Min(graphHeight, bars[i] / 50 * graphHeight);
            Color color = bars[i] > 33.33f ? Color.OrangeRed : bars[i] > 16.67f ? Color.Gold : Color.LightGreen;
            GUI.DrawRectangle(spriteBatch, new Vector2(x + pad + i * graphWidth / bars.Length, graphY + graphHeight - height), new Vector2(MathF.Max(1, graphWidth / bars.Length - 1), height), color, true);
        }
        if (highlighted && GameMain.GameScreen?.Cam is Camera camera)
        {
            Vector2 a = camera.WorldToScreen(groundLeft), b = camera.WorldToScreen(surfaceRight);
            GUI.DrawRectangle(spriteBatch, Vector2.Min(a, b), Vector2.Max(new Vector2(MathF.Abs(a.X - b.X), MathF.Abs(a.Y - b.Y)), new Vector2(2)), Color.Cyan);
        }
    }
}
