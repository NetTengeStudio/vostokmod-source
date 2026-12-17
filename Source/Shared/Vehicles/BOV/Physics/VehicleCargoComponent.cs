using Barotrauma;
using Barotrauma.Items.Components;

namespace Vostok.Vehicles.Physics;

public sealed class VostokVehicleCargoComponent : ItemContainer
{
    public VostokVehicleCargoComponent(Item item, ContentXElement element) : base(item, element) { name = "VehicleCargoComponent"; }

    public override bool Select(Character character) => VehicleCargoAccess.CanOpen(character, item) && base.Select(character);

#if CLIENT
    public override void UpdateHUDComponentSpecific(Character character, float deltaTime, Camera cam)
    {
        DrawInventory = character?.SelectedItem == item && VehicleCargoAccess.CanOpen(character, item);
        if (DrawInventory) base.UpdateHUDComponentSpecific(character, deltaTime, cam);
    }
#endif
}
