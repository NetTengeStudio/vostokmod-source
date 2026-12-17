using System;
using System.Collections.Generic;
using System.IO;
using Barotrauma;
using Microsoft.Xna.Framework;
using Vostok.Assets;

namespace Vostok.Core;

internal sealed class VanillaSlotSprite
{
    internal const string Path = "Content/HUD/inventoryslot.png";
    internal static readonly Rectangle Source = new(0, 0, 119, 120);
    private readonly Sprite slot, original, left, right, expected;
    private readonly Dictionary<InvSlotType, Sprite> icons, previous, written, expectedIcons;
    private static VanillaSlotSprite current;

    private VanillaSlotSprite(Sprite slot)
    {
        this.slot = slot;
        expected = Inventory.slotSpriteSmall;
        expectedIcons = CharacterInventory.limbSlotIcons;
        if (current != null && (expected != null && !ReferenceEquals(expected, current.slot) &&
            !ReferenceEquals(expected, current.original) && TextureStore.Valid(expected.Texture) ||
            expectedIcons != null && !ReferenceEquals(expectedIcons, current.icons) && !ReferenceEquals(expectedIcons, current.previous) ||
            ReferenceEquals(expectedIcons, current.icons) && !current.OwnsIcons()))
            throw new AssetFault("Другой мод изменил инвентарь. Проверьте порядок модов.");

        original = current != null && ReferenceEquals(expected, current.slot) ? current.original : expected;
        previous = current != null && ReferenceEquals(expectedIcons, current.icons) ? current.previous : expectedIcons;
        if (previous != null)
            foreach (var sprite in previous.Values)
                if (ReferenceEquals(sprite?.SourceElement?.ContentPackage, ModAssets.Package) || !TextureStore.Valid(sprite?.Texture))
                { previous = null; break; }
        try
        {
            icons = new Dictionary<InvSlotType, Sprite>(previous ?? CharacterInventory.LimbSlotIcons);
        }
        finally { CharacterInventory.limbSlotIcons = expectedIcons; }
        foreach (InvSlotType type in Enum.GetValues<InvSlotType>())
        {
            var style = GUIStyle.GetComponentStyle("InventorySlot." + type);
            if (style?.GetDefaultSprite() is { } icon) icons[type] = icon;
        }
        if (!icons.TryGetValue(InvSlotType.LeftHand, out left) || !icons.TryGetValue(InvSlotType.RightHand, out right))
            throw new AssetFault("Отсутствуют значки рук в инвентаре.", true);
        foreach (var entry in icons)
            if (!TextureStore.Valid(entry.Value?.Texture)) throw new AssetFault("Кэш значков экипировки: " + entry.Key, true);
        written = new Dictionary<InvSlotType, Sprite>(icons);
    }

    private bool OwnsIcons()
    {
        if (icons.Count != written.Count) return false;
        foreach (var pair in written)
            if (!icons.TryGetValue(pair.Key, out var value) || !ReferenceEquals(value, pair.Value)) return false;
        return true;
    }

    internal static VanillaSlotSprite Prepare()
    {
        if (!File.Exists(ModAssets.Resolve(Path))) throw new AssetFault("Отсутствует " + Path);
        return Stage(TextureStore.Art(Path, Source, optional: true));
    }

    internal static VanillaSlotSprite Stage(Sprite asset)
    {
        if (!TextureStore.Valid(asset?.Texture) || asset.Texture.Width < Source.Width || asset.Texture.Height < Source.Height)
            throw new AssetFault("Повреждён " + Path);
        asset.size = new Vector2(Source.Width, Source.Height) * Inventory.SlotSpriteSmallScale;
        return new VanillaSlotSprite(asset);
    }

    internal static bool Ready => current != null && ReferenceEquals(Inventory.slotSpriteSmall, current.slot) &&
        ReferenceEquals(CharacterInventory.limbSlotIcons, current.icons) &&
        current.icons.TryGetValue(InvSlotType.LeftHand, out var left) && ReferenceEquals(left, current.left) &&
        current.icons.TryGetValue(InvSlotType.RightHand, out var right) && ReferenceEquals(right, current.right) &&
        TextureStore.Valid(left.Texture) && TextureStore.Valid(right.Texture) && TextureStore.Valid(current.slot.Texture);

    internal VanillaSlotSprite Commit()
    {
        if (!ReferenceEquals(expected, Inventory.slotSpriteSmall) || !ReferenceEquals(expectedIcons, CharacterInventory.limbSlotIcons))
            throw new AssetFault("Инвентарь изменился. Повторите проверку.");
        var prior = current;
        try
        {
            Inventory.slotSpriteSmall = slot;
            CharacterInventory.limbSlotIcons = icons;
            current = this;
            if (!Ready) throw new AssetFault("Движок не принял спрайт инвентаря.", true);
            ReplaceVisible(expected, slot);
            return prior;
        }
        catch
        {
            Undo(prior);
            throw;
        }
    }

    internal void Undo(VanillaSlotSprite prior)
    {
        if (!ReferenceEquals(current, this)) return;
        current = prior;
        if (ReferenceEquals(Inventory.slotSpriteSmall, slot)) Inventory.slotSpriteSmall = expected;
        if (ReferenceEquals(CharacterInventory.limbSlotIcons, icons)) CharacterInventory.limbSlotIcons = expectedIcons;
        ReplaceVisible(slot, Inventory.slotSpriteSmall);
    }

    internal static void Release()
    {
        var lease = current;
        current = null;
        if (lease == null) return;
        if (ReferenceEquals(Inventory.slotSpriteSmall, lease.slot)) Inventory.slotSpriteSmall = lease.original;
        if (ReferenceEquals(CharacterInventory.limbSlotIcons, lease.icons))
        {
            CharacterInventory.limbSlotIcons = lease.previous;
            if (!lease.OwnsIcons() && !GameMain.IsExiting)
            {
                var restored = new Dictionary<InvSlotType, Sprite>(CharacterInventory.LimbSlotIcons);
                foreach (var entry in lease.written)
                    if (!lease.icons.ContainsKey(entry.Key)) restored.Remove(entry.Key);
                foreach (var entry in lease.icons)
                    if (!lease.written.TryGetValue(entry.Key, out var icon) || !ReferenceEquals(icon, entry.Value))
                        restored[entry.Key] = entry.Value;
                CharacterInventory.limbSlotIcons = restored;
            }
        }
        ReplaceVisible(lease.slot, Inventory.slotSpriteSmall);
    }

    private static void ReplaceVisible(Sprite from, Sprite to)
    {
        if (from == null || ReferenceEquals(from, to)) return;
        foreach (var actor in Character.CharacterList) Replace(actor.Inventory?.visualSlots, from, to);
        foreach (var item in Item.ItemList)
            foreach (var inventory in item.OwnInventories) Replace(inventory?.visualSlots, from, to);
    }

    private static void Replace(VisualSlot[] slots, Sprite from, Sprite to)
    {
        if (slots == null) return;
        foreach (var visual in slots)
            if (visual != null && ReferenceEquals(visual.SlotSprite, from)) visual.SlotSprite = to;
    }
}
