using System;
using Vostok.Core;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    // All masses and volumes in the field are per metre of transverse span.
    // Work, on the other hand, is charged for the actual width of the blade.
    internal SnowPayload CutBlade(int support, Vec2 start, Vec2 end, Vec2 target,
        float depth, float lift, double massRoom, ref double joules, out float fractured)
    {
        using var entry = Journal?.Capture(SnowOp.Blade,target,.18f,0f,[support,start.X,start.Y,end.X,end.Y,depth,lift],massRoom,joules);
        fractured = 0;
        if ((uint)support >= (uint)Count || !Supported(support) || depth <= 0 ||
            massRoom <= 0 || joules <= 0 || !double.IsFinite(start.X + start.Y + end.X + end.Y +
            target.X + target.Y + depth + lift + massRoom + joules)) return default;
        ref readonly var ch = ref Topology.Chains[Topology.Nodes[support].ChainId];
        const float reach = .5f * VostokSnowShovel.Bite, edge = .073f;
        int left = Math.Max(0, Topology.BinarySearchChainX(in ch, target.X - reach) - 1);
        int right = Math.Min(ch.NodeCount - 1, Topology.BinarySearchChainX(in ch, target.X + reach) + 1);
        float dx = end.X - start.X;
        SnowPayload removed = default;
        float maxCutDepth = 0f;
        int cutFirst = right + 1, cutLast = left - 1;
        Span<Vec2> before = Journal != null && right - left < 128 ? stackalloc Vec2[right - left + 1] : [];
        for (int k = 0; k < before.Length; k++)
        {
            int i = ch.NodeStart + left + k;
            before[k] = new Vec2(HBack[i], HTread[i]);
        }
        for (int step = 0; step <= right - left; step++)
        {
            int k = dx >= 0 ? left + step : right - step;
            int idx = ch.NodeStart + k;
            if (!Supported(idx) || HBack[idx] < MinRenderDepth) continue;
            ref readonly var n = ref Topology.Nodes[idx];
            float along = MathF.Abs(dx) < 1e-5f ? 1f : Math.Clamp((n.X - start.X) / dx, 0, 1);
            Vec2 tip = Vec2.Lerp(start, end, along);
            float contact = MathF.Abs(n.X - tip.X);
            float shoulder = MathF.Abs(n.X - target.X);
            if (contact >= edge || shoulder >= reach) continue;
            // Cut to the swept steel surface, never subtract a new depth on
            // each simulation tick. The two lips have a short bevel.
            float u = shoulder / reach;
            float bevel = (1 - .34f * u * u) * QuinticFade((u - .38f) / .62f);
            float plunge = Math.Clamp(target.Y - tip.Y, 0, depth) * bevel *
                QuinticFade((contact - .032f) / (edge - .032f));
            if (plunge < .001f) continue;
            float floor = MathF.Max(0, (target.Y - plunge - n.GroundY) * n.NormalY);
            float cutBack = MathF.Max(0, HBack[idx] - floor);
            float cutTread = MathF.Max(0, HTread[idx] - floor);
            double volume = .5 * (cutBack + cutTread) * n.ArcWidth;
            if (volume < 1e-8) continue;
            float rho = Density[idx];
            float bond = MathF.Max(Crust[idx], ActiveCompaction[idx]);
            double specific = SnowPhysics.ExcavationWorkDensity(rho, plunge, MathF.Max(.15f, lift),
                SnowMaterial.Cohesion(rho, bond), Config?.Repose ?? SnowMaterial.ReposeTangent)
                * VostokSnowShovel.BladeSpan;
            double room = Math.Min(massRoom - removed.Mass, joules * rho / specific);
            if (room < 1e-5) break;
            double fullMass = MassShare(idx, volume);
            if (fullMass <= 1e-12) continue;
            double frac = Math.Min(1.0, room / fullMass);
            double dBack = Math.Max(0.0, HBack[idx] - frac * cutBack);
            double dTread = Math.Max(0.0, HTread[idx] - frac * cutTread);
            float back = (float)Math.Min(HBack[idx], dBack);
            float tread = (float)Math.Min(HTread[idx], dTread);
            // Pure double-precision mass accounting (no MathF.BitIncrement hacks): clamp dm strictly to remaining room.
            double swept = 0.5 * ((HBack[idx] - back) + (HTread[idx] - tread)) * n.ArcWidth;
            if (swept <= 0.0) continue;
            double dm = Math.Min(room, MassShare(idx, swept));
            if (dm <= 0.0) continue;
            removed.Add(new SnowPayload { Volume = swept, Mass = dm, Stain = Stain[idx] });
            joules -= swept * specific;
            fractured = MathF.Max(fractured, MathF.Max(bond, SnowMaterial.CompactionMetric(rho)));
            float oldB = HBack[idx], oldT = HTread[idx];
            Withdraw(idx, back, tread, dm);
            float actualCut = MathF.Max(oldB - HBack[idx], oldT - HTread[idx]);
            if (actualCut > maxCutDepth) maxCutDepth = actualCut;
            cutFirst = Math.Min(cutFirst, k);
            cutLast = Math.Max(cutLast, k);
#if SNOW_RD
            SnowMutationTrace.Record(idx, SnowMutationSource.Shovel, oldB, HBack[idx], oldT, HTread[idx], -dm);
#endif
            Crust[idx] *= (float)(1.0 - frac);
            if (back < MinRenderDepth) Stain[idx] = ActiveCompaction[idx] = 0;
            MarkDirty(idx, isContact: true, queueSlump: true);
        }
        SettleExcavation(in ch, cutFirst, cutLast, maxCutDepth);
        if (!before.IsEmpty && cutLast >= cutFirst)
        {
            float settledDepth = 0;
            for (int k = cutFirst; k <= cutLast; k++)
            {
                int i = ch.NodeStart + k;
                Vec2 old = before[k - left];
                settledDepth = MathF.Max(settledDepth, MathF.Max(old.X - HBack[i], old.Y - HTread[i]));
            }
            if (settledDepth > 0) Journal?.SetActualDepth(settledDepth);
        }
        return removed;
    }
}
