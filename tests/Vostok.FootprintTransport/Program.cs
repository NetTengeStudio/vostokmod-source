using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Vostok.Core;
using Vostok.Net;
using Vostok.Weather;
using Vostok.Weather.Snow;

internal static class FootprintTransport
{
    private const float Dt = SnowJournal.Dt, Fresh = .4f;
    private const uint Epoch = 19, LayoutEpoch = 7, Seed = 73;
    private const int Start = 180, End = 198;
    private static readonly WeatherState Calm = new() { Temperature = -24 };
    private static void Need(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static SnowField Field()
    {
        // Build each peer's topology and config independently, like identical installed map packages.
        string root = AppContext.BaseDirectory;
        var config = WeatherConfig.Load(Path.Combine(root, "weather.xml"), Path.Combine(root, "weather.xsd"));
        var grid = new WeatherGrid(new WeatherRect(-8, -4, 8, 6), .125f, 160000);
        grid.PaintConvex([new Vec2(-6, -1), new Vec2(6, -1), new Vec2(6, 0), new Vec2(-6, 0)], snowSurfaceId: 1);
        grid.Seal();
        var field = new SnowField(SnowTopology.Build(grid), config) { TopologyEpoch = LayoutEpoch };
        field.Initialize(Fresh, 160);
        return field;
    }

    private static int Node(SnowField f, float x)
    {
        int i = f.FindGround(new Vec2(x, 0), .05f, .05f);
        Need(i >= 0, "missing hard support");
        return i;
    }

    private static void Stamp(SnowField f, ref SnowContacts.BootLoadHistory h, int k, bool predicted)
    {
        // A normally loaded sole crosses 27 cm in 0.30 s, no impact, jump or facing change.
        // We prescribe motion and hard support, not a cut, and use the real weighting,
        // sole projection, tracked sweep and batched constitutive solve.
        float x = -.135f + .015f * (k - Start);
        int i = Node(f, x);
        float y = f.Topology.Nodes[i].GroundY + f.BearingDepth(i) + .002f;
        var p = new SnowContacts.LimbPatch {
            Boot = true, Node = i, Sole = new(x,y), Heel = new(x-.125f,y), Toe = new(x+.125f,y),
            Width = .11f, Length = .25f, Area = .0275f, Slip = .10f, Clearance = .002f
        };
        Need(SnowContacts.WeighPatch(ref p, false, false, true, .9f) && p.Weight > .9f, "unsupported calm step");
        f.BeginContactStep(predicted);
        SnowContacts.StampTrackedBoot(f, ref h, in p, 500f / p.Area * p.Weight, 0f, Dt, predicted, (uint)k);
        f.CommitContactStep();
    }

    private sealed class Endpoint
    {
        internal readonly SnowField View = Field();
        internal readonly SnowReplica Replica;
        internal readonly SnowLink Tx, Rx;
        internal readonly Channel State, Controls, Hot;
        internal readonly int Join;
        internal int Baselines, Deltas, HotApplied;
        private uint ackSeq, ackTick;
        private int pending;
        private double ackAt;
        private readonly int ping;
        internal Endpoint(int delay, int join, uint gen)
        {
            Join = join;
            ping = delay * 2;
            Tx = new SnowLink(Epoch, gen); Rx = new SnowLink(Epoch, gen);
            Replica = new SnowReplica(View);
            State = new Channel(delay, true, 701 + join);
            Controls = new Channel(delay, true, 910 + join);
            Hot = new Channel(delay, false, 217 + join);
        }
        internal void Tick(double now)
        {
            View.StepClientPredictionDecay(Dt);
            View.AdvanceDisplay(Dt);
            Tx.Refill();
            var bytes = Tx.Poll(now, ping, SnowLink.ServerCap, !Replica.Loaded);
            if (bytes != null) State.Send(bytes, now);
            State.Drain(now, data => {
                var r = new WireReader(data);
                var kind = (SnowMessage)r.U8();
                Need(r.U32() == Epoch && r.U32() == Rx.Generation, "state routing");
                uint tick = r.U32(), seq = r.U32();
                var msg = Rx.Receive(kind, tick, seq, ref r, now);
                Need(r.End && !r.Failed, "fragment malformed");
                ackSeq = seq; ackTick = tick; pending++;
                if (msg == null) return;
                if (kind == SnowMessage.CommittedSnapshot) { Replica.Load(tick, Seed, msg, true); Baselines++; }
                else { Need(kind == SnowMessage.CommittedDelta, "state lane kind"); Replica.ApplyCommitted(tick, msg); Deltas++; }
                Replica.PublishCommitted(View, (float)Math.Clamp(now - Replica.Seconds, 0, .25), Deltas > 0);
                Flush(now);
            });
            if (pending >= 4 || pending > 0 && now - ackAt >= .08) Flush(now);
            Hot.Drain(now, data => {
                var r = new WireReader(data);
                Need((SnowMessage)r.U8() == SnowMessage.Hot && r.U32() == Epoch && r.U32() == Rx.Generation, "HOT routing");
                uint tick = r.U32(), tile = r.U32();
                if (!Replica.Loaded || tick < Replica.Tick) return;
                var origin = new Vec2(unchecked((short)tile) * 256, unchecked((short)(tile >> 16)) * 256);
                while (!r.End)
                {
                    var cmd = SnowImpulse.ReadNear(ref r, origin, (byte)(tick % SnowJournal.Interval));
                    Need(!r.Failed && cmd.Frame == tick % SnowJournal.Interval, "HOT record");
                    int i = View.FindGround(cmd.Point, 1.5f, 1.5f);
                    Need(i >= 0, "unknown HOT contact");
                    // Production committed-mode HOT receiver emits presentation only.
                    View.EmitRemoteDepression(i, cmd.Depth);
                    HotApplied++;
                }
            });
            Controls.Drain(now, data => {
                var r = new WireReader(data);
                Need((SnowMessage)r.U8() == SnowMessage.Ack && r.U32() == Epoch && r.U32() == Tx.Generation, "ack routing");
                r.U32(); Tx.Ack(r.U32(), now, ping);
                Need(r.End && !r.Failed, "ack payload");
            });
        }
        private void Flush(double now)
        {
            Controls.Send(Rx.Header(SnowMessage.Ack, ackTick, ackSeq).Span.ToArray(), now);
            pending = 0; ackAt = now;
        }
    }

    private readonly record struct Mark(int Chain, int Index, uint Epoch, float X, float AtUnload);

    private static Mark[] Marks(SnowField field)
    {
        var list = new List<Mark>();
        for (int i = Node(field, -.1f); i <= Node(field, .1f); i++)
        {
            var n = field.Topology.Nodes[i];
            float cut = Fresh - field.HTread[i];
            Need(cut > .001f, $"no plastic swept footprint at {i} ({cut:F6} m)");
            list.Add(new(n.ChainId, i, field.TopologyEpoch, n.X, field.HTread[i]));
        }
        Need(list.Count >= 5, "insufficient adjacent swept columns");
        return list.ToArray();
    }
    private static void CheckMark(in Mark m, SnowField f)
    {
        Need(Node(f, m.X) == m.Index && f.Topology.Nodes[m.Index].ChainId == m.Chain &&
            f.TopologyEpoch == m.Epoch, "sample identity changed");
        Need(Math.Abs(f.HTread[m.Index] - m.AtUnload) < .003f && Fresh - f.HTread[m.Index] > .001f,
            $"unexplained material rebound at {m.Index}: {m.AtUnload:F5} -> {f.HTread[m.Index]:F5}");
    }

    // CPU mirror of the exact half-float atlas consumed by the snow shader. Keep the
    // same atlas across draws: dirty-page bugs must not be hidden by rebuilding it.
    private sealed class ProfileProbe
    {
        private readonly SnowProfileAtlas atlas = new(null);
        private readonly SnowField field;
        private float[] low;
        internal float MaxRise { get; private set; }
        internal ProfileProbe(SnowField f)
        {
            field = f;
            atlas.Bind(f.Topology);
        }
        internal void Draw(Mark[] marks, bool hasCompleteFootprint)
        {
            atlas.SyncFromField(field);
            if (!hasCompleteFootprint) return;
            low ??= Enumerable.Repeat(float.PositiveInfinity, marks.Length).ToArray();
            for (int j = 0; j < marks.Length; j++)
            {
                var m = marks[j];
                var ch = field.Topology.Chains[m.Chain];
                int local = m.Index - ch.NodeStart;
                var chunk = atlas.Chunks[atlas.ChainChunkStart(m.Chain) + local / SnowProfileAtlas.MaxNodesPerRow];
                int texel = SnowProfileAtlas.PadTexels + local - chunk.NodeOffset;
                Need(atlas.TryReadPackedRows(field, m.Chain, chunk.RowIndex * SnowProfileAtlas.RowsPerChunk,
                    out var heights, out _), "stale packed profile");
                float display = heights[texel].ToVector4().Y;
                Need(Math.Abs(display - field.GeometryTread(m.Index) * field.Topology.Nodes[m.Index].InvNormalY) < .0003f, "packed geometry tread stale");
                low[j] = Math.Min(low[j], display);
                MaxRise = Math.Max(MaxRise, display - low[j]);
                Need(MaxRise <= .003f && display < Fresh - .001f, "inter-checkpoint rebound of rendered profile");
            }
        }
    }

    private static void Run(int delay)
    {
        var server = Field(); // when delay == 0 this is SP authority (no publisher or client at all)
        using var pub = delay == 0 ? null : new SnowPublisherSession(server, Epoch, LayoutEpoch, Seed, 0, 0,
            committedTransport: true);
        Endpoint[] peers = delay == 0 ? [] : [new(delay, 12, 31), new(delay, End + 30, 32)];
        // Separate extra peer exercises a nonempty local prediction, never used as a claim about
        // live player feet (production Boot keeps client limbs read-only). Observer is always passive.
        var overlay = delay == 0 ? null : new Endpoint(delay, 12, 33);
        if (overlay != null) peers = [..peers, overlay];
        var authorityProfile = new ProfileProbe(server);
        var profiles = peers.Select(p => new ProfileProbe(p.View)).ToArray();
        SnowContacts.BootLoadHistory history = default, predictedHistory = default;
        Mark[] marks = null;
        float loadedElastic = 0;
        bool predictedOnce = false;
        for (int k = 1; k <= End + 600; k++)
        {
            double now = k / 60d;
            pub?.Journal.Atmosphere(now, false);
            server.StepWeather(Calm, Dt);
            server.StepGravity(Calm, Dt);
            pub?.Journal.Gravity();
            if (delay == 0) server.AdvanceDisplay(Dt);
            if (k == Start)
                for (int i = Node(server, -.1f); i <= Node(server, .1f); i++)
                    Need(Math.Abs(server.HTread[i] - Fresh) < .00001f, "non-virgin footprint");
            if (k >= Start && k <= End)
            {
                Stamp(server, ref history, k, false);
                if (overlay != null && k == Start)
                {
                    Need(overlay.Replica.Loaded, "probe not joined");
                    ulong sum = overlay.View.ComputeStateChecksum();
                    Stamp(overlay.View, ref predictedHistory, k, true);
                    predictedOnce = overlay.View.HasActivePrediction;
                    Need(predictedOnce && sum == overlay.View.ComputeStateChecksum(), "empty/canonical prediction probe");
                }
            }
            if (pub != null)
            {
                // Subscriber wire boundary. State is serialized once, no field/arrays cross the link.
                foreach (var e in peers)
                {
                    if (k <= e.Join || pub.Journal.Hot.Count == 0) continue;
                    var w = e.Tx.Header(SnowMessage.Hot, pub.Journal.Tick, 0);
                    foreach (var h in pub.Journal.Hot) h.WriteNear(w, Vec2.Zero);
                    e.Hot.Send(w.Span.ToArray(), now);
                }
                if (!pub.Journal.FinishView().IsEmpty)
                {
                    uint tick = pub.Journal.Tick;
                    byte[] delta = pub.CaptureCommitted(tick, pub.Journal.TickTime, true);
                    foreach (var e in peers)
                    {
                        if (k < e.Join) continue;
                        bool join = k == e.Join;
                        var payload = join ? pub.GetOrBuildSnapshot(tick, Seed, true) : delta;
                        Need(payload != null && e.Tx.Enqueue(join ? SnowMessage.CommittedSnapshot : SnowMessage.CommittedDelta, tick, payload), "state enqueue");
                    }
                }
                foreach (var e in peers) if (k >= e.Join) e.Tick(now);
            }
            if (k == End)
            {
                marks = Marks(server);
                loadedElastic = marks.Max(m => server.TreadDepth(m.Index) - server.BearingDepth(m.Index));
                Need(loadedElastic > .00004f, "missing elastic component at unload");
            }
            authorityProfile.Draw(marks, marks != null);
            for (int p = 0; p < peers.Length; p++)
                profiles[p].Draw(marks, marks != null && peers[p].Replica.Loaded && peers[p].Replica.Tick >= End);
            if (k - End is not (120 or 300 or 600)) continue;
            foreach (var m in marks)
            {
                CheckMark(m, server);
                Need(Math.Abs(server.TreadDepth(m.Index) - server.BearingDepth(m.Index)) < .00004f, "elastic did not recover");
                foreach (var e in peers)
                {
                    CheckMark(m, e.View);
                    Need(e.Baselines == 1 && e.Deltas > 0 && e.Replica.Tick >= End && e.Replica.Tick + 72 >= k &&
                        e.View.PredictionRejections == 0, "unconfirmed, stale or rejected replica");
                    Need(Math.Abs(e.View.HTread[m.Index] - server.HTread[m.Index]) < .0001f &&
                        Math.Abs(e.View.DisplayHeight(m.Index, true) - server.HTread[m.Index]) < .0005f, "committed or displayed tread differs");
                }
            }
            Console.WriteLine($"{(delay==0?"SP":"Hybrid")} oneWayMs={delay} t={(k-End)/60}s chain={marks[0].Chain} nodes={marks[0].Index}..{marks[^1].Index} topologyEpoch={LayoutEpoch} " +
                $"minPlastic_mm={marks.Min(m=>Fresh-server.HTread[m.Index])*1000:F3} elasticLoaded_mm={loadedElastic*1000:F3} " +
                $"elasticNow_mm={(server.TreadDepth(marks[0].Index)-server.BearingDepth(marks[0].Index))*1000:F3} " +
                $"maxPackedRise_mm={1000*Math.Max(authorityProfile.MaxRise,profiles.Select(p=>p.MaxRise).DefaultIfEmpty().Max()):F3} " +
                $"replicaTicks=[{string.Join(",", peers.Select(e=>e.Replica.Tick))}] rejects=[{string.Join(",", peers.Select(e=>e.View.PredictionRejections))}]");
        }
        if (overlay == null) return;
        Need(predictedOnce && !overlay.View.HasActivePrediction, "matched local overlay did not retire");
        Need(peers[0].Hot.Lost > 0 && peers[0].HotApplied > 0 &&
            peers[1].Hot.Sent == 0 && peers[1].Baselines == 1 &&
            Array.TrueForAll(peers,e=> e.State.Lost == 1 && e.Controls.Lost == 1 && e.Tx.Retries == 0), "loss/late-join lane not exercised");
        Console.WriteLine($"lanes oneWayMs={delay} HOT sent/lost/applied={peers[0].Hot.Sent}/{peers[0].Hot.Lost}/{peers[0].HotApplied} reliable carrier first-loss/retry in BOTH directions, lateJoinTick={peers[1].Join}, nonempty prediction reconciled");
    }
    private static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        foreach (int d in new[] {0, 50, 150, 300}) Run(d);
    }
}
