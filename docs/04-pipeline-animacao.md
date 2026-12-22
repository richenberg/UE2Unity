# Animation pipeline (phase 1)

## Unreal (export)
- **SkeletalMesh:** `AssetExportTask` with `FbxExportOption`, morph targets included, no extra LODs
  in v1.
- **AnimSequence:** the FBX is exported with the preview mesh. From the asset it reads:
  - notifies (name, time, duration)
  - curves
  - frame rate
  - movement of the `root` bone, to detect root motion
- **BlendSpace:** axes, ranges and samples (animation plus coordinates) go into the manifest.
- **Montage:** exported as one whole clip, with the sections (name, start) in the manifest.

## Unity (import)
1. **Skeleton mesh:** `ModelImporter` with `animationType = Human` and `bakeAxisConversion`. The
   avatar comes from Unity's automatic mapping, falling back to `HumanBoneMap`, or Generic.
2. **Animations:** `Copy From Other Avatar`, pointing at the skeleton's avatar. Notifies become an
   `AnimationEvent` (the default function is `OnUENotify(string)`). Curves become clip curves.
3. **Root motion:** when `rootMotion` is set, Root Transform is configured from the root bone.
   Otherwise Bake Into Pose is turned on (Y, XZ, Rotation).
4. **BlendSpace:** becomes an `AnimatorController` holding a 1D or 2D BlendTree with the same
   samples.
5. **Montage:** the clip gets its sections as `OnUESection(string)` AnimationEvents.

## UE5 Mannequin bone map to Humanoid (preset)
| Humanoid | UE5 |
|---|---|
| Hips | pelvis |
| Spine / Chest / UpperChest | spine_01 / spine_03 / spine_05 |
| Neck / Head | neck_01 / head |
| LeftShoulder / LeftUpperArm / LeftLowerArm / LeftHand | clavicle_l / upperarm_l / lowerarm_l / hand_l |
| LeftUpperLeg / LeftLowerLeg / LeftFoot / LeftToes | thigh_l / calf_l / foot_l / ball_l |
| (mirror for `_r`) | |
| Fingers | thumb_01..03_l, index_01..03_l, … |

Skeletons from Fab packs that use other names fall through to a heuristic, and the user reviews the
result in the Inspector.

## What counts as done
- The imported Mannequin is about 1.8 m tall, faces +Z, and is neither lying down nor rotated.
- A locomotion animation from Fab plays on the Humanoid Mannequin with no foot sliding and no wrong
  rotation.
- Root motion on a walking animation moves the GameObject the right distance.
- Notifies fire on the right frame.

## Verified (Manny and Unarmed Jog, 2026-12-03)
Simulated through a PlayableGraph with root motion. Jog_Fwd faces +Z and travels 5.5 m/s along Z,
Jog_Bwd travels -Z, the head sits at about 1.5 m. When testing an Animator offscreen in edit mode,
set `cullingMode = AlwaysAnimate`.

## Verified across 16 skeletons (2026-12-03)
One animation from each pack (Lyra/Characters, Dance, FreeAnimationLibrary, Free_Interaction,
Giant, Healing, Household, Kawaii UE5 and UE4, Punch UE5/UE4/legacy, RIGIPO, Restaurant, Social,
Tavern, Unique): every Avatar valid at 52 bones, no inverted pose, postures coherent (sitting,
lying, crouching). BlendSpace `BS_Idle_Walk_Run`: Speed 600 with Direction 0 gives 5.55 m/s along
+Z, Direction 90 goes right, 180 goes back, Speed 0 stands still. Notifies on `MF_Rifle_Jog_Fwd`:
12 of 12 at the exact times.
