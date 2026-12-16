#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$OutDir = 'D:\_AgentArtifacts\runs\lighting-audit-red',
    [string]$GameDir = 'D:\_AgentArtifacts\runs\baro_isolated',
    [switch]$SkipBuild,
    [switch]$AnalyzeOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = (Resolve-Path "$PSScriptRoot/../../..").Path
} else {
    $RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path
}
$OutDir = [IO.Path]::GetFullPath($OutDir)
$GameDir = (Resolve-Path -LiteralPath $GameDir).Path
$modDir = Join-Path $GameDir 'LocalMods\VostokMod'
$env:GamePath ??= 'C:/Steam/steamapps/common/Barotrauma'
$env:SnowRD = '0'
$env:DOTNET_CLI_UI_LANGUAGE = 'en-US'

$locks = @()
$backups = @{}
$rc = 2

$capturePy = @'
"""Deterministic SP lighting audit capture runner on isolated Barotrauma stand."""
import http.client
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time


def save(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")


class Stand:
    def __init__(self, out_dir: Path, game_dir: Path):
        self.root = out_dir
        self.game = game_dir
        self.session = out_dir / "session.json"
        self.proc = None
        self.port = 0
        self.token = ""

    def start(self):
        self.session.unlink(missing_ok=True)
        env = dict(
            os.environ,
            VOSTOK_DIAG="1",
            VOSTOK_DIAG_MUTE="1",
            VOSTOK_DIAG_READONLY_PREFS="1",
            VOSTOK_DIAG_START_ON_DECK="1",
            VOSTOK_DIAG_PORT="47964",
            VOSTOK_DIAG_SESSION=str(self.session),
            VOSTOK_DIAG_CAPTURES=str(self.root / "scenes"),
            ALSOFT_DRIVERS="null",
            SDL_AUDIODRIVER="dummy",
            SteamAppId="602960",
        )
        si = subprocess.STARTUPINFO()
        si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
        si.wShowWindow = subprocess.SW_HIDE
        self.proc = subprocess.Popen(
            [str(self.game / "Barotrauma.exe"), "-skipintro"],
            cwd=self.game,
            env=env,
            startupinfo=si,
        )
        for _ in range(300):
            if self.proc.poll() is not None:
                raise RuntimeError("game exited during launch")
            try:
                info = json.loads(self.session.read_text(encoding="utf-8-sig"))
            except (FileNotFoundError, json.JSONDecodeError):
                time.sleep(0.5)
                continue
            if info["pid"] != self.proc.pid:
                raise RuntimeError("session pid mismatch")
            self.port, self.token = info["port"], info["token"]
            break
        else:
            raise TimeoutError("diag startup timeout")

        time.sleep(2.0)
        st = self.call("/status")
        save(self.root / "start_status.json", st)
        hashes = json.loads((self.root / "hashes.json").read_text(encoding="utf-8-sig"))
        if st["pid"] != self.proc.pid or not st["muted"] or st["mvid"] != hashes["mvid"]:
            raise RuntimeError(f"staging/mute/mvid mismatch: got {st['mvid']} expected {hashes['mvid']}")
        print(f"[STAND] SP pid={st['pid']} mvid={st['mvid']} screen={st['screen']}", flush=True)

        self.act("lab_steam_notice")
        self.act("dismiss_ui")
        self.act("start_sandbox", sub="ВОСТОК-10", seed="vostok-lighting-audit")
        for _ in range(180):
            st = self.call("/status")
            if st["inRound"] and st["snowReady"] and st["authority"]:
                break
            time.sleep(0.25)
        else:
            raise TimeoutError("sandbox round startup timeout")

        self.act("stop_cinematics")
        self.act("dismiss_ui")
        self.advance(0.6)
        self.act("dismiss_ui")
        self.set_weather("equinox", "00:00", "Clear", 0)
        self.act("snow_reset", depth=0.54, density=125)
        self.advance(1.0)
        self.act("dismiss_ui")

    def close(self):
        if self.proc and self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=20)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait(timeout=5)
        self.session.unlink(missing_ok=True)

    def call(self, endpoint, **data):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=100)
        try:
            conn.request(
                "POST",
                endpoint,
                json.dumps(data).encode("utf-8"),
                {"Authorization": "Bearer " + self.token, "Content-Type": "application/json"},
            )
            res = conn.getresponse()
            body = res.read()
            if res.status != 200:
                raise RuntimeError((endpoint, data, res.status, body[:240]))
            return json.loads(body)
        finally:
            conn.close()

    def act(self, action, **data):
        return self.call("/scenario/run", action=action, **data)

    def advance(self, seconds):
        t = self.act("airfield_observe")["simClock"]
        for _ in range(300):
            now = self.act("airfield_observe")
            if now["paused"]:
                self.act("dismiss_ui")
            if now["simClock"] >= t + seconds:
                return now
            time.sleep(0.05)
        raise TimeoutError("simulation stalled")

    def set_weather(self, season, tod, regime, wind_speed):
        for args in (
            f"season {season}",
            f"time {tod} 0",
            f"set {regime} 0",
            f"wind {wind_speed} 270 0",
        ):
            self.act("weather", args=args)

    def set_tier(self, tier):
        self.act("console", args=f"vostok_quality {tier.lower()}")
        self.advance(0.55)

    def dismiss_and_verify_clean(self):
        self.act("dismiss_ui")
        self.advance(0.15)
        rnd = self.call("/inspect/round")
        if rnd.get("dialogs"):
            self.act("dismiss_ui")
            self.advance(0.15)
            rnd = self.call("/inspect/round")
        return rnd

    def capture_scene(self, name, expected):
        path = self.root / "scenes" / name
        path.mkdir(parents=True, exist_ok=True)
        rnd = self.dismiss_and_verify_clean()
        print(f"[CAPTURE] {name} dialogs={len(rnd.get('dialogs', []))}", flush=True)
        self.call("/capture/frame", tag="xray", outDir=str(path), lightXray=True)
        start = self.act("airfield_observe")["simClock"]
        self.call("/capture/frame", tag="live", outDir=str(path), fullStages=True)
        stop = self.act("airfield_observe")["simClock"]
        rnd_after = self.call("/inspect/round")
        save(
            path / "sample.json",
            {
                "name": name,
                "start": start,
                "stop": stop,
                "expected": expected,
                "status": self.call("/status"),
                "roundBefore": rnd,
                "roundAfter": rnd_after,
            },
        )
        raw_dir = self.root / "raw_1to1"
        raw_dir.mkdir(parents=True, exist_ok=True)
        shutil.copy2(path / "10_backbuffer_final.png", raw_dir / f"{name}_final.png")
        shutil.copy2(path / "09_postprocess_composed.png", raw_dir / f"{name}_composed.png")

    def run_matrix(self):
        geo = self.call("/inspect/snow_geometry")
        sites = self.call("/inspect/stage1_sites")["sites"]
        spots = self.act("find_world_spots")
        frame = geo["frame"]
        deck = sites["flatDeck"]
        if not deck["found"]:
            raise RuntimeError("flatDeck site not found")
        deck_x = frame["X"] + 100.0 * deck["midX"]
        deck_y = frame["Y"] + 100.0 * deck["groundY"]

        ext_doors = [d for d in spots["extDoors"] if d["snowR"] > 0.08 and d["snowL"] == 0]
        if not ext_doors:
            ext_doors = spots["extDoors"]
        door = max(ext_doors, key=lambda d: d["worldX"])
        door_x, door_y = float(door["worldX"]), float(door["worldY"])

        # Identify hull directly below flatDeck for under-deck checks
        mid_local_x, ground_local_y = float(deck["midX"]), float(deck["groundY"])
        under_hulls = [
            h for h in geo["hulls"]
            if h["bounds"]["Left"] <= mid_local_x <= h["bounds"]["Right"]
            and h["bounds"]["Top"] <= ground_local_y + 0.5
        ]
        under_hulls.sort(key=lambda h: h["bounds"]["Top"], reverse=True)
        meta = {
            "frame": frame,
            "flatDeck": deck,
            "deckWorld": {"x": deck_x, "y": deck_y},
            "door": door,
            "underDeckHulls": under_hulls[:3],
            "gridBounds": geo["Bounds"],
        }
        save(self.root / "scene_sites.json", meta)
        print(f"[SITES] deck=({deck_x:.1f},{deck_y:.1f}) door={door['itemId']}@({door_x:.1f},{door_y:.1f})", flush=True)

        # ---- GROUP A & E: Night Deck — Cursor Straight vs Down (Off / On, High & Low) ----
        self.set_tier("High")
        self.set_weather("equinox", "00:00", "Clear", 0)
        self.act("airfield_actor", x=deck_x, y=deck_y + 155.0)
        self.advance(1.2)
        obs = self.act("airfield_observe")
        ax, ay = float(obs["actor"]["X"]), float(obs["actor"]["Y"])

        # A1: Night deck, cursor straight ahead horizontally, flashlight ON
        fl_on = self.act("equip_flashlight", on=True)
        self.call("/camera", mode="free", x=ax, y=ay - 100.0, zoom=1.0)
        self.act("character_move", left=False, right=False, aim=True, aimDir=1, aimY=0.50, seconds=6.0)
        self.advance(0.6)
        self.capture_scene("A1_night_deck_horiz_light", {
            "tier": "High", "zoom": 1.0, "regime": "night_clear", "flashlight": True,
            "aim": "horiz", "site": "deck", "actorX": ax, "actorY": ay, "fl": fl_on,
        })

        # Shift camera so actor sits at screen x = 0.82*W -> aimDir=1, aimY=0.85 points straight down under feet
        down_cam_x = ax - 614.0
        down_cam_y = ay - 100.0

        # A2: Night deck, cursor directly under feet, flashlight STOWED & OFF
        fl_off = self.act("equip_flashlight", on=False)
        self.act("airfield_gear", mode="stow")
        self.call("/camera", mode="free", x=down_cam_x, y=down_cam_y, zoom=1.0)
        self.act("character_move", left=False, right=False, aim=False, aimDir=1, aimY=0.85, seconds=6.0)
        self.advance(0.6)
        self.capture_scene("A2_night_deck_down_nolight", {
            "tier": "High", "zoom": 1.0, "regime": "night_clear", "flashlight": False,
            "aim": "down", "site": "deck", "actorX": ax, "actorY": ay, "fl": fl_off,
        })

        # A3: Night deck, cursor directly under feet, flashlight ON (High)
        fl_on2 = self.act("equip_flashlight", on=True)
        self.call("/camera", mode="free", x=down_cam_x, y=down_cam_y, zoom=1.0)
        self.act("character_move", left=False, right=False, aim=True, aimDir=1, aimY=0.85, seconds=6.0)
        self.advance(0.6)
        self.capture_scene("A3_night_deck_down_light", {
            "tier": "High", "zoom": 1.0, "regime": "night_clear", "flashlight": True,
            "aim": "down", "site": "deck", "actorX": ax, "actorY": ay, "fl": fl_on2,
        })

        # E1: Night deck, cursor directly under feet, flashlight ON (Low)
        self.set_tier("Low")
        self.act("character_move", left=False, right=False, aim=True, aimDir=1, aimY=0.85, seconds=6.0)
        self.advance(0.6)
        self.capture_scene("E1_night_deck_down_light_low", {
            "tier": "Low", "zoom": 1.0, "regime": "night_clear", "flashlight": True,
            "aim": "down", "site": "deck", "actorX": ax, "actorY": ay, "fl": fl_on2,
        })

        # A4: Night indoor solid floor, door closed, flashlight ON aimed straight down
        self.set_tier("High")
        self.act("set_door", id=door["itemId"], open=False)
        self.act("teleport_character", x=door_x - 200.0, y=door_y - 16.0)
        self.advance(1.2)
        obs_in = self.act("airfield_observe")
        ix, iy = float(obs_in["actor"]["X"]), float(obs_in["actor"]["Y"])
        fl_in = self.act("equip_flashlight", on=True)
        self.call("/camera", mode="free", x=ix - 614.0, y=iy - 60.0, zoom=1.0)
        self.act("character_move", left=False, right=False, aim=True, aimDir=1, aimY=0.85, seconds=6.0)
        self.advance(0.6)
        self.capture_scene("A4_night_indoor_down_light", {
            "tier": "High", "zoom": 1.0, "regime": "night_clear", "flashlight": True,
            "aim": "down", "site": "indoor", "doorId": door["itemId"], "doorOpen": False,
            "actorX": ix, "actorY": iy, "fl": fl_in,
        })

        # Park actor away from door & turn off flashlight for clean daylight/door/zoom measurements
        self.act("equip_flashlight", on=False)
        self.act("teleport_character", x=deck_x + 900.0, y=deck_y + 155.0)
        self.advance(0.5)

        # ---- GROUP B: Day Open Door — Zoom Matrix 0.50 / 1.05 / 1.30 / 2.00 ----
        self.set_weather("equinox", "12:00", "Clear", 0)
        self.act("set_door", id=door["itemId"], open=True)
        self.advance(1.8)
        for tag, z in (
            ("B1_zoom_050", 0.50),
            ("B2_zoom_105", 1.05),
            ("B3_zoom_130", 1.30),
            ("B4_zoom_200", 2.00),
        ):
            self.call("/camera", mode="free", x=door_x, y=door_y + 40.0, zoom=z)
            self.advance(0.5)
            self.capture_scene(tag, {
                "tier": "High", "zoom": z, "regime": "day_clear",
                "site": "door", "doorId": door["itemId"], "doorOpen": True,
            })

        # ---- GROUP C: Day Outdoor / Under-Deck / Deep Below (-26m) / Closed Door / High vs Low ----
        # C4: Day Open Door High zoom=1.0
        self.call("/camera", mode="free", x=door_x, y=door_y + 40.0, zoom=1.0)
        self.advance(0.5)
        self.capture_scene("C4_day_door_open_high", {
            "tier": "High", "zoom": 1.0, "regime": "day_clear",
            "site": "door", "doorId": door["itemId"], "doorOpen": True,
        })

        # C5: Day Open Door Low zoom=1.0
        self.set_tier("Low")
        self.call("/camera", mode="free", x=door_x, y=door_y + 40.0, zoom=1.0)
        self.advance(0.5)
        self.capture_scene("C5_day_door_open_low", {
            "tier": "Low", "zoom": 1.0, "regime": "day_clear",
            "site": "door", "doorId": door["itemId"], "doorOpen": True,
        })

        # C3: Day Closed Door High zoom=1.0
        self.set_tier("High")
        self.act("set_door", id=door["itemId"], open=False)
        self.advance(1.8)
        self.call("/camera", mode="free", x=door_x, y=door_y + 40.0, zoom=1.0)
        self.advance(0.5)
        self.capture_scene("C3_day_door_closed", {
            "tier": "High", "zoom": 1.0, "regime": "day_clear",
            "site": "door", "doorId": door["itemId"], "doorOpen": False,
        })

        # C1: Day Under flatDeck (shows snow top + under-deck hull together)
        self.call("/camera", mode="free", x=deck_x, y=deck_y - 180.0, zoom=1.0)
        self.advance(0.6)
        self.capture_scene("C1_day_under_deck", {
            "tier": "High", "zoom": 1.0, "regime": "day_clear", "site": "under_deck",
        })

        # C2: Day Deep Below flatDeck (-26m)
        self.call("/camera", mode="free", x=deck_x, y=deck_y - 2600.0, zoom=1.0)
        self.advance(0.6)
        self.capture_scene("C2_day_deep_below", {
            "tier": "High", "zoom": 1.0, "regime": "day_clear", "site": "deep_below",
        })

        # ---- GROUP D: Dusk & Night Blizzard (Closed Exterior Door) ----
        self.call("/camera", mode="free", x=door_x, y=door_y + 40.0, zoom=1.0)
        self.set_weather("equinox", "17:40", "Clear", 0)
        self.advance(1.0)
        self.capture_scene("D1_dusk_door_closed", {
            "tier": "High", "zoom": 1.0, "regime": "dusk_clear",
            "site": "door", "doorId": door["itemId"], "doorOpen": False,
        })

        self.set_weather("equinox", "00:00", "Blizzard", 18)
        self.advance(1.5)
        self.capture_scene("D2_night_blizzard_door_closed", {
            "tier": "High", "zoom": 1.0, "regime": "night_blizzard",
            "site": "door", "doorId": door["itemId"], "doorOpen": False,
        })


def main():
    out_dir = Path(sys.argv[1]).resolve()
    game_dir = Path(sys.argv[2]).resolve()
    stand = Stand(out_dir, game_dir)
    try:
        stand.start()
        stand.run_matrix()
    finally:
        stand.close()


if __name__ == "__main__":
    main()
'@

$analyzePy = @'
"""Deterministic lighting audit gate + 1:1 contact sheets & diff/leak visualizers.
Exit codes: 0 GREEN, 1 honest RED (0 invalid fixtures), 2 invalid fixtures / blocker.
"""
import json
import math
from pathlib import Path
import sys
import numpy as np
from PIL import Image, ImageDraw

LUMA = np.array([0.2126, 0.7152, 0.0722], dtype=np.float64)
REQUIRED_STAGES = (
    "02_skylight_illumination",
    "03_lightmap_before_sky",
    "04_lightmap_after_sky",
    "05_rt_background",
    "07_rt_final_before_lightmap",
    "07b_lit_scene_before_atmosphere",
    "07c_lit_scene_after_atmosphere",
    "09_postprocess_composed",
    "10_backbuffer_final",
)
SCENES = (
    "A1_night_deck_horiz_light",
    "A2_night_deck_down_nolight",
    "A3_night_deck_down_light",
    "E1_night_deck_down_light_low",
    "A4_night_indoor_down_light",
    "B1_zoom_050",
    "B2_zoom_105",
    "B3_zoom_130",
    "B4_zoom_200",
    "C4_day_door_open_high",
    "C5_day_door_open_low",
    "C3_day_door_closed",
    "C1_day_under_deck",
    "C2_day_deep_below",
    "D1_dusk_door_closed",
    "D2_night_blizzard_door_closed",
)


def read_json(p: Path):
    return json.loads(p.read_text(encoding="utf-8-sig"))


def require(cond: bool, msg: str):
    if not cond:
        raise ValueError(msg)


def to_luma(arr: np.ndarray) -> np.ndarray:
    return arr[..., 0] * LUMA[0] + arr[..., 1] * LUMA[1] + arr[..., 2] * LUMA[2]


class Scene:
    def __init__(self, root: Path, name: str, pid: int, mvid: str):
        self.name = name
        self._cache = {}
        self.dir = root / "scenes" / name
        require(self.dir.is_dir(), f"{name}: missing directory")
        self.sample = read_json(self.dir / "sample.json")
        self.exp = self.sample["expected"]
        st = self.sample["status"]
        require(
            st["mvid"] == mvid
            and st["pid"] == pid
            and st["inRound"]
            and st["authority"]
            and st["snowReady"]
            and st["submarine"] == "ВОСТОК-10",
            f"{name}: runtime identity mismatch",
        )
        # Strict zero-modal validation (e.g. no "ЧИТЫ РАЗРЕШЕНЫ" / GUIMessageBox)
        d_before = self.sample.get("roundBefore", {}).get("dialogs", [])
        d_after = self.sample.get("roundAfter", {}).get("dialogs", [])
        require(len(d_before) == 0 and len(d_after) == 0, f"{name}: UI modal dialogs open: {d_before} / {d_after}")

        self.world = read_json(self.dir / "world_slice.json")
        self.light = read_json(self.dir / "lights.json")
        self.aux = read_json(self.dir / "xray_light.json")
        probe = read_json(self.dir / "gpu_probe.json")
        clk = float(self.world["weather"]["clockSec"])
        require(self.sample["start"] - 0.08 <= clk <= self.sample["stop"] + 0.08, f"{name}: stale world_slice")

        w = self.light["weather"]
        require(
            self.light["enabled"]
            and w["lightComposited"]
            and not self.light["cinematic"]["syncVeil"]
            and self.light["cinematic"]["screenFadeToBlack"] == 0,
            f"{name}: lighting/cinematic disabled or veil active",
        )
        self.cam = self.light["camera"]
        require(self.aux["qualityTier"] == self.exp["tier"], f"{name}: tier mismatch {self.aux['qualityTier']}!={self.exp['tier']}")
        require(abs(float(self.cam["Zoom"]) - float(self.exp["zoom"])) <= 0.025, f"{name}: zoom mismatch {self.cam['Zoom']}!={self.exp['zoom']}")
        self.size = (int(self.aux["fullWidth"]), int(self.aux["fullHeight"]))
        require(self.size == (1920, 1080), f"{name}: non-1080p size {self.size}")

        stages = {s["Name"]: s for s in probe["stages"]}
        for sname in REQUIRED_STAGES:
            require(sname in stages, f"{name}: missing stage {sname}")
            s = stages[sname]
            require(not s["IsContentLost"], f"{name}: content lost on {sname}")
            if sname != "02_skylight_illumination":
                require((s["Width"], s["Height"]) == self.size, f"{name}: stage {sname} size mismatch")
            require((self.dir / f"{sname}.png").is_file(), f"{name}: missing png {sname}")

        # Verify expected door state if door is within LightXray's reported crop margin
        if "doorId" in self.exp:
            doors = [d for d in self.aux.get("doors", []) if d["id"] == self.exp["doorId"]]
            want_open = 1.0 if self.exp["doorOpen"] else 0.0
            if self.exp.get("site") == "door":
                require(len(doors) == 1, f"{name}: door {self.exp['doorId']} missing in aux")
                require(abs(float(doors[0]["openState"]) - want_open) <= 0.05, f"{name}: door state mismatch {doors[0]['openState']}")
            elif doors:
                require(abs(float(doors[0]["openState"]) - want_open) <= 0.05, f"{name}: door state mismatch {doors[0]['openState']}")

        # Verify flashlight state if applicable (including pixel-level check that OFF really has no beam)
        if "flashlight" in self.exp:
            fl = self.exp.get("fl", {})
            require(fl.get("hasBattery", False) and fl.get("lightIsOn") == self.exp["flashlight"],
                    f"{name}: flashlight setup mismatch {fl}")
            lm03_p99 = float(np.quantile(self.img("03_lightmap_before_sky").max(axis=2), 0.99))
            if not self.exp["flashlight"]:
                require(lm03_p99 <= 20.0, f"{name}: flashlight expected OFF but lm03 p99={lm03_p99:.1f}")

        self._cache = {}

    def img(self, stage: str) -> np.ndarray:
        if stage not in self._cache:
            with Image.open(self.dir / f"{stage}.png") as im:
                self._cache[stage] = np.asarray(im.convert("RGB"), dtype=np.float64)
        return self._cache[stage]

    def world_to_screen(self, wx: float, wy: float):
        t = self.cam["Transform"]
        sx = wx * t["M11"] - wy * t["M21"] + t["M41"]
        sy = wx * t["M12"] - wy * t["M22"] + t["M42"]
        return float(sx), float(sy)

    def world_box(self, wx: float, wy: float, half_w_m: float, half_h_m: float):
        # Returns pixel box (x0, y0, x1, y1) in 1920x1080 screen space
        x0, y0 = self.world_to_screen(wx - half_w_m * 100.0, wy + half_h_m * 100.0)
        x1, y1 = self.world_to_screen(wx + half_w_m * 100.0, wy - half_h_m * 100.0)
        bx0, bx1 = sorted((int(round(x0)), int(round(x1))))
        by0, by1 = sorted((int(round(y0)), int(round(y1))))
        require(0 <= bx0 < bx1 <= self.size[0] and 0 <= by0 < by1 <= self.size[1],
                f"{self.name}: world box out of frame {(bx0, by0, bx1, by1)}")
        require((bx1 - bx0) * (by1 - by0) >= 64, f"{self.name}: tiny ROI {(bx0, by0, bx1, by1)}")
        return (bx0, by0, bx1, by1)

    def crop(self, stage: str, box) -> np.ndarray:
        arr = self.img(stage)
        x0, y0, x1, y1 = box
        if stage == "02_skylight_illumination":
            h, w = arr.shape[:2]
            sx0 = max(0, min(w - 1, int(round(x0 * w / self.size[0]))))
            sx1 = max(sx0 + 1, min(w, int(round(x1 * w / self.size[0]))))
            sy0 = max(0, min(h - 1, int(round(y0 * h / self.size[1]))))
            sy1 = max(sy0 + 1, min(h, int(round(y1 * h / self.size[1]))))
            return arr[sy0:sy1, sx0:sx1]
        return arr[y0:y1, x0:x1]


def center_crop_1to1(arr_u8: np.ndarray, cx: int, cy: int, cw: int, ch: int) -> Image.Image:
    h, w = arr_u8.shape[:2]
    x0 = max(0, min(w - cw, int(round(cx - cw / 2))))
    y0 = max(0, min(h - ch, int(round(cy - ch / 2))))
    return Image.fromarray(arr_u8[y0:y0 + ch, x0:x0 + cw])


def label_tile(im: Image.Image, text: str) -> Image.Image:
    out = im.copy()
    dr = ImageDraw.Draw(out)
    dr.rectangle((0, 0, min(out.width, 6 + len(text) * 7 + 8), 18), fill=(10, 14, 22))
    dr.text((5, 3), text, fill=(245, 248, 255))
    return out


def make_grid(tiles, cols: int, out_path: Path):
    tw, th = tiles[0].size
    rows = math.ceil(len(tiles) / cols)
    canvas = Image.new("RGB", (cols * tw, rows * th), (12, 14, 18))
    for i, t in enumerate(tiles):
        r, c = divmod(i, cols)
        canvas.paste(t, (c * tw, r * th))
    canvas.save(out_path)


def heatmap_rgb(val_2d: np.ndarray, vmax: float = 64.0) -> np.ndarray:
    t = np.clip(val_2d / max(vmax, 1e-3), 0.0, 1.0)
    r = np.clip(np.where(t < 0.5, t * 2.0 * 255.0, 255.0), 0, 255)
    g = np.clip(np.where(t < 0.5, t * 0.6 * 255.0, (1.0 - (t - 0.5) * 2.0) * 200.0 + 55.0), 0, 255)
    b = np.clip(np.where(t < 0.25, 35.0 + t * 4.0 * 160.0, (1.0 - t) * 140.0), 0, 255)
    return np.stack([r, g, b], axis=-1).astype(np.uint8)


def main():
    root = Path(sys.argv[1]).resolve()
    hashes = read_json(root / "hashes.json")
    start = read_json(root / "start_status.json")
    sites = read_json(root / "scene_sites.json")
    pid, mvid = int(start["pid"]), hashes["mvid"]

    failures = []
    errors = []
    metrics = {}
    scenes = {}

    def check(ok: bool, cid: str, detail: str, vals: dict):
        metrics[cid] = {"pass": bool(ok), "detail": detail, **vals}
        status = "PASS" if ok else "FAIL"
        line = f"{status} {cid}: {detail} | " + " ".join(
            f"{k}={v:.3f}" if isinstance(v, float) else f"{k}={v}" for k, v in vals.items()
        )
        print(line)
        if not ok:
            failures.append(line)

    # 1. Load & validate EVERY fixture strictly (any missing/corrupt/modal -> invalid fixture!)
    for name in SCENES:
        try:
            scenes[name] = Scene(root, name, pid, mvid)
        except Exception as exc:
            err = f"{name}: {type(exc).__name__}: {exc}"
            errors.append(err)
            print(f"INVALID {err}")

    if errors:
        print(f"RESULT {len(failures)} failed, {len(errors)} invalid fixtures")
        (root / "audit_report.json").write_text(
            json.dumps({"failures": failures, "invalid": errors, "metrics": metrics}, indent=2),
            encoding="utf-8",
        )
        return 2

    try:
        # 2. Global hygiene: zero UI modal overlay in center + zero NaN/corrupt + wall bleed check
        max_center_modal_frac = 0.0
        worst_modal_scene = ""
        worst_wall_bleed_pct = 0.0
        worst_wall_scene = ""
        for name, sc in scenes.items():
            f10 = sc.img("10_backbuffer_final")
            c09 = sc.img("09_postprocess_composed")
            require(np.all(np.isfinite(f10)) and np.all(np.isfinite(c09)), f"{name}: non-finite pixels")
            # Center 520x260 region where Barotrauma places GUIMessageBox modals ("ЧИТЫ РАЗРЕШЕНЫ")
            diff_center = np.max(np.abs(f10[410:670, 700:1220] - c09[410:670, 700:1220]), axis=2)
            modal_frac = float(np.mean(diff_center > 18.0))
            if modal_frac > max_center_modal_frac:
                max_center_modal_frac = modal_frac
                worst_modal_scene = name
            # Wall bleed check on xray_material
            mat = sc.img("xray_material")
            lm04 = sc.img("04_lightmap_after_sky")
            lm03 = sc.img("03_lightmap_before_sky")
            wall_mask = mat[..., 0] >= 128.0
            wall_px = int(np.count_nonzero(wall_mask))
            if wall_px > 0:
                sky_add = np.sum(np.maximum(0.0, lm04 - lm03), axis=2)
                bleed_pct = 100.0 * float(np.count_nonzero(wall_mask & (sky_add > 18.0))) / wall_px
                if bleed_pct > worst_wall_bleed_pct:
                    worst_wall_bleed_pct = bleed_pct
                    worst_wall_scene = name

        check(
            max_center_modal_frac < 0.12,
            "UI_ZERO_MODALS",
            f"no centered UI modal box across all {len(scenes)} captures (worst={worst_modal_scene})",
            {"maxCenterDiffFrac": max_center_modal_frac},
        )
        check(
            worst_wall_bleed_pct <= 0.10,
            "WALL_ZERO_BLEED",
            f"0% wall-cap sky bleed across all captures (worst={worst_wall_scene})",
            {"worstWallBleedPct": worst_wall_bleed_pct},
        )

        # ---- Sites coordinates ----
        deck_x = float(sites["deckWorld"]["x"])
        deck_y = float(sites["deckWorld"]["y"])
        door_x = float(sites["door"]["worldX"])
        door_y = float(sites["door"]["worldY"])

        # 3. [B1] Zoom 1.05 <-> 1.30 & 0.50..2.00 GI/Sky Stability at identical world points
        b050 = scenes["B1_zoom_050"]
        b105 = scenes["B2_zoom_105"]
        b130 = scenes["B3_zoom_130"]
        b200 = scenes["B4_zoom_200"]
        # World points inside the room to the left of the open exterior door
        zoom_pts = {
            "door_center": (door_x - 30.0, door_y - 20.0),
            "inside_1m": (door_x - 130.0, door_y - 20.0),
            "inside_2m": (door_x - 230.0, door_y - 20.0),
            "inside_3m": (door_x - 330.0, door_y - 20.0),
        }
        z105_lm, z130_lm, z050_lm, z200_lm = {}, {}, {}, {}
        for k, (px, py) in zoom_pts.items():
            z050_lm[k] = float(np.median(to_luma(b050.crop("04_lightmap_after_sky", b050.world_box(px, py, 0.30, 0.35)))))
            z105_lm[k] = float(np.median(to_luma(b105.crop("04_lightmap_after_sky", b105.world_box(px, py, 0.30, 0.35)))))
            z130_lm[k] = float(np.median(to_luma(b130.crop("04_lightmap_after_sky", b130.world_box(px, py, 0.30, 0.35)))))
            z200_lm[k] = float(np.median(to_luma(b200.crop("04_lightmap_after_sky", b200.world_box(px, py, 0.30, 0.35)))))
        rel_drop_2m = abs(z130_lm["inside_2m"] - z105_lm["inside_2m"]) / max(z105_lm["inside_2m"], 5.0)
        rel_drop_3m = abs(z130_lm["inside_3m"] - z105_lm["inside_3m"]) / max(z105_lm["inside_3m"], 5.0)
        rel_drop_1m = abs(z130_lm["inside_1m"] - z105_lm["inside_1m"]) / max(z105_lm["inside_1m"], 5.0)
        worst_zoom_rel = max(rel_drop_1m, rel_drop_2m, rel_drop_3m)
        check(
            worst_zoom_rel <= 0.15,
            "B1_ZOOM_GI_STABILITY_105_130",
            "world-space GI lightmap invariant across Pitch switch (zoom 1.05 vs 1.30)",
            {
                "in1m_105": z105_lm["inside_1m"], "in1m_130": z130_lm["inside_1m"],
                "in2m_105": z105_lm["inside_2m"], "in2m_130": z130_lm["inside_2m"],
                "in3m_105": z105_lm["inside_3m"], "in3m_130": z130_lm["inside_3m"],
                "worstRelDelta": worst_zoom_rel,
            },
        )
        span_rel_2m = (max(z050_lm["inside_2m"], z105_lm["inside_2m"], z130_lm["inside_2m"], z200_lm["inside_2m"])
                       - min(z050_lm["inside_2m"], z105_lm["inside_2m"], z130_lm["inside_2m"], z200_lm["inside_2m"])) / max(z105_lm["inside_2m"], 5.0)
        check(
            span_rel_2m <= 0.25,
            "B1_ZOOM_RANGE_050_200",
            "world-space GI inside_2m stable across zoom 0.50..2.00",
            {
                "z050": z050_lm["inside_2m"], "z105": z105_lm["inside_2m"],
                "z130": z130_lm["inside_2m"], "z200": z200_lm["inside_2m"],
                "relSpan": span_rel_2m,
            },
        )

        # 4. [B2] Deep below deck (-26m) must have 0 sky leak + [B6] 0 double ambient
        c2 = scenes["C2_day_deep_below"]
        deep_box = c2.world_box(deck_x, deck_y - 2600.0, 2.5, 1.5)
        deep_sky_r = float(np.median(c2.crop("02_skylight_illumination", deep_box)[..., 0]))
        deep_lm04 = float(np.median(to_luma(c2.crop("04_lightmap_after_sky", deep_box))))
        deep_lm03 = float(np.median(to_luma(c2.crop("03_lightmap_before_sky", deep_box))))
        deep_final = float(np.median(to_luma(c2.crop("10_backbuffer_final", deep_box))))
        check(
            deep_sky_r <= 10.0 and deep_lm04 <= 12.0,
            "B2_DEEP_BELOW_NO_SKY_LEAK",
            "-26m under deck must not receive 100% sky from SdfWorldRect exit",
            {"skyR": deep_sky_r, "lm04Y": deep_lm04, "lm03Y": deep_lm03, "finalY": deep_final},
        )
        check(
            (deep_lm04 - deep_lm03) <= 2.5,
            "B6_NO_DOUBLE_AMBIENT_DEEP",
            "ResolveCombine must not add exterior ambient below station",
            {"lm04Minus03": deep_lm04 - deep_lm03, "lm03Y": deep_lm03, "lm04Y": deep_lm04},
        )

        # 5. [B3] Day under flatDeck (CastShadow=false) must block sun & sky
        c1 = scenes["C1_day_under_deck"]
        under_box = c1.world_box(deck_x, deck_y - 220.0, 2.2, 0.9)
        under_sky_r = float(np.median(c1.crop("02_skylight_illumination", under_box)[..., 0]))
        under_sky_g = float(np.median(c1.crop("02_skylight_illumination", under_box)[..., 1]))
        under_lm04 = float(np.median(to_luma(c1.crop("04_lightmap_after_sky", under_box))))
        under_final = float(np.median(to_luma(c1.crop("10_backbuffer_final", under_box))))
        check(
            under_sky_g <= 5.0 and under_sky_r <= 10.0 and under_lm04 <= 15.0,
            "B3_DAY_UNDER_DECK_NO_LEAK",
            "daylight sun & sky must not punch through flatDeck into hull beneath",
            {"skyR": under_sky_r, "skyG": under_sky_g, "lm04Y": under_lm04, "finalY": under_final},
        )

        # 6. [B3 & B5] Night Deck: Flashlight aimed vertically straight down (High & Low)
        a1 = scenes["A1_night_deck_horiz_light"]
        a2 = scenes["A2_night_deck_down_nolight"]
        a3 = scenes["A3_night_deck_down_light"]
        e1 = scenes["E1_night_deck_down_light_low"]
        ax = float(a3.exp["actorX"])
        # Under-deck hull directly beneath actor's feet
        deck_under_box = a3.world_box(ax, deck_y - 160.0, 1.2, 0.7)
        diff03_under = to_luma(a3.crop("03_lightmap_before_sky", deck_under_box)) - to_luma(a2.crop("03_lightmap_before_sky", deck_under_box))
        diff04_under = to_luma(a3.crop("04_lightmap_after_sky", deck_under_box)) - to_luma(a2.crop("04_lightmap_after_sky", deck_under_box))
        diff04_under_low = to_luma(e1.crop("04_lightmap_after_sky", deck_under_box)) - to_luma(a2.crop("04_lightmap_after_sky", deck_under_box))
        check(
            float(np.quantile(diff03_under, 0.95)) <= 4.0 and float(np.quantile(diff04_under, 0.95)) <= 4.0 and float(np.quantile(diff04_under_low, 0.95)) <= 4.0,
            "B3_NIGHT_FLASHLIGHT_DECK_NO_LEAK",
            "downward flashlight must not leak through flatDeck into hull below (High & Low)",
            {
                "p95_03_high": float(np.quantile(diff03_under, 0.95)),
                "max_03_high": float(np.max(diff03_under)),
                "p95_04_high": float(np.quantile(diff04_under, 0.95)),
                "p95_04_low": float(np.quantile(diff04_under_low, 0.95)),
            },
        )

        # Snow strip at feet under downward flashlight beam (B5 honest snow response + Night.ps1 multiply parity)
        snow_feet_box = a3.world_box(ax, deck_y + 24.0, 0.65, 0.14)
        snow_gain_03 = float(np.median(to_luma(a3.crop("03_lightmap_before_sky", snow_feet_box)) - to_luma(a2.crop("03_lightmap_before_sky", snow_feet_box))))
        snow_gain_04 = float(np.median(to_luma(a3.crop("04_lightmap_after_sky", snow_feet_box)) - to_luma(a2.crop("04_lightmap_after_sky", snow_feet_box))))
        snow_gain_10 = float(np.median(to_luma(a3.crop("10_backbuffer_final", snow_feet_box)) - to_luma(a2.crop("10_backbuffer_final", snow_feet_box))))
        snow_p99_10 = float(np.quantile(to_luma(a3.crop("10_backbuffer_final", snow_feet_box)), 0.99))
        # Native multiply parity check (compatible with Night.ps1)
        u07 = a3.crop("07_rt_final_before_lightmap", snow_feet_box)
        l04 = a3.crop("04_lightmap_after_sky", snow_feet_box)
        b07 = a3.crop("07b_lit_scene_before_atmosphere", snow_feet_box)
        mul_err_p99 = float(np.quantile(np.abs(b07 - np.minimum(255.0, 2.0 * u07 * l04 / 255.0)), 0.99))
        check(
            snow_gain_03 >= 12.0 and snow_gain_04 >= 12.0 and snow_gain_10 >= 15.0 and snow_p99_10 < 252.0 and mul_err_p99 <= 3.0,
            "B5_SNOW_FLASHLIGHT_DOWN_RESPONSE",
            "snow underfoot responds honestly to downward flashlight without clipping & matches native 2x multiply",
            {
                "gain03": snow_gain_03, "gain04": snow_gain_04, "gain10": snow_gain_10,
                "p99Final": snow_p99_10, "mulErrP99": mul_err_p99,
            },
        )

        # World-space sky stability across cursor/camera shift (A1 vs A2 far snow left of actor)
        far_snow_x = ax - 240.0
        far_box_a1 = a1.world_box(far_snow_x, deck_y + 24.0, 0.5, 0.14)
        far_box_a2 = a2.world_box(far_snow_x, deck_y + 24.0, 0.5, 0.14)
        sky_a1 = float(np.median(a1.crop("02_skylight_illumination", far_box_a1)[..., 0]))
        sky_a2 = float(np.median(a2.crop("02_skylight_illumination", far_box_a2)[..., 0]))
        check(
            abs(sky_a1 - sky_a2) <= 3.0,
            "A1_A2_CURSOR_SHIFT_SKY_STABILITY",
            "far snow sky visibility invariant between horizontal cursor (A1) and cursor under feet (A2)",
            {"skyR_A1": sky_a1, "skyR_A2": sky_a2, "absDiff": abs(sky_a1 - sky_a2)},
        )

        # 7. [B4] Indoor solid floor aimed straight down: no black-screen collapse & no LOS sky bleed
        a4 = scenes["A4_night_indoor_down_light"]
        ix, iy = float(a4.exp["actorX"]), float(a4.exp["actorY"])
        feet_local_box = a4.world_box(ix, iy - 55.0, 0.90, 0.70)
        in_p95_03 = float(np.quantile(to_luma(a4.crop("03_lightmap_before_sky", feet_local_box)), 0.95))
        in_p95_07b = float(np.quantile(to_luma(a4.crop("07b_lit_scene_before_atmosphere", feet_local_box)), 0.95))
        in_med_07b = float(np.median(to_luma(a4.crop("07b_lit_scene_before_atmosphere", feet_local_box))))
        check(
            in_p95_03 >= 18.0 and in_p95_07b >= 22.0 and in_med_07b >= 6.0,
            "B4_INDOOR_AIM_DOWN_NO_BLACK_COLLAPSE",
            "aiming flashlight vertically down into solid indoor floor must not collapse scene to pitch-black",
            {"p95_03": in_p95_03, "p95_07b": in_p95_07b, "med_07b": in_med_07b},
        )
        # LOS background below solid floor must not carry bright unlit sky
        below_floor_box = a4.world_box(ix, iy - 240.0, 1.5, 0.8)
        bg_y_a4 = float(np.median(to_luma(a4.crop("05_rt_background", below_floor_box))))
        bg_y_c2 = float(np.median(to_luma(c2.crop("05_rt_background", deep_box))))
        check(
            bg_y_a4 <= 25.0 and bg_y_c2 <= 25.0,
            "B4_LOS_BACKGROUND_NO_SKY_BLEED",
            "renderTargetBackground in subterranean/LOS shadow must not hold bright unlit sky",
            {"bgY_indoorBelow": bg_y_a4, "bgY_deepBelow": bg_y_c2},
        )

        # 8. [B8] High vs Low parity on Open Door (zoom 1.0)
        c4 = scenes["C4_day_door_open_high"]
        c5 = scenes["C5_day_door_open_low"]
        d_center_box = c4.world_box(door_x, door_y, 0.25, 0.45)
        in_room_box = c4.world_box(door_x - 160.0, door_y - 20.0, 1.40, 0.75)
        dc_g_hi = float(np.mean(c4.crop("02_skylight_illumination", d_center_box)[..., 1]))
        dc_g_lo = float(np.mean(c5.crop("02_skylight_illumination", d_center_box)[..., 1]))
        gi_hi = float(np.mean(to_luma(c4.crop("04_lightmap_after_sky", in_room_box))))
        gi_lo = float(np.mean(to_luma(c5.crop("04_lightmap_after_sky", in_room_box))))
        lm_diff_p99 = float(np.quantile(np.abs(to_luma(c5.crop("04_lightmap_after_sky", in_room_box)) - to_luma(c4.crop("04_lightmap_after_sky", in_room_box))), 0.99))
        gi_rel_diff = abs(gi_lo - gi_hi) / max(gi_hi, 5.0)
        check(
            abs(dc_g_lo - dc_g_hi) <= 4.0 and gi_rel_diff <= 0.08 and lm_diff_p99 <= 12.0,
            "B8_HIGH_LOW_DOOR_PARITY",
            "Low tier must match High tier door aperture shadow & indoor GI within 8%",
            {"doorG_hi": dc_g_hi, "doorG_lo": dc_g_lo, "giMean_hi": gi_hi, "giMean_lo": gi_lo, "lmDiffP99": lm_diff_p99, "giRelDiff": gi_rel_diff},
        )

        # 9. Closed door zero leak (Day & Dusk)
        c3 = scenes["C3_day_door_closed"]
        d1 = scenes["D1_dusk_door_closed"]
        closed_in_box = c3.world_box(door_x - 160.0, door_y - 20.0, 0.70, 0.50)
        c3_g = float(np.median(c3.crop("02_skylight_illumination", closed_in_box)[..., 1]))
        c3_lm = float(np.median(to_luma(c3.crop("04_lightmap_after_sky", closed_in_box))))
        d1_g = float(np.median(d1.crop("02_skylight_illumination", closed_in_box)[..., 1]))
        d1_lm = float(np.median(to_luma(d1.crop("04_lightmap_after_sky", closed_in_box))))
        check(
            c3_g <= 2.0 and c3_lm <= 10.0 and d1_g <= 2.0 and d1_lm <= 10.0,
            "CLOSED_DOOR_ZERO_LEAK_DAY_DUSK",
            "closed exterior door blocks 100% direct sun & sky in Day and Dusk",
            {"dayG": c3_g, "dayLmY": c3_lm, "duskG": d1_g, "duskLmY": d1_lm},
        )

        # 10. [B9] Night Blizzard: shadowed indoor room & dark outdoor shadow must not glow from weather.fx
        d2 = scenes["D2_night_blizzard_door_closed"]
        bliz_in_atmo = to_luma(d2.crop("07c_lit_scene_after_atmosphere", closed_in_box)) - to_luma(d2.crop("07b_lit_scene_before_atmosphere", closed_in_box))
        d2_mat = d2.img("xray_material")
        d2_lm04 = to_luma(d2.img("04_lightmap_after_sky"))
        d2_atmo = to_luma(d2.img("07c_lit_scene_after_atmosphere")) - to_luma(d2.img("07b_lit_scene_before_atmosphere"))
        dark_out_mask = (d2_mat[..., 0] < 128.0) & (d2_mat[..., 1] < 128.0) & (d2_lm04 < 25.0)
        require(int(np.count_nonzero(dark_out_mask)) >= 1000, "D2_night_blizzard_door_closed: missing dark outdoor shadow region")
        dark_out_p95 = float(np.quantile(d2_atmo[dark_out_mask], 0.95))
        dark_out_max = float(np.max(d2_atmo[dark_out_mask]))
        check(
            float(np.quantile(np.abs(bliz_in_atmo), 0.95)) <= 3.0 and dark_out_p95 <= 6.0,
            "B9_BLIZZARD_SHADOW_NO_ATMO_GLOW",
            "blizzard atmosphere must not bleed indoors or glow in dark outdoor shadows",
            {
                "inAtmoP95": float(np.quantile(np.abs(bliz_in_atmo), 0.95)),
                "darkOutAtmoP95": dark_out_p95,
                "darkOutAtmoMax": dark_out_max,
            },
        )

        # ---- Generate Clean 1:1 Contact Sheets & Diff/Leak Maps ----
        # 1. Contact sheet: Zoom 0.50 / 1.05 / 1.30 / 2.00 (each 640x480 exact 1:1 crop around door!)
        zoom_tiles = []
        for sc, lbl in ((b050, "B1 zoom=0.50 (1:1)"), (b105, "B2 zoom=1.05 (1:1)"),
                        (b130, "B3 zoom=1.30 (1:1)"), (b200, "B4 zoom=2.00 (1:1)")):
            cx, cy = sc.world_to_screen(door_x - 120.0, door_y - 10.0)
            tile = center_crop_1to1(sc.img("10_backbuffer_final").astype(np.uint8), int(cx), int(cy), 640, 480)
            zoom_tiles.append(label_tile(tile, lbl))
        make_grid(zoom_tiles, 2, root / "contact_sheet_zoom_1to1.png")

        # 2. Contact sheet: Deck & Aim Down & Under-Deck & Deep Below (6 tiles 640x480 1:1)
        deck_tiles = []
        for sc, wx, wy, lbl in (
            (a1, ax, deck_y, "A1 night horiz light (1:1)"),
            (a2, ax, deck_y - 40, "A2 night down NO light (1:1)"),
            (a3, ax, deck_y - 40, "A3 night down LIGHT (1:1)"),
            (a4, ix, iy - 40, "A4 indoor down LIGHT (1:1)"),
            (c1, deck_x, deck_y - 140, "C1 day under flatDeck (1:1)"),
            (c2, deck_x, deck_y - 2600, "C2 day deep -26m (1:1)"),
        ):
            cx, cy = sc.world_to_screen(wx, wy)
            tile = center_crop_1to1(sc.img("10_backbuffer_final").astype(np.uint8), int(cx), int(cy), 640, 480)
            deck_tiles.append(label_tile(tile, lbl))
        make_grid(deck_tiles, 3, root / "contact_sheet_deck_aim_1to1.png")

        # 3. Contact sheet: Regimes & Tiers (6 tiles 640x480 1:1)
        reg_tiles = []
        for sc, wx, wy, lbl in (
            (c3, door_x - 60, door_y - 10, "C3 day door CLOSED (1:1)"),
            (c4, door_x - 60, door_y - 10, "C4 day door OPEN High (1:1)"),
            (c5, door_x - 60, door_y - 10, "C5 day door OPEN Low (1:1)"),
            (d1, door_x - 60, door_y - 10, "D1 dusk door CLOSED (1:1)"),
            (d2, door_x - 60, door_y - 10, "D2 night BLIZZARD (1:1)"),
            (e1, ax, deck_y - 40, "E1 night down LIGHT Low (1:1)"),
        ):
            cx, cy = sc.world_to_screen(wx, wy)
            tile = center_crop_1to1(sc.img("10_backbuffer_final").astype(np.uint8), int(cx), int(cy), 640, 480)
            reg_tiles.append(label_tile(tile, lbl))
        make_grid(reg_tiles, 3, root / "contact_sheet_regimes_tiers_1to1.png")

        # 4. Diff/Leak Map 1: Zoom 1.05 vs 1.30 world-aligned 04_lightmap (1:1)
        # Sample a 640x480 world patch at 1.05 scale (105 px/m -> 6.1m x 4.57m) centered at (door_x - 160, door_y)
        gw, gh = 640, 480
        wx_lin = (door_x - 160.0) + (np.arange(gw) - gw / 2.0) / 1.05
        wy_lin = (door_y - 10.0) - (np.arange(gh) - gh / 2.0) / 1.05
        WX, WY = np.meshgrid(wx_lin, wy_lin)

        def sample_world_lm(sc: Scene):
            t = sc.cam["Transform"]
            sx = np.clip(np.rint(WX * t["M11"] - WY * t["M21"] + t["M41"]).astype(int), 0, sc.size[0] - 1)
            sy = np.clip(np.rint(WX * t["M12"] - WY * t["M22"] + t["M42"]).astype(int), 0, sc.size[1] - 1)
            return sc.img("04_lightmap_after_sky")[sy, sx]

        lm_105_w = sample_world_lm(b105)
        lm_130_w = sample_world_lm(b130)
        z_diff_abs = np.abs(to_luma(lm_105_w) - to_luma(lm_130_w))
        make_grid([
            label_tile(Image.fromarray(lm_105_w.astype(np.uint8)), "04 LM @ zoom=1.05 (world-aligned 1:1)"),
            label_tile(Image.fromarray(lm_130_w.astype(np.uint8)), "04 LM @ zoom=1.30 (world-aligned 1:1)"),
            label_tile(Image.fromarray(heatmap_rgb(z_diff_abs, 48.0)), f"|1.05 - 1.30| LM diff (max={z_diff_abs.max():.1f})"),
        ], 3, root / "diff_zoom_105_vs_130_1to1.png")

        # 5. Diff/Leak Map 2: Flashlight through flatDeck (A3 - A2 exact 1:1 crop)
        cx, cy = a3.world_to_screen(ax, deck_y - 50.0)
        a3_lm03 = a3.img("03_lightmap_before_sky")
        a2_lm03 = a2.img("03_lightmap_before_sky")
        a3_lm04 = a3.img("04_lightmap_after_sky")
        a2_lm04 = a2.img("04_lightmap_after_sky")
        d03_pos = np.maximum(0.0, to_luma(a3_lm03) - to_luma(a2_lm03))
        d04_pos = np.maximum(0.0, to_luma(a3_lm04) - to_luma(a2_lm04))
        make_grid([
            label_tile(center_crop_1to1(a3.img("10_backbuffer_final").astype(np.uint8), int(cx), int(cy), 640, 480), "A3 night down LIGHT (1:1)"),
            label_tile(center_crop_1to1(heatmap_rgb(d03_pos, 120.0), int(cx), int(cy), 640, 480), "03 LM (A3 - A2) flashlight leak"),
            label_tile(center_crop_1to1(heatmap_rgb(d04_pos, 120.0), int(cx), int(cy), 640, 480), "04 LM (A3 - A2) composite leak"),
        ], 3, root / "leak_deck_flashlight_1to1.png")

        # 6. Diff/Leak Map 3: Day Under-Deck (B3) + Deep Below -26m (B2)
        c1x, c1y = c1.world_to_screen(deck_x, deck_y - 160.0)
        c2x, c2y = c2.world_to_screen(deck_x, deck_y - 2600.0)
        c1_sky = np.asarray(Image.fromarray(c1.img("02_skylight_illumination").astype(np.uint8)).resize(c1.size, Image.NEAREST))
        c2_sky = np.asarray(Image.fromarray(c2.img("02_skylight_illumination").astype(np.uint8)).resize(c2.size, Image.NEAREST))
        make_grid([
            label_tile(center_crop_1to1(c1.img("10_backbuffer_final").astype(np.uint8), int(c1x), int(c1y), 640, 480), "C1 day under flatDeck (1:1)"),
            label_tile(center_crop_1to1(c1_sky, int(c1x), int(c1y), 640, 480), "C1 02_skylight RGB (R=sky G=sun)"),
            label_tile(center_crop_1to1(c2.img("10_backbuffer_final").astype(np.uint8), int(c2x), int(c2y), 640, 480), "C2 day deep -26m (1:1)"),
            label_tile(center_crop_1to1(c2_sky, int(c2x), int(c2y), 640, 480), "C2 02_skylight RGB (R=255 leak!)"),
        ], 2, root / "leak_day_under_deck_and_deep_1to1.png")

        # 7. Diff/Leak Map 4: High vs Low Open Door (B8)
        dx_s, dy_s = c4.world_to_screen(door_x - 100.0, door_y - 10.0)
        hl_diff = np.abs(to_luma(c5.img("04_lightmap_after_sky")) - to_luma(c4.img("04_lightmap_after_sky")))
        make_grid([
            label_tile(center_crop_1to1(c4.img("04_lightmap_after_sky").astype(np.uint8), int(dx_s), int(dy_s), 640, 480), "C4 04_LM High (1:1)"),
            label_tile(center_crop_1to1(c5.img("04_lightmap_after_sky").astype(np.uint8), int(dx_s), int(dy_s), 640, 480), "C5 04_LM Low (1:1)"),
            label_tile(center_crop_1to1(heatmap_rgb(hl_diff, 40.0), int(dx_s), int(dy_s), 640, 480), f"|Low - High| 04_LM diff (max={hl_diff.max():.1f})"),
        ], 3, root / "diff_high_vs_low_door_1to1.png")

    except Exception as exc:
        err = f"ANALYSIS: {type(exc).__name__}: {exc}"
        errors.append(err)
        print(f"INVALID {err}")

    report = {
        "result": "INVALID" if errors else ("FAIL" if failures else "PASS"),
        "failed": len(failures),
        "invalid_fixtures": len(errors),
        "failures": failures,
        "invalid": errors,
        "metrics": metrics,
        "artifacts": {
            "raw_dir": str(root / "raw_1to1"),
            "contact_zoom": str(root / "contact_sheet_zoom_1to1.png"),
            "contact_deck_aim": str(root / "contact_sheet_deck_aim_1to1.png"),
            "contact_regimes_tiers": str(root / "contact_sheet_regimes_tiers_1to1.png"),
            "diff_zoom": str(root / "diff_zoom_105_vs_130_1to1.png"),
            "leak_deck_flashlight": str(root / "leak_deck_flashlight_1to1.png"),
            "leak_day_under_deep": str(root / "leak_day_under_deck_and_deep_1to1.png"),
            "diff_high_low": str(root / "diff_high_vs_low_door_1to1.png"),
        },
    }
    (root / "audit_report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"RESULT {len(failures)} failed, {len(errors)} invalid fixtures")
    return 2 if errors else int(bool(failures))


if __name__ == "__main__":
    sys.exit(main())
'@

Push-Location $RepoRoot
try {
    [void][IO.Directory]::CreateDirectory($OutDir)
    $captureScript = Join-Path $OutDir '_lighting_capture.py'
    $analyzeScript = Join-Path $OutDir '_lighting_analyze.py'
    Set-Content -LiteralPath $captureScript -Value $capturePy -Encoding UTF8
    Set-Content -LiteralPath $analyzeScript -Value $analyzePy -Encoding UTF8

    if (-not $AnalyzeOnly) {
        $busy = Get-Process Barotrauma, DedicatedServer -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$GameDir\*" }
        if ($busy) { throw "Isolated stand occupied by PID $($busy.Id -join ',')" }

        foreach ($d in @($GameDir, "$GameDir\LocalMods", $modDir, "$modDir\Windows", "$modDir\Windows\Client", "$modDir\Windows\Server", "$GameDir\Barotrauma.exe")) {
            if ((Get-Item -LiteralPath $d).LinkType) { throw "Unexpected junction/symlink $d" }
        }
        foreach ($g in @($GameDir, $env:GamePath)) {
            foreach ($f in 'config_player.xml', 'Data/approvedassemblies.xml') {
                $locks += [IO.File]::Open((Join-Path $g $f), 'Open', 'Read', 'Read')
            }
        }

        $hashes = [ordered]@{}
        $shaderDirs = @((Join-Path $RepoRoot 'Shaders'), (Join-Path $RepoRoot 'Content\Vehicles\Shaders'))
        $fxSources = @(Get-ChildItem -LiteralPath $shaderDirs -File -Filter '*.fx' | Sort-Object FullName)
        $mgfxCount = 0
        foreach ($src in $fxSources) {
            foreach ($prof in 'dx11', 'opengl') {
                $bin = Join-Path $src.DirectoryName "$($src.BaseName)_$prof.mgfxo"
                if (!(Test-Path -LiteralPath $bin -PathType Leaf)) { throw "Missing MGFX $bin" }
                $b = [IO.File]::ReadAllBytes($bin)
                if ($b.Length -lt 32 -or [Text.Encoding]::ASCII.GetString($b, 0, 4) -cne 'MGFX' -or $b[4] -ne 8 -or $b[5] -ne [int]($prof -eq 'dx11')) {
                    throw "Invalid MGFX v8 header in $bin"
                }
                $rel = [IO.Path]::GetRelativePath($RepoRoot, $bin)
                $hashes[$rel] = (Get-FileHash -LiteralPath $bin).Hash
                $standBin = Join-Path $modDir $rel
                if ((Get-FileHash -LiteralPath $standBin).Hash -ne $hashes[$rel]) {
                    throw "Stale shader in baro_isolated: $rel"
                }
                $mgfxCount++
            }
        }
        if ($fxSources.Count -ne 13 -or $mgfxCount -ne 26) { throw "Incomplete MGFX set ($mgfxCount/26)" }
        Write-Host "[PASS] MGFX v8 verified: 26/26 synced with baro_isolated"

        $hashes['Barotrauma.dll'] = (Get-FileHash -LiteralPath (Join-Path $GameDir 'Barotrauma.dll')).Hash
        if ($hashes['Barotrauma.dll'] -ne (Get-FileHash -LiteralPath (Join-Path $env:GamePath 'Barotrauma.dll')).Hash) {
            throw 'Engine Barotrauma.dll mismatch between baro_isolated and GamePath'
        }

        if (-not $SkipBuild) {
            $buildOut = Join-Path $OutDir 'build'
            & pwsh -NoProfile -File (Join-Path $RepoRoot 'tools\Verify-Vostok.ps1') -Check Both -ModRoot $RepoRoot -OutputDirectory $buildOut | Tee-Object (Join-Path $OutDir 'build.log')
            if ($LASTEXITCODE -ne 0) { throw "Build failed (exit=$LASTEXITCODE)" }
            $vDir = @(Get-ChildItem -LiteralPath $buildOut -Directory -Filter 'vostok-*' | Sort-Object LastWriteTime -Descending)
            if ($vDir.Count -lt 1) { throw 'Missing build output directory' }
            foreach ($side in 'Client', 'Server') {
                $log = Join-Path $vDir[0].FullName "$side.log"
                if (!(Select-String -Quiet -LiteralPath $log -Pattern '^\s*0 Error\(s\)') -or
                    !(Select-String -Quiet -LiteralPath $log -Pattern '^\s*0 Warning\(s\)')) {
                    throw "Build warnings or errors in $side"
                }
                $name = "VostokMod$side.dll"
                $src = Join-Path $vDir[0].FullName "$side\bin\$name"
                $dst = Join-Path $modDir "Windows\$side\$name"
                if ((Get-Item -LiteralPath $dst).LinkType) { throw "Unsafe link target $dst" }
                $bak = Join-Path $OutDir "$name.original"
                Copy-Item -LiteralPath $dst -Destination $bak -Force
                $busyNow = Get-Process Barotrauma, DedicatedServer -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$GameDir\*" }
                if ($busyNow) { throw "Isolated stand became occupied before deploy by PID $($busyNow.Id -join ',')" }
                Copy-Item -LiteralPath $src -Destination $dst -Force
                $backups[$dst] = $bak
                $hashes[$name] = (Get-FileHash -LiteralPath $src).Hash
                if ((Get-FileHash -LiteralPath $dst).Hash -ne $hashes[$name]) { throw "Deploy SHA mismatch for $name" }
            }
            $clientDll = Join-Path $vDir[0].FullName 'Client\bin\VostokModClient.dll'
        } else {
            $clientDll = Join-Path $modDir 'Windows\Client\VostokModClient.dll'
            $hashes['VostokModClient.dll'] = (Get-FileHash -LiteralPath $clientDll).Hash
            $hashes['VostokModServer.dll'] = (Get-FileHash -LiteralPath (Join-Path $modDir 'Windows\Server\VostokModServer.dll')).Hash
        }

        $hashes['mvid'] = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($clientDll)).ManifestModule.ModuleVersionId.ToString('D')
        $hashes['head'] = (& git -C $RepoRoot rev-parse HEAD).Trim()
        $hashes['LightingAudit.ps1'] = (Get-FileHash -LiteralPath $PSCommandPath).Hash
        $hashes | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutDir 'hashes.json') -Encoding UTF8
        Write-Host "[STAGE] Client MVID=$($hashes['mvid']) HEAD=$($hashes['head']) OutDir=$OutDir"

        & py -3.14 -B -u $captureScript $OutDir $GameDir | Tee-Object (Join-Path $OutDir 'live.log')
        if ($LASTEXITCODE -ne 0) { throw "Live lighting audit capture failed (exit=$LASTEXITCODE)" }
    }

    & py -3.14 -B $analyzeScript $OutDir | Tee-Object (Join-Path $OutDir 'result.log')
    $rc = $LASTEXITCODE
    if (!(Select-String -Quiet -LiteralPath (Join-Path $OutDir 'result.log') -Pattern '^RESULT [0-9]+ failed, 0 invalid fixtures$')) {
        $rc = 2
    }
} catch {
    $rc = 2
    Write-Host "BLOCKER $_"
} finally {
    # Ensure zero lingering isolated stand processes spawned by this run
    $sessPath = Join-Path $OutDir 'session.json'
    if (Test-Path -LiteralPath $sessPath -PathType Leaf) {
        try {
            $sess = Get-Content -LiteralPath $sessPath -Raw | ConvertFrom-Json
            if ($sess.pid) { Stop-Process -Id ([int]$sess.pid) -Force -ErrorAction SilentlyContinue }
        } catch {}
    }
    foreach ($f in $locks) { try { $f.Dispose() } catch {} }
    foreach ($dst in $backups.Keys) {
        Copy-Item -LiteralPath $backups[$dst] -Destination $dst -Force
        if ((Get-FileHash -LiteralPath $dst).Hash -ne (Get-FileHash -LiteralPath $backups[$dst]).Hash) {
            Write-Warning "Stand DLL restore hash mismatch for $dst"
            $rc = 2
        }
    }
    Pop-Location
}

Write-Host "[LIGHTING-AUDIT] ExitCode=$rc OutDir=$OutDir"
exit $rc
