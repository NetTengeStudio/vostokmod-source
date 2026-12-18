using System;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    // Build the initial accumulation envelope BEFORE accepting the mass budget.
    // Includes hard zeroes (sky blockers, underpasses) introduced after the
    // equilibrium filter. No mass can be clipped by this path during simulation.
    private void SeedEnvelope(int first,int count)
    {
        if (count < 1) return;
        int end=first+count;
        // Unretained snow does not initialize on near-vertical faces.
        for(int i=first;i<end;i++)
            if(MathF.Abs(Topology.Nodes[i].Slope)>1.55f) SeedColumn(i,0,0,Density[i]);
        for(int i=first+1;i<end;i++) SeedShoulder(i,i-1);
        for(int i=end-2;i>=first;i--) SeedShoulder(i,i+1);
        // A low step is a wind stop, not the end of the outdoor floor.
        // Seed the lee side only where there is exposed snow to supply it.
        ref readonly var chain=ref Topology.Chains[Topology.Nodes[first].ChainId];
        if (chain.LeftEnd==SnowEndKind.Wall) SeedCurb(first,1,count,chain.LeftWallHeight);
        if (chain.RightEnd==SnowEndKind.Wall) SeedCurb(end-1,-1,count,chain.RightWallHeight);
        // Round the intersection of seed ramps before accepting initial mass.
        // Never feed a hard zero or run this on a live contact.
        for(int pass=0;pass<12;pass++)
        {
            float prev=Depth(first);
            for(int i=first+1;i<end-1;i++)
            {
                float current=Depth(i);
                float excess=current-.5f*(prev+Depth(i+1));
                if(excess>.00002f && Supported(i) && Supported(i-1) && Supported(i+1))
                {
                    float d=(current-.5f*excess)*Topology.Nodes[i].NormalY;
                    SeedColumn(i,d,d,Density[i]);
                }
                prev=current;
            }
        }
    }

    private void SeedCurb(int edge,int direction,int count,float height)
    {
        if (!(height>.02f && height<=.42f) || !Grid.Geometry.IsSnowFoundation(Topology.Nodes[edge].Shape)) return;
        float reach=2f*height/Math.Clamp(Config?.Repose ?? SnowMaterial.ReposeTangent,.42f,.62f);
        float supply=0;
        int n=0;
        for (;n<count;n++)
        {
            int i=edge+n*direction;
            ref readonly var node=ref Topology.Nodes[i];
            if (!Supported(i) || node.IsGate || node.IsIndoorReceiver || node.IsBridge ||
                node.SkyBlocked || !Grid.Geometry.IsSnowFoundation(node.Shape) ||
                MathF.Abs(node.X-Topology.Nodes[edge].X)>=reach) break;
            supply=MathF.Max(supply,Depth(i));
        }
        // The entire taper must fit before the next break in support.
        if (n<2) return;
        reach=MathF.Min(reach,MathF.Abs(Topology.Nodes[edge+(n-1)*direction].X-Topology.Nodes[edge].X));
        if (reach<=0) return;
        height=MathF.Min(MathF.Min(supply,height),.5f*reach*Math.Clamp(Config?.Repose ?? SnowMaterial.ReposeTangent,.42f,.62f));
        if (height<=0) return;
        for (int k=0;k<n;k++)
        {
            int i=edge+k*direction;
            ref readonly var node=ref Topology.Nodes[i];
            float u=MathF.Abs(node.X-Topology.Nodes[edge].X)/reach;
            float target=height*QuinticFade(u)*node.NormalY;
            float d=MathF.Min(target,MathF.Min(nodeHardCap[i],nodeNaturalCap[i]));
            if (d>HBack[i]) SeedColumn(i,d,d,Density[i]);
        }
    }

    private float HeapRadius(int center, float spread, float volume)
    {
        // A symmetric quintic kernel integrates to r and has max slope 1.875 V/r².
        // On repeated drops include the rise above the two shoulders. Depth
        // removes the bed slope. Only the new material is redistributed.
        float repose=Math.Clamp(Config?.Repose ?? SnowMaterial.ReposeTangent,.42f,.62f);
        float r=Math.Clamp(MathF.Max(.78f*spread,MathF.Sqrt(1.875f*volume/repose)),.12f,2.4f);
        ref readonly var ch=ref Topology.Chains[Topology.Nodes[center].ChainId];
        int left=center, right=center;
        while(r<2.4f)
        {
            float x=Topology.Nodes[center].X;
            while(left>ch.NodeStart && x-Topology.Nodes[left].X<r && Supported(left-1)) --left;
            while(right+1<ch.NodeStart+ch.NodeCount && Topology.Nodes[right].X-x<r && Supported(right+1)) ++right;
            float rise=MathF.Max(0,Depth(center)-.5f*(Depth(left)+Depth(right)));
            float need=1.875f*(rise+volume/r)/repose;
            if(need<=r+.001f) break;
            r=MathF.Min(2.4f,MathF.Max(r+SnowTopology.NodeSpacing,need));
        }
        return r;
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
        if (!LockedWall(receiver)) return 0f;
        float gap = (HBack[receiver] - HTread[receiver]) * Topology.Nodes[receiver].InvNormalY;
        float comp = MathF.Max(CompactionAt(receiver), Crust[receiver]);
        return MathF.Min(0.08f + 0.06f * comp, gap * (.32f / .68f));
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
        if (!(distance > 0) || Mass(from) <= 0) return false;
        // Detect freestanding needle peaks (1-node AND 2-node-wide spikes). Never freeze a narrow needle
        // as a cohesive rut wall, even if the peak or its neighbor lies inside a compressed tyre track.
        int stepDir = from - to;
        int behindNode = from + stepDir;
        float fromTop = Topology.Nodes[from].GroundY + Depth(from);
        float toTop = Topology.Nodes[to].GroundY + Depth(to);
        float backDrop = behindNode >= chain.NodeStart && behindNode < chain.NodeStart + chain.NodeCount && Supported(behindNode)
            ? fromTop - (Topology.Nodes[behindNode].GroundY + Depth(behindNode))
            : 0f;
        bool needlePeak = backDrop > 0.010f && MathF.Abs(head) > 0.010f;
        if (!needlePeak && MathF.Abs(head) > 0.018f)
        {
            int behind2 = from + stepDir * 2;
            if (behindNode >= chain.NodeStart && behindNode < chain.NodeStart + chain.NodeCount && Supported(behindNode) &&
                behind2 >= chain.NodeStart && behind2 < chain.NodeStart + chain.NodeCount && Supported(behind2))
            {
                float b1Top = Topology.Nodes[behindNode].GroundY + Depth(behindNode);
                float b2Top = Topology.Nodes[behind2].GroundY + Depth(behind2);
                if (b1Top - b2Top > 0.018f && MathF.Min(fromTop, b1Top) > MathF.Max(toTop, b2Top) + 0.015f)
                    needlePeak = true;
            }
        }
        if (!needlePeak && LockedWall(from)) return false;

        float compFrom = CompactionAt(from);
        float bond = MathF.Max(MathF.Max(compFrom, Crust[from]), snowWetness);
        float repose = Math.Clamp(Config?.Repose ?? SnowMaterial.ReposeTangent, .42f, .62f);
        float yield = SurfaceYieldSlope(compFrom, Crust[from], repose, snowWetness);
        float cohesiveCliff = needlePeak ? 0f : 0.012f + 0.028f * bond;
        float threshold = needlePeak ? MathF.Min(yield, repose * 0.72f) * distance : yield * distance + RimSupport(to) + cohesiveCliff;
        // A free powder flank can span many nodes. The cohesive cut allowance
        // belongs to bonded layers and pressed walls, never to each loose face.
        if (!needlePeak && !LockedWall(to) && bond < .14f && !left.IsIndoorReceiver && !right.IsIndoorReceiver)
            threshold = MathF.Max(repose * distance, MathF.Abs(left.GroundY - right.GroundY));
        float excess = MathF.Abs(head) - threshold;
        int upstream = from + (from - to);
        if (!needlePeak && !LockedWall(to) && upstream >= chain.NodeStart && upstream < chain.NodeStart + chain.NodeCount &&
            Supported(upstream) && !LockedWall(upstream) && bond < .22f)
        {
            float approach = Topology.Nodes[upstream].GroundY - Topology.Nodes[from].GroundY + Depth(upstream) - Depth(from);
            float moving = MathF.Max(0, approach - yield * distance);
            excess = MathF.Max(excess, 2 * MathF.Min(MathF.Abs(head), moving));
        }
        if (excess <= .0006f) return false;

        ref readonly var donor = ref Topology.Nodes[from];
        ref readonly var receiver = ref Topology.Nodes[to];
        double m = Mass(from), oldMass = Mass(to);
        double mobile = needlePeak ? m * 0.5 : PowderMass[from] * Math.Clamp(1f - Crust[from], 0f, 1f);
        if (mobile <= 1e-9) return false;
        var flux = SnowSectionFlux.Transfer(excess, donor.ArcWidth, donor.InvNormalY,
            receiver.ArcWidth, receiver.InvNormalY, HBack[from], HTread[from], HBack[to],
            HTread[to], nodeHardCap[to], m, mobile);
        if (!(flux.Mass > 0)) return false;

        double total = oldMass + flux.Mass;
        float weight = (float)(flux.Mass / total);
        float stain = WeatherNoise.Mix(Stain[to], Stain[from], weight);
        float compaction = WeatherNoise.Mix(ActiveCompaction[to], ActiveCompaction[from], weight);
        float crust = WeatherNoise.Mix(Crust[to], Crust[from], weight);
        float film = WeatherNoise.Mix(MeltFilm[to], MeltFilm[from], weight);
#if SNOW_RD
        float beforeB = HBack[from], beforeT = HTread[from], afterB = HBack[to], afterT = HTread[to];
#endif
        double remainMass = m - flux.Mass;
        double fromPacked = Math.Min(remainMass, CompactedMass[from]);
        Store(from, flux.BackFrom, flux.TreadFrom, remainMass, fromPacked);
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
