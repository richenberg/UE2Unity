# Bancada de comparação (Unreal × Unity)

Para saber se uma mudança no conversor melhora um pacote sem piorar outro.

- Asset: **Create > UE2Unity > Bancada de comparação**. "Preencher com os mapas convertidos" acha as cenas debaixo de
  cada pasta com `_ue2unity.json` (a pasta espelha `/Game`, então `.../Unreal/A/Map.unity` veio de `/Game/A/Map`).
  "Câmeras automáticas" cria `cima`, `perto` e `contra_sol` pelo conteúdo da cena (com terreno, só o que está sobre ele).
- **Fotos da Unreal** (`Tools~/ue/capture.py`): editor completo fora da tela, iniciado com `-ExecCmds="py capture.py"`
  (com `-ExecutePythonScript` a 5.8 fecha logo que o script retorna, antes de qualquer tick). Põe a câmera no viewport
  do nível (modo jogo) e tira `HighResShot`. Não usar SceneCapture2D: ela pula atores "Hidden in Scene Capture", Lumen e
  o céu como o editor mostra (saía escura e sem montanhas). Antes de cada foto chama
  `AutomationLibrary.finish_loading_before_screenshot()`: sem isso os shaders ainda compilando saem cinza e o
  landscape xadrez. FOV = o do viewport (90° horizontal por padrão).
- **Fotos da Unity**: abre cada cena, câmera temporária HDR (ARGBHalf) com pós-processamento, `allowAsyncCompilation`
  desligado, converte para sRGB.
- **Comparar**: `grades/` (Unreal à esquerda, Unity à direita), `relatorio.csv` (brilho, razão, diferença média 0–255,
  cor média) e `historico.csv` (uma linha por rodada, diferença por mapa: menor = mais parecido).
- Regra de uso: toda mudança no importador → reimportar os mapas → "Fotos da Unity + comparar" → só fica se nenhum mapa
  piorar no histórico.
