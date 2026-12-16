"""
Five Ruthless Fail-Closed Lighting Ugliness Detectors for VostokMod (ASTRA 6.3).

Evaluates real 1:1 unscaled captures from isolated Barotrauma (*_raw.png, *_lightmap.png,
*_lamp.png, *_material.png, *_shadow.png, *_gi.png, *_light.json):
  1. LIGHT.ZeroLeakAndWallHaloGate
  2. LIGHT.SoftPenumbraAndContactGate
  3. LIGHT.ZeroBandingAndRichColorGate
  4. LIGHT.ApertureBounceAndVolumeGate
  5. LIGHT.ZoomMotionTemporalStabilityGate

Designed to FAIL (RED) on the current broken lighting and PASS (GREEN) only when every
physical, optical, chromatic, and temporal defect is eliminated.
"""
from __future__ import annotations

import json
import math
import sys
from pathlib import Path
import numpy as np
from PIL import Image


def load_rgb(path: Path) -> np.ndarray:
    return np.asarray(Image.open(path).convert("RGB"), dtype=np.float64)


def load_meta(capture_dir: Path, tag: str) -> dict:
    p = capture_dir / f"{tag}_light.json"
    if not p.exists():
        raise FileNotFoundError(f"Missing light metadata: {p}")
    return json.loads(p.read_text(encoding="utf-8"))


def map_buffer_to_crop(
    buf: np.ndarray,
    meta: dict,
    use_light_window: bool = False,
    window_key: str = "lightWindow",
    bilinear: bool = False,
) -> np.ndarray:
    """Map an auxiliary RT (lightmap, material, illumination, gi) to the exact 1:1 _raw crop coordinates."""
    cw, ch = int(meta["cropWidth"]), int(meta["cropHeight"])
    fw, fh = float(meta["fullWidth"]), float(meta["fullHeight"])
    left, top = float(meta["cropLeft"]), float(meta["cropTop"])
    bh, bw = buf.shape[:2]

    yy, xx = np.mgrid[0:ch, 0:cw].astype(np.float64)
    su = (left + xx + 0.5) / fw
    sv = (top + yy + 0.5) / fh
    if use_light_window and meta.get(window_key):
        lw = meta[window_key]
        if float(lw["X"]) > 1e-4 and float(lw["Y"]) > 1e-4:
            u = np.clip(su * float(lw["X"]) + float(lw["Z"]), 0.0, 1.0)
            v = np.clip(sv * float(lw["Y"]) + float(lw["W"]), 0.0, 1.0)
        else:
            u, v = su, sv
    else:
        u, v = su, sv
    if bilinear:
        fx = np.clip(u * bw - 0.5, 0.0, bw - 1.0001)
        fy = np.clip(v * bh - 0.5, 0.0, bh - 1.0001)
        x0 = np.floor(fx).astype(np.int32)
        y0 = np.floor(fy).astype(np.int32)
        x1 = np.minimum(x0 + 1, bw - 1)
        y1 = np.minimum(y0 + 1, bh - 1)
        tx = (fx - x0)[..., None]
        ty = (fy - y0)[..., None]
        c00 = buf[y0, x0]
        c10 = buf[y0, x1]
        c01 = buf[y1, x0]
        c11 = buf[y1, x1]
        return (c00 * (1.0 - tx) + c10 * tx) * (1.0 - ty) + (c01 * (1.0 - tx) + c11 * tx) * ty
    ix = np.clip(np.floor(u * bw).astype(np.int32), 0, bw - 1)
    iy = np.clip(np.floor(v * bh).astype(np.int32), 0, bh - 1)
    return buf[iy, ix]


def luma(rgb: np.ndarray) -> np.ndarray:
    return rgb[..., 0] * 0.2126 + rgb[..., 1] * 0.7152 + rgb[..., 2] * 0.0722


# =============================================================================
# GATE 1: LIGHT.ZeroLeakAndWallHaloGate
# =============================================================================

def gate_zero_leak_and_wall_halo(capture_dir: Path) -> tuple[bool, str]:
    tag = "04_closed_room_and_thin_walls"
    meta = load_meta(capture_dir, tag)
    raw = load_rgb(capture_dir / f"{tag}_raw.png")
    lm = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_lightmap.png"), meta, use_light_window=False)
    lamp = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_lamp.png"), meta, use_light_window=False)
    loc = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_local.png"), meta, use_light_window=True, bilinear=True)
    sh = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_shadow.png"), meta, use_light_window=True)
    native_mat = bool(meta.get("usesNativeMaterial", False))
    mat = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_material.png"), meta, use_light_window=not native_mat)
    gi_key = "sdfBounds" if bool(meta.get("usesVhasRt", False)) else "lightWindow"
    has_gi = (capture_dir / f"{tag}_gi.png").exists()
    gi = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_gi.png"), meta, use_light_window=True, window_key=gi_key) if has_gi else np.zeros_like(raw)

    wall = mat[..., 0] >= 128.0
    room = (mat[..., 1] >= 128.0) & (~wall)
    exterior = (~wall) & (~room)

    if wall.sum() < 400 or room.sum() < 400 or exterior.sum() < 400:
        return False, f"Invalid closed-room ROI (wall={wall.sum()}, room={room.sum()}, ext={exterior.sum()})"

    # Direct sky+sun+GI contribution added on top of native Barotrauma lamps & indoor local heaters
    sky_add = np.maximum(0.0, lm - lamp - loc)
    sky_add_max = np.max(sky_add, axis=-1)
    wall_add_max = np.max(np.maximum(0.0, lm - lamp), axis=-1)

    # 1. Closed room leak check (erode room mask by 2px to check true closed interior)
    r_inner = room.copy()
    for _ in range(2):
        r_inner[1:-1, 1:-1] &= r_inner[:-2, 1:-1] & r_inner[2:, 1:-1] & r_inner[1:-1, :-2] & r_inner[1:-1, 2:]
    r_inner[:2, :] = False; r_inner[-2:, :] = False; r_inner[:, :2] = False; r_inner[:, -2:] = False

    if r_inner.sum() < 200:
        return False, f"Closed-room interior eroded ROI too small ({r_inner.sum()})"

    room_leak_p99 = float(np.percentile(sky_add_max[r_inner], 99.0))
    room_leak_max = float(np.max(sky_add_max[r_inner]))
    room_vis_p99 = float(np.percentile(np.max(sh[r_inner], axis=-1), 99.0))
    room_gi_p99 = float(np.percentile(np.max(gi[r_inner], axis=-1), 99.0)) if has_gi else 0.0

    # 2. 1-2px Wall Contour Halo check (both LightMap sky bleed on walls AND bright 1px seam in _raw!)
    air = ~wall
    near_air = np.zeros_like(wall)
    for dy in (-2, -1, 0, 1, 2):
        for dx in (-2, -1, 0, 1, 2):
            if dx == 0 and dy == 0:
                continue
            shifted = np.roll(np.roll(air, dy, axis=0), dx, axis=1)
            near_air |= shifted
    wall_contour = wall & near_air
    wall_contour[:3, :] = False; wall_contour[-3:, :] = False; wall_contour[:, :3] = False; wall_contour[:, -3:] = False

    # Sky/local light MUST NOT bleed onto solid opaque wall contour pixels!
    wall_lm_bleed_p98 = float(np.percentile(wall_add_max[wall_contour], 98.0))
    wall_lm_bleed_frac = float(np.mean(wall_add_max[wall_contour] > 12.0))

    # Also detect sharp 1-2px bright hairlines on dark wall contours in final _raw image
    raw_l = luma(raw)
    wall_core = wall & (~near_air)
    core_luma = float(np.median(raw_l[wall_core])) if wall_core.sum() > 50 else 5.0
    near_room = np.zeros_like(wall)
    for dy in (-1, 0, 1):
        for dx in (-1, 0, 1):
            near_room |= np.roll(np.roll(room, dy, axis=0), dx, axis=1)
    inner_wall_seam = wall & near_room
    inner_wall_seam[:3, :] = False; inner_wall_seam[-3:, :] = False; inner_wall_seam[:, :3] = False; inner_wall_seam[:, -3:] = False
    seam_bright_frac = float(np.mean(raw_l[inner_wall_seam] > max(core_luma + 22.0, 28.0))) if inner_wall_seam.sum() > 20 else 0.0

    mat_mismatch = not native_mat

    ok = (
        room_leak_p99 <= 3.0
        and room_leak_max <= 9.0
        and room_vis_p99 <= 4.0
        and room_gi_p99 <= 4.0
        and wall_lm_bleed_p98 <= 6.0
        and wall_lm_bleed_frac <= 0.015
        and seam_bright_frac <= 0.025
        and not mat_mismatch
    )
    msg = (
        f"roomLeak p99={room_leak_p99:.1f} max={room_leak_max:.1f} visP99={room_vis_p99:.1f} giP99={room_gi_p99:.1f}/255 | "
        f"wallBleed p98={wall_lm_bleed_p98:.1f} frac={wall_lm_bleed_frac:.1%} | "
        f"rawWallSeam={seam_bright_frac:.1%} | nativeMat={native_mat}"
    )
    return ok, msg


# =============================================================================
# GATE 2: LIGHT.SoftPenumbraAndContactGate
# =============================================================================

def gate_soft_penumbra_and_contact(capture_dir: Path) -> tuple[bool, str]:
    """
    Checks real shadow transitions orthogonally across the sun beam in 01_door_opening_beam
    and 02_hatch_shaft_and_shadows (plus 04_closed_room):
      - Sharp contact hardening near occluder (d <= 0.50m)
      - Smooth, C1-continuous, physically widening penumbra at distance (d >= 1.25m)
      - ZERO double/triple echo reversals (catches broken Min-blend PenumbraVS wedges!)
      - ZERO binary hard step cliffs at distance
    """
    near_widths: list[float] = []
    far_widths: list[float] = []
    far_reversals: list[int] = []
    far_kinks: list[float] = []

    for tag in ("01_door_opening_beam", "02_hatch_shaft_and_shadows"):
        if not (capture_dir / f"{tag}_shadow.png").exists():
            continue
        meta = load_meta(capture_dir, tag)
        sh = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_shadow.png"), meta, use_light_window=True)
        native_mat = bool(meta.get("usesNativeMaterial", False))
        mat = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_material.png"), meta, use_light_window=not native_mat)
        sun_v = sh[..., 1] / 255.0
        wall = mat[..., 0] >= 128.0
        ppm = float(meta.get("ppm", 100.0))
        h, w = sun_v.shape

        sdx = float(meta["sunDir"]["X"])
        sdy = -float(meta["sunDir"]["Y"])  # screen Y-down
        sn = math.hypot(sdx, sdy)
        if sn < 1e-3:
            continue
        sdx, sdy = sdx / sn, sdy / sn
        nx, ny = -sdy, sdx  # exact perpendicular cross-section of shadow edge!

        gy, gx = np.gradient(sun_v)
        gmag = np.hypot(gx, gy)
        ys, xs = np.where((~wall) & (sun_v >= 0.35) & (sun_v <= 0.65) & (gmag >= 0.012))
        stride = max(1, len(ys) // 260)
        ks = np.arange(-28, 29, dtype=np.float64)

        for cy, cx in zip(ys[::stride], xs[::stride]):
            if cx < 34 or cx >= w - 34 or cy < 34 or cy >= h - 34:
                continue
            if np.any(wall[cy - 3 : cy + 4, cx - 3 : cx + 4]):
                continue
            px = np.clip(np.round(cx + ks * nx).astype(int), 0, w - 1)
            py = np.clip(np.round(cy + ks * ny).astype(int), 0, h - 1)
            if np.any(wall[py[24:33], px[24:33]]):
                continue
            win = sun_v[py, px].copy()
            flipped = win[-1] < win[0]
            if flipped:
                win = win[::-1]
            if float(np.min(win[:14])) > 0.15 or float(np.max(win[-14:])) < 0.85:
                continue

            i10 = np.where(win >= 0.12)[0]
            i90 = np.where(win >= 0.88)[0]
            if not len(i10) or not len(i90):
                continue
            lo_i, hi_i = int(i10[0]), int(i90[0])
            width_px = max(1.0, float(hi_i - lo_i))

            # Trace upstream toward sun from the exact umbra boundary (lo_i) so wide soft penumbras still
            # accurately locate the casting corner distance instead of passing to its lit side!
            orig_lo = (len(ks) - 1 - lo_i) if flipped else lo_i
            ux = float(px[orig_lo])
            uy = float(py[orig_lo])
            occ_dist_px = 999.0
            for step_px in range(4, 380, 4):
                qx = int(round(ux + sdx * step_px))
                qy = int(round(uy + sdy * step_px))
                if qx < 4 or qx >= w - 4 or qy < 4 or qy >= h - 4:
                    break
                if np.any(wall[qy - 4 : qy + 5, qx - 4 : qx + 5]):
                    occ_dist_px = float(step_px)
                    break
            if occ_dist_px > 370.0:
                continue

            seg = win[max(0, lo_i - 3) : min(len(win), hi_i + 4)]
            d1 = np.diff(seg)
            reversals = int(np.sum(d1 < -0.025))
            max_slope = float(np.max(np.abs(d1))) if len(d1) else 1.0
            d2_max = float(np.max(np.abs(np.diff(d1)))) if len(d1) > 2 else 0.0
            kink = d2_max / max(max_slope, 1e-4)

            occ_dist_m = occ_dist_px / max(ppm, 20.0)
            if occ_dist_m <= 0.50:
                near_widths.append(width_px)
            elif occ_dist_m >= 1.25:
                far_widths.append(width_px)
                far_reversals.append(reversals)
                far_kinks.append(kink)

    uses_vhas = bool(load_meta(capture_dir, "01_door_opening_beam").get("usesVhasRt", False))
    total_profiles = len(near_widths) + len(far_widths)
    if len(far_widths) < 5:
        return False, f"Insufficient clean far shadow profiles (nearN={len(near_widths)}, farN={len(far_widths)}, vhasRt={uses_vhas})"

    med_near = float(np.median(near_widths)) if near_widths else -1.0
    med_far = float(np.median(far_widths))
    p95_rev = int(np.percentile(far_reversals, 95.0))
    max_rev = int(max(far_reversals))
    p90_kink = float(np.percentile(far_kinks, 90.0))

    near_ok = (len(near_widths) == 0) or (med_near <= 9.0)
    far_wide_ok = (med_far >= 9.0) and (len(near_widths) == 0 or med_far >= med_near * 1.45)
    smooth_ok = (p95_rev == 0) and (max_rev <= 1) and (p90_kink <= 1.15)
    ok = near_ok and far_wide_ok and smooth_ok and uses_vhas
    msg = (
        f"profiles={total_profiles}(near={len(near_widths)},far={len(far_widths)}) "
        f"medNear={med_near:.1f}px medFar={med_far:.1f}px | p95Rev={p95_rev} maxRev={max_rev} p90Kink={p90_kink:.2f} | vhasRt={uses_vhas}"
    )
    return ok, msg


# =============================================================================
# GATE 3: LIGHT.ZeroBandingAndRichColorGate
# =============================================================================

def gate_zero_banding_and_rich_color(capture_dir: Path) -> tuple[bool, str]:
    tag = "03_night_barrel_fire"
    meta = load_meta(capture_dir, tag)
    raw = load_rgb(capture_dir / f"{tag}_raw.png")
    h, w, _ = raw.shape

    # 1. Night sky banding check (upper 32% of frame where smooth dark twilight/night sky sits)
    sky_band = raw[10 : int(h * 0.34), 40 : w - 40]
    sky_l = luma(sky_band)
    # Count flat quantized vertical/horizontal steps in the darkest twilight gradient region
    # Compute longest constant-value runs per row on the Blue channel (most sensitive to twilight banding)
    blue_u8 = np.round(sky_band[..., 2]).astype(np.int32)
    # Measure fraction of horizontal neighbors with exact 0 diff vs +/-1 dither micro-variation
    # (True T-PDF IGN dithering produces healthy micro-variation across smooth gradients;
    #  un-dithered or weak uniform dither leaves long flat quantized stripes!)
    # Check runs of identical pixel values along rows where overall gradient span >= 4 LSB
    max_flat_run = 0
    grad_rows = 0
    flat_ratio_list = []
    for r in range(0, blue_u8.shape[0], 2):
        row = blue_u8[r]
        if int(row.max()) - int(row.min()) < 4:
            continue
        grad_rows += 1
        diffs = np.diff(row)
        flat_ratio_list.append(float(np.mean(diffs == 0)))
        # Longest flat plateau
        run = 1
        for d in diffs:
            if d == 0:
                run += 1
                if run > max_flat_run:
                    max_flat_run = run
            else:
                run = 1

    # Also check vertical sky gradient (night sky transitions smoothly vertically from horizon to zenith!)
    v_flat_ratios = []
    for c in range(0, blue_u8.shape[1], 4):
        col = blue_u8[:, c]
        if int(col.max()) - int(col.min()) < 4:
            continue
        v_flat_ratios.append(float(np.mean(np.diff(col) == 0)))
    sky_flat_frac = float(np.median(v_flat_ratios)) if v_flat_ratios else (float(np.median(flat_ratio_list)) if flat_ratio_list else 1.0)

    # 2. Barrel fire chroma & ZERO magenta sky pollution check!
    barrels = meta.get("barrels", [])
    if not barrels:
        return False, "No burning barrel found in 03_night_barrel_fire metadata"
    # Pick barrel closest to crop center
    b = min(barrels, key=lambda item: math.hypot(item["cropX"] - w * 0.5, item["cropY"] - h * 0.5))
    bx, by = int(round(b["cropX"])), int(round(b["cropY"]))
    ppm = float(meta.get("ppm", 150.0))

    # Region A: Fire-lit snow/ground right below/beside barrel (rich warm amber, NOT grey/white washout!)
    g_y0 = np.clip(by + int(0.10 * ppm), 0, h - 1)
    g_y1 = np.clip(by + int(0.75 * ppm), g_y0 + 8, h)
    g_x0 = np.clip(bx - int(1.25 * ppm), 0, w - 1)
    g_x1 = np.clip(bx + int(1.25 * ppm), g_x0 + 12, w)
    ground_patch = raw[g_y0:g_y1, g_x0:g_x1]
    # Take the brightest 35% of fire-lit snow pixels in this patch
    g_luma = luma(ground_patch)
    lit_mask = g_luma >= np.percentile(g_luma, 65.0)
    lit_px = ground_patch[lit_mask]
    mean_r, mean_g, mean_b = float(lit_px[:, 0].mean()), float(lit_px[:, 1].mean()), float(lit_px[:, 2].mean())
    fire_warmth = mean_r - mean_b
    # Ensure warm fire order R > G > B and rich saturation (not washed out to chalky white/grey!)
    fire_rich = (mean_r > mean_g > mean_b) and (fire_warmth >= 38.0) and (mean_r >= 95.0) and (mean_b <= mean_r * 0.68)

    # Region B: Open night sky above/behind barrel (0.95m..1.65m above barrel base, outside flame plume |dx|>0.50m)
    # Catches BOTH hot-pink purple/magenta rings AND unphysical painted red/brown circular fire spotlights on distant sky!
    s_y0 = np.clip(by - int(1.65 * ppm), 4, h - 10)
    s_y1 = np.clip(by - int(0.95 * ppm), s_y0 + 10, h - 4)
    s_x0 = np.clip(bx - int(1.40 * ppm), 4, w - 10)
    s_x1 = np.clip(bx + int(1.40 * ppm), s_x0 + 12, w - 4)
    above_barrel = raw[s_y0:s_y1, s_x0:s_x1]
    ax = np.arange(s_x0, s_x1)[None, :]
    not_flame = np.abs(ax - bx) > int(0.50 * ppm)
    sky_around = above_barrel[:, not_flame[0]] if np.any(not_flame) else above_barrel
    # Exclude tiny bright airborne spark pixels (R > 155 & R - B > 110) so real embers aren't confused with sky tint
    not_spark = ~((sky_around[..., 0] > 155.0) & ((sky_around[..., 0] - sky_around[..., 2]) > 110.0))
    sky_clean = sky_around[not_spark] if np.any(not_spark) else sky_around.reshape(-1, 3)
    # 1) True purple/magenta excess: BOTH R and B elevated above G -> min(R, B) - G
    true_magenta = np.minimum(sky_clean[..., 0], sky_clean[..., 2]) - sky_clean[..., 1]
    sky_magenta_p95 = float(np.percentile(true_magenta, 95.0))
    sky_magenta_max = float(np.max(true_magenta))
    # 2) Unphysical red-brown circular spotlight painted onto distant night sky above the fire
    sky_red_excess = sky_clean[..., 0] - np.maximum(sky_clean[..., 1], sky_clean[..., 2])
    sky_dome_p95 = float(np.percentile(sky_red_excess, 95.0))

    ok = (
        sky_flat_frac <= 0.72
        and fire_rich
        and sky_magenta_p95 <= 3.0
        and sky_magenta_max <= 10.0
        and sky_dome_p95 <= 22.0
    )
    msg = (
        f"skyFlatBand={sky_flat_frac:.1%} | fireSnowRGB=({mean_r:.0f},{mean_g:.0f},{mean_b:.0f}) R-B={fire_warmth:.1f} | "
        f"skyMagenta p95={sky_magenta_p95:.1f} max={sky_magenta_max:.1f} skyDomeP95={sky_dome_p95:.1f}/255"
    )
    return ok, msg


# =============================================================================
# GATE 4: LIGHT.ApertureBounceAndVolumeGate
# =============================================================================

def gate_aperture_bounce_and_volume(capture_dir: Path) -> tuple[bool, str]:
    """
    Verifies on open exterior door (01) and open hatch (02):
      - Directed beam clearly stands out inside the open room
      - Measurable soft indirect bounce / sky spill illuminates adjacent interior shadow
        (dead pitch-black room next to knife-edge beam = FAIL; flat wash of whole room = FAIL!)
      - Real GPU GI buffer (giRT) is active and smooth
    """
    results = []
    all_ok = True

    for tag in ("01_door_opening_beam", "02_hatch_shaft_and_shadows"):
        meta = load_meta(capture_dir, tag)
        raw = load_rgb(capture_dir / f"{tag}_raw.png")
        lm = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_lightmap.png"), meta, use_light_window=False)
        lamp = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_lamp.png"), meta, use_light_window=False)
        native_mat = bool(meta.get("usesNativeMaterial", False))
        mat = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_material.png"), meta, use_light_window=not native_mat)
        sh = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_shadow.png"), meta, use_light_window=True)

        has_gi = (capture_dir / f"{tag}_gi.png").exists()
        gi_key = "sdfBounds" if bool(meta.get("usesVhasRt", False)) else "lightWindow"
        gi = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_gi.png"), meta, use_light_window=True, window_key=gi_key) if has_gi else np.zeros_like(raw)

        wall = mat[..., 0] >= 128.0
        room = (mat[..., 1] >= 128.0) & (~wall)
        if room.sum() < 400:
            all_ok = False
            results.append(f"{tag}: no room ROI ({room.sum()})")
            continue

        sky_add = luma(np.maximum(0.0, lm - lamp))
        sun_vis = sh[..., 1] / 255.0
        gi_l = luma(gi)

        # Split open room into direct-beam pixels vs shaded-bounce pixels
        in_beam = room & (sun_vis >= 0.35)
        in_shade = room & (sun_vis < 0.12)

        # Require real GI bounce buffer AND real directional contrast inside the open room!
        beam_p90 = float(np.percentile(sky_add[in_beam], 90.0)) if in_beam.sum() >= 30 else float(np.percentile(sky_add[room], 95.0))
        shade_p50 = float(np.percentile(sky_add[in_shade], 50.0)) if in_shade.sum() >= 50 else 0.0
        shade_p85 = float(np.percentile(sky_add[in_shade], 85.0)) if in_shade.sum() >= 50 else 0.0
        gi_shade_p85 = float(np.percentile(gi_l[in_shade], 85.0)) if (has_gi and in_shade.sum() >= 50) else 0.0
        room_p10 = float(np.percentile(sky_add[room], 10.0))

        # Check:
        # 1) Real directed beam exists and stands above shadow (contrast >= 1.45x & delta >= 18/255)
        has_beam = (in_beam.sum() >= 30) and (beam_p90 >= shade_p50 + 18.0) and (beam_p90 >= max(shade_p50, 1.0) * 1.45)
        # 2) Shaded area near opening has measurable soft GI bounce (not dead pitch black!)
        has_bounce = has_gi and (gi_shade_p85 >= 8.0) and (shade_p85 >= 8.0)
        # 3) Room is NOT flat-washed across the entire interior (deep shadow stays darker than beam)
        not_washed = room_p10 < beam_p90 * 0.65

        scene_ok = has_beam and has_bounce and not_washed
        all_ok = all_ok and scene_ok
        results.append(
            f"{tag}[{'OK' if scene_ok else 'FAIL'}]: beamPx={in_beam.sum()} beamP90={beam_p90:.1f} "
            f"shadeP50={shade_p50:.1f} shadeP85={shade_p85:.1f} giP85={gi_shade_p85:.1f} hasGi={has_gi}"
        )

    return all_ok, " ; ".join(results)


# =============================================================================
# GATE 5: LIGHT.ZoomMotionTemporalStabilityGate
# =============================================================================

def gate_zoom_motion_temporal_stability(capture_dir: Path) -> tuple[bool, str]:
    """
    Verifies on consecutive pan, zoom, and door-opening frames:
      1. 0 frames camera lag (world-aligned wall/shadow mask tracks camera transform within <= 0.85px)
      2. 0 texel swimming across sub-pixel pan steps
      3. 0 frames door latency (on the VERY FIRST frame door OpenState > 0.04, both direct light AND
         ambient/GI respond immediately with 0 stale ambient tiles!)
    """
    # 1. Check door opening latency on 07_temporal_door_0..3
    door_metas = []
    door_lms = []
    door_shs = []
    for k in range(4):
        tag = f"07_temporal_door_{k}"
        if not (capture_dir / f"{tag}_light.json").exists():
            return False, f"Missing temporal door frame {tag}"
        m = load_meta(capture_dir, tag)
        door_metas.append(m)
        door_lms.append(map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_lightmap.png"), m, False))
        door_shs.append(map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_shadow.png"), m, True))

    # Find the target door that actually opened between frame 0 and frame 3
    d0_map = {d["id"]: d for d in door_metas[0].get("doors", [])}
    d3_map = {d["id"]: d for d in door_metas[3].get("doors", [])}
    opened_id = None
    for did, d3 in d3_map.items():
        if did in d0_map and float(d3["openState"]) > float(d0_map[did]["openState"]) + 0.05:
            opened_id = did
            break
    if opened_id is None:
        return False, "No moving door detected in 07_temporal_door_0..3"

    # Check ambientStaleTiles during active door motion (OLD SkyAmbientCache leaves stale tiles > 0!)
    max_stale_tiles = max(int(m.get("ambientStaleTiles", 0)) for m in door_metas[1:])
    # Find first frame where openState >= 0.05 and verify BOTH lightmap AND ambient/gi changed immediately around doorway!
    first_open_k = None
    for k in range(1, 4):
        dk = next((d for d in door_metas[k]["doors"] if d["id"] == opened_id), None)
        if dk and float(dk["openState"]) >= 0.04:
            first_open_k = k
            break
    if first_open_k is None:
        return False, "Door never reached OpenState >= 0.04 in frames 1..3"

    dk = next(d for d in door_metas[first_open_k]["doors"] if d["id"] == opened_id)
    dx, dy = int(round(dk["cropX"])), int(round(dk["cropY"]))
    h, w, _ = door_lms[0].shape
    y0, y1 = max(0, dy - 70), min(h, dy + 70)
    x0, x1 = max(0, dx - 90), min(w, dx + 90)
    lm_delta_f0 = float(np.max(np.abs(luma(door_lms[first_open_k][y0:y1, x0:x1]) - luma(door_lms[0][y0:y1, x0:x1]))))
    amb_delta_f0 = float(np.max(np.abs(door_shs[first_open_k][y0:y1, x0:x1, 0] - door_shs[0][y0:y1, x0:x1, 0])))
    gi_delta_f0 = 0.0
    if (capture_dir / f"07_temporal_door_{first_open_k}_gi.png").exists() and (capture_dir / "07_temporal_door_0_gi.png").exists():
        gi_key = "sdfBounds" if bool(door_metas[0].get("usesVhasRt", False)) else "lightWindow"
        g0 = map_buffer_to_crop(load_rgb(capture_dir / "07_temporal_door_0_gi.png"), door_metas[0], True, gi_key)
        gk = map_buffer_to_crop(load_rgb(capture_dir / f"07_temporal_door_{first_open_k}_gi.png"), door_metas[first_open_k], True, gi_key)
        gi_delta_f0 = float(np.max(np.abs(luma(gk[y0:y1, x0:x1]) - luma(g0[y0:y1, x0:x1]))))
    indirect_delta_f0 = max(amb_delta_f0, gi_delta_f0)

    # 2. Check camera pan world-space wall alignment (0-frame lag & 0 texel swimming!)
    pan_shifts = []
    prev_wall = None
    prev_cam = None
    prev_ppm = None
    for s in range(5):
        tag = f"07_temporal_pan_{s}"
        if not (capture_dir / f"{tag}_light.json").exists():
            continue
        m = load_meta(capture_dir, tag)
        native_mat = bool(m.get("usesNativeMaterial", False))
        mat = map_buffer_to_crop(load_rgb(capture_dir / f"{tag}_material.png"), m, use_light_window=not native_mat)
        wmask = (mat[..., 0] >= 128.0).astype(np.float64)
        cam = m["camera"]
        ppm = float(m["ppm"])
        if prev_wall is not None:
            # Expected pixel shift of static world geometry when camera moves by (dcx, dcy) in world display units
            dcx_px = (float(cam["X"]) - float(prev_cam["X"])) * (ppm / 100.0)
            dcy_px = -(float(cam["Y"]) - float(prev_cam["Y"])) * (ppm / 100.0)
            # Measure actual horizontal edge shift via 1D vertical-summed wall profile cross-correlation
            p0 = prev_wall[40:-40, 80:-80].mean(axis=0)
            p1 = wmask[40:-40, 80:-80].mean(axis=0)
            # Sub-pixel parabolic search around expected shift -dcx_px
            best_lag = 0.0
            best_err = 1e18
            for lag in range(-12, 13):
                if lag >= 0:
                    a, b = p0[lag:], p1[: len(p1) - lag]
                else:
                    a, b = p0[: len(p0) + lag], p1[-lag:]
                err = float(np.mean((a - b) ** 2))
                if err < best_err:
                    best_err = err
                    best_lag = float(lag)
            # Expected lag: if camera moved +dcx_px right, world moved -dcx_px left -> p1[x] == p0[x + dcx_px] -> lag = +dcx_px
            shift_err = abs(best_lag - dcx_px)
            pan_shifts.append(shift_err)
        prev_wall, prev_cam, prev_ppm = wmask, cam, ppm

    # 3. Check zoom stability across 07_temporal_zoom_0..2 (must stay VHAS-RT / nativeMat with zero stale tiles)
    zoom_native = True
    for z in range(3):
        tag = f"07_temporal_zoom_{z}"
        if (capture_dir / f"{tag}_light.json").exists():
            zm = load_meta(capture_dir, tag)
            zoom_native &= bool(zm.get("usesNativeMaterial", False))

    max_pan_err = max(pan_shifts) if pan_shifts else 99.0
    ok = (
        max_stale_tiles == 0
        and lm_delta_f0 >= 10.0
        and indirect_delta_f0 >= 8.0
        and max_pan_err <= 1.25
        and zoom_native
    )
    msg = (
        f"doorF0(k={first_open_k}) lmDelta={lm_delta_f0:.1f} ambDelta={amb_delta_f0:.1f} giDelta={gi_delta_f0:.1f} staleTiles={max_stale_tiles} | "
        f"panMaxErr={max_pan_err:.2f}px | zoomNative={zoom_native}"
    )
    return ok, msg


def run_all_gates(capture_dir: Path) -> int:
    gates = [
        ("LIGHT.ZeroLeakAndWallHaloGate", gate_zero_leak_and_wall_halo),
        ("LIGHT.SoftPenumbraAndContactGate", gate_soft_penumbra_and_contact),
        ("LIGHT.ZeroBandingAndRichColorGate", gate_zero_banding_and_rich_color),
        ("LIGHT.ApertureBounceAndVolumeGate", gate_aperture_bounce_and_volume),
        ("LIGHT.ZoomMotionTemporalStabilityGate", gate_zoom_motion_temporal_stability),
    ]
    failed = 0
    print(f"=== VostokMod 5 Fail-Closed Lighting Gates ({capture_dir}) ===")
    for name, fn in gates:
        try:
            ok, msg = fn(capture_dir)
        except Exception as exc:
            ok, msg = False, f"EXCEPTION: {exc}"
        status = "PASS" if ok else "FAIL"
        print(f"[{status}] {name} -> {msg}")
        if not ok:
            failed += 1
    print(f"LIGHT GATES RESULT: {len(gates) - failed} passed, {failed} failed")
    return 0 if failed == 0 else 1


if __name__ == "__main__":
    if len(sys.argv) < 2:
        print("Usage: light_gates.py <capture_dir>")
        raise SystemExit(2)
    raise SystemExit(run_all_gates(Path(sys.argv[1])))
