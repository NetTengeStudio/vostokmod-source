namespace Vostok.Vehicles;

internal enum VehicleCrewView : byte { None, Driver, GunnerSight, CommanderSight, CommanderExposed, Cockpit, RoadCabin }

internal static class VehicleCrewViews
{
    internal static VehicleCrewView For(bool rotorcraft, int role, bool exposed, int opticMode) => rotorcraft
        ? role == 1 && opticMode != 0 ? VehicleCrewView.GunnerSight : VehicleCrewView.Cockpit
        : role switch
        {
            1 => VehicleCrewView.GunnerSight,
            2 => exposed ? VehicleCrewView.CommanderExposed : VehicleCrewView.CommanderSight,
            _ => VehicleCrewView.Driver
        };

    internal static bool Sighted(VehicleCrewView view) => view is VehicleCrewView.Driver or VehicleCrewView.GunnerSight or VehicleCrewView.CommanderSight;

    internal static float ShaderMode(VehicleCrewView view) => view switch
    {
        VehicleCrewView.GunnerSight => 1f,
        VehicleCrewView.CommanderSight => 2f,
        _ => 0f
    };
}
