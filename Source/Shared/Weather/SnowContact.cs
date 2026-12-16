using System;
using System.Runtime.CompilerServices;

namespace Vostok.Weather;

public enum SnowContact : byte { None, Dusting, Loose, Packed, Deep }

public readonly struct SnowFooting
{
    public readonly float Depth, Compaction, Fresh, Sinkage;
    public readonly SnowContact Contact;
    public SnowFooting(float depth, float compaction, float fresh, float sinkage)
    { Depth = depth; Compaction = compaction; Fresh = fresh; Sinkage = sinkage; Contact = SnowContactModel.Classify(depth, compaction, fresh); }
    public static readonly SnowFooting Bare = default;
}

public static class SnowContactModel
{
    public const float DustingDepth = .012f, LooseDepth = .08f, DeepDepth = .28f, SoftLayer = .12f, PackedCompaction = .55f, FootAbove = .3f, FootBelow = .45f;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SnowContact Classify(float depth, float compaction, float fresh)
    {
        if (!(depth >= DustingDepth)) return SnowContact.None;
        if (depth < LooseDepth) return SnowContact.Dusting;
        if (Math.Clamp(fresh, 0f, depth) >= SoftLayer || depth >= DeepDepth && compaction < PackedCompaction) return SnowContact.Deep;
        return compaction >= PackedCompaction ? SnowContact.Packed : SnowContact.Loose;
    }
}

/// <summary>Dry snow in transit, per metre of out-of-plane width.</summary>
public struct SnowPayload
{
    public double Mass, Volume;
    public float Stain;
    public readonly float Density => Volume > 0 ? (float)(Mass / Volume) : Snow.SnowMaterial.FreshDensity;

    internal SnowPayload TakeVolume(double volume)
    {
        if (volume <= 0 || Volume <= 0) return default;
        if (volume >= Volume) { SnowPayload all = this; this = default; return all; }

        var part = new SnowPayload { Mass = Mass * (volume / Volume), Volume = volume, Stain = Stain };
        Mass -= part.Mass;
        Volume -= part.Volume;
        return part;
    }

    public void Add(in SnowPayload other)
    {
        if (!(other.Mass > 0)) return;
        double total = Mass + other.Mass;
        Stain = (float)((Stain * Mass + other.Stain * other.Mass) / total);
        Mass = total;
        Volume += other.Volume;
    }
}
