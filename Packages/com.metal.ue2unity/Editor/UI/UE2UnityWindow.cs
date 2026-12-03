using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UE2Unity.Editor.Model;
using UE2Unity.Editor.Settings;
using UE2Unity.Editor.Unreal;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace UE2Unity.Editor.UI
{
    public sealed class UE2UnityWindow : EditorWindow
    {
        const string PackageRoot = "Packages/com.metal.ue2unity";
        const string StyleSheetPath = PackageRoot + "/Editor/UI/UE2UnityWindow.uss";

        static readonly string[] FilterTypes = { "Anim", "BlendSpace", "Montage", "SkeletalMesh", "StaticMesh", "Material", "Texture", "Level" };

        // state
        Registry _registry;
        readonly HashSet<string> _checked = new();
        readonly HashSet<string> _activeFilters = new() { "Anim", "BlendSpace", "Montage", "SkeletalMesh" };
        string _search = "";
        UnrealProcess _proc;

        // ui
        Label _uprojectLabel, _engineChip, _status;
        Button _scanBtn, _convertBtn;
        TreeView _tree;
        VisualElement _stage, _inspector, _filters;
        ScrollView _console;

        [MenuItem("Tools/UE2Unity", priority = 100)]
        public static void Open()
        {
            var w = GetWindow<UE2UnityWindow>();
            w.titleContent = new GUIContent("UE2Unity");
            w.minSize = new Vector2(900, 500);
        }

        static string StagingDir => Path.GetFullPath(Path.Combine("Library", "UE2Unity", "staging"));
        static string RegistryPath => Path.Combine(StagingDir, "registry.json");

        // ------------------------------------------------------------------ build

        public void CreateGUI()
        {
            var root = new VisualElement();
            root.AddToClassList("ue-root");
            var sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(StyleSheetPath);
            if (sheet) root.styleSheets.Add(sheet);
            rootVisualElement.Add(root);

            root.Add(BuildTopbar());

            var main = new VisualElement(); main.AddToClassList("ue-main");
            main.Add(BuildHierarchy());
            main.Add(BuildStage());
            main.Add(BuildInspector());
            root.Add(main);

            root.Add(BuildBottom());
            _status = new Label("Pronto");
            var statusBar = new VisualElement(); statusBar.AddToClassList("ue-status"); statusBar.Add(_status);
            root.Add(statusBar);

            RefreshProjectInfo();
            LoadCachedRegistry();
        }

        VisualElement BuildTopbar()
        {
            var bar = Div("ue-topbar");
            bar.Add(Text("UE2Unity", "ue-logo"));

            var field = Div("ue-field");
            field.Add(Text("Unreal", "ue-field-label"));
            _uprojectLabel = Text("", "ue-path");
            field.Add(_uprojectLabel);
            var browse = Btn("…", PickUProject, "ue-btn--icon"); browse.tooltip = "Escolher .uproject";
            field.Add(browse);
            _engineChip = Text("", "ue-chip");
            field.Add(_engineChip);
            bar.Add(field);

            var dest = Div("ue-field");
            dest.Add(Text("→ Unity", "ue-field-label"));
            dest.Add(Text(UE2UnitySettings.instance.outputRoot, "ue-chip"));
            bar.Add(dest);

            bar.Add(Div("ue-spacer"));
            _scanBtn = Btn("Scan", Scan);
            bar.Add(_scanBtn);
            _convertBtn = Btn("Convert ▶", Convert, "ue-btn--primary");
            _convertBtn.SetEnabled(false);
            bar.Add(_convertBtn);
            return bar;
        }

        VisualElement BuildHierarchy()
        {
            var p = Div("ue-panel", "ue-left");
            var header = Div("ue-panel-header"); header.Add(Text("Hierarchy", null));
            p.Add(header);

            var search = new TextField { value = "" };
            search.AddToClassList("ue-search");
            search.RegisterValueChangedCallback(e => { _search = e.newValue ?? ""; RebuildTree(); });
            p.Add(search);

            _filters = Div("ue-filters");
            foreach (var f in FilterTypes)
            {
                var b = Btn(f, null, "ue-filter");
                b.RemoveFromClassList("ue-btn");
                b.clicked += () => { if (!_activeFilters.Remove(f)) _activeFilters.Add(f); RefreshFilters(); RebuildTree(); };
                b.userData = f;
                _filters.Add(b);
            }
            RefreshFilters();
            p.Add(_filters);

            _tree = new TreeView { fixedItemHeight = 22, selectionType = SelectionType.Single };
            _tree.AddToClassList("ue-tree");
            _tree.makeItem = MakeRow;
            _tree.bindItem = BindRow;
            _tree.selectionChanged += sel => ShowDetails(sel.OfType<Node>().FirstOrDefault());
            p.Add(_tree);
            return p;
        }

        VisualElement BuildStage()
        {
            var p = Div("ue-center");
            var header = Div("ue-panel-header"); header.Add(Text("Stage", null));
            p.Add(header);
            _stage = Div("ue-stage");
            p.Add(_stage);
            return p;
        }

        VisualElement BuildInspector()
        {
            var p = Div("ue-panel", "ue-right");
            var header = Div("ue-panel-header"); header.Add(Text("Inspector", null));
            p.Add(header);
            _inspector = new ScrollView();
            p.Add(_inspector);
            return p;
        }

        VisualElement BuildBottom()
        {
            var p = Div("ue-panel", "ue-bottom");
            var tabs = Div("ue-tabs");
            var t1 = Text("Console", "ue-tab"); t1.AddToClassList("ue-tab--on");
            tabs.Add(t1); tabs.Add(Text("Queue", "ue-tab")); tabs.Add(Text("Changes", "ue-tab"));
            p.Add(tabs);
            _console = new ScrollView(); _console.AddToClassList("ue-console");
            p.Add(_console);
            return p;
        }

        // ------------------------------------------------------------------ tree

        sealed class Node
        {
            public string Path, Name;
            public AssetEntry Asset;           // null => folder
            public List<Node> Children = new();
            public bool IsFolder => Asset == null;
        }

        VisualElement MakeRow()
        {
            var row = Div("ue-row");
            var toggle = new Toggle();
            toggle.RegisterValueChangedCallback(e =>
            {
                if (row.userData is Node n) { SetChecked(n, e.newValue); _tree.RefreshItems(); UpdateCounts(); }
            });
            row.Add(toggle);
            row.Add(Div("ue-row-icon"));
            row.Add(Text("", "ue-row-name"));
            row.Add(Text("", "ue-row-type"));
            return row;
        }

        void BindRow(VisualElement row, int index)
        {
            var n = _tree.GetItemDataForIndex<Node>(index);
            row.userData = n;
            row.EnableInClassList("ue-row--folder", n.IsFolder);
            row.Q<Toggle>().SetValueWithoutNotify(IsChecked(n));
            var icon = row.Q(className: "ue-row-icon");
            icon.ClearClassList(); icon.AddToClassList("ue-row-icon");
            icon.AddToClassList("t-" + (n.IsFolder ? "Folder" : n.Asset.type));
            row.Q<Label>(className: "ue-row-name").text = n.Name;
            row.Q<Label>(className: "ue-row-type").text = n.IsFolder ? $"{CountAssets(n)}" : ShortType(n.Asset.type);
        }

        static IEnumerable<AssetEntry> Leaves(Node n) =>
            n.IsFolder ? n.Children.SelectMany(Leaves) : new[] { n.Asset };

        static int CountAssets(Node n) => Leaves(n).Count();

        bool IsChecked(Node n) => n.IsFolder ? Leaves(n).Any() && Leaves(n).All(a => _checked.Contains(a.path)) : _checked.Contains(n.Asset.path);

        void SetChecked(Node n, bool on)
        {
            foreach (var a in Leaves(n))
                if (on) _checked.Add(a.path); else _checked.Remove(a.path);
        }

        bool PassesFilter(AssetEntry a)
        {
            if (_search.Length > 0 && a.path.IndexOf(_search, StringComparison.OrdinalIgnoreCase) < 0) return false;
            return _activeFilters.Contains(FilterOf(a.type));
        }

        static string FilterOf(string type) => type switch
        {
            "AnimSequence" => "Anim",
            "AnimMontage" => "Montage",
            "BlendSpace" or "BlendSpace1D" or "AimOffsetBlendSpace" or "AimOffsetBlendSpace1D" => "BlendSpace",
            "SkeletalMesh" or "Skeleton" or "PhysicsAsset" or "AnimBlueprint" => "SkeletalMesh",
            "StaticMesh" => "StaticMesh",
            "Material" or "MaterialInstanceConstant" => "Material",
            "Texture2D" => "Texture",
            "World" => "Level",
            _ => "Other",
        };

        static string ShortType(string t) => t switch
        {
            "AnimSequence" => "ANIM", "AnimMontage" => "MONTAGE", "SkeletalMesh" => "SK MESH", "Skeleton" => "SKEL",
            "StaticMesh" => "MESH", "MaterialInstanceConstant" => "MI", "Material" => "MAT", "Texture2D" => "TEX",
            "World" => "LEVEL", "BlendSpace" => "BS2D", "BlendSpace1D" => "BS1D", _ => t.ToUpperInvariant(),
        };

        void RebuildTree()
        {
            if (_tree == null) return;
            var items = new List<TreeViewItemData<Node>>();
            if (_registry != null)
            {
                var root = new Node { Path = "", Name = "" };
                foreach (var a in _registry.assets.Where(PassesFilter))
                {
                    var parts = a.path.Trim('/').Split('/');
                    var cur = root;
                    for (int i = 0; i < parts.Length - 1; i++)
                    {
                        var p = "/" + string.Join("/", parts.Take(i + 1));
                        var next = cur.Children.FirstOrDefault(c => c.IsFolder && c.Path == p);
                        if (next == null) { next = new Node { Path = p, Name = parts[i] }; cur.Children.Add(next); }
                        cur = next;
                    }
                    cur.Children.Add(new Node { Path = a.path, Name = a.name, Asset = a });
                }
                int id = 0;
                items = root.Children.Select(c => ToItem(c, ref id)).ToList();
            }
            _tree.SetRootItems(items);
            _tree.Rebuild();
            if (_search.Length > 0 || items.Count < 4) _tree.ExpandAll();
            else foreach (var i in items) _tree.ExpandItem(i.id);
            UpdateCounts();
            if (_registry == null || items.Count == 0) ShowEmpty();
        }

        static TreeViewItemData<Node> ToItem(Node n, ref int id)
        {
            var myId = id++;
            n.Children.Sort((a, b) => a.IsFolder != b.IsFolder ? (a.IsFolder ? -1 : 1) : string.CompareOrdinal(a.Name, b.Name));
            var kids = new List<TreeViewItemData<Node>>();
            foreach (var c in n.Children) kids.Add(ToItem(c, ref id));
            return new TreeViewItemData<Node>(myId, n, kids);
        }

        void RefreshFilters()
        {
            foreach (var b in _filters.Children())
                b.EnableInClassList("ue-filter--on", _activeFilters.Contains((string)b.userData));
        }

        void UpdateCounts()
        {
            var total = _registry?.assets.Count ?? 0;
            _convertBtn?.SetEnabled(false); // enabled in Phase 1b
            if (_status != null)
                _status.text = _registry == null ? "Sem scan — clique em Scan" :
                    $"{_registry.project}  ·  UE {_registry.engine}  ·  {total} assets  ·  {_checked.Count} selecionados";
        }

        // ------------------------------------------------------------------ details

        void ShowEmpty()
        {
            _stage.Clear();
            var msg = _registry == null
                ? "Escolha um projeto Unreal e clique em Scan para listar os assets."
                : _registry.assets.Count == 0
                    ? $"O projeto {_registry.project} não tem assets em {_registry.root}.\nAdicione conteúdo (ex.: animações do Fab) e rode Scan de novo."
                    : "Nenhum asset com os filtros atuais.";
            _stage.Add(Text(msg, "ue-empty"));
            _inspector.Clear();
        }

        void ShowDetails(Node n)
        {
            if (n == null) { ShowEmpty(); return; }
            _stage.Clear(); _inspector.Clear();

            var card = Div("ue-card");
            var badge = Div("ue-card-badge"); badge.AddToClassList("t-" + (n.IsFolder ? "Folder" : n.Asset.type));
            card.Add(badge);
            card.Add(Text(n.Name, "ue-card-title"));
            card.Add(Text(n.Path, "ue-card-sub"));
            if (n.IsFolder)
            {
                foreach (var g in Leaves(n).GroupBy(a => a.type).OrderByDescending(g => g.Count()))
                    card.Add(Prop(g.Key, g.Count().ToString()));
            }
            else
            {
                card.Add(Prop("Classe", n.Asset.ueClass));
                if (!string.IsNullOrEmpty(n.Asset.skeleton)) card.Add(Prop("Skeleton", n.Asset.skeleton));
            }
            _stage.Add(card);

            _inspector.Add(Text("ASSET", "ue-section"));
            _inspector.Add(Prop("Nome", n.Name));
            _inspector.Add(Prop("Caminho", n.Path));
            if (!n.IsFolder)
            {
                _inspector.Add(Prop("Tipo", n.Asset.type));
                foreach (var t in n.Asset.tags) _inspector.Add(Prop(t.key, t.value));
                _inspector.Add(Text("DESTINO", "ue-section"));
                _inspector.Add(Prop("Pasta", OutputFor(n.Asset)));
            }
        }

        string OutputFor(AssetEntry a)
        {
            var proj = _registry?.project ?? "Project";
            var rel = Path.GetDirectoryName(a.path.Replace("/Game/", ""))?.Replace('\\', '/');
            return $"{UE2UnitySettings.instance.outputRoot}/{proj}/{rel}";
        }

        // ------------------------------------------------------------------ actions

        void PickUProject()
        {
            var s = UE2UnitySettings.instance;
            var start = string.IsNullOrEmpty(s.uprojectPath) ? "" : Path.GetDirectoryName(s.uprojectPath);
            var path = EditorUtility.OpenFilePanel("Projeto Unreal", start, "uproject");
            if (string.IsNullOrEmpty(path)) return;
            s.uprojectPath = path; s.Save();
            _registry = null; _checked.Clear();
            RefreshProjectInfo(); RebuildTree();
        }

        void RefreshProjectInfo()
        {
            var s = UE2UnitySettings.instance;
            _uprojectLabel.text = string.IsNullOrEmpty(s.uprojectPath) ? "(nenhum .uproject)" : Path.GetFileName(s.uprojectPath);
            _uprojectLabel.tooltip = s.uprojectPath;
            var assoc = UnrealLocator.ReadEngineAssociation(s.uprojectPath);
            var engine = UnrealLocator.FindEngineRoot(s.uprojectPath, s.engineRootOverride);
            _engineChip.RemoveFromClassList("ue-chip--ok"); _engineChip.RemoveFromClassList("ue-chip--error");
            if (assoc == null) { _engineChip.text = "—"; }
            else if (engine == null) { _engineChip.text = $"UE {assoc} não encontrada"; _engineChip.AddToClassList("ue-chip--error"); }
            else { _engineChip.text = $"UE {assoc}"; _engineChip.tooltip = engine; _engineChip.AddToClassList("ue-chip--ok"); }
            _scanBtn.SetEnabled(engine != null && (_proc == null || !_proc.IsRunning));
        }

        void LoadCachedRegistry()
        {
            if (!File.Exists(RegistryPath)) { RebuildTree(); return; }
            try
            {
                var reg = JsonUtility.FromJson<Registry>(File.ReadAllText(RegistryPath));
                // only reuse the cache if it belongs to the selected project
                var proj = Path.GetFileNameWithoutExtension(UE2UnitySettings.instance.uprojectPath);
                _registry = reg != null && reg.project == proj ? reg : null;
            }
            catch (Exception e) { AddLog(LogLevel.Warning, "Cache de scan inválido: " + e.Message); }
            RebuildTree();
        }

        async void Scan()
        {
            var s = UE2UnitySettings.instance;
            var engine = UnrealLocator.FindEngineRoot(s.uprojectPath, s.engineRootOverride);
            if (engine == null) { AddLog(LogLevel.Error, "Unreal não encontrada. Configure o caminho da engine."); return; }

            var script = Path.GetFullPath(PackageRoot + "/Tools~/ue/scan.py");
            Directory.CreateDirectory(StagingDir);
            _proc = new UnrealProcess();
            _proc.Log += AddLog;
            _scanBtn.SetEnabled(false);
            _status.text = "Escaneando… (a primeira execução da Unreal pode levar ~1-2 min)";
            var started = DateTime.Now;
            try
            {
                var code = await _proc.RunPythonAsync(engine, s.uprojectPath, script,
                    new Dictionary<string, string> { ["UE2UNITY_OUT"] = RegistryPath });
                var secs = (DateTime.Now - started).TotalSeconds;
                if (code == 0 && File.Exists(RegistryPath))
                {
                    _registry = JsonUtility.FromJson<Registry>(File.ReadAllText(RegistryPath));
                    _checked.RemoveWhere(p => _registry.assets.All(a => a.path != p));
                    AddLog(LogLevel.Info, $"✔ Scan concluído em {secs:0}s: {_registry.assets.Count} assets", ok: true);
                }
                else AddLog(LogLevel.Error, $"Scan falhou (exit {code}). Veja o log acima.");
            }
            catch (Exception e) { AddLog(LogLevel.Error, e.ToString()); }
            finally
            {
                RebuildTree();
                RefreshProjectInfo();
            }
        }

        void Convert() => AddLog(LogLevel.Warning, "Conversão chega na Fase 1b.");

        void OnDisable() => _proc?.Cancel();

        // ------------------------------------------------------------------ helpers

        void AddLog(LogLevel lvl, string msg) => AddLog(lvl, msg, false);

        void AddLog(LogLevel lvl, string msg, bool ok)
        {
            if (_console == null) return;
            var l = Text(msg, "ue-log");
            if (ok) l.AddToClassList("ue-log--ok");
            else if (lvl == LogLevel.Warning) l.AddToClassList("ue-log--warning");
            else if (lvl == LogLevel.Error) l.AddToClassList("ue-log--error");
            _console.Add(l);
            if (_console.childCount > 500) _console.RemoveAt(0);
            _console.schedule.Execute(() => _console.scrollOffset = new Vector2(0, float.MaxValue));
        }

        static VisualElement Div(params string[] classes)
        {
            var v = new VisualElement();
            foreach (var c in classes) v.AddToClassList(c);
            return v;
        }

        static Label Text(string text, string cls)
        {
            var l = new Label(text);
            if (cls != null) l.AddToClassList(cls);
            return l;
        }

        static Button Btn(string text, Action onClick, string extraClass = null)
        {
            var b = onClick != null ? new Button(onClick) { text = text } : new Button { text = text };
            b.AddToClassList("ue-btn");
            if (extraClass != null) b.AddToClassList(extraClass);
            return b;
        }

        static VisualElement Prop(string key, string val)
        {
            var row = Div("ue-prop");
            row.Add(Text(key, "ue-prop-key"));
            row.Add(Text(val ?? "—", "ue-prop-val"));
            return row;
        }
    }
}
