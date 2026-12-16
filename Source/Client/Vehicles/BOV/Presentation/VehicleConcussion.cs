using System;
using Barotrauma;
using Barotrauma.Sounds;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleConcussion
{
    private const float VisualDecay = 1.2f, DeafSeconds = 7f, RingingGain = .3f, VisualScale = .55f, DeafScale = .5f;
    private static float level, deaf;
    private static double stamp, deafStamp;
    private static SoundChannel ringing;
    private static float ringingGain;

    internal static float Level => MathF.Min(1f, Decayed() + Deafness * .1f) * VisualScale * VehicleClientSettings.FlashStrength;

    private static float Decayed()
    {
        float remaining = 1f - (float)Math.Max(0, Timing.TotalTime - stamp) / VisualDecay;
        return remaining > 0f ? level * remaining * remaining : 0f;
    }

    internal static float Deafness
    {
        get
        {
            float remaining = 1f - (float)Math.Max(0, Timing.TotalTime - deafStamp) / DeafSeconds;
            return remaining > 0f ? deaf * remaining * MathF.Sqrt(remaining) : 0f;
        }
    }

    internal static float Hearing => 1f - .45f * Deafness;

    internal const float GlareReference = 700f;
    internal static uint GlareRevision { get; private set; }
    internal static float GlareWeight { get; private set; }
    internal static Vector2 GlarePosition { get; private set; }

    internal static void Record(Vector2 position, VehicleCosmeticEventKind kind, float strength)
    {
        float range, weight, deafWeight, light;
        switch (kind)
        {
            case VehicleCosmeticEventKind.Destruction: range = 4200f; weight = 1.1f; deafWeight = 1.1f; light = 1.6f; break;
            case VehicleCosmeticEventKind.Explosion or VehicleCosmeticEventKind.ShellBurst: range = 2600f; weight = .55f + strength * .45f; deafWeight = .45f + strength * .75f; light = .7f + strength * .9f; break;
            case VehicleCosmeticEventKind.AmmunitionDetonation: range = 3200f; weight = 1.2f; deafWeight = 1.2f; light = 1.8f; break;
            case VehicleCosmeticEventKind.Penetration: range = 600f; weight = .35f * strength; deafWeight = .3f * strength; light = .35f * strength; break;
            case VehicleCosmeticEventKind.Shot: range = 900f; weight = .05f + .1f * strength; deafWeight = .05f + .1f * strength; light = .1f + .15f * strength; break;
            default: return;
        }
        Vector2 listener = GameMain.GameScreen.Cam.WorldViewCenter;
        if (float.IsFinite(light) && light > 0f && float.IsFinite(position.X) && float.IsFinite(position.Y))
        {
            GlareWeight = light * MathF.Sqrt(MathF.Max(0f, VehicleBlastField.Transmission(position, listener)));
            GlarePosition = position;
            GlareRevision++;
        }
        float falloff = VehicleBallistics.ExplosionFalloff(Vector2.Distance(listener, position), range);
        if (falloff <= 0f) return;
        float shelter = kind == VehicleCosmeticEventKind.Shot ? 1f : MathF.Max(.06f, MathF.Sqrt(VehicleBlastField.Transmission(position, listener)));
        if (VehicleCabinAcoustics.Sealed && VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item seated, out _) &&
            Vector2.DistanceSquared(seated.WorldPosition, position) > 450f * 450f) shelter = .4f;
        level = MathF.Min(1f, Decayed() + falloff * weight * shelter);
        stamp = Timing.TotalTime;
        float gain = falloff * deafWeight * shelter * DeafScale;
        deaf = MathF.Min(1f, Deafness + gain);
        deafStamp = Timing.TotalTime;
    }

    internal static void Update(float dt)
    {
        float deafness = Deafness;
        float target = deafness * deafness > .002f ? RingingGain * MathF.Min(1f, deafness * 1.4f) : 0f;
        ringingGain += (target - ringingGain) * (1f - MathF.Exp(-dt * (target > ringingGain ? 14f : 2.2f)));
        if (ringingGain < .004f && target == 0f) { Stop(); return; }
        Vector2 position = GameMain.GameScreen.Cam.WorldViewCenter;
        if (ringing is not { IsPlaying: true })
        {
            ringing?.Dispose();
            ringing = VehicleImpactAudio.PlayUi(VehicleImpactAudio.Tinnitus, position, ringingGain);
            if (ringing == null) return;
            ringing.Looping = true;
        }
        ringing.Position = new Vector3(position, 0);
        ringing.Gain = ringingGain * VehicleImpactAudio.GainFor(VehicleImpactAudio.Tinnitus) * VehicleClientSettings.EnvironmentVolume;
    }

    private static void Stop() { ringing?.Dispose(); ringing = null; ringingGain = 0; }

    internal static void Reset() { level = 0f; stamp = 0; deaf = 0; deafStamp = 0; GlareWeight = 0f; GlarePosition = Vector2.Zero; GlareRevision = 0; Stop(); }
}
