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
