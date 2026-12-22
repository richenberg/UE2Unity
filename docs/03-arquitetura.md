# Arquitetura

```
Unity Editor (EditorWindow, UI Toolkit)
  │ 1. Scan: roda a Unreal headless com scan.py
  ▼
UnrealEditor-Cmd.exe <uproject> -run=pythonscript -script="Tools~/ue/scan.py ..."
  │ lê o Asset Registry → staging/registry.json
  ▼
Unity: árvore de seleção ← registry.json
  │ 2. Convert: grava selection.json e roda export.py
  ▼
Unreal: export.py → staging/<Projeto>/{fbx,textures}/ + manifest.json
  ▼
Unity: Importers (C#) leem manifest.json → Assets/UE2Unity/<Projeto>/...
```

## Pastas do repositório
```
UE2Unity/
  docs/
  Packages/com.metal.ue2unity/      pacote UPM
    package.json
    Editor/
      UI/          (UXML, USS, EditorWindow)
      Unreal/      (localizar a engine, rodar o processo, ler os logs)
      Import/      (AnimationImporter, MeshImporter, MaterialImporter, SceneImporter)
      Model/       (DTOs do manifest)
    Tools~/ue/     scripts Python que rodam dentro da Unreal
      scan.py
      export.py
      exporters/   (anim.py, skeletal.py, static.py, material.py, level.py)
    Tests/Editor/
```

## Staging
Fica em `<UnityProject>/Library/UE2Unity/staging/<Projeto>/`. Não é versionado e pode ser apagado a qualquer momento.

## Saída na Unity
```
Assets/UE2Unity/<Projeto>/
  Characters/<Skeleton>/{Meshes,Animations,Avatars,Controllers}
  Meshes/  Materials/  Textures/  Prefabs/  Scenes/
  _ue2unity.json   (hashes, flags "edited", mapa caminho UE → GUID Unity)
```
Os caminhos espelham `/Game/...` dentro de cada categoria.

## Contrato `manifest.json` (rascunho)
```json
{
  "version": 1, "engine": "5.8", "project": "Export",
  "assets": [
    { "uePath": "/Game/Anims/Run", "type": "AnimSequence", "hash": "…",
      "file": "fbx/Anims/Run.fbx", "skeleton": "/Game/Chars/SK_Mannequin_Skeleton",
      "frames": 30, "fps": 30, "rootMotion": true,
      "notifies": [{ "name": "Footstep", "time": 0.42 }],
      "curves": ["Jaw_Open"] }
  ]
}
```
O schema é versionado: qualquer mudança incompatível incrementa `version`.

## Localizar a Unreal
Ordem de busca:
1. `EngineAssociation` do `.uproject`.
2. `C:\ProgramData\Epic\UnrealEngineLauncher\LauncherInstalled.dat` (launcher
   antigo).
3. `%LOCALAPPDATA%\com.epicgames.eglv2\installations.jsonl` (launcher novo, o
   da aba Develop): uma instalação por linha, `artifactId` `UE_<versão>`.
4. Registro do Windows: `HKCU\SOFTWARE\Epic Games\Unreal Engine\Builds`,
   lido via `reg.exe` porque `Microsoft.Win32.Registry` não existe no perfil
   .NET Standard.
5. `C:\ProgramData\Epic\UnrealEngine\Install.ini`, seção `[Installations]`.
6. Caminho manual nas Preferences.

Nas fontes 3 e 5 o `EngineAssociation` pode ser um GUID em vez de uma versão;
quando nenhuma chave bate, a versão em `Engine/Build/Build.version` de cada
raiz registrada decide.
