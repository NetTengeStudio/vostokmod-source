using System;
using System.Collections.Generic;
using System.Threading;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Assets;
using Vostok.Core;
using Tab = Barotrauma.MainMenuScreen.Tab;

namespace Vostok.Menu;

internal sealed class MainMenuView
{
    private const string LogoPath = "Content/UI/logo.png";
    private const string IconPath = "Content/UI/discord.png";
    private const string FontPath = "Content/Font/Exo2-Bold.ttf";
    private static readonly string CommunityUrl = Uri.UriSchemeHttps + Uri.SchemeDelimiter + "discord.gg/UWzn79J4UT";
    private static readonly string[] Tags = { "JoinServerButton", "SettingsButton", "settingstab.mods", "QuitButton" };
    private static readonly MenuCanvas canvas = new();
    private static MainMenuView current;
    private static volatile bool pending;

    private readonly MainMenuScreen menu;
    private readonly MenuShelf shelf = new();
    private readonly GUIButton[] sources;
    private readonly MenuLabel[] labels = new MenuLabel[MenuMotion.Actions];
    private readonly HitTarget[] targets = new HitTarget[MenuMotion.Count];
    private GUICustomComponent panel;
    private Texture2D logo, icon;
    private ScalableFont font;
    private LanguageIdentifier language;
    private MenuMotion motion, display;
    private double sampleOffset;
    private Rectangle presentedFrame;
    private int armed = -1;
    private bool reduced, bloom;
    private int prefsRevision;

    private sealed class HitTarget : GUICustomComponent
    {
        internal readonly MainMenuView Owner;
        internal readonly int Index;
        internal Rectangle Presented;

        internal HitTarget(MainMenuView owner, int index) : base(new RectTransform(Vector2.Zero, owner.panel.RectTransform))
        {
            Owner = owner;
            Index = index;
            CanBeFocused = AutoUpdate = AutoDraw = false;
            AlwaysOverrideCursor = true;
            HoverCursor = CursorState.Hand;
        }

        public override Rectangle MouseRect =>
            CanBeFocused && current == Owner && Owner.HasPresentedFrame ? Presented : Rectangle.Empty;
    }

    private bool HasPresentedFrame => presentedFrame.Width > 0 && menu.Frame.Visible &&
        panel.Visible && presentedFrame == panel.Rect;

    private MainMenuView(MainMenuScreen open)
    {
        menu = open;
        var settings = FindButton(open.buttonsParent, Tab.Settings);
        if (settings == null || open.joinServerButton == null || open.modsButton == null)
            throw new InvalidOperationException("Missing native menu controls");
        sources = new[] { open.joinServerButton, settings, open.modsButton };
    }

    internal static void Attach(Harmony harmony)
    {
        static HarmonyMethod Patch(string name) => new(AccessTools.Method(typeof(MainMenuView), name));
        harmony.Patch(AccessTools.Method(typeof(MainMenuScreen), nameof(MainMenuScreen.Select)),
            postfix: Patch(nameof(SelectPostfix)));
        harmony.Patch(AccessTools.Method(typeof(MainMenuScreen), nameof(MainMenuScreen.Deselect)),
            postfix: Patch(nameof(DeselectPostfix)));
        harmony.Patch(AccessTools.Method(typeof(MainMenuScreen), nameof(MainMenuScreen.AddToGUIUpdateList)),
            prefix: Patch(nameof(BeforeList)));
        harmony.Patch(AccessTools.Method(typeof(MainMenuScreen), nameof(MainMenuScreen.DrawBackground)),
            prefix: Patch(nameof(BackgroundPrefix)));
        pending = Screen.Selected is MainMenuScreen;
    }

    internal static void Release()
    {
        pending = false;
        MainMenuView view = current;
        current = null;
        if (view == null) return;
        if (GUI.MouseOn is HitTarget target && target.Owner == view) GUI.ForceMouseOn(null);
        if (view.panel != null)
        {
            view.panel.Visible = false;
            view.panel.RemoveFromGUIUpdateList();
            view.panel.Parent?.RemoveChild(view.panel);
        }
        foreach (var label in view.labels) label?.Dispose();
        view.shelf.Restore();
        People.ProfileLibraryWindow.Close();
    }

    internal static void DeselectPostfix(MainMenuScreen __instance)
    {
        if (current?.menu != __instance) return;
        current.motion = current.display = default;
        current.sampleOffset = 0;
        current.presentedFrame = Rectangle.Empty;
        current.Focus(false);
        People.ProfileLibraryWindow.Close();
    }

    internal static void SelectPostfix(MainMenuScreen __instance)
    {
        pending = true;
        if (Thread.CurrentThread == GameMain.MainThread) Present(__instance);
    }

    private static void Present(MainMenuScreen open)
    {
        Prefs.Reload();
        Bind(open, false);
    }

    internal static bool Refresh(MainMenuScreen open) => Bind(open, true);

    private static bool Bind(MainMenuScreen open, bool refresh)
    {
        pending = false;
        try
        {
            if (current != null && current.menu != open) Release();
            if (!Ready(open.backgroundSprite) || refresh && !MatchesStyle(open.backgroundSprite)) open.OnContentPackagesChanged();
            if (!Ready(open.backgroundSprite)) throw new InvalidOperationException("MainMenuBackground");
            current ??= new MainMenuView(open);
            current.LoadArt();
            if (current.panel == null) current.Mount();
            return true;
        }
        catch (Exception error)
        {
            Release();
            ModLog.Warning("Vostok menu unavailable, restored native controls: " + error.Message);
            return false;
        }
    }

    private static bool MatchesStyle(Sprite art)
    {
        var style = GUIStyle.GetComponentStyle("MainMenuBackground");
        if (style == null || !style.Sprites.TryGetValue(GUIComponent.ComponentState.None, out var sprites)) return false;
        foreach (var sprite in sprites) if (ReferenceEquals(sprite.Sprite, art)) return true;
        return false;
    }

    private static bool Ready(Sprite art)
    {
        Texture2D texture = art?.Texture;
        if (!TextureStore.Valid(texture)) return false;
        Rectangle source = art.SourceRect;
        return source.Width > 0 && source.Height > 0 && source.X >= 0 && source.Y >= 0
            && source.Right <= texture.Width && source.Bottom <= texture.Height;
    }

    private void LoadArt()
    {
        logo = TextureStore.Optional(LogoPath) ?? throw new InvalidOperationException(LogoPath);
        icon = TextureStore.Optional(IconPath) ?? throw new InvalidOperationException(IconPath);
        var face = FontStore.Optional(FontPath, FontStore.Atlas) ?? throw new InvalidOperationException(FontPath);
        Dictionary<Texture2D, uint[]> pages = null;
        for (int i = 0; i < labels.Length; i++)
        {
            string text = TextManager.Get(Tags[i]).Value;
            if (face == font && labels[i]?.Text == text && labels[i].Ready) continue;
            var source = face;
            var label = new MenuLabel(source, text);
            if (!label.Ready && GUIStyle.LargeFont.GetFontForStr(text) is { } fallback)
            {
                source = fallback;
                label = new MenuLabel(source, text);
            }
            if (!label.Ready) throw new InvalidOperationException(Tags[i]);
            labels[i]?.Dispose();
            labels[i] = label;
            try
            {
                pages ??= new();
                if (source.currentDynamicPixelBuffer is { } data && source.textures.Count > 0)
                    pages[source.textures[^1]] = data;
                label.BakeBloom(pages);
            }
            catch (Exception error) { ModLog.Warning("menu bloom unavailable: " + error.Message); }
        }
        font = face;
        language = GameSettings.CurrentConfig.Language;
        ReadPrefs();
    }

    private void ReadPrefs()
    {
        prefsRevision = Prefs.Revision;
        reduced = Prefs.Flag("motion.reduced", false);
        bloom = Prefs.Flag(MenuRuntime.BloomKey, true);
    }

    private void Mount()
    {
        shelf.Mount(menu);
        panel = new GUICustomComponent(new RectTransform(Vector2.One, menu.Frame.RectTransform), Draw, Advance)
        {
            CanBeFocused = false
        };
        for (int i = 0; i < menu.Frame.CountChildren; i++)
        {
            if (menu.Frame.GetChild(i) is not GUIFrame tab || menu.menuTabs?.ContainsValue(tab) != true) continue;
            panel.RectTransform.RepositionChildInHierarchy(i);
            break;
        }
        for (int i = 0; i < targets.Length; i++) targets[i] = new HitTarget(this, i);
    }

    private static void BeforeList(MainMenuScreen __instance)
    {
        if (Screen.Selected != __instance) return;
        if (pending) Present(__instance);
        if (current?.menu != __instance) return;
        if (current.language != GameSettings.CurrentConfig.Language || !TextureStore.Valid(current.logo) || !TextureStore.Valid(current.icon))
        {
            if (!Bind(__instance, false)) return;
        }
        if (__instance.selectedTab == Tab.Settings && SettingsMenu.Instance == null &&
            __instance.menuTabs[Tab.Settings] is { Visible: true, CountChildren: 0 })
            __instance.SelectTab(Tab.Empty);
        current.shelf.BeforeList(__instance.Frame);
        current.Focus(!current.Occupied && InputAvailable());
    }

    private bool Occupied => GUI.SettingsMenuOpen || People.ProfileLibraryWindow.IsOpen ||
        menu.menuTabs.TryGetValue(menu.selectedTab, out var frame) && frame.Visible && frame.CountChildren > 0;

    private static bool InputAvailable()
    {
        if (!GameMain.WindowActive || DebugConsole.IsOpen || GUI.PauseMenuOpen || SocialOverlay.Instance is { IsOpen: true }) return false;
        var boxes = GUIMessageBox.MessageBoxes;
        for (int i = 0; i < boxes.Count; i++)
            if (boxes[i] is GUIMessageBox { Closed: false, MessageBoxType: GUIMessageBox.Type.Default or GUIMessageBox.Type.Warning }) return false;
        return true;
    }

    internal static bool HandleEscape()
    {
        var view = current;
        if (view == null || Screen.Selected != view.menu || !view.Occupied || !InputAvailable() ||
            GUI.KeyboardDispatcher.Subscriber != null || GUIMessageBox.VisibleBox != null || People.ProfileLibraryWindow.IsOpen) return false;
        if (view.menu.selectedTab == Tab.Settings && SettingsMenu.Instance is { } settings)
        {
            if (settings.CurrentTab == SettingsMenu.Tab.Controls)
                foreach (var binding in settings.inputButtonValueNameGetters)
                    if (binding.Key.Selected) return false;
            GameMain.SoundManager?.ApplySettings();
        }
        return view.menu.ReturnToMainMenu(null, null);
    }

    private bool Enabled(int index) => index >= sources.Length || sources[index].Enabled;

    private void Focus(bool allow)
    {
        for (int i = 0; i < targets.Length; i++) targets[i].CanBeFocused = allow && Enabled(i);
        if (armed >= 0 && targets[armed].MouseRect == Rectangle.Empty) armed = -1;
        if (GUI.MouseOn is HitTarget target && target.Owner == this && target.MouseRect == Rectangle.Empty) GUI.ForceMouseOn(null);
    }

    private void Advance(float deltaTime, GUICustomComponent component)
    {
        if (current != this || Screen.Selected != menu) return;
        if (prefsRevision != Prefs.Revision) ReadPrefs();
        bool show = !Occupied;
        bool allow = show && InputAvailable();
        int hover = allow && GUI.MouseOn is HitTarget target && target.Owner == this &&
            target.MouseRect.Contains(PlayerInput.MousePosition) && Enabled(target.Index) ? target.Index : -1;
        if (PlayerInput.PrimaryMouseButtonDown()) armed = hover;
        bool held = PlayerInput.PrimaryMouseButtonHeld();
        bool click = armed >= 0 && armed == hover && PlayerInput.PrimaryMouseButtonClicked();
        if (!held) armed = -1;
        if (click)
        {
            Activate(hover);
            if (current != this || Screen.Selected != menu) return;
            show = !Occupied;
            allow = show && InputAvailable();
        }
        if (!allow) { Focus(false); hover = -1; }

        double step = deltaTime == (float)Timing.Step ? Timing.Step : deltaTime;
        sampleOffset = 0;
        motion.Advance(step, show, hover, hover >= 0 && armed == hover && held, reduced, tick: true);
    }

    private void Activate(int index)
    {
        if (index == 0 && !AssetLifecycle.AllowEntry()) return;
        SoundPlayer.PlayUISound(GUISoundType.Select);
        if (index == MenuMotion.Community) GameMain.ShowOpenUriPrompt(CommunityUrl);
        else if (index == MenuMotion.Actions - 1) GameMain.Instance.Exit();
        else Trigger(sources[index]);
    }

    private static void Trigger(GUIButton source)
    {
        if (source.Enabled) source.OnClicked?.Invoke(source, source.UserData);
    }

    internal static void Host(string[] args)
    {
        if (Screen.Selected is not MainMenuScreen open) { ModLog.Warning("createlobby needs the main menu"); return; }
        if (!AssetLifecycle.AllowEntry()) return;
        if (!open.hostServerButton.Enabled) { ModLog.Warning("Hosting is unavailable"); return; }
        Trigger(open.hostServerButton);
    }

    private static GUIButton FindButton(GUIComponent parent, Tab tab)
    {
        for (int i = 0; i < parent.CountChildren; i++)
        {
            var child = parent.GetChild(i);
            if (child is GUIButton { UserData: Tab type } button && type == tab) return button;
            if (child.CountChildren > 0 && FindButton(child, tab) is { } nested) return nested;
        }
        return null;
    }

    internal static bool BackgroundPrefix(MainMenuScreen __instance, GraphicsDevice graphics, SpriteBatch spriteBatch)
    {
        if (Screen.Selected != __instance) return true;
        Sprite art = __instance.backgroundSprite;
        if (art == null) return true;
        var viewport = graphics.Viewport;
        graphics.Clear(Color.Black);
        if (Ready(art)) canvas.Background(spriteBatch, art.Texture, art.SourceRect, viewport.Width, viewport.Height);
        return false;
    }

    private void Draw(SpriteBatch batch, GUICustomComponent component)
    {
        Rectangle frame = component.Rect;
        if (presentedFrame != frame) armed = -1;
        presentedFrame = Rectangle.Empty;
        if (current != this || Screen.Selected != menu || logo.IsDisposed || icon.IsDisposed) return;
        Rectangle clip = Rectangle.Intersect(frame, batch.GraphicsDevice.ScissorRectangle);
        if (clip.Width <= 0 || clip.Height <= 0) return;
        double remainder = Timing.Accumulator;
        if (double.IsFinite(remainder)) sampleOffset = Math.Clamp(remainder, Math.Min(sampleOffset, Timing.Step), Timing.Step);
        display = motion.Sample(sampleOffset);
        MenuPose link = display.Pose(MenuMotion.Community);
        targets[MenuMotion.Community].Presented = Rectangle.Empty;
        if (link.Visible)
        {
            MenuBox title = new(
                new Vector2(frame.X + frame.Width * .5f, frame.Y + frame.Height * .17035f),
                new Vector2(frame.Width * .6484f, frame.Height * .2519f));
            canvas.Image(batch, logo, title, link.Opacity);
            var iconRect = canvas.Image(batch, icon, link.Visual(frame, MenuMotion.Community),
                link.Opacity * (.72f + .28f * link.Light), link.Scale);
            targets[MenuMotion.Community].Presented = Rectangle.Intersect(clip, iconRect);
        }
        for (int i = 0; i < labels.Length; i++)
        {
            targets[i].Presented = Rectangle.Empty;
            MenuPose pose = display.Pose(i);
            if (!pose.Visible) continue;
            if (!labels[i].Ready) { pending = true; targets[i].CanBeFocused = false; continue; }
            var row = labels[i].Draw(canvas, batch, GUI.WhiteTexture, pose.Visual(frame, i),
                pose, i == labels.Length - 1, Enabled(i), reduced, bloom && targets[i].CanBeFocused);
            targets[i].Presented = Rectangle.Intersect(clip, row);
        }
        presentedFrame = frame;
    }
}
