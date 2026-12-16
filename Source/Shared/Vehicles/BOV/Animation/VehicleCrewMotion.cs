using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal static class VehicleCrewMotion
{
    internal static Vector2 ReloadHand(float progress, Vector2 grip, Vector2 cover, Vector2 ammunition, Vector2 feed)
    {
        if (progress < .18f) return Vector2.Lerp(grip, cover, VehicleClimbMotion.Phase(progress, 0, .18f));
        if (progress < .36f) return VehicleClimbMotion.Swing(cover, ammunition, (progress - .18f) / .18f, .05f);
        if (progress < .64f) return VehicleClimbMotion.Swing(ammunition, feed, (progress - .36f) / .28f, .08f);
        if (progress < .80f) return Vector2.Lerp(feed, cover, VehicleClimbMotion.Phase(progress, .64f, .80f));
        return Vector2.Lerp(cover, grip, VehicleClimbMotion.Phase(progress, .80f, 1));
    }
}
