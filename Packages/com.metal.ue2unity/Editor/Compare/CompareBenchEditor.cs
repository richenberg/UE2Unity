using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace UE2Unity.Editor.Compare
{
    [CustomEditor(typeof(CompareBench))]
    public sealed class CompareBenchEditor : UnityEditor.Editor
    {
        string _runLabel = "";
        string _status = "";
        int _pick;

        public override void OnInspectorGUI()
        {
            var b = (CompareBench)target;

            EditorGUILayout.HelpBox(
                "Como usar:\n" +
                "1. 'Preencher com os mapas convertidos' e 'Câmeras automáticas' (ou posicione a Scene view e use 'Adicionar câmera da Scene view').\n" +
                "2. 'Fotos da Unreal' uma vez (referência; a Unreal abre escondida, ~1 min por mapa).\n" +
                "3. Depois de cada mudança no conversor: reimportar e 'Fotos da Unity + comparar'.\n" +
                "Grades: Unreal à esquerda, Unity à direita. historico.csv: diferença média por mapa a cada rodada (menor = mais parecido).",
                MessageType.Info);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(new GUIContent("Preencher com os mapas convertidos", "Acha as cenas que o UE2Unity converteu (pelos _ue2unity.json).")))
                {
                    Undo.RecordObject(b, "Preencher mapas");
                    _status = $"{CompareBenchRunner.FillMaps(b)} mapas novos.";
                }
                if (GUILayout.Button(new GUIContent("Câmeras automáticas", "Para cada mapa ligado SEM câmeras: abre a cena e cria 'cima', 'perto' e 'contra_sol' pelo conteúdo dela.")))
                    AutoCameras(b);
            }

            DrawPicker(b);

            EditorGUILayout.Space();
            DrawDefaultInspector();
            EditorGUILayout.Space();

            _runLabel = EditorGUILayout.TextField(new GUIContent("Nome da rodada", "Anotação desta rodada no historico.csv, ex. 'depois da água nova'."), _runLabel);
            using (new EditorGUI.DisabledScope(CompareBenchRunner.UnrealBusy))
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(new GUIContent("Fotos da Unreal (referência)", "Abre a Unreal escondida e fotografa todas as câmeras dos mapas ligados.")))
                {
                    _status = "Unreal trabalhando…";
                    _ = Unreal(b);
                }
                if (GUILayout.Button(new GUIContent("Fotos da Unity + comparar", "Abre cada cena, fotografa, monta as grades e o relatório. Volta para as cenas abertas no fim.")))
                {
                    CompareBenchRunner.PhotographUnity(b);
                    var r = CompareBenchRunner.BuildGrids(b, _runLabel);
                    _status = r.Count == 0 ? "Nada comparado (faltam fotos?)." : $"Diferença média: {r.Average(x => x.diff):0.0} (0–255) em {r.Count} fotos.";
                }
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Só comparar (sem fotos novas)"))
                {
                    var r = CompareBenchRunner.BuildGrids(b, _runLabel);
                    _status = $"Diferença média: {(r.Count > 0 ? r.Average(x => x.diff) : 0):0.0} em {r.Count} fotos.";
                }
                if (GUILayout.Button(new GUIContent("Exportar pares para a página",
                        "Escreve pagina/: as duas fotos de cada câmera e pairs.json, que docs/compare.html vira " +
                        "um slider por câmera. Copie o conteúdo para docs/images/pairs/ do repositório.")))
                {
                    var n = CompareBenchRunner.ExportPairs(b, CompareBenchRunner.BuildGrids(b, _runLabel));
                    _status = n == 0 ? "Nenhum par completo (faltam fotos dos dois lados)."
                                     : $"{n} pares em {CompareBenchRunner.PairsDir(b)}.";
                    if (n > 0) EditorUtility.RevealInFinder(CompareBenchRunner.PairsDir(b) + "/");
                }
                if (GUILayout.Button("Abrir pasta"))
                {
                    Directory.CreateDirectory(CompareBenchRunner.Root(b));
                    EditorUtility.RevealInFinder(CompareBenchRunner.Root(b) + "/");
                }
            }
            if (!string.IsNullOrEmpty(_status)) EditorGUILayout.HelpBox(_status, MessageType.None);
        }

        async System.Threading.Tasks.Task Unreal(CompareBench b)
        {
            var ok = await CompareBenchRunner.PhotographUnreal(b, m => { _status = "Unreal: " + m; Repaint(); });
            _status = ok ? "Fotos da Unreal prontas." : "Unreal terminou com fotos faltando (ver Console).";
            Repaint();
        }

        void DrawPicker(CompareBench b)
        {
            var all = b.maps.SelectMany(m => m.shots.Select(s => (m, s))).ToList();
            var open = EditorSceneManager.GetActiveScene().path;
            var here = b.maps.FirstOrDefault(m => m.unityScene == open);
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(here == null))
                    if (GUILayout.Button(new GUIContent("Adicionar câmera da Scene view",
                            here == null ? "Abra uma das cenas da lista." : "Cria uma câmera no mapa " + here.Name + " onde a Scene view está.")))
                    {
                        var sv = SceneView.lastActiveSceneView;
                        if (sv != null)
                        {
                            Undo.RecordObject(b, "Adicionar câmera");
                            var t = sv.camera.transform;
                            here.shots.Add(new BenchShot { name = "camera" + (here.shots.Count + 1), position = t.position, rotation = t.rotation.eulerAngles });
                            EditorUtility.SetDirty(b);
                        }
                    }
            }
            if (all.Count == 0) return;
            using (new EditorGUILayout.HorizontalScope())
            {
                _pick = Mathf.Clamp(_pick, 0, all.Count - 1);
                _pick = EditorGUILayout.Popup(_pick, all.Select(x => x.m.Name + " / " + x.s.name).ToArray());
                var (m, s) = all[_pick];
                if (GUILayout.Button(new GUIContent("Ver", "Abre a cena (se precisar) e põe a Scene view nesta câmera."), GUILayout.Width(50)))
                {
                    if (EditorSceneManager.GetActiveScene().path != m.unityScene)
                    {
                        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
                        EditorSceneManager.OpenScene(m.unityScene);
                    }
                    var sv = SceneView.lastActiveSceneView;
                    if (sv != null)
                    {
                        sv.cameraSettings.fieldOfView = Camera.HorizontalToVerticalFieldOfView(b.horizontalFov, sv.camera.aspect);
                        sv.AlignViewToObject(Helper(s).transform);
                    }
                }
                using (new EditorGUI.DisabledScope(open != m.unityScene))
                    if (GUILayout.Button(new GUIContent("Usar Scene view", "Troca a posição desta câmera pela da Scene view."), GUILayout.Width(110)))
                    {
                        var t = SceneView.lastActiveSceneView.camera.transform;
                        Undo.RecordObject(b, "Mover câmera");
                        s.position = t.position; s.rotation = t.rotation.eulerAngles;
                        EditorUtility.SetDirty(b);
                    }
            }
        }

        static GameObject _helper;
        static GameObject Helper(BenchShot s)
        {
            if (_helper == null) _helper = new GameObject("UE2Unity_BenchView") { hideFlags = HideFlags.HideAndDontSave };
            _helper.transform.SetPositionAndRotation(s.position, Quaternion.Euler(s.rotation));
            return _helper;
        }

        void AutoCameras(CompareBench b)
        {
            var todo = b.maps.Where(m => m.enabled && m.shots.Count == 0 && File.Exists(m.unityScene)).ToList();
            if (todo.Count == 0) { _status = "Todos os mapas ligados já têm câmeras."; return; }
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            var setup = EditorSceneManager.GetSceneManagerSetup();
            Undo.RecordObject(b, "Câmeras automáticas");
            try
            {
                foreach (var m in todo)
                {
                    EditorSceneManager.OpenScene(m.unityScene, OpenSceneMode.Single);
                    m.shots.AddRange(CompareBenchRunner.AutoShots());
                }
            }
            finally { if (setup.Length > 0) EditorSceneManager.RestoreSceneManagerSetup(setup); }
            EditorUtility.SetDirty(b);
            _status = $"Câmeras criadas em {todo.Count} mapas.";
        }
    }
}
