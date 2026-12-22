## What this changes

<!-- One or two lines. Link the issue if there is one. -->

## Checklist

- [ ] The package compiles in a Unity 6 URP project, no new console warnings.
- [ ] The conversion runs end to end on a real Unreal project.
- [ ] If an importer changed: test maps reimported, **Unity photos + compare**
      run from the bench asset, and no map got worse in `historico.csv`.
- [ ] Python under `Tools~/ue/` still runs on Unreal's own interpreter, with no
      pip packages.
- [ ] The matching `docs/0X-pipeline-*.md` says what changed and what was verified.
- [ ] A line in `CHANGELOG.md` under `Unreleased`.
- [ ] No assets I do not own are included.
