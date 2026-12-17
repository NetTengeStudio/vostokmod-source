using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text;
using SharpDX;
using SharpDX.Direct3D11;
using Vostok.Core;
using Vostok.Footsteps;
using Vostok.Net;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace VostokSnowVerify;

internal static partial class Program
{
    private static int passed, failed;
    private static WeatherConfig cfg;
    private static byte[] landingBeforeVfx;

    private static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            string[] dirs = { AppContext.BaseDirectory, @"C:\Steam\steamapps\common\Barotrauma" };
            foreach (string d in dirs)
            {
                string cand = Path.Combine(d, name.Name + ".dll");
                if (File.Exists(cand)) return ctx.LoadFromAssemblyPath(cand);
            }
            return null;
        };

        Console.WriteLine("[SnowVerify] runtime client SHA256=" +
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(typeof(SnowField).Assembly.Location))));
        if (args.Length >= 1 && args[0]=="--sections")
        {
            var psi=new System.Diagnostics.ProcessStartInfo("python"){UseShellExecute=false};
            psi.ArgumentList.Add(Path.Combine(BuildFreshness.SourceModRoot,"tools","SnowRdLab","sections.py"));
            for(int i=1;i<args.Length;i++) psi.ArgumentList.Add(args[i]);
            using var audit=System.Diagnostics.Process.Start(psi);
            audit.WaitForExit();
            return audit.ExitCode;
        }
        string modRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        if (!File.Exists(Path.Combine(modRoot, "PluginInfo.xml")) && File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "PluginInfo.xml")))
            modRoot = Directory.GetCurrentDirectory();
        if (!File.Exists(Path.Combine(modRoot, "PluginInfo.xml")) && File.Exists(Path.Combine(BuildFreshness.SourceModRoot, "PluginInfo.xml")))
            modRoot = BuildFreshness.SourceModRoot;
        if (!File.Exists(Path.Combine(modRoot, "PluginInfo.xml")))
            modRoot = @"C:\Steam\steamapps\common\Barotrauma\LocalMods\VostokMod";

        cfg = WeatherConfig.Load(Path.Combine(modRoot, "Content", "Weather", "weather.xml"),
            Path.Combine(modRoot, "Content", "Weather", "weather.xsd"));
        Console.WriteLine($"[VostokSnowVerify] ModRoot={modRoot} (WeatherConfig MaxDepth={cfg.MaximumDepth:F2}m, BlockedDoor={cfg.DoorDepth:F2}m)");

        if (args.Length == 1 && args[0] is "--snow-udp" or "--snow-udp-base")
            return SnowUdpGate.Run(args[0]=="--snow-udp");
        if (args.Length == 1 && args[0] == "--net16-mp")
            return LiveGameVerifier.RunStage2(Path.Combine(modRoot,"captures","net16","game"),
                Path.Combine(modRoot,"captures","net16","live"),physics:true,snowNet:true);
        if (args.Length == 1 && args[0] == "--net16")
        {
            Run("Net16.Wire", HybridWire);
            Run("Net16.Hatches", HybridHatches);
            Run("Net16.Replay", HybridReplay);
            Run("Net16.StressClusteredLossAndLowHighParity", HybridStressClusteredLossAndLowHighParity);
            return failed==0 ? 0 : 1;
        }
        if (args.Length == 1 && args[0] == "--sections-physics")
        {
            Run("SNOW.LateJoinShoulder", LateJoinShoulder);
            Run("SNOW.SectionRatesAndRest", TestSectionRates);
            Run("SNOW.SectionEventsMassSlopeAndSeams", TestSectionEvents);
            return failed;
        }
        if (args.Length == 1 && args[0] == "--tyres")
        {
            Run("Wheel.MassSlipAndCoating", TestTyreTransfer);
            Run("Wheel.ResistanceAndReplication", TestTyreResistanceAndReplication);
            Run("Wheel.TruckLaunchAndGrade", () => TestTruckLaunch(modRoot));
            Run("Wheel.RollingAndSpinEmitter", TestWheelEmitter);
            Run("Wheel.MgfxProfiles", () => TestAC9MgfxExactSchema(modRoot));
            Run("Wheel.ThreeAxles", TestThreeAxles);
            Run("Wheel.Skirt", TestStage2VehicleFrontMaskAndBearing);
            Run("Wheel.Pass1", () => TestReplicatedTyrePixels(modRoot));
            return failed;
        }

        if (args.Length == 1 && args[0] == "--hatch")
        {
            TestDynamicHatchMassConservation();
            TestSnowThresholdAndEave();
            TestStackedHatches();
            return 0;
        }

        if (args.Length >= 1 && args[0] == "--bench")
        {
            string benchOut = @"D:\_AgentArtifacts\runs\bench_baseline";
            string liveDir = @"D:\_AgentArtifacts\runs\live_verify_v3";
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--out" && i + 1 < args.Length) benchOut = args[++i];
                else if (args[i] == "--live-dir" && i + 1 < args.Length) liveDir = args[++i];
            }
            return SnowBenchmarks.Run(modRoot, cfg, benchOut, liveDir);
        }

        if (args.Length >= 3 && args[0] == "--geometry-replay")
        {
            int b=Array.IndexOf(args,"--baseline");
            return MapFixtureReplay.Run(args[1], args[2], cfg, Array.IndexOf(args,"--match")>=0, b>=0 && b+1<args.Length ? args[b+1] : null);
        }

        if (args.Length == 2 && args[0] == "--light-gates")
            return RunPythonLightGates(Path.GetFullPath(args[1]));

        if (args.Length == 2 && args[0] == "--light-rd")
            return LiveGameVerifier.RunStage2(@"D:\_AgentArtifacts\runs\baro_isolated", Path.GetFullPath(args[1]),
                physics:true, airfield:true, review:true, lightRd:true);

        if (args.Length == 2 && args[0] == "--intro-sp")
            return LiveGameVerifier.RunStage2(@"D:\_AgentArtifacts\runs\baro_isolated", Path.GetFullPath(args[1]),
                physics:true, airfield:true, review:true, intro:true);

        if (args.Length == 2 && args[0] is "--truck-sp" or "--truck-mp")
            return LiveGameVerifier.RunStage2(@"D:\_AgentArtifacts\runs\baro_isolated", Path.GetFullPath(args[1]),
                physics:true, airfield:args[0] == "--truck-sp", truck:true);

        if (args.Length == 2 && args[0] is "--review-sp" or "--review-mp")
            return LiveGameVerifier.RunStage2(@"D:\_AgentArtifacts\runs\baro_isolated", Path.GetFullPath(args[1]),
                physics:true, airfield:args[0] == "--review-sp", review:true);

        if (args.Length == 2 && args[0] == "--physics-airfield")
            return LiveGameVerifier.RunStage2(@"D:\_AgentArtifacts\runs\baro_isolated", Path.GetFullPath(args[1]), physics: true, airfield: true);
        if (args.Length == 2 && args[0] == "--physics-load-smoke")
            return LiveGameVerifier.RunStage2(@"D:\_AgentArtifacts\runs\baro_isolated", Path.GetFullPath(args[1]), physics: true, loadSmoke: true);

        if (args.Length >= 1 && args[0] == "--physics-overhaul")
            return LiveGameVerifier.RunStage2(@"D:\_AgentArtifacts\runs\baro_isolated", args.Length > 1 ? Path.GetFullPath(args[1]) : Path.Combine(modRoot,"captures","physics_overhaul"), physics: true);

        if (args.Length >= 1 && (args[0] == "--live" || args[0] == "--attach" || args[0] == "--full-anim" || args[0] == "--stage1" || args[0] == "--stage2"))
        {
            bool attachOnly = args[0] == "--attach";
            bool fullAnim = args[0] == "--full-anim";
            bool stage1 = args[0] == "--stage1";
            bool stage2 = args[0] == "--stage2";
            string gameRoot = @"C:\Steam\steamapps\common\Barotrauma";
            string liveOut = stage2
                ? Path.Combine(modRoot, "captures", "stage2")
                : stage1
                    ? Path.Combine(modRoot, "captures", "stage1")
                    : @"D:\_AgentArtifacts\runs\live_verify";
            int timeoutSec = 120;
            int stopPid = 0;
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--out" && i + 1 < args.Length) liveOut = args[++i];
                else if (args[i] == "--game" && i + 1 < args.Length) gameRoot = args[++i];
                else if (args[i] == "--timeout" && i + 1 < args.Length && int.TryParse(args[++i], out int t)) timeoutSec = t;
                else if (args[i] == "--stop-pid" && i + 1 < args.Length && int.TryParse(args[++i], out int sp)) stopPid = sp;
            }
            if (stage2)
                return LiveGameVerifier.RunStage2(gameRoot, liveOut, timeoutSec);
            if (stage1)
                return LiveGameVerifier.RunStage1(gameRoot, liveOut, timeoutSec);
            return LiveGameVerifier.Run(gameRoot, liveOut, timeoutSec, attachOnly, stopPid, fullAnim);
        }

        if (args.Length >= 2 && args[0] == "--replay")
        {
            var rr = VosrReplayer.ReplayAndVerify(args[1], cfg);
            Console.WriteLine($"[VOSR REPLAY] v{rr.Version} mvid={rr.BuildMvid} steps={rr.StepsReplayed} ops={rr.OpsReplayed} mass={rr.FinalRecordedMass:F2}->{rr.FinalReplayedMass:F2}");
            if (rr.FirstDivergenceStep >= 0)
            {
                Console.WriteLine($"[DIVERGENCE] First divergence at step={rr.FirstDivergenceStep}, node={rr.FirstDivergenceNode} (x={rr.FirstDivergenceWorldX:F3}m): rec={rr.RecordedDepthM * 100f:F2}cm vs rep={rr.ReplayedDepthM * 100f:F2}cm (delta={rr.MaxDepthDeltaMm:F2}mm)");
                return 2;
            }
            Console.WriteLine("[VOSR REPLAY] BIT-EXACT MATCH (0 divergences across all steps)");
            return 0;
        }

        Run("Net16.Wire", HybridWire);
        Run("Net16.Hatches", HybridHatches);
        Run("Net16.Replay", HybridReplay);
        Run("Net16.StressClusteredLossAndLowHighParity", HybridStressClusteredLossAndLowHighParity);
        Run("SNOW.SectionRatesAndRest",TestSectionRates);
        Run("SNOW.SectionEventsMassSlopeAndSeams",TestSectionEvents);
        Run("SNOW.LateJoinShoulder",LateJoinShoulder);
        Run("SNOW.SectionCosts",SectionCosts);
        Run("ARCH.DeltaAllocation", DeltaAllocation);
        Run("ARCH.ViscoelasticContactAndReplica", LoadingCurve);
        Run("ARCH.MaterialAndMeltReplication", MaterialWire);
        Run("ARCH.ApertureOptics", ApertureOptics);
        Run("ARCH.RoofAndCatwalk", RoofVisibility);
        Run("ARCH.FireLOSAndEjecta", FireAndEjecta);
        Run("ARCH.ThermalRecovery", ThermalRecovery);
        Run("ARCH.ShelteredThaw", ShelteredThaw);
        Run("ARCH.SimultaneousAimAndShoot", InputOrdering);
        Run("ASTRA.O_DeltaDoorsAndMacDda", AstraO_DeltaDoorsAndMacDda);
        Run("ASTRA.PerzynaSemigroupAndFootCarry", AstraPerzynaSemigroupAndFootCarry);
        Run("ASTRA.SixBySixMultiPass052And090", AstraSixBySixMultiPass052And090);
        Run("ASTRA.Pillar7ThermoBlastWindChillMi8", AstraPillar7ThermoBlastWindChillMi8);

        // AC-1: Unified Continuum Physics (Bekker-Wong, Mass Conservation, Cohesive Walls, Mohr-Coulomb Avalanches, Finite Invariants)
        Run("BOOT.SupportHysteresisAndFixedCentre", TestBootSupport);
        Run("BOOT.Rearm30_60_120",TestFootRearm);
        Run("BOOT.BurstMaterialAndSettlement",TestBootBursts);
        Run("SHOVEL.CutFlightDeposit",TestBladeLedger);
        Run("SHOVEL.PreviewHandoff",TestPreviewHandoff);
        Run("SHOVEL.CrustCapacityBackpressure",TestBladeLimits);
        Run("LIGHT.EdgeContinuity",TestLightLimits);
        Run("LIGHT.ZeroLeakAndWallHaloGate", TestLightZeroLeakAndWallHaloGate);
        Run("LIGHT.SoftPenumbraAndContactGate", TestLightSoftPenumbraAndContactGate);
        Run("LIGHT.ZeroBandingAndRichColorGate", TestLightZeroBandingAndRichColorGate);
        Run("LIGHT.ApertureBounceAndVolumeGate", TestLightApertureBounceAndVolumeGate);
        Run("LIGHT.ZoomMotionTemporalStabilityGate", TestLightZoomMotionTemporalStabilityGate);
        Run("LIGHT.ExposureAndUnifiedFieldGate", TestLightExposureAndUnifiedFieldGate);
        Run("WIRE.MalformedCompressedBlock", TestBadSnowPacket);
        Run("AC1.BekkerWongExponentialHardeningAndZeroStaticCreep", TestAC1HardeningAndCreep);
        Run("AC1.DryMassConservationWithCrustShardsAndFlights", TestAC1MassConservation);
        Run("AC1.CohesiveWallRetentionAndStaticFootShoring", TestAC1CohesiveRetention);
        Run("AC1.RoofAvalancheMohrCoulombAndLandingMassReturn", TestAC1RoofAvalanche);
        Run("AC1.FiniteInvariantUnderExtremeImpact", TestAC1FiniteInvariants);
        Run("AC1.NoSawtoothShovelTrenchAndRoundedMound", TestAC1NoSawtoothAndRoundedMound);
        Run("AC1.StackedHatches", TestStackedHatches);
        Run("AC1.SnowThresholdAndEave", TestSnowThresholdAndEave);
        Run("AC1.DynamicHatchMassConservationAndIndoorDeposition", TestDynamicHatchMassConservation);
#if !SNOW_ONLY
        Run("INTRO.TimelineSplineSpringCameraWireAndOrganicDisembark", TestIntroDirectorTimelineCameraAndWire);
#endif

        // AC-2: Footprint Geometry, Wind Saltation Wall Drifts (BlockedDoorDepth), Stage 1 Fixed-Point & Crash Safety
        Run("AC2.FlatBootSoleProfileNoSharpHornsOrSlits", TestAC2FlatSoleNoHorns);
        Run("AC2.WindSaltationWallDriftExceedsBlockedDoorDepth", TestAC2WallDriftBlockedDoor);
        Run("AC2.WindwardScourAndLeewardTablerWallDrift", TestAC2WindwardScourAndLeewardDrift);
        Run("STAGE1.AntiRecursionFootIkToBearingFixedPoint", TestStage1AntiRecursionAndCalibration);
        Run("STAGE1.CrashSafetyExtremeVostokGeometry", TestStage1CrashSafetyExtremeGeometry);

        // AC-3: Welded SnowTopology Chains, Sloped Roofs, FreeEaves
        Run("AC3.WeldedChainsSlopedRoofAndFreeEaves", TestAC3WeldedChainsAndSlopedRoof);

        // AC-4/AC-5: Paired 2-Row HalfVector4 Atlas, Dynamic Chain Envelope, 3-Tier Particles + Crust Shards
        Run("AC4.PairedTwoRowAtlasAndDynamicUnclippedChainEnvelope", TestAC4AtlasAndDynamicEnvelope);
        Run("AC5.ThreeTierContactParticlesAndCrustFractureShards", TestAC5ThreeTierParticles);

        // AC-6: Vehicles (6x6 vs T-72A), Parked Mi-8 + Rotor Scour, Dynamic Crates, Shovel Excavation/Throw
        Run("AC6.WheeledVsTrackedDifferentiatedRutsAndZeroSharkFin", TestAC6Vehicles);
        Run("STAGE2.WheelSkirtAndZeroBearingRise", TestStage2VehicleFrontMaskAndBearing);
        Run("OVERHAUL.RagdollRestImpactRollAndPrediction", TestProne);
        Run("OVERHAUL.NoSnowUnderRoofHullDoorOrStairs", TestRoofPlacement);
        Run("Wheel.MassSlipAndCoating", TestTyreTransfer);
        Run("Wheel.ResistanceAndReplication", TestTyreResistanceAndReplication);
        Run("Wheel.TruckLaunchAndGrade", () => TestTruckLaunch(modRoot));
        Run("Wheel.RollingAndSpinEmitter", TestWheelEmitter);
        Run("OVERHAUL.ThreeLoadedTyresFrontDepthAndWorkHardening", TestThreeAxles);
        Run("OVERHAUL.ReplicatedTyrePassIgnoresPresentationPose", () => TestReplicatedTyrePixels(modRoot));
        Run("OVERHAUL.VisibleAtlasSeamAndPartialConfirmation", TestVisibleSeam);
        Run("OVERHAUL.FarseerBearingMovesExistingContact", TestMovingFixture);
        Run("OVERHAUL.SignedSaltationBanksCapacityAndCavityMass", TestTransport);
        Run("OVERHAUL.RotorHeightCrustPerimeterAndMass", TestRotorEntrainment);
        Run("OVERHAUL.RotorCloudUsesLocalSnow", TestRotorCloudSource);
        Run("OVERHAUL.PowderArrestAndCrustTrailRetention", TestMaterialRest);
        Run("OVERHAUL.WeatherWorkBoundedAcrossWindReversals", TestWeatherSlice);
        Run("STAGE2.BlizzardTrackInfillFrontMaskBearingAndStainSmooth", TestStage2BlizzardTrackInfillAndStain);
        Run("STAGE2.FootstepAudioStanceWeightGateInvariants", TestStage2FootstepAudioGateInvariants);
        Run("AC6.SnowRunnerTerramechanicsBowWaveAndTrailingAxleRelief", TestAC6SnowRunnerTerramechanics);
        Run("AC6.ParkedMi8HeavyMultiWheelZeroSpikesAndRotorScour", TestAC6ParkedMi8AndRotor);
        Run("AC6.DynamicBodiesDropEmbedAndSlidingFurrow", TestAC6DynamicBodies);
        Run("AC6.ShovelExcavateAndDepositMassConservation", TestAC6ShovelMassConservation);

        // AC-7: Unified 6-Byte Block Replication + Late-Join Sync + Client Prediction Reconcile
        Run("AC7.SixByteBlockReplicationAndPredictionReconcile", TestAC7Replication);

        // AC-10: Passable Giant Snowdrift H_bearing Collision, Non-Lego Slopes & Vertical Seam Welding
        Run("AC10.GiantDriftBearingColliderAndSeamlessDeckToSlope", TestAC10BearingColliderAndSeams);

        // AC-11: Cohesive Flat Bridges, Vehicle Belly, Zero Dark Top Edge
        Run("AC11.CohesiveFlatBridgeRunningNoEggCartonWaves", TestAC11CohesiveFlatBridgeRunning);
        Run("AC11.VehicleBellyDeepDriftLevelingAndMass", TestAC11VehicleBellyDeepDrift);

        // AC-12/13: Low-Clearance Safety, Micro-Seam Vertical Continuity, Single ChainShape Collider
        Run("AC12.LowClearanceMicroSeamAndWallBearingInvariant", TestAC12LowClearanceMicroSeamAndWallBearing);
        Run("AC13.SingleChainShapeColliderAndGetFloorYNormals", TestAC13SolidSnowPolygonCoreAndNoPassThrough);
        Run("STAGE1.ConcaveJunctionChainShapeLandingAndTraverse", TestStage1ConcaveJunctionStability);
        Run("STAGE1.WeatherSaltationAndLandingZeroSpike", TestStage1WeatherSaltationAndLandingZeroSpike);

        // AC-8: Multi-Scale Performance (600m / 2000m / 5000m) + 2400-Tick Soak
        Run("AC8.MultiScalePerf600m2000m5000m", TestAC8MultiScalePerformance);
        Run("AC8.LongSoak2400TicksStabilityAndZeroAlloc", TestAC8LongSoak);

        // AC-9: MGFX v8 Byte-Exact Schema (DX11 + OpenGL) & Barotrauma 1.15.33.2 Harmony Targets
        Run("AC9.MgfxV8ExactSchemaDx11AndOpenGL", () => TestAC9MgfxExactSchema(modRoot));
        Run("AC9.Barotrauma115332HarmonyTargetsMetadata", TestAC9HarmonyTargets);

        // Diagnostics & Live-Game Regressions
        Run("DIAG1.VosrV6DeterministicReplayAndFirstDivergenceLocalizer", () => TestDiag1VosrReplay(modRoot));
        Run("DIAG2.LoopbackDiagHostAuthLifecycleAndRenderDocProbe", TestDiag2LoopbackHost);
        Run("LIVE1.LongSoakBlizzardEquilibriumAndSeamWeld", TestLive1LongSoakAndSeamWeld);
        Run("LIVE2.ZoomedOutParticleMeshZeroClampCrash", TestLive2ZoomedOutParticleMeshClamp);

        // Hardware D3D11 Visual Production Harness (REAL ChainCover + SnowProfileAtlas + SnowChainMesh + AirPowder + AirClods!)
        string outDir = Environment.GetEnvironmentVariable("VOSTOK_VERIFY_OUTPUT") ?? Path.Combine(modRoot, "captures", "SnowVerify");
        Directory.CreateDirectory(outDir);
        Run("VISUAL.RenderAllSevenProductionDx11Scenes", () => RenderAllScenes(modRoot, outDir));
        Run("AC11.ZeroDarkTopEdgeOpticalInvariant", () => TestAC11ZeroDarkTopEdge(outDir));
        Run("AC14.ForegroundPass1BootOcclusionOnSlopedDrift", () => TestAC14ForegroundBootOcclusion(modRoot, outDir));

        Console.WriteLine($"RESULT: {passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            failed++;
            Console.WriteLine($"[FAIL] {name} -> {ex.Message}");
        }
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException(msg);
    }

    private static WeatherState CalmCold() => new()
    {
        Temperature = -16f, Wind = new Vec2(1.4f, 0f), WindSpeed = 1.4f, Snowfall = 0f, Drifting = 0f, Cloud = 0.25f
    };

    private static WeatherState HeavyBlizzard() => new()
    {
        Temperature = -6f, Wind = new Vec2(16f, 0f), WindSpeed = 16f, Snowfall = 1.0f, Drifting = 0.85f, Cloud = 0.92f
    };

    private static SnowField BuildFlatField(float left, float right, float depth = 0.46f, float density = 135f, bool leftWall = false)
    {
        int budget = Math.Max(65536, (int)((right - left + 10f) * 40f));
        var grid = new WeatherGrid(new WeatherRect(left - 2f, -2f, right + 2f, 6f), 0.5f, budget);
        grid.Geometry.Add(new WeatherRect(left, -1.0f, right, 0.0f));
        if (leftWall) grid.Geometry.Add(new WeatherRect(left - 0.8f, 0.0f, left + 0.01f, 3.0f));
        grid.Seal();
        var topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, cfg);
        field.Initialize(depth, density);
        return field;
    }

    private static void AddWallDrift(SnowField field, float wallX, float reach, float extraHeight)
    {
        for (int i = 0; i < field.Count; i++)
        {
            ref readonly SnowTopologyNode nd = ref field.Topology.Nodes[i];
            float dist = nd.X - wallX;
            if (dist < 0f || dist > reach) continue;
            float t = 1f - dist / reach;
            float add = extraHeight * t * t * (1.25f - 0.25f * t);
            var payload = new SnowPayload { Mass = add * nd.ArcWidth * 145f, Volume = add * nd.ArcWidth };
            field.DepositPayload(new Vec2(nd.X, nd.GroundY + 0.5f), nd.ArcWidth, ref payload, i);
        }
    }

    private static void AddSlopedBeam(WeatherGrid grid, Vec2 a, Vec2 b, float thickness)
    {
        Vec2 d = b - a;
        float len = MathF.Max(0.001f, d.Length());
        Vec2 n = new(-d.Y / len, d.X / len);
        if (n.Y < 0f) n = -n;
        Span<Vec2> quad = stackalloc Vec2[4];
        quad[0] = a; quad[1] = b; quad[2] = b - n * thickness; quad[3] = a - n * thickness;
        grid.Geometry.Add(quad);
    }

    private static float SurfaceY(SnowField field, float x, float fallback = 0.44f) =>
        field.TopUnder(x, 1.8f, 1.8f, out float topY, out _) ? topY : fallback;

    // =========================================================================
    // AC-1 TESTS
    // =========================================================================

    private static void TestAC1HardeningAndCreep()
    {
        SnowField field = BuildFlatField(-10f, 10f, 0.48f, 135f);
        WeatherState cold = CalmCold();

        float x = -2.0f;
        int idx = field.FindCover(new Vec2(x, 0.40f), 0.5f);
        float d0 = field.HTread[idx];
        for (int f = 0; f < 10; f++)
        {
            field.StampFoot(new Vec2(x - 0.13f, 0.24f), new Vec2(x + 0.13f, 0.24f), 0.115f, 820f, new Vec2(0.8f, f == 0 ? -0.5f : 0f), 0.016f, false, f == 0 ? (byte)6 : (byte)0);
            field.StepGravity(in cold, 0.016f);
        }
        float dAfterWalk = field.HTread[idx];
        float rhoAfterWalk = field.Density[idx];
        float activeCompAfterWalk = field.ActiveCompaction[idx];
        Assert(d0 - dAfterWalk >= 0.06f && d0 - dAfterWalk <= 0.30f, $"Walk sinkage out of range: {(d0 - dAfterWalk) * 100f:F1}cm");
        Assert(rhoAfterWalk > 155f && activeCompAfterWalk >= 0.40f, $"Active-layer hardening failed: rho={rhoAfterWalk:F1}, activeComp={activeCompAfterWalk:F2}");

        // Re-stepping same hardened footprint must sink dramatically less
        float dBeforeRestep = dAfterWalk;
        for (int f = 0; f < 8; f++)
        {
            field.StampFoot(new Vec2(x - 0.13f, 0.26f), new Vec2(x + 0.13f, 0.26f), 0.115f, 820f, new Vec2(0.2f, -0.2f), 0.016f, false, 0);
            field.StepGravity(in cold, 0.016f);
        }
        float restepDelta = dBeforeRestep - field.HTread[idx];
        Assert(restepDelta < 0.045f, $"Work-hardened re-step sank too much: {restepDelta * 100f:F1}cm");

        // Static standing 120 ticks must not creep into floor
        float sx = 3.0f;
        int sIdx = field.FindCover(new Vec2(sx, 0.40f), 0.5f);
        for (int f = 0; f < 12; f++)
        {
            field.StampFoot(new Vec2(sx - 0.13f, 0.34f), new Vec2(sx + 0.13f, 0.34f), 0.115f, 400f, Vec2.Zero, 0.016f, false, 0);
            field.StepGravity(in cold, 0.016f);
        }
        float settled = field.HTread[sIdx];
        for (int f = 0; f < 120; f++)
        {
            field.StampFoot(new Vec2(sx - 0.13f, settled), new Vec2(sx + 0.13f, settled), 0.115f, 400f, Vec2.Zero, 0.016f, false, 0);
            field.StepGravity(in cold, 0.016f);
        }
        float creep = MathF.Abs(settled - field.HTread[sIdx]);
        Assert(creep < 0.020f, $"Static boot creep exceeded 2.0cm: {creep * 100f:F2}cm");
        Console.WriteLine($"  [AC1] sink={(d0 - dAfterWalk) * 100f:F1}cm, rho={rhoAfterWalk:F0}kg/m3, restep={restepDelta * 100f:F2}cm, creep={creep * 100f:F2}cm");
    }

    private static void TestAC1MassConservation()
    {
        SnowField field = BuildFlatField(-12f, 12f, 0.48f, 138f);
        double m0 = field.TotalMass + field.Flights.Mass + field.Flights.Exported;
        WeatherState cold = CalmCold();
        for (int s = 0; s < 10; s++)
        {
            float x = -6f + s * 1.1f;
            field.StampFoot(new Vec2(x - 0.14f, 0.24f), new Vec2(x + 0.14f, 0.24f), 0.12f, 1650f, new Vec2(1.2f, -1.8f), 0.016f, false, 1);
            for (int t = 0; t < 4; t++) field.StepGravity(in cold, 0.016f);
        }
        for (int t = 0; t < 140; t++) field.StepGravity(in cold, 0.016f);
        double m1 = field.TotalMass + field.Flights.Mass + field.Flights.Exported;
        double errPct = Math.Abs(m1 - m0) / Math.Max(1.0, m0) * 100.0;
        Assert(errPct < 0.5, $"Dry mass conservation drift too high: {errPct:F3}%");
        Console.WriteLine($"  [AC1] mass0={m0:F2}kg, mass1={m1:F2}kg, drift={errPct:F4}%");
    }

    private static void TestAC1CohesiveRetention()
    {
        SnowField field = BuildFlatField(-8f, 8f, 0.48f, 145f);
        WeatherState cold = CalmCold();
        int idx = field.FindCover(new Vec2(0f, 0.40f), 0.5f);
        for (int f = 0; f < 8; f++)
        {
            field.StampFoot(new Vec2(-0.14f, 0.22f), new Vec2(0.14f, 0.22f), 0.115f, 950f, new Vec2(0.5f, -0.4f), 0.016f, false, 0);
            field.StepGravity(in cold, 0.016f);
        }
        float dAfter = field.HTread[idx];
        for (int f = 0; f < 180; f++) field.StepGravity(in cold, 0.016f);
        float dLater = field.HTread[idx];
        float refill = dLater - dAfter;
        Assert(refill < 0.030f, $"Footprint collapsed under gravity: refilled {refill * 100f:F1}cm");
        Console.WriteLine($"  [AC1] footprint tread after 180 ticks: {dAfter * 100f:F1}cm -> {dLater * 100f:F1}cm (refill={refill * 100f:F2}cm)");
    }

    private static void TestAC1RoofAvalanche()
    {
        var grid = new WeatherGrid(new WeatherRect(-14f, -2f, 14f, 10f), 0.5f, 16384);
        grid.Geometry.Add(new WeatherRect(-12f, -1f, 12f, 0f));
        AddSlopedBeam(grid, new Vec2(-6f, 5.4f), new Vec2(-1.0f, 2.1f), 0.30f); // ~33 deg steep roof
        grid.Seal();
        var topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, cfg);
        field.Initialize(0.40f, 132f);

        // Overburden roof snow so Mohr-Coulomb safety factor fails
        for (int i = 0; i < field.Count; i++)
        {
            ref readonly SnowTopologyNode nd = ref topo.Nodes[i];
            if (nd.GroundY > 1.5f)
            {
                var payload = new SnowPayload { Mass = 0.55f * nd.ArcWidth * 185f, Volume = 0.55f * nd.ArcWidth };
                field.DepositPayload(new Vec2(nd.X, nd.GroundY + 0.5f), nd.ArcWidth, ref payload, i);
            }
        }
        double massBefore = field.TotalMass + field.Flights.Mass + field.Flights.Exported;
        WeatherState storm = HeavyBlizzard();
        int peakFlights = 0;
        for (int t = 0; t < 240; t++)
        {
            field.StepGravity(in storm, 0.016f);
            if (field.Flights.Count > peakFlights) peakFlights = field.Flights.Count;
        }
        double massAfter = field.TotalMass + field.Flights.Mass + field.Flights.Exported;
        double driftPct = Math.Abs(massAfter - massBefore) / Math.Max(1.0, massBefore) * 100.0;
        Assert(peakFlights > 0 || field.Flights.Exported > 0f, "Steep overloaded roof failed to shed avalanche flights");
        Assert(driftPct < 1.0, $"Roof avalanche mass drift too high: {driftPct:F2}%");
        Console.WriteLine($"  [AC1] Roof avalanche peakFlights={peakFlights}, massDrift={driftPct:F3}%");
    }

    private static void TestAC1FiniteInvariants()
    {
        SnowField field = BuildFlatField(-8f, 8f, 0.48f, 135f);
        WeatherState storm = HeavyBlizzard();
        field.StampFoot(new Vec2(-0.5f, -0.5f), new Vec2(0.5f, -0.5f), 0.25f, 50000f, new Vec2(25f, -25f), 0.05f, false, 1);
        for (int t = 0; t < 30; t++) field.StepGravity(in storm, 0.033f);
        for (int i = 0; i < field.Count; i++)
        {
            Assert(float.IsFinite(field.HBack[i]) && field.HBack[i] >= 0f, $"Invalid HBack at {i}");
            Assert(float.IsFinite(field.HTread[i]) && field.HTread[i] >= 0f && field.HTread[i] <= field.HBack[i] + 1e-4f, $"Invalid HTread at {i}");
            Assert(float.IsFinite(field.Density[i]) && field.Density[i] >= SnowMaterial.MinDensity - 1f, $"Invalid Density at {i}");
            Assert(float.IsFinite(field.Crust[i]) && field.Crust[i] >= 0f && field.Crust[i] <= 1.001f, $"Invalid Crust at {i}");
        }
    }

    // =========================================================================
    // AC-2 & AC-3 TESTS
    // =========================================================================

    private static void TestAC2FlatSoleNoHorns()
    {
        SnowField field = BuildFlatField(-8f, 8f, 0.48f, 132f);
        WeatherState cold = CalmCold();
        for (int f = 0; f < 10; f++)
        {
            field.StampFoot(new Vec2(-0.14f, 0.28f), new Vec2(0.14f, 0.28f), 0.12f, 860f, new Vec2(0.4f, f == 0 ? -0.45f : 0f), 0.016f, false, 0);
            field.StepGravity(in cold, 0.016f);
        }
        int center = field.FindCover(new Vec2(0f, 0.30f), 0.5f);
        float dCenter = field.HTread[center];
        float dL = field.HTread[Math.Max(0, center - 1)];
        float dR = field.HTread[Math.Min(field.Count - 1, center + 1)];
        float flatDiff = MathF.Max(MathF.Abs(dL - dCenter), MathF.Abs(dR - dCenter));
        float maxBerm = 0f;
        for (int k = -10; k <= 10; k++)
        {
            int ni = Math.Clamp(center + k, 0, field.Count - 1);
            maxBerm = MathF.Max(maxBerm, field.HBack[ni] - 0.48f);
        }
        float cavity = field.HBack[center] - field.HTread[center];
        Assert(flatDiff < 0.025f, $"Boot bottom not flat: diff={flatDiff * 100f:F2}cm");
        Assert(maxBerm < 0.020f, $"Unrealistic berm horn: {maxBerm * 100f:F1}cm");
        Assert(cavity >= 0.075f && cavity <= 0.165f, $"Stage 1 footprint wall (HBack-HTread) out of 7.5..16.5cm range: {cavity * 100f:F1}cm");
        Console.WriteLine($"  [AC2] flatDiff={flatDiff * 100f:F2}cm, berm={maxBerm * 100f:F2}cm, rim={cavity * 100f:F1}cm");
    }

    private static void TestAC2WallDriftBlockedDoor()
    {
        // Verify SeedEquilibrium + blizzard saltation builds leeward wall drift > cfg.BlockedDoorDepth (0.55m)
        var grid = new WeatherGrid(new WeatherRect(-2f, -2f, 16f, 6f), 0.5f, 16384);
        grid.Geometry.Add(new WeatherRect(0f, -1f, 14f, 0f));
        grid.Geometry.Add(new WeatherRect(-0.8f, 0f, 0.0f, 3.2f)); // Retaining wall at x=0
        grid.Seal();
        var topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, cfg);
        field.SeedEquilibrium(0.36f, windX: 12f);

        float wallMax = 0f, openDeck = 0f;
        int openCount = 0;
        for (int i = 0; i < field.Count; i++)
        {
            ref readonly SnowTopologyNode nd = ref topo.Nodes[i];
            if (nd.X < 1.2f) wallMax = MathF.Max(wallMax, field.HBack[i]);
            else if (nd.X > 4.0f && nd.X < 10.0f) { openDeck += field.HBack[i]; openCount++; }
        }
        openDeck /= Math.Max(1, openCount);
        Assert(wallMax >= cfg.DoorDepth, $"Wall drift {wallMax:F2}m did not exceed BlockedDoorDepth={cfg.DoorDepth:F2}m!");
        Assert(wallMax > openDeck + 0.16f, $"Wall drift {wallMax:F2}m not meaningfully deeper than open deck {openDeck:F2}m");
        Console.WriteLine($"  [AC2] SeedEquilibrium wallDrift={wallMax * 100f:F1}cm (> BlockedDoor={cfg.DoorDepth * 100f:F0}cm), openDeck={openDeck * 100f:F1}cm");
    }

    private static void TestStage1AntiRecursionAndCalibration()
    {
        Assert(SnowTuning.EnableContactParticles, "Stage 2 requires SnowTuning.EnableContactParticles == true!");

        // Case A: Open deck 0.24m — FootIK pulls sole.Y 12cm BELOW H_bearing for 600 ticks (10s, ~83 collider rebuild cycles!)
        // Also verify parallel predicted=true vs authoritative convergence (<5mm on every tick) and monotonic non-rising H_bearing.
        SnowField deck = BuildFlatField(-6f, 6f, 0.24f, 140f);
        SnowField deckPred = BuildFlatField(-6f, 6f, 0.24f, 140f);
        WeatherState cold = CalmCold();
        int idxDeck = deck.FindCover(new Vec2(0f, 0.20f), 0.5f);
        float deckBear0 = SnowBearingProfile.RawBearingThickness(deck.HBack[idxDeck], deck.HTread[idxDeck], deck.ActiveCompaction[idxDeck]);
        Assert(MathF.Abs(deckBear0 - 0.11f) <= 0.012f, $"Deck initial H_bearing calibration drift: {deckBear0:F3}m (expected ~0.110m)");

        float maxDeckPredDiff = 0f;
        float maxDeckRise = 0f;
        float maxMacroDeckRise = 0f;
        SnowBearingProfile.TrySampleBearingAt(deck, 0f, 0.24f, out float prevMacroDeckBear, out _, out _);
        for (int t = 0; t < 600; t++)
        {
            float bearBefore = SnowBearingProfile.RawBearingThickness(deck.HBack[idxDeck], deck.HTread[idxDeck], deck.ActiveCompaction[idxDeck]);
            float footIkSoleY = MathF.Max(0.005f, bearBefore - 0.12f); // Simulates FootIK aiming below H_bearing!
            deck.StampFootContinuous(new Vec2(0f, footIkSoleY), new Vec2(0f, footIkSoleY),
                new Vec2(-0.12f, footIkSoleY), new Vec2(0.12f, footIkSoleY),
                stanceWeight: 1.0f, downSpeed: 0f, velX: 0f, dt: 1f / 60f, predicted: false);
            if (t < 30)
            {
                deckPred.StampFootContinuous(new Vec2(0f, footIkSoleY), new Vec2(0f, footIkSoleY),
                    new Vec2(-0.12f, footIkSoleY), new Vec2(0.12f, footIkSoleY),
                    stanceWeight: 1.0f, downSpeed: 0f, velX: 0f, dt: 1f / 60f, predicted: true);
                float dPred = MathF.Max(
                    MathF.Abs(deckPred.VisualTread(idxDeck) - deck.HTread[idxDeck]),
                    MathF.Abs(deckPred.VisualBack(idxDeck) - deck.HBack[idxDeck]));
                if (dPred > maxDeckPredDiff) maxDeckPredDiff = dPred;
            }
            float bearAfter = SnowBearingProfile.RawBearingThickness(deck.HBack[idxDeck], deck.HTread[idxDeck], deck.ActiveCompaction[idxDeck]);
            if (bearAfter - bearBefore > maxDeckRise) maxDeckRise = bearAfter - bearBefore;
            Assert(bearAfter <= bearBefore + 0.0005f, $"H_bearing ROSE on 0.24m deck tick {t}: {bearBefore:F4} -> {bearAfter:F4}m");
            if (SnowBearingProfile.TrySampleBearingAt(deck, 0f, 0.24f, out float curMacroDeckBear, out _, out _))
            {
                if (curMacroDeckBear - prevMacroDeckBear > maxMacroDeckRise) maxMacroDeckRise = curMacroDeckBear - prevMacroDeckBear;
                Assert(curMacroDeckBear <= prevMacroDeckBear + 0.0005f, $"Macro H_bearing ROSE on 0.24m deck tick {t}: {prevMacroDeckBear:F4} -> {curMacroDeckBear:F4}m");
                prevMacroDeckBear = curMacroDeckBear;
            }
            if (t % 7 == 0) deck.StepGravity(in cold, 1f / 60f);
        }
        float deckBear1 = SnowBearingProfile.RawBearingThickness(deck.HBack[idxDeck], deck.HTread[idxDeck], deck.ActiveCompaction[idxDeck]);
        float deckHBack = deck.HBack[idxDeck];
        float deckHTread = deck.HTread[idxDeck];
        float deckHFront = deck.FrontDepth(idxDeck, includePrediction: false);
        Assert(MathF.Abs(deckBear1 - deckBear0) <= 0.002f, $"FootIK->HTread->H_bearing drift on 0.24m deck! {deckBear0:F4}m -> {deckBear1:F4}m");
        Assert(maxDeckPredDiff <= 0.005f, $"Predicted vs authoritative diverged >5mm on 0.24m deck: {maxDeckPredDiff * 1000f:F2}mm");
        Assert(deckHFront - deckHTread >= 0.030f && deckHFront - deckHTread <= 0.055f,
            $"Deck boot immersion (HFront - HTread) out of range: {(deckHFront - deckHTread) * 100f:F1}cm (expected 3.0..5.5cm for FrontLipRatio=0.48, FootBackDropRatio=0.42)");
        Assert(deckHBack - deckHFront >= 0.032f,
            $"Deck visible footprint cavity (HBack - HFront) too shallow: {(deckHBack - deckHFront) * 100f:F1}cm (expected >= 3.2cm)");
        deck.ClearDepressions();

        // Case B: Deep snowdrift 1.60m — FootIK pulls sole.Y 14cm BELOW H_bearing for 600 ticks
        SnowField drift = BuildFlatField(-6f, 6f, 1.60f, 140f);
        SnowField driftPred = BuildFlatField(-6f, 6f, 1.60f, 140f);
        int idxDrift = drift.FindCover(new Vec2(0f, 1.40f), 0.5f);
        float driftBear0 = SnowBearingProfile.RawBearingThickness(drift.HBack[idxDrift], drift.HTread[idxDrift], drift.ActiveCompaction[idxDrift]);
        Assert(MathF.Abs(driftBear0 - 1.38f) <= 0.012f, $"1.60m drift initial H_bearing calibration drift: {driftBear0:F3}m (expected ~1.380m)");

        float maxDriftPredDiff = 0f;
        for (int t = 0; t < 600; t++)
        {
            float bearBefore = SnowBearingProfile.RawBearingThickness(drift.HBack[idxDrift], drift.HTread[idxDrift], drift.ActiveCompaction[idxDrift]);
            float footIkSoleY = bearBefore - 0.14f;
            drift.StampFootContinuous(new Vec2(0f, footIkSoleY), new Vec2(0f, footIkSoleY),
                new Vec2(-0.12f, footIkSoleY), new Vec2(0.12f, footIkSoleY),
                stanceWeight: 1.0f, downSpeed: 0f, velX: 0f, dt: 1f / 60f, predicted: false);
            if (t < 30)
            {
                driftPred.StampFootContinuous(new Vec2(0f, footIkSoleY), new Vec2(0f, footIkSoleY),
                    new Vec2(-0.12f, footIkSoleY), new Vec2(0.12f, footIkSoleY),
                    stanceWeight: 1.0f, downSpeed: 0f, velX: 0f, dt: 1f / 60f, predicted: true);
                float dPred = MathF.Max(
                    MathF.Abs(driftPred.VisualTread(idxDrift) - drift.HTread[idxDrift]),
                    MathF.Abs(driftPred.VisualBack(idxDrift) - drift.HBack[idxDrift]));
                if (dPred > maxDriftPredDiff) maxDriftPredDiff = dPred;
            }
            float bearAfter = SnowBearingProfile.RawBearingThickness(drift.HBack[idxDrift], drift.HTread[idxDrift], drift.ActiveCompaction[idxDrift]);
            Assert(bearAfter <= bearBefore + 0.0005f, $"H_bearing ROSE on 1.60m drift tick {t}: {bearBefore:F4} -> {bearAfter:F4}m");
            if (t % 7 == 0) drift.StepGravity(in cold, 1f / 60f);
        }
        float driftBear1 = SnowBearingProfile.RawBearingThickness(drift.HBack[idxDrift], drift.HTread[idxDrift], drift.ActiveCompaction[idxDrift]);
        float driftHBack = drift.HBack[idxDrift];
        float driftHTread = drift.HTread[idxDrift];
        float driftHFront = drift.FrontDepth(idxDrift, includePrediction: false);
        Assert(MathF.Abs(driftBear1 - driftBear0) <= 0.002f, $"FootIK->HTread->H_bearing drift on 1.60m drift! {driftBear0:F4}m -> {driftBear1:F4}m");
        Assert(maxDriftPredDiff <= 0.005f, $"Predicted vs authoritative diverged >5mm on 1.60m drift: {maxDriftPredDiff * 1000f:F2}mm");
        Assert(drift.ActiveCompaction[idxDrift] >= 0.90f, $"ActiveCompaction did not reach full [0..1] range on 1.60m drift: {drift.ActiveCompaction[idxDrift]:F2}");
        Assert(driftHFront - driftHTread >= 0.050f && driftHFront - driftHTread <= 0.085f,
            $"Drift boot immersion (HFront - HTread) out of range: {(driftHFront - driftHTread) * 100f:F1}cm (expected 5.0..8.5cm for FrontLipRatio=0.48, FootBackDropRatio=0.42)");
        Assert(driftHBack - driftHFront >= 0.055f,
            $"Drift visible footprint cavity (HBack - HFront) too shallow: {(driftHBack - driftHFront) * 100f:F1}cm (expected >= 5.5cm)");

        Console.WriteLine($"  [STAGE1] Anti-recursion OK (600 ticks, maxRise={maxDeckRise * 1000f:F2}mm, maxMacroRise={maxMacroDeckRise * 1000f:F2}mm, predErr={MathF.Max(maxDeckPredDiff, maxDriftPredDiff) * 1000f:F2}mm): deck H_bear={deckBear0:F3}->{deckBear1:F3}m HFront-HTread={(deckHFront - deckHTread) * 100f:F1}cm HBack-HFront={(deckHBack - deckHFront) * 100f:F1}cm | drift H_bear={driftBear0:F3}->{driftBear1:F3}m HFront-HTread={(driftHFront - driftHTread) * 100f:F1}cm HBack-HFront={(driftHBack - driftHFront) * 100f:F1}cm activeComp={drift.ActiveCompaction[idxDrift]:F2}");
    }

    private static void TestStage1CrashSafetyExtremeGeometry()
    {
        // Extreme ВОСТОК-10 geometry stress test:
        // - Nodes with Clearance < 0.04m (0.005m, 0.020m, 0.038m)
        // - Slab joints with vertical micro-steps (2.5cm, 5cm)
        // - Closed & open gates (IsGate) and stairs (IsStairs)
        // - Non-overlapping 8m chunk boundary continuity check
        var grid = new WeatherGrid(new WeatherRect(-2f, -1f, 22f, 6f), 0.25f, 65536);
        grid.Geometry.Add(new WeatherRect(0f, -0.5f, 7.5f, 0.0f));
        grid.Geometry.Add(new WeatherRect(7.5f, -0.5f, 15.0f, 0.03f));
        grid.Geometry.Add(new WeatherRect(15.0f, -0.5f, 20.0f, 0.0f));
        grid.Geometry.Add(new WeatherRect(20.0f, -0.5f, 21.0f, 3.4f));
        // Extreme low-clearance lintels (< 0.04m!)
        grid.Geometry.Add(new WeatherRect(1.0f, 0.005f, 1.6f, 0.30f));
        grid.Geometry.Add(new WeatherRect(2.5f, 0.020f, 3.2f, 0.30f));
        grid.Geometry.Add(new WeatherRect(4.0f, 0.038f, 4.6f, 0.30f));
        grid.Seal();

        SnowTopology topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, cfg);
        field.SeedEquilibrium(1.35f, windX: 11f, nominalDensity: 150f);

        // Verify TransferFrom, DropUnsupportedGateSnow, StepWeather, StepGravity, and StampFootContinuous never throw
        var field2 = new SnowField(topo, cfg);
        field2.TransferFrom(field, Vec2.Zero);
        field2.DropUnsupportedGateSnow();
        WeatherState storm = HeavyBlizzard();
        for (int t = 0; t < 20; t++)
        {
            field2.StepWeather(in storm, 0.25f);
            field2.StepGravity(in storm, 0.016f);
        }
        // Test NaN / Inf / extreme coordinates safety
        field2.StampFootContinuous(new Vec2(float.NaN, 0f), new Vec2(5f, 0f), new Vec2(4.9f, 0f), new Vec2(5.1f, 0f), 1f, 0f, 0f, 0.016f, false);

        // Verify non-overlapping 8m chunk split shares exact boundary vertex (zero overlap!)
        Span<Vec2> pts0 = stackalloc Vec2[256], pts1 = stackalloc Vec2[256];
        Span<int> st0 = stackalloc int[32], cnt0 = stackalloc int[32], st1 = stackalloc int[32], cnt1 = stackalloc int[32];
        Span<bool> ow0 = stackalloc bool[32], ow1 = stackalloc bool[32];
        Span<Vec2> pg0 = stackalloc Vec2[32], ng0 = stackalloc Vec2[32], pg1 = stackalloc Vec2[32], ng1 = stackalloc Vec2[32];
        int n0 = SnowBearingProfile.ExtractRuns(field2, 0f, 8f, pts0, Span<float>.Empty, st0, cnt0, ow0, pg0, ng0, out int r0);
        int n1 = SnowBearingProfile.ExtractRuns(field2, 8f, 16f, pts1, Span<float>.Empty, st1, cnt1, ow1, pg1, ng1, out int r1);
        Assert(r0 >= 1 && r1 >= 1 && n0 >= 3 && n1 >= 3, $"Expected active bearing runs across 8m boundary: r0={r0}, r1={r1}");
        float c0MaxX = pts0[st0[r0 - 1] + cnt0[r0 - 1] - 1].X;
        float c1MinX = pts1[st1[0]].X;
        Assert(MathF.Abs(c0MaxX - c1MinX) < 0.005f, $"8m chunk seam mismatch (overlap/gap): chunk0.endX={c0MaxX:F4} vs chunk1.startX={c1MinX:F4}");

        for (int i = 0; i < field2.Count; i++)
        {
            Assert(float.IsFinite(field2.HBack[i] + field2.HTread[i] + field2.Density[i] + field2.ActiveCompaction[i] + field2.FrontMask[i]),
                $"Non-finite state at node {i}");
        }
        Console.WriteLine($"  [STAGE1] Crash-safety OK: 0 exceptions across Clearance<0.04m/slabs/storm; 8m seam exact ({c0MaxX:F3}m == {c1MinX:F3}m)");
    }

    private static void TestAC3WeldedChainsAndSlopedRoof()
    {
        var grid = new WeatherGrid(new WeatherRect(-2f, -2f, 16f, 7f), 0.5f, 16384);
        grid.Geometry.Add(new WeatherRect(-1f, -1f, 14f, 0f));
        grid.Geometry.Add(new WeatherRect(-1.2f, 0f, 0.0f, 3.0f));
        AddSlopedBeam(grid, new Vec2(1.0f, 3.1f), new Vec2(5.6f, 2.05f), 0.24f);
        grid.Geometry.Add(new WeatherRect(9.0f, 2.0f, 13.0f, 2.34f));
        grid.Seal();
        var topo = SnowTopology.Build(grid);
        Assert(topo.Chains.Length >= 3, $"Expected >=3 welded chains (ground, sloped roof, flat roof), got {topo.Chains.Length}");
        int freeEaves = 0, wallEnds = 0, slopedNodes = 0;
        for (int c = 0; c < topo.Chains.Length; c++)
        {
            ref readonly SnowChain ch = ref topo.Chains[c];
            if (ch.LeftEnd == SnowEndKind.FreeEave) freeEaves++; else wallEnds++;
            if (ch.RightEnd == SnowEndKind.FreeEave) freeEaves++; else wallEnds++;
        }
        for (int i = 0; i < topo.Nodes.Length; i++)
            if (MathF.Abs(topo.Nodes[i].NormalX) > 0.15f) slopedNodes++;
        Assert(freeEaves >= 4 && wallEnds >= 1 && slopedNodes >= 50, $"Topology features incomplete: freeEaves={freeEaves}, wallEnds={wallEnds}, slopedNodes={slopedNodes}");
        Console.WriteLine($"  [AC3] Chains={topo.Chains.Length}, nodes={topo.Nodes.Length}, freeEaves={freeEaves}, wallEnds={wallEnds}, slopedNodes={slopedNodes}");
    }

    // =========================================================================
    // AC-4 & AC-5 TESTS
    // =========================================================================

    private static void TestAC4AtlasAndDynamicEnvelope()
    {
        SnowField field = BuildFlatField(-4f, 4f, 0.42f, 135f);
        // Pile snow up to 1.45m (above old 0.92m hard cap!)
        field.Deposit(new Vec2(0f, 0.5f), 0.65f, 1.05f);
        float maxH = 0f;
        for (int i = 0; i < field.Count; i++) maxH = MathF.Max(maxH, field.HBack[i]);
        Assert(maxH > 1.05f, $"Expected snow mound > 1.05m, got {maxH:F2}m");

        using var atlas = new SnowProfileAtlas(null);
        using var mesh = new SnowChainMesh(null);
        atlas.Bind(field.Topology);
        atlas.SyncFromField(field);
        mesh.Build(field.Topology, atlas, field);

        Assert(atlas.Height == atlas.Chunks.Length * 2, $"Expected paired 2-row atlas height={atlas.Chunks.Length * 2}, got {atlas.Height}");
        Assert(mesh.QuadCount > 0 && mesh.VertexCount == mesh.QuadCount * 4, $"Invalid chain mesh quads={mesh.QuadCount}");

        float maxMeshY = float.NegativeInfinity;
        for (int i = 0; i < mesh.VertexCount; i++)
            maxMeshY = MathF.Max(maxMeshY, -mesh.CpuVertices[i].Position.Y);
        Assert(maxMeshY >= maxH + 0.10f, $"Dynamic envelope clipped deep mound: meshTop={maxMeshY:F2}m vs snowMax={maxH:F2}m");
        Console.WriteLine($"  [AC4] Paired atlas {atlas.Width}x{atlas.Height}, quads={mesh.QuadCount}, snowMax={maxH:F2}m, meshTop={maxMeshY:F2}m (unclipped!)");
    }

    private static void TestAC5ThreeTierParticles()
    {
        SnowField field = BuildFlatField(-8f, 8f, 0.48f, 135f);
        for (int i = 0; i < field.Count; i++) field.Crust[i] = 0.78f;
        var particles = new SnowParticles();
        WeatherState cold = CalmCold();

        // Stage 2 invariant: EnableContactParticles == true
        Assert(SnowTuning.EnableContactParticles, "Stage 2 default must enable EnableContactParticles == true");

        // 1. Standing still / micro-settling -> ZERO particle spam
        field.StampFoot(new Vec2(-0.12f, 0.465f), new Vec2(0.12f, 0.465f), 0.13f, 800f, new Vec2(0f, 0f), 0.016f, false, 0);
        particles.ConsumeFieldDepressions(field, in cold);
        Assert(particles.Count == 0, $"Standing still must emit 0 particles, got {particles.Count}");

        // 2. Walking step -> gentle soft Mist puff, ZERO hard Clod peas
        field.StampFoot(new Vec2(-2.12f, 0.34f), new Vec2(-1.88f, 0.34f), 0.13f, 950f, new Vec2(0.85f, -0.4f), 0.016f, false, 0);
        particles.ConsumeFieldDepressions(field, in cold);
        int walkCount = particles.Count;
        int walkClods = 0;
        foreach (int id in particles.Active)
            if (particles.At(id).Kind == SnowParticles.Kind.Clod) walkClods++;
        Assert(walkCount >= 1 && walkCount <= 4, $"Expected gentle walk puff (1..4), got {walkCount}");
        Assert(walkClods == 0, $"Walking must emit 0 hard Clod peas, got {walkClods}");

        // 3. Heavy landing -> stronger billowing Mist + feathered Spray plume than walking
        particles.Clear();
        field.StampFoot(new Vec2(2.0f, 0.18f), new Vec2(2.28f, 0.18f), 0.13f, 2400f, new Vec2(1.4f, -3.6f), 0.016f, false, 1);
        particles.ConsumeFieldDepressions(field, in cold);
        int landCount = particles.Count;
        Assert(landCount > walkCount, $"Landing plume ({landCount}) must exceed gentle walk puff ({walkCount})");

        // 4. Gate off still suppresses all emission cleanly
        particles.Clear();
        SnowTuning.EnableContactParticles = false;
        try
        {
            field.StampFoot(new Vec2(4.0f, 0.18f), new Vec2(4.28f, 0.18f), 0.13f, 2400f, new Vec2(2.4f, -3.6f), 0.016f, false, 1);
            particles.ConsumeFieldDepressions(field, in cold);
            Assert(particles.Count == 0, $"Expected 0 particles when EnableContactParticles=false, got {particles.Count}");
        }
        finally { SnowTuning.EnableContactParticles = true; }

        Console.WriteLine($"  [AC5] Stage 2 soft powder OK: stand=0, walk={walkCount} (0 clods), land={landCount}, gateOff=0");
    }

    private static void TestStage2VehicleFrontMaskAndBearing()
    {
        foreach (float depth in new[] { 0.24f, 1.60f })
        {
            SnowField field = BuildFlatField(-4f, 10f, depth, 132f);
            float[] prevBearing = new float[field.Count];
            for (int i = 0; i < field.Count; i++)
                prevBearing[i] = SnowBearingProfile.RawBearingThickness(field.HBack[i], field.HTread[i], field.ActiveCompaction[i]);

            float maxRise = 0f;
            for (int t = 0; t < 30; t++)
            {
                float x = 1.5f + t * 0.08f;
                field.StampWheel(new Vec2(x, MathF.Max(0.10f, depth - 0.18f)), 0.26f, 0.34f, 9500f, 3.2f, 0.35f, 0.24f, 0.016f, tracked: false, predicted: false, out _, resolvedTyre: true);
                for (int i = 0; i < field.Count; i++)
                {
                    // Check bearing at nodes under the active wheel contact patch (excluding external bow wave / lateral berm deposits)
                    float bear = SnowBearingProfile.RawBearingThickness(field.HBack[i], field.HTread[i], field.ActiveCompaction[i]);
                    if (MathF.Abs(field.Topology.Nodes[i].X - x) <= 0.24f)
                    {
                        float rise = bear - prevBearing[i];
                        if (rise > maxRise) maxRise = rise;
                    }
                    prevBearing[i] = bear;
                }
            }
            Assert(maxRise <= 0.002f, $"Vehicle wheel bearing rose by {maxRise * 1000f:F2}mm (> 2.0mm) at H={depth:F2}m");

            int rutIdx = field.FindCover(new Vec2(2.5f, depth), 0.8f);
            Assert(rutIdx >= 0 && field.FrontMask[rutIdx] >= 0.99f && field.TreadDepth(rutIdx) < depth - 0.02f, "Wheel must leave both a depression and an opaque foreground");
            int outerIdx = field.FindCover(new Vec2(8.0f, depth), 0.8f);
            Assert(outerIdx >= 0 && field.FrontMask[outerIdx] >= 0.99f, $"Untouched snow outside rut must keep FrontMask=1.0, got {field.FrontMask[outerIdx]:F3}");

            // RefreshGateFrontMasks must not clobber vehicle FrontMask
            field.RefreshGateFrontMasks();
            Assert(field.FrontMask[rutIdx] >= 0.99f, $"Gate refresh erased tyre skirt at H={depth:F2}");
        }
        Console.WriteLine("  [STAGE2] Opaque tyre skirt & zero-rise bearing (H=0.24m, H=1.60m) OK");
    }

    // =========================================================================
    // AC-6 TESTS (Vehicles, Mi-8, Crates, Shovel)
    // =========================================================================

    private static void TestAC6Vehicles()
    {
        SnowField wheeled = BuildFlatField(-2f, 14f, 0.50f, 130f);
        SnowField tracked = BuildFlatField(-2f, 14f, 0.50f, 130f);
        WeatherState cold = CalmCold();
        for (int t = 0; t < 80; t++)
        {
            float x = 2.0f + t * 0.07f;
            wheeled.StampWheel(new Vec2(x, 0.22f), 0.26f, 0.34f, 6800f, 4.2f, 0.4f, 0.26f, 0.016f, tracked: false, predicted: false, out _);
            tracked.StampWheel(new Vec2(x, 0.18f), 1.65f, 0.58f, 165000f, 3.6f, 0.3f, 0.32f, 0.016f, tracked: true, predicted: false, out _);
            wheeled.StepGravity(in cold, 0.016f);
            tracked.StepGravity(in cold, 0.016f);
        }
        int iw = wheeled.FindCover(new Vec2(4.5f, 0.35f), 0.6f);
        int it = tracked.FindCover(new Vec2(4.5f, 0.35f), 0.6f);
        float maxW = 0f, maxT = 0f;
        for (int i = 0; i < wheeled.Count; i++) { maxW = MathF.Max(maxW, wheeled.HBack[i]); maxT = MathF.Max(maxT, tracked.HBack[i]); }
        Assert(wheeled.HTread[iw] < 0.36f && tracked.HTread[it] < 0.36f, $"Vehicles failed to carve ruts: w={wheeled.HTread[iw]:F2}, t={tracked.HTread[it]:F2}");
        Assert(maxW < 0.72f && maxT < 0.75f, $"Shark-fin bow wave detected: maxW={maxW:F2}m, maxT={maxT:F2}m");
        Console.WriteLine($"  [AC6] Wheeled rut={wheeled.HTread[iw] * 100f:F1}cm (max={maxW * 100f:F1}cm), Tracked rut={tracked.HTread[it] * 100f:F1}cm (max={maxT * 100f:F1}cm)");
    }

    private static void TestAC6ParkedMi8AndRotor()
    {
        SnowField field = BuildFlatField(0f, 13f, 0.42f, 138f);
        WeatherState cold = CalmCold();
        for (int t = 0; t < 240; t++)
        {
            field.StampWheel(new Vec2(5.60f, 0.16f), 0.16f, 0.28f, 36000f, 0.01f, 0f, 0.24f, 0.016f, false, false, out _);
            field.StampWheel(new Vec2(5.98f, 0.16f), 0.16f, 0.28f, 36000f, -0.01f, 0f, 0.24f, 0.016f, false, false, out _);
            field.StampWheel(new Vec2(8.60f, 0.18f), 0.14f, 0.22f, 18000f, 0.01f, 0f, 0.20f, 0.016f, false, false, out _);
            field.StepGravity(in cold, 0.016f);
        }
        float maxBack = 0f;
        for (int i = 0; i < field.Count; i++) maxBack = MathF.Max(maxBack, field.HBack[i]);
        Assert(maxBack < 0.62f, $"Parked Mi-8 created unrealistic spike: {maxBack * 100f:F1}cm");

        // Verify rotor wake scouring clears snow directly beneath rotor disc
        int midIdx = field.FindCover(new Vec2(6.5f, 0.35f), 0.6f);
        float beforeScour = field.HBack[midIdx];
        field.ExternalWind = p => new Vec2((p.X >= 6.5f ? 1f : -1f) * 24f, -6f);
        var wakes = new List<WeatherRect> { new WeatherRect(2.0f, -0.5f, 11.0f, 3.5f) };
        for (int t = 0; t < 120; t++)
            field.StepWeather(in cold, 0.05f, wakes);
        float afterScour = field.HBack[midIdx];
        Assert(afterScour < beforeScour - 0.04f, $"Rotor wake failed to scour snow: {beforeScour:F2}m -> {afterScour:F2}m");
        Console.WriteLine($"  [AC6] Parked Mi-8 maxBack={maxBack * 100f:F1}cm (0 spikes), rotor scour {beforeScour * 100f:F1}cm -> {afterScour * 100f:F1}cm");
    }

    private static void TestAC6DynamicBodies()
    {
        SnowField field = BuildFlatField(-4f, 12f, 0.46f, 134f);
        WeatherState cold = CalmCold();
        field.StampBody(new Vec2(2.0f, 0.20f), 0.36f, 0.62f, 0f, false);
        for (int f = 0; f < 30; f++)
        {
            field.StampBody(new Vec2(5.0f + f * 0.10f, 0.22f), 0.30f, 0.52f, 3.2f, false);
            field.StepGravity(in cold, 0.016f);
        }
        int dropIdx = field.FindCover(new Vec2(2.0f, 0.30f), 0.6f);
        int slideIdx = field.FindCover(new Vec2(6.5f, 0.30f), 0.6f);
        Assert(field.HTread[dropIdx] < 0.30f, $"Dropped crate failed to embed: {field.HTread[dropIdx]:F2}m");
        Assert(field.HTread[slideIdx] < 0.32f, $"Sliding crate failed to carve furrow: {field.HTread[slideIdx]:F2}m");
        Console.WriteLine($"  [AC6] Crate drop tread={field.HTread[dropIdx] * 100f:F1}cm, slide furrow={field.HTread[slideIdx] * 100f:F1}cm");
    }

    private static void TestAC6ShovelMassConservation()
    {
        SnowField field = BuildFlatField(-8f, 8f, 0.48f, 140f);
        double m0 = field.TotalMass;
        var dirtySet = new HashSet<int>();
        field.NodeChanged += (idx, _) => dirtySet.Add(idx);
        float[] preBack = (float[])field.HBack.Clone();
        float[] preTread = (float[])field.HTread.Clone();

        SnowPayload scoop = field.Excavate(new Vec2(-2.0f, 0.30f), 0.42f, 0.28f, 45.0, 0.48f);
        Assert(scoop.Mass > 4.0 && scoop.Volume > 0.02, $"Shovel excavated too little: mass={scoop.Mass:F2}kg");
        // Second shallow scoop in same trench triggers neighbor floor-leveling loop (cur <= 0.14m)
        SnowPayload scoop2 = field.Excavate(new Vec2(-1.78f, 0.20f), 0.36f, 0.44f, 45.0, 0.48f);
        scoop.Add(scoop2);
        for (int i = 0; i < field.Count; i++)
        {
            if (MathF.Abs(field.HBack[i] - preBack[i]) > 1e-5f || MathF.Abs(field.HTread[i] - preTread[i]) > 1e-5f)
                Assert(dirtySet.Contains(i), $"Excavate mutated node {i} (including neighbor leveling) without firing NodeChanged!");
        }
        double mMid = field.TotalMass + scoop.Mass;
        Assert(Math.Abs(mMid - m0) / m0 < 0.001, $"Excavate dry-mass leak: {m0:F2} -> {mMid:F2}");

        field.Spill(new Vec2(-1.6f, 0.9f), new Vec2(3.4f, 2.8f), ref scoop, 0.35f);
        WeatherState cold = CalmCold();
        for (int t = 0; t < 180; t++) field.StepGravity(in cold, 0.016f);
        double m1 = field.TotalMass + field.Flights.Mass + field.Flights.Exported;
        double errPct = Math.Abs(m1 - m0) / m0 * 100.0;
        Assert(errPct < 0.5, $"Shovel throw+landing mass drift: {errPct:F3}%");
        Console.WriteLine($"  [AC6] Shovel dig+level+throw+land mass0={m0:F2}kg -> mass1={m1:F2}kg (drift={errPct:F4}%, dirtyNodes={dirtySet.Count})");
    }

    // =========================================================================
    // AC-7 REPLICATION TEST
    // =========================================================================

    private static void TestAC7Replication()
    {
        SnowField server = BuildFlatField(-10f, 10f, 0.46f, 136f);
        SnowField client = BuildFlatField(-10f, 10f, 0.46f, 136f);
        using var pub = new SnowFieldReplication(server, publish: true);
        using var sub = new SnowFieldReplication(client, publish: false);

        // Client predicts step locally -> frame 0 depression!
        int center = client.FindCover(new Vec2(0f, 0.35f), 0.5f);
        client.StampFoot(new Vec2(-0.14f, 0.22f), new Vec2(0.14f, 0.22f), 0.12f, 920f, new Vec2(0.8f, -0.5f), 0.016f, predicted: true, eventKind: 6);
        Assert(client.HasActivePrediction && client.VisualTread(center) < 0.43f, $"Client prediction failed to depress immediately (tread={client.VisualTread(center):F3}m)");

        // Server stamps footprints + crust fracture + blood stain
        for (int f = 0; f < 6; f++)
            server.StampFoot(new Vec2(-0.14f, 0.22f), new Vec2(0.14f, 0.22f), 0.12f, 920f, new Vec2(0.8f, -0.5f), 0.016f, predicted: false, eventKind: 6);
        server.AddStain(new Vec2(2.0f, 0.40f), 0.35f, 0.75f);

        Assert(pub.ContactPending, "Server replication did not flag ContactPending before Refresh");
        pub.Refresh(contactsOnly: false);
        Assert(!pub.ContactPending && pub.Updated.Count > 0, "Server replication missed dirty contact blocks");

        int totalWireBytes = 0;
        for (int i = 0; i < pub.Updated.Count; i++)
        {
            int b = pub.Updated[i];
            var wire = pub.WireBlock(b);
            totalWireBytes += wire.Length;
            var outcome = sub.ReadBlock(wire, out int rxB, out _, forceReplace: false, emitRemoteVfx: true);
            Assert(outcome == SnowFieldReplication.Outcome.Applied && rxB == b, $"Block {b} apply failed: {outcome}");
        }

        // Verify exact match (<0.15mm wire quantization) + ActiveCompaction 6-byte parity + cleared prediction!
        float maxBackErr = 0f, maxTreadErr = 0f, maxCompErr = 0f;
        for (int i = 0; i < server.Count; i++)
        {
            maxBackErr = MathF.Max(maxBackErr, MathF.Abs(server.HBack[i] - client.HBack[i]));
            maxTreadErr = MathF.Max(maxTreadErr, MathF.Abs(server.HTread[i] - client.HTread[i]));
            maxCompErr = MathF.Max(maxCompErr, MathF.Abs(server.ActiveCompaction[i] - client.ActiveCompaction[i]));
        }
        Assert(maxBackErr < 0.0005f && maxTreadErr < 0.0005f, $"Replication error too high: back={maxBackErr * 1000f:F2}mm tread={maxTreadErr * 1000f:F2}mm");
        Assert(maxCompErr < 0.01f, $"ActiveCompaction 6-byte replication error too high: {maxCompErr:F3}");
        for (int f=0; f<60; f++) client.StepClientPredictionDecay(1f/60f);
        Assert(MathF.Abs(client.PredDeltaTread[center]) < 1e-5f, "Confirmed depression failed to converge to the authoritative surface");
        Assert(SnowFieldReplication.NodeBytes == 6, $"Expected 6-byte node wire format, got {SnowFieldReplication.NodeBytes}");
        Console.WriteLine($"  [AC7] 6B block sync {pub.Updated.Count} blocks ({totalWireBytes}B total), maxErr={maxTreadErr * 1000f:F3}mm, compErr={maxCompErr:F4}, prediction reconciled cleanly");
    }

    private static void TestAC10BearingColliderAndSeams()
    {
        // Build flat deck welded seamlessly to a sloped ramp + giant 1.60m snowdrift
        var grid = new WeatherGrid(new WeatherRect(-2f, -2f, 22f, 8f), 0.5f, 32768);
        grid.Geometry.Add(new WeatherRect(0f, -1f, 10f, 0f));
        AddSlopedBeam(grid, new Vec2(10.0f, 0.0f), new Vec2(16.0f, 1.8f), 0.40f);
        grid.Geometry.Add(new WeatherRect(16.0f, 0.8f, 20f, 1.8f));
        grid.Seal();

        var topo = SnowTopology.Build(grid);
        Assert(topo.Chains.Length == 1, $"Expected flat deck + sloped ramp + upper deck to weld into 1 seamless chain, got {topo.Chains.Length}");

        var field = new SnowField(topo, cfg);
        field.Initialize(0.24f, 138f);
        // Sculpt a 1.60m giant snowdrift centered at x = 5.0m with gentle <= 30deg slopes
        for (int i = 0; i < field.Count; i++)
        {
            ref readonly SnowTopologyNode nd = ref topo.Nodes[i];
            float dist = MathF.Abs(nd.X - 5.0f);
            if (dist < 3.6f)
            {
                float u = 1f - dist / 3.6f;
                float extra = 1.36f * u * u * (3f - 2f * u);
                float height = MathF.Min(2.5f, field.HBack[i] + extra);
                field.SeedColumn(i, height, height, field.Density[i]);
            }
        }

        // Extract H_bearing polyline across the giant 1.60m drift
        Span<Vec2> pts = stackalloc Vec2[256];
        Span<int> starts = stackalloc int[16];
        Span<int> counts = stackalloc int[16];
        Span<bool> oneWays = stackalloc bool[16];
        int totalPts = SnowBearingProfile.ExtractRuns(field, -1f, 19f, pts, starts, counts, oneWays, out int runCount);
        Assert(runCount >= 1 && totalPts >= 10, $"Expected passable H_bearing runs, got runs={runCount} pts={totalPts}");

        float peakBearingY = float.NegativeInfinity;
        float maxSnowSlope = 0f;
        for (int r = 0; r < runCount; r++)
        {
            int s = starts[r], c = counts[r];
            Assert(c >= 3, $"ChainShape run {r} has < 3 vertices ({c})");
            for (int i = 0; i < c; i++)
            {
                Vec2 p = pts[s + i];
                if (p.X >= 4.2f && p.X <= 5.8f && p.Y > peakBearingY) peakBearingY = p.Y;
                if (i > 0)
                {
                    Vec2 prev = pts[s + i - 1];
                    float dx = p.X - prev.X;
                    Assert(dx > 0.03f, $"Non-monotonic bearing X: {prev.X} -> {p.X}");
                    if (p.X < 9.5f)
                        maxSnowSlope = MathF.Max(maxSnowSlope, MathF.Abs(p.Y - prev.Y) / dx);
                }
            }
        }
        // On a virgin 1.60m drift, H_bearing must sit at ~1.24..1.42m (mid-shin wading depth ~18..36cm, >1.2m above steel)
        // and compacted trails must support significantly higher than virgin powder!
        Assert(peakBearingY >= 1.24f && peakBearingY <= 1.42f, $"Giant 1.60m drift H_bearing peak out of range: {peakBearingY:F3}m");
        Assert(SnowBearingProfile.SoftSink(1.60f, 0.90f) < SnowBearingProfile.SoftSink(1.60f, 0.0f) * 0.72f, "Compacted trail did not firm up bearing support!");
        Assert(maxSnowSlope <= 0.63f, $"Bearing slope exceeded passable 32deg bound: |dy/dx|={maxSnowSlope:F3}");

        // Verify SnowChainMesh vertical seam continuity at the deck -> slope joint (x = 10.0m)
        using var atlas = new SnowProfileAtlas(null);
        using var mesh = new SnowChainMesh(null);
        atlas.Bind(topo);
        atlas.SyncFromField(field);
        mesh.Build(topo, atlas, field);
        for (int q = 0; q + 1 < mesh.QuadCount; q++)
        {
            var rBot = mesh.CpuVertices[q * 4 + 2];
            var rTop = mesh.CpuVertices[q * 4 + 3];
            var nBot = mesh.CpuVertices[(q + 1) * 4 + 0];
            var nTop = mesh.CpuVertices[(q + 1) * 4 + 1];
            Assert(MathF.Abs(rBot.Position.X - rTop.Position.X) < 1e-3f || q == mesh.QuadCount - 1, "Interior seam not strictly vertical!");
            Assert(MathF.Abs(rBot.Position.X - nBot.Position.X) < 1e-3f, "Adjacent quads split horizontally at interior seam!");
            Assert(MathF.Abs(rBot.EaveParams.Z - nBot.EaveParams.Z) < 1e-4f, "smoothSlope mismatch across interior seam!");
        }
        Console.WriteLine($"  [AC10] 1.60m drift H_bearing peak={peakBearingY:F3}m (softSink={(1.60f - peakBearingY) * 100f:F1}cm), maxSlope={maxSnowSlope:F3} (<=0.62), 1 welded chain, 0 seam cracks");
    }

    // =========================================================================
    // AC-8 PERFORMANCE & SOAK
    // =========================================================================

    private static void TestAC8MultiScalePerformance()
    {
        WeatherState storm = HeavyBlizzard();
        var sb = new StringBuilder();
        foreach (float span in new[] { 600f, 2000f, 5000f })
        {
            var grid = new WeatherGrid(new WeatherRect(-2f, -2f, span + 2f, 6f), 0.5f, (int)(span * 36) + 16384);
            grid.Geometry.Add(new WeatherRect(0f, -1f, span, 0f));
            grid.Seal();
            var topo = SnowTopology.Build(grid);
            var field = new SnowField(topo, cfg);
            field.Initialize(0.42f, 136f);

            // Warm up
            field.StampFoot(new Vec2(span * 0.5f - 0.13f, 0.22f), new Vec2(span * 0.5f + 0.13f, 0.22f), 0.12f, 880f, new Vec2(1.2f, -0.4f), 0.016f, false);
            field.StepWeather(in storm, 0.016f);
            field.StepGravity(in storm, 0.016f);

            var sw = Stopwatch.StartNew();
            const int ticks = 60;
            for (int t = 0; t < ticks; t++)
            {
                float x = span * 0.5f + (t % 20) * 0.25f;
                field.StampFoot(new Vec2(x - 0.13f, 0.22f), new Vec2(x + 0.13f, 0.22f), 0.12f, 880f, new Vec2(1.2f, -0.4f), 0.016f, false);
                field.StepWeather(in storm, 0.016f);
                field.StepGravity(in storm, 0.016f);
            }
            sw.Stop();
            double avgMs = sw.Elapsed.TotalMilliseconds / ticks;
            Assert(avgMs < 2.5, $"{span:F0}m tick too slow: {avgMs:F3}ms");
            sb.Append($"{span:F0}m({field.Count}n)={avgMs:F3}ms ");
        }
        Console.WriteLine($"  [AC8] {sb}");
    }

    private static void TestAC8LongSoak()
    {
        SnowField field = BuildFlatField(-40f, 40f, 0.42f, 136f);
        WeatherState cold = CalmCold();
        for (int i = 0; i < 60; i++) { field.StepWeather(in cold, 0.016f); field.StepGravity(in cold, 0.016f); }

        long start = Stopwatch.GetTimestamp();
        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int t = 0; t < 2400; t++)
        {
            if (t % 20 == 0)
            {
                float x = -15f + (t / 20 % 60) * 0.5f;
                field.StampFoot(new Vec2(x - 0.13f, 0.22f), new Vec2(x + 0.13f, 0.22f), 0.12f, 820f, new Vec2(0.8f, -0.3f), 0.016f, false);
            }
            field.StepWeather(in cold, 0.016f);
            field.StepGravity(in cold, 0.016f);
            field.ClearDepressions();
        }
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - alloc0;
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
        Assert(allocBytes == 0, $"2400-tick soak allocated too much GC memory: {allocBytes} B");
        Console.WriteLine($"  [AC8] 2400-tick soak: {elapsed.TotalMilliseconds:F1}ms total ({elapsed.TotalMilliseconds / 2400.0:F4}ms/tick), GC alloc={allocBytes}B");
    }

    // =========================================================================
    // AC-9 SHADERS & HARMONY TARGETS
    // =========================================================================

    private static void TestAC9MgfxExactSchema(string modRoot)
    {
        foreach (var (file, prof) in new[] { ("snow_dx11.mgfxo", (byte)1), ("snow_opengl.mgfxo", (byte)0),
            ("vehicle_surface_dx11.mgfxo", (byte)1), ("vehicle_surface_opengl.mgfxo", (byte)0) })
        {
            bool vehicle = file.StartsWith("vehicle_surface",StringComparison.Ordinal);
            string p = Path.Combine(modRoot, vehicle ? "Content/Vehicles/Shaders" : "Shaders", file);
            Assert(File.Exists(p), $"Missing shader binary {p}");
            byte[] d = File.ReadAllBytes(p);
            using var ms = new MemoryStream(d);
            using var br = new BinaryReader(ms);
            Assert(br.ReadByte() == 'M' && br.ReadByte() == 'G' && br.ReadByte() == 'F' && br.ReadByte() == 'X', $"Bad magic in {file}");
            Assert(br.ReadByte() == 8, $"Must be MGFX v8 in {file}");
            Assert(br.ReadByte() == prof, $"Wrong profile in {file}");
            _ = br.ReadInt32(); // EffectKey

            int cbCnt = br.ReadByte();
            for (int c = 0; c < cbCnt; c++)
            {
                _ = br.ReadString(); _ = br.ReadInt16();
                int pcnt = br.ReadByte();
                for (int i = 0; i < pcnt; i++) { _ = br.ReadByte(); _ = br.ReadUInt16(); }
            }
            int shCnt = br.ReadByte();
            for (int s = 0; s < shCnt; s++)
            {
                _ = br.ReadBoolean();
                int slen = br.ReadInt32();
                br.BaseStream.Position += slen;
                int scnt = br.ReadByte();
                for (int k = 0; k < scnt; k++)
                {
                    _ = br.ReadByte(); _ = br.ReadByte(); _ = br.ReadByte();
                    if (br.ReadBoolean()) br.BaseStream.Position += 20;
                    _ = br.ReadString(); _ = br.ReadByte();
                }
                int shCbs = br.ReadByte(); br.BaseStream.Position += shCbs;
                int acnt = br.ReadByte();
                for (int a = 0; a < acnt; a++) { _ = br.ReadString(); _ = br.ReadByte(); _ = br.ReadByte(); _ = br.ReadInt16(); }
            }
            void ReadParams(Dictionary<string, (int rows, int cols)> outMap)
            {
                int cnt = br.ReadByte();
                for (int i = 0; i < cnt; i++)
                {
                    _ = br.ReadByte();
                    byte typ = br.ReadByte();
                    string name = br.ReadString();
                    _ = br.ReadString();
                    Assert(br.ReadByte() == 0, "Unexpected parameter annotation");
                    int rows = br.ReadByte(), cols = br.ReadByte();
                    int eStart = (int)br.BaseStream.Position;
                    ReadParams(null);
                    int mStart = (int)br.BaseStream.Position;
                    ReadParams(null);
                    bool emptyChildren = (mStart - eStart == 1) && ((int)br.BaseStream.Position - mStart == 1);
                    if (emptyChildren && (typ == 1 || typ == 2 || typ == 3))
                        br.BaseStream.Position += rows * cols * 4;
                    outMap?.TryAdd(name, (rows, cols));
                }
            }
            var paramDims = new Dictionary<string, (int rows, int cols)>();
            ReadParams(paramDims);
            foreach (string req in vehicle ? new[]{"BeltPoses","WheelSnowField","WheelSnowBins","WheelPivot","WheelRadius"} : new[] { "MatrixTransform", "Sun", "Sky", "CameraWorld", "PixelMetres", "MaterialPass", "PassLayer", "FrontSkirtParams", "AtlasInfo", "LightMapParams", "SnowProfile", "CoverAlbedo", "LightMapTex" })
                Assert(paramDims.ContainsKey(req), $"{file} missing required parameter '{req}'");
            if (!vehicle) Assert(paramDims["CameraWorld"] == (1, 3), $"CameraWorld mismatch in {file}");

            int tcnt = br.ReadByte();
            var techNames = new HashSet<string>();
            for (int t = 0; t < tcnt; t++)
            {
                techNames.Add(br.ReadString());
                Assert(br.ReadByte() == 0, "Unexpected tech annotation");
                int pcnt = br.ReadByte();
                for (int k = 0; k < pcnt; k++)
                {
                    _ = br.ReadString(); Assert(br.ReadByte() == 0, "Unexpected pass annotation");
                    _ = br.ReadByte(); _ = br.ReadByte();
                    if (br.ReadBoolean()) br.BaseStream.Position += 15;
                    if (br.ReadBoolean()) br.BaseStream.Position += 24;
                    if (br.ReadBoolean()) br.BaseStream.Position += 12;
                }
            }
            foreach (string reqT in vehicle ? new[]{"Surface","Depth"} : new[] { "Powder", "AirPowder", "AirClods", "ChainCover" })
                Assert(techNames.Contains(reqT), $"{file} missing technique '{reqT}'");
            Assert(br.BaseStream.Position == d.Length, $"{file}: byte parse drift {br.BaseStream.Position} != {d.Length}");
        }
        Console.WriteLine("  [AC9] Byte-exact MonoGame 3.7 MGFX v8 parse to EOF passed for DX11 & OpenGL (Powder, AirPowder, AirClods, ChainCover + 12 params)");
    }

    private static void TestAC9HarmonyTargets()
    {
        string baroDll = @"C:\Steam\steamapps\common\Barotrauma\Barotrauma.dll";
        Assert(File.Exists(baroDll), "Barotrauma.dll not found");
        var targets = new (string TypeName, string MethodName)[]
        {
            ("GameScreen", "DrawMap"),
            ("LightManager", "RenderLightMap"),
            ("Submarine", "DrawBack"),
            ("Submarine", "DrawFront"),
            ("HumanoidAnimController", "UpdateStanding")
        };
        var found = new HashSet<string>();
        using var fs = File.OpenRead(baroDll);
        using var pe = new PEReader(fs);
        MetadataReader mr = pe.GetMetadataReader();
        foreach (TypeDefinitionHandle th in mr.TypeDefinitions)
        {
            TypeDefinition td = mr.GetTypeDefinition(th);
            string tName = mr.GetString(td.Name);
            foreach (var (wantT, wantM) in targets)
            {
                if (tName != wantT) continue;
                foreach (MethodDefinitionHandle mh in td.GetMethods())
                    if (mr.GetString(mr.GetMethodDefinition(mh).Name) == wantM) found.Add($"{wantT}.{wantM}");
            }
        }
        foreach (var (wantT, wantM) in targets)
            Assert(found.Contains($"{wantT}.{wantM}"), $"Barotrauma.dll missing Harmony target {wantT}.{wantM}");
        Console.WriteLine($"  [AC9] Verified {found.Count}/{targets.Length} Barotrauma 1.15.33.2 Harmony targets via PE metadata");
    }

    // =========================================================================
    // GEN-2 ACCEPTANCE TESTS: SYMMETRIC SHOVEL / C1 MOUND / AERODYNAMICS / SNOWRUNNER
    // =========================================================================

    private static void TestAC1NoSawtoothAndRoundedMound()
    {
        SnowField field = BuildFlatField(0f, 10f, 0.46f, 132f);
        int cIdx = field.FindGround(new Vec2(3.0f, 0.1f), 0.2f, 1.0f);
        float exactX = field.Topology.Nodes[cIdx].X;
        // Excavate with tight maxMass (12 kg) across 0.72m blade — old greedy loop left uncut right-hand sawtooth!
        SnowPayload scoop = field.Excavate(new Vec2(exactX, 0.30f), 0.72f, 0.32f, 12.0, 0.46f);
        Assert(scoop.Mass > 11.0 && scoop.Mass <= 12.5, $"Unexpected capped scoop mass {scoop.Mass:F2}kg");

        float maxAsym = 0f;
        for (int off = 1; off <= 7; off++)
        {
            float hl = field.HBack[cIdx - off];
            float hr = field.HBack[cIdx + off];
            maxAsym = MathF.Max(maxAsym, MathF.Abs(hl - hr));
        }
        Assert(maxAsym < 0.005f, $"Sawtooth asymmetry detected in capped shovel cut: {maxAsym * 100f:F2}cm");

        // Deposit 4 fresh scoops onto x=6.0 and let C1 apex-curvature slumping round the peak (zero witch-hat cone!)
        for (int s = 0; s < 4; s++)
        {
            var p = new SnowPayload { Mass = 28.0, Volume = 28.0 / 128.0 };
            field.DepositPayload(new Vec2(6.0f, 0.5f), 0.65f, ref p);
            for (int t = 0; t < 35; t++) field.StepReposeSlumping();
        }
        int peakIdx = field.FindGround(new Vec2(6.0f, 0.1f), 0.2f, 1.0f);
        for (int k = peakIdx - 6; k <= peakIdx + 6; k++)
            if (field.HBack[k] > field.HBack[peakIdx]) peakIdx = k;
        float apexLap = field.HBack[peakIdx] - 0.5f * (field.HBack[peakIdx - 1] + field.HBack[peakIdx + 1]);
        // A sharp C0 repose cone on dx=4cm has apexLap ~ 2.32cm; C1 curvature rounding cuts it by >50% (<1.4cm)
        Assert(apexLap < 0.014f, $"Shoveled snow mound formed sharp C0 cone (apex Laplacian={apexLap * 100f:F2}cm)");
        Console.WriteLine($"  [AC1-Gen2] Shovel trench symmetry maxAsym={maxAsym * 100f:F2}cm, mound apex Laplacian={apexLap * 100f:F3}cm (rounded!)");
    }

    private static void TestAC2WindwardScourAndLeewardDrift()
    {
        var grid = new WeatherGrid(new WeatherRect(-2f, -2f, 18f, 6f), 0.5f, 32768);
        grid.Geometry.Add(new WeatherRect(0f, -1f, 16f, 0f));
        grid.Geometry.Add(new WeatherRect(-0.8f, 0f, 0.01f, 2.4f));   // Left wall -> leeward when windX > 0
        grid.Geometry.Add(new WeatherRect(15.99f, 0f, 16.8f, 2.4f)); // Right wall -> windward when windX > 0
        grid.Seal();
        var topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, cfg);
        field.SeedEquilibrium(0.36f, windX: 12f, nominalDensity: 145f);

        int leeIdx = field.FindGround(new Vec2(0.35f, 0.1f), 0.25f, 1.0f);
        int windBaseIdx = field.FindGround(new Vec2(15.80f, 0.1f), 0.25f, 1.0f);
        int windEchoIdx = field.FindGround(new Vec2(14.35f, 0.1f), 0.25f, 1.0f);
        float leeH = field.HBack[leeIdx];
        float windBaseH = field.HBack[windBaseIdx];
        float windEchoH = field.HBack[windEchoIdx];

        Assert(leeH > cfg.DoorDepth, $"Leeward Tabler wall drift too low: {leeH:F2}m <= blockedDoorDepth {cfg.DoorDepth:F2}m");
        Assert(windEchoH > windBaseH + 0.04f, $"Windward horseshoe-vortex scour missing: base={windBaseH:F2}m vs echo-dune={windEchoH:F2}m");
        Console.WriteLine($"  [AC2-Gen2] Leeward Tabler drift={leeH:F2}m (> {cfg.DoorDepth:F2}m), Windward scour moat={windBaseH:F2}m < echo-dune={windEchoH:F2}m");
    }

    private static void TestAC6SnowRunnerTerramechanics()
    {
        SnowField field = BuildFlatField(0f, 16f, 0.46f, 128f);
        WeatherState cold = CalmCold();
        // Roll a heavy 6x6 wheel forward (+X) through fresh deep snow -> builds genuine forward bow wave + compacted rut!
        for (int step = 0; step < 32; step++)
        {
            float x = 3.0f + step * 0.14f;
            field.StampWheel(new Vec2(x, 0.28f), 0.24f, 0.44f, 16500f, velX: 2.6f, slipSpeed: 0.45f, sinkageHint: 0.26f, dt: 0.05f,
                tracked: false, predicted: false, out _, plowWork: 120f, shearWork: 60f);
            field.StepReposeSlumping();
        }
        float endX = 3.0f + 31 * 0.14f;
        int bowCenter = field.FindGround(new Vec2(endX + 0.45f, 0.1f), 0.25f, 1.0f);
        float maxBow = 0f;
        for (int k = bowCenter - 8; k <= bowCenter + 12 && k < field.Count; k++)
            if (k >= 0) maxBow = MathF.Max(maxBow, field.HBack[k]);
        Assert(maxBow > 0.495f, $"Forward SnowRunner bow wave failed to build ahead of tire (maxBow={maxBow:F3}m <= 0.46m)");

        // Check rut-aware SampleVehicleSurface for a trailing axle behind the front axle!
        Assert(field.SampleVehicleSurface(new Vec2(5.2f, 0.30f), 0.6f, out SnowVehicleSurface surf, travelDir: 1f), "SampleVehicleSurface failed in rut");
        Assert(surf.Top - surf.Bottom < 0.42f, $"Trailing axle SampleVehicleSurface not rut-aware (top={surf.Top - surf.Bottom:F2}m)");
        Assert(surf.Density > 180f, $"Trailing axle did not feel work-hardened rut density ({surf.Density:F1} kg/m^3)");

        // Check Janosi-Hanamoto zero-slip ramp (no static floor at 0.12m) & Rankine bulldozing force
        float jZero = SnowMaterial.JanosiShearFactor(0f, 0f, 0.2f);
        float jPeak = SnowMaterial.JanosiShearFactor(0.14f, 0.20f, 0.2f);
        float rb = SnowMaterial.BulldozingResistance(0.45f, 0.18f, 145f, SnowMaterial.Cohesion(145f));
        Assert(jPeak > jZero + 0.25f, $"Janosi-Hanamoto zero-slip ramp broken: j0={jZero:F2}, jPeak={jPeak:F2}");
        Assert(rb > 45f, $"Rankine bulldozing resistance too weak: {rb:F1}N");
        Console.WriteLine($"  [AC6-Gen2] BowWave={maxBow:F2}m (+{(maxBow - 0.46f) * 100f:F1}cm), RutTop={surf.Top - surf.Bottom:F2}m @ {surf.Density:F0}kg/m3, Janosi {jZero:F2}->{jPeak:F2}, Rankine={rb:F0}N");
    }

    // =========================================================================
    // DIAGNOSTICS & LIVE REGRESSIONS
    // =========================================================================

    private static void TestDiag1VosrReplay(string modRoot)
    {
        string tmp = Path.Combine(Environment.GetEnvironmentVariable("VOSTOK_VERIFY_OUTPUT") ?? Path.Combine(modRoot, "captures", "SnowVerify"), "self_test_v6.vosr");
        Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
        VosrReplayer.WriteSyntheticVosrV6(tmp, cfg, step =>
        {
            var ops = new List<VosrReplayer.Op>(2);
            if (step >= 5 && step <= 25)
            {
                float x = -2.0f + (step - 5) * 0.12f;
                ops.Add(new VosrReplayer.Op(1, x - 0.13f, 0.24f, x + 0.13f, 0.24f, 0.115f, 840f, 1.1f, -0.35f, 0));
            }
            if (step >= 10 && step <= 35)
                ops.Add(new VosrReplayer.Op(2, 3.2f, 0.16f, 0.16f, 0.28f, 32000f, 0.01f, 0f, 0.26f, 0));
            return ops;
        }, steps: 40);

        var exact = VosrReplayer.ReplayAndVerify(tmp, cfg);
        Assert(exact.StepsReplayed == 40 && exact.OpsReplayed > 30, $"Replay incomplete: steps={exact.StepsReplayed}, ops={exact.OpsReplayed}");
        Assert(exact.FirstDivergenceStep == -1, $"Expected bit-exact replay, diverged at step {exact.FirstDivergenceStep}");

        var injected = VosrReplayer.ReplayAndVerify(tmp, cfg, injectBugAtStep: 17);
        Assert(injected.FirstDivergenceStep == 17, $"Divergence localizer missed fault step 17 (got {injected.FirstDivergenceStep})");
        Assert(injected.FirstDivergenceNode >= 0 && injected.MaxDepthDeltaMm > 0.05f, $"Divergence localizer failed to localize node");
        Console.WriteLine($"  [DIAG1] VOSR v6 exact replay=40/40 steps ({exact.OpsReplayed} ops, 0 diff); fault-injection pinned step=17 node={injected.FirstDivergenceNode} @x={injected.FirstDivergenceWorldX:F2}m (delta={injected.MaxDepthDeltaMm:F2}mm)");
    }

    private static void TestDiag2LoopbackHost()
    {
        Vostok.Diagnostics.RenderDocBridge.EnsureProbed();
        bool started = Vostok.Diagnostics.InEngineDiagHost.Start(out string startMsg);
        Assert(started, $"InEngineDiagHost failed to start: {startMsg}");
        try
        {
            string sessionPath = Vostok.Diagnostics.InEngineDiagHost.SessionFilePath;
            Assert(File.Exists(sessionPath), "diag_session.json not created");
            using var sdoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(sessionPath));
            int port = sdoc.RootElement.GetProperty("port").GetInt32();
            string token = sdoc.RootElement.GetProperty("token").GetString()!;
            Assert(port > 0 && token.Length == 64, "Invalid session file");

            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var unauth = http.GetAsync($"http://127.0.0.1:{port}/status").GetAwaiter().GetResult();
            Assert((int)unauth.StatusCode == 401, $"Expected 401 without Bearer token, got {(int)unauth.StatusCode}");

            var reqTask = System.Threading.Tasks.Task.Run(() =>
            {
                using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, $"http://127.0.0.1:{port}/reload/dll");
                req.Headers.Add("Authorization", "Bearer " + token);
                req.Content = new System.Net.Http.StringContent("{}", Encoding.UTF8, "application/json");
                return http.SendAsync(req).GetAwaiter().GetResult();
            });
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!reqTask.IsCompleted && DateTime.UtcNow < deadline)
            {
                Vostok.Diagnostics.InEngineDiagHost.PumpMainThread();
                System.Threading.Thread.Sleep(5);
            }
            Assert(reqTask.IsCompleted && (int)reqTask.Result.StatusCode == 400, "Expected 400 safe refusal for /reload/dll");
            Console.WriteLine($"  [DIAG2] Loopback 127.0.0.1:{port} auth + RenderDoc probe (available={Vostok.Diagnostics.RenderDocBridge.Available}) OK");
        }
        finally
        {
            Vostok.Diagnostics.InEngineDiagHost.Stop();
            Assert(!File.Exists(Vostok.Diagnostics.InEngineDiagHost.SessionFilePath), "diag_session.json not cleaned up");
        }
    }

    private static void TestLive1LongSoakAndSeamWeld()
    {
        var grid = new WeatherGrid(new WeatherRect(-12f, -3f, 8f, 6f), 0.5f, 32768);
        grid.Geometry.Add(new WeatherRect(-8.0f, -1.0f, 0.0f, 0.0f));     // main deck
        grid.Geometry.Add(new WeatherRect(0.0f, -1.0f, 1.92f, -0.02f));   // hatch (-2cm offset)
        grid.Geometry.Add(new WeatherRect(1.92f, -1.0f, 2.30f, 0.0f));    // 38cm beam
        grid.Seal();
        var topo = SnowTopology.Build(grid);
        Assert(topo.Chains.Length == 1, $"Expected 1 welded continuous chain across 2cm hatch seam, got {topo.Chains.Length}");

        var field = new SnowField(topo, cfg);
        field.Initialize(0.36f, 136f);
        WeatherState storm = HeavyBlizzard();
        for (int t = 0; t < 1800; t++)
        {
            field.StepWeather(in storm, 2.0f);
            field.StepGravity(in storm, 0.05f);
        }

        float deckMax = 0f;
        int desync = 0;
        for (int i = 0; i < field.Count; i++)
        {
            if (field.HTread[i] > field.HBack[i] + 1e-4f) desync++;
            deckMax = MathF.Max(deckMax, field.HBack[i]);
        }
        Assert(desync == 0, $"Strata desync on {desync} nodes");
        Assert(deckMax <= 1.05f, $"Open deck snow piled unrealistically: {deckMax:F2}m");
        Console.WriteLine($"  [LIVE1] 1h blizzard soak OK: weldedChains=1, deckMax={deckMax * 100f:F1}cm, strataDesync=0");
    }

    private static void TestLive2ZoomedOutParticleMeshClamp()
    {
        SnowField field = BuildFlatField(-8f, 8f, 0.44f, 136f);
        var load = new SnowPayload { Mass = 0.25, Volume = 0.0018 };
        field.Flights.LaunchClod(new Vec2(0f, 1.0f), new Vec2(1.2f, 2.0f), 2f, 1.4f, ref load, 0.2f);
        var particles = new SnowParticles();
        WeatherState cold = CalmCold();
        field.StampFoot(new Vec2(-0.13f, 0.20f), new Vec2(0.13f, 0.20f), 0.12f, 920f, new Vec2(2.4f, -1.6f), 0.016f, false, 1);
        particles.ConsumeFieldDepressions(field, in cold);

        var pVerts = new SnowVertex[256];
        var cVerts = new SnowVertex[256];
        var view = new WeatherRect(-80f, -20f, 80f, 40f);
        SnowSurfaceRenderer.BuildContactParticles(field.Flights, particles, in view, pixelSize: 0.45f,
            ref pVerts, out int pCount, ref cVerts, out int cCount);
        Assert(pCount > 0 || cCount > 0, "Expected particle quads at extreme zoom-out without ArgumentException");
        Console.WriteLine($"  [LIVE2] Extreme zoom-out (pixelSize=0.45m) particle mesh OK: powder={pCount}, clod={cCount}");
    }

    // =========================================================================
    // PRODUCTION HARDWARE D3D11 VISUAL SCENES (REAL ChainCover + Atlas + Mesh!)
    // =========================================================================

    private static void RenderAllScenes(string modRoot, string outDir)
    {
        string shaderPath = Path.Combine(modRoot, "Shaders", "snow_dx11.mgfxo");
        string albedoPath = Path.Combine(modRoot, "Content", "Weather", "SnowSurfaceTex.png");
        using var r = new Dx11VostokRenderer(shaderPath, albedoPath);
        Console.WriteLine($"  [DX11] Adapter: {r.AdapterName} | Shader: real ChainCover + AirPowder + AirClods (snow_dx11.mgfxo)");

        RenderScene1WalkCycle(r, Path.Combine(outDir, "vostok_01_walk_cycle.png"));
        RenderScene2RunJump(r, Path.Combine(outDir, "vostok_02_run_jump.png"));
        RenderScene3Vehicles(r, Path.Combine(outDir, "vostok_03_vehicles.png"));
        RenderScene4StructuresAndBodies(r, Path.Combine(outDir, "vostok_04_structures_bodies.png"));
        RenderScene5Lighting(r, Path.Combine(outDir, "vostok_05_lighting.png"));
        RenderScene6ParkedMi8Helipad(r, Path.Combine(outDir, "vostok_06_parked_mi8_helipad.png"));
        RenderScene7ShovelAndAvalanche(r, Path.Combine(outDir, "vostok_07_shovel_and_avalanche.png"));
    }

    private static void DrawSnowPass(Dx11VostokRenderer r, SnowField field, SnowProfileAtlas atlas, SnowChainMesh mesh,
        float left, float right, float bottom, float top, int vpW, Matrix m,
        Vector2 sunDir, float directSun, float lightLevel, Vector3 skyTint, float passLayer,
        ShaderResourceView lightMapSrv = null, float timeSeconds = 0f, bool debugPass1Highlight = false)
    {
        atlas.Bind(field.Topology);
        if (passLayer <= 0.5f) atlas.SyncFromField(field);
        mesh.Build(field.Topology, atlas, field);
        float pixelMetres = (right - left) / MathF.Max(1f, vpW);
        Vector2 camWorld = new((left + right) * 0.5f, (bottom + top) * 0.5f);
        r.DrawChainCoverPass(atlas, mesh, m, sunDir, directSun, lightLevel, skyTint, camWorld, pixelMetres, passLayer, lightMapSrv, timeSeconds, debugPass1Highlight);
    }

    private static void DrawRealContactVfx(Dx11VostokRenderer r, SnowField field, SnowParticles particles,
        float left, float right, float bottom, float top, int vpW, Matrix m,
        Vector2 sunDir, float directSun, float lightLevel, Vector3 skyTint)
    {
        var pVerts = new SnowVertex[SnowSurfaceRenderer.PowderCapacity];
        var cVerts = new SnowVertex[SnowSurfaceRenderer.ClodCapacity];
        float pixelMetres = (right - left) / MathF.Max(1f, vpW);
        var view = new WeatherRect(left - 0.5f, bottom - 0.5f, right + 0.5f, top + 0.5f);
        SnowSurfaceRenderer.BuildContactParticles(field.Flights, particles, in view, pixelMetres,
            ref pVerts, out int pCount, ref cVerts, out int cCount);
        Vector2 camWorld = new((left + right) * 0.5f, (bottom + top) * 0.5f);
        r.DrawAirVfx(pVerts, pCount, cVerts, cCount, m, sunDir, directSun, lightLevel, skyTint, camWorld, pixelMetres);
    }

    private static void DrawTileFloorAndWall(Dx11VostokRenderer r, float left, float right, float bottom, float wallRightX, bool hasWall)
    {
        Color4 darkSteel = new(0.105f, 0.130f, 0.165f, 1f);
        Color4 gridLine = new(0.155f, 0.185f, 0.225f, 1f);
        r.AddQuad(left, bottom, right, 0f, darkSteel);
        for (float x = MathF.Floor(left * 2f) * 0.5f; x <= right; x += 0.5f)
            r.AddQuad(x - 0.01f, bottom, x + 0.01f, 0f, gridLine);
        for (float y = -0.5f; y >= bottom; y -= 0.5f)
            r.AddQuad(left, y - 0.01f, right, y + 0.01f, gridLine);
        r.AddQuad(left, -0.025f, right, 0.005f, new Color4(0.22f, 0.25f, 0.30f, 1f));

        if (hasWall)
        {
            r.AddQuad(left, 0f, wallRightX, 4.0f, new Color4(0.13f, 0.16f, 0.20f, 1f));
            for (float y = 0.5f; y < 4.0f; y += 0.5f)
                r.AddQuad(left, y - 0.012f, wallRightX, y + 0.012f, gridLine);
            r.AddQuad(wallRightX - 0.03f, 0f, wallRightX, 4.0f, new Color4(0.24f, 0.28f, 0.33f, 1f));
        }
    }

    private static void DrawArcticSky(Dx11VostokRenderer r, float left, float right, float bottom, float top, Color4 botCol, Color4 topCol) =>
        r.AddQuadGrad(left, bottom, right, top, botCol, botCol, topCol, topCol);

    private static void DrawCharacter(Dx11VostokRenderer r, float hipX, float hipY, Vector2 backFoot, Vector2 frontFoot, float lean = 0.08f)
    {
        Color4 parka = new(0.36f, 0.39f, 0.28f, 1f);
        Color4 packCol = new(0.28f, 0.22f, 0.16f, 1f);
        Color4 pants = new(0.26f, 0.30f, 0.34f, 1f);
        Color4 pantsBack = new(0.20f, 0.23f, 0.27f, 1f);
        Color4 boot = new(0.14f, 0.15f, 0.17f, 1f);
        Color4 skin = new(0.82f, 0.67f, 0.55f, 1f);

        Vector2 hip = new(hipX, hipY);
        Vector2 backKnee = SolveKnee(hip, backFoot, 0.43f, 0.43f);
        Vector2 frontKnee = SolveKnee(hip, frontFoot, 0.43f, 0.43f);

        r.AddSegment(hip, backKnee, 0.068f, pantsBack);
        r.AddSegment(backKnee, backFoot + new Vector2(0f, 0.05f), 0.058f, pantsBack);
        r.AddQuad(backFoot.X - 0.10f, backFoot.Y, backFoot.X + 0.16f, backFoot.Y + 0.10f, boot);

        Vector2 shoulder = hip + new Vector2(lean, 0.64f);
        r.AddOrientedBox(hip.X - 0.14f, hip.Y + 0.36f, 0.08f, 0.24f, -0.05f, packCol);
        r.AddSegment(hip + new Vector2(0f, 0.04f), shoulder, 0.125f, parka);
        Vector2 head = shoulder + new Vector2(0.03f, 0.18f);
        r.AddDisc(head.X, head.Y, 0.135f, 0.145f, parka, 18);
        r.AddDisc(head.X + 0.065f, head.Y + 0.01f, 0.068f, 0.085f, skin, 14);

        r.AddSegment(hip, frontKnee, 0.072f, pants);
        r.AddSegment(frontKnee, frontFoot + new Vector2(0f, 0.05f), 0.062f, pants);
        r.AddQuad(frontFoot.X - 0.10f, frontFoot.Y, frontFoot.X + 0.16f, frontFoot.Y + 0.10f, boot);
    }

    private static Vector2 SolveKnee(Vector2 hip, Vector2 foot, float l1, float l2)
    {
        Vector2 d = foot - hip;
        float dist = Math.Clamp(d.Length(), 0.12f, l1 + l2 - 0.01f);
        Vector2 dir = d / MathF.Max(0.001f, d.Length());
        float cosA = Math.Clamp((l1 * l1 + dist * dist - l2 * l2) / (2f * l1 * dist), -1f, 1f);
        float sinA = MathF.Sqrt(MathF.Max(0f, 1f - cosA * cosA));
        Vector2 perp = new(-dir.Y, dir.X);
        if (perp.X < 0f) perp = -perp;
        return hip + dir * (l1 * cosA) + perp * (l1 * sinA);
    }

    private static Vector2 StepFoot(SnowField field, float charX, float phase, float speed, float dt, float strideLen = 0.78f)
    {
        float footX, footY;
        if (phase < 0.46f)
        {
            float st = phase / 0.46f;
            // True biomechanical stance: planted foot stays anchored in world X while hip glides overhead!
            float halfStance = strideLen * 0.50f;
            footX = MathF.Round((charX + (0.5f - st) * halfStance) / (strideLen * 0.5f)) * (strideLen * 0.5f);
            float surfY = SurfaceY(field, footX, 0.44f);
            footY = MathF.Max(0.14f, surfY - 0.14f);
            float load = st < 0.25f ? 980f : st > 0.78f ? 840f : 720f;
            float vy = st < 0.18f ? -0.55f : 0f;
            float vx = st > 0.75f ? -0.65f : 0.12f;
            field.StampFoot(new Vec2(footX - 0.12f, footY), new Vec2(footX + 0.12f, footY), 0.115f, load, new Vec2(vx, vy), dt, false, st > 0.80f ? (byte)6 : (byte)0);
        }
        else
        {
            float sw = (phase - 0.46f) / 0.54f;
            footX = charX + (-0.34f + sw * 0.68f);
            float surfY = SurfaceY(field, footX, 0.44f);
            footY = surfY + 0.06f + MathF.Sin(sw * MathF.PI) * 0.28f;
        }
        return new Vector2(footX, footY);
    }

    private static void RenderScene1WalkCycle(Dx11VostokRenderer r, string outPath)
    {
        const int W = 1600, H = 1080, cols = 2, rows = 3;
        int pw = W / cols, ph = H / rows;
        r.BeginTarget(W, H, new Color4(0.06f, 0.08f, 0.12f, 1f));

        SnowField field = BuildFlatField(0.0f, 8.2f, 0.44f, 134f, leftWall: true);
        AddWallDrift(field, 0.0f, 1.45f, 0.32f);
        for (int i = 0; i < field.Count; i++) field.Crust[i] = 0.35f;
        var particles = new SnowParticles();
        using var atlas = new SnowProfileAtlas(null);
        using var mesh = new SnowChainMesh(null);
        WeatherState cold = CalmCold();

        int[] snapshotTicks = { 0, 48, 96, 144, 192, 232 };
        int snapIdx = 0;
        float charX = 1.25f, walkSpeed = 1.18f, stridePeriod = 0.64f;
        Vector2 sunDir = new(0.48f, 0.87f);
        Vector3 skyTint = new(0.76f, 0.85f, 0.96f);

        for (int tick = 0; tick <= snapshotTicks[^1]; tick++)
        {
            bool showChar = tick > 0 && tick < 210;
            float t = tick * 0.016f;
            Vector2 fA = default, fB = default;
            float hipY = 1.12f;

            if (showChar)
            {
                charX += walkSpeed * 0.016f;
                float phase = (t / stridePeriod) % 1f;
                fA = StepFoot(field, charX, phase, walkSpeed, 0.016f);
                fB = StepFoot(field, charX, (phase + 0.5f) % 1f, walkSpeed, 0.016f);
                hipY = MathF.Min(fA.Y, fB.Y) + 0.80f + 0.03f * MathF.Sin(phase * MathF.Tau * 2f);
            }
            if (tick > 0)
            {
                field.StepGravity(in cold, 0.016f);
                field.StepGravity(in cold, 0.016f);
                particles.Step(0.016f, in cold, field, null);
            }

            if (snapIdx < snapshotTicks.Length && tick == snapshotTicks[snapIdx])
            {
                int col = snapIdx % cols, row = snapIdx / cols;
                r.SetViewport(col * pw, row * ph, pw, ph);
                float left = -0.45f, right = 6.95f, bottom = -0.65f, top = 2.45f;
                Matrix m = r.MakeWorldOrtho(left, right, bottom, top);

                r.ClearFlat();
                DrawArcticSky(r, left, right, bottom, top, new Color4(0.16f, 0.24f, 0.36f, 1f), new Color4(0.10f, 0.15f, 0.24f, 1f));
                DrawTileFloorAndWall(r, left, right, bottom, 0.0f, hasWall: true);
                r.FlushFlat(m);

                DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, pw, m, sunDir, 0.78f, 1.0f, skyTint, 0f);
                if (showChar) { r.ClearFlat(); DrawCharacter(r, charX, hipY, fA, fB); r.FlushFlat(m); }
                DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, pw, m, sunDir, 0.78f, 1.0f, skyTint, 1f);
                DrawRealContactVfx(r, field, particles, left, right, bottom, top, pw, m, sunDir, 0.78f, 1.0f, skyTint);

                r.ClearFlat();
                r.AddQuad(left, bottom, right, bottom + 0.025f, new Color4(0.05f, 0.06f, 0.09f, 1f));
                r.AddQuad(right - 0.025f, bottom, right, top, new Color4(0.05f, 0.06f, 0.09f, 1f));
                r.FlushFlat(m);
                snapIdx++;
            }
        }
        r.SavePng(outPath);
        Console.WriteLine($"  [DX11] Saved {Path.GetFileName(outPath)}");
    }

    private static void RenderScene2RunJump(Dx11VostokRenderer r, string outPath)
    {
        const int W = 1600, H = 900;
        int ph = H / 2;
        r.BeginTarget(W, H, new Color4(0.06f, 0.08f, 0.12f, 1f));
        Vector2 sunDir = new(0.50f, 0.86f);
        Vector3 skyTint = new(0.78f, 0.87f, 0.97f);
        WeatherState cold = CalmCold();
        using var atlas = new SnowProfileAtlas(null);
        using var mesh = new SnowChainMesh(null);

        // TOP PANEL: Fast run
        {
            SnowField field = BuildFlatField(0.0f, 9.5f, 0.46f, 130f, leftWall: true);
            AddWallDrift(field, 0.0f, 1.35f, 0.28f);
            for (int i = 0; i < field.Count; i++) field.Crust[i] = 0.45f;
            var particles = new SnowParticles();
            foreach (float sx in new[] { 1.45f, 2.55f, 3.65f, 4.75f, 5.85f })
            {
                for (int f = 0; f < 6; f++)
                {
                    field.StampFoot(new Vec2(sx - 0.14f, 0.22f), new Vec2(sx + 0.14f, 0.22f), 0.12f, 1280f, new Vec2(2.6f, f < 2 ? -1.1f : 0.2f), 0.016f, false, f == 0 ? (byte)1 : (byte)0);
                    field.StepGravity(in cold, 0.016f);
                    field.StepGravity(in cold, 0.016f);
                    particles.Step(0.016f, in cold, field, null);
                }
                for (int gap = 0; gap < 8; gap++) { field.StepGravity(in cold, 0.016f); particles.Step(0.016f, in cold, field, null); }
            }
            r.SetViewport(0, 0, W, ph);
            float left = -0.35f, right = 8.45f, bottom = -0.55f, top = 2.45f;
            Matrix m = r.MakeWorldOrtho(left, right, bottom, top);
            r.ClearFlat();
            DrawArcticSky(r, left, right, bottom, top, new Color4(0.18f, 0.27f, 0.40f, 1f), new Color4(0.10f, 0.16f, 0.26f, 1f));
            DrawTileFloorAndWall(r, left, right, bottom, 0.0f, hasWall: true);
            r.FlushFlat(m);
            DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.85f, 1.0f, skyTint, 0f);
            r.ClearFlat(); DrawCharacter(r, 6.00f, 1.05f, new Vector2(5.48f, 0.72f), new Vector2(5.85f, 0.22f), lean: 0.16f); r.FlushFlat(m);
            DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.85f, 1.0f, skyTint, 1f);
            DrawRealContactVfx(r, field, particles, left, right, bottom, top, W, m, sunDir, 0.85f, 1.0f, skyTint);
        }

        // BOTTOM PANEL: Heavy jump landing fracturing brittle crust -> angular shards + powder mist
        {
            SnowField field = BuildFlatField(0.0f, 9.5f, 0.52f, 134f, leftWall: true);
            AddWallDrift(field, 0.0f, 1.35f, 0.28f);
            for (int i = 0; i < field.Count; i++) field.Crust[i] = 0.82f;
            var particles = new SnowParticles();
            foreach (float ax in new[] { 1.55f, 2.65f })
                for (int f = 0; f < 6; f++) { field.StampFoot(new Vec2(ax - 0.13f, 0.28f), new Vec2(ax + 0.13f, 0.28f), 0.115f, 950f, new Vec2(1.4f, -0.5f), 0.016f, false, 0); field.StepGravity(in cold, 0.016f); }
            for (int f = 0; f < 8; f++)
            {
                float vy = f < 3 ? -4.2f : -0.4f;
                field.StampFoot(new Vec2(4.28f, 0.12f), new Vec2(4.60f, 0.12f), 0.13f, 2400f, new Vec2(1.1f, vy), 0.016f, false, 1);
                field.StampFoot(new Vec2(4.62f, 0.12f), new Vec2(4.94f, 0.12f), 0.13f, 2400f, new Vec2(1.4f, vy), 0.016f, false, 1);
                field.StepGravity(in cold, 0.016f);
                particles.Step(0.016f, in cold, field, null);
            }
            r.SetViewport(0, ph, W, ph);
            float left = -0.35f, right = 8.45f, bottom = -0.55f, top = 2.45f;
            Matrix m = r.MakeWorldOrtho(left, right, bottom, top);
            r.ClearFlat();
            DrawArcticSky(r, left, right, bottom, top, new Color4(0.18f, 0.27f, 0.40f, 1f), new Color4(0.10f, 0.16f, 0.26f, 1f));
            DrawTileFloorAndWall(r, left, right, bottom, 0.0f, hasWall: true);
            r.FlushFlat(m);
            DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.85f, 1.0f, skyTint, 0f);
            r.ClearFlat(); DrawCharacter(r, 4.55f, 0.84f, new Vector2(4.42f, 0.16f), new Vector2(4.78f, 0.16f), lean: 0.20f); r.FlushFlat(m);
            DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.85f, 1.0f, skyTint, 1f);
            landingBeforeVfx = r.ReadPixels();
            DrawRealContactVfx(r, field, particles, left, right, bottom, top, W, m, sunDir, 0.85f, 1.0f, skyTint);
        }
        r.SavePng(outPath);
        Console.WriteLine($"  [DX11] Saved {Path.GetFileName(outPath)}");
    }

    private static void RenderScene3Vehicles(Dx11VostokRenderer r, string outPath)
    {
        const int W = 1600, H = 820;
        int ph = H / 2;
        r.BeginTarget(W, H, new Color4(0.06f, 0.08f, 0.12f, 1f));
        Vector2 sunDir = new(0.46f, 0.88f);
        Vector3 skyTint = new(0.76f, 0.85f, 0.95f);
        WeatherState cold = CalmCold();
        using var atlas = new SnowProfileAtlas(null);
        using var mesh = new SnowChainMesh(null);

        // TOP: 6x6 Wheeled KamAZ
        {
            SnowField field = BuildFlatField(-2f, 16f, 0.52f, 130f);
            for (int i = 0; i < field.Count; i++) field.Crust[i] = 0.40f;
            var particles = new SnowParticles();
            float truckX = 1.8f;
            float[] axleOff = { -2.15f, -0.78f, 1.65f };
            float[] carry = new float[axleOff.Length];
            for (int t = 0; t < 115; t++)
            {
                truckX += 0.068f;
                for (int j = axleOff.Length - 1; j >= 0; j--)
                {
                    float x = truckX + axleOff[j];
                    field.StampWheel(new Vec2(x, .15f), .28f, .34f, 31000f, 4.2f, .6f, .28f, .016f, false, false,
                        out SnowPayload raised, resolvedTyre: true, tyreRadius: .49f);
                    if (raised.Mass > 0) field.DepositPayload(new(x - .92f,.19f), .68f, ref raised);
                    particles.EmitWheel(new(x,.64f),.49f,new(1,0),Vec2.UnitY,.10f,.65f,.125f,4.8f,0,.35f,.3f,
                        .016f,(uint)j+1,ref carry[j]);
                }
                field.StepGravity(in cold, 0.016f);
                field.StepGravity(in cold, 0.016f);
                particles.Step(0.016f, in cold, field, null);
            }
            r.SetViewport(0, 0, W, ph);
            float left = 0.0f, right = 14.5f, bottom = -0.60f, top = 3.15f;
            Matrix m = r.MakeWorldOrtho(left, right, bottom, top);
            r.ClearFlat();
            DrawArcticSky(r, left, right, bottom, top, new Color4(0.15f, 0.22f, 0.33f, 1f), new Color4(0.09f, 0.14f, 0.22f, 1f));
            DrawTileFloorAndWall(r, left, right, bottom, 0f, hasWall: false);
            r.FlushFlat(m);
            DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.82f, 1.0f, skyTint, 0f);
            r.ClearFlat();
            Color4 olive = new(0.32f, 0.36f, 0.26f, 1f), oliveDark = new(0.24f, 0.28f, 0.20f, 1f);
            Color4 bumper = new(0.14f, 0.16f, 0.18f, 1f), tire = new(0.11f, 0.12f, 0.13f, 1f), rim = new(0.28f, 0.31f, 0.24f, 1f), glass = new(0.16f, 0.25f, 0.34f, 1f);
            r.AddQuad(truckX - 2.75f, 0.86f, truckX + 0.55f, 2.02f, olive);
            r.AddQuad(truckX + 0.65f, 0.86f, truckX + 2.25f, 1.92f, olive);
            r.AddQuad(truckX + 1.05f, 1.32f, truckX + 2.05f, 1.76f, glass);
            r.AddQuad(truckX - 2.80f, 0.72f, truckX + 2.38f, 0.90f, bumper);
            foreach (float ax in axleOff) { float wx = truckX + ax; r.AddDisc(wx, 0.64f, 0.49f, 0.49f, tire, 24); r.AddDisc(wx, 0.64f, 0.26f, 0.26f, rim, 18); r.AddDisc(wx, 0.64f, 0.11f, 0.11f, oliveDark, 12); }
            r.FlushFlat(m);
            DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.82f, 1.0f, skyTint, 1f);
            DrawRealContactVfx(r, field, particles, left, right, bottom, top, W, m, sunDir, 0.82f, 1.0f, skyTint);
        }

        // BOTTOM: Tracked T-72A Tank
        {
            SnowField field = BuildFlatField(-2f, 16f, 0.52f, 130f);
            for (int i = 0; i < field.Count; i++) field.Crust[i] = 0.40f;
            var particles = new SnowParticles();
            float tankX = 2.0f;
            for (int t = 0; t < 110; t++)
            {
                tankX += 0.062f;
                field.StampWheel(new Vec2(tankX, 0.16f), 2.45f, 0.58f, 185000f, 3.8f, 0.4f, 0.34f, 0.016f, true, false, out _);
                field.StepGravity(in cold, 0.016f);
                field.StepGravity(in cold, 0.016f);
                particles.Step(0.016f, in cold, field, null);
            }
            r.SetViewport(0, ph, W, ph);
            float left = 0.0f, right = 14.5f, bottom = -0.60f, top = 3.15f;
            Matrix m = r.MakeWorldOrtho(left, right, bottom, top);
            r.ClearFlat();
            DrawArcticSky(r, left, right, bottom, top, new Color4(0.15f, 0.22f, 0.33f, 1f), new Color4(0.09f, 0.14f, 0.22f, 1f));
            DrawTileFloorAndWall(r, left, right, bottom, 0f, hasWall: false);
            r.FlushFlat(m);
            DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.82f, 1.0f, skyTint, 0f);
            r.ClearFlat();
            Color4 armor = new(0.30f, 0.34f, 0.24f, 1f), armorTop = new(0.35f, 0.39f, 0.28f, 1f), trackCol = new(0.12f, 0.13f, 0.14f, 1f), wheelRim = new(0.24f, 0.27f, 0.20f, 1f);
            r.AddQuad(tankX - 2.65f, 0.18f, tankX + 2.65f, 0.72f, trackCol);
            for (int w = 0; w < 6; w++) { float wx = tankX - 2.05f + w * 0.82f; r.AddDisc(wx, 0.44f, 0.27f, 0.27f, wheelRim, 18); r.AddDisc(wx, 0.44f, 0.10f, 0.10f, trackCol, 12); }
            r.AddQuad(tankX - 2.75f, 0.72f, tankX + 2.75f, 1.32f, armor);
            r.AddQuad(tankX - 1.05f, 1.32f, tankX + 1.15f, 1.88f, armorTop);
            r.AddQuad(tankX + 1.10f, 1.54f, tankX + 4.05f, 1.67f, armor);
            r.FlushFlat(m);
            DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.82f, 1.0f, skyTint, 1f);
            DrawRealContactVfx(r, field, particles, left, right, bottom, top, W, m, sunDir, 0.82f, 1.0f, skyTint);
        }
        r.SavePng(outPath);
        Console.WriteLine($"  [DX11] Saved {Path.GetFileName(outPath)}");
    }

    private static void DrawWoodenCrate(Dx11VostokRenderer r, float cx, float cy, float hw, float hh)
    {
        Color4 woodFrame = new(0.46f, 0.31f, 0.16f, 1f), woodInner = new(0.32f, 0.21f, 0.11f, 1f), brace = new(0.24f, 0.16f, 0.08f, 1f);
        r.AddQuad(cx - hw, cy - hh, cx + hw, cy + hh, woodFrame);
        r.AddQuad(cx - hw + 0.05f, cy - hh + 0.05f, cx + hw - 0.05f, cy + hh - 0.05f, woodInner);
        r.AddSegment(new Vector2(cx - hw + 0.06f, cy - hh + 0.06f), new Vector2(cx + hw - 0.06f, cy + hh - 0.06f), 0.032f, brace);
        r.AddSegment(new Vector2(cx + hw - 0.06f, cy - hh + 0.06f), new Vector2(cx - hw + 0.06f, cy + hh - 0.06f), 0.032f, brace);
    }

    private static void RenderScene4StructuresAndBodies(Dx11VostokRenderer r, string outPath)
    {
        const int W = 1600, H = 660;
        r.BeginTarget(W, H, new Color4(0.06f, 0.08f, 0.12f, 1f));
        Vector2 sunDir = new(0.48f, 0.88f);
        Vector3 skyTint = new(0.78f, 0.86f, 0.96f);
        WeatherState cold = CalmCold();
        using var atlas = new SnowProfileAtlas(null);
        using var mesh = new SnowChainMesh(null);

        var grid = new WeatherGrid(new WeatherRect(-2f, -2f, 16f, 7f), 0.5f, 16384);
        grid.Geometry.Add(new WeatherRect(0f, -1f, 15f, 0f));
        grid.Geometry.Add(new WeatherRect(-1.2f, 0f, 0.0f, 3.0f));
        AddSlopedBeam(grid, new Vec2(1.0f, 3.10f), new Vec2(5.6f, 2.05f), 0.24f);
        grid.Geometry.Add(new WeatherRect(9.1f, 2.00f, 13.0f, 2.34f));
        grid.Seal();
        var topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, cfg);
        field.Initialize(0.42f, 135f);
        AddWallDrift(field, 0.0f, 1.55f, 0.42f);
        var particles = new SnowParticles();

        // Dropped wooden crate at x = 5.35
        for (int f = 0; f < 10; f++)
        {
            field.StampBody(new Vec2(5.35f, 0.14f), 0.36f, 0.68f, 0f, false);
            field.StepGravity(in cold, 0.016f);
            particles.Step(0.016f, in cold, field, null);
        }
        // Sliding crate carving furrow x = 7.6 -> 10.65
        float slideX = 7.6f;
        for (int f = 0; f < 50; f++)
        {
            slideX += 0.061f;
            field.StampBody(new Vec2(slideX, 0.18f), 0.30f, 0.54f, 3.4f, false);
            field.StepGravity(in cold, 0.016f);
            field.StepGravity(in cold, 0.016f);
            particles.Step(0.016f, in cold, field, null);
        }

        float left = -0.8f, right = 13.6f, bottom = -0.75f, top = 4.25f;
        Matrix m = r.MakeWorldOrtho(left, right, bottom, top);
        r.ClearFlat();
        DrawArcticSky(r, left, right, bottom, top, new Color4(0.15f, 0.22f, 0.33f, 1f), new Color4(0.09f, 0.14f, 0.22f, 1f));
        DrawTileFloorAndWall(r, left, right, bottom, 0.0f, hasWall: true);
        Color4 roofSteel = new(0.24f, 0.28f, 0.32f, 1f);
        r.AddSegment(new Vector2(1.0f, 3.00f), new Vector2(5.6f, 1.95f), 0.15f, roofSteel);
        r.AddQuad(9.1f, 2.00f, 13.0f, 2.34f, roofSteel);
        for (float rx = 9.5f; rx < 13.0f; rx += 0.5f)
            r.AddQuad(rx - 0.01f, 2.00f, rx + 0.01f, 2.34f, new Color4(0.16f, 0.19f, 0.23f, 1f));
        r.FlushFlat(m);

        // PASS 0 snow FIRST -> Crates ON TOP OF Pass 0 -> PASS 1 foreground collar OVER crate bases!
        DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.85f, 1.0f, skyTint, 0f);
        r.ClearFlat();
        DrawWoodenCrate(r, 5.35f, 0.36f, 0.36f, 0.32f);
        DrawWoodenCrate(r, slideX, 0.42f, 0.30f, 0.28f);
        r.FlushFlat(m);
        DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.85f, 1.0f, skyTint, 1f);
        DrawRealContactVfx(r, field, particles, left, right, bottom, top, W, m, sunDir, 0.85f, 1.0f, skyTint);

        r.SavePng(outPath);
        Console.WriteLine($"  [DX11] Saved {Path.GetFileName(outPath)}");
    }

    private static void RenderScene5Lighting(Dx11VostokRenderer r, string outPath)
    {
        const int W = 1600, H = 900;
        int ph = H / 3;
        r.BeginTarget(W, H, new Color4(0.02f, 0.03f, 0.05f, 1f));

        SnowField field = BuildFlatField(0.0f, 8.6f, 0.46f, 132f, leftWall: true);
        AddWallDrift(field, 0.0f, 1.35f, 0.28f);
        for (int i = 0; i < field.Count; i++) field.Crust[i] = 0.65f;
        var particles = new SnowParticles();
        WeatherState cold = CalmCold();
        using var atlas = new SnowProfileAtlas(null);
        using var mesh = new SnowChainMesh(null);

        foreach (float sx in new[] { 1.55f, 2.35f, 3.15f, 3.95f, 4.75f })
        {
            for (int f = 0; f < 6; f++)
            {
                field.StampFoot(new Vec2(sx - 0.13f, 0.26f), new Vec2(sx + 0.13f, 0.26f), 0.115f, 920f, new Vec2(1.4f, f == 0 ? -0.6f : 0f), 0.016f, false, f == 0 ? (byte)6 : (byte)0);
                field.StepGravity(in cold, 0.016f);
                particles.Step(0.016f, in cold, field, null);
            }
            for (int g = 0; g < 6; g++) { field.StepGravity(in cold, 0.016f); particles.Step(0.016f, in cold, field, null); }
        }

        float left = -0.10f, right = 8.10f, bottom = -0.18f, top = 1.48f;
        Matrix m = r.MakeWorldOrtho(left, right, bottom, top);

        var panels = new (Color4 skyBot, Color4 skyTop, Vector2 sunDir, float directSun, float lightLevel, Vector3 skyTint, bool useNightLm)[]
        {
            (new Color4(0.28f, 0.42f, 0.60f, 1f), new Color4(0.14f, 0.24f, 0.40f, 1f), new Vector2(0.55f, 0.83f), 0.92f, 1.00f, new Vector3(0.84f, 0.91f, 1.00f), false),
            (new Color4(0.09f, 0.15f, 0.28f, 1f), new Color4(0.04f, 0.07f, 0.16f, 1f), new Vector2(0.88f, 0.24f), 0.25f, 0.56f, new Vector3(0.52f, 0.68f, 0.92f), false),
            (new Color4(0.03f, 0.05f, 0.09f, 1f), new Color4(0.01f, 0.02f, 0.05f, 1f), new Vector2(0.45f, 0.88f), 0.02f, 0.95f, new Vector3(0.68f, 0.78f, 0.94f), true)
        };

        for (int p = 0; p < 3; p++)
        {
            var cfgP = panels[p];
            ShaderResourceView lmSrv = null;
            if (cfgP.useNightLm)
            {
                // Render Barotrauma LightMap BEFORE drawing snow (matching GameScreen.DrawMap!), so ChainCoverPS samples LightMapTex for crisp neutral-ice headlamp glints!
                lmSrv = r.PrepareLightMapTexture(W, ph, left, right, bottom, top,
                    new Color3(0.06f, 0.08f, 0.13f), 2.0f,
                    new Vector2(5.12f, 1.24f), new Vector2(0.95f, -0.30f), 4.4f, 0.80f, 1.35f,
                    new Color3(1.00f, 0.94f, 0.82f), 0.92f, lampEnabled: true);
            }

            r.SetViewport(0, p * ph, W, ph);
            r.ClearFlat();
            DrawArcticSky(r, left, right, bottom, top, cfgP.skyBot, cfgP.skyTop);
            DrawTileFloorAndWall(r, left, right, bottom, 0.0f, hasWall: true);
            r.FlushFlat(m);

            DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, cfgP.sunDir, cfgP.directSun, cfgP.lightLevel, cfgP.skyTint, 0f, lmSrv, 1.2f);
            r.ClearFlat(); DrawCharacter(r, 4.92f, 0.78f, new Vector2(4.75f, 0.24f), new Vector2(5.20f, 0.34f), lean: 0.10f); r.FlushFlat(m);
            DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, cfgP.sunDir, cfgP.directSun, cfgP.lightLevel, cfgP.skyTint, 1f, lmSrv, 1.2f);
            DrawRealContactVfx(r, field, particles, left, right, bottom, top, W, m, cfgP.sunDir, cfgP.directSun, cfgP.lightLevel, cfgP.skyTint);

            if (cfgP.useNightLm)
            {
                r.ApplyLightMapComposite(left, right, bottom, top,
                    new Color3(0.06f, 0.08f, 0.13f), 2.0f,
                    new Vector2(5.12f, 1.24f), new Vector2(0.95f, -0.30f), 4.4f, 0.80f, 1.35f,
                    new Color3(1.00f, 0.94f, 0.82f), 0.92f, lampEnabled: true);
            }

            r.ClearFlat();
            r.AddQuad(left, bottom, right, bottom + 0.02f, new Color4(0.04f, 0.05f, 0.08f, 1f));
            r.FlushFlat(m);
        }
        r.SavePng(outPath);
        Console.WriteLine($"  [DX11] Saved {Path.GetFileName(outPath)}");
    }

    private static void RenderScene6ParkedMi8Helipad(Dx11VostokRenderer r, string outPath)
    {
        const int W = 1600, H = 560;
        r.BeginTarget(W, H, new Color4(0.06f, 0.08f, 0.12f, 1f));
        Vector2 sunDir = new(0.35f, 0.92f);
        Vector3 skyTint = new(0.76f, 0.84f, 0.94f);
        WeatherState cold = CalmCold();
        using var atlas = new SnowProfileAtlas(null);
        using var mesh = new SnowChainMesh(null);

        SnowField field = BuildFlatField(0.0f, 13.0f, 0.42f, 138f);
        var particles = new SnowParticles();
        for (int t = 0; t < 240; t++)
        {
            field.StampWheel(new Vec2(5.60f, 0.16f), 0.16f, 0.28f, 36000f, 0.01f, 0f, 0.24f, 0.016f, false, false, out _);
            field.StampWheel(new Vec2(5.98f, 0.16f), 0.16f, 0.28f, 36000f, -0.01f, 0f, 0.24f, 0.016f, false, false, out _);
            field.StampWheel(new Vec2(8.60f, 0.18f), 0.14f, 0.22f, 18000f, 0.01f, 0f, 0.20f, 0.016f, false, false, out _);
            field.StepGravity(in cold, 0.016f);
            particles.Step(0.016f, in cold, field, null);
        }

        float left = -1.2f, right = 11.4f, bottom = -0.75f, top = 3.65f;
        Matrix m = r.MakeWorldOrtho(left, right, bottom, top);
        r.ClearFlat();
        DrawArcticSky(r, left, right, bottom, top, new Color4(0.34f, 0.42f, 0.52f, 1f), new Color4(0.24f, 0.31f, 0.41f, 1f));
        r.AddQuad(0.0f, -1.5f, 13.0f, 0.0f, new Color4(0.07f, 0.08f, 0.10f, 1f));
        r.AddQuad(0.0f, -0.04f, 13.0f, 0.01f, new Color4(0.22f, 0.25f, 0.29f, 1f));
        r.FlushFlat(m);

        DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.45f, 0.92f, skyTint, 0f);
        r.ClearFlat();
        Color4 tire = new(0.11f, 0.12f, 0.14f, 1f), hub = new(0.30f, 0.33f, 0.36f, 1f), body = new(0.36f, 0.40f, 0.44f, 1f), dark = new(0.22f, 0.25f, 0.29f, 1f);
        r.AddDisc(5.60f, 0.44f, 0.26f, 0.26f, tire, 20); r.AddDisc(5.60f, 0.44f, 0.11f, 0.11f, hub, 14);
        r.AddDisc(5.98f, 0.44f, 0.26f, 0.26f, tire, 20); r.AddDisc(5.98f, 0.44f, 0.11f, 0.11f, hub, 14);
        r.AddDisc(8.60f, 0.36f, 0.18f, 0.18f, tire, 18); r.AddDisc(8.60f, 0.36f, 0.08f, 0.08f, hub, 12);
        r.AddQuad(4.5f, 0.72f, 9.2f, 1.95f, body);
        r.AddQuad(1.2f, 1.38f, 4.6f, 1.82f, body);
        r.AddQuad(5.2f, 1.95f, 7.6f, 2.38f, dark);
        r.AddQuad(2.2f, 2.55f, 10.6f, 2.66f, new Color4(0.30f, 0.34f, 0.39f, 0.55f));
        r.FlushFlat(m);
        DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.45f, 0.92f, skyTint, 1f);
        DrawRealContactVfx(r, field, particles, left, right, bottom, top, W, m, sunDir, 0.45f, 0.92f, skyTint);

        r.SavePng(outPath);
        Console.WriteLine($"  [DX11] Saved {Path.GetFileName(outPath)}");
    }

    private static void RenderScene7ShovelAndAvalanche(Dx11VostokRenderer r, string outPath)
    {
        const int W = 1600, H = 640;
        r.BeginTarget(W, H, new Color4(0.06f, 0.08f, 0.12f, 1f));
        Vector2 sunDir = new(0.52f, 0.85f);
        Vector3 skyTint = new(0.80f, 0.88f, 0.97f);
        WeatherState cold = CalmCold();
        using var atlas = new SnowProfileAtlas(null);
        using var mesh = new SnowChainMesh(null);

        var grid = new WeatherGrid(new WeatherRect(-2f, -2f, 15f, 7f), 0.5f, 16384);
        grid.Geometry.Add(new WeatherRect(0f, -1f, 14f, 0f));
        grid.Geometry.Add(new WeatherRect(-1.0f, 0f, 0.0f, 3.0f));
        AddSlopedBeam(grid, new Vec2(8.5f, 3.6f), new Vec2(12.8f, 1.85f), 0.24f); // steep roof for avalanche!
        grid.Seal();
        var topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, cfg);
        field.Initialize(0.46f, 136f);
        AddWallDrift(field, 0.0f, 1.6f, 0.42f);
        var particles = new SnowParticles();

        // Shovel 5 scoops from trench x=2.2..3.6 onto mound at x=5.5 (creates >1.15m tall pile testing dynamic envelope!)
        for (int s = 0; s < 5; s++)
        {
            SnowPayload scoop = field.Excavate(new Vec2(2.3f + s * 0.26f, 0.30f), 0.42f, 0.32f, 55.0, 0.46f);
            field.Spill(new Vec2(3.6f, 1.15f), new Vec2(2.8f + s * 0.15f, 2.7f), ref scoop, 0.32f);
            for (int t = 0; t < 35; t++)
            {
                field.StepGravity(in cold, 0.016f);
                particles.Step(0.016f, in cold, field, null);
            }
        }
        // One more mid-air shovel throw + overloaded roof avalanche in flight!
        SnowPayload airScoop = field.Excavate(new Vec2(3.4f, 0.25f), 0.38f, 0.24f, 40.0, 0.46f);
        field.Spill(new Vec2(3.8f, 1.05f), new Vec2(3.2f, 2.9f), ref airScoop, 0.28f);
        for (int i = 0; i < field.Count; i++)
            if (topo.Nodes[i].GroundY > 1.4f)
            {
                var p = new SnowPayload { Mass = 0.55f * topo.Nodes[i].ArcWidth * 185f, Volume = 0.55f * topo.Nodes[i].ArcWidth };
                field.DepositPayload(new Vec2(topo.Nodes[i].X, topo.Nodes[i].GroundY + 0.5f), topo.Nodes[i].ArcWidth, ref p, i);
            }
        WeatherState gust = new() { Temperature = -8f, Wind = new Vec2(8f, 0f), WindSpeed = 8f, Cloud = 0.35f };
        for (int t = 0; t < 24; t++)
        {
            field.StepGravity(in gust, 0.016f);
            particles.Step(0.016f, in gust, field, null);
        }

        float left = -0.6f, right = 13.4f, bottom = -0.65f, top = 4.35f;
        Matrix m = r.MakeWorldOrtho(left, right, bottom, top);
        r.ClearFlat();
        DrawArcticSky(r, left, right, bottom, top, new Color4(0.18f, 0.26f, 0.38f, 1f), new Color4(0.10f, 0.15f, 0.24f, 1f));
        DrawTileFloorAndWall(r, left, right, bottom, 0.0f, hasWall: true);
        r.AddSegment(new Vector2(8.5f, 3.50f), new Vector2(12.8f, 1.75f), 0.15f, new Color4(0.24f, 0.28f, 0.32f, 1f));
        r.FlushFlat(m);

        DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.85f, 1.0f, skyTint, 0f);
        r.ClearFlat(); DrawCharacter(r, 2.85f, 0.80f, new Vector2(2.64f, 0.03f), new Vector2(3.04f, 0.03f), lean: 0.14f); r.FlushFlat(m);
        DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.85f, 1.0f, skyTint, 1f);
        DrawRealContactVfx(r, field, particles, left, right, bottom, top, W, m, sunDir, 0.85f, 1.0f, skyTint);

        r.SavePng(outPath);
        Console.WriteLine($"  [DX11] Saved {Path.GetFileName(outPath)}");
    }

    private static void TestAC11CohesiveFlatBridgeRunning()
    {
        SnowField field = BuildFlatField(-8f, 8f, 0.36f, 145f);
        WeatherState cold = CalmCold();
        // Simulate 5 running strides spaced 0.84m apart
        float[] strideXs = { -2.0f, -1.16f, -0.32f, 0.52f, 1.36f };
        for (int s = 0; s < strideXs.Length; s++)
        {
            float sx = strideXs[s];
            for (int k = 0; k < 4; k++)
            {
                field.StampFoot(new Vec2(sx - 0.13f, 0.14f), new Vec2(sx + 0.13f, 0.14f), 0.115f, 1350f, new Vec2(3.1f, -0.85f), 0.016f, false, k == 3 ? (byte)6 : (byte)0);
                field.StepGravity(in cold, 0.016f);
            }
        }
        for (int t = 0; t < 60; t++) field.StepGravity(in cold, 0.016f);

        // 1. Footprints themselves must be clearly depressed (>= 10cm below original 36cm snow)
        // 2. Undisturbed flat snow bridges halfway between strides MUST stay intact (>= 95% of 0.36m, NOT chewed into sine waves!)
        float minBridgeFrac = 1f;
        float maxFootDepth = 0f;
        for (int s = 0; s < strideXs.Length; s++)
        {
            int fIdx = field.FindCover(new Vec2(strideXs[s], 0.25f), 0.4f);
            float fDrop = 0.36f - field.HTread[fIdx];
            if (fDrop > maxFootDepth) maxFootDepth = fDrop;
            Assert(fDrop >= 0.09f, $"Running footprint {s} too shallow: {fDrop * 100f:F1}cm");

            if (s + 1 < strideXs.Length)
            {
                float midX = 0.5f * (strideXs[s] + strideXs[s + 1]);
                int bIdx = field.FindCover(new Vec2(midX, 0.30f), 0.4f);
                float bridgeFrac = field.HBack[bIdx] / 0.36f;
                if (bridgeFrac < minBridgeFrac) minBridgeFrac = bridgeFrac;
                Assert(bridgeFrac >= 0.94f, $"Undisturbed bridge between running strides collapsed to {bridgeFrac * 100f:F1}% (egg-carton regression!)");
            }
        }
        Console.WriteLine($"  [AC11] Cohesive running OK: maxDrop={maxFootDepth * 100f:F1}cm, minBridge={minBridgeFrac * 100f:F1}%");
    }

    private static void TestAC11VehicleBellyDeepDrift()
    {
        SnowField field = BuildFlatField(-10f, 10f, 0.82f, 145f);
        WeatherState cold = CalmCold();
        double m0 = field.TotalMass + field.Flights.Mass;
        for (int t = 0; t < 24; t++)
        {
            field.StampBelly(new Vec2(-2f + t * 0.18f, 0.42f), 1.45f, 0.42f, 2.8f, 0.016f, predicted: false);
            field.StepGravity(in cold, 0.016f);
        }
        for (int t = 0; t < 100; t++) field.StepGravity(in cold, 0.016f);
        double m1 = field.TotalMass + field.Flights.Mass;
        int midIdx = field.FindCover(new Vec2(0.0f, 0.5f), 0.6f);
        Assert(field.HBack[midIdx] < 0.65f, $"Vehicle belly failed to level deep drift crest: HBack={field.HBack[midIdx]:F2}m");
        double errPct = Math.Abs(m1 - m0) / Math.Max(1.0, m0) * 100.0;
        Assert(errPct < 0.6, $"Vehicle belly snow mass drift too high: {errPct:F3}%");
        Console.WriteLine($"  [AC11] Vehicle belly OK: leveledCrest={field.HBack[midIdx] * 100f:F1}cm, massDrift={errPct:F4}%");
    }

    private static void TestAC11ZeroDarkTopEdge(string outDir)
    {
        // Pixel-level optical invariant on rendered DX11 snow_dx11.mgfxo output:
        // Across the top silhouette of snow in vostok_02_run_jump.png, the top opaque snow crest (2..4px below sky edge)
        // must NEVER be significantly darker than the snow interior (8..14px below sky edge) -> mathematically catches dark rim halo!
        string pngPath = Path.Combine(outDir, "vostok_02_run_jump.png");
        Assert(File.Exists(pngPath), $"Missing {pngPath}");
        (int w, int h, byte[] rgba) = PngCodec.ReadRgbaPng(pngPath);

        Assert(landingBeforeVfx?.Length == rgba.Length, "Missing same-frame surface readback");
        float Luma(byte[] p, int x, int y)
        {
            int o = (y * w + x) * 4;
            return (p[o] * .299f + p[o+1] * .587f + p[o+2] * .114f) / 255f;
        }
        (int seen, int dark, float worst) Measure(byte[] findEdge, byte[] pixels)
        {
            int seen = 0, dark = 0; float worst = 0;
            for (int x = 40; x < w - 40; x += 4)
            {
                int y = h / 2;
                while (y < h - 40 && Luma(findEdge,x,y) <= .62f) y++;
                if (y >= h - 40) continue;
                float crest = 0, inner = 0;
                for (int dy = 2; dy <= 4; dy++) crest += Luma(pixels,x,y+dy);
                for (int dy = 10; dy <= 15; dy++) inner += Luma(pixels,x,y+dy);
                inner /= 6;
                if (inner < .72f) continue;
                float drop = inner - crest / 3;
                seen++; if (drop > .065f) dark++;
                worst = MathF.Max(worst,drop);
            }
            return (seen,dark,worst);
        }
        // A bright airborne puff is not the terrain silhouette. Locate terrain before the particle
        // draw, then apply exactly the same optical test there in BOTH the surface and final image.
        var unmasked = Measure(rgba,rgba);
        Console.WriteLine($"  [AC11] First bright object including airborne VFX: {unmasked.dark}/{unmasked.seen}, worst={unmasked.worst:F3}");
        foreach (var pixels in new[] { landingBeforeVfx, rgba })
        {
            var (seen,dark,worst) = Measure(landingBeforeVfx,pixels);
            Console.WriteLine($"  [AC11] Terrain crest {(pixels == rgba ? "composited" : "pre-VFX")}: {dark}/{seen}, worst={worst:F3}");
            Assert(seen >= 50 && dark < .08f * seen, $"Dark terrain crest: {dark}/{seen}, worstDrop={worst:F3}");
        }
    }

    private static void TestAC12LowClearanceMicroSeamAndWallBearing()
    {
        // Reproduces exact ВОСТОК-10 live edge cases:
        // 1. Overhead low-clearance lintel (0.025m clearance -> nodeHardCap == 0 -> SeedEquilibrium must NEVER throw ArgumentException!)
        // 2. Two concrete deck slabs with a 2cm step welded into one chain -> SnowProfileAtlas packs vertical height (no V-crack!)
        // 3. Tall 1.4m leeward drift abutting a vertical station wall under a 2.4m roof eave -> H_bearing extends +0.18m into wall with zero cliff drop!
        var grid = new WeatherGrid(new WeatherRect(-2f, -1f, 18f, 6f), 0.25f, 65536);
        // Left deck slab [0..8] at y=0.00, right deck slab [8..14] at y=0.025 (2.5cm step!), abutting wall [14..15] up to y=3.2
        grid.Geometry.Add(new WeatherRect(0f, -0.5f, 8.0f, 0.0f));
        grid.Geometry.Add(new WeatherRect(8.0f, -0.5f, 14.0f, 0.025f));
        grid.Geometry.Add(new WeatherRect(14.0f, -0.5f, 15.0f, 3.2f));
        // Low-clearance beam right above x=[1.0..1.6] leaving only 0.025m clearance (reproduces node 21036 on ВОСТОК-10!)
        grid.Geometry.Add(new WeatherRect(1.0f, 0.025f, 1.6f, 0.35f));
        // 2.4m roof eave overhanging [13.2..14.0] above the leeward airlock drift
        grid.Geometry.Add(new WeatherRect(13.2f, 2.42f, 15.0f, 2.75f));
        grid.Seal();

        SnowTopology topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, cfg);
        // Must NOT throw ArgumentException on low-clearance nodes!
        field.SeedEquilibrium(1.35f, windX: 12f, nominalDensity: 155f);

        int clearanceViolations = 0;
        int sharpSpikes = 0;
        for (int c = 0; c < topo.Chains.Length; c++)
        {
            ref readonly SnowChain ch = ref topo.Chains[c];
            for (int k = 0; k < ch.NodeCount; k++)
            {
                int i = ch.NodeStart + k;
                ref readonly SnowTopologyNode nd = ref topo.Nodes[i];
                Assert(MathF.Abs(nd.NormalY * nd.InvNormalY - 1f) < 1e-4f, $"NormalY*InvNormalY identity broken at node {i}: {nd.NormalY} * {nd.InvNormalY}");
                float dVert = field.Depth(i);
                Assert(float.IsFinite(dVert) && dVert >= 0f, $"Invalid depth at node {i}: {dVert}");
                if (dVert > nd.Clearance + 0.02f) clearanceViolations++;
                if (k > 0 && k < ch.NodeCount - 1)
                {
                    float yC = nd.GroundY + dVert;
                    float yL = topo.Nodes[i - 1].GroundY + field.Depth(i - 1);
                    float yR = topo.Nodes[i + 1].GroundY + field.Depth(i + 1);
                    float sp = yC - 0.5f * (yL + yR);
                    if (sp > 0.055f && yC > yL + 0.04f && yC > yR + 0.04f) sharpSpikes++;
                }
            }
        }
        Assert(clearanceViolations == 0, $"Clearance violations found: {clearanceViolations}");
        Assert(sharpSpikes == 0, $"Sharp spikes found after vertical-space smoothing: {sharpSpikes}");

        // The open deck must carry a bearing run up to the eave, but the floor below it must stay bare.
        Span<Vec2> pts = stackalloc Vec2[256];
        Span<int> starts = stackalloc int[32];
        Span<int> counts = stackalloc int[32];
        Span<bool> oneWay = stackalloc bool[32];
        int total = SnowBearingProfile.ExtractRuns(field, 6f, 14.5f, pts, starts, counts, oneWay, out int runCount);
        Assert(runCount >= 1 && total >= 3, "Expected active bearing run on leeward drift");
        float maxX = float.NegativeInfinity, endY = 0f;
        for (int i = 0; i < total; i++)
        {
            if (pts[i].X > maxX) { maxX = pts[i].X; endY = pts[i].Y; }
        }
        foreach (var n in topo.Nodes) Assert(n.GroundY > 1f || n.X <= 13.201f, $"Bearing node under roof at {n.X:F3}");
        Assert(SnowBearingProfile.TrySampleBearingAt(field, 12f, .3f, out float deckSupport, out _, out _) && deckSupport > .05f, "Missing open deck bearing run before eave");
        Console.WriteLine($"  [AC12] Low-clearance/micro-seam/wall-bearing OK: clearanceViol={clearanceViolations}, spikes={sharpSpikes}, wallEnd=({maxX:F2}m, {endY:F2}m)");
    }

    private static void TestAC13SolidSnowPolygonCoreAndNoPassThrough()
    {
        // Real FarseerPhysics/Box2D World test verifying that feet under heavy downward MoveLimb force,
        // dropped crates, and Ragdoll.GetFloorY() raycasts NEVER pass through snowdrifts or 26cm snow decks!
        var grid = new WeatherGrid(new WeatherRect(-2f, -1f, 18f, 6f), 0.25f, 65536);
        grid.Geometry.Add(new WeatherRect(0f, -0.5f, 14.0f, 0.0f));
        grid.Geometry.Add(new WeatherRect(14.0f, -0.5f, 15.0f, 3.2f));
        grid.Seal();
        SnowTopology topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, cfg);
        field.Initialize(0.26f, 155f);
        AddWallDrift(field, 14.0f, 4.2f, 1.38f); // Giant 1.64m drift at right wall + 0.26m flat deck on left!

        Span<Vec2> pts = stackalloc Vec2[256];
        Span<float> gYs = stackalloc float[256];
        Span<int> starts = stackalloc int[32];
        Span<int> counts = stackalloc int[32];
        Span<bool> oneWay = stackalloc bool[32];
        int total = SnowBearingProfile.ExtractRuns(field, 0.2f, 14.2f, pts, gYs, starts, counts, oneWay, out int runCount);
        Assert(runCount >= 1 && total >= 6, $"Expected solid bearing run across deck+drift, got runs={runCount} pts={total}");

        var world = new FarseerPhysics.Dynamics.World(new Microsoft.Xna.Framework.Vector2(0f, -9.81f));
        var snowBody = world.CreateBody(Microsoft.Xna.Framework.Vector2.Zero, 0f, FarseerPhysics.BodyType.Static);
        snowBody.UserData = SnowContacts.SupportMarker;
        int fixCount = SnowContacts.BuildBearingFixtures(snowBody, pts.Slice(0, total), gYs.Slice(0, total), starts, counts, oneWay, runCount, null, 100f);
        Assert(fixCount == runCount && fixCount >= 1, $"Expected single-layer ChainShape per run (no CoreFix!), got {fixCount} for {runCount} runs");

        // 1. Collider resting on 26cm flat deck (SoftSink = 0.13m -> H_bearing ~ 0.13m)
        float deckBearY = SnowBearingProfile.BearingThickness(0.26f);
        Assert(deckBearY >= 0.11f, $"Expected >=11cm bearing support on 26cm deck (not bare steel!), got {deckBearY * 100f:F1}cm");
        var footBody = world.CreateBody(FarseerPhysics.ConvertUnits.ToSimUnits(new Microsoft.Xna.Framework.Vector2(3.5f * 100f, (deckBearY + 0.25f) * 100f)), 0f, FarseerPhysics.BodyType.Dynamic);
        footBody.CreateFixture(new FarseerPhysics.Collision.Shapes.CircleShape(FarseerPhysics.ConvertUnits.ToSimUnits(12f), 10f), Barotrauma.Physics.CollisionCharacter, Barotrauma.Physics.CollisionWall);

        // 2. Heavy 80kg crate dropped from 3.2m onto the 1.6m snowdrift crest (AddWallDrift builds leeward to +X from wallX=0)
        AddWallDrift(field, 0.0f, 4.2f, 1.38f);
        total = SnowBearingProfile.ExtractRuns(field, 0.2f, 14.2f, pts, gYs, starts, counts, oneWay, out runCount);
        world.Remove(snowBody);
        snowBody = world.CreateBody(Microsoft.Xna.Framework.Vector2.Zero, 0f, FarseerPhysics.BodyType.Static);
        snowBody.UserData = SnowContacts.SupportMarker;
        fixCount = SnowContacts.BuildBearingFixtures(snowBody, pts.Slice(0, total), gYs.Slice(0, total), starts, counts, oneWay, runCount, null, 100f);

        float driftX = 1.0f;
        int driftNode = field.FindGround(new Vec2(driftX, 0.2f), 0.5f, 1.0f);
        float driftBearY = SnowBearingProfile.BearingThickness(field.HBack[driftNode]);
        Assert(driftBearY >= 0.78f, $"Expected tall drift bearing >= 0.78m at x=1.0, got {driftBearY:F2}m");
        var crateBody = world.CreateBody(FarseerPhysics.ConvertUnits.ToSimUnits(new Microsoft.Xna.Framework.Vector2(driftX * 100f, 3.2f * 100f)), 0f, FarseerPhysics.BodyType.Dynamic);
        crateBody.CreateFixture(new FarseerPhysics.Collision.Shapes.PolygonShape(FarseerPhysics.Common.PolygonTools.CreateRectangle(FarseerPhysics.ConvertUnits.ToSimUnits(28f), FarseerPhysics.ConvertUnits.ToSimUnits(28f)), 25f), Barotrauma.Physics.CollisionItem, Barotrauma.Physics.CollisionWall);

        // Move deck foot test to flat right side (x=9.5m) away from the left wall drift
        footBody.Position = FarseerPhysics.ConvertUnits.ToSimUnits(new Microsoft.Xna.Framework.Vector2(9.5f * 100f, (deckBearY + 0.25f) * 100f));

        float minFootBottomM = float.PositiveInfinity;
        float maxCratePenBelowBearing = 0f;
        float crateFinalX = driftX, crateFinalY = 3.2f;
        for (int t = 0; t < 180; t++)
        {
            // Continuously drive foot downward like Barotrauma's HumanoidAnimController MoveLimb!
            footBody.ApplyForce(new Microsoft.Xna.Framework.Vector2(0f, -180f));
            world.Step(1f / 60f);
            float fBot = (FarseerPhysics.ConvertUnits.ToDisplayUnits(footBody.Position.Y) - 12f) / 100f;
            float cX = FarseerPhysics.ConvertUnits.ToDisplayUnits(crateBody.Position.X) / 100f;
            float cBot = (FarseerPhysics.ConvertUnits.ToDisplayUnits(crateBody.Position.Y) - 28f) / 100f;
            crateFinalX = cX; crateFinalY = cBot;
            if (fBot < minFootBottomM) minFootBottomM = fBot;
            int cNode = field.FindGround(new Vec2(cX, 0.2f), 0.5f, 1.0f);
            if (cNode >= 0)
            {
                float localBear = SnowBearingProfile.BearingThickness(field.HBack[cNode]);
                float pen = localBear - cBot;
                if (pen > maxCratePenBelowBearing) maxCratePenBelowBearing = pen;
            }
        }
        Assert(minFootBottomM >= deckBearY - 0.045f, $"Foot tunneled through 26cm snowpack! minBottom={minFootBottomM * 100f:F1}cm vs H_bearing={deckBearY * 100f:F1}cm");
        Assert(maxCratePenBelowBearing <= 0.14f, $"Dropped crate tunneled through drift! maxPen={maxCratePenBelowBearing * 100f:F1}cm finalPos=({crateFinalX:F2}m, {crateFinalY:F2}m)");

        // 3. Exact Barotrauma Ragdoll.GetFloorY() vertical RayCast check at 200 dense points (including exact ChainShape vertex seams!)
        int rayHits = 0;
        int steepHits = 0;
        float maxAbsNormalX = 0f;
        for (int s = 0; s < 200; s++)
        {
            float rx = 0.56f + s * 0.065f;
            var rStart = FarseerPhysics.ConvertUnits.ToSimUnits(new Microsoft.Xna.Framework.Vector2(rx * 100f, 3.0f * 100f));
            var rEnd = FarseerPhysics.ConvertUnits.ToSimUnits(new Microsoft.Xna.Framework.Vector2(rx * 100f, -0.5f * 100f));
            float bestFrac = 1f;
            Microsoft.Xna.Framework.Vector2 hitN = default;
            world.RayCast((fix, pt, n, frac) =>
            {
                if (fix.CollisionCategories == Barotrauma.Physics.CollisionWall && frac < bestFrac)
                {
                    bestFrac = frac;
                    hitN = n;
                    return frac;
                }
                return -1f;
            }, rStart, rEnd, Barotrauma.Physics.CollisionWall);
            if (bestFrac < 1f)
            {
                float anx = MathF.Abs(hitN.X);
                if (anx > maxAbsNormalX) maxAbsNormalX = anx;
                if (hitN.Y > 0.85f && anx <= 0.52f) rayHits++;
                else steepHits++;
            }
        }
        Assert(steepHits == 0, $"GetFloorY RayCast hit steep/vertical normal ({steepHits}/200, max|n.x|={maxAbsNormalX:F3}) — causes SteepestWalkableSlope backward kicks!");
        Assert(rayHits == 200, $"GetFloorY RayCast missed snow collider! hits={rayHits}/200 max|n.x|={maxAbsNormalX:F3}");
        Console.WriteLine($"  [AC13] Solid snow Box2D core OK: fixtures={fixCount}, deckFootMin={minFootBottomM * 100f:F1}cm (H_bear={deckBearY * 100f:F1}cm), crateMaxPen={maxCratePenBelowBearing * 100f:F1}cm (rolled to x={crateFinalX:F2}m, y={crateFinalY:F2}m), rayHits={rayHits}/200 max|n.x|={maxAbsNormalX:F3} steepHits={steepHits}");
    }

    private static void TestReplicatedTyrePixels(string modRoot)
    {
        const int size = 256;
        const float x = 1f, tyreBottom = .16f, top = .5f;
        var authority = BuildFlatField(-2, 4, .44f, 140);
        var remote = BuildFlatField(-2, 4, .44f, 140);
        using var publisher = new SnowFieldReplication(authority, true);
        using var subscriber = new SnowFieldReplication(remote, false);
        var load = new WheelSnowLoad(.26f, .38f, 39000, 1f / 60, .25f, .3f, 6, .055f, 12, Vec2.UnitY, 1, true);
        SnowContacts.RollVehicleWheel(authority, new(x, tyreBottom), in load, false, out _);
        publisher.Refresh(false);
        foreach (int block in publisher.Updated)
            Assert(subscriber.ReadBlock(publisher.WireBlock(block), out _, out _, true, false) == SnowFieldReplication.Outcome.Applied, "Tyre block failed to decode");

        using var atlas = new SnowProfileAtlas(null);
        using var mesh = new SnowChainMesh(null);
        atlas.Bind(remote.Topology);
        atlas.SyncFromField(remote);
        mesh.Build(remote.Topology, atlas, remote);
        using var gpu = new Dx11VostokRenderer(Path.Combine(modRoot, "Shaders", "snow_dx11.mgfxo"), Path.Combine(modRoot, "Content", "Weather", "SnowSurfaceTex.png"));
        Matrix camera = gpu.MakeWorldOrtho(x - .25f, x + .25f, 0, top);
        // An observer can receive the field before a vehicle pose or interpolate it at a different height.
        foreach (float visualOffset in new[] { 0f, .12f, -.08f })
        {
            gpu.BeginTarget(size, size, new Color4(0, 0, 0, 1));
            Vector4 pose = new(x, tyreBottom + .08f + visualOffset, 1f / .57f, 1);
            gpu.DrawChainCoverPass(atlas, mesh, camera, Vector2.UnitY, 1, 1, Vector3.One, new(x, top / 2), top / size, 1,
                debugPass1Highlight: true, presentedTyre: pose);
            byte[] pixels = gpu.ReadPixels();
            int row = 0;
            while (row < size && pixels[(row * size + size / 2) * 4 + 1] < 180) row++;
            float cover = top * (1f - (row + .5f) / size) - tyreBottom;
            Assert(cover >= .06f && cover <= .10f, $"Pass 1 covers {cover * 100:F2} cm after six-byte sync at visual offset {visualOffset:F3} m");
            Console.WriteLine($"  [TYRE DX11] pose={visualOffset:F3} m, coverage={cover * 100:F2} cm");
        }
    }

    private static void TestAC14ForegroundBootOcclusion(string modRoot, string outDir)
    {
        const int W = 960, H = 540;
        using var r = new Dx11VostokRenderer(Path.Combine(modRoot, "Shaders", "snow_dx11.mgfxo"), Path.Combine(modRoot, "Content", "Weather", "SnowSurfaceTex.png"));
        r.BeginTarget(W, H, new Color4(0.18f, 0.24f, 0.34f, 1f));
        SnowField field = BuildFlatField(0.0f, 8.0f, 0.24f, 130f, leftWall: true);
        AddWallDrift(field, 0.0f, 4.4f, 1.32f);
        // Carve boot step on the ~22-deg sloped drift at x=2.10m (Pass 1 is unconditional HFront skirt — no StampImmersion!)
        int node = field.FindGround(new Vec2(2.10f, 0.2f), 0.5f, 1.0f);
        float driftTop = field.HBack[node];
        float bootSoleY = driftTop - 0.22f;
        for (int t = 0; t < 12; t++)
            field.StampFootContinuous(new Vec2(2.10f, bootSoleY), new Vec2(2.10f, bootSoleY), new Vec2(1.96f, bootSoleY), new Vec2(2.24f, bootSoleY), 1.0f, 0f, 0f, 0.016f, false, 0);
        float postStampTop = field.FrontDepth(node, includePrediction: false);

        using var atlas = new SnowProfileAtlas(null);
        using var mesh = new SnowChainMesh(null);
        float left = 0.2f, right = 4.6f, bottom = -0.15f, top = 2.32f;
        Matrix m = r.MakeWorldOrtho(left, right, bottom, top);
        Vector2 sunDir = new(0.55f, 0.83f);
        Vector3 skyTint = new(0.84f, 0.91f, 1.00f);

        r.ClearFlat();
        DrawArcticSky(r, left, right, bottom, top, new Color4(0.32f, 0.44f, 0.58f, 1f), new Color4(0.18f, 0.28f, 0.42f, 1f));
        DrawTileFloorAndWall(r, left, right, bottom, 0.0f, hasWall: true);
        r.FlushFlat(m);

        // Pass 0 (behind character) -> Character with boot buried 22cm inside sloped snowdrift -> Pass 1 (foreground snow!)
        DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.92f, 1.0f, skyTint, 0f);
        r.ClearFlat();
        // Draw dark character leg + boot (RGB ~ 0.12) buried 22cm below drift crest!
        r.AddQuad(1.96f, bootSoleY, 2.24f, bootSoleY + 0.11f, new Color4(0.10f, 0.11f, 0.14f, 1f));
        r.AddQuad(2.03f, bootSoleY + 0.10f, 2.18f, bootSoleY + 0.56f, new Color4(0.14f, 0.16f, 0.22f, 1f));
        r.FlushFlat(m);
        DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.92f, 1.0f, skyTint, 1f);

        string pngPath = Path.Combine(outDir, "vostok_08_boot_immersion_drift.png");
        r.SavePng(pngPath);

        // Read back actual rendered GPU pixels inside the immersed boot region [bootSoleY + 0.015 .. postStampTop - 0.025]
        var (pw, ph, rgba) = PngCodec.ReadRgbaPng(pngPath);
        int x0 = Math.Clamp((int)((1.99f - left) / (right - left) * pw), 0, pw - 1);
        int x1 = Math.Clamp((int)((2.21f - left) / (right - left) * pw), 0, pw - 1);
        int yTop = Math.Clamp((int)((top - (postStampTop - 0.025f)) / (top - bottom) * ph), 0, ph - 1);
        int yBot = Math.Clamp((int)((top - (bootSoleY + 0.015f)) / (top - bottom) * ph), 0, ph - 1);
        int totalPx = 0, coveredBySnow = 0;
        for (int py = yTop; py <= yBot; py++)
        {
            for (int px = x0; px <= x1; px++)
            {
                int o = (py * pw + px) * 4;
                float luma = (rgba[o] * 0.299f + rgba[o + 1] * 0.587f + rgba[o + 2] * 0.114f) / 255f;
                totalPx++;
                if (luma >= 0.55f) coveredBySnow++;
            }
        }
        float occPct = totalPx > 0 ? 100f * coveredBySnow / totalPx : 0f;
        // Also verify above-snow trouser leg (driftTop + 0.08..0.24) is NOT occluded by snow!
        int yLegTop = Math.Clamp((int)((top - (driftTop + 0.22f)) / (top - bottom) * ph), 0, ph - 1);
        int yLegBot = Math.Clamp((int)((top - (driftTop + 0.08f)) / (top - bottom) * ph), 0, ph - 1);
        int xLeg0 = Math.Clamp((int)((2.05f - left) / (right - left) * pw), 0, pw - 1);
        int xLeg1 = Math.Clamp((int)((2.16f - left) / (right - left) * pw), 0, pw - 1);
        int legTotal = 0, legDark = 0;
        for (int py = yLegTop; py <= yLegBot; py++)
            for (int px = xLeg0; px <= xLeg1; px++)
            {
                int o = (py * pw + px) * 4;
                float luma = (rgba[o] * 0.299f + rgba[o + 1] * 0.587f + rgba[o + 2] * 0.114f) / 255f;
                legTotal++;
                if (luma < 0.35f) legDark++;
            }
        float legVisPct = legTotal > 0 ? 100f * legDark / legTotal : 0f;
        Assert(totalPx >= 40 && occPct >= 75f, $"Pass 1 foreground snow FAILED to cover immersed boot on sloped drift! covered={occPct:F1}% ({coveredBySnow}/{totalPx}px)");
        Assert(legTotal >= 20 && legVisPct >= 80f, $"Pass 1 leaked above snow crest onto upper leg! visible={legVisPct:F1}%");

        // Also verify Pass 1 bright-green false-color diagnostic mode (FrontSkirtParams.w = 1) paints immersed boot neon green
        r.BeginTarget(W, H, new Color4(0.18f, 0.24f, 0.34f, 1f));
        r.ClearFlat();
        r.AddQuad(1.96f, bootSoleY, 2.24f, bootSoleY + 0.11f, new Color4(0.10f, 0.11f, 0.14f, 1f));
        r.AddQuad(2.03f, bootSoleY + 0.10f, 2.18f, bootSoleY + 0.56f, new Color4(0.14f, 0.16f, 0.22f, 1f));
        r.FlushFlat(m);
        DrawSnowPass(r, field, atlas, mesh, left, right, bottom, top, W, m, sunDir, 0.92f, 1.0f, skyTint, 1f, debugPass1Highlight: true);
        string greenPath = Path.Combine(outDir, "vostok_08_boot_pass1_green.png");
        r.SavePng(greenPath);
        var (gw, gh, grgba) = PngCodec.ReadRgbaPng(greenPath);
        int greenBoot = 0, greenLeg = 0;
        for (int py = yTop; py <= yBot; py++)
            for (int px = x0; px <= x1; px++)
            {
                int o = (py * gw + px) * 4;
                if (grgba[o + 1] >= 220 && grgba[o] <= 65 && grgba[o + 2] <= 105) greenBoot++;
            }
        for (int py = yLegTop; py <= yLegBot; py++)
            for (int px = xLeg0; px <= xLeg1; px++)
            {
                int o = (py * gw + px) * 4;
                if (grgba[o + 1] >= 220 && grgba[o] <= 65 && grgba[o + 2] <= 105) greenLeg++;
            }
        float greenPct = totalPx > 0 ? 100f * greenBoot / totalPx : 0f;
        Assert(greenPct >= 75f, $"Pass 1 false-color neon green FAILED to paint immersed boot! green={greenPct:F1}% ({greenBoot}/{totalPx}px)");
        Assert(greenLeg == 0, $"Pass 1 false-color leaked onto upper leg above HFront! greenLeg={greenLeg}px");
        Console.WriteLine($"  [AC14] DX11 Pass 1 sloped-drift boot immersion OK: immersedSnowCover={occPct:F1}%, pass1GreenBoot={greenPct:F1}%, upperLegVisible={legVisPct:F1}%, saved {Path.GetFileName(pngPath)}");
    }

    private static void TestStage1ConcaveJunctionStability()
    {
        // Build a concave V-junction (-16 deg meeting +16 deg at x=6.0m) covered in 0.24m snow
        var grid = new WeatherGrid(new WeatherRect(-2f, -2f, 14f, 6f), 0.25f, 8000);
        grid.PaintConvex(new Vec2[] { new(0f, 1.4f), new(6f, 0f), new(6f, -1f), new(0f, -1f) }, true, true, 1UL, true, 1);
        grid.PaintConvex(new Vec2[] { new(6f, 0f), new(12f, 1.4f), new(12f, -1f), new(6f, -1f) }, true, true, 2UL, true, 2);
        grid.Seal();
        var topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, cfg);
        field.Initialize(0.24f, 145f);

        Span<Vec2> runPts = stackalloc Vec2[256];
        Span<float> runGy = stackalloc float[256];
        Span<int> runStarts = stackalloc int[16];
        Span<int> runCounts = stackalloc int[16];
        Span<bool> runOneWay = stackalloc bool[16];
        Span<Vec2> prevGhosts = stackalloc Vec2[16];
        Span<Vec2> nextGhosts = stackalloc Vec2[16];
        int n = SnowBearingProfile.ExtractRuns(field, 0.5f, 11.5f, runPts, runGy, runStarts, runCounts, runOneWay, prevGhosts, nextGhosts, out int runCount);
        Assert(runCount >= 1 && n >= 10, $"Concave junction failed to extract bearing run (runs={runCount}, n={n})");

        var world = new FarseerPhysics.Dynamics.World(new Microsoft.Xna.Framework.Vector2(0f, -9.82f));
        var groundBody = world.CreateBody(Microsoft.Xna.Framework.Vector2.Zero, 0f, FarseerPhysics.BodyType.Static);
        groundBody.UserData = SnowContacts.SupportMarker;
        int fixCount = SnowContacts.BuildBearingFixtures(groundBody, runPts, runStarts, runCounts, runOneWay, prevGhosts, nextGhosts, runCount, null, 100f, null);
        Assert(fixCount >= 1, "Concave junction built 0 ChainShape fixtures");

        // Verify GetFloorY-style downward raycasts across the V-junction [3.0m .. 9.0m] hit smoothly with |n.x| <= 0.45
        int hits = 0, steep = 0;
        float maxAbsNx = 0f, missedX = -999f;
        for (int i = 0; i < 120; i++)
        {
            float xm = 3.001f + i * 0.05f;
            var rs = FarseerPhysics.ConvertUnits.ToSimUnits(new Microsoft.Xna.Framework.Vector2(xm * 100f, 400f));
            var re = FarseerPhysics.ConvertUnits.ToSimUnits(new Microsoft.Xna.Framework.Vector2(xm * 100f, -100f));
            float bestF = 1f;
            Microsoft.Xna.Framework.Vector2 bestN = Microsoft.Xna.Framework.Vector2.UnitY;
            world.RayCast((f, pt, norm, frac) =>
            {
                if (frac < bestF) { bestF = frac; bestN = norm; }
                return bestF;
            }, rs, re);
            if (bestF < 1f)
            {
                hits++;
                float anx = MathF.Abs(bestN.X);
                if (anx > maxAbsNx) maxAbsNx = anx;
                if (anx > 0.50f) steep++;
            }
            else missedX = xm;
        }
        Assert(hits == 120 && steep == 0, $"Concave junction raycast anomaly: hits={hits}/120, missedX={missedX:F3}, chains={topo.Chains.Length}, runs={runCount}, steep={steep}, max|n.x|={maxAbsNx:F3}");

        // Drop a fixed-rotation character capsule directly into the concave V-junction and traverse uphill to the right
        var cap = world.CreateBody(FarseerPhysics.ConvertUnits.ToSimUnits(new Microsoft.Xna.Framework.Vector2(560f, 150f)), 0f, FarseerPhysics.BodyType.Dynamic);
        cap.FixedRotation = true;
        var capFix = cap.CreateFixture(
            new FarseerPhysics.Collision.Shapes.CircleShape(FarseerPhysics.ConvertUnits.ToSimUnits(22f), 1.0f),
            Barotrauma.Physics.CollisionCharacter, Barotrauma.Physics.CollisionWall);
        capFix.Friction = 0.05f;
        capFix.Restitution = 0f;

        bool landed = false;
        float minVxDuringRun = float.PositiveInfinity;
        for (int step = 0; step < 120; step++)
        {
            if (step >= 40) cap.LinearVelocity = new Microsoft.Xna.Framework.Vector2(2.6f, cap.LinearVelocity.Y);
            world.Step(1f / 60f);
            float capY = FarseerPhysics.ConvertUnits.ToDisplayUnits(cap.Position.Y) / 100f;
            if (step == 39)
            {
                Assert(capY > -0.10f && MathF.Abs(cap.LinearVelocity.Y) < 0.35f, $"Capsule failed to land cleanly in V-junction: y={capY:F3}m, vy={cap.LinearVelocity.Y:F2}");
                landed = true;
            }
            if (step >= 50 && cap.LinearVelocity.X < minVxDuringRun)
                minVxDuringRun = cap.LinearVelocity.X;
        }
        float endX = FarseerPhysics.ConvertUnits.ToDisplayUnits(cap.Position.X) / 100f;
        Assert(landed && endX >= 8.2f && minVxDuringRun > 0.5f,
            $"Capsule snagged or kicked backwards in concave V-junction: endX={endX:F2}m, minVx={minVxDuringRun:F2}m/s");
        Console.WriteLine($"  [STAGE1] Concave V-junction ChainShape stability OK: rayHits={hits}/120 max|n.x|={maxAbsNx:F3}, endX={endX:F2}m, minVx={minVxDuringRun:F2}m/s");
    }

    private static void TestStage1WeatherSaltationAndLandingZeroSpike()
    {
        // Tests both H=0.24m (open deck with rotor-scoured 0.05m patch + dense boot landing) and H=1.60m (tall drift)
        // under strong blizzard saltation wind:
        // (a) zero local spikes > 3.5cm (no 25cm horn, no sawtooth teeth),
        // (b) H_bearing never rises during foot compression,
        // (c) predicted vs authoritative converge within 5mm,
        // (d) strict dry-mass conservation & NodeChanged firing for every modified node (including neighbors).
        static float MaxLocalSpike(SnowField f)
        {
            float maxS = 0f;
            for (int c = 0; c < f.Topology.Chains.Length; c++)
            {
                ref readonly SnowChain ch = ref f.Topology.Chains[c];
                for (int k = 1; k < ch.NodeCount - 1; k++)
                {
                    int idx = ch.NodeStart + k;
                    float yL = f.Topology.Nodes[idx - 1].GroundY + f.Depth(idx - 1);
                    float yC = f.Topology.Nodes[idx].GroundY + f.Depth(idx);
                    float yR = f.Topology.Nodes[idx + 1].GroundY + f.Depth(idx + 1);
                    if (yC > yL + 0.02f && yC > yR + 0.02f)
                    {
                        float s = yC - 0.5f * (yL + yR);
                        if (s > maxS) maxS = s;
                    }
                }
            }
            return maxS;
        }

        WeatherState blizzard = HeavyBlizzard();

        // Case 1: Open deck (H=0.24m) with scoured 0.055m zone + high-impact boot landing + 40 ticks of blizzard saltation
        SnowField deckAuth = BuildFlatField(0f, 16f, 0.24f, 145f);
        SnowField deckPred = BuildFlatField(0f, 16f, 0.24f, 145f);
        for (int i = 0; i < deckAuth.Count; i++)
        {
            if (deckAuth.Topology.Nodes[i].X >= 8.0f && deckAuth.Topology.Nodes[i].X <= 12.0f)
            {
                deckAuth.SeedColumn(i, .055f, .055f, deckAuth.Density[i]);
                deckPred.SeedColumn(i, .055f, .055f, deckPred.Density[i]);
            }
        }

        // Verify bearing never rises and predicted vs authoritative converge within 5mm during foot landing at x=10.0m (0.055m) and x=4.0m (0.24m)
        float prevBear = SnowBearingProfile.RawBearingThickness(0.24f, 0.24f, 0f);
        double massBeforeStamp = deckAuth.TotalMass;
        var changedNodes = new HashSet<int>();
        deckAuth.NodeChanged += (idx, _) => changedNodes.Add(idx);

        float[] prevBackSnap = (float[])deckAuth.HBack.Clone();
        float[] prevTreadSnap = (float[])deckAuth.HTread.Clone();

        for (int tick = 0; tick < 20; tick++)
        {
            deckAuth.StampFootContinuous(new Vec2(4.0f, 0.04f), new Vec2(4.0f, 0.04f), new Vec2(3.88f, 0.04f), new Vec2(4.12f, 0.04f),
                stanceWeight: 1f, downSpeed: tick == 0 ? 2.4f : 0f, velX: 0f, dt: 1f / 60f, predicted: false, eventKind: tick == 0 ? (byte)1 : (byte)0);
            deckPred.StampFootContinuous(new Vec2(4.0f, 0.04f), new Vec2(4.0f, 0.04f), new Vec2(3.88f, 0.04f), new Vec2(4.12f, 0.04f),
                stanceWeight: 1f, downSpeed: tick == 0 ? 2.4f : 0f, velX: 0f, dt: 1f / 60f, predicted: true, eventKind: tick == 0 ? (byte)1 : (byte)0);

            int midIdx = deckAuth.FindCover(new Vec2(4.0f, 0.24f), 0.5f, includePrediction: false);
            float bearNow = SnowBearingProfile.RawBearingThickness(deckAuth.Depth(midIdx), deckAuth.TreadDepth(midIdx), deckAuth.ActiveCompaction[midIdx]);
            Assert(bearNow <= prevBear + 0.0005f, $"H_bearing rose during foot compression: prev={prevBear:F4} -> now={bearNow:F4}");
            prevBear = MathF.Min(prevBear, bearNow);
        }

        // Strict dry-mass conservation + NodeChanged fired for EVERY mutated node (including lateral neighbors)
        double massAfterStamp = deckAuth.TotalMass;
        Assert(Math.Abs(massAfterStamp - massBeforeStamp) <= 0.02, $"StampFootContinuous dry-mass drift: before={massBeforeStamp:F4} after={massAfterStamp:F4}");
        for (int i = 0; i < deckAuth.Count; i++)
        {
            if (MathF.Abs(deckAuth.HBack[i] - prevBackSnap[i]) > 1e-5f || MathF.Abs(deckAuth.HTread[i] - prevTreadSnap[i]) > 1e-5f)
                Assert(changedNodes.Contains(i), $"Mutated node {i} did not fire NodeChanged!");
        }
        int c4 = deckAuth.FindCover(new Vec2(4.0f, 0.24f), 0.5f, includePrediction: false);
        float predAuthErr = MathF.Abs(deckPred.VisualTread(c4) - deckAuth.HTread[c4]);
        Assert(predAuthErr <= 0.005f, $"Predicted vs authoritative tread diverged by {predAuthErr * 1000f:F1}mm (> 5mm)");

        // Landing stamp on the scoured 0.055m patch (reproduces exact 02_jump_land frame 15 trigger!)
        for (int tick = 0; tick < 8; tick++)
        {
            deckAuth.StampFootContinuous(new Vec2(10.0f, 0.02f), new Vec2(10.0f, 0.02f), new Vec2(9.88f, 0.02f), new Vec2(10.12f, 0.02f),
                stanceWeight: 1f, downSpeed: tick == 0 ? 3.2f : 0f, velX: 0.4f, dt: 1f / 60f, predicted: false, eventKind: (byte)1);
        }

        // Run 45 ticks of blizzard saltation over the deck (where upwind 0.24m erodes and hits the dense 0.055m landing patch!)
        for (int w = 0; w < 45; w++)
            deckAuth.StepWeather(in blizzard, 0.25f);
        float maxDeckSpike = MaxLocalSpike(deckAuth);
        Assert(maxDeckSpike <= 0.035f, $"Blizzard saltation over landing patch created spike +{maxDeckSpike * 100f:F2}cm (> 3.5cm)");

        // Case 2: Tall drift (H=1.60m) + conservative needle slump mass conservation + NodeChanged on all 3 nodes
        SnowField drift = BuildFlatField(0f, 12f, 1.60f, 145f);
        int needleIdx = drift.FindCover(new Vec2(6.0f, 1.60f), 0.5f, includePrediction: false);
        drift.SeedColumn(needleIdx, 1.72f, 1.72f, drift.Density[needleIdx]);
        // Trigger slump queue around needleIdx via a tiny neighbor perturbation, then check strict mass conservation across StepReposeSlumping
        drift.StampFootContinuous(new Vec2(6.04f, 1.48f), new Vec2(6.04f, 1.48f), new Vec2(6.00f, 1.48f), new Vec2(6.08f, 1.48f),
            stanceWeight: 1f, downSpeed: 0.5f, velX: 0f, dt: 1f / 60f, predicted: false, eventKind: 0);
        drift.SeedColumn(needleIdx, 1.72f, 1.72f, drift.Density[needleIdx]);
        double massBeforeSlump = drift.TotalMass;
        var slumpChanged = new HashSet<int>();
        drift.NodeChanged += (idx, _) => slumpChanged.Add(idx);
        drift.StepReposeSlumping();
        double massAfterSlump = drift.TotalMass;
        float driftSpike = MaxLocalSpike(drift);
        Assert(driftSpike <= 0.036f, $"Tall drift 1-node needle failed to slump: remaining spike +{driftSpike * 100f:F2}cm");
        Assert(Math.Abs(massAfterSlump - massBeforeSlump) <= 0.005, $"Needle slump violated dry-mass conservation: before={massBeforeSlump:F4} after={massAfterSlump:F4}");
        Assert(slumpChanged.Contains(needleIdx) && slumpChanged.Contains(needleIdx - 1) && slumpChanged.Contains(needleIdx + 1),
            "Needle slump did not fire NodeChanged for center and both neighbors!");
        for (int w = 0; w < 30; w++)
            drift.StepWeather(in blizzard, 0.25f);
        float driftWeatherSpike = MaxLocalSpike(drift);
        Assert(driftWeatherSpike <= 0.036f, $"Tall drift blizzard saltation created spike +{driftWeatherSpike * 100f:F2}cm");

        Console.WriteLine($"  [STAGE1] Weather saltation & landing zero-spike OK: deckSpike={maxDeckSpike * 100f:F2}cm, driftSpike={driftWeatherSpike * 100f:F2}cm, predErr={predAuthErr * 1000f:F2}mm, massDelta={Math.Abs(massAfterSlump - massBeforeSlump):F5}kg");
    }

    private static void TestStage2BlizzardTrackInfillAndStain()
    {
        static int CountSpikes(SnowField f, out float maxSpike, out float spikeX)
        {
            int count = 0;
            maxSpike = 0f;
            spikeX = 0f;
            for (int c = 0; c < f.Topology.Chains.Length; c++)
            {
                ref readonly SnowChain ch = ref f.Topology.Chains[c];
                for (int k = 1; k < ch.NodeCount - 1; k++)
                {
                    int idx = ch.NodeStart + k;
                    float yL = f.Topology.Nodes[idx - 1].GroundY + f.Depth(idx - 1);
                    float yC = f.Topology.Nodes[idx].GroundY + f.Depth(idx);
                    float yR = f.Topology.Nodes[idx + 1].GroundY + f.Depth(idx + 1);
                    float spike = yC - 0.5f * (yL + yR);
                    if (spike > 0.035f && yC > yL + 0.02f && yC > yR + 0.02f)
                    {
                        count++;
                        if (spike > maxSpike) { maxSpike = spike; spikeX = f.Topology.Nodes[idx].X; }
                    }
                }
            }
            return count;
        }

        WeatherState blizzard = HeavyBlizzard();
        foreach (float depth in new[] { 0.24f, 1.60f })
        {
            // 1. Track & vehicle rut infill + FrontMask recovery + smooth Stain burial + zero spikes
            var grid = new WeatherGrid(new WeatherRect(-4f, -1f, 16f, 6f), 0.25f, 32768);
            grid.Geometry.Add(new WeatherRect(-2f, -0.5f, 11.0f, 0f));
            int gateId = grid.AddGate(new WeatherRect(11.0f, -0.5f, 12.0f, 0f));
            grid.Geometry.Add(new WeatherRect(12.0f, -0.5f, 14f, 0f));
            grid.Seal();
            var topo = SnowTopology.Build(grid);
            var field = new SnowField(topo, cfg);
            field.Initialize(depth, 140f);
            grid.SetGate(gateId, open: true); // Open gate must stay FrontMask=0!
            field.RefreshGateFrontMasks();

            int footIdx = field.FindCover(new Vec2(3.0f, depth), 0.6f, includePrediction: false);
            int rutIdx = field.FindCover(new Vec2(6.5f, depth), 0.6f, includePrediction: false);
            int gateIdx = -1;
            for (int i = 0; i < topo.Nodes.Length; i++)
                if (topo.Nodes[i].IsGate) { gateIdx = i; break; }
            Assert(footIdx >= 0 && rutIdx >= 0 && gateIdx >= 0, $"Missing nodes at H={depth:F2}m (foot={footIdx}, rut={rutIdx}, gate={gateIdx})");

            // Stamp footprint + rolling vehicle rut + blood stain (with normal per-tick StepGravity repose)
            WeatherState cold = CalmCold();
            field.DropUnsupportedGateSnow();
            float bear0 = SnowBearingProfile.RawBearingThickness(field.HBack[footIdx], field.HTread[footIdx], field.ActiveCompaction[footIdx]);
            for (int t = 0; t < 20; t++)
            {
                field.StampFootContinuous(new Vec2(3.0f, bear0 - 0.12f), new Vec2(3.0f, bear0 - 0.12f),
                    new Vec2(2.88f, bear0 - 0.12f), new Vec2(3.12f, bear0 - 0.12f),
                    stanceWeight: 1f, downSpeed: t == 0 ? 1.5f : 0f, velX: 0f, dt: 1f / 60f, predicted: false);
                float wx = 6.0f + t * 0.05f;
                field.StampWheel(new Vec2(wx, MathF.Max(0.08f, depth - 0.18f)), 0.26f, 0.34f, 9500f, 3.0f, 0.35f, 0.22f, 0.016f, tracked: false, predicted: false, out _);
                field.StepGravity(in cold, 1f / 60f);
            }
            for (int s = 0; s < 10; s++) field.StepReposeSlumping();
            field.AddStain(new Vec2(3.0f, depth), 0.28f, 0.85f);

            float cavityStart = field.HBack[footIdx] - field.HTread[footIdx];
            float stainStart = field.Stain[footIdx];
            Assert(cavityStart >= 0.030f, $"Initial footprint cavity too small at H={depth:F2}m: {cavityStart:F4}m");
            Assert(field.FrontMask[rutIdx] >= .99f && field.HTread[rutIdx] < depth - .01f, $"Missing opaque wheel rut at H={depth:F2}");
            Assert(stainStart >= 0.70f, $"Initial blood Stain too low: {stainStart:F3}");

            var changedNodes = new HashSet<int>();
            field.NodeChanged += (idx, _) => changedNodes.Add(idx);
            double massStart = field.TotalMass + field.Flights.Mass + field.Flights.Exported;
            double snowfallStart = field.TotalSnowfallMass;
            double erodedStart = field.TotalErodedMass;

            float prevStain = stainStart;
            float maxStainStepDrop = 0f;
            int maxSpikeCount = 0;
            float worstSpike = 0f;
            float worstSpikeX = 0f;
            int worstSpikeT = -1;

            // Soak ~480s of blizzard (3200 ticks * 0.15s)
            for (int t = 0; t < 3200; t++)
            {
                field.StepWeather(in blizzard, 0.15f);
                if (t % 5 == 0) field.StepGravity(in blizzard, 0.05f);

                float curStain = field.Stain[footIdx];
                float drop = prevStain - curStain;
                if (drop > maxStainStepDrop) maxStainStepDrop = drop;
                Assert(curStain <= prevStain + 0.002f, $"Stain jumped upward unexpectedly at t={t}: {prevStain:F3} -> {curStain:F3}");
                prevStain = curStain;

                if (t % 20 == 0)
                {
                    int sc = CountSpikes(field, out float ms, out float sx);
                    if (sc > maxSpikeCount) maxSpikeCount = sc;
                    if (ms > worstSpike) { worstSpike = ms; worstSpikeX = sx; worstSpikeT = t; }
                }
            }

            float cavityEnd = field.HBack[footIdx] - field.HTread[footIdx];
            float maskEnd = field.FrontMask[rutIdx];
            float gateMaskEnd = field.FrontMask[gateIdx];
            float stainEnd = field.Stain[footIdx];

            Assert(cavityEnd < cavityStart * 0.25f, $"Blizzard failed to refill footprint at H={depth:F2}m: cavity {cavityStart * 100f:F2}cm -> {cavityEnd * 100f:F2}cm");
            Assert(maskEnd >= 0.90f, $"Blizzard failed to restore vehicle rut FrontMask -> 1 at H={depth:F2}m: got {maskEnd:F3}");
            Assert(gateMaskEnd <= 0.05f, $"Blizzard overwrote open gate FrontMask at H={depth:F2}m: got {gateMaskEnd:F3}");
            Assert(maxSpikeCount == 0, $"Blizzard track infill produced {maxSpikeCount} spikes (max={worstSpike * 100f:F2}cm at x={worstSpikeX:F2}m t={worstSpikeT}) at H={depth:F2}m");
            Assert(maxStainStepDrop <= 0.03f, $"Blood Stain dropped abruptly by {maxStainStepDrop:F3} in a single step at H={depth:F2}m");
            Assert(stainEnd < stainStart && stainEnd > 0.05f, $"Blood Stain did not fade smoothly at H={depth:F2}m: {stainStart:F3} -> {stainEnd:F3}");
            Assert(changedNodes.Contains(footIdx) && changedNodes.Contains(rutIdx), "NodeChanged did not fire for refilled footprint/rut nodes!");

            double expectedMass = massStart + (field.TotalSnowfallMass - snowfallStart);
            double actualMass = field.TotalMass + field.Flights.Mass + field.Flights.Exported;
            // Note: saltation mass is conserved inside field + flights; small wall-cap clamping allowed only at hard caps
            Assert(actualMass >= massStart - 1.0 && Math.Abs(actualMass - expectedMass) / Math.Max(1.0, expectedMass) < 0.05,
                $"Blizzard mass accounting out of bounds at H={depth:F2}m: start={massStart:F2}, expected={expectedMass:F2}, actual={actualMass:F2}, eroded={field.TotalErodedMass - erodedStart:F2}");

            // 2. Standing character under blizzard: H_bearing maxRise <= +2mm
            SnowField standField = BuildFlatField(-4f, 10f, depth, 140f);
            int standIdx = standField.FindCover(new Vec2(3.0f, depth), 0.6f, includePrediction: false);
            float standBearInit = SnowBearingProfile.RawBearingThickness(standField.HBack[standIdx], standField.HTread[standIdx], standField.ActiveCompaction[standIdx]);
            for (int t = 0; t < 40; t++)
            {
                standField.StampFootContinuous(new Vec2(3.0f, standBearInit - 0.12f), new Vec2(3.0f, standBearInit - 0.12f),
                    new Vec2(2.88f, standBearInit - 0.12f), new Vec2(3.12f, standBearInit - 0.12f),
                    stanceWeight: 1f, downSpeed: 0f, velX: 0f, dt: 1f / 60f, predicted: false);
            }
            float prevStandBear = SnowBearingProfile.RawBearingThickness(standField.HBack[standIdx], standField.HTread[standIdx], standField.ActiveCompaction[standIdx]);
            float settledBear = prevStandBear;
            float maxStandTickRise = 0f;
            for (int t = 0; t < 300; t++)
            {
                standField.StepWeather(in blizzard, 1f / 60f);
                float afterWeatherBear = SnowBearingProfile.RawBearingThickness(standField.HBack[standIdx], standField.HTread[standIdx], standField.ActiveCompaction[standIdx]);
                float riseW = afterWeatherBear - prevStandBear;
                if (riseW > maxStandTickRise) maxStandTickRise = riseW;

                standField.StampFootContinuous(new Vec2(3.0f, settledBear - 0.12f), new Vec2(3.0f, settledBear - 0.12f),
                    new Vec2(2.88f, settledBear - 0.12f), new Vec2(3.12f, settledBear - 0.12f),
                    stanceWeight: 1f, downSpeed: 0f, velX: 0f, dt: 1f / 60f, predicted: false);
                float afterFootBear = SnowBearingProfile.RawBearingThickness(standField.HBack[standIdx], standField.HTread[standIdx], standField.ActiveCompaction[standIdx]);
                float riseF = afterFootBear - prevStandBear;
                if (riseF > maxStandTickRise) maxStandTickRise = riseF;
                prevStandBear = afterFootBear;
            }
            float netStandRise = prevStandBear - settledBear;
            Assert(maxStandTickRise <= 0.002f, $"Standing H_bearing jumped +{maxStandTickRise * 1000f:F2}mm (> 2mm) under blizzard at H={depth:F2}m");
            Assert(netStandRise <= 0.002f, $"Standing net H_bearing rose +{netStandRise * 1000f:F2}mm (> 2mm) under blizzard at H={depth:F2}m");

            // 3. MP client reconciliation: ApplyAuthoritativeNode6 restores vehicle FrontMask as server refills rut
            SnowField mpClient = BuildFlatField(-4f, 10f, depth, 140f);
            int mpIdx = mpClient.FindCover(new Vec2(3.0f, depth), 0.6f, includePrediction: false);
            mpClient.StampWheel(new Vec2(3.0f, MathF.Max(0.08f, depth - 0.18f)), 0.26f, 0.34f, 9500f, 3.0f, 0.35f, 0.22f, 0.016f, tracked: false, predicted: true, out _);
            Assert(mpClient.FrontMask[mpIdx] >= .99f && mpClient.VisualTread(mpIdx) < mpClient.HTread[mpIdx], "Prediction must depress the tread without punching out the skirt");
            for (int step = 0; step < 30; step++)
            {
                float simTread = MathF.Min(depth, (depth - 0.08f) + step * 0.003f);
                ushort hbQ = (ushort)Math.Clamp((int)MathF.Round(depth / 3.2f * 65535f), 0, 65535);
                ushort htQ = (ushort)Math.Clamp((int)MathF.Round(simTread / 3.2f * 65535f), 0, hbQ);
                mpClient.ApplyAuthoritativeNode6(mpIdx, hbQ, htQ, 80, 0);
            }
            Assert(mpClient.FrontMask[mpIdx] >= 0.90f, $"MP client FrontMask did not heal after authoritative refill: {mpClient.FrontMask[mpIdx]:F3}");

            // 4. Sudden blizzard onset after calm period on tall drift with differential density/shelter:
            //    verify a single StepWeather call (before StepGravity!) produces ZERO local spikes (MP replication safety!)
            SnowField suddenBliz = BuildFlatField(-4f, 12f, depth, 130f);
            int hardNode = suddenBliz.FindCover(new Vec2(4.0f, depth), 0.6f, includePrediction: false);
            suddenBliz.SeedColumn(hardNode, depth, depth, 420f);
            suddenBliz.Crust[hardNode] = 0.85f;
            for (int t = 0; t < 30; t++)
            {
                suddenBliz.StepWeather(in blizzard, 0.25f);
                int suddenSpikes = CountSpikes(suddenBliz, out float sMax, out float sX);
                Assert(suddenSpikes == 0, $"Sudden blizzard StepWeather created un-slumped spike +{sMax * 100f:F2}cm at x={sX:F2}m (t={t}, H={depth:F2}m)");
            }

            Console.WriteLine($"  [STAGE2-INFILL] H={depth:F2}m OK: cavity {cavityStart * 100f:F1}->{cavityEnd * 100f:F1}cm, FrontMask -> {maskEnd:F2} (gate={gateMaskEnd:F2}, mp={mpClient.FrontMask[mpIdx]:F2}), stain {stainStart:F2}->{stainEnd:F2} (maxDrop={maxStainStepDrop:F3}), spikes=0, standMaxRise={maxStandTickRise * 1000f:F2}mm");
        }
    }

    private static void TestStage2FootstepAudioGateInvariants()
    {
        var left = new SnowFootstepGate();
        var right = new SnowFootstepGate();
        float lastCharStep = -10f;
        float t = 0f;

        // 1. Standing still on snow (including tick 0 init): ZERO false triggers
        int standTriggers = 0;
        for (int i = 0; i < 120; i++, t += 1f / 60f)
        {
            if (left.Update(t, 0.0f, 1.0f, 0f, 0f, 0f, onGround: true, onSnow: true, landedNow: false, ref lastCharStep, out _)) standTriggers++;
            if (right.Update(t, 0.1f, 1.0f, 0f, 0f, 0f, onGround: true, onSnow: true, landedNow: false, ref lastCharStep, out _)) standTriggers++;
        }
        Assert(standTriggers == 0, $"Standing still on snow fired {standTriggers} false footsteps!");

        // 2. Airborne over snow: ZERO false triggers
        int airTriggers = 0;
        for (int i = 0; i < 40; i++, t += 1f / 60f)
        {
            if (left.Update(t, i * 0.03f, 0f, 1.8f, 1f, 0.2f, onGround: false, onSnow: false, landedNow: false, ref lastCharStep, out _)) airTriggers++;
            if (right.Update(t, i * 0.03f, 0f, 1.8f, 1f, 0.2f, onGround: false, onSnow: false, landedNow: false, ref lastCharStep, out _)) airTriggers++;
        }
        Assert(airTriggers == 0, $"Airborne over snow fired {airTriggers} false footsteps!");

        // 3. Simultaneous two-foot landing on snow drift: fires EXACTLY 1 clean landing crunch (no twin-boom duplicate)
        int landTriggers = 0;
        bool sawLandFlag = false;
        t += 0.2f;
        if (left.Update(t, 1.5f, 0.90f, 0.3f, 0f, 2.4f, onGround: true, onSnow: true, landedNow: true, ref lastCharStep, out bool landL)) { landTriggers++; sawLandFlag |= landL; }
        if (right.Update(t, 1.6f, 0.90f, 0.3f, 0f, 2.4f, onGround: true, onSnow: true, landedNow: true, ref lastCharStep, out bool landR)) { landTriggers++; sawLandFlag |= landR; }
        Assert(landTriggers == 1 && sawLandFlag, $"Expected exactly 1 landing trigger on simultaneous touchdown, got {landTriggers} (isLanding={sawLandFlag})");

        // Remaining planted after landing -> 0 triggers
        for (int i = 0; i < 30; i++, t += 1f / 60f)
        {
            Assert(!left.Update(t, 1.5f, 1.0f, 0f, 0f, 0f, onGround: true, onSnow: true, landedNow: false, ref lastCharStep, out _), "False trigger after landing (L)");
            Assert(!right.Update(t, 1.6f, 1.0f, 0f, 0f, 0f, onGround: true, onSnow: true, landedNow: false, ref lastCharStep, out _), "False trigger after landing (R)");
        }

        // 4. Walking gait (4 alternating steps: swing sw=0.05 -> plant sw=0.85 with 0.40m stride): exactly 4 triggers!
        int walkTriggers = 0;
        float lx = 1.5f, rx = 1.6f;
        for (int step = 0; step < 4; step++)
        {
            bool moveLeft = (step % 2) == 0;
            // Swing phase (10 ticks)
            for (int k = 0; k < 10; k++, t += 1f / 60f)
            {
                if (moveLeft) lx += 0.04f; else rx += 0.04f;
                if (left.Update(t, lx, moveLeft ? 0.05f : 0.95f, 2.0f, 1f, 0f, onGround: true, onSnow: true, landedNow: false, ref lastCharStep, out _)) walkTriggers++;
                if (right.Update(t, rx, moveLeft ? 0.95f : 0.05f, 2.0f, 1f, 0f, onGround: true, onSnow: true, landedNow: false, ref lastCharStep, out _)) walkTriggers++;
            }
            // Plant phase (10 ticks) — must trigger ONCE on initial touchdown and ZERO times while held planted!
            for (int k = 0; k < 10; k++, t += 1f / 60f)
            {
                if (left.Update(t, lx, moveLeft ? 0.85f : 0.15f, 2.0f, 1f, 0f, onGround: true, onSnow: true, landedNow: false, ref lastCharStep, out _)) walkTriggers++;
                if (right.Update(t, rx, moveLeft ? 0.15f : 0.85f, 2.0f, 1f, 0f, onGround: true, onSnow: true, landedNow: false, ref lastCharStep, out _)) walkTriggers++;
            }
        }
        Assert(walkTriggers == 4, $"Expected exactly 4 snow footsteps for 4 alternating gait plants, got {walkTriggers}");

        // 5. Jitter during planted stance (1-2 tick OnGround flicker + stanceWeight dip + downSpeed spike): ZERO extra triggers!
        int jitterTriggers = 0;
        for (int k = 0; k < 20; k++, t += 1f / 60f)
        {
            bool flickerOff = (k == 3 || k == 4 || k == 12);
            float sw = flickerOff ? 0.10f : 0.90f;
            float ds = (k == 5 || k == 13) ? 1.1f : 0f;
            if (right.Update(t, rx + 0.25f, sw, 1.5f, 1f, ds, onGround: !flickerOff, onSnow: true, landedNow: false, ref lastCharStep, out _)) jitterTriggers++;
        }
        Assert(jitterTriggers == 0, $"Expected 0 duplicate footsteps during planted stance jitter, got {jitterTriggers}");
        Console.WriteLine($"  [STAGE2-AUDIO] SnowFootstepGate OK: stand=0, air=0, land=1, walk=4/4, jitter=0");
    }
}
