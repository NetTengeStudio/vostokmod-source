"""Live slope snowfall/blizzard capture on isolated Barotrauma (ВОСТОК-10 chain=50)."""
import argparse
import http.client
import json
import math
import os
from pathlib import Path
import subprocess
import time


def save(path: Path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")


def read_json(path: Path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


class LiveStand:
    def __init__(self, out_dir: Path, game_dir: Path, port: int):
        self.out = out_dir
        self.game = game_dir
        self.port = port
        self.session = out_dir / f"session_{port}.json"
        self.proc = None
        self.token = ""

    def start(self, expected_mvid: str):
        self.session.unlink(missing_ok=True)
        env = dict(
            os.environ,
            VOSTOK_DIAG="1",
            VOSTOK_DIAG_MUTE="1",
            VOSTOK_DIAG_READONLY_PREFS="1",
            VOSTOK_DIAG_START_ON_DECK="1",
            VOSTOK_DIAG_PORT=str(self.port),
            VOSTOK_DIAG_SESSION=str(self.session),
            VOSTOK_DIAG_CAPTURES=str(self.out / "frames"),
            ALSOFT_DRIVERS="null",
            SDL_AUDIODRIVER="dummy",
            SteamAppId="602960",
        )
        si = subprocess.STARTUPINFO()
        si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
        si.wShowWindow = subprocess.SW_HIDE
        self.proc = subprocess.Popen(
            [str(self.game / "Barotrauma.exe"), "-skipintro"],
            cwd=str(self.game),
            env=env,
            startupinfo=si,
        )
        for _ in range(240):
            if self.proc.poll() is not None:
                raise RuntimeError(f"Barotrauma exited early code={self.proc.returncode}")
            try:
                info = read_json(self.session)
            except (FileNotFoundError, json.JSONDecodeError):
                time.sleep(0.35)
                continue
            if info["pid"] != self.proc.pid:
                raise RuntimeError("session pid mismatch")
            self.port, self.token = info["port"], info["token"]
            break
        else:
            raise TimeoutError("diag startup timeout")

        time.sleep(1.2)
        st = None
        for _ in range(80):
            try:
                st = self.call("/status")
                if st.get("screen") == "MainMenuScreen":
                    break
            except Exception:
                pass
            time.sleep(0.35)
        if st is None or st.get("screen") != "MainMenuScreen":
            raise RuntimeError("MainMenuScreen timeout")
        if st["pid"] != self.proc.pid or not st["muted"] or st["mvid"] != expected_mvid:
            raise RuntimeError(
                f"identity mismatch pid={st['pid']} muted={st['muted']} mvid={st['mvid']} expected={expected_mvid}"
            )
        self.act("lab_steam_notice")
        self.act("dismiss_ui")
        print(f"[SLOPE] READY pid={st['pid']} mvid={st['mvid']}", flush=True)
        return st

    def close(self):
        if self.proc and self.proc.poll() is None:
            try:
                self.proc.terminate()
                self.proc.wait(timeout=15)
            except Exception:
                self.proc.kill()
        self.session.unlink(missing_ok=True)

    def call(self, endpoint: str, **data):
        last_err = None
        for _ in range(4):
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
                    raise RuntimeError(f"{endpoint} {data} -> HTTP {res.status}: {body[:240]}")
                return json.loads(body)
            except (http.client.RemoteDisconnected, ConnectionResetError, ConnectionAbortedError, TimeoutError) as exc:
                last_err = exc
                if self.proc is not None and self.proc.poll() is not None:
                    raise RuntimeError(f"Barotrauma exited (code={self.proc.returncode}) during {endpoint}") from exc
                time.sleep(0.25)
            finally:
                conn.close()
        raise last_err

    def act(self, action: str, **data):
        return self.call("/scenario/run", action=action, **data)

    def dismiss_clean(self):
        self.act("dismiss_ui")
        time.sleep(0.15)
        rnd = self.call("/inspect/round")
        if rnd.get("dialogs"):
            self.act("dismiss_ui")
            time.sleep(0.15)
            rnd = self.call("/inspect/round")
        return rnd


def locate_chain50_slope(stand: LiveStand, ybase: float):
    # Prefer the sustained steep walkable slope on ВОСТОК-10 chain=50 (20-29 deg, away from flat deck elbow)
    search_boxes = [
        ("chain50_steep", 701.5, ybase - 30.0, 714.0, ybase + 50.0),
        ("chain50_leftslope", 694.5, ybase - 30.0, 702.0, ybase + 50.0),
        ("chain50_wide", 690.0, ybase - 30.0, 730.0, ybase + 50.0),
    ]
    for zone_name, left, bottom, right, top in search_boxes:
        w = stand.call("/inspect/world", left=left, bottom=bottom, right=right, top=top)["world"]
        by_chain = {}
        for s in w["snowSamples"]:
            by_chain.setdefault(int(s["chain"]), []).append(s)
        # Prefer chain 50 explicitly when present
        ordered = []
        if 50 in by_chain:
            ordered.append((50, by_chain[50]))
        for cid, arr in sorted(by_chain.items(), key=lambda kv: -len(kv[1])):
            if cid != 50:
                ordered.append((cid, arr))
        for cid, arr in ordered:
            if len(arr) < 35:
                continue
            arr.sort(key=lambda s: s["x"])
            for wi in range(0, len(arr) - 34, 3):
                a, bnd = arr[wi], arr[wi + 34]
                dx = bnd["x"] - a["x"]
                if dx < 1.2:
                    continue
                grade = abs((bnd["y"] - a["y"]) / dx)
                sl = arr[wi:wi + 35]
                min_h = min(s["hBack"] for s in sl)
                avg_h = sum(s["hBack"] for s in sl) / len(sl)
                if 0.28 <= grade <= 0.65 and min_h >= 0.14 and avg_h >= 0.22:
                    mid = arr[wi + 17]
                    return {
                        "zone": zone_name,
                        "chain": cid,
                        "slope": round(grade, 4),
                        "angleDeg": round(math.degrees(math.atan(grade)), 2),
                        "avgH": round(avg_h, 4),
                        "minH": round(min_h, 4),
                        "startX": a["x"],
                        "startY": a["y"],
                        "endX": bnd["x"],
                        "endY": bnd["y"],
                        "midX": mid["x"],
                        "midY": mid["y"],
                    }
    raise RuntimeError("Could not find walkable ВОСТОК-10 chain=50 slope in [15.6..33.0 deg]")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("out_dir")
    ap.add_argument("--game", default=r"D:\_AgentArtifacts\runs\baro_isolated")
    args = ap.parse_args()

    out_dir = Path(args.out_dir).resolve()
    game_dir = Path(args.game).resolve()
    hashes = read_json(out_dir / "hashes.json")
    expected_mvid = hashes["mvid"]

    stand = LiveStand(out_dir, game_dir, 47968)
    try:
        st_start = stand.start(expected_mvid)
        stand.act("start_sandbox", sub="ВОСТОК-10", seed="vostok-snow-optics")
        for _ in range(180):
            st = stand.call("/status")
            if st["inRound"] and st["snowReady"] and st["authority"]:
                break
            time.sleep(0.25)
        else:
            raise TimeoutError("Sandbox round startup timeout")

        stand.act("stop_cinematics")
        stand.act("unpause")
        stand.dismiss_clean()
        for wcmd in ("season equinox", "time 12:00 0", "set Clear 0", "wind 2 270 0"):
            stand.act("weather", args=wcmd)
        time.sleep(0.9)

        # Dump exact compiled ВОСТОК-10 geometry for the SnowRD=1 exact mutation trace
        geo = stand.call("/inspect/snow_geometry")
        save(out_dir / "snow_geometry.json", geo)
        fx, fy = float(geo["frame"]["X"]), float(geo["frame"]["Y"])
        sites = stand.call("/inspect/stage1_sites")["sites"]
        slot0 = sites["flatDeck"]["slots"][0]
        ybase = float(slot0["groundY"])

        slope_site = locate_chain50_slope(stand, ybase)
        print(f"[SLOPE] Located slope: {slope_site}", flush=True)

        # Activate blizzard/snowfall on the real slope
        stand.act("weather", args="set Blizzard 0")
        stand.act("weather", args="time 12:00 0")
        stand.act("weather", args="wind 18 270 0")

        stx = fx + slope_site["midX"] * 100.0
        sty = fy + (slope_site["midY"] + slope_site["avgH"] + 1.35) * 100.0
        stand.act("airfield_actor", x=stx, y=sty + 15.0, workwear=True)
        time.sleep(0.55)
        gear = stand.act("airfield_gear", mode="dig")
        if not gear.get("equipped"):
            raise RuntimeError(f"Failed to equip shovel on slope: {gear}")

        # Fixed world camera framing the slope section cleanly at 1:1
        cam_x = stx
        cam_y = sty - 40.0
        stand.call("/camera", mode="free", x=cam_x, y=cam_y, zoom=1.45)
        time.sleep(0.6)

        slope_roi = {
            "left": slope_site["midX"] - 4.0,
            "bottom": slope_site["midY"] - 4.0,
            "right": slope_site["midX"] + 4.0,
            "top": slope_site["midY"] + 4.5,
        }
        frames_dir = out_dir / "frames"
        frames_dir.mkdir(parents=True, exist_ok=True)
        modal_dir = out_dir / "modal_check"
        modal_dir.mkdir(parents=True, exist_ok=True)

        dialogs_log = {}
        timeseries = {}
        frame_files = {}

        def snap(tag: str, full_stages: bool = False):
            rnd_b = stand.dismiss_clean()
            w = stand.call("/inspect/world", **slope_roi)["world"]
            target_dir = modal_dir if full_stages else frames_dir
            res = stand.call(
                "/capture/frame",
                tag=tag,
                outDir=str(target_dir),
                finalOnly=not full_stages,
                fullStages=full_stages,
                stage1=False,
            )
            rnd_a = stand.call("/inspect/round")
            dialogs_log[tag] = {"before": rnd_b.get("dialogs", []), "after": rnd_a.get("dialogs", [])}
            timeseries[tag] = {
                "weather": w["weather"],
                "snowSamples": w["snowSamples"],
            }
            frame_files[tag] = res["backbufferPng"]
            print(
                f"  [SLOPE-CAP] {tag} nodes={len(w['snowSamples'])} "
                f"fall={w['weather'].get('Snowfall', 0):.2f} drift={w['weather'].get('Drifting', 0):.2f} "
                f"windX={w['weather'].get('windX', 0):.1f}",
                flush=True,
            )

        # t0_before (fullStages=True for zero-modal pixel check + baseline)
        snap("t0_before", full_stages=True)
        st_live = stand.call("/status")

        # Walk downhill & uphill across the slope
        up_right = slope_site["endY"] >= slope_site["startY"]
        stand.act("character_move", left=up_right, right=(not up_right), run=False, seconds=1.0)
        time.sleep(1.15)
        stand.act("character_move", left=(not up_right), right=up_right, run=False, seconds=1.0)
        time.sleep(1.15)

        # Dig 2 real shovel cuts on the slope + throw excavated snow away
        for aim_dir in (1, -1):
            stand.act("character_move", left=False, right=False, aimDir=aim_dir, aimY=0.79, seconds=0.25)
            time.sleep(0.30)
            stand.act("character_move", left=False, right=False, aim=False, shoot=True, use=True, aimDir=aim_dir, aimY=0.79, seconds=0.45)
            time.sleep(1.25)
            stand.act("character_move", left=False, right=False, aim=True, shoot=True, use=True, aimDir=aim_dir, aimY=0.36, seconds=0.50)
            time.sleep(0.95)

        # Step actor slightly aside so the cut edge is clearly visible in 1:1 crop
        stand.act("teleport_character", x=stx - 280.0, y=sty + 80.0)
        time.sleep(0.45)
        snap("t1_after_walk_dig", full_stages=False)

        for sec in (5, 10, 20):
            wait_s = 5.0 if sec in (5, 10) else 10.0
            time.sleep(wait_s)
            snap(f"t_{sec}s", full_stages=False)

        save(
            out_dir / "slope_capture.json",
            {
                "startStatus": st_start,
                "liveStatus": st_live,
                "frame": geo["frame"],
                "layoutHash": geo["layout"],
                "camera": {"x": cam_x, "y": cam_y, "zoom": 1.45},
                "slopeSite": slope_site,
                "modalDir": str(modal_dir),
                "dialogs": dialogs_log,
                "frameFiles": frame_files,
                "timeseries": timeseries,
            },
        )
        print("[SLOPE] Live capture complete.", flush=True)
    finally:
        stand.close()


if __name__ == "__main__":
    main()
