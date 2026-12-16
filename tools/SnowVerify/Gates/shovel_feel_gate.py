"""Analyzer & 1:1 10 FPS filmstrip generator for ShovelFeel gate (SP + Hybrid MP).
Exit codes: 0 GREEN, 1 honest RED (0 invalid fixtures), 2 invalid fixtures / blocker.
"""
import json
import math
from pathlib import Path
import sys
import numpy as np
from PIL import Image, ImageDraw


def read_json(p: Path):
    return json.loads(p.read_text(encoding="utf-8-sig"))


def require(cond: bool, msg: str):
    if not cond:
        raise ValueError(msg)


def load_rgb(path: Path) -> np.ndarray:
    with Image.open(path) as im:
        return np.asarray(im.convert("RGB"), dtype=np.float64)


def center_crop_1to1(arr_u8: np.ndarray, cx: int, cy: int, cw: int, ch: int) -> Image.Image:
    h, w = arr_u8.shape[:2]
    x0 = max(0, min(w - cw, int(round(cx - cw / 2))))
    y0 = max(0, min(h - ch, int(round(cy - ch / 2))))
    return Image.fromarray(arr_u8[y0:y0 + ch, x0:x0 + cw])


def label_tile(im: Image.Image, text: str) -> Image.Image:
    out = im.copy()
    dr = ImageDraw.Draw(out)
    dr.rectangle((0, 0, min(out.width, 8 + len(text) * 7 + 8), 18), fill=(10, 14, 22))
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


def check_center_modal_frac(modal_dir: Path) -> float:
    f10 = load_rgb(modal_dir / "10_backbuffer_final.png")
    c09 = load_rgb(modal_dir / "09_postprocess_composed.png")
    require(np.all(np.isfinite(f10)) and np.all(np.isfinite(c09)), f"non-finite pixels in {modal_dir}")
    diff_center = np.max(np.abs(f10[410:670, 700:1220] - c09[410:670, 700:1220]), axis=2)
    return float(np.mean(diff_center > 18.0))


def analyze_hold(hold: dict):
    base = hold["baseline"]
    samples = hold["samples"]
    require(len(samples) >= 40, f"too few hold poll samples: {len(samples)}")
    dur = float(hold.get("durationSec", 5.0))
    s0 = int(base["stroke"])
    p0 = int(base["particles"])

    distinct_strokes = []
    click_to_stroke_ms = None
    click_to_particles_ms = None
    active_slices = 0
    last_slice_ms = -1000
    prev_p = p0
    peak_particles = 0

    for row in samples:
        t = int(row["tMs"])
        st = int(row["stroke"])
        p = int(row["particles"])
        if p > peak_particles:
            peak_particles = p
        if st != s0 and st not in distinct_strokes:
            distinct_strokes.append(st)
            if click_to_stroke_ms is None:
                click_to_stroke_ms = t
        if p > p0 and click_to_particles_ms is None:
            click_to_particles_ms = t
        # Count distinct active contact-particle emission slices (at most 20 Hz ceiling, 50 ms step)
        if p > p0 and (p > prev_p or p >= 4) and (t - last_slice_ms >= 50):
            active_slices += 1
            last_slice_ms = t
        prev_p = p

    particle_hz = active_slices / max(dur, 1.0)
    return {
        "cycles": len(distinct_strokes),
        "clickToStrokeMs": 9999 if click_to_stroke_ms is None else click_to_stroke_ms,
        "clickToParticlesMs": 9999 if click_to_particles_ms is None else click_to_particles_ms,
        "particleHz": particle_hz,
        "peakParticles": peak_particles,
        "pollCount": len(samples),
    }


def analyze_throw_smoothness(throw_data: dict):
    frames = [Path(p) for p in throw_data.get("frames", [])]
    require(len(frames) >= 12, f"too few 60fps throw frames: {len(frames)}")
    for fp in frames:
        require(fp.is_file(), f"missing 60fps throw frame {fp}")

    poll_log = throw_data.get("pollLog", [])
    max_flights = max((int(r.get("flights") or 0) for r in poll_log), default=0)
    # Fixed camera was centered at (actorX + 150, actorY + 25), zoom=1.45 -> actor is near x=740, y=575
    # Inspect airborne throw arc ROI strictly ahead & above actor: x=[880..1580], y=[160..660]
    # Threshold max RGB delta > 45 and >= 60 px to separate bright flying snow clods from ambient sky noise
    imgs = [load_rgb(fp)[160:660, 880:1580] for fp in frames]
    step_moved = []
    for i in range(1, len(imgs)):
        diff = np.max(np.abs(imgs[i] - imgs[i - 1]), axis=2)
        step_moved.append(int(np.count_nonzero(diff > 45.0)))

    # Evaluate across the full 60 FPS flight window starting at the first observed clod motion
    first_active = next((i for i, m in enumerate(step_moved) if m >= 60), None)
    if first_active is None:
        return {
            "maxFlights": max_flights,
            "activeSteps": 0,
            "movingRatio": 0.0,
            "longestFreezeTicks": len(step_moved),
            "longestFreezeMs": len(step_moved) * 16.67,
            "medianMovedPx": 0.0,
        }
    span = step_moved[first_active:]
    cur_freeze = 0
    longest_freeze = 0
    moving = 0
    for m in span:
        if m >= 60:
            moving += 1
            cur_freeze = 0
        else:
            cur_freeze += 1
            if cur_freeze > longest_freeze:
                longest_freeze = cur_freeze
    return {
        "maxFlights": max_flights,
        "activeSteps": len(span),
        "movingRatio": moving / max(1, len(span)),
        "longestFreezeTicks": longest_freeze,
        "longestFreezeMs": longest_freeze * 16.67,
        "medianMovedPx": float(np.median(span)),
    }


def build_filmstrip_1to1(sp_frames, mp_frames, out_path: Path):
    # Strictly unscaled 1:1 480x360 crops centered on actor+shovel+throw arc (no downscaling!)
    # Select 10 evenly spaced frames from SP 10 FPS (25 frames) + 10 from MP 10 FPS (25 frames) -> 5x4 grid
    tiles = []
    for label_prefix, fpaths in (("SP", sp_frames), ("MP", mp_frames)):
        require(len(fpaths) >= 15, f"{label_prefix}: too few 10fps filmstrip frames ({len(fpaths)})")
        idxs = [int(round(i * (len(fpaths) - 1) / 9.0)) for i in range(10)]
        for k, idx in enumerate(idxs):
            fp = Path(fpaths[idx])
            require(fp.is_file(), f"missing filmstrip frame {fp}")
            arr = load_rgb(fp).astype(np.uint8)
            h, w = arr.shape[:2]
            require((w, h) == (1920, 1080), f"non-1080p filmstrip frame {fp}: {(w, h)}")
            tile = center_crop_1to1(arr, w // 2, h // 2, 480, 360)
            tiles.append(label_tile(tile, f"{label_prefix} 10fps f{idx:02d} t={idx * 0.1:.1f}s (1:1)"))
    make_grid(tiles, 5, out_path)


def main():
    root = Path(sys.argv[1]).resolve()
    hashes = read_json(root / "hashes.json")
    data = read_json(root / "shovel_feel_data.json")
    expected_mvid = hashes["mvid"]

    failures = []
    errors = []
    metrics = {}

    def check(ok: bool, cid: str, detail: str, vals: dict):
        metrics[cid] = {"pass": bool(ok), "detail": detail, **vals}
        status = "PASS" if ok else "FAIL"
        line = f"{status} {cid}: {detail} | " + " ".join(
            f"{k}={v:.3f}" if isinstance(v, float) else f"{k}={v}" for k, v in vals.items()
        )
        print(line)
        if not ok:
            failures.append(line)

    try:
        sp = data["sp"]
        mp = data["mp"]

        # 1. Strict runtime identity & zero-modal fixture verification
        sp_st = sp["liveStatus"]
        mp_st = mp["liveStatus"]
        require(
            sp_st["mvid"] == expected_mvid
            and sp_st["authority"] is True
            and sp_st["inRound"] is True
            and sp_st["submarine"] == "ВОСТОК-10",
            f"SP identity mismatch: {sp_st.get('mvid')} auth={sp_st.get('authority')}",
        )
        require(
            mp_st["mvid"] == expected_mvid
            and mp_st["authority"] is False
            and mp_st["snowHybrid"] is True
            and mp_st["inRound"] is True
            and mp_st["submarine"] == "ВОСТОК-10",
            f"MP Hybrid identity mismatch: {mp_st.get('mvid')} auth={mp_st.get('authority')} hybrid={mp_st.get('snowHybrid')}",
        )

        all_dialogs = (
            sp.get("modalDialogs", [])
            + sp["throw"].get("dialogsBefore", [])
            + sp["throw"].get("dialogsAfter", [])
            + sp["filmstrip"].get("dialogsBefore", [])
            + sp["filmstrip"].get("dialogsAfter", [])
            + mp.get("modalDialogs", [])
            + mp["throw"].get("dialogsBefore", [])
            + mp["throw"].get("dialogsAfter", [])
            + mp["filmstrip"].get("dialogsBefore", [])
            + mp["filmstrip"].get("dialogsAfter", [])
        )
        require(len(all_dialogs) == 0, f"UI modal dialogs obstructing stand: {all_dialogs}")

        sp_modal_frac = check_center_modal_frac(Path(sp["modalDir"]))
        mp_modal_frac = check_center_modal_frac(Path(mp["modalDir"]))
        check(
            max(sp_modal_frac, mp_modal_frac) < 0.12,
            "UI_ZERO_MODALS",
            "0 UI modals in SP & Hybrid MP captures",
            {"spCenterDiffFrac": sp_modal_frac, "mpCenterDiffFrac": mp_modal_frac, "openDialogs": len(all_dialogs)},
        )

        # 2. SP & Hybrid MP 5s continuous LMB hold metrics
        sp_hold = analyze_hold(sp["hold"])
        mp_hold = analyze_hold(mp["hold"])

        check(
            sp_hold["cycles"] >= 4,
            "SP_HOLD_CONTINUOUS_CYCLES",
            "5s continuous LMB hold executes >= 4 dig cycles in SP",
            sp_hold,
        )
        check(
            mp_hold["cycles"] >= 4,
            "MP_HOLD_CONTINUOUS_CYCLES",
            "5s continuous LMB hold executes >= 4 dig cycles in Hybrid MP",
            mp_hold,
        )
        check(
            sp_hold["clickToStrokeMs"] <= 33 and mp_hold["clickToStrokeMs"] <= 33,
            "CLICK_TO_STROKE_INSTANT",
            "click->stroke <= 33 ms in both SP and Hybrid MP",
            {"spMs": sp_hold["clickToStrokeMs"], "mpMs": mp_hold["clickToStrokeMs"]},
        )
        check(
            sp_hold["clickToParticlesMs"] <= 50 and mp_hold["clickToParticlesMs"] <= 50,
            "CLICK_TO_PARTICLES_INSTANT",
            "click->particles <= 50 ms in both SP and Hybrid MP",
            {"spMs": sp_hold["clickToParticlesMs"], "mpMs": mp_hold["clickToParticlesMs"]},
        )
        check(
            sp_hold["particleHz"] >= 10.0 and mp_hold["particleHz"] >= 10.0,
            "CONTACT_PARTICLE_RATE_HZ",
            "contact/dig particle emission rate >= 10 Hz in both SP and Hybrid MP",
            {
                "spHz": sp_hold["particleHz"],
                "mpHz": mp_hold["particleHz"],
                "spPeak": sp_hold["peakParticles"],
                "mpPeak": mp_hold["peakParticles"],
            },
        )

        # 3. 60 FPS Flights smoothness (no 200ms SnowJournal freezes/snaps in Hybrid MP)
        sp_smooth = analyze_throw_smoothness(sp["throw"])
        mp_smooth = analyze_throw_smoothness(mp["throw"])
        check(
            mp_smooth["maxFlights"] > 0
            and mp_smooth["activeSteps"] >= 8
            and mp_smooth["longestFreezeTicks"] <= 2
            and mp_smooth["movingRatio"] >= 0.75,
            "MP_FLIGHTS_60FPS_SMOOTHNESS",
            "Hybrid MP airborne flights advance smoothly at 60 FPS without 200ms freezes",
            {
                "mpMaxFlights": mp_smooth["maxFlights"],
                "mpActiveSteps": mp_smooth["activeSteps"],
                "mpFreezeTicks": mp_smooth["longestFreezeTicks"],
                "mpFreezeMs": mp_smooth["longestFreezeMs"],
                "mpMovingRatio": mp_smooth["movingRatio"],
                "spFreezeTicks": sp_smooth["longestFreezeTicks"],
            },
        )

        # 4. Generate unscaled 1:1 10 FPS PNG filmstrip
        filmstrip_path = root / "shovel_feel_10fps_1to1.png"
        build_filmstrip_1to1(sp["filmstrip"]["frames"], mp["filmstrip"]["frames"], filmstrip_path)
        require(filmstrip_path.is_file(), "failed to write shovel_feel_10fps_1to1.png")

    except Exception as exc:
        err = f"FIXTURE: {type(exc).__name__}: {exc}"
        errors.append(err)
        print(f"INVALID {err}")

    report = {
        "result": "INVALID" if errors else ("FAIL" if failures else "PASS"),
        "failed": len(failures),
        "invalid_fixtures": len(errors),
        "failures": failures,
        "invalid": errors,
        "metrics": metrics,
        "filmstrip": str(root / "shovel_feel_10fps_1to1.png"),
    }
    (root / "shovel_feel_report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"RESULT {len(failures)} failed, {len(errors)} invalid fixtures")
    return 2 if errors else int(bool(failures))


if __name__ == "__main__":
    sys.exit(main())
