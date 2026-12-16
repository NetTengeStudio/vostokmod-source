using System;

namespace Vostok.Weather;

public enum FloorKind : byte { Unknown, Metal, Snow, DeepSnow }

public static class FloorMaterial
{
    public const string MetalTag = "vostok_floor_metal", SnowTag = "vostok_floor_snow";
    public const string LegacyMetalTag = "scpitd_floor_metal", LegacySnowTag = "scpitd_floor_snow";
    public const float SweepReach = .35f;

    public static bool IsMetalTag(string tag) =>
        string.Equals(tag, MetalTag, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(tag, LegacyMetalTag, StringComparison.OrdinalIgnoreCase);

    public static bool IsSnowTag(string tag) =>
        string.Equals(tag, SnowTag, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(tag, LegacySnowTag, StringComparison.OrdinalIgnoreCase);

    public static FloorKind Resolve(bool metalTag, bool snowTag, SnowContact contact, bool interior)
    {
        if (contact == SnowContact.Deep) return FloorKind.DeepSnow;
        if (contact == SnowContact.Dusting || contact == SnowContact.Packed || contact == SnowContact.Loose) return FloorKind.Snow;
        if (metalTag || snowTag) return FloorKind.Metal;
        return FloorKind.Unknown;
    }
}
