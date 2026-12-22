# Visão geral

## Objetivo
Converter assets de um projeto Unreal para um projeto Unity com o mínimo de retrabalho manual, mantendo tudo organizado numa pasta.

## Uso
Uso próprio primeiro. O código deve ficar limpo o bastante para ser publicado depois.

> Atenção à licença: assets do Fab podem ser convertidos para uso próprio, mas não redistribuídos.

## Ambientes
Versões em que a ferramenta foi desenvolvida e testada:

| | Versão |
|---|---|
| Unreal (origem) | 5.8 |
| Unity (destino) | 6000.4.4f1, URP 17.4 |

A Unreal é localizada sozinha (ver `03-arquitetura.md`); o `.uproject` de origem e o
projeto Unity de destino são escolhidos na janela da ferramenta, em qualquer pasta.

O projeto de origem usado nos testes é um projeto em branco com várias animações do Fab.

## Fora do escopo da v1
- Lógica de AnimBlueprint e de Blueprints
- Landscape, foliage e grass
- Cloth, groom, partículas/Niagara
- Level Sequences, SSS, tessellation, RVT
