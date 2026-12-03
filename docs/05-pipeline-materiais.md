# Pipeline de materiais e static meshes (Fase 2)

## Estratégia
URP Lit + mapeamento de texturas a partir das Material Instances. Para materiais complexos, bake opcional pela Unreal.

## Conversões obrigatórias
| Unreal | Unity URP Lit | Como |
|---|---|---|
| Normal (DirectX, Y−) | Normal (OpenGL, Y+) | Inverter o canal G (no import: `flipGreenChannel` ou reprocessar) |
| Roughness | Smoothness | `1 − r` |
| ORM (R=AO, G=Rough, B=Metal) | Metallic map (R=Metal, G=AO, A=Smoothness) | Reempacotar numa nova textura |
| BaseColor | `_BaseMap` (sRGB) | Direto |
| Emissive × intensidade | `_EmissionMap` + `_EmissionColor` HDR | |
| Opacity / masked | Surface Transparent / Alpha Clipping | Pelo blend mode |
| Two-sided | `Render Face = Both` | |

A Material Instance é lida pelo parent + overrides, com nomes de parâmetros mapeados por heurística: `BaseColor`, `Albedo`, `Diffuse`, `Normal`, `ORM`, `RMA`, etc.

## Static meshes
FBX por asset, com LOD0 na v1. Nanite exporta o mesh original. As colisões simples viram colliders.

## Validação
Comparativo lado a lado entre Unreal e Unity, com iluminação equivalente (direcional + tonemapping ACES). Foi a principal crítica nos comentários do Reddit.
