#!/usr/bin/env python3
"""Read-only Barotrauma capture diagnostic. Never issues a gameplay/release verdict."""
import argparse
import hashlib
import json
import sys
import uuid
from pathlib import Path

import numpy as np
from PIL import Image

SKY0 = '02a_background_before_sky'
SKY1 = '02b_background_after_sky'
MASK = '02m_screen_material'
POWER = '02h_local_power'
FOG0 = '07b_lit_scene_before_atmosphere'
FOG1 = '07c_lit_scene_after_atmosphere'
FINAL = '10_backbuffer_final'
STAGES = (SKY0, SKY1, MASK, POWER, FOG0, FOG1, '08_rt_final_after_lightmap_and_los',
          '09_postprocess_composed', FINAL)
LUMA = np.array([.2126, .7152, .0722], dtype=np.float32)


def require(value, reason):
    if not value:
        raise ValueError(reason)


def digest(path):
    with open(path, 'rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest().upper()


def pin(game, client, package, backend):
    hashes = {}
    for name in ('sky', 'skylight', 'snow', 'weather'):
        key = f'Shaders/{name}_{backend}.mgfxo'
        with (package / key).open('rb') as f:
            header = f.read(14)
        require(len(header) == 14 and header[:6] == b'MGFX\x08' + bytes([int(backend == 'dx11')]),
                f'{key}: expected MGFX v8 for {backend}')
        hashes[key] = digest(package / key)
    return dict(backend=backend, gameSha256=digest(game), clientSha256=digest(client),
                shaderLoaderSha256=hashes)


def png(path):
    with Image.open(path) as im:
        require(im.format == 'PNG' and im.mode == 'RGBA', f'{path.name}: expected lossless RGBA8')
        return np.asarray(im).copy()


def read_frame(directory, pins):
    summary = json.loads((directory / 'gpu_probe.json').read_text(encoding='utf-8-sig'))
    c = summary['capture']
    require(c['source'] == 'Barotrauma.DrawMap/SNOW_RD' and c['schema'] == 1, 'not a live probe manifest')
    require(c['gameVersion'] == '1.15.40.0', 'wrong game version')
    for key in ('session', 'gameMvid', 'clientMvid'):
        require(uuid.UUID(c[key]).int != 0, f'invalid {key}')
    require(c['inRound'] is True and c['hostRunning'] is True and c['paused'] is True
            and c['guiBlocked'] is False, 'requires in-round, paused, unobstructed capture')
    ov = summary['overlays']
    require(ov['overlayActive'] is False and ov['crewOwnsWorld'] is False and ov['opticsThermal'] is False
            and ov['opticsMode'] == 0 and ov['screenFadeToBlack'] <= .001 and ov['blinkDarkness'] <= .001,
            'optics, cinematic/crew screen, fade or blink would confound comparison')
    require(c['map'] and int(c['frame']) > 0 and int(c['admittedUpdate']) > 0, 'missing scene clock')
    require(c['backend'] in ('opengl', 'dx11') and pins['backend'] == c['backend'], 'wrong backend')
    for key in ('gameSha256', 'clientSha256'):
        value = bytes.fromhex(c[key])
        require(len(value) == 32 and c[key].upper() == pins[key].upper(), f'wrong {key}')
    for name in ('sky', 'skylight', 'snow', 'weather'):
        key = f'Shaders/{name}_{c["backend"]}.mgfxo'
        value = c['shaderLoaderSha256'][key]
        require(len(bytes.fromhex(value)) == 32 and value.upper() == pins['shaderLoaderSha256'][key].upper(),
                f'wrong loaded shader: {key}')
    screen = np.array(c['screen'], float)
    require(screen.shape == (2,) and np.all(screen >= 64), 'not a 2-D scene')
    basis(c)
    data = {}
    for key in STAGES:
        rows = [s for s in summary['stages'] if s['Name'] == key]
        require(len(rows) == 1, f'{key}: missing or duplicate stage')
        stage = rows[0]
        require(stage['IsContentLost'] is False, f'{key}: lost render target')
        is_half = stage['Format'] == 'HalfVector4'
        require(is_half if key == POWER else stage['Format'] == 'Color', f'{key}: wrong format')
        path = directory / (key + ('.rgba16f' if is_half else '.png'))
        require(digest(path) == stage['FileSha256'], f'{key}: stale/invalid pixel data')
        w, h = stage['Width'], stage['Height']
        require(min(w, h) >= 32, f'{key}: insufficient 2-D resolution')
        if is_half:
            require(path.stat().st_size == w*h*8, f'{key}: wrong RGBA16F size')
            require(np.isfinite(np.memmap(path, dtype='<f2', mode='r')).all(), f'{key}: nonfinite HDR')
            continue
        v = png(path)
        require(v.shape == (h, w, 4), f'{key}: wrong dimensions')
        if key != MASK:
            require((w, h) == tuple(screen), f'{key}: expected full-window scene')
        data[key] = v
    return c, data


def basis(c):
    b = np.array(c['basis'], float)
    require(b.shape == (8,) and np.isfinite(b).all(), 'missing camera affine')
    m = np.stack((b[4:6], b[6:]), axis=1)/100
    require(abs(np.linalg.det(m)) > 1e-8, 'singular camera transform')
    return b[:2], b[2:4], m


def warp(ca, cb):
    # Map full-resolution pixel-centre coordinates A -> world -> B.
    aw, ap, ma = basis(ca)
    bw, bp, mb = basis(cb)
    m = mb @ np.linalg.inv(ma)
    return m, bp + mb @ (aw-bw) - m @ ap


def rect(spec, w, h):
    x, y, x1, y1 = [float(v) for v in spec.split(',')]
    require(0 <= x < x1 <= 1 and 0 <= y < y1 <= 1, 'ROI is x0,y0,x1,y1 in [0,1]')
    x0, y0, x1, y1 = int(x*w), int(y*h), int(x1*w), int(y1*h)
    require(x1-x0 >= 16 and y1-y0 >= 16, 'ROI too small; need 16x16 native pixels')
    return x0, y0, x1, y1


def crop(im, box):
    x, y, x1, y1 = box
    return im[y:y1, x:x1]


def luma(im):
    return im[..., :3].astype(np.float32) @ LUMA


def axis_run(d, threshold=8):
    # Longest same-sign jump at a fixed column over adjacent rows.
    best = (0, 0, 0)
    for sign in (-1, 1):
        run = np.zeros(d.shape[1], dtype=int)
        for y, row in enumerate(d):
            run = (run + 1) * (sign*row >= threshold)
            x = int(np.argmax(run))
            if run[x] > best[0]:
                best = (int(run[x]), x+1, y-int(run[x])+1)
    return best


def signal(field):
    require(field.ndim == 2 and min(field.shape) >= 16, 'no 2-D neighborhood')
    v = axis_run(np.diff(field, axis=1))
    h, y, x = axis_run(np.diff(field, axis=0).T)
    core = field[1:-1, 1:-1]
    hp = core - (field[1:-1, :-2]+field[1:-1, 2:]+field[:-2, 1:-1]+field[2:, 1:-1])*.25
    # Distinguish a soft central lift from high frequency energy and straight-line seams.
    yy, xx = np.ogrid[-1:1:field.shape[0]*1j, -1:1:field.shape[1]*1j]
    radius = yy*yy + xx*xx
    return dict(vertical=v, horizontal=(h, x, y), highpassRms=float(np.mean(hp**2)**.5),
                centreMinusRing=float(np.median(field[radius < .09])-np.median(field[(radius>.49)&(radius<.81)])),
                lumaP10P90=np.percentile(field, [10,90]).tolist())


def mask_alignment(a, b, ca, cb):
    m, t = warp(ca, cb)
    sa, sb = np.array(ca['screen']), np.array(cb['screen'])
    ha, wa = a.shape[:2]
    hb, wb = b.shape[:2]
    y, x = np.indices((ha, wa), dtype=float)
    axy = np.stack(((x+.5)*sa[0]/wa, (y+.5)*sa[1]/ha))
    uv = (m @ axy.reshape(2,-1) + t[:,None])*np.array([[wb/sb[0]], [hb/sb[1]]])
    ij = np.floor(uv).astype(np.int64)
    xx, yy = ij
    valid = (xx>=0)&(xx<wb)&(yy>=0)&(yy<hb)
    require(valid.mean() >= .35, 'insufficient shared mask coverage')
    # Wall and room bits are actual rasterized structure. No pass on a blank mask.
    aa = a[:, :, :2].reshape(-1,2)[valid] >= 128
    bb = b[yy[valid], xx[valid], :2] >= 128
    occupancy = np.any(aa, axis=1).mean()
    require(.01 <= occupancy <= .99, 'no structured geometry in mask overlap')
    return dict(error=float((aa != bb).any(axis=1).mean()), overlap=float(valid.mean()))


def compare(a, b, pins, motion, roi):
    ca, da = read_frame(a, pins)
    cb, db = read_frame(b, pins)
    for key in ('session', 'gameMvid', 'clientMvid', 'roundEpoch', 'map', 'admittedUpdate', 'snowVerifiedTick'):
        require(ca[key] == cb[key], f'{key} changed; not a controlled frozen scene')
    require(ca['frame'] < cb['frame'], 'not two distinct ordered DrawMap frames')
    m,t = warp(ca,cb)
    centre = np.asarray(ca['screen'])/2
    displacement = np.linalg.norm(m@centre+t-np.asarray(cb['screen'])/2)
    scale = np.sqrt(abs(np.linalg.det(m)))
    if motion == 'locked':
        require(np.allclose(m,np.eye(2),atol=.0002) and displacement <= .25 and ca['screen']==cb['screen'],
                'locked test requires same viewport and camera')
    elif motion == 'pan':
        require(np.allclose(m,np.eye(2),atol=.0002) and displacement >= 4, 'pan requires translation without zoom')
    else:
        require(abs(scale-1) >= .05, 'zoom requires >=5% changed magnification')
    geom = mask_alignment(da[MASK],db[MASK],ca,cb)
    ax,ay,ax1,ay1 = rect(roi,*ca['screen'])
    # Do NOT interpolate/luma-smooth before the seam test. Crop corresponding world ROI in both native rasters.
    require(abs(m[0,1]) < .001 and abs(m[1,0]) < .001 and min(m[0,0],m[1,1])>0,
            'rotated/reflected comparison requires oriented ROI')
    corners = np.rint(np.array([[ax,ay],[ax1,ay1]]) @ m.T+t).astype(int)
    (bx,by),(bx1,by1) = corners.tolist()
    require(0<=bx<bx1<=cb['screen'][0] and 0<=by<by1<=cb['screen'][1], 'ROI outside B')
    findings = []
    metrics = {}
    for label, buf, box in [('A',da,(ax,ay,ax1,ay1)),('B',db,(bx,by,bx1,by1))]:
        for layer, s0, s1 in [('sky',SKY0,SKY1),('fog',FOG0,FOG1),
                              ('LOS-and-foreground',FOG1,'08_rt_final_after_lightmap_and_los'),
                              ('post','08_rt_final_after_lightmap_and_los','09_postprocess_composed'),
                              ('late','09_postprocess_composed',FINAL)]:
            f = luma(crop(buf[s1],box))-luma(crop(buf[s0],box))
            sig = signal(f)
            metrics[label+':'+layer] = sig
            if max(sig['vertical'][0],sig['horizontal'][0]) >= 12:
                findings.append(label+':'+layer+': coherent axis seam in selected clear-air ROI')
        final = signal(luma(crop(buf[FINAL],box)))
        metrics[label+':final'] = final
        if max(final['vertical'][0],final['horizontal'][0]) >= 12:
            findings.append(label+':final: coherent axis seam in selected clear-air ROI')
    if geom['error'] > (.001 if motion=='locked' else .025):
        findings.append('world-aligned wall/room mask unstable')
    return dict(status='REVIEW_FINDINGS' if findings else 'PAIR_WITHIN_DIAGNOSTIC_LIMITS',
                liveFixVerified=False, motion=motion, mask=geom, stages=metrics, findings=findings)


def main(args=None):
    cli = argparse.ArgumentParser(description=__doc__)
    sub = cli.add_subparsers(dest='cmd', required=True)
    p=sub.add_parser('pin',help='Use independent trusted build outputs, not captures')
    for key in ('game','client','package'):
        p.add_argument('--'+key,type=Path,required=True)
    p.add_argument('--backend',choices=['opengl','dx11'],required=True)
    p=sub.add_parser('inspect',help='Unattributed PNG; signal diagnostics only')
    p.add_argument('png',type=Path); p.add_argument('--roi',required=True)
    p.add_argument('--reference-roi',help='Optional background region for subject/background contrast')
    p=sub.add_parser('pair',help='Require fully stamped, identically pinned live captures')
    p.add_argument('a',type=Path); p.add_argument('b',type=Path); p.add_argument('--pins',type=Path,required=True)
    p.add_argument('--motion',choices=['locked','pan','zoom'],required=True); p.add_argument('--roi',required=True)
    o = cli.parse_args(args)
    try:
        if o.cmd == 'pin':
            result = pin(o.game,o.client,o.package,o.backend)
        elif o.cmd == 'inspect':
            with Image.open(o.png) as im:
                require(im.format == 'PNG','expected PNG')
                pix = luma(np.asarray(im.convert('RGB')))
            field=crop(pix,rect(o.roi,*pix.shape[::-1]))
            result=dict(status='UNATTRIBUTED_IMAGE', sha256=digest(o.png), liveFixVerified=False, metrics=signal(field))
            if o.reference_roi:
                ref=crop(pix,rect(o.reference_roi,*pix.shape[::-1]))
                result['medianSubjectMinusBackgroundCodeValues']=float(np.median(field)-np.median(ref))
        else:
            result = compare(o.a,o.b,json.loads(o.pins.read_text(encoding='utf-8-sig')),o.motion,o.roi)
        print(json.dumps(result,indent=2,allow_nan=False))
        return 2 if result.get('findings') else 0
    except (ValueError, KeyError, TypeError, OSError, IndexError, np.linalg.LinAlgError) as err:
        print(json.dumps(dict(status='BLOCKED', liveFixVerified=False, reason=str(err))),file=sys.stderr)
        return 3


if __name__ == '__main__':
    sys.exit(main())
