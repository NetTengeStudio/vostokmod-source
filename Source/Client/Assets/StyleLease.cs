using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Extensions;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Menu;

namespace Vostok.Assets;

internal sealed class StyleLease : IDisposable
{
    private readonly record struct Bounds(Point? Min, Point? Max, Point Size, Vector2 Relative)
    {
        internal Bounds(RectTransform rect) : this(rect.minSize, rect.maxSize, rect.NonScaledSize, rect.RelativeSize) { }

        internal Bounds Undo(in Bounds before, in Bounds after)
        {
            Point min = Min ?? Point.Zero, max = Max ?? RectTransform.MaxPoint;
            Point expectedMin = after.Min ?? Point.Zero, expectedMax = after.Max ?? RectTransform.MaxPoint;
            bool x = min.X == expectedMin.X && max.X == expectedMax.X;
            bool y = min.Y == expectedMin.Y && max.Y == expectedMax.Y;
            if (!x && !y) return this;
            return new Bounds(Merge(Min, before.Min, Point.Zero, x, y), Merge(Max, before.Max, RectTransform.MaxPoint, x, y),
                new Point(x && Size.X == after.Size.X ? before.Size.X : Size.X, y && Size.Y == after.Size.Y ? before.Size.Y : Size.Y),
                new Vector2(x && Relative.X.Equals(after.Relative.X) ? before.Relative.X : Relative.X,
                    y && Relative.Y.Equals(after.Relative.Y) ? before.Relative.Y : Relative.Y));
        }

        private static Point? Merge(Point? current, Point? before, Point fallback, bool x, bool y)
        {
            if (x && y) return before;
            var a = current ?? fallback;
            var b = before ?? fallback;
            var result = new Point(x ? b.X : a.X, y ? b.Y : a.Y);
            return result == fallback && before == null ? null : result;
        }

        internal void Restore(RectTransform rect)
        {
            if (rect == null || this == new Bounds(rect)) return;
            rect.minSize = Min;
            rect.maxSize = Max;
            if (rect.IsFixedSize && rect.NonScaledSize != Size)
            {
                rect.nonScaledSize = Size;
                rect.RecalculateRelativeSize();
            }
            rect.relativeSize = Relative;
            rect.RecalculateAll(resize: true, scale: false, withChildren: true);
        }
    }

    private sealed record Sizing(object Sprites, Bounds Before, Bounds After);

    private struct Edit(GUIComponent control, GUIComponentStyle beforeStyle)
    {
        internal readonly GUIComponent Control = control;
        internal readonly GUIComponentStyle BeforeStyle = beforeStyle;
        private readonly RectTransform rect = control?.RectTransform;
        private readonly Bounds initial = control?.RectTransform is { } r ? new Bounds(r) : default;
        private Bounds baseline, written;
        private object token;
        internal readonly bool Owns => Control != null && ReferenceEquals(Control.sprites, token);
        internal readonly bool Exists => rect != null;

        internal void Begin()
        {
            if (!Exists) return;
            if (sizes.TryGetValue(Control, out var sizing) && ReferenceEquals(Control.sprites, sizing.Sprites))
                initial.Undo(sizing.Before, sizing.After).Restore(rect);
            baseline = new Bounds(rect);
        }

        internal void End()
        {
            token = Control?.sprites;
            if (Exists) written = new Bounds(rect);
        }

        internal readonly Bounds Undo() => !Exists ? default : Owns
            ? new Bounds(rect).Undo(initial, written) : new Bounds(rect);

        internal readonly void Restore(in Bounds bounds) => bounds.Restore(rect);

        internal readonly void Commit(Dictionary<object, GUIComponentStyle> styles)
        {
            if (!Exists) return;
            sizes.Remove(Control);
            if (Owns && token != null && baseline != written && styles.ContainsKey(token))
                sizes.Add(Control, new Sizing(token, baseline, written));
        }
    }

    private static readonly ConditionalWeakTable<GUIComponent, Sizing> sizes = new();
    private readonly Dictionary<object, GUIComponentStyle> styles = new();
    private readonly Dictionary<object, GUIComponentStyle> owned = new();
    private readonly List<(Edit Control, Edit Frame)> writes = new();
    private readonly List<(UIStyleFile File, HashSet<Identifier> Missing)> repairs = new();
    private MainMenuScreen menu;
    private Sprite oldBackground, newBackground;
    private static Dictionary<object, GUIComponentStyle> installed = new();
    private bool committed;
    private static bool applied;

    internal void Prepare(ContentPackage package) => Stage(package, null);

    internal void Stage(ContentPackage package, AssetPreparation batch)
    {
        int files = 0;
        foreach (var file in package.GetFiles<UIStyleFile>())
        {
            files++;
            string path = file.Path.FullPath;
            List<AssetPreparation.Style> entries;
            if (batch == null) entries = AssetPreparation.ReadStyle(path);
            else if (!batch.Styles.TryGetValue(path, out entries)) throw new AssetFault("Изменился состав UIStyle.");
            var found = new HashSet<Identifier>();
            Inspect(file, found);
            HashSet<Identifier> missing = null;
            foreach (var entry in entries)
            {
                var id = entry.Node.Name.LocalName.ToIdentifier();
                if (!found.Contains(id)) (missing ??= new()).Add(id);
            }
            if (missing != null)
            {
                repairs.Add((file, missing));
                foreach (var entry in entries)
                    if (missing.Contains(entry.Node.Name.LocalName.ToIdentifier()))
                        file.LoadFromXElement(entry.Node.FromPackage(package), entry.Overriding);
                file.Sort();
                Inspect(file, found);
                foreach (var id in missing)
                    if (!found.Contains(id)) throw new AssetFault("Не применён стиль: " + id.Value, true);
            }
        }
        if (files == 0) throw new AssetFault("В составе Vostok нет UIStyle.");
        if (batch != null && files != batch.Styles.Count) throw new AssetFault("Изменился состав UIStyle.");
        foreach (var pair in GUIStyle.ComponentStyles.AllPrefabs)
            foreach (var style in pair.Value) Index(style, package);
        if (GUIStyle.SmallFont?.Value == null || GUIStyle.SubHeadingFont?.Value == null || GUIStyle.Font?.Value == null)
            throw new AssetFault("Не инициализированы шрифты интерфейса.", true);
    }

    private static void Revert(UIStyleFile file, HashSet<Identifier> missing)
    {
        void Remove<T>(PrefabSelector<T> selector) where T : GUIPrefab
        {
            foreach (var prefab in selector)
                if (ReferenceEquals(prefab.ContentFile, file) && missing.Contains(prefab.Identifier))
                    selector.RemoveIfContains(prefab);
        }

        foreach (var pair in GUIStyle.ComponentStyles.AllPrefabs)
            if (missing.Contains(pair.Key))
                foreach (var style in pair.Value)
                    if (ReferenceEquals(style.ContentFile, file)) GUIStyle.ComponentStyles.Remove(style);
        foreach (var entry in GUIStyle.Fonts.Values) Remove(entry.Prefabs);
        foreach (var entry in GUIStyle.Sprites.Values) Remove(entry.Prefabs);
        foreach (var entry in GUIStyle.SpriteSheets.Values) Remove(entry.Prefabs);
        foreach (var entry in GUIStyle.Colors.Values) Remove(entry.Prefabs);
        Remove(GUIStyle.CursorSprite.Prefabs);
        file.Sort();
    }

    private static void Inspect(UIStyleFile file, HashSet<Identifier> found)
    {
        foreach (var pair in GUIStyle.ComponentStyles.AllPrefabs) Check(pair.Value, file, found);
        foreach (var entry in GUIStyle.Fonts.Values) Check(entry.Prefabs, file, found);
        foreach (var entry in GUIStyle.Sprites.Values) Check(entry.Prefabs, file, found);
        foreach (var entry in GUIStyle.SpriteSheets.Values) Check(entry.Prefabs, file, found);
        foreach (var entry in GUIStyle.Colors.Values) Check(entry.Prefabs, file, found);
        Check(GUIStyle.CursorSprite.Prefabs, file, found);
    }

    private static void Check<T>(PrefabSelector<T> selector, UIStyleFile file, HashSet<Identifier> found) where T : GUIPrefab
    {
        foreach (var prefab in selector)
        {
            if (!ReferenceEquals(prefab.ContentFile, file)) continue;
            var id = prefab.Identifier;
            found.Add(id);
            if (!ReferenceEquals(prefab, selector.ActivePrefab))
            {
                if (id.Value.StartsWith("InventorySlot", StringComparison.OrdinalIgnoreCase) || id == "MainMenuBackground")
                    throw new AssetFault("Другой мод перекрывает " + id.Value + ". Проверьте порядок модов.");
                continue;
            }
            switch (prefab)
            {
                case GUIComponentStyle style: CheckStyle(style); break;
                case GUIFontPrefab font:
                    if (font.Font == null) font.LoadFont();
                    if (font.Font == null) throw new AssetFault("Недоступен шрифт " + id.Value, true);
                    break;
                case GUISpritePrefab icon: CheckSprite(icon.Sprite.Sprite, id); break;
                case GUISpriteSheetPrefab sheet: CheckSprite(sheet.SpriteSheet, id); break;
                case GUICursorPrefab cursor:
                    foreach (var sprite in cursor.Sprites)
                        if (sprite != null) CheckSprite(sprite, id);
                    break;
            }
        }
    }

    private static void CheckStyle(GUIComponentStyle style)
    {
        style.RefreshSize();
        foreach (var list in style.Sprites.Values)
            foreach (var sprite in list) CheckSprite(sprite.Sprite, style.Identifier);
        foreach (var child in style.ChildStyles.Values) CheckStyle(child);
    }

    private static void CheckSprite(Sprite sprite, Identifier id)
    {
        if (sprite == null || !TextureStore.Valid(sprite.Texture))
            throw new AssetFault("Не загружена текстура стиля " + id.Value, sprite?.Texture?.IsDisposed == true);
    }

    private void Index(GUIComponentStyle style, ContentPackage package)
    {
        styles[style.Sprites] = style;
        if (ReferenceEquals(style.ContentPackage, package)) owned[style.Sprites] = style;
        foreach (var child in style.ChildStyles.Values) Index(child, package);
    }

    internal void Bind()
    {
        Visit(GameMain.MainMenuScreen?.Frame);
        Visit(GameMain.GameScreen?.Frame);
        Visit(GameMain.NetLobbyScreen?.Frame);
    }

    internal void RefreshMenu()
    {
        menu = GameMain.MainMenuScreen;
        oldBackground = menu?.backgroundSprite;
        try
        {
            if (!MenuRuntime.Attached || !MenuRuntime.RefreshAssets()) throw new AssetFault("Не загружены ресурсы главного меню.");
        }
        finally { newBackground = menu?.backgroundSprite; }
    }

    private void Visit(GUIComponent control)
    {
        if (control == null) return;
        var active = control.Style;
        if (active != null && !ReferenceEquals(active.Sprites, control.sprites) &&
            (owned.ContainsKey(active.Sprites) || control.sprites != null && installed.ContainsKey(control.sprites)))
        {
            var edit = new Edit(control, CachedStyle(control));
            var frame = (control as GUIButton)?.Frame;
            var child = new Edit(frame, CachedStyle(frame));
            try
            {
                edit.Begin();
                child.Begin();
                Restyle(control, active);
            }
            finally
            {
                edit.End();
                child.End();
                writes.Add((edit, child));
            }
        }
        for (int i = 0; i < control.CountChildren; i++) Visit(control.GetChild(i));
    }

    private GUIComponentStyle CachedStyle(GUIComponent control)
    {
        if (control?.sprites is not { } sprites) return null;
        return styles.TryGetValue(sprites, out var style) || installed.TryGetValue(sprites, out style) ? style : null;
    }

    private static void Restyle(GUIComponent control, GUIComponentStyle style)
    {
        control.ApplyStyle(style);
        if (control is GUITextBlock text) text.SetTextPos();
    }

    private static void RefreshHud()
    {
        CharacterHUD.cachedHudTexts.Clear();
        HUDLayoutSettings.CreateAreas();
        GUIComponent.toolTipBlock = null;
        Ui.NativeTooltipMotion.Reset();
        Hand.HandHud.Reset();
    }

    internal void Commit()
    {
        RefreshHud();
        foreach (var (control, frame) in writes)
        {
            control.Commit(owned);
            frame.Commit(owned);
        }
        installed = owned;
        applied = true;
        committed = true;
    }

    internal static void Release()
    {
        try
        {
            if (!applied || GameMain.IsExiting) return;
            var lease = new StyleLease();
            lease.Bind();
            RefreshHud();
            foreach (var (control, sizing) in sizes)
                if (control.RectTransform is { } rect && ReferenceEquals(control.sprites, sizing.Sprites))
                    new Bounds(rect).Undo(sizing.Before, sizing.After).Restore(rect);
            GameMain.MainMenuScreen?.OnContentPackagesChanged();
        }
        finally { sizes.Clear(); installed.Clear(); applied = false; }
    }

    public void Dispose()
    {
        if (committed) return;
        try
        {
            for (int i = writes.Count - 1; i >= 0; i--)
            {
                var (control, frame) = writes[i];
                var before = control.Undo();
                var childBefore = frame.Undo();
                var frameStyle = frame.Owns ? frame.BeforeStyle : CachedStyle(frame.Control);
                if (control.Owns && control.BeforeStyle != null) Restyle(control.Control, control.BeforeStyle);
                if (frameStyle != null && !ReferenceEquals(frame.Control.sprites, frameStyle.Sprites)) Restyle(frame.Control, frameStyle);
                control.Restore(before);
                frame.Restore(childBefore);
            }
        }
        finally
        {
            if (menu != null && ReferenceEquals(newBackground, menu.backgroundSprite)) menu.backgroundSprite = oldBackground;
            for (int i = repairs.Count - 1; i >= 0; i--) Revert(repairs[i].File, repairs[i].Missing);
        }
    }
}
