using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace VostokSnowVerify;

internal static partial class LiveGameVerifier
{
    private static int CheckTruckReplica(Func<string,object,JsonElement> driver, Func<string,object,JsonElement> observer,
        Action<string> log, string root)
    {
        using var parked = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "reverse.json")));
        int id = parked.RootElement.GetProperty("id").GetInt32();
        observer("/camera", new {mode="follow_vehicle",itemId=id,x=0,y=15,zoom=1.4f});
        Thread.Sleep(1200);
        var probe = new { action="truck_observe",id };
        var seen = new System.Collections.Generic.HashSet<string>();
        int matches=0;
        string State(JsonElement w) => string.Join("/",w.GetProperty("wheels").EnumerateArray()
            .Select(e=>e.GetProperty("slip").GetRawText()+","+e.GetProperty("tireSnowLoad").GetRawText()));
        driver("/scenario/run",new {action="vehicle_drive",id,throttle=-1,seconds=5f});
        bool moving=false, visible=false;
        for (int k=0;k<35;k++)
        {
            Thread.Sleep(85);
            var a=driver("/scenario/run",probe);
            var b=observer("/scenario/run",probe);
            seen.Add(State(a));
            if (b.GetProperty("wheels").EnumerateArray().All(w=>w.GetProperty("wire").GetBoolean() && w.GetProperty("packed").GetBoolean()))
            {
                if (seen.Contains(State(b))) matches++;
                if (Math.Abs(b.GetProperty("vx").GetSingle()) > 1.5f && !moving)
                {
                    moving=true;
                    observer("/capture/frame",new {tag="truck_observer",outDir=Path.Combine(root,"observer"),fullStages=false,stage1=true});
                    File.WriteAllText(Path.Combine(root,"remote.json"), b.GetRawText());
                    using var frame = JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"observer","truck_observer_vehicle.json")));
                    var tyres = frame.RootElement.GetProperty("readings");
                    visible = frame.RootElement.GetProperty("pass1").GetBoolean() && tyres.GetArrayLength()==3 &&
                        tyres.EnumerateArray().All(t => t.GetProperty("opaque").GetBoolean() &&
                            t.GetProperty("cover").ValueKind==JsonValueKind.Number &&
                            t.GetProperty("cover").GetSingle() is >= .06f and <= .10f);
                }
            }
        }
        driver("/scenario/run",new {action="vehicle_drive",id,throttle=0,brake=255,seconds=3f});
        Thread.Sleep(2400);
        bool converged=false;
        for(int i=0; i<20 && !converged; ++i)
        {
            Thread.Sleep(100);
            converged=State(driver("/scenario/run",probe))==State(observer("/scenario/run",probe));
        }
        bool healthy=true;
        foreach (var peer in new[]{driver,observer})
        {
            var status=peer("/status",null);
            var report=peer("/audit",null).GetProperty("report");
            healthy &= status.GetProperty("fieldSynced").GetBoolean() && status.GetProperty("pumpNetworkExceptions").GetInt32()==0 &&
                report.GetProperty("Metrics").GetProperty("snow_spike_count").GetDouble()==0;
            string side=peer==driver?"driver":"observer";
            File.WriteAllText(Path.Combine(root,side+"_status.json"),status.GetRawText());
            File.WriteAllText(Path.Combine(root,side+"_audit.json"),report.GetRawText());
        }
        // Separate the cost of joining, shader initialization and readbacks
        // from the moving vehicle. Keep both sets of samples in the run.
        if (moving && converged)
        {
            foreach (var peer in new[]{driver,observer})
                peer("/scenario/run",new {action="reset_timings"});
            driver("/scenario/run",new {action="vehicle_drive",id,throttle=1,seconds=5f});
            Thread.Sleep(4450);
            var rolling = observer("/scenario/run",probe);
            File.WriteAllText(Path.Combine(root,"rolling.json"),rolling.GetRawText());
            driver("/scenario/run",new {action="vehicle_drive",id,throttle=0,brake=255,seconds=3f});
            foreach (var peer in new[]{driver,observer})
            {
                string side=peer==driver?"driver":"observer";
                var steady=peer("/status",null);
                var timing=steady.GetProperty("weatherTimings");
                File.WriteAllText(Path.Combine(root,side+"_rolling.json"),steady.GetRawText());
                healthy &= steady.GetProperty("pumpNetworkExceptions").GetInt32()==0 && steady.GetProperty("fieldSynced").GetBoolean();
                log($"[ROLLING] {side} vx={rolling.GetProperty("vx")} N={timing.GetProperty("Samples")} draw={timing.GetProperty("TotalDraw").GetRawText()}");
            }
        }
        log($"[TRUCK REPLICA] motion={moving} cover={visible} matching samples={matches} settled={converged} healthy={healthy}");
        return moving && visible && matches>0 && converged && healthy ? 0 : 11;
    }

    private static int RunTruck(Func<string,object,JsonElement> call, Action<string> log, string root, bool mp)
    {
        JsonElement Act(object body) => call("/scenario/run", body);
        JsonElement Status() => call("/status", null);
        void Save(string name, JsonElement data) => File.WriteAllText(Path.Combine(root, name + ".json"), data.GetRawText());
        void Advance(float seconds)
        {
            if (mp) { Thread.Sleep((int)(seconds*1000)); return; }
            double start = Act(new {action="airfield_observe"}).GetProperty("simClock").GetDouble();
            for (int tries=0; tries<300; ++tries)
            {
                var clock=Act(new {action="airfield_observe"});
                if (clock.GetProperty("paused").GetBoolean()) Act(new {action="unpause"});
                if (clock.GetProperty("simClock").GetDouble()-start >= seconds) return;
                Thread.Sleep(48);
            }
            throw new Exception("Simulation stalled");
        }
        if (!mp)
        {
            Act(new { action="start_sandbox", sub="ВОСТОК-10", seed="vostok-snow-optics" });
            for (int k=0; k<150 && !Status().GetProperty("snowReady").GetBoolean(); k++) Thread.Sleep(180);
            Act(new {action="stop_cinematics"});
            Act(new {action="unpause"});
            foreach (string args in new[]{"season equinox","time 12:00 0","set Clear 0","wind 0 270 0"})
                Act(new {action="weather", args});
            Act(new {action="snow_reset",depth=.54f,density=125});
        }
        else Act(new {action="console",args="weather snowdepth 0.54",server=true});
        var frame=call("/inspect/snow_geometry",null).GetProperty("frame");
        var deck=call("/inspect/stage1_sites",null).GetProperty("sites").GetProperty("flatDeck");
        Save("deck", deck);
        float x=frame.GetProperty("X").GetSingle()+100*deck.GetProperty("midX").GetSingle()+260;
        float y=frame.GetProperty("Y").GetSingle()+100*deck.GetProperty("groundY").GetSingle();
        log($"Testing at {x:F1},{y:F1}");
        call("/camera",new {mode="free",x,y=y+100,zoom=1f});
        Act(new {action=mp?"teleport_mp":"airfield_actor",x=x-280,y=y+165});
        Act(new {action="unpause"});
        Thread.Sleep(600);
        int id=0;
        JsonElement Truck() => call("/inspect/world",null).GetProperty("world").GetProperty("vehicles").EnumerateArray()
            .FirstOrDefault(e=>id==0?e.GetProperty("prefab").GetString()=="bovc4310":e.GetProperty("id").GetInt32()==id);
        if (mp)
        {
            Act(new {action="character_move",aimDir=1,aimY=.50f,seconds=1f});
            Thread.Sleep(300);
            Act(new {action="console",args="spawnitem bovc4310 cursor",server=true});
        }
        else id=Act(new {action="truck_spawn",x,y=y+155}).GetProperty("id").GetInt32();
        Act(new {action="unpause"});
        Advance(1.5f);
        Save("preboard", call("/inspect/round",null));
        if (!mp) log("Clock "+Act(new {action="airfield_observe"}));
        var truck=Truck();
        if(truck.ValueKind!=JsonValueKind.Object) { Save("missing",call("/inspect/world",null)); throw new Exception("C-4310 missing"); }
        id=truck.GetProperty("id").GetInt32();
        log($"Truck {truck}");
        Act(new {action=mp?"teleport_mp":"teleport_character",x=truck.GetProperty("worldX").GetSingle()-285*truck.GetProperty("dir").GetSingle(),y=truck.GetProperty("worldY").GetSingle()+53});
        Advance(.4f);
        bool reviewDoor = Environment.GetEnvironmentVariable("VOSTOK_REVIEW_FOCUS") == "snow";
        if (reviewDoor) call("/camera", new {mode="free", x=truck.GetProperty("worldX").GetSingle()-285*truck.GetProperty("dir").GetSingle(), y=truck.GetProperty("worldY").GetSingle()+90, zoom=2f});
        float maxDoor = 0;
        for (int k=0;k<46;k++)
        {
            if (k % 5 == 0) Act(new {action="unpause"});
            if (!mp && k%10==0) log("Clock "+Act(new {action="airfield_observe"}));
            truck=Truck();
            if (reviewDoor)
            {
                float opening = truck.GetProperty("cabinOpening").GetSingle();
                if (k == 0 || opening > maxDoor + .22f || truck.GetProperty("seated").GetBoolean())
                {
                    Save("door_"+k, truck);
                    call("/capture/frame",new {tag="door_"+k,outDir=root,fullStages=false,stage1=false});
                }
                maxDoor = Math.Max(maxDoor, opening);
            }
            if (truck.GetProperty("seated").GetBoolean()) break;
            if (k%6==0 && !truck.GetProperty("boarding").GetBoolean()) Act(new {action="board_vehicle",id,seat=0});
            Advance(.22f);
        }
        if (!truck.GetProperty("seated").GetBoolean()) {Save("boarding",call("/inspect/world",null));throw new Exception("Boarding failed "+truck);}
        Act(new {action="unpause"});
        if (reviewDoor) { log($"Maximum cabin opening {maxDoor:F3}"); return maxDoor > .9f ? 0 : 11; }
        Act(new {action="vehicle_ignition",id,on=true});
        for(int k=0;k<46 && Truck().GetProperty("ignitionState").GetString()!="Running";k++) Advance(.18f);
        JsonElement Observe()=>Act(new {action="truck_observe",id});
        void Drive(int throttle,int brake=0)=>Act(new {action="vehicle_drive",id,throttle,brake,seconds=8f});
        void Camera(float zoom,float offset=0)=>call("/camera",new {mode="follow_vehicle",itemId=id,x=offset,y=15,zoom});
        bool valid = true;
        float forwardV = 0;
        void Photo(string tag)
        {
            string dir=Path.Combine(root,tag);
            call("/capture/frame",new {tag="truck_"+tag,outDir=dir,fullStages=false,stage1=true});
            var now=Observe();
            Save(tag,now);
            using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, $"truck_{tag}_vehicle.json")));
            var captured = report.RootElement;
            var drive = captured.GetProperty("drive");
            var wheels = drive.GetProperty("wheels").EnumerateArray().ToArray();
            float v = drive.GetProperty("vx").GetSingle();
            float slip = wheels.Max(w => Math.Abs(w.GetProperty("slip").GetSingle()));
            float coating = wheels.Max(w => w.GetProperty("tireSnowLoad").GetSingle());
            var heights = captured.GetProperty("readings").EnumerateArray()
                .Where(r => r.GetProperty("opaque").GetBoolean() && r.GetProperty("cover").ValueKind==JsonValueKind.Number)
                .Select(r => r.GetProperty("cover").GetSingle()).ToArray();
            int particles=Status().GetProperty("snowParticles").GetInt32();
            if (tag=="forward") forwardV=v;
            bool pass = captured.GetProperty("pass1").GetBoolean() &&
                heights.Length == (tag.StartsWith("tread",StringComparison.Ordinal) ? 2 : 3) &&
                heights.All(h => h>=.06f && h<=.10f) && wheels.All(w => w.GetProperty("packed").GetBoolean()) &&
                tag switch
                {
                    "start" => slip > .35f && particles > 0,
                    "forward" => Math.Abs(v) > .4f && slip < .25f,
                    "reverse" => forwardV*v < -.2f,
                    "fast" => Math.Abs(v) > 3 && particles > 0,
                    _ => coating > .05f
                };
            valid &= pass;
            log($"{tag} pass={pass} v={v:F2} slip={slip:F3} load={coating:F3} particles={particles} cover cm=" +
                string.Join("/",heights.Select(h=>(100*h).ToString("F2"))));
        }
        Camera(1.38f);
        Advance(.35f);
        Save("engine",call("/inspect/round",null));
        log("Engine "+Observe());
        Act(new {action="reset_timings"});
        Act(new {action="unpause"});
        Drive(1);
        for(int k=0;k<46;k++)
        {
            // Capture the onset of wheel spin. At 60 Hz a four-tick poll
            // can skip the peak before the GPU readback is armed.
            Advance(.034f);
            var now=Observe();
            Save($"launch{k:00}",now);
            if(now.GetProperty("wheels").EnumerateArray().Any(e=>Math.Abs(e.GetProperty("slip").GetSingle())>.35f && Math.Abs(e.GetProperty("rim").GetSingle())>.72f)) break;
        }
        // The probe just observed high slip. A further 220 ms delay can
        // skip the entire launch on packed snow.
        Photo("start");
        Advance(1.35f);
        Drive(0);
        for(int k=0;k<12;k++)
        {
            Advance(.105f);
            if(k>=3 && Observe().GetProperty("wheels").EnumerateArray().All(
                w=>Math.Abs(w.GetProperty("slip").GetSingle())<.14f)) break;
        }
        Photo("forward");
        if (!mp && Environment.GetEnvironmentVariable("VOSTOK_SNOW_RD")=="1")
        {
            Camera(.91f);
            Advance(.32f);
            Photo("macro");
        }
        Drive(1);
        Camera(3.05f,142);
        Advance(.70f);
        Photo("tread");
        Advance(.24f);
        Photo("tread2");
        Camera(1.40f);
        Advance(1.95f);
        Photo("fast");
        Drive(0,255);
        Advance(2.0f);
        Camera(1.45f);
        Drive(-1);
        Advance(1.85f);
        Photo("reverse");
        Drive(0,255);
        Advance(.95f);
        var status=Status();
        Save("status",status);
        var audit=call("/audit",null).GetProperty("report");
        Save("audit",audit);
        int pump=status.GetProperty("pumpNetworkExceptions").GetInt32();
        int spikes=(int)audit.GetProperty("Metrics").GetProperty("snow_spike_count").GetDouble();
        log($"snow_spike_count={spikes} pumpNetworkExceptions={pump} pumpCalls={status.GetProperty("pumpCalls")}");
        valid &= audit.GetProperty("Metrics").GetProperty("vehicles_bare_cleft").GetInt32()==0 &&
            audit.GetProperty("Metrics").GetProperty("snow_bad_particles").GetInt32()==0 &&
            audit.GetProperty("Metrics").GetProperty("snow_strata_desync").GetInt32()==0;
        if (!mp)
        {
            Camera(.91f);
            call("/time", new { timeScale=.12f });
            Act(new {action="truck_wreck", id});
            void EventFrame(string tag) => call("/capture/frame",new {tag,outDir=root,fullStages=false,stage1=false});
            Advance(.024f);
            EventFrame("flash");
            Advance(.18f);
            EventFrame("core");
            call("/time",new {timeScale=1f});
            Advance(.65f);
            EventFrame("plume");
            if(Environment.GetEnvironmentVariable("VOSTOK_SNOW_RD")=="1")
                call("/capture/frame",new {tag="truck_blast",outDir=root,fullStages=false,stage1=true});
            call("/camera",new {mode="follow_vehicle",itemId=id,x=0f,y=144f,zoom=1.48f});
            Advance(3);
            EventFrame("wreck");
            Save("aftermath",Status());
        }
        return valid && spikes==0 && pump==0 && (!mp || status.GetProperty("fieldSynced").GetBoolean()) ? 0 : 9;
    }
}
