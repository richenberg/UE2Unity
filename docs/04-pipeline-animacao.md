# Pipeline de animação (Fase 1)

## Unreal (export)
- **SkeletalMesh:** `AssetExportTask` + `FbxExportOption`, com morph targets e sem LODs extras na v1.
- **AnimSequence:** FBX exportado com o mesh de preview. Lê do asset:
  - notifies (nome, tempo, duração);
  - curves;
  - frame rate;
  - movimento do osso `root`, para detectar root motion.
- **BlendSpace:** grava eixos, ranges e samples (anim + coordenadas) no manifest.
- **Montage:** exporta como clip inteiro e grava as seções (nome, início) no manifest.

## Unity (import)
1. **Mesh do skeleton:** `ModelImporter` com `animationType = Human` e `bakeAxisConversion`; avatar pelo mapeamento automático da Unity (fallback: `HumanBoneMap`), ou Generic.
2. **Animações:** `Copy From Other Avatar` apontando para o avatar do skeleton. Notifies viram `AnimationEvent` (função padrão `OnUENotify(string)`). Curves viram curvas do clip.
3. **Root motion:** se `rootMotion` estiver marcado, configura Root Transform a partir do osso root; senão, liga Bake Into Pose (Y/XZ/Rotation).
4. **BlendSpace:** vira um `AnimatorController` com uma BlendTree 1D ou 2D com os mesmos samples.
5. **Montage:** o clip recebe as seções como AnimationEvents `OnUESection(string)`.

## Mapa de ossos Mannequin UE5 para Humanoid (preset)
| Humanoid | UE5 |
|---|---|
| Hips | pelvis |
| Spine / Chest / UpperChest | spine_01 / spine_03 / spine_05 |
| Neck / Head | neck_01 / head |
| LeftShoulder / LeftUpperArm / LeftLowerArm / LeftHand | clavicle_l / upperarm_l / lowerarm_l / hand_l |
| LeftUpperLeg / LeftLowerLeg / LeftFoot / LeftToes | thigh_l / calf_l / foot_l / ball_l |
| (espelhar `_r`) | |
| Dedos | thumb_01..03_l, index_01..03_l, … |

Esqueletos de pacotes do Fab que usem outros nomes caem num fallback por heurística e o usuário revisa no Inspector.

## Critério de pronto
- O Mannequin importado tem ~1,8 m, olha para +Z e não aparece deitado nem rotacionado.
- Uma anim de locomoção do Fab toca no Mannequin Humanoid sem pé deslizando nem rotação errada.
- O root motion de uma anim que anda move o GameObject na distância correta.
- Os notifies disparam no frame certo.


## Verificado (Manny + Unarmed Jog, 2026-12-03)
Simulação via PlayableGraph com root motion: Jog_Fwd olha +Z e anda +5,5 m/s em Z; Jog_Bwd anda -Z; cabeça ~1,5 m. Atenção ao testar Animator fora da tela em edit mode: use `cullingMode = AlwaysAnimate`.

## Verificado em 16 skeletons (2026-12-03)
Uma anim de cada pacote (Lyra/Characters, Dance, FreeAnimationLibrary, Free_Interaction, Giant, Healing, Household, Kawaii UE5 e UE4, Punch UE5/UE4/legacy, RIGIPO, Restaurant, Social, Tavern, Unique): todos os Avatars válidos (52 ossos), nenhuma pose invertida, posturas coerentes (sentado, deitado, agachado). BlendSpace `BS_Idle_Walk_Run`: Speed 600/Direction 0 → 5,55 m/s para +Z; Direction 90 → direita; 180 → trás; Speed 0 → parado. Notifies do `MF_Rifle_Jog_Fwd`: 12/12 nos tempos exatos.