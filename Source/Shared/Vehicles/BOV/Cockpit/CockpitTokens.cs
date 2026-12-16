using System;
using System.Runtime.CompilerServices;

namespace Vostok.Vehicles.Cockpit;

internal enum CockpitInk : byte
{
    Panel, PanelEdge, Bezel, Key, KeyLit, Glass, GlassEdge, Ink, Dim, Faint, Normal, Caution, Warning, Advisory, Selected,
    Sky, Ground, Symbol, SymbolDim, Shadow, Needle, Face, Count
}

internal enum CockpitLight : byte { Day, Night, Nvg, Count }

internal enum CockpitType : byte { Caption, Label, Value, Large, Huge, Count }

internal static class CockpitTokens
{
    internal const float Grid = 4f, Gutter = 8f, Stroke = 1.5f, Hairline = 1f, Bold = 2.5f, Corner = 6f;
    internal const float SafeMargin = .025f, DesignHeight = 1080f, MinimumUnit = .5f, MaximumUnit = 3f;
    internal const float PageSwapSeconds = .14f, FlashHz = 2.5f, KeyPressSeconds = .12f, HoverSeconds = .08f, PowerFadeSeconds = .9f, PowerWarmSeconds = 1.6f;
    internal const float WarningRepeatSeconds = 3f, CautionRepeatSeconds = 0f, VoiceGapSeconds = .35f;

    private static readonly float[] TypeSizes = [9f, 11f, 14f, 20f, 30f];

    private static readonly uint[] Palette =
    [
        0xFF283426, 0xFF485846, 0xFF1A2118, 0xFF364234, 0xFF566854, 0xF00A1008, 0xFF22301E, 0xFFE4EEEC, 0xFF8FA3A6, 0xFF4E5F63,
        0xFF6EE08C, 0xFF4CBEFF, 0xFF4E50FF, 0xFFE5D25C, 0xFFE5D25C, 0xFF9B6A2E, 0xFF2E4A6B, 0xFF7CFF9A, 0xFF4CA866, 0xC0000000,
        0xFFF2F2F2, 0xFF10140E,

        0xFF151B14, 0xFF262E24, 0xFF0D100C, 0xFF1C231B, 0xFF303A2E, 0xF8040904, 0xFF141C12, 0xFFA9B7B5, 0xFF63727A, 0xFF34404A,
        0xFF4FA866, 0xFF3289C2, 0xFF5056EE, 0xFFA89A44, 0xFFA89A44, 0xFF5E4220, 0xFF1C2E42, 0xFF5CC074, 0xFF377A4B, 0xD0000000,
        0xFFB5B5B5, 0xFF0A0D09,

        0xFF0E120F, 0xFF1C241E, 0xFF090C0A, 0xFF151B16, 0xFF223026, 0xFA020503, 0xFF0F1A12, 0xFF8CE6A0, 0xFF4E9A63, 0xFF2D5A3A,
        0xFF79F08F, 0xFF5BD6B4, 0xFF5EA6E8, 0xFF7CF0C8, 0xFF7CF0C8, 0xFF1A3324, 0xFF0E2416, 0xFF8CFFA8, 0xFF3E8C55, 0xE0000000,
        0xFF9CF2AE, 0xFF050906
    ];

    static CockpitTokens()
    {
        if (Palette.Length != (int)CockpitLight.Count * (int)CockpitInk.Count || TypeSizes.Length != (int)CockpitType.Count)
            throw new InvalidOperationException("Cockpit token tables do not match their enumerations");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Packed(CockpitLight light, CockpitInk ink) => Palette[(int)light * (int)CockpitInk.Count + (int)ink];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Size(CockpitType type) => TypeSizes[(int)type];

    internal static float Contrast(CockpitLight light, CockpitInk foreground, CockpitInk background) =>
        ContrastRatio(Luminance(Packed(light, foreground)), Luminance(Packed(light, background)));

    internal static float Luminance(uint abgr)
    {
        float r = Linear(abgr & 0xff), g = Linear(abgr >> 8 & 0xff), b = Linear(abgr >> 16 & 0xff);
        return .2126f * r + .7152f * g + .0722f * b;
    }

    internal static float ContrastRatio(float a, float b) => (MathF.Max(a, b) + .05f) / (MathF.Min(a, b) + .05f);

    private static float Linear(uint channel)
    {
        float c = channel / 255f;
        return c <= .04045f ? c / 12.92f : MathF.Pow((c + .055f) / 1.055f, 2.4f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float EaseOut(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        float u = 1f - t;
        return 1f - u * u * u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool FlashOn(double clock) => clock * FlashHz - Math.Floor(clock * FlashHz) < .5;
}
