using System;

namespace Vostok.Vehicles.Damage;

internal enum BreachKind : byte { None, Spall, Perforation }

internal static class ContactBreach
{
    internal const float PerforationPerCubeRoot = 22f, SpallPerCubeRoot = 65f;
    internal const float ShellEfficiency = .65f;

    internal static float PerforationMm(float tntKg) => PerforationPerCubeRoot * ShellEfficiency * MathF.Cbrt(MathF.Max(0f, tntKg));
    internal static float SpallMm(float tntKg) => SpallPerCubeRoot * ShellEfficiency * MathF.Cbrt(MathF.Max(0f, tntKg));

    internal static BreachKind Evaluate(float tntKg, float plateMm, out float severity)
    {
        severity = 0f;
        if (!(tntKg > 0f) || !float.IsFinite(plateMm) || plateMm <= 0f) return BreachKind.None;
        float perforation = PerforationMm(tntKg), spall = SpallMm(tntKg);
        if (plateMm <= perforation) { severity = Math.Clamp(1f - plateMm / perforation, 0f, 1f); return BreachKind.Perforation; }
        if (plateMm >= spall) return BreachKind.None;
        severity = Math.Clamp((spall - plateMm) / (spall - perforation), 0f, 1f);
        return BreachKind.Spall;
    }
}
