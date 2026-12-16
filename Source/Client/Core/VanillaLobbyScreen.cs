using System;
using System.IO;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Core {
    public static class VanillaLobbyScreen {
        public const string LogoPath = "Content/UI/lobby_logo.png";
        public const string BackgroundPath = "Content/UI/background.png";
        public const string BoardImagePath = "Content/UI/board.png";
        public const string BoardTextPath = "Content/UI/board.txt";
        private const float LogoLeft = 0.036f, LogoTop = 0.20f, LogoWidth = 0.46f, LogoHeight = 0.76f;
        private const string BoardKey = "vostok.board";

        private sealed class Layout {
            internal readonly NetLobbyScreen Owner;
            internal readonly GUILayoutGroup Panel, Horizontal;
            internal readonly GUIComponent Top, Bottom;
            internal readonly Shelf Changes = new Shelf();
            internal readonly bool TopVisible, TopIgnored, BottomVisible, BottomIgnored;
            internal GUIComponent Board;
            internal Layout(NetLobbyScreen owner, GUILayoutGroup panel, GUILayoutGroup horizontal, GUIComponent top, GUIComponent bottom) {
                Owner = owner; Panel = panel; Horizontal = horizontal; Top = top; Bottom = bottom;
                TopVisible = top.Visible; TopIgnored = top.IgnoreLayoutGroups;
                BottomVisible = bottom.Visible; BottomIgnored = bottom.IgnoreLayoutGroups;
            }
            internal void ShowBriefing() {
                Top.Visible = Bottom.Visible = false;
                Top.IgnoreLayoutGroups = Bottom.IgnoreLayoutGroups = true;
                Board.Visible = true; Board.IgnoreLayoutGroups = false;
                Panel.Recalculate();
            }
            internal void ShowSettings() {
                Board.Visible = false; Board.IgnoreLayoutGroups = true;
                Top.Visible = TopVisible; Top.IgnoreLayoutGroups = TopIgnored;
                Bottom.Visible = BottomVisible; Bottom.IgnoreLayoutGroups = BottomIgnored;
                Panel.Recalculate();
            }
            internal void Restore() {
                Changes.Restore();
                Top.Visible = TopVisible; Top.IgnoreLayoutGroups = TopIgnored;
                Bottom.Visible = BottomVisible; Bottom.IgnoreLayoutGroups = BottomIgnored;
                Panel.Recalculate(); Horizontal.Recalculate();
            }
        }
        private static Layout layout;
        private static bool insideBanner, backgroundTaken;
        private static Sprite backgroundWas, backgroundOurs;
        private static NetLobbyScreen backgroundOwner;

        public static void Attach(Harmony harmony) {
            harmony.Patch(AccessTools.Constructor(typeof(NetLobbyScreen), Type.EmptyTypes),
                postfix: ModuleHost.Bind(typeof(VanillaLobbyScreen), nameof(Apply)));
            harmony.Patch(AccessTools.Method(typeof(NetLobbyScreen), nameof(NetLobbyScreen.Select)),
                postfix: ModuleHost.Bind(typeof(VanillaLobbyScreen), nameof(Apply)));
            harmony.Patch(AccessTools.Method(typeof(NetLobbyScreen), "DrawServerBanner"),
                prefix: ModuleHost.Bind(typeof(VanillaLobbyScreen), nameof(EnterBannerPrefix)),
                postfix: ModuleHost.Bind(typeof(VanillaLobbyScreen), nameof(BannerPostfix)),
                finalizer: ModuleHost.Bind(typeof(VanillaLobbyScreen), nameof(LeaveBannerFinalizer)));
            harmony.Patch(AccessTools.Method(typeof(GUI), nameof(GUI.DrawBackgroundSprite)), prefix: ModuleHost.Bind(typeof(VanillaLobbyScreen), nameof(SkipBannerSpritePrefix)));
            harmony.Patch(AccessTools.Method(typeof(NetLobbyScreen), nameof(NetLobbyScreen.Draw)), prefix: ModuleHost.Bind(typeof(VanillaLobbyScreen), nameof(BackgroundPrefix)));
            var campaignStart = AccessTools.Method("Barotrauma.MultiPlayerCampaignSetupUI:StartGameClicked");
            if (campaignStart != null) {
                harmony.Patch(campaignStart, postfix: ModuleHost.Bind(typeof(VanillaLobbyScreen), nameof(CampaignStartPostfix)));
            }
            Apply(GameMain.NetLobbyScreen);
        }

        private static void CampaignStartPostfix(bool __result) {
            if (!__result && layout?.Board is { Visible: true }) {
                layout.ShowSettings();
            }
        }

        public static void Apply(NetLobbyScreen __instance) {
            if (__instance == null) { return; }
            GUIComponent top = __instance.ModeList?.Parent?.Parent;
            GUIComponent bottom = __instance.gameModeSettingsLayout?.Parent;
            if (top?.Parent is not GUILayoutGroup panel || !ReferenceEquals(bottom?.Parent, panel) ||
                panel.Parent?.Parent is not GUILayoutGroup horizontal) {
                ModLog.Once("Vostok lobby layout is incompatible; native controls remain available.");
                return;
            }
            if (layout != null && ReferenceEquals(layout.Owner, __instance) && ReferenceEquals(layout.Top, top) && ReferenceEquals(layout.Bottom, bottom)) { return; }
            Sprite boardArt = TextureStore.Art(BoardImagePath);
            if (boardArt == null) {
                ModLog.Once("Vostok lobby briefing image is unavailable: " + BoardImagePath);
                return;
            }
            layout?.Restore(); layout = null;
            var next = new Layout(__instance, panel, horizontal, top, bottom);
            try {

                next.Board = next.Changes.Raise(CreateBoard(panel, boardArt));
                int topIndex = panel.GetChildIndex(top);
                if (!ReferenceEquals(top.Parent, panel) || topIndex < 0 || topIndex >= panel.RectTransform.CountChildren ||
                    !ReferenceEquals(next.Board.Parent, panel)) {
                    throw new InvalidOperationException("Vostok briefing board has no valid lobby hierarchy anchor");
                }
                next.Board.RectTransform.RepositionChildInHierarchy(topIndex);
                foreach (GUIComponent child in panel.Children) {
                    if (!ReferenceEquals(child, top) && !ReferenceEquals(child, bottom) &&
                        !ReferenceEquals(child, next.Board) && !child.IgnoreLayoutGroups) {
                        next.Changes.Resize(child.RectTransform, 1, 0.18f);
                    }
                }
                foreach (GUIComponent child in horizontal.Children) {
                    if (!child.IgnoreLayoutGroups) { next.Changes.Resize(child.RectTransform, ReferenceEquals(child, panel.Parent) ? 0.55f : 0.445f, 1); }
                }

                GUIComponent header = __instance.SettingsButton?.Parent?.Parent;
                if (header != null) {
                    foreach (RectTransform child in header.RectTransform.Children) {
                        if (child.GUIComponent is GUITextBlock text && text.TextGetter != null && text.IgnoreLayoutGroups) {
                            next.Changes.Retire(text);
                        }
                    }
                }
                if (__instance.ServerMessageButton != null) { next.Changes.Retire(__instance.ServerMessageButton); }
                // The play-style and public/private tags crowd the wordmark; the header is only the logo.
                if (__instance.playstyleText is { } playstyle) { next.Changes.Retire(playstyle); }
                if (__instance.publicOrPrivateText is { } pubPriv) { next.Changes.Retire(pubPriv); }
                next.ShowBriefing(); horizontal.Recalculate(); layout = next;
            } catch (Exception error) {
                next.Restore();
                ModuleHost.ReportFailure("Vostok lobby presentation", error);
            }
        }

        private static GUIComponent CreateBoard(GUILayoutGroup panel, Sprite art) {
            var frame = new GUIFrame(new RectTransform(new Vector2(1, 0.80f), panel.RectTransform)) { UserData = BoardKey, CanBeFocused = false };
            try {
                var content = new GUILayoutGroup(new RectTransform(new Vector2(0.96f, 0.96f), frame.RectTransform, Anchor.Center)) {
                    Stretch = true, RelativeSpacing = 0.015f
                };
                new GUIImage(new RectTransform(new Vector2(1, 0.72f), content.RectTransform), art,
                    scaleToFit: GUIImage.ScalingMode.ScaleToFitSmallestExtent) { CanBeFocused = false };
                var textScroll = new GUIListBox(new RectTransform(new Vector2(1, 0.26f), content.RectTransform));
                var text = new GUITextBlock(new RectTransform(new Vector2(1, 0), textScroll.Content.RectTransform), BoardText(),
                    textAlignment: Alignment.TopCenter, wrap: true) { CanBeFocused = false };
                text.CalculateHeightFromText();
                int textHeight = Math.Max(GUI.IntScale(48), text.Rect.Height);
                text.RectTransform.MinSize = new Point(0, textHeight);
                text.RectTransform.MaxSize = new Point(int.MaxValue, textHeight);
                return frame;
            } catch { frame.Parent?.RemoveChild(frame); throw; }
        }
        private static string BoardText() {
            string path = ModAssets.Resolve(BoardTextPath);
            if (path.Length == 0) { return string.Empty; }
            try { return File.ReadAllText(path); }
            catch (SystemException error) { ModLog.Error($"{BoardTextPath} cannot be read: {error.Message}"); return string.Empty; }
        }
        public static void Release() {
            layout?.Restore(); layout = null; insideBanner = false;
            if (backgroundTaken && backgroundOwner != null && ReferenceEquals(backgroundOwner.backgroundSprite, backgroundOurs)) {
                backgroundOwner.backgroundSprite = backgroundWas;
            }
            backgroundTaken = false; backgroundWas = backgroundOurs = null; backgroundOwner = null;
        }
        public static void EnterBannerPrefix() => insideBanner = TextureStore.File(LogoPath) != null;
        public static void LeaveBannerFinalizer() => insideBanner = false;
        public static bool SkipBannerSpritePrefix() => !insideBanner;
        public static void BannerPostfix(SpriteBatch spriteBatch, GUICustomComponent component) {
            insideBanner = false;
            Texture2D logo = TextureStore.File(LogoPath);
            if (logo == null) { return; }
            HudPaint.BeginScreen(spriteBatch);
            try {
                Rectangle slice = HudPaint.Slice(component.Rect, LogoLeft, LogoTop, LogoWidth, LogoHeight);
                Rectangle fit = HudPaint.Contain(slice, logo.Width, logo.Height);
                fit.X = slice.X;
                HudPaint.Blit(spriteBatch, logo, fit, HudPaint.Ink);
            } finally { HudPaint.End(spriteBatch); }
        }
        public static void BackgroundPrefix(NetLobbyScreen __instance) {
            Sprite art = TextureStore.Art(BackgroundPath);
            if (art == null) { return; }
            if (backgroundTaken && !ReferenceEquals(backgroundOwner, __instance)) {
                if (ReferenceEquals(backgroundOwner.backgroundSprite, backgroundOurs)) { backgroundOwner.backgroundSprite = backgroundWas; }
                backgroundTaken = false;
            }
            if (!backgroundTaken) {
                backgroundOwner = __instance; backgroundWas = __instance.backgroundSprite; backgroundTaken = true;
            }
            __instance.backgroundSprite = backgroundOurs = art;
        }
    }
}
