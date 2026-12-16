#if CLIENT
using System;
using Barotrauma;

namespace Vostok.Vehicles.Input;

internal static class VehicleNetworkTiming
{
    internal static float OneWayDelay =>
        GameMain.Client is { } client && client.Ping.TryUnwrap(out int ping) ? Math.Clamp(ping * .0005f, 0f, .5f) : .05f;
}
#endif
