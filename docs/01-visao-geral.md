# Overview

## Goal
Convert the assets of an Unreal project into a Unity project with as little manual rework as
possible, and keep the result organised in one folder.

## Use
Our own use comes first. The code should still be clean enough to publish afterwards.

> Mind the licence. Fab assets can usually be converted for your own project but not redistributed.

## Environments
The versions the tool was written and tested against:

| | Version |
|---|---|
| Unreal (source) | 5.8 |
| Unity (target) | 6000.4.4f1, URP 17.4 |

Unreal is located on its own, as described in `03-arquitetura.md`. The source `.uproject` and the
target Unity project are both chosen in the tool window and can live in any folder.

The source project used in testing is an empty project with a pile of Fab animations in it.

## Out of scope for v1
- AnimBlueprint and Blueprint logic
- Landscape, foliage and grass
- Cloth, groom, particles and Niagara
- Level Sequences, SSS, tessellation, RVT
