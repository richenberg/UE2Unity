# Scene pipeline (phase 3, the last one)

- `StaticMeshActor` and `SkeletalMeshActor` become prefab instances with the transform converted
  (cm to m, Z-up to Y-up, rotations converted to left-handed).
- Lights: Directional, Point, Spot and Rect become their URP equivalents, with the intensity
  converted by a formula that is approximate and written down.
- Reflection captures become Reflection Probes.
- Blueprints bring across their hierarchy of visual components only, never the logic.
- Out of scope: landscape, foliage, decals (maybe in v2), post-process volumes (the basic ones
  only).

> A warning from Project Exodus: the opposite direction had -90 degree rotation bugs from
> handedness. Transform tests with reference cubes are needed.

## Implemented (2026-12-03)
**Export (`level_metadata`):**
- Loads the `World` and walks its actors.
- Every `MeshComponent` whose mesh lives in `/Game` becomes an entry with its world space
  transform and the per-slot material overrides. ISM and foliage instances each become one entry.
- Lights exported: Directional, Point, Spot, Rect and Sky.
- Content from `/Engine`, the sky included, stays out.
- The scene's meshes and materials come along as dependencies.

**Import (`SceneImporter`):**
- Writes a `.unity` with one prefab instance per entry.
- Transform conversion:
  - Unity position = (x, z, -y) / 100
  - quaternion = (x, z, -y, w), determinant +1
  - scale = (x, z, y)
- A material override replaces the slot's default material.
- Lights are turned so that Unreal's +X becomes Unity's +Z. The intensity is approximate.

**Automatic check:** the centre of each component's bounds in Unreal is compared with
`Renderer.bounds` in Unity. Pieces with a leader pose are left out, because they report the
leader's bounds.

### Verified: Paladin_overview
- 39 objects and 2 lights.
- Worst position error: 1.6 cm.
- Modular pieces with a partial skeleton are imported as Generic.

### Not yet
- Fog, sky, clouds, TextRender and cameras.
- Landscape (next up), decals and Blueprints with logic.
