# Decision log

Format: **ID - Decision.** *Why.* To change a decision, add a new entry that replaces the old one.
Do not delete the old entry.

- **D01 - Export from inside Unreal (headless Python) instead of parsing `.uasset`.** *The format is
  proprietary and changes with every version. The official export is stable.*
- **D02 - The UI is an EditorWindow in Unity that fires `UnrealEditor-Cmd.exe -run=pythonscript`.**
  *The user works without leaving Unity and needs no separate app.*
- **D03 - Python, not a C++ plugin.** *It needs no compilation per version. Use C++ only if the
  Python API does not expose something we need.*
- **D04 - Target: UE 5.8 into Unity 6 with URP.**
- **D05 - Order of work: animation, then materials and static meshes, then the scene.**
- **D06 - Humanoid rig by default** (the UE5 Mannequin bone map), with Generic available per
  skeleton.
- **D07 - Animation v1:** Sequences, Notifies into AnimationEvents, Curves, BlendSpace into
  BlendTree, Montage as one whole clip with its sections noted. AnimBP stays out, at most a skeleton
  Animator Controller.
- **D08 - Root motion is detected automatically.** If the `root` bone moves, the clip is root
  motion. If it does not, the clip comes out in place with Bake Into Pose.
- **D09 - One mesh FBX per skeleton and one FBX per animation, reusing the Avatar** (Copy From Other
  Avatar). Dependencies (skeleton, mesh) join the selection on their own.
- **D10 - Reimport is incremental, by a hash of the source.** Assets marked "edited in Unity" are
  never overwritten.
- **D11 - Axes and scale:** FBX in centimetres out of Unreal, Convert Units on in Unity. The check
  is a Mannequin about 1.8 m tall facing +Z.
- **D12 - Materials:** URP Lit plus a texture mapping, with an optional bake in Unreal for complex
  materials.
- **D13 - Distribution:** the UPM package `com.metal.ue2unity`, with the Python under `Tools~/`.
- **D14 - UI in UI Toolkit,** with a fixed dark theme in the style of the Rive editor.
- **D15 - A 3D animation preview in the window waits for v1.1.**
- **D16 - Export through the full editor offscreen** (`UnrealEditor.exe -RenderOffscreen
  -ExecutePythonScript`), not a commandlet. *On 5.8, exporting a SkeletalMesh to FBX asserts
  (`MeshObject`) under a commandlet or NullRHI.* The scan stays a commandlet, which is faster.
- **D17 - `bakeAxisConversion = true` on meshes and animations,** replacing part of D11. *Without
  it the model picks up -90 degrees in X and root motion goes "upward".*
- **D18 - Unity's automatic Humanoid mapping,** with the Mannequin map as the fallback. *Forcing our
  map over the automatic one retargeted the head upside down. The automatic one gets the UE5 names
  right.*
- **D19 - Root Transform Rotation: Bake Into Pose, Based Upon Original, Offset 180 degrees.** *Body
  Orientation varies per clip on strafes. "Original" is consistent, and UE faces +Y where Unity
  faces -Z, hence the offset.*
- **D20 - Root motion: Automatic, Always in place, or Always root motion.** Height and rotation are
  always baked. XZ is either extracted (root motion) or baked from the centre of mass (in place).
- **D21 - Output mirrors `/Game` straight into `Assets/UE2Unity/`,** with no per-project subfolder.
- **D22 - BlendSpace into an AnimatorController with a BlendTree** (1D: Simple1D, 2D:
  FreeformCartesian2D), with Unreal's own parameter names and values (Speed in cm/s). AimOffsets are
  skipped, being additive in mesh space.
- **D23 - Montage into a `.anim`** copied from the first segment's clip, with `OnUESection`. Section
  times come from the T3D export, since `CompositeSections` is not exposed to Python.
- **D24 - Vertical root motion** is extracted when the root rises or falls more than 10 cm, as on
  climbs. Otherwise the height stays in the pose.
- **D25 - `get_num_frames()` on 5.8 counts intervals,** so `lastFrame = frames`. With `frames - 1`
  the notifies ran about 3% late.
- **D26 - Materials: metadata, not the graph.** Unity builds a URP Lit from the textures, classified
  by the parameter name, falling back to the suffix of the name, and ORM/RMA/MSR masks are repacked.
  *Unreal's graph has no direct equivalent, while the resolved parameters of the instance are
  stable.*
- **D27 - The mesh points at the generated `.mat` through `AddRemap`,** by material name and by slot
  name, rather than extracting the materials from the FBX.
- **D28 - Simple collision through `UCX_` nodes in the FBX becomes a convex MeshCollider, and LODs
  come from the FbxLODGroup.** *These are the conventions Unreal itself uses in FBX, so no extra
  metadata is needed.*
- **D29 - Tint masks (an ID mask with a colour per R/G/B/A/Y/M/C channel) are baked into the
  albedo** (`<mat>_BaseColor.png`), using the vector's alpha as the strength. Pattern, detail, logo
  and decal textures take no slot. *URP Lit has no tint by mask, and baking keeps the standard Lit.
  A dedicated shader stays on the list as a future option, through shader adapters.*
- **D30 - Scene: components are flattened into world space,** one prefab per component, without
  rebuilding the Blueprint hierarchy. The position is checked against each component's bounds. *It
  is simple and deterministic, and Blueprints have no equivalent.*
- **D31 - Sections with cloth (Chaos Cloth):** the FBX exporter drops them. To export them, the
  geometry is copied through Geometry Script into a new LOD of a temporary mesh, which is born with
  no cloth binding, and LOD0 is removed. The manifest records the `clothSlots`. *The Python API
  cannot unbind cloth.*
- **D32 - Scene:** TextRender becomes a TextMesh, and a global Volume applies ACES tonemapping,
  the equivalent of Unreal's filmic. Materials with no parameters use the constant wired into Base
  Color.
