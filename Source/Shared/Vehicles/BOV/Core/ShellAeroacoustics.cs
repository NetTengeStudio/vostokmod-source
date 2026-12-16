using System;

namespace Vostok.Vehicles.Core;

internal static class ShellAeroacoustics
{
    internal const float Strouhal = .2f;
    internal const float RumblePeakHz = 550f, WhooshPeakHz = 1100f;
    internal const float HeavyCalibreMetres = .14f;
    private const float ReferenceSpeed = 600f, ReferenceCalibre = .152f;
    internal const float MinimumPitch = .45f, MaximumPitch = 2.4f;

    internal static bool Heavy(float calibreMetres) => calibreMetres >= HeavyCalibreMetres;

    internal static float PeakHz(float calibreMetres, float speed) => Strouhal * MathF.Max(0, speed) / MathF.Max(.01f, calibreMetres);

    internal static float Pitch(float calibreMetres, float speed) =>
        Math.Clamp(PeakHz(calibreMetres, speed) / (Heavy(calibreMetres) ? RumblePeakHz : WhooshPeakHz), MinimumPitch, MaximumPitch);

    internal static float Loudness(float calibreMetres, float speed)
    {
        float u = MathF.Max(0, speed) / ReferenceSpeed;
        return Math.Clamp(u * u * u * (calibreMetres / ReferenceCalibre), .15f, 1.6f);
    }
}
