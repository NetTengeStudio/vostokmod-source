using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Barotrauma;
using EventInput;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Vostok.Menu;
using Tab = Barotrauma.MainMenuScreen.Tab;

internal sealed class MenuMotionIntegration : Game
{
    private readonly GraphicsDeviceManager manager;
    private readonly string fontPath, output;
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
    private readonly List<string> failures = new();
    private readonly Action<MainMenuScreen> list = typeof(MainMenuView).GetMethod("BeforeList", All)
        .CreateDelegate<Action<MainMenuScreen>>();
    private readonly MainMenuScreen menu = Empty<MainMenuScreen>();
    private readonly GUIComponent[] targets = new GUIComponent[MenuMotion.Count];
    private readonly string[] text = { "Подключиться", "Настройки", "Моды", "Выйти" };
    private readonly Rectangle screen = new(0, 0, 1280, 720);
    private GUICustomComponent panel;
    private MainMenuView view;
    private GUIButton settings;
    private SpriteBatch batch;
    private RenderTarget2D surface;
    private object platform;
    private int checks, clicks, quads;
    private double textCenter;
    private float textY, railLeft, railRight;
    private Color tint;
    private Texture2D observedMask;
    private readonly Color[] pixels = new Color[1280 * 720];
    private readonly FieldInfo display = Field<MainMenuView>("display");

    private static int Main(string[] args)
    {
        if (args.Length < 2) throw new ArgumentException("expected font path and output directory");
        NativeLibrary.SetDllImportResolver(typeof(SharpFont.Library).Assembly,
            (name, _, _) => name == "freetype6" ? NativeLibrary.Load("libfreetype.so.6") : IntPtr.Zero);
        using var test = new MenuMotionIntegration(args);
        test.RunOneFrame();
        CrossThread.ProcessTasks();
        GC.Collect();
        Task cleanup = Task.Run(GC.WaitForPendingFinalizers);
        while (!cleanup.Wait(10)) CrossThread.ProcessTasks();
        if (test.checks == 0) throw new InvalidOperationException("no render");
        Console.WriteLine($"checks {test.checks} failed {test.failures.Count}");
        foreach (var message in test.failures.Distinct().Take(12)) Console.WriteLine("fail " + message);
        return test.failures.Count == 0 ? 0 : 1;
    }

    private MenuMotionIntegration(string[] args)
    {
        fontPath = Path.GetFullPath(args[0]);
        output = Directory.CreateDirectory(args[1]).FullName;
        manager = new GraphicsDeviceManager(this)
        {
            PreferredBackBufferWidth = screen.Width, PreferredBackBufferHeight = screen.Height,
            SynchronizeWithVerticalRetrace = false
        };
        IsFixedTimeStep = false;
    }

    private static T Empty<T>() where T : class
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(obj);
        return obj;
    }

    private static FieldInfo Field<T>(string name) =>
        typeof(T).GetField(name, All) ?? throw new MissingFieldException(name);

    private void Check(bool value, string message)
    {
        checks++;
        if (!value) failures.Add(message);
    }

    protected override void LoadContent()
    {
        var shell = Empty<GameMain>();
        Field<Game>("_graphicsDeviceService").SetValue(shell, manager);
        platform = Field<Game>("Platform").GetValue(this);
        Field<Game>("Platform").SetValue(shell, platform);
        FocusWindow(true);
        GameMain.Instance = shell;
        GameMain.MainThread = Thread.CurrentThread;
        GameMain.GraphicsDeviceManager = manager;
        GameMain.GraphicsWidth = screen.Width;
        GameMain.GraphicsHeight = screen.Height;
        shell.HasLoaded = true;
        GameMain.MainMenuScreen = menu;
        Screen.Selected = menu;
        PlayerInput.allowInput = true;
        GUI.KeyboardDispatcher = Empty<KeyboardDispatcher>();
        TextureLoader.Init(GraphicsDevice);
        using var scissor = new RasterizerState { ScissorTestEnable = true };
        GameMain.ScissorTestEnable = scissor;
        GUI.Init();
        Console.WriteLine($"barotrauma {typeof(GameMain).Assembly.GetName().Version} linux offscreen");
        using var font = new ScalableFont(fontPath, 160, GraphicsDevice, dynamicLoading: true,
            speciallyHandledCharCategory: TextManager.SpeciallyHandledCharCategory.Cyrillic);
        foreach (var selector in new[] { GUIStyle.Font, GUIStyle.LargeFont, GUIStyle.SmallFont })
        {
            var prefab = Empty<GUIFontPrefab>();
            prefab.font = font;
            prefab.Language = GameSettings.CurrentConfig.Language;
            selector.Prefabs.Add(prefab, false);
        }
        var root = new GUIFrame(new RectTransform(screen.Size, isFixedSize: true), null) { CanBeFocused = false };
        Field<Screen>("Frame").SetValue(menu, root);
        var buttons = new GUIFrame(new RectTransform(Vector2.One, root.RectTransform), null);
        Field<MainMenuScreen>("buttonsParent").SetValue(menu, buttons);
        GUIButton Button(Tab tab)
        {
            var b = Empty<GUIButton>();
            b.RectTransform = new RectTransform(new Point(120, 35), buttons.RectTransform);
            b.RectTransform.GUIComponent = b;
            b.enabled = true;
            b.UserData = tab;
            return b;
        }
        settings = Button(Tab.Settings);
        settings.OnClicked = (button, data) => { clicks++; return true; };
        Field<MainMenuScreen>("joinServerButton").SetValue(menu, Button(Tab.JoinServer));
        Field<MainMenuScreen>("modsButton").SetValue(menu, Button(Tab.Mods));
        var overlay = new GUIFrame(new RectTransform(Vector2.One, root.RectTransform), null) { Visible = false };
        _ = new GUICustomComponent(new RectTransform(Vector2.One, overlay.RectTransform));
        Field<MainMenuScreen>("menuTabs").SetValue(menu, new Dictionary<Tab, GUIFrame> { [Tab.HostServer] = overlay });
        menu.selectedTab = Tab.Empty;
        view = (MainMenuView)Activator.CreateInstance(typeof(MainMenuView), All, null, new object[] { menu }, null);
        Field<MainMenuView>("current").SetValue(null, view);
        Field<MainMenuView>("language").SetValue(view, GameSettings.CurrentConfig.Language);
        using var logo = new Texture2D(GraphicsDevice, 1, 1);
        using var icon = new Texture2D(GraphicsDevice, 4, 3);
        logo.SetData(new[] { Color.Transparent });
        icon.SetData(Enumerable.Repeat(Color.White, 12).ToArray());
        Field<MainMenuView>("logo").SetValue(view, logo);
        Field<MainMenuView>("icon").SetValue(view, icon);
        var labels = (MenuLabel[])Field<MainMenuView>("labels").GetValue(view);
        for (int i = 0; i < labels.Length; i++)
        {
            labels[i] = new MenuLabel(font, text[i]);
            Check(labels[i].Ready, "font atlas");
            labels[i].BakeBloom(new() { [font.textures[^1]] = font.currentDynamicPixelBuffer });
        }
        typeof(MainMenuView).GetMethod("Mount", All).Invoke(view, null);
        panel = (GUICustomComponent)Field<MainMenuView>("panel").GetValue(view);
        for (int i = 0; i < targets.Length; i++) targets[i] = panel.GetChild(i);
        Check(root.GetChild(1) == panel, "native tabs must paint after the animated panel");
        using var sb = new SpriteBatch(GraphicsDevice);
        using var target = new RenderTarget2D(GraphicsDevice, screen.Width, screen.Height);
        batch = sb;
        surface = target;
        RunChecks(font);
        var masks = labels.Select(label => (Texture2D)Field<MenuLabel>("glow").GetValue(label)).ToArray();
        MainMenuView.Release();
        Check(masks.All(mask => mask.IsDisposed), "glyph mask leaked");
        Check(buttons.Visible, "native controls not restored");
    }

    private void FocusWindow(bool active) =>
        Field<Game>("Platform").FieldType.GetField("_isActive", All).SetValue(platform, active);

    private void Tick(int x = 0, int y = 0, bool held = false, bool occupied = false)
    {
        PlayerInput.oldMouseState = PlayerInput.mouseState;
        PlayerInput.mouseState = new MouseState(x, y, 0, held ? ButtonState.Pressed : ButtonState.Released,
            ButtonState.Released, ButtonState.Released, ButtonState.Released, ButtonState.Released);
        menu.selectedTab = occupied ? Tab.HostServer : Tab.Empty;
        menu.menuTabs[Tab.HostServer].Visible = occupied;
        GUI.ClearUpdateList();
        list(menu);
        menu.AddToGUIUpdateList();
        GUI.RefreshUpdateList();
        GUI.UpdateMouseOn();
        panel.UpdateAuto((float)Timing.Step);
    }

    private long Render(double remainder = 0, Rectangle? clipping = null)
    {
        Timing.Accumulator = remainder;
        GraphicsDevice.SetRenderTarget(surface);
        GraphicsDevice.Clear(Color.Transparent);
        GraphicsDevice.ScissorRectangle = clipping ?? screen;
        batch.Begin(SpriteSortMode.Deferred, null, GUI.SamplerState, null, GameMain.ScissorTestEnable);
        long from = GC.GetAllocatedBytesForCurrentThread();
        panel.DrawAuto(batch);
        for (int i = 0; i < targets.Length; i++) _ = targets[i].MouseRect.Width;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - from;
        MeasureGeometry();
        batch.End();
        GraphicsDevice.SetRenderTarget(null);
        return bytes;
    }

    private void MeasureGeometry()
    {
        float left = float.MaxValue, right = float.MinValue, top = float.MaxValue, bottom = float.MinValue;
        railLeft = float.MaxValue;
        railRight = float.MinValue;
        quads = batch._batcher._batchItemCount;
        tint = default;
        for (int i = 0; i < quads; i++)
        {
            var item = batch._batcher._batchItemList[i];
            var v = item.vertexTL;
            if (item.Texture == observedMask) tint = v.Color;
            float y = (v.Position.Y - panel.Rect.Y) / panel.Rect.Height;
            if (y is < .39f or >= .46f) continue;
            if (item.Texture == GUI.WhiteTexture)
            {
                railLeft = MathF.Min(railLeft, v.Position.X);
                railRight = MathF.Max(railRight, item.vertexBR.Position.X);
                continue;
            }
            if (v.Color.R == 0) continue;
            left = MathF.Min(left, v.Position.X);
            right = MathF.Max(right, item.vertexBR.Position.X);
            top = MathF.Min(top, v.Position.Y);
            bottom = MathF.Max(bottom, item.vertexBR.Position.Y);
        }
        textCenter = left <= right ? (left + right) * .5 : double.NaN;
        textY = (top + bottom) * .5f;
    }

    private static double Entry(double time)
    {
        if (time <= 0) return 0;
        double t = 21.5 * time;
        return 1 - Math.Exp(-t) * (1 + t + .5 * t * t - .175 * t * t * t);
    }

    private static double FirstX(int ticks, double offset)
    {
        double t = ticks * Timing.Step + offset;
        double p = Entry(t) - Entry(t - 13 * Timing.Step) + Entry(t - 16 * Timing.Step)
            - Entry(t - 23 * Timing.Step) + Entry(t - 26 * Timing.Step)
            - Entry(t - 53 * Timing.Step) + Entry(t - 67 * Timing.Step);
        return 640 - .105 * 720 * (1 - p);
    }

    private void CompareTicks()
    {
        var path = new double[121];
        double max = 0;
        foreach (int hz in new[] { 60, 30, 144, 240 })
        {
            MainMenuView.DeselectPostfix(menu);
            int steps = 0;
            for (int n = 1; n <= 2 * hz; n++)
            {
                while ((steps + 1) * hz <= n * 60)
                {
                    steps++;
                    Tick(occupied: steps is >= 92 and < 98 or >= 101 and < 105);
                }
                Render(Math.Max(0, n / (double)hz - steps * Timing.Step));
                if (n * 60 % hz != 0) continue;
                if (hz == 60) path[steps] = textCenter;
                else max = Math.Max(max, Math.Abs(path[steps] - textCenter));
            }
        }
        Console.WriteLine($"shared ticks 30/60/144/240 max difference {max:F6} px");
        Check(max < .001, "rate-dependent reversal");
    }

    private void Trace(int fps)
    {
        MainMenuView.DeselectPostfix(menu);
        using var report = new StreamWriter(Path.Combine(output, $"trace-{fps}.csv"));
        report.WriteLine("frame,step,offset,center_x,target_x,error_x,hit_left,hit_right,quads");
        double clock = 0, error = 0;
        int ticks = 0, visible = 0, maxQuads = 0;
        long bytes = 0;
        for (int n = 1; n <= 2 * fps; n++)
        {
            clock += n == fps ? .118 : n == fps + 3 ? .45 : 1d / fps;
            if (clock > Timing.AccumulatorMax) clock = Timing.Step;
            while (clock + 1e-12 >= Timing.Step)
            {
                Tick(occupied: ticks is >= 12 and < 15 or >= 22 and < 25 or >= 52 and < 66);
                clock = Math.Max(0, clock - Timing.Step);
                ticks++;
            }
            if (menu.selectedTab == Tab.Empty) Timing.Alpha = clock / Timing.Step;
            bytes += Render(clock);
            maxQuads = Math.Max(maxQuads, quads);
            var row = targets[0].MouseRect;
            var pose = ((MenuMotion)display.GetValue(view)).Pose(0);
            if (!pose.Visible) { Check(row.IsEmpty, "hidden row"); continue; }
            double expected = FirstX(ticks, clock);
            double diff = textCenter - expected;
            report.WriteLine(FormattableString.Invariant($"{n},{ticks},{clock:R},{textCenter:F6},{expected:F6},{diff:F6},{row.Left},{row.Right},{quads}"));
            error = Math.Max(error, Math.Abs(diff));
            visible++;
            if (menu.selectedTab != Tab.Empty) Check(row.IsEmpty, "input over tab");
            else
            {
                Check(Math.Abs((row.Left + row.Right) * .5 - textCenter) <= .501, "hit x");
                Check(Math.Abs((row.Top + row.Bottom) * .5 - textY) <= .501, "hit y");
                Check(Math.Abs(row.Right - railRight) <= .501 && row.Left - railLeft <= .501 &&
                    railLeft - row.Left <= screen.Height * .062f * .245f + .501f, "rail hit");
            }
            if (fps == 144 && n is 9 or 18 or 27 or 34 or 36 or 46) Save($"step-{n}");
        }
        Console.WriteLine($"fps {fps} visible {visible} max error {error:F5} px quads {maxQuads} draw {bytes} b");
        Check(visible > fps && error < .001, "fractional glyph center");
        Check(bytes == 0, "draw allocation");
    }

    private void Save(string name)
    {
        using var file = File.Create(Path.Combine(output, name + ".png"));
        surface.SaveAsPng(file, surface.Width, surface.Height);
    }

    private void CheckPixels(Rectangle clip)
    {
        surface.GetData(pixels);
        int covered = 0, outside = 0;
        for (int n = 0; n < pixels.Length; n++)
        {
            if (pixels[n].A == 0) continue;
            int x = n % screen.Width, y = n / screen.Width;
            if (!clip.Contains(x, y)) outside++;
            bool hit = false;
            for (int i = 0; i < targets.Length; i++)
                if (targets[i].MouseRect.Contains(x, y)) hit = true;
            if (!hit) outside++;
            covered++;
        }
        Check(covered > 0 && outside == 0, "visible pixels outside hit or clip");
        foreach (var target in targets)
        {
            var rect = target.MouseRect;
            if (rect.IsEmpty) continue;
            int line = rect.Center.Y * screen.Width;
            Check(pixels[line + rect.Left].A > 0 && pixels[line + rect.Right - 1].A > 0, "dead horizontal margin");
        }
    }

    private void CheckBloom(ScalableFont font)
    {
        var flag = Field<MainMenuView>("bloom");
        var plain = new Color[pixels.Length];
        surface.GetData(plain);
        flag.SetValue(view, true);
        Check(Render() == 0, "idle bloom allocation");
        surface.GetData(pixels);
        Check(plain.AsSpan().SequenceEqual(pixels), "idle bloom");
        var point = targets[1].MouseRect.Center;
        for (int i = 0; i < 90; i++) Tick(point.X, point.Y);
        flag.SetValue(view, false);
        Render();
        int baseline = quads;
        var hit = targets[1].MouseRect;
        surface.GetData(plain);
        flag.SetValue(view, true);
        Check(Render() == 0 && quads == baseline + 1, "glyph bloom budget");
        Check(targets[1].MouseRect == hit, "glyph bloom hitbox");
        surface.GetData(pixels);
        int changed = 0, outside = 0, core = 0, lost = 0, peak = 0;
        var frame = hit;
        frame.Inflate(2, hit.Height / 4);
        for (int i = 0; i < pixels.Length; i++)
        {
            int x = i % screen.Width, y = i / screen.Width;
            if (plain[i] == Color.White && hit.Contains(x, y))
            {
                core++;
                if (pixels[i] != Color.White) lost++;
            }
            if (plain[i] == pixels[i]) continue;
            if (!frame.Contains(x, y)) outside++;
            peak = Math.Max(peak, Math.Abs(plain[i].R - pixels[i].R));
            changed++;
        }
        Check(core > 100 && lost == 0 && outside == 0 && changed > 500, "glyph bloom footprint");
        Check(peak > 5 && peak <= MenuMotionEffects.BloomLimit, "glyph bloom strength");
        var rail = new Color(41, 41, 41);
        Check(pixels[point.Y * screen.Width + hit.Left] == rail &&
            pixels[point.Y * screen.Width + hit.Right - 1] == rail, "original hover plate");
        for (int i = 0; i < 30; i++) Tick(point.X, point.Y);
        Render();
        surface.GetData(plain);
        Check(plain.AsSpan().SequenceEqual(pixels), "pulsing bloom");
        var labels = (MenuLabel[])Field<MainMenuView>("labels").GetValue(view);
        var original = labels[1];
        using var gap = new MenuLabel(font, "О        И");
        gap.BakeBloom(new());
        labels[1] = gap;
        Render();
        surface.GetData(pixels);
        Check(pixels[point.Y * screen.Width + point.X] == rail, "bloom crossed space");
        labels[1] = original;
        for (int i = 0; i < labels.Length; i++)
        {
            var mask = (Texture2D)Field<MenuLabel>("glow").GetValue(labels[i]);
            observedMask = mask;
            var data = new Color[mask.Width * mask.Height];
            mask.GetData(data);
            Check(data.All(p => p.R == 255 && p.G == 255 && p.B == 255), "non-neutral glyph mask");
            var p = targets[i].MouseRect.Center;
            for (int n = 0; n < 90; n++) Tick(p.X, p.Y);
            Render();
            surface.GetData(pixels);
            Rectangle row = targets[i].MouseRect;
            Color edge = i == 3 ? new Color(112, 52, 50) : rail;
            Check(pixels[p.Y * screen.Width + row.Left] == edge &&
                pixels[p.Y * screen.Width + row.Right - 1] == edge, "hover plate");
            Check(tint == (i == 3 ? new Color(243, 109, 109, MenuMotionEffects.BloomLimit)
                : new Color(255, 255, 255, MenuMotionEffects.BloomLimit)), "glow does not match ink");
        }
        Field<MainMenuView>("reduced").SetValue(view, true);
        Tick(point.X, point.Y);
        Render();
        surface.GetData(plain);
        flag.SetValue(view, false);
        Render();
        surface.GetData(pixels);
        Check(plain.AsSpan().SequenceEqual(pixels), "reduced bloom");
        var reduced = targets[1].MouseRect;
        Check(pixels[point.Y * screen.Width + reduced.Left] == rail, "reduced plate");
        Field<MainMenuView>("reduced").SetValue(view, false);
        flag.SetValue(view, true);
        for (int n = 0; n < 90; n++) Tick();
        Render();
        Console.WriteLine($"bloom {changed} changed, peak {peak}, core {core}, lost {lost}, outside {outside}");
    }

    private void InputChecks()
    {
        Point p = targets[1].MouseRect.Center;
        Tick(p.X, p.Y);
        Check(GUI.MouseOn == targets[1], "native hover");
        Tick(p.X, p.Y, true); Tick(p.X, p.Y);
        Check(clicks == 1, "primary mouse activation");
        Tick(p.X, p.Y, true);
        Tick(p.X, p.Y + 50);
        Check(clicks == 1, "drag release");
        Tick(); Tick(held: true); Tick(p.X, p.Y);
        Check(clicks == 1, "outside press");
        Tick(p.X, p.Y, true);
        FocusWindow(false); Tick(p.X, p.Y, true);
        Check(targets[1].MouseRect.IsEmpty && GUI.MouseOn != targets[1], "inactive window");
        FocusWindow(true); Tick(p.X, p.Y);
        Check(clicks == 1, "focus release");
        GUIMessageBox.MessageBoxes.Add(Empty<GUIMessageBox>());
        Tick(p.X, p.Y, true);
        Check(targets[1].MouseRect.IsEmpty, "modal hit");
        GUIMessageBox.MessageBoxes.Clear(); Tick(p.X, p.Y);
        Check(clicks == 1, "modal release");
        settings.enabled = false;
        Tick(p.X, p.Y); Render();
        Check(targets[1].MouseRect.IsEmpty, "disabled button");
        settings.enabled = true;
        GUI.PauseMenuOpen = true;
        Tick(p.X, p.Y);
        Check(targets[1].MouseRect.IsEmpty, "pause menu");
        GUI.PauseMenuOpen = false;
        Tick(occupied: true);
        var subscriber = Empty<GUITextBox>();
        GUI.KeyboardDispatcher._subscriber = subscriber;
        Check(!MainMenuView.HandleEscape() && GUI.KeyboardDispatcher.Subscriber == subscriber, "keyboard focus");
        GUI.KeyboardDispatcher._subscriber = null;
        Tick(); Render();
    }

    private void RunChecks(ScalableFont font)
    {
        foreach (int fps in new[] { 30, 60, 144 }) Trace(fps);
        CompareTicks();
        MainMenuView.DeselectPostfix(menu);
        Tick(); Render(Timing.Step * .99999);
        double x = textCenter;
        Tick(occupied: true); Render();
        double reversal = Math.Abs(textCenter - x);
        Check(reversal < .001, "retroactive reversal");
        x = textCenter;
        Render(.005);
        double paused = Math.Abs(textCenter - x);
        Check(paused > .05, "paused frame");
        Console.WriteLine($"reverse {reversal:F5} px paused {paused:F5} px");
        for (int i = 0; i < 80; i++) Tick();
        Render(); Save("rest");
        CheckPixels(screen);
        Rectangle visible = new(640, 0, 640, 720);
        Render(0, visible);
        CheckPixels(visible);
        Check(targets[1].MouseRect.Left == 640 && targets[4].MouseRect.IsEmpty, "partial clip");
        Render(0, Rectangle.Empty);
        Check(targets.All(t => t.MouseRect.IsEmpty), "empty clip");
        Render();
        CheckBloom(font);
        InputChecks();
        foreach (var (w, h, dpi) in new[] { (1063, 597, .75f), (945, 630, 1.25f), (520, 690, 2f) })
        {
            Point p = targets[1].MouseRect.Center;
            Tick(p.X, p.Y, true);
            GameSettings.currentConfig.Graphics.HUDScale = dpi;
            menu.Frame.RectTransform.Resize(new Point(w, h));
            menu.Frame.RectTransform.ScreenSpaceOffset = new Point(11, 9);
            Check(targets.All(t => t.MouseRect.IsEmpty), "stale resize hit");
            Render();
            Point next = targets[1].MouseRect.Center;
            Tick(next.X, next.Y);
            Check(clicks == 1, "resize release");
            Check(!targets[1].MouseRect.IsEmpty && Math.Abs(next.X - textCenter) <= 1, "resized row");
            for (int i = 0; i < 60; i++) Tick();
            Render(); CheckPixels(screen);
        }
        var edge = targets[1].MouseRect;
        Tick(edge.Left, edge.Center.Y); Tick(edge.Left, edge.Center.Y, true);
        for (int i = 0; i < 12; i++) { Tick(edge.Left, edge.Center.Y, true); Render(); }
        Tick(edge.Left, edge.Center.Y);
        Check(clicks == 2, "edge release");
        Field<MainMenuView>("reduced").SetValue(view, true);
        Tick(); Render(); var rest = targets[1].MouseRect;
        Tick(rest.Center.X, rest.Center.Y, true); Render();
        Check(targets[1].MouseRect == rest, "reduced motion shift");
        Tick(occupied: true); Render();
        Check(quads == 0 && targets.All(t => t.MouseRect.IsEmpty), "reduced motion exit");
        MainMenuView.DeselectPostfix(menu);
        Check(targets.All(t => t.MouseRect.IsEmpty), "deselection");
    }
}
