using System;
using System.Collections.Generic;
using Vostok.Core;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    // Segments tile a fixture with equal-width finite volumes. Use their
    // exact endpoints, not float (centre +/- half-width) repeated thousands
    // of times. No horizon search or nearest-node fallback across decks.
    private readonly record struct Strip(int Segment, int Start, int Count);
    private readonly record struct Support(ulong Id, int Owner, SnowNodeFlags Kind);
    private struct Parcel
    {
        internal double Mass, Packed, BackArea, TreadArea;
        internal double Compaction, Crust, Stain, Film, Cut, Air, Snowfall, Refill;
        internal bool Pressed, Queued;
    }

    private static Support Key(SnowTopology topo, in SnowChainSegment seg) => new(
        topo.Grid.Geometry.SnowSurfaceId(seg.Shape), topo.Grid.Geometry.SnowOwner(seg.Shape),
        seg.Flags & (SnowNodeFlags.Bridge | SnowNodeFlags.Gate | SnowNodeFlags.Platform | SnowNodeFlags.Stairs));

    private static IEnumerable<Strip> Strips(SnowTopology topo)
    {
        foreach (var chain in topo.Chains)
        {
            int node = chain.NodeStart;
            for (int k = 0; k < chain.SegmentCount; k++)
            {
                int s = chain.SegmentStart + k;
                float span = topo.Segments[s].LengthX;
                if (span <= .0005f) continue;
                int count = SnowTopology.SegmentColumns(span, chain.SegmentCount);
                yield return new Strip(s, node, count);
                node += count;
            }
        }
    }

    // Only called on a freshly constructed field, before publishing it.
    public void TransferFrom(SnowField previous, Vec2 offset)
    {
        if (previous == null) return;
        Flights.CopyFrom(previous.Flights, offset);
        // Geometry edits are outside the hot tick. Reserve for old in-flight
        // parcels, every old donor, clipped destination, both directed wind
        // receivers per old cell, and all old gate-source escrow records.
        Flights.ReserveTransferCapacity(checked(4 * previous.Count + Count + previous.Flights.TransferCount));
        Flights.RecordExport(previous.Flights.Exported);
        TotalSnowfallMass = previous.TotalSnowfallMass;
        TotalErodedMass = previous.TotalErodedMass;
        snowWetness = previous.snowWetness; gravityClock = previous.gravityClock;
        avalancheClock = previous.avalancheClock; weatherClock = previous.weatherClock;
        saltationWasActive = previous.saltationWasActive;
        bool identical = Topology.SameSupports(previous.Topology) &&
            (offset.LengthSquared() == 0 || Topology.StationOnly);
        if (identical)
        {
            weatherCursor = previous.weatherCursor; weatherNodeOffset = previous.weatherNodeOffset;
            for (int i = 0; i < Count; ++i)
            {
                var p = new Parcel();
                Add(ref p, previous, i, 1, 1);
                Install(i, in p);
                weatherVisitedAt[i] = previous.weatherVisitedAt[i];
            }
            // Preserve scheduler order exactly (not sorted-by-node).
            foreach (int i in previous.slumpQueue) EnqueueSlump(i, Topology.Nodes[i].ChainId);
        }
        else
        {
            Remesh(previous, offset);
        }
        CopyTransportFrom(previous, offset, identical);
        for (int c = 0; c < Topology.Chains.Length; c++) TouchChain(c);
        RefreshGateFrontMasks();
        Revision = unchecked(previous.Revision + 1);
    }

    private void Remesh(SnowField old, Vec2 offset)
    {
        var donors = new Dictionary<Support, List<Strip>>();
        foreach (var s in Strips(old.Topology))
        {
            var key = Key(old.Topology, in old.Topology.Segments[s.Segment]);
            if (!donors.TryGetValue(key, out var group)) donors.Add(key, group = new List<Strip>(1));
            group.Add(s);
        }
        var used = new double[old.Count];
        var received = new double[Count];
        var parcels = new Parcel[Count];
        foreach (var dest in Strips(Topology))
        {
            ref readonly var b = ref Topology.Segments[dest.Segment];
            var key = Key(Topology, in b);
            if (!donors.TryGetValue(key, out var group)) continue;
            // Station fixtures are already in the local frame; only fixed
            // world/terrain surfaces move by the rebase vector.
            Vec2 delta = key.Owner < 0 ? default : offset;
            double bw = ((double)b.B.X - b.A.X) / dest.Count;
            foreach (var src in group)
            {
                ref readonly var a = ref old.Topology.Segments[src.Segment];
                double ax = (double)a.A.X + delta.X, bx = b.A.X;
                double aw = ((double)a.B.X - a.A.X) / src.Count;
                double start = Math.Max(ax,bx), end = Math.Min((double)a.B.X + delta.X,b.B.X);
                if (end <= start) continue;
                // Same fixture can expose multiple faces; reject replacements
                // on another plane including closely spaced stacked floors.
                double gap = ((double)a.A.Y + delta.Y + (start-ax)*a.Slope) -
                    (b.A.Y + (start-bx)*b.Slope);
                if (Math.Abs(gap) > .012 || Math.Abs(gap + (end-start)*(a.Slope-b.Slope)) > .012) continue;
                int i = Math.Clamp((int)((start-ax)/aw), 0, src.Count-1);
                int j = Math.Clamp((int)((start-bx)/bw), 0, dest.Count-1);
                while (i < src.Count && j < dest.Count)
                {
                    double ar = ax + (i+1)*aw, br = bx + (j+1)*bw;
                    double dx = Math.Min(ar,br) - Math.Max(ax+i*aw,bx+j*bw);
                    int from=src.Start+i, to=dest.Start+j;
                    dx = Math.Min(dx, Math.Min((1-used[from])*aw, (1-received[to])*bw));
                    if (dx > 0)
                    {
                        double share=dx/aw, cover=dx/bw;
                        used[from]+=share; received[to]+=cover;
                        Add(ref parcels[to],old,from,share,cover);
                    }
                    if (ar <= br) i++;
                    if (br <= ar) j++;
                }
            }
        }
        for (int i=0; i<Count; i++)
        {
            Install(i,in parcels[i]);
            weatherVisitedAt[i]=weatherClock;
            if (parcels[i].Queued) EnqueueSlump(i, Topology.Nodes[i].ChainId);
        }
        for (int i=0; i<old.Count; i++)
        {
            double left = Math.Clamp(1-used[i],0,1);
            if (left<=0 || old.Mass(i)<=0) continue;
            ref readonly var n = ref old.Topology.Nodes[i];
            Vec2 d = n.StationOwned ? default : offset;
            ReleaseRemesh(new Vec2(n.X+d.X,n.GroundY+d.Y+.012f), left*old.Mass(i),
                left*old.Volume(i,old.HBack[i],old.HTread[i]),old.Stain[i],n.Width);
        }
    }

    private static void Add(ref Parcel p, SnowField old, int i, double share, double cover)
    {
        double mass=old.Mass(i)*share, area=old.Topology.Nodes[i].ArcWidth*share;
        p.Mass+=mass; p.Packed+=old.CompactedMass[i]*share;
        p.BackArea+=old.HBack[i]*area; p.TreadArea+=old.HTread[i]*area;
        p.Compaction+=old.ActiveCompaction[i]*mass; p.Crust+=old.Crust[i]*mass;
        p.Stain+=old.Stain[i]*mass; p.Film+=old.MeltFilm[i]*mass;
        p.Cut+=old.vehicleFrontCut[i]*cover; p.Air+=old.Airborne[i]*cover;
        p.Snowfall+=old.pendingSnowfall[i]*cover; p.Refill+=old.pendingRefill[i]*cover;
        p.Pressed|=old.pressedTread[i] && mass>0; p.Queued|=old.slumpQueued[i];
    }

    private void Install(int i, in Parcel p)
    {
        ref readonly var n = ref Topology.Nodes[i];
        vehicleFrontCut[i]=Math.Clamp((float)p.Cut,0,1);
        FrontMask[i]=MathF.Min(baseFrontMask[i],1-vehicleFrontCut[i]);
        Airborne[i]=(float)p.Air; pendingSnowfall[i]=(float)p.Snowfall; pendingRefill[i]=(float)p.Refill;
        if (p.Mass<=0) return;
        float back=(float)(p.BackArea/n.ArcWidth), tread=(float)(p.TreadArea/n.ArcWidth);
        float cap=nodeHardCap[i];
        // Newly reduced headroom: evacuate the displaced portion at its
        // original density instead of silently destroying grains.
        double keep=back>cap ? cap/(double)back : 1;
        Store(i,(float)(back*keep),(float)(tread*keep),p.Mass*keep,p.Packed*keep);
        float stain=(float)(p.Stain/p.Mass);
        if (keep<1) ReleaseRemesh(new Vec2(n.X,n.GroundY+.012f),p.Mass*(1-keep),
            .5*(p.BackArea+p.TreadArea)*(1-keep),stain,n.Width);
        if (keep<=0) return;
        ActiveCompaction[i]=(float)(p.Compaction/p.Mass); Crust[i]=(float)(p.Crust/p.Mass);
        Stain[i]=stain; MeltFilm[i]=(float)(p.Film/p.Mass);
        pressedTread[i]=p.Pressed;
        chainMaxHeight[n.ChainId]=MathF.Max(chainMaxHeight[n.ChainId],HBack[i]);
    }

    private void ReleaseRemesh(Vec2 origin,double mass,double volume,float stain,float width)
    {
        if (!(mass>0)) return;
        var load=new SnowPayload {Mass=mass,Volume=volume,Stain=stain};
        // Retired supports do not magically become a different deck. Only
        // coordinates physically rebased outside the new simulation domain are
        // exported. Inside it, all evacuated parcels own swept trajectories.
        if (!Grid.Bounds.Contains(origin.X,origin.Y)) { Flights.RecordExport(load.Mass); return; }
        if (!Flights.LaunchTransfer(origin,new Vec2(0,-.12f),ref load,width))
            throw new InvalidOperationException("Reserved snow remesh transit capacity exhausted.");
    }
}
