# Pipeline de animaÃ§Ã£o (Fase 1)

## Unreal (export)
- **SkeletalMesh:** `AssetExportTask` + `FbxExportOption`, com morph targets e sem LODs extras na v1.
- **AnimSequence:** FBX exportado com o mesh de preview. LÃª do asset:
  - notifies (nome, tempo, duraÃ§Ã£o);
  - curves;
  - frame rate;
  - movimento do osso `root`, para detectar root motion.
- **BlendSpace:** grava eixos, ranges e samples (anim + coordenadas) no manifest.
- **Montage:** exporta como clip inteiro e grava as seÃ§Ãµes (nome, inÃ­cio) no manifest.

## Unity (import)
1. **Mesh do skeleton:** `ModelImporter` com `animationType = Human`, avatar gerado a partir de `HumanBoneMap` (preset Mannequin UE5), ou Generic se a opÃ§Ã£o estiver marcada.
2. **AnimaÃ§Ãµes:** `Copy From Other Avatar` apontando para o avatar do skeleton. Notifies viram `AnimationEvent` (funÃ§Ã£o padrÃ£o `OnUENotify(string)`). Curves viram curvas do clip.
3. **Root motion:** se `rootMotion` estiver marcado, configura Root Transform a partir do osso root; senÃ£o, liga Bake Into Pose (Y/XZ/Rotation).
4. **BlendSpace:** vira um `AnimatorController` com uma BlendTree 1D ou 2D com os mesmos samples.
5. **Montage:** o clip recebe as seÃ§Ãµes como AnimationEvents `OnUESection(string)`.

## Mapa de ossos Mannequin UE5 â†’ Humanoid (preset)
| Humanoid | UE5 |
|---|---|
| Hips | pelvis |
| Spine / Chest / UpperChest | spine_01 / spine_03 / spine_05 |
| Neck / Head | neck_01 / head |
| LeftShoulder / LeftUpperArm / LeftLowerArm / LeftHand | clavicle_l / upperarm_l / lowerarm_l / hand_l |
| LeftUpperLeg / LeftLowerLeg / LeftFoot / LeftToes | thigh_l / calf_l / foot_l / ball_l |
| (espelhar `_r`) | |
| Dedos | thumb_01..03_l, index_01..03_l, â€¦ |

Esqueletos de pacotes do Fab que usem outros nomes caem num fallback por heurÃ­stica e o usuÃ¡rio revisa no Inspector.

## CritÃ©rio de pronto
- O Mannequin importado tem ~1,8 m, olha para +Z e nÃ£o aparece deitado nem rotacionado.
- Uma anim de locomoÃ§Ã£o do Fab toca no Mannequin Humanoid sem pÃ© deslizando nem rotaÃ§Ã£o errada.
- O root motion de uma anim que anda move o GameObject na distÃ¢ncia correta.
- Os notifies disparam no frame certo.


## Verificado (Manny + Unarmed Jog, 2026-12-03)
Simulação via PlayableGraph com root motion: Jog_Fwd olha +Z e anda +5,5 m/s em Z; Jog_Bwd anda -Z; cabeça ~1,5 m. Atenção ao testar Animator fora da tela em edit mode: use `cullingMode = AlwaysAnimate`.
