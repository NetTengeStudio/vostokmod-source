using System;
using Vostok.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    internal bool ReadBelly(Vec2 point, bool predicted, out BellySample sample) =>
        ReadBelly(point, predicted, out sample, out _);

    internal bool ReadBelly(Vec2 point, bool predicted, out BellySample sample, out int center)
    {
        sample = default;
        center = FlightCover(point, predicted);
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

    // Boarding starts at a ray hit on structure. Select the chain by source
    // ID, physical bed plane and exact column footprint before reading snow.
    internal float TreadLiftFromBed(Vec2 bed, Vec2 normal, Vec2 ray, ulong surface, bool predicted)
    {
        const float edgeEpsilon = .0005f, bedSkin = .01f;
        float perpendicular = Vec2.Dot(normal, ray);
        if (surface == 0 || !float.IsFinite(bed.X + bed.Y + perpendicular) || !(perpendicular >= .3f)) return 0;
        Span<int> hits = stackalloc int[64];
        int count = Topology.QueryChainsX(bed.X - edgeEpsilon, bed.X + edgeEpsilon, hits);
        int selected = -1;
        float best = float.PositiveInfinity;
        for (int h = 0; h < count; ++h)
        {
            ref readonly SnowChain chain = ref Topology.Chains[hits[h]];
            int local = Topology.BinarySearchChainX(in chain, bed.X);
            for (int k = Math.Max(0, local - 1); k <= Math.Min(chain.NodeCount - 1, local + 1); ++k)
            {
                int i = chain.NodeStart + k;
                ref readonly SnowTopologyNode node = ref Topology.Nodes[i];
                if (!OnBed(i, in node) || bed.X < node.LeftX - edgeEpsilon || bed.X > node.RightX + edgeEpsilon) continue;
                float score = MathF.Abs(node.X - bed.X);
                if (score < best) { best = score; selected = i; }
            }
        }
        if (selected < 0) return 0;

        ref readonly SnowChain chosen = ref Topology.Chains[Topology.Nodes[selected].ChainId];
        int last = chosen.NodeStart + chosen.NodeCount;
        int direction = ray.X < 0 ? -1 : 1;
        // Walk only the same solid face and chain as the ray rises. This also
        // avoids extending a thick adjacent column over the end of the slab.
        for (int i = selected; i >= chosen.NodeStart && i < last; i += direction)
        {
            ref readonly SnowTopologyNode node = ref Topology.Nodes[i];
            if (!OnBed(i, in node)) break;
            float tread = predicted ? VisualTread(i) : HTread[i];
            if (!(tread >= SnowContactModel.DustingDepth) || !float.IsFinite(tread)) break;
            float rise = tread / perpendicular;
            float x = bed.X + ray.X * rise;
            if (x >= node.LeftX - edgeEpsilon && x <= node.RightX + edgeEpsilon) return rise;
            if (direction > 0 ? x < node.LeftX : x > node.RightX) break;
        }
        return 0;

        bool OnBed(int i, in SnowTopologyNode node)
        {
            if (!Supported(i) || node.IsBridge || (uint)node.Shape >= (uint)Grid.Geometry.Count ||
                Grid.Geometry.SnowSurfaceId(node.Shape) != surface) return false;
            Vec2 n = Vec2.Normalize(new Vec2(-node.Slope, 1f));
            return MathF.Abs(bed.Y - node.GroundAt(bed.X)) * n.Y <= bedSkin && Vec2.Dot(n, normal) >= .995f;
        }
    }

    // Use the fixture bed, not FindCover's nearest visual crest: on a slope
    // or a stacked deck this must be the same chain for reading and writing.
    internal int ReadTyre(Vec2 bed, float radius, bool predicted, Span<TyreColumn> output) =>
        ReadTyre(bed, radius, predicted, output, out _);

    internal int ReadTyre(Vec2 bed, float radius, bool predicted, Span<TyreColumn> output, out int center)
    {
        center = -1;
        if (!(radius > 0f) || !float.IsFinite(bed.X + bed.Y + radius)) return 0;
        center = FindGround(bed, .14f, .14f);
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
        return AccumulateTyreStrips(center, strips, half, width, force, travel, slip, dt, predicted, plow, shear,
            sinkage, float.NaN, out pickup, collection, axle);
    }

    private float AccumulateTyreStrips(int center, ReadOnlySpan<TyreColumn> strips, float half, float width, float force,
        float travel, float slip, float dt, bool predicted, float plow, float shear, float sinkage, float solvedHeight,
        out SnowPayload pickup, SnowPayload[] collection, int axle)
    {
        pickup = default;
        float envelope = SnowTyreMaterial.Envelope(strips);
        if (!(envelope > 0)) return 0;
        float height = float.IsFinite(solvedHeight) ? Math.Clamp(solvedHeight, 0f, envelope) : MathF.Max(0, envelope - sinkage);
        if (!float.IsFinite(solvedHeight) && SnowTyreMaterial.Reaction(strips, width, height) > force + 1f)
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
    // Only the two measured bed hits bound travel. Never extend a patch from
    // wheel RPM, and never connect an airborne tick, correction, or another deck.
    internal void SweepSupportedTyre(Vec2 bed, int center, ReadOnlySpan<TyreColumn> columns, float solvedHeight,
        in WheelSnowLoad load, ref TyreTrail previous, uint nativeStep)
    {
        if (!collecting || predicting || columns.IsEmpty || !(load.Force > 0 && load.Seconds > 0 &&
            load.Sinkage > 0 && load.HalfLength > 0 && load.Width > 0 && load.TyreRadius > 0) ||
            !float.IsFinite(bed.X + bed.Y + solvedHeight + load.HalfLength + load.Width + load.Force +
                load.Travel + load.Slip + load.TangentX + load.Seconds + load.PlowWork + load.ShearWork + load.Sinkage) ||
            (uint)center >= (uint)Count || !Supported(center)) { previous = default; return; }
        int chainId = Topology.Nodes[center].ChainId;
        foreach (ref readonly var col in columns)
            if ((uint)col.Node >= (uint)Count || Topology.Nodes[col.Node].ChainId != chainId || !Supported(col.Node))
            { previous = default; return; }

        if (ReferenceEquals(previous.Binding, Topology) && previous.Step == nativeStep) return;
        var start = previous;
        float travelX = load.Travel * load.TangentX;
        int n = start.Samples(Topology, nativeStep, bed, travelX, load.HalfLength, SnowTopology.NodeSpacing);
        previous = new TyreTrail(Topology, nativeStep, center, bed, solvedHeight, travelX);
        if (n > 1 && ((uint)start.Center >= (uint)Count || Topology.Nodes[start.Center].ChainId != chainId ||
            !ContinuousBed(start.Center, center))) n = 1;

        var part = load with { Seconds = load.Seconds / n, Travel = load.Travel / n,
            ShearWork = load.ShearWork / n, PlowWork = load.PlowWork / n };
        if (n > 1)
        {
            // The contact transaction has not committed. All samples see the
            // same field, independent of truck/axle ordering. Share dt and work,
            // not force (N). Interpolate wheel clearance, not material depth.
            Span<TyreColumn> storage = stackalloc TyreColumn[TyreColumn.Capacity];
            ref readonly var chain = ref Topology.Chains[chainId];
            float skin0 = start.Bed.Y - Topology.Nodes[start.Center].GroundAt(start.Bed.X);
            float skin1 = bed.Y - Topology.Nodes[center].GroundAt(bed.X);
            for (int j = 1; j < n; ++j)
            {
                float t = (float)j / n;
                float x = start.Bed.X + (bed.X - start.Bed.X) * t;
                int idx = chain.NodeStart + Topology.BinarySearchChainX(in chain, x);
                Vec2 point = new(x, Topology.Nodes[idx].GroundAt(x) + skin0 + (skin1 - skin0) * t);
                int count = ReadTyre(idx, point, part.TyreRadius, false, storage);
                if (count == 0) continue;
                var slice = storage[..count];
                float height = start.Height + (solvedHeight - start.Height) * t;
                // A deeper pocket between measured hits cannot carry more than
                // the available axle force. Use the actual intermediate strips.
                if (SnowTyreMaterial.Reaction(slice, part.Width, height) > part.Force + 1f)
                {
                    float high = SnowTyreMaterial.Envelope(slice);
                    for (int k = 0; k < 18; ++k)
                    {
                        float mid = (height + high) * .5f;
                        if (SnowTyreMaterial.Reaction(slice, part.Width, mid) > part.Force) height = mid;
                        else high = mid;
                    }
                    height = high;
                }
                StampSupportedTyre(point, idx, slice, height, in part);
            }
        }
        // The endpoint is the native suspension's original pre-commit window.
        StampSupportedTyre(bed, center, columns, solvedHeight, in part);
    }

    private bool ContinuousBed(int first, int last)
    {
        if (first > last) (first, last) = (last, first);
        // Extremely dense or discontinuous modded geometry must not turn a
        // recovery jump into an unbounded walk through the topology.
        if (last - first > TyreTrail.MaxSamples * 8) return false;
        for (int i = first; i <= last; ++i)
        {
            ref readonly var node = ref Topology.Nodes[i];
            if (!Supported(i) || node.IsBridge || !(HTread[i] > 0f)) return false;
            if (i == first) continue;
            ref readonly var left = ref Topology.Nodes[i - 1];
            if (node.LeftX > left.RightX + .005f ||
                MathF.Abs(node.GroundAt(node.LeftX) - left.GroundAt(node.LeftX)) > .025f) return false;
        }
        return true;
    }

    private void StampSupportedTyre(Vec2 bed, int center, ReadOnlySpan<TyreColumn> columns, float solvedHeight,
        in WheelSnowLoad load)
    {
        float velX = load.Travel * load.TangentX / load.Seconds;
        float slip = load.TangentX < 0f ? -load.Slip : load.Slip;
        using var entry = Journal?.Capture(SnowOp.WheelSupported, bed, load.HalfLength + .08f, 0,
            [center, load.TyreRadius, solvedHeight, load.HalfLength, load.Width, load.Force, velX,
                slip, load.Seconds, load.PlowWork, load.ShearWork, load.Sinkage]);
        AccumulateTyreStrips(center, columns, load.HalfLength, load.Width, load.Force, velX, slip,
            load.Seconds, false, load.PlowWork, load.ShearWork, load.Sinkage, solvedHeight, out _, load.Collection, load.Axle);
    }

    internal void ReplaySupportedTyre(Vec2 bed, int center, float radius, float solvedHeight, float halfLength,
        float width, float force, float velX, float slip, float dt, float plowWork, float shearWork, float sinkage)
    {
        if ((uint)center >= (uint)Count || !Supported(center) || !(radius > 0 && halfLength > 0 && width > 0 && force > 0 && dt > 0) ||
            !float.IsFinite(bed.X + bed.Y + radius + solvedHeight + halfLength + width + force + velX + slip +
                dt + plowWork + shearWork + sinkage)) return;
        Span<TyreColumn> storage = stackalloc TyreColumn[TyreColumn.Capacity];
        int n = ReadTyre(center, bed, radius, false, storage);
        AccumulateTyreStrips(center, storage[..n], halfLength, width, force, velX, slip, dt, false,
            plowWork, shearWork, sinkage, solvedHeight, out _, null, 0);
    }

    // Same support as ReadBelly, with physically delivered normal load and plow
    // work. A grazing strip can shear without bearing weight; an unloaded strip
    // with no mechanical work cannot cut a rut because its geometry intersects.
    internal float StampLoadedSkid(Vec2 point, int center, float half, float width, float slope, float velX,
        float dt, float normalForce, float plowWork)
    {
        if (!collecting || predicting || !(half > 0 && width > 0 && dt > 0) ||
            !(normalForce > 0 || plowWork > 0) ||
            !float.IsFinite(point.X + point.Y + half + width + slope + velX + dt + normalForce + plowWork) ||
            (uint)center >= (uint)Count || !Supported(center)) return 0f;
        ref readonly var src = ref Topology.Nodes[center];
        ref readonly var chain = ref Topology.Chains[src.ChainId];
        float radius = MathF.Min(half, 3.60f);
        int start = strips.Count, first = center, last = center;
        while (first > chain.NodeStart && Topology.Nodes[first - 1].RightX >= point.X - radius && Supported(first - 1)) first--;
        while (last + 1 < chain.NodeStart + chain.NodeCount && Topology.Nodes[last + 1].LeftX <= point.X + radius && Supported(last + 1)) last++;
        using var entry = Journal?.Capture(SnowOp.BellyLoaded, point, radius, 0,
            [center, half, width, slope, velX, dt, normalForce, plowWork]);

        float area = width * 2f * radius * src.InvNormalY;
        float pressure = MathF.Max(0f, normalForce) / MathF.Max(.001f, area);
        float energyPerArea = MathF.Max(0f, plowWork) / MathF.Max(.001f, area);
        float travel = MathF.Min(2f * radius, MathF.Abs(velX) * dt);
        for (int i = first; i <= last; i++)
        {
            ref readonly var node = ref Topology.Nodes[i];
            float dx = node.X - point.X;
            float shared = MathF.Min(node.RightX, point.X + radius) - MathF.Max(node.LeftX, point.X - radius);
            if (!(shared > 0f)) continue;
            float coverage = Math.Clamp(shared / node.Width, 0f, 1f);
            var q = Section(i, false);
            float clearance = (point.Y + slope * dx - node.GroundY) * node.NormalY;
            if (clearance < 0f || clearance >= q.Back || q.Mass <= 0) continue;
            var snow = Strata(i);
            float overlap = q.Back - clearance;
            float maxCut = SnowTyreMaterial.PermanentStroke(q.Back, overlap);
            if (!(maxCut > 0f)) continue;

            var indent = new SnowIndentation(in snow, q.Back, width, pressure, travel, dt, overlap);
            float squeeze = MathF.Min(maxCut, indent.Plastic);
            float skim = MathF.Min(maxCut - squeeze, energyPerArea /
                MathF.Max(1f, SnowMaterial.YieldPressure(snow.Density, snow.Bond) + SnowMaterial.Cohesion(snow.Density, snow.Bond)));
            float backCut = (squeeze + skim) * coverage;
            float treadCut = MathF.Max(0f, q.Tread - (q.Back - backCut));
            if (backCut <= .000001f) continue;
            double push = SnowUnits.LaneArea(node.ArcWidth) * skim * coverage * snow.Density;
            strips.Add(new ContactStrip(i, SnowOp.Belly, first, last, pressure * coverage, width, travel, velX, 0f, dt,
                backCut, treadCut, push, 0, .5f + .5f * MathF.Sign(velX)));
        }
        return FinishLoad(start, false, out _);
    }
}
