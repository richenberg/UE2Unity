# Contributing

Thanks for looking. This is a tool built for one person's pipeline first, so
the fastest way to help is a good bug report.

## Before anything else

**Never attach an asset you did not make.** Marketplace, Fab and Quixel content
cannot be redistributed, and an issue on a public repository is redistribution.
Describe the asset instead, or build a minimal one in a blank project and
attach that.

## Reporting a bug

Open an [issue](../../issues/new/choose) and include:

- **Unreal version** and **Unity version**, exactly, plus the URP version.
- **What asset type** failed: AnimSequence, SkeletalMesh, Material Instance,
  Level, and so on.
- **The headless log.** The Console tab in the window shows it live, and the
  full file is under `Library/UE2Unity/` in your Unity project.
- **The manifest entry** for the asset that failed, from
  `Library/UE2Unity/staging/<Project>/manifest.json`. One entry is enough, not
  the whole file.
- **What you expected** and what you got. A screenshot of the Unreal side next
  to the Unity side settles most arguments quickly.

If the conversion ran but the result looks wrong, say whether the comparison
bench (`docs/10-bancada.md`) shows the same difference. That tells us whether
it is the importer or the lighting setup.

## Asking for a feature

Say which Unreal feature you need, which assets of yours use it, and what the
result should look like in Unity. Features that need Blueprint or Niagara logic
are out of scope, and will stay out: this converts data, not behaviour.

## Pull requests

1. The package compiles in a Unity 6 URP project with no warnings in the
   Editor console.
2. The conversion still runs end to end on a real project. If you touched an
   importer, reimport the test maps and run **Unity photos + compare** from the
   bench asset. A change only lands if no map gets worse in `historico.csv`.
3. Python under `Tools~/ue/` keeps working on the Unreal version in
   `package.json`. Unreal's Python is its own interpreter: no pip packages.
4. New conversion rules get a line in the matching `docs/0X-pipeline-*.md`,
   under "Implementado", saying what was verified.
5. A line in `CHANGELOG.md` under `Unreleased`.
6. Commits small, in English, imperative mood: `Add anim notify import`.

## Code

C# follows the Unity conventions already in the files. Keep editor code under
`Editor/` and anything a build needs under `Runtime/`, or the package will not
compile in a player.

Documentation in `docs/` is written in Portuguese because that is where the
design decisions were taken. The README, the templates and the code comments
are in English. Keep it that way rather than translating half of it.
