using Barotrauma;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Service;

internal static class VehicleServiceTrace
{
    internal static void Log(string channel, string message) => Vostok.Core.ModLog.Message($"BOV_{channel} {message}", Color.LightGray);

    internal static void Denied(Character worker, string channel, string reason, string text)
    {
        Vostok.Core.ModLog.Message($"BOV_{channel} denied: {reason}", Color.Orange);
#if CLIENT
        if (text != null && worker != null && worker == Character.Controlled) GUI.AddMessage(text, Color.Orange, 3f, false);
#endif
    }
}
