using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// Comparing and merging .mdz files: the commands on Tools > MDZip, on the
    /// right-click menus of MDZip Contents, an .mdz editor's tab and an .mdz in
    /// Solution Explorer, and the notice on a file that has merge conflicts.
    /// The tab they open is ComparePane.cs.
    /// </summary>
    internal static class CompareCommands
    {
        private const string CliUrl = "https://github.com/mdzip-project/mdzip-cli#readme";
        private static MdzipPackage package;

        public static void Register(MdzipPackage owner, OleMenuCommandService commands)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            package = owner;
            if (Package.GetGlobalService(typeof(SVsShell)) is IVsShell shell
                && ErrorHandler.Succeeded(shell.GetProperty((int)__VSSPROPID.VSSPROPID_InstallDirectory, out object ide)) && ide is string folder)
                GitFile.FallbackGit = Path.Combine(folder, @"CommonExtensions\Microsoft\TeamFoundation\Team Explorer\Git\cmd\git.exe");

            // Tools > MDZip and MDZip Contents: the active archive, or one you pick.
            Add(commands, PackageIds.CompareWithGit, () => WithFile(ActiveFile(), "Compare with Last Commit", CompareWithGit));
            Add(commands, PackageIds.CompareWithFile, () => WithFile(ActiveFile(), "Compare", CompareWithFile));
            Add(commands, PackageIds.ResolveMerge, () => WithFile(ActiveFile(), "Resolve Merge Conflicts", ResolveMerge));
            Add(commands, PackageIds.MergeAgain, () => WithFile(ActiveFile(), "Merge Again", MergeAgain));
            Add(commands, PackageIds.SetUpMergeDriver, SetUpDriver);
            // An editor's tab, and Solution Explorer: only for an .mdz.
            Add(commands, PackageIds.TabCompareWithGit, () => WithFile(TabFile(), null, CompareWithGit), TabFile);
            Add(commands, PackageIds.TabResolveMerge, () => WithFile(TabFile(), null, ResolveMerge), TabFile);
            Add(commands, PackageIds.ItemCompareWithGit, () => WithFile(SelectedFile(), null, CompareWithGit), SelectedFile);
            Add(commands, PackageIds.ItemResolveMerge, () => WithFile(SelectedFile(), null, ResolveMerge), SelectedFile);
        }

        private static void Add(OleMenuCommandService commands, int id, Action run, Func<string> shownFor = null)
        {
            var command = new OleMenuCommand((s, e) => run(), new CommandID(MdzipPackage.CommandSet, id));
            if (shownFor != null) command.BeforeQueryStatus += (s, e) => command.Visible = command.Enabled = shownFor() != null;
            commands.AddCommand(command);
        }

        // ---------- Which file ----------

        private static string ActiveFile() => ContentsService.Instance?.Active?.FilePath;

        private static string TabFile()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return Package.GetGlobalService(typeof(SVsShellMonitorSelection)) is IVsMonitorSelection monitor
                && ErrorHandler.Succeeded(monitor.GetCurrentElementValue((uint)VSConstants.VSSELELEMID.SEID_DocumentFrame, out object value))
                && value is IVsWindowFrame frame && ErrorHandler.Succeeded(frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out object view))
                ? (view as MdzEditorPane)?.FilePath : null;
        }

        // The .mdz selected in Solution Explorer, in a solution or an open folder.
        private static string SelectedFile()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(Package.GetGlobalService(typeof(SVsShellMonitorSelection)) is IVsMonitorSelection monitor)) return null;
            IntPtr hierarchyPointer = IntPtr.Zero, containerPointer = IntPtr.Zero;
            try
            {
                if (ErrorHandler.Failed(monitor.GetCurrentSelection(out hierarchyPointer, out uint item, out IVsMultiItemSelect multiple, out containerPointer))
                    || hierarchyPointer == IntPtr.Zero || multiple != null || item == VSConstants.VSITEMID_SELECTION || item == VSConstants.VSITEMID_NIL) return null;
                var hierarchy = Marshal.GetObjectForIUnknown(hierarchyPointer) as IVsHierarchy;
                string path = null;
                if (hierarchy is IVsProject project && ErrorHandler.Succeeded(project.GetMkDocument(item, out string document))) path = document;
                else if (hierarchy != null && ErrorHandler.Succeeded(hierarchy.GetCanonicalName(item, out string name))) path = name;
                return path != null && path.EndsWith(".mdz", StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;
            }
            finally
            {
                if (hierarchyPointer != IntPtr.Zero) Marshal.Release(hierarchyPointer);
                if (containerPointer != IntPtr.Zero) Marshal.Release(containerPointer);
            }
        }

        private static string PickFile(string title, string folder = null)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = "MDZip files (*.mdz)|*.mdz", InitialDirectory = folder ?? "" };
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }

        private static void WithFile(string path, string pickTitle, Action<string> run)
        {
            if (path == null && pickTitle != null) path = PickFile(pickTitle);
            if (path != null) run(path);
        }

        // Runs once the file on disk has what its editor shows: Git and the tab read the file.
        private static void WhenSaved(string path, bool mustSave, Action run)
        {
            MdzEditorPane pane = ContentsService.Instance?.FindPane(path);
            if (pane == null || !pane.IsDirty)
            {
                run();
                return;
            }
            string question = Path.GetFileName(path) + " has unsaved changes. Save it first?" + (mustSave ? "" : "\n\nChoose No to compare the version that's saved now.");
            switch ((VSConstants.MessageBoxResult)Ask(question, mustSave ? OLEMSGBUTTON.OLEMSGBUTTON_OKCANCEL : OLEMSGBUTTON.OLEMSGBUTTON_YESNOCANCEL))
            {
                case VSConstants.MessageBoxResult.IDOK:
                case VSConstants.MessageBoxResult.IDYES:
                    pane.SaveThen(run);
                    break;
                case VSConstants.MessageBoxResult.IDNO:
                    run();
                    break;
            }
        }

        // ---------- Compare ----------

        private static void CompareWithGit(string path) => WhenSaved(path, false, () => package.RunReported("compare with the last commit", async () =>
        {
            string name = Path.GetFileName(path);
            var file = new GitFile(path);
            // Say "isn't in a Git repository" before opening a tab.
            await file.GetRootAsync();
            await ComparePane.ShowCompareAsync(package, "git|" + file.FilePath, name + " (Last Commit ↔ File)", async folder =>
            {
                string committed = Path.Combine(folder, "committed.mdz");
                bool exists = await file.SaveCommittedAsync(committed);
                return new[]
                {
                    new CompareSide { Label = "Last commit", FileName = name, Path = exists ? committed : null, Missing = exists ? null : "The last commit doesn't have this file." },
                    FileSide("File", file.FilePath),
                };
            });
        }));

        private static void CompareWithFile(string path)
        {
            string other = PickFile("Compare " + Path.GetFileName(path) + " with", Path.GetDirectoryName(path));
            if (other == null) return;
            WhenSaved(path, false, () => package.RunReported("compare the files", () =>
                ComparePane.ShowCompareAsync(package, "files|" + path + "|" + other, Path.GetFileName(path) + " ↔ " + Path.GetFileName(other), folder =>
                    Task.FromResult(new[] { FileSide(Label(path, other), path), FileSide(Label(other, path), other) }))));
        }

        // Two files with the same name are told apart by their folders.
        private static string Label(string path, string other) =>
            Path.GetFileName(path).Equals(Path.GetFileName(other), StringComparison.OrdinalIgnoreCase) ? path : Path.GetFileName(path);

        private static CompareSide FileSide(string label, string path)
        {
            bool exists = File.Exists(path);
            return new CompareSide { Label = label, FileName = Path.GetFileName(path), Path = exists ? path : null, Missing = exists ? null : "The file isn't there any more." };
        }

        // ---------- Merge ----------

        public static void ResolveMerge(string path) => WhenSaved(path, true, () => package.RunReported("show the merge conflicts", async () =>
        {
            await new GitFile(path).GetRootAsync();
            await ComparePane.ShowMergeAsync(package, path);
        }));

        private static void MergeAgain(string path) => WhenSaved(path, true, () => package.RunReported("merge again", async () =>
        {
            var file = new GitFile(path);
            string name = Path.GetFileName(path);
            await file.GetRootAsync();
            HashSet<int> stages = await file.GetStagesAsync();
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (stages.Count == 0)
            {
                Say(name + " isn't waiting to be merged. Git can only merge a file again until it's marked as resolved.");
                return;
            }
            if (Ask("Merge " + name + " again? The choices you made so far are thrown away and the conflicts come back.", OLEMSGBUTTON.OLEMSGBUTTON_OKCANCEL) != (int)VSConstants.MessageBoxResult.IDOK) return;
            await file.MergeAgainAsync();
            await ComparePane.ShowMergeAsync(package, path, true);
        }));

        private static void SetUpDriver()
        {
            string folder = SearchControl.SolutionFolder();
            // Any file name does: only its repository counts.
            string path = ActiveFile() ?? (folder != null ? Path.Combine(folder, "any.mdz") : PickFile("Choose an .mdz in the repository"));
            if (path != null) package.RunReported("set up the merge driver", () => SetUpDriverAsync(new GitFile(path)));
        }

        /// <summary>Sets up `mdz merge` in the file's repository, asking first. False when cancelled.</summary>
        public static async Task<bool> SetUpDriverAsync(GitFile file)
        {
            string root = await file.GetRootAsync();
            bool cli = await GitFile.IsCliReadyAsync();
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!cli)
            {
                if (Ask("Git merges .mdz files with the mdz command, and version 2.2 or later of the MDZip CLI isn't on the PATH.\n\nOpen its page for install instructions? Restart Visual Studio after installing it, then set up the merge driver again.", OLEMSGBUTTON.OLEMSGBUTTON_YESNO) == (int)VSConstants.MessageBoxResult.IDYES)
                    MdzEditorPane.OpenExternal(CliUrl);
                return false;
            }
            if (Ask("Set up the MDZip merge driver for " + root + "?\n\nGit will then merge the documents inside an .mdz instead of the whole file. This adds the driver to this clone's Git settings, and a line for *.mdz to .gitattributes.", OLEMSGBUTTON.OLEMSGBUTTON_OKCANCEL) != (int)VSConstants.MessageBoxResult.IDOK)
                return false;
            string attributes = await file.SetUpDriverAsync();
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            Say("The MDZip merge driver is set up in this clone." + (attributes != null ? "\n\nCommit .gitattributes so the repository uses it. Each other clone needs this command run once too." : ""));
            return true;
        }

        private static int Ask(string text, OLEMSGBUTTON buttons) =>
            VsShellUtilities.ShowMessageBox(package, text, "MDZip", OLEMSGICON.OLEMSGICON_QUERY, buttons, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);

        private static void Say(string text) =>
            VsShellUtilities.ShowMessageBox(package, text, "MDZip", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
    }

    /// <summary>"This file has merge conflicts", with a link to resolve them, across the top of an .mdz editor.</summary>
    internal sealed class ConflictNotice : IVsInfoBarUIEvents
    {
        private readonly string path;
        private readonly IVsInfoBarUIElement element;
        private uint cookie;

        private ConflictNotice(string path, IVsInfoBarUIElement element)
        {
            this.path = path;
            this.element = element;
        }

        public bool IsOpen => cookie != 0;

        public static ConflictNotice Show(IVsWindowFrame frame, string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (ErrorHandler.Failed(frame.GetProperty((int)__VSFPROPID7.VSFPROPID_InfoBarHost, out object value)) || !(value is IVsInfoBarHost host)
                || !(Package.GetGlobalService(typeof(SVsInfoBarUIFactory)) is IVsInfoBarUIFactory factory)) return null;
            var model = new InfoBarModel(Path.GetFileName(path) + " has merge conflicts.", new[] { new InfoBarHyperlink("Resolve Conflicts") }, KnownMonikers.StatusWarning, isCloseButtonVisible: true);
            var notice = new ConflictNotice(path, factory.CreateInfoBar(model));
            notice.element.Advise(notice, out notice.cookie);
            host.AddInfoBar(notice.element);
            return notice;
        }

        public void Close()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (cookie != 0) element.Close();
        }

        void IVsInfoBarUIEvents.OnClosed(IVsInfoBarUIElement infoBarUIElement)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (cookie != 0) element.Unadvise(cookie);
            cookie = 0;
        }

        void IVsInfoBarUIEvents.OnActionItemClicked(IVsInfoBarUIElement infoBarUIElement, IVsInfoBarActionItem actionItem) => CompareCommands.ResolveMerge(path);
    }
}
