# Pipeline de cena (Fase 3, última)

- Os atores `StaticMeshActor` e `SkeletalMeshActor` viram instâncias de prefab com o transform convertido (cm→m, Z-up→Y-up, rotações convertidas para left-handed).
- Luzes: Directional, Point, Spot e Rect viram as equivalentes do URP, com a intensidade convertida por fórmula aproximada e documentada.
- Reflection captures viram Reflection Probes.
- Blueprints viram apenas a hierarquia de componentes visuais, nunca a lógica.
- Fora do escopo: landscape, foliage, decals (talvez na v2), post-process volumes (só os básicos).

> Alerta do Project Exodus: o caminho inverso teve bugs de rotação de -90° por handedness. É preciso escrever testes de transform com cubos de referência.
