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
### Pacotes estilizados (SoStylized, Dreamscape, Orasot), 2026-12-17
Os masters estilizados têm dezenas de entradas (ruído, vento, poças, neve, colormap de mundo), e a regra "primeiro parâmetro com *color*" errava a cor base: `Wind Color Noise` virava o albedo das pedras, e a casca virava o albedo das folhas.
- **Cor base por pontuação** (`PickBaseColor`): sufixo de cor (`_BC`, `_C`, `_D`) +3, nome do parâmetro (`BaseColor`/`Albedo` +3, `Color`/`Texture` +1), sRGB +1 e **+2 por palavra em comum com o nome do material** (`MI_TreeLeaves_01` → `T_Leaves_Round_01_C`). Ficam fora: ruído, vento, poças, matiz, variação, gradiente, neve, areia, musgo, colormap etc. Material *masked* sem textura de cor usa a máscara (folhas recortadas tingidas por vetor).
- **Texturas utilitárias ignoradas** (`/Engine/`, pasta `Utility`, `T_White`, `T_WhiteLinear`, `FlatNormal`): eram lidas como metal = 1 e emissão branca.
- **Tinta por relação** (`PickTint`): o vetor que divide uma palavra com o parâmetro da textura base (`Rock Texture` → `Rock Tint`), senão um vetor genérico (`Color Tint`, `Base Color`, `Leaf Color`). Vetores de reflexo, SSS, vento, neve etc. não contam.
- **Emissão** só com `Emissive Intensity` > 0, multiplicada por ela.
- **Terreno:** o export lê o nó `LandscapeLayerBlend` (campo `landscapeLayers` do material: por camada, a primeira cor e a primeira textura acima da entrada). Camada sem textura própria vira uma textura de cor sólida (LowPoly: cores constantes; Orasot: `GrassColor`). Camadas ganham a tinta `<Camada> Tint` em `diffuseRemapMax`. Ruído e colormap com o nome da camada não entram.
- **Névoa:** fog **linear** a partir da `start distance` da Unreal, terminando onde restaria ~5% da cena, com a densidade tirada da altura mediana dos atores (antes: exponencial a 1,7 m acima da origem, que cobria mapas cujo conteúdo fica longe da altura do fog).
- **Siglas curtas como palavra inteira:** `ORM`, `ARM`, `RMA`, `MSR`, `RAOH`, `RHAO` só batem como palavra (`Color Map` contém "orm" e era lido como ORM).
- **Exposição:** o ponto de medição fica 1,6 m acima do chão real no centro do mapa (raio para baixo / terreno), não 1,6 m acima do ponto mais baixo dos objetos, que em mapas com vale ficava abaixo do chão e medía escuro (+1,4 EV, pedras estouradas).
- **Resultado (lotes Cenarios_A do Lust Fall):** Orasot e LowPoly com chão e árvores coloridos; folhas do Dreamscape verdes e recortadas. **Limite:** o master de pedra do SoStylized projeta a textura no mundo (escala 20 m) e mistura colormap, listras e matiz; em URP Lit a pedra fica cinza-clara quase branca. Caminho: assar o material na Unreal (pendência no roadmap).
