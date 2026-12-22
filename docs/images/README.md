# Screenshots

Side-by-side shots used in the README and in the docs.

| file | what it shows |
| --- | --- |
| `demomap-before-after-unreal.png` | Dreamscape **DemoMap**: Unity before the v22 import, Unity after it, and the Unreal original, same camera. |
| `demomap-bridge-ivy-before-after.png` | The same map's bridge: the ivy was taking the colour of the ground under it (importer v21 and older) and is green again in v22. |
| `demomap-unity.png` / `demomap-unreal-reference.png` | The two full frames the comparison is cut from. |

How a shot is taken: open the converted scene, render from a fixed camera into an
**ARGBHalf** render texture with `allowHDR` (a plain ARGB32 target clips the scene before the
fixed exposure and everything comes out flat and dark), then convert to sRGB.

TODO: one gallery per asset pack (Dreamscape, Orasot, SoStylized, the rock packs), each with the
Unreal frame, the Unity frame and a short note on what the converter had to solve. The Unreal
frames have to be retaken from the same camera as the Unity ones.
