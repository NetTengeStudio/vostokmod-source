using System;
using Vostok.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    internal bool ReadBelly(Vec2 point, bool predicted, out BellySample sample)
    {
        sample = default;
        int center = FlightCover(point, predicted);
        if (center < 0) return false;
        ref readonly SnowTopologyNode node = ref Topology.Nodes[center];
        float depth = predicted ? VisualBack(center) : HBack[center];
        float height = (point.Y - node.GroundAt(point.X)) * node.NormalY;
        if (!(height >= 0 && height < depth && node.NormalY > .2f)) return false;
        var section = Section(center, predicted);
        float rho = Density[center], bond = section.Bond;
        if (predicted)
        {
            double volume = Volume(center, depth, section.Tread);
            if (volume > 0) rho = (float)Math.Clamp(section.Mass / volume, SnowMaterial.MinDensity, SnowMaterial.MaxDensity);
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
        int center = FindGround(bed, .14f, .14f);
        return center < 0 ? 0 : ReadTyre(center, bed, radius, predicted, output);
    }

    private int ReadTyre(int center, Vec2 bed, float radius, bool predicted, Span<TyreColumn> output)
    {
        ref readonly SnowTopologyNode origin = ref Topology.Nodes[center];
        ref readonly SnowChain chain = ref Topology.Chains[origin.ChainId];
        float dy = origin.GroundAt(bed.X) - bed.Y;
        if (MathF.Abs(dy) > .14f || !(origin.NormalY > .2f)) return 0;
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
            float rise = ((node.GroundY - bed.Y) - (node.X - bed.X) * origin.Slope) * origin.NormalY;
            var section = Section(i, predicted);
            float density = Math.Clamp((float)(section.Mass / (node.ArcWidth * tread)), SnowMaterial.MinDensity, SnowMaterial.MaxDensity);
            float bond = section.Bond;
            output[written++] = new TyreColumn(i, offset, node.ArcWidth, tread, rise, radius, density, bond, snowWetness);
        }
        return written;
    }

    private float RollTyre(in SnowChain chain, int center, Vec2 bed, float half, float width,
        float force, float travel, float slip, float dt, bool predicted, float plow, float shear,
        float radius, float sinkage, out SnowPayload pickup, SnowPayload[] collection, int axle)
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

        int start = this.strips.Count;
        float slipDistance = MathF.Abs(slip) * dt;
        float rim = travel / Topology.Nodes[center].NormalY + slip;
        float pickupStroke = TreadSnow.PocketDepth * MathF.Min(1, MathF.Abs(rim) * dt / (2 * half));
        float push = travel == 0 ? 0 : plow / MathF.Max(1e-6f, plow + shear);
        float forward = travel == 0 ? .5f * (1f - MathF.Sign(rim) * .35f)
            : travel > 0f ? .5f + .35f * push
            : .5f - .35f * push;
        int left = center, right = center;
        foreach (ref readonly var column in strips)
            if (column.Stroke(height) > 0)
            {
                left = Math.Min(left, column.Node);
                right = Math.Max(right, column.Node);
            }
        foreach (ref readonly var column in strips)
        {
            int i = column.Node;
            var section = Section(i, predicted);
            double moved = SnowTyreMaterial.Cut(in column, section.Back, height, width, force,
                shear, plow, slipDistance, TreadSnow.PocketDepth, half, section.Mass,
                out float nextBack, out float nextTread);
            float drop = section.Tread - nextTread;
            if (!(drop > 1e-6f)) continue;
            float density = (float)(section.Mass / Volume(i, section.Back, section.Tread));
            double displaced = Volume(i, section.Back - nextBack, drop) * density;
            float squeeze = Math.Clamp(1 - SnowMaterial.CompactionMetric(density), 0, 1);
            float renewal = MathF.Min(1, (MathF.Abs(travel) * dt + slipDistance) / column.Length);
            double expelled = Math.Max(moved, displaced * (.08f + .24f * squeeze) * renewal);
            double take = Math.Min(expelled, pickupStroke * column.Length * density);
            this.strips.Add(new ContactStrip(i, SnowOp.Wheel, left, right, column.Pressure(height), width,
                slipDistance, slip, 0, dt, section.Back - nextBack, drop, expelled, take, forward, collection, axle));
        }
        return FinishLoad(start, predicted, out pickup);
    }
}
