using System;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Newtonsoft.Json.Linq;

namespace MDZip.VisualStudio
{
    /// <summary>Command ids, matching MdzipCommands.vsct.</summary>
    internal static class PackageIds
    {
        // Tools > MDZip
        public const int ConnectCopilot = 0x0100;
        public const int ConnectClaudeCode = 0x0101;
        public const int ConnectCodex = 0x0102;
        public const int ConnectCursor = 0x0103;
        public const int ConnectCopilotCli = 0x0104;
        public const int CopyMcpSnippet = 0x0105;
        public const int McpStatus = 0x0106;
        public const int NavigationInEditor = 0x0107;

        // MDZip Contents
        public const int ContentsOpen = 0x0200;
        public const int ContentsNewDocument = 0x0201;
        public const int ContentsNewFolder = 0x0202;
        public const int ContentsAddFiles = 0x0203;
        public const int ContentsRename = 0x0204;
        public const int ContentsDelete = 0x0205;
        public const int ContentsSetEntryPoint = 0x0206;
        public const int ContentsCopyPath = 0x0207;
        public const int ContentsExtract = 0x0208;
        public const int ContentsReadme = 0x0209;
        public const int ContentsAgents = 0x020A;
        public const int ContentsManifest = 0x020B;
        public const int ContentsSearchArchive = 0x020C;
        public const int ContentsCollapseAll = 0x020D;

        // Tool windows
        public const int ShowContents = 0x0300;
        public const int ShowSearch = 0x0301;
        public const int ShowContentsView = 0x0302;
        public const int ShowSearchView = 0x0303;

        // Compare and merge (CompareCommands.cs)
        public const int CompareWithGit = 0x0400;
        public const int CompareWithFile = 0x0401;
        public const int ResolveMerge = 0x0402;
        public const int MergeAgain = 0x0403;
        public const int SetUpMergeDriver = 0x0404;
        public const int TabCompareWithGit = 0x0410;
        public const int TabResolveMerge = 0x0411;
        public const int ItemCompareWithGit = 0x0420;
        public const int ItemResolveMerge = 0x0421;

        // Download Web Images (MdzipPackage.cs)
        public const int DownloadWebImages = 0x0500;

        public const int ContentsToolbar = 0x2000;
        public const int ContentsContextMenu = 0x2100;
    }

    /// <summary>
    /// The MDZip Contents tool window's commands: its toolbar, its right-click
    /// menu and its keys. Each one asks the editor page to make the change
    /// (MdzEditorPane.Act, webview/src/contents.ts).
    /// </summary>
    internal static class ContentsCommands
    {
        private static MdzipPackage package;
        private static OleMenuCommandService commands;

        public static void Register(MdzipPackage owner, OleMenuCommandService service)
        {
            package = owner;
            commands = service;
            Add(PackageIds.ContentsOpen, () => { if (Control?.SelectedNode is ContentsNode n && !n.IsFolder) Open(n, true); }, c => c.SelectedNode != null && !c.SelectedNode.IsFolder, false);
            Add(PackageIds.ContentsNewDocument, () => NewDocument(Control), c => c.Pane != null, true);
            Add(PackageIds.ContentsNewFolder, () => NewFolder(Control), c => c.Pane != null, true);
            Add(PackageIds.ContentsAddFiles, () => AddFiles(Control, Control.TargetFolder, null), c => c.Pane != null, true);
            Add(PackageIds.ContentsRename, () => Rename(Control), c => c.SelectedNode != null && !c.SelectedNode.IsPending && c.SelectedNode.Kind != "manifest", true);
            Add(PackageIds.ContentsDelete, () => Delete(Control), c => c.SelectedNode != null && c.SelectedNode.Kind != "manifest", true);
            Add(PackageIds.ContentsSetEntryPoint, () => SetEntryPoint(Control), c => c.SelectedNode?.Kind == "document" && !c.SelectedNode.IsEntryPoint, true);
            Add(PackageIds.ContentsCopyPath, () => { if (Control?.SelectedNode is ContentsNode n) System.Windows.Clipboard.SetText(n.Path); }, c => c.SelectedNode != null, false);
            Add(PackageIds.ContentsExtract, () => Extract(Control), c => c.Pane != null && c.FilePaths.Any(), false);
            AddSupportFile(PackageIds.ContentsReadme, "README");
            AddSupportFile(PackageIds.ContentsAgents, "AGENTS");
            Add(PackageIds.ContentsManifest, () => Act(new JObject { ["action"] = "open", ["path"] = "manifest.json" }, true), c => c.FilePaths.Contains("manifest.json"), false);
            Add(PackageIds.ContentsSearchArchive, () => SearchToolWindow.ShowFor(package, Control?.Pane?.FilePath), c => c.Pane?.FilePath != null, false);
            Add(PackageIds.ContentsCollapseAll, () => Control?.CollapseAll(), c => c.Pane != null, false);
        }

        private static ContentsControl Control
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                return (package?.FindToolWindow(typeof(ContentsToolWindow), 0, false) as ContentsToolWindow)?.Control;
            }
        }

        private static void Add(int id, Action run, Func<ContentsControl, bool> enabled, bool edits)
        {
            var command = new OleMenuCommand((s, e) => { ThreadHelper.ThrowIfNotOnUIThread(); if (Control != null) run(); }, new CommandID(MdzipPackage.CommandSet, id));
            command.BeforeQueryStatus += (s, e) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                ContentsControl control = Control;
                command.Enabled = control != null && enabled(control) && !(edits && control.ReadOnly);
            };
            commands.AddCommand(command);
        }

        private static void AddSupportFile(int id, string kind)
        {
            string fileName = kind + ".md";
            var command = new OleMenuCommand((s, e) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                Act(new JObject { ["action"] = "addSupportFile", ["kind"] = kind }, true);
            }, new CommandID(MdzipPackage.CommandSet, id));
            command.BeforeQueryStatus += (s, e) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                ContentsControl control = Control;
                bool has = control != null && control.FilePaths.Any(p => !p.Contains("/") && (p.Equals(fileName, StringComparison.OrdinalIgnoreCase) || p.Equals(kind + ".markdown", StringComparison.OrdinalIgnoreCase)));
                command.Text = (has ? "Open " : "Add ") + fileName;
                command.Enabled = control?.Pane != null && (has || !control.ReadOnly);
            };
            commands.AddCommand(command);
        }

        public static void ShowContextMenu(int x, int y)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            commands?.ShowContextMenu(new CommandID(MdzipPackage.CommandSet, PackageIds.ContentsContextMenu), x, y);
        }

        // ---------- Actions ----------

        private static void Act(JObject action, bool activate = false, string[] addFiles = null, string extractFolder = null, Action<string> done = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            MdzEditorPane pane = ContentsService.Instance?.Active;
            if (pane == null) return;
            if (activate) pane.Activate();
            pane.Act(action, addFiles, extractFolder, done);
        }

        public static void Open(ContentsNode node, bool activate)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Act(new JObject { ["action"] = "open", ["path"] = node.Path }, activate);
        }

        public static void NewDocument(ContentsControl control)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string folder = control.TargetFolder;
            string name = InputDialog.Ask("New Document", "Name of the new Markdown document" + (folder.Length > 0 ? " in " + folder + "/" : "") + ":", "untitled.md",
                value => ValidateName(control, folder, value, true));
            if (name == null) return;
            Act(new JObject { ["action"] = "newDocument", ["dir"] = folder, ["name"] = name.Trim() }, true);
        }

        public static void NewFolder(ContentsControl control)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string folder = control.TargetFolder;
            string name = InputDialog.Ask("New Folder", "Name of the new folder" + (folder.Length > 0 ? " in " + folder + "/" : "") + ":", "folder",
                value => ValidateName(control, folder, value, false));
            if (name == null) return;
            control.AddPendingFolder(Join(folder, name.Trim()));
        }

        private static string ValidateName(ContentsControl control, string folder, string value, bool document)
        {
            string name = (value ?? "").Trim().Replace('\\', '/').Trim('/');
            if (name.Length == 0) return "Enter a name.";
            if (name.Split('/').Any(p => p == "." || p == ".." || p.Length == 0)) return "That isn't a valid path.";
            if (name.IndexOfAny(new[] { ':', '*', '?', '"', '<', '>', '|' }) >= 0) return "A name can't contain : * ? \" < > |";
            string path = Join(folder, name);
            if (document && !Path.HasExtension(path)) path += ".md";
            if (path.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) return "That name is reserved for the package manifest.";
            if (control.FilePaths.Any(p => p.Equals(path, StringComparison.OrdinalIgnoreCase))) return "\"" + path + "\" already exists.";
            return null;
        }

        private static string Join(string folder, string name) => string.IsNullOrEmpty(folder) ? name : folder + "/" + name;

        public static void Rename(ContentsControl control)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ContentsNode node = control.SelectedNode;
            if (node == null || node.IsPending || node.Kind == "manifest" || control.ReadOnly) return;
            string to = InputDialog.Ask(node.IsFolder ? "Rename or Move Folder" : "Rename or Move",
                "New path inside the archive (change the folders to move it):", node.Path,
                value =>
                {
                    string path = (value ?? "").Trim().Replace('\\', '/').Trim('/');
                    if (path.Length == 0) return "Enter a path.";
                    if (path.Split('/').Any(p => p == "." || p == ".." || p.Length == 0)) return "That isn't a valid path.";
                    if (path == node.Path) return null;
                    if (node.IsFolder && path.StartsWith(node.Path + "/", StringComparison.Ordinal)) return "A folder can't move into itself.";
                    if (!node.IsFolder && control.FilePaths.Any(p => p.Equals(path, StringComparison.OrdinalIgnoreCase))) return "\"" + path + "\" already exists.";
                    return null;
                });
            if (to == null) return;
            Move(control, node.Path, to.Trim().Replace('\\', '/').Trim('/'));
        }

        public static void Move(ContentsControl control, string from, string to)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (from == to || control.ReadOnly) return;
            if (control.FilePaths.Any(p => p.Equals(to, StringComparison.OrdinalIgnoreCase)))
            {
                Message("\"" + to + "\" already exists.");
                return;
            }
            Act(new JObject { ["action"] = "rename", ["path"] = from, ["to"] = to });
        }

        public static void Delete(ContentsControl control)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ContentsNode node = control.SelectedNode;
            if (node == null || node.Kind == "manifest" || control.ReadOnly) return;
            if (node.IsPending)
            {
                control.Refresh();
                return;
            }
            int count = node.IsFolder ? control.FilePaths.Count(p => p.StartsWith(node.Path + "/", StringComparison.Ordinal)) : 1;
            string what = node.IsFolder ? "the folder \"" + node.Path + "\" and the " + count + " file" + (count == 1 ? "" : "s") + " in it" : "\"" + node.Path + "\"";
            string note = node.IsEntryPoint ? "\n\nIt's the archive's entry point; another document becomes the entry point." : "";
            if (Ask("Delete " + what + " from the archive?" + note + "\n\nUntil you save, you can undo this by closing the file without saving.") != VSConstants.MessageBoxResult.IDOK) return;
            Act(node.IsFolder
                ? new JObject { ["action"] = "delete", ["folders"] = new JArray(node.Path) }
                : new JObject { ["action"] = "delete", ["paths"] = new JArray(node.Path) });
        }

        private static void SetEntryPoint(ContentsControl control)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (control.SelectedNode is ContentsNode node) Act(new JObject { ["action"] = "setEntryPoint", ["path"] = node.Path });
        }

        /// <summary>Adds files to a folder in the archive; picks them first when <paramref name="files"/> is null.</summary>
        public static void AddFiles(ContentsControl control, string folder, string[] files)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (control.Pane == null || control.ReadOnly) return;
            if (files == null)
            {
                var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Add Files to " + (folder.Length > 0 ? folder + "/" : "the archive") };
                if (dialog.ShowDialog() != true) return;
                files = dialog.FileNames;
            }
            if (files.Length == 0) return;
            var replaced = files.Select(f => Join(folder, Path.GetFileName(f)))
                .Where(p => control.FilePaths.Any(e => e.Equals(p, StringComparison.OrdinalIgnoreCase))).ToList();
            if (replaced.Count > 0 && Ask("Replace " + string.Join(", ", replaced.Take(5)) + (replaced.Count > 5 ? " and " + (replaced.Count - 5) + " more" : "") + " in the archive?") != VSConstants.MessageBoxResult.IDOK)
                return;
            Act(new JObject { ["action"] = "addFiles", ["dir"] = folder }, false, files);
        }

        private static void Extract(ContentsControl control)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ContentsNode node = control.SelectedNode;
            string what = node == null ? "the whole archive" : node.IsFolder ? node.Path + "/" : node.Path;
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog { Description = "Extract " + what + " to:", ShowNewFolderButton = true })
            {
                string archive = control.Pane?.FilePath;
                if (archive != null) dialog.SelectedPath = Path.GetDirectoryName(archive);
                if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                string target = dialog.SelectedPath;
                if (Directory.EnumerateFileSystemEntries(target).Any()
                    && Ask("Files in " + target + " with the same names will be replaced. Continue?") != VSConstants.MessageBoxResult.IDOK)
                    return;
                JObject action = node == null ? new JObject { ["action"] = "extract", ["folders"] = new JArray("") }
                    : node.IsFolder ? new JObject { ["action"] = "extract", ["folders"] = new JArray(node.Path) }
                    : new JObject { ["action"] = "extract", ["paths"] = new JArray(node.Path) };
                // As contents.ts names them: a picked file or folder goes straight into the target folder.
                string extracted = node == null ? target : Path.Combine(target, node.Path.Substring(node.Path.LastIndexOf('/') + 1));
                Act(action, false, null, target, note => ShowExtracted(note, target, extracted));
            }
        }

        private static void ShowExtracted(string note, string target, string extracted)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            bool isFile = File.Exists(extracted);
            if (!isFile && !Directory.Exists(extracted)) extracted = target;
            string text = isFile ? "Extracted " + Path.GetFileName(extracted) + " to " + target + "." : note.TrimEnd('.') + " to " + extracted + ".";
            if (!(package.FindToolWindow(typeof(ContentsToolWindow), 0, false) is ContentsToolWindow window))
            {
                Message(text);
                return;
            }
            var show = new InfoBarHyperlink("Open folder", (Action)(() => ShowInExplorer(extracted)));
            window.ShowNotice(text, isFile ? new[] { new InfoBarHyperlink("Open file", (Action)(() => OpenExtracted(extracted))), show } : new[] { show });
        }

        // An archive can hold anything, so only kinds that can't run code open
        // in their own app. The rest (a script, an .exe, an .html page) opens
        // in Visual Studio, which shows it instead of running it.
        private static readonly string[] OpenInOwnApp =
        {
            ".pdf", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".ico",
            ".mp3", ".wav", ".mp4", ".mov", ".webm", ".docx", ".xlsx", ".pptx",
        };

        private static void OpenExtracted(string file)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!File.Exists(file)) { Message(file + " isn't there any more."); return; }
            try
            {
                if (OpenInOwnApp.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })?.Dispose();
                else
                    VsShellUtilities.OpenDocument(package, file);
            }
            catch (Exception ex) when (!ErrorHandler.IsCriticalException(ex)) { Message("Couldn't open " + file + ": " + ex.Message); }
        }

        // A file is selected in its folder; a folder opens.
        private static void ShowInExplorer(string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            bool isFile = File.Exists(path);
            if (!isFile && !Directory.Exists(path)) { Message(path + " isn't there any more."); return; }
            try { Process.Start(new ProcessStartInfo("explorer.exe", (isFile ? "/select," : "") + "\"" + path + "\"") { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) when (!ErrorHandler.IsCriticalException(ex)) { Message("Couldn't open " + path + ": " + ex.Message); }
        }

        private static VSConstants.MessageBoxResult Ask(string text) =>
            (VSConstants.MessageBoxResult)VsShellUtilities.ShowMessageBox(package, text, "MDZip", OLEMSGICON.OLEMSGICON_QUERY, OLEMSGBUTTON.OLEMSGBUTTON_OKCANCEL, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);

        private static void Message(string text) =>
            VsShellUtilities.ShowMessageBox(package, text, "MDZip", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
    }
}
