# Roadmap

| Fase | Entrega | Pronto quando |
|---|---|---|
| 0 | Especificação (estes docs) | ✅ |
| 1a | Scaffold do pacote UPM, localizar a Unreal, rodar o processo headless, `scan.py`, wizard | ✅ |
| 1b | Export/import de SkeletalMesh + Humanoid | ✅ 16 skeletons (UE5 e UE4 Mannequin) |
| 1c | AnimSequence + root motion + notifies | ✅ (curves: só nomes, valores pendentes) |
| 1d | BlendSpace → BlendTree, Montage com seções, reimport incremental | ✅ (Montage multi-segmento usa só o 1º) |
| 1.1 | Preview 3D no Stage | |
| 2 | Static mesh + materiais + texturas | 🟡 import e colisão prontos; falta o comparativo visual (LODs sem asset de teste) |
| 3 | Cenas | 🟡 Paladin_overview e LUSH DemoMap reconstruídos (Landscape → Terrain, céu, fog, exposição); pendências abaixo |

## Pendências (anotadas em 2026-12-03, testando LUSH_StylizedEnvironmentSet/DemoMap)

### Cena / folhagem
- **InstancedFoliageActor**: na UE é um único ator (sistema de pintura de foliage); na Unity virou ~3.255
  objetos soltos. Avaliar: (a) instâncias como Terrain Details/Trees do Terrain da Unity (pintura de
  foliage equivalente), (b) GPU instancing via `Graphics.RenderMeshInstanced` num componente próprio,
  ou no mínimo (c) agrupar as instâncias como filhos de um objeto por tipo de foliage.
- **Grama ausente**: a grama da UE vem do *Landscape Grass Type* (gerada pelo material do Landscape,
  não é foliage pintada). Exportar os Grass Types e recriar como Terrain Details.
- **Vento em árvores e folhas**: o material da UE tem movimento leve (WPO / SimpleWind). Precisa de um
  shader UE2Unity de folhagem com vento (família de shader, como TintMask e Water).
- **Palmeiras quase pretas**: investigar material das folhas (MI_Palm_*_Leaf).
- **51 objetos com desvio > 5 cm** (pior 19,8 cm) no DemoMap: investigar.
- **Rocha automática por inclinação**: o material do Landscape aplica Cliff pela inclinação
  (CliffFalloff/CliffMaskContrast/CliffOffset); pintar essa camada no import a partir da normal.
- **Rochas**: RockColor e a camada de musgo por cima (TopLayerTexture) ainda não aplicados.
- **Encostas ensolaradas claras demais**: revisar exposição/brilho do terreno.
- **Masters estilizados com projeção no mundo** (SoStylized `M_Rock`, `M_Landscape`: textura em escala de mundo,
  colormap, listras, matiz): URP Lit não reproduz; pedras ficam quase brancas. Assar o material na Unreal
  (textura base por mesh) ou um shader triplanar próprio (anotado em 2026-12-17).

### Arquivos
- **Assets soltos na pasta Maps**: as TerrainLayers e os mask maps (`DemoMap_Landscape_Layer_*`,
  `*_Mask.png`) e o TerrainData estão sendo gravados ao lado da cena. Mover para uma subpasta
  (ex.: `Maps/DemoMap_Terrain/`).

### Export
- **Camadas do Landscape lentas** (~7,5 min para 7 camadas a 256²): otimizar (consulta só das camadas
  alocadas por componente) ou pular quando o Landscape não mudou (hash).
- A Unreal dá segfault ao fechar depois de exportar o DemoMap (export conclui antes; não afeta o resultado).

### Materiais
- **Água animada** (próximo item combinado): shader `UE2Unity/Water` genérico — ondas por dois normals
  em movimento, cor por profundidade (absorção/espalhamento), espuma nas interseções, refração e
  fresnel. Depth/Opaque Texture ligados só no `UE2Unity_RPAsset`.
- **Saturação vermelho/roxo** (Paladin): ACES do URP vs filmic da UE; testar LUT que imita o filmic.
- **Nuvens / sky sphere da UE**: não replicados; opção de capturar um cubemap na UE e usar como skybox.
