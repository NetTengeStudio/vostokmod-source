using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace VostokSnowVerify;

internal static partial class LiveGameVerifier
{
    private static int RunAirfield(Func<string,object,JsonElement> call, Action<string> log, string destination)
    {
        var status = call("/status", null);
        if (status.GetProperty("inRound").GetBoolean()) throw new InvalidOperationException("Single-player capture requires a fresh session");
        call("/scenario/run", new { action="start_sandbox", sub="ВОСТОК-10", seed="vostok-snow-optics" });
        for (int poll=0; poll<100; poll++)
        {
            status = call("/status", null);
            if (status.GetProperty("snowReady").GetBoolean() && status.GetProperty("authority").GetBoolean()) break;
            Thread.Sleep(150);
        }
        if (!status.GetProperty("snowReady").GetBoolean() || !status.GetProperty("authority").GetBoolean())
            throw new InvalidOperationException("Single-player snow field unavailable: " + status);
        call("/scenario/run",new {action="stop_cinematics"});
        var geom = call("/inspect/snow_geometry",null);
        float fx=geom.GetProperty("frame").GetProperty("X").GetSingle(), fy=geom.GetProperty("frame").GetProperty("Y").GetSingle();
        var sites=call("/inspect/stage1_sites",null).GetProperty("sites").GetProperty("flatDeck");
        if (!sites.GetProperty("found").GetBoolean()) throw new InvalidOperationException("Missing measured exterior surface");
        var slots=sites.GetProperty("slots");
        float x=slots[1].GetProperty("x").GetSingle(), floor=slots[1].GetProperty("groundY").GetSingle();
        float wx=fx+x*100, wy=fy+floor*100;
        string surface = Path.Combine(destination, "06_map_topology_overview", "sp_surface_closeup");
        string flightDay = Path.Combine(destination, "04_mi8_whiteout_day");
        string flightNight = Path.Combine(destination, "05_mi8_whiteout_night");
        Directory.CreateDirectory(surface); Directory.CreateDirectory(flightDay); Directory.CreateDirectory(flightNight);
        JsonElement action(object body)=>call("/scenario/run",body);
        void Advance(float seconds)
        {
            var observed = action(new {action="airfield_observe"});
            double start = observed.GetProperty("time").GetDouble();
            for (int poll = 0; poll < 120; poll++)
            {
                if (observed.GetProperty("paused").GetBoolean()) action(new {action="unpause"});
                Thread.Sleep(75);
                observed = action(new {action="airfield_observe"});
                if (observed.GetProperty("time").GetDouble() - start >= seconds) return;
            }
            File.WriteAllText(Path.Combine(destination, "stalled_round.json"), call("/inspect/round", null).ToString());
            throw new InvalidOperationException("Airfield simulation did not advance: " + observed);
        }
        void Weather(string args)=>action(new {action="weather",args});
        void Free(float dx,float dy,float zoom)=>call("/camera",new {mode="free",x=wx+dx,y=wy+dy,zoom});
        string Photo(string dir,string tag)
        {
            var result = call("/capture/frame",new {tag, outDir=dir, fullStages=false,stage1=false});
            var st = call("/status",null);
            File.WriteAllText(Path.Combine(dir,tag+".json"),st.ToString());
            string png = result.GetProperty("framePng").GetString() ?? Path.Combine(dir, tag + ".png");
            log(tag+" "+png+" drawMs="+st.GetProperty("weatherDrawMs"));
            return png;
        }
        static float ComputeMeanAbsDiff(string pngA, string pngB)
        {
            var (wa, ha, a) = PngCodec.ReadRgbaPng(pngA);
            var (wb, hb, b) = PngCodec.ReadRgbaPng(pngB);
            if (wa != wb || ha != hb) return 255f;
            double sum = 0;
            int count = wa * ha;
            for (int i = 0; i < count; i++)
            {
                int o = i * 4;
                sum += Math.Abs(a[o] - b[o]) + Math.Abs(a[o + 1] - b[o + 1]) + Math.Abs(a[o + 2] - b[o + 2]);
            }
            return (float)(sum / (count * 3.0));
        }
        static float ComputeBandMeanLuma(string pngPath, float y0Frac, float y1Frac)
        {
            var (w, h, rgba) = PngCodec.ReadRgbaPng(pngPath);
            int y0 = Math.Clamp((int)(h * y0Frac), 0, h - 1);
            int y1 = Math.Clamp((int)(h * y1Frac), y0 + 1, h);
            double sum = 0;
            int count = 0;
            for (int y = y0; y < y1; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                sum += (0.2126 * rgba[o] + 0.7152 * rgba[o + 1] + 0.0722 * rgba[o + 2]) / 255.0;
                count++;
            }
            return count > 0 ? (float)(sum / count) : 0f;
        }
        Weather("season equinox"); Weather("time 12:00 0"); Weather("set Clear 0"); Weather("wind 7 270 0");
        action(new {action="airfield_actor",x=wx,y=wy+130});
        action(new {action="unpause"});
        Advance(1.0f);
        var ready=action(new {action="airfield_observe"});
        log("Single-player deck "+x.ToString("F2",CultureInfo.InvariantCulture)+" "+floor.ToString("F2",CultureInfo.InvariantCulture)+" "+ready);
        Free(150,65,1.3f);
        action(new {action="character_move",right=true,seconds=1.2f});
        Thread.Sleep(520); Photo(surface,"day_tracks");
        Thread.Sleep(850); Free(140,35,2.3f); Photo(surface,"day_relief");
        Advance(3.2f); string restPng = Photo(surface,"day_relief_rest");
        Weather("set Drifting 0"); Weather("wind 18 270 0"); Advance(2.2f);
        var spinObs = action(new {action="airfield_observe"});
        string spindriftPng = Photo(surface,"deck_spindrift");
        Free(140,35,5.2f); Thread.Sleep(300); Photo(surface,"macro_spindrift"); Free(140,35,2.3f);
        float spinDiff = ComputeMeanAbsDiff(restPng, spindriftPng);
        int spinParticles = spinObs.TryGetProperty("contactParticles", out var spEl) ? spEl.GetInt32() : 0;
        log($"[SANITY] deck_spindrift vs day_relief_rest meanAbsDiff={spinDiff:F2} contactParticles={spinParticles}");
        Weather("set Clear 0"); Weather("wind 3 270 0"); Weather("time 00:00 0"); Advance(0.8f);
        string nightUnlitPng = Photo(surface,"night_unlit");
        float nightSnowLuma = ComputeBandMeanLuma(nightUnlitPng, 0.45f, 0.65f);
        log($"[SANITY] night_unlit snow-band meanLuma={nightSnowLuma:F3}");
        if (nightSnowLuma > 0.34f)
            throw new InvalidOperationException($"REJECT night_unlit: snow band too bright ({nightSnowLuma:F3} > 0.34)");
        var light=action(new {action="equip_flashlight"}); log("Surface flashlight "+light);
        if (!light.GetProperty("moved").GetBoolean() || !light.GetProperty("hasBattery").GetBoolean() || !light.GetProperty("lightIsOn").GetBoolean())
            throw new InvalidOperationException("Airfield flashlight is not equipped and powered: "+light);
        action(new {action="character_move",right=false,aim=true,aimDir=-1,aimY=.77f,seconds=4f});
        Thread.Sleep(400); Photo(surface,"night_flashlight");
        var flare=action(new {action="equip_flare",hand="right"});
        if (!flare.GetProperty("moved").GetBoolean()) throw new InvalidOperationException("Could not equip the airfield flare: "+flare);
        action(new {action="character_move",right=false,shoot=true,aimDir=1,seconds=.25f});
        Thread.Sleep(350); action(new {action="drop_flare",offsetX=240f}); Advance(1.8f);
        Free(200,50,1.45f); Thread.Sleep(250); Photo(surface,"night_flare");
        Weather("wind 4 0 0"); Weather("time 12:00 0"); Weather("set Clear 0");
        var aircraft=action(new {action="airfield_spawn",x=wx+2200,y=wy+1250});
        int id=aircraft.GetProperty("id").GetInt32();
        call("/camera",new {mode="follow_vehicle",itemId=id,x=0,y=40,zoom=.5f});
        var rowsDay = new List<string>{"phase,time_s,hubAGL_m,rpmRatio,vx,vy,rotorParticles,lightsEnabled,weatherDrawMs,pumpNetworkExceptions"};
        var rowsNight = new List<string>{"phase,time_s,hubAGL_m,rpmRatio,vx,vy,rotorParticles,lightsEnabled,weatherDrawMs,pumpNetworkExceptions"};
        JsonElement Flight(string targetDir, List<string> targetRows, string phase, float vx, float vy, bool master, float delay, float zoom = .5f, float camY = 40f, float camX = 0f)
        {
            call("/camera", new { mode = "follow_vehicle", itemId = id, x = camX, y = camY, zoom });
            action(new { action = "airfield_fly", vx, vy, master });
            Advance(delay);
            var seen = action(new { action = "airfield_observe" });
            Photo(targetDir, phase);
            File.WriteAllText(Path.Combine(targetDir, phase + "_aircraft.json"), seen.ToString());
            string V(string key) => seen.GetProperty(key).GetRawText();
            targetRows.Add(string.Join(",", phase, V("time"), V("agl"), V("rpm"), V("vx"), V("vy"), V("cloud"), V("lights"), V("drawMs"), V("exceptions")));
            File.WriteAllLines(Path.Combine(targetDir, "telemetry.csv"), targetRows);
            log("Flight " + targetRows[targetRows.Count - 1]);
            return seen;
        }
        // Fixed-step storyboard: the particle simulation advances 1/60 s per tick, so 9 ticks = 0.15 s exactly.
        // Frames are stepped while the game is paused through /time, never by wall-clock sleeps.
        void Storyboard(string targetDir, string tag, int frames, float step, float zoom, float camY, float camX = 0f)
        {
            Directory.CreateDirectory(targetDir);
            call("/camera", new { mode = "follow_vehicle", itemId = id, x = camX, y = camY, zoom });
            action(new { action = "airfield_fly", vx = 0f, vy = 0f, master = true });
            Advance(0.35f);
            call("/time", new { paused = true });
            Thread.Sleep(250);
            var shots = new List<string>();
            var clocks = new List<double>();
            for (int i = 0; i < frames; i++)
            {
                if (i > 0)
                {
                    for (int guard = 0; guard < 60; guard++)
                    {
                        call("/time", new { stepFrames = 1 });
                        Thread.Sleep(60);
                        if (action(new { action = "airfield_observe" }).GetProperty("simClock").GetDouble() - clocks[i - 1] >= step - 0.002) break;
                    }
                }
                Thread.Sleep(120);
                clocks.Add(action(new { action = "airfield_observe" }).GetProperty("simClock").GetDouble());
                shots.Add(Photo(targetDir, tag + "_f" + i));
            }
            call("/time", new { paused = false });
            for (int i = 0; i < frames; i++)
                log($"[STORYBOARD] {tag}_f{i} simClock={clocks[i]:F4} dt={(i == 0 ? 0 : clocks[i] - clocks[i - 1]):F4} diffToPrev={(i == 0 ? 0f : ComputeMeanAbsDiff(shots[i - 1], shots[i])):F2}");
            for (int i = 1; i < frames; i++)
            {
                float diff = ComputeMeanAbsDiff(shots[i - 1], shots[i]);
                if (diff < 0.05f)
                    throw new InvalidOperationException($"REJECT storyboard {tag}: frame {i} identical to previous (diff={diff:F3}) - static render");
            }
        }
        action(new { action = "reset_timings" });
        var obsApproach = Flight(flightDay, rowsDay, "day_approach", -5.5f, -2.0f, true, 1.8f, .48f, 30f);
        action(new { action = "airfield_fly", vx = -1.5f, vy = -2.2f, master = true });
        Advance(2.0f);
        var obsHover = Flight(flightDay, rowsDay, "day_hover", 0f, 0f, true, 2.8f, .48f, -40f);
        Flight(flightDay, rowsDay, "day_hover_macro_vortex", 0f, 0f, true, 1.0f, 1.15f, -210f);
        Flight(flightDay, rowsDay, "macro_mi8_vortex_day", 0f, 0f, true, 0.4f, 1.50f, -260f, -520f);
        Storyboard(flightDay, "storyboard_mi8_vortex_day", 3, 0.15f, 1.25f, -250f, -480f);
        var obsTakeoff = Flight(flightDay, rowsDay, "day_takeoff", 0.5f, 4.0f, true, 2.0f, .48f, 30f);
        float aglApp = obsApproach.GetProperty("agl").GetSingle();
        float aglHov = obsHover.GetProperty("agl").GetSingle();
        float aglTo = obsTakeoff.GetProperty("agl").GetSingle();
        int hovCloud = obsHover.GetProperty("cloud").GetInt32();
        log($"[SANITY] Mi-8 day AGL: approach={aglApp:F2}m hover={aglHov:F2}m takeoff={aglTo:F2}m rotorParticles={hovCloud}");
        if (hovCloud < 12)
            throw new InvalidOperationException($"REJECT day_hover: rotorParticles={hovCloud} (<12)");
        if (MathF.Abs(aglApp - aglHov) < 0.8f && aglTo - aglHov < 1.2f)
            throw new InvalidOperationException($"REJECT Mi-8 static: approach={aglApp:F2} hover={aglHov:F2} takeoff={aglTo:F2}");
        File.WriteAllText(Path.Combine(flightDay, "timings_mi8_day.json"), call("/status", null).ToString());
        Weather("time 00:00 0"); Advance(0.6f);
        action(new { action = "reset_timings" });
        Flight(flightNight, rowsNight, "night_approach", 1.8f, -3.5f, true, 2.2f, .48f, -10f);
        for (int desc = 0; desc < 4; desc++)
        {
            var obsN = action(new { action = "airfield_observe" });
            if (obsN.GetProperty("agl").GetSingle() <= 6.2f) break;
            action(new { action = "airfield_fly", vx = 0.4f, vy = -3.2f, master = true });
            Advance(0.8f);
        }
        Flight(flightNight, rowsNight, "night_hover", 0f, 0f, true, 2.8f, .48f, -50f);
        Flight(flightNight, rowsNight, "macro_mi8_vortex_night", 0f, 0f, true, 0.4f, 1.50f, -260f, -480f);
        Storyboard(flightNight, "storyboard_mi8_vortex_night", 3, 0.15f, 1.25f, -250f, -480f);
        Flight(flightNight, rowsNight, "night_beacon", 0f, 0f, true, 0.8f, .48f, -50f);
        Flight(flightNight, rowsNight, "night_lights_off", 0f, 3.0f, true, 1.8f, .48f, 10f);
        File.WriteAllText(Path.Combine(flightNight, "timings_mi8_night.json"), call("/status", null).ToString());
        return 0;
    }
}
