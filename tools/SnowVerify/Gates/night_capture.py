"""Live SP only. Use Night.ps1 to verify and restore the isolated installation."""
import http.client
import json
import os
from pathlib import Path
import subprocess
import sys
import time

GAME = Path(r"D:\_AgentArtifacts\runs\baro_isolated")
TIERS = ("High", "Low")


def save(p, data):
    p.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")


class Stand:
    def __init__(self, root):
        self.root = root
        self.session = root / "session.json"
        self.proc = None

    def start(self, site):
        env = dict(os.environ, VOSTOK_DIAG="1", VOSTOK_DIAG_MUTE="1",
                   VOSTOK_DIAG_READONLY_PREFS="1", VOSTOK_DIAG_START_ON_DECK="1",
                   VOSTOK_DIAG_PORT="47962", VOSTOK_DIAG_SESSION=str(self.session),
                   VOSTOK_DIAG_CAPTURES=str(self.root), ALSOFT_DRIVERS="null",
                   SDL_AUDIODRIVER="dummy", SteamAppId="602960")
        si = subprocess.STARTUPINFO()
        si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
        si.wShowWindow = subprocess.SW_HIDE
        self.proc = subprocess.Popen([str(GAME/"Barotrauma.exe"), "-skipintro"],
                                     cwd=GAME, env=env, startupinfo=si)
        for _ in range(300):
            if self.proc.poll() is not None:
                raise RuntimeError("game exited at launch")
            try:
                info = json.loads(self.session.read_text(encoding="utf-8-sig"))
            except (FileNotFoundError, json.JSONDecodeError):
                time.sleep(.5)
                continue
            if info["pid"] != self.proc.pid:
                raise RuntimeError("session pid mismatch")
            self.port, self.token = info["port"], info["token"]
            break
        else:
            raise TimeoutError("diag startup")
        time.sleep(2)
        st = self.call("/status")
        save(self.root/(site+"_start.json"), st)
        if (st["pid"] != self.proc.pid or not st["muted"] or
                st["mvid"] != json.loads((self.root/"hashes.json").read_text())["mvid"]):
            raise RuntimeError("staging or mute mismatch")
        print("SP", st["mvid"], st["screen"])
        self.act("start_sandbox", sub="ВОСТОК-10", seed="vostok-snow-optics")
        for _ in range(160):
            st = self.call("/status")
            if st["inRound"] and st["snowReady"] and st["authority"]:
                break
            time.sleep(.25)
        else:
            raise TimeoutError("sandbox")
        self.act("stop_cinematics")
        self.act("unpause")
        for args in ("season equinox", "time 00:00 0", "set Clear 0", "wind 0 270 0"):
            self.act("weather", args=args)
        self.act("snow_reset", depth=.54, density=125)
        self.advance(1)

    def close(self):
        if self.proc and self.proc.poll() is None:
            self.proc.terminate()
            self.proc.wait(timeout=20)
        self.session.unlink(missing_ok=True)

    def call(self, endpoint, **data):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=100)
        try:
            conn.request("POST", endpoint, json.dumps(data).encode(), {
                "Authorization": "Bearer " + self.token, "Content-Type": "application/json"})
            res = conn.getresponse()
            body = res.read()
            if res.status != 200:
                raise RuntimeError((endpoint, data, res.status, body[:220]))
            return json.loads(body)
        finally:
            conn.close()

    def act(self, action, **data):
        return self.call("/scenario/run", action=action, **data)

    def advance(self, seconds):
        t = self.act("airfield_observe")["simClock"]
        for _ in range(240):
            now = self.act("airfield_observe")
            if now["paused"]:
                self.act("unpause")
            if now["simClock"] >= t + seconds:
                return
            time.sleep(.055)
        raise TimeoutError("simulation stalled")

    def truck(self):
        return next(v for v in self.call("/inspect/world")["world"]["vehicles"]
                    if v["id"] == self.id)

    def board(self, x, y):
        self.id = self.act("truck_spawn", x=x, y=y+155)["id"]
        self.advance(2)
        v = self.truck()
        print("spawn", v)
        self.act("teleport_character", x=v["worldX"]-285*v["dir"], y=v["worldY"]+53)
        self.advance(.5)
        for k in range(55):
            v = self.truck()
            if v["seated"]:
                self.advance(1)
                self.ignition(False)
                return
            if k % 6 == 0 and not v["boarding"]:
                self.act("board_vehicle", id=self.id, seat=0)
            self.advance(.22)
        raise RuntimeError(("boarding failed", v))

    def ignition(self, on):
        self.act("vehicle_ignition", id=self.id, on=on)
        for _ in range(60):
            self.advance(.2)
            if self.truck()["ignitionState"] == ("Running" if on else "Off"):
                self.advance(1)
                return
        raise RuntimeError(("ignition", self.truck()))

    def capture(self, site, phase):
        for tier in TIERS:
            self.act("console", args="vostok_quality "+tier.lower())
            self.advance(.55)
            path = self.root/site/tier/phase
            path.mkdir(parents=True)
            print(site, tier, phase)
            self.call("/capture/frame", tag="aux", outDir=str(path), lightXray=True)
            start = self.act("airfield_observe")["simClock"]
            self.call("/capture/frame", tag="live", outDir=str(path), fullStages=True)
            stop = self.act("airfield_observe")["simClock"]
            save(path/"sample.json", dict(start=start, stop=stop, status=self.call("/status")))
            if site == "flat":
                for name, a, b in (("beam", -8, -4), ("belly", -2, 1)):
                    w = self.call("/inspect/world", left=self.cx+a, right=self.cx+b,
                                  bottom=self.cy-.15, top=self.cy+.15)["world"]
                    save(path/(name+".json"), w["snowSamples"])

    def flat(self):
        geo = self.call("/inspect/snow_geometry")
        frame = geo["frame"]
        deck = self.call("/inspect/stage1_sites")["sites"]["flatDeck"]
        self.cx, self.cy = deck["midX"]+2.6, deck["groundY"]
        x, y = frame["X"]+100*self.cx, frame["Y"]+100*self.cy
        save(self.root/"scene.json", dict(frame=frame, deck=deck, x=x, y=y, layout=geo["layout"]))
        self.call("/camera", mode="free", x=x-230, y=y+145, zoom=1)
        self.act("airfield_actor", x=x+350, y=y+165)
        self.advance(1.5)
        self.capture("flat", "empty")
        self.board(x, y)
        self.capture("flat", "off")
        self.ignition(True)
        self.capture("flat", "on")
        self.ignition(False)
        self.capture("flat", "return")

    def wall(self):
        spots = self.act("find_world_spots")
        save(self.root/"spots.json", spots)
        door = max((d for d in spots["extDoors"] if d["snowR"] > .08 and d["snowL"] == 0),
                   key=lambda d: d["worldX"])
        save(self.root/"door.json", door)
        dx, dy = door["worldX"], door["worldY"]
        self.call("/camera", mode="free", x=dx+390, y=dy+70, zoom=1)
        self.act("set_door", id=door["itemId"], open=False)
        self.act("airfield_actor", x=dx+820, y=dy+115)
        self.advance(1)
        self.board(dx+575, dy-95)
        self.capture("wall", "closed_off")
        self.ignition(True)
        self.capture("wall", "closed_on")
        self.act("set_door", id=door["itemId"], open=True)
        self.advance(2)
        self.capture("wall", "open_on")
        self.ignition(False)
        self.capture("wall", "open_off")


if __name__ == "__main__":
    root = Path(sys.argv[1]).resolve()
    if root.parent != GAME/"VostokReview" or not root.name.startswith("night-"):
        raise ValueError("isolated run required")
    for site in ("wall", "flat"):
        lab = Stand(root)
        try:
            lab.start(site)
            getattr(lab, site)()
        finally:
            lab.close()
