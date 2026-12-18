using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace VostokSnowVerify;

// Keep this path callable against the 6757e2a binary as well as the current assembly.
internal static class MapFixtureReplay
{
    private static WeatherRect Rect(JsonElement r) => new(r.GetProperty("Left").GetSingle(), r.GetProperty("Bottom").GetSingle(),
        r.GetProperty("Right").GetSingle(), r.GetProperty("Top").GetSingle());
    private static Vec2 Point(JsonElement p) => new(p.GetProperty("X").GetSingle(), p.GetProperty("Y").GetSingle());

    internal static int Run(string snapshot, string output, WeatherConfig cfg, bool match, string baseline = null)
    {
        Directory.CreateDirectory(output);
        using var doc = JsonDocument.Parse(File.ReadAllText(snapshot));
        JsonElement root = doc.RootElement;
        var grid = ReadGrid(root, cfg);
        return Report(grid, root, cfg, output, match, baseline);
    }

    internal static WeatherGrid ReadGrid(JsonElement root, WeatherConfig cfg)
    {
        var grid = new WeatherGrid(Rect(root.GetProperty("Bounds")), root.GetProperty("Cell").GetSingle(), cfg.MaximumCells);
        foreach (var h in root.GetProperty("hulls").EnumerateArray()) grid.Paint(Rect(h.GetProperty("bounds")), false, true);
        foreach (var s in root.GetProperty("shapes").EnumerateArray())
        {
            int owner = s.GetProperty("owner").GetInt32(), shape = grid.Geometry.Count;
            ulong source = s.GetProperty("source").GetUInt64();
            bool supports = s.GetProperty("supports").GetBoolean();
            if (s.GetProperty("gate").GetBoolean())
            {
                int g = grid.AddGate(Rect(s.GetProperty("bounds")), source, owner);
                grid.SetGate(g, s.GetProperty("open").GetBoolean(), supports);
                continue;
            }
            var vertices = s.GetProperty("vertices").EnumerateArray().Select(Point).ToArray();
            grid.PaintConvex(vertices, !s.TryGetProperty("shadow", out var shadow) || shadow.GetBoolean(), owner < 65536, source, supports, owner);
            if (s.TryGetProperty("prefab", out var prefab)) grid.Geometry.MarkSnowFoundation(shape, prefab.GetString());
            if (s.GetProperty("stairs").GetBoolean()) grid.Geometry.MarkSnowStairs(shape);
            if (s.GetProperty("platform").GetBoolean()) grid.Geometry.MarkSnowPlatform(shape);
        }
        grid.Seal(); grid.SetPenetration(root.GetProperty("Penetration").GetSingle());
        return grid;
    }

    private static int Report(WeatherGrid grid, JsonElement root, WeatherConfig cfg, string output, bool match, string baseline)
    {
        var topo = SnowTopology.Build(grid); var field = new SnowField(topo, cfg);
        field.SeedEquilibrium(cfg.InitialDepth, root.TryGetProperty("windX", out var wx) ? wx.GetSingle() : 0f, cfg.InitialDensity);
        const string coordSystem = "weather_local_m_y_up";
        using var writer = File.CreateText(Path.Combine(output, "segments.csv"));
        writer.WriteLine("chain,shape,source,owner,x0,y0,x1,y1,flags,weld,coords");
        using var nodes = File.CreateText(Path.Combine(output, "nodes.csv"));
        nodes.WriteLine("chain,shape,x,y,width,back,tread,sky,distLeftEave,distRightEave,coords");
        foreach (var chain in topo.Chains)
        {
            foreach (ref readonly var seg in topo.Segments.AsSpan(chain.SegmentStart, chain.SegmentCount))
                writer.WriteLine(FormattableString.Invariant($"{chain.Id},{seg.Shape},{(seg.Shape >= 0 ? grid.Geometry.SnowSurfaceId(seg.Shape) : 0)},{(seg.Shape >= 0 ? grid.Geometry.SnowOwner(seg.Shape) : 0)},{seg.A.X:R},{seg.A.Y:R},{seg.B.X:R},{seg.B.Y:R},{(int)seg.Flags},{seg.IsWeldStart},{coordSystem}"));
            for (int i = chain.NodeStart; i < chain.NodeStart + chain.NodeCount; i++)
            {
                ref readonly var n = ref topo.Nodes[i];
                nodes.WriteLine(FormattableString.Invariant($"{chain.Id},{n.Shape},{n.X:R},{n.GroundY:R},{n.Width:R},{field.HBack[i]:R},{field.HTread[i]:R},{n.SkyExposure:R},{n.DistLeftEave:R},{n.DistRightEave:R},{coordSystem}"));
            }
        }
        ulong live = root.GetProperty("layout").GetUInt64();
        string stats = FormattableString.Invariant($"map={root.GetProperty("map").GetString()} coords={coordSystem} mvid={typeof(SnowTopology).Module.ModuleVersionId} fixtures={grid.Geometry.Count} chains={topo.Chains.Length} nodes={topo.Nodes.Length} welds={topo.Stats.WeldedSeamCount} eaves={topo.Stats.FreeEaveCount} longest={topo.Stats.MaxChainLengthMetres:F3}m layout={topo.LayoutHash} captured={live} match={live == topo.LayoutHash}");
        File.WriteAllText(Path.Combine(output,"stats.txt"),stats); Console.WriteLine(stats);
        if (baseline != null) PlacementDiff(grid, root, topo, Path.Combine(baseline,"segments.csv"), output);
        return match && live != topo.LayoutHash ? 1 : 0;
    }

    // Sweep each original support in its own x/y plane (a higher roof at the same x is not a match).
    private static void PlacementDiff(WeatherGrid grid, JsonElement root, SnowTopology topo, string original, string output)
    {
        var shapes = root.GetProperty("shapes").EnumerateArray().ToArray();
        var rooms = root.GetProperty("hulls").EnumerateArray().Select(h => (Id:h.GetProperty("id").GetInt32(), R:Rect(h.GetProperty("bounds")))).Where(h=>!grid.IsAtmosphereHull(h.R)).ToArray();
        var trace = new List<(string Stage,int Shape,Vec2 A,Vec2 B,int Blocker)>();
        if (SnowTopology.Build(grid,(stage,id,a,b,blocker)=>trace.Add((stage,id,a,b,blocker))).LayoutHash != topo.LayoutHash)
            throw new InvalidDataException("Tracing changed the topology");
        var geo=grid.Geometry;
        string Id(int s) => s<0 ? "weld" : geo.IsGate(s) ? "gap:"+(-geo.SnowOwner(s)-65536) : (geo.SnowOwner(s)>=65536?"terrain:":"structure:")+Math.Abs(geo.SnowOwner(s));
        string Blocker(string stage,int b) => b<0 ? "" : stage=="room" ? "hull:"+rooms[b].Id : Id(b);
        using var stages=File.CreateText(Path.Combine(output,"placement_stages.csv"));
        stages.WriteLine("stage,support,x0,y0,x1,y1,blocker");
        foreach(var t in trace) stages.WriteLine(FormattableString.Invariant($"{t.Stage},{Id(t.Shape)},{t.A.X:R},{t.A.Y:R},{t.B.X:R},{t.B.Y:R},{Blocker(t.Stage,t.Blocker)}"));
        using var csv = File.CreateText(Path.Combine(output,"placement_diff.csv"));
        csv.WriteLine("status,oldChain,supportOwner,supportSource,supportPrefab,x0,y0,x1,y1,reason,blockerIds,supportId,oldBridge");
        foreach (string line in File.ReadLines(original).Skip(1))
        {
            string[] v = line.Split(','); float F(int i)=>float.Parse(v[i],CultureInfo.InvariantCulture);
            int shape=int.Parse(v[1]); float left=F(4), right=F(6), y=F(5), slope=(F(7)-y)/(right-left);
            bool bridge=((SnowNodeFlags)int.Parse(v[8]) & SnowNodeFlags.Bridge)!=0;
            float Y(float x)=> y+(x-left)*slope;
            var cuts=new SortedSet<float>{left,right}; void Cut(float x){if(x>left && x<right) cuts.Add(x);}
            void CutSpan(Vec2 a,Vec2 b, float tolerance)
            {
                if(b.X<=left || a.X>=right || b.X<=a.X)return;
                Cut(a.X); Cut(b.X); float d0=a.Y-Y(a.X),d1=b.Y-Y(b.X);
                if(Math.Abs(d1-d0)<1e-6f)return;
                void Cross(float d){float t=(d-d0)/(d1-d0);if(t>0 && t<1)Cut(a.X+t*(b.X-a.X));}
                Cross(-tolerance);Cross(tolerance);
            }
            foreach(var s in topo.Segments) CutSpan(s.A,s.B,.004f);
            var history=trace.Where(t=>t.Shape==shape && t.B.X>left && t.A.X<right).ToArray();
            foreach(var t in history) CutSpan(t.A,t.B,.016f);
            (string status,string why,string ids) Classify(float x)
            {
                float yy=Y(x); foreach(var s in topo.Segments)
                    if(x>=s.A.X && x<=s.B.X && MathF.Abs(s.A.Y+(x-s.A.X)*(s.B.Y-s.A.Y)/(s.B.X-s.A.X)-yy)<=.004f) return ("kept","exposed support","");
                if(!bridge && shape>=0 && geo.IsSnowStairs(shape)) return ("removed","stairs",Id(shape));
                if(!bridge && shape>=0 && geo.IsGate(shape)) { var r=geo.SnowBounds(shape); if(r.Top-r.Bottom>r.Right-r.Left)return ("removed","vertical Door -> Gap",Id(shape)); }
                var at=history.Where(t=>x>=t.A.X && x<=t.B.X && MathF.Abs(t.A.Y+(x-t.A.X)*(t.B.Y-t.A.Y)/(t.B.X-t.A.X)-yy)<=.016f).ToArray();
                var blockers=at.Where(t=>t.Blocker>=0).ToArray();
                if(blockers.Length>0)return ("removed",string.Join(" + ",blockers.Select(t=>t.Stage).Distinct()),string.Join("|",blockers.Select(t=>Blocker(t.Stage,t.Blocker)).Distinct()));
                if(bridge || shape<0)return ("removed","old weld bevel or unsupported gap","");
                bool Has(string stage)=>at.Any(t=>t.Stage==stage);
                string why=Has("short chain")?"isolated chain <0.30m":Has("exposed")?"weld join re-trimmed":Has("envelope")?"clearance / outward exposure":Has("clipped")?"upper envelope":Has("edge")?"residual clip <0.015m":"old welded endpoint outside physical edge";
                return ("removed",why,"");
            }
            var xs=cuts.ToArray(); var state=Classify((xs[0]+xs[1])*.5f);float from=left;
            void Row(float to){csv.WriteLine(FormattableString.Invariant($"{state.status},{v[0]},{v[3]},{v[2]},{(shape<0?"weld":shapes[shape].GetProperty("prefab").GetString())},{from:R},{Y(from):R},{to:R},{Y(to):R},{state.why},{state.ids},{Id(shape)},{bridge}"));}
            for(int i=1;i<xs.Length-1;i++){var next=Classify((xs[i]+xs[i+1])*.5f);if(next!=state){Row(xs[i]);from=xs[i];state=next;}}
            Row(right);
        }
    }
}
