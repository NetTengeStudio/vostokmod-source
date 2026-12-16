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
    private static readonly Rectangle Source = new(0, 0, 119, 120);
    private readonly Sprite slot, original, left, right;
    private readonly Dictionary<InvSlotType, Sprite> icons, previous;
    private static VanillaSlotSprite current;

    private VanillaSlotSprite(Sprite slot)
    {
        this.slot = slot;
        original = current != null && ReferenceEquals(Inventory.slotSpriteSmall, current.slot)
            ? current.original : Inventory.SlotSpriteSmall;
        previous = current != null && ReferenceEquals(CharacterInventory.limbSlotIcons, current.icons)
            ? current.previous : CharacterInventory.limbSlotIcons;
        if (previous != null)
            foreach (var sprite in previous.Values)
                if (ReferenceEquals(sprite?.SourceElement?.ContentPackage, ModAssets.Package)) { previous = null; break; }
        var originalIcons = CharacterInventory.limbSlotIcons;
        try
        {
            icons = new Dictionary<InvSlotType, Sprite>(previous ?? CharacterInventory.LimbSlotIcons);
        }
        finally { CharacterInventory.limbSlotIcons = originalIcons; }
        foreach (InvSlotType type in Enum.GetValues<InvSlotType>())
        {
            var style = GUIStyle.GetComponentStyle("InventorySlot." + type);
            if (style?.GetDefaultSprite() is { } icon) icons[type] = icon;
        }
        if (!icons.TryGetValue(InvSlotType.LeftHand, out left) || !icons.TryGetValue(InvSlotType.RightHand, out right))
            throw new AssetFault("Отсутствуют значки рук в инвентаре.", true);
        foreach (var entry in icons)
            if (!TextureStore.Valid(entry.Value?.Texture)) throw new AssetFault("Кэш значков экипировки: " + entry.Key, true);
    }

    internal static VanillaSlotSprite Prepare()
    {
        if (!File.Exists(ModAssets.Resolve(Path))) throw new AssetFault("Отсутствует " + Path);
        var asset = TextureStore.Art(Path, Source, optional: true);
        if (!TextureStore.Valid(asset?.Texture) || asset.Texture.Width < Source.Width || asset.Texture.Height < Source.Height)
            throw new AssetFault("Повреждён " + Path);
        asset.size = new Vector2(Source.Width, Source.Height) * Inventory.SlotSpriteSmallScale;
        return new VanillaSlotSprite(asset);
    }

    internal static bool Ready => current != null && ReferenceEquals(Inventory.slotSpriteSmall, current.slot) &&
        ReferenceEquals(Inventory.SlotSpriteSmall, current.slot) && ReferenceEquals(CharacterInventory.limbSlotIcons, current.icons) &&
        current.icons.TryGetValue(InvSlotType.LeftHand, out var left) && ReferenceEquals(left, current.left) &&
        current.icons.TryGetValue(InvSlotType.RightHand, out var right) && ReferenceEquals(right, current.right) &&
        TextureStore.Valid(left.Texture) && TextureStore.Valid(right.Texture) && TextureStore.Valid(current.slot.Texture);

    internal void Commit()
    {
        var before = Inventory.slotSpriteSmall;
        var prior = CharacterInventory.limbSlotIcons;
        var priorLease = current;
        try
        {
            Inventory.slotSpriteSmall = slot;
            CharacterInventory.limbSlotIcons = icons;
            current = this;
            if (!Ready) throw new AssetFault("Движок не принял спрайт инвентаря.", true);
            ReplaceVisible(before, slot);
        }
        catch
        {
            Inventory.slotSpriteSmall = before;
            CharacterInventory.limbSlotIcons = prior;
            current = priorLease;
            ReplaceVisible(slot, before);
            throw;
        }
    }

    internal static void Release()
    {
        var lease = current;
        current = null;
        if (lease == null) return;
        if (ReferenceEquals(Inventory.slotSpriteSmall, lease.slot)) Inventory.slotSpriteSmall = lease.original;
        if (ReferenceEquals(CharacterInventory.limbSlotIcons, lease.icons)) CharacterInventory.limbSlotIcons = lease.previous;
        ReplaceVisible(lease.slot, Inventory.slotSpriteSmall);
    }

    private static void ReplaceVisible(Sprite from, Sprite to)
    {
        if (from == null || ReferenceEquals(from, to)) return;
        foreach (var actor in Character.CharacterList) Replace(actor.Inventory?.visualSlots, from, to);
        foreach (var item in Item.ItemList) Replace(item.OwnInventory?.visualSlots, from, to);
    }

    private static void Replace(VisualSlot[] slots, Sprite from, Sprite to)
    {
        if (slots == null) return;
        foreach (var visual in slots)
            if (visual != null && ReferenceEquals(visual.SlotSprite, from)) visual.SlotSprite = to;
    }
}
