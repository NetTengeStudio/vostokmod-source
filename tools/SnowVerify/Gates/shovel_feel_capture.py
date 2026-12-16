"""Live SP + Hybrid MP shovel feel & 60 FPS flight smoothness capture on isolated Barotrauma."""
import argparse
import http.client
import json
import os
from pathlib import Path
import subprocess
import sys
import threading
import time


def save(path: Path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")


def read_json(path: Path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def stop_isolated_dedicated_servers(game_dir: Path):
    norm = str(game_dir.resolve()).rstrip("\\") + "\\"
    cmd = (
        "Get-CimInstance Win32_Process -Filter \"Name='DedicatedServer.exe'\" -ErrorAction SilentlyContinue | "
        f"Where-Object {{ $_.ExecutablePath -and $_.ExecutablePath.StartsWith('{norm}', [StringComparison]::OrdinalIgnoreCase) }} | "
        "ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }"
    )
    subprocess.run(["pwsh", "-NoProfile", "-Command", cmd], check=False, capture_output=True)


class LiveStand:
    def __init__(self, out_dir: Path, game_dir: Path, port: int):
        self.out = out_dir
        self.game = game_dir
        self.port = port
        self.session = out_dir / f"session_{port}.json"
        self.proc = None
        self.token = ""

    def start(self, tag: str, expected_mvid: str):
        self.session.unlink(missing_ok=True)
        env = dict(
            os.environ,
            VOSTOK_DIAG="1",
            VOSTOK_DIAG_MUTE="1",
            VOSTOK_DIAG_READONLY_PREFS="1",
            VOSTOK_DIAG_START_ON_DECK="1",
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
            cwd=str(self.game),
            env=env,
            startupinfo=si,
        )
        for _ in range(240):
            if self.proc.poll() is not None:
                raise RuntimeError(f"{tag}: Barotrauma exited early code={self.proc.returncode}")
            try:
                info = read_json(self.session)
            except (FileNotFoundError, json.JSONDecodeError):
                time.sleep(0.35)
                continue
            if info["pid"] != self.proc.pid:
                raise RuntimeError(f"{tag}: session pid mismatch")
            self.port, self.token = info["port"], info["token"]
            break
        else:
            raise TimeoutError(f"{tag}: diag startup timeout")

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
            raise RuntimeError(f"{tag}: MainMenuScreen timeout")
        save(self.out / f"{tag}_start.json", st)
        if st["pid"] != self.proc.pid or not st["muted"] or st["mvid"] != expected_mvid:
            raise RuntimeError(
                f"{tag}: identity mismatch pid={st['pid']} muted={st['muted']} mvid={st['mvid']} expected={expected_mvid}"
            )
        self.act("lab_steam_notice")
        self.act("dismiss_ui")
        print(f"[{tag}] READY pid={st['pid']} mvid={st['mvid']}", flush=True)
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


def run_hold_probe(stand: LiveStand, duration_s: float = 5.0):
    # Wait briefly for any prior landing particles to settle to 0
    for _ in range(25):
        if int(stand.call("/status").get("snowParticles") or 0) == 0:
            break
        time.sleep(0.08)
    st0 = stand.call("/status")
    sh0 = stand.act("inspect_shovel", equip=False)
    baseline = {
        "stroke": int(sh0.get("stroke") or 0),
        "kg": round(float(sh0.get("kg") or 0.0), 3),
        "particles": int(st0.get("snowParticles") or 0),
        "flights": int(sh0.get("flights") or 0),
        "rev": int(st0.get("fieldRevision") or 0),
    }
    samples = []
    t_dispatch = time.perf_counter()
    stand.act(
        "character_move",
        left=False,
        right=False,
        aim=False,
        shoot=True,
        use=True,
        aimDir=1,
        aimY=0.79,
        seconds=duration_s,
    )
    # Start latency clock when character_move is queued on main thread
    t0 = time.perf_counter()
    cmd_done_ms = int((t0 - t_dispatch) * 1000)
    while (time.perf_counter() - t0) < duration_s + 0.15:
        elapsed_ms = int((time.perf_counter() - t0) * 1000)
        sh = stand.act("inspect_shovel", equip=False)
        st = stand.call("/status")
        samples.append(
            {
                "tMs": elapsed_ms,
                "stroke": int(sh.get("stroke") or 0),
                "kg": round(float(sh.get("kg") or 0.0), 3),
                "load": round(float(sh.get("load") or 0.0), 3),
                "flights": int(sh.get("flights") or 0),
                "particles": int(st.get("snowParticles") or 0),
                "rev": int(st.get("fieldRevision") or 0),
                "commit": int(st.get("snowCommit") or 0),
            }
        )
        if elapsed_ms >= 250:
            time.sleep(0.012)
    return {"baseline": baseline, "cmdDoneMs": cmd_done_ms, "durationSec": duration_s, "samples": samples}


def run_throw_smoothness(stand: LiveStand, out_dir: Path, tag: str, ax: float, ay: float):
    # Ensure shovel carries snow before throwing
    sh = stand.act("inspect_shovel", equip=True)
    if float(sh.get("kg") or 0.0) < 1.2:
        stand.act("character_move", left=False, right=False, aim=False, shoot=True, use=True, aimDir=1, aimY=0.79, seconds=0.55)
        time.sleep(1.35)
        sh = stand.act("inspect_shovel", equip=False)
    base_flights = int(sh.get("flights") or 0)
    base_kg = float(sh.get("kg") or 0.0)

    # Lock world camera slightly ahead of actor so ONLY airborne snow/actor moves
    stand.call("/camera", mode="free", x=ax + 150.0, y=ay + 25.0, zoom=1.45)
    time.sleep(0.25)
    rnd_before = stand.dismiss_clean()

    throw_dir = out_dir / f"{tag}_throw_60fps"
    throw_dir.mkdir(parents=True, exist_ok=True)
    seq_box = []
    poll_log = []

    stand.act("character_move", left=False, right=False, aim=True, shoot=True, use=True, aimDir=1, aimY=0.36, seconds=0.60)
    t0 = time.perf_counter()
    flight_seen_ms = None
    seq_started = False

    def capture_burst():
        res = stand.call(
            "/capture/sequence",
            tag=f"{tag}_f60",
            frames=18,
            stride=1,
            fullStages=False,
            stage1=False,
            outDir=str(throw_dir),
        )
        seq_box.append(res)

    thr = None
    while (time.perf_counter() - t0) < 2.2:
        now_ms = int((time.perf_counter() - t0) * 1000)
        sh_now = stand.act("inspect_shovel", equip=False)
        st = stand.call("/status")
        fl = int(sh_now.get("flights") or 0)
        kg_now = float(sh_now.get("kg") or 0.0)
        poll_log.append(
            {
                "tMs": now_ms,
                "stroke": int(sh_now.get("stroke") or 0),
                "kg": round(kg_now, 3),
                "flights": fl,
                "particles": int(st.get("snowParticles") or 0),
                "rev": int(st.get("fieldRevision") or 0),
                "commit": int(st.get("snowCommit") or 0),
            }
        )
        if not seq_started and (fl > base_flights or (base_kg >= 1.0 and kg_now < base_kg - 0.5)):
            flight_seen_ms = now_ms
            seq_started = True
            thr = threading.Thread(target=capture_burst, daemon=True)
            thr.start()
        if seq_started and thr is not None and not thr.is_alive():
            break
        time.sleep(0.015)

    if thr is None:
        # Fallback capture if flights never appeared so analyzer can record honest failure
        thr = threading.Thread(target=capture_burst, daemon=True)
        thr.start()
    thr.join(timeout=45)
    rnd_after = stand.call("/inspect/round")
    files = seq_box[0].get("files", []) if seq_box else []
    return {
        "actorWorld": {"x": ax, "y": ay},
        "baseFlights": base_flights,
        "baseKg": round(base_kg, 3),
        "flightSeenMs": flight_seen_ms,
        "frames": files,
        "pollLog": poll_log,
        "dialogsBefore": rnd_before.get("dialogs", []),
        "dialogsAfter": rnd_after.get("dialogs", []),
    }


def run_filmstrip_10fps(stand: LiveStand, out_dir: Path, tag: str):
    fs_dir = out_dir / f"{tag}_10fps"
    fs_dir.mkdir(parents=True, exist_ok=True)
    stand.call("/camera", mode="follow_player", x=55.0, y=-15.0, zoom=1.55)
    time.sleep(0.30)
    rnd_before = stand.dismiss_clean()

    seq_box = []

    def do_seq():
        for bi in range(2):
            bdir = fs_dir / f"b{bi}"
            bdir.mkdir(parents=True, exist_ok=True)
            res = stand.call(
                "/capture/sequence",
                tag=f"{tag}_10fps_b{bi}",
                frames=12,
                stride=6,
                fullStages=False,
                stage1=False,
                outDir=str(bdir),
            )
            seq_box.append(res)

    thr = threading.Thread(target=do_seq, daemon=True)
    thr.start()
    time.sleep(0.15)
    # Continuous hold dig followed by throw during the 2.4s 10 FPS filmstrip
    stand.act("character_move", left=False, right=False, aim=False, shoot=True, use=True, aimDir=1, aimY=0.79, seconds=1.65)
    time.sleep(1.70)
    stand.act("character_move", left=False, right=False, aim=True, shoot=True, use=True, aimDir=1, aimY=0.36, seconds=0.55)
    thr.join(timeout=60)
    rnd_after = stand.call("/inspect/round")
    files = []
    for r in seq_box:
        files.extend(r.get("files", []))
    return {
        "frames": files,
        "dialogsBefore": rnd_before.get("dialogs", []),
        "dialogsAfter": rnd_after.get("dialogs", []),
    }


def run_sp(out_dir: Path, game_dir: Path, expected_mvid: str):
    sp_dir = out_dir / "sp"
    sp_dir.mkdir(parents=True, exist_ok=True)
    stand = LiveStand(sp_dir, game_dir, 47966)
    try:
        st_start = stand.start("sp", expected_mvid)
        stand.act("start_sandbox", sub="ВОСТОК-10", seed="vostok-shovel-feel")
        for _ in range(180):
            st = stand.call("/status")
            if st["inRound"] and st["snowReady"] and st["authority"]:
                break
            time.sleep(0.25)
        else:
            raise TimeoutError("SP sandbox startup timeout")

        stand.act("stop_cinematics")
        stand.act("unpause")
        stand.dismiss_clean()
        for args in ("season equinox", "time 12:00 0", "set Clear 0", "wind 1 270 0"):
            stand.act("weather", args=args)
        stand.act("snow_reset", depth=0.40, density=125)
        time.sleep(1.0)

        geo = stand.call("/inspect/snow_geometry")
        fx, fy = float(geo["frame"]["X"]), float(geo["frame"]["Y"])
        slot0 = stand.call("/inspect/stage1_sites")["sites"]["flatDeck"]["slots"][0]
        base_x = fx + (slot0["x"] + 2.5) * 100.0
        base_y = fy + (slot0["groundY"] + slot0["hBack"] + 1.25) * 100.0

        stand.act("airfield_actor", x=base_x, y=base_y + 15.0, workwear=True)
        time.sleep(0.6)
        gear = stand.act("airfield_gear", mode="dig")
        if not gear.get("equipped"):
            raise RuntimeError(f"SP failed to equip shovel: {gear}")
        stand.call("/camera", mode="follow_player", x=55.0, y=-15.0, zoom=1.55)
        stand.act("character_move", left=False, right=False, aimDir=1, aimY=0.79, seconds=0.30)
        time.sleep(0.35)

        rnd_modal = stand.dismiss_clean()
        modal_dir = sp_dir / "modal_check"
        modal_dir.mkdir(parents=True, exist_ok=True)
        stand.call("/capture/frame", tag="sp_modal", outDir=str(modal_dir), fullStages=True)
        st_live = stand.call("/status")

        print("[SP] Phase 1: 5.0s continuous LMB hold probe...", flush=True)
        hold = run_hold_probe(stand, 5.0)
        print(
            f"[SP] Hold done: strokes={sorted(set(s['stroke'] for s in hold['samples']))} "
            f"maxParticles={max((s['particles'] for s in hold['samples']), default=0)}",
            flush=True,
        )

        # Phase 2: Throw & 60 FPS flight smoothness
        print("[SP] Phase 2: throw + 60 FPS flight smoothness...", flush=True)
        tx2 = fx + (slot0["x"] + 8.5) * 100.0
        stand.act("teleport_character", x=tx2, y=base_y)
        time.sleep(0.45)
        obs = stand.act("airfield_observe")
        ax2, ay2 = float(obs["actor"]["X"]), float(obs["actor"]["Y"])
        throw_data = run_throw_smoothness(stand, sp_dir, "sp", ax2, ay2)
        print(f"[SP] Throw done: flightSeenMs={throw_data['flightSeenMs']} frames={len(throw_data['frames'])}", flush=True)

        # Phase 3: 10 FPS 1:1 filmstrip
        print("[SP] Phase 3: 10 FPS 1:1 filmstrip capture...", flush=True)
        tx3 = fx + (slot0["x"] + 13.0) * 100.0
        stand.act("teleport_character", x=tx3, y=base_y)
        time.sleep(0.45)
        stand.act("character_move", left=False, right=False, aimDir=1, aimY=0.79, seconds=0.25)
        time.sleep(0.30)
        filmstrip = run_filmstrip_10fps(stand, sp_dir, "sp")
        print(f"[SP] Filmstrip done: frames={len(filmstrip['frames'])}", flush=True)

        return {
            "startStatus": st_start,
            "liveStatus": st_live,
            "modalDialogs": rnd_modal.get("dialogs", []),
            "modalDir": str(modal_dir),
            "hold": hold,
            "throw": throw_data,
            "filmstrip": filmstrip,
        }
    finally:
        stand.close()


def run_mp(out_dir: Path, game_dir: Path, expected_mvid: str):
    mp_dir = out_dir / "mp"
    mp_dir.mkdir(parents=True, exist_ok=True)
    stand = LiveStand(mp_dir, game_dir, 47967)
    srv_port, srv_query, owner_key = 27055, 27056, 133755
    try:
        st_start = stand.start("mp", expected_mvid)
        print("[MP] Hosting isolated DedicatedServer...", flush=True)
        stand.act(
            "host_local_mp",
            port=srv_port,
            queryPort=srv_query,
            ownerKey=owner_key,
            name="client1",
            serverName="VostokShovelFeelMP",
            deferConnect=True,
        )
        srv_log = mp_dir / "server-stdout.log"
        deadline = time.monotonic() + 90.0
        while time.monotonic() < deadline:
            try:
                if "Server started" in srv_log.read_text(encoding="utf-8", errors="ignore"):
                    break
            except FileNotFoundError:
                pass
            time.sleep(0.3)
        else:
            raise TimeoutError("MP DedicatedServer did not reach 'Server started'")

        print("[MP] Connecting client1...", flush=True)
        stand.act("connect_local_mp", port=srv_port, ownerKey=owner_key, name="client1")
        scr = ""
        for _ in range(90):
            time.sleep(0.45)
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

        st_live = None
        for _ in range(150):
            time.sleep(0.55)
            try:
                st = stand.call("/status")
            except Exception:
                continue
            if (
                st["inRound"]
                and st["snowReady"]
                and st["fieldSynced"]
                and st["snowHybrid"]
                and not st["authority"]
                and st["snowNodes"] > 0
                and st["screen"] == "GameScreen"
                and float(st["weatherDrawMs"]) > 0.0001
            ):
                st_live = st
                print(
                    f"[MP] LIVE sub={st['submarine']} auth={st['authority']} hybrid={st['snowHybrid']} "
                    f"nodes={st['snowNodes']} commit={st['snowCommit']}",
                    flush=True,
                )
                break
        else:
            raise TimeoutError("MP Hybrid snow sync timeout")

        time.sleep(1.2)
        for _ in range(10):
            st = stand.call("/status")
            if st.get("activeCinematics", 0) > 0:
                stand.act("stop_cinematics")
                stand.act("intro_skip")
                time.sleep(0.4)
            else:
                break
        for cmd in ("enablecheats", "godmode", "weather season equinox", "weather set Clear 0", "weather time 12:00 0", "weather wind 1 270 0"):
            stand.act("console", args=cmd, server=True)
            time.sleep(0.15)
        stand.act("stop_cinematics")
        stand.act("intro_skip")
        stand.act("unpause")
        stand.dismiss_clean()
        time.sleep(0.8)

        # Disembark intro vehicle if seated
        for _ in range(5):
            wchk = stand.call("/inspect/world")["world"]
            me = next((c for c in wchk["characters"] if c.get("controlled")), None)
            if me and me.get("seated"):
                stand.act("board_vehicle", exit=True)
                time.sleep(0.75)
            else:
                break

        geo = stand.call("/inspect/snow_geometry")
        fx, fy = float(geo["frame"]["X"]), float(geo["frame"]["Y"])
        slot0 = stand.call("/inspect/stage1_sites")["sites"]["flatDeck"]["slots"][0]
        base_x = fx + (slot0["x"] + 2.5) * 100.0
        base_y = fy + (slot0["groundY"] + slot0["hBack"] + 1.25) * 100.0

        for _ in range(3):
            stand.act("teleport_mp", x=base_x, y=base_y)
            time.sleep(0.8)
            ctrl = (stand.call("/status").get("controlled") or {})
            if ctrl and abs(float(ctrl["worldX"]) - base_x) < 400 and abs(float(ctrl["worldY"]) - base_y) < 400:
                break

        stand.act("console", args="spawnitem vostok_snow_shovel inventory", server=True)
        sh_eq = None
        for _ in range(18):
            time.sleep(0.25)
            sh_eq = stand.act("inspect_shovel", equip=True)
            if sh_eq.get("equipped"):
                break
        if not sh_eq or not sh_eq.get("equipped"):
            raise RuntimeError(f"MP failed to equip shovel: {sh_eq}")

        stand.call("/camera", mode="follow_player", x=55.0, y=-15.0, zoom=1.55)
        stand.act("character_move", left=False, right=False, aimDir=1, aimY=0.79, seconds=0.35)
        time.sleep(0.45)

        rnd_modal = stand.dismiss_clean()
        modal_dir = mp_dir / "modal_check"
        modal_dir.mkdir(parents=True, exist_ok=True)
        stand.call("/capture/frame", tag="mp_modal", outDir=str(modal_dir), fullStages=True)
        st_live = stand.call("/status")

        print("[MP] Phase 1: 5.0s continuous LMB hold probe...", flush=True)
        hold = run_hold_probe(stand, 5.0)
        print(
            f"[MP] Hold done: strokes={sorted(set(s['stroke'] for s in hold['samples']))} "
            f"maxParticles={max((s['particles'] for s in hold['samples']), default=0)}",
            flush=True,
        )

        # Phase 2: Throw & 60 FPS flight smoothness
        print("[MP] Phase 2: throw + 60 FPS flight smoothness...", flush=True)
        tx2 = fx + (slot0["x"] + 8.5) * 100.0
        stand.act("teleport_mp", x=tx2, y=base_y)
        time.sleep(0.8)
        ctrl2 = stand.call("/status").get("controlled") or {"worldX": tx2, "worldY": base_y}
        throw_data = run_throw_smoothness(stand, mp_dir, "mp", float(ctrl2["worldX"]), float(ctrl2["worldY"]))
        print(f"[MP] Throw done: flightSeenMs={throw_data['flightSeenMs']} frames={len(throw_data['frames'])}", flush=True)

        # Phase 3: 10 FPS 1:1 filmstrip
        print("[MP] Phase 3: 10 FPS 1:1 filmstrip capture...", flush=True)
        tx3 = fx + (slot0["x"] + 13.0) * 100.0
        stand.act("teleport_mp", x=tx3, y=base_y)
        time.sleep(0.8)
        stand.act("character_move", left=False, right=False, aimDir=1, aimY=0.79, seconds=0.30)
        time.sleep(0.35)
        filmstrip = run_filmstrip_10fps(stand, mp_dir, "mp")
        print(f"[MP] Filmstrip done: frames={len(filmstrip['frames'])}", flush=True)

        return {
            "startStatus": st_start,
            "liveStatus": st_live,
            "modalDialogs": rnd_modal.get("dialogs", []),
            "modalDir": str(modal_dir),
            "hold": hold,
            "throw": throw_data,
            "filmstrip": filmstrip,
        }
    finally:
        stand.close()
        stop_isolated_dedicated_servers(game_dir)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("out_dir")
    ap.add_argument("--game", default=r"D:\_AgentArtifacts\runs\baro_isolated")
    args = ap.parse_args()

    out_dir = Path(args.out_dir).resolve()
    game_dir = Path(args.game).resolve()
    hashes = read_json(out_dir / "hashes.json")
    expected_mvid = hashes["mvid"]

    sp_res = run_sp(out_dir, game_dir, expected_mvid)
    mp_res = run_mp(out_dir, game_dir, expected_mvid)

    save(out_dir / "shovel_feel_data.json", {"sp": sp_res, "mp": mp_res})
    print("[SHOVEL-FEEL] Capture complete.", flush=True)


if __name__ == "__main__":
    main()
