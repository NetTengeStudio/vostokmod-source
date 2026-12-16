using System;

namespace Vostok.Vehicles.Core;

internal static class VehicleAcoustics
{
    internal static float SoundSpeed => 343f * 100f * VehicleWorldScale.Speed;

    internal static double Delay(float distance, double limit = 5.0) => Math.Min(limit, Math.Max(0f, distance) / SoundSpeed);

    internal static void Crossfade(float distance, float closeEnd, float farStart, out float close, out float far)
    {
        float t = Math.Clamp((distance - closeEnd) / MathF.Max(1f, farStart - closeEnd), 0f, 1f);
        close = MathF.Cos(t * MathF.PI * .5f); far = MathF.Sin(t * MathF.PI * .5f);
    }

    internal static float Spreading(float distance, float reference = 800f, float exponent = .62f) =>
        distance <= reference ? 1f : MathF.Pow(reference / distance, exponent);

    internal static float Doppler(float towardListener) =>
        Math.Clamp(SoundSpeed / MathF.Max(SoundSpeed * .35f, SoundSpeed - towardListener), .6f, 1.7f);

    internal static float DopplerMetres(float source, float listener, float soundSpeed) =>
        MathF.Max(soundSpeed * .01f, soundSpeed - listener) / MathF.Max(soundSpeed * .01f, soundSpeed - source);
}
