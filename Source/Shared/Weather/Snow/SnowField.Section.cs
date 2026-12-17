using System;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    // Build the initial accumulation envelope BEFORE accepting the mass budget.
    // Includes hard zeroes (sky blockers, underpasses) introduced after the
    // equilibrium filter. No mass can be clipped by this path during simulation.
    private void SeedEnvelope(int first,int count)
    {
        int end=first+count;
        // Unretained snow does not initialize on near-vertical faces.
        for(int i=first;i<end;i++)
            if(MathF.Abs(Topology.Nodes[i].Slope)>1.55f) SeedColumn(i,0,0,Density[i]);
        for(int i=first+1;i<end;i++) SeedShoulder(i,i-1);
        for(int i=end-2;i>=first;i--) SeedShoulder(i,i+1);
    }

    private void SeedShoulder(int i,int j)
    {
        ref readonly var n=ref Topology.Nodes[i];
        if (!Supported(i) || !Supported(j)) return;
        float cap=Depth(j)+.29f*MathF.Abs(n.X-Topology.Nodes[j].X);
        if(Depth(i)>cap) SeedColumn(i,cap*n.NormalY,cap*n.NormalY,Density[i]);
    }

    // Each face belongs to its left node. A wide stencil can move snow
    // through an intervening ridge, closed gate or compressed contact.
    private float RimSupport(int receiver)
    {
        // The depression of the rear lip is part of the compacted print.
        // Setback is split between the lip (.32) and remaining cavity (.68).
        // Loose powder above this shoulder can still flow into the print.
        if (!LockedWall(receiver)) return 0f;
        return MathF.Min(.06f, (HBack[receiver] - HTread[receiver]) *
            Topology.Nodes[receiver].InvNormalY * (.32f / .68f));
    }

    private bool YieldSection(int i, bool body = false)
    {
        int j = i + 1;
        ref readonly var left = ref Topology.Nodes[i];
        ref readonly var right = ref Topology.Nodes[j];
        if (!Supported(i) || !Supported(j) || left.ChainId != right.ChainId) return false;
        ref readonly var chain = ref Topology.Chains[left.ChainId];
        if (chain.HasGates && ((left.LocalIndex > 0 && !Supported(i - 1)) ||
            (right.LocalIndex + 1 < chain.NodeCount && !Supported(j + 1)))) return false;

        float distance = right.X - left.X;
        float head = (left.GroundY - right.GroundY) + (Depth(i) - Depth(j));
        int from = head > 0 ? i : j, to = head > 0 ? j : i;
        if (!(distance > 0) || LockedWall(from) || PowderMass[from] <= 0) return false;
        float repose = Math.Clamp(Config?.Repose ?? SnowMaterial.ReposeTangent, .42f, .62f);
        float yield = SurfaceYieldSlope(CompactionAt(from), Crust[from], repose, snowWetness);
        float excess = MathF.Abs(head) - yield * distance - RimSupport(to);
        if (excess <= .0006f) return false;

        ref readonly var donor = ref Topology.Nodes[from];
        ref readonly var receiver = ref Topology.Nodes[to];
        double m = Mass(from), oldMass = Mass(to);
        double mobile = PowderMass[from] * Math.Clamp(1f - Crust[from], 0f, 1f);
        var flux = SnowSectionFlux.Transfer(excess, donor.ArcWidth, donor.InvNormalY,
            receiver.ArcWidth, receiver.InvNormalY, HBack[from], HTread[from], HBack[to],
            HTread[to], nodeHardCap[to], m, mobile);
        if (!(flux.Mass > 0)) return false;

        // The packed skeleton stays in place. Only the imported volume may
        // raise either receiver face. All concentrations mix by carried mass.
        double total = oldMass + flux.Mass;
        float weight = (float)(flux.Mass / total);
        float stain = WeatherNoise.Mix(Stain[to], Stain[from], weight);
        float compaction = WeatherNoise.Mix(ActiveCompaction[to], ActiveCompaction[from], weight);
        float crust = WeatherNoise.Mix(Crust[to], Crust[from], weight);
        float film = WeatherNoise.Mix(MeltFilm[to], MeltFilm[from], weight);
#if SNOW_RD
        float beforeB = HBack[from], beforeT = HTread[from], afterB = HBack[to], afterT = HTread[to];
#endif
        Store(from, flux.BackFrom, flux.TreadFrom, m - flux.Mass, CompactedMass[from]);
        Store(to, flux.BackTo, flux.TreadTo, total, CompactedMass[to]);
        Stain[to] = stain;
        ActiveCompaction[to] = compaction;
        Crust[to] = crust;
        MeltFilm[to] = film;
        if (Mass(from) <= 0) Stain[from] = ActiveCompaction[from] = Crust[from] = 0;
#if SNOW_RD
        SnowMutationTrace.Record(from, SnowMutationSource.Yield, beforeB, HBack[from], beforeT, HTread[from], -flux.Mass);
        SnowMutationTrace.Record(to, SnowMutationSource.Yield, afterB, HBack[to], afterT, HTread[to], flux.Mass);
#endif
        MarkDirty(from, false, body);
        MarkDirty(to, false, body);
        if (!body)
            for (int k = i - 2; k <= j + 1; k++) EnqueueNextSlump(k, left.ChainId);
        return true;
    }

    // Visit non-overlapping pairs in both parities once. The existing
    // repose queue owns subsequent transport, not a 16-sweep blur on every
    // body stamp (which made the result depend on the number of axles).
    private void RelaxBodySection(in SnowChain ch, int begin, int end)
    {
        int lo = Math.Max(0, begin - 1);
        int hi = Math.Min(ch.NodeCount - 1, end + 1);
        for (int parity = 0; parity < 2; parity++)
            for (int k = lo + ((lo ^ parity) & 1); k < hi; k += 2)
                YieldSection(ch.NodeStart + k, body: true);
    }
}
