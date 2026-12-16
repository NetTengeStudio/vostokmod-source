using System;
using System.Collections.Generic;
using System.IO;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace VostokSnowVerify;

/// <summary>
/// Deterministic VOSR v6 Record &amp; Replay engine + First-Divergence Localizer for unified SnowField.
/// Replays recorded inputs (footsteps, wheels, weather, dt) against SnowTopology + SnowField and pins
/// the exact first tick + node where replay diverges from recorded state.
/// </summary>
internal static class VosrReplayer
{
    internal sealed class ReplayResult
    {
        public int Version;
        public Guid BuildMvid;
        public int StepsReplayed;
        public int OpsReplayed;
        public int FirstDivergenceStep = -1;
        public int FirstDivergenceNode = -1;
        public float FirstDivergenceWorldX;
        public float RecordedDepthM;
        public float ReplayedDepthM;
        public float MaxDepthDeltaMm;
        public double FinalRecordedMass;
        public double FinalReplayedMass;
    }

    internal readonly struct Op
    {
        public readonly byte Kind; // 1 = StampFoot, 2 = StampWheel
        public readonly float A, B, C, D, E, F, G, H;
        public readonly byte EventKind;

        public Op(byte kind, float a, float b, float c, float d, float e, float f, float g, float h, byte evKind = 0)
        {
            Kind = kind; A = a; B = b; C = c; D = d; E = e; F = f; G = g; H = h; EventKind = evKind;
        }
    }

    internal static void WriteSyntheticVosrV6(string path, WeatherConfig cfg, Func<int, IReadOnlyList<Op>> opsForStep, int steps = 40)
    {
        var grid = new WeatherGrid(new WeatherRect(-12f, -2f, 12f, 6f), 0.5f, 16384);
        grid.Geometry.Add(new WeatherRect(-10f, -1f, 10f, 0f));
        grid.Seal();
        var topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, cfg);
        field.Initialize(0.46f, 136f);
        WeatherState cold = new() { Temperature = -14f, Wind = new Vec2(1.2f, 0f), WindSpeed = 1.2f, Cloud = 0.2f };

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(0x52534F56u); // VOSR
        w.Write(6);           // v6 unified SnowField
        w.Write(typeof(SnowField).Module.ModuleVersionId.ToByteArray());
        w.Write(topo.LayoutHash);
        w.Write(-10f); w.Write(10f);
        w.Write(field.Count);
        for (int i = 0; i < field.Count; i++)
        {
            field.ReadWireNode(i, out ushort bq, out ushort tq, out byte dq, out byte cq, out byte sq);
            w.Write(bq); w.Write(tq); w.Write(dq); w.Write(cq); w.Write(sq);
            field.ApplyAuthoritativeNode(i, bq, tq, dq, cq, sq);
        }

        for (int s = 1; s <= steps; s++)
        {
            const float dt = 0.016f;
            w.Write((byte)1);
            w.Write(s); w.Write(dt);
            w.Write(cold.Wind.X); w.Write(cold.Wind.Y); w.Write(cold.Snowfall); w.Write(cold.Drifting);

            var ops = opsForStep(s);
            w.Write(ops.Count);
            for (int k = 0; k < ops.Count; k++)
            {
                Op op = ops[k];
                w.Write(op.Kind);
                w.Write(op.A); w.Write(op.B); w.Write(op.C); w.Write(op.D);
                w.Write(op.E); w.Write(op.F); w.Write(op.G); w.Write(op.H);
                w.Write(op.EventKind);
                ApplyOp(field, op, dt);
            }

            field.StepGravity(in cold, dt);

            w.Write((byte)9);
            w.Write(s);
            w.Write(field.ComputeStateChecksum());
            w.Write(field.TotalMass);
            w.Write(field.Count);
            for (int i = 0; i < field.Count; i++) w.Write(field.HTread[i]);
        }
        w.Write((byte)255);
        w.Flush();
        File.WriteAllBytes(path, ms.ToArray());
    }

    private static void ApplyOp(SnowField field, in Op op, float dt)
    {
        if (op.Kind == 1)
        {
            field.StampFoot(new Vec2(op.A, op.B), new Vec2(op.C, op.D), op.E, op.F, new Vec2(op.G, op.H), dt, false, op.EventKind);
        }
        else if (op.Kind == 2)
        {
            field.StampWheel(new Vec2(op.A, op.B), op.C, op.D, op.E, op.F, op.G, op.H, dt, tracked: op.EventKind != 0, predicted: false, out _);
        }
    }

    internal static ReplayResult ReplayAndVerify(string path, WeatherConfig cfg, int injectBugAtStep = -1)
    {
        using var fs = File.OpenRead(path);
        using var r = new BinaryReader(fs);
        if (r.ReadUInt32() != 0x52534F56u) throw new InvalidDataException("Invalid VOSR magic");
        int ver = r.ReadInt32();
        if (ver != 6) throw new NotSupportedException($"Expected VOSR v6, got v{ver}");

        var result = new ReplayResult { Version = ver, BuildMvid = new Guid(r.ReadBytes(16)) };
        _ = r.ReadUInt64(); // layout hash
        float minX = r.ReadSingle(), maxX = r.ReadSingle();
        int count = r.ReadInt32();

        var grid = new WeatherGrid(new WeatherRect(minX - 2f, -2f, maxX + 2f, 6f), 0.5f, 16384);
        grid.Geometry.Add(new WeatherRect(minX, -1f, maxX, 0f));
        grid.Seal();
        var topo = SnowTopology.Build(grid);
        var field = new SnowField(topo, cfg);
        for (int i = 0; i < count; i++)
        {
            ushort bq = r.ReadUInt16(), tq = r.ReadUInt16();
            byte dq = r.ReadByte(), cq = r.ReadByte(), sq = r.ReadByte();
            if (i < field.Count)
                field.ApplyAuthoritativeNode(i, bq, tq, dq, cq, sq);
        }

        WeatherState weather = new() { Temperature = -14f };
        int curStep = 0;
        float curDt = 0.016f;

        while (fs.Position < fs.Length)
        {
            byte tag = r.ReadByte();
            if (tag == 255) break;
            if (tag == 1)
            {
                curStep = r.ReadInt32();
                curDt = r.ReadSingle();
                float wx = r.ReadSingle(), wy = r.ReadSingle(), sf = r.ReadSingle(), dr = r.ReadSingle();
                weather = new WeatherState { Temperature = -14f, Wind = new Vec2(wx, wy), WindSpeed = MathF.Sqrt(wx * wx + wy * wy), Snowfall = sf, Drifting = dr, Cloud = 0.2f };
                int opCount = r.ReadInt32();
                for (int k = 0; k < opCount; k++)
                {
                    var op = new Op(r.ReadByte(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(),
                        r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadByte());
                    if (curStep == injectBugAtStep && k == 0)
                        op = new Op(op.Kind, op.A, op.B, op.C, op.D, op.E, op.F * 1.45f, op.G, op.H, op.EventKind);
                    ApplyOp(field, in op, curDt);
                    result.OpsReplayed++;
                }
                result.StepsReplayed++;
            }
            else if (tag == 9)
            {
                int chkStep = r.ReadInt32();
                ulong recHash = r.ReadUInt64();
                double recMass = r.ReadDouble();
                int n = r.ReadInt32();
                float[] recHTread = new float[n];
                for (int i = 0; i < n; i++) recHTread[i] = r.ReadSingle();

                field.StepGravity(in weather, curDt);
                ulong repHash = field.ComputeStateChecksum();
                result.FinalRecordedMass = recMass;
                result.FinalReplayedMass = field.TotalMass;

                if (repHash != recHash && result.FirstDivergenceStep < 0)
                {
                    result.FirstDivergenceStep = chkStep;
                    float worst = 0f;
                    int worstIdx = -1;
                    int m = Math.Min(n, field.Count);
                    for (int i = 0; i < m; i++)
                    {
                        float d = MathF.Abs(recHTread[i] - field.HTread[i]);
                        if (d > worst)
                        {
                            worst = d;
                            worstIdx = i;
                            result.RecordedDepthM = recHTread[i];
                            result.ReplayedDepthM = field.HTread[i];
                        }
                    }
                    result.FirstDivergenceNode = worstIdx;
                    result.FirstDivergenceWorldX = worstIdx >= 0 ? topo.Nodes[worstIdx].X : 0f;
                    result.MaxDepthDeltaMm = worst * 1000f;
                }
            }
            else throw new InvalidDataException($"Unknown VOSR v6 tag {tag}");
        }
        return result;
    }
}
