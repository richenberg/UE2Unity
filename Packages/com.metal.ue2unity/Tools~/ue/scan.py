"""UE2Unity - scan.py

Runs inside Unreal Editor (headless commandlet) and lists the assets of /Game
into a JSON registry consumed by the Unity window.

Input  (env): UE2UNITY_OUT  = absolute path of the registry json to write
              UE2UNITY_ROOT = content root to scan (default /Game)
"""
import json
import os
import sys
import traceback

import unreal

SCHEMA_VERSION = 1

# Classes we know how to (eventually) convert. Others are listed as "Other".
KNOWN_TYPES = {
    "AnimSequence", "AnimMontage", "BlendSpace", "BlendSpace1D", "AimOffsetBlendSpace",
    "AimOffsetBlendSpace1D", "SkeletalMesh", "Skeleton", "StaticMesh", "Material",
    "MaterialInstanceConstant", "Texture2D", "World", "AnimBlueprint", "PhysicsAsset",
}

# Asset-registry tags worth forwarding to Unity, per class.
TAGS = {
    "AnimSequence": ["Skeleton", "NumberOfSampledKeys", "SequenceLength", "Notifies"],
    "AnimMontage": ["Skeleton", "SequenceLength"],
    "BlendSpace": ["Skeleton"],
    "BlendSpace1D": ["Skeleton"],
    "SkeletalMesh": ["Skeleton", "Vertices", "Triangles", "Bones", "MorphTargets"],
    "StaticMesh": ["Vertices", "Triangles", "LODs"],
    "Texture2D": ["Dimensions", "SRGB", "CompressionSettings"],
}


def _class_name(asset_data):
    try:
        return str(asset_data.asset_class_path.asset_name)
    except AttributeError:  # pre 5.1 fallback
        return str(asset_data.asset_class)


def _tag(asset_data, name):
    try:
        value = asset_data.get_tag_value(name)
    except Exception:
        return None
    if value is None:
        return None
    value = str(value)
    return value if value and value != "None" else None


def scan(root):
    registry = unreal.AssetRegistryHelpers.get_asset_registry()
    registry.wait_for_completion()
    assets = registry.get_assets_by_path(root, recursive=True)

    out = []
    for ad in assets:
        cls = _class_name(ad)
        entry = {
            "path": str(ad.package_name),
            "name": str(ad.asset_name),
            "type": cls if cls in KNOWN_TYPES else "Other",
            "ueClass": cls,
            "tags": [],
        }
        for t in TAGS.get(cls, []):
            v = _tag(ad, t)
            if v is not None:
                entry["tags"].append({"key": t, "value": v})
        skel = _tag(ad, "Skeleton")
        if skel:
            # "/Script/Engine.Skeleton'/Game/X/SK.SK'" -> "/Game/X/SK"
            s = skel.split("'")[1] if "'" in skel else skel
            entry["skeleton"] = s.rsplit(".", 1)[0]
        out.append(entry)

    out.sort(key=lambda e: e["path"])
    return out


def main():
    out_path = os.environ.get("UE2UNITY_OUT")
    root = os.environ.get("UE2UNITY_ROOT", "/Game")
    if not out_path:
        unreal.log_error("[UE2Unity] UE2UNITY_OUT not set")
        return 2
    try:
        result = {
            "version": SCHEMA_VERSION,
            "engine": unreal.SystemLibrary.get_engine_version(),
            "project": unreal.SystemLibrary.get_game_name(),
            "root": root,
            "assets": scan(root),
        }
        os.makedirs(os.path.dirname(out_path), exist_ok=True)
        with open(out_path, "w", encoding="utf-8") as f:
            json.dump(result, f, indent=1)
        unreal.log("[UE2Unity] scan ok: %d assets -> %s" % (len(result["assets"]), out_path))
        return 0
    except Exception:
        unreal.log_error("[UE2Unity] scan failed:\n" + traceback.format_exc())
        return 1


main()
