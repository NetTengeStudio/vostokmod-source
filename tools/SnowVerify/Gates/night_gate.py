"""Final-pixel, same-frame pipeline gates. 0 GREEN, 1 observed FAIL, 2 invalid evidence."""
import json
from pathlib import Path
import sys
import numpy as np
from PIL import Image

STAGES = ("03_lightmap_before_sky", "04_lightmap_after_sky", "07_rt_final_before_lightmap",
          "07b_lit_scene_before_atmosphere", "07c_lit_scene_after_atmosphere", "09_postprocess_composed", "10_backbuffer_final")
KEYS = ("native", "resolved", "unlit", "lit", "atmosphere", "composed", "final")
LUMA = np.array([.2126, .7152, .0722])
TIERS = ("High", "Low")


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


class Frame:
    def __init__(self, path, pid, mvid, vehicles, running):
        self.path = path
        sample = read(path/"sample.json")
        st = sample["status"]
        self.world = read(path/"world_slice.json")
        self.clock = self.world["weather"]["clockSec"]
        require(st["mvid"] == mvid and st["pid"] == pid and st["inRound"] and
                st["authority"] and st["snowReady"] and st["submarine"] == "ВОСТОК-10",
                f"{path} wrong runtime")
        require(sample["start"]-.04 <= self.clock <= sample["stop"]+.04, "stale world slice")
        self.aux = read(path/"aux_light.json")
        self.light = read(path/"lights.json")
        probe = read(path/"gpu_probe.json")
        self.cam = self.light["camera"]
        w = self.light["weather"]
        require(self.light["enabled"] and w["lightComposited"] and max(w["skySun"].values()) == 0
                and self.world["weather"]["Snowfall"] == 0 and not self.light["cinematic"]["syncVeil"]
                and self.light["cinematic"]["screenFadeToBlack"] == 0, "night/lighting mismatch")
        require(self.aux["qualityTier"] == path.parent.name and self.cam["Rotation"] == 0
                and self.cam["Zoom"] == 1 and self.cam["Transform"]["M11"] == self.cam["Transform"]["M22"] == 1 and self.light["lightmapScale"] == 1 and
                all(abs(self.cam["Position"][k]-self.aux["camera"][k]) < .1 for k in ("X","Y")),
                "tier, scale or camera mismatch")
        self.size = (self.aux["fullWidth"], self.aux["fullHeight"])
        stages = {s["Name"]: s for s in probe["stages"]}
        for k in STAGES:
            s = stages[k]
            require(not s["IsContentLost"] and (s["Width"],s["Height"]) == self.size,
                    f"invalid stage {k}")
        trucks = [v for v in self.world["vehicles"] if v["prefab"] == "bovc4310"
                  and abs(v["worldX"]-self.cam["Position"]["X"]) < 900]
        require(len(trucks) == vehicles, f"{path} truck count")
        if vehicles:
            self.v = trucks[0]
            require(self.v["dir"] == 1 and self.v["seated"] and self.v["seatIndex"] == 0
                    and self.v["ignitionState"] == ("Running" if running else "Off")
                    and abs(self.v["vx"]) < .05 and abs(self.v["vy"]) < .08, f"{path} truck state")

    def box(self, x, y, left, right, bottom, top):
        t = self.cam["Transform"]
        x0, y0 = x*t["M11"] + t["M41"], -y*t["M22"] + t["M42"]
        x1, x2, y1, y2 = map(round, (x0+left, x0+right, y0-top, y0-bottom))
        require(0 < x1 < x2 < self.size[0] and 0 < y1 < y2 < self.size[1]
                and (x2-x1)*(y2-y1) >= 512, "clipped or empty ROI")
        return (x1,y1,x2,y2)

    def visibility(self, box):
        # 02 is the actual irradiance input in this fullStages frame, in its own grid.
        window = self.aux["lightWindow"]
        with Image.open(self.path/"02_skylight_illumination.png") as im:
            require(im.size == (self.aux["illumWidth"],self.aux["illumHeight"]), "visibility scale")
            bounds = [round((p/self.size[j%2]*window["XY"[j%2]]+window["ZW"[j%2]])*im.size[j%2])
                      for j,p in enumerate(box)]
            x0,y0,x1,y1 = bounds
            require(0 <= x0 < x1 <= im.width and 0 <= y0 < y1 <= im.height and
                    (x1-x0)*(y1-y0) >= 120, "invalid sky footprint")
            return float(np.median(np.asarray(im.crop(bounds).convert("RGB"))[:,:,0]))

    def pixels(self, areas):
        data = {a:{} for a in areas}
        for key, stage in zip(KEYS, STAGES):
            with Image.open(self.path/(stage+".png")) as im:
                require(im.size == self.size, "stage size changed")
                for name, box in areas.items():
                    data[name][key] = np.asarray(im.crop(box).convert("RGB"), dtype=float)
        return data


def series(root, site, tier, phases):
    start = read(root/(site+"_start.json"))
    mvid = read(root/"hashes.json")["mvid"]
    fs = [Frame(root/site/tier/k, start["pid"], mvid, int(k!="empty"), k.endswith("on"))
          for k in phases]
    first = fs[0]
    ref = fs[1].v
    for a,b in zip(fs, fs[1:]):
        require(b.clock > a.clock and all(
                    abs(b.cam["Transform"][k]-first.cam["Transform"][k]) <= .02
                    for k in ("M41","M42"))
                and b.size == first.size, "unordered/moving camera")
        require(max(abs(first.light["weather"]["skyAmbient"][k] - b.light["weather"]["skyAmbient"][k])
                    for k in "RGB") < .006, "ambient changed")
    for f in fs:
        if hasattr(f,"v"):
            require(f.v["id"] == ref["id"] and abs(f.v["worldX"]-ref["worldX"]) < 2
                    and abs(f.v["worldY"]-ref["worldY"]) < 2, "truck moved")
    return fs


def median(data, stage):
    return float(np.median(data[stage] @ LUMA))


def delta(a,b,k):
    return (b[k]-a[k]) @ LUMA


def verify_snow(f, name, scene, box):
    samples = [s for s in read(f.path/(name+".json")) if s["chain"] == scene["deck"]["chainId"]]
    require(len(samples) >= 10, "missing deck profile")
    t = f.cam["Transform"]
    lo, hi = box[0]-t["M41"], box[2]-t["M41"]
    frame = scene["frame"]
    xs = np.asarray([frame["X"]+100*s["x"] for s in samples])
    order = np.argsort(xs)
    require(min(xs) <= lo < hi <= max(xs) and max(np.diff(xs[order])) < 6, "profile gap")
    for i in order:
        if lo-5 <= xs[i] <= hi+5:
            s = samples[i]
            ground = t["M42"]-frame["Y"]-100*s["y"]
            require(ground-100*min(s["hFront"],s["hBack"])+5 < box[1] and box[3] < ground-5,
                    "ROI outside snow")


def flat(root,tier,check):
    fs = series(root,"flat",tier,("empty","off","on","return"))
    scene = read(root/"scene.json")
    ref = fs[1]
    x,y = ref.v["worldX"],scene["y"]
    require(abs(x-scene["x"]) < 3 and abs(ref.v["snowBaseY"]-scene["deck"]["groundY"]) < .05,
            "truck not on deck")
    areas = {"belly":ref.box(x,y,-137,7,13,31), "beam":ref.box(x,y,-700,-565,13,31),
             "sky":ref.box(x,y,-315,325,385,438)}
    print(tier,"flat",areas)
    for f in fs:
        for name in ("beam","belly"):
            verify_snow(f,name,scene,areas[name])
    visibility = [f.visibility(areas["belly"]) for f in fs]
    require(visibility[0] >= 220, "baseline is not exposed")
    check(max(visibility[1:]) <= .5*visibility[0], "belly sky R worst / empty",
          max(visibility[1:]),visibility[0])
    data = [f.pixels(areas) for f in fs]
    for name in ("beam","belly"):
        roi = [d[name] for d in data]
        require(45 < median(roi[0],"final") < 115 and median(roi[0],"unlit") > 120,
                "invalid empty snow reference")
        for f,p in zip(fs,roi):
            tag = f.path.name+" "+name
            error = np.abs(p["lit"] - np.minimum(255,2*p["unlit"]*p["resolved"]/255))
            check(float(np.quantile(error,.99)) <= 3, tag+" native multiply p99", np.quantile(error,.99))
            check(np.max(np.abs(p["final"]-p["composed"])) <= 2, tag+" no HUD", np.max(np.abs(p["final"]-p["composed"])))
    empty,off,on,back = [d["belly"] for d in data]
    for k in ("resolved","lit","composed","final"):
        control = median(empty,k)
        worst = max(median(v,k) for v in (off,on,back))
        check(worst <= .65*control and (k!="final" or worst < 46),
              f"belly {k} worst / empty", worst,control)
    _,off,on,back = [d["beam"] for d in data]
    for k in ("native","resolved","lit","composed","final"):
        gain = np.minimum(delta(off,on,k),delta(back,on,k))
        threshold = 16 if k in ("native","resolved") else 24
        check(np.median(gain) >= threshold and np.mean(gain >= threshold/2) >= .9,
              f"beam {k} median / coverage",np.median(gain),np.mean(gain >= threshold/2))
        check(np.quantile(abs(delta(off,back,k)),.99) <= 3, "switch-off "+k, np.quantile(abs(delta(off,back,k)),.99))
    check(np.quantile(on["final"] @ LUMA,.99) < 245, "beam unclipped",np.quantile(on["final"] @ LUMA,.99))
    _,a,b,c = [d["sky"] for d in data]
    for f in fs[1:]:
        w = f.world["weather"]
        require(w["Temperature"] < -25 and w["Cloud"] < .1 and
                w["windX"] == w["windY"] == w["Drifting"] == 0,
                "sky control requires cold, clear, still air")
    for tag,control in (("off",a),("return",c)):
        dark(control,b,"sky",check,tag)


def crystal_gain(a,b):
    # In this clear sky the smooth fog adds at most 2 codes. At zoom 1 the
    # weather.fx crystal radius is 1.25 px. Reject extended patches, including
    # any connected run larger than 3 px, even if its centre looks like a flash.
    air = b["atmosphere"] - b["lit"]
    bright = air.max(axis=2) > 2
    padded = np.pad(bright,3)
    compact = np.zeros_like(bright)
    for y,x in zip(*np.nonzero(bright)):
        rows,cols = np.nonzero(padded[y:y+7,x:x+7])
        compact[y,x] = np.ptp(rows) <= 2 and np.ptp(cols) <= 2
    jump = air - (a["atmosphere"] - a["lit"])
    return np.where(compact[:,:,None], np.maximum(jump,0), 0)


def dark(a,b,label,check,tag="off"):
    sky = label == "sky"
    if sky:
        def expected(p):
            return np.rint(np.minimum(255,2*p["unlit"]*a["resolved"]/255))
        background = expected(b)-expected(a)
        clean = np.ones(background.shape[:2], dtype=bool)
        gain = crystal_gain(a,b)
    for k in ("native","resolved","lit","composed","final"):
        diff = b[k]-a[k]
        limit = {"native":0, "resolved":1, "lit":2, "composed":3, "final":3}[k]
        if sky and k not in ("native","resolved"):
            diff -= background
        if sky and k in ("composed","final"):
            # Only compensate positive, compact 07c-07b changes on clean inputs.
            # Independently test the entire downstream path even under a flash.
            raw = np.count_nonzero(diff.max(2)>limit)
            diff -= np.where(clean[:,:,None],gain,0)
            downstream = (b[k]-b["atmosphere"])-(a[k]-a["atmosphere"])
            diff = np.maximum(diff,downstream)
            print("DIAG sky vs",tag,k,"before crystal correction",raw,
                  "post-07c excess",np.count_nonzero(downstream.max(2)>limit))
        elif sky:
            clean &= diff.max(2) <= limit
        count = np.count_nonzero(np.max(diff,axis=2) > limit)
        check(count == 0, f"{label} vs {tag} {k} excess pixels", count)


def wall(root,tier,check):
    fs = series(root,"wall",tier,("closed_off","closed_on","open_on","open_off"))
    door = read(root/"door.json")
    x,y = door["worldX"],door["worldY"]
    ref = fs[0]
    require(560 < ref.v["worldX"]-x < 590 and -98 < ref.v["worldY"]-y < -77,
            "truck misaligned with door")
    areas = {"behind":ref.box(x,y,-100,-32,-112,-72),"front":ref.box(x,y,52,120,-91,-64)}
    print(tier,"wall",areas)
    for i,f in enumerate(fs):
        d = next(q for q in f.aux["doors"] if q["id"] == door["itemId"])
        require(not d["isHorizontal"] and d["openState"] == int(i>=2), "door state")
        with Image.open(f.path/"aux_material.png") as im:
            require(im.size == f.size, "material grid scale")
            mat = np.asarray(im.convert("RGB"))
            x0,y0,x1,y1 = areas["behind"]
            mid = round(x+f.cam["Transform"]["M41"])
            require(np.all(mat[y0:y1,x0:x1,1] > 127) and np.all(mat[y0:y1,x0:x1,0] < 128)
                    and np.all((mat[y0:y1,mid-5:mid+5,0] >= 128) == (i<2)), "barrier geometry")
    off,on,opened,control = [f.pixels(areas) for f in fs]
    dark(off["behind"],on["behind"],"closed",check)
    for k in ("native","resolved","lit","composed","final"):
        for label,a,b,area in (("incident",off,on,"front"),("open",control,opened,"behind")):
            gain = np.median(delta(a[area],b[area],k))
            check(gain >= (12 if k in ("native","resolved") else 6), label+" "+k+" gain",gain)


def main(root):
    failures = []
    errors = []
    for tier in TIERS:
        for test in (flat,wall):
            def check(ok,name,*numbers):
                line = f"{tier} {test.__name__} {name} " + " ".join(f"{n:.3f}" for n in numbers)
                if not ok:
                    failures.append(line)
                print("PASS" if ok else "FAIL",line)
            try:
                test(root,tier,check)
            except Exception as exc:
                errors.append(f"{tier} {test.__name__} {type(exc).__name__} {exc}")
                print("BLOCKER",errors[-1])
    print("RESULT",len(failures),"failed,",len(errors),"invalid fixtures")
    return 2 if errors else int(bool(failures))


if __name__ == "__main__":
    sys.exit(main(Path(sys.argv[1])))
