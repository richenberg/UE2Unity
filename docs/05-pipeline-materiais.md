# Material and static mesh pipeline (phase 2)

## Approach
URP Lit plus a texture mapping taken from the Material Instances. For complex materials, an
optional bake in Unreal.

## Conversions that are not optional
| Unreal | Unity URP Lit | How |
|---|---|---|
| Normal (DirectX, Y-) | Normal (OpenGL, Y+) | Flip the G channel, through `flipGreenChannel` on import or by reprocessing |
| Roughness | Smoothness | `1 - r` |
| ORM (R=AO, G=Rough, B=Metal) | Metallic map (R=Metal, G=AO, A=Smoothness) | Repack into a new texture |
| BaseColor | `_BaseMap` (sRGB) | Straight across |
| Emissive times intensity | `_EmissionMap` and HDR `_EmissionColor` | |
| Opacity, masked | Surface Transparent, Alpha Clipping | By blend mode |
| Two-sided | `Render Face = Both` | |

The Material Instance is read as parent plus overrides, with parameter names mapped by heuristic:
`BaseColor`, `Albedo`, `Diffuse`, `Normal`, `ORM`, `RMA` and so on.

## Static meshes
One FBX per asset, LOD0 in v1. Nanite exports the original mesh. Simple collision becomes colliders.

## Checking the result
A side by side of Unreal and Unity under equivalent lighting (a directional light and ACES
tonemapping). That was the main criticism in the Reddit comments.

## Implemented (2026-12-03)
- **Export (`export.py`):**
  - `Texture2D` comes out as PNG in `tex/`, with `srgb` and `isNormalMap`, the latter read from the
    compression setting.
  - `Material` and `MaterialInstanceConstant` become metadata: texture, scalar and vector
    parameters, already carrying the values inherited from the parent, plus the textures used
    without a parameter, `blendMode` and `twoSided`.
  - Meshes (`StaticMesh` and `SkeletalMesh`) record their slots (`slot`, `material`,
    `materialName`).
  - The dependencies from mesh to materials to textures join the selection on their own.
- **Import (`MaterialImporter.cs`):**
  - Writes one URP Lit `.mat` per material.
  - Every texture is classified by its parameter name and, failing that, by the suffix of its name
    (`_D`, `_N`, `_ORM`, `_RMA`, `_MSR`, `_R`, `_M`, `_AO`, `_E`).
  - Packed masks (ORM, RMA, MSR) are repacked into `<mat>_MetallicSmoothness.png` (R = metal,
    A = 1 - rough) and `<mat>_Occlusion.png`.
  - Masked becomes Alpha Clipping. Translucent and Additive become Transparent.
  - Normal maps are imported with `flipGreenChannel`.
- **Meshes** use `AddRemap` on their slots to point at the generated `.mat`, by material name and
  also by slot name.

### Verified
- SM_Door, SM_Cube and SM_TargetBaseMesh: right scale, parameter colours applied.
- SKM_Manny (Tavern), 2 slots: base texture, normal and MetallicSmoothness (from the MSR), with
  alpha clip.

### Limitations
- Procedural materials, such as the LevelPrototyping grid, come out as an approximation: a texture
  plus the main colour.
- Custom nodes, material functions and world-aligned projection are not translated.
- LODs: the export sends all of them (FbxLODGroup) and Unity builds the LODGroup. Not tested yet,
  because the test meshes have a single LOD.

### Collision (2026-12-03)
- **How it works:** static meshes export their simple collision as `UCX_<mesh>` nodes. On import
  each `UCX_` becomes a convex `MeshCollider` and loses its renderer.
- **Tested with** SM_Door, SM_Cube, SM_Ramp and SM_Cylinder. Each ended up with one collider the
  size of the mesh.

### Paladin RPG Set (Polyphoria), 2026-12-03
- 2 characters, 11 materials, 46 assets. Humanoid avatars valid.
- The master `M_Base_Complex_Master` uses an ID mask with 7 colours. The tint is baked per material,
  so the red and the blue and gold variants come out different.
- Bug fixed: `LogoTexture` (`T_UE_Logo_M`) was being read as a metallic map because of the `_M`
  suffix.

### Stylized packs (SoStylized, Dreamscape, Orasot), 2026-12-17
The stylized masters have dozens of entries (noise, wind, puddles, snow, a world colormap), and the
rule "first parameter containing *color*" picked the wrong base colour. `Wind Color Noise` became
the albedo of the rocks, and bark became the albedo of the leaves.
- **Base colour by score** (`PickBaseColor`): a colour suffix (`_BC`, `_C`, `_D`) scores +3, the
  parameter name scores +3 for `BaseColor` or `Albedo` and +1 for `Color` or `Texture`, sRGB scores
  +1, and **every word shared with the material name scores +2** (`MI_TreeLeaves_01` picks
  `T_Leaves_Round_01_C`). Left out: noise, wind, puddles, hue, variation, gradient, snow, sand,
  moss, colormap and the like. A masked material with no colour texture uses the mask, for cut out
  leaves tinted by a vector.
- **Utility textures ignored** (`/Engine/`, the `Utility` folder, `T_White`, `T_WhiteLinear`,
  `FlatNormal`). They were being read as metal = 1 and white emission.
- **Tint by relation** (`PickTint`): the vector that shares a word with the base texture's parameter
  (`Rock Texture` goes with `Rock Tint`), otherwise a generic vector (`Color Tint`, `Base Color`,
  `Leaf Color`). Vectors for reflection, SSS, wind and snow do not count.
- **Emission** only when `Emissive Intensity` is above 0, multiplied by it.
- **Terrain:** the export reads the `LandscapeLayerBlend` node (the material's `landscapeLayers`
  field: per layer, the first colour and the first texture above the input). A layer with no texture
  of its own becomes a solid colour texture (LowPoly uses constant colours, Orasot uses
  `GrassColor`). Layers take the `<Layer> Tint` into `diffuseRemapMax`. Noise and colormaps carrying
  the layer name stay out.
- **Fog:** **linear** fog from Unreal's start distance, ending where about 5% of the scene would be
  left, with the density taken from the median height of the actors. It used to be exponential at
  1.7 m above the origin, which swallowed maps whose content sits far from the fog height.
- **Short acronyms match as whole words only:** `ORM`, `ARM`, `RMA`, `MSR`, `RAOH`, `RHAO`.
  `Color Map` contains "orm" and was being read as ORM.
- **Exposure:** the metering point sits 1.6 m above the real ground at the centre of the map (a ray
  downward, or the terrain), not 1.6 m above the lowest object. On maps with a valley that fell
  below the ground and metered dark, giving +1.4 EV and blown out rocks.
- **Result (the Cenarios_A batches of Lust Fall):** Orasot and LowPoly come through with coloured
  ground and trees, and the Dreamscape leaves are green and cut out. **The limit:** the SoStylized
  rock master projects its texture in world space at a 20 m scale and mixes a colormap, stripes and
  hue. Under URP Lit the rock ends up a pale grey, close to white. The way out is baking the
  material in Unreal, which is on the roadmap.
