using System;
using System.Collections.Generic;
using System.Globalization;
using Barotrauma;
using Barotrauma.Lights;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace Vostok.Diagnostics;

/// <summary>
/// Unified In-Engine Automated Anomaly Watchdog.
/// Scans live SnowField, SnowFlights, SnowParticles, Characters/Limbs, BOV Vehicles,
/// LightManager/WeatherLight, Replication, and Frame Timings on the main thread.
/// </summary>
internal static class DiagnosticAudit
{
    internal sealed class Finding
    {
        public string Severity; // "error" | "warn"
        public string Category; // "snow_geometry" | "snow_physics" | "particles" | "animation" | "vehicle" | "lighting" | "network" | "performance"
        public float WorldX;
        public float WorldY;
        public string Message;
    }

    internal sealed class Report
    {
        public string TimestampUtc;
        public string BuildMvid;
        public bool Passed;
        public int ErrorCount;
        public int WarningCount;
        public List<Finding> Findings = new();
        public Dictionary<string, double> Metrics = new();
    }

    internal static Report Run(WeatherRect? roi = null)
    {
        var report = new Report
        {
            TimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            BuildMvid = typeof(DiagnosticAudit).Module.ModuleVersionId.ToString("D")
        };

        void Add(string sev, string cat, float x, float y, string msg)
        {
            if (report.Findings.Count < 128)
                report.Findings.Add(new Finding { Severity = sev, Category = cat, WorldX = x, WorldY = y, Message = msg });
            if (sev == "error") report.ErrorCount++;
            else report.WarningCount++;
        }

        SnowField snow = SnowRuntime.Field;
        if (snow != null)
        {
            AuditSnowField(snow, roi, report, Add);
            AuditFlightsAndParticles(snow, WeatherClient.Particles, report, Add);
        }
        else if (WeatherService.Active)
        {
            Add("warn", "snow_physics", 0f, 0f, "WeatherService active but SnowRuntime.Field is null");
        }

        AuditCharacters(snow, report, Add);
        AuditVehicles(snow, report, Add);
        AuditLightingAndPerf(report, Add);

        report.Passed = report.ErrorCount == 0;
        return report;
    }

    private static void AuditSnowField(SnowField snow, WeatherRect? roi, Report report, Action<string, string, float, float, string> add)
    {
        SnowTopology topo = snow.Topology;
        int count = snow.Count;
        int nanCount = 0, spikeCount = 0, strataDesync = 0, overClearance = 0;
        float maxSpike = 0f, maxDepth = 0f;
        float worstSpikeX = 0f;

        for (int c = 0; c < topo.Chains.Length; c++)
        {
            ref readonly SnowChain ch = ref topo.Chains[c];
            for (int k = 0; k < ch.NodeCount; k++)
            {
                int i = ch.NodeStart + k;
                ref readonly SnowTopologyNode cell = ref topo.Nodes[i];
                if (roi.HasValue && (cell.RightX < roi.Value.Left || cell.LeftX > roi.Value.Right ||
                    cell.GroundY + snow.MaximumDepth < roi.Value.Bottom || cell.GroundY > roi.Value.Top))
                    continue;

                float hb = snow.HBack[i], ht = snow.HTread[i], rho = snow.Density[i], cr = snow.Crust[i], st = snow.Stain[i];
                if (!float.IsFinite(hb + ht + rho + cr + st) || hb < 0f || ht < 0f || rho < 0f)
                {
                    nanCount++;
                    if (nanCount <= 3) add("error", "snow_physics", cell.X, cell.GroundY, $"Non-finite or negative SnowField[{i}] hb={hb} ht={ht} rho={rho}");
                    continue;
                }

                float d = hb * cell.InvNormalY;
                if (d > maxDepth) maxDepth = d;
                if (ht > hb + 0.002f)
                {
                    strataDesync++;
                    if (strataDesync <= 3) add("warn", "snow_geometry", cell.X, cell.GroundY + d, $"HTread ({ht:F3}) > HBack ({hb:F3}) at node {i}");
                }
                if (d > cell.Clearance + 0.02f)
                {
                    overClearance++;
                    if (overClearance <= 3) add("error", "snow_geometry", cell.X, cell.GroundY + d, $"Depth {d:F3}m exceeds clearance {cell.Clearance:F3}m at node {i}");
                }
                if (k > 0 && k < ch.NodeCount - 1)
                {
                    float yC = cell.GroundY + d;
                    float yL = topo.Nodes[i - 1].GroundY + snow.Depth(i - 1);
                    float yR = topo.Nodes[i + 1].GroundY + snow.Depth(i + 1);
                    float spike = yC - 0.5f * (yL + yR);
                    if (spike > maxSpike) { maxSpike = spike; worstSpikeX = cell.X; }
                    if (spike > 0.055f && yC > yL + 0.04f && yC > yR + 0.04f)
                    {
                        spikeCount++;
                        if (spikeCount <= 4) add("error", "snow_geometry", cell.X, yC, $"Sharp spike +{spike * 100f:F1}cm at node {i}");
                    }
                }
            }
        }

        report.Metrics["snow_nodes"] = count;
        report.Metrics["snow_total_mass_kg"] = snow.TotalMass;
        report.Metrics["snow_max_depth_m"] = maxDepth;
        report.Metrics["snow_max_local_spike_cm"] = maxSpike * 100.0;
        report.Metrics["snow_spike_count"] = spikeCount;
        report.Metrics["snow_strata_desync"] = strataDesync;
        if (spikeCount > 0) report.Metrics["snow_worst_spike_x"] = worstSpikeX;
    }

    private static void AuditFlightsAndParticles(SnowField snow, SnowParticles particles, Report report, Action<string, string, float, float, string> add)
    {
        int badFlights = 0;
        SnowFlights fl = snow.Flights;
        foreach (int id in fl.Active)
        {
            ref readonly SnowFlights.Flight f = ref fl.At(id);
            Vec2 ext = SnowFlights.HalfExtents(in f);
            float ratio = MathF.Max(ext.X, ext.Y) / MathF.Max(1e-4f, MathF.Min(ext.X, ext.Y));
            if (!float.IsFinite(f.Position.X + f.Position.Y + ext.X + ext.Y) || ext.X > 0.35f || ext.Y > 0.35f || ratio > 6.5f)
            {
                badFlights++;
                if (badFlights <= 3) add("error", "particles", f.Position.X, f.Position.Y, $"Malformed SnowFlight slot {id}: ext=({ext.X:F3},{ext.Y:F3}) aspect={f.Aspect:F2}");
            }
        }

        int badParticles = 0;
        if (particles != null)
        {
            foreach (int id in particles.Active)
            {
                ref readonly SnowParticles.Item p = ref particles.At(id);
                if (!float.IsFinite(p.Position.X + p.Position.Y + p.Radius + p.Length) || p.Radius > 0.45f || p.Length > 1.2f)
                {
                    badParticles++;
                    if (badParticles <= 3) add("error", "particles", p.Position.X, p.Position.Y, $"Malformed SnowParticle slot {id}: r={p.Radius:F3} len={p.Length:F3}");
                }
            }
        }
        report.Metrics["snow_flights_count"] = fl.Count;
        report.Metrics["snow_particles_count"] = particles?.Count ?? 0;
        report.Metrics["snow_bad_flights"] = badFlights;
        report.Metrics["snow_bad_particles"] = badParticles;
    }

    private static void AuditCharacters(SnowField snow, Report report, Action<string, string, float, float, string> add)
    {
        int total = 0, clipped = 0;
        foreach (Character c in Character.CharacterList)
        {
            if (c == null || c.Removed || !c.Enabled || c.AnimController == null) continue;
            total++;
            if (snow == null || c.CurrentHull != null || c.InWater) continue;
            foreach (Limb limb in c.AnimController.Limbs)
            {
                if (limb == null || limb.IsSevered || (limb.type != LimbType.LeftFoot && limb.type != LimbType.RightFoot)) continue;
                Vec2 foot = WeatherMap.Local(limb.WorldPosition);
                int id = snow.FindGround(foot, 0.35f, 0.65f);
                if (id < 0) continue;
                float groundY = snow.Topology.Nodes[id].GroundAt(foot.X);
                if (foot.Y < groundY - 0.12f)
                {
                    clipped++;
                    if (clipped <= 3) add("warn", "animation", foot.X, foot.Y, $"Character {c.ID} foot clipped {(groundY - foot.Y) * 100f:F1}cm below support ground");
                }
            }
        }
        report.Metrics["characters_active"] = total;
        report.Metrics["characters_foot_clipped"] = clipped;
    }

    private static void AuditVehicles(SnowField snow, Report report, Action<string, string, float, float, string> add)
    {
        int vehicles = 0, bareUnder = 0;
        IReadOnlyList<MapEntity> list = Submarine.visibleEntities ?? MapEntity.MapEntityList;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] is not Item { Removed: false } item || !WeatherBov.IsVehicle(item)) continue;
            vehicles++;
            if (snow == null) continue;
            Vec2 pos = WeatherMap.Local(item.WorldPosition);
            int id = snow.FindGround(pos, 1.5f, 3.0f);
            if (id < 0) continue;
            float d = snow.TreadDepth(id);
            float bd = snow.Depth(id);
            if (bd > 0.25f && d < 0.025f && (item.body?.LinearVelocity.Length() ?? 0f) < 0.15f)
            {
                bareUnder++;
                add("warn", "vehicle", pos.X, pos.Y, $"Stationary vehicle {item.Prefab.Identifier} (id={item.ID}) has near-bare snow cleft underneath (tread={d * 100f:F1}cm, back={bd * 100f:F1}cm)");
            }
        }
        report.Metrics["vehicles_visible"] = vehicles;
        report.Metrics["vehicles_bare_cleft"] = bareUnder;
    }

    private static void AuditLightingAndPerf(Report report, Action<string, string, float, float, string> add)
    {
        LightManager lm = GameMain.LightManager;
        if (lm != null && !lm.LightingEnabled)
            add("warn", "lighting", 0f, 0f, "LightManager.LightingEnabled is false");

        report.Metrics["weather_prepare_ms"] = WeatherClient.PrepareMilliseconds;
        report.Metrics["weather_draw_ms"] = WeatherClient.DrawMilliseconds;
        report.Metrics["weather_atmo_ms"] = WeatherClient.AtmosphereMilliseconds;
        report.Metrics["snow_ready"] = SnowRuntime.Ready ? 1 : 0;
        report.Metrics["weather_active"] = WeatherService.Active ? 1 : 0;
        report.Metrics["renderdoc_attached"] = RenderDocBridge.Available ? 1 : 0;

        if (WeatherClient.DrawMilliseconds > 6.0f)
            add("warn", "performance", 0f, 0f, $"WeatherClient.DrawMilliseconds high: {WeatherClient.DrawMilliseconds:F2} ms");
    }
}
