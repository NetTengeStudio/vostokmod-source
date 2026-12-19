using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Vostok.Core;
using Vostok.Docs;
using Vostok.Intro;
using Vostok.Net;
using Vostok.Vehicles;
using Vostok.Vehicles.Input;
using Vostok.Weather;
using Vostok.Weather.Snow;
#if CLIENT
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace Vostok.ArchTests;

internal static class Program
{
    private static readonly List<string> consoleMessages = new();

    public class CapturingConsole : DispatchProxy
    {
        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            if (targetMethod.Name is "AddWarning" or "ThrowError" or "NewMessage" && args.Length > 0 && args[0] is string s)
                consoleMessages.Add($"{targetMethod.Name}: {s}");
            return null;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("ASSERTION FAILED: " + message);
    }

    private static WeatherConfig LoadCfg() =>
        WeatherConfig.Load(@"D:\VostokMod\Content\Weather\weather.xml", @"D:\VostokMod\Content\Weather\weather.xsd");

    private static WeatherGrid BuildFlatGrid(float x0, float x1, float roofY = 0f, bool withGap = false)
    {
        var g = new WeatherGrid(new WeatherRect(x0 - 2f, -3f, x1 + 2f, MathF.Max(6f, roofY + 4f)), 0.125f, 65536);
        g.Geometry.Add(new WeatherRect(x0, -1f, x1, 0f));
        if (withGap) g.Geometry.Add(new WeatherRect(x0 + 2f, -1f, x0 + 3.5f, 0.4f));
        if (roofY > 0f) g.Geometry.Add(new WeatherRect(x0 + 1f, roofY, x1 - 1f, roofY + 0.5f));
        g.Seal();
        return g;
    }

    private static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        ModLog.Mount(DispatchProxy.Create<IDebugConsole, CapturingConsole>());

        TestChannelRegistryAndHandshake();
        TestScopedChannelRouter();
        TestFaultPolicyAndResetOnTripGuard();
        TestModLogGlobalStormCap();
        TestHotDispatchHubsBehavior();
        TestHotDispatchHubsRealRegistrationAndPerSlotIsolation();
        TestTerminalClientOpSeqResolution();
        TestRebuildInvarianceAndEpochTransition();
        TestMultiClientSnapshotCacheBound();
        TestSnowChaosOrderedReliableWithHoL();
        TestDocNetChunkingAndWireCap();
        TestSnowLinkReliableZeroDuplicateRetransmit();
        TestSnowLinkWindowAndMemoryCaps();
        TestSnowProfileNoNarrowSpikesAndContinuousSlab();
        TestDisconnectAndShovelGating();
        TestPerChannelTransportMetrics();
        TestHarmonyTargets();
        TestIntroReadinessBarrierAndDisconnect();
        TestSnowMultiPeerSlowAndStalledIsolation();
        TestSnowLinkSilentPruneAndSpoofAck();
        TestSnowStartupLossReorderAndDuplicate();
#if SERVER
        TestServerHandshakeEnforcementAndLegacyGrace();
        TestDocNetPerConnectionCapAndPeerDisconnect();
        TestDocNetStorageScopeColdDedicatedStart();
        TestVehicleMotionAndRotorFairness();
        TestVehicleConfigChannelServerRebind();
#else
        TestJoinInboxRoundScope();
        TestOffThreadInboxLimitsAndClose();
        TestClientJoinDisconnectClearsOffThread();
        TestSteamP2PNullSenderAndRoundFence();
        TestDocNetSilentCleanupAndNullChunk();
        TestIntroDirectorClientFsmTransitions();
        TestIntroLateJoinAndReorderResilience();
        TestPeopleClientOfflineTerminalFail();
        TestVehicleConfigChannelClientResync();
#endif

        ModLog.Release();
#if CLIENT
        Console.WriteLine("ALL VOSTOK ARCH TESTS (CLIENT) PASSED.");
#else
        Console.WriteLine("ALL VOSTOK ARCH TESTS (SERVER) PASSED.");
#endif
    }

    private static void TestChannelRegistryAndHandshake()
    {
        ChannelRegistry.Validate();
        Require(ChannelRegistry.IsValidated, "ChannelRegistry.IsValidated must be true");
        Require(ChannelRegistry.ManifestHash != 0, "ManifestHash must be non-zero");
        Require(ChannelRegistry.MaxSingleWirePayloadBytes < ChannelRegistry.PeerPacketHardLimit,
            "MaxSingleWirePayloadBytes must stay strictly below PeerPacketMessage ushort.MaxValue (65535)");

        foreach (var c in ChannelRegistry.All)
        {
            Require(c.MaxClientReceiveBytes <= ChannelRegistry.MaxSingleWirePayloadBytes,
                $"Channel {c.Id} client wire cap exceeds PeerPacketMessage limit");
            Require(c.MaxServerReceiveBytes <= ChannelRegistry.MaxSingleWirePayloadBytes,
                $"Channel {c.Id} server wire cap exceeds PeerPacketMessage limit");
        }

        // Compatibility handshake checks
        Require(VostokNet.EvaluateHandshake(ChannelRegistry.ProtocolVersion, ChannelRegistry.ManifestHash,
            ChannelRegistry.ProtocolVersion, ChannelRegistry.ManifestHash, out _), "Matching handshake must pass");
        Require(!VostokNet.EvaluateHandshake(ChannelRegistry.ProtocolVersion + 1, ChannelRegistry.ManifestHash,
            ChannelRegistry.ProtocolVersion, ChannelRegistry.ManifestHash, out string verReason) && verReason.Contains("version"),
            "Version mismatch must be rejected with clear reason");
        Require(!VostokNet.EvaluateHandshake(ChannelRegistry.ProtocolVersion, ChannelRegistry.ManifestHash ^ 1UL,
            ChannelRegistry.ProtocolVersion, ChannelRegistry.ManifestHash, out string hashReason) && hashReason.Contains("manifest"),
            "ManifestHash mismatch must be rejected with clear reason");

        Console.WriteLine($"PASS TestChannelRegistryAndHandshake (channels={ChannelRegistry.All.Count}, hash={ChannelRegistry.ManifestHash:X16}, wireCap={ChannelRegistry.MaxSingleWirePayloadBytes}B)");
    }

    private static void TestScopedChannelRouter()
    {
        var router = new ChannelRouter();
        var regField = typeof(ModuleHost).GetField("registering", BindingFlags.Static | BindingFlags.NonPublic);
        var entryType = typeof(ModuleHost).GetNestedType("Entry", BindingFlags.NonPublic);
        object prev = regField.GetValue(null);
        try
        {
            object parentEntry = RuntimeHelpers.GetUninitializedObject(entryType);
            object childEntry = RuntimeHelpers.GetUninitializedObject(entryType);

            regField.SetValue(null, parentEntry);
#if CLIENT
            router.RegisterPayload("vostok.test.parent", new("vostok.test.parent", 64, null, _ => { }));
#else
            router.RegisterPayload("vostok.test.parent", new("vostok.test.parent", 64, null, (_, _, _, _) => { }));
#endif
            Require(router.RegisteredChannelCount == 0, "Uncommitted parent route must not publish");

            regField.SetValue(null, childEntry);
#if CLIENT
            router.RegisterPayload("vostok.test.child", new("vostok.test.child", 64, null, _ => { }));
#else
            router.RegisterPayload("vostok.test.child", new("vostok.test.child", 64, null, (_, _, _, _) => { }));
#endif
            Require(router.RegisteredChannelCount == 0, "Uncommitted child route must not publish");
            router.Commit(childEntry);
            Require(router.RegisteredChannelCount == 0, "Child commit inside parent scope must defer publish");
            regField.SetValue(null, parentEntry);
            router.Commit(parentEntry);
            Require(router.RegisteredChannelCount == 2, "Both routes must publish atomically on parent commit");
            router.Remove(childEntry);
            Require(router.RegisteredChannelCount == 1, "Removing child must preserve parent");
            router.Remove(parentEntry);
            Require(router.RegisteredChannelCount == 0, "Removing parent must remove all owned routes");
        }
        finally
        {
            regField.SetValue(null, prev);
            router.Clear();
        }
        Console.WriteLine("PASS TestScopedChannelRouter");
    }

    private static void TestFaultPolicyAndResetOnTripGuard()
    {
        Assembly mine = typeof(FaultPolicy).Assembly;
        Exception nestedBcl = null;
        try { CallBclThrow(); } catch (Exception ex) { nestedBcl = ex; }
        Require(FaultPolicy.Origin(nestedBcl)?.DeclaringType?.Assembly != mine, "Origin must be BCL frame");
        Require(FaultPolicy.Owns(nestedBcl, mine), "Nested BCL throw from mod must be owned");
        Require(FaultPolicy.Owns(new AggregateException(nestedBcl), mine), "AggregateException must be owned");
        Require(FaultPolicy.Owns(new InvalidOperationException("wrap", nestedBcl), mine), "InnerException must be owned");
        Require(!FaultPolicy.Owns(new OutOfMemoryException(), mine), "OutOfMemoryException must never be owned");

        // ResetOnTrip WITHOUT reset handler MUST latch ONLY that domain (never kill sibling domains!).
        var noResetLogs = new List<string>();
        var unresettable = new SubsystemGuard(2, mine, s => noResetLogs.Add(s), FaultRecoveryMode.ResetOnTrip);
        unresettable.Run("snow blood", () => throw new InvalidOperationException("mut1"));
        unresettable.Run("snow blood", () => throw new InvalidOperationException("mut2"));
        Require(unresettable.Latched && unresettable.IsLatched("snow blood") && unresettable.Tripped("snow blood"), "ResetOnTrip without handler must latch offending domain");
        Require(!unresettable.IsLatched("snow simulation") && !unresettable.Tripped("snow simulation"), "Latched domain must NOT shut down sibling domains");
        bool ranAfterLatch = false;
        unresettable.Run("snow blood", () => ranAfterLatch = true);
        Require(!ranAfterLatch, "Latched domain must NEVER execute body again");
        bool siblingRan = false;
        unresettable.Run("snow simulation", () => siblingRan = true);
        Require(siblingRan, "Sibling domain must continue executing when another domain latches");

        // ResetOnTrip WITH failing reset handler MUST latch FAULTED.
        var failResetLogs = new List<string>();
        var failReset = new SubsystemGuard(2, mine, s => failResetLogs.Add(s), FaultRecoveryMode.ResetOnTrip);
        failReset.Run("stateful", () => throw new InvalidOperationException("mut1"), () => throw new InvalidOperationException("reset-boom"));
        failReset.Run("stateful", () => throw new InvalidOperationException("mut2"), () => throw new InvalidOperationException("reset-boom"));
        Require(failReset.Latched, "ResetOnTrip with failing reset must latch FAULTED");

        // ResetOnTrip WITH working reset handler executes reset on trip.
        int resets = 0;
        var goodReset = new SubsystemGuard(2, mine, _ => { }, FaultRecoveryMode.ResetOnTrip);
        goodReset.Run("stateful", () => throw new InvalidOperationException("mut1"), () => resets++);
        goodReset.Run("stateful", () => throw new InvalidOperationException("mut2"), () => resets++);
        Require(!goodReset.Latched && resets == 1, "Working reset handler must execute without latching");

        // Half-open probe failure MUST return true on re-trip so ResetOnTrip runs onTrip again!
        long fakeTicks = Stopwatch.Frequency * 10;
        var breaker = new FaultBreaker(limit: 2, baseBackoffSeconds: 1.0, maxBackoffSeconds: 8.0, clock: () => fakeTicks);
        Require(!breaker.Record("slot"), "1st failure must not trip limit=2");
        Require(breaker.Record("slot"), "2nd failure must trip limit=2");
        Require(breaker.Tripped("slot") && breaker.OpenEpisodes("slot") == 1, "Breaker must be open after first trip");
        // Advance past 1.0s backoff -> half-open probe allowed
        fakeTicks += Stopwatch.Frequency * 2;
        Require(!breaker.Tripped("slot"), "Half-open probe must be allowed after backoff");
        Require(breaker.Record("slot"), "Half-open probe failure MUST return true to trigger onTrip reset again");
        Require(breaker.Tripped("slot") && breaker.OpenEpisodes("slot") == 2, "Re-trip must re-open breaker with incremented OpenEpisodes");

        Console.WriteLine("PASS TestFaultPolicyAndResetOnTripGuard (incl. half-open re-trip reset)");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CallBclThrow() => _ = int.Parse("bad", CultureInfo.InvariantCulture);

    private static void TestModLogGlobalStormCap()
    {
        ModLog.Release();
        consoleMessages.Clear();
        ModLog.Mount(DispatchProxy.Create<IDebugConsole, CapturingConsole>());
        long fakeNow = Stopwatch.Frequency * 10;
        ModLog.UseClockForTest(() => fakeNow);

        // Storm of 400 UNIQUE keys inside one 10s window — must NOT bypass rate limiter via LRU reset!
        for (int i = 0; i < 400; i++)
            ModLog.RateLimited("storm." + i, "payload " + i, intervalSeconds: 10.0);

        Require(ModLog.TrackedKeys <= ModLog.MaxRateLimitedKeys,
            $"TrackedKeys={ModLog.TrackedKeys} exceeded MaxRateLimitedKeys={ModLog.MaxRateLimitedKeys}");
        Require(consoleMessages.Count == ModLog.MaxEmissionsPerWindow,
            $"Unique-key storm bypassed global cap! emitted={consoleMessages.Count}, expected={ModLog.MaxEmissionsPerWindow}");
        Require(ModLog.GlobalSuppressedTotal == 400 - ModLog.MaxEmissionsPerWindow,
            $"GlobalSuppressedTotal mismatch: {ModLog.GlobalSuppressedTotal}");

        // Also test Once() shares the exact same bounded table (no 256+256=512 leak!)
        for (int i = 0; i < 400; i++)
            ModLog.Once("once.storm." + i);
        Require(ModLog.TrackedKeys <= ModLog.MaxRateLimitedKeys,
            $"Once()+RateLimited() combined exceeded MaxRateLimitedKeys={ModLog.MaxRateLimitedKeys}: {ModLog.TrackedKeys}");

        // Advance clock past window -> next emission flushes global suppressed summary
        fakeNow += Stopwatch.Frequency * 11;
        ModLog.RateLimited("after.storm", "recovered", intervalSeconds: 10.0);
        Require(consoleMessages[^1].Contains("global suppressed"), "Next window emission must report global suppressed count");

        ModLog.UseClockForTest(null);
        Console.WriteLine($"PASS TestModLogGlobalStormCap (tracked={ModLog.TrackedKeys}/{ModLog.MaxRateLimitedKeys}, emittedInStorm={ModLog.MaxEmissionsPerWindow}/400, globalSuppressed={ModLog.GlobalSuppressedTotal})");
    }

    private static void TestHotDispatchHubsBehavior()
    {
        HotDispatchHubs.Reset();
        var log = new List<string>();
        HotDispatchHubs.AddWorldStepSlotForTest("low", priority: 10, prefix: (_, _) => log.Add("low"));
        HotDispatchHubs.AddWorldStepSlotForTest("high", priority: 100, prefix: (_, _) => log.Add("high"));
        HotDispatchHubs.AddWorldStepSlotForTest("boom", priority: 50, prefix: (_, _) => throw new InvalidOperationException("slot fault"));

        HotDispatchHubs.InvokeWorldStepPreForTest(null, 1f / 60f);
        Require(log.Count == 2 && log[0] == "high" && log[1] == "low",
            $"Expected priority order [high, low] with fault isolation, got [{string.Join(",", log)}]");

        HotDispatchHubs.Reset();
        log.Clear();
        HotDispatchHubs.InvokeWorldStepPreForTest(null, 1f / 60f);
        Require(log.Count == 0, "Reset must clear all subscribed slots");

        Console.WriteLine("PASS TestHotDispatchHubsBehavior (priority ordering + exception isolation + release clear)");
    }

    private static void TestHotDispatchHubsRealRegistrationAndPerSlotIsolation()
    {
        HotDispatchHubs.Reset();
        var regField = typeof(ModuleHost).GetField("registering", BindingFlags.Static | BindingFlags.NonPublic);
        var entryType = typeof(ModuleHost).GetNestedType("Entry", BindingFlags.NonPublic);
        var ownerField = entryType.GetField("Owner", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        var undoField = entryType.GetField("Undo", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        object prev = regField.GetValue(null);
        try
        {
            // Reproduce exact WeatherModule.Attach() scenario: active ModuleHost.Registration with a module owner!
            object modEntry = RuntimeHelpers.GetUninitializedObject(entryType);
            ownerField.SetValue(modEntry, new Harmony("vostok.test.weather"));
            var undoList = new List<Action>();
            undoField.SetValue(modEntry, undoList);
            regField.SetValue(null, modEntry);

            int healthyRuns = 0;
            int faultyRuns = 0;
            // Must NOT throw InvalidOperationException("patch owner differs from active registration")!
            HotDispatchHubs.SubscribeWorldStep("test.faulty", Priority.Normal,
                prefix: (_, _) => { faultyRuns++; throw new InvalidOperationException("simulated stateful crash"); },
                recoveryMode: FaultRecoveryMode.ResetOnTrip);
            HotDispatchHubs.SubscribeWorldStep("test.healthy", Priority.Low,
                prefix: (_, _) => healthyRuns++);

            // Trigger 10 invocations -> faulty slot trips and latches (ResetOnTrip without onTrip),
            // while healthy sibling slot on the SAME hub MUST continue running every single tick!
            for (int i = 0; i < 10; i++)
                HotDispatchHubs.InvokeWorldStepPreForTest(null, 1f / 60f);

            Require(faultyRuns == FaultPolicy.TripLimit,
                $"Faulty ResetOnTrip slot should latch after {FaultPolicy.TripLimit} failures, ran {faultyRuns} times");
            Require(healthyRuns == 10,
                $"Healthy sibling slot MUST NOT be latched by faulty slot! ran {healthyRuns}/10");

            // Undo must cleanly unsubscribe module slots without breaking hub.
            for (int i = undoList.Count - 1; i >= 0; i--) undoList[i]();
            int afterUndo = healthyRuns;
            HotDispatchHubs.InvokeWorldStepPreForTest(null, 1f / 60f);
            Require(healthyRuns == afterUndo, "Module Undo must unsubscribe all slots owned by that module");
        }
        finally
        {
            regField.SetValue(null, prev);
            HotDispatchHubs.Reset();
        }
        Console.WriteLine("PASS TestHotDispatchHubsRealRegistrationAndPerSlotIsolation (PatchHub + per-slot latch isolation + Undo)");
    }

    private static void TestTerminalClientOpSeqResolution()
    {
        var grid = BuildFlatGrid(-6f, 6f);
        var topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, LoadCfg()) { TopologyEpoch = 1, LinkAlive = true };
        field.Initialize(0.4f, 160f);
        var auth = new SnowField(topo, LoadCfg()) { TopologyEpoch = 1 };
        auth.Initialize(0.4f, 160f);

        int idx1 = field.FindCover(new Vec2(-1.5f, 0.05f), 0.55f);
        int idx2 = field.FindCover(new Vec2(1.5f, 0.05f), 0.55f);
        float before1 = field.VisualTread(idx1);
        float before2 = field.VisualTread(idx2);

        // Stamp op1 at x=-1.5
        field.StampFootContinuous(new Vec2(-1.5f, 0.05f), new Vec2(-1.5f, 0.05f), new Vec2(-1.63f, 0.05f), new Vec2(-1.37f, 0.05f), 1f, 0.4f, 0.5f, 0.05f, predicted: true);
        uint op1 = field.LatestClientOpSeq;
        float pred1 = field.VisualTread(idx1);
        Require(pred1 < before1 - 0.005f, "Predicted footprint op1 did not depress snow");

        // Stamp op2 at x=+1.5 (newer ClientOpSeq)
        field.StampFootContinuous(new Vec2(1.5f, 0.05f), new Vec2(1.5f, 0.05f), new Vec2(1.37f, 0.05f), new Vec2(1.63f, 0.05f), 1f, 0.4f, 0.5f, 0.05f, predicted: true);
        uint op2 = field.LatestClientOpSeq;
        float pred2 = field.VisualTread(idx2);
        Require(op2 > op1 && pred2 < before2 - 0.005f, "Predicted footprint op2 did not depress snow");

        // 1. 15.0 seconds under live RTT 250-350ms (confirmedTick advances past 24, 96, 900 ticks!) WITHOUT acking op1/op2 -> MUST stay 100% held!
        uint tick = 0;
        for (int s = 0; s < 15 * 60; s++)
        {
            field.StepClientPredictionDecay(1f / 60f);
            if ((s + 1) % SnowJournal.Interval == 0)
            {
                tick += SnowJournal.Interval;
                field.Adopt(auth, smooth: true, confirmedTick: tick, lagSeconds: 0.30f, ackedClientOpSeq: null);
            }
        }
        Require(MathF.Abs(field.VisualTread(idx1) - pred1) < 0.0001f, "False rollback of op1 during 15s unacked high-RTT window!");
        Require(MathF.Abs(field.VisualTread(idx2) - pred2) < 0.0001f, "False rollback of op2 during 15s unacked high-RTT window!");

        // 2. Causal ACK strictly up to op1 -> clears ONLY op1, leaves op2 100% held!
        tick += SnowJournal.Interval;
        field.Adopt(auth, smooth: true, confirmedTick: tick, lagSeconds: 0.25f, ackedClientOpSeq: op1);
        Require(MathF.Abs(field.VisualTread(idx1) - before1) < 0.001f, "Causally acked/rejected op1 did not clear");
        Require(MathF.Abs(field.VisualTread(idx2) - pred2) < 0.0001f, "Unacked newer op2 must stay held when only op1 is acked");

        // 3. Explicit per-op RejectClientOp(op2) clears op2 cleanly
        int cleared = field.RejectClientOp(op2);
        Require(cleared > 0 && MathF.Abs(field.VisualTread(idx2) - before2) < 0.001f, "Explicit RejectClientOp(op2) did not clear op2");

        Console.WriteLine($"PASS TestTerminalClientOpSeqResolution (held 15.0s/{tick}t @300ms RTT, selective ack op1={op1}, explicit reject op2={op2}, totalRej={field.PredictionRejections})");
    }

    private static void TestRebuildInvarianceAndEpochTransition()
    {
        SnowRuntime.Stop();
        var cfg = LoadCfg();
        var g1 = BuildFlatGrid(-4f, 4f);
        Require(!SnowRuntime.Bind(cfg, g1, default), "Initial bind must report !sameLayout");
        uint epoch1 = SnowRuntime.TopologyEpoch;
        SnowField field1 = SnowRuntime.Field;
        SnowField target1 = SnowRuntime.ReplicaTarget;
        int idx = field1.FindCover(new Vec2(0f, 0.05f), 0.55f);
        field1.Carve(new Vec2(0f, 0.25f), 0.3f, 0.12f);
        float carved = field1.HTread[idx];

        var g2 = BuildFlatGrid(-4f, 4f);
        Require(SnowRuntime.Bind(cfg, g2, default), "Same LayoutHash must return sameLayout=true");
        Require(SnowRuntime.TopologyEpoch == epoch1 && ReferenceEquals(SnowRuntime.Field, field1) && ReferenceEquals(SnowRuntime.ReplicaTarget, target1),
            "Same LayoutHash rebuild must preserve epoch, Field and ReplicaTarget");
        Require(MathF.Abs(SnowRuntime.Field.HTread[idx] - carved) < 1e-6f, "Carved state must survive same-layout rebuild");
        Require(ReferenceEquals(SnowRuntime.Field.Grid, g2), "Dynamic grid must refresh to g2");

        var g3 = BuildFlatGrid(-4f, 6f, roofY: 3.0f, withGap: true);
        Require(!SnowRuntime.Bind(cfg, g3, default) && SnowRuntime.TopologyEpoch == epoch1 + 1,
            "Changed LayoutHash must increment TopologyEpoch");
        SnowRuntime.Stop();
        Console.WriteLine($"PASS TestRebuildInvarianceAndEpochTransition (epoch {epoch1} -> {epoch1 + 1})");
    }

    private static void TestMultiClientSnapshotCacheBound()
    {
        var cfg = LoadCfg();
        var topo = SnowTopology.Build(BuildFlatGrid(-4f, 4f));
        var field = new SnowField(topo, cfg) { TopologyEpoch = 1 };
        field.Initialize(0.4f, 160f);

        using var pub = new SnowPublisherSession(field, weatherEpoch: 1, topologyEpoch: 1, weatherSeed: 42, weatherRevision: 0, initialWindX: 3f);
        for (uint batch = 1; batch <= 5; batch++)
        {
            byte[] view = pub.Journal.FinishView().ToArray();
            pub.Audit.Publish(pub.Journal.Tick, view);
            uint tick = pub.Journal.Tick;
            byte[] full = null, latest = null;
            for (int peer = 0; peer < 16; peer++)
            {
                bool forceFull = (peer & 1) == 0;
                byte[] snap = pub.GetOrBuildSnapshot(tick, 42, forceFull);
                if (forceFull) { full ??= snap; Require(ReferenceEquals(full, snap), "Full cache mismatch"); }
                else { latest ??= snap; Require(ReferenceEquals(latest, snap), "Latest cache mismatch"); }
            }
            Require(!ReferenceEquals(full, latest), "Full and Latest must never collide");
            Require(pub.CacheEntries <= 2, $"Snapshot cache grew past 2 entries with 16 peers: {pub.CacheEntries}");
        }
        // Fail-fast guard when SnowField.Config is null
        bool threw = false;
        try { _ = new SnowPublisherSession(new SnowField(topo), 1, 1, 1, 0, 0); }
        catch (ArgumentException) { threw = true; }
        Require(threw, "SnowPublisherSession must reject null SnowField.Config with ArgumentException");

        Console.WriteLine("PASS TestMultiClientSnapshotCacheBound (16 peers, 5 ticks, cacheEntries<=2, null Config rejected)");
    }

    private static void TestSnowChaosOrderedReliableWithHoL()
    {
        var cfg = LoadCfg();
        var topo = SnowTopology.Build(BuildFlatGrid(-4f, 4f));
        var serverField = new SnowField(topo, cfg) { TopologyEpoch = 1 };
        var clientField = new SnowField(topo, cfg) { TopologyEpoch = 1 };
        serverField.Initialize(0.4f, 160f);
        clientField.Initialize(0.4f, 160f);

        var director = new WeatherDirector(cfg, 123);
        using var pub = new SnowPublisherSession(serverField, 1, 1, 123, director.Revision, 0f);
        var txLink = new SnowLink(1, 1);
        var rxLink = new SnowLink(1, 1);
        var replica = new SnowReplica(clientField);

        byte[] snap = pub.GetOrBuildSnapshot(pub.Journal.Tick, 123, forceFull: true);
        txLink.Enqueue(SnowMessage.Snapshot, pub.Journal.Tick, snap);

        var rng = new Random(9911);
        var wire = new List<(double ArriveAt, uint Seq, byte[] Bytes)>();
        var delivered = new Dictionary<uint, byte[]>();
        uint nextTx = 0, nextRx = 1;
        int rawSent = 0, rawDropped = 0, rawDuped = 0;
        double simTime = 0.0;

        void Pump(double now)
        {
            txLink.Refill();
            // Enforce same pacing as WeatherNetwork.EndSnowTick: max 1 reliable chunk/tick!
            byte[] pkt = txLink.Poll(now, ping: 120, remaining: SnowLink.Mtu, allowBulkBurst: false);
            if (pkt != null)
            {
                Require(pkt.Length <= SnowLink.Mtu, $"SnowLink packet exceeded MTU: {pkt.Length}");
                uint seq = ++nextTx;
                rawSent++;
                int attempts = 1;
                while (rng.NextDouble() < 0.25 && attempts < 10) { rawDropped++; attempts++; }
                double delay = (attempts - 1) * 0.14 + 0.05 + (rng.NextDouble() < 0.2 ? 0.75 : rng.NextDouble() * 0.12);
                wire.Add((now + delay, seq, pkt));
                if (rng.NextDouble() < 0.15) { rawDuped++; wire.Add((now + delay + 0.03, seq, pkt)); }
            }
            for (int i = wire.Count - 1; i >= 0; i--)
            {
                if (wire[i].ArriveAt > now) continue;
                delivered.TryAdd(wire[i].Seq, wire[i].Bytes);
                wire.RemoveAt(i);
            }
            while (delivered.Remove(nextRx, out byte[] bytes))
            {
                nextRx++;
                var r = new WireReader(bytes);
                var kind = (SnowMessage)r.U8();
                r.U32(); r.U32();
                uint tick = r.U32(), id = r.U32();
                byte[] assembled = rxLink.Receive(kind, tick, id, ref r);
                if (assembled == null) continue;
                txLink.Ack(id, now, 120);
                if (kind == SnowMessage.Snapshot) replica.Load(tick, 123, assembled);
                else if (kind == SnowMessage.Log)
                    while (replica.Loaded && !replica.Waiting && replica.Tick < tick)
                        replica.Advance(replica.Tick + SnowJournal.Interval, assembled, director, null, SnowJournal.Interval);
            }
        }

        for (int t = 1; t <= 60; t++)
        {
            double stepTime = pub.Journal.Tick % SnowJournal.Interval == 0 ? simTime : pub.Journal.TickTime + SnowJournal.Dt;
            simTime += SnowJournal.Dt;
            var gravW = SnowJournal.Sample(director, pub.Journal.TickTime);
            var stepW = SnowJournal.Sample(director, stepTime);
            serverField.StepGravity(in gravW, SnowJournal.Dt);
            pub.Journal.Gravity();
            if (t == 5) serverField.Carve(new Vec2(-1f, 0.25f), 0.35f, 0.15f);
            if (t == 18) serverField.StampFootContinuous(new Vec2(1f, 0.05f), new Vec2(1f, 0.05f), new Vec2(0.87f, 0.05f), new Vec2(1.13f, 0.05f), 1f, 0.4f, 0.5f, SnowJournal.Dt, predicted: false);
            if (t == 30) serverField.Carve(new Vec2(0f, 0.25f), 0.4f, 0.2f);
            pub.Journal.Atmosphere(simTime, false);
            serverField.StepWeather(in stepW, SnowJournal.Dt, Array.Empty<WeatherRect>());
            var completed = pub.Journal.FinishView();
            if (!completed.IsEmpty)
                txLink.Enqueue(SnowMessage.Log, pub.Journal.Tick, pub.Audit.Publish(pub.Journal.Tick, completed).Payload);
            Pump(simTime);
        }
        for (int k = 0; k < 250; k++) { simTime += 0.05; Pump(simTime); }

        Require(replica.Loaded && !replica.Waiting && replica.Tick == pub.Journal.Tick,
            $"Replica failed to converge (loaded={replica.Loaded}, waiting={replica.Waiting}, tick={replica.Tick}/{pub.Journal.Tick})");
        Require(replica.Confirmed.ComputeStateChecksum() == serverField.ComputeStateChecksum(),
            "Replica checksum mismatch after paced chaos simulation");

        Console.WriteLine($"PASS TestSnowChaosOrderedReliableWithHoL (ticks={replica.Tick}, sent={rawSent}, dropped={rawDropped}, duped={rawDuped}, checksum=MATCH)");
    }

    private static void TestDocNetChunkingAndWireCap()
    {
        Require(DocNet.ChunkPayloadBytes <= ChannelRegistry.MaxSingleWirePayloadBytes, "Chunk size exceeds safe wire limit");
        byte[] big = new byte[DocNet.MaxReplyBytes];
        new Random(7).NextBytes(big);
        var chunks = DocNet.SplitForWire(big, transferId: 99);
        Require(chunks.Count == 32, $"Expected 32 chunks for 512KiB, got {chunks.Count}");
        foreach (var ch in chunks)
            Require(ch.Length <= ChannelRegistry.MaxSingleWirePayloadBytes && ch.Length <= DocNet.ChunkPayloadBytes + 16,
                $"DocNet chunk exceeded safe wire cap: {ch.Length}");
#if SERVER
        DocNet.ClearOutgoingForTest();
        DocNet.EnqueueOutgoingForTest(big, transferId: 101);
        int drainedTick1 = DocNet.DrainOutgoingChunks(DocNet.MaxChunksPerTick, (_, _) => { });
        Require(drainedTick1 == DocNet.MaxChunksPerTick && DocNet.PendingOutgoingChunks == chunks.Count - DocNet.MaxChunksPerTick,
            $"DocNet server must pace <= {DocNet.MaxChunksPerTick} chunks/tick to prevent HoL blocking SnowLink");
        // Verify SnowLink can still transmit in the very same tick without starvation
        var snow = new SnowLink(1, 1, reliableTransport: true);
        snow.Enqueue(SnowMessage.Log, 12, new byte[400]);
        Require(snow.Poll(0.0, 100, SnowLink.ServerCap, allowBulkBurst: false) != null, "SnowLink must transmit alongside paced DocNet");
        DocNet.ClearOutgoingForTest();

        // FIFO invariant: a small reply for the same connection MUST NOT bypass queued chunks for that connection!
        var fakeConn = (NetworkConnection)RuntimeHelpers.GetUninitializedObject(typeof(LidgrenConnection));
        byte[] medium = new byte[4 * DocNet.ChunkPayloadBytes]; // 4 chunks
        new Random(11).NextBytes(medium);
        byte[] smallReply = new byte[] { 1, 2, 3, 4, 5, 6 };
        var wireOrder = new List<byte[]>();
        Require(DocNet.EnqueueOutgoingForTest(medium, transferId: 201, conn: fakeConn), "Medium transfer must enqueue");
        Require(DocNet.SendWithFifoForTest(fakeConn, smallReply, (_, data) => wireOrder.Add(data)),
            "Small reply behind pending chunks must enqueue cleanly");
        Require(wireOrder.Count == 0 && DocNet.PendingOutgoingChunks == 5,
            $"Small reply bypassed queued chunks! immediate={wireOrder.Count}, queued={DocNet.PendingOutgoingChunks}");
        while (DocNet.PendingOutgoingChunks > 0)
            DocNet.DrainOutgoingChunks(1, (_, data) => wireOrder.Add(data));
        Require(wireOrder.Count == 5 && wireOrder[4].AsSpan().SequenceEqual(smallReply),
            "Small reply must arrive strictly AFTER all 4 chunks of the preceding transfer (FIFO)");

        // Hard byte cap invariant: MaxOutgoingChunkBytes (2 MiB) prevents unbounded memory growth
        DocNet.ClearOutgoingForTest();
        int accepted = 0;
        for (uint tid = 1; tid <= 10; tid++)
        {
            if (DocNet.EnqueueOutgoingForTest(big, transferId: tid)) accepted++;
        }
        Require(accepted < 10 && DocNet.PendingOutgoingChunkBytes <= DocNet.MaxOutgoingChunkBytes,
            $"Outgoing byte cap bypassed: accepted={accepted}/10, bytes={DocNet.PendingOutgoingChunkBytes}/{DocNet.MaxOutgoingChunkBytes}");
        DocNet.ClearOutgoingForTest();
#else
        byte[] assembled = null;
        for (int i = 0; i < chunks.Count; i++)
            assembled = DocNet.TryReassembleChunk(chunks[i]);
        Require(assembled != null && assembled.AsSpan().SequenceEqual(big), "DocNet reassembled payload mismatch");

        // Malformed chunk counts (e.g. count=65535 or empty payload) must be rejected BEFORE allocation
        DocNet.ResetPendingChunksForTest();
        byte[] badCount = new byte[16];
        badCount[0] = DocNet.ChunkFrameMarker;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badCount.AsSpan(1, 4), 777u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(badCount.AsSpan(5, 2), 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(badCount.AsSpan(7, 2), ushort.MaxValue);
        Require(DocNet.TryReassembleChunk(badCount) == null && DocNet.PendingChunkCount == 0,
            "Malformed count=65535 chunk must be rejected without allocating pending entry");

        byte[] emptyPart = new byte[9];
        emptyPart[0] = DocNet.ChunkFrameMarker;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(emptyPart.AsSpan(1, 4), 778u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(emptyPart.AsSpan(5, 2), 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(emptyPart.AsSpan(7, 2), 2);
        Require(DocNet.TryReassembleChunk(emptyPart) == null && DocNet.PendingChunkCount == 0,
            "Empty-part chunk must be rejected");

        // Offline DocNet.Send must resolve callback terminally instead of leaking waiting entry
        bool resolved = false;
        DocError offlineErr = DocError.Ok;
        DocNet.Send(DocOp.Read, null, (err, _) => { resolved = true; offlineErr = err; });
        Require(resolved && offlineErr != DocError.Ok,
            $"Offline DocNet.Send must terminate callback immediately (resolved={resolved}, err={offlineErr})");

        // Verify TTL eviction frees orphaned partial transfers
        DocNet.ResetPendingChunksForTest();
        long t0 = Stopwatch.GetTimestamp();
        for (uint tid = 1; tid <= 8; tid++)
        {
            var partial = DocNet.SplitForWire(big, transferId: tid);
            Require(DocNet.TryReassembleChunk(partial[0], t0) == null, "Partial transfer must remain pending");
        }
        Require(DocNet.PendingChunkCount == 8, "Expected 8 pending incomplete transfers");
        var fresh = DocNet.SplitForWire(big, transferId: 500);
        long tAfterTtl = t0 + (long)((DocNet.PendingChunkTtlSec + 1.0) * Stopwatch.Frequency);
        DocNet.TryReassembleChunk(fresh[0], tAfterTtl);
        Require(DocNet.EvictedChunkTransfers == 8 && DocNet.PendingChunkCount == 1,
            $"Expected TTL eviction of 8 stale transfers, got evicted={DocNet.EvictedChunkTransfers} pending={DocNet.PendingChunkCount}");
        DocNet.ResetPendingChunksForTest();
#endif
        Console.WriteLine($"PASS TestDocNetChunkingAndWireCap (512KiB -> {chunks.Count} chunks, paced={DocNet.MaxChunksPerTick}/tick, FIFO+cap+malformed+TTL={DocNet.PendingChunkTtlSec}s)");
    }

    private static void TestSnowLinkReliableZeroDuplicateRetransmit()
    {
        var tx = new SnowLink(1, 1, reliableTransport: true);
        tx.Enqueue(SnowMessage.Snapshot, 12, new byte[4 * SnowLink.Chunk]);
        int sent = 0;
        double now = 0.0;
        for (int tick = 0; tick < 240; tick++) // 4.0 seconds with ZERO Acks!
        {
            now += 1.0 / 60.0;
            tx.Refill();
            var pkt = tx.Poll(now, ping: 300, remaining: SnowLink.ServerCap, allowBulkBurst: false);
            if (pkt != null) sent++;
        }
        Require(sent == 4, $"Expected exactly 4 unique sends with zero duplicate retransmits, got {sent}");
        Require(tx.Retries == 0 && tx.Loss == 0.0, $"Reliable SnowLink must have 0 retries and 0 false loss, got retries={tx.Retries} loss={tx.Loss}");
        tx.Ack(4, now + 0.3, 300);
        Require(tx.InFlightCount == 0 && tx.Backlog == 0, "Cumulative Ack(4) must drain all 4 in-flight chunks");
        Console.WriteLine($"PASS TestSnowLinkReliableZeroDuplicateRetransmit (sent={sent}/4, retries={tx.Retries}, loss={tx.Loss}, inFlightAfterAck={tx.InFlightCount})");
    }

    private static void TestSnowLinkWindowAndMemoryCaps()
    {
        // 1. In-flight window cap on reliable transport (24 chunks -> stops at MaxInFlightReliable=16 until Ack)
        var tx = new SnowLink(1, 1, reliableTransport: true);
        tx.Enqueue(SnowMessage.Snapshot, 12, new byte[24 * SnowLink.Chunk]);
        int sentBeforeAck = 0;
        double now = 0.0;
        for (int t = 0; t < 120; t++)
        {
            now += 1.0 / 60.0;
            tx.Refill();
            var p = tx.Poll(now, ping: 250, remaining: SnowLink.ServerCap, allowBulkBurst: false);
            if (p != null) sentBeforeAck++;
        }
        Require(sentBeforeAck == SnowLink.MaxInFlightReliable && tx.InFlightCount == SnowLink.MaxInFlightReliable,
            $"Expected in-flight window to cap at {SnowLink.MaxInFlightReliable}, sent={sentBeforeAck}, inFlight={tx.InFlightCount}");
        Require(tx.Retries == 0, "Window-capped reliable link must never emit duplicate retries");

        // Cumulative Ack(8) opens 8 slots -> remaining 8 chunks transmit
        tx.Ack(8, now + 0.25, 250);
        int sentAfterAck = 0;
        for (int t = 0; t < 60; t++)
        {
            now += 1.0 / 60.0;
            tx.Refill();
            var p = tx.Poll(now, ping: 250, remaining: SnowLink.ServerCap, allowBulkBurst: false);
            if (p != null) sentAfterAck++;
        }
        Require(sentAfterAck == 8 && tx.InFlightCount == 16 && tx.Retries == 0,
            $"Expected 8 remaining chunks after Ack(8), got sent={sentAfterAck}, inFlight={tx.InFlightCount}, retries={tx.Retries}");
        tx.Ack(24, now + 0.25, 250);
        Require(tx.InFlightCount == 0 && tx.Backlog == 0, "Cumulative Ack(24) must clear all in-flight chunks");

        // 2. Hard outbox byte cap (2 MiB) prevents unbounded memory growth
        var capped = new SnowLink(1, 1, reliableTransport: true);
        byte[] chunk = new byte[64 * 1024];
        for (int i = 0; i < 64; i++) // 4 MiB attempted
            capped.Enqueue(SnowMessage.Log, (uint)(i + 1) * 12, chunk);
        Require(capped.Overloaded && capped.OutboxBytes <= SnowLink.MaxOutboxBytes && capped.Backlog <= SnowLink.MaxOutboxPackets,
            $"SnowLink outbox exceeded cap or failed to signal overload: overloaded={capped.Overloaded}, bytes={capped.OutboxBytes}/{SnowLink.MaxOutboxBytes}, packets={capped.Backlog}/{SnowLink.MaxOutboxPackets}");

        Console.WriteLine($"PASS TestSnowLinkWindowAndMemoryCaps (window={SnowLink.MaxInFlightReliable}, retries=0, outboxCap={capped.OutboxBytes}/{SnowLink.MaxOutboxBytes}B)");
    }

    private static void TestPerChannelTransportMetrics()
    {
        TransportMetrics.Reset();
        TransportMetrics.RecordSent(1200, ChannelRegistry.WeatherChannel);
        TransportMetrics.RecordSent(800, ChannelRegistry.WeatherChannel);
        TransportMetrics.RecordReceived(450, ChannelRegistry.DocsChannel);
        TransportMetrics.RecordOversized(ChannelRegistry.DocsChannel);
        string report = TransportMetrics.FormatChannels();
        Require(report.Contains(ChannelRegistry.WeatherChannel) && report.Contains("tx=2"),
            $"Per-channel report missing weather tx count: {report}");
        Require(report.Contains(ChannelRegistry.DocsChannel) && report.Contains("rx=1") && report.Contains("drop=1"),
            $"Per-channel report missing docs rx/drop counts: {report}");
        TransportMetrics.Reset();
        Console.WriteLine("PASS TestPerChannelTransportMetrics (per-channel tx/rx/drop/Bps)");
    }

    private static void TestSnowProfileNoNarrowSpikesAndContinuousSlab()
    {
        var grid = BuildFlatGrid(-4f, 4f);
        var topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, LoadCfg()) { TopologyEpoch = 1 };
        field.Initialize(0.38f, 160f);

        int mid = field.FindCover(new Vec2(0f, 0.05f), 0.55f);
        var markDirty = typeof(SnowField).GetMethod("MarkDirty", BindingFlags.Instance | BindingFlags.NonPublic);
        Require(markDirty != null, "SnowField.MarkDirty not found");
        // Inject both a 1-node needle and a 2-node spike through the real solver dirty/slump queue
        field.HBack[mid] = field.HTread[mid] = 0.85f;
        field.PowderMass[mid] = field.NodeVolume(mid) * 160.0;
        markDirty.Invoke(field, new object[] { mid, false, true });
        field.HBack[mid + 8] = field.HTread[mid + 8] = 0.82f;
        field.PowderMass[mid + 8] = field.NodeVolume(mid + 8) * 160.0;
        markDirty.Invoke(field, new object[] { mid + 8, false, true });
        field.HBack[mid + 9] = field.HTread[mid + 9] = 0.82f;
        field.PowderMass[mid + 9] = field.NodeVolume(mid + 9) * 160.0;
        markDirty.Invoke(field, new object[] { mid + 9, false, true });
        for (int i = 0; i < 120; i++)
            field.StepGravity(new WeatherState { Wind = new Vec2(0, 0), Temperature = -10 }, 1f / 60f);

        int spikes1 = 0, spikes2 = 0;
        for (int c = 0; c < topo.Chains.Length; c++)
        {
            var ch = topo.Chains[c];
            for (int k = 1; k < ch.NodeCount - 1; k++)
            {
                int i = ch.NodeStart + k;
                float yL = topo.Nodes[i - 1].GroundY + field.Depth(i - 1);
                float yC = topo.Nodes[i].GroundY + field.Depth(i);
                float yR = topo.Nodes[i + 1].GroundY + field.Depth(i + 1);
                if (yC > MathF.Max(yL, yR) + 0.03f) spikes1++;
            }
            for (int k = 2; k < ch.NodeCount - 2; k++)
            {
                int i1 = ch.NodeStart + k, i2 = i1 + 1;
                float yL = topo.Nodes[i1 - 1].GroundY + field.Depth(i1 - 1);
                float y1 = topo.Nodes[i1].GroundY + field.Depth(i1);
                float y2 = topo.Nodes[i2].GroundY + field.Depth(i2);
                float yR = topo.Nodes[i2 + 1].GroundY + field.Depth(i2 + 1);
                if (MathF.Min(y1, y2) > MathF.Max(yL, yR) + 0.03f) spikes2++;
            }
        }
        Require(spikes1 == 0 && spikes2 == 0, $"Narrow spikes survived repose: 1-node={spikes1}, 2-node={spikes2}");

#if CLIENT
        var atlas = new SnowProfileAtlas(null);
        atlas.Bind(topo);
        atlas.SyncFromField(field);
        var mesh = new SnowChainMesh(null);
        mesh.Build(topo, atlas, field);
        var verts = mesh.CpuVertices;
        // Verify shared interior vertices share continuous EaveParams.w (slab depth)
        int slabJumps = 0;
        for (int q = 0; q + 1 < mesh.QuadCount; q++)
        {
            var rVert = verts[q * 4 + 2];
            var lNext = verts[(q + 1) * 4 + 0];
            if (MathF.Abs(rVert.Position.X - lNext.Position.X) < 1e-4f &&
                MathF.Abs(rVert.EaveParams.W - lNext.EaveParams.W) > 1e-4f)
                slabJumps++;
        }
        Require(slabJumps == 0, $"Discontinuous slab depth jumps across shared seam vertices: {slabJumps}");
        mesh.Dispose();
        atlas.Dispose();
#endif
        Console.WriteLine($"PASS TestSnowProfileNoNarrowSpikesAndContinuousSlab (spikes1={spikes1}, spikes2={spikes2})");
    }

    private static void TestDisconnectAndShovelGating()
    {
#if SERVER
        var receiveSnow = typeof(WeatherNetwork).GetMethod("ReceiveSnow", BindingFlags.Static | BindingFlags.NonPublic);
        WeatherNetwork.RetirePublisher();
        WeatherNetwork.EndSnowTick();
        var link = new SnowLink(1, 1);
        var del = (VostokNet.SpanReceived)Delegate.CreateDelegate(typeof(VostokNet.SpanReceived), receiveSnow);
        foreach (var kind in new[] { SnowMessage.Ready, SnowMessage.Ack, SnowMessage.Reset, SnowMessage.Nack })
        {
            var w = link.Header(kind, 12, 1);
            if (kind == SnowMessage.Nack) { w.U8(0); w.Raw(new byte[8]); }
            del(null, 1u, 1u, w.Span);
        }
        Require(!WeatherNetwork.HasWeatherReadyPeers(), "No peers should be weather-ready when idle");
        VostokSnowShovel.ShovelNet.Reset();
        VostokSnowShovel.ShovelNet.Flush();
        Require(VostokSnowShovel.ShovelNet.SentPackets == 0, "ShovelNet must not send when no peers are weather-ready");
#endif
        Console.WriteLine("PASS TestDisconnectAndShovelGating");
    }

    private static void TestHarmonyTargets()
    {
        var targets = new List<(string Label, MethodBase Method)>
        {
            ("World.Step(float)", AccessTools.Method(typeof(World), nameof(World.Step), new[] { typeof(float) })),
            ("Character.ApplyMovementLimits", AccessTools.Method(typeof(Character), nameof(Character.ApplyMovementLimits), new[] { typeof(Microsoft.Xna.Framework.Vector2), typeof(float) })),
            ("Ragdoll.ApplyImpact", AccessTools.Method(typeof(Ragdoll), "ApplyImpact")),
            ("Submarine.CheckVisibility", AccessTools.Method(typeof(Submarine), nameof(Submarine.CheckVisibility))),
            ("Structure.UpdateSections", AccessTools.Method(typeof(Structure), "UpdateSections")),
            ("Hull.Remove()", AccessTools.Method(typeof(Hull), nameof(Hull.Remove), Type.EmptyTypes)),
            ("Structure.Remove()", AccessTools.Method(typeof(Structure), nameof(Structure.Remove), Type.EmptyTypes)),
            ("Door.SetState", AccessTools.Method(typeof(Barotrauma.Items.Components.Door), "SetState", new[] { typeof(bool), typeof(bool), typeof(bool), typeof(bool) })),
#if CLIENT
            ("GameMain.Update(GameTime)", AccessTools.Method(typeof(GameMain), "Update", new[] { typeof(GameTime) })),
            ("GameMain.Draw(GameTime)", AccessTools.Method(typeof(GameMain), "Draw", new[] { typeof(GameTime) })),
            ("GameScreen.Update(double)", AccessTools.Method(typeof(GameScreen), nameof(GameScreen.Update), new[] { typeof(double) })),
            ("GameScreen.DrawMap", AccessTools.Method(typeof(GameScreen), nameof(GameScreen.DrawMap))),
            ("GUI.Draw(Camera, SpriteBatch)", AccessTools.Method(typeof(GUI), nameof(GUI.Draw), new[] { typeof(Camera), typeof(SpriteBatch) })),
            ("Character.ControlLocalPlayer", AccessTools.Method(typeof(Character), "ControlLocalPlayer", new[] { typeof(float), typeof(Camera), typeof(bool) })),
            ("PluginData.ClientRead", AccessTools.Method(typeof(PluginData), nameof(PluginData.ClientRead), new[] { typeof(IReadMessage) })),
            ("GameClient.Update(float)", AccessTools.Method(typeof(GameClient), nameof(GameClient.Update), new[] { typeof(float) })),
            ("GameClient.OnConnectionInitializationComplete()", AccessTools.Method(typeof(GameClient), "OnConnectionInitializationComplete", Type.EmptyTypes)),
            ("GameClient.OnClientPeerDisconnect", AccessTools.Method(typeof(GameClient), "OnClientPeerDisconnect", new[] { typeof(PeerDisconnectPacket) })),
#else
            ("GameServer.Update(float)", AccessTools.Method(typeof(GameServer), nameof(GameServer.Update), new[] { typeof(float) })),
            ("PluginData.ServerRead", AccessTools.Method(typeof(PluginData), nameof(PluginData.ServerRead), new[] { typeof(IReadMessage), typeof(Client) })),
#endif
        };
        foreach (var (label, m) in targets)
            Require(m != null, $"Harmony target missing: {label}");
        Console.WriteLine($"PASS TestHarmonyTargets ({targets.Count}/{targets.Count} resolved)");
    }

#if SERVER
    private static void TestServerHandshakeEnforcementAndLegacyGrace()
    {
        var conn = (NetworkConnection)RuntimeHelpers.GetUninitializedObject(typeof(LidgrenConnection));
        long t0 = Stopwatch.GetTimestamp();
        Require(!VostokNet.IsPeerProtocolRejected(conn), "Fresh peer must not be rejected");
        Require(VostokNet.CheckPeerHandshakeOnGameplay(null, conn, t0), "First gameplay packet within grace window must pass");
        Require(VostokNet.CheckPeerHandshakeOnGameplay(null, conn, t0 + Stopwatch.Frequency * 3), "Packet at +3s within 5s grace window must pass");
        Require(!VostokNet.CheckPeerHandshakeOnGameplay(null, conn, t0 + Stopwatch.Frequency * 6),
            "Legacy peer with no HandshakeHello after 5s grace MUST be rejected");
        Require(VostokNet.IsPeerProtocolRejected(conn), "Rejected legacy peer must remain blocked for all subsequent sends/receives");
        Console.WriteLine("PASS TestServerHandshakeEnforcementAndLegacyGrace (grace<=5s, reject>5s, sticky block)");
    }
#endif

#if CLIENT
    private static void TestSteamP2PNullSenderAndRoundFence()
    {
        var matchMethod = typeof(VostokNet).GetMethod("MatchesSessionSender", BindingFlags.Static | BindingFlags.NonPublic);
        Require(matchMethod != null, "VostokNet.MatchesSessionSender missing");
        var joinedType = typeof(VostokNet).GetNestedType("JoinedPeer", BindingFlags.NonPublic);
        Require(joinedType != null, "VostokNet.JoinedPeer missing");

        var connA = (NetworkConnection)RuntimeHelpers.GetUninitializedObject(typeof(LidgrenConnection));
        var connB = (NetworkConnection)RuntimeHelpers.GetUninitializedObject(typeof(LidgrenConnection));
        var p2pPeer = (ClientPeer)RuntimeHelpers.GetUninitializedObject(typeof(P2PClientPeer));
        var lidgrenPeer = (ClientPeer)RuntimeHelpers.GetUninitializedObject(typeof(LidgrenClientPeer));

        object MakeJoined(ClientPeer peer, NetworkConnection conn)
        {
            object j = RuntimeHelpers.GetUninitializedObject(joinedType);
            joinedType.GetField("Peer", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).SetValue(j, peer);
            joinedType.GetField("Connection", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).SetValue(j, conn);
            return j;
        }

        object p2pSession = MakeJoined(p2pPeer, connA);
        object lidgrenSession = MakeJoined(lidgrenPeer, connA);

        Require((bool)matchMethod.Invoke(null, new object[] { null, p2pSession }),
            "P2PClientPeer MUST accept defragmented S->C packets with Sender == null");
        Require(!(bool)matchMethod.Invoke(null, new object[] { null, lidgrenSession }),
            "LidgrenClientPeer MUST reject packets with Sender == null");
        Require(!(bool)matchMethod.Invoke(null, new object[] { connB, p2pSession }),
            "P2PClientPeer MUST reject packets with mismatched non-null Sender");
        Require((bool)matchMethod.Invoke(null, new object[] { connA, lidgrenSession }),
            "LidgrenClientPeer must accept matching Sender");

        // Verify ClientJoin round fence via real VostokNet.RoundTransitionStarting / RoundEnded:
        // StartingRound -> RoundTransitionStarting(1) does NOT drop held incoming-round packets,
        // while RoundEnded() DOES increment RoundRevision and fence ended-round packets.
        var ctxField = typeof(VostokNet).GetField("activeContext", BindingFlags.Static | BindingFlags.NonPublic);
        var ctxType = typeof(VostokNet).GetNestedType("MountedContext", BindingFlags.NonPublic);
        object prevCtx = ctxField.GetValue(null);
        try
        {
            object tmpCtx = Activator.CreateInstance(ctxType, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new object[] { 123u, null }, null);
            var join = (VostokNet.ClientJoin)ctxType.GetField("Join", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).GetValue(tmpCtx);
            ctxField.SetValue(null, tmpCtx);

            var inbox = new JoinInbox();
            var m = new WriteOnlyMessage(); m.WriteUInt32(0x12345678u);
            var r = new BoundedReadMessage(); r.Reset(m.Buffer, m.LengthBits, null);
            int revBefore = join.RoundRevision;
            inbox.Hold(r, 0, 4, ChannelRouter.RouteSnapshot.Empty, VostokNetHeader.ModServerBytes,
                VostokNetProtocol.HashChannel(ChannelRegistry.WeatherChannel), round: revBefore, RoundScope.ActiveRound, requiresRound: true);

            // RoundActive is false -> RoundTransitionStarting must NOT bump RoundRevision
            VostokNet.RoundTransitionStarting(1);
            Require(join.RoundRevision == revBefore && join.RoundActive,
                "RoundTransitionStarting while !RoundActive must preserve RoundRevision and mark RoundActive");
            inbox.Expire(Stopwatch.GetTimestamp(), round: join.RoundRevision);
            Require(inbox.Count == 1, "Incoming-round packet held during StartingRound must survive RoundTransitionStarting");

            // RoundEnded() MUST clear RoundActive, bump RoundRevision, and fence stale packet
            VostokNet.RoundEnded();
            Require(!join.RoundActive && join.RoundRevision == revBefore + 1, "RoundEnded must increment RoundRevision");
            inbox.Expire(Stopwatch.GetTimestamp(), round: join.RoundRevision);
            Require(inbox.Count == 0 && inbox.Dropped == 1, "Stale ActiveRound packet must be fenced after RoundEnded");
            join.Close();
        }
        finally
        {
            ctxField.SetValue(null, prevCtx);
        }

        Console.WriteLine("PASS TestSteamP2PNullSenderAndRoundFence (P2P null Sender accepted, Lidgren null rejected, round fence verified)");
    }

    private static void TestPeopleClientOfflineTerminalFail()
    {
        Vostok.People.PeopleClient.Forget();
        Vostok.People.PeopleClient.Delete(42);
        Require(!Vostok.People.PeopleClient.Waiting, "Offline PeopleClient mutation must resolve terminally instead of hanging in pending");
        Console.WriteLine("PASS TestPeopleClientOfflineTerminalFail (offline mutation resolved terminally)");
    }

    private static void TestJoinInboxRoundScope()
    {
        var inbox = new JoinInbox();
        var routes = ChannelRouter.RouteSnapshot.Empty;
        var m1 = new WriteOnlyMessage(); m1.WriteUInt32(0x11223344u);
        var m2 = new WriteOnlyMessage(); m2.WriteUInt32(0x55667788u);
        var r1 = new BoundedReadMessage(); r1.Reset(m1.Buffer, m1.LengthBits, null);
        var r2 = new BoundedReadMessage(); r2.Reset(m2.Buffer, m2.LengthBits, null);

        inbox.Hold(r1, 0, 4, routes, VostokNetHeader.ModServerBytes, VostokNetProtocol.HashChannel(ChannelRegistry.PeopleChannel), round: 1, RoundScope.Session);
        inbox.Hold(r2, 0, 4, routes, VostokNetHeader.ModServerBytes, VostokNetProtocol.HashChannel(ChannelRegistry.WeatherChannel), round: 1, RoundScope.ActiveRound);

        inbox.Expire(Stopwatch.GetTimestamp(), round: 2);
        Require(inbox.Count == 2, "Session packet at head must survive round change");
        using (var pkt = inbox.Take()) Require(pkt.Scope == RoundScope.Session, "Expected Session packet first");
        inbox.Expire(Stopwatch.GetTimestamp(), round: 2);
        Require(inbox.Count == 0 && inbox.Dropped == 1, "ActiveRound packet from stale round must expire");
        Console.WriteLine("PASS TestJoinInboxRoundScope");
    }

    private static BoundedReadMessage DeferredWord(NetworkConnection sender, uint value)
    {
        var m = new WriteOnlyMessage();
        m.WriteRangedInteger((int)VostokNetHeader.ModWord, VostokNetProtocol.MinHeader, VostokNetProtocol.MaxHeader);
        m.WriteUInt16(VostokNetProtocol.HashChannel("join.test.word"));
        m.WriteUInt32(value);
        var r = new BoundedReadMessage();
        r.Reset(m.Buffer, m.LengthBits, sender);
        return r;
    }

    private static void WithBoundClient(Action<GameClient, VostokNet.ClientJoin, VostokNet.JoinedPeer> check)
    {
        var previousClient = GameMain.Client;
        var previousThread = GameMain.MainThread;
        var join = new VostokNet.ClientJoin();
        try
        {
            GameMain.MainThread = System.Threading.Thread.CurrentThread;
            var client = (GameClient)RuntimeHelpers.GetUninitializedObject(typeof(GameClient));
            var peer = (LidgrenClientPeer)RuntimeHelpers.GetUninitializedObject(typeof(LidgrenClientPeer));
            peer.isActive = true;
            peer.ContentPackageOrderReceived = true;
            peer.ServerConnection = new PipeConnection(Option.None);
            client.ClientPeer = peer;
            client.connected = true;
            GameMain.Client = client;
            VostokNet.JoinedPeer session = join.Observe(client)
                ?? throw new InvalidOperationException("test client did not establish the production binding");
            Require(session.Current && ReferenceEquals(session.Connection, peer.ServerConnection), "native peer/connection identity");
            check(client, join, session);
        }
        finally
        {
            join.Close();
            GameMain.Client = previousClient;
            GameMain.MainThread = previousThread;
        }
    }

    private static void TestOffThreadInboxLimitsAndClose()
    {
        WithBoundClient((_, join, session) =>
        {
            TransportMetrics.Reset();
            join.EnqueueOffThread(DeferredWord(null, 1));
            join.EnqueueOffThread(DeferredWord(new PipeConnection(Option.None), 2));
            Require(!join.HasOffThreadPending, "null and unbound Lidgren senders must not be queued");
            join.EnqueueOffThread(DeferredWord(session.Connection, 3));
            Require(join.HasOffThreadPending, "bound packet must be visible to the main thread guard");
            for (int i = 0; i < VostokNet.ClientJoin.OffThreadLimit + 10; i++)
                join.EnqueueOffThread(DeferredWord(session.Connection, (uint)i));
            string stats = TransportMetrics.FormatSummary(0);
            Require(stats.Contains($"offQ {VostokNet.ClientJoin.OffThreadLimit} offDrop 13 "), $"wrong admission rate: {stats}");
            join.Close();
            Require(!join.HasOffThreadPending, "Close must clear deferred ingress");
        });
        Console.WriteLine("PASS bound deferred ingress: null/unbound rejected, exact limit and close");
    }

    private static void TestIntroDirectorClientFsmTransitions()
    {
        var recv = typeof(IntroDirectorClient).GetMethod("ReceiveSnapshot", BindingFlags.Static | BindingFlags.NonPublic);
        var skip = typeof(IntroDirectorClient).GetMethod("GracefulSkip", BindingFlags.Static | BindingFlags.NonPublic);
        var onStation = typeof(IntroDirectorServer).GetProperty("OnStation", BindingFlags.Static | BindingFlags.NonPublic);
        Require(recv != null && skip != null, "IntroDirectorClient internals missing");

        IntroDirectorClient.Reset();
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Idle, "Must start Idle");

        // Transition into Done via GracefulSkip and verify reason & counter increment
        int prevSkips = IntroDirectorClient.GracefulSkipCount;
        skip.Invoke(null, new object[] { "unit test timeout" });
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Done, "GracefulSkip must transition to Done");
        Require(IntroDirectorClient.GracefulSkipCount == prevSkips + 1, "GracefulSkipCount must increment");
        Require(IntroDirectorClient.SkipReason == "unit test timeout", "SkipReason must record cause");

        // Verify IntroReadiness constants are ordered properly (no hidden 6.0s/4.5s race)
        Require(IntroReadiness.BindTimeoutSec >= 10f && IntroReadiness.FirstSnapshotSafetyTimeoutSec >= 10f,
            "Intro safety timeouts must not prematurely abort slow clients");
        Require(IntroReadiness.ReadyToStart(2.0f, 0, 2, true) == BoardingStep.Wait, "Unready crew must wait");
        Require(IntroReadiness.ReadyToStart(2.0f, 2, 2, true) == BoardingStep.Try, "All ready crew must proceed immediately");
        Require(IntroReadiness.ReadyToStart(IntroReadiness.ExpireSec + 1f, 0, 2, false) == BoardingStep.Expired, "Past expire must expire");

        // Full monotonic epoch FSM verification through real IntroWire serialization:
        // Idle -> Preparing(e=10) -> Playing(e=10) -> Completed(e=10 -> Done) -> stale e=9 REJECTED -> e=10 Playing REJECTED -> e=11 Preparing ACCEPTED!
        IntroDirectorClient.Reset();
        var w = new WireWriter(IntroWire.MaximumPacket);
        var snap = new IntroSnapshot
        {
            Epoch = 10,
            Sequence = 1,
            State = IntroState.Preparing,
            Seed = 42,
            ElapsedSec = 0.2f,
            ReadyCount = 1,
            TotalCount = 2,
            Actors = Array.Empty<IntroStride>()
        };
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 1);
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Preparing,
            $"Expected Preparing for epoch 10, got {IntroDirectorClient.Phase}");

        snap.Sequence = 2; snap.State = IntroState.ApproachFlare; snap.ElapsedSec = 1.5f;
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 1);
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Playing,
            $"Expected Playing for epoch 10 ApproachFlare, got {IntroDirectorClient.Phase}");

        snap.Sequence = 3; snap.State = IntroState.Completed; snap.ElapsedSec = 10.0f;
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 1);
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Done,
            $"Expected Done after Completed, got {IntroDirectorClient.Phase}");

        // Out-of-order / regressive epoch 9 packet MUST be rejected and NEVER resurrect Playing!
        snap.Epoch = 9; snap.Sequence = 99; snap.State = IntroState.ApproachFlare;
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 1);
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Done,
            $"Regressive stale epoch 9 resurrected Done phase into {IntroDirectorClient.Phase}!");

        // Same-epoch (10) replayed Playing packet MUST NOT resurrect Done!
        snap.Epoch = 10; snap.Sequence = 100; snap.State = IntroState.ApproachFlare;
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 1);
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Done,
            $"Same-epoch replay resurrected Done phase into {IntroDirectorClient.Phase}!");

        // Strictly newer epoch 11 MUST cleanly supersede Done!
        snap.Epoch = 11; snap.Sequence = 1; snap.State = IntroState.Preparing; snap.ElapsedSec = 0f;
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 1);
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Preparing,
            $"Strictly newer epoch 11 failed to supersede Done (phase={IntroDirectorClient.Phase})");

        IntroDirectorClient.Reset();
        Console.WriteLine("PASS TestIntroDirectorClientFsmTransitions (Idle -> Preparing -> Playing -> Done -> reject e-1/e -> accept e+1)");
    }

    private static void TestDocNetSilentCleanupAndNullChunk()
    {
        Require(DocNet.TryReassembleChunk(null) == null, "TryReassembleChunk(null) must return null");
        DocNet.ResetPendingChunksForTest();
        byte[] big = new byte[2 * DocNet.ChunkPayloadBytes + 64];
        new Random(31).NextBytes(big);
        var parts = DocNet.SplitForWire(big, transferId: 901);
        long t0 = Stopwatch.GetTimestamp();
        Require(DocNet.TryReassembleChunk(parts[0], t0) == null && DocNet.PendingChunkCount == 1,
            "Partial transfer chunk 0 must be held in pendingChunks");
        long tBeforeTtl = t0 + (long)((DocNet.PendingChunkTtlSec - 1.0) * Stopwatch.Frequency);
        DocNet.PruneExpiredChunksForTest(tBeforeTtl);
        Require(DocNet.PendingChunkCount == 1 && DocNet.EvictedChunkTransfers == 0,
            "Pending chunk must survive before TTL expires");
        // Zero new incoming packets: silent timer-driven prune MUST reclaim memory.
        long tAfterTtl = t0 + (long)((DocNet.PendingChunkTtlSec + 1.0) * Stopwatch.Frequency);
        DocNet.PruneExpiredChunksForTest(tAfterTtl);
        Require(DocNet.PendingChunkCount == 0 && DocNet.EvictedChunkTransfers == 1,
            $"Silent TTL prune failed (pending={DocNet.PendingChunkCount}, evicted={DocNet.EvictedChunkTransfers})");
        DocNet.ResetPendingChunksForTest();
        Console.WriteLine("PASS TestDocNetSilentCleanupAndNullChunk (null safe + silent TTL prune with 0 new packets)");
    }

    private static void TestClientJoinDisconnectClearsOffThread()
    {
        WithBoundClient((client, join, session) =>
        {
            var old = DeferredWord(session.Connection, 1);
            join.EnqueueOffThread(old);
            Require(join.HasOffThreadPending, "a bound receipt must be pending before disconnect");
            join.Disconnect(session);
            Require(!join.HasOffThreadPending && join.Current == null && session.Inbox.Count == 0,
                "disconnect must clear both queues before reconnect");
            client.ClientPeer.ServerConnection = new PipeConnection(Option.None);
            var next = join.Observe(client);
            Require(next != null && !ReferenceEquals(next, session), "replacement peer connection must be bound");
            join.EnqueueOffThread(old);
            Require(!join.HasOffThreadPending, "a receipt from the disconnected connection must not join the new queue");
            join.EnqueueOffThread(DeferredWord(next.Connection, 2));
            Require(join.HasOffThreadPending, "new connection admits its own receipt");
        });
        Console.WriteLine("PASS deferred ingress discarded on disconnect and old receipts remain unbound");
    }

    private static void TestIntroLateJoinAndReorderResilience()
    {
        var phaseField = typeof(IntroDirectorClient).GetField("phase", BindingFlags.Static | BindingFlags.NonPublic);
        var roundField = typeof(IntroDirectorClient).GetField("boundRoundGeneration", BindingFlags.Static | BindingFlags.NonPublic);
        var epochField = typeof(IntroDirectorClient).GetField("boundEpoch", BindingFlags.Static | BindingFlags.NonPublic);
        Require(phaseField != null && roundField != null && epochField != null, "IntroDirectorClient state fields missing");

        var w = new WireWriter(IntroWire.MaximumPacket);
        // 1. Late-join directly into Completed round from WaitingForServer -> Done without camera lock
        IntroDirectorClient.Reset();
        roundField.SetValue(null, 1UL);
        phaseField.SetValue(null, IntroDirectorClient.ClientPhase.WaitingForServer);
        var snap = new IntroSnapshot
        {
            Epoch = 5,
            Sequence = 12,
            State = IntroState.Completed,
            Seed = 99,
            ElapsedSec = 25f,
            ReadyCount = 2,
            TotalCount = 2,
            Actors = Array.Empty<IntroStride>()
        };
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 1UL);
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Done &&
                !IntroDirectorClient.IsCameraActive && !IntroDirectorClient.BlocksInput,
            $"Late-join Completed must transition straight to Done without locking camera (phase={IntroDirectorClient.Phase})");

        // 2. Pre-snapshot GracefulSkip (boundEpoch == 0, same roundGen == 1): reject late ApproachFlare, accept new roundGen == 2
        IntroDirectorClient.Reset();
        roundField.SetValue(null, 1UL);
        epochField.SetValue(null, 0u);
        phaseField.SetValue(null, IntroDirectorClient.ClientPhase.Done);
        snap = new IntroSnapshot
        {
            Epoch = 3,
            Sequence = 5,
            State = IntroState.ApproachFlare,
            Seed = 7,
            ElapsedSec = 3.0f,
            ReadyCount = 1,
            TotalCount = 1,
            Actors = Array.Empty<IntroStride>()
        };
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 1UL);
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Done,
            "Late mid-intro ApproachFlare after pre-snapshot GracefulSkip must NOT hijack camera");

        snap.Epoch = 1; snap.Sequence = 1; snap.State = IntroState.Preparing; snap.ElapsedSec = 0f;
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 2UL);
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Preparing,
            "New roundGen == 2 must supersede prior GracefulSkip");

        // 3. Reordering / duplicates / regression / Idle skip
        IntroDirectorClient.Reset();
        snap = new IntroSnapshot
        {
            Epoch = 7,
            Sequence = 2,
            State = IntroState.Preparing,
            ReadyCount = 2,
            TotalCount = 3,
            Actors = Array.Empty<IntroStride>()
        };
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 3UL);
        // Older seq=1 ignored
        snap.Sequence = 1; snap.State = IntroState.Preparing; snap.ReadyCount = 1;
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 3UL);
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Preparing, "Older seq must stay Preparing");
        // Advance to ApproachFlare (seq=3)
        snap.Sequence = 3; snap.State = IntroState.ApproachFlare; snap.ElapsedSec = 1.0f;
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 3UL);
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Playing, "ApproachFlare must enter Playing");
        // Duplicate seq=3 and regressive Preparing seq=4 ignored
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 3UL);
        snap.Sequence = 4; snap.State = IntroState.Preparing;
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 3UL);
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Playing,
            "Duplicate or regressive Preparing must not leave Playing");
        // Server Idle while Playing -> GracefulSkip("server idle") -> Done
        snap.Sequence = 5; snap.State = IntroState.Idle;
        IntroWire.WriteSnapshot(w, in snap);
        IntroDirectorClient.ReceiveSnapshotForTest(w.Span, onStation: true, roundGen: 3UL);
        Require(IntroDirectorClient.Phase == IntroDirectorClient.ClientPhase.Done && IntroDirectorClient.SkipReason == "server idle",
            $"Server Idle must skip Playing intro (phase={IntroDirectorClient.Phase}, reason={IntroDirectorClient.SkipReason})");

        IntroDirectorClient.Reset();
        Console.WriteLine("PASS TestIntroLateJoinAndReorderResilience (late Completed, pre-snap skip guard, reorder/dup/Idle skip)");
    }
#endif

    private static void TestIntroReadinessBarrierAndDisconnect()
    {
        // Normal 1-client join
        Require(IntroReadiness.ReadyToStart(0.5f, 0, 1, true) == BoardingStep.Wait, "1/1 unready must wait");
        Require(IntroReadiness.ReadyToStart(0.5f, 1, 1, true) == BoardingStep.Try, "1/1 ready must proceed immediately");

        // 4 clients: 1 slow client delays until BarrierTimeoutSec, then proceeds
        Require(IntroReadiness.ReadyToStart(IntroReadiness.BarrierTimeoutSec - 0.1f, 3, 4, true) == BoardingStep.Wait,
            "3/4 ready before BarrierTimeoutSec must wait");
        Require(IntroReadiness.ReadyToStart(IntroReadiness.BarrierTimeoutSec, 3, 4, true) == BoardingStep.Try,
            "3/4 ready at BarrierTimeoutSec must proceed");

        // Slow client disconnects mid-handshake -> total drops 4 -> 3 -> immediate Try
        Require(IntroReadiness.ReadyToStart(1.5f, 3, 3, true) == BoardingStep.Try,
            "Disconnect of slow client (3/3 remaining ready) must proceed immediately");

        // 0 ready with crew & airframe ready -> HardFallbackSec
        Require(IntroReadiness.ReadyToStart(IntroReadiness.HardFallbackSec - 0.1f, 0, 2, true) == BoardingStep.Wait,
            "0/2 ready before HardFallbackSec must wait");
        Require(IntroReadiness.ReadyToStart(IntroReadiness.HardFallbackSec, 0, 2, true) == BoardingStep.Try,
            "0/2 ready at HardFallbackSec must proceed");

        // Missing crew/airframe -> Wait until ExpireSec, then Expired
        Require(IntroReadiness.ReadyToStart(IntroReadiness.HardFallbackSec + 1f, 2, 2, false) == BoardingStep.Wait,
            "Without crew/airframe must wait past HardFallbackSec");
        Require(IntroReadiness.ReadyToStart(IntroReadiness.ExpireSec + 0.1f, 2, 2, false) == BoardingStep.Expired,
            "Without crew/airframe past ExpireSec must expire");
        Console.WriteLine("PASS TestIntroReadinessBarrierAndDisconnect (1p, 3/4 barrier, slow disconnect, hard fallback, expire)");
    }

    private static void TestSnowMultiPeerSlowAndStalledIsolation()
    {
        var cfg = LoadCfg();
        var topo = SnowTopology.Build(BuildFlatGrid(-4f, 4f));
        var serverField = new SnowField(topo, cfg) { TopologyEpoch = 1 };
        serverField.Initialize(0.4f, 160f);
        var director = new WeatherDirector(cfg, 321);
        using var pub = new SnowPublisherSession(serverField, 1, 1, 321, director.Revision, 0f);

        // Peer 0: fast (30ms), Peer 1: slow (350ms), Peer 2: stalled (never ACKs)
        var tx = new[] { new SnowLink(1, 1), new SnowLink(1, 1), new SnowLink(1, 1) };
        var rx = new[] { new SnowLink(1, 1), new SnowLink(1, 1), new SnowLink(1, 1) };
        var clientFields = new[]
        {
            new SnowField(topo, cfg) { TopologyEpoch = 1 },
            new SnowField(topo, cfg) { TopologyEpoch = 1 }
        };
        var replicas = new[] { new SnowReplica(clientFields[0]), new SnowReplica(clientFields[1]) };
        var queues = new[] { new Queue<(double At, byte[] Data)>(), new Queue<(double At, byte[] Data)>() };
        double[] latency = { 0.03, 0.35 };

        byte[] initialSnap = pub.GetOrBuildSnapshot(pub.Journal.Tick, 321, forceFull: true);
        for (int p = 0; p < 3; p++) tx[p].Enqueue(SnowMessage.Snapshot, pub.Journal.Tick, initialSnap);

        void PumpPeer(int p, double now)
        {
            tx[p].Refill();
            byte[] pkt = tx[p].Poll(now, p == 1 ? 350 : 30, SnowLink.ServerCap, allowBulkBurst: false);
            if (pkt != null)
            {
                if (p < 2) queues[p].Enqueue((now + latency[p], pkt));
                // p == 2 drops all ACKs and simulates stalled client
            }
            if (p >= 2) return;
            while (queues[p].TryPeek(out var item) && item.At <= now)
            {
                queues[p].Dequeue();
                var r = new WireReader(item.Data);
                var kind = (SnowMessage)r.U8();
                r.U32(); r.U32();
                uint tick = r.U32(), id = r.U32();
                byte[] assembled = rx[p].Receive(kind, tick, id, ref r, now);
                if (assembled == null) continue;
                tx[p].Ack(id, now, p == 1 ? 350 : 30);
                if (kind == SnowMessage.Snapshot) replicas[p].Load(tick, 321, assembled);
                else if (kind == SnowMessage.Log)
                    while (replicas[p].Loaded && !replicas[p].Waiting && replicas[p].Tick < tick)
                        replicas[p].Advance(replicas[p].Tick + SnowJournal.Interval, assembled, director, null, SnowJournal.Interval);
            }
        }

        double simTime = 0.0;
        SnowReplica lateReplica = null;
        SnowLink lateTx = null, lateRx = null;
        uint lateJoinTick = 0;
        for (int t = 1; t <= 48; t++)
        {
            simTime += SnowJournal.Dt;
            pub.Journal.Atmosphere(simTime, false);
            var stepW = SnowJournal.Sample(director, pub.Journal.TickTime);
            serverField.StepWeather(in stepW, SnowJournal.Dt, Array.Empty<WeatherRect>());
            serverField.StepGravity(in stepW, SnowJournal.Dt);
            pub.Journal.Gravity();
            if (t == 8) serverField.Carve(new Vec2(-1.2f, 0.25f), 0.35f, 0.14f);
            if (t == 20) serverField.Carve(new Vec2(0.8f, 0.25f), 0.30f, 0.12f);
            var completed = pub.Journal.FinishView();
            if (!completed.IsEmpty)
            {
                byte[] logPayload = pub.Audit.Publish(pub.Journal.Tick, completed).Payload;
                for (int p = 0; p < 3; p++) tx[p].Enqueue(SnowMessage.Log, pub.Journal.Tick, logPayload);
                lateTx?.Enqueue(SnowMessage.Log, pub.Journal.Tick, logPayload);
                if (t == 24)
                {
                    lateJoinTick = pub.Journal.Tick;
                    byte[] lateSnap = pub.GetOrBuildSnapshot(lateJoinTick, 321, forceFull: false);
                    var lateField = new SnowField(topo, cfg) { TopologyEpoch = 1 };
                    lateReplica = new SnowReplica(lateField);
                    lateTx = new SnowLink(1, 1);
                    lateRx = new SnowLink(1, 1);
                    lateTx.Enqueue(SnowMessage.Snapshot, lateJoinTick, lateSnap);
                }
            }
            for (int p = 0; p < 3; p++) PumpPeer(p, simTime);
            if (lateTx != null)
            {
                lateTx.Refill();
                while (lateTx.Poll(simTime, 80, SnowLink.ServerCap, allowBulkBurst: false) is { } lp)
                {
                    var lr = new WireReader(lp);
                    var lk = (SnowMessage)lr.U8(); lr.U32(); lr.U32();
                    uint lt = lr.U32(), li = lr.U32();
                    byte[] la = lateRx.Receive(lk, lt, li, ref lr, simTime);
                    if (la == null) continue;
                    lateTx.Ack(li, simTime, 80);
                    if (lk == SnowMessage.Snapshot) lateReplica.Load(lt, 321, la);
                    else if (lk == SnowMessage.Log)
                        while (lateReplica.Loaded && !lateReplica.Waiting && lateReplica.Tick < lt)
                            lateReplica.Advance(lateReplica.Tick + SnowJournal.Interval, la, director, null, SnowJournal.Interval);
                }
            }
        }
        // Let fast and slow peers drain queued packets; stalled peer stays bounded at MaxInFlightReliable.
        for (int k = 0; k < 120; k++)
        {
            simTime += 0.02;
            for (int p = 0; p < 3; p++) PumpPeer(p, simTime);
            if (lateTx != null)
            {
                lateTx.Refill();
                while (lateTx.Poll(simTime, 80, SnowLink.ServerCap, allowBulkBurst: false) is { } lp)
                {
                    var lr = new WireReader(lp);
                    var lk = (SnowMessage)lr.U8(); lr.U32(); lr.U32();
                    uint lt = lr.U32(), li = lr.U32();
                    byte[] la = lateRx.Receive(lk, lt, li, ref lr, simTime);
                    if (la == null) continue;
                    lateTx.Ack(li, simTime, 80);
                    if (lk == SnowMessage.Snapshot) lateReplica.Load(lt, 321, la);
                    else if (lk == SnowMessage.Log)
                        while (lateReplica.Loaded && !lateReplica.Waiting && lateReplica.Tick < lt)
                            lateReplica.Advance(lateReplica.Tick + SnowJournal.Interval, la, director, null, SnowJournal.Interval);
                }
            }
        }

        ulong expected = serverField.ComputeStateChecksum();
        Require(replicas[0].Loaded && !replicas[0].Waiting && replicas[0].Confirmed.ComputeStateChecksum() == expected,
            $"Fast peer failed to converge while peer 2 stalled (loaded={replicas[0].Loaded}, waiting={replicas[0].Waiting}, needLeaves={replicas[0].NeedLeaves}, needed=[{string.Join(",", replicas[0].Needed)}], tick={replicas[0].Tick}/{pub.Journal.Tick}, diff={replicas[0].Difference}, exp={expected:X16}, act={replicas[0].Confirmed.ComputeStateChecksum():X16})");
        Require(replicas[1].Loaded && !replicas[1].Waiting && replicas[1].Confirmed.ComputeStateChecksum() == expected,
            $"Slow 350ms RTT peer failed to converge while peer 2 stalled (loaded={replicas[1].Loaded}, waiting={replicas[1].Waiting}, tick={replicas[1].Tick}/{pub.Journal.Tick}, diff={replicas[1].Difference})");
        Require(tx[2].InFlightCount <= SnowLink.MaxInFlightReliable && tx[2].Retries == 0,
            $"Stalled peer exceeded reliable window or retried (inFlight={tx[2].InFlightCount}, retries={tx[2].Retries})");
        Require(lateReplica != null && lateReplica.Loaded && !lateReplica.Waiting && lateReplica.Tick == pub.Journal.Tick &&
                lateReplica.Confirmed.ComputeStateChecksum() == expected,
            $"Late-join peer at tick {lateJoinTick} failed to converge (loaded={lateReplica?.Loaded}, waiting={lateReplica?.Waiting}, tick={lateReplica?.Tick}/{pub.Journal.Tick}, diff={lateReplica?.Difference})");
        Require(pub.CacheEntries <= 2, $"Snapshot cache grew past 2 entries: {pub.CacheEntries}");
        Console.WriteLine($"PASS TestSnowMultiPeerSlowAndStalledIsolation (fast+slow+late@{lateJoinTick} matched, stalled inFlight={tx[2].InFlightCount}/{SnowLink.MaxInFlightReliable})");
    }

    private static void TestSnowLinkSilentPruneAndSpoofAck()
    {
        // 1. Spoofed future ACK and unsent ACK must NOT drain inFlightOrder or outbox
        var tx = new SnowLink(1, 1, reliableTransport: true);
        tx.Enqueue(SnowMessage.Snapshot, 12, new byte[4 * SnowLink.Chunk]);
        int sent = 0;
        for (int i = 0; i < 2; i++)
        {
            tx.Refill();
            if (tx.Poll(1.0 + i * 0.02, ping: 50, remaining: SnowLink.ServerCap, allowBulkBurst: false) != null) sent++;
        }
        Require(sent == 2 && tx.InFlightCount == 2 && tx.Backlog == 4, "Expected 2 in-flight and 4 queued chunks");
        tx.Ack(9999, 1.1, 50);
        tx.Ack(3, 1.1, 50); // unsent
        Require(tx.InFlightCount == 2 && tx.Backlog == 4,
            $"Spoofed/unsent ACK drained reliable queue (inFlight={tx.InFlightCount}, backlog={tx.Backlog})");
        tx.Ack(2, 1.1, 50);
        Require(tx.InFlightCount == 0 && tx.Backlog == 2,
            $"Valid cumulative Ack(2) failed to drain seq 1..2 (inFlight={tx.InFlightCount}, backlog={tx.Backlog})");

        // 2. Partial incoming SnowLink transfer reclaimed silently without new packets
        var rx = new SnowLink(1, 1, reliableTransport: true);
        var partialTx = new SnowLink(1, 1, reliableTransport: true);
        partialTx.Enqueue(SnowMessage.Snapshot, 12, new byte[3 * SnowLink.Chunk]);
        partialTx.Refill();
        byte[] chunk0 = partialTx.Poll(10.0, ping: 50, remaining: SnowLink.ServerCap, allowBulkBurst: false);
        var r = new WireReader(chunk0);
        var kind = (SnowMessage)r.U8(); r.U32(); r.U32();
        uint tick = r.U32(), id = r.U32();
        Require(rx.Receive(kind, tick, id, ref r, 10.0) == null, "Chunk 0 of 3 must stay pending");
        Require(rx.PendingAssemblies == 1 && rx.InboxBytes == 3 * SnowLink.Chunk,
            $"Unexpected inbox state (pending={rx.PendingAssemblies}, bytes={rx.InboxBytes})");
        Require(rx.PruneExpired(24.9, 15.0) == 0 && rx.PendingAssemblies == 1, "Must not prune before TTL");
        Require(rx.PruneExpired(25.0, 15.0) == 1 && rx.PendingAssemblies == 0 && rx.InboxBytes == 0,
            "Silent TTL prune must clear stalled assembly and InboxBytes");
        Console.WriteLine("PASS TestSnowLinkSilentPruneAndSpoofAck (spoof/unsent ACK blocked, silent TTL prune reclaimed inbox)");
    }

    private static void TestSnowStartupLossReorderAndDuplicate()
    {
        var cfg = LoadCfg();
        var topo = SnowTopology.Build(BuildFlatGrid(-4f, 4f));
        var serverField = new SnowField(topo, cfg) { TopologyEpoch = 1 };
        var clientField = new SnowField(topo, cfg) { TopologyEpoch = 1 };
        serverField.Initialize(0.4f, 160f);
        clientField.Initialize(0.4f, 160f);

        var director = new WeatherDirector(cfg, 777);
        using var pub = new SnowPublisherSession(serverField, 1, 1, 777, director.Revision, 0f);
        var tx = new SnowLink(1, 1, reliableTransport: false);
        var rx = new SnowLink(1, 1, reliableTransport: false);
        var replica = new SnowReplica(clientField);
        var pendingLogs = new Dictionary<uint, byte[]>();

        byte[] snap = pub.GetOrBuildSnapshot(pub.Journal.Tick, 777, forceFull: true);
        tx.Enqueue(SnowMessage.Snapshot, pub.Journal.Tick, snap);

        var rng = new Random(4242);
        var wire = new List<(double ArriveAt, uint Seq, byte[] Bytes)>();
        int sent = 0, dropped = 0, duped = 0, reordered = 0;
        uint maxSeenSeq = 0;

        void Pump(double now)
        {
            tx.Refill();
            while (tx.Poll(now, ping: 140, remaining: SnowLink.ServerCap, allowBulkBurst: false) is { } pkt)
            {
                sent++;
                var hdr = new WireReader(pkt); hdr.U8(); hdr.U32(); hdr.U32(); hdr.U32();
                uint seq = hdr.U32();
                // Deterministic startup chaos: drop first send of seq 1, duplicate seq 2, hold seq 1 behind seq 2/3.
                if ((sent == 1 && dropped == 0) || (sent > 3 && rng.NextDouble() < 0.25)) { dropped++; continue; }
                double d1 = seq == 1 && reordered == 0 ? 0.35 : (0.04 + rng.NextDouble() * 0.10);
                wire.Add((now + d1, seq, pkt));
                if ((seq == 2 && duped == 0) || rng.NextDouble() < 0.25)
                {
                    duped++;
                    wire.Add((now + d1 + 0.05, seq, pkt));
                }
            }
            for (int i = wire.Count - 1; i >= 0; i--)
            {
                if (wire[i].ArriveAt > now) continue;
                var (_, seq, bytes) = wire[i];
                wire.RemoveAt(i);
                if (seq < maxSeenSeq) reordered++;
                else maxSeenSeq = seq;
                var r = new WireReader(bytes);
                var kind = (SnowMessage)r.U8(); r.U32(); r.U32();
                uint tick = r.U32(), id = r.U32();
                byte[] assembled = rx.Receive(kind, tick, id, ref r, now);
                if (assembled == null) continue;
                tx.Ack(id, now, 140);
                if (kind == SnowMessage.Snapshot) replica.Load(tick, 777, assembled);
                else if (kind == SnowMessage.Log) pendingLogs.TryAdd(tick, assembled);
            }
            while (replica.Loaded && !replica.Waiting && pendingLogs.Remove(replica.Tick + SnowJournal.Interval, out byte[] log))
                replica.Advance(replica.Tick + SnowJournal.Interval, log, director, null, SnowJournal.Interval);
        }

        double simTime = 0.0;
        for (int t = 1; t <= 36; t++)
        {
            simTime += SnowJournal.Dt;
            pub.Journal.Atmosphere(simTime, false);
            var stepW = SnowJournal.Sample(director, pub.Journal.TickTime);
            serverField.StepWeather(in stepW, SnowJournal.Dt, Array.Empty<WeatherRect>());
            serverField.StepGravity(in stepW, SnowJournal.Dt);
            pub.Journal.Gravity();
            if (t == 10) serverField.Carve(new Vec2(0.2f, 0.25f), 0.35f, 0.14f);
            var completed = pub.Journal.FinishView();
            if (!completed.IsEmpty)
                tx.Enqueue(SnowMessage.Log, pub.Journal.Tick, pub.Audit.Publish(pub.Journal.Tick, completed).Payload);
            Pump(simTime);
        }
        for (int k = 0; k < 250; k++) { simTime += 0.04; Pump(simTime); }

        Require(dropped > 0 && duped > 0 && reordered > 0,
            $"Chaos test did not actually exercise loss/dup/reorder (dropped={dropped}, duped={duped}, reordered={reordered})");
        Require(replica.Loaded && !replica.Waiting && replica.Tick == pub.Journal.Tick,
            $"Unordered lossy startup failed (loaded={replica.Loaded}, waiting={replica.Waiting}, tick={replica.Tick}/{pub.Journal.Tick})");
        Require(replica.Confirmed.ComputeStateChecksum() == serverField.ComputeStateChecksum(),
            "Checksum mismatch after unordered lossy duplicate startup");
        Console.WriteLine($"PASS TestSnowStartupLossReorderAndDuplicate (ticks={replica.Tick}, dropped={dropped}, duped={duped}, reordered={reordered}, checksum=MATCH)");
    }

#if SERVER
    private static void TestDocNetPerConnectionCapAndPeerDisconnect()
    {
        DocNet.ClearOutgoingForTest();
        var connA = (NetworkConnection)RuntimeHelpers.GetUninitializedObject(typeof(LidgrenConnection));
        var connB = (NetworkConnection)RuntimeHelpers.GetUninitializedObject(typeof(LidgrenConnection));
        byte[] halfMeg = new byte[512 * 1024 - 1024]; // 32 chunks incl. 9B framing = 523,552B (2 fit <= 1 MiB, 3rd exceeds)
        Require(DocNet.EnqueueOutgoingForTest(halfMeg, 1, connA), "connA 1st 512KiB must enqueue");
        Require(DocNet.EnqueueOutgoingForTest(halfMeg, 2, connA), "connA 2nd 512KiB must hit 1MiB cap boundary");
        Require(!DocNet.EnqueueOutgoingForTest(halfMeg, 3, connA), "connA 3rd 512KiB must be rejected by per-connection cap");
        Require(DocNet.EnqueueOutgoingForTest(halfMeg, 4, connB), "connB must NOT be starved by connA hitting per-connection cap");
        int beforeDrop = DocNet.PendingOutgoingChunks;
        var dropMethod = typeof(DocNet).GetMethod("DropOutgoingFor", BindingFlags.Static | BindingFlags.NonPublic);
        Require(dropMethod != null, "DocNet.DropOutgoingFor missing");
        dropMethod.Invoke(null, new object[] { connA });
        Require(DocNet.PendingOutgoingChunks > 0 && DocNet.PendingOutgoingChunks < beforeDrop,
            "DropOutgoingFor(connA) must drop only connA chunks and preserve connB");
        var drained = new List<NetworkConnection>();
        DocNet.DrainOutgoingChunks(256, (c, _) => drained.Add(c));
        Require(drained.Count > 0 && drained.TrueForAll(c => ReferenceEquals(c, connB)),
            "Only connB chunks may remain after connA disconnect");
        DocNet.ClearOutgoingForTest();
        Console.WriteLine($"PASS TestDocNetPerConnectionCapAndPeerDisconnect (connA capped, connB isolated, connB drained={drained.Count})");
    }

    private static void TestDocNetStorageScopeColdDedicatedStart()
    {
        string tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vostok_docscope_" + Guid.NewGuid().ToString("N"));
        string mpDir = System.IO.Path.Combine(tempRoot, "Multiplayer");
        string spDir = System.IO.Path.Combine(tempRoot, "Singleplayer");
        try
        {
            System.IO.Directory.CreateDirectory(mpDir);
            System.IO.Directory.CreateDirectory(spDir);
            string Resolve(SaveUtil.SaveType t) => t == SaveUtil.SaveType.Multiplayer ? mpDir : spDir;

            // Cold dedicated server: even before NetworkMember is assigned, scope MUST be Multiplayer.
            var resolved = DocNet.ResolveStorageScope(Resolve, "docs.bin", isDedicatedServerHost: true);
            Require(resolved.SaveType == SaveUtil.SaveType.Multiplayer && string.Equals(resolved.SaveFolder, mpDir, StringComparison.OrdinalIgnoreCase),
                $"Cold dedicated server resolved wrong scope: {resolved.SaveType}:{resolved.SaveFolder}");

            DocNet.BindStorageScopeForTest(in resolved);
            byte[] payload = new byte[] { 1, 2, 3, 4 };
            Require(DocNet.WriteToScopeForTest(in resolved, payload, out string okErr) && okErr == null,
                $"Write to bound Multiplayer scope failed: {okErr}");
            Require(System.IO.File.Exists(System.IO.Path.Combine(mpDir, ModStorage.ModFolder, "docs.bin")),
                "docs.bin was not written to Multiplayer scope folder");

            // Attempting to write to Singleplayer scope MUST be rejected with zero cross-mode writes.
            var wrongScope = new DocNet.StorageScope(SaveUtil.SaveType.Singleplayer, spDir, "docs.bin");
            Require(!DocNet.WriteToScopeForTest(in wrongScope, payload, out string mismatchErr) &&
                    mismatchErr != null && mismatchErr.Contains("mismatch"),
                "Cross-mode SP write MUST be rejected when bound to MP");
            Require(!System.IO.File.Exists(System.IO.Path.Combine(spDir, ModStorage.ModFolder, "docs.bin")),
                "Cross-mode SP file MUST NOT be created");

            // Uninitialized scope MUST refuse writes.
            DocNet.ResetStorageScopeForTest();
            Require(!DocNet.WriteToScopeForTest(in resolved, payload, out string uninitErr) && uninitErr != null,
                "Uninitialized StorageScope MUST refuse writes");
            Console.WriteLine("PASS TestDocNetStorageScopeColdDedicatedStart (immutable MP scope, 0 SP/MP cross-writes)");
        }
        finally
        {
            DocNet.ResetStorageScopeForTest();
            try { if (System.IO.Directory.Exists(tempRoot)) System.IO.Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestVehicleMotionAndRotorFairness()
    {
        int[] peerCounts = { 1, 2, 3, 5, 8, 16 };
        int[] externalPeriods = { 1, 2, 3, 4, 5 };
        uint[] motionIntervals = { VehicleMotionChannel.FarEverySends, VehicleMotionChannel.DistantEverySends, VehicleMotionChannel.RestingEverySends };
        uint[] rotorIntervals = { VehicleRotorChannel.FarEverySends, VehicleRotorChannel.DistantEverySends };

        void CheckChannel(string name, uint[] intervals, Func<uint, int, uint, bool> predicate)
        {
            foreach (uint every in intervals)
            {
                foreach (int period in externalPeriods)
                {
                    foreach (int n in peerCounts)
                    {
                        var counts = new int[n];
                        uint sendSlot = 0;
                        int totalSends = (int)every * 6;
                        for (int tick = 0; tick < totalSends * period; tick++)
                        {
                            if (tick % period != 0) continue;
                            uint slot = sendSlot++;
                            for (int c = 0; c < n; c++)
                                if (predicate(slot, c, every)) counts[c]++;
                        }
                        for (int c = 0; c < n; c++)
                            Require(counts[c] == 6,
                                $"{name} fairness failed (every={every}, period={period}, N={n}, peer={c}: got {counts[c]}/6)");
                    }
                }
            }
        }

        CheckChannel("VehicleMotionChannel", motionIntervals, VehicleMotionChannel.ShouldSendForPeer);
        CheckChannel("VehicleRotorChannel", rotorIntervals, VehicleRotorChannel.ShouldSendForPeer);
        Console.WriteLine("PASS TestVehicleMotionAndRotorFairness (N=1..16 x K=1..5 x all tiers, 0 starved peers, exact uniform 6/6)");
    }

    private static void TestVehicleConfigChannelServerRebind()
    {
        var ensureSlot = typeof(VehicleConfigChannel).GetMethod("EnsureSlot", BindingFlags.Static | BindingFlags.NonPublic);
        var verifiedField = typeof(VehicleConfigChannel).GetField("Verified", BindingFlags.Static | BindingFlags.NonPublic);
        var nextSendField = typeof(VehicleConfigChannel).GetField("NextSend", BindingFlags.Static | BindingFlags.NonPublic);
        var activeField = typeof(VehicleConfigChannel).GetField("active", BindingFlags.Static | BindingFlags.NonPublic);
        Require(ensureSlot != null && verifiedField != null && nextSendField != null && activeField != null,
            "VehicleConfigChannel server internals missing");

        VehicleConfigChannel.ResetConnection();
        activeField.SetValue(null, true);
        var client = (Client)RuntimeHelpers.GetUninitializedObject(typeof(Client));
        var connField = typeof(Client).GetProperty("Connection")?.GetSetMethod(true)
            ?? typeof(Client).GetField("<Connection>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic) as MemberInfo;
        Require(connField != null, "Client.Connection backing member not found");
        void SetConn(Client cl, NetworkConnection conn)
        {
            if (connField is MethodInfo mi) mi.Invoke(cl, new object[] { conn });
            else if (connField is FieldInfo fi) fi.SetValue(cl, conn);
        }

        var conn1 = (NetworkConnection)RuntimeHelpers.GetUninitializedObject(typeof(LidgrenConnection));
        var conn2 = (NetworkConnection)RuntimeHelpers.GetUninitializedObject(typeof(LidgrenConnection));
        SetConn(client, conn1);

        int slot1 = (int)ensureSlot.Invoke(null, new object[] { client, 1.0 });
        Require(slot1 >= 0 && !VehicleConfigChannel.IsVerified(client), "Fresh client must not be verified");
        var verified = (bool[])verifiedField.GetValue(null);
        var nextSend = (double[])nextSendField.GetValue(null);
        verified[slot1] = true;
        nextSend[slot1] = 10.0;
        Require(VehicleConfigChannel.IsVerified(client), "Verified client with matching conn1 must report IsVerified=true");

        // Same Client object, NEW Connection (reconnect/mid-round rebind): MUST clear Verified and NextSend!
        SetConn(client, conn2);
        Require(!VehicleConfigChannel.IsVerified(client),
            "New Connection on same Client slot MUST invalidate prior Verified state immediately");
        int slot2 = (int)ensureSlot.Invoke(null, new object[] { client, 2.0 });
        Require(slot2 == slot1 && !verified[slot2] && nextSend[slot2] == 0.0,
            "EnsureSlot on replaced Connection must reuse slot, clear Verified, and clear NextSend");

        VehicleConfigChannel.ResetConnection();
        activeField.SetValue(null, false);
        Console.WriteLine("PASS TestVehicleConfigChannelServerRebind (same slot new Connection resets Verified & NextSend)");
    }
#endif

#if CLIENT
    private static void TestVehicleConfigChannelClientResync()
    {
        var activeField = typeof(VehicleConfigChannel).GetField("active", BindingFlags.Static | BindingFlags.NonPublic);
        var reqField = typeof(VehicleConfigChannel).GetField("requestNeeded", BindingFlags.Static | BindingFlags.NonPublic);
        Require(activeField != null && reqField != null, "VehicleConfigChannel client internals missing");

        activeField.SetValue(null, true);
        VehicleConfigChannel.ResetConnection();
        Require(!VehicleConfigChannel.IsReady && (bool)reqField.GetValue(null),
            "ResetConnection while active MUST set IsReady=false and requestNeeded=true");

        activeField.SetValue(null, false);
        VehicleConfigChannel.ResetConnection();
        Require(!(bool)reqField.GetValue(null),
            "ResetConnection while inactive MUST clear requestNeeded");
        Console.WriteLine("PASS TestVehicleConfigChannelClientResync (ResetConnection arms single-shot resync request)");
    }
#endif
}
