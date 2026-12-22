# Screenshots

Side-by-side shots used in the README and in the docs.

| file | what it shows |
| --- | --- |
| `demomap-before-after-unreal.png` | Dreamscape **DemoMap**: Unity before the v22 import, Unity after it, and the Unreal original, same camera. |
| `demomap-bridge-ivy-before-after.png` | The same map's bridge: the ivy was taking the colour of the ground under it (importer v21 and older) and is green again in v22. |
| `demomap-unity.png` / `demomap-unreal-reference.png` | The two full frames the comparison is cut from. |
| `window-1-project.png` | The wizard's first step: the projects it found, each tagged with the engine version it needs and whether that version is installed. |
| `window-2-assets.png` | The second step: the Asset Registry as a tree mirroring `/Game`, with the type filters and per-folder counts. |
| `window-3-options.png` | The third step: destination folder, rig type, root motion, notifies and dependencies. |

[`docs/compare.html`](../compare.html), published at
<https://richenberg.github.io/UE2Unity/compare.html>, wipes between a pair with a drag slider.

It reads `pairs/pairs.json`, which the comparison bench writes: open the bench asset and press
**Exportar pares para a página**, then copy everything from `UE2Unity_Bancada/pagina/` into
`docs/images/pairs/`. Both frames of a pair come from the same camera, with the same position, angle, horizontal field
of view and resolution, so the two line up to the pixel and the page needs no editing to show
them.

`pairs/` holds six of the 22 pairs the bench photographed on 2026-12-18, at 1280x720: the
Dreamscape DemoMap and its prop showcase, two Orasot landscapes, the grass at ground level, and the
SoStylized rock spires, which is the one that still comes out wrong. The `note` field of each entry
is written by hand and says what the shot shows. The bench leaves it empty.

`demomap-unity.png` and `demomap-unreal-reference.png` are the old hand-taken pair. The page falls
back to them only when `pairs/` is missing, and marks their framing as approximate.

How a shot is taken: open the converted scene, render from a fixed camera into an
**ARGBHalf** render texture with `allowHDR` (a plain ARGB32 target clips the scene before the
fixed exposure and everything comes out flat and dark), then convert to sRGB.

TODO: one gallery per asset pack (Dreamscape, Orasot, SoStylized, the rock packs), each with the
Unreal frame, the Unity frame and a short note on what the converter had to solve. The Unreal
frames have to be retaken from the same camera as the Unity ones.
