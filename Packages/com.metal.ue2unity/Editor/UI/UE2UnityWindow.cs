using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UE2Unity.Editor.Model;
using UE2Unity.Editor.Settings;
using UE2Unity.Editor.Unreal;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace UE2Unity.Editor.UI
{
    /// <summary>Four-step wizard: Project → Assets → Options → Convert.</summary>
    public sealed class UE2UnityWindow : EditorWindow
    {
        const string PackageRoot = "Packages/com.metal.ue2unity";
        const string StyleSheetPath = PackageRoot + "/Editor/UI/UE2UnityWindow.uss";
        static readonly string[] StepNames = { "Project", "Assets", "Options", "Convert" };

        int _step;
        Registry _registry;
        string _registryFor;          // uproject the registry belongs to
        UnrealProcess _proc;
        bool _scanning;
        bool _converting;
        string _convertStatus;
        Import.ImportReport _lastReport;

        VisualElement _steps, _body;
        Label _footerInfo;
        Button _back, _next;
        AssetTreeView _tree;          // kept across steps so selection survives
        AssetTreeView.Node _highlighted;
        Action<AssetTreeView.Node> _sideRefresh;
        VisualElement _logBox;
        readonly List<(LogLevel lvl, string msg, bool ok)> _log = new();

        static UE2UnitySettings S => UE2UnitySettings.instance;
        static string StagingDir => Path.GetFullPath(Path.Combine("Library", "UE2Unity", "staging"));
        static string RegistryPath => Path.Combine(StagingDir, "registry.json");

        [MenuItem("Tools/UE2Unity/Converter…", priority = 100)]
        public static void Open()
        {
            var w = GetWindow<UE2UnityWindow>(true, "UE2Unity", true);
            w.minSize = new Vector2(820, 560);
        }

        // ------------------------------------------------------------------ shell

        public void CreateGUI()
        {
            var root = new VisualElement(); root.AddToClassList("ue-root");
            var sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(StyleSheetPath);
            if (sheet) root.styleSheets.Add(sheet);
            rootVisualElement.Add(root);

            var header = Div("ue-header");
            header.Add(Text("UE2Unity", "ue-logo"));
            _steps = Div("ue-steps");
            header.Add(_steps);
            root.Add(header);

            _body = Div("ue-body");
            root.Add(_body);

            var footer = Div("ue-footer");
            _footerInfo = Text("", "ue-footer-info");
            footer.Add(_footerInfo);
            _back = Btn("Back", () => Go(_step - 1));
            _next = Btn("Next", OnNext, "ue-btn--primary");
            footer.Add(_back); footer.Add(_next);
            root.Add(footer);

            _tree = new AssetTreeView();
            _tree.CheckedChanged += () => { UpdateFooter(); if (_step == 1) _sideRefresh?.Invoke(_highlighted); };
            _tree.Highlighted += n => { _highlighted = n; if (_step == 1) _sideRefresh?.Invoke(n); };

            TryLoadCachedRegistry();
            Go(0);
        }

        void Go(int step)
        {
            _step = Mathf.Clamp(step, 0, StepNames.Length - 1);
            RenderStepper();
            _body.Clear();
            switch (_step)
            {
                case 0: RenderProject(); break;
                case 1: RenderAssets(); break;
                case 2: RenderOptions(); break;
                case 3: RenderConvert(); break;
            }
            UpdateFooter();
        }

        void OnNext()
        {
            if (_step == 3) { Convert(); return; }
            Go(_step + 1);
        }

        void RenderStepper()
        {
            _steps.Clear();
            for (int i = 0; i < StepNames.Length; i++)
            {
                var s = Div("ue-step");
                if (i == _step) s.AddToClassList("ue-step--active");
                else if (i < _step) s.AddToClassList("ue-step--done");
                s.Add(Text(i < _step ? "✓" : (i + 1).ToString(), "ue-step-num"));
                s.Add(Text(StepNames[i], "ue-step-label"));
                int target = i;
                s.RegisterCallback<ClickEvent>(_ => { if (target < _step) Go(target); });
                _steps.Add(s);
                if (i < StepNames.Length - 1) _steps.Add(Div("ue-step-line"));
            }
        }

        void UpdateFooter()
        {
            _back.style.visibility = _step == 0 ? Visibility.Hidden : Visibility.Visible;
            _back.SetEnabled(!_scanning);
            switch (_step)
            {
                case 0:
                    var info = ProjectInfo(S.uprojectPath);
                    _footerInfo.text = info == null ? "Select an Unreal project" :
                        info.EngineFound ? $"{info.Name}  ·  UE {info.EngineAssociation}" : $"UE {info.EngineAssociation} not found";
                    _next.text = "Next";
                    _next.SetEnabled(info != null && info.EngineFound);
                    break;
                case 1:
                    var n = _tree.Checked.Count;
                    _footerInfo.text = _scanning ? "Scanning project…" :
                        _registry == null ? "" : $"{n} of {_registry.assets.Count} assets selected";
                    _next.text = "Next";
                    _next.SetEnabled(!_scanning && n > 0);
                    break;
                case 2:
                    _footerInfo.text = $"Destination: {S.outputRoot}";
                    _next.text = "Next";
                    _next.SetEnabled(true);
                    break;
                case 3:
                    _footerInfo.text = _converting ? _convertStatus : _lastReport != null ? "Conversion finished" : $"{_tree.Checked.Count} assets";
                    _next.text = _converting ? "Converting…" : _lastReport != null ? "Convert again" : "Convert";
                    _next.SetEnabled(!_converting && _tree.Checked.Count > 0);
                    _back.SetEnabled(!_converting);
                    break;
            }
        }

        // ------------------------------------------------------------------ step 1: project

        void RenderProject()
        {
            _body.Add(Text("Choose the Unreal project", "ue-title"));
            _body.Add(Text("Projects found in your \"Unreal Projects\" folder and recently opened in Unreal.", "ue-subtitle"));

            var list = new ScrollView(); list.AddToClassList("ue-cards");
            var projects = ProjectFinder.Find(S.recentProjects.Prepend(S.uprojectPath).Where(p => !string.IsNullOrEmpty(p)), S.engineRootOverride);
            if (projects.Count == 0)
                list.Add(Text("No projects found automatically. Use \"Browse…\".", "ue-subtitle"));
            foreach (var p in projects) list.Add(ProjectCard(p));
            _body.Add(list);

            var row = Div(); row.style.flexDirection = FlexDirection.Row; row.style.flexShrink = 0;
            var browse = Btn("Browse .uproject…", Browse); browse.style.marginLeft = 0;
            row.Add(browse);
            _body.Add(row);
        }

        VisualElement ProjectCard(UnrealProjectInfo p)
        {
            var card = Div("ue-card");
            if (string.Equals(p.Path, S.uprojectPath, StringComparison.OrdinalIgnoreCase)) card.AddToClassList("ue-card--selected");
            card.Add(Text("UE", "ue-card-icon"));
            var main = Div("ue-card-main");
            main.Add(Text(p.Name, "ue-card-title"));
            main.Add(Text(p.Path, "ue-card-sub"));
            card.Add(main);
            var chip = Text(p.EngineFound ? $"UE {p.EngineAssociation}" : $"UE {p.EngineAssociation ?? "?"} not installed", "ue-chip");
            chip.AddToClassList(p.EngineFound ? "ue-chip--ok" : "ue-chip--error");
            chip.tooltip = p.EngineRoot;
            card.Add(chip);
            card.RegisterCallback<ClickEvent>(e =>
            {
                SelectProject(p.Path);
                if (e.clickCount == 2 && p.EngineFound) Go(1);
            });
            return card;
        }

        void Browse()
        {
            var start = string.IsNullOrEmpty(S.uprojectPath) ? "" : Path.GetDirectoryName(S.uprojectPath);
            var path = EditorUtility.OpenFilePanel("Unreal project", start, "uproject");
            if (!string.IsNullOrEmpty(path)) SelectProject(Path.GetFullPath(path));
        }

        void SelectProject(string path)
        {
            if (!string.Equals(path, S.uprojectPath, StringComparison.OrdinalIgnoreCase))
            {
                _registry = null; _registryFor = null;
                _tree.Checked.Clear();
            }
            S.SetProject(path);
            Go(0);
        }

        static UnrealProjectInfo ProjectInfo(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            return new UnrealProjectInfo
            {
                Path = path, Name = Path.GetFileNameWithoutExtension(path),
                EngineAssociation = UnrealLocator.ReadEngineAssociation(path),
                EngineRoot = UnrealLocator.FindEngineRoot(path, S.engineRootOverride),
            };
        }

        // ------------------------------------------------------------------ step 2: assets

        void RenderAssets()
        {
            var head = Div(); head.style.flexDirection = FlexDirection.Row; head.style.flexShrink = 0;
            var titles = Div(); titles.style.flexGrow = 1;
            titles.Add(Text("Select assets", "ue-title"));
            titles.Add(Text(_registry == null ? "" : $"{_registry.project}  ·  UE {_registry.engine}  ·  {_registry.assets.Count} assets", "ue-subtitle"));
            head.Add(titles);
            var rescan = Btn("↻ Rescan", Scan, "ue-btn--small"); rescan.SetEnabled(!_scanning);
            head.Add(rescan);
            _body.Add(head);

            if (_scanning || _registryFor != S.uprojectPath)
            {
                var busy = Div("ue-busy");
                var spinner = Div("ue-spinner");
                spinner.schedule.Execute(() => spinner.style.rotate = new Rotate(new Angle(Time.realtimeSinceStartup * 360f % 360f))).Every(16);
                busy.Add(spinner);
                busy.Add(Text("Running Unreal in the background and reading the Asset Registry…\nThe first run can take 1-2 minutes.", "ue-busy-text"));
                _body.Add(busy);
                _body.Add(LogBox(true));
                if (!_scanning) Scan();
                return;
            }

            if (_registry.assets.Count == 0)
            {
                var empty = Div("ue-busy");
                empty.Add(Text($"No assets in {_registry.root}.\nAdd content to the project and rescan.", "ue-busy-text"));
                _body.Add(empty);
                return;
            }

            var split = Div("ue-split");
            split.Add(_tree);
            var side = Div("ue-pane", "ue-pane--side");
            split.Add(side);
            _body.Add(split);

            void RefreshSide(AssetTreeView.Node highlighted = null)
            {
                side.Clear();
                side.Add(Text("SELECTED", "ue-section"));
                side.Add(Text(_tree.Checked.Count.ToString(), "ue-big"));
                foreach (var g in _tree.CheckedAssets.GroupBy(a => a.type).OrderByDescending(g => g.Count()))
                {
                    var r = Div("ue-stat");
                    var k = Div("ue-stat-key");
                    var dot = Div("ue-row-dot", "t-" + g.Key); k.Add(dot);
                    k.Add(Text(AssetTreeView.ShortType(g.Key), null));
                    r.Add(k); r.Add(Text(g.Count().ToString(), "ue-stat-val"));
                    side.Add(r);
                }
                var deps = MissingDependencies().ToList();
                if (deps.Count > 0 && S.includeDependencies)
                    side.Add(Text($"+ {deps.Count} skeleton(s) included automatically", "ue-option-desc"));

                if (highlighted != null)
                {
                    side.Add(Div("ue-hr"));
                    side.Add(Text(highlighted.IsFolder ? "FOLDER" : "ASSET", "ue-section"));
                    side.Add(Text(highlighted.Name, "ue-card-title"));
                    side.Add(KV("Path", highlighted.Path));
                    if (!highlighted.IsFolder)
                    {
                        side.Add(KV("Type", highlighted.Asset.ueClass));
                        if (!string.IsNullOrEmpty(highlighted.Asset.skeleton)) side.Add(KV("Skeleton", Path.GetFileName(highlighted.Asset.skeleton)));
                        foreach (var t in highlighted.Asset.tags.Where(t => t.key != "Skeleton")) side.Add(KV(t.key, t.value));
                    }
                }
            }
            _sideRefresh = RefreshSide;
            RefreshSide(_highlighted);
        }

        /// <summary>Skeletons referenced by checked assets but not themselves checked.</summary>
        IEnumerable<string> MissingDependencies() =>
            _tree.CheckedAssets.Select(a => a.skeleton).Where(s => !string.IsNullOrEmpty(s))
                .Distinct().Where(s => !_tree.Checked.Contains(s));

        async void Scan()
        {
            var info = ProjectInfo(S.uprojectPath);
            if (info == null || !info.EngineFound) { Go(0); return; }

            _scanning = true;
            _log.Clear();
            if (_step == 1) Go(1);
            var script = Path.GetFullPath(PackageRoot + "/Tools~/ue/scan.py");
            Directory.CreateDirectory(StagingDir);
            _proc = new UnrealProcess();
            _proc.Log += (l, m) => AddLog(l, m);
            var started = DateTime.Now;
            try
            {
                var code = await _proc.RunPythonAsync(info.EngineRoot, info.Path, script,
                    new Dictionary<string, string> { ["UE2UNITY_OUT"] = RegistryPath });
                if (code == 0 && File.Exists(RegistryPath))
                {
                    _registry = JsonUtility.FromJson<Registry>(File.ReadAllText(RegistryPath));
                    _registryFor = info.Path;
                    _tree.SetRegistry(_registry);
                    AddLog(LogLevel.Info, $"Scan finished in {(DateTime.Now - started).TotalSeconds:0}s: {_registry.assets.Count} assets", true);
                }
                else AddLog(LogLevel.Error, $"Scan failed (exit code {code}).");
            }
            catch (Exception e) { AddLog(LogLevel.Error, e.Message); }
            finally
            {
                _scanning = false;
                if (this != null && _body != null && _step == 1)
                {
                    if (_registryFor == S.uprojectPath) Go(1);
                    else UpdateFooter(); // failed: keep the log visible
                }
            }
        }

        void TryLoadCachedRegistry()
        {
            if (!File.Exists(RegistryPath) || string.IsNullOrEmpty(S.uprojectPath)) return;
            try
            {
                var reg = JsonUtility.FromJson<Registry>(File.ReadAllText(RegistryPath));
                if (reg != null && reg.project == Path.GetFileNameWithoutExtension(S.uprojectPath))
                {
                    _registry = reg; _registryFor = S.uprojectPath;
                    _tree.SetRegistry(reg);
                }
            }
            catch { /* stale cache: rescan */ }
        }

        // ------------------------------------------------------------------ step 3: options

        void RenderOptions()
        {
            _body.Add(Text("Conversion options", "ue-title"));
            _body.Add(Text("Applied to every selected asset.", "ue-subtitle"));
            var form = new ScrollView(); form.AddToClassList("ue-form");

            var dest = new TextField { value = S.outputRoot }; dest.AddToClassList("ue-input");
            dest.RegisterValueChangedCallback(e => { S.outputRoot = e.newValue; S.Save(); UpdateFooter(); });
            form.Add(Option("Destination folder", "Inside Assets/. Folders mirror Unreal's /Game.", dest));

            var rig = Segmented(new[] { "Humanoid", "Generic" }, (int)S.defaultRig, i => { S.defaultRig = (RigMode)i; S.Save(); });
            form.Add(Option("Rig type", "Humanoid allows retargeting between characters. Generic keeps the original skeleton.", rig));

            var rm = Segmented(new[] { "Auto", "In Place", "Root Motion" }, (int)S.rootMotion, i => { S.rootMotion = (RootMotionMode)i; S.Save(); });
            form.Add(Option("Root motion", "Auto: root motion when the root bone moves in Unreal. In Place: the character animates without moving (for code-driven controllers).", rm));
            form.Add(Option("Notifies → Animation Events", "Each Anim Notify becomes an OnUENotify(string) event on the clip.",
                BoolToggle(S.importNotifiesAsEvents, v => S.importNotifiesAsEvents = v)));
            form.Add(Option("Include dependencies", "Skeleton meshes and animations used by selected assets are converted too.",
                BoolToggle(S.includeDependencies, v => S.includeDependencies = v)));
            _body.Add(form);
        }

        /// <summary>Pill-style segmented control (replaces the stock EnumField dropdown).</summary>
        static VisualElement Segmented(string[] labels, int selected, Action<int> onChange)
        {
            var bar = Div("ue-seg");
            for (int i = 0; i < labels.Length; i++)
            {
                int idx = i;
                var b = new Button { text = labels[i] };
                b.AddToClassList("ue-seg-btn");
                b.EnableInClassList("ue-seg-btn--on", i == selected);
                b.clicked += () =>
                {
                    foreach (var c in bar.Children()) c.RemoveFromClassList("ue-seg-btn--on");
                    b.AddToClassList("ue-seg-btn--on");
                    onChange(idx);
                };
                bar.Add(b);
            }
            return bar;
        }

        static Toggle BoolToggle(bool value, Action<bool> set)
        {
            var t = new Toggle { value = value }; t.AddToClassList("ue-check");
            t.RegisterValueChangedCallback(e => { set(e.newValue); S.Save(); });
            return t;
        }

        static VisualElement Option(string title, string desc, VisualElement control)
        {
            var o = Div("ue-option");
            var text = Div("ue-option-text");
            text.Add(Text(title, "ue-option-title"));
            text.Add(Text(desc, "ue-option-desc"));
            o.Add(text); o.Add(control);
            return o;
        }

        // ------------------------------------------------------------------ step 4: convert

        void RenderConvert()
        {
            if (_lastReport != null && !_converting) { RenderReport(); return; }
            _body.Add(Text(_converting ? "Converting…" : "Ready to convert", "ue-title"));
            _body.Add(Text($"{_registry?.project} → {S.outputRoot}", "ue-subtitle"));
            var pane = Div("ue-pane", "ue-pane--side", "ue-pane--wide");
            foreach (var g in _tree.CheckedAssets.GroupBy(a => a.type).OrderByDescending(g => g.Count()))
            {
                var r = Div("ue-stat");
                var k = Div("ue-stat-key"); k.Add(Div("ue-row-dot", "t-" + g.Key)); k.Add(Text(AssetTreeView.ShortType(g.Key), null));
                r.Add(k); r.Add(Text(g.Count().ToString(), "ue-stat-val"));
                pane.Add(r);
            }
            pane.Add(Div("ue-hr"));
            pane.Add(KV("Rig", S.defaultRig.ToString()));
            pane.Add(KV("Root motion", ObjectNames.NicifyVariableName(S.rootMotion.ToString())));
            pane.Add(KV("Notifies", S.importNotifiesAsEvents ? "Animation Events" : "Ignored"));
            _body.Add(pane);
            _body.Add(LogBox(false, grow: true));
        }

        void RenderReport()
        {
            var r = _lastReport;
            _body.Add(Text(r.Failed == 0 ? "Conversion finished" : "Conversion finished with errors", "ue-title"));
            _body.Add(Text(r.OutputFolder, "ue-subtitle"));

            var pane = Div("ue-pane", "ue-pane--side", "ue-pane--wide");
            pane.Add(Stat("Created", r.Created)); pane.Add(Stat("Updated", r.Updated));
            pane.Add(Stat("Unchanged", r.Unchanged)); pane.Add(Stat("Protected (edited in Unity)", r.Protected));
            pane.Add(Stat("Errors", r.Failed));
            pane.Add(Div("ue-hr"));
            var show = Btn("Show in Project", () =>
            {
                var folder = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(r.OutputFolder);
                if (folder) { EditorGUIUtility.PingObject(folder); Selection.activeObject = folder; }
            }, "ue-btn--small");
            show.style.marginLeft = 0; show.style.alignSelf = Align.FlexStart;
            pane.Add(show);
            _body.Add(pane);

            foreach (var (err, msg) in r.Messages) _log.Add((err ? LogLevel.Error : LogLevel.Info, msg, false));
            r.Messages.Clear();
            _body.Add(LogBox(false, grow: true));
        }

        static VisualElement Stat(string k, int v)
        {
            var row = Div("ue-stat");
            row.Add(Text(k, "ue-stat-key")); row.Add(Text(v.ToString(), "ue-stat-val"));
            return row;
        }

        async void Convert()
        {
            var info = ProjectInfo(S.uprojectPath);
            if (info == null || !info.EngineFound || _registry == null) return;

            var assets = _tree.Checked.ToList();
            var stage = Path.Combine(StagingDir, _registry.project);
            Directory.CreateDirectory(stage);
            var selPath = Path.Combine(stage, "selection.json");
            File.WriteAllText(selPath, JsonUtility.ToJson(new SelectionFile { assets = assets, includeDependencies = S.includeDependencies }, true));

            _converting = true; _lastReport = null; _log.Clear();
            _convertStatus = "Exporting from Unreal…";
            Go(3);
            var started = DateTime.Now;
            try
            {
                _proc = new UnrealProcess();
                _proc.Log += (l, m) =>
                {
                    if (m.StartsWith("progress ")) { _convertStatus = "Exporting " + m.Substring(9).Split(' ')[0]; UpdateFooter(); }
                    AddLog(l, m);
                };
                var script = Path.GetFullPath(PackageRoot + "/Tools~/ue/export.py");
                var code = await _proc.RunEditorPythonAsync(info.EngineRoot, info.Path, script,
                    new Dictionary<string, string> { ["UE2UNITY_IN"] = selPath, ["UE2UNITY_OUT"] = stage },
                    Path.Combine(stage, "export.log"));

                var manifestPath = Path.Combine(stage, "manifest.json");
                if (!File.Exists(manifestPath)) { AddLog(LogLevel.Error, $"Unreal exited (code {code}) without writing manifest.json."); return; }
                var manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(manifestPath));
                AddLog(LogLevel.Info, $"Export finished in {(DateTime.Now - started).TotalSeconds:0}s. Importing into Unity…");

                _convertStatus = "Importing into Unity…"; UpdateFooter();
                try
                {
                    _lastReport = Import.AnimationImporter.Import(stage, manifest, S,
                        (p, label) => EditorUtility.DisplayProgressBar("UE2Unity", $"Importing {label}…", p));
                }
                finally { EditorUtility.ClearProgressBar(); }
                AddLog(LogLevel.Info, $"Done in {(DateTime.Now - started).TotalSeconds:0}s.", true);
            }
            catch (Exception e) { AddLog(LogLevel.Error, e.ToString()); }
            finally
            {
                _converting = false;
                if (this != null && _body != null && _step == 3) Go(3);
            }
        }

        [Serializable] sealed class SelectionFile { public List<string> assets; public bool includeDependencies; }

        // ------------------------------------------------------------------ log

        VisualElement LogBox(bool collapsedIfEmpty, bool grow = false)
        {
            var box = new ScrollView(); box.AddToClassList("ue-log-box");
            if (grow) box.AddToClassList("ue-log-box--grow");
            if (collapsedIfEmpty && _log.Count == 0) box.AddToClassList("ue-log-box--collapsed");
            foreach (var (l, m, ok) in _log) box.Add(LogLine(l, m, ok));
            _logBox = box;
            return box;
        }

        void AddLog(LogLevel lvl, string msg, bool ok = false)
        {
            _log.Add((lvl, msg, ok));
            if (_logBox == null || _logBox.panel == null) return;
            _logBox.RemoveFromClassList("ue-log-box--collapsed");
            ((ScrollView)_logBox).Add(LogLine(lvl, msg, ok));
            _logBox.schedule.Execute(() => ((ScrollView)_logBox).scrollOffset = new Vector2(0, float.MaxValue));
        }

        static Label LogLine(LogLevel lvl, string msg, bool ok)
        {
            var l = Text(msg, "ue-log");
            if (ok) l.AddToClassList("ue-log--ok");
            else if (lvl == LogLevel.Warning) l.AddToClassList("ue-log--warning");
            else if (lvl == LogLevel.Error) l.AddToClassList("ue-log--error");
            return l;
        }

        void OnDisable() => _proc?.Cancel();

        // ------------------------------------------------------------------ helpers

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
            var b = new Button(onClick) { text = text };
            b.AddToClassList("ue-btn");
            if (extraClass != null) b.AddToClassList(extraClass);
            return b;
        }

        static VisualElement KV(string k, string v)
        {
            var r = Div("ue-kv");
            r.Add(Text(k, "ue-kv-k"));
            r.Add(Text(v ?? "—", "ue-kv-v"));
            return r;
        }
    }
}
