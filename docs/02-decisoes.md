# Registro de decisões

Formato: **ID - Decisão.** *Porquê.* Para mudar uma decisão, adicione uma nova entrada que substitui a antiga; não apague a anterior.

- **D01 - Exportar dentro da Unreal (Python headless), e não parsear `.uasset`.** *O formato é proprietário e muda a cada versão; a exportação oficial é estável.*
- **D02 - A UI fica numa EditorWindow na Unity, que dispara `UnrealEditor-Cmd.exe -run=pythonscript`.** *O usuário trabalha sem sair da Unity e não precisa de um app separado.*
- **D03 - Python, não plugin C++.** *Não exige compilação por versão. Só usar C++ se a API Python não expuser algo necessário.*
- **D04 - Alvo: UE 5.8 → Unity 6 + URP.**
- **D05 - Prioridade: animações → materiais/static meshes → cena.**
- **D06 - Rig Humanoid por padrão (mapa de ossos do Mannequin UE5); Generic como opção por skeleton.**
- **D07 - Animação v1:** Sequences, Notifies→AnimationEvents, Curves, BlendSpace→BlendTree, Montage como clip inteiro com as seções anotadas. AnimBP fica fora (no máximo um Animator Controller esqueleto).
- **D08 - Root motion detectado automaticamente:** se o osso `root` se move, o clip é root motion; senão, sai in-place com Bake Into Pose.
- **D09 - Um FBX de mesh por skeleton e um FBX por animação, reaproveitando o Avatar (Copy From Other Avatar).** Dependências (skeleton, mesh) entram automaticamente na seleção.
- **D10 - Reimportação incremental por hash da origem;** assets marcados como "editados na Unity" nunca são sobrescritos.
- **D11 - Eixo e escala:** FBX em cm a partir da Unreal, Convert Units ligado na Unity. Validação: Mannequin com ~1,8 m olhando para +Z.
- **D12 - Materiais:** URP Lit + mapeamento de texturas, com bake opcional pela Unreal para materiais complexos.
- **D13 - Distribuição:** pacote UPM `com.metal.ue2unity`, com os scripts Python em `Tools~/`.
- **D14 - UI em UI Toolkit, tema escuro fixo no estilo do editor do Rive.**
- **D15 - Preview 3D de animação na janela fica para a v1.1.**
- **D16 - Export via editor completo offscreen** (`UnrealEditor.exe -RenderOffscreen -ExecutePythonScript`), não commandlet. *Na 5.8, exportar SkeletalMesh para FBX dá assert (`MeshObject`) em commandlet/NullRHI.* O scan continua em commandlet (mais rápido).
- **D17 - `bakeAxisConversion = true` em meshes e anims** (substitui parte de D11). *Sem isso o modelo ganha -90° em X e o root motion sai "para cima".*
- **D18 - Mapeamento Humanoid automático da Unity** (o mapa do Mannequin fica como fallback). *Forçar o mapa por cima do automático produziu retarget de cabeça para baixo; o automático acerta os nomes do UE5.*
- **D19 - Root Transform Rotation: Bake Into Pose, Based Upon Original, Offset 180°.** *Body Orientation varia por clip nos strafes; "Original" é consistente, e UE olha para +Y → Unity -Z, daí o offset.*
- **D20 - Root motion: Automático / Sempre no lugar / Sempre root motion.** Altura e rotação são sempre baked; XZ é extraído (root motion) ou baked pelo centro de massa (no lugar).
- **D21 - Saída espelha `/Game` direto em `Assets/UE2Unity/`** (sem subpasta do projeto).
- **D22 - BlendSpace → AnimatorController com BlendTree** (1D: Simple1D; 2D: FreeformCartesian2D), parâmetros com os nomes e valores da Unreal (Speed em cm/s). AimOffsets são pulados (aditivos em mesh space).
- **D23 - Montage → `.anim`** copiado do clip do 1º segmento, com `OnUESection`. Tempos das seções vêm do export T3D (`CompositeSections` não é exposto ao Python).
- **D24 - Root motion vertical** é extraído quando o root sobe/desce mais de 10 cm (escaladas); senão a altura fica na pose.
- **D25 - `get_num_frames()` na 5.8 conta intervalos**: `lastFrame = frames` (com `frames - 1` os notifies atrasavam ~3%).
- **D26 - Materiais: metadados, não grafo.** A Unity cria um URP Lit pelas texturas, classificadas pelo nome do parâmetro (com o sufixo do nome como fallback), e máscaras ORM/RMA/MSR são reempacotadas. *O grafo da Unreal não tem equivalente direto; os parâmetros resolvidos da instance são estáveis.*
- **D27 - O mesh aponta para os `.mat` gerados via `AddRemap`** (pelo nome do material e pelo do slot), em vez de extrair os materiais do FBX.- **D28 - Colisão simples via nós `UCX_` no FBX → MeshCollider convexo; LODs via FbxLODGroup.** *São as convenções que a própria Unreal usa no FBX; nenhum metadado extra é necessário.*
- **D29 - Tint masks (máscara ID + cor por canal R/G/B/A/Y/M/C) são assadas no albedo** (`<mat>_BaseColor.png`), com o alpha do vetor como força. Texturas de pattern, detail, logo e decal não ocupam slots. *O URP Lit não tem tint por máscara; assar mantém o Lit padrão. Um shader dedicado fica como opção futura (adaptadores de shader).*
- **D30 - Cena: componentes achatados em world space** (um prefab por componente, sem reconstruir a hierarquia dos Blueprints). A posição é validada pelos bounds de cada componente. *É simples e determinístico; Blueprints não têm equivalente.*
- **D31 - Seções com tecido (Chaos Cloth):** o exportador FBX descarta essas seções. Para exportar, a geometria é copiada via Geometry Script para um LOD novo de um mesh temporário, que nasce sem vínculo de tecido, e o LOD0 é removido. O manifest registra os `clothSlots`. *A API Python não permite desvincular o tecido.*
- **D32 - Cena:** TextRender vira TextMesh, e um Volume global aplica tonemapping ACES, equivalente ao filmic da Unreal. Materiais sem parâmetros usam a constante ligada ao Base Color.
