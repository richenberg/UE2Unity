"""Cascade (legacy UE particle system) -> plain JSON.

Unreal's Python API does not expose Cascade emitters, but the T3D exporter writes the whole system as text: the
emitters, their LOD 0 modules and, for every distribution, the baked lookup table the engine itself samples at run
time (Table=(TimeScale, TimeBias, Values, Op, EntryCount, EntryStride, SubEntryStride)). This module turns that text
into a fixed schema the Unity importer reads with JsonUtility:

    {"emitters": [{"name", "kind": "sprite"|"mesh", "mesh", "material", "modules": [
        {"type": "Lifetime", "enabled": true,
         "dists":  [{"name": "Lifetime", "op": 1, "stride": 1, "count": 1, "timeScale": 0, "timeBias": 0, "values": [..]}],
         "values": [{"name": "bUseLocalSpace", "value": "True"}]}]}]}

op 1 = value or curve (one value of `stride` floats per entry), op 2 = random between two (min then max per entry),
op 3 = random between the extremes (same layout as 2). Entry i is at time timeBias + i / timeScale.
No Unreal import: it can be run on the .t3d files outside the editor.
"""
import json
import re
import sys


def _split_top(s, sep=","):
    """Splits s at `sep` characters that are outside parentheses and quotes."""
    out, depth, cur, q = [], 0, [], False
    for ch in s:
        if ch == '"':
            q = not q
        elif not q and ch == "(":
            depth += 1
        elif not q and ch == ")":
            depth -= 1
        if ch == sep and depth == 0 and not q:
            out.append("".join(cur))
            cur = []
        else:
            cur.append(ch)
    if cur:
        out.append("".join(cur))
    return out


def parse_value(s):
    """UE text value -> dict (struct), list (array) or str."""
    s = s.strip()
    if s.startswith("(") and s.endswith(")"):
        inner = s[1:-1]
        if not inner:
            return {}
        parts = _split_top(inner)
        if all(re.match(r"^\s*[A-Za-z_][\w]*(\(\d+\))?\s*=", p) for p in parts):
            d = {}
            for p in parts:
                k, v = p.split("=", 1)
                d[k.strip()] = parse_value(v)
            return d
        return [parse_value(p) for p in parts]
    if s.startswith('"') and s.endswith('"'):
        return s[1:-1]
    return s


def ref_name(s):
    """"/Script/Engine.Class'Outer:Name'" -> "Name" (last path element)."""
    m = re.search(r"'([^']*)'", s or "")
    if not m:
        return None
    return re.split(r"[:.]", m.group(1))[-1]


def asset_path(s):
    """"/Script/Engine.Material'/Game/A/M.M'" -> "/Game/A/M"."""
    m = re.search(r"'(/Game/[^'.]*)", s or "")
    return m.group(1) if m else None


def parse_t3d(text):
    """Returns {name: {"class", "props", "children": {...}}} for the top level objects of the T3D."""
    root = {"children": {}, "props": {}}
    stack = [root]
    for raw in text.splitlines():
        line = raw.strip()
        if line.startswith("Begin Object"):
            cls = re.search(r"Class=(\S+)", line)
            name = re.search(r'Name="([^"]+)"', line).group(1)
            parent = stack[-1]
            node = parent["children"].get(name)
            if node is None:
                node = {"class": None, "props": {}, "children": {}}
                parent["children"][name] = node
            if cls:
                node["class"] = cls.group(1).rsplit(".", 1)[-1]
            stack.append(node)
        elif line.startswith("End Object"):
            stack.pop()
        elif "=" in line and len(stack) > 1:
            k, v = line.split("=", 1)
            stack[-1]["props"][k.strip()] = v.strip()
    return root["children"]


def _num(v, default=0.0):
    try:
        return float(v)
    except (TypeError, ValueError):
        return default


def table_dist(name, struct):
    t = struct.get("Table")
    if not isinstance(t, dict):
        return None
    vals = t.get("Values", [])
    if isinstance(vals, str):
        vals = [vals]
    return {"name": name, "op": int(_num(t.get("Op"), 0)), "stride": int(_num(t.get("SubEntryStride") or t.get("EntryStride"), 1)),
            "count": int(_num(t.get("EntryCount"), 1)), "timeScale": _num(t.get("TimeScale")), "timeBias": _num(t.get("TimeBias")),
            "values": [_num(x) for x in vals]}


def dist_from_object(name, obj):
    """Fallback when a distribution has no baked table: read the distribution object (constants only)."""
    if not obj:
        return None
    cls, p = obj.get("class") or "", obj["props"]
    def vec(v):
        d = parse_value(v) if v else {}
        return [_num(d.get(a)) for a in ("X", "Y", "Z")] if isinstance(d, dict) else [_num(v)]
    if cls == "DistributionFloatConstant":
        return {"name": name, "op": 1, "stride": 1, "count": 1, "timeScale": 0, "timeBias": 0, "values": [_num(p.get("Constant"))]}
    if cls == "DistributionFloatUniform":
        return {"name": name, "op": 2, "stride": 1, "count": 1, "timeScale": 0, "timeBias": 0, "values": [_num(p.get("Min")), _num(p.get("Max"))]}
    if cls == "DistributionVectorConstant":
        return {"name": name, "op": 1, "stride": 3, "count": 1, "timeScale": 0, "timeBias": 0, "values": vec(p.get("Constant"))}
    if cls == "DistributionVectorUniform":
        return {"name": name, "op": 2, "stride": 3, "count": 1, "timeScale": 0, "timeBias": 0, "values": vec(p.get("Min")) + vec(p.get("Max"))}
    return None


def _flatten(prefix, v, out):
    if isinstance(v, dict):
        for k, x in v.items():
            _flatten(prefix + "." + k, x, out)
    elif isinstance(v, list):
        if all(isinstance(x, str) for x in v):
            out.append({"name": prefix, "value": ",".join(v)})
        else:
            for i, x in enumerate(v):
                _flatten("%s(%d)" % (prefix, i), x, out)
    else:
        out.append({"name": prefix, "value": v})


def module_json(obj, name):
    cls = obj.get("class") or name.rsplit("_", 1)[0]
    m = {"type": cls.replace("ParticleModule", ""), "enabled": obj["props"].get("bEnabled", "True") != "False", "dists": [], "values": []}
    for k, v in obj["props"].items():
        pv = parse_value(v)
        if isinstance(pv, dict) and "Distribution" in pv:
            d = table_dist(k, pv) or dist_from_object(k, obj["children"].get(ref_name(pv["Distribution"]) or ""))
            if d:
                m["dists"].append(d)
            continue
        if k in ("ModuleEditorColor", "LODValidity") or k.startswith("bBaked") or k == "bIsDirty":
            continue
        if isinstance(pv, str) and ("/Game/" in pv or "/Script/" in pv):
            m["values"].append({"name": k, "value": asset_path(pv) or ref_name(pv) or pv})
            continue
        # DynamicParams(0)=(ParamName=..., ParamValue=(... Table ...)) -> a dist named after the parameter
        if isinstance(pv, dict) and isinstance(pv.get("ParamValue"), dict):
            d = table_dist("%s:%s" % (k, pv.get("ParamName", "")), pv["ParamValue"])
            if d:
                m["dists"].append(d)
            for kk, vv in pv.items():
                if kk != "ParamValue":
                    _flatten(k + "." + kk, vv, m["values"])
            continue
        _flatten(k, pv, m["values"])
    return m


def _indexed(props, prefix):
    """Values of Prefix(0)=, Prefix(1)=, ... in index order."""
    items = []
    for k, v in props.items():
        m = re.match(re.escape(prefix) + r"\((\d+)\)$", k)
        if m:
            items.append((int(m.group(1)), v))
    return [v for _, v in sorted(items)]


def convert(text):
    objs = parse_t3d(text)
    system = next((o for o in objs.values() if o.get("class") == "ParticleSystem"), None)
    if system is None:
        raise ValueError("no ParticleSystem in T3D")
    out = {"emitters": []}
    sp = system["props"]
    out["lodDistances"] = [_num(v) for v in _indexed(sp, "LODDistances")]
    emitter_names = [ref_name(v) for v in _indexed(sp, "Emitters")]
    for en in emitter_names:
        e = system["children"].get(en)
        if not e:
            continue
        lods = [ref_name(v) for v in _indexed(e["props"], "LODLevels")]
        lod = e["children"].get(lods[0] if lods else "ParticleLODLevel_0")
        if not lod:
            continue
        if lod["props"].get("bEnabled") == "False":
            continue
        lp = lod["props"]
        def mod(ref):
            n = ref_name(ref)
            o = system["children"].get(n)
            return module_json(o, n) if o else None
        modules = []
        for key in ("RequiredModule", "SpawnModule", "TypeDataModule"):
            if key in lp:
                mm = mod(lp[key])
                if mm:
                    modules.append(mm)
        for v in _indexed(lp, "Modules"):
            mm = mod(v)
            if mm:
                modules.append(mm)
        em = {"name": e["props"].get("EmitterName", en).strip('"'), "kind": "sprite", "mesh": "", "material": "",
              "enabled": e["props"].get("EmitterRenderMode", "") != "ERM_None", "modules": modules}
        for mm in modules:
            vals = {x["name"]: x["value"] for x in mm["values"]}
            if mm["type"] == "Required":
                em["material"] = vals.get("Material", "")
            if mm["type"] == "TypeDataMesh":
                em["kind"] = "mesh"
                em["mesh"] = vals.get("Mesh", "")
        out["emitters"].append(em)
    return out


if __name__ == "__main__":
    for path in sys.argv[1:]:
        with open(path, encoding="utf-8", errors="ignore") as f:
            data = convert(f.read())
        with open(path.rsplit(".", 1)[0] + ".json", "w", encoding="utf-8") as f:
            json.dump(data, f, indent=1)
        print(path, len(data["emitters"]), "emitters")
