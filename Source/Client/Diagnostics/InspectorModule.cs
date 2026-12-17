#if CLIENT && SNOW_RD
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Vostok.Contracts;
using Vostok.Core;
using Vostok.Rendering.LightingV2;

namespace Vostok.Diagnostics;

// Raw pre-LOS buffers are for local single-player development only. Retail and
// server builds have no type, command, probe, hotkey, patch or sink reference.
internal sealed class InspectorModule : IModule, IRoundEnd
{
    private static InspectorModule live;
    private InspectorFrame frame;
    private InspectorRenderer hud;
    private readonly LightingInspectorV2 lightFrame = new();
    private LightingInspectorV2Hud lightHud;
    private bool lightV2 = true, explicitV2;
    private GameScreen screen;
    private GameSession session;
    private GraphicsDevice device, observed;
    private Viewport observedViewport;
    private Viewport viewport;
    private bool enabled, insideDraw, mapSeen, completed;
    private bool f8Held = true;
    private int layers = InspectorFrame.All;
    private long serial;
    private InspectPass left = InspectPass.NativeLight, right = InspectPass.ResolvedLight;
    internal const string Usage = "F8 | vostok_inspect [on|off|light [map|scene|power|v2]|snow|truck|camera] (local SP only)";

    public void Attach(Harmony owner)
    {
        if (live != null) throw new InvalidOperationException("inspector already owned");
        if (VostokServices.Console == null) throw new InvalidOperationException("local debug console unavailable");
        var draw = AccessTools.DeclaredMethod(typeof(GameScreen), nameof(GameScreen.Draw),
            new[] { typeof(double), typeof(GraphicsDevice), typeof(SpriteBatch) });
        var map = AccessTools.DeclaredMethod(typeof(GameScreen), nameof(GameScreen.DrawMap),
            new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(double) });
        var gui = AccessTools.DeclaredMethod(typeof(GUI), nameof(GUI.Draw), new[] { typeof(Camera), typeof(SpriteBatch) });
        var end = AccessTools.DeclaredMethod(typeof(SpriteBatch), nameof(SpriteBatch.End), Type.EmptyTypes);
        if (draw?.ReturnType != typeof(void) || draw.IsStatic || map?.ReturnType != typeof(void) || map.IsStatic || gui == null || end == null)
            throw new InvalidOperationException("unsupported native GameScreen/HUD signatures");
        VerifyHud(PatchProcessor.GetOriginalInstructions(draw), map, gui, end);
        // No batch owned by the game is interrupted. The post-HUD draw is after the
        // engine ended its sprite batch. Finalizers clear the lease even on a failed draw.
        ModuleHost.Patch(owner, draw, prefix: Hook(nameof(BeginDraw), Priority.First + 100),
            postfix: Hook(nameof(HudDraw), Priority.Last), finalizer: Hook(nameof(FinishDraw), Priority.Last));
        ModuleHost.Patch(owner, map, prefix: Hook(nameof(BeginMap), Priority.First + 100),
            finalizer: Hook(nameof(FinishMap), Priority.Last));
        ModCommands.Register("vostok_inspect", Usage, Execute);
        live = this;
    }

    private static HarmonyMethod Hook(string name, int priority) => new(typeof(InspectorModule), name) { priority = priority };
    internal static void VerifyHud(IEnumerable<CodeInstruction> code, MethodInfo map, MethodInfo gui, MethodInfo end)
    {
        int i = 0, m = -1, g = -1, e = -1;
        foreach (var instruction in code) {
            if (instruction.Calls(map)) Place(ref m);
            if (instruction.Calls(gui)) Place(ref g);
            if (instruction.Calls(end)) Place(ref e);
            ++i;
        }
        if (m < 0 || g <= m || e <= g) throw new InvalidOperationException("unsupported native DrawMap -> GUI.Draw -> SpriteBatch.End layout");
        void Place(ref int at) { if (at >= 0) throw new InvalidOperationException("ambiguous native HUD boundary"); at = i; }
    }

    private static bool InLocalRound() => GameMain.NetworkMember == null && GameMain.Client == null &&
        GameMain.GameSession is { IsRunning: true } && GameMain.GameScreen != null && ReferenceEquals(Screen.Selected, GameMain.GameScreen);

    private void Execute(string[] args)
    {
        if (!ReferenceEquals(live, this)) return;
        if (!InLocalRound()) { Stop(); ModLog.Message("vostok_inspect: unavailable outside a local single-player round."); return; }
        if (args == null || args.Length == 0) { SetEnabled(!enabled); return; }
        string mode = args[0].ToLowerInvariant();
        if (args.Length != 1 && !(mode == "light" && args.Length == 2)) { ModLog.Message(Usage); return; }
        if (mode == "off") { SetEnabled(false); return; }
        if (mode == "light") {
            (InspectPass a, InspectPass b) pair;
            switch (args.Length == 2 ? args[1].ToLowerInvariant() : "map") {
                case "v2": pair = (InspectPass.NativeLight, InspectPass.PostLosScene); break;
                case "map": pair = (InspectPass.NativeLight, InspectPass.ResolvedLight); break;
                case "scene": pair = (InspectPass.PostLosScene, InspectPass.PostBloomScene); break;
                case "power": pair = (InspectPass.LocalPower, InspectPass.ResolvedLight); break;
                default: ModLog.Message(Usage); return;
            }
            (left, right) = pair;
        }
        int mask = mode switch {
            "on" => InspectorFrame.All, "light" => InspectorFrame.Bit(InspectLayer.Light),
            "snow" => InspectorFrame.Bit(InspectLayer.Snow), "truck" => InspectorFrame.Bit(InspectLayer.Truck),
            "camera" => InspectorFrame.Bit(InspectLayer.Camera), _ => 0
        };
        if (mask == 0) { ModLog.Message(Usage); return; }
        if (mode == "on") { left = InspectPass.NativeLight; right = InspectPass.ResolvedLight; }
        explicitV2 = mode == "light" && args.Length == 2 && string.Equals(args[1], "v2", StringComparison.OrdinalIgnoreCase);
        lightV2 = mode == "on" || explicitV2;
        layers = mask;
        hud?.ResetStatistics();
        SetEnabled(true);
    }

    private void SetEnabled(bool value)
    {
        if (!value) Stop();
        else { enabled = true; frame ??= new InspectorFrame(); }
        ModLog.Message(value ? "Vostok inspector on. " + Usage : "Vostok inspector off.");
    }

    internal static bool KeyEdge(ref bool previous, bool down)
    { bool pressed = down && !previous; previous = down; return pressed; }

    private static void BeginDraw(GameScreen __instance, GraphicsDevice graphics, out InspectorModule __state)
    {
        __state = null;
        var s = live;
        if (s == null || !ReferenceEquals(Thread.CurrentThread, GameMain.MainThread)) return;
        try {
            bool held = PlayerInput.KeyDown(Keys.F8);
            bool pressed = KeyEdge(ref s.f8Held, held);
            if (!InLocalRound() || !ReferenceEquals(__instance, GameMain.GameScreen)) { if (s.enabled) s.Stop(); return; }
            if (pressed && GameMain.Instance.IsActive && !DebugConsole.IsOpen && GUI.KeyboardDispatcher?.Subscriber == null) s.SetEnabled(!s.enabled);
            if (!s.enabled) return;
            s.DropFrame();
            // The raw HUD belongs to the normal backbuffer draw, not a thumbnail,
            // camera-to-texture pass, or some other mod's preserved/discardable RT.
            if (graphics == null || graphics.IsDisposed || graphics.RenderTargetCount != 0 ||
                graphics.Viewport.Width < 1 || graphics.Viewport.Height < 1) return;
            s.ObserveDevice(graphics);
            s.screen = __instance;
            s.session = GameMain.GameSession;
            s.device = graphics;
            s.viewport = graphics.Viewport;
            s.insideDraw = true;
            __state = s;
        } catch (Exception ex) { s.Fail(ex); }
    }

    private static void BeginMap(GameScreen __instance, GraphicsDevice graphics)
    {
        var s = live;
        if (s == null || !s.insideDraw) return;
        // A second or offscreen DrawMap is not uniquely attributable to this HUD.
        if (s.mapSeen || !s.Matches(__instance, graphics) || SceneInspection.Sink != null) { s.DropFrame(); return; }
        s.mapSeen = true;
        s.frame.Begin(graphics, s.layers, ++s.serial);
        if (s.lightV2 && s.frame.Wants(InspectLayer.Light) && LightingInspectionV2.Sink == null) {
            s.lightFrame.Begin(graphics);
            LightingInspectionV2.Sink = s.lightFrame;
        }
        SceneInspection.Sink = s.frame;
    }

    private static Exception FinishMap(GameScreen __instance, Exception __exception, bool __runOriginal)
    {
        var s = live;
        if (s != null && s.insideDraw && s.mapSeen) {
            if (__exception != null || !__runOriginal) s.DropFrame();
            else {
                try {
                    // The native SDR source at completed DrawMap also exists without
                    // optional bloom. The render owner checks that it is unbound.
                    if (s.frame.Wants(InspectLayer.Light)) Rendering.VostokPostProcess.PublishPostLos(__instance);
                    if (s.frame.Wants(InspectLayer.Snow)) Weather.WeatherClient.PublishSnowInspection(__instance.Cam, s.device.Viewport);
                    s.lightFrame.Seal();
                    s.completed = true;
                } catch (Exception ex) { s.Fail(ex); }
                finally { s.Unpublish(); s.frame?.Seal(); }
            }
        }
        return __exception;
    }

    private static void HudDraw(InspectorModule __state, GameScreen __instance, GraphicsDevice graphics, bool __runOriginal)
    {
        var s = __state;
        if (s == null || !__runOriginal || !s.completed || !s.Matches(__instance, graphics) ||
            graphics.RenderTargetCount != 0 || __instance.Cam == null || GUIStyle.SmallFont == null || GUI.DisableHUD) return;
        bool usingV2 = s.lightV2 && (s.explicitV2 || s.lightFrame.Completed);
        try {
            if (usingV2) {
                s.lightHud ??= new LightingInspectorV2Hud(graphics);
                s.lightHud.Draw(s.lightFrame, s.frame.Texture(InspectPass.PostLosScene), s.serial);
                return;
            }
            if (s.hud == null || !s.hud.Uses(graphics)) {
                s.hud?.Dispose();
                s.hud = new InspectorRenderer(graphics);
            }
            s.hud.Draw(s.frame, __instance.Cam, s.left, s.right);
        } catch (Exception ex) {
            // If a draw into the native framebuffer was attempted, do not report
            // an intact frame or retry after a GPU fault. Keep the original error.
            bool abort = usingV2 ? s.lightHud?.Submitted == true : s.hud?.Submitted == true;
            s.Fail(ex);
            if (abort) throw;
        }
    }

    private bool Matches(GameScreen game, GraphicsDevice graphics) => insideDraw && ReferenceEquals(live, this) &&
        InLocalRound() && ReferenceEquals(screen, game) && ReferenceEquals(session, GameMain.GameSession) &&
        ReferenceEquals(device, graphics) && !graphics.IsDisposed && viewport.Equals(graphics.Viewport);

    private static Exception FinishDraw(InspectorModule __state, Exception __exception)
    { __state?.DropFrame(); return __exception; }

    private void Unpublish() {
        if (ReferenceEquals(SceneInspection.Sink, frame)) SceneInspection.Sink = null;
        if (ReferenceEquals(LightingInspectionV2.Sink, lightFrame)) LightingInspectionV2.Sink = null;
    }
    private void DropFrame()
    {
        Unpublish();
        frame?.Clear();
        lightFrame.Clear();
        screen = null; session = null; device = null;
        insideDraw = mapSeen = completed = false;
    }
    private void ObserveDevice(GraphicsDevice graphics)
    {
        if (!ReferenceEquals(graphics, observed)) {
            RetireDevice();
            observed = graphics;
            graphics.DeviceLost += DeviceInvalidated;
            graphics.DeviceResetting += DeviceInvalidated;
            graphics.Disposing += DeviceInvalidated;
        }
        if (!observedViewport.Equals(graphics.Viewport)) hud?.ResetStatistics();
        observedViewport = graphics.Viewport;
    }
    private void DeviceInvalidated(object sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, observed)) return;
        DropFrame();
        RetireDevice();
    }
    private void RetireDevice()
    {
        var old = observed;
        observed = null;
        if (old != null) {
            old.Disposing -= DeviceInvalidated;
            old.DeviceResetting -= DeviceInvalidated;
            old.DeviceLost -= DeviceInvalidated;
        }
        var oldLighting = lightHud;
        lightHud = null;
        if (oldLighting != null) Assets.AssetLifecycle.RunUi(oldLighting.Dispose);
        var retired = hud;
        hud = null;
        if (retired != null) Assets.AssetLifecycle.RunUi(retired.Dispose);
    }

    private void Fail(Exception ex)
    {
        Stop();
        ModLog.Once("Vostok inspector disabled: " + ex.GetType().Name + ": " + ex.Message);
    }
    private void Stop()
    {
        enabled = false;
        DropFrame();
        frame = null;
        RetireDevice();
    }

    public void RoundStart() { Stop(); f8Held = true; }
    public void RoundEnd() { Stop(); f8Held = true; }
    public void Release() { if (ReferenceEquals(live, this)) live = null; Stop(); }
}
#endif
