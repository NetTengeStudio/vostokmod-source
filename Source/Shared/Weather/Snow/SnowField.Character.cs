using System;
using Vostok.Core;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    private struct FootPrediction
    {
        internal double Mass, Packed;
        internal float Bond, Active, Back, Tread;
        internal bool Pressed;
    }

    private readonly FootPrediction[] footPredictions;
    private readonly float[] elasticDepth;
    private readonly int[] elasticNodes;
    private int elasticCount;

    internal float BearingDepth(int i) => MathF.Max(0, VisualTread(i) - elasticDepth[i]) * Topology.Nodes[i].InvNormalY;

    internal void RecoverElastic(float dt)
    {
        float recovery = MathF.Exp(-17 * dt);
        for (int k = elasticCount - 1; k >= 0; --k)
        {
            int i = elasticNodes[k];
            float next = elasticDepth[i] * recovery;
            if (next < .00004f)
            {
                next = 0;
                elasticNodes[k] = elasticNodes[--elasticCount];
            }
            elasticDepth[i] = next;
            TouchNode(i);
        }
    }

    private void CompressElastic(int i, float stroke)
    {
        if (stroke <= elasticDepth[i] || stroke <= .00004f) return;
        if (elasticDepth[i] == 0) elasticNodes[elasticCount++] = i;
        elasticDepth[i] = stroke;
        TouchNode(i);
    }

    internal int ContactColumn(Vec2 point, float clearance, bool predicted)
    {
        if (!float.IsFinite(point.X + point.Y + clearance)) return -1;
        Span<int> chains = stackalloc int[64];
        int n = Topology.QueryChainsX(point.X - .04f, point.X + .04f, chains);
        int hit = -1;
        float best = float.MaxValue;
        for (int k = 0; k < n; ++k)
        {
            ref readonly var ch = ref Topology.Chains[chains[k]];
            if (point.Y < ch.Bounds.Bottom - .11f || point.Y > ch.Bounds.Top + MaxWireDepth + clearance) continue;
            int i = ch.NodeStart + Topology.BinarySearchChainX(in ch, point.X);
            ref readonly var node = ref Topology.Nodes[i];
            if (MathF.Abs(node.X - point.X) > .56f * node.Width || !Supported(i) || node.NormalY < .45f) continue;
            float depth = predicted ? VisualBack(i) : HBack[i];
            float y = (point.Y - node.GroundAt(point.X)) * node.NormalY;
            if (y < -.10f || depth < MinRenderDepth || y > depth + clearance) continue;
            float distance = MathF.Abs(y - (predicted ? VisualTread(i) : HTread[i]));
            if (distance >= best) continue;
            best = distance;
            hit = i;
        }
        return hit;
    }

    private FootPrediction Section(int i, bool predicted)
    {
        float back = predicted ? VisualBack(i) : HBack[i], tread = predicted ? VisualTread(i) : HTread[i];
        if (predicted && predActive[i])
        {
            ref readonly var q = ref footPredictions[i];
            if (q.Mass > 0 && MathF.Abs(q.Back - back) + MathF.Abs(q.Tread - tread) < .000001f) return q;
        }
        return new FootPrediction { Back = back, Tread = tread, Mass = Mass(i), Packed = CompactedMass[i],
            Active = ActiveCompaction[i], Bond = Crust[i], Pressed = pressedTread[i] };
    }

    internal SnowStrata Strata(int i, bool predicted = false)
    {
        var q = Section(i, predicted);
        return new SnowStrata(Topology.Nodes[i].ArcWidth, q.Back, q.Tread, q.Mass, q.Packed, q.Bond, MeltFilm[i], q.Active);
    }

    private void WriteContact(int i, in FootPrediction q, bool predicted, bool pressure, SnowOp kind)
    {
        if (predicted)
        {
            SetPredictedProfile(i, q.Back, q.Tread);
            footPredictions[i] = q;
            footPredictions[i].Pressed = (pressure || q.Pressed) && q.Back - q.Tread > .0005f;
            return;
        }
#if SNOW_RD
        float beforeB = HBack[i], beforeT = HTread[i];
        double beforeM = Mass(i);
#endif
        Store(i, q.Back, q.Tread, q.Mass, q.Packed, pressure);
        if (pressure && (HBack[i] - HTread[i] > .0005f || CompactionAt(i) > .08f)) pressedTread[i] = true;
        if (kind == SnowOp.Wheel && pressure && SnowTuning.VehicleFrontCutBlend > 0.001f)
        {
            float rutGap = HBack[i] - HTread[i];
            if (rutGap > 0.035f)
            {
                float cut = Math.Clamp((rutGap - 0.025f) * 2.2f * SnowTuning.VehicleFrontCutBlend, 0f, 0.72f);
                if (cut > vehicleFrontCut[i])
                {
                    vehicleFrontCut[i] = cut;
                    float targetMask = MathF.Min(baseFrontMask[i], 1f - cut);
                    if (targetMask < FrontMask[i] - 0.002f) FrontMask[i] = targetMask;
                }
            }
        }
        ActiveCompaction[i] = q.Active;
        Crust[i] = q.Bond;
        int chain = Topology.Nodes[i].ChainId;
        chainMaxHeight[chain] = MathF.Max(chainMaxHeight[chain], HBack[i]);
#if SNOW_RD
        SnowMutationTrace.Record(i, kind == SnowOp.Wheel ? SnowMutationSource.Tyre :
            kind == SnowOp.Deposit ? SnowMutationSource.Deposit : kind == SnowOp.Foot ? SnowMutationSource.Foot : SnowMutationSource.Body, beforeB, HBack[i], beforeT, HTread[i], Mass(i) - beforeM);
#endif
        // Do not trigger cascading repose slumping from inside compacted wheel rut floors;
        // extruded berm deposits (SnowOp.Deposit) still settle naturally.
        MarkDirty(i, true, kind != SnowOp.Wheel);
    }

    private float Indent(Vec2 sole, Vec2 heel, Vec2 toe, float pressure, float descent, float slip,
        float distance, float dt, bool predicted, bool body)
    {
        if (!(pressure > 0 && dt > 0) || !float.IsFinite(sole.X + sole.Y + heel.X + heel.Y + toe.X + toe.Y +
            pressure + descent + slip + distance + dt)) return 0;
        int center = ContactColumn(sole, .00005f, predicted);
        if (center < 0) return 0;
        ref readonly var cn = ref Topology.Nodes[center];
        ref readonly var chain = ref Topology.Chains[cn.ChainId];
        float span = Math.Clamp(MathF.Abs(heel.X - toe.X), .065f, body ? 2.8f : .45f);
        float length = span * cn.InvNormalY;
        float width = body ? Math.Clamp(length * .64f, .085f, .36f) : Math.Clamp(length * .44f, .08f, .145f);
        float half = .5f * span;
        float bevel = MathF.Min(.062f, half * .55f), radius = half + bevel;
        float pitch = toe.X == heel.X ? 0 : (toe.Y - heel.Y) / (toe.X - heel.X);
        int first = center, last = center;
        while (first > chain.NodeStart && Topology.Nodes[first - 1].X > sole.X - radius && Supported(first - 1)) first--;
        while (last + 1 < chain.NodeStart + chain.NodeCount && Topology.Nodes[last + 1].X < sole.X + radius && Supported(last + 1)) last++;
        Span<float> weights = stackalloc float[96];
        Span<float> penetration = stackalloc float[96];
        if (last - first + 1 > weights.Length) return 0;
        float integral = 0;
        for (int i = first; i <= last; ++i)
        {
            ref readonly var node = ref Topology.Nodes[i];
            float x = node.X - sole.X;
            float w = QuinticFade((MathF.Abs(x) - half + bevel) / (2 * bevel));
            float y = .5f * (heel.Y + toe.Y) + Math.Clamp(x, -half, half) * pitch;
            float clearance = (y - node.GroundY) * node.NormalY - (predicted ? VisualTread(i) : HTread[i]);
            if (clearance > .00005f) w = 0;
            penetration[i - first] = MathF.Max(0, -clearance);
            weights[i - first] = w;
            integral += w * node.ArcWidth;
        }
        if (!(integral > 0)) return 0;
        float peak = pressure * MathF.Min(2.4f, length / integral);
        int start = strips.Count;
        for (int i = first; i <= last; ++i)
        {
            float p = MathF.Min(220000, peak * weights[i - first]);
            if (p < 1 || (predicted ? VisualTread(i) : HTread[i]) < MinRenderDepth) continue;
            strips.Add(new ContactStrip(i, body ? SnowOp.Prone : SnowOp.Foot, first, last,
                p, width, distance, slip, descent, dt, Penetration: penetration[i - first],
                Edge: 1.18f * (radius - MathF.Abs(Topology.Nodes[i].X - sole.X)) * cn.InvNormalY));
        }
        return FinishLoad(start, predicted, out _);
    }

    public float StampFootContinuous(Vec2 prevSole, Vec2 curSole, Vec2 heel, Vec2 toe,
        float stanceWeight, float downSpeed, float velX, float dt, bool predicted, byte eventKind = 0, float relaxation = 0f)
    {
        using var opScope = predicted ? BeginClientOp() : default;
        using var entry = predicted ? null : Journal?.Capture(SnowOp.Foot, curSole, .14f, 0,
            [heel.X, heel.Y, toe.X, toe.Y, stanceWeight, downSpeed, velX, dt, eventKind, relaxation]);
        return Indent(curSole, heel, toe, SnowLocomotion.ReferencePressure * stanceWeight, downSpeed, velX,
            MathF.Abs(velX) * MathF.Max(dt, relaxation), dt, predicted, false);
    }

    public float StampFoot(Vec2 heel, Vec2 toe, float bootWidth, float normalForce, Vec2 footVel, float dt,
        bool predicted, byte eventKind = 0, float tangentForce = 0f)
    {
        if (!(normalForce > 0 && bootWidth > 0 && dt > 0)) return 0;
        Vec2 sole = new(.5f * (heel.X + toe.X), MathF.Min(heel.Y, toe.Y));
        float area = MathF.Max(.003f, bootWidth * (toe - heel).Length());
        float load = normalForce / (area * SnowLocomotion.ReferencePressure);
        float slip = footVel.X;
        if (slip == 0 && tangentForce != 0) slip = tangentForce / normalForce;
        return StampFootContinuous(sole, sole, heel, toe, load, MathF.Max(0, -footVel.Y), slip, dt, predicted, eventKind);
    }

    public float StampFoot(Vec2 worldPos, float halfWidth, float downSpeed, float velX, float bodyMass, bool predicted, float? soleY = null)
    {
        float half = Math.Clamp(halfWidth, .09f, .18f);
        float y = soleY ?? worldPos.Y;
        float force = SnowLocomotion.Load(bodyMass, 1, downSpeed, 1);
        return StampFoot(new Vec2(worldPos.X - half, y), new Vec2(worldPos.X + half, y),
            .115f, force, new Vec2(velX, -downSpeed), SnowJournal.Dt, predicted);
    }

    internal float StampProne(Vec2 sole, float halfSpan, float pressurePa, float impulsePerArea,
        float velX, float dt, bool predicted, bool emitImpact = true)
    {
        using var entry = predicted ? null : Journal?.Capture(SnowOp.Prone, sole, halfSpan, 0,
            [halfSpan, pressurePa, impulsePerArea, velX, dt]);
        int i = ContactColumn(sole, .00005f, predicted);
        if (i < 0) return 0;
        Vec2 axis = new(halfSpan, Topology.Nodes[i].Slope * halfSpan);
        float pressure = pressurePa + MathF.Max(0, impulsePerArea) / SnowLocomotion.ArrestTime;
        float descent = SnowMaterial.Gravity * impulsePerArea / MathF.Max(1, pressurePa);
        return Indent(sole, sole - axis, sole + axis, pressure, descent, velX, MathF.Abs(velX) * dt, dt, predicted, true);
    }

    public float SweepFootCarry(Vec2 prevSole, Vec2 curSole, Vec2 footVel, float dt, ref SnowPayload carry, bool predicted)
    {
        if (!(dt > 0) || !float.IsFinite(curSole.X + curSole.Y + prevSole.X + prevSole.Y + footVel.X + footVel.Y + dt)) return 0;
        using var entry = predicted ? null : Journal?.Capture(SnowOp.FootCarry, curSole, .18f, 0,
            [prevSole.X, prevSole.Y, footVel.X, footVel.Y, dt, carry.Stain], carry.Mass, carry.Volume);
        if (!predicted && carry.Mass > 0) DepositPayload(curSole, .24f, ref carry);
        float travel = (curSole - prevSole).Length();
        if (travel < .0005f || travel > .65f) return 0;
        int i = ContactColumn(curSole, 0, predicted);
        if (i < 0) return 0;
        ref readonly var node = ref Topology.Nodes[i];
        float buried = (predicted ? VisualTread(i) : HTread[i]) - (curSole.Y - node.GroundAt(curSole.X)) * node.NormalY;
        if (buried <= .01f) return 0;
        var snow = Strata(i, predicted);
        float slip = footVel.X * node.NormalY - footVel.Y * node.NormalX;
        float p = snow.Plowing(.11f, buried, slip) / .025f;
        Vec2 axis = new(.115f, .115f * node.Slope);
        return Indent(curSole, curSole - axis, curSole + axis, p, 0, slip, travel, dt, predicted, false);
    }
}
