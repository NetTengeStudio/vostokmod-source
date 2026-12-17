using System;
using Vostok.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    internal bool ReadBelly(Vec2 point, bool predicted, out BellySample sample)
    {
        sample = default;
        int center = FindCover(point, 0, includePrediction: predicted);
        if (center < 0) return false;
        ref readonly SnowTopologyNode node = ref Topology.Nodes[center];
        float depth = predicted ? VisualBack(center) : HBack[center];
        float height = (point.Y - node.GroundAt(point.X)) * node.NormalY;
        if (!(height >= 0 && height < depth && node.NormalY > .2f)) return false;
        float rho = Density[center], bond = Crust[center];
        if (predicted)
        {
            // The prediction overlay changes shape, not the mass ledger.
            // Read the same section-average density and crust reduction
            // as compaction on the authority, without writing either back.
            double volume = Volume(center, depth, VisualTread(center));
            if (volume > 0) rho = (float)Math.Clamp(Mass(center) / volume, SnowMaterial.MinDensity, SnowMaterial.MaxDensity);
            if (HBack[center] > 0) bond *= Math.Clamp(depth / HBack[center], 0f, 1f);
        }
        // The tall shoulder and the tread span one trapezoid. A chassis
        // skimming its high edge cannot stand on a full-width solid slab.
        float tread = predicted ? VisualTread(center) : HTread[center];
        sample = new BellySample(node.NormalX, node.NormalY, depth, depth - height, rho,
            SnowMaterial.YieldPressure(rho, bond), SnowMaterial.Cohesion(rho, bond),
            SnowMaterial.SkidFriction(rho), MathF.Max(0, depth - tread));
        return true;
    }

    // Use the fixture bed, not FindCover's nearest visual crest: on a slope
    // or a stacked deck this must be the same chain for reading and writing.
    internal int ReadTyre(Vec2 bed, float radius, bool predicted, Span<TyreColumn> output)
    {
        if (!(radius > 0f) || !float.IsFinite(bed.X + bed.Y + radius)) return 0;
        int center = FindGround(bed, .04f, .04f);
        return center < 0 ? 0 : ReadTyre(center, bed, radius, predicted, output);
    }

    private int ReadTyre(int center, Vec2 bed, float radius, bool predicted, Span<TyreColumn> output)
    {
        ref readonly SnowTopologyNode origin = ref Topology.Nodes[center];
        ref readonly SnowChain chain = ref Topology.Chains[origin.ChainId];
        float dy = origin.GroundAt(bed.X) - bed.Y;
        if (MathF.Abs(dy) > .04f || !(origin.NormalY > .2f)) return 0;
        int first = center, last = center;
        float reachX = radius * origin.NormalY;
        while (first > chain.NodeStart && Topology.Nodes[first-1].X > bed.X - reachX && Supported(first-1)) first--;
        while (last + 1 < chain.NodeStart + chain.NodeCount && Topology.Nodes[last+1].X < bed.X + reachX && Supported(last+1)) last++;
        // The fixed pressure window covers 5.12 m at nominal spacing.
        // For an oversized custom prefab keep the centred load-bearing
        // strips, not an asymmetric truncated list or a hot-path allocation.
        if (last - first + 1 > output.Length)
        {
            first = Math.Clamp(center - output.Length / 2, first, last + 1 - output.Length);
            last = first + output.Length - 1;
        }
        int written = 0;
        for (int i = first; i <= last; ++i)
        {
            ref readonly SnowTopologyNode node = ref Topology.Nodes[i];
            float tread = predicted ? VisualTread(i) : HTread[i];
            if (!(tread > 0)) continue;
            float offset = (node.X - bed.X) / origin.NormalY;
            if (MathF.Abs(offset) >= radius) continue;
            float rise = (node.GroundY - origin.GroundAt(node.X)) * origin.NormalY;
            // Prediction displaces only the profile, never authoritative mass
            // or density. Derive the new lane density from that same conserved
            // mass divided by the *predicted* running depth. Multiplying the
            // shrunken profile by the old bulk density would lose grains and
            // let a parked wheel crush the same powder again each client tick.
            float density = SnowTyreMaterial.LaneDensity(HBack[i], HTread[i], Density[i], tread);
            float bond = Crust[i];
            if (predicted && HTread[i] > 0) bond *= Math.Clamp(tread / HTread[i], 0, 1);
            output[written++] = new TyreColumn(i, offset, node.ArcWidth, tread, rise, radius, density, bond, snowWetness);
        }
        return written;
    }

    private float RollTyre(in SnowChain chain, int center, Vec2 bed, float half, float width,
        float force, float travel, float slip, float dt, bool predicted, float plow, float shear,
        float radius, float sinkage, out SnowPayload pickup)
    {
        pickup = default;
        if (!float.IsFinite(half + width + travel + slip + plow + shear + dt + radius + sinkage) ||
            !(width > 0 && half > 0 && radius > 0 && sinkage > 0)) return 0f;
        Span<TyreColumn> storage = stackalloc TyreColumn[TyreColumn.Capacity];
        int count = ReadTyre(center, bed, radius, predicted, storage);
        ReadOnlySpan<TyreColumn> strips = storage.Slice(0, count);
        float envelope = SnowTyreMaterial.Envelope(strips);
        if (!(envelope > 0)) return 0;
        float height = MathF.Max(0, envelope - sinkage);
        // Another wheel may have reached a shared strip in this same step.
        // Re-evaluate the force ceiling against its new profile; never pay
        // for the same plastic compression twice. No extra wire fields.
        if (SnowTyreMaterial.Reaction(strips, width, height) > force + 1f)
        {
            float low = height, high = envelope;
            for (int k = 0; k < 18; ++k)
            {
                float trial = (low + high) * .5f;
                if (SnowTyreMaterial.Reaction(strips, width, trial) > force) low = trial;
                else high = trial;
            }
            height = high;
        }

        SnowPayload bow = default, trail = default;
        float maxDrop = 0, slipDistance = MathF.Abs(slip) * dt;
        float rim = travel / Topology.Nodes[center].NormalY + slip;
        float pickupStroke = TreadSnow.PocketDepth * MathF.Min(1, MathF.Abs(rim) * dt / (2 * half));
        foreach (ref readonly TyreColumn column in strips)
        {
            int i = column.Node;
            float tread = column.Depth;
            float back = predicted ? VisualBack(i) : HBack[i];
            double moved = SnowTyreMaterial.Cut(in column, back, height, width, force,
                shear, plow, slipDistance, TreadSnow.PocketDepth, half, Mass(i),
                out float nextBack, out float nextTread);
            float drop = tread - nextTread;
            if (!(drop > 1e-6f)) continue;
            maxDrop = MathF.Max(maxDrop, drop);
            if (predicted)
            {
                ApplyPredictedDepression(i, nextBack, nextTread, DefaultPredictionHold);
                continue;
            }

            float bulkDensity = Density[i];
            pressedTread[i] = true;
            Withdraw(i, nextBack, nextTread, moved, press: true);
#if SNOW_RD
            SnowMutationTrace.Record(i, SnowMutationSource.Tyre, back, HBack[i], tread, HTread[i], -moved);
#endif
            if (moved > 0)
            {
                var grains = new SnowPayload { Mass = moved, Volume = moved / bulkDensity, Stain = Stain[i] };
                pickup.Add(grains.TakeVolume(pickupStroke * column.Length));
                double share = travel == 0 ? 0 : plow / MathF.Max(1e-6f, plow + shear);
                bow.Add(grains.TakeVolume(grains.Volume * share));
                trail.Add(grains);
            }

            // Do not turn permanent shortening back into a raised standing
            // surface for boots. Keep wire compaction and crust bounded.
            float oldBearing = SnowBearingProfile.RawBearingThickness(back * Topology.Nodes[i].InvNormalY,
                tread * Topology.Nodes[i].InvNormalY, ActiveCompaction[i]);
            float next = MathF.Max(ActiveCompaction[i], SnowMaterial.CompactionMetric(Density[i]));
            if (SnowBearingProfile.RawBearingThickness(HBack[i] * Topology.Nodes[i].InvNormalY,
                HTread[i] * Topology.Nodes[i].InvNormalY, next) <= oldBearing + 1e-5f) ActiveCompaction[i] = next;
            Crust[i] *= Math.Clamp(1f - drop / tread, 0f, 1f);
            MarkDirty(i, isContact: true, queueSlump: true);
        }
        if (!predicted)
        {
            // Slip changes sign at rolling equilibrium. Only the direction
            // of rim motion determines where the lugs release swept snow.
            // Using the slip sign built a fresh wall in front on every coast.
            float side = MathF.Sign(MathF.Abs(rim) > .01f ? rim : travel);
            if (side == 0)
            {
                // Squeezed-out powder at standstill has no preferred end.
                SnowPayload opposite = trail.TakeVolume(trail.Volume * .5);
                DepositTyreBank(in chain, center, bed, radius, ref opposite, ref pickup);
                side = 1;
            }
            DepositTyreBank(in chain, center, bed, MathF.Sign(travel) * radius, ref bow, ref pickup);
            DepositTyreBank(in chain, center, bed, -side * radius, ref trail, ref pickup);
        }
        return maxDrop;
    }

    private void DepositTyreBank(in SnowChain chain, int center, Vec2 bed, float offset,
        ref SnowPayload bank, ref SnowPayload pickup)
    {
        if (bank.Mass <= 0) return;
        // Put the heap outside the wheel arc. Deposits return their unused
        // payload at a chain edge or hard cap, never silently delete it.
        // Spread the windrow over at least the run required by the
        // angle of repose for a triangular cross-section of this volume.
        float run = MathF.Sqrt((float)bank.Volume / SnowMaterial.ReposeTangent);
        float spread = Math.Clamp(MathF.Max(MathF.Abs(offset), run / .78f), .16f, 2.4f);
        float x = bed.X + offset * Topology.Nodes[center].NormalY + MathF.CopySign(spread, offset);
        int target = chain.NodeStart + Topology.BinarySearchChainX(in chain, x);
        DepositPayload(new Vec2(x, bed.Y), spread, ref bank, target);
        pickup.Add(bank);
    }
}
