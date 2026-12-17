using System;
using Barotrauma;
using Barotrauma.Sounds;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleCabinAmbience
{
    private const float SealedGain = .9f, OpenGain = .35f, RunningBoost = .7f;
    private static SoundChannel hum;
    private static float gain;

    internal static void Update(float dt)
    {
        float target = 0f, pitch = 1f;
        Vector2 position = Vector2.Zero;
        if (Character.Controlled is { IsDead: false } listener &&
            VostokVehicleRiderComponent.TryGetSeat(listener, out Item vehicle, out _) && !VostokVehicleRiderComponent.Exposed(listener) &&
            vehicle.GetComponent<VostokVehicleComponent>() is { } tracked)
        {
            bool running = tracked.Ignition.Manual ? tracked.Ignition.State == VehicleIgnitionState.Running : tracked.IgnitionOn;
            target = (VehicleCabinAcoustics.Sealed ? SealedGain : OpenGain) * (running ? 1f + RunningBoost : 1f) *
                VehicleClientSettings.EnvironmentVolume * VehicleCabinAcoustics.Listener.Hearing;
            pitch = running ? .92f + .2f * Math.Clamp(MathF.Abs(vehicle.body?.LinearVelocity.X ?? 0) / 10f, 0f, 1f) : .85f;
            position = listener.WorldPosition;
        }
        gain += (target - gain) * (1f - MathF.Exp(-dt * 4f));
        if (gain < .002f && target == 0f) { Stop(); return; }
        if (hum is not { IsPlaying: true })
        {
            hum?.Dispose();
            hum = VehicleImpactAudio.PlayUi(VehicleImpactAudio.CabinHum, position, gain);
            if (hum == null) return;
            hum.Looping = true;
        }
        hum.Position = new Vector3(position, 0);
        hum.Gain = gain * VehicleImpactAudio.GainFor(VehicleImpactAudio.CabinHum);
        hum.FrequencyMultiplier = pitch;
    }

    internal static void Stop()
    {
        hum?.Dispose();
        hum = null;
        gain = 0f;
    }
}
