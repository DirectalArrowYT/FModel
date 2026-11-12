#!/usr/bin/env python3
"""Turn an fmcli-exported UE LevelSequence (<name>_cam.json) into a plain camera animation.

Reads the CineCameraActor's transform track and the CameraComponent's float tracks (focal length,
aperture, focus) and writes <name>.camera.json next to it:
  keys     the channel keyframes exactly as stored (seconds, value, interp mode, tangents)
  frames   the same channels resampled every frame at the sequence display rate, UE units (cm, degrees)
  cuts     camera cut sections (spawned cameras only; others are gameplay/character-bound)
  spawns   spawnable actors in the sequence (sky blueprints etc.) with their spawn ranges
Needs the CUE4Parse old-version MovieSceneFloatValue fix (values decode as tagged structs before UE 4.22).

Usage: ue-sequencer-camera.py <dir or *_cam.json> ...
Tick resolution defaults to 60000 (the OJ2 sequences key every 1000 ticks = one frame at 60 fps); override with --tick.
"""
import argparse, json, math, re, sys
from pathlib import Path


def chan(props, name):
    sf = (props.get(name) or {}).get("StructFallback") or {}
    times = [t["Value"] for t in sf.get("Times", [])]
    vals = sf.get("Values", [])
    return times, vals, sf.get("DefaultValue"), sf.get("bHasDefaultValue")


def evaluate(times, vals, default, t, tick):
    """Value at tick time t. Cubic keys use Hermite with UE tangents (units/second)."""
    if not times:
        return default if default is not None else 0.0
    if t <= times[0]:
        return vals[0]["Value"]
    if t >= times[-1]:
        return vals[-1]["Value"]
    lo, hi = 0, len(times) - 1
    while hi - lo > 1:
        mid = (lo + hi) // 2
        if times[mid] <= t:
            lo = mid
        else:
            hi = mid
    k0, k1 = vals[lo], vals[hi]
    mode = k0.get("InterpMode", "RCIM_Linear")
    if mode == "RCIM_Constant":
        return k0["Value"]
    dt = (times[hi] - times[lo]) / tick
    u = (t - times[lo]) / (times[hi] - times[lo])
    if mode == "RCIM_Linear":
        return k0["Value"] + (k1["Value"] - k0["Value"]) * u
    m0 = k0["Tangent"]["LeaveTangent"] * dt
    m1 = k1["Tangent"]["ArriveTangent"] * dt
    u2, u3 = u * u, u * u * u
    return ((2 * u3 - 3 * u2 + 1) * k0["Value"] + (u3 - 2 * u2 + u) * m0
            + (-2 * u3 + 3 * u2) * k1["Value"] + (u3 - u2) * m1)


def keys_out(times, vals, tick):
    return [{"t": round(t / tick, 6), "v": v["Value"], "interp": v.get("InterpMode"), "tangent_mode": v.get("TangentMode"),
             "arrive": v["Tangent"]["ArriveTangent"], "leave": v["Tangent"]["LeaveTangent"]} for t, v in zip(times, vals)]


def convert(path, tick):
    d = json.loads(path.read_text())
    by_name = {}
    for e in d:
        if e.get("Name"):
            by_name.setdefault(e["Name"], []).append(e)

    def export_of(ref):
        """ref is a {'ObjectName': "Type'Pkg:Path.Name'"} dict; sections/tracks are found by their Name and outer track."""
        n = ref["ObjectName"].split("'")[1].split(".")[-1].split(":")[-1]
        cands = by_name.get(n, [])
        full = ref["ObjectName"].split("'")[1].split(":", 1)[1]
        for c in cands:
            outer = (c.get("Outer") or {}).get("ObjectName", "")
            if outer.split("'")[-2:-1] and full.rsplit(".", 1)[0] in outer.split("'")[1] + "":
                return c
        return cands[0] if cands else None

    ms = next(e for e in d if e["Type"] == "MovieScene")["Properties"]
    rng = ms["PlaybackRange"]["Value"]
    end = rng["UpperBound"]["Value"]["Value"]
    rate = ms.get("DisplayRate", {}).get("Numerator", 60)
    out = {"sequence": path.stem, "tick_resolution": tick, "display_rate": rate, "duration_s": round(end / tick, 4),
           "units": "UE centimetres, degrees (rotation = roll,pitch,yaw); engine axes are left-handed, Z up"}

    cams, spawns = [], []
    for b in ms.get("ObjectBindings", []):
        name = b["BindingName"]
        tracks = [export_of(t) for t in b["Tracks"]]
        tracks = [t for t in tracks if t]
        kinds = {t["Type"] for t in tracks}
        spawn_secs = []
        for t in tracks:
            if t["Type"] == "MovieSceneSpawnTrack":
                for s in t["Properties"].get("Sections", []):
                    se = export_of(s)
                    if se:
                        r = se["Properties"].get("SectionRange", {}).get("Value", {})
                        spawn_secs.append({"from_s": round((r.get("LowerBound", {}).get("Value", {}).get("Value", 0)) / tick, 4),
                                           "to_s": round((r.get("UpperBound", {}).get("Value", {}).get("Value", end)) / tick, 4)})
        if "CineCameraActor" in name or name.startswith("CameraComponent"):
            cams.append((name, tracks))
        elif spawn_secs or kinds:
            spawns.append({"name": name, "tracks": sorted(kinds), "spawn": spawn_secs})
    out["spawns"] = spawns

    # camera: the actor's transform track plus the component's float tracks
    cam = {"actor": None, "channels": {}, "keys": {}}
    chans = {}
    for name, tracks in cams:
        for t in tracks:
            if t["Type"] == "MovieScene3DTransformTrack":
                cam["actor"] = name
                for s in t["Properties"].get("Sections", []):
                    se = export_of(s)
                    p = se["Properties"]
                    for label, key in (("x", "Translation"), ("y", "Translation[1]"), ("z", "Translation[2]"),
                                       ("roll", "Rotation"), ("pitch", "Rotation[1]"), ("yaw", "Rotation[2]")):
                        chans[label] = chan(p, key)
            elif t["Type"] == "MovieSceneFloatTrack":
                se = export_of(t["Properties"]["Sections"][0])
                chans[t["Properties"]["PropertyName"]] = chan(se["Properties"], "FloatCurve") if "FloatCurve" in se["Properties"] else chan(se["Properties"], "Channel")
    for label, (times, vals, default, has) in chans.items():
        cam["keys"][label] = keys_out(times, vals, tick) if times else {"constant": default}
    cc = next((e for e in d if e["Type"] == "CineCameraComponent"), None)
    if cc:
        p = cc["Properties"]
        cam["component"] = {k: p[k] for k in ("FieldOfView", "AspectRatio", "Filmback", "CurrentFocalLength", "CurrentAperture") if k in p}

    step = tick // rate
    frames = []
    for t in range(0, end + 1, step):
        f = {"t": round(t / tick, 6)}
        for label, (times, vals, default, has) in chans.items():
            f[label] = round(evaluate(times, vals, default, t, tick), 5)
        frames.append(f)
    cam["frames"] = frames
    out["camera"] = cam

    cuts = next((e for e in d if e["Type"] == "MovieSceneCameraCutSection"), None)
    if cuts:
        out["cut_section"] = cuts["Properties"].get("SectionRange")
    dest = path.with_name(path.stem + ".camera.json")
    dest.write_text(json.dumps(out, indent=1))
    print(f"{dest}: {len(frames)} frames, {len(chans)} channels, {out['duration_s']}s")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("paths", nargs="+")
    ap.add_argument("--tick", type=int, default=60000)
    a = ap.parse_args()
    for p in a.paths:
        p = Path(p)
        for f in sorted(p.glob("*_cam.json")) if p.is_dir() else [p]:
            convert(f, a.tick)


if __name__ == "__main__":
    main()
