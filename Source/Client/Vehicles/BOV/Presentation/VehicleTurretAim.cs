using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleTurretAim
{
    internal static bool TrySample(Item item, Controller controller, out sbyte aim)
    {
        aim = 0;
        if (VehicleUiInput.PointerBlocked || !VehicleInputSampler.TrySample(item, controller, out _, out _) ||
            item?.body == null || Screen.Selected?.Cam == null)
        {
            return false;
        }

        Vector2 target = VehicleOptics.ScreenToWorld(Screen.Selected.Cam, VehicleOptics.LocalVehicleId == item.ID
            ? VehicleOptics.AimCenter : PlayerInput.MousePosition);
        if (!float.IsFinite(target.X) || !float.IsFinite(target.Y)) { return false; }
        float elevation = Core.VehicleGeometry.For(item).Gun.ElevationToTarget(item, target);
        aim = Core.VehicleGeometry.For(item).Gun.AimFromElevation(elevation);
        return true;
    }
}
