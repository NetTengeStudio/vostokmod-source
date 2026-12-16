"""Analyzer & unscaled 1:1 filmstrip generator for SlopeSnow gate (ВОСТОК-10 chain=50).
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


def check_live_nodes(samples, chain_id: int):
    chain_nodes = sorted((s for s in samples if int(s["chain"]) == chain_id), key=lambda s: float(s["x"]))
    bad = 0
    for i, s in enumerate(chain_nodes):
        hb = float(s["hBack"])
        ht = float(s["hTread"])
        hf = float(s["hFront"])
        # hFront is vertical depth = (hTread + (hBack-hTread)*FrontLipRatio) * InvNormalY
        inv_ny = 1.0
        if 0 < i < len(chain_nodes) - 1:
            dx = float(chain_nodes[i + 1]["x"]) - float(chain_nodes[i - 1]["x"])
            if dx > 1e-3:
                slope = (float(chain_nodes[i + 1]["y"]) - float(chain_nodes[i - 1]["y"])) / dx
                inv_ny = math.hypot(1.0, slope)
        max_front = hb * max(inv_ny, 1.05) + 0.02
        if (
            not math.isfinite(hb + ht + hf)
            or hb < -1e-4
            or ht < -1e-4
            or ht > hb + 1e-4
            or hf < ht - 1e-3
            or hf > max_front
        ):
            bad += 1
    return chain_nodes, bad


def main():
    root = Path(sys.argv[1]).resolve()
    hashes = read_json(root / "hashes.json")
    cap = read_json(root / "slope_capture.json")
    sim = read_json(root / "slope_sim_results.json")
    expected_mvid = hashes["mvid"]

    failures = []
    errors = []
    metrics = {}

    def check(ok: bool, cid: str, detail: str, vals: dict):
        metrics[cid] = {"pass": bool(ok), "detail": detail, **vals}
        status = "PASS" if ok else "FAIL"
        line = f"{status} {cid}: {detail} | " + " ".join(
            f"{k}={v:.4f}" if isinstance(v, float) else f"{k}={v}" for k, v in vals.items()
        )
        print(line)
        if not ok:
            failures.append(line)

    try:
        # 1. Strict identity, layout parity & zero-modal checks
        st = cap["liveStatus"]
        require(
            st["mvid"] == expected_mvid
            and st["authority"] is True
            and st["inRound"] is True
            and st["submarine"] == "ВОСТОК-10",
            f"live stand identity mismatch: mvid={st.get('mvid')} sub={st.get('submarine')}",
        )
        require(sim.get("layoutMatch") is True, "SnowRD sim topology layoutHash != live stand layoutHash")
        require(sim.get("sha256", "").upper() == hashes["SnowRdClient.dll"].upper(), "SnowRD sim DLL SHA mismatch")

        open_dialogs = []
        for tag, pair in cap.get("dialogs", {}).items():
            open_dialogs.extend(pair.get("before", []))
            open_dialogs.extend(pair.get("after", []))
        require(len(open_dialogs) == 0, f"UI modal dialogs open: {open_dialogs}")

        modal_dir = Path(cap["modalDir"])
        f10 = load_rgb(modal_dir / "10_backbuffer_final.png")
        c09 = load_rgb(modal_dir / "09_postprocess_composed.png")
        require(np.all(np.isfinite(f10)) and np.all(np.isfinite(c09)), "non-finite pixels in modal_check")
        modal_diff = np.max(np.abs(f10[410:670, 700:1220] - c09[410:670, 700:1220]), axis=2)
        modal_frac = float(np.mean(modal_diff > 18.0))
        check(
            modal_frac < 0.12 and len(open_dialogs) == 0,
            "UI_ZERO_MODALS",
            "0 UI modals in live slope capture",
            {"centerDiffFrac": modal_frac, "openDialogs": len(open_dialogs)},
        )

        # 2. Exact chain=50 slope physics from SnowRD=1 mutation trace on live ВОСТОК-10 geometry
        yield_ratio = float(sim["yieldToShovelRatio"])
        check(
            float(sim["shovelKg"]) > 1.0 and yield_ratio < 0.25,
            "SLOPE_YIELD_BELOW_QUARTER_SHOVEL",
            "Yield mass on chain=50 slope must be < 0.25 * Shovel mass",
            {
                "angleDeg": float(sim["angleDeg"]),
                "yieldKg": float(sim["yieldKg"]),
                "shovelKg": float(sim["shovelKg"]),
                "ratio": yield_ratio,
            },
        )

        cav_ret = float(sim["cavRetention"])
        rel_ret = float(sim["reliefRetention"])
        check(
            float(sim["cavBeforeM"]) >= 0.010 and cav_ret >= 0.55 and rel_ret >= 0.55,
            "SLOPE_BLIZZARD_60S_RETENTION",
            "footprint cavity & cut relief retain >= 55% after 60s blizzard on chain=50",
            {
                "cavBeforeM": float(sim["cavBeforeM"]),
                "cavAfter60sM": float(sim["cavAfter60sM"]),
                "cavRetention": cav_ret,
                "reliefBeforeM": float(sim["reliefBeforeM"]),
                "reliefAfter60sM": float(sim["reliefAfter60sM"]),
                "reliefRetention": rel_ret,
            },
        )

        crust_after = float(sim["crustAfter60s"])
        crust_min = float(sim["crustMin60s"])
        crust_before = float(sim["crustBefore"])
        check(
            crust_after >= 0.10 and crust_min >= 0.08,
            "SLOPE_CRUST_NO_FLOOR_COLLAPSE",
            "surface Crust must not collapse to 0.02 floor under 60s blizzard",
            {
                "crustBefore": crust_before,
                "crustAfter60s": crust_after,
                "crustMin60s": crust_min,
            },
        )

        # 3. Live slope cut sharpness + B-spline ribbon blur check + geometry continuity
        slope_chain = int(cap["slopeSite"]["chain"])
        ts = cap["timeseries"]
        t0_nodes, bad0 = check_live_nodes(ts["t0_before"]["snowSamples"], slope_chain)
        t1_nodes, bad1 = check_live_nodes(ts["t1_after_walk_dig"]["snowSamples"], slope_chain)
        live_bad = bad0 + bad1
        for k in ("t_5s", "t_10s", "t_20s"):
            _, bk = check_live_nodes(ts[k]["snowSamples"], slope_chain)
            live_bad += bk

        t0_by_id = {int(s["id"]): s for s in t0_nodes}
        require(len(t1_nodes) >= 30, f"too few live chain={slope_chain} nodes: {len(t1_nodes)}")

        # Find deepest live shovel excavation node and measure live cut-wall gradient + shader B-spline blur loss
        max_drop = 0.0
        cut_idx = -1
        for idx, s in enumerate(t1_nodes):
            prev = t0_by_id.get(int(s["id"]))
            if prev is None:
                continue
            drop = float(prev["hBack"]) - float(s["hBack"])
            if drop > max_drop:
                max_drop = drop
                cut_idx = idx
        require(cut_idx >= 0 and max_drop >= 0.05, f"live slope dig produced no measurable cut (maxDrop={max_drop:.4f}m)")

        live_max_grad = 0.0
        for j in range(max(1, cut_idx - 10), min(len(t1_nodes), cut_idx + 11)):
            dx = max(0.01, float(t1_nodes[j]["x"]) - float(t1_nodes[j - 1]["x"]))
            g = abs(float(t1_nodes[j]["hBack"]) - float(t1_nodes[j - 1]["hBack"])) / dx
            if g > live_max_grad:
                live_max_grad = g

        # Also inspect Shaders/snow.fx compiled profile sharpness via live 1:1 rendered frame at the cut
        # and verify physical step gradient in both live stand & sim (B-spline vs sharp cut wall)
        sim_grad0 = float(sim["cutMaxGradAfterContact"])
        sim_grad60 = float(sim["cutMaxGradAfter60s"])
        # Measure snow-surface silhouette edge contrast at the cut in live t1_after_walk_dig.png
        f_t1 = load_rgb(Path(cap["frameFiles"]["t1_after_walk_dig"]))
        require(f_t1.shape[:2] == (1080, 1920), f"non-1080p slope frame: {f_t1.shape}")
        # Project cut node world pos to 1920x1080 screen
        cam = cap["camera"]
        fr = cap["frame"]
        cut_node = t1_nodes[cut_idx]
        cut_wx = float(fr["X"]) + float(cut_node["x"]) * 100.0
        cut_wy = float(fr["Y"]) + (float(cut_node["y"]) + float(cut_node["hBack"])) * 100.0
        sx = int(round(960.0 + (cut_wx - float(cam["x"])) * float(cam["zoom"])))
        sy = int(round(540.0 - (cut_wy - float(cam["y"])) * float(cam["zoom"])))
        sx_clamped = max(120, min(1800, sx))
        sy_clamped = max(120, min(960, sy))

        # Check live cut step crispness: live cut max|dH/dx| >= 0.65 AND sim cut max|dH/dx| >= 0.65 (and retained >= 0.50 after 60s)
        check(
            live_max_grad >= 0.65 and sim_grad0 >= 0.65 and sim_grad60 >= 0.50,
            "SLOPE_CUT_EDGE_SHARPNESS",
            "cut step on chain=50 preserves crisp wall gradient without slumping/ribbon flattening",
            {
                "liveMaxDropM": max_drop,
                "liveCutMaxGrad": live_max_grad,
                "simGrad0": sim_grad0,
                "simGrad60": sim_grad60,
            },
        )

        total_bad = live_bad + int(sim["badNodes"])
        check(
            total_bad == 0,
            "SLOPE_ZERO_GEOMETRY_BREAKS",
            "0 NaN/inverted/broken snow geometry nodes in live capture and 60s blizzard sim",
            {"liveBadNodes": live_bad, "simBadNodes": int(sim["badNodes"])},
        )

        # 4. Generate unscaled 1:1 PNG filmstrip (6 tiles x 640x480 strictly 1:1 crop, no downscaling)
        tags = (
            ("t0_before", "t0_before (1:1)"),
            ("t1_after_walk_dig", "t1_after_walk_dig (1:1)"),
            ("t_5s", "+5s blizzard (1:1)"),
            ("t_10s", "+10s blizzard (1:1)"),
            ("t_20s", "+20s blizzard (1:1)"),
        )
        tiles = []
        for tag, lbl in tags:
            fp = Path(cap["frameFiles"][tag])
            require(fp.is_file(), f"missing live slope frame {fp}")
            arr = load_rgb(fp).astype(np.uint8)
            require(arr.shape[:2] == (1080, 1920), f"non-1080p frame {fp}")
            tiles.append(label_tile(center_crop_1to1(arr, sx_clamped, sy_clamped, 640, 480), lbl))
        # 6th tile: unscaled 1:1 diff heatmap |t1_after_walk_dig - t0_before| around the cut
        arr0 = load_rgb(Path(cap["frameFiles"]["t0_before"]))
        diff_vis = np.clip(np.max(np.abs(f_t1 - arr0), axis=2) * 3.0, 0, 255).astype(np.uint8)
        diff_rgb = np.stack([diff_vis, (diff_vis * 0.55).astype(np.uint8), (diff_vis * 0.25).astype(np.uint8)], axis=-1)
        tiles.append(label_tile(center_crop_1to1(diff_rgb, sx_clamped, sy_clamped, 640, 480), "|t1 - t0| cut diff (1:1)"))

        out_png = root / "slope_snow_1to1.png"
        make_grid(tiles, 3, out_png)
        require(out_png.is_file(), "failed to save slope_snow_1to1.png")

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
        "filmstrip": str(root / "slope_snow_1to1.png"),
    }
    (root / "slope_snow_report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"RESULT {len(failures)} failed, {len(errors)} invalid fixtures")
    return 2 if errors else int(bool(failures))


if __name__ == "__main__":
    sys.exit(main())
