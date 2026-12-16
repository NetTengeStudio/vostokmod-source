using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace VostokSnowVerify;

internal static partial class LiveGameVerifier
{
    // The isolated host supplies real camera coordinates and Door IDs for this map revision.
    private sealed class SnowReview(Func<string, object, JsonElement> call, Action<string> log, string dir)
    {
        private JsonElement Action(object args) => call("/scenario/run", args);
        private static float F(JsonElement obj, string key) => obj.GetProperty(key).GetSingle();
        private void Save(string name, JsonElement data) => File.WriteAllText(Path.Combine(dir, name + ".json"), data.ToString());
        private bool singlePlayer;
        private void Advance(int milliseconds)
        {
            if (!singlePlayer) { Thread.Sleep(milliseconds); return; }
            JsonElement Read() => Action(new { action="airfield_observe" });
            var snapshot = Read();
            double stop = snapshot.GetProperty("time").GetDouble() + milliseconds / 1000d;
            for (int i=0; i<180; i++)
            {
                if (snapshot.GetProperty("paused").GetBoolean()) Action(new { action="unpause" });
                Thread.Sleep(55);
                snapshot = Read();
                if (snapshot.GetProperty("time").GetDouble() >= stop) return;
            }
            Save("stalled", call("/inspect/round",null));
            throw new TimeoutException("SP simulation stalled at " + snapshot);
        }
        private void Camera(float x,float y,float zoom)
        {
            call("/camera", new { mode="free", x, y, zoom });
            Advance(180);
        }
        private void Frame(string tag)
        {
            call("/capture/frame", new {tag, outDir=dir, fullStages=false, stage1=false});
            Save(tag, call("/status", null));
            log("Captured " + tag);
        }
        private void Site(string tag, float x, float y, float zoom)
        {
            Camera(x,y,zoom);
            Frame(tag);
        }
        private void Firelight()
        {
            var spots=Action(new {action="find_world_spots"});
            var barrel = spots.GetProperty("barrels").EnumerateArray().OrderByDescending(e=>F(e,"depth")).FirstOrDefault();
            if (barrel.ValueKind == JsonValueKind.Object)
            {
                float x=F(barrel,"worldX"),y=F(barrel,"worldY");
                Save("burners_start",spots);
                Action(new {action="teleport_character",x=x+72,y=y+90});
                Advance(850);
                Save("burners",Action(new {action="find_world_spots"}));
                Site("barrel",x,y+48,1.10f);
                Site("barrel_detail",x+16,y+35,2.62f);
                if (Environment.GetEnvironmentVariable("VOSTOK_REVIEW_FOCUS") == "snow")
                {
                    Action(new {action="teleport_character",x=x+330,y=y+120});
                    Advance(8000);
                    Site("melt_macro",x,y+5,4.0f);
                    Site("melt_normal",x,y+10,1.3f);
                    Save("melt_state", Action(new {action="find_world_spots"}));
                }
                Action(new {action="weather",args="time 00:00 0"});
                Advance(1350);
                Site("barrel_night",x+15,y+35,2.18f);
                Action(new {action="weather",args="set Snowfall 0"});
                Advance(820);
                Frame("barrel_snow");
                var end=Action(new {action="find_world_spots"});
                Save("burners_end",end);
                var fire=end.GetProperty("barrels").EnumerateArray().First(e=>F(e,"itemId")==F(barrel,"itemId"));
                log($"Barrel heat={F(fire,"heatWatts")} W near={F(fire,"nearFlux")} far={F(fire,"farFlux")} melt={F(fire,"meltedKg")-F(barrel,"meltedKg")} kg");
                Action(new {action="weather",args="time 12:00 0"});
                Action(new {action="weather",args="set Clear 0"});
            }
        }
        internal void Openings(bool mp)
        {
            var spots = Action(new {action="find_world_spots"});
            var gates = Action(new {action="find_snowy_hatch"});
            Save("spots",spots);
            Save("gates",gates);
            var door = spots.GetProperty("extDoors").EnumerateArray().OrderByDescending(e=>F(e,"maxSnow")).FirstOrDefault();
            var hatch = gates.GetProperty("hatches").EnumerateArray().Where(e=>F(e,"indoorBelow")>0 && F(e,"gateNodes")>0)
                .Where(e=>!e.GetProperty("isOpen").GetBoolean() && F(e,"maxDepth")>.025f)
                .OrderByDescending(e=>e.GetProperty("prefab").GetString().Contains("hatchwbuttons"))
                .ThenByDescending(e=>F(e,"maxDepth")).FirstOrDefault();
            if (door.ValueKind == JsonValueKind.Object)
            {
                float x=F(door,"worldX"), y=F(door,"worldY");
                Site("door_closed",x,y,1.05f);
                Action(new {action="set_door",id=door.GetProperty("itemId").GetInt32(),open=true});
                Advance(1850);
                Site("door_open",x,y-70,2.25f);
                Site("door_sill",x,y-90,4.25f);
            }
            if (hatch.ValueKind == JsonValueKind.Object)
            {
                float x=F(hatch,"worldX"), y=F(hatch,"worldY");
                void Mass(string tag)=>Save("mass_"+tag, Action(new {action="hatch_mass_stats",localX=F(hatch,"localX"),localY=F(hatch,"localY")}));
                if(mp)
                {
                    // The server streams ballistic fragments within 100 m of the
                    // player. A detached camera does not move that interest area.
                    Action(new {action="teleport_mp",x=x+96f,y=y-122f});
                    Advance(940);
                }
                if (!mp)
                {
                    Action(new {action="teleport_character", x=x+96, y=y-122});
                    Advance(650);
                    Site("light_normal", x + 110, y - 64, 1.15f);
                    for (int step = 0; step < 6; ++step)
                    {
                        float pan = step == 5 ? 102.5f : .89f * step;
                        Site("light_pan_" + step, x + 27 + pan, y - 90 + .19f * step, 2.8f);
                    }
                }
                Mass("before");
                Site("hatch_closed",x,y-55,1.3f);
                Site("closed_room",x+125,y-171,2.1f);
                if(mp)
                {
                    // Record the actual player's room with the native LOS pass.
                    // Keep the pre-LOS image for diagnosing shadow regressions.
                    var layers=Path.Combine(dir,"room_layers");
                    Directory.CreateDirectory(layers);
                    call("/capture/frame",new {tag="closed",outDir=layers,fullStages=true,stage1=false});
                }
                Camera(x,y-95,2.25f);
                Action(new {action="set_door",id=hatch.GetProperty("itemId").GetInt32(),open=true});
                Advance(mp ? 185 : 120);
                Mass("flight"); Frame("hatch_spill");
                Advance(126);
                Mass("stream"); Frame("hatch_stream");
                Advance(1750);
                Site("hatch_open",x,y-165,1.02f);
                Site("open_room",x+125,y-171,2.1f);
                Site("hatch_lip",x,y+20,3.35f);
                Site("hatch_drift",x,y-305,2.05f);
                Mass("after");
                Advance(3600);
                Mass("settled");
                Frame("hatch_settled");
                if (!mp)
                {
                    Site("shaft_open", x, y-90, 2.8f);
                    var path = Path.Combine(dir, "opening_layers");
                    Directory.CreateDirectory(path);
                    call("/capture/frame", new {tag="opening",outDir=path,fullStages=true,stage1=false});
                }
                Save("gates_after",Action(new {action="find_snowy_hatch"}));
            }
        }
        internal void MultiplayerShovel()
        {
            Action(new {action="console",args="spawnitem vostok_snow_shovel inventory",server=true});
            JsonElement Inspect(bool equip=false) => Action(new {action="inspect_shovel",equip});
            for(int i=0;i<15;i++)
            {
                Advance(220);
                if (Inspect(true).GetProperty("equipped").GetBoolean()) break;
            }
            Advance(850);
            var held=Inspect();
            Save("mp_equipped",held);
            log("Shovel equip " + held);
            if (!held.GetProperty("equipped").GetBoolean()) return;
            call("/camera",new {mode="follow_player",x=0f,y=-30f,zoom=1.75f});
            Action(new {action="character_move",right=false,aimDir=1,aimY=.79f,seconds=.48f});
            Advance(330);
            void Stroke(bool dump) => Action(new {action="character_move",right=false,
                aimDir=1,aimY=dump ? .38f : .79f,aim=dump,shoot=true,use=true,seconds=.82f});
            Stroke(false);
            Advance(1600);
            Frame("mp_shovel_loaded");
            var load=Inspect();
            Save("mp_load",load);
            log("Shovel replicated load " + load);
            if (!load.TryGetProperty("kg",out var kg) || kg.ValueKind!=JsonValueKind.Number || kg.GetSingle()<=0) return;
            // The first Aim and Shoot edges must share the same input frame.
            Stroke(true);
            Advance(710);
            Frame("mp_shovel_throw");
            Advance(1500);
            Frame("mp_shovel_after");
            var after=Inspect();
            Save("mp_unload",after);
            log("Shovel after release " + after);
        }
        internal int Arrival()
        {
            Action(new {action="start_sandbox",sub="ВОСТОК-10",seed="vostok-snow-optics"});
            string last = "";
            bool tookOff = false, departed = false, boarded = false;
            float padX=0, padY=0;
            for (int poll = 0; poll < 480; ++poll)
            {
                Thread.Sleep(260);
                if (!call("/status",null).GetProperty("snowReady").GetBoolean()) continue;
                Action(new {action="unpause"});
                if (!boarded)
                {
                    var marker=call("/inspect/stage1_sites",null).GetProperty("sites").GetProperty("helipad");
                    padX=F(marker,"x"); padY=F(marker,"y");
                    Action(new {action="weather",args="time 12:00 0"});
                    Action(new {action="airfield_actor",x=padX-680,y=padY+145,workwear=true});
                    boarded=true;
                }
                var sample = Action(new {action="intro_status"});
                string state = sample.GetProperty("serverState").GetString();
                if (state == last) continue;
                last = state;
                Save("state_" + state, sample);
                log("Arrival " + sample);
                if ((state=="Takeoff" || state=="Departure") && !sample.GetProperty("cameraActive").GetBoolean())
                    Camera(padX+100*F(sample,"heliDx"),padY+100*F(sample,"heliDy"),.55f);
                Frame("arrival_" + state);
                if (state == "Disembark" && Environment.GetEnvironmentVariable("VOSTOK_REVIEW_FOCUS") == "snow")
                {
                    for (int k = 0; k < 10; ++k)
                    {
                        Save("exit_clock_" + k, Action(new {action="intro_status"}));
                        Frame("exit_" + k);
                    }
                }
                tookOff |= state == "Takeoff";
                departed |= state == "Departure";
                if (state == "Completed")
                {
                    Save("live_status",call("/status",null));
                    return tookOff && departed && !sample.GetProperty("cameraActive").GetBoolean() &&
                        !sample.GetProperty("blocksInput").GetBoolean() ? 0 : 11;
                }
            }
            return 12;
        }

        internal int Run()
        {
            Action(new {action="start_sandbox",sub="ВОСТОК-10",seed="vostok-snow-optics"});
            for (int i=0;i<150;i++)
            {
                var s=call("/status",null);
                if (s.GetProperty("snowReady").GetBoolean() && s.GetProperty("authority").GetBoolean()) break;
                Advance(180);
            }
            Action(new {action="stop_cinematics"});
            Action(new {action="unpause"});
            singlePlayer=true;
            Advance(700);
            var geo=call("/inspect/snow_geometry",null);
            Save("geometry",geo);
            var frame=geo.GetProperty("frame");
            var sites=call("/inspect/stage1_sites",null).GetProperty("sites"); Save("sites",sites);
            var slot=sites.GetProperty("flatDeck").GetProperty("slots")[1];
            float x=F(frame,"X")+100*F(slot,"x"), y=F(frame,"Y")+100*F(slot,"groundY");
            if (sites.TryGetProperty("helipad",out var marker) && marker.ValueKind == JsonValueKind.Object)
            {
                x=F(marker,"x")-680; y=F(marker,"y");
            }
            void Weather(string args)=>Action(new {action="weather",args});
            void Place(float dx)=>Action(new {action="teleport_character",x=x+dx,y=y+150});
            Weather("season equinox"); Weather("time 12:00 0"); Weather("set Clear 0"); Weather("wind 7 270 0");
            Action(new {action="airfield_actor",x,y=y+145,workwear=true});
            string tierEnv = Environment.GetEnvironmentVariable("VOSTOK_ASTRA_QUALITY");
            if (!string.IsNullOrWhiteSpace(tierEnv))
            {
                Action(new {action="console",args="vostok_quality " + tierEnv.Trim()});
                Advance(350);
            }
            if (Environment.GetEnvironmentVariable("VOSTOK_ASTRA_BASELINE") == "1")
            {
                var picks = Action(new {action="find_world_spots"}).GetProperty("extDoors").EnumerateArray()
                    .Where(e=>!e.GetProperty("isOpen").GetBoolean()).OrderByDescending(e=>F(e,"maxSnow")).Take(5).ToArray();
                if (picks.Length!=5) throw new InvalidOperationException("Need five closed exterior doors");
                int[] ids=picks.Select(e=>e.GetProperty("itemId").GetInt32()).ToArray();
                File.WriteAllText(Path.Combine(dir,"doors.json"),JsonSerializer.Serialize(picks));
                Camera(F(picks[0],"worldX"),F(picks[0],"worldY"),1.2f);
                Advance(1200);
                Frame("calm");
                void Perf(string args)=>Action(new {action="console",args="vostok_perf "+args});
                void SetDoors(bool open)
                {
                    foreach (int id in ids)
                    {
                        var response=Action(new {action="set_door",id,open});
                        Save((open?"open_":"close_")+id,response);
                        if(response.GetProperty("isOpen").GetBoolean()!=open) throw new InvalidOperationException("Door refused "+id);
                    }
                }
                void Begin(string tag)
                {
                    Perf("capture astra_"+tag+" 30");
                    Thread.Sleep(350);
                    Action(new {action="reset_timings"});
                    Perf("mark "+tag);
                }
                void End(string tag)
                {
                    Perf("mark "+tag+"_end");
                    Perf("off");
                    Save("metrics_"+tag,call("/status",null));
                    Thread.Sleep(850);
                }
                Begin("quiet"); Thread.Sleep(1650); End("quiet");
                Begin("opening"); SetDoors(true); Thread.Sleep(1300); End("opening");
                Save("after_open",Action(new {action="find_world_spots"}));
                Frame("doors_open");
                Begin("closing"); SetDoors(false); Thread.Sleep(1300); End("closing");
                Save("after_close",Action(new {action="find_world_spots"}));
                Frame("doors_closed");
                Weather("set Blizzard 0"); Weather("wind 27 270 0"); Advance(1500);
                Begin("blizzard"); Thread.Sleep(1650); End("blizzard");
                Advance(850);
                Frame("blizzard");
                Save("baseline_audit",call("/audit",null));
                Weather("set Clear 0"); Weather("wind 7 270 0");
                log("Finished measured windows and five door cycles");
                return 0;
            }
            if (Environment.GetEnvironmentVariable("VOSTOK_SNOW_RD")=="1")
            {
                Weather("wind 0 270 0");
                void Snap(string tag)
                {
                    call("/capture/frame",new {tag,outDir=dir,fullStages=false,stage1=true});
                    Save(tag,Action(new {action="airfield_observe"}));
                    log("Section "+tag);
                }
                var parked=Action(new {action="airfield_spawn",x=x+110,y=y+110,parked=true});
                Save("helicopter",parked);
                Advance(2200);
                if(Environment.GetEnvironmentVariable("VOSTOK_SNOW_BENCH")=="1")
                {
                    Camera(x,y+143,1.05f);
                    Place(-310);
                    foreach(var preset in new[]{"high","low"})
                    {
                        Action(new {action="console",args="vostok_quality "+preset});
                        // Warm a complete traverse, including the boundary between collider chunks.
                        Advance(1300);
                        Action(new {action="character_move",right=true,seconds=3.5f});
                        Advance(3800);
                        Place(-310);
                        Advance(1250);
                        Action(new {action="character_move",right=true,seconds=3.5f});
                        Advance(500);
                        Action(new {action="reset_timings"});
                        var clock=System.Diagnostics.Stopwatch.StartNew();
                        System.Threading.Thread.Sleep(2800);
                        Save("bench_"+preset,call("/status",null));
                        log("Bench "+preset+" elapsed="+clock.Elapsed.TotalSeconds);
                        Place(-310);
                    }
                    return 0;
                }
                Place(-160);
                Advance(1450);
                Camera(x-60,y+70,1.9f);
                Action(new {action="character_move",right=true,seconds=1.6f});
                Advance(620); Snap("native");
                Advance(1350);
                foreach(string quality in new[]{"high","low"})
                {
                    Action(new {action="console",args="vostok_quality "+quality});
                    Action(new {action="airfield_actor",x=x-185,y=y+170,testSnow=.5f});
                    Advance(1550);
                    Camera(x-80,y+78,1.85f);
                    Action(new {action="character_move",right=true,seconds=1.6f});
                    Advance(710); Snap(quality=="high"?"01_mi8_walk_macro":"05_low_preset_macro");
                    Advance(1300);
                    float bx=F(Action(new {action="airfield_observe"}).GetProperty("actor"),"X");
                    Camera(bx,y+52,4.4f);
                    Snap(quality=="high"?"02_boots_closeup_macro":"low_boots");
                }
                Action(new {action="console",args="vostok_quality high"});
                Action(new {action="airfield_actor",x=x-485,y=y+145,testSnow=.12f,testCrust=true});
                Advance(1300);
                Save("tool",Action(new {action="airfield_gear",mode="dig"}));
                Camera(x-435,y+46,2.4f);
                Action(new {action="character_move",right=false,aimDir=1,aimY=.79f,seconds=.44f});
                Advance(300);
                Action(new {action="character_move",right=false,aimDir=1,aimY=.79f,shoot=true,use=true,seconds=.80f});
                Advance(540); Snap("03_shallow_crust_shovel_macro");
                Advance(700); Save("load",Action(new {action="airfield_gear"}));
                return 0;
            }
            Firelight();
            if (Environment.GetEnvironmentVariable("VOSTOK_REVIEW_FOCUS") == "snow")
            {
                Weather("wind 0 270 0");
                Openings(false);
                return 0;
            }
            Place(0);
            Camera(x+145,y+80,1.1f);
            Advance(1300);
            Action(new {action="reset_timings"});
            Action(new {action="character_move",right=true,seconds=1.45f});
            Advance(420); Frame("walk");
            Advance(155); Frame("stride");
            Advance(160); Frame("toe");
            Advance(1300);
            var observed=Action(new {action="airfield_observe"}); Save("landed",observed);
            float ax=F(observed.GetProperty("actor"),"X");
            Site("footprints",ax-110,y+55,2.2f);
            Site("boots",ax,y+42,4.15f);
            Camera(ax+125,y+75,2.1f);
            Action(new {action="character_move",right=true,run=true,seconds=1.15f});
            int bursts=0;
            for (int j=0; j<27 && bursts<3; j++)
            {
                Thread.Sleep(28);
                var stats=call("/status",null).GetProperty("vfxTimings");
                if(stats.GetProperty("BootParticles").GetInt32()>0) Frame("boot_burst"+(++bursts));
            }
            Advance(1400);
            ax=F(Action(new {action="airfield_observe"}).GetProperty("actor"),"X");
            Weather("set Snowfall 0"); Weather("wind 5 270 0");
            Advance(1420); Site("snowfall", ax-105,y+96,1.28f);
            Advance(220); Frame("snowfall_next");
            Site("sky", ax, y+635,1.2f);
            Site("snowfall_detail",ax,y+84,2.45f);
            Weather("set Drifting 0"); Weather("wind 18 270 0");
            Advance(1550); Frame("drifting_detail");
            Site("drifting",ax,y+66,1.03f);
            Advance(1300); Save("timings",call("/status",null));
            Weather("set Clear 0"); Weather("wind 3 270 0");
            Weather("time 00:00 0"); Advance(900);
            Site("unlit",ax-110,y+70,1.18f);
            var lamp=Action(new {action="equip_flashlight"}); Save("lamp",lamp);
            Action(new {action="character_move",right=false,aim=true,aimDir=-1,aimY=.77f,seconds=4f});
            Advance(520); Frame("flashlight");
            Site("flashlight_detail",ax-165,y+55,3.45f);
            Action(new {action="character_move",right=false,seconds=.1f});
            Action(new {action="equip_flashlight",on=false});
            Save("stowed",Action(new {action="airfield_gear",mode="stow"}));
            Weather("time 12:00 0"); Advance(600);
            // Place a real two-handed shovel in the test actor's hands. The same
            // input path drives a cut and a throw, without editing the snow field.
            var tool=Action(new {action="airfield_gear",mode="dig"});
            Save("shovel_start",tool);
            if (tool.GetProperty("equipped").GetBoolean())
            {
                float px=F(tool.GetProperty("actor"),"X");
                Camera(px+40,y+95,2.10f);
                void Stroke(bool dump) => Action(new { action="character_move", right=false, aimDir=1,
                    aimY=dump ? .38f : .79f, aim=dump, shoot=true, use=true, seconds=.80f });
                Action(new {action="character_move",right=false,aimDir=1,aimY=.79f,seconds=.44f});
                Advance(300);
                Stroke(false);
                Advance(390); Frame("shovel_cut");
                Advance(1120);
                var loaded=Action(new {action="airfield_gear"});
                Save("shovel_load",loaded);
                if (F(loaded,"carriedKg")>0)
                {
                    Site("shovel_loaded",px+40,y+94,2.85f);
                    Camera(px+60,y+94,1.46f);
                    Stroke(true);
                    Advance(485); Frame("shovel_throw");
                    Advance(138); Frame("shovel_flight");
                    Advance(148); Frame("shovel_fall");
                    Advance(1750);
                    Site("shovel_pile",px+168,y+62,1.82f);
                    Save("shovel_finish",Action(new {action="airfield_gear"}));
                }
                Action(new {action="airfield_gear",mode="stow"});
            }
            Openings(false);
            if (Environment.GetEnvironmentVariable("VOSTOK_SNOW_REVIEW_ONLY") == "1")
            {
                Save("live_status",call("/status",null));
                Save("live_audit",call("/audit",null));
                return 0;
            }
            if (sites.TryGetProperty("helipad",out var pad) && pad.ValueKind == JsonValueKind.Object)
            {
                x=F(pad,"x"); y=F(pad,"y");
                Site("helipad",x,y+160,.65f);
            }
            Advance(950);
            var plane=Action(new {action="airfield_spawn",x=x+110,y=y+100,parked=true});
            int planeId=plane.GetProperty("id").GetInt32();
            Save("parked",Action(new {action="airfield_observe"}));
            Advance(3150);
            var planes=Action(new {action="find_world_spots"}); Save("aircraft",planes);
            var craft=planes.GetProperty("vehicles").EnumerateArray().First(e=>e.GetProperty("itemId").GetInt32()==planeId);
            float dx=F(craft,"doorWorldX");
            Place(dx-x);
            Advance(1000);
            Site("mi8",dx,y+195,.62f);
            Site("mi8_door",dx,y+152,1.47f);
            Weather("time 00:00 0"); Advance(950);
            Site("mi8_night",dx,y+183,.70f);
            Save("aircraft_night",Action(new {action="airfield_observe"}));
            Weather("time 12:00 0"); Advance(600);
            Camera(dx,y+152,1.47f);
            var board=Action(new {action="board_vehicle",id=planeId,seat=3});
            Save("boarding",board);
            Advance(350);
            for (int step=0; step<38; step++)
            {
                var progress=Action(new {action="airfield_observe"});
                if (!progress.GetProperty("boarding").GetBoolean()) break;
                Advance(300);
            }
            var state=Action(new {action="airfield_observe"});
            Save("boarding_result",state);
            if (!state.GetProperty("seated").GetBoolean() && !state.GetProperty("boarding").GetBoolean())
            {
                Save("passenger_setup",Action(new {action="airfield_passenger",seat=3}));
                Advance(550);
            }
            state=Action(new {action="airfield_observe"});
            Save("before_exit",state);
            if (state.GetProperty("seated").GetBoolean())
            {
                var exit=Action(new {action="board_vehicle",id=planeId,exit=true});
                Save("exiting",exit);
                if (exit.GetProperty("accepted").GetBoolean())
                {
                    Advance(420); Frame("mi8_exit_start");
                    Advance(610); Frame("mi8_exit_step");
                    Advance(1900); Frame("mi8_exit_threshold");
                    Advance(770); Frame("mi8_exit_down");
                    for (int i=0;i<35;i++)
                    {
                        if (!Action(new {action="airfield_observe"}).GetProperty("boarding").GetBoolean()) break;
                        Advance(220);
                    }
                    Advance(450); Frame("mi8_exit_end");
                }
            }
            Save("after_exit",Action(new {action="airfield_observe"}));
            Save("live_status",call("/status",null));
            Save("live_audit",call("/audit",null));
            return 0;
        }
    }
}
