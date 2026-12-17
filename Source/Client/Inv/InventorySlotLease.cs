using System;
using Barotrauma;
using Microsoft.Xna.Framework;
using Vostok.Core;

namespace Vostok.Inv {
    internal sealed class InventorySlotLease : IDisposable {
        private readonly ItemInventory inventory;
        private readonly VisualSlot[] slots;
        private VisualSlot[] previousSlots;
        private bool previousSubInventory;

        internal InventorySlotLease(ItemInventory inventory) {
            this.inventory = inventory;
            previousSlots = inventory.visualSlots;
            previousSubInventory = inventory.isSubInventory;
            slots = new VisualSlot[inventory.Capacity];
            for (int i = 0; i < slots.Length; i++) { slots[i] = new VisualSlot(Rectangle.Empty); }
            inventory.visualSlots = slots;
            inventory.isSubInventory = true;
            ClearSelection();
        }

        internal void Bind() {
            if (ReferenceEquals(inventory.visualSlots, slots)) { return; }
            previousSlots = inventory.visualSlots;
            previousSubInventory = inventory.isSubInventory;
            inventory.visualSlots = slots;
            inventory.isSubInventory = true;
            ClearSelection();
        }

        private void ClearSelection() {
            if (ReferenceEquals(Inventory.SelectedSlot?.ParentInventory, inventory) ||
                ReferenceEquals(Inventory.SelectedSlot?.Inventory, inventory)) { Inventory.selectedSlot = null; }
        }

        public void Dispose() {
            if (!ReferenceEquals(inventory.visualSlots, slots)) return;
            ClearSelection();
            Inventory.highlightedSubInventorySlots.RemoveWhere(reference => ReferenceEquals(reference.Inventory, inventory));
            inventory.visualSlots = previousSlots;
            inventory.isSubInventory = previousSubInventory;
        }
    }
}
