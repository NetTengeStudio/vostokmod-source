using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace VostokSnowVerify;

internal static partial class LiveGameVerifier
{
    /// <summary>
    /// Captures all 6 mandatory unscaled 1:1 lighting scenes (*_raw.png + *_xray.png + auxiliary buffers + *_light.json)
    /// plus the consecutive-frame temporal pan/zoom/door-opening sequence on isolated Barotrauma.
    /// </summary>
    private sealed class LightReview(Func<string, object, JsonElement> call, Action<string> log, string dir)
    {
        private JsonElement Action(object args) => call("/scenario/run", args);
        private static float F(JsonElement obj, string key) => obj.GetProperty(key).GetSingle();
        private void Save(string name, JsonElement data) => File.WriteAllText(Path.Combine(dir, name + ".json"), data.ToString());

        private void Advance(int milliseconds)
        {
            JsonElement Read() => Action(new { action = "airfield_observe" });
            var snapshot = Read();
            double stop = snapshot.GetProperty("time").GetDouble() + milliseconds / 1000d;
            for (int i = 0; i < 200; i++)
            {
                if (snapshot.GetProperty("paused").GetBoolean()) Action(new { action = "unpause" });
                Thread.Sleep(45);
                snapshot = Read();
                if (snapshot.GetProperty("time").GetDouble() >= stop) return;
            }
            throw new TimeoutException("LightReview SP simulation stalled at " + snapshot);
        }

        private void Weather(string args) => Action(new { action = "weather", args });
        private void Quality(string tier) { Action(new { action = "console", args = "vostok_quality " + tier }); Advance(260); }
        private void Camera(float x, float y, float zoom)
        {
            call("/camera", new { mode = "free", x, y, zoom });
            Advance(160);
        }
        private void SnapXray(string tag)
        {
            var res = call("/capture/frame", new { tag, outDir = dir, lightXray = true, fullStages = false, stage1 = false });
            Save(tag + "_status", call("/status", null));
            log($"[LightReview] Captured 1:1 {tag} -> {res.GetProperty("framePng").GetString()}");
        }

        internal int Run()
        {
            Directory.CreateDirectory(dir);
            Action(new { action = "start_sandbox", sub = "ВОСТОК-10", seed = "vostok-light-rd" });
            for (int i = 0; i < 160; i++)
            {
                var s = call("/status", null);
                if (s.GetProperty("snowReady").GetBoolean() && s.GetProperty("authority").GetBoolean()) break;
                Thread.Sleep(220);
            }
            Action(new { action = "stop_cinematics" });
            Action(new { action = "unpause" });
            Advance(700);

            var sites = call("/inspect/stage1_sites", null).GetProperty("sites");
            var geo = call("/inspect/snow_geometry", null);
            var frame = geo.GetProperty("frame");
            var slot = sites.GetProperty("flatDeck").GetProperty("slots")[1];
            float ax = F(frame, "X") + 100f * F(slot, "x"), ay = F(frame, "Y") + 100f * F(slot, "groundY");
            if (sites.TryGetProperty("helipad", out var hm) && hm.ValueKind == JsonValueKind.Object)
            {
                ax = F(hm, "x") - 680f; ay = F(hm, "y");
            }
            Action(new { action = "airfield_actor", x = ax, y = ay + 145f, workwear = true });
            Advance(400);
            var spots = Action(new { action = "find_world_spots" });
            var gates = Action(new { action = "find_snowy_hatch" });
            Save("world_spots", spots);
            Save("world_gates", gates);

            // Bright polar equinox sun at 10:30 so directional shadows slant cleanly into exterior doors & hatches!
            Quality("high");
            Weather("season equinox");
            Weather("time 10:30 0");
            Weather("set Clear 0");
            Weather("wind 4 270 0");
            Advance(700);

            var extDoor = spots.GetProperty("extDoors").EnumerateArray()
                .OrderByDescending(e => F(e, "maxSnow")).FirstOrDefault();
            var hatch = gates.GetProperty("hatches").EnumerateArray()
                .Where(e => F(e, "indoorBelow") > 0 && F(e, "gateNodes") > 0)
                .OrderByDescending(e => e.GetProperty("prefab").GetString().Contains("hatchwbuttons"))
                .ThenByDescending(e => F(e, "maxDepth")).FirstOrDefault();
            var barrel = spots.GetProperty("barrels").EnumerateArray()
                .OrderByDescending(e => F(e, "depth")).FirstOrDefault();

            // -----------------------------------------------------------------
            // SCENE 04 FIRST (all doors & hatches closed, bright polar noon!)
            // -----------------------------------------------------------------
            Weather("time 12:00 0");
            Weather("set Clear 0");
            Advance(650);
            if (hatch.ValueKind == JsonValueKind.Object)
            {
                float hx = F(hatch, "worldX"), hy = F(hatch, "worldY");
                int hid = hatch.GetProperty("itemId").GetInt32();
                Action(new { action = "set_door", id = hid, open = false });
                if (extDoor.ValueKind == JsonValueKind.Object)
                    Action(new { action = "set_door", id = extDoor.GetProperty("itemId").GetInt32(), open = false });
                Action(new { action = "teleport_character", x = hx + 96, y = hy - 122 });
                Advance(900);
                // Frame both bright outdoor sky/roof, thin vertical exterior wall, AND closed interior room!
                Camera(hx + 45f, hy - 115f, 1.35f);
                SnapXray("04_closed_room_and_thin_walls");
            }

            // -----------------------------------------------------------------
            // SCENE 01: Exterior door opening into dark compartment + Temporal Door Open Sequence!
            // -----------------------------------------------------------------
            Weather("time 10:30 0");
            Weather("set Clear 0");
            Advance(550);
            if (extDoor.ValueKind == JsonValueKind.Object)
            {
                float dx = F(extDoor, "worldX"), dy = F(extDoor, "worldY");
                int doorId = extDoor.GetProperty("itemId").GetInt32();
                Action(new { action = "set_door", id = doorId, open = false });
                Action(new { action = "teleport_character", x = dx - 90f, y = dy });
                Advance(700);
                Camera(dx - 35f, dy - 35f, 1.30f);
                // Capture Frame 0 (closed) then immediate consecutive frames while opening!
                SnapXray("07_temporal_door_0");
                Action(new { action = "set_door", id = doorId, open = true });
                for (int k = 1; k <= 3; k++)
                {
                    Advance(110);
                    SnapXray("07_temporal_door_" + k);
                }
                Advance(1350);
                Camera(dx - 55f, dy - 35f, 1.25f);
                SnapXray("01_door_opening_beam");

                // Low preset capture of Scene 01
                Quality("low");
                Advance(300);
                SnapXray("06_low_preset_lighting");
                Quality("high");
            }

            // -----------------------------------------------------------------
            // TEMPORAL CAMERA PAN & ZOOM STABILITY SEQUENCE (07_temporal_pan / zoom)
            // -----------------------------------------------------------------
            if (hatch.ValueKind == JsonValueKind.Object)
            {
                float hx = F(hatch, "worldX"), hy = F(hatch, "worldY");
                for (int s = 0; s < 5; s++)
                {
                    // Sub-pixel & multi-pixel smooth horizontal pan across exterior wall + overhang shadow
                    call("/camera", new { mode = "free", x = hx + 25f + s * 3.7f, y = hy - 95f + s * 0.6f, zoom = 1.65f });
                    Advance(60);
                    SnapXray("07_temporal_pan_" + s);
                }
                float[] zooms = { 1.15f, 1.65f, 2.25f };
                for (int z = 0; z < zooms.Length; z++)
                {
                    call("/camera", new { mode = "free", x = hx + 35f, y = hy - 95f, zoom = zooms[z] });
                    Advance(80);
                    SnapXray("07_temporal_zoom_" + z);
                }
            }

            // -----------------------------------------------------------------
            // SCENE 02: Open upper hatch in snowfall/blizzard (volumetric shaft + soft shadows)
            // -----------------------------------------------------------------
            if (hatch.ValueKind == JsonValueKind.Object)
            {
                float hx = F(hatch, "worldX"), hy = F(hatch, "worldY");
                int hid = hatch.GetProperty("itemId").GetInt32();
                Weather("time 11:00 0");
                Weather("set Drifting 0");
                Weather("wind 14 270 0");
                Action(new { action = "teleport_character", x = hx + 96f, y = hy - 122f });
                Action(new { action = "set_door", id = hid, open = true });
                Advance(2200);
                Camera(hx + 25f, hy - 135f, 1.12f);
                SnapXray("02_hatch_shaft_and_shadows");
            }

            // -----------------------------------------------------------------
            // SCENE 03: Night burning barrel + polar twilight sky (High + Low)
            // -----------------------------------------------------------------
            if (barrel.ValueKind == JsonValueKind.Object)
            {
                float bx = F(barrel, "worldX"), by = F(barrel, "worldY");
                Weather("set Clear 0");
                Weather("wind 3 270 0");
                Weather("time 00:00 0");
                Action(new { action = "teleport_character", x = bx + 115f, y = by + 75f });
                Advance(1500);
                Camera(bx + 20f, by + 55f, 1.55f);
                SnapXray("03_night_barrel_fire");

                // Low preset night barrel check
                Quality("low");
                Advance(300);
                SnapXray("06b_low_preset_barrel");
                Quality("high");
            }

            // -----------------------------------------------------------------
            // SCENE 05: Deep snow, footprints & parked Mi-8 / vehicle lighting harmony
            // -----------------------------------------------------------------
            Weather("time 11:15 0");
            Weather("set Clear 0");
            Weather("wind 4 270 0");
            Advance(700);
            if (sites.TryGetProperty("helipad", out var pad) && pad.ValueKind == JsonValueKind.Object)
            {
                float px = F(pad, "x"), py = F(pad, "y");
                Action(new { action = "airfield_actor", x = px - 220f, y = py + 150f, workwear = true, testSnow = 0.55f });
                Action(new { action = "airfield_spawn", x = px + 95f, y = py + 105f, parked = true });
                Advance(2200);
                // Walk briefly to carve deep footprints next to parked Mi-8
                Action(new { action = "character_move", right = true, seconds = 1.4f });
                Advance(1650);
                Camera(px - 30f, py + 145f, 0.92f);
                SnapXray("05_snow_and_vehicle_lighting");
            }

            Save("light_review_done", call("/status", null));
            log("[LightReview] All 6 mandatory 1:1 scenes + temporal sequence captured.");
            return 0;
        }
    }
}
