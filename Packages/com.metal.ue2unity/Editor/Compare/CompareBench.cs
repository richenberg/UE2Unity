using System;
using System.Collections.Generic;
using UnityEngine;

namespace UE2Unity.Editor.Compare
{
    /// <summary>
    /// Comparison bench: fixed cameras per converted map, photographed in Unreal (reference, once) and in
    /// Unity (after every change to the converter), side by side, with a report of brightness and
    /// difference per shot. A change to the converter is only kept if no map gets worse.
    /// </summary>
    [CreateAssetMenu(menuName = "UE2Unity/Bancada de comparação", fileName = "BancadaUE2Unity")]
    public sealed class CompareBench : ScriptableObject
    {
        [Header("Fotos")]
        [Tooltip("Largura das fotos (pixels). Unreal e Unity usam a mesma.")]
        [Min(64)] public int width = 1280;
        [Tooltip("Altura das fotos (pixels).")]
        [Min(64)] public int height = 720;
        [Tooltip("Campo de visão horizontal (graus). A Unreal usa o do viewport do editor, que por padrão é 90; " +
                 "mude aqui só se mudou lá (Preferências do Editor > Viewports > Field of View).")]
        [Range(30f, 120f)] public float horizontalFov = 90f;
        [Tooltip("Pasta das fotos e do relatório, relativa à pasta do projeto Unity (a que tem Assets). " +
                 "Dentro dela: unreal/ (referência), unity/ (atual), grades/ (lado a lado: Unreal à esquerda, Unity à direita) " +
                 "e relatorio.csv.")]
        public string outputFolder = "UE2Unity_Bancada";

        [Header("Unreal")]
        [Tooltip("Segundos que a Unreal espera em cada câmera antes da foto, para terminar de compilar shaders, " +
                 "carregar texturas e ajustar a exposição. Aumente se a foto sair borrada ou escura.")]
        [Range(3f, 120f)] public float unrealWarmupSeconds = 15f;
        [Tooltip("Quadros mínimos que a Unreal desenha em cada câmera antes da foto.")]
        [Range(1, 600)] public int unrealMinFrames = 60;

        [Header("Unity")]
        [Tooltip("Quantas vezes a Unity desenha a câmera antes de guardar a foto (deixa a exposição automática e as " +
                 "texturas assentarem).")]
        [Range(1, 60)] public int unityWarmupRenders = 8;
        [Tooltip("Distância máxima de desenho da câmera da Unity (m). A Unreal não tem limite; use um valor grande.")]
        [Min(10f)] public float unityFarClip = 20000f;

        [Header("Mapas")]
        [Tooltip("Um item por mapa convertido. 'Preencher com os mapas convertidos' acha todos sozinho.")]
        public List<BenchMap> maps = new();
    }

    [Serializable]
    public sealed class BenchMap
    {
        [Tooltip("Desligue para pular este mapa nas fotos (Unreal e Unity).")]
        public bool enabled = true;
        [Tooltip("Caminho do mapa na Unreal, ex. /Game/DreamscapeSeries/DreamscapeTower/Maps/DemoMap.")]
        public string unrealMap = "";
        [Tooltip("Cena convertida na Unity, ex. Assets/ThirdParty/Unreal/DreamscapeSeries/DreamscapeTower/Maps/DemoMap.unity.")]
        public string unityScene = "";
        [Tooltip("Câmeras deste mapa. Posição e rotação em coordenadas da Unity; a Unreal recebe a conversão.")]
        public List<BenchShot> shots = new();

        public string Name => System.IO.Path.GetFileNameWithoutExtension(unityScene);
    }

    [Serializable]
    public sealed class BenchShot
    {
        [Tooltip("Nome curto da câmera (vira parte do nome do arquivo), ex. cima, perto, contra_sol.")]
        public string name = "camera";
        [Tooltip("Posição da câmera na cena da Unity (m).")]
        public Vector3 position;
        [Tooltip("Rotação da câmera na cena da Unity (graus: X = olhar para baixo, Y = virar).")]
        public Vector3 rotation;
    }
}
