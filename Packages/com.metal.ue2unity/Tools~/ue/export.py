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

import sys as _sys
_sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import cascade   # Cascade T3D -> JSON (no Unreal dependency)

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


def fbx_options(static=False):
    o = unreal.FbxExportOption()
    o.set_editor_property("ascii", False)
    o.set_editor_property("export_morph_targets", True)
    o.set_editor_property("export_preview_mesh", False)
    o.set_editor_property("map_skeletal_motion_to_root", False)
    o.set_editor_property("force_front_x_axis", False)
    # Static meshes: simple collision as UCX_ nodes and LODs as an FbxLODGroup (Unity builds a LODGroup).
    o.set_editor_property("collision", static)
    o.set_editor_property("export_local_time", True)
    o.set_editor_property("level_of_detail", static)
    # Material baking renders the mesh (MeshMergeUtilities) and asserts under -NullRHI.
    try:
        o.set_editor_property("bake_material_inputs", unreal.FbxMaterialBakeMode.DISABLED)
    except Exception:
        pass
    return o


def export_fbx(obj, exporter, filename, static=False):
    os.makedirs(os.path.dirname(filename), exist_ok=True)
    task = unreal.AssetExportTask()
    task.set_editor_property("object", obj)
    task.set_editor_property("filename", filename)
    task.set_editor_property("exporter", exporter)
    task.set_editor_property("options", fbx_options(static))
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
    # Float curve keys (seconds, value): gameplay curves such as Enable_HandIK_L or Extract_Root-Loc_X.
    # List of {name, times, values}: Unity's JsonUtility reads neither dictionaries nor nested lists.
    keys = []
    for c in meta.get("curves", []):
        try:
            times, values = AL.get_float_keys(anim, c)
            keys.append({"name": c, "times": [round(t, 5) for t in times], "values": [round(v, 5) for v in values]})
        except Exception as e:
            warn("curve keys failed for %s %s: %s" % (anim.get_path_name(), c, e))
    if keys:
        meta["curveKeys"] = keys
    return meta


CURVE_SAMPLES = 48


def _sampled_track(fn, t0, t1, n=CURVE_SAMPLES):
    """Keys sampled from fn(t) with central-difference tangents. Unreal's Python does not expose FRichCurve keys
    (UCurveFloat.FloatCurve / UCurveVector.FloatCurves are not reflected for scripting), so curves are evaluated."""
    if t1 <= t0:
        t1 = t0 + 1.0
    ts = [t0 + (t1 - t0) * i / (n - 1) for i in range(n)]
    vs = [fn(t) for t in ts]
    keys = []
    for i, (t, v) in enumerate(zip(ts, vs)):
        j0, j1 = max(0, i - 1), min(n - 1, i + 1)
        slope = (vs[j1] - vs[j0]) / (ts[j1] - ts[j0]) if ts[j1] > ts[j0] else 0.0
        keys.append({"t": round(t, 5), "v": round(v, 5), "in": round(slope, 5), "out": round(slope, 5), "interp": "RCIM_Cubic"})
    return {"keys": keys}


def curve_asset_metadata(obj, cls):
    """CurveFloat / CurveVector / CurveLinearColor assets: one sampled track per channel (Unity rebuilds AnimationCurves)."""
    t0, t1 = obj.get_time_range()
    if cls == "CurveFloat":
        tracks = [_sampled_track(lambda t: obj.get_float_value(t), t0, t1)]
    elif cls == "CurveVector":
        tracks = [_sampled_track(lambda t, a=a: getattr(obj.get_vector_value(t), a), t0, t1) for a in ("x", "y", "z")]
    else:
        tracks = [_sampled_track(lambda t, a=a: getattr(obj.get_linear_color_value(t), a), t0, t1) for a in ("r", "g", "b", "a")]
    return {"curveTracks": tracks, "timeRange": [round(t0, 5), round(t1, 5)]}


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


MEL = unreal.MaterialEditingLibrary
LEVELS = {}   # world package -> level_metadata()
CASCADE = {}  # particle system package -> cascade.convert() of its T3D
MESH_TYPES = ("StaticMesh", "SkeletalMesh")
MATERIAL_TYPES = ("Material", "MaterialInstanceConstant")


TMP_DIR = "/Game/__UE2UnityTmp"
CLOTH_MARK = "UE2UCloth__"   # Unity looks for this prefix


def cloth_slots(mesh):
    """Material slot names of LOD0 sections bound to a clothing asset."""
    ses = unreal.get_editor_subsystem(unreal.SkeletalMeshEditorSubsystem)
    out = []
    try:
        slots = [str(m.get_editor_property("material_slot_name")) for m in mesh.get_editor_property("materials")]
        for i in range(ses.get_num_sections(mesh, 0)):
            if mesh.is_section_using_cloth(i):
                idx = ses.get_lod_material_slot(mesh, 0, i)
                out.append(slots[idx] if 0 <= idx < len(slots) else str(i))
    except Exception as e:
        warn("cloth check failed: %s" % e)
    return out


def without_cloth(mesh, pkg, cloth):
    """The FBX exporter drops sections bound to cloth. Rewrite the geometry into a fresh LOD
    of a temporary copy (fresh LODs carry no clothing binding), drop the original LOD0, export that.
    Needs the GeometryScripting plugin (enabled on the command line by Unity)."""
    AU = unreal.GeometryScript_AssetUtils
    ses = unreal.get_editor_subsystem(unreal.SkeletalMeshEditorSubsystem)
    tmp = unreal.EditorAssetLibrary.duplicate_asset(pkg, TMP_DIR + "/" + pkg.rsplit("/", 1)[-1])
    dm, oc = AU.copy_mesh_from_skeletal_mesh(tmp, unreal.DynamicMesh(), unreal.GeometryScriptCopyMeshFromAssetOptions(), unreal.GeometryScriptMeshReadLOD())
    wl = unreal.GeometryScriptMeshWriteLOD()
    wl.set_editor_property("lod_index", ses.get_lod_count(tmp))
    _r, oc2 = AU.copy_mesh_to_skeletal_mesh(dm, tmp, unreal.GeometryScriptCopyMeshToAssetOptions(), wl)
    if str(oc) != str(oc2) or "SUCCESS" not in str(oc2):
        raise RuntimeError("cloth strip copy failed")
    ses.remove_lods(tmp, list(range(ses.get_lod_count(tmp) - 1)))
    # Cloth slots often share their material with a body slot, and Unity merges submeshes that use
    # one FBX material. A marker material per cloth slot keeps them apart; Unity swaps it back.
    mats = list(tmp.get_editor_property("materials"))
    for sm in mats:
        slot = str(sm.get_editor_property("material_slot_name"))
        if slot in cloth:
            base = sm.get_editor_property("material_interface")
            mname = CLOTH_MARK + slot
            mpath = TMP_DIR + "/" + mname
            if not unreal.EditorAssetLibrary.does_asset_exist(mpath):
                unreal.EditorAssetLibrary.duplicate_asset(base.get_path_name().split(".")[0], mpath)
            sm.set_editor_property("material_interface", unreal.load_asset(mpath))
    tmp.set_editor_property("materials", mats)
    # The FBX exporter spins up a component on the mesh; an edited-in-memory mesh has stale render
    # data (asserts on MeshObject), so save and reload it first.
    unreal.EditorAssetLibrary.save_loaded_asset(tmp, False)
    path = tmp.get_path_name()
    del tmp
    unreal.SystemLibrary.collect_garbage()
    return unreal.load_asset(path)


def cascade_metadata(pkg):
    """Cascade system -> cascade.convert() of its T3D text (Python cannot read the emitters directly)."""
    obj = unreal.load_asset(object_path(pkg))
    path = os.path.join(OUT_DIR, "cascade", pkg[len("/Game/"):] + ".t3d")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    task = unreal.AssetExportTask()
    task.set_editor_property("object", obj)
    task.set_editor_property("filename", path)
    task.set_editor_property("exporter", unreal.ObjectExporterT3D())
    task.set_editor_property("automated", True)
    task.set_editor_property("prompt", False)
    task.set_editor_property("replace_identical", True)
    if not unreal.Exporter.run_asset_export_task(task):
        raise RuntimeError("T3D export failed")
    with open(path, encoding="utf-8", errors="ignore") as f:
        return cascade.convert(f.read())


def export_plain(obj, filename):
    """Non-FBX export (textures): exporter picked from the file extension."""
    os.makedirs(os.path.dirname(filename), exist_ok=True)
    task = unreal.AssetExportTask()
    task.set_editor_property("object", obj)
    task.set_editor_property("filename", filename)
    task.set_editor_property("automated", True)
    task.set_editor_property("prompt", False)
    task.set_editor_property("replace_identical", True)
    if not unreal.Exporter.run_asset_export_task(task):
        raise RuntimeError("export failed")


def mesh_material_slots(mesh):
    prop = "static_materials" if isinstance(mesh, unreal.StaticMesh) else "materials"
    out = []
    for m in getp(mesh, prop) or []:
        mi = getp(m, "material_interface")
        out.append({"slot": str(getp(m, "material_slot_name", "")), "material": obj_pkg(mi) if mi else None,
                    "materialName": mi.get_name() if mi else None})
    return out


def _call(fn, *args):
    try:
        return fn(*args)
    except Exception:
        return None


def material_metadata(mat):
    inst = isinstance(mat, unreal.MaterialInstance)
    base = mat.get_base_material() if inst else mat
    md = {"textures": [], "scalars": [], "vectors": []}
    seen = set()
    for n in _call(MEL.get_texture_parameter_names, mat) or []:
        t = _call(MEL.get_material_instance_texture_parameter_value, mat, n) if inst \
            else _call(MEL.get_material_default_texture_parameter_value, mat, n)
        if t and isinstance(t, unreal.Texture2D):
            md["textures"].append({"name": str(n), "texture": obj_pkg(t)})
            seen.add(obj_pkg(t))
    for t in _call(MEL.get_used_textures, base) or []:
        if isinstance(t, unreal.Texture2D) and obj_pkg(t) not in seen:
            md["textures"].append({"name": "", "texture": obj_pkg(t)})
            seen.add(obj_pkg(t))
    for n in _call(MEL.get_scalar_parameter_names, mat) or []:
        v = _call(MEL.get_material_instance_scalar_parameter_value, mat, n) if inst \
            else _call(MEL.get_material_default_scalar_parameter_value, mat, n)
        if v is not None:
            md["scalars"].append({"name": str(n), "value": float(v)})
    for n in _call(MEL.get_vector_parameter_names, mat) or []:
        v = _call(MEL.get_material_instance_vector_parameter_value, mat, n) if inst \
            else _call(MEL.get_material_default_vector_parameter_value, mat, n)
        if v is not None:
            md["vectors"].append({"name": str(n), "value": [v.r, v.g, v.b, v.a]})
    # Static switches (which branches of the graph are on: "Virtual Texture Enabled?", "Uses Gradient Map?"...).
    md["switches"] = []
    for n in _call(MEL.get_static_switch_parameter_names, mat) or []:
        v = _call(MEL.get_material_instance_static_switch_parameter_value, mat, n) if inst \
            else _call(MEL.get_material_default_static_switch_parameter_value, mat, n)
        if v is not None:
            md["switches"].append({"name": str(n), "value": bool(v)})
    bm = getp(base, "blend_mode")
    md["blendMode"] = getattr(bm, "name", str(bm or ""))
    md["twoSided"] = bool(getp(base, "two_sided", False))
    md["parent"] = obj_pkg(base) if inst else None
    # Hard-coded colors in the graph (no parameters): a fallback base color for flat materials.
    consts = []

    def walk(node, depth):
        if node is None or depth > 5 or consts:
            return
        cn = node.get_class().get_name()
        if cn in ("MaterialExpressionConstant3Vector", "MaterialExpressionConstant4Vector"):
            c = node.get_editor_property("constant")
            consts.append({"v": [c.r, c.g, c.b]})
            return
        if cn == "MaterialExpressionConstant":
            v = float(node.get_editor_property("r"))
            consts.append({"v": [v, v, v]})
            return
        for n in _call(MEL.get_inputs_for_material_expression, base, node) or []:
            walk(n, depth + 1)

    try:
        walk(MEL.get_material_property_input_node(base, unreal.MaterialProperty.MP_BASE_COLOR), 0)
    except Exception:
        pass
    md["constColors"] = consts
    # Textures that really reach Base Color in the graph (through any node or function input), so the importer can
    # tell the albedo from a texture that is only sampled elsewhere (M_MasterMat: T_Uvmap palette vs unused T_Dirt).
    bct, seen_nodes = [], set()
    kinds = set()   # node classes in the Base Color graph

    def walk_tex(node, depth):
        if node is None or depth > 24 or node.get_name() in seen_nodes:
            return
        seen_nodes.add(node.get_name())
        kinds.add(node.get_class().get_name())
        t = _call(node.get_editor_property, "texture") if "Texture" in node.get_class().get_name() else None
        if t and isinstance(t, unreal.Texture2D) and obj_pkg(t) not in bct:
            bct.append(obj_pkg(t))
        for n in _call(MEL.get_inputs_for_material_expression, base, node) or []:
            walk_tex(n, depth + 1)

    try:
        walk_tex(MEL.get_material_property_input_node(base, unreal.MaterialProperty.MP_BASE_COLOR), 0)
    except Exception:
        pass
    md["baseColorTextures"] = bct
    # Colour read from the landscape (runtime virtual texture) and no colour parameter of its own: grass painted
    # entirely by the ground under it (Orasot M_Grass). Plant masters that only blend the stem foot keep colours.
    md["baseColorFromLandscape"] = "MaterialExpressionRuntimeVirtualTextureSample" in kinds and \
        "MaterialExpressionVectorParameter" not in kinds
    md["landscapeLayers"] = landscape_layer_inputs(mat, base, inst)
    md["wpo"] = _call(MEL.get_material_property_input_node, base, unreal.MaterialProperty.MP_WORLD_POSITION_OFFSET) is not None
    md["worldTextures"] = world_projected_textures(mat, base, inst)
    return md


_WORLD_FUNCS = ("worldaligned", "triplanar", "worldspace", "worldcoord", "worldprojection")


def _is_world_node(n):
    cn = n.get_class().get_name()
    if cn == "MaterialExpressionWorldPosition":
        return True
    if cn == "MaterialExpressionMaterialFunctionCall":
        f = _call(n.get_editor_property, "material_function")
        return bool(f) and any(k in f.get_name().lower().replace("_", "") for k in _WORLD_FUNCS)
    return False


def world_projected_textures(mat, base, inst):
    """Texture parameters of the base-colour graph whose UVs come from world position (WorldPosition node or a
    WorldAligned/Triplanar function), with the first scalar parameter on that UV chain (usually the tile size in cm).
    Lets the importer use a world-projected shader only where UE really projects by world."""
    root = None
    for prop in ("MP_BASE_COLOR", "MP_MATERIAL_ATTRIBUTES"):
        root = _call(MEL.get_material_property_input_node, base, getattr(unreal.MaterialProperty, prop))
        if root is not None:
            break
    out, seen, queue = {}, set(), [(root, 0)]

    def scalar_value(n):
        pn = str(n.get_editor_property("parameter_name"))
        v = _call(MEL.get_material_instance_scalar_parameter_value, mat, pn) if inst else None
        return pn, float(v if v is not None else n.get_editor_property("default_value"))

    def chain(start, limit=12):
        """(world?, scale param) along the inputs of a texture node (its UV chain)."""
        world, scale, q, s = False, None, [(x, 1) for x in start], set()
        while q:
            n, d = q.pop(0)
            if n is None or d > limit or n.get_name() in s:
                continue
            s.add(n.get_name())
            if n.get_class().get_name() in _TEX_CLASSES:
                continue
            if _is_world_node(n):
                world = True
            if scale is None and n.get_class().get_name() == "MaterialExpressionScalarParameter":
                scale = scalar_value(n)
            q += [(x, d + 1) for x in (_call(MEL.get_inputs_for_material_expression, base, n) or [])]
        return world, scale

    while queue and len(seen) < 4000:
        node, d = queue.pop(0)
        if node is None or d > 40 or node.get_name() in seen:
            continue
        seen.add(node.get_name())
        cn = node.get_class().get_name()
        ins = _call(MEL.get_inputs_for_material_expression, base, node) or []
        if cn in ("MaterialExpressionTextureSampleParameter2D", "MaterialExpressionTextureSample"):
            world, scale = chain(ins)
            pn = str(_call(node.get_editor_property, "parameter_name") or "") if "Parameter" in cn else ""
            if world and pn and pn not in out:
                out[pn] = scale
        elif _is_world_node(node) and cn == "MaterialExpressionMaterialFunctionCall":
            texs = [x for x in ins if x is not None and x.get_class().get_name() == "MaterialExpressionTextureObjectParameter"]
            if texs:
                _, scale = chain([x for x in ins if x not in texs], 4)
                for t in texs:
                    out.setdefault(str(t.get_editor_property("parameter_name")), scale)
        queue += [(x, d + 1) for x in ins]
    return [{"param": k, "scaleParam": v[0] if v else "", "scale": v[1] if v else 0.0} for k, v in out.items()]


_TEX_CLASSES = ("MaterialExpressionTextureSample", "MaterialExpressionTextureSampleParameter2D",
                "MaterialExpressionTextureObjectParameter", "MaterialExpressionTextureObject")


def landscape_layer_inputs(mat, base, inst):
    """Per paint layer of the first LandscapeLayerBlend node feeding the base colour: the first colour source found
    upstream of that layer's input (a vector parameter with the instance's value, a constant colour) and the first
    texture. Stylized landscapes often paint flat colours per layer with no texture parameter named after the layer."""
    root = None
    for prop in ("MP_BASE_COLOR", "MP_MATERIAL_ATTRIBUTES"):
        root = _call(MEL.get_material_property_input_node, base, getattr(unreal.MaterialProperty, prop))
        if root is not None:
            break
    if root is None:
        return []
    blend, queue, seen = None, [(root, 0)], set()
    while queue and blend is None:
        node, d = queue.pop(0)
        if node is None or d > 40 or node.get_name() in seen:
            continue
        seen.add(node.get_name())
        if node.get_class().get_name() == "MaterialExpressionLandscapeLayerBlend":
            blend = node
            break
        queue += [(n, d + 1) for n in (_call(MEL.get_inputs_for_material_expression, base, node) or [])]
    if blend is None:
        return []
    inputs = _call(MEL.get_inputs_for_material_expression, base, blend) or []
    out, k = [], 0
    for layer in blend.get_editor_property("layers"):
        name = str(layer.get_editor_property("layer_name"))
        node = inputs[k] if k < len(inputs) else None
        # Inputs come per layer: the layer input, then a height input for height-blended layers.
        k += 2 if "HEIGHT" in str(layer.get_editor_property("blend_type")).upper() else 1
        entry = {"name": name, "color": None, "texture": None, "param": ""}
        q, s2 = [(node, 0)], set()
        while q and (entry["color"] is None or entry["texture"] is None):
            n, d = q.pop(0)
            if n is None or d > 8 or n.get_name() in s2:
                continue
            s2.add(n.get_name())
            cn = n.get_class().get_name()
            if entry["color"] is None and cn == "MaterialExpressionVectorParameter":
                pn = str(n.get_editor_property("parameter_name"))
                v = _call(MEL.get_material_instance_vector_parameter_value, mat, pn) if inst else None
                v = v or n.get_editor_property("default_value")
                entry["color"], entry["param"] = [v.r, v.g, v.b], pn
            elif entry["color"] is None and cn in ("MaterialExpressionConstant3Vector", "MaterialExpressionConstant4Vector"):
                c = n.get_editor_property("constant")
                entry["color"] = [c.r, c.g, c.b]
            elif entry["texture"] is None and cn in _TEX_CLASSES:
                t = n.get_editor_property("texture")
                if "Parameter" in cn:
                    pn = str(n.get_editor_property("parameter_name"))
                    t = (_call(MEL.get_material_instance_texture_parameter_value, mat, pn) if inst else None) or t
                    entry["param"] = entry["param"] or pn
                if t and isinstance(t, unreal.Texture2D):
                    entry["texture"] = obj_pkg(t)
                    continue   # a texture's own inputs are UVs
            q += [(x, d + 1) for x in (_call(MEL.get_inputs_for_material_expression, base, n) or [])]
        out.append(entry)
    return out


def texture_metadata(tex):
    comp = str(getp(tex, "compression_settings", ""))
    return {"srgb": bool(getp(tex, "srgb", True)), "isNormalMap": "NORMAL" in comp.upper(), "compression": comp}


def _xform(t):
    """UE Transform -> raw UE-space lists (Unity converts axes)."""
    q = t.rotation
    return {"pos": vec(t.translation), "rot": [q.x, q.y, q.z, q.w], "scale": vec(t.scale3d)}


def _lin(c):
    """LinearColor -> [r, g, b]."""
    return [round(c.r, 5), round(c.g, 5), round(c.b, 5)] if c is not None and hasattr(c, "r") else None


def _srgb(c):
    """Color (0-255, sRGB) -> [r, g, b] 0-1."""
    if c is None:
        return None
    return [c.r / 255.0, c.g / 255.0, c.b / 255.0] if isinstance(c.r, int) else _lin(c)


OUT_DIR = None
HEIGHT_RES = 513   # Unity terrain heightmaps are 2^n + 1
WEIGHT_RES = 256


def landscape_metadata(land, actors, world, level_name):
    """Samples a landscape on the CPU (GPU read-back of landscape render targets comes back empty in
    an offscreen editor): heights by line trace against the landscape only, paint layers by querying
    the component under each sample. Writes raw files next to the manifest."""
    import struct
    o, e = land.get_actor_bounds(False)
    minx, miny, sx, sy = o.x - e.x, o.y - e.y, 2 * e.x, 2 * e.y
    label = land.get_actor_label()
    rel = "terrain/%s_%s" % (level_name, label)
    os.makedirs(os.path.join(OUT_DIR, rel), exist_ok=True)
    ignore = [a for a in actors if not isinstance(a, unreal.LandscapeProxy)]
    top, bottom = o.z + e.z + 1000, o.z - e.z - 1000

    t0 = time.time()
    heights, miss = [], 0
    for j in range(HEIGHT_RES):
        y = miny + sy * j / (HEIGHT_RES - 1)
        for i in range(HEIGHT_RES):
            x = minx + sx * i / (HEIGHT_RES - 1)
            hit = unreal.SystemLibrary.line_trace_single(world, unreal.Vector(x, y, top), unreal.Vector(x, y, bottom),
                                                         unreal.TraceTypeQuery.TRACE_TYPE_QUERY1, True, ignore,
                                                         unreal.DrawDebugTrace.NONE, True)
            if hit:
                heights.append(hit.to_tuple()[4].z)
            else:
                heights.append(None); miss += 1
    low = min(h for h in heights if h is not None) if miss < len(heights) else o.z
    heights = [low if h is None else h for h in heights]
    with open(os.path.join(OUT_DIR, rel, "height.r32"), "wb") as f:
        f.write(struct.pack("<%df" % len(heights), *heights))
    log("%s: heightmap %dx%d sampled in %.1fs (%d misses)" % (label, HEIGHT_RES, HEIGHT_RES, time.time() - t0, miss))

    # Paint layers: component lookup on a regular grid.
    comps = land.get_components_by_class(unreal.LandscapeComponent)
    grid, csize = {}, None
    for c in comps:
        co, ce, _r = unreal.SystemLibrary.get_component_bounds(c)
        csize = csize or 2 * ce.x
        grid[(int((co.x - minx) // csize), int((co.y - miny) // csize))] = c
    layers = [str(n) for n in land.get_target_layer_names()]
    t0 = time.time()
    out_layers = []
    for name in layers:
        data = bytearray(WEIGHT_RES * WEIGHT_RES)
        for j in range(WEIGHT_RES):
            y = miny + sy * (j + 0.5) / WEIGHT_RES
            for i in range(WEIGHT_RES):
                x = minx + sx * (i + 0.5) / WEIGHT_RES
                c = grid.get((int((x - minx) // csize), int((y - miny) // csize)))
                if c is None:
                    continue
                w = c.editor_get_paint_layer_weight_by_name_at_location(unreal.Vector(x, y, 0), name)
                data[j * WEIGHT_RES + i] = max(0, min(255, int(round(w * 255))))
        with open(os.path.join(OUT_DIR, rel, "layer_%s.r8" % name), "wb") as f:
            f.write(bytes(data))
        out_layers.append({"name": name, "file": "%s/layer_%s.r8" % (rel, name), "coverage": sum(data) / (255.0 * len(data))})
    log("%s: %d paint layers sampled in %.1fs" % (label, len(layers), time.time() - t0))

    mat = getp(land, "landscape_material")
    grass = []
    if mat:
        try:
            grass = landscape_grass(mat)
        except Exception as ex:
            warn("%s: landscape grass not read (%s)" % (label, ex))
    return {"name": label, "min": [minx, miny], "size": [sx, sy], "heightFile": rel + "/height.r32",
            "heightRes": HEIGHT_RES, "weightRes": WEIGHT_RES, "layers": out_layers,
            "material": obj_pkg(mat) if mat else None, "grass": grass}


def _pp(v, field="default"):
    """PerPlatformFloat / PerPlatformInt / PerQualityLevelFloat / FloatInterval -> plain number(s)."""
    if v is None:
        return None
    if isinstance(v, (int, float)):
        return float(v)
    for f in (field, "default", "default_value"):
        x = getp(v, f)
        if isinstance(x, (int, float)):
            return float(x)
    m = re.search(r"default:\s*([-\d.]+)", str(v))
    return float(m.group(1)) if m else None


def _interval(v):
    lo, hi = getp(v, "min"), getp(v, "max")
    return [float(lo), float(hi)] if lo is not None and hi is not None else [1.0, 1.0]


def landscape_grass(mat):
    """Landscape Grass Types of a landscape material: each LandscapeGrassOutput input names a grass type and is
    fed by paint layer samples (optionally through an auto-slope function and a contrast). The importer scatters
    the varieties as terrain details with the same density, scale and cull distance."""
    base = mat.get_base_material()
    inst = isinstance(mat, unreal.MaterialInstance)
    bpath = base.get_path_name()
    nodes = []
    for i in range(8):
        n = unreal.find_object(None, "%s:MaterialExpressionLandscapeGrassOutput_%d" % (bpath, i))
        if n:
            nodes.append(n)
    out = []
    for node in nodes:
        ins = _call(MEL.get_inputs_for_material_expression, base, node) or []
        for k, gi in enumerate(node.get_editor_property("grass_types")):
            gt = gi.get_editor_property("grass_type")
            if not gt:
                continue
            entry = {"name": str(gi.get_editor_property("name")), "grassType": obj_pkg(gt), "layers": [],
                     "autoSlope": False, "contrast": 0.0, "varieties": []}
            q, seen = [(ins[k] if k < len(ins) else None, 0)], set()
            while q:
                n, d = q.pop(0)
                if n is None or d > 12 or n.get_name() in seen:
                    continue
                seen.add(n.get_name())
                cn = n.get_class().get_name()
                if cn == "MaterialExpressionLandscapeLayerSample":
                    entry["layers"].append(str(n.get_editor_property("parameter_name")))
                elif cn == "MaterialExpressionMaterialFunctionCall":
                    fn = n.get_editor_property("material_function")
                    fname = fn.get_name() if fn else ""
                    if "auto" in fname.lower() or "slope" in fname.lower():
                        entry["autoSlope"] = True
                elif cn == "MaterialExpressionScalarParameter" and "contrast" in str(n.get_editor_property("parameter_name")).lower():
                    pn = str(n.get_editor_property("parameter_name"))
                    v = _call(MEL.get_material_instance_scalar_parameter_value, mat, pn) if inst else None
                    entry["contrast"] = float(v if v is not None else n.get_editor_property("default_value"))
                q += [(x, d + 1) for x in (_call(MEL.get_inputs_for_material_expression, base, n) or [])]
            for v in gt.get_editor_property("grass_varieties"):
                mesh = getp(v, "grass_mesh")
                if not mesh:
                    continue
                entry["varieties"].append({
                    "mesh": obj_pkg(mesh),
                    "density": _pp(getp(v, "grass_density")) or 0.0,          # instances per 10 m x 10 m
                    "startCull": _pp(getp(v, "start_cull_distance")) or 0.0,  # cm
                    "endCull": _pp(getp(v, "end_cull_distance")) or 0.0,      # cm
                    "uniform": "UNIFORM" in str(getp(v, "scaling", "")).upper(),
                    "scaleX": _interval(getp(v, "scale_x")),
                    "scaleY": _interval(getp(v, "scale_y")),
                    "scaleZ": _interval(getp(v, "scale_z")),
                    "randomRotation": bool(getp(v, "random_rotation", True)),
                    "alignToSurface": bool(getp(v, "align_to_surface", True)),
                    "castShadow": bool(getp(v, "cast_dynamic_shadow", True)),
                })
            out.append(entry)
    return out


SKY_SPHERE = "/Engine/EngineSky/SM_SkySphere"   # BP_Sky_Sphere and pack copies of it: painted/panning sky
BASIC_SHAPES = "/Engine/BasicShapes/"   # Plane, Cube, Sphere, Cylinder, Cone (100 cm): placed as Unity primitives


def level_metadata(world_pkg):
    """Loads the level and lists mesh components (incl. instances) and lights in world space."""
    unreal.EditorLoadingAndSavingUtils.load_map(world_pkg)
    actors = unreal.get_editor_subsystem(unreal.EditorActorSubsystem).get_all_level_actors()
    out, lights, texts, particles = [], [], [], []
    env = {}
    landscapes = []
    world = unreal.get_editor_subsystem(unreal.UnrealEditorSubsystem).get_editor_world()
    for a in actors:
        if isinstance(a, unreal.LandscapeProxy):
            try:
                landscapes.append(landscape_metadata(a, actors, world, world_pkg.rsplit("/", 1)[-1]))
            except Exception as ex:
                warn("landscape %s failed: %s" % (a.get_actor_label(), ex))
    for a in actors:
        label = a.get_actor_label()
        # Sky / fog (no Unity URP equivalent; the importer approximates them)
        for sc in a.get_components_by_class(unreal.SkyAtmosphereComponent):
            env["atmosphere"] = {
                "rayleighScale": float(getp(sc, "rayleigh_scattering_scale", 0.0331)),
                "rayleigh": _lin(getp(sc, "rayleigh_scattering")),
                "rayleighHeightKm": float(getp(sc, "rayleigh_exponential_distribution", 8.0)),
                "mieScale": float(getp(sc, "mie_scattering_scale", 0.003996)),
                "mieAbsorptionScale": float(getp(sc, "mie_absorption_scale", 0.000444)),
                "mieHeightKm": float(getp(sc, "mie_exponential_distribution", 1.2)),
                "mieAnisotropy": float(getp(sc, "mie_anisotropy", 0.8)),
                "groundAlbedo": _srgb(getp(sc, "ground_albedo")),
                "heightKm": float(getp(sc, "atmosphere_height", 60.0)),
            }
        for fc in a.get_components_by_class(unreal.ExponentialHeightFogComponent):
            env["fog"] = {
                "density": float(getp(fc, "fog_density", 0.02)),
                "heightFalloff": float(getp(fc, "fog_height_falloff", 0.2)),
                "color": _lin(getp(fc, "fog_inscattering_luminance") or getp(fc, "fog_inscattering_color")),
                "startDistance": float(getp(fc, "start_distance", 0.0)),
                "height": float(fc.get_world_location().z),
                "maxOpacity": float(getp(fc, "fog_max_opacity", 1.0)),
                "cutoffDistance": float(getp(fc, "fog_cutoff_distance", 0.0)),
                "directionalColor": _lin(getp(fc, "directional_inscattering_luminance") or getp(fc, "directional_inscattering_color")),
                "directionalExponent": float(getp(fc, "directional_inscattering_exponent", 4.0)),
                "directionalStart": float(getp(fc, "directional_inscattering_start_distance", 10000.0)),
                "volumetric": bool(getp(fc, "enable_volumetric_fog", False) or getp(fc, "volumetric_fog", False)),
                "volumetricAlbedo": _srgb(getp(fc, "volumetric_fog_albedo")),
                "volumetricDistance": float(getp(fc, "volumetric_fog_distance", 6000.0)),
                "volumetricScattering": float(getp(fc, "volumetric_fog_scattering_distribution", 0.2)),
            }
            second = getp(fc, "second_fog_data")
            if second is not None:
                try:
                    env["fog"]["secondDensity"] = float(second.get_editor_property("fog_density"))
                    env["fog"]["secondFalloff"] = float(second.get_editor_property("fog_height_falloff"))
                    env["fog"]["secondOffset"] = float(second.get_editor_property("fog_height_offset"))
                except Exception:
                    pass
        if a.get_components_by_class(unreal.VolumetricCloudComponent):
            env["volumetricClouds"] = True
        # Post process: exposure and colour grading of the level-wide (unbound) volume with the highest priority
        if isinstance(a, unreal.PostProcessVolume) and getp(a, "enabled", True) and getp(a, "unbound", False):
            prio = float(getp(a, "priority", 0.0))
            if "postProcess" not in env or prio >= env["postProcess"]["priority"]:
                env["postProcess"] = post_process_settings(a.get_editor_property("settings"), prio)
        # Lights
        for lc in a.get_components_by_class(unreal.LightComponentBase):
            kind = {"DirectionalLightComponent": "Directional", "PointLightComponent": "Point", "SpotLightComponent": "Spot",
                    "RectLightComponent": "Area", "SkyLightComponent": "Sky"}.get(lc.get_class().get_name())
            if not kind:
                continue
            col = getp(lc, "light_color")
            L = {"name": label, "type": kind, "intensity": float(getp(lc, "intensity", 1.0)),
                 "color": [col.r / 255.0, col.g / 255.0, col.b / 255.0] if col else [1, 1, 1]}
            L.update(_xform(lc.get_world_transform()))
            if kind in ("Point", "Spot"):
                L["range"] = float(getp(lc, "attenuation_radius", 1000.0))
            if kind == "Directional":
                L["atmosphereSun"] = bool(getp(lc, "atmosphere_sun_light", True))
                L["shadowDistance"] = float(getp(lc, "dynamic_shadow_distance_movable_light", 20000.0))   # cm
            if kind == "Sky":
                L["realTimeCapture"] = bool(getp(lc, "real_time_capture", False))
                L["lowerHemisphere"] = 1 if getp(lc, "lower_hemisphere_is_black", True) else 0
                lh = getp(lc, "lower_hemisphere_color")
                L["lowerHemisphereColor"] = [lh.r, lh.g, lh.b] if lh else [0, 0, 0]
            if kind == "Spot":
                L["angle"] = float(getp(lc, "outer_cone_angle", 44.0)) * 2
            lights.append(L)
        # 3D text
        for tc in a.get_components_by_class(unreal.TextRenderComponent):
            col = getp(tc, "text_render_color")
            T = {"name": label, "text": str(getp(tc, "text", "")), "size": float(getp(tc, "world_size", 26.0)),
                 "color": [col.r / 255.0, col.g / 255.0, col.b / 255.0] if col else [1, 1, 1],
                 "align": str(getattr(getp(tc, "horizontal_alignment"), "name", "LEFT"))}
            T.update(_xform(tc.get_world_transform()))
            texts.append(T)
        # Cascade particle systems (Niagara is not converted)
        for pc in a.get_components_by_class(unreal.ParticleSystemComponent):
            t = getp(pc, "template")
            if not t or not obj_pkg(t).startswith("/Game/"):
                continue
            P = {"name": label, "template": obj_pkg(t), "autoActivate": bool(getp(pc, "auto_activate", True))}
            P.update(_xform(pc.get_world_transform()))
            particles.append(P)
        # Meshes
        for c in a.get_components_by_class(unreal.MeshComponent):
            if not c.is_visible():
                continue
            if isinstance(c, unreal.SkinnedMeshComponent):
                mesh = c.get_skinned_asset() if hasattr(c, "get_skinned_asset") else getp(c, "skeletal_mesh")
                mtype = "SkeletalMesh"
            elif isinstance(c, unreal.StaticMeshComponent):
                mesh = getp(c, "static_mesh")
                mtype = "StaticMesh"
            else:
                continue
            if not mesh:
                continue
            if obj_pkg(mesh) == SKY_SPHERE:
                try:
                    sky = sky_sphere_metadata(c)
                except Exception as ex:
                    warn("sky sphere %s: %s" % (label, ex))
                    sky = None
                if sky:
                    env["skySphere"] = sky
                continue
            if not obj_pkg(mesh).startswith("/Game/") and not obj_pkg(mesh).startswith(BASIC_SHAPES):
                continue   # engine content (sky sphere, editor helpers); basic shapes (lakes are often a Plane) are rebuilt in Unity
            ov = [obj_pkg(m) if m else "" for m in (getp(c, "override_materials") or [])]
            base = {"name": label, "mesh": obj_pkg(mesh), "meshType": mtype, "materials": ov}
            if isinstance(c, unreal.InstancedStaticMeshComponent):
                for i in range(c.get_instance_count()):
                    e = dict(base, name="%s_%d" % (label, i))
                    e.update(_xform(c.get_instance_transform(i, True)))
                    out.append(e)
            else:
                e = dict(base)
                e.update(_xform(c.get_world_transform()))
                if isinstance(c, unreal.SplineMeshComponent):
                    sp = spline_mesh_params(c)
                    if sp:
                        e["spline"] = sp
                # Leader-pose followers report the leader's bounds: no useful placement check for them.
                if not (isinstance(c, unreal.SkinnedMeshComponent) and getp(c, "leader_pose_component")):
                    origin, _ext, _r = unreal.SystemLibrary.get_component_bounds(c)
                    e["boundsCenter"] = vec(origin)
                out.append(e)
    env["exposureDefaults"] = exposure_defaults()
    return {"actors": out, "lights": lights, "texts": texts, "particles": particles, "environment": env, "landscapes": landscapes}


def sky_sphere_metadata(c):
    """Sky sphere material (often a MaterialInstanceDynamic made by the blueprint): its /Game parent and the
    parameter values, so the importer can build a Unity skybox from the same textures and colours."""
    mats = [m for m in (c.get_materials() or []) if m]
    if not mats:
        return None
    m = mats[0]
    parent = m
    while isinstance(parent, unreal.MaterialInstance) and not obj_pkg(parent).startswith("/Game/"):
        parent = parent.get_editor_property("parent")
    base = m.get_base_material()
    out = {"material": obj_pkg(parent) if parent else "", "textures": [], "scalars": [], "vectors": []}
    def getter(kind):
        """Parameter reader for this material: MIDs expose k2_get_*/get_* depending on the UE version; else the
        MaterialEditingLibrary instance getter; finally the parent's defaults."""
        for nm in ("k2_get_%s_parameter_value" % kind, "get_%s_parameter_value" % kind):
            f = getattr(m, nm, None)
            if f:
                return lambda n, f=f: _call(f, n)
        f = getattr(MEL, "get_material_instance_%s_parameter_value" % kind)
        return lambda n: _call(f, m, n) if isinstance(m, unreal.MaterialInstanceConstant) else None
    try:
        tex, sca, vec = getter("texture"), getter("scalar"), getter("vector")
        for n in _call(MEL.get_texture_parameter_names, base) or []:
            t = tex(n)
            if t and isinstance(t, unreal.Texture2D):
                out["textures"].append({"name": str(n), "texture": obj_pkg(t)})
        for n in _call(MEL.get_scalar_parameter_names, base) or []:
            v = sca(n)
            if v is not None:
                out["scalars"].append({"name": str(n), "value": float(v)})
        for n in _call(MEL.get_vector_parameter_names, base) or []:
            v = vec(n)
            if v is not None:
                out["vectors"].append({"name": str(n), "value": [float(v.r), float(v.g), float(v.b), float(v.a)]})
    except Exception as ex:
        warn("sky sphere parameters: %s" % ex)
    if not out["textures"] and parent is not None and isinstance(parent, unreal.MaterialInterface):
        md = material_metadata(parent)   # fall back to the /Game parent's values
        out["textures"], out["scalars"], out["vectors"] = md["textures"], md["scalars"], md["vectors"]
    # BP_Sky_Sphere keeps its colours in blueprint variables and builds the MID in its construction script, which
    # an offscreen editor may not have run: read the variables (they are what the MID receives).
    owner = c.get_owner()
    bp = {}
    if owner:
        for key, names in (("zenithColor", ("Zenith Color", "Zenith color")), ("horizonColor", ("Horizon Color", "Horizon color")),
                           ("cloudColor", ("Cloud Color", "Cloud color")), ("overallColor", ("Overall Color", "Overall color")),
                           ("cloudSpeed", ("Cloud Speed", "Cloud speed")), ("cloudOpacity", ("Cloud Opacity", "Cloud opacity")),
                           ("starsBrightness", ("Stars Brightness", "Stars brightness")), ("sunBrightness", ("Sun Brightness", "Sun brightness")),
                           ("horizonFalloff", ("Horizon Falloff",)), ("sunHeight", ("Sun Height", "Sun height")),
                           ("colorsFromSun", ("Colors Determined By Sun Position",))):
            for n in names:
                v = getp(owner, n)
                if v is None:
                    continue
                if isinstance(v, unreal.LinearColor):
                    bp[key] = [float(v.r), float(v.g), float(v.b), float(v.a)]
                elif isinstance(v, bool):
                    bp[key] = 1.0 if v else 0.0
                elif isinstance(v, (int, float)):
                    bp[key] = float(v)
                break
    out["bp"] = bp
    out["baseMaterial"] = obj_pkg(base) if base else ""
    out.update(_xform(c.get_world_transform()))
    return out


def spline_mesh_params(c):
    """SplineMeshComponent deformation (component space, cm): the mesh is bent along a Hermite curve between
    start and end; the importer rebuilds the bent mesh. None if the values can't be read."""
    try:
        v3 = lambda v: [float(v.x), float(v.y), float(v.z)]
        v2 = lambda v: [float(v.x), float(v.y)]
        axis = getp(c, "forward_axis")
        bmin, bmax = float(getp(c, "spline_boundary_min", 0.0) or 0.0), float(getp(c, "spline_boundary_max", 0.0) or 0.0)
        return {
            "startPos": v3(c.get_start_position()), "startTangent": v3(c.get_start_tangent()),
            "endPos": v3(c.get_end_position()), "endTangent": v3(c.get_end_tangent()),
            "startScale": v2(c.get_start_scale()), "endScale": v2(c.get_end_scale()),
            "startRoll": float(c.get_start_roll()), "endRoll": float(c.get_end_roll()),   # radians
            "startOffset": v2(c.get_start_offset()), "endOffset": v2(c.get_end_offset()),
            "up": v3(c.get_spline_up_dir()),
            "axis": str(getattr(axis, "name", "X")).replace("ESplineMeshAxis.", ""),
            "boundaryMin": bmin, "boundaryMax": bmax,
        }
    except Exception as ex:
        warn("spline mesh %s: %s" % (c.get_name(), ex))
        return None


def _ov(s, name):
    """Value of a post-process setting only when its override checkbox is on (else None)."""
    try:
        return s.get_editor_property(name) if s.get_editor_property("override_" + name) else None
    except Exception:
        return None


def _v4(v):
    return [float(v.x), float(v.y), float(v.z), float(v.w)] if v is not None else None


def post_process_settings(s, priority):
    """Exposure and colour grading a PostProcessVolume overrides; values it doesn't override stay null/-1."""
    method = _ov(s, "auto_exposure_method")
    num = lambda n: (lambda v: -1e9 if v is None else float(v))(_ov(s, n))
    return {
        "present": True,
        "priority": priority,
        "exposureMethod": str(getattr(method, "name", "")) if method is not None else "",
        "exposureBias": num("auto_exposure_bias"),
        "exposureMin": num("auto_exposure_min_brightness"),
        "exposureMax": num("auto_exposure_max_brightness"),
        "physicalCamera": bool(_ov(s, "auto_exposure_apply_physical_camera_exposure") or False),
        "iso": num("camera_iso"), "shutter": num("camera_shutter_speed"), "aperture": num("depth_of_field_fstop"),
        "saturation": _v4(_ov(s, "color_saturation")), "contrast": _v4(_ov(s, "color_contrast")),
        "gamma": _v4(_ov(s, "color_gamma")), "gain": _v4(_ov(s, "color_gain")),
        "vignette": num("vignette_intensity"), "bloom": num("bloom_intensity"),
    }


def exposure_defaults():
    """Project defaults that decide what exposure a level gets where no volume overrides it."""
    def cvar(n, d):
        try:
            return float(unreal.SystemLibrary.get_console_variable_float_value(n))
        except Exception:
            return d
    return {"present": True, "autoExposure": cvar("r.DefaultFeature.AutoExposure", 1.0) > 0.5,
            "method": int(cvar("r.DefaultFeature.AutoExposure.Method", 0.0)),
            "bias": cvar("r.DefaultFeature.AutoExposure.Bias", 1.0),
            "extendedRange": cvar("r.DefaultFeature.AutoExposure.ExtendDefaultLuminanceRange", 1.0) > 0.5}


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
    global OUT_DIR
    OUT_DIR = out_dir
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
        # Levels -> placed meshes and override materials (metadata cached for the export pass).
        for p in [p for p in list(to_export) if p in by_path and class_name(by_path[p]) == "World"]:
            try:
                LEVELS[p] = level_metadata(p)
                sky = LEVELS[p].get("environment", {}).get("skySphere")
                if sky:
                    if sky.get("material", "").startswith("/Game/"):
                        to_export.add(sky["material"])
                    to_export.update(t["texture"] for t in sky["textures"] if t["texture"].startswith("/Game/"))
                for l in LEVELS[p].get("landscapes", []):
                    if l.get("material") and l["material"].startswith("/Game/"):
                        to_export.add(l["material"])
                    for g in l.get("grass", []):
                        to_export.update(v["mesh"] for v in g["varieties"] if v["mesh"].startswith("/Game/"))
                to_export.update(pp["template"] for pp in LEVELS[p].get("particles", []))
                for e in LEVELS[p]["actors"]:
                    to_export.add(e["mesh"])
                    to_export.update(m for m in e["materials"] if m and m.startswith("/Game/"))
            except Exception as e:
                warn("level scan failed for %s: %s" % (p, e))
        # Particle systems -> their meshes and materials (read from the T3D text).
        for p in [p for p in to_export if p in by_path and class_name(by_path[p]) == "ParticleSystem"]:
            try:
                CASCADE[p] = cascade_metadata(p)
                for em in CASCADE[p]["emitters"]:
                    to_export.update(x for x in (em["mesh"], em["material"]) if x and x.startswith("/Game/"))
            except Exception as e:
                warn("particle scan failed for %s: %s" % (p, e))
        # Meshes -> their materials -> their textures.
        for p in [p for p in to_export if p in by_path and class_name(by_path[p]) in MESH_TYPES]:
            try:
                for s in mesh_material_slots(unreal.load_asset(object_path(p))):
                    if s["material"] and s["material"].startswith("/Game/"):
                        to_export.add(s["material"])
            except Exception as e:
                warn("material scan failed for %s: %s" % (p, e))
        for p in [p for p in to_export if p in by_path and class_name(by_path[p]) in MATERIAL_TYPES]:
            try:
                for t in material_metadata(unreal.load_asset(object_path(p)))["textures"]:
                    if t["texture"].startswith("/Game/"):
                        to_export.add(t["texture"])
            except Exception as e:
                warn("texture scan failed for %s: %s" % (p, e))

    manifest = {
        "version": SCHEMA_VERSION,
        "engine": unreal.SystemLibrary.get_engine_version(),
        "project": unreal.SystemLibrary.get_game_name(),
        "exportedAt": time.strftime("%Y-%m-%dT%H:%M:%S"),
        "skeletons": [{"path": sk, "referenceMesh": ref_mesh.get(sk)} for sk in sorted(skeletons)],
        "assets": [],
    }

    order = {"Texture2D": 0, "Material": 1, "MaterialInstanceConstant": 1, "StaticMesh": 2, "SkeletalMesh": 2,
             "AnimSequence": 3, "BlendSpace": 4, "BlendSpace1D": 4, "AnimMontage": 5}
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
                cloth = cloth_slots(obj)
                if cloth:
                    try:
                        export_fbx(without_cloth(obj, pkg, cloth), unreal.SkeletalMeshExporterFBX(), fbx)
                        entry["clothSlots"] = cloth
                    except Exception as e:
                        warn("%s: cloth sections could not be kept (%s); exporting without them" % (pkg, e))
                        export_fbx(obj, unreal.SkeletalMeshExporterFBX(), fbx)
                else:
                    export_fbx(obj, unreal.SkeletalMeshExporterFBX(), fbx)
                entry["file"] = "fbx/" + rel
                entry["skeleton"] = skeleton_of(ad)
                entry["isReferenceMesh"] = ref_mesh.get(entry["skeleton"]) == pkg
                entry["materials"] = mesh_material_slots(obj)

            elif cls == "StaticMesh":
                obj = unreal.load_asset(object_path(pkg))
                export_fbx(obj, unreal.StaticMeshExporterFBX(), fbx, static=True)
                entry["file"] = "fbx/" + rel
                entry["materials"] = mesh_material_slots(obj)

            elif cls in MATERIAL_TYPES:
                entry.update(material_metadata(unreal.load_asset(object_path(pkg))))

            elif cls == "World":
                entry.update(LEVELS.get(pkg) or level_metadata(pkg))

            elif cls == "ParticleSystem":
                entry["cascade"] = CASCADE.get(pkg) or cascade_metadata(pkg)

            elif cls == "Texture2D":
                obj = unreal.load_asset(object_path(pkg))
                trel = pkg[len("/Game/"):] + ".png"
                try:
                    export_plain(obj, os.path.join(out_dir, "tex", trel))
                except Exception:
                    # 16-bit / HDR / odd formats: the PNG exporter refuses them, TGA usually works.
                    trel = pkg[len("/Game/"):] + ".tga"
                    try:
                        export_plain(obj, os.path.join(out_dir, "tex", trel))
                    except Exception:
                        # Float sources (RGBA16F/32F) refuse PNG and TGA; EXR keeps them.
                        trel = pkg[len("/Game/"):] + ".exr"
                        export_plain(obj, os.path.join(out_dir, "tex", trel))
                entry["file"] = "tex/" + trel
                entry.update(texture_metadata(obj))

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

            elif cls in ("CurveFloat", "CurveVector", "CurveLinearColor"):
                entry.update(curve_asset_metadata(unreal.load_asset(object_path(pkg)), cls))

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
    if unreal.EditorAssetLibrary.does_directory_exist(TMP_DIR):
        unreal.EditorAssetLibrary.delete_directory(TMP_DIR)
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
