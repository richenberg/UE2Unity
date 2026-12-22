# Conventions

## C# code
- Namespace `UE2Unity.Editor.*`, assembly `UE2Unity.Editor.asmdef`, Editor only.
- One responsibility per class. The importers know nothing about the UI, and the UI only talks to
  `ConversionService`.
- No hardcoded paths. Everything goes through `UE2UnitySettings` (ScriptableSingleton and
  Preferences).
- `AssetDatabase.StartAssetEditing` and `StopAssetEditing` around a batch, always in a
  `try/finally`.
- The external process runs asynchronously, can be cancelled, and streams its log.

## Python (Unreal side)
- Works with the Python built into UE 5.8, with no outside dependency.
- Input and output through JSON only (`--in selection.json --out manifest.json`), with no global
  state.
- One exporter per type, under `exporters/`.
- A failure on one asset becomes an `error` entry in the manifest instead of taking the batch down.

## Contract
- `manifest.json` is the only interface between the two sides, and its schema is versioned.
- When the schema changes, update [03-arquitetura.md](03-arquitetura.md).

## Folders and names
- Output always under `Assets/UE2Unity/<Project>/`, never outside it.
- Names keep Unreal's own (`SK_`, `SM_`, `A_`, `M_`, `MI_`, `T_`). Unity prefixes appear only on
  generated assets (`AC_` for an Animator Controller, `AV_` for an Avatar).

## Tests
- EditMode tests in `Tests/Editor`, with manifest fixtures and small FBX files.
- Each phase also has a manual checklist of what counts as done, run end to end against a real
  Unreal project.

## Git
- Small commits, in English, in the imperative (`Add anim notify import`).
- One branch per phase (`phase/1-animation`).
- `Library/`, `staging/` and large test FBX files stay out of the repository.

## Decisions
Every choice that is not obvious becomes an entry in [02-decisoes.md](02-decisoes.md).
