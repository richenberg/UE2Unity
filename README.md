<div align="center">

<img src="docs/brand/ue2u-icon-256.png" alt="" width="132">

# UE2Unity

### Unreal Engine assets, rebuilt inside Unity

A Unity Editor window that drives **Unreal Engine 5 headless** and brings its
assets across to **Unity 6 (URP)**: animations, skeletal and static meshes,
materials, textures and whole levels. You pick a `.uproject`, tick what you
want, and it lands organised under `Assets/UE2Unity/`.

[![License: MIT](https://img.shields.io/badge/License-MIT-04ebfb?style=flat-square)](LICENSE)
[![Unity 6](https://img.shields.io/badge/Unity-6000.0%2B%20URP-ecece0?style=flat-square)](https://unity.com/releases/unity-6)
[![Unreal 5.8](https://img.shields.io/badge/Unreal-5.8-192129?style=flat-square)](https://www.unrealengine.com/)
[![Discord](https://img.shields.io/badge/Discord-The%20Richenberg%20Den-5865F2?style=flat-square)](https://discord.gg/y8JbC4UEYw)

**[How it works](#how-it-works)**&nbsp; ·&nbsp;
**[Install](#install)**&nbsp; ·&nbsp;
**[What converts today](#what-converts-today)**&nbsp; ·&nbsp;
**[Documentation](docs/README.md)**&nbsp; ·&nbsp;
**[Unreal vs Unity](https://richenberg.github.io/UE2Unity/compare.html)**&nbsp; ·&nbsp;
**[Discord](https://discord.gg/y8JbC4UEYw)**

<table>
<tr>
<td width="33%"><img src="docs/images/window-1-project.png" alt="Step 1: choosing the Unreal project, each one tagged with the engine version it needs"></td>
<td width="33%"><img src="docs/images/window-2-assets.png" alt="Step 2: the asset tree mirroring /Game, with type filters and counts"></td>
<td width="33%"><img src="docs/images/window-3-options.png" alt="Step 3: the conversion options applied to every selected asset"></td>
</tr>
<tr>
<td align="center"><sub><b>1. Project</b>, found for you, engine version checked</sub></td>
<td align="center"><sub><b>2. Assets</b>, the registry as a tree, filtered by type</sub></td>
<td align="center"><sub><b>3. Options</b>, rig, root motion, notifies, dependencies</sub></td>
</tr>
</table>

</div>

> **Check what you are allowed to move.** Marketplace and Fab assets usually let
> you convert them for your own project but not redistribute them. This tool
> converts. What you do with the result is on you.

## What it does

A plain FBX export loses most of what makes an asset usable. Rigs come in
rotated, roughness reads as smoothness, normal maps turn inside out, packed
masks mean nothing to URP, and a level arrives as a heap of unparented meshes.

UE2Unity reads the project's Asset Registry, exports through Unreal's own Python
API, and rebuilds each asset on the Unity side with the conversion already done:

- **Humanoid rigs that stand up straight.** Validated across 16 skeletons,
  including the UE4 and UE5 Mannequin, with a bone map and a heuristic fallback.
- **Animation, not just meshes.** Root motion, notifies turned into
  `AnimationEvent`, curves turned into clip curves, BlendSpace turned into a
  BlendTree, Montage sections kept as events.
- **Materials read from the instance,** parent plus overrides. Roughness becomes
  smoothness, ORM/RMA/MSR masks are repacked for URP, normal maps get their
  green channel flipped, masked becomes alpha clipping.
- **Levels, not just props.** Transforms converted (cm to m, Z-up to Y-up,
  handedness), lights, reflection probes, Landscape rebuilt as Terrain, sky,
  fog, and exposure computed from the PostProcessVolume.
- **A comparison bench.** Same camera in both engines, side by side grids and a
  CSV history, so a change that helps one map cannot quietly ruin another.
- **Incremental.** Hashes per asset, an "edited in Unity" flag, and a diff of
  what will be created, updated or skipped before anything is written.

## How it works

```
Unity Editor (EditorWindow, UI Toolkit)
  │ 1. Scan
  ▼
UnrealEditor-Cmd.exe <uproject> -run=pythonscript -script="scan.py"
  │ reads the Asset Registry  ->  staging/registry.json
  ▼
Unity: selection tree
  │ 2. Convert
  ▼
Unreal: export.py  ->  staging/<Project>/{fbx,tex}/ + manifest.json
  ▼
Unity: importers read manifest.json  ->  Assets/UE2Unity/<Project>/
```

Nothing is installed into your Unreal project and nothing is left behind.
Staging lives in `Library/UE2Unity/`, which you can delete at any time.
The engine is located from the `.uproject`'s `EngineAssociation`, then from the
Epic launcher manifest, then the Windows registry, then a path you set by hand.

## Install

Unity's Package Manager, **Add package from git URL**:

```
https://github.com/richenberg/UE2Unity.git?path=/Packages/com.metal.ue2unity
```

| You need | Version |
|---|---|
| Unity | 6000.0 or newer, with URP 17 |
| Unreal Engine | 5.8, with the Python Editor Script Plugin enabled |
| Platform | Windows |

Then open **Tools > UE2Unity**, point at a `.uproject`, and press **Scan**.

## What converts today

| | State |
|---|---|
| Skeletal meshes, Humanoid avatars | Done, 16 skeletons validated |
| Animation sequences, root motion, notifies, curves | Done |
| BlendSpace to BlendTree, Montage sections | Done |
| Static meshes, UCX collision, LOD0 | Done |
| Materials, textures, packed masks | Done |
| Levels: transforms, lights, reflection probes | Done |
| Landscape to Terrain, sky, fog, exposure, grading | Working, being tuned |
| Water, Cascade particles, decals, foliage instancing | In progress |
| AnimBlueprint and Blueprint logic, Niagara, cloth, groom, Level Sequences | Out of scope |

Procedural materials, custom material nodes and world-aligned projection are
approximated, not translated. The roadmap and the open list live in
[docs/09-roadmap.md](docs/09-roadmap.md).

## Getting help

Something will not convert? Open an
[issue](https://github.com/richenberg/UE2Unity/issues/new/choose) with the
Unreal and Unity versions, the headless log and the asset that failed.
Never attach the asset itself if you did not make it.

There is also a channel for it in **[The Richenberg Den](https://discord.gg/y8JbC4UEYw)**,
the Discord for this and the other projects here.

<details>
<summary><b>Repository layout</b></summary>

```
Packages/com.metal.ue2unity/   the UPM package
  Editor/
    UI/          the editor window (UXML, USS)
    Unreal/      locating the engine, running it, reading its log
    Import/      Animation, Mesh, Material, Scene, Terrain, Particle importers
    Model/       manifest and registry DTOs
    Compare/     the Unreal vs Unity comparison bench
    Settings/
  Runtime/
    Shaders/     Water, TintMask, CloudCard, Planet, SkySphere, Particle
  Tools~/ue/     Python that runs inside Unreal: scan, export, capture, cascade
docs/            design notes, one file per pipeline
docs/brand/      the logo, in SVG and PNG
```

`Tools~` ends in a tilde on purpose: Unity ignores the folder, so the Python
never gets compiled or imported as an asset.

</details>

<details>
<summary><b>Working on it</b></summary>

Clone anywhere and add the package to a Unity 6 URP project through Package
Manager, **Add package from disk**, pointing at
`Packages/com.metal.ue2unity/package.json`. Editing the files in place
recompiles in the Editor.

Read [docs/README.md](docs/README.md) first. Every pipeline has its own file
with the conversion rules, what was verified and what is still open, and
[docs/02-decisoes.md](docs/02-decisoes.md) records why each choice was made.

[CONTRIBUTING.md](CONTRIBUTING.md) has the checklist for a pull request.

</details>

<div align="center">

<sub>MIT licensed. Unreal Engine and Unity are trademarks of their respective owners.
This project is not affiliated with Epic Games or Unity Technologies.</sub>

</div>
