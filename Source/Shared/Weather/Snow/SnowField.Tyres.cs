using System;
using Vostok.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    // A section is a trapezoid with area (back + tread) / 2. Both edges
    // move under pressure. Only the exported part of the area loses mass.
    private float RollTyre(in SnowChain chain, int center, Vec2 contact, float half, float width,
        float force, float travel, float slip, float dt, bool predicted, float plow, float shear, float tyreRadius, out SnowPayload pickup)
    {
        pickup = default;
        if (!float.IsFinite(half + width + travel + slip + plow + shear + dt + tyreRadius)) return 0f;
        float rim = travel + slip;
        float ratio = MathF.Abs(WheeledSnow.SlipRatio(rim, travel));
        float spin = MathF.Abs(rim) > MathF.Abs(travel)
            ? SmoothStep(.22f, .85f, ratio) * SmoothStep(.25f, 1.5f, MathF.Abs(slip)) : 0f;
        float advance = MathF.Abs(travel) * dt;
        float patch = Math.Clamp(half + .06f, .18f, .95f);
        float radius = MathF.Max(patch, 1.12f * tyreRadius);
        int steps = (int)MathF.Ceiling((radius + advance) / SnowTopology.NodeSpacing) + 1;
        int middle = Topology.Nodes[center].LocalIndex;
        int first = chain.NodeStart + Math.Max(0, middle - steps);
        int last = chain.NodeStart + Math.Min(chain.NodeCount - 1, middle + steps);
        float pressure = force / (2f * patch * MathF.Max(.12f, width));
        float cutting = Math.Clamp(plow / MathF.Max(1f, force * advance), 0f, 1f);
        float shearStroke = MathF.Min(MathF.Abs(slip) * dt, .12f);
        float dig = spin * (1f - SmoothStep(.5f, 3f, MathF.Abs(travel))) *
            (.09f * shearStroke + .25f * MathF.Min(shearStroke, shear / force));
        float maxDrop = 0f;
        SnowPayload bow = default, trail = default;
        for (int i = first; i <= last; ++i)
        {
            ref readonly SnowTopologyNode n = ref Topology.Nodes[i];
            if (!Supported(i)) continue;
            float dx = n.X - contact.X;
            float dist = MathF.Abs(dx + Math.Clamp(-dx, MathF.Min(0f, travel * dt), MathF.Max(0f, travel * dt)));
            if (dist >= radius) continue;
            // Idempotent exact circular tire envelope: z_tire(x) = R - sqrt(max(0, R^2 - x^2)).
            // Repeated contact at rest converges to the true rubber arc without planing flat.
            float rise = radius - MathF.Sqrt(MathF.Max(0f, radius * radius - dist * dist));
            float w = QuinticFade(Math.Clamp((dist / radius - .65f) / .35f, 0f, 1f));
            float back = predicted ? VisualBack(i) : HBack[i];
            float tread = predicted ? VisualTread(i) : HTread[i];
            if (tread < MinSupportDepth || back < tread) continue;

            float rho = Density[i];
            float loose = 1f - SnowMaterial.CompactionMetric(rho);
            float bottom = MathF.Max(0f, (contact.Y - n.GroundAt(contact.X)) * n.NormalY);
            float pad = MathF.Min(tread, SnowTuning.TyreBearingPad);
            float floor = Math.Clamp(bottom + rise, pad, tread);
            float excavation = MathF.Min(dig * QuinticFade(MathF.Min(1, dist / patch)), MathF.Max(0f, floor - SnowTuning.MinResidualPad - rise));
            floor -= excavation;
            // The lateral shoulder may only descend into available snow.
            // Use the wheel's support plane, not a fraction of the last rut.
            float lip = SnowTuning.FrontLipRatio;
            // Ground probes touch the fixture skin before the rendered rubber.
            const float skin = .008f;
            float crest = Math.Clamp(floor + (SnowTuning.TyreCoverMetres + skin) * n.NormalY / lip, floor, back);
            float nextTread = tread + (floor - tread) * w;
            float nextBack = back + (crest - back) * w;
            float drop = tread - nextTread;
            bool stationary = MathF.Abs(travel) < 0.08f && MathF.Abs(slip) < 0.08f;
            float deadband = stationary ? 0.0025f : 0.00001f;
            if (MathF.Max(drop, back - nextBack) < deadband)
            {
                // Even a trailing axle can pick up a dusting from a packed shoulder.
                // Transfer only the mass in excess of a bonded, compacted core.
                float sweep = advance + spin * shearStroke;
                if (!predicted && !stationary && dist < patch && sweep > 0.0008f && rho > 300f)
                {
                    float volume = NodeVolume(i);
                    float skim = .0018f * MathF.Min(1f, sweep / (2 * patch)) * n.ArcWidth;
                    double mass = Math.Min(MassShare(i, skim), Mass(i) - 300 * volume);
                    if (mass > 0)
                    {
                        Withdraw(i, back, tread, mass);
                        pickup.Add(new SnowPayload { Mass = mass, Volume = mass / rho, Stain = Stain[i] });
                        MarkDirty(i, isContact: true, queueSlump: false);
                    }
                }
                continue;
            }
            maxDrop = MathF.Max(maxDrop, drop);
            if (predicted)
            {
                ApplyPredictedDepression(i, nextBack, nextTread, DefaultPredictionHold);
                continue;
            }

            float moving = SmoothStep(.02f, .5f, MathF.Abs(travel));
            float lateral = moving * loose * (.10f + .18f * cutting);
            float excavated = Math.Clamp(excavation * w / MathF.Max(.00001f, drop), 0f, 1f);
            float displaced = lateral + (1f - lateral) * excavated;
            pressedTread[i] = true;
            double moved = CompactNodeInPlace(i, nextBack, nextTread, displaced);
#if SNOW_RD
            SnowMutationTrace.Record(i, SnowMutationSource.Tyre, back, HBack[i], tread, HTread[i], -moved);
#endif
            if (moved > 0)
            {
                var looseSnow = new SnowPayload { Mass = moved, Volume = moved / MathF.Max(SnowMaterial.FreshDensity, rho), Stain = Stain[i] };
                // Limit pickup by the length of tread actually entering the contact.
                float swept = MathF.Abs(rim) * dt / (2 * radius);
                double capacity = swept * n.ArcWidth * TreadSnow.PocketDepth;
                pickup.Add(looseSnow.TakeVolume(Math.Min(capacity, looseSnow.Volume * (.28 + .22 * spin))));
                double frontShare = travel == 0f ? 0 : (.62 + .18 * cutting) * (1 - spin);
                bow.Add(looseSnow.TakeVolume(looseSnow.Volume * frontShare));
                trail.Add(looseSnow);
            }
            float oldBearing = SnowBearingProfile.RawBearingThickness(back * n.InvNormalY, tread * n.InvNormalY, ActiveCompaction[i]);
            float hardening = 1f - MathF.Exp(-pressure * w / SnowMaterial.YieldPressure(rho, Crust[i]));
            float next = MathF.Max(ActiveCompaction[i], MathF.Max(SnowMaterial.CompactionMetric(Density[i]),
                ActiveCompaction[i] + (1f - ActiveCompaction[i]) * hardening * drop / tread));
            if (SnowBearingProfile.RawBearingThickness(nextBack * n.InvNormalY, nextTread * n.InvNormalY, next) <= oldBearing + .00001f)
                ActiveCompaction[i] = next;
            Crust[i] *= 1f - hardening;
            MarkDirty(i, isContact: true, queueSlump: back - nextBack > .003f);
        }

        // Smooth, normalized mounds outside the loaded footprint. A clipped
        // deposit returns its unused payload instead of losing mass at a cap.
        if (!predicted)
        {
            float reach = radius + .34f;
            DepositTyreBank(center, contact, MathF.Sign(travel) * reach, ref bow, ref pickup);
            float rear = -MathF.Sign(spin > 0 ? rim : travel);
            DepositTyreBank(center, contact, rear * (reach + advance), ref trail, ref pickup);
            // The circular tyre is tangent to a vertical line at its edge.
            // Snow leaving the loaded patch cannot sustain that gradient.
            // Check the swept interval before a following axle can read it.
            if (maxDrop > 0f)
            {
                for (int i = first; i < last; i++)
                {
                    if (!Supported(i) || !Supported(i+1)) continue;
                    float gap = MathF.Max(MathF.Abs(TreadDepth(i)-TreadDepth(i+1)),
                                          MathF.Abs(Depth(i)-Depth(i+1)));
                    if (gap <= 1.34f * (Topology.Nodes[i+1].X - Topology.Nodes[i].X)) continue;
                    RelaxBodySection(in chain, first-chain.NodeStart, last-chain.NodeStart);
                    break;
                }
            }
        }
        return maxDrop;
    }

    private void DepositTyreBank(int center, Vec2 at, float offset, ref SnowPayload bank, ref SnowPayload pickup)
    {
        if (bank.Mass <= 0) return;
        ref readonly SnowChain ch = ref Topology.Chains[Topology.Nodes[center].ChainId];
        float x = at.X + offset;
        int target = ch.NodeStart + Topology.BinarySearchChainX(in ch, x);
        DepositPayload(new Vec2(x, at.Y), .75f, ref bank, target);
        if (bank.Mass <= 0) return;
        DepositPayload(at, 1.5f, ref bank, center);
        pickup.Add(bank);
    }
}
