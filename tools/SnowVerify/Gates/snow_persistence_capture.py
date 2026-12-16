"""Live SP + MP capture for SnowPersistence gate on isolated Barotrauma."""
import argparse
import http.client
import json
import os
from pathlib import Path
import subprocess
import sys
import time


def save(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


class LiveStand:
    def __init__(self, out_dir, game_dir, port):
        self.out = out_dir
        self.game = game_dir
        self.port = port
        self.session = out_dir / f"session_{port}.json"
        self.proc = None
        self.token = None

    def start(self, tag, expected_mvid, start_on_deck=True):
        self.session.unlink(missing_ok=True)
        env = dict(
            os.environ,
            VOSTOK_DIAG="1",
            VOSTOK_DIAG_MUTE="1",
            VOSTOK_DIAG_READONLY_PREFS="1",
            VOSTOK_DIAG_START_ON_DECK="1" if start_on_deck else "0",
            VOSTOK_DIAG_PORT=str(self.port),
            VOSTOK_DIAG_SESSION=str(self.session),
            VOSTOK_DIAG_CAPTURES=str(self.out),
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
        for _ in range(240):
            if self.proc.poll() is not None:
                raise RuntimeError(f"{tag}: Barotrauma exited early code={self.proc.returncode}")
            try:
                info = read_json(self.session)
            except (FileNotFoundError, json.JSONDecodeError):
                time.sleep(0.4)
                continue
            if info["pid"] != self.proc.pid:
                raise RuntimeError(f"{tag}: session pid mismatch")
            self.port, self.token = info["port"], info["token"]
            break
        else:
            raise TimeoutError(f"{tag}: diag startup timeout")
        time.sleep(1.5)
        st = None
        for _ in range(80):
            try:
                st = self.call("/status")
                if st.get("screen") == "MainMenuScreen":
                    break
            except Exception:
                pass
            time.sleep(0.4)
        if st is None or st.get("screen") != "MainMenuScreen":
            raise RuntimeError(f"{tag}: MainMenuScreen timeout (screen={st.get('screen') if st else None})")
        save(self.out / f"{tag}_start.json", st)
        if st["pid"] != self.proc.pid or not st["muted"] or st["mvid"] != expected_mvid:
            raise RuntimeError(
                f"{tag}: runtime mismatch pid={st['pid']} muted={st['muted']} mvid={st['mvid']} expected={expected_mvid}"
            )
        print(f"[{tag}] READY pid={st['pid']} mvid={st['mvid']} screen={st['screen']}")
        return st

    def close(self):
        if self.proc and self.proc.poll() is None:
            try:
                self.proc.terminate()
                self.proc.wait(timeout=15)
            except Exception:
                self.proc.kill()
        self.session.unlink(missing_ok=True)

    def call(self, endpoint, **data):
        last_err = None
        for attempt in range(3):
            conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=120)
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
                    raise RuntimeError(f"{endpoint} {data} -> HTTP {res.status}: {body[:260]}")
                return json.loads(body)
            except (http.client.RemoteDisconnected, ConnectionResetError, ConnectionAbortedError) as exc:
                last_err = exc
                if self.proc is not None and self.proc.poll() is not None:
                    raise RuntimeError(f"Barotrauma exited (code={self.proc.returncode}) during {endpoint}") from exc
                time.sleep(0.25)
            finally:
                conn.close()
        raise last_err

    def act(self, action, **data):
        return self.call("/scenario/run", action=action, **data)

    def advance_sp(self, seconds):
        t0 = self.act("airfield_observe")["simClock"]
        deadline = time.monotonic() + max(25.0, seconds * 3.5)
        step_sleep = 0.45 if seconds > 3.0 else 0.10
        while time.monotonic() < deadline:
            now = self.act("airfield_observe")
            if now.get("paused"):
                self.act("unpause")
            if now["simClock"] >= t0 + seconds:
                return now["simClock"]
            time.sleep(step_sleep)
        raise TimeoutError(f"SP simClock stalled waiting {seconds}s")

    def sample_band(self, left, right, bottom, top):
        mid = 0.5 * (left + right)
        w1 = self.call("/inspect/world", left=left, right=mid, bottom=bottom, top=top)["world"]
        w2 = self.call("/inspect/world", left=mid, right=right, bottom=bottom, top=top)["world"]
        by_id = {int(s["id"]): s for s in w1["snowSamples"]}
        for s in w2["snowSamples"]:
            by_id[int(s["id"])] = s
        w2["snowSamples"] = [by_id[k] for k in sorted(by_id)]
        w2["snowCount"] = len(w2["snowSamples"])
        st = self.call("/status")
        return w2, st

    def capture_keyframe(self, out_dir, name, left, right, bottom, top):
        out_dir.mkdir(parents=True, exist_ok=True)
        res = self.call("/capture/frame", tag=name, outDir=str(out_dir), finalOnly=True, fullStages=False)
        w, st = self.sample_band(left, right, bottom, top)
        save(out_dir / f"{name}_world.json", w)
        save(out_dir / f"{name}_status.json", st)
        print(
            f"  [CAP] {name} png={Path(res['backbufferPng']).name} nodes={len(w['snowSamples'])} "
            f"clock={w['weather']['clockSec']:.2f}s fix={st['snowFix']} rev={st['snowRevision']}"
        )
        return w, st


def run_sp(out_dir, game_dir, expected_mvid, hold_seconds):
    sp_dir = out_dir / "sp"
    sp_dir.mkdir(parents=True, exist_ok=True)
    stand = LiveStand(sp_dir, game_dir, 47964)
    try:
        stand.start("sp", expected_mvid, start_on_deck=True)
        stand.act("start_sandbox", sub="ВОСТОК-10", seed="vostok-snow-optics")
        for _ in range(180):
            st = stand.call("/status")
            if st["inRound"] and st["snowReady"] and st["authority"]:
                break
            time.sleep(0.25)
        else:
            raise TimeoutError("SP sandbox timeout")

        stand.act("stop_cinematics")
        stand.act("unpause")
        for args in ("season equinox", "timescale 10080", "time 12:00 0", "set Clear 0", "wind 0 270 0"):
            stand.act("weather", args=args)
        stand.act("snow_reset", depth=0.54, density=125)
        stand.advance_sp(1.5)

        geo = stand.call("/inspect/snow_geometry")
        frame = geo["frame"]
        deck = stand.call("/inspect/stage1_sites")["sites"]["flatDeck"]
        if not deck["found"] or deck["length"] < 14.0:
            raise RuntimeError(f"SP flatDeck unusable: {deck}")

        cx, cy = deck["midX"], deck["groundY"]
        wx, wy = frame["X"] + 100.0 * cx, frame["Y"] + 100.0 * cy
        roi_l, roi_r = cx - 8.0, cx + 8.0
        roi_b, roi_t = cy - 0.25, cy + 0.25
        cam_x, cam_y = wx, wy + 115.0
        save(
            sp_dir / "scene.json",
            dict(
                frame=frame,
                deck=deck,
                cx=cx,
                cy=cy,
                wx=wx,
                wy=wy,
                camX=cam_x,
                camY=cam_y,
                roi=dict(left=roi_l, right=roi_r, bottom=roi_b, top=roi_t),
                zones=dict(
                    foot=[cx - 6.2, cx - 2.2],
                    shovel=[cx - 1.6, cx + 1.4],
                    tyre=[cx + 2.2, cx + 7.2],
                ),
                holdSeconds=hold_seconds,
            ),
        )

        # Keep actor outside ROI during pristine baseline capture
        stand.act("airfield_actor", x=wx - 1350.0, y=wy + 135.0)
        stand.call("/camera", mode="free", x=cam_x, y=cam_y, zoom=1.0)
        stand.advance_sp(1.2)
        stand.act("console", args="vostok_quality high")
        stand.advance_sp(0.6)
        stand.act("reset_timings")
        stand.capture_keyframe(sp_dir, "before", roi_l, roi_r, roi_b, roi_t)

        # Zone 1: Walk footprints across [cx-6.0 .. cx-2.6]
        print("[SP] Zone 1: walking footprints...")
        stand.act("teleport_character", x=wx - 580.0, y=wy + 135.0)
        stand.advance_sp(0.8)
        stand.act("character_move", right=True, run=False, seconds=2.3)
        stand.advance_sp(2.7)

        # Zone 2: Shovel dig + throw berm around cx - 0.4
        print("[SP] Zone 2: shovel excavation + berm...")
        stand.act("teleport_character", x=wx - 90.0, y=wy + 135.0)
        stand.advance_sp(0.6)
        gear = stand.act("airfield_gear", mode="dig")
        if not gear.get("equipped"):
            raise RuntimeError(f"SP failed to equip shovel: {gear}")
        stand.advance_sp(0.4)
        stand.act("character_move", right=False, aimDir=1, aimY=0.79, seconds=0.44)
        stand.advance_sp(0.45)
        stand.act("character_move", right=False, aimDir=1, aimY=0.79, aim=False, shoot=True, use=True, seconds=0.80)
        stand.advance_sp(0.95)
        # Immediate post-cut snapshot right as blade exits snow
        w_cut0, st_cut0 = stand.sample_band(cx - 2.0, cx + 2.0, roi_b, roi_t)
        save(sp_dir / "post_shovel_t0_world.json", w_cut0)
        stand.advance_sp(0.75)
        loaded = stand.act("airfield_gear")
        print(f"  [SP] shovel carriedKg={loaded.get('carriedKg')}")
        if float(loaded.get("carriedKg", 0)) > 0.1:
            stand.act("character_move", right=False, aimDir=1, aimY=0.38, aim=True, shoot=True, use=True, seconds=0.80)
            stand.advance_sp(1.8)
        stand.act("airfield_gear", mode="stow")
        stand.act("teleport_character", x=wx - 1350.0, y=wy + 135.0)
        stand.advance_sp(0.6)

        # Zone 3: Spawn bovc4310 and drive right across [cx+2.4 .. cx+7.2], then clear frame
        print("[SP] Zone 3: bovc4310 tyre rut...")
        truck_id = stand.act("truck_spawn", x=wx + 240.0, y=wy + 155.0)["id"]
        stand.advance_sp(1.8)
        v = next(x for x in stand.call("/inspect/world")["world"]["vehicles"] if x["id"] == truck_id)
        stand.act("teleport_character", x=v["worldX"] - 285.0 * v["dir"], y=v["worldY"] + 53.0)
        stand.advance_sp(0.4)
        for k in range(55):
            v = next(x for x in stand.call("/inspect/world")["world"]["vehicles"] if x["id"] == truck_id)
            if v["seated"]:
                break
            if k % 6 == 0 and not v["boarding"]:
                stand.act("board_vehicle", id=truck_id, seat=0)
            stand.advance_sp(0.22)
        else:
            raise RuntimeError(f"SP boarding failed: {v}")
        stand.act("vehicle_ignition", id=truck_id, on=True)
        for _ in range(50):
            stand.advance_sp(0.2)
            v = next(x for x in stand.call("/inspect/world")["world"]["vehicles"] if x["id"] == truck_id)
            if v["ignitionState"] == "Running":
                break
        else:
            raise RuntimeError(f"SP truck ignition failed: {v}")
        stand.act("vehicle_drive", id=truck_id, throttle=1, brake=0, seconds=6.5)
        stand.advance_sp(7.0)
        stand.act("vehicle_drive", id=truck_id, throttle=0, brake=255, seconds=1.5)
        stand.advance_sp(1.2)
        stand.act("vehicle_ignition", id=truck_id, on=False)
        stand.advance_sp(0.5)
        v_end = next((x for x in stand.call("/inspect/world")["world"]["vehicles"] if x["id"] == truck_id), None)
        if v_end is not None:
            print(f"  [SP] truck parked at worldX={v_end['worldX']:.1f} (camX={cam_x:.1f}, dx={v_end['worldX']-cam_x:.1f}px)")
        else:
            print("  [SP] truck drove cleanly off-screen (cleared camera ROI)")

        # Re-assert exact static camera and calm weather before T1 time hold
        stand.call("/camera", mode="free", x=cam_x, y=cam_y, zoom=1.0)
        stand.act("unpause")

        # T1 Time Hold: t+1s, t+10s, t+30s, t+90s (scaled proportionally only if --hold != 90)
        print(f"[SP] T1 Hold ({hold_seconds}s calm)...")
        t_marks = [1, 10, 30, hold_seconds]
        if hold_seconds < 30:
            t_marks = [1, max(2, hold_seconds // 3), max(3, (2 * hold_seconds) // 3), hold_seconds]
        prev_t = 0
        labels = ("t1s", "t10s", "t30s", "t90s")
        for label, mark in zip(labels, t_marks):
            stand.advance_sp(float(mark - prev_t))
            prev_t = mark
            stand.capture_keyframe(sp_dir, label, roi_l, roi_r, roi_b, roi_t)

        # T2 Camera, Zoom & Quality stress
        print("[SP] T2 Camera pan + zoom stress...")
        stand.call("/camera", mode="free", x=cam_x + 12000.0, y=cam_y + 3000.0, zoom=0.5)
        stand.advance_sp(1.5)
        stand.call("/camera", mode="free", x=cam_x, y=cam_y, zoom=2.4)
        stand.advance_sp(1.0)
        stand.call("/camera", mode="free", x=cam_x, y=cam_y, zoom=0.55)
        stand.advance_sp(1.0)
        stand.call("/camera", mode="free", x=cam_x, y=cam_y, zoom=1.0)
        stand.advance_sp(1.0)
        stand.capture_keyframe(sp_dir, "after_cam_return", roi_l, roi_r, roi_b, roi_t)

        print("[SP] T2 Quality toggle High -> Low -> High...")
        stand.act("console", args="vostok_quality low")
        stand.advance_sp(1.5)
        stand.act("console", args="vostok_quality high")
        stand.advance_sp(1.5)
        stand.capture_keyframe(sp_dir, "after_quality_toggle", roi_l, roi_r, roi_b, roi_t)
    finally:
        stand.close()


def run_mp(out_dir, game_dir, expected_mvid):
    mp_dir = out_dir / "mp"
    mp_dir.mkdir(parents=True, exist_ok=True)
    stand = LiveStand(mp_dir, game_dir, 47965)
    srv_port, srv_query, owner_key = 27051, 27052, 133751
    try:
        stand.start("mp", expected_mvid, start_on_deck=True)
        print("[MP] Hosting isolated DedicatedServer...")
        stand.act(
            "host_local_mp",
            port=srv_port,
            queryPort=srv_query,
            ownerKey=owner_key,
            name="client1",
            serverName="VostokPersistenceMP",
            deferConnect=True,
        )
        srv_log = mp_dir / "server-stdout.log"
        deadline = time.monotonic() + 90.0
        while time.monotonic() < deadline:
            try:
                txt = srv_log.read_text(encoding="utf-8", errors="ignore")
                if "Server started" in txt:
                    break
            except FileNotFoundError:
                pass
            time.sleep(0.3)
        else:
            raise TimeoutError("MP DedicatedServer did not reach 'Server started'")

        print("[MP] Connecting client1...")
        stand.act("connect_local_mp", port=srv_port, ownerKey=owner_key, name="client1")
        scr = ""
        for _ in range(90):
            time.sleep(0.5)
            try:
                st = stand.call("/status")
                scr = st.get("screen", "")
                if scr in ("NetLobbyScreen", "GameScreen") or st.get("inRound"):
                    break
            except Exception:
                pass
        if scr == "NetLobbyScreen":
            time.sleep(0.6)
            stand.act("console", args='sub "ВОСТОК-10"', server=True)
            time.sleep(0.6)
            stand.act("console", args="start", server=True)

        for _ in range(150):
            time.sleep(0.6)
            try:
                st = stand.call("/status")
            except Exception:
                continue
            if (
                st["inRound"]
                and st["snowReady"]
                and st["fieldSynced"]
                and st["snowHybrid"]
                and st["snowNodes"] > 0
                and st["screen"] == "GameScreen"
                and float(st["weatherDrawMs"]) > 0.0001
            ):
                print(
                    f"[MP] LIVE sub={st['submarine']} auth={st['authority']} hybrid={st['snowHybrid']} "
                    f"commit={st['snowCommit']} fix={st['snowFix']} hot={st['snowHot']}"
                )
                break
        else:
            st_fail = stand.call("/status")
            save(mp_dir / "mp_sync_fail.json", st_fail)
            raise TimeoutError(f"MP sync failed: {st_fail.get('snowProgress')}")

        time.sleep(1.0)
        stand.act("stop_cinematics")
        stand.act("unpause")
        for cmd in ("enablecheats", "weather time 12:00 0", "weather set Clear 0", "weather wind 0 270 0"):
            stand.act("console", args=cmd, server=True)
        time.sleep(1.0)

        geo = stand.call("/inspect/snow_geometry")
        frame = geo["frame"]
        deck = stand.call("/inspect/stage1_sites")["sites"]["flatDeck"]
        cx, cy = deck["midX"], deck["groundY"]
        wx, wy = frame["X"] + 100.0 * cx, frame["Y"] + 100.0 * cy

        stand.act("teleport_mp", x=wx - 220.0, y=wy + 135.0)
        time.sleep(1.5)
        st_post_tp = stand.call("/status")
        ctrl = st_post_tp.get("controlled")
        # If teleport_mp landed elsewhere, center on controlled character's real local X if on deck
        if ctrl and abs(ctrl["worldX"] - (wx - 220.0)) > 600.0:
            wx, wy = ctrl["worldX"] + 160.0, ctrl["worldY"] - 100.0
            cx = (wx - frame["X"]) / 100.0
            cy = (wy - frame["Y"]) / 100.0
        roi_l, roi_r = cx - 4.0, cx + 6.0
        roi_b, roi_t = cy - 1.0, cy + 2.5
        cam_x, cam_y = wx + 80.0, wy + 115.0
        stand.call("/camera", mode="free", x=cam_x, y=cam_y, zoom=1.0)
        time.sleep(0.5)
        save(mp_dir / "scene.json", dict(cx=cx, cy=cy, wx=wx, wy=wy, camX=cam_x, camY=cam_y, roi=dict(left=roi_l, right=roi_r, bottom=roi_b, top=roi_t)))

        _, st0 = stand.capture_keyframe(mp_dir, "mp_before", roi_l, roi_r, roi_b, roi_t)
        fix_start = int(st0["snowFix"])

        print("[MP] Walking + server dig + sampling reconciliation over 10s...")
        stand.act("character_move", right=True, run=False, seconds=2.2)
        series = []
        t_start = time.monotonic()
        # Trigger a real dig at t~1.2s as well so MP deformation is unmistakable
        dug = False
        while time.monotonic() - t_start < 10.5:
            elapsed = time.monotonic() - t_start
            if elapsed >= 1.2 and not dug:
                dug = True
                try:
                    stand.act("console", args="weather dig", server=True)
                except Exception:
                    pass
            w, st = stand.sample_band(roi_l, roi_r, roi_b, roi_t)
            samples = w["snowSamples"]
            min_t = min((s["hTread"] for s in samples), default=0.0)
            min_f = min((s["hFront"] for s in samples), default=0.0)
            avg_b = sum(s["hBack"] for s in samples) / max(1, len(samples))
            series.append(
                dict(
                    t=round(elapsed, 3),
                    n=len(samples),
                    avgB=round(avg_b, 4),
                    minT=round(min_t, 4),
                    minF=round(min_f, 4),
                    fix=st["snowFix"],
                    hot=st["snowHot"],
                    commit=st["snowCommit"],
                    rev=st["snowRevision"],
                    rx=st["snowReceived"],
                    synced=st["fieldSynced"],
                    pumpEx=st["pumpNetworkExceptions"],
                )
            )
            if abs(elapsed - 2.6) < 0.35 and not (mp_dir / "mp_t1s.png").is_file():
                stand.capture_keyframe(mp_dir, "mp_t1s", roi_l, roi_r, roi_b, roi_t)
            time.sleep(0.32)

        stand.capture_keyframe(mp_dir, "mp_t10s", roi_l, roi_r, roi_b, roi_t)
        st_end = stand.call("/status")
        save(
            mp_dir / "mp_series.json",
            dict(
                fixStart=fix_start,
                fixEnd=int(st_end["snowFix"]),
                fixDelta=int(st_end["snowFix"]) - fix_start,
                progress=st_end["snowProgress"],
                pumpExceptions=int(st_end["pumpNetworkExceptions"]),
                fieldSynced=bool(st_end["fieldSynced"]),
                samples=series,
            ),
        )
        print(
            f"[MP] DONE fixStart={fix_start} fixEnd={st_end['snowFix']} "
            f"hot={st_end['snowHot']} progress={st_end['snowProgress']}"
        )
    finally:
        stand.close()
        # Ensure isolated DedicatedServer.exe is terminated cleanly
        subprocess.run(
            [
                "pwsh",
                "-NoProfile",
                "-Command",
                f"Get-CimInstance Win32_Process -Filter \"Name='DedicatedServer.exe'\" -ErrorAction SilentlyContinue | "
                f"Where-Object {{ $_.ExecutablePath -like '{game_dir}*' }} | "
                f"ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }}",
            ],
            check=False,
            capture_output=True,
        )


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("out_dir")
    ap.add_argument("--game", default=r"D:\_AgentArtifacts\runs\baro_isolated")
    ap.add_argument("--hold", type=int, default=90)
    args = ap.parse_args()

    out_dir = Path(args.out_dir).resolve()
    game_dir = Path(args.game).resolve()
    hashes = read_json(out_dir / "hashes.json")
    expected_mvid = hashes["mvid"]

    run_sp(out_dir, game_dir, expected_mvid, args.hold)
    run_mp(out_dir, game_dir, expected_mvid)


if __name__ == "__main__":
    main()
