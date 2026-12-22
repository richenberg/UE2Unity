# The comparison bench (Unreal against Unity)

It answers one question: does a change to the converter improve one pack without making another
worse.

- The asset: **Create > UE2Unity > Bancada de comparação**. "Preencher com os mapas convertidos"
  finds the scenes under every folder holding a `_ue2unity.json` (that folder mirrors `/Game`, so
  `.../Unreal/A/Map.unity` came from `/Game/A/Map`). "Câmeras automáticas" creates `cima`, `perto`
  and `contra_sol` from what is in the scene (where there is terrain, only what stands on it).
- **Unreal photos** (`Tools~/ue/capture.py`): the full editor offscreen, started with
  `-ExecCmds="py capture.py"`. With `-ExecutePythonScript`, 5.8 closes as soon as the script
  returns, before a single tick. It puts the camera in the level viewport, in game mode, and takes
  a `HighResShot`. Do not use SceneCapture2D: it skips actors marked "Hidden in Scene Capture",
  and it misses Lumen and the sky as the editor shows them, so the frame came out dark and without
  mountains. Before each photo it calls `AutomationLibrary.finish_loading_before_screenshot()`.
  Without that, shaders still compiling come out grey and the landscape checkered. The FOV is the
  viewport's, 90 degrees horizontal by default.
- **Unity photos**: open each scene, use a temporary HDR camera (ARGBHalf) with post-processing,
  turn `allowAsyncCompilation` off, then convert to sRGB.
- **Compare**: `grades/` (Unreal on the left, Unity on the right), `relatorio.csv` (brightness,
  ratio, mean difference from 0 to 255, average colour) and `historico.csv` (one line per run, the
  difference per map, where lower means closer).
- **Exportar pares para a página**: writes `pagina/`, both photos of every camera as JPEG plus
  `pairs.json`. Copied into the repository's `docs/images/pairs/`, it becomes one slider per camera
  in [`compare.html`](compare.html). Both sides come from the same camera, so the wipe lines up
  exactly. It warns in the Console if the two sides come out at different sizes.
- The rule: every change to the importer, reimport the maps, run "Fotos da Unity + comparar", and
  keep the change only if no map got worse in the history.
