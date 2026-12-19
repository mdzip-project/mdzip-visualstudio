using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// View > Other Windows > MDZip Contents: the files inside the active .mdz
    /// as a tree, docked with Solution Explorer. A click shows a file in the
    /// archive's MDZip editor; the toolbar and right-click menu add, rename,
    /// move, delete and extract files (ContentsCommands.cs). The tree comes from
    /// the editor page ('contents' messages), and every change goes back to it
    /// ('act'), so the file is only ever changed in one place and saved the
    /// usual way.
    /// </summary>
    [Guid("5d0e9b37-8c41-4f7a-b2e6-3a9c1d4e7f20")]
    public sealed class ContentsToolWindow : ToolWindowPane
    {
        public ContentsToolWindow() : base(null)
        {
            Caption = "MDZip Contents";
            BitmapImageMoniker = KnownMonikers.MarkdownFile;
            ToolBar = new CommandID(MdzipPackage.CommandSet, PackageIds.ContentsToolbar);
            Content = new ContentsControl();
            InfoBarActionItemClicked += (s, e) => (e.ActionItem.ActionContext as Action)?.Invoke();
        }

        private InfoBarModel notice;

        /// <summary>Shows a notice above the tree, in place of the last one. Each link's ActionContext is the Action it runs.</summary>
        internal void ShowNotice(string text, InfoBarHyperlink[] links)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (notice != null) RemoveInfoBar(notice);
            notice = new InfoBarModel(text, links, KnownMonikers.StatusInformation, isCloseButtonVisible: true);
            AddInfoBar(notice);
        }

        internal ContentsControl Control => (ContentsControl)Content;
    }

    /// <summary>One file or folder in the tree.</summary>
    internal sealed class ContentsNode
    {
        public string Name;
        /// <summary>Archive path; folders have no trailing slash.</summary>
        public string Path;
        /// <summary>folder, document, image, manifest or file.</summary>
        public string Kind;
        public bool IsEntryPoint;
        public bool IsPending;
        public long? Size;
        public readonly List<ContentsNode> Children = new List<ContentsNode>();
        public bool IsFolder => Kind == "folder";
        public string Folder => IsFolder ? Path : (Path.Contains("/") ? Path.Substring(0, Path.LastIndexOf('/')) : "");
    }

    internal sealed class ContentsControl : DockPanel
    {
        private const string TreeDragFormat = "MDZip.ContentsNode";

        private readonly TreeView tree = new TreeView();
        private readonly TextBlock header = new TextBlock();
        private readonly TextBlock empty = new TextBlock();
        // Per archive: folders the reader expanded, and folders made with New
        // Folder that have no files yet (an archive stores no empty folders
        // unless it has directory entries).
        private readonly Dictionary<string, HashSet<string>> expanded = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> pendingFolders = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        private string shownArchive;
        private string shownDocument;
        private Point dragStart;
        private bool suppressOpen;

        public ContentsControl()
        {
            SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            SetResourceReference(TextElement_ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

            header.Margin = new Thickness(6, 4, 6, 4);
            header.TextTrimming = TextTrimming.CharacterEllipsis;
            header.FontWeight = FontWeights.SemiBold;
            header.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            SetDock(header, Dock.Top);
            Children.Add(header);

            empty.Text = "Open an .mdz file to see the files inside it.";
            empty.Margin = new Thickness(8);
            empty.TextWrapping = TextWrapping.Wrap;
            empty.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            SetDock(empty, Dock.Top);
            Children.Add(empty);

            tree.BorderThickness = new Thickness(0);
            tree.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            tree.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            tree.SetResourceReference(StyleProperty, VsResourceKeys.ThemedDialogTreeViewStyleKey);
            tree.AllowDrop = true;
            tree.SelectedItemChanged += OnSelectedItemChanged;
            tree.MouseDoubleClick += (s, e) => { if (SelectedNode is ContentsNode n && !n.IsFolder) { ContentsCommands.Open(n, true); e.Handled = true; } };
            tree.KeyDown += OnKeyDown;
            tree.PreviewMouseLeftButtonDown += (s, e) => dragStart = e.GetPosition(tree);
            tree.PreviewMouseRightButtonDown += OnRightButtonDown;
            tree.MouseRightButtonUp += OnRightButtonUp;
            tree.PreviewMouseMove += OnPreviewMouseMove;
            tree.DragOver += OnDragOver;
            tree.Drop += OnDrop;
            Children.Add(tree);

            if (ContentsService.Instance != null) ContentsService.Instance.Changed += (s, e) => Refresh();
            Refresh();
        }

        private static readonly DependencyProperty TextElement_ForegroundProperty = System.Windows.Documents.TextElement.ForegroundProperty;

        public MdzEditorPane Pane => ContentsService.Instance?.Active;

        public bool ReadOnly => (bool?)Pane?.Contents?["readOnly"] ?? true;

        public ContentsNode SelectedNode => (tree.SelectedItem as TreeViewItem)?.Tag as ContentsNode;

        /// <summary>The folder new files go in: the selected folder, or the selected file's folder.</summary>
        public string TargetFolder => SelectedNode?.Folder ?? "";

        /// <summary>All file paths in the archive.</summary>
        public IEnumerable<string> FilePaths =>
            (Pane?.Contents?["files"] as JArray)?.Select(f => (string)f["path"]) ?? Enumerable.Empty<string>();

        public void AddPendingFolder(string path)
        {
            if (Pane?.FilePath == null) return;
            if (!pendingFolders.TryGetValue(Pane.FilePath, out HashSet<string> set)) pendingFolders[Pane.FilePath] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(path);
            // Show it opened, with its parents.
            HashSet<string> open = Expanded(Pane.FilePath);
            string[] parts = path.Split('/');
            for (int i = 1; i <= parts.Length; i++) open.Add(string.Join("/", parts.Take(i)));
            Refresh(path);
        }

        public void CollapseAll()
        {
            if (Pane?.FilePath != null) Expanded(Pane.FilePath).Clear();
            foreach (TreeViewItem item in tree.Items.OfType<TreeViewItem>()) SetExpanded(item, false);
        }

        private static void SetExpanded(TreeViewItem item, bool value)
        {
            item.IsExpanded = value;
            foreach (TreeViewItem child in item.Items.OfType<TreeViewItem>()) SetExpanded(child, value);
        }

        private HashSet<string> Expanded(string archive)
        {
            if (!expanded.TryGetValue(archive, out HashSet<string> set)) expanded[archive] = set = new HashSet<string>(StringComparer.Ordinal);
            return set;
        }

        // ---------- Building the tree ----------

        public void Refresh(string select = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            MdzEditorPane pane = Pane;
            JObject contents = pane?.Contents;
            if (pane == null || contents == null)
            {
                header.Text = "";
                header.Visibility = Visibility.Collapsed;
                empty.Visibility = Visibility.Visible;
                tree.Visibility = Visibility.Collapsed;
                tree.Items.Clear();
                shownArchive = null;
                return;
            }
            header.Text = Path.GetFileName(pane.FilePath) + (ReadOnly ? "  (read-only)" : "");
            header.ToolTip = pane.FilePath;
            header.Visibility = Visibility.Visible;
            empty.Visibility = Visibility.Collapsed;
            tree.Visibility = Visibility.Visible;

            string keep = select ?? (shownArchive == pane.FilePath ? SelectedNode?.Path : null);
            string current = (string)contents["currentPath"];
            if (select == null && current != null && (shownArchive != pane.FilePath || current != shownDocument))
            {
                // The editor moved to another file (a new document, a link, a search result): show it here too.
                keep = current;
                HashSet<string> reveal = Expanded(pane.FilePath);
                for (int slash = current.IndexOf('/'); slash > 0; slash = current.IndexOf('/', slash + 1)) reveal.Add(current.Substring(0, slash));
            }
            shownArchive = pane.FilePath;
            shownDocument = current;
            List<ContentsNode> roots = Build(contents, pendingFolders.TryGetValue(pane.FilePath, out HashSet<string> pending) ? pending : null);
            HashSet<string> open = Expanded(pane.FilePath);

            suppressOpen = true;
            try
            {
                tree.Items.Clear();
                TreeViewItem toSelect = null;
                foreach (ContentsNode node in roots) tree.Items.Add(MakeItem(node, open, current, keep, ref toSelect));
                if (toSelect != null)
                {
                    toSelect.IsSelected = true;
                    toSelect.BringIntoView();
                }
            }
            finally { suppressOpen = false; }
        }

        /// <summary>
        /// The archive's files as a tree: folders from file paths, directory
        /// entries and pending folders; the entry point first at the top, then
        /// folders, then files, by name.
        /// </summary>
        internal static List<ContentsNode> Build(JObject contents, HashSet<string> pending)
        {
            string entryPoint = (string)contents["entryPoint"];
            var root = new ContentsNode { Kind = "folder", Path = "" };
            var folders = new Dictionary<string, ContentsNode>(StringComparer.Ordinal) { [""] = root };

            ContentsNode FolderNode(string path)
            {
                if (folders.TryGetValue(path, out ContentsNode existing)) return existing;
                int slash = path.LastIndexOf('/');
                ContentsNode parent = FolderNode(slash < 0 ? "" : path.Substring(0, slash));
                var node = new ContentsNode { Kind = "folder", Path = path, Name = slash < 0 ? path : path.Substring(slash + 1) };
                parent.Children.Add(node);
                folders[path] = node;
                return node;
            }

            foreach (JToken folder in (contents["folders"] as JArray) ?? new JArray()) FolderNode((string)folder);
            var files = new HashSet<string>(StringComparer.Ordinal);
            foreach (JToken file in (contents["files"] as JArray) ?? new JArray())
            {
                string path = (string)file["path"];
                files.Add(path);
                int slash = path.LastIndexOf('/');
                ContentsNode parent = FolderNode(slash < 0 ? "" : path.Substring(0, slash));
                parent.Children.Add(new ContentsNode
                {
                    Kind = (string)file["kind"] ?? "file",
                    Path = path,
                    Name = slash < 0 ? path : path.Substring(slash + 1),
                    IsEntryPoint = path == entryPoint,
                    Size = (long?)file["size"],
                });
            }
            if (pending != null)
            {
                // A pending folder stops being pending once something is in it.
                pending.RemoveWhere(p => files.Any(f => f.StartsWith(p + "/", StringComparison.Ordinal)));
                foreach (string folder in pending) FolderNode(folder).IsPending = true;
            }
            Sort(root, true);
            return root.Children;
        }

        private static void Sort(ContentsNode folder, bool top)
        {
            folder.Children.Sort((a, b) =>
            {
                if (top && a.IsEntryPoint != b.IsEntryPoint) return a.IsEntryPoint ? -1 : 1;
                if (a.IsFolder != b.IsFolder) return a.IsFolder ? -1 : 1;
                return NaturalCompare(a.Name, b.Name);
            });
            foreach (ContentsNode child in folder.Children.Where(c => c.IsFolder)) Sort(child, false);
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string a, string b);

        private static int NaturalCompare(string a, string b) => StrCmpLogicalW(a ?? "", b ?? "");

        private TreeViewItem MakeItem(ContentsNode node, HashSet<string> open, string current, string select, ref TreeViewItem toSelect)
        {
            var item = new TreeViewItem { Tag = node, Header = MakeHeader(node, node.Path == current) };
            TreeTheme.Apply(item);
            if (node.Path == select) toSelect = item;
            if (node.IsFolder)
            {
                foreach (ContentsNode child in node.Children) item.Items.Add(MakeItem(child, open, current, select, ref toSelect));
                item.IsExpanded = open.Contains(node.Path);
                item.Expanded += (s, e) => { if (e.OriginalSource == item) { open.Add(node.Path); item.Header = MakeHeader(node, false); } };
                item.Collapsed += (s, e) => { if (e.OriginalSource == item) { open.Remove(node.Path); item.Header = MakeHeader(node, false); } };
            }
            return item;
        }

        private object MakeHeader(ContentsNode node, bool current)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            ImageMoniker moniker =
                node.IsFolder ? (Expanded(shownArchive ?? "").Contains(node.Path) ? KnownMonikers.FolderOpened : KnownMonikers.FolderClosed)
                : node.Kind == "document" ? KnownMonikers.MarkdownFile
                : node.Kind == "image" ? KnownMonikers.Image
                : node.Kind == "manifest" ? KnownMonikers.JSONScript
                : KnownMonikers.Document;
            panel.Children.Add(new CrispImage { Moniker = moniker, Width = 16, Height = 16, Margin = new Thickness(0, 0, 5, 0) });
            var name = new TextBlock { Text = node.Name, VerticalAlignment = VerticalAlignment.Center };
            if (current) name.FontWeight = FontWeights.Bold;
            if (node.IsPending) name.FontStyle = FontStyles.Italic;
            panel.Children.Add(name);
            if (node.IsEntryPoint)
            {
                var note = new TextBlock { Text = "  entry point", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 };
                panel.Children.Add(note);
            }
            if (!node.IsFolder)
                panel.ToolTip = node.Path + (node.Size.HasValue ? "  (" + FormatSize(node.Size.Value) + ")" : "") + (node.IsEntryPoint ? "\nThe archive's entry point: the document it opens at." : "");
            else if (node.IsPending)
                panel.ToolTip = node.Path + "\nEmpty: it's kept once you add a file to it.";
            return panel;
        }

        internal static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " bytes";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
            return (bytes / (1024.0 * 1024)).ToString("0.#") + " MB";
        }

        // ---------- Input ----------

        private void OnSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            // A click on a file shows it, keeping focus here (as Solution Explorer's preview does).
            if (suppressOpen || !(SelectedNode is ContentsNode node) || node.IsFolder) return;
            if (Mouse.LeftButton == MouseButtonState.Pressed) ContentsCommands.Open(node, false);
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            ContentsNode node = SelectedNode;
            if (node == null) return;
            switch (e.Key)
            {
                case Key.Enter when !node.IsFolder:
                    ContentsCommands.Open(node, true);
                    e.Handled = true;
                    break;
                case Key.Delete:
                    ContentsCommands.Delete(this);
                    e.Handled = true;
                    break;
                case Key.F2:
                    ContentsCommands.Rename(this);
                    e.Handled = true;
                    break;
            }
        }

        private void OnRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Right-click selects what's under the mouse, as in Solution Explorer.
            TreeViewItem item = ItemAt(e.OriginalSource as DependencyObject);
            if (item != null)
            {
                suppressOpen = true;
                try { item.IsSelected = true; item.Focus(); }
                finally { suppressOpen = false; }
            }
        }

        private void OnRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (Pane == null) return;
            Point point = PointToScreen(e.GetPosition(this));
            ContentsCommands.ShowContextMenu((int)point.X, (int)point.Y);
            e.Handled = true;
        }

        private static TreeViewItem ItemAt(DependencyObject source)
        {
            while (source != null && !(source is TreeViewItem)) source = source is Visual || source is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
            return source as TreeViewItem;
        }

        // Dragging a file or folder onto a folder moves it; dragging files from
        // File Explorer adds them.
        private void OnPreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || ReadOnly) return;
            Vector moved = e.GetPosition(tree) - dragStart;
            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            TreeViewItem item = ItemAt(e.OriginalSource as DependencyObject);
            if (!(item?.Tag is ContentsNode node) || node.IsPending) return;
            DragDrop.DoDragDrop(item, new DataObject(TreeDragFormat, node.Path), DragDropEffects.Move);
        }

        private void OnDragOver(object sender, DragEventArgs e)
        {
            e.Effects = DragDropEffects.None;
            if (!ReadOnly)
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effects = DragDropEffects.Copy;
                else if (e.Data.GetDataPresent(TreeDragFormat)) e.Effects = DragDropEffects.Move;
            }
            e.Handled = true;
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (ReadOnly) return;
            ContentsNode target = ItemAt(e.OriginalSource as DependencyObject)?.Tag as ContentsNode;
            string folder = target?.Folder ?? "";
            if (e.Data.GetData(DataFormats.FileDrop) is string[] dropped)
            {
                ContentsCommands.AddFiles(this, folder, dropped.Where(File.Exists).ToArray());
            }
            else if (e.Data.GetData(TreeDragFormat) is string path)
            {
                string name = path.Contains("/") ? path.Substring(path.LastIndexOf('/') + 1) : path;
                string to = folder.Length == 0 ? name : folder + "/" + name;
                if (to != path && !folder.StartsWith(path + "/", StringComparison.Ordinal) && folder != path)
                    ContentsCommands.Move(this, path, to);
            }
            e.Handled = true;
        }
    }
}
