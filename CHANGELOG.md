# Changelog

Notable changes to UE2Unity. Based on [Keep a Changelog](https://keepachangelog.com/).

## [Unreleased]

### Fixed
- The engine is found again under the new Epic launcher (the one with the
  Develop tab), which no longer writes `LauncherInstalled.dat`: installs are
  now also read from `installations.jsonl`, the `Unreal Engine\Builds`
  registry key and `Install.ini`, and an association that is a GUID is matched
  against each root's `Build.version`.

### Added
- Published the repository: README, license, contributing guide, issue and
  pull request templates, brand assets.

## [0.1.0]

The package as it stands after the first three phases.

### Added
- **Editor window** (`Tools > UE2Unity`) in UI Toolkit: asset tree mirroring
  `/Game`, cascading checkboxes, type filter, search, status badges, a diff of
  what will be written, and the Unreal log streamed into a console tab.
- **Unreal driver**: locates the engine from the `.uproject`, the Epic launcher
  manifest, the registry or a manual path, then runs it headless through the
  Python Editor Script Plugin.
- **Scan and export** (`scan.py`, `export.py`): Asset Registry to
  `registry.json`, selected assets to FBX and PNG plus a versioned
  `manifest.json`. Dependencies are pulled in automatically.
- **Animation**:
  - SkeletalMesh with Humanoid avatars, validated on 16 skeletons, the UE4 and
    UE5 Mannequin among them.
  - AnimSequence with root motion.
  - Notifies as `AnimationEvent` and curves as clip curves.
  - BlendSpace as a 1D or 2D BlendTree, Montage sections as events.
- **Meshes and materials**: static meshes with UCX hulls as colliders,
  URP Lit materials built from Material Instance parent plus overrides,
  roughness to smoothness, ORM/RMA/MSR repacked, normal green channel flipped,
  masked to alpha clipping.
- **Levels**: actors as prefab instances with converted transforms, lights,
  reflection probes, Landscape as Terrain, sky, height fog, and exposure and
  grading computed from the PostProcessVolume. Spline meshes bent to their
  curve. Engine basic shapes mapped to primitives.
- **Shaders**: Water, TintMask, CloudCard, Planet, SkySphere and Particle.
- **Comparison bench**: fixed cameras per map, reference photos from the Unreal
  viewport at high resolution, side by side grids, `relatorio.csv` and
  `historico.csv`.
- **Incremental conversion**: per asset hashes and an "edited in Unity" flag in
  `_ue2unity.json`, so hand edits are not overwritten.
