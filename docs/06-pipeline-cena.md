# Pipeline de cena (Fase 3, última)

- Os atores `StaticMeshActor` e `SkeletalMeshActor` viram instâncias de prefab com o transform convertido (cm→m, Z-up→Y-up, rotações convertidas para left-handed).
- Luzes: Directional, Point, Spot e Rect viram as equivalentes do URP, com a intensidade convertida por fórmula aproximada e documentada.
- Reflection captures viram Reflection Probes.
- Blueprints viram apenas a hierarquia de componentes visuais, nunca a lógica.
- Fora do escopo: landscape, foliage, decals (talvez na v2), post-process volumes (só os básicos).

> Alerta do Project Exodus: o caminho inverso teve bugs de rotação de -90° por handedness. É preciso escrever testes de transform com cubos de referência.

## Implementado (2026-12-03)
**Export (`level_metadata`):**
- Carrega o `World` e percorre os atores.
- Cada `MeshComponent` com mesh em `/Game` vira uma entrada com transform em world space e overrides de material por slot. Instâncias de ISM/foliage viram uma entrada cada.
- Luzes exportadas: Directional, Point, Spot, Rect e Sky.
- Conteúdo de `/Engine`, como o céu, fica de fora.
- Os meshes e materiais da cena entram como dependências.

**Import (`SceneImporter`):**
- Gera uma `.unity` com uma instância de prefab por entrada.
- Conversão de transform:
  - posição Unity = (x, z, −y) / 100;
  - quaternion = (x, z, −y, w) (det +1);
  - escala = (x, z, y).
- Overrides de material trocam pelo material default do slot.
- As luzes são giradas para que o +X da Unreal vire o +Z da Unity. A intensidade é aproximada.

**Checagem automática:** o centro dos bounds de cada componente na Unreal é comparado com o `Renderer.bounds` na Unity. Peças com leader pose ficam de fora, porque reportam os bounds do leader.

### Verificado: Paladin_overview
- 39 objetos e 2 luzes.
- Pior desvio de posição: 1,6 cm.
- Peças modulares com esqueleto parcial são importadas como Generic.

### Ainda não
- Fog, céu, nuvens, TextRender e câmeras.
- Landscape (próximo item), decals e Blueprints com lógica.