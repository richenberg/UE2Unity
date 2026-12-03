# Referências

- **Reddit r/Unity3D: ferramenta de conversão de materiais** (https://www.reddit.com/r/Unity3D/comments/1hknhxf/)
  - Inverter o canal verde da normal (DirectX → OpenGL).
  - Converter roughness para smoothness com `1−r`.
  - Mostrar comparativos com iluminação equivalente; foi a principal crítica ao autor.
- **Fab, "Unreal To Unity Exporter 2026"** (https://www.fab.com/listings/6acd4c02-aaad-4169-99c4-df5082f64692)
  - Plugin do lado da Unreal com saída em FBX.
  - Exporta as anims compatíveis com o skeleton, incluindo notifies.
  - Materiais via shaders customizados, ou Standard + bake.
  - Limitações: cloth, partículas, groom, sequences, intensidade de luz.
- **ArtStation, Thiago Klafke** (https://www.artstation.com/blogs/thiagoklafke/v33Py/): não foi possível ler (403).
- **Project Exodus** (Unity → Unreal, BSD): https://github.com/NegInfinity/ProjectExodus
  - Referência de código para conversão de eixos e skeletal no sentido inverso.
  - Skeletal foi a parte mais frágil: personagens divididos em vários objetos, state machine não recriada, rotação de -90° por handedness.
