using Barotrauma;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal struct VehicleEffectController
{
    private VehicleExhaust exhaust;
    private VehicleTrackEffects tracks;
    private VehicleDamageEffects damage;
    private VehicleCookoffEffects cookoff;
    private RotorcraftEffects rotor;
    private Vostok.Vehicles.Physics.VostokVehicleComponent tracked;
    // Item.Update routes a zero-condition vehicle through UpdateBroken.
    // Keep only the wreck emitter alive, without running exhaust or traction.
    internal void UpdateWreck(Item item, float dt)
    {
        if (item is not { Removed: false, body: { Enabled: true } } || !(dt > 0) || !float.IsFinite(dt)) return;
        if (GameMain.GameScreen?.Cam is not { } camera ||
            Vector2.DistanceSquared(camera.Position, item.WorldPosition) > 9000 * 9000) return;
        tracked ??= item.GetComponent<Vostok.Vehicles.Physics.VostokVehicleComponent>();
        if (tracked != null) damage.UpdateWreck(item, tracked, System.MathF.Min(dt, .2f));
    }

    internal void Update(Item item, in TrackVisualMotion motion, float dt)
    {
        if (item is not { Removed: false, body: { Enabled: true } } || !float.IsFinite(dt) || dt <= 0) return;
        Vector2 view = GameMain.GameScreen?.Cam is { } cam ? cam.Position : (GameMain.SoundManager?.ListenerPosition is { } listener ? new Vector2(listener.X, listener.Y) : item.WorldPosition);
        bool visible = GameMain.ParticleManager != null && Vector2.DistanceSquared(view, item.WorldPosition) <= 9000 * 9000;
        tracked ??= item.GetComponent<Vostok.Vehicles.Physics.VostokVehicleComponent>();
        if (tracked != null) cookoff.Update(item, tracked, dt, visible);
        if (!visible) return;
        damage.Update(item, dt);
        if (tracked?.Rotor is { } runtime) { rotor.Update(item, tracked, runtime, dt); return; }
        tracks.Update(item, in motion, dt);
        exhaust.Update(item, motion.EngineLoad, motion.EngineRpm, dt);
    }
}
