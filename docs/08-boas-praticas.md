# Boas práticas

## Código C#
- Namespace `UE2Unity.Editor.*` e assembly `UE2Unity.Editor.asmdef`, só para o Editor.
- Uma responsabilidade por classe: os Importers não conhecem a UI, e a UI só conversa com o `ConversionService`.
- Nada de caminho hardcoded: tudo passa por `UE2UnitySettings` (ScriptableSingleton / Preferences).
- `AssetDatabase.StartAssetEditing/StopAssetEditing` em lote, sempre num `try/finally`.
- Processo externo assíncrono, cancelável e com log em streaming.

## Python (Unreal)
- Compatível com o Python embutido da UE 5.8, sem dependências externas.
- Entrada e saída só por JSON (`--in selection.json --out manifest.json`); nada de estado global.
- Um exporter por tipo, em `exporters/`.
- Falhas por asset viram uma entrada `error` no manifest em vez de derrubar o lote.

## Contrato
- O `manifest.json` é a única interface entre os dois lados, e o seu schema é versionado.
- Quando o schema mudar, atualizar [03-arquitetura.md](03-arquitetura.md).

## Pastas e nomes
- Saída sempre em `Assets/UE2Unity/<Projeto>/`; nunca escrever fora dela.
- Os nomes preservam os da Unreal (`SK_`, `SM_`, `A_`, `M_`, `MI_`, `T_`), com prefixos Unity só em assets gerados (`AC_` para Animator Controller, `AV_` para Avatar).

## Testes
- Testes EditMode em `Tests/Editor`, com fixtures de manifest e FBXs pequenos.
- Para cada fase, um checklist manual de "critério de pronto" rodando a conversão de ponta a ponta num projeto Unreal de origem real.

## Git
- Commits pequenos, em inglês e no imperativo (`Add anim notify import`).
- Uma branch por fase (`phase/1-animation`).
- `Library/`, `staging/` e FBXs de teste grandes ficam fora do repositório.

## Decisões
Toda escolha não óbvia vira uma entrada em [02-decisoes.md](02-decisoes.md).
