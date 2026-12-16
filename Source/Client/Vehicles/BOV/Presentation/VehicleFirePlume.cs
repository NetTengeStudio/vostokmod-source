using System;
using Barotrauma;
using Vostok.Vehicles.Effects;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal struct VehicleFirePlume
{
    private FxCompositions.FireState state;
    private float steamClock;
    internal void Update(Item owner, Vector2 source, Vector2 inherited, Vector2 up, bool rack, float dt, float severity)
    {
        if (!float.IsFinite(dt) || dt <= 0) return;
        float heat = (rack ? 1.3f : 1) * Math.Clamp(severity, .7f, 1.4f);
        VehicleVfx.SustainFireLight(owner, source + up * 18, heat);
        if (owner.InWater)
        {
            steamClock += MathF.Min(dt, .1f);
            if (steamClock >= .1f) { steamClock %= .1f; VehicleFx.Native("bovexhauststeam", source, inherited + up * 30); }
            return;
        }
        steamClock = 0;
        FxCompositions.SectionFire(VehicleFx.Emitter, ref state, source, up, inherited, heat, .8f, dt, !rack);
    }
}
