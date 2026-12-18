using System;
using Vostok.Core;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    internal static float RadialFlux(float squaredDistance, float radius)
    {
        if (!(radius > 0) || !float.IsFinite(radius + squaredDistance)) return 0;
        float t = Math.Clamp(1 - squaredDistance / (radius * radius), 0, 1);
        return t * t;
    }

    // One metre of transverse span. Integral of (1 - x²/R²)² is 16R/15.
    // Normalize across visible decks to avoid spending the same energy twice.
    internal double Melt(Vec2 source, float radius, float joules)
    {
        using var entry = Journal?.Capture(SnowOp.Melt,source,radius,0,[radius,joules]);
        if (!(joules > 0 && radius > 0) || !float.IsFinite(source.X + source.Y + radius + joules)) return 0;
        const double latentHeat = 334000;
        double weight = 0, melted = 0;
        for (int pass = 0; pass < 2; ++pass)
        {
            foreach (ref readonly var chain in Topology.Chains.AsSpan())
            {
                if (chain.RightPoint.X < source.X - radius || chain.LeftPoint.X > source.X + radius) continue;
                int start = Math.Max(0, Topology.BinarySearchChainX(in chain, source.X - radius) - 1);
                int end = Math.Min(chain.NodeCount, Topology.BinarySearchChainX(in chain, source.X + radius) + 2);
                for (int k = start; k < end; ++k)
                {
                    int i = chain.NodeStart + k;
                    ref readonly var n = ref Topology.Nodes[i];
                    double mass = Mass(i);
                    if (mass <= 0 || !Supported(i)) continue;
                    Vec2 surface = new(n.X, n.GroundY + HBack[i] * n.InvNormalY + .005f);
                    float flux = RadialFlux((surface - source).LengthSquared(), radius);
                    if (flux <= 0 || !Grid.Geometry.SegmentClear(source, surface)) continue;
                    double w = n.Width * flux;
                    if (pass == 0) { weight += w; continue; }
                    double dm = Math.Min(mass, joules * w / (latentHeat * weight));
                    float keep = (float)(1 - dm / mass);
                    float prevFilm = MeltFilm[i];
                    float nextFilm = keep > 0 ? 1f - (1f - prevFilm) * MathF.Exp(-(float)dm / (.08f * n.ArcWidth)) : 0f;
                    // Wet-snow capillary pore collapse (metamorphic settlement): meltwater densifies loose powder
                    // toward wet-snow density (~380-450 kg/m3) while strictly conserving dry mass (Mass_new = Mass_old - dm).
                    float dFilm = MathF.Max(0f, nextFilm - prevFilm);
                    float newMass = (float)(mass - dm);
                    float minWetVol = newMass / 440f;
                    float curVol = NodeVolume(i);
                    float minSettle = MathF.Min(1f, minWetVol / MathF.Max(1e-6f, curVol * keep));
                    float settleFactor = keep > 0f && curVol * keep > minWetVol
                        ? Math.Clamp(1f - dFilm * 0.22f * Math.Clamp(1f - Density[i] / 420f, 0f, 1f), minSettle, 1f)
                        : 1f;
                    float hScale = keep * settleFactor;
                    Withdraw(i, HBack[i] * hScale, HTread[i] * hScale, dm);
                    Crust[i] *= keep;
                    if (keep > 0) MeltFilm[i] = nextFilm;
                    if (keep == 0) ActiveCompaction[i] = Stain[i] = 0;
                    MarkDirty(i, false, false);
                    melted += dm;
                }
            }
            if (weight <= 0) break;
            weight = Math.Max(weight, radius * (16.0 / 15));
        }
        return melted;
    }

    // Surface refreezing thermodynamics: when ambient temperature drops below -1.5C
    // (e.g. -45C polar night after a barrel fire goes out), liquid MeltFilm refreezes into solid Crust glaze.
    internal bool StepThermodynamics(int idx, float ambientTempC, float dt)
    {
        float film = MeltFilm[idx];
        if (film <= 0.004f || ambientTempC >= -1.5f || !(dt > 0f) || HBack[idx] < MinRenderDepth)
            return false;
        float coldScale = Math.Clamp((-ambientTempC - 1.5f) / 43.5f, 0.05f, 1.5f);
        float freezeFrac = 1f - MathF.Exp(-0.14f * coldScale * dt);
        float frozen = film * freezeFrac;
        if (frozen <= 1e-5f) return false;
        float nextFilm = film - frozen;
        MeltFilm[idx] = nextFilm < 0.003f ? 0f : nextFilm;
        Crust[idx] = Math.Clamp(Crust[idx] + frozen * 0.92f, 0f, 1f);
        return true;
    }

    // 3-phase regularized Sedov-Taylor blast crater:
    //   r_reg = sqrt(r^2 + r_c^2) eliminates r=0 singularity/spike and prevents erasure to zero;
    //   Phase 1: shock-compacted residual floor (>= max(0.10m, 20% depth)) with soot Stain;
    //   Phase 2: smooth sin^2 rim berm at r in [0.68R, 1.15R];
    //   Phase 3: pairwise-aggregated ejecta strictly bounded by SnowFlights free slots (0 lost mass).
    internal void DisperseSnow(Vec2 source, float radius)
    {
        using var entry = Journal?.Capture(SnowOp.Scatter,source,radius,.16f,[radius]);
        if (!(radius > 0) || !float.IsFinite(source.X + source.Y + radius)) return;
        float rc = MathF.Max(0.18f, 0.25f * radius);
        float rcSq = rc * rc;
        float invMaxR = 1f / radius;

        foreach (ref readonly var chain in Topology.Chains.AsSpan())
        {
            if (chain.RightPoint.X < source.X - radius * 1.25f || chain.LeftPoint.X > source.X + radius * 1.25f) continue;
            int mid = Topology.BinarySearchChainX(in chain, source.X);
            int span = 2 + (int)MathF.Ceiling(radius / SnowTopology.NodeSpacing);

            // Count candidate nodes first so ejecta is pairwise-aggregated to fit FreeSlotCount strictly
            int freeSlots = Math.Max(0, SnowFlights.Capacity - Flights.Count - 2);
            int candidateCount = 0;
            for (int k = 0; k <= 2 * span; k++)
            {
                int local = mid + ((k & 1) == 0 ? k / 2 : -(k + 1) / 2);
                if ((uint)local >= (uint)chain.NodeCount) continue;
                int i = chain.NodeStart + local;
                if (HBack[i] <= 0.02f || !Supported(i)) continue;
                ref readonly var n = ref Topology.Nodes[i];
                Vec2 surf = new(n.X, n.GroundY + HBack[i] * n.InvNormalY + .01f);
                if ((surf - source).LengthSquared() < radius * radius) candidateCount++;
            }
            int pairStride = freeSlots > 0 ? Math.Max(1, (candidateCount + freeSlots - 1) / freeSlots) : int.MaxValue;

            SnowPayload rimLeft = default, rimRight = default;
            SnowPayload pendingFlight = default;
            Vec2 pendingPos = default, pendingVel = default;
            int pendingCount = 0;

            void FlushFlight()
            {
                if (pendingFlight.Mass <= 0) return;
                Vec2 avgPos = pendingPos / Math.Max(1, pendingCount);
                Vec2 avgVel = pendingVel / Math.Max(1, pendingCount);
                if (Flights.CanAcceptSpill)
                {
                    if (!Flights.Launch(avgPos, avgVel, ref pendingFlight, 0.14f) && pendingFlight.Mass > 0)
                    {
                        if (avgPos.X < source.X) rimLeft.Add(pendingFlight); else rimRight.Add(pendingFlight);
                    }
                }
                else
                {
                    if (avgPos.X < source.X) rimLeft.Add(pendingFlight); else rimRight.Add(pendingFlight);
                }
                pendingFlight = default; pendingPos = default; pendingVel = default; pendingCount = 0;
            }

            for (int k = 0; k <= 2 * span; k++)
            {
                int local = mid + ((k & 1) == 0 ? k / 2 : -(k + 1) / 2);
                if ((uint)local >= (uint)chain.NodeCount) continue;
                int i = chain.NodeStart + local;
                ref readonly var n = ref Topology.Nodes[i];
                if (HBack[i] <= 0.02f || !Supported(i)) continue;
                Vec2 surface = new(n.X, n.GroundY + HBack[i] * n.InvNormalY + .01f);
                Vec2 offset = surface - source;
                float rSq = offset.LengthSquared();
                if (rSq >= radius * radius || !Grid.Geometry.SegmentClear(source, surface)) continue;

                // Regularized Sedov-Taylor profile: smooth flat bowl at r=0, zero erasure to zero
                float rReg = MathF.Sqrt(rSq + rcSq);
                float normReg = Math.Clamp((rReg - rc) / MathF.Max(0.05f, radius - rc), 0f, 1f);
                float bowl = (1f - normReg * normReg);
                bowl *= bowl;
                float floorKeep = MathF.Max(MathF.Min(HBack[i], 0.10f * n.NormalY), HBack[i] * 0.20f);
                float maxRemovable = MathF.Max(0f, HBack[i] - floorKeep);
                float removeDepth = maxRemovable * Math.Clamp(bowl * 0.85f, 0f, 0.85f);
                if (removeDepth <= 0.002f) continue;

                float newBack = MathF.Max(floorKeep, HBack[i] - removeDepth);
                float newTread = MathF.Min(HTread[i], newBack);
                double oldVol = NodeVolume(i);
                double newVol = Volume(i, newBack, newTread);
                double removedVol = Math.Max(0.0, oldVol - newVol);
                if (removedVol <= 1e-7) continue;

                // Shock-wave floor compaction (retains 22% of displaced mass in compressed floor + adds blast soot)
                double ejectedMass = MassShare(i, removedVol) * 0.78;
                double maxFloorMass = newVol * SnowMaterial.MaxDensity;
                if (Mass(i) - ejectedMass > maxFloorMass) ejectedMass = Math.Max(0.0, Mass(i) - maxFloorMass);
                double ejectedVol = ejectedMass / MathF.Max(SnowMaterial.FreshDensity, Density[i]);
                float soot = Math.Clamp(Stain[i] + bowl * 0.55f, 0f, 1f);
                Withdraw(i, newBack, newTread, ejectedMass, press: true);
                Stain[i] = soot;
                ActiveCompaction[i] = Math.Clamp(ActiveCompaction[i] + bowl * 0.55f, 0f, 1f);
                Crust[i] *= 1f - bowl * 0.85f;
                MarkDirty(i, isContact: true, queueSlump: true);

                var chunk = new SnowPayload { Mass = ejectedMass, Volume = ejectedVol, Stain = soot };
                // Split: 58% to sin^2 rim berm, 42% pairwise-aggregated airborne blast plume
                var bermShare = chunk.TakeVolume(chunk.Volume * 0.58);
                if (offset.X < 0f) rimLeft.Add(bermShare); else rimRight.Add(bermShare);

                if (chunk.Mass > 0)
                {
                    float dirX = MathF.Abs(offset.X) < 0.05f ? ((k & 1) == 0 ? 1f : -1f) : offset.X / MathF.Sqrt(rSq + 0.04f);
                    Vec2 vel = new(dirX * (4.5f + 7.5f * bowl), 2.5f + 6.5f * bowl);
                    pendingFlight.Add(chunk);
                    pendingPos += surface;
                    pendingVel += vel;
                    pendingCount++;
                    if (pendingCount >= pairStride) FlushFlight();
                }
            }
            FlushFlight();

            // Deposit smooth sin^2 crater rim berms outside the bowl at +/- 1.02R (never backfill epicenter)
            if (rimLeft.Mass > 0)
            {
                DepositPayload(new Vec2(source.X - radius * 1.02f, source.Y), radius * 0.48f, ref rimLeft, -1, radius * 0.35f);
                if (rimLeft.Mass > 0) DepositPayload(new Vec2(source.X - radius * 1.38f, source.Y), radius * 0.60f, ref rimLeft, -1, radius * 0.45f);
            }
            if (rimRight.Mass > 0)
            {
                DepositPayload(new Vec2(source.X + radius * 1.02f, source.Y), radius * 0.48f, ref rimRight, -1, radius * 0.35f);
                if (rimRight.Mass > 0) DepositPayload(new Vec2(source.X + radius * 1.38f, source.Y), radius * 0.60f, ref rimRight, -1, radius * 0.45f);
            }
            // The outer deposit and the compressed centre are one event.
            // Relax their common section, including the second rim footprint.
            if (candidateCount > 0)
                RelaxBodySection(in chain, mid - 2*span, mid + 2*span);
        }
    }
}
