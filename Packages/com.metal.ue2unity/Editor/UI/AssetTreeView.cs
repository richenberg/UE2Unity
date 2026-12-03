using System;
using System.Collections.Generic;
using System.Linq;
using UE2Unity.Editor.Model;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace UE2Unity.Editor.UI
{
    /// <summary>Searchable, filterable checkbox tree over a scan Registry.</summary>
    public sealed class AssetTreeView : VisualElement
    {
        public static readonly string[] FilterTypes = { "Anim", "BlendSpace", "Montage", "SkeletalMesh", "StaticMesh", "Material", "Texture", "Level", "Other" };

        public sealed class Node
        {
            public string Path, Name;
            public AssetEntry Asset;           // null => folder
            public List<Node> Children = new();
            public List<AssetEntry> LeafCache;
            public bool IsFolder => Asset == null;
        }

        public readonly HashSet<string> Checked = new();
        public readonly HashSet<string> ActiveFilters = new() { "Anim", "BlendSpace", "Montage", "SkeletalMesh" };
        public event Action CheckedChanged;
        public event Action<Node> Highlighted;

        Registry _registry;
        string _search = "";
        readonly TreeView _tree;
        readonly VisualElement _filters;

        public AssetTreeView()
        {
            AddToClassList("ue-pane"); AddToClassList("ue-pane--tree");

            var toolbar = new VisualElement(); toolbar.AddToClassList("ue-toolbar");
            var search = new TextField(); search.AddToClassList("ue-search");
            search.textEdition.placeholder = "Search assets…";
            search.RegisterValueChangedCallback(e => { _search = e.newValue ?? ""; Rebuild(); });
            toolbar.Add(search);
            toolbar.Add(SmallBtn("Expand all", () => _tree.ExpandAll()));
            toolbar.Add(SmallBtn("Collapse all", () => _tree.CollapseAll()));
            toolbar.Add(SmallBtn("Select visible", () => SetAllVisible(true)));
            toolbar.Add(SmallBtn("Clear", () => { Checked.Clear(); _tree.RefreshItems(); CheckedChanged?.Invoke(); }));
            Add(toolbar);

            _filters = new VisualElement(); _filters.AddToClassList("ue-filters");
            Add(_filters);

            _tree = new TreeView { fixedItemHeight = 24, selectionType = SelectionType.Single };
            _tree.AddToClassList("ue-tree");
            _tree.makeItem = MakeRow;
            _tree.bindItem = BindRow;
            _tree.selectionChanged += sel => Highlighted?.Invoke(sel.OfType<Node>().FirstOrDefault());
            Add(_tree);
        }

        static Button SmallBtn(string text, Action a)
        {
            var b = new Button(a) { text = text };
            b.AddToClassList("ue-btn"); b.AddToClassList("ue-btn--small"); b.AddToClassList("ue-btn--ghost");
            return b;
        }

        public void SetRegistry(Registry reg)
        {
            _registry = reg;
            Checked.RemoveWhere(p => reg == null || reg.assets.All(a => a.path != p));
            BuildFilters();
            Rebuild();
        }

        // Only show filter chips for types present in the project.
        void BuildFilters()
        {
            _filters.Clear();
            if (_registry == null) return;
            var counts = _registry.assets.GroupBy(a => FilterOf(a.type)).ToDictionary(g => g.Key, g => g.Count());
            foreach (var f in FilterTypes)
            {
                if (!counts.TryGetValue(f, out var n)) continue;
                var b = new Button { text = $"{f}  {n}", userData = f };
                b.AddToClassList("ue-filter");
                b.EnableInClassList("ue-filter--on", ActiveFilters.Contains(f));
                b.clicked += () =>
                {
                    if (!ActiveFilters.Remove(f)) ActiveFilters.Add(f);
                    b.EnableInClassList("ue-filter--on", ActiveFilters.Contains(f));
                    Rebuild();
                };
                _filters.Add(b);
            }
        }

        public IEnumerable<AssetEntry> CheckedAssets =>
            _registry?.assets.Where(a => Checked.Contains(a.path)) ?? Enumerable.Empty<AssetEntry>();

        // ---------------------------------------------------------------- rows

        VisualElement MakeRow()
        {
            var row = new VisualElement(); row.AddToClassList("ue-row");
            var toggle = new Toggle();
            toggle.RegisterValueChangedCallback(e =>
            {
                if (row.userData is not Node n) return;
                foreach (var a in Leaves(n)) { if (e.newValue) Checked.Add(a.path); else Checked.Remove(a.path); }
                _tree.RefreshItems();
                CheckedChanged?.Invoke();
            });
            row.Add(toggle);
            var folder = new VisualElement(); folder.AddToClassList("ue-row-folder-icon");
            folder.style.backgroundImage = new StyleBackground((Texture2D)EditorGUIUtility.IconContent("Folder Icon").image);
            row.Add(folder);
            var dot = new VisualElement(); dot.AddToClassList("ue-row-dot"); row.Add(dot);
            var name = new Label(); name.AddToClassList("ue-row-name"); row.Add(name);
            var type = new Label(); type.AddToClassList("ue-row-type"); row.Add(type);
            return row;
        }

        void BindRow(VisualElement row, int index)
        {
            var n = _tree.GetItemDataForIndex<Node>(index);
            row.userData = n;
            row.EnableInClassList("ue-row--folder", n.IsFolder);
            var leaves = Leaves(n);
            var checkedCount = leaves.Count(a => Checked.Contains(a.path));
            var toggle = row.Q<Toggle>();
            toggle.SetValueWithoutNotify(checkedCount > 0 && checkedCount == leaves.Count);
            var partial = checkedCount > 0 && checkedCount < leaves.Count;
            toggle.showMixedValue = partial;
            row.EnableInClassList("ue-row--partial", partial);
            row.Q(className: "ue-row-folder-icon").style.display = n.IsFolder ? DisplayStyle.Flex : DisplayStyle.None;
            var dot = row.Q(className: "ue-row-dot");
            dot.style.display = n.IsFolder ? DisplayStyle.None : DisplayStyle.Flex;
            dot.ClearClassList(); dot.AddToClassList("ue-row-dot");
            if (!n.IsFolder) dot.AddToClassList("t-" + n.Asset.type);
            row.Q<Label>(className: "ue-row-name").text = n.Name;
            row.Q<Label>(className: "ue-row-type").text = n.IsFolder
                ? (checkedCount > 0 ? $"{checkedCount}/{leaves.Count}" : leaves.Count.ToString())
                : ShortType(n.Asset.type);
        }

        static List<AssetEntry> Leaves(Node n)
        {
            if (n.LeafCache != null) return n.LeafCache;
            n.LeafCache = n.IsFolder ? n.Children.SelectMany(Leaves).ToList() : new List<AssetEntry> { n.Asset };
            return n.LeafCache;
        }

        void SetAllVisible(bool on)
        {
            if (_registry == null) return;
            foreach (var a in _registry.assets.Where(Passes)) { if (on) Checked.Add(a.path); else Checked.Remove(a.path); }
            _tree.RefreshItems();
            CheckedChanged?.Invoke();
        }

        bool Passes(AssetEntry a) =>
            (_search.Length == 0 || a.path.IndexOf(_search, StringComparison.OrdinalIgnoreCase) >= 0)
            && ActiveFilters.Contains(FilterOf(a.type));

        public static string FilterOf(string type) => type switch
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

        public static string ShortType(string t) => t switch
        {
            "AnimSequence" => "ANIM", "AnimMontage" => "MONTAGE", "SkeletalMesh" => "SK MESH", "Skeleton" => "SKELETON",
            "StaticMesh" => "MESH", "MaterialInstanceConstant" => "MAT INST", "Material" => "MATERIAL", "Texture2D" => "TEXTURE",
            "World" => "LEVEL", "BlendSpace" => "BLEND 2D", "BlendSpace1D" => "BLEND 1D", "PhysicsAsset" => "PHYSICS",
            "AnimBlueprint" => "ANIM BP", _ => t.ToUpperInvariant(),
        };

        // ---------------------------------------------------------------- build

        void Rebuild()
        {
            var items = new List<TreeViewItemData<Node>>();
            if (_registry != null)
            {
                var root = new Node { Path = "", Name = "" };
                var index = new Dictionary<string, Node>();
                foreach (var a in _registry.assets.Where(Passes))
                {
                    var parts = a.path.Trim('/').Split('/');
                    var cur = root;
                    var p = "";
                    for (int i = 0; i < parts.Length - 1; i++)
                    {
                        p += "/" + parts[i];
                        if (!index.TryGetValue(p, out var next))
                        {
                            next = new Node { Path = p, Name = parts[i] };
                            index[p] = next; cur.Children.Add(next);
                        }
                        cur = next;
                    }
                    cur.Children.Add(new Node { Path = a.path, Name = a.name, Asset = a });
                }
                // Skip the lone "/Game" level: show its children as roots.
                var top = root.Children.Count == 1 && root.Children[0].IsFolder ? root.Children[0].Children : root.Children;
                int id = 0;
                items = top.Select(c => ToItem(c, ref id)).ToList();
            }
            _tree.SetRootItems(items);
            _tree.Rebuild();
            if (_search.Length > 0) _tree.ExpandAll();
            else foreach (var i in items) _tree.ExpandItem(i.id);
        }

        static TreeViewItemData<Node> ToItem(Node n, ref int id)
        {
            var myId = id++;
            n.Children.Sort((a, b) => a.IsFolder != b.IsFolder ? (a.IsFolder ? -1 : 1) : string.CompareOrdinal(a.Name, b.Name));
            var kids = new List<TreeViewItemData<Node>>();
            foreach (var c in n.Children) kids.Add(ToItem(c, ref id));
            return new TreeViewItemData<Node>(myId, n, kids);
        }
    }
}
