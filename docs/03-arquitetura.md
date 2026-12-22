# Architecture

```
Unity Editor (EditorWindow, UI Toolkit)
  │ 1. Scan: runs Unreal headless with scan.py
  ▼
UnrealEditor-Cmd.exe <uproject> -run=pythonscript -script="Tools~/ue/scan.py ..."
  │ reads the Asset Registry -> staging/registry.json
  ▼
Unity: selection tree <- registry.json
  │ 2. Convert: writes selection.json and runs export.py
  ▼
Unreal: export.py -> staging/<Project>/{fbx,textures}/ + manifest.json
  ▼
Unity: the C# importers read manifest.json -> Assets/UE2Unity/<Project>/...
```

## Repository folders
```
UE2Unity/
  docs/
  Packages/com.metal.ue2unity/      the UPM package
    package.json
    Editor/
      UI/          (UXML, USS, EditorWindow)
      Unreal/      (locating the engine, running it, reading its log)
      Import/      (AnimationImporter, MeshImporter, MaterialImporter, SceneImporter)
      Model/       (manifest DTOs)
    Tools~/ue/     Python that runs inside Unreal
      scan.py
      export.py
      exporters/   (anim.py, skeletal.py, static.py, material.py, level.py)
    Tests/Editor/
```

## Staging
Lives in `<UnityProject>/Library/UE2Unity/staging/<Project>/`. It is not versioned and can be
deleted at any time.

## Output in Unity
```
Assets/UE2Unity/<Project>/
  Characters/<Skeleton>/{Meshes,Animations,Avatars,Controllers}
  Meshes/  Materials/  Textures/  Prefabs/  Scenes/
  _ue2unity.json   (hashes, "edited" flags, a map from the UE path to the Unity GUID)
```
Inside each category the paths mirror `/Game/...`.

## The `manifest.json` contract (draft)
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
The schema is versioned. Any incompatible change bumps `version`.

## Locating Unreal
Search order:
1. The `.uproject`'s `EngineAssociation`.
2. `C:\ProgramData\Epic\UnrealEngineLauncher\LauncherInstalled.dat`, written by the old launcher.
3. `%LOCALAPPDATA%\com.epicgames.eglv2\installations.jsonl`, written by the new launcher, the one
   with the Develop tab. One install per line, under `artifactId` `UE_<version>`.
4. The Windows registry, `HKCU\SOFTWARE\Epic Games\Unreal Engine\Builds`, read through `reg.exe`
   because `Microsoft.Win32.Registry` is missing from the .NET Standard profile.
5. `C:\ProgramData\Epic\UnrealEngine\Install.ini`, section `[Installations]`.
6. A path set by hand in Preferences.

In sources 3 and 5 the `EngineAssociation` can be a GUID instead of a version. When no key matches,
the version in each registered root's `Engine/Build/Build.version` decides.
