using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Task = System.Threading.Tasks.Task;

namespace MDZip.VisualStudio
{
    /// <summary>One side of a comparison: a file to read, or why there's none.</summary>
    internal sealed class CompareSide
    {
        public string Label;
        public string FileName;
        public string Path;
        public string Missing;
    }

    /// <summary>
    /// A document tab that compares two versions of an .mdz, or resolves the
    /// conflicts a Git merge left in one. The views are @mdzip/editor's, in a
    /// WebView2 (WebView/compare.html; webview/src/compare.ts lists the
    /// messages). Git's side is GitFile.cs; the commands are in
    /// CompareCommands.cs. Each resolution is written to the file straight
    /// away, as in VS Code; Complete Merge marks the file resolved.
    /// </summary>
    [Guid("c7a1e5d4-3b92-4f60-8d1e-5a6f7b8c9d02")]
    public sealed class ComparePane : ToolWindowPane, IVsWindowFrameNotify3, IVsFileChangeEvents
    {
        private static readonly Dictionary<string, ComparePane> Open = new Dictionary<string, ComparePane>(StringComparer.OrdinalIgnoreCase);
        private static int nextId;

        private readonly Grid root = new Grid();
        private MdzipPackage package;
        private string key;
        private WebView2 webView;
        private FileBridge bridge;
        private bool pageReady;
        private bool closed;

        // What the tab shows: a comparison (loadSides) or a merge (merge).
        private Func<string, Task<CompareSide[]>> loadSides;
        private GitFile merge;

        // Versions taken from Git, deleted with the tab.
        private readonly string tempFolder = Path.Combine(Path.GetTempPath(), "MDZip.VisualStudio", "compare-" + Guid.NewGuid().ToString("N"));
        private int loads;
        private bool keepMode;

        // The merge's file: our own writes, told apart from other programs' by its time.
        private uint fileChangeCookie;
        private DispatcherTimer reloadTimer;
        private DateTime knownWriteTime;
        private bool saveFailed;
        private bool working;

        // Typing the page hasn't handed over yet: closing waits for it.
        private bool busy;
        private bool closeWhenSaved;

        // Images from the web: blocked unless Tools > Options > MDZip or the
        // bar's Show Images says otherwise (WebImagesNotice.cs).
        private WebImagesBar webImagesBar;

        public ComparePane() : base(null)
        {
            Caption = "MDZip Compare";
            BitmapImageMoniker = KnownMonikers.CompareFiles;
            Content = root;
        }

        // ---------- Opening ----------

        /// <summary>Opens a comparison, or brings the one with the same key to the front and loads it again.</summary>
        internal static Task ShowCompareAsync(MdzipPackage package, string key, string title, Func<string, Task<CompareSide[]>> loadSides) =>
            ShowAsync(package, "compare|" + key, title, pane => pane.loadSides = loadSides);

        /// <summary>Opens the merge tab for a conflicted file. <paramref name="fresh"/>: the file was merged again, so start over.</summary>
        internal static Task ShowMergeAsync(MdzipPackage package, string path, bool fresh = false) =>
            ShowAsync(package, "merge|" + Path.GetFullPath(path), Path.GetFileName(path) + " (Merge Conflicts)", pane =>
            {
                pane.BitmapImageMoniker = KnownMonikers.Merge;
                pane.keepMode = pane.merge != null && !fresh;
                pane.merge = new GitFile(path);
            });

        private static async Task ShowAsync(MdzipPackage package, string key, string title, Action<ComparePane> configure)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            bool isNew = !Open.TryGetValue(key, out ComparePane pane);
            if (isNew)
            {
                pane = await package.FindToolWindowAsync(typeof(ComparePane), ++nextId, true, package.DisposalToken) as ComparePane;
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                if (!(pane?.Frame is IVsWindowFrame newFrame)) throw new InvalidOperationException("Visual Studio couldn't open a tab for it.");
                pane.package = package;
                pane.key = key;
                Open[key] = pane;
                newFrame.SetProperty((int)__VSFPROPID.VSFPROPID_ViewHelper, pane);
                VSColorTheme.ThemeChanged += pane.OnThemeChanged;
            }
            configure(pane);
            pane.Caption = title;
            ErrorHandler.ThrowOnFailure(((IVsWindowFrame)pane.Frame).Show());
            if (isNew) await pane.StartPageAsync();
            else pane.Load();
        }

        private async Task StartPageAsync()
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!await WebViewStarter.StartAsync(root, view => webView = view, () => closed)) return;
            CoreWebView2 core = webView.CoreWebView2;
            string webDir = Path.Combine(Path.GetDirectoryName(typeof(ComparePane).Assembly.Location), "WebView");
            core.SetVirtualHostNameToFolderMapping(FileBridge.PageHost, webDir, CoreWebView2HostResourceAccessKind.Allow);
            core.Settings.IsStatusBarEnabled = false;
            core.WebMessageReceived += OnWebMessageReceived;
            bridge = new FileBridge(core, () => merge?.FilePath);
            core.NewWindowRequested += (s, e) => { e.Handled = true; MdzEditorPane.OpenExternal(e.Uri); };
            core.NavigationStarting += (s, e) =>
            {
                if (e.Uri.StartsWith("https://" + FileBridge.PageHost + "/", StringComparison.OrdinalIgnoreCase)) return;
                e.Cancel = true;
                MdzEditorPane.OpenExternal(e.Uri);
            };
            webImagesBar = new WebImagesBar(package, "compare", () => Frame as IVsWindowFrame, uri =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                pageReady = false;
                webView?.CoreWebView2?.Navigate(uri.AbsoluteUri);
            }, BeforeWebImagesReload);
            webView.Source = webImagesBar.PageUri;
        }

        // ---------- Loading ----------

        private void Load()
        {
            if (!pageReady || closed) return;
            if (merge != null) package.RunReported("show the merge conflicts", LoadMergeAsync);
            else package.RunReported("compare the files", LoadCompareAsync);
        }

        // A new folder for each load: the page may still be reading the last one's files.
        private string NextTempFolder()
        {
            string folder = Path.Combine(tempFolder, (++loads).ToString());
            Directory.CreateDirectory(folder);
            return folder;
        }

        private async Task LoadCompareAsync()
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            string folder = NextTempFolder();
            int load = loads;
            CompareSide[] sides = await loadSides(folder);
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (closed || load != loads) return;
            Post(WithLook(new JObject
            {
                ["type"] = "diff",
                ["before"] = SideMessage(sides[0]),
                ["after"] = SideMessage(sides[1]),
                ["rendered"] = ContentsService.Instance?.CompareRendered ?? false,
            }));
        }

        private JObject SideMessage(CompareSide side) => new JObject
        {
            ["label"] = side.Label,
            ["fileName"] = side.FileName,
            ["url"] = side.Path != null ? bridge.ServeFile(side.Path) : null,
            ["missingMessage"] = side.Missing,
        };

        private async Task LoadMergeAsync()
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!File.Exists(merge.FilePath)) throw new FileNotFoundException(merge.FilePath + " isn't there any more.");
            string folder = NextTempFolder();
            int load = loads;
            WatchFile();
            knownWriteTime = File.GetLastWriteTimeUtc(merge.FilePath);

            HashSet<int> stages = await merge.GetStagesAsync();
            foreach (int stage in stages) await merge.SaveStageAsync(stage, Path.Combine(folder, stage + ".mdz"));
            (string ours, string theirs) = await merge.GetBranchNamesAsync();

            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (closed || load != loads) return;
            string Serve(int stage) => stages.Contains(stage) ? bridge.ServeFile(Path.Combine(folder, stage + ".mdz")) : null;
            saveFailed = false;
            Post(new JObject { ["type"] = "notice" });
            bridge.PostWithScratchHandle(JsonConvert.SerializeObject(WithLook(new JObject
            {
                ["type"] = "merge",
                ["fileName"] = Path.GetFileName(merge.FilePath),
                ["url"] = bridge.ServeFile(merge.FilePath),
                ["versions"] = stages.Count == 0 ? null : new JObject { ["base"] = Serve(GitFile.Base), ["ours"] = Serve(GitFile.Ours), ["theirs"] = Serve(GitFile.Theirs) },
                ["oursLabel"] = ours,
                ["theirsLabel"] = theirs,
                ["keepMode"] = keepMode,
            })));
        }

        // ---------- Messages ----------

        private void Post(JObject message)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!closed) webView?.CoreWebView2?.PostWebMessageAsJson(JsonConvert.SerializeObject(message));
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            JObject message;
            try { message = JObject.Parse(e.WebMessageAsJson); }
            catch (JsonException) { return; }
            if (closed) return;

            switch ((string)message["type"])
            {
                case "ready":
                    pageReady = true;
                    Load();
                    break;
                case "refresh":
                    Load();
                    break;
                case "loaded":
                    if (merge != null && (int?)message["conflicts"] == 0) package.RunReported("check the merge", OfferWholeFileAsync);
                    break;
                case "rendered":
                    if (ContentsService.Instance != null) ContentsService.Instance.CompareRendered = (bool?)message["rendered"] ?? false;
                    break;
                case "busy":
                    busy = (bool?)message["busy"] ?? false;
                    if (!busy && closeWhenSaved) Later("close the tab", CloseTab);
                    break;
                case "written":
                    string failure = Save();
                    // Always answer: the page holds its next write until then.
                    Post(new JObject { ["type"] = "saved" });
                    if (failure != null) Later("save the merge", () => Show(failure, OLEMSGICON.OLEMSGICON_WARNING));
                    break;
                case "complete":
                    int remaining = (int?)message["remaining"] ?? 0;
                    RunMergeStep("complete the merge", () => CompleteAsync(remaining));
                    break;
                case "action":
                    string action = (string)message["id"];
                    RunMergeStep("resolve the conflict", () => ActionAsync(action));
                    break;
                case "blockedImages":
                    webImagesBar?.OnBlocked((int?)message["count"] ?? 0);
                    break;
                case "error":
                    // The text of the page's own report. A tab kept open by unsaved typing can be closed again.
                    closeWhenSaved = false;
                    string error = (string)message["message"] ?? "Unknown error";
                    Later("show the error", () => Show(error, OLEMSGICON.OLEMSGICON_WARNING));
                    break;
            }
        }

        // Message boxes and closing wait until WebView2's event is over: it mustn't be re-entered or disposed inside one.
        private void Later(string what, Action action) => package.RunReported(what, async () =>
        {
            await Task.Yield();
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!closed) action();
        });

        // ---------- Saving the merge ----------

        // Copies what the page wrote over the file. Returns what to say if that fails.
        private string Save()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (merge == null || bridge == null) return null;
            string path = merge.FilePath;
            try
            {
                bridge.MarkWritten();
                // Empty after a reload that overtook this write: there's nothing to save.
                if (!bridge.HasEdits) return null;
                bridge.SaveTo(path);
                saveFailed = false;
                knownWriteTime = File.GetLastWriteTimeUtc(path);
                return null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                saveFailed = true;
                return "Couldn't save " + path + ": " + ex.Message + "\n\nYour choices are still in the tab, but not in the file. The next change tries again.";
            }
        }

        // ---------- Merge steps ----------

        // One at a time: Git runs in the background while the page stays live.
        private void RunMergeStep(string what, Func<Task> step)
        {
            if (working || merge == null) return;
            working = true;
            package.RunReported(what, async () =>
            {
                try
                {
                    await Task.Yield();
                    await step();
                }
                finally { working = false; }
            });
        }

        private async Task CompleteAsync(int remaining)
        {
            string name = Path.GetFileName(merge.FilePath);
            HashSet<int> stages = await merge.GetStagesAsync();
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (closed) return;
            if (saveFailed)
            {
                Show("The last change isn't saved in " + name + " yet, so the merge wasn't completed. Make a change to try saving again.", OLEMSGICON.OLEMSGICON_WARNING);
                return;
            }
            if (stages.Count == 0)
            {
                Show(name + " is already marked as resolved.", OLEMSGICON.OLEMSGICON_INFO);
                CloseTab();
                return;
            }
            if (remaining > 0 && VsShellUtilities.ShowMessageBox(package,
                    remaining + (remaining == 1 ? " conflict remains in " : " conflicts remain in ") + name + ". Complete the merge anyway?\n\nConflict markers that are left stay in the file and would be committed.",
                    "MDZip", OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OKCANCEL, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_SECOND) != (int)VSConstants.MessageBoxResult.IDOK)
                return;
            await merge.MarkResolvedAsync();
            await FinishAsync(name + " is marked as resolved. Commit to finish the merge.");
        }

        private async Task FinishAsync(string text)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            ContentsService.Instance?.FindPane(merge.FilePath)?.CheckConflicts();
            CloseTab();
            Show(text, OLEMSGICON.OLEMSGICON_INFO);
        }

        /// <summary>No conflicts inside the file: say so, or offer the choices when Git couldn't merge it at all.</summary>
        private async Task OfferWholeFileAsync()
        {
            string name = Path.GetFileName(merge.FilePath);
            HashSet<int> stages = await merge.GetStagesAsync();
            bool bothHaveIt = stages.Contains(GitFile.Ours) && stages.Contains(GitFile.Theirs);
            bool untouched = bothHaveIt && await merge.IsUntouchedAsync();
            bool driver = await merge.IsDriverSetUpAsync();
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (closed) return;
            if (stages.Count == 0)
            {
                Notice(name + " has no merge conflicts.");
            }
            else if (!bothHaveIt)
            {
                bool oursHasIt = stages.Contains(GitFile.Ours);
                Notice(oursHasIt ? "Your branch changed " + name + " and the incoming branch deleted it." : "The incoming branch changed " + name + " and your branch deleted it.",
                    ("ours", oursHasIt ? "Keep the File" : "Delete the File"), ("theirs", oursHasIt ? "Delete the File" : "Keep the File"));
            }
            else if (untouched)
            {
                Notice(driver
                        ? "Both branches changed " + name + ". Git couldn't merge it and left the current version in place."
                        : "Both branches changed " + name + ". Git can't merge an archive on its own, so it left the current version in place. With the MDZip merge driver it merges the documents inside.",
                    ("compare", "Compare Current and Incoming"), ("ours", "Keep Current"), ("theirs", "Take Incoming"),
                    driver ? ("again", "Merge Again") : ("driver", "Set Up Merge Driver..."));
            }
            // Otherwise it's resolved already, and Complete Merge is next.
        }

        private void Notice(string text, params (string Id, string Label)[] actions)
        {
            var list = new JArray();
            foreach ((string id, string label) in actions) list.Add(new JObject { ["id"] = id, ["label"] = label });
            Post(new JObject { ["type"] = "notice", ["text"] = text, ["actions"] = list });
        }

        private async Task ActionAsync(string action)
        {
            GitFile file = merge;
            string name = Path.GetFileName(file.FilePath);
            switch (action)
            {
                case "compare":
                    await ShowCompareAsync(package, "sides|" + file.FilePath, name + " (Current ↔ Incoming)", async folder =>
                    {
                        string ours = Path.Combine(folder, "ours.mdz"), theirs = Path.Combine(folder, "theirs.mdz");
                        if (!(await file.GetStagesAsync()).IsSupersetOf(new[] { GitFile.Ours, GitFile.Theirs })) throw new GitException(name + " isn't in conflict any more.");
                        await file.SaveStageAsync(GitFile.Ours, ours);
                        await file.SaveStageAsync(GitFile.Theirs, theirs);
                        return new[]
                        {
                            new CompareSide { Label = "Current", FileName = name, Path = ours },
                            new CompareSide { Label = "Incoming", FileName = name, Path = theirs },
                        };
                    });
                    break;
                case "ours":
                case "theirs":
                    bool takeOurs = action == "ours";
                    await file.KeepSideAsync(takeOurs ? GitFile.Ours : GitFile.Theirs, await file.GetStagesAsync());
                    await FinishAsync((File.Exists(file.FilePath) ? "Kept the " + (takeOurs ? "current" : "incoming") + " version of " : "Deleted ") + name + " and marked it as resolved. Commit to finish the merge.");
                    break;
                case "driver":
                    if (await CompareCommands.SetUpDriverAsync(file)) await StartOverAsync();
                    break;
                case "again":
                    await StartOverAsync();
                    break;
            }
        }

        private async Task StartOverAsync()
        {
            await merge.MergeAgainAsync();
            await ShowMergeAsync(package, merge.FilePath, true);
        }

        // ---------- Changes on disk ----------

        private void WatchFile()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (fileChangeCookie == 0 && GetService(typeof(SVsFileChangeEx)) is IVsFileChangeEx fileChange)
                fileChange.AdviseFileChange(merge.FilePath, (uint)(_VSFILECHANGEFLAGS.VSFILECHG_Time | _VSFILECHANGEFLAGS.VSFILECHG_Size), this, out fileChangeCookie);
        }

        int IVsFileChangeEvents.FilesChanged(uint cChanges, string[] rgpszFile, uint[] rggrfChange)
        {
            // Writers often touch a file more than once: wait for quiet.
            _ = package.JoinableTaskFactory.RunAsync(async () =>
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (closed) return;
                if (reloadTimer == null)
                {
                    reloadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                    reloadTimer.Tick += (s, e) => ReloadIfChanged();
                }
                reloadTimer.Stop();
                reloadTimer.Start();
            });
            return VSConstants.S_OK;
        }

        private void ReloadIfChanged()
        {
            reloadTimer.Stop();
            if (closed || !File.Exists(merge.FilePath) || File.GetLastWriteTimeUtc(merge.FilePath) == knownWriteTime) return;
            if (working)
            {
                // A step of ours may be the one changing it: look again when it's done.
                reloadTimer.Start();
                return;
            }
            keepMode = true;
            Load();
        }

        int IVsFileChangeEvents.DirectoryChanged(string pszDirectory) => VSConstants.S_OK;

        // ---------- Looks ----------

        private void OnThemeChanged(ThemeChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Post(WithLook(new JObject { ["type"] = "theme" }));
        }

        // Visual Studio's colors under the names @mdzip/editor's views use.
        private static JObject WithLook(JObject message)
        {
            System.Drawing.Color background = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowBackgroundColorKey);
            System.Drawing.Color text = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowTextColorKey);
            System.Drawing.Color link = VSColorTheme.GetThemedColor(EnvironmentColors.ControlLinkTextColorKey);
            string Css(System.Drawing.Color c) => "rgb(" + c.R + "," + c.G + "," + c.B + ")";
            int Part(int a, int b, double share) => (int)Math.Round(a * share + b * (1 - share));
            string Mix(double share) => "rgb(" + Part(text.R, background.R, share) + "," + Part(text.G, background.G, share) + "," + Part(text.B, background.B, share) + ")";
            message["colorScheme"] = MdzEditorPane.CurrentColorScheme();
            message["colors"] = new JObject
            {
                ["background-color"] = Css(background),
                ["foreground-color"] = Css(text),
                ["muted-foreground-color"] = Mix(0.7),
                ["border-color"] = Mix(0.2),
                ["hover-background-color"] = Mix(0.1),
                ["accent-color"] = Css(link),
                ["link-color"] = Css(link),
            };
            return message;
        }

        private void Show(string text, OLEMSGICON icon) =>
            VsShellUtilities.ShowMessageBox(package, text, "MDZip", icon, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);

        // Show Images reloads the page, which shows the comparison or merge
        // again from the files. A merge keeps each choice in the file as it's
        // made, so only typing not handed over yet, or a step still running, would be lost.
        private void BeforeWebImagesReload(Action reload)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (busy || working)
            {
                Show("Wait a moment for your last change to the merge to be saved, then try again.", OLEMSGICON.OLEMSGICON_INFO);
                return;
            }
            reload();
        }

        // ---------- Closing ----------

        private void CloseTab()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            busy = false;
            if (!closed) (Frame as IVsWindowFrame)?.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_NoSave);
        }

        int IVsWindowFrameNotify3.OnClose(ref uint pgrfSaveOptions)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (busy && !closeWhenSaved)
            {
                // The last typing reaches the file within a second or so; closing again doesn't wait.
                closeWhenSaved = true;
                return VSConstants.E_ABORT;
            }
            TearDown();
            return VSConstants.S_OK;
        }

        int IVsWindowFrameNotify3.OnShow(int fShow) => VSConstants.S_OK;
        int IVsWindowFrameNotify3.OnMove(int x, int y, int w, int h) => VSConstants.S_OK;
        int IVsWindowFrameNotify3.OnSize(int x, int y, int w, int h) => VSConstants.S_OK;
        int IVsWindowFrameNotify3.OnDockableChange(int fDockable, int x, int y, int w, int h) => VSConstants.S_OK;

        private void TearDown()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (closed) return;
            closed = true;
            if (key != null && Open.TryGetValue(key, out ComparePane open) && open == this) Open.Remove(key);
            VSColorTheme.ThemeChanged -= OnThemeChanged;
            reloadTimer?.Stop();
            if (fileChangeCookie != 0 && GetService(typeof(SVsFileChangeEx)) is IVsFileChangeEx fileChange)
                fileChange.UnadviseFileChange(fileChangeCookie);
            fileChangeCookie = 0;
            root.Children.Clear();
            webView?.Dispose();
            webView = null;
            bridge?.Dispose();
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        protected override void Dispose(bool disposing)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (disposing) TearDown();
            base.Dispose(disposing);
        }
    }
}
