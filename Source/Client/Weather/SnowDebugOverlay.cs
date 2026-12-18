using System;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

/// <summary>
/// Post-light live debug overlay for SnowTopology (`vostok_snow_debug topo`).
/// Renders welded chains (green), weld joints (white ticks), real free eaves (cyan circles),
/// and retaining walls (yellow vertical bars) in Submarine-local coordinates.
/// </summary>
internal static class SnowDebugOverlay
{
    private static readonly Color ChainColor = new(55, 255, 110, 240);
    private static readonly Color BridgeColor = new(130, 255, 190, 245);
    private static readonly Color GateChainColor = new(140, 220, 255, 240);
    private static readonly Color NormalColor = new(55, 255, 110, 115);
    private static readonly Color WeldTickColor = new(245, 255, 245, 230);
    private static readonly Color EaveColor = new(0, 245, 255, 255);
    private static readonly Color WallColor = new(255, 225, 45, 255);
    private static readonly Color PanelBg = new(8, 14, 20, 220);
    private static readonly Color PanelBorder = new(65, 185, 120, 210);

    private static readonly int[] visibleChainIds = new int[1024];

    private static readonly Color BearingColor = new(255, 0, 220, 255);
    private static readonly Color BackProfileColor = new(0, 175, 255, 255);
    private static readonly Color TreadProfileColor = new(255, 230, 0, 255);
    private static readonly Color FrontProfileColor = new(255, 95, 0, 255);
    private static readonly Color BootSoleColor = new(0, 255, 70, 255);
    private static readonly Color OverlayCasingColor = new(0, 0, 0, 195);

    internal static bool TopoEnabled { get; private set; }
    internal static bool PhysicsEnabled { get; private set; }
    internal static bool ContactsEnabled { get; private set; }
    internal static bool MaterialEnabled { get; private set; }
    internal static bool AnyEnabled => TopoEnabled || PhysicsEnabled || ContactsEnabled || MaterialEnabled;

    internal static void Reset() => TopoEnabled = PhysicsEnabled = ContactsEnabled = MaterialEnabled = false;

    internal static void HandleCommand(string[] args)
    {
        if (args == null || args.Length == 0)
        {
            ModLog.Message($"Snow debug: topo={TopoEnabled} physics={PhysicsEnabled} contacts={ContactsEnabled} material={MaterialEnabled} | Usage: vostok_snow_debug topo|physics|contacts|material|all|off|stats");
            return;
        }

        string cmd = args[0].Trim().ToLowerInvariant();
#if SNOW_RD && VOSTOK_DIAG
        if (cmd == "xray")
        {
            Diagnostics.GpuPipelineProbe.ArmForDiag(Diagnostics.InEngineDiagHost.CapturesRoot,
                "section_" + DateTime.UtcNow.Ticks, false, null, true);
            return;
        }
#endif
        if (cmd == "off")
        {
            Reset();
            ModLog.Message("Snow debug overlays: ALL OFF");
            return;
        }

        if (cmd == "all" || cmd == "on")
        {
            TopoEnabled = PhysicsEnabled = ContactsEnabled = MaterialEnabled = true;
            LogSummary("ALL ON");
            return;
        }

        bool? explicitState = args.Length >= 2
            ? args[1].Trim().ToLowerInvariant() switch { "on" => true, "off" => false, _ => null }
            : null;

        switch (cmd)
        {
            case "topo":
                TopoEnabled = explicitState ?? !TopoEnabled;
                LogSummary($"topo={(TopoEnabled ? "ON" : "OFF")}");
                return;
            case "physics":
                PhysicsEnabled = explicitState ?? !PhysicsEnabled;
                ModLog.Message($"Snow physics overlay (H_bearing / HBack / HTread): {(PhysicsEnabled ? "ON" : "OFF")}");
                return;
            case "contacts":
                ContactsEnabled = explicitState ?? !ContactsEnabled;
                ModLog.Message($"Snow contacts overlay (boot soles / forces / MLS-MPM): {(ContactsEnabled ? "ON" : "OFF")}");
                return;
            case "material":
                MaterialEnabled = explicitState ?? !MaterialEnabled;
                ModLog.Message($"Snow material overlay (density/compaction): {(MaterialEnabled ? "ON" : "OFF")}");
                return;
            case "stats":
                LogSummary(AnyEnabled ? "ON" : "OFF");
                return;
            default:
                ModLog.Message("Usage: vostok_snow_debug topo|physics|contacts|material|all|off|stats [on|off]");
                return;
        }
    }

    private static void LogSummary(string state)
    {
        SnowTopology topo = SnowRuntime.Topology;
        if (topo == null)
        {
            ModLog.Message($"Snow topology debug overlay: {state} (no active Vostok weather topology yet)");
            return;
        }
        SnowTopologyStats s = topo.Stats;
        ModLog.Message(
            $"Snow topology debug overlay: {state} | chains={s.ChainCount} nodes={s.NodeCount} (4cm) " +
            $"welds={s.WeldedSeamCount} eaves={s.FreeEaveCount} walls={s.WallEndCount} " +
            $"trimFiltered={s.FilteredThinTrim} buttCapsCut={s.RejectedButtCaps} " +
            $"maxChain={s.MaxChainLengthMetres:F1}m atlasRows={s.AtlasTotalChunks} hash={topo.LayoutHash:X16}");
    }

    internal static void Draw(SpriteBatch batch)
    {
        if (!AnyEnabled || batch == null || !WeatherService.Active) return;
        SnowTopology topo = SnowRuntime.Topology;
        SnowField field = SnowRuntime.Field;
        Camera cam = GameMain.GameScreen?.Cam;
        if (topo == null || cam == null) return;

        float units = WeatherService.UnitsPerMetre;
        Vector2 frame = WeatherMap.DrawFrame;
        Rectangle worldView = cam.WorldView;
        float margin = 200f;
        float viewLeft = (worldView.X - margin - frame.X) / units;
        float viewRight = (worldView.X + worldView.Width + margin - frame.X) / units;
        float viewBottom = (worldView.Y - worldView.Height - margin - frame.Y) / units;
        float viewTop = (worldView.Y + margin - frame.Y) / units;

        int hitCount = topo.QueryChainsX(viewLeft, viewRight, visibleChainIds);
        float invZoom = 1f / MathF.Max(0.15f, cam.Zoom);
        float lineWidth = Math.Clamp(2.8f * invZoom, 1.5f, 12f);
        float thinWidth = Math.Clamp(1.4f * invZoom, 1.0f, 6f);
        float eaveRadius = Math.Clamp(9.0f * invZoom, 5f, 34f);
        float weldHalf = Math.Clamp(6.5f * invZoom, 3.5f, 22f);
        float normalLen = Math.Clamp(14.0f * invZoom, 8f, 40f);
        int drawnChains = 0, drawnEaves = 0, drawnWalls = 0, drawnWelds = 0;

        batch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.LinearClamp,
            DepthStencilState.None, RasterizerState.CullNone, null, cam.Transform);
        try
        {
            for (int i = 0; i < hitCount; i++)
            {
                int chainId = visibleChainIds[i];
                ref readonly SnowChain chain = ref topo.Chains[chainId];
                if (chain.Bounds.Top < viewBottom || chain.Bounds.Bottom > viewTop) continue;
                drawnChains++;

                if (TopoEnabled)
                {
                    ReadOnlySpan<SnowChainSegment> segs = topo.ChainSegments(chainId);
                    float normalAccum = 0.6f;

                    for (int s = 0; s < segs.Length; s++)
                    {
                        ref readonly SnowChainSegment seg = ref segs[s];
                        Vector2 pA = ToDraw(seg.A, frame, units);
                        Vector2 pB = ToDraw(seg.B, frame, units);
                        Color segCol = (seg.Flags & SnowNodeFlags.Gate) != 0
                            ? GateChainColor
                            : (seg.Flags & SnowNodeFlags.Bridge) != 0 ? BridgeColor : ChainColor;

                        GUI.DrawLine(batch, pA, pB, segCol, depth: 0f, width: lineWidth);

                        if (seg.IsWeldStart)
                        {
                            Vector2 nDraw = new(seg.Normal.X, -seg.Normal.Y);
                            GUI.DrawLine(batch, pA - nDraw * weldHalf, pA + nDraw * weldHalf, WeldTickColor, depth: 0f, width: thinWidth);
                            drawnWelds++;
                        }

                        float arc = seg.ArcLength;
                        normalAccum += arc;
                        if (normalAccum >= 1.2f && arc > 0.08f)
                        {
                            Vector2 mid = (pA + pB) * 0.5f;
                            Vector2 nDraw = new(seg.Normal.X, -seg.Normal.Y);
                            GUI.DrawLine(batch, mid, mid + nDraw * normalLen, NormalColor, depth: 0f, width: thinWidth);
                            normalAccum = 0f;
                        }
                    }

                    DrawEndpoint(batch, chain.LeftPoint, chain.LeftNormal, chain.LeftEnd, chain.LeftWallHeight,
                        frame, units, lineWidth, thinWidth, eaveRadius, isLeft: true, ref drawnEaves, ref drawnWalls);
                    DrawEndpoint(batch, chain.RightPoint, chain.RightNormal, chain.RightEnd, chain.RightWallHeight,
                        frame, units, lineWidth, thinWidth, eaveRadius, isLeft: false, ref drawnEaves, ref drawnWalls);
                }

                if ((PhysicsEnabled || MaterialEnabled) && field != null && chain.NodeCount >= 2)
                {
                    int step = Math.Max(1, chain.NodeCount > 400 ? 2 : 1);
                    for (int k = 0; k < chain.NodeCount - step; k += step)
                    {
                        int i0 = chain.NodeStart + k;
                        int i1 = chain.NodeStart + k + step;
                        ref readonly SnowTopologyNode n0 = ref topo.Nodes[i0];
                        ref readonly SnowTopologyNode n1 = ref topo.Nodes[i1];
                        if (n1.X < viewLeft || n0.X > viewRight) continue;
                        if (PhysicsEnabled)
                        {
                            float b0v = field.VisualBack(i0) * n0.InvNormalY;
                            float b1v = field.VisualBack(i1) * n1.InvNormalY;
                            float t0v = field.VisualTread(i0) * n0.InvNormalY;
                            float t1v = field.VisualTread(i1) * n1.InvNormalY;
                            float f0v = t0v + (b0v - t0v) * SnowTuning.FrontLipRatio;
                            float f1v = t1v + (b1v - t1v) * SnowTuning.FrontLipRatio;
                            Vector2 b0 = ToDraw(new Vec2(n0.X, n0.GroundY + b0v), frame, units);
                            Vector2 b1 = ToDraw(new Vec2(n1.X, n1.GroundY + b1v), frame, units);
                            Vector2 t0 = ToDraw(new Vec2(n0.X, n0.GroundY + t0v), frame, units);
                            Vector2 t1 = ToDraw(new Vec2(n1.X, n1.GroundY + t1v), frame, units);
                            Vector2 f0 = ToDraw(new Vec2(n0.X, n0.GroundY + f0v), frame, units);
                            Vector2 f1 = ToDraw(new Vec2(n1.X, n1.GroundY + f1v), frame, units);
                            GUI.DrawLine(batch, b0, b1, BackProfileColor, depth: 0f, width: thinWidth);
                            if (b0v - t0v > 0.004f || b1v - t1v > 0.004f)
                            {
                                GUI.DrawLine(batch, t0, t1, TreadProfileColor, depth: 0f, width: thinWidth * 1.15f);
                                GUI.DrawLine(batch, f0, f1, FrontProfileColor, depth: 0f, width: thinWidth * 1.15f);
                            }
                        }
                        if (MaterialEnabled && field.HBack[i0] > 0.02f)
                        {
                            float comp = SnowMaterial.CompactionMetric(field.Density[i0]);
                            Color mc = Color.Lerp(new Color(80, 210, 255, 220), new Color(255, 70, 90, 235), comp);
                            Vector2 g0 = ToDraw(new Vec2(n0.X, n0.GroundY + 0.02f), frame, units);
                            Vector2 g1 = ToDraw(new Vec2(n1.X, n1.GroundY + 0.02f), frame, units);
                            GUI.DrawLine(batch, g0, g1, mc, depth: 0f, width: lineWidth * 1.35f);
                        }
                    }
                }
            }

            // Draw passable Box2D H_bearing macro polyline (magenta)
            if (PhysicsEnabled && field != null)
            {
                Span<Vec2> runPts = stackalloc Vec2[256];
                Span<int> runStarts = stackalloc int[32];
                Span<int> runCounts = stackalloc int[32];
                Span<bool> runOneWay = stackalloc bool[32];
                int written = SnowBearingProfile.ExtractRuns(field, viewLeft, viewRight, runPts, runStarts, runCounts, runOneWay, out int runCount);
                for (int r = 0; r < runCount; r++)
                {
                    int st = runStarts[r], cnt = runCounts[r];
                    for (int j = 0; j < cnt - 1; j++)
                    {
                        Vector2 p0 = ToDraw(runPts[st + j], frame, units);
                        Vector2 p1 = ToDraw(runPts[st + j + 1], frame, units);
                        GUI.DrawLine(batch, p0, p1, BearingColor, depth: 0f, width: lineWidth * 1.15f);
                    }
                }
            }

            // Draw real boot sole heel->toe segments and stance weight indicators
            if (ContactsEnabled && field != null)
            {
                foreach (Character ch in Character.CharacterList)
                {
                    if (ch == null || ch.Removed || !ch.Enabled) continue;
                    foreach (LimbType lt in new[] { LimbType.LeftFoot, LimbType.RightFoot })
                    {
                        if (!SnowContacts.TryFootKinematics(ch, lt, out Vec2 heel, out Vec2 toe, out _, out float forceN, out _, out _, out _))
                            continue;
                        Vector2 pH = ToDraw(heel, frame, units);
                        Vector2 pT = ToDraw(toe, frame, units);
                        GUI.DrawLine(batch, pH, pT, BootSoleColor, depth: 0f, width: lineWidth * 1.4f);
                        if (forceN > 10f)
                        {
                            Vector2 mid = (pH + pT) * 0.5f;
                            float fLen = Math.Clamp(forceN / 25f, 8f, 90f) * invZoom;
                            GUI.DrawLine(batch, mid, new Vector2(mid.X, mid.Y + fLen), WallColor, depth: 0f, width: thinWidth * 1.2f);
                        }
                    }
                }
            }
        }
        finally
        {
            batch.End();
        }

        if (TopoEnabled)
            DrawHudLegend(batch, topo.Stats, drawnChains, drawnWelds, drawnEaves, drawnWalls);
    }

    /// <summary>
    /// Synchronous Stage 1 diagnostic overlay pass rendered into an offscreen RT from the exact same frozen frame:
    /// draws HBack (cyan), HTread (yellow), HFront (orange), H_bearing (magenta), and boot sole heel->toe (green).
    /// </summary>
    internal static void DrawStage1Overlay(SpriteBatch batch, Camera cam)
    {
        if (batch == null || cam == null || !WeatherService.Active) return;
        SnowTopology topo = SnowRuntime.Topology;
        SnowField field = SnowRuntime.Field;
        if (topo == null || field == null) return;

        float units = WeatherService.UnitsPerMetre;
        Vector2 frame = WeatherMap.DrawFrame;
        Rectangle worldView = cam.WorldView;
        float margin = 200f;
        float viewLeft = (worldView.X - margin - frame.X) / units;
        float viewRight = (worldView.X + worldView.Width + margin - frame.X) / units;
        float viewBottom = (worldView.Y - worldView.Height - margin - frame.Y) / units;
        float viewTop = (worldView.Y + margin - frame.Y) / units;

        int hitCount = topo.QueryChainsX(viewLeft, viewRight, visibleChainIds);
        float invZoom = 1f / MathF.Max(0.15f, cam.Zoom);
        // Constant 2.4..3.2 screen-px high-contrast lines with dark casing across the full frame width
        float backW = Math.Clamp(2.4f * invZoom, 1.0f, 10f);
        float frontW = Math.Clamp(2.6f * invZoom, 1.1f, 10f);
        float treadW = Math.Clamp(2.4f * invZoom, 1.0f, 10f);
        float bearW = Math.Clamp(3.0f * invZoom, 1.3f, 12f);
        float soleW = Math.Clamp(3.2f * invZoom, 1.4f, 12f);
        float casingPad = Math.Clamp(1.8f * invZoom, 0.8f, 6f);
        float thinWidth = Math.Clamp(1.6f * invZoom, 0.8f, 5f);

        static void DrawCasedLine(SpriteBatch b, Vector2 a, Vector2 c, Color color, float w, float pad)
        {
            GUI.DrawLine(b, a, c, OverlayCasingColor, 0f, w + pad);
            GUI.DrawLine(b, a, c, color, 0f, w);
        }

        batch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.LinearClamp,
            DepthStencilState.None, RasterizerState.CullNone, null, cam.Transform);
        try
        {
            for (int i = 0; i < hitCount; i++)
            {
                int chainId = visibleChainIds[i];
                ref readonly SnowChain chain = ref topo.Chains[chainId];
                if (chain.Bounds.Top < viewBottom || chain.Bounds.Bottom > viewTop || chain.NodeCount < 2) continue;

                for (int k = 0; k < chain.NodeCount - 1; k++)
                {
                    int i0 = chain.NodeStart + k;
                    int i1 = i0 + 1;
                    ref readonly SnowTopologyNode n0 = ref topo.Nodes[i0];
                    ref readonly SnowTopologyNode n1 = ref topo.Nodes[i1];
                    if (n1.X < viewLeft || n0.X > viewRight) continue;

                    float b0v = field.VisualBack(i0) * n0.InvNormalY;
                    float b1v = field.VisualBack(i1) * n1.InvNormalY;
                    if (b0v < 0.005f && b1v < 0.005f) continue;

                    float t0v = field.VisualTread(i0) * n0.InvNormalY;
                    float t1v = field.VisualTread(i1) * n1.InvNormalY;
                    float f0v = t0v + (b0v - t0v) * SnowTuning.FrontLipRatio;
                    float f1v = t1v + (b1v - t1v) * SnowTuning.FrontLipRatio;

                    DrawCasedLine(batch, ToDraw(new Vec2(n0.X, n0.GroundY + b0v), frame, units),
                        ToDraw(new Vec2(n1.X, n1.GroundY + b1v), frame, units), BackProfileColor, backW, casingPad);
                    DrawCasedLine(batch, ToDraw(new Vec2(n0.X, n0.GroundY + f0v), frame, units),
                        ToDraw(new Vec2(n1.X, n1.GroundY + f1v), frame, units), FrontProfileColor, frontW, casingPad);
                    DrawCasedLine(batch, ToDraw(new Vec2(n0.X, n0.GroundY + t0v), frame, units),
                        ToDraw(new Vec2(n1.X, n1.GroundY + t1v), frame, units), TreadProfileColor, treadW, casingPad);
                }
            }

            Span<Vec2> runPts = stackalloc Vec2[256];
            Span<int> runStarts = stackalloc int[32];
            Span<int> runCounts = stackalloc int[32];
            Span<bool> runOneWay = stackalloc bool[32];
            SnowBearingProfile.ExtractRuns(field, viewLeft, viewRight, runPts, runStarts, runCounts, runOneWay, out int runCount);
            for (int r = 0; r < runCount; r++)
            {
                int st = runStarts[r], cnt = runCounts[r];
                for (int j = 0; j < cnt - 1; j++)
                {
                    DrawCasedLine(batch, ToDraw(runPts[st + j], frame, units),
                        ToDraw(runPts[st + j + 1], frame, units), BearingColor, bearW, casingPad);
                }
            }

            foreach (Character ch in Character.CharacterList)
            {
                if (ch == null || ch.Removed || !ch.Enabled) continue;
                foreach (LimbType lt in new[] { LimbType.LeftFoot, LimbType.RightFoot })
                {
                    if (!SnowContacts.TryFootStage1Telemetry(ch, lt, out FootStage1Telemetry ft)) continue;
                    Vector2 pH = ToDraw(ft.Heel, frame, units);
                    Vector2 pT = ToDraw(ft.Toe, frame, units);
                    DrawCasedLine(batch, pH, pT, BootSoleColor, soleW, casingPad);
                    // Small tick at heel & toe endpoints
                    GUI.DrawLine(batch, new Vector2(pH.X, pH.Y - 4f * invZoom), new Vector2(pH.X, pH.Y + 4f * invZoom), Color.White, 0f, thinWidth);
                    GUI.DrawLine(batch, new Vector2(pT.X, pT.Y - 4f * invZoom), new Vector2(pT.X, pT.Y + 4f * invZoom), Color.White, 0f, thinWidth);
                }
            }
        }
        finally
        {
            batch.End();
        }

        // Compact screen-space legend
        if (GUIStyle.SmallFont != null)
        {
            batch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.LinearClamp,
                DepthStencilState.None, RasterizerState.CullNone);
            try
            {
                string legend = "STAGE 1 OVERLAY | CYAN=HBack  ORANGE=HFront  YELLOW=HTread  MAGENTA=H_bearing  GREEN=Sole(heel->toe)";
                Vector2 sz = GUIStyle.SmallFont.MeasureString(legend);
                var bg = new Rectangle(12, 12, (int)MathF.Ceiling(sz.X) + 16, (int)MathF.Ceiling(sz.Y) + 10);
                GUI.DrawRectangle(batch, bg, PanelBg, isFilled: true);
                GUI.DrawRectangle(batch, bg, PanelBorder, isFilled: false, thickness: 1);
                GUI.DrawString(batch, new Vector2(20, 17), legend, Color.White, font: GUIStyle.SmallFont);
            }
            finally
            {
                batch.End();
            }
        }
    }

    private static void DrawEndpoint(
        SpriteBatch batch, Vec2 point, Vec2 normal, SnowEndKind kind, float wallHeight,
        Vector2 frame, float units, float lineWidth, float thinWidth, float radius,
        bool isLeft, ref int eaveCount, ref int wallCount)
    {
        Vector2 p = ToDraw(point, frame, units);
        if (kind == SnowEndKind.FreeEave)
        {
            eaveCount++;
            DrawCircleOutline(batch, p, radius, 14, EaveColor, lineWidth * 0.85f);
            // Crosshair center + short outward tangent indicator
            float rCross = radius * 0.48f;
            GUI.DrawLine(batch, new Vector2(p.X - rCross, p.Y), new Vector2(p.X + rCross, p.Y), EaveColor, depth: 0f, width: thinWidth);
            GUI.DrawLine(batch, new Vector2(p.X, p.Y - rCross), new Vector2(p.X, p.Y + rCross), EaveColor, depth: 0f, width: thinWidth);
        }
        else
        {
            wallCount++;
            float drawH = Math.Clamp(wallHeight, 0.28f, 1.8f) * units;
            Vector2 top = new(p.X, p.Y - drawH);
            GUI.DrawLine(batch, p, top, WallColor, depth: 0f, width: lineWidth * 1.2f);
            float cap = radius * 0.65f;
            float dir = isLeft ? -1f : 1f;
            GUI.DrawLine(batch, p, new Vector2(p.X + dir * cap, p.Y), WallColor, depth: 0f, width: lineWidth * 0.9f);
            GUI.DrawLine(batch, top, new Vector2(top.X + dir * cap, top.Y), WallColor, depth: 0f, width: lineWidth * 0.9f);
        }
    }

    private static void DrawCircleOutline(SpriteBatch batch, Vector2 center, float radius, int segments, Color color, float width)
    {
        float step = MathF.Tau / segments;
        Vector2 prev = new(center.X + radius, center.Y);
        for (int i = 1; i <= segments; i++)
        {
            float a = i * step;
            Vector2 next = new(center.X + MathF.Cos(a) * radius, center.Y + MathF.Sin(a) * radius);
            GUI.DrawLine(batch, prev, next, color, depth: 0f, width: width);
            prev = next;
        }
    }

    private static void DrawHudLegend(SpriteBatch batch, in SnowTopologyStats stats,
        int visChains, int visWelds, int visEaves, int visWalls)
    {
        if (GUIStyle.SmallFont == null) return;
        float x = 16f, y = 16f, pad = 10f;
        float rowH = MathF.Ceiling(GUIStyle.SmallFont.MeasureString("Ag").Y + 4f);
        string l0 = "SNOW TOPOLOGY DEBUG (vostok_snow_debug topo)";
        string l1 = $"Map: {stats.ChainCount} chains | {stats.NodeCount} nodes (4cm) | {stats.WeldedSeamCount} welds | {stats.FreeEaveCount} eaves | {stats.WallEndCount} walls";
        string l2 = $"Filtered: {stats.FilteredThinTrim} thin trim, {stats.RejectedButtCaps} butt-caps | Max chain: {stats.MaxChainLengthMetres:F1}m ({stats.AtlasTotalChunks} atlas rows)";
        string l3 = $"In View: {visChains} chains | {visWelds} weld joints | {visEaves} eaves | {visWalls} walls";
        string l4 = "GREEN = Welded Chain   |   WHITE | = Weld Seam   |   CYAN O = Free Eave   |   YELLOW | = Retaining Wall";

        float w = MathF.Max(
            MathF.Max(GUIStyle.SmallFont.MeasureString(l0).X, GUIStyle.SmallFont.MeasureString(l1).X),
            MathF.Max(GUIStyle.SmallFont.MeasureString(l2).X, GUIStyle.SmallFont.MeasureString(l4).X)) + pad * 2f;
        float h = rowH * 5f + pad * 2f;

        batch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.LinearClamp,
            DepthStencilState.None, RasterizerState.CullNone);
        try
        {
            var rect = new Rectangle((int)x, (int)y, (int)MathF.Ceiling(w), (int)MathF.Ceiling(h));
            GUI.DrawRectangle(batch, rect, PanelBg, isFilled: true);
            GUI.DrawRectangle(batch, rect, PanelBorder, isFilled: false, thickness: 1);
            GUI.DrawString(batch, new Vector2(x + pad, y + pad + rowH * 0), l0, ChainColor, font: GUIStyle.SmallFont);
            GUI.DrawString(batch, new Vector2(x + pad, y + pad + rowH * 1), l1, Color.White, font: GUIStyle.SmallFont);
            GUI.DrawString(batch, new Vector2(x + pad, y + pad + rowH * 2), l2, Color.LightGray, font: GUIStyle.SmallFont);
            GUI.DrawString(batch, new Vector2(x + pad, y + pad + rowH * 3), l3, EaveColor, font: GUIStyle.SmallFont);
            GUI.DrawString(batch, new Vector2(x + pad, y + pad + rowH * 4), l4, WallColor, font: GUIStyle.SmallFont);
        }
        finally
        {
            batch.End();
        }
    }

    private static Vector2 ToDraw(Vec2 localMetres, Vector2 drawFrame, float units) =>
        new(drawFrame.X + localMetres.X * units, -(drawFrame.Y + localMetres.Y * units));
}
