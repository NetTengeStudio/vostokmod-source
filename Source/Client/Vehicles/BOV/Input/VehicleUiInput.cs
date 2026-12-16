using Barotrauma;

namespace Vostok.Vehicles;

internal enum VehicleUiMode : byte { World, Modal, TextEntry, Console }

internal static class VehicleUiInput
{
    internal static VehicleUiMode Mode => DebugConsole.IsOpen ? VehicleUiMode.Console :
        GUI.InputBlockingMenuOpen || VehicleFireComputer.IsOpen ? VehicleUiMode.Modal :
        GUI.KeyboardDispatcher.Subscriber != null ? VehicleUiMode.TextEntry : VehicleUiMode.World;
    internal static bool KeyboardBlocked => Screen.Selected != GameMain.GameScreen || Mode != VehicleUiMode.World;
    internal static bool PointerBlocked => KeyboardBlocked || VehicleCockpitInput.Cursor || GUI.MouseOn != null || Inventory.IsMouseOnInventory;
}
