using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal static class RadarCue
{
    internal static int Select(RadarState radar, Vector2 origin, float line, float gate)
    {
        int selected = -1;
        float nearest = gate;
        for (int i = 0; i < radar.Count; i++)
        {
            ref readonly RadarTrack track = ref radar.Tracks[i];
            if (track.Status != RadarTrackStatus.Confirmed) continue;
            Vector2 delta = track.Position - origin;
            if (!(delta.LengthSquared() > 1e-8f)) continue;
            float error = MathF.Abs(MathHelper.WrapAngle(MathF.Atan2(delta.Y, delta.X) - line));
            if (error > nearest || error == nearest && selected >= 0 && track.Id > radar.Tracks[selected].Id) continue;
            nearest = error; selected = i;
        }
        return selected;
    }

    internal static float SearchAngle(in RadarTrack track, Vector2 origin, float age, float scanSeconds, float angularNoise)
    {
        Vector2 delta = track.Position - origin;
        float raster = angularNoise * 3f * MathF.Sin(MathHelper.TwoPi * age / scanSeconds);
        return MathHelper.WrapAngle(MathF.Atan2(delta.Y, delta.X) + raster);
    }

    internal static float LineRate(in RadarTrack track, Vector2 origin, Vector2 originVelocity)
    {
        Vector2 delta = track.Position - origin, relative = track.Velocity - originVelocity;
        float rangeSquared = delta.LengthSquared();
        return rangeSquared > 1e-8f ? (delta.X * relative.Y - delta.Y * relative.X) / rangeSquared : 0f;
    }
}
