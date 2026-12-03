"""UE2Unity - export.py

Runs inside Unreal Editor (headless commandlet). Exports the selected assets to
FBX and writes manifest.json describing them for the Unity importer.

Input  (env): UE2UNITY_IN  = selection json  {"assets": ["/Game/..."], "includeDependencies": true}
              UE2UNITY_OUT = staging directory (manifest.json + fbx/ are written there)
"""
import hashlib
import json
import os
import re
import time
import traceback

import unreal

SCHEMA_VERSION = 1
AL = unreal.AnimationLibrary
ROOT_MOTION_EPS_CM = 1.0  # root moving less than this => in-place


_LOG = None  # progress file tailed by Unity (the offscreen editor has no usable stdout)


def _write(level, msg):
    if _LOG:
        _LOG.write("%s|%s\n" % (level, msg))
        _LOG.flush()


def log(msg):
    unreal.log("[UE2Unity] " + msg)
    _write("I", msg)


def warn(msg):
    unreal.log_warning("[UE2Unity] " + msg)
    _write("W", msg)


def error(msg):
    unreal.log_error("[UE2Unity] " + msg)
    _write("E", msg)


def class_name(ad):
    return str(ad.asset_class_path.asset_name)


def object_path(pkg):
    """/Game/A/B -> /Game/A/B.B"""
    return pkg + "." + pkg.rsplit("/", 1)[-1]


def source_hash(pkg):
    """Hash of the .uasset on disk, used by Unity for incremental reimport."""
    rel = pkg[len("/Game/"):] if pkg.startswith("/Game/") else pkg.lstrip("/")
    path = os.path.join(unreal.Paths.project_content_dir(), rel + ".uasset")
    path = unreal.Paths.convert_relative_path_to_full(path)
    if not os.path.exists(path):
        return ""
    h = hashlib.md5()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def skeleton_of(ad):
    v = ad.get_tag_value("Skeleton")
    if not v or str(v) == "None":
        return None
    v = str(v)
    s = v.split("'")[1] if "'" in v else v
    return s.rsplit(".", 1)[0]


def fbx_options():
    o = unreal.FbxExportOption()
    o.set_editor_property("ascii", False)
    o.set_editor_property("export_morph_targets", True)
    o.set_editor_property("export_preview_mesh", False)
    o.set_editor_property("map_skeletal_motion_to_root", False)
    o.set_editor_property("force_front_x_axis", False)
    o.set_editor_property("collision", False)
    o.set_editor_property("export_local_time", True)
    o.set_editor_property("level_of_detail", False)
    # Material baking renders the mesh (MeshMergeUtilities) and asserts under -NullRHI.
    try:
        o.set_editor_property("bake_material_inputs", unreal.FbxMaterialBakeMode.DISABLED)
    except Exception:
        pass
    return o


def export_fbx(obj, exporter, filename):
    os.makedirs(os.path.dirname(filename), exist_ok=True)
    task = unreal.AssetExportTask()
    task.set_editor_property("object", obj)
    task.set_editor_property("filename", filename)
    task.set_editor_property("exporter", exporter)
    task.set_editor_property("options", fbx_options())
    task.set_editor_property("automated", True)
    task.set_editor_property("prompt", False)
    task.set_editor_property("replace_identical", True)
    if not unreal.Exporter.run_asset_export_task(task):
        raise RuntimeError("FBX export failed")


def vec(v):
    return [round(v.x, 4), round(v.y, 4), round(v.z, 4)]


def anim_metadata(anim):
    length = AL.get_sequence_length(anim)
    frames = AL.get_num_frames(anim)
    meta = {
        "length": length,
        "frames": frames,
        "fps": round(frames / length, 3) if length > 0 else 30.0,
        "enableRootMotion": bool(anim.get_editor_property("enable_root_motion")),
        "notifies": [],
        "curves": [],
    }
    # Root bone displacement over the clip (UE space, cm).
    try:
        p0 = AL.get_bone_pose_for_time(anim, "root", 0.0, False).translation
        p1 = AL.get_bone_pose_for_time(anim, "root", length, False).translation
        delta = [p1.x - p0.x, p1.y - p0.y, p1.z - p0.z]
        meta["rootDelta"] = [round(d, 3) for d in delta]
        meta["rootMoves"] = any(abs(d) > ROOT_MOTION_EPS_CM for d in delta)
    except Exception as e:
        meta["rootDelta"] = [0, 0, 0]
        meta["rootMoves"] = False
        warn("root pose read failed for %s: %s" % (anim.get_path_name(), e))

    for ev in AL.get_animation_notify_events(anim):
        try:
            name = str(ev.get_editor_property("notify_name"))
            meta["notifies"].append({
                "name": name,
                "time": round(AL.get_anim_notify_event_trigger_time(ev), 5),
                "duration": round(AL.get_anim_notify_event_duration(ev), 5),
            })
        except Exception as e:
            warn("notify read failed: %s" % e)

    try:
        meta["curves"] = [str(c) for c in AL.get_animation_curve_names(anim, unreal.RawCurveTrackTypes.RCT_FLOAT)]
    except Exception:
        pass
    return meta


BLEND_SPACES = ("BlendSpace", "BlendSpace1D")
AIM_OFFSETS = ("AimOffsetBlendSpace", "AimOffsetBlendSpace1D")


def getp(obj, name, default=None):
    try:
        return obj.get_editor_property(name)
    except Exception:
        return default


def obj_pkg(obj):
    """UObject -> '/Game/X/Y' package path."""
    return obj.get_path_name().split(".")[0] if obj else None


def blendspace_metadata(bs, is_1d):
    params = bs.get_editor_property("blend_parameters")
    axes = []
    for i in range(1 if is_1d else 2):
        bp = params[i]
        axes.append({
            "name": str(bp.get_editor_property("display_name")) or ("X" if i == 0 else "Y"),
            "min": bp.get_editor_property("min"),
            "max": bp.get_editor_property("max"),
        })
    samples = []
    for s in bs.get_editor_property("sample_data"):
        anim = s.get_editor_property("animation")
        if anim is None:
            continue
        v = s.get_editor_property("sample_value")
        samples.append({"anim": obj_pkg(anim), "x": v.x, "y": v.y, "rate": s.get_editor_property("rate_scale")})
    return {"axes": axes, "samples": samples}


def montage_metadata(montage, tmp_dir):
    """Segments come from slot tracks; section times are not exposed to Python, so we
    read them from the montage's T3D text export (LinkValue is omitted when 0)."""
    segments = []
    for track in montage.get_editor_property("slot_anim_tracks"):
        for seg in track.get_editor_property("anim_track").get_editor_property("anim_segments"):
            ref = seg.get_editor_property("anim_reference")
            segments.append({
                "slot": str(track.get_editor_property("slot_name")),
                "anim": obj_pkg(ref),
                "start": getp(seg, "start_pos", 0.0),
                "animStart": getp(seg, "anim_start_time", 0.0),
                "animEnd": getp(seg, "anim_end_time", 0.0),
                "rate": getp(seg, "anim_play_rate", 1.0),
            })
    sections = []
    t3d = os.path.join(tmp_dir, "montage.t3d")
    task = unreal.AssetExportTask()
    task.set_editor_property("object", montage)
    task.set_editor_property("filename", t3d)
    task.set_editor_property("automated", True)
    task.set_editor_property("prompt", False)
    if unreal.Exporter.run_asset_export_task(task) and os.path.exists(t3d):
        with open(t3d, encoding="utf-8", errors="replace") as f:
            for line in f:
                line = line.strip()
                if not line.startswith("CompositeSections("):
                    continue
                name = re.search(r'SectionName="([^"]*)"', line)
                link = re.search(r"LinkValue=([-0-9.eE]+)", line)
                nxt = re.search(r'NextSectionName="([^"]*)"', line)
                sections.append({
                    "name": name.group(1) if name else "Section",
                    "time": float(link.group(1)) if link else 0.0,
                    "next": nxt.group(1) if nxt else "",
                })
        os.remove(t3d)
    sections.sort(key=lambda s: s["time"])
    return {"segments": segments, "sections": sections, "length": montage.get_play_length()}


def pick_reference_meshes(registry_assets, skeletons, selected):
    """For each skeleton choose the skeletal mesh that defines its Unity Avatar."""
    by_skel = {}
    for ad in registry_assets:
        if class_name(ad) != "SkeletalMesh":
            continue
        sk = skeleton_of(ad)
        if sk in skeletons:
            by_skel.setdefault(sk, []).append(str(ad.package_name))

    result = {}
    for sk in skeletons:
        cands = by_skel.get(sk, [])
        if not cands:
            continue
        # Prefer a mesh the user selected, then a full (non "_Simple") mesh, then anything.
        chosen = next((c for c in cands if c in selected), None) \
            or next((c for c in sorted(cands) if "simple" not in c.lower()), None) \
            or sorted(cands)[0]
        result[sk] = chosen
    return result


def main():
    in_path = os.environ.get("UE2UNITY_IN")
    out_dir = os.environ.get("UE2UNITY_OUT")
    if not in_path or not out_dir:
        unreal.log_error("[UE2Unity] UE2UNITY_IN / UE2UNITY_OUT not set")
        return
    global _LOG
    os.makedirs(out_dir, exist_ok=True)
    _LOG = open(os.path.join(out_dir, "export.log"), "w", encoding="utf-8")

    with open(in_path, encoding="utf-8") as f:
        sel = json.load(f)
    selected = set(sel.get("assets", []))
    include_deps = sel.get("includeDependencies", True)

    reg = unreal.AssetRegistryHelpers.get_asset_registry()
    reg.wait_for_completion()
    all_assets = reg.get_assets_by_path("/Game", recursive=True)
    by_path = {str(a.package_name): a for a in all_assets}

    # Resolve skeletons + reference meshes for everything selected.
    skeletons = set()
    for p in selected:
        ad = by_path.get(p)
        if ad is None:
            continue
        if class_name(ad) == "Skeleton":
            skeletons.add(p)
        else:
            sk = skeleton_of(ad)
            if sk:
                skeletons.add(sk)
    ref_mesh = pick_reference_meshes(all_assets, skeletons, selected)

    to_export = set(selected)
    if include_deps:
        to_export.update(ref_mesh.values())
        # Animations referenced by selected BlendSpaces / Montages.
        for p in list(selected):
            ad = by_path.get(p)
            if ad is None:
                continue
            c = class_name(ad)
            try:
                if c in BLEND_SPACES:
                    for s in unreal.load_asset(object_path(p)).get_editor_property("sample_data"):
                        a = s.get_editor_property("animation")
                        if a:
                            to_export.add(obj_pkg(a))
                elif c == "AnimMontage":
                    m = unreal.load_asset(object_path(p))
                    for track in m.get_editor_property("slot_anim_tracks"):
                        for seg in track.get_editor_property("anim_track").get_editor_property("anim_segments"):
                            r = seg.get_editor_property("anim_reference")
                            if r:
                                to_export.add(obj_pkg(r))
            except Exception as e:
                warn("dependency scan failed for %s: %s" % (p, e))

    manifest = {
        "version": SCHEMA_VERSION,
        "engine": unreal.SystemLibrary.get_engine_version(),
        "project": unreal.SystemLibrary.get_game_name(),
        "exportedAt": time.strftime("%Y-%m-%dT%H:%M:%S"),
        "skeletons": [{"path": sk, "referenceMesh": ref_mesh.get(sk)} for sk in sorted(skeletons)],
        "assets": [],
    }

    order = {"SkeletalMesh": 0, "AnimSequence": 1, "BlendSpace": 2, "BlendSpace1D": 2, "AnimMontage": 3}
    items = sorted((p for p in to_export if p in by_path), key=lambda p: (order.get(class_name(by_path[p]), 9), p))
    total = len(items)
    t0 = time.time()

    for i, pkg in enumerate(items, 1):
        ad = by_path[pkg]
        cls = class_name(ad)
        entry = {"uePath": pkg, "name": str(ad.asset_name), "type": cls}
        try:
            entry["hash"] = source_hash(pkg)
            rel = pkg[len("/Game/"):] + ".fbx"
            fbx = os.path.join(out_dir, "fbx", rel)

            if cls == "SkeletalMesh":
                obj = unreal.load_asset(object_path(pkg))
                export_fbx(obj, unreal.SkeletalMeshExporterFBX(), fbx)
                entry["file"] = "fbx/" + rel
                entry["skeleton"] = skeleton_of(ad)
                entry["isReferenceMesh"] = ref_mesh.get(entry["skeleton"]) == pkg

            elif cls == "AnimSequence":
                obj = unreal.load_asset(object_path(pkg))
                export_fbx(obj, unreal.AnimSequenceExporterFBX(), fbx)
                entry["file"] = "fbx/" + rel
                entry["skeleton"] = skeleton_of(ad)
                entry["referenceMesh"] = ref_mesh.get(entry["skeleton"])
                entry.update(anim_metadata(obj))

            elif cls in BLEND_SPACES:
                obj = unreal.load_asset(object_path(pkg))
                entry["skeleton"] = skeleton_of(ad)
                entry.update(blendspace_metadata(obj, cls == "BlendSpace1D"))

            elif cls in AIM_OFFSETS:
                entry["status"] = "skipped"
                entry["reason"] = "Aim Offsets are additive mesh-space poses; not supported by Unity Humanoid"

            elif cls == "AnimMontage":
                obj = unreal.load_asset(object_path(pkg))
                entry["skeleton"] = skeleton_of(ad)
                entry.update(montage_metadata(obj, out_dir))

            elif cls == "Skeleton":
                entry["status"] = "skipped"
                entry["reason"] = "represented by its reference mesh"
            else:
                entry["status"] = "skipped"
                entry["reason"] = "type not supported yet"

            entry.setdefault("status", "ok")
        except Exception as e:
            entry["status"] = "error"
            entry["reason"] = str(e)
            error("%s: %s" % (pkg, e))

        manifest["assets"].append(entry)
        log("progress %d/%d %s %s" % (i, total, entry["status"], pkg))

    os.makedirs(out_dir, exist_ok=True)
    with open(os.path.join(out_dir, "manifest.json"), "w", encoding="utf-8") as f:
        json.dump(manifest, f, indent=1)

    ok = sum(1 for a in manifest["assets"] if a["status"] == "ok")
    err = sum(1 for a in manifest["assets"] if a["status"] == "error")
    log("export done: %d ok, %d errors, %d skipped in %.1fs" % (ok, err, total - ok - err, time.time() - t0))


try:
    main()
except Exception:
    error(traceback.format_exc())
finally:
    _write("D", "exit")
    if _LOG:
        _LOG.close()
    # Launched as a full (offscreen) editor: close it when done.
    if os.environ.get("UE2UNITY_QUIT") == "1":
        unreal.SystemLibrary.quit_editor()
