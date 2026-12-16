namespace Vostok.Vehicles.Core;

internal static class VehicleSeats
{
    internal const int Stations = 3, MinimumCrew = 2, Max = 32;
    internal static bool IsTroop(VehicleSeatRole role, int seat) => role == VehicleSeatRole.Passenger && seat >= MinimumCrew;
    internal const byte Exit = 254, Deck = 255;
}
