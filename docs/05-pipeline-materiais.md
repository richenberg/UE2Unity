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

## Implementado (2026-12-03)
- **Export (`export.py`):**
  - `Texture2D` sai em PNG (`tex/`), com `srgb` e `isNormalMap`, este lido do compression setting.
  - `Material` e `MaterialInstanceConstant` viram metadados: parâmetros de textura, escalar e vetor (já com os valores herdados do parent), as texturas usadas sem parâmetro, `blendMode` e `twoSided`.
  - Meshes (`StaticMesh` e `SkeletalMesh`) gravam os slots (`slot`, `material`, `materialName`).
  - As dependências mesh → materiais → texturas entram sozinhas na seleção.
- **Import (`MaterialImporter.cs`):**
  - Gera um `.mat` URP Lit por material.
  - Cada textura é classificada pelo nome do parâmetro e, se não bater, pelo sufixo do nome (`_D`, `_N`, `_ORM`, `_RMA`, `_MSR`, `_R`, `_M`, `_AO`, `_E`).
  - Máscaras empacotadas (ORM/RMA/MSR) são reempacotadas em `<mat>_MetallicSmoothness.png` (R = metal, A = 1 − rough) e em `<mat>_Occlusion.png`.
  - Masked vira Alpha Clipping; Translucent/Additive viram Transparent.
  - Normal maps são importados com `flipGreenChannel`.
- **Meshes:** usam `AddRemap` nos slots para apontar aos `.mat` gerados, pelo nome do material e também pelo nome do slot.

### Verificado
- SM_Door, SM_Cube e SM_TargetBaseMesh: escala correta, cores dos parâmetros aplicadas.
- SKM_Manny (Tavern), 2 slots: textura base, normal e MetallicSmoothness (da MSR), com alpha clip.

### Limitações
- Materiais procedurais, como o grid do LevelPrototyping, viram uma aproximação: textura mais a cor principal.
- Custom nodes, material functions e world-aligned não são traduzidos.
- LODs: o export manda todos (FbxLODGroup), e a Unity monta o LODGroup. Ainda não foi testado, porque os meshes de teste têm 1 LOD só.
### Colisão (2026-12-03)
- **Como funciona:** os static meshes exportam a colisão simples como nós `UCX_<mesh>`. No import, cada `UCX_` vira um `MeshCollider` convexo e perde o renderer.
- **Testado com:** SM_Door, SM_Cube, SM_Ramp e SM_Cylinder. Cada um ficou com 1 collider do tamanho do mesh.
### Paladin RPG Set (Polyphoria), 2026-12-03
- 2 personagens, 11 materiais e 46 assets. Avatares Humanoid válidos.
- O master `M_Base_Complex_Master` usa uma máscara ID com 7 cores. O tint é assado por material: as variantes vermelha e azul/dourada saem diferentes.
- Bug corrigido: `LogoTexture` (`T_UE_Logo_M`) era lida como mapa metálico por causa do sufixo `_M`.