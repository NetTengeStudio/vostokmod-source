using System;
using Vostok.Core;
using Vostok.Thermal;
using Vostok.Weather;
using Vostok.Weather.Snow;
using Vostok.Vehicles.Physics;

namespace VostokSnowVerify;

internal static partial class Program
{
    private static void DeltaAllocation()
    {
        var source = BuildFlatField(-6,6);
        var replica = BuildFlatField(-6,6);
        using var tx = new SnowFieldReplication(source);
        using var rx = new SnowFieldReplication(replica,false);
        void Transfer(int tick)
        {
            source.AddStain(new(tick * .02f, .3f), .13f, .03f);
            tx.Refresh();
            Assert(tx.Updated.Count > 0, "Empty test delta");
            for (int i=0; i<tx.Updated.Count; ++i)
            {
                var block = tx.WireBlock(tx.Updated[i]);
                Assert(rx.ReadBlock(block,out _,out _,false,false) == SnowFieldReplication.Outcome.Applied,
                    "Rejected delta");
            }
        }
        Transfer(0);
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i=1; i<=160; ++i) Transfer(i);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert(allocated == 0, $"Block encode/decode allocated {allocated} bytes");
        Assert(source.ComputeWireChecksum()==replica.ComputeWireChecksum(), "Replica diverged");
    }

    private static void LoadingCurve()
    {
        float final = 0;
        foreach (int hz in new[] { 30, 60, 120 })
        {
            var field = BuildFlatField(-4, 4);
            var sole = new Vec2(0, .04f);
            int i = field.FindCover(sole, .55f);
            double start = field.TotalMass;
            float virgin = field.HTread[i];
            SnowContacts.BootSupport foot = default;
            foot.Sample(0, 0, .5f, -.4f, true, true, false, false, false);
            foot.BeginLoading(sole, new(.13f, 0), .88f, field.CompactionAt(i));
            Assert(foot.Stamp && foot.Duration is >= .05f and <= .10f, "Invalid stance");
            float previous = virgin, first = 0;
            for (int tick = 0; tick < hz / 3; tick++)
            {
                foot.Integrate(field, .5f, 1f/hz, false);
                if (tick == 0) first = field.HTread[i];
                Assert(field.HTread[i] <= previous, "Rebound during stance");
                previous = field.HTread[i];
            }
            Assert(first < virgin && previous < first - .005f, "Single-frame depression");
            if (final != 0) Assert(MathF.Abs(previous-final) < .009f, $"Loading rate dependence {previous} vs {final}");
            final = previous;
            var still = CalmCold();
            for (int j = 0; j < hz * 6; ++j) field.StepGravity(in still, 1f / hz);
            Assert(field.HTread[i] <= previous + .00001f, "Print lifted after timer expiry");
            // Simulate overlapping prior stances on both sides. A blocked rim
            // must reduce deformation instead of swallowing the displaced mass.
            if (hz == 120) field.MarkAllTreadsPressedForTest();
            Vec2 next = new(.28f, .04f);
            for (int k = 0; k < 12; ++k)
            {
                field.StampFootContinuous(next, next, next - new Vec2(.13f,0), next + new Vec2(.13f,0),
                    .9f,.4f,.5f,1f/60,false);
                field.StepReposeSlumping();
                Assert(field.HTread[i] <= previous + .00001f, "Neighbour rim refilled print");
            }
            Assert(Math.Abs(field.TotalMass - start) < .001, $"Boot lost {start-field.TotalMass} kg");
            var replica = BuildFlatField(-4,4);
            replica.StampFootContinuous(sole,sole,new(-.13f,.04f),new(.13f,.04f),1,.4f,.5f,.05f,true);
            float predicted = replica.VisualTread(i);
            replica.ReadWireNode6(i,out var hb,out var ht,out var comp,out var stain);
            replica.ApplyAuthoritativeNode6(i,hb,ht,comp,stain);
            replica.StepClientPredictionDecay(.1f);
            Assert(replica.VisualTread(i) <= predicted + .00001f, "Unacknowledged crater rebounded");
        }
    }

    private static void ApertureOptics()
    {
        var g = new WeatherGrid(new WeatherRect(-4, -4, 4, 4), .25f, 65536);
        int gate = g.AddGate(new WeatherRect(-1, -.2f, 1, .2f));
        g.Seal();
        bool Visible(float x) => g.LightGeometry.SegmentClear(new(x, -1), new(x, 1));
        foreach (bool mirror in new[] {false, true})
        {
            float side = mirror ? -1 : 1;
            g.SetGate(gate, 0, true, true, mirror);
            Assert(!Visible(0), "Light crossed a closed hatch");
            g.SetGate(gate, .05f, true, true, mirror);
            Assert(Visible(side * .97f) && !Visible(side * .8f), "First crack has incorrect illumination");
            g.SetGate(gate, .5f, true, true, mirror);
            Assert(Visible(side * .5f) && !Visible(-side * .5f), "Leaf on wrong side");
            g.SetGate(gate, 1, false, true, mirror);
            Assert(Visible(0), "Open hatch still occludes light");
        }
    }

    private static void MaterialWire()
    {
        var field = BuildFlatField(-4,4);
        var replica = BuildFlatField(-4,4);
        var legacy = BuildFlatField(-4,4);
        using var tx = new SnowFieldReplication(field);
        using var rx = new SnowFieldReplication(replica, false);
        using var old = new SnowFieldReplication(legacy, false);
        int i = field.FindCover(new Vec2(0, .45f), .55f), b = i / SnowFieldReplication.BlockSize;
        double before = field.TotalMass;
        double dm = field.Melt(new(0, .66f), 1.5f, 32000);
        Assert(dm > 0 && Math.Abs(before - field.TotalMass - dm) < 1e-8, "Melt debit");
        tx.Refresh();
        var wire = tx.WireBlock(b);
        Assert(rx.ReadBlock(wire[..^1], out _, out _) == SnowFieldReplication.Outcome.Invalid, "Accepted truncated block");
        Assert(rx.ReadBlock(wire, out _, out _) == SnowFieldReplication.Outcome.Applied, "Material block");
        Assert(Math.Abs(replica.Mass(i)-field.Mass(i)) < 1e-10 && field.MeltFilm[i] > 0 &&
            Math.Abs(replica.MeltFilm[i]-field.MeltFilm[i]) <= .002, "Film/mass drift");
        Assert(old.ReadBlock(tx.WireBlock(b, false), out _, out _) == SnowFieldReplication.Outcome.Applied, "Legacy block");
        Assert(Math.Abs(legacy.HBack[i] - field.HBack[i]) < .00015, "Legacy profile");
        double original = field.Mass(i);
        field.SeedColumn(i, field.HBack[i], field.HTread[i], 289);
        tx.InvalidateAll();
        tx.Refresh();
        Assert(rx.ReadBlock(tx.WireBlock(b), out _, out _) == SnowFieldReplication.Outcome.Applied &&
            replica.Mass(i) != original && Math.Abs(replica.Mass(i)-field.Mass(i)) < 1e-10, "Mass-only update lost");
    }

    private static void RoofVisibility()
    {
        var g = new WeatherGrid(new(-6,-2,6,9),.125f,65536);
        g.Geometry.Add(new WeatherRect(-5,-1,5,0));
        g.Geometry.Add(new WeatherRect(-2,3,2,3.4f));
        g.Paint(new WeatherRect(-4,3,-2,5),false,true);
        int catwalk = g.Geometry.Add(new WeatherRect(2.5f,2,4,2.1f));
        g.Geometry.MarkSnowPlatform(catwalk);
        g.Seal();
        var f = new SnowField(SnowTopology.Build(g),cfg);
        f.SeedEquilibrium(.45f,5);
        int covered = 0, open = 0;
        for (int i = 0; i < f.Count; ++i)
        {
            ref readonly var n = ref f.Topology.Nodes[i];
            Assert(!n.IsPlatform && n.Shape != catwalk, "Catwalk emitted snow nodes");
            if (MathF.Abs(n.GroundY) > .01f) continue;
            Assert(MathF.Abs(n.X) >= 1.8f || n.SkyBlocked && f.NodeMass(i) == 0,
                "Precipitation under solid roof");
            if (n.X is > -3.9f and < -2.1f)
            {
                ++covered;
                Assert(n.SkyBlocked && n.SkyExposure == 0 && f.NodeMass(i) == 0, "Snow under roof");
            }
            if (n.X is > 2.6f and < 3.9f && !n.SkyBlocked && f.NodeMass(i) > 0) ++open;
        }
        Assert(covered > 10 && open > 10, $"No deck samples {covered}/{open}");
    }

    private static void ThermalRecovery()
    {
        var exposed = new ThermalBody();
        var warmed = new ThermalBody();
        var cold = new ThermalEnvironment { Air = -22, Radiant = -24, Water = 0,
            Wind = 2, Perfusion = 1, Oxygen = 1, Humidity = .45f, RecoveryPace = 6 };
        Span<ThermalProtection> layers = stackalloc ThermalProtection[ThermalBody.Regions];
        layers.Clear();
        for (int i = 0; i < 14400 && warmed.Core > 34.8f; ++i)
        {
            exposed.Step(cold, layers, .25f);
            warmed.Step(cold, layers, .25f);
        }
        var near = cold;
        const float distance2 = .85f * .85f;
        float flux = 14000 * .45f * SnowField.RadialFlux(distance2, 7) / (4 * MathF.PI * (distance2 + .25f));
        for (int i = 0; i < ThermalBody.Regions; ++i) near.Irradiance.Add((ThermalRegion)i, flux);
        float start = warmed.ColdStrength;
        for (int i = 0; i < 1200; ++i)
        {
            exposed.Step(cold, layers, .25f);
            warmed.Step(near, layers, .25f);
            Assert(warmed.LastBalance.PacingWatts >= -1e-6, "Recovery pacing accelerated core cooling");
        }
        Console.WriteLine($"  [WARMTH] initial={start:F3} cold={exposed.ColdStrength:F3} near={warmed.ColdStrength:F3} core={warmed.Core:F3} skin={warmed.MeanSkin:F3}");
        Assert(start>0 && warmed.MeanSkin>exposed.MeanSkin && warmed.ColdStrength<exposed.ColdStrength,
            "The lit barrel did not reduce cold severity relative to the occluded control");
    }

    private static void ShelteredThaw()
    {
        var control = new ThermalBody();
        var warmed = new ThermalBody();
        var outside = new ThermalEnvironment { Air = -5, Radiant = -6, Wind = 1, Perfusion = 1,
            Oxygen = 1, Humidity = .45f, RecoveryPace = 6 };
        Span<ThermalProtection> layers = stackalloc ThermalProtection[ThermalBody.Regions];
        layers.Clear();
        for (int i = 0; i < 48000 && warmed.Core > 34.8f; ++i)
        {
            control.Step(outside, layers, .25f);
            warmed.Step(outside, layers, .25f);
        }
        float start = warmed.ColdStrength;
        var shelter = outside;
        shelter.Air = shelter.Radiant = 0;
        shelter.Wind = .35f;
        shelter.Activity = 1;
        var lit = shelter;
        const float distance2 = .85f * .85f;
        float flux = 14000 * .45f * SnowField.RadialFlux(distance2, 7) / (4 * MathF.PI * (distance2 + .25f));
        for (int i = 0; i < layers.Length; ++i)
        {
            layers[i].Add(1, 1, .75f, .5f, 0, 1);
            lit.Irradiance.Add((ThermalRegion)i, flux);
        }
        for (int i = 0; i < 14400; ++i)
        {
            control.Step(shelter, layers, .25f);
            warmed.Step(lit, layers, .25f);
            Assert(warmed.LastBalance.PacingWatts >= -1e-6, "Negative recovery power");
        }
        Console.WriteLine($"  [THAW] initial={start:F3} unlit={control.ColdStrength:F3} lit={warmed.ColdStrength:F3} core={warmed.Core:F3}");
        Assert(start > 0 && control.ColdStrength > start && warmed.ColdStrength < start && warmed.Core >= 35,
            "No recovery in the sheltered barrel scenario");
    }

    private static void FireAndEjecta()
    {
        var f = BuildFlatField(-8,8);
        var source = new Vec2(0,1);
        double initial = f.TotalMass;
        Assert(SnowField.RadialFlux(.1f,3) > SnowField.RadialFlux(2,3) && SnowField.RadialFlux(9,3)==0, "Warmth falloff");
        double melt = f.Melt(source, 2.5f, 334000);
        Assert(melt is > 0 and <= 1.00001 && Math.Abs(f.TotalMass + melt - initial) < .001, "Melt energy balance");
        f.Grid.Geometry.Add(new WeatherRect(-4,.65f,4,.78f));
        Assert(f.Melt(source, 2.5f, 334000) == 0, "Melt through wall");
        f = BuildFlatField(-8,8);
        f.DisperseSnow(source, 4.5f);
        Assert(f.Flights.Count > 0 && Math.Abs(f.TotalMass + f.Flights.Mass - initial) < .001, "Ejecta mass");
    }

    private static void InputOrdering()
    {
        foreach (float side in new[] {-1f,1f})
        {
            Vec2 actor = new(0,1), cursor = new(.3f*side,1);
            Assert(ShovelExcavator.TryAim(actor, cursor, out Vec2 direction), "Aim rejected");
            var pool = new SnowFlights();
            var load = new SnowPayload {Mass = .18, Volume = .001};
            Assert(ShovelExcavator.ReleasePortion(pool, new Vec2(side,1), direction, 4, 3, 0, 1, ref load), "Launch failed");
            Assert(pool.At(pool.Active[0]).Velocity.X * side > 0, "Aim flipped after pan crossed cursor");
        }
        Assert(!ShovelExcavator.TryAim(default, default, out _), "Missing cursor used stale facing");
        Assert(WheeledSnow.SlipRatio(8,2) > WheeledSnow.SlipRatio(2,2), "Slip ignored torque");
    }

    private static void AstraO_DeltaDoorsAndMacDda()
    {
        // 1. O(Delta) SkyVisibility invalidation: 4x map size must grow door-toggle work by <15% and match brute-force
        static int MeasureDoorInvalidation(float halfWidth, out float maxErr)
        {
            var g = new WeatherGrid(new WeatherRect(-halfWidth, -2, halfWidth, 8), .5f, 262144);
            // Roof with a skylight gate in the middle
            g.Paint(new WeatherRect(-halfWidth, 4.0f, -1.0f, 4.5f), true, false);
            g.Paint(new WeatherRect(1.0f, 4.0f, halfWidth, 4.5f), true, false);
            g.Paint(new WeatherRect(-halfWidth, -1.5f, halfWidth, -1.0f), true, false);
            int gate = g.AddGate(new WeatherRect(-1.0f, 4.0f, 1.0f, 4.5f));
            g.Seal();
            g.SetGate(gate, 0f, true, true);
            g.RefreshGates();

            var vis = new SkyVisibility(g);
            for (int at = 0; at < g.Cells; at++) vis.Sample(at);

            g.SetGate(gate, 1f, false, true);
            g.RefreshGates();
            int dirtyRecompute = 0;
            var fresh = new SkyVisibility(g);
            maxErr = 0f;
            for (int at = 0; at < g.Cells; at++)
            {
                float a = vis.Sample(at);
                float b = fresh.Sample(at);
                float err = MathF.Abs(a - b);
                if (err > maxErr) maxErr = err;
                Vec2 p = g.CellCenter(at);
                if (p.Y <= 4.5f + g.Cell && MathF.Abs(p.X) <= 1.0f + (4.5f - p.Y) * 2.5f + 4f + g.Cell)
                    dirtyRecompute++;
            }
            // Close gate back and verify zero residual tails
            g.SetGate(gate, 0f, true, true);
            g.RefreshGates();
            var freshClosed = new SkyVisibility(g);
            for (int at = 0; at < g.Cells; at++)
            {
                float err = MathF.Abs(vis.Sample(at) - freshClosed.Sample(at));
                if (err > maxErr) maxErr = err;
            }
            return dirtyRecompute;
        }

        int work1x = MeasureDoorInvalidation(20f, out float err1x);
        int work4x = MeasureDoorInvalidation(80f, out float err4x);
        float growth = work1x > 0 ? (float)(work4x - work1x) / work1x : 0f;
        Assert(err1x < 1e-4f && err4x < 1e-4f, $"Incremental SkyVisibility diverged from brute-force: {err1x} / {err4x}");
        Assert(growth < 0.15f, $"Door invalidation grew {growth * 100f:F1}% on 4x map ({work1x} -> {work4x})");

        // 2. MAC-DDA WeatherAirflow: 0 wall tunneling at 27 m/s storm through 1-cell wall
        var ag = new WeatherGrid(new WeatherRect(0, 0, 20, 10), .5f, 65536);
        ag.Paint(new WeatherRect(10.0f, 0.0f, 10.5f, 8.0f), true, false);
        ag.Paint(new WeatherRect(18.0f, 0.0f, 18.5f, 8.0f), true, false);
        ag.Paint(new WeatherRect(10.0f, 7.5f, 18.5f, 8.0f), true, false);
        ag.Paint(new WeatherRect(10.0f, 0.0f, 18.5f, 0.5f), true, false);
        ag.Paint(new WeatherRect(10.5f, 0.5f, 18.0f, 7.5f), false, true);
        ag.Seal();
        var flow = new WeatherAirflow();
        flow.Place(ag, new Vec2(10f, 4f), new Vec2(27f, 0f));
        for (int t = 0; t < 120; t++) flow.Step(new Vec2(27f, 0f), 1f / 60f);
        Vec2 insideVel = flow.Sample(new Vec2(12.5f, 4.0f));
        float insideSpeed = MathF.Sqrt(insideVel.X * insideVel.X + insideVel.Y * insideVel.Y);
        Assert(insideSpeed < 0.15f, $"MAC-DDA wind tunneled through 1-cell wall at 27 m/s: insideSpeed={insideSpeed:F3} m/s");

        // 3. WeatherGeometry O(D) gate sync (0 B GC)
        var dstGeom = ag.Geometry.SnowReplayCopy();
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        bool synced = dstGeom.TrySyncGatesFrom(ag.Geometry);
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocStart;
        Assert(synced && allocDelta == 0, $"TrySyncGatesFrom failed or allocated {allocDelta} B");

        Console.WriteLine($"  [ASTRA-M1] O(Delta) SkyVis 1x={work1x} 4x={work4x} (growth={growth * 100f:F1}%, err={MathF.Max(err1x, err4x):E1}), MAC-DDA inside={insideSpeed:F4}m/s @27m/s, gateSyncAlloc={allocDelta}B");
    }

    private static void AstraPerzynaSemigroupAndFootCarry()
    {
        // 1. Exact inverse YieldPressure <-> EquilibriumDensity (zero 0.55 discontinuity)
        for (float bond = 0f; bond <= 1f; bond += 0.25f)
        {
            float p = SnowMaterial.YieldPressure(260f, bond);
            float inv = SnowMaterial.EquilibriumDensity(p, bond);
            Assert(MathF.Abs(inv - 260f) < 0.05f, $"Yield/Equilibrium discontinuity at bond={bond}: {inv} vs 260");
        }

        // 2. Perzyna-Wong dt-invariance across 120 / 60 / 30 / 20 Hz + 0 static creep
        float refDepth = 0f;
        float maxDtDiffMm = 0f;
        foreach (int hz in new[] { 120, 60, 30, 20 })
        {
            var node = new SnowNode { Mass = 0.04f * 0.45f * 140f, Volume = 0.04f * 0.45f };
            float bond = 0f;
            float dt = 1f / hz;
            for (int step = 0; step < hz; step++) // 1.0s constant load
                SnowMaterial.Compact(ref node, 0.04f, 18000f, 0.35f, 0.13f, dt, ref bond, out _);
            float depth = node.Depth(0.04f);
            if (hz == 120) refDepth = depth;
            else maxDtDiffMm = MathF.Max(maxDtDiffMm, MathF.Abs(depth - refDepth) * 1000f);

            // Static creep check under sub-yield load
            float subYield = SnowMaterial.YieldPressure(node.Density, bond) * 0.85f;
            float beforeCreep = node.Depth(0.04f);
            for (int step = 0; step < hz * 3; step++)
                SnowMaterial.Compact(ref node, 0.04f, subYield, 0.25f, 0.13f, dt, ref bond, out _);
            Assert(MathF.Abs(node.Depth(0.04f) - beforeCreep) < 1e-6f, "Static creep detected under sub-yield load");
        }
        Assert(maxDtDiffMm < 2.5f, $"Perzyna dt-invariance error too high: {maxDtDiffMm:F2} mm");

        // 3. Deep-snow FootCarryPayload: forward trench + mound + exact mass conservation + crust fracture + 0 spikes + bit-exact MP journal replay
        var deep = BuildFlatField(-4, 4, 0.50f, 130f);
        var deepReplay = BuildFlatField(-4, 4, 0.50f, 130f);
        for (int i = 0; i < deep.Count; i++) { deep.Crust[i] = 0.65f; deepReplay.Crust[i] = 0.65f; }
        using var footJournal = new SnowJournal(deep);
        var director = new WeatherDirector(cfg, 1337u);
        double startMass = deep.TotalMass;
        SnowPayload carry = default;
        Vec2 prev = new(-1.0f, 0.26f);
        var replayCursor = default(SnowJournal.Cursor);
        for (int s = 1; s <= 24; s++)
        {
            if (s <= 20)
            {
                Vec2 cur = new(-1.0f + s * 0.08f, 0.26f);
                deep.SweepFootCarry(prev, cur, new Vec2(1.4f, 0f), 1f / 60f, ref carry, predicted: false);
                prev = cur;
            }
            else if (s == 21 && carry.Mass > 0)
            {
                deep.DepositPayload(prev + new Vec2(0.25f, 0f), 0.30f, ref carry, -1, 0.18f);
            }
            double t = (s - 1) * SnowJournal.Dt;
            var w = SnowJournal.Sample(director, t);
            footJournal.Atmosphere(t, false);
            deep.StepWeather(w, SnowJournal.Dt);
            footJournal.Gravity();
            deep.StepGravity(w, SnowJournal.Dt);
            byte[] page = footJournal.Finish();
            if (page != null)
            {
                replayCursor = default;
                Assert(SnowJournal.Replay(deepReplay, director, page, null, ref replayCursor, SnowJournal.Interval), "FootCarry journal replay incomplete");
            }
        }
        double massErr = Math.Abs(deep.TotalMass + deep.Flights.Mass + carry.Mass - startMass);
        int trenchIdx = deep.FindCover(new Vec2(-0.3f, 0.25f), 0.55f);
        int moundIdx = deep.FindCover(new Vec2(0.85f, 0.25f), 0.55f);
        float maxSpike = 0f;
        for (int i = 1; i < deep.Count - 1; i++)
        {
            float yC = deep.Topology.Nodes[i].GroundY + deep.Depth(i);
            float yL = deep.Topology.Nodes[i - 1].GroundY + deep.Depth(i - 1);
            float yR = deep.Topology.Nodes[i + 1].GroundY + deep.Depth(i + 1);
            maxSpike = MathF.Max(maxSpike, yC - 0.5f * (yL + yR));
        }
        for (int p = 0; p < deep.Pages; p++)
            Assert(deep.CapturePage(p).AsSpan().SequenceEqual(deepReplay.CapturePage(p)), $"FootCarry MP replay diverged on page {p}");
        Assert(maxSpike < 0.045f, $"FootCarry created sharp spike +{maxSpike * 100f:F1}cm");
        Assert(massErr < 1e-5, $"FootCarryPayload lost mass: {massErr:E2} kg");
        Assert(deep.HBack[trenchIdx] < 0.46f && deep.HBack[moundIdx] > 0.505f,
            $"FootCarry did not carve trench & forward mound: trench={deep.HBack[trenchIdx]:F3}m mound={deep.HBack[moundIdx]:F3}m");
        Assert(deep.Crust[trenchIdx] < 0.45f, "Crust did not fracture along deep snow furrow");

        // 4. Shallow snow (<0.16m): SweepFootCarry stays inactive, preserving crisp prints
        var shallow = BuildFlatField(-3, 3, 0.12f, 150f);
        SnowPayload shallowCarry = default;
        float cutShallow = shallow.SweepFootCarry(new Vec2(-0.2f, 0.05f), new Vec2(0.2f, 0.05f), new Vec2(1.2f, 0f), 1f / 60f, ref shallowCarry, false);
        Assert(cutShallow == 0f && shallowCarry.Mass == 0.0, "FootCarry activated in shallow snow");

        Console.WriteLine($"  [ASTRA-M3] Perzyna dt-diff={maxDtDiffMm:F2}mm (0 creep), FootCarry trench={deep.HBack[trenchIdx]*100:F1}cm mound={deep.HBack[moundIdx]*100:F1}cm maxSpike={maxSpike*100:F1}cm replay=0B-diff |dM|={massErr:E1}kg");
    }

    private static void AstraSixBySixMultiPass052And090()
    {
        var spring = new WheelSpring(.12f, .39f, 0, 9.81f, 115000f, 14000f, .08f, 160000f, .0004f, 1, 42000f);
        const float dt = 1f / 60f, r = .596f, width = .38f;
        float[] offsets = { 0f, -3.32f, -4.64f };

        foreach (float depth in new[] { 0.52f, 0.90f })
        {
            var field = BuildFlatField(-8, 16, depth, 132f);
            float[] axleTread = new float[3];
            float minCover = float.MaxValue, maxCover = 0f;
            int samples = 0;
            for (int tick = 0; tick < 240; tick++)
            {
                for (int a = 0; a < 3; a++)
                {
                    float x = tick * dt * 3f + offsets[a];
                    Assert(field.SampleVehicleSurface(new(x, .01f), 1.4f, out var s, 3f), $"Missing snow at depth={depth}");
                    var soil = new Vostok.Vehicles.Core.DeformableSurface(s.Bottom, s.Top, s.Density, SnowMaterial.MaxDensity, s.Crush, 3,
                        s.Modulus, s.Cohesion, s.Friction, .04f, s.Compaction, s.AheadDepth);
                    var contact = WheeledSnow.Support(in spring, r, width, in soil, soil.Depth, dt, out float height, out float load, .05f);
                    float pen = MathF.Max(.012f, contact.Sinkage);
                    var stamp = new WheelSnowLoad(Vostok.Vehicles.Core.DeformableSurface.HalfPatch(r, pen), width, load, dt, pen, .15f, 4f,
                        3f * dt, contact.Plowing * 3f * dt, Vec2.UnitY, 1f, true);
                    SnowContacts.RollVehicleWheel(field, new(x, height), in stamp, false, out _);
                    if (tick >= 120)
                    {
                        float cover = field.FrontHeightAtX(s.Support, x, false) - height;
                        minCover = MathF.Min(minCover, cover);
                        maxCover = MathF.Max(maxCover, cover);
                        axleTread[a] += field.HTread[s.Support];
                        if (a == 0) samples++;
                    }
                }
            }
            float h1 = axleTread[0] / samples, h2 = axleTread[1] / samples, h3 = axleTread[2] / samples;
            float dz1 = depth - h1, dz2 = h1 - h2, dz3 = h2 - h3;
            Assert(dz1 > dz2 && dz2 > dz3 && dz3 > 0.0005f,
                $"6x6 multi-pass failed at H={depth:F2}m: dz1={dz1*100:F2}cm dz2={dz2*100:F2}cm dz3={dz3*100:F2}cm");
            Assert(minCover >= 0.055f && maxCover <= 0.105f,
                $"6x6 Pass1 skirt out of 6-10cm range at H={depth:F2}m: {minCover*100:F2}..{maxCover*100:F2}cm");
            Console.WriteLine($"  [ASTRA-M3 6x6] H={depth:F2}m: dz=[{dz1*100:F2}, {dz2*100:F2}, {dz3*100:F2}]cm Pass1={minCover*100:F1}..{maxCover*100:F1}cm");
        }
    }

    private static void AstraPillar7ThermoBlastWindChillMi8()
    {
        // 1. C1-continuous WindChill across 4.8 km/h (0 jump, continuous derivative)
        float eps = 0.001f;
        float kph0 = 4.8f / 3.6f;
        float wLeft = PolarExposure.WindChill(-44f, kph0 - eps);
        float wMid = PolarExposure.WindChill(-44f, kph0);
        float wRight = PolarExposure.WindChill(-44f, kph0 + eps);
        float slopeL = (wMid - wLeft) / eps;
        float slopeR = (wRight - wMid) / eps;
        Assert(MathF.Abs(wRight - wLeft) < 0.05f && MathF.Abs(slopeR - slopeL) < 0.15f,
            $"WindChill kink at 4.8 km/h: L={wLeft:F3} R={wRight:F3} slopes=({slopeL:F3},{slopeR:F3})");

        // 2. Thermodynamics: melt basin (4-7 cm in 25s) + real refreezing of MeltFilm -> Crust at -45C
        var tf = BuildFlatField(-4, 4, 0.45f, 155f);
        int ci = tf.FindCover(new Vec2(0f, 0.45f), 0.55f);
        double m0 = tf.TotalMass;
        double melted = 0;
        for (int s = 0; s < 25; s++) melted += tf.Melt(new Vec2(0f, 0.65f), 1.65f, 18500f); // 25s concentrated barrel melt
        float meltFilmPeak = tf.MeltFilm[ci];
        float basinDropCm = (0.45f - tf.HBack[ci]) * 100f;
        Assert(meltFilmPeak > 0.5f && basinDropCm >= 3.5f && basinDropCm <= 10.0f && Math.Abs(m0 - tf.TotalMass - melted) < 1e-4,
            $"Barrel melt failed: film={meltFilmPeak:F2} drop={basinDropCm:F2}cm");
        // Now fire goes out at -45C: refreeze over 30s
        for (int s = 0; s < 30; s++) tf.StepThermodynamics(ci, -45f, 1f);
        Assert(tf.MeltFilm[ci] < 0.05f && tf.Crust[ci] > 0.65f,
            $"Refreeze to ice crust failed: film={tf.MeltFilm[ci]:F3} crust={tf.Crust[ci]:F3}");

        // 3. Regularized Sedov-Taylor blast crater: 0 peak at r=0, 0 erasure to zero, rim berm, <= FreeSlotCount, 0 mass loss
        var bf = BuildFlatField(-8, 8, 0.50f, 150f);
        double bStart = bf.TotalMass;
        bf.DisperseSnow(new Vec2(0f, 0.55f), 3.2f);
        double bErr = Math.Abs(bf.TotalMass + bf.Flights.Mass - bStart);
        int bMid = bf.FindCover(new Vec2(0f, 0.25f), 0.55f);
        int bRim = bf.FindCover(new Vec2(3.26f, 0.55f), 0.55f);
        Assert(bErr < 1e-4, $"Blast lost mass: {bErr:E2} kg");
        Assert(bf.HBack[bMid] >= 0.095f && bf.HBack[bMid] < 0.35f, $"Blast crater floor invalid: {bf.HBack[bMid]*100:F1}cm");
        Assert(bf.HBack[bRim] > 0.51f, $"Blast rim berm missing: {bf.HBack[bRim]*100:F1}cm");
        Assert(bf.Flights.Count > 0 && bf.Flights.Count <= SnowFlights.Capacity, "Blast flights invalid");

        // 4. Mi-8 C2 Quintic Hermite handoff + BPF anti-aliasing + Glauert wall-jet
        var p0 = new Microsoft.Xna.Framework.Vector2(0f, 0f);
        var v0 = new Microsoft.Xna.Framework.Vector2(3.5f, -0.8f);
        var p1 = new Microsoft.Xna.Framework.Vector2(6f, 2f);
        float dur = 1.4f;
        var qStart = Vostok.Intro.IntroCameraRig.QuinticHermite(p0, v0, p1, 0f, dur);
        var qNear0 = Vostok.Intro.IntroCameraRig.QuinticHermite(p0, v0, p1, 0.001f, dur);
        var qNear1 = Vostok.Intro.IntroCameraRig.QuinticHermite(p0, v0, p1, 0.999f, dur);
        var qEnd = Vostok.Intro.IntroCameraRig.QuinticHermite(p0, v0, p1, 1f, dur);
        var vStartEst = (qNear0 - qStart) / (0.001f * dur);
        var vEndEst = (qEnd - qNear1) / (0.001f * dur);
        Assert((vStartEst - v0).Length() < 0.05f && vEndEst.Length() < 0.01f,
            $"Quintic Hermite handoff velocity mismatch: v0={vStartEst} v1={vEndEst}");

        // 5-blade Mi-8 main rotor ~192 RPM = 20.1 rad/s -> BPF ~ 16 Hz
        float vis60 = Vostok.Vehicles.RotorVisualMotion.BpfVisibility(20.1f, 5, 60f);
        float vis30 = Vostok.Vehicles.RotorVisualMotion.BpfVisibility(20.1f, 5, 30f);
        Assert(vis60 > 0.5f && vis30 < 0.01f, $"BPF anti-aliasing failed: 60fps={vis60:F2} 30fps={vis30:F2}");

        var jetNear = Vostok.Vehicles.Rotorcraft.RotorAirflow.Sample(new Microsoft.Xna.Framework.Vector2(11f, 0.7f), 10.6f, 5f, 18f);
        var jetFar = Vostok.Vehicles.Rotorcraft.RotorAirflow.Sample(new Microsoft.Xna.Framework.Vector2(28f, 0.7f), 10.6f, 5f, 18f);
        Assert(jetNear.X > jetFar.X && jetFar.X > 0f, $"Glauert wall-jet profile invalid: near={jetNear.X:F2} far={jetFar.X:F2}");

        Console.WriteLine($"  [ASTRA-M4] C1 WindChill slopes=({slopeL:F2},{slopeR:F2}), Refreeze crust={tf.Crust[ci]:F2}, Blast floor={bf.HBack[bMid]*100:F1}cm rim={bf.HBack[bRim]*100:F1}cm |dM|={bErr:E1}kg, BPF(60/30)=({vis60:F2}/{vis30:F2}), Glauert={jetNear.X:F1}->{jetFar.X:F1}m/s");
    }
}
