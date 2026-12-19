using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    private readonly record struct ContactStrip(int Node, SnowOp Kind, int First, int Last,
        float Pressure, float Width, float Distance, float Slip, float Descent, float Dt,
        float BackCut = 0, float TreadCut = 0, double Export = 0, double Pickup = 0,
        float Forward = .5f, SnowPayload[] Collection = null, int Axle = 0, float Penetration = 0, float Edge = 0) : IComparable<ContactStrip>
    {
        public int CompareTo(ContactStrip other)
        {
            int order = Node.CompareTo(other.Node);
            if (order == 0) order = ((int)Kind).CompareTo((int)other.Kind);
            if (order == 0) order = First.CompareTo(other.First);
            if (order == 0) order = Last.CompareTo(other.Last);
            if (order == 0) order = Pressure.CompareTo(other.Pressure);
            if (order == 0) order = Width.CompareTo(other.Width);
            if (order == 0) order = Distance.CompareTo(other.Distance);
            if (order == 0) order = Slip.CompareTo(other.Slip);
            if (order == 0) order = Descent.CompareTo(other.Descent);
            if (order == 0) order = Dt.CompareTo(other.Dt);
            if (order == 0) order = BackCut.CompareTo(other.BackCut);
            if (order == 0) order = TreadCut.CompareTo(other.TreadCut);
            if (order == 0) order = Export.CompareTo(other.Export);
            if (order == 0) order = Pickup.CompareTo(other.Pickup);
            if (order == 0) order = Forward.CompareTo(other.Forward);
            if (order == 0) order = Penetration.CompareTo(other.Penetration);
            if (order == 0) order = Edge.CompareTo(other.Edge);
            return order == 0 ? Axle.CompareTo(other.Axle) : order;
        }
    }

    private readonly List<ContactStrip> strips = new(2048);
    private struct Compression
    {
        internal FootPrediction Section;
        internal SnowOp Kind;
        internal int Node, First, Last;
        internal float Density, Shoulder;
        internal double Loose, Forward, Sent;
    }

    private struct Receiver
    {
        internal SnowPayload Gain;
        internal double Capacity;
    }

    private readonly record struct Flux(int Source, int Destination, double Mass);
    private readonly List<Compression> compression = new(512);
    private readonly Dictionary<int, int> activeLoads = new(1024);
    private readonly List<Flux> transfers = new(4096);
    private readonly Dictionary<int, Receiver> receivers = new(512);
    private bool collecting, predicting;
    internal int PendingStrips => strips.Count;

    internal void BeginContactStep(bool predicted)
    {
        if (collecting && predicting == predicted) return;
        CancelContactStep();
        collecting = true;
        predicting = predicted;
    }

    internal void CancelContactStep()
    {
        strips.Clear();
        compression.Clear();
        activeLoads.Clear();
        transfers.Clear();
        receivers.Clear();
        collecting = false;
    }

    private float FinishLoad(int start, bool predicted, out SnowPayload pickup)
    {
        pickup = default;
        if (start == strips.Count) return 0;
        if (!collecting)
        {
            predicting = predicted;
            return ResolveStrips(out pickup);
        }
        if (predicting != predicted) throw new InvalidOperationException("mixed snow ownership");
        float depth = 0;
        foreach (ref readonly var strip in CollectionsMarshal.AsSpan(strips)[start..])
        {
            float cut = MathF.Max(strip.BackCut, strip.TreadCut);
            if (strip.Kind is SnowOp.Foot or SnowOp.Prone)
            {
                var snow = Strata(strip.Node, predicted);
                float back = predicted ? VisualBack(strip.Node) : HBack[strip.Node];
                float tread = predicted ? VisualTread(strip.Node) : HTread[strip.Node];
                float room = strip.Edge - (back - tread) / .68f;
                if (room <= 0) continue;
                float pen = strip.Kind == SnowOp.Foot ? float.PositiveInfinity : strip.Penetration;
                cut = MathF.Min(room, new SnowIndentation(in snow, tread, strip.Width, strip.Pressure,
                    strip.Distance, strip.Dt, pen).Plastic);
            }
            depth = MathF.Max(depth, cut);
        }
        if (!predicted) Journal?.SetActualDepth(depth);
        return depth;
    }

    internal SnowPayload CommitContactStep()
    {
        ResolveStrips(out var pickup);
        return pickup;
    }

    private float ResolveStrips(out SnowPayload pickup)
    {
        using var opScope = predicting ? BeginClientOp() : default;
        pickup = default;
        float maxCut = 0;
        try
        {
            var span = CollectionsMarshal.AsSpan(strips);
            if (collecting && span.Length > 1) span.Sort();
            for (int j = 0; j < span.Length;)
            {
                int start = j++;
                while (j < span.Length && span[j].Node == span[start].Node) j++;
                int node = span[start].Node;
                activeLoads.Add(node, compression.Count);
                compression.Add(ResolvePressure(span[start..j], ref pickup));
            }
            var sources = CollectionsMarshal.AsSpan(compression);
            for (int k = 0; k < sources.Length; k++)
            {
                ref readonly var source = ref sources[k];
                if (source.Loose <= 0) continue;
                Route(k, in source, source.First, -1, source.Loose * (1 - source.Forward));
                Route(k, in source, source.Last, 1, source.Loose * source.Forward);
            }
            foreach (ref readonly var flow in CollectionsMarshal.AsSpan(transfers))
                sources[flow.Source].Sent += flow.Mass * Accepted(in CollectionsMarshal.GetValueRefOrNullRef(receivers, flow.Destination));
            foreach (ref readonly var source in sources)
                if (source.Kind != 0) maxCut = MathF.Max(maxCut, ApplyPressure(in source));
            foreach (var pair in receivers) ApplyTransfer(pair.Key, pair.Value);
            if (!predicting && maxCut > 0) Journal?.SetActualDepth(maxCut);
            return maxCut;
        }
        finally { CancelContactStep(); }
    }

    private Compression ResolvePressure(ReadOnlySpan<ContactStrip> loads, ref SnowPayload pickup)
    {
        ref readonly var first = ref loads[0];
        int i = first.Node;
        ref readonly var node = ref Topology.Nodes[i];
        var q = Section(i, predicting);
        if (q.Mass <= 0 || !Supported(i)) return new Compression { Node = i, Section = q };
        float arc = node.ArcWidth;
        var layers = new SnowStrata(arc, q.Back, q.Tread, q.Mass, q.Packed, q.Bond, MeltFilm[i], q.Active);
        float limit = 0, edge = 0, pressure = 0, width = 0, distance = 0, slip = 0, speed = 0, descent = 0, duration = 0;
        float treadCut = 0, backCut = 0;
        int left = first.First, right = first.Last;
        double grains = 0, rightGrains = 0, pickupRequest = 0;
        SnowOp kind = first.Kind;
        bool hasBoot = false;
        foreach (ref readonly var row in loads)
        {
            left = Math.Min(left, row.First);
            right = Math.Max(right, row.Last);
            if (row.Kind is SnowOp.Foot or SnowOp.Prone)
            {
                hasBoot |= row.Kind == SnowOp.Foot;
                limit = MathF.Max(limit, row.Penetration);
                edge = MathF.Max(edge, row.Edge);
                pressure += row.Pressure;
                width += row.Width * row.Pressure;
                slip += row.Slip * row.Pressure;
                speed += MathF.Abs(row.Slip) * row.Pressure;
                distance += row.Distance * row.Pressure;
                descent = MathF.Max(descent, row.Descent);
                duration = MathF.Max(duration, row.Dt);
                continue;
            }
            if (row.TreadCut > treadCut || row.BackCut > backCut) kind = row.Kind;
            treadCut = MathF.Max(treadCut, row.TreadCut);
            backCut = MathF.Max(backCut, row.BackCut);
            grains += row.Export;
            pickupRequest += row.Pickup;
            rightGrains += row.Export * row.Forward;
        }

        float bond = q.Bond, active = q.Active;
        if (pressure > 0)
        {
            width /= pressure;
            float travel = speed / pressure * duration;
            // Calm footsteps resting on the smoothed SnowBearingProfile collider have limit ~= 0,
            // yet apply real human boot pressure above snow yield strength; pass unconstrained
            // penetration for grounded SnowOp.Foot (airborne boots are already rejected in Indent).
            float pen = hasBoot ? float.PositiveInfinity : limit;
            var strain = new SnowIndentation(in layers, q.Tread, width, pressure, distance / pressure, duration, pen);
            CompressElastic(i, strain.Elastic);
            bond = strain.NextBond;
            float shear = strain.Shear / pressure;
            float gouge = MathF.Min(layers.Powder, q.Tread) * layers.Mobility * shear * travel / (width + travel);
            float envelope = MathF.Max(0, edge - (q.Back - q.Tread) / .68f);
            float plasticCap = hasBoot ? strain.Plastic + gouge : limit + strain.Elastic;
            float drop = MathF.Min(envelope, MathF.Min(q.Tread - .003f, MathF.Min(plasticCap, strain.Plastic + gouge)));
            drop = MathF.Min(drop, (float)((Volume(i, q.Back, q.Tread) - q.Mass / SnowMaterial.MaxDensity) / (.66 * arc)));
            if (drop >= .00002f)
            {
                float fraction = Math.Clamp(.075f + .42f * shear + .045f * descent, 0, .66f);
                double eject = Math.Min(layers.PowderMass, drop * .66 * arc * layers.Density * fraction);
                rightGrains += eject * (.5 + .4 * slip / (pressure + MathF.Abs(slip)));
                grains += eject;
                float hardened = strain.Plastic > 0 ? MathF.Min(1, drop / strain.Plastic) : 0;
                active = MathF.Max(active, layers.Packing + hardened * (strain.NextPacking - layers.Packing));
                treadCut = MathF.Max(treadCut, drop);
                backCut = MathF.Max(backCut, .18f * drop);
            }
        }
        if (treadCut + backCut <= 0 && bond == q.Bond) return new Compression { Node = i, Section = q };
        float back = MathF.Max(0, q.Back - backCut);
        float tread = Math.Clamp(q.Tread - treadCut, 0, back);
        double loss = Math.Max(0, Volume(i, q.Back, q.Tread) - Volume(i, back, tread));
        double mobilized = Math.Min(q.Mass, Math.Max(loss * layers.Density, q.Mass - Volume(i, back, tread) * SnowMaterial.MaxDensity));
        if (kind == SnowOp.Wheel)
            mobilized = Math.Max(mobilized, q.Mass - (double)tread * arc * SnowMaterial.MaxDensity);
        // This is a loose parcel transfer. A wheel can compact packed snow,
        // but an unmodelled fracture cannot silently turn it into tyre cargo
        // or a new powder bank. Reject any export that would make the
        // requested remaining volume less dense than the material supports.
        double loose = Math.Max(0, q.Mass - q.Packed);
        double densityBudget = Math.Max(0, q.Mass - Volume(i, back, tread) * SnowMaterial.MinDensity);
        double export = Math.Min(Math.Min(mobilized, grains), Math.Min(loose, densityBudget));
        double carried = Math.Min(export, pickupRequest);
        if (carried > 0 && !predicting)
        {
            foreach (ref readonly var row in loads)
            {
                if (row.Pickup <= 0) continue;
                double kg = carried * (row.Pickup / pickupRequest);
                var part = new SnowPayload { Mass = kg, Volume = kg / layers.Density, Stain = Stain[i] };
                if (collecting && row.Collection != null) row.Collection[row.Axle].Add(in part);
                else pickup.Add(in part);
            }
        }
        float shoulder = q.Back;
        if (kind is SnowOp.Foot or SnowOp.Prone) shoulder += (q.Back - q.Tread) * (.32f / .68f);
        q.Mass -= carried;
        q.Back = back;
        q.Tread = tread;
        q.Bond = bond;
        q.Active = active;
        return new Compression
        {
            Node = i, Section = q, First = left, Last = right, Kind = kind, Shoulder = shoulder,
            Density = MathF.Max(SnowMaterial.FreshDensity, layers.Density * (kind == SnowOp.Wheel ? .80f : .90f)),
            Loose = export - carried, Forward = grains > 0 ? Math.Clamp(rightGrains / grains, 0, 1) : .5
        };
    }

    private float ApplyPressure(in Compression source)
    {
        int i = source.Node;
        float arc = Topology.Nodes[i].ArcWidth;
        var q = source.Section;
        float back = q.Back, tread = q.Tread;
        var original = Section(i, predicting);
        q.Mass = Math.Max(0, q.Mass - source.Sent);
        double targetVolume = Volume(i, back, tread);
        double minVolume = q.Mass / SnowMaterial.MaxDensity;
        if (targetVolume < minVolume)
        {
            // If rejected export still occupies this column, reduce the
            // requested strain towards the old geometry. Neither face may
            // rise above its pre-step height merely because a load repeats.
            double available = Volume(i, original.Back, original.Tread) - targetVolume;
            float retained = available > 0 ? (float)Math.Clamp((minVolume - targetVolume) / available, 0, 1) : 1f;
            back += retained * (original.Back - back);
            tread += retained * (original.Tread - tread);
        }
        float cut = MathF.Max(original.Back - back, original.Tread - tread);
        if (source.Kind is SnowOp.Wheel or SnowOp.Belly)
            q.Bond *= Math.Clamp(1 - cut / MathF.Max(.001f, original.Back), 0, 1);
        q.Back = back;
        q.Tread = tread;
        float packed = SnowMaterial.CompactionMetric((float)(q.Mass / Math.Max(1e-12, Volume(i, back, tread))));
        q.Packed = Math.Min(q.Mass, Math.Max(q.Packed, q.Mass * packed));
        q.Active = MathF.Max(q.Active, packed);
        WriteContact(i, in q, predicting, true, source.Kind);
        return cut;
    }

    private static double Accepted(in Receiver target) =>
        target.Gain.Volume > target.Capacity ? target.Capacity / target.Gain.Volume : 1;

    private void Route(int k, in Compression source, int edge, int side, double mass)
    {
        if (mass <= 1e-12) return;
        ref readonly var origin = ref Topology.Nodes[source.Node];
        ref readonly var chain = ref Topology.Chains[origin.ChainId];
        bool boot = source.Kind is SnowOp.Foot or SnowOp.Prone;
        // Width is in metres along the physical support, independent of atlas
        // pages and of the donor's own tessellation. Existing footprint tuning
        // remains a ceiling on growth, not a second height field.
        float span = boot ? .16f : .72f;
        float repose = Math.Clamp(Config?.Repose ?? SnowMaterial.ReposeTangent, .42f, .62f);
        double traversed = 0;
        for (int d = 1; traversed < span; d++)
        {
            int j = edge + d * side;
            if ((uint)(j - chain.NodeStart) >= (uint)chain.NodeCount || !Supported(j)) break;
            ref readonly var n = ref Topology.Nodes[j];
            double next = traversed + n.ArcWidth;
            if (!(next > traversed)) break;
            double part = mass * SnowConservativeFlux.MoundShare(traversed, next, span);
            traversed = next;
            if (!(part > 0) || activeLoads.ContainsKey(j)) continue;
            var rim = Section(j, predicting);
            // Contact export cannot be deposited underneath an occupied patch
            // or on already compressed tread. Weather/gravity/real landings
            // still go through their own physical operators.
            if (rim.Pressed) continue;
            float maxRise = boot ? SnowTuning.FootRimMaxHeight : MathF.Min(.18f, (float)Math.Max(0, span - traversed + n.ArcWidth) * repose);
            float cap = MathF.Min(nodeHardCap[j], source.Shoulder + maxRise);
            cap = MathF.Min(cap, BankLimit(j, j - 1, in chain, repose));
            cap = MathF.Min(cap, BankLimit(j, j + 1, in chain, repose));
            // The crest, not the cross-sectional mean, must fit beneath the
            // cap. Otherwise a pre-existing groove falsely grants capacity.
            double room = (cap - rim.Back) * n.ArcWidth;
            if (!(room > 0)) continue;
            ref var receiver = ref CollectionsMarshal.GetValueRefOrAddDefault(receivers, j, out bool exists);
            receiver.Capacity = exists ? Math.Min(receiver.Capacity, room) : room;
            receiver.Gain.Add(new SnowPayload { Mass = part, Volume = part / source.Density, Stain = Stain[source.Node] });
            transfers.Add(new Flux(k, j, part));
        }
    }

    private float BankLimit(int i, int j, in SnowChain chain, float repose)
    {
        if ((uint)(j - chain.NodeStart) >= (uint)chain.NodeCount || !Supported(j)) return nodeHardCap[i];
        ref readonly var n = ref Topology.Nodes[i];
        ref readonly var neighbour = ref Topology.Nodes[j];
        // An active neighbour may settle further during contact; use the
        // requested lower bound, never promise capacity on old free height.
        float back = activeLoads.TryGetValue(j, out int index) ? compression[index].Section.Back :
            predicting ? VisualBack(j) : HBack[j];
        return SnowConservativeFlux.ShoulderCap(n.GroundY, n.NormalY, neighbour.GroundY + back * neighbour.InvNormalY,
            MathF.Abs(neighbour.X - n.X), repose);
    }

    private void ApplyTransfer(int i, in Receiver target)
    {
        var q = Section(i, predicting);
        double fraction = Accepted(in target);
        double mass = target.Gain.Mass * fraction;
        float rise = (float)(target.Gain.Volume * fraction / Topology.Nodes[i].ArcWidth);
        float fill = MathF.Min(.35f * (q.Back - q.Tread), rise * .5f);
        if (!predicting)
        {
            Stain[i] = (float)((q.Mass * Stain[i] + mass * target.Gain.Stain) / (q.Mass + mass));
            MeltFilm[i] *= MathF.Exp(-120 * rise);
        }
        q.Mass += mass;
        q.Back += rise - fill;
        q.Tread += rise + fill;
        q.Active *= MathF.Exp(-rise / .075f);
        q.Bond *= MathF.Exp(-rise / .024f);
        WriteContact(i, in q, predicting, false, SnowOp.Deposit);
    }
}
