"""Unified analyzer + 1:1 unscaled filmstrip & diff heatmap generator for SnowPersistence gate.
Exit codes: 0 = GREEN (0 failed, 0 invalid), 1 = honest RED (failed > 0, 0 invalid), 2 = invalid fixture.
"""
import argparse
import hashlib
import json
from pathlib import Path
import sys
import numpy as np
from PIL import Image, ImageDraw

from footprint_identity import CHECKPOINTS, evaluate
from snow_persistence_sim_receipt import validate_sim_receipt


def read_json(path):
    return json.loads(Path(path).read_text(encoding="utf-8-sig"))


def require(cond, msg):
    if not cond:
        raise ValueError(msg)


def build_heatmap_rgb(img_a, img_b, gain=6.0):
    """Exact 1:1 pixel diff heatmap (no downscale). Input arrays: float32/uint8 HxWx3."""
    diff = np.max(np.abs(img_b.astype(np.float32) - img_a.astype(np.float32)), axis=2)
    v = np.clip(diff * gain / 255.0, 0.0, 1.0)
    # Perceptually clear dark->blue->cyan->yellow->red->white ramp
    r = np.clip(np.where(v < 0.35, 0.0, np.where(v < 0.65, (v - 0.35) / 0.30, 1.0)), 0.0, 1.0)
    g = np.clip(
        np.where(
            v < 0.20,
            v / 0.20 * 0.25,
            np.where(v < 0.55, 0.25 + (v - 0.20) / 0.35 * 0.75, np.where(v < 0.85, 1.0 - (v - 0.55) / 0.30 * 0.85, 0.15 + (v - 0.85) / 0.15 * 0.85)),
        ),
        0.0,
        1.0,
    )
    b = np.clip(
        np.where(v < 0.25, 0.10 + v / 0.25 * 0.80, np.where(v < 0.50, 0.90 - (v - 0.25) / 0.25 * 0.90, np.where(v > 0.85, (v - 0.85) / 0.15, 0.0))),
        0.0,
        1.0,
    )
    # Exact zero stays pure black so quiet areas read instantaneously
    zero = diff == 0
    rgb = np.stack([r, g, b], axis=2)
    rgb[zero] = 0.0
    return (rgb * 255.0).astype(np.uint8), diff


def save_labeled_strip(out_path, items):
    """Stack (label, HxWx3 uint8 array) vertically at exact 1:1 pixel scale (zero resizing)."""
    bar_h = 26
    width = max(arr.shape[1] for _, arr in items)
    total_h = sum(arr.shape[0] + bar_h for _, arr in items)
    canvas = Image.new("RGB", (width, total_h), (14, 16, 20))
    draw = ImageDraw.Draw(canvas)
    y = 0
    for label, arr in items:
        draw.rectangle([0, y, width, y + bar_h - 1], fill=(20, 24, 32))
        draw.line([(0, y), (width, y)], fill=(70, 90, 120), width=1)
        draw.text((10, y + 6), label, fill=(235, 242, 255))
        y += bar_h
        im = Image.fromarray(arr, mode="RGB")
        canvas.paste(im, (0, y))
        y += arr.shape[0]
    canvas.save(out_path)


def index_samples(world_json, chain_id=None):
    out = {}
    for s in world_json["snowSamples"]:
        if chain_id is not None and s["chain"] != chain_id:
            continue
        out[int(s["id"])] = s
    return out


def profile_diff(a_map, b_map):
    common = sorted(set(a_map.keys()) & set(b_map.keys()))
    require(len(common) >= 40, f"too few common snow nodes: {len(common)}")
    max_db = 0.0
    max_dt = 0.0
    max_df = 0.0
    for i in common:
        a, b = a_map[i], b_map[i]
        max_db = max(max_db, abs(b["hBack"] - a["hBack"]))
        max_dt = max(max_dt, abs(b["hTread"] - a["hTread"]))
        max_df = max(max_df, abs(b["hFront"] - a["hFront"]))
    return max_db, max_dt, max_df, len(common)


def zone_drop(before_map, after_map, x0, x1):
    drops_b = []
    drops_t = []
    for i, a in before_map.items():
        if i not in after_map:
            continue
        x = a["x"]
        if x0 <= x <= x1:
            b = after_map[i]
            drops_b.append(a["hBack"] - b["hBack"])
            drops_t.append(a["hTread"] - b["hTread"])
    return (max(drops_b) if drops_b else 0.0), (max(drops_t) if drops_t else 0.0), len(drops_b)


def load_frame(path):
    with Image.open(path) as im:
        return np.asarray(im.convert("RGB"), dtype=np.uint8)


def snow_roi_slice(scene, frame_shape):
    """Return (film_y0, film_y1, snow_y0, snow_y1) at exact 1:1 pixels.
    film_band shows full snow+context; snow_band tightly covers the snowpack [2..72px above groundY], excluding sky clouds.
    """
    h, w = frame_shape[:2]
    ground_screen_y = round(h * 0.5 - (scene["wy"] - scene["camY"]))
    film_y0 = max(0, ground_screen_y - 180)
    film_y1 = min(h, ground_screen_y + 45)
    snow_y0 = max(0, ground_screen_y - 72)
    snow_y1 = min(h, ground_screen_y - 2)
    require(film_y1 - film_y0 >= 120 and snow_y1 - snow_y0 >= 40, f"invalid snow ROI band groundY={ground_screen_y} h={h}")
    return film_y0, film_y1, snow_y0, snow_y1


def analyze_sp(out_dir, hashes, check):
    sp_dir = out_dir / "sp"
    scene = read_json(sp_dir / "scene.json")
    start = read_json(sp_dir / "sp_start.json")
    mvid = hashes["mvid"]
    require(start["mvid"] == mvid, "SP start MVID mismatch")

    keys = ("before", "t1s", "t10s", "t30s", "t90s", "after_cam_return", "after_quality_toggle")
    worlds = {}
    statuses = {}
    frames = {}
    for k in keys:
        worlds[k] = read_json(sp_dir / f"{k}_world.json")
        statuses[k] = read_json(sp_dir / f"{k}_status.json")
        require(statuses[k]["mvid"] == mvid and statuses[k]["pid"] == start["pid"], f"SP {k} runtime mismatch")
        require(statuses[k]["inRound"] and statuses[k]["snowReady"] and statuses[k]["authority"], f"SP {k} invalid state")
        frames[k] = load_frame(sp_dir / f"{k}.png")
        require(frames[k].shape == frames["before"].shape, f"SP {k} resolution changed")
        if k in ("t1s", "t10s", "t30s", "t90s"):
            w = worlds[k]["weather"]
            require(w["Snowfall"] == 0 and w["windX"] == 0 and w["windY"] == 0, f"SP {k} weather not calm: {w}")

    chain_id = scene["deck"]["chainId"]
    maps = {k: index_samples(worlds[k], chain_id) for k in keys}
    y0, y1, sy0, sy1 = snow_roi_slice(scene, frames["before"].shape)

    # Verify positive deformation controls in all 3 zones (foot, shovel, tyre)
    zones = scene["zones"]
    foot_db, foot_dt, foot_n = zone_drop(maps["before"], maps["t1s"], zones["foot"][0], zones["foot"][1])
    shov_db, shov_dt, shov_n = zone_drop(maps["before"], maps["t1s"], zones["shovel"][0], zones["shovel"][1])
    tyre_db, tyre_dt, tyre_n = zone_drop(maps["before"], maps["t1s"], zones["tyre"][0], zones["tyre"][1])
    require(foot_n >= 10 and shov_n >= 10 and tyre_n >= 10, f"missing zone samples {foot_n}/{shov_n}/{tyre_n}")
    check(
        "T1.Live.DeformationsPresent",
        "T1",
        foot_dt >= 0.04 and max(shov_db, shov_dt) >= 0.04 and tyre_dt >= 0.06,
        f"footDropT={foot_dt*100:.2f}cm shovelDropB={shov_db*100:.2f}cm tyreDropT={tyre_dt*100:.2f}cm",
    )

    # Check immediate post-shovel slump (post_shovel_t0 -> t1s) in shovel zone
    cut0_world = read_json(sp_dir / "post_shovel_t0_world.json")
    cut0_map = index_samples(cut0_world, chain_id)
    common_cut = [i for i in cut0_map if i in maps["t1s"] and zones["shovel"][0] <= cut0_map[i]["x"] <= zones["shovel"][1]]
    if common_cut:
        min_cut0 = min(cut0_map[i]["hBack"] for i in common_cut)
        min_t1s = min(maps["t1s"][i]["hBack"] for i in common_cut)
        pit_slump = min_t1s - min_cut0
        check(
            "T1.Live.ShovelNoPostCutBackfill",
            "T1",
            pit_slump <= 0.005,
            f"shovel pit minB t0={min_cut0*100:.2f}cm -> t1s={min_t1s*100:.2f}cm (backfill={pit_slump*100:.2f}cm)",
        )

    # T1 Time-hold profile invariance: t1s -> t10s -> t30s -> t90s
    hold_dt = worlds["t90s"]["weather"]["clockSec"] - worlds["t1s"]["weather"]["clockSec"]
    require(hold_dt >= max(5.0, scene["holdSeconds"] - 5.0), f"insufficient SP hold elapsed={hold_dt:.1f}s")
    db_1_90, dt_1_90, df_1_90, n_90 = profile_diff(maps["t1s"], maps["t90s"])
    check(
        "T1.Live.ProfileZeroRollback90s",
        "T1",
        db_1_90 <= 0.002 and dt_1_90 <= 0.002 and df_1_90 <= 0.002,
        f"hold={hold_dt:.1f}s n={n_90} max|dB|={db_1_90*1000:.2f}mm max|dT|={dt_1_90*1000:.2f}mm max|dF|={df_1_90*1000:.2f}mm",
    )

    # T1 1:1 Pixel diff strictly inside snowpack band [sy0:sy1]: |Frame(t90s) - Frame(t1s)|
    hm_full_90, diff_full_90 = build_heatmap_rgb(frames["t1s"], frames["t90s"], gain=8.0)
    Image.fromarray(hm_full_90, mode="RGB").save(out_dir / "diff_heatmap_t90s_vs_t1s.png")

    roi_diff_90 = diff_full_90[sy0:sy1, :]
    p99_90 = float(np.quantile(roi_diff_90, 0.99))
    max_90 = float(np.max(roi_diff_90))
    pct_gt8_90 = float(np.mean(roi_diff_90 > 8.0) * 100.0)
    check(
        "T1.Live.PixelZeroDrift90s",
        "T1",
        p99_90 <= 4.0 and pct_gt8_90 <= 0.2,
        f"|t90s-t1s| snowBand[{sy0}:{sy1}] p99={p99_90:.2f} max={max_90:.1f} px>8={pct_gt8_90:.3f}%",
    )

    # Positive visual control: |t1s - before| must actually differ in snow band
    hm_ctrl, diff_ctrl_full = build_heatmap_rgb(frames["before"][y0:y1, :], frames["t1s"][y0:y1, :], gain=4.0)
    _, diff_ctrl_snow = build_heatmap_rgb(frames["before"][sy0:sy1, :], frames["t1s"][sy0:sy1, :], gain=4.0)
    ctrl_px = int(np.count_nonzero(diff_ctrl_snow > 12.0))
    require(ctrl_px >= 500, f"positive visual control failed: only {ctrl_px} changed pixels in snowBand between before and t1s")

    # T2 Camera pan + zoom return
    db_cam, dt_cam, df_cam, _ = profile_diff(maps["t90s"], maps["after_cam_return"])
    hm_cam, _ = build_heatmap_rgb(frames["t90s"][y0:y1, :], frames["after_cam_return"][y0:y1, :], gain=8.0)
    _, diff_cam = build_heatmap_rgb(frames["t90s"][sy0:sy1, :], frames["after_cam_return"][sy0:sy1, :], gain=8.0)
    p99_cam = float(np.quantile(diff_cam, 0.99))
    check(
        "T2.Live.CameraPanZoomInvariant",
        "T2",
        db_cam <= 0.001 and dt_cam <= 0.001 and p99_cam <= 4.0,
        f"after_cam_return max|dB|={db_cam*1000:.2f}mm max|dT|={dt_cam*1000:.2f}mm snowPx_p99={p99_cam:.2f}",
    )

    # T2 Quality toggle High -> Low -> High
    db_q, dt_q, df_q, _ = profile_diff(maps["t90s"], maps["after_quality_toggle"])
    hm_q, _ = build_heatmap_rgb(frames["t90s"][y0:y1, :], frames["after_quality_toggle"][y0:y1, :], gain=8.0)
    _, diff_q = build_heatmap_rgb(frames["t90s"][sy0:sy1, :], frames["after_quality_toggle"][sy0:sy1, :], gain=8.0)
    p99_q = float(np.quantile(diff_q, 0.99))
    check(
        "T2.Live.QualityToggleInvariant",
        "T2",
        db_q <= 0.001 and dt_q <= 0.001 and p99_q <= 4.0,
        f"after_quality_toggle max|dB|={db_q*1000:.2f}mm max|dT|={dt_q*1000:.2f}mm snowPx_p99={p99_q:.2f}",
    )

    # T5 Live Contacts allocation check if SNOW_RD bytes are reported
    fc = statuses["t90s"].get("frameCosts") or {}
    contacts_fc = fc.get("Contacts") or {}
    if "AllocatedBytes" in contacts_fc:
        alloc_b = int(contacts_fc["AllocatedBytes"])
        check("T5.Live.ContactsZeroAlloc", "T5", alloc_b == 0, f"FrameCosts.Contacts AllocatedBytes={alloc_b} B")

    # Save unscaled 1:1 filmstrip & stacked ROI diff heatmaps
    film_keys = ("before", "t1s", "t30s", "t90s", "after_cam_return", "after_quality_toggle")
    film_items = [
        (f"{k} | clock={worlds[k]['weather']['clockSec']:.1f}s | 1:1 native ({frames[k].shape[1]}x{y1-y0})", frames[k][y0:y1, :])
        for k in film_keys
    ]
    save_labeled_strip(out_dir / "filmstrip_1to1.png", film_items)

    hm_roi_90 = hm_full_90[y0:y1, :]
    save_labeled_strip(
        out_dir / "diff_heatmap_roi_1to1.png",
        [
            (f"POSITIVE CONTROL |t1s - before| (gain 4x, >12px={ctrl_px})", hm_ctrl),
            (f"T1 DRIFT |t90s - t1s| (gain 8x, p99={p99_90:.2f}, max={max_90:.1f})", hm_roi_90),
            (f"T2 CAMERA STRESS |after_cam_return - t90s| (gain 8x, p99={p99_cam:.2f})", hm_cam),
            (f"T2 QUALITY STRESS |after_quality_toggle - t90s| (gain 8x, p99={p99_q:.2f})", hm_q),
        ],
    )


def analyze_mp(out_dir, hashes, check):
    mp_dir = out_dir / "mp"
    scene = read_json(mp_dir / "scene.json")
    start = read_json(mp_dir / "mp_start.json")
    series = read_json(mp_dir / "mp_series.json")
    mvid = hashes["mvid"]
    require(start["mvid"] == mvid, "MP start MVID mismatch")
    require(series["stimulus"] == "diagnostic-character-input", "not a boot-only instrumented fixture")
    observer = read_json(mp_dir / "observer_start.json")
    require(observer["mvid"] == mvid and observer["pid"] != start["pid"]
            and not observer["inRound"], "late observer not an independent client")
    timing = series["timing"]
    for sec in (2, 5, 10):
        require(abs(timing[f"t{sec}"] - sec) <= .5, f"missed {sec}s probe")
    require(timing["observer"] > timing["t10"], "observer sampled before the late-join window")

    frames, worlds = {}, {}
    for key in ("before", "after", *CHECKPOINTS):
        k = f"mp_{key}"
        who = observer if key == "observer" else start
        st = read_json(mp_dir / f"{k}_status.json")
        require(st["mvid"] == mvid and st["pid"] == who["pid"] and st["inRound"] and st["snowReady"],
                f"MP {key}: bad process or build")
        require(not st["authority"] and st["snowHybrid"] and st["fieldSynced"] and not st["diagPaused"],
                f"MP {key}: not an active Hybrid client")
        worlds[key] = read_json(mp_dir / f"{k}_world.json")
        w = worlds[key]["weather"]
        require(w["Snowfall"] < 1e-4 and abs(w["windX"]) < 1e-4 and abs(w["windY"]) < 1e-4,
                f"MP {key}: deposition/wind invalidates the calm-weather control")
        frames[key] = load_frame(mp_dir / f"{k}.png")
        if key != "observer":
            require(frames[key].shape == frames["before"].shape, f"MP {key}: viewport changed")

    tick10 = worlds["t10"]["snowVerifiedTick"]
    require(0 < worlds["before"]["snowVerifiedTick"] < tick10 <= worlds["observer"]["snowVerifiedTick"],
            "MP authoritative replay did not progress to t10 on both clients")
    check(
        "T3.LiveMP.ZeroReconciliationFixDrift", "T3",
        series["fixEnd"] == 0 and series["fixDelta"] == 0 and series["pumpExceptions"] == 0
        and series["fieldSynced"],
        f"fixStart={series['fixStart']} fixEnd={series['fixEnd']} synced={series['fieldSynced']} "
        f"pumpEx={series['pumpExceptions']} progress={series['progress']}",
    )

    findings = evaluate(worlds["before"], worlds["after"], {key: worlds[key] for key in CHECKPOINTS},
                        {tuple(contact) for contact in series["contacts"]}, scene["deck"]["chainId"])
    check("T3.LiveMP.SameBootNodeNoRollback", "T3", not findings,
          "; ".join(findings) if findings else "same measured boot nodes at 2s, 5s, 10s and late observer")

    # Visual accompaniment only: independent timestamps are recorded for the
    # actual world probes. A pretty filmstrip is not evidence of persistence.
    y0, y1, sy0, sy1 = snow_roi_slice(scene, frames["before"].shape)
    hm_mp, diff_mp = build_heatmap_rgb(frames["after"], frames["t10"], gain=8.0)
    Image.fromarray(hm_mp, mode="RGB").save(out_dir / "mp_diff_heatmap_t10s_vs_after.png")
    save_labeled_strip(
        out_dir / "mp_filmstrip_1to1.png",
        [("MP before", frames["before"][y0:y1, :]),
         ("MP first measurable loaded boot depression", frames["after"][y0:y1, :]),
         *[(f"MP t+{timing[key]:.2f}s", frames[key][y0:y1, :]) for key in CHECKPOINTS if key != "observer"],
         (f"MP DIFF |t10s - after| (gain 8x, p99={float(np.quantile(diff_mp[sy0:sy1,:], 0.99)):.2f})",
          hm_mp[y0:y1, :])],
    )


def require_external_receipt(out_dir, hashes):
    require(hashes["Barotrauma.version"] == hashes["GamePath.Barotrauma.version"] == "1.15.40.0",
            "wrong fixture game version")
    require(hashes["buildProvenance"] == "EXTERNAL_BYTES_MATCH_RECEIPT_SOURCE_NOT_VERIFIED" and
            hashes["candidateLiveProvenanceVerified"] is False,
            "external provenance state missing or unsupported")
    path = out_dir / "external-build-receipt.json"
    payload = path.read_bytes()
    require(hashlib.sha256(payload).hexdigest().upper() == hashes["externalBuildReceiptSha256"].upper(),
            "external build receipt changed")
    receipt = json.loads(payload.decode("utf-8-sig"))
    require(receipt["schema"] == "vostok.external-diagnostic-build/1" and receipt["sourceClean"] is True
            and receipt["vostokDiag"] is True and receipt["gameVersion"] == "1.15.40.0"
            and receipt["sourceHead"] == hashes["checkoutHead"]
            and receipt["clientSha256"].upper() == hashes["VostokModClient.dll"].upper()
            and receipt["serverSha256"].upper() == hashes["VostokModServer.dll"].upper(),
            "external receipt does not match the pinned diagnostic fixture")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("out_dir")
    ap.add_argument("--skip-live", action="store_true")
    args = ap.parse_args()

    out_dir = Path(args.out_dir).resolve()
    hashes = read_json(out_dir / "hashes.json")

    checks = []
    errors = []

    def check(cid, group, ok, detail):
        checks.append(dict(id=cid, group=group, passed=bool(ok), detail=detail))
        print(f"[{'PASS' if ok else 'FAIL'}] {cid} :: {detail}")

    # 1. Compiled simulation checks
    try:
        sim = read_json(out_dir / "sim_results.json")
        process = read_json(out_dir / "sim_process.json")
        for c in validate_sim_receipt(sim, process["processExit"], hashes):
            check(c["Id"], c["Group"], c["Passed"], c["Detail"])
    except Exception as exc:
        errors.append(f"SIM {type(exc).__name__}: {exc}")
        print("BLOCKER", errors[-1])

    # 2. Baseline VostokSnowVerify & MGFX checks
    try:
        ver = read_json(out_dir / "verifier_summary.json")
        check("T5.Baseline.MgfxV8Inventory", "T5",
              ver["mgfxExpected"] > 0 and ver["mgfxCount"] == ver["mgfxExpected"] and ver["mgfxOk"],
              f"mgfx={ver['mgfxCount']}/{ver['mgfxExpected']} (headers only)")
        check(
            "T5.Baseline.VostokSnowVerifyFull",
            "T5",
            ver["fullExit"] == 0 and ver["fullPassed"] >= 93 and ver["fullFailed"] == 0,
            f"exit={ver['fullExit']} passed={ver['fullPassed']} failed={ver['fullFailed']}",
        )
        check(
            "T5.Baseline.VostokSnowVerifyNet16",
            "T5",
            ver["net16Exit"] == 0,
            f"--net16 exit={ver['net16Exit']}",
        )
        check(
            "T5.Baseline.VostokSnowVerifySections",
            "T5",
            ver["sectionsExit"] == 0,
            f"--sections-physics exit={ver['sectionsExit']}",
        )
    except Exception as exc:
        errors.append(f"VERIFIER {type(exc).__name__}: {exc}")
        print("BLOCKER", errors[-1])

    # 3. Live SP + MP analysis
    if not args.skip_live:
        try:
            require_external_receipt(out_dir, hashes)
        except (ValueError, KeyError, TypeError, OSError) as exc:
            errors.append(f"LIVE_PROVENANCE {type(exc).__name__}: {exc}")
            print("BLOCKER", errors[-1])
        else:
            print("PROVENANCE NOT VERIFIED: external artifact fixture observations are not candidate acceptance.")
    if not args.skip_live and not any(err.startswith("LIVE_PROVENANCE ") for err in errors):
        for name, fn in (("LIVE_SP", analyze_sp), ("LIVE_MP", analyze_mp)):
            try:
                fn(out_dir, hashes, check)
            except Exception as exc:
                errors.append(f"{name} {type(exc).__name__}: {exc}")
                print("BLOCKER", errors[-1])

    by_group = {}
    for g in ("T1", "T2", "T3", "T4", "T5"):
        gc = [c for c in checks if c["group"] == g]
        by_group[g] = dict(passed=sum(1 for c in gc if c["passed"]), failed=sum(1 for c in gc if not c["passed"]), total=len(gc))

    failed = sum(1 for c in checks if not c["passed"])
    summary = dict(
        liveEvidence="NOT_RUN" if args.skip_live else "INSTRUMENTED_GAME_FIXTURE_ONLY",
        candidateLiveVerified=False,
        buildProvenance=hashes.get("buildProvenance", "NOT_VERIFIED"),
        passed=len(checks) - failed,
        failed=failed,
        invalidFixtures=len(errors),
        groups=by_group,
        checks=checks,
        errors=errors,
    )
    (out_dir / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    for g in ("T1", "T2", "T3", "T4", "T5"):
        st = by_group[g]
        verdict = "PASS" if st["failed"] == 0 and st["total"] > 0 else ("SKIP" if st["total"] == 0 else "FAIL")
        print(f"GROUP {g}: {verdict} ({st['passed']}/{st['total']} passed, {st['failed']} failed)")
    print(f"RESULT {failed} failed, {len(errors)} invalid fixtures")
    return 2 if errors else (1 if failed else 0)


if __name__ == "__main__":
    sys.exit(main())
