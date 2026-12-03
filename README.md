# UE2Unity

Ferramenta para converter assets da Unreal Engine 5.8 para a Unity 6 (URP): animações, skeletal/static meshes, materiais e, por último, cenas.

Ela roda como uma **janela dentro do Editor da Unity**, que comanda a Unreal em modo headless através de Python.

## Fluxo

1. Aponte o `.uproject` de origem.
2. Clique em **Scan** para listar os assets.
3. Marque o que quer converter.
4. Clique em **Convert** para importar tudo organizado em `Assets/UE2Unity/<Projeto>/`.

## Documentação

Comece por [docs/README.md](docs/README.md).

## Status

Fase 0: especificação concluída. Próxima: Fase 1 (animações).
