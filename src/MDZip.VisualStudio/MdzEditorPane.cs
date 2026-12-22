using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// One open .mdz file: Visual Studio's document data and its view. The view
    /// is a WebView2 running @mdzip/editor (WebView/index.html), which does all
    /// the archive work; this class reads and writes the file's bytes and keeps
    /// Visual Studio's dirty state and Save commands in step with the editor.
    /// See webview/src/main.ts for the messages both sides send.
    /// </summary>
    public sealed class MdzEditorPane : WindowPane, IVsPersistDocData, IPersistFileFormat, IVsWindowFrameNotify3, IVsFileChangeEvents
    {
        // How long a save waits for the editor to write its last edits.
        private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(15);

        private const string HostName = FileBridge.PageHost;
        private const string FormatList = "MDZip file (*.mdz)\n*.mdz\n";

        private readonly MdzipPackage package;
        private readonly Grid root = new Grid();
        private WebView2 webView;
        private string fileName;
        // Moves the file's bytes between the page and disk (never through this process).
        private FileBridge bridge;
        private bool dirty;
        private bool pageReady;
        private uint docCookie;

        // The scratch file holds every edit (the page says 'stale' and 'written').
        // A save from Visual Studio while it doesn't is held back: the page is
        // asked to write ('flush'), then the save (or the close) runs again.
        private bool scratchCurrent = true;
        private VSSAVEFLAGS? saveAfterFlush;
        private bool closeAfterFlush;
        private DispatcherTimer flushTimer;
        private bool frameHooked;

        // Watching the file for changes made outside the editor (Copilot through
        // the MDZip MCP server, git, another program).
        private uint fileChangeCookie;
        private DispatcherTimer reloadTimer;
        // The file's time when the editor last loaded or saved it: a change
        // event that leaves it there is our own write, not someone else's.
        private DateTime knownWriteTime;

        // The Contents and Search tool windows (ContentsService.cs): the page's
        // latest file list, and actions waiting for the file to finish opening.
        private bool pageOpened;
        private int nextActId;
        private readonly System.Collections.Generic.List<Action> afterOpen = new System.Collections.Generic.List<Action>();

        // Download Web Images: the page asks for each image ('fetchImage'), and
        // this downloads it (WebImageFetch.cs). Canceling stops them all.
        private readonly WebImageFetch webImages = new WebImageFetch { UserAgent = "MDZip-VisualStudio/" + typeof(MdzEditorPane).Assembly.GetName().Version.ToString(3) };
        private System.Threading.CancellationTokenSource webImagesCanceled = new System.Threading.CancellationTokenSource();

        // Images from the web: the page's Content-Security-Policy blocks them
        // unless Tools > Options > MDZip says to show them, or this tab's bar
        // was told to (Show Images). The page reports how many it blocked.
        private bool webImagesHere;
        private WebImagesNotice webImagesNotice;
        private WebImagesNotice alwaysShowNotice;
        private int blockedImages;

        /// <summary>The page's latest 'contents' message (the archive's file list), or null before the first.</summary>
        public JObject Contents { get; private set; }

        /// <summary>Unsaved changes.</summary>
        public bool IsDirty => dirty;

        /// <summary>The file this editor has open.</summary>
        public string FilePath => fileName;

        public MdzEditorPane(MdzipPackage package) : base(package)
        {
            this.package = package;
            Content = root;
        }

        protected override void Initialize()
        {
            base.Initialize();
            VSColorTheme.ThemeChanged += OnThemeChanged;
            ContentsService.Instance?.Register(this);
            _ = package.JoinableTaskFactory.RunAsync(InitWebViewAsync);
        }

        private bool disposed;

        private async System.Threading.Tasks.Task InitWebViewAsync()
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            try
            {
                if (!await WebViewStarter.StartAsync(root, view => webView = view, () => disposed)) return;

                CoreWebView2 core = webView.CoreWebView2;
                string webDir = Path.Combine(Path.GetDirectoryName(typeof(MdzEditorPane).Assembly.Location), "WebView");
                core.SetVirtualHostNameToFolderMapping(HostName, webDir, CoreWebView2HostResourceAccessKind.Allow);
                core.Settings.IsStatusBarEnabled = false;
                core.WebMessageReceived += OnWebMessageReceived;
                bridge = new FileBridge(core, () => fileName);
                // Links out of the document open in the default browser, never in the editor.
                core.NewWindowRequested += (s, e) => { e.Handled = true; OpenExternal(e.Uri); };
                core.NavigationStarting += (s, e) =>
                {
                    if (!e.Uri.StartsWith("https://" + HostName + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        e.Cancel = true;
                        OpenExternal(e.Uri);
                    }
                };
                webView.Source = PageUri();
            }
            catch (Exception ex)
            {
                ShowError("The MDZip editor couldn't start (WebView2): " + ex.Message);
            }
        }

        // ---------- Messages from the editor ----------

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            JObject message;
            try { message = JObject.Parse(e.WebMessageAsJson); }
            catch (JsonException) { return; }

            switch ((string)message["type"])
            {
                case "opened":
                    pageOpened = true;
                    RunAfterOpen();
                    CheckConflicts();
                    break;
                case "contents":
                    Contents = message;
                    ContentsService.Instance?.OnPaneContents(this);
                    break;
                case "acted":
                    string note = (string)message["message"];
                    int acted = (int?)message["id"] ?? 0;
                    bool handled = whenActed.TryGetValue(acted, out Action<string> done);
                    whenActed.Remove(acted);
                    // No note means it failed (an 'error' says why) or there's nothing to say.
                    if (string.IsNullOrEmpty(note)) break;
                    if (handled) done(note);
                    else VsShellUtilities.ShowMessageBox(package, note, "MDZip", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
                    break;
                case "ready":
                    pageReady = true;
                    HookFrame();
                    SendOpen();
                    break;
                case "stale":
                    scratchCurrent = false;
                    break;
                case "dirty":
                    SetDirty((bool?)message["dirty"] ?? false);
                    break;
                case "written":
                    bridge?.MarkWritten();
                    scratchCurrent = (bool?)message["current"] ?? false;
                    if (scratchCurrent || ((bool?)message["failed"] ?? false)) FinishFlush(scratchCurrent);
                    break;
                case "save":
                    // Ctrl+S inside the editor: it flushed and posted the bytes first.
                    SaveThroughShell(VSSAVEFLAGS.VSSAVE_Save);
                    break;
                case "error":
                    ShowError((string)message["message"] ?? "Unknown error");
                    break;
                case "notice":
                    VsShellUtilities.ShowMessageBox(package, (string)message["message"] ?? "", "MDZip", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
                    break;
                case "blockedImages":
                    OnBlockedImages((int?)message["count"] ?? 0);
                    break;
                case "fetchImage":
                    FetchImage((int?)message["id"] ?? 0, (string)message["url"]);
                    break;
                case "cancelImages":
                    webImagesCanceled.Cancel();
                    webImagesCanceled = new System.Threading.CancellationTokenSource();
                    bridge?.ForgetDownloads();
                    break;
            }
        }

        // Downloads one image the page asked for (only after the user said yes
        // in its dialog), and answers with a URL to read it from, or why not.
        private void FetchImage(int id, string url)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            System.Threading.CancellationToken token = webImagesCanceled.Token;
            _ = package.JoinableTaskFactory.RunAsync(async () =>
            {
                WebImageFetchResult result = await System.Threading.Tasks.Task.Run(() => webImages.FetchAsync(url ?? "", token));
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (bridge == null) return;
                var answer = new JObject { ["type"] = "fetchedImage", ["id"] = id, ["ok"] = result.Ok };
                if (result.Ok) answer["url"] = bridge.ServeBytes(result.Bytes);
                else
                {
                    answer["reason"] = result.Reason;
                    if (result.Status.HasValue) answer["status"] = result.Status.Value;
                }
                Post(answer);
            });
        }

        // The page blocks images from the web; index-web-images.html is the same page with them allowed.
        private Uri PageUri() => new Uri("https://" + HostName + "/" + (webImagesHere || Options?.ShowWebImages == true ? "index-web-images.html" : "index.html"));

        private MdzipOptions Options => package.GetDialogPage(typeof(MdzipOptions)) as MdzipOptions;

        // The page blocked this many images from the web (0: none, or the editor reopened).
        private void OnBlockedImages(int count)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (count == blockedImages) return;
            blockedImages = count;
            // Closed with its ✕: stays closed until the page reloads.
            if (webImagesNotice != null && !webImagesNotice.IsOpen) return;
            webImagesNotice?.Close();
            webImagesNotice = null;
            if (count > 0) webImagesNotice = WebImagesNotice.ShowBlocked(GetService(typeof(SVsWindowFrame)) as IVsWindowFrame, count, OnWebImagesAction);
        }

        private void OnWebImagesAction(string action)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            switch (action)
            {
                case WebImagesNotice.ShowImages:
                    ShowWebImagesHere();
                    break;
                case WebImagesNotice.AlwaysShow:
                    if (Options is MdzipOptions options)
                    {
                        options.ShowWebImages = true;
                        options.SaveSettingsToStorage();
                    }
                    // The setting is on even if saving first is cancelled; then this tab shows them when reopened.
                    ShowWebImagesHere();
                    webImagesNotice?.Close();
                    webImagesNotice = null;
                    // Say where the choice is kept, so it can be undone.
                    if (alwaysShowNotice?.IsOpen != true)
                        alwaysShowNotice = WebImagesNotice.ShowAlwaysOn(GetService(typeof(SVsWindowFrame)) as IVsWindowFrame, OnWebImagesAction);
                    break;
                case WebImagesNotice.Settings:
                    package.ShowOptionPage(typeof(MdzipOptions));
                    break;
            }
        }

        // Reloads the page with images from the web allowed in this tab. The
        // page reopens the file from disk, so unsaved changes are saved first.
        // False if that was cancelled.
        private bool ShowWebImagesHere()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            void reload()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                webImagesHere = true;
                webImagesNotice?.Close();
                webImagesNotice = null;
                blockedImages = 0;
                pageReady = false;
                pageOpened = false;
                webView?.CoreWebView2?.Navigate(PageUri().AbsoluteUri);
            }
            if (!dirty)
            {
                reload();
                return true;
            }
            int answer = VsShellUtilities.ShowMessageBox(package,
                "Showing the images reloads " + Path.GetFileName(fileName) + ". Save your changes first?",
                "MDZip", OLEMSGICON.OLEMSGICON_QUERY, OLEMSGBUTTON.OLEMSGBUTTON_OKCANCEL, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            if (answer != (int)VSConstants.MessageBoxResult.IDOK) return false;
            SaveThen(reload);
            return true;
        }

        /// <summary>
        /// Download Web Images: the page offers to copy the document's web
        /// images into the file, and says why any it couldn't get failed.
        /// </summary>
        public void DownloadWebImages()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Activate();
            void send() { ThreadHelper.ThrowIfNotOnUIThread(); Post(new JObject { ["type"] = "webImages" }); }
            if (pageOpened) send();
            else afterOpen.Add(send);
        }

        // ---------- Messages to the editor ----------

        private void Post(JObject message)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            webView?.CoreWebView2?.PostWebMessageAsJson(JsonConvert.SerializeObject(message));
        }

        private void SendOpen()
        {
            if (!pageReady || fileName == null) return;
            // The page then fetches the bytes from https://mdzip-file.vs/file,
            // and writes its edits to the scratch file whose handle goes with this.
            var message = new JObject
            {
                ["type"] = "open",
                ["fileName"] = Path.GetFileName(fileName),
                ["colorScheme"] = CurrentColorScheme(),
                ["navigation"] = ContentsService.Instance?.NavigationInEditor ?? true,
            };
            pageOpened = false;
            scratchCurrent = true;
            CancelFlush();
            try { bridge?.PostWithScratchHandle(JsonConvert.SerializeObject(message)); }
            catch (Exception ex) { ShowError("The MDZip editor couldn't open " + fileName + ": " + ex.Message); }
        }

        /// <summary>
        /// Asks the page to carry out a Contents or Search action (see
        /// webview/src/contents.ts): files to add go as URLs it reads them
        /// from, and a folder to extract into as a writable handle. Waits for
        /// the file to finish opening. <paramref name="done"/> gets the page's
        /// note when it worked, instead of a message box.
        /// </summary>
        public void Act(JObject action, System.Collections.Generic.IEnumerable<string> addFiles = null, string extractFolder = null, Action<string> done = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            action["type"] = "act";
            action["id"] = ++nextActId;
            if (done != null) whenActed[nextActId] = done;
            void send()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                try
                {
                    if (bridge == null) return;
                    if (addFiles != null)
                        action["files"] = new JArray(System.Linq.Enumerable.Select(addFiles, f => new JObject { ["name"] = Path.GetFileName(f), ["url"] = bridge.ServeFile(f) }));
                    bridge.PostWithHandles(JsonConvert.SerializeObject(action), extractFolder);
                }
                catch (Exception ex) { ShowError("The MDZip editor couldn't do that: " + ex.Message); }
            }
            if (pageOpened) send();
            else afterOpen.Add(send);
        }

        private readonly System.Collections.Generic.Dictionary<int, Action<string>> whenActed = new System.Collections.Generic.Dictionary<int, Action<string>>();

        private void RunAfterOpen()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var waiting = afterOpen.ToArray();
            afterOpen.Clear();
            foreach (Action action in waiting) action();
        }

        /// <summary>Brings this editor's tab to the front.</summary>
        public void Activate()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (GetService(typeof(SVsWindowFrame)) is IVsWindowFrame frame) frame.Show();
        }

        /// <summary>Shows or hides the editor's own contents pane.</summary>
        public void SetNavigationVisible(bool visible)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Post(new JObject { ["type"] = "navigation", ["visible"] = visible });
        }

        private void OnThemeChanged(ThemeChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Post(new JObject { ["type"] = "colorScheme", ["colorScheme"] = CurrentColorScheme() });
        }

        internal static string CurrentColorScheme()
        {
            System.Drawing.Color c = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowBackgroundColorKey);
            return (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) < 128 ? "dark" : "light";
        }

        // ---------- Dirty state and saving ----------

        private void SetDirty(bool value)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            dirty = value;
            if (docCookie != 0 && GetService(typeof(SVsUIShell)) is IVsUIShell shell)
                shell.UpdateDocDataIsDirtyFeedback(docCookie, dirty ? 1 : 0);
        }

        // Run by the save SaveThen asked for.
        private Action afterSave;

        /// <summary>Saves the file, then runs <paramref name="action"/>; not if the save fails or is cancelled.</summary>
        public void SaveThen(Action action)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            afterSave = action;
            SaveThroughShell(VSSAVEFLAGS.VSSAVE_Save);
            // Still to come only if the page is being asked for its last edits first.
            if (flushTimer == null || !flushTimer.IsEnabled) afterSave = null;
        }

        private ConflictNotice conflictNotice;

        /// <summary>Shows "has merge conflicts" across the top while Git lists the file as unmerged.</summary>
        public void CheckConflicts()
        {
            string path = fileName;
            if (path == null || !GitFile.MayBeInRepository(path)) return;
            _ = package.JoinableTaskFactory.RunAsync(async () =>
            {
                bool conflicted;
                try { conflicted = (await new GitFile(path).GetStagesAsync()).Count > 0; }
                catch (Exception ex) when (ex is GitException || ex is System.ComponentModel.Win32Exception || ex is IOException) { return; }
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (webView == null || path != fileName) return;
                if (!conflicted)
                {
                    conflictNotice?.Close();
                    conflictNotice = null;
                }
                else if (conflictNotice?.IsOpen != true && GetService(typeof(SVsWindowFrame)) is IVsWindowFrame frame)
                {
                    conflictNotice = ConflictNotice.Show(frame, path);
                }
            });
        }

        private int SaveThroughShell(VSSAVEFLAGS flags)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(GetService(typeof(SVsUIShell)) is IVsUIShell shell)) return VSConstants.E_FAIL;
            return shell.SaveDocDataToFile(flags, this, fileName, out _, out _);
        }

        // Asks the page to write its edits; the held-back save or close runs in FinishFlush.
        private void RequestFlush()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (flushTimer == null)
            {
                flushTimer = new DispatcherTimer { Interval = FlushTimeout };
                flushTimer.Tick += (s, e) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    flushTimer.Stop();
                    ShowError("The MDZip editor didn't hand over its last changes in time, so nothing was saved. Try saving again.");
                    CancelFlush();
                };
            }
            flushTimer.Stop();
            flushTimer.Start();
            Post(new JObject { ["type"] = "flush" });
        }

        private void CancelFlush()
        {
            flushTimer?.Stop();
            saveAfterFlush = null;
            closeAfterFlush = false;
            afterSave = null;
        }

        private void FinishFlush(bool current)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (flushTimer == null || !flushTimer.IsEnabled) return;
            VSSAVEFLAGS? save = saveAfterFlush;
            bool close = closeAfterFlush;
            Action next = afterSave;
            CancelFlush();
            if (!current) return; // The page reported why.
            afterSave = next;
            if (save.HasValue) SaveThroughShell(save.Value);
            afterSave = null;
            if (close && GetService(typeof(SVsWindowFrame)) is IVsWindowFrame frame)
                frame.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_PromptSave);
        }

        // Lets OnClose hold back closing until the scratch file is current.
        private void HookFrame()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (frameHooked || !(GetService(typeof(SVsWindowFrame)) is IVsWindowFrame frame)) return;
            frame.GetProperty((int)__VSFPROPID.VSFPROPID_ViewHelper, out object existing);
            if (existing == null)
                frameHooked = ErrorHandler.Succeeded(frame.SetProperty((int)__VSFPROPID.VSFPROPID_ViewHelper, this));
        }

        private void ShowError(string text)
        {
            VsShellUtilities.ShowMessageBox(package, text, "MDZip", OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
        }

        internal static void OpenExternal(string uri)
        {
            if (Uri.TryCreate(uri, UriKind.Absolute, out Uri parsed) && (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp))
                Process.Start(new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true });
        }

        // ---------- IPersistFileFormat ----------

        int IPersistFileFormat.GetClassID(out Guid pClassID)
        {
            pClassID = typeof(MdzEditorFactory).GUID;
            return VSConstants.S_OK;
        }

        int Microsoft.VisualStudio.OLE.Interop.IPersist.GetClassID(out Guid pClassID) => ((IPersistFileFormat)this).GetClassID(out pClassID); // Only fills in a GUID: safe on any thread.

        int IPersistFileFormat.IsDirty(out int pfIsDirty)
        {
            pfIsDirty = dirty ? 1 : 0;
            return VSConstants.S_OK;
        }

        int IPersistFileFormat.InitNew(uint nFormatIndex) => VSConstants.S_OK;

        int IPersistFileFormat.Load(string pszFilename, uint grfMode, int fReadOnly)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (string.IsNullOrEmpty(pszFilename)) return VSConstants.E_INVALIDARG;
            if (!File.Exists(pszFilename))
            {
                ShowError("Couldn't find " + pszFilename);
                return VSConstants.E_FAIL;
            }
            fileName = pszFilename;
            dirty = false;
            knownWriteTime = File.GetLastWriteTimeUtc(pszFilename);
            WatchFile();
            SendOpen();
            return VSConstants.S_OK;
        }

        int IPersistFileFormat.Save(string pszFilename, int fRemember, uint nFormatIndex)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string target = string.IsNullOrEmpty(pszFilename) ? fileName : pszFilename;
            try
            {
                if (bridge == null) throw new InvalidOperationException("the editor isn't running");
                bool same = string.Equals(target, fileName, StringComparison.OrdinalIgnoreCase);
                IVsFileChangeEx fileChange = same ? GetService(typeof(SVsFileChangeEx)) as IVsFileChangeEx : null;
                fileChange?.IgnoreFile(0, target, 1);
                try { bridge.SaveTo(target); }
                finally
                {
                    if (fileChange != null)
                    {
                        fileChange.SyncFile(target);
                        fileChange.IgnoreFile(0, target, 0);
                    }
                    if (same) knownWriteTime = File.GetLastWriteTimeUtc(target);
                }
            }
            catch (Exception ex)
            {
                ShowError("Couldn't save " + target + ": " + ex.Message);
                return VSConstants.E_FAIL;
            }
            // Save Copy As writes the bytes elsewhere without changing this document.
            if (fRemember != 0 || string.IsNullOrEmpty(pszFilename) || string.Equals(target, fileName, StringComparison.OrdinalIgnoreCase))
            {
                fileName = target;
                dirty = false;
                ContentsService.Instance?.OnPaneContents(this);
                Post(new JObject { ["type"] = "persisted" });
                Action next = afterSave;
                afterSave = null;
                next?.Invoke();
            }
            return VSConstants.S_OK;
        }

        int IPersistFileFormat.SaveCompleted(string pszFilename) => VSConstants.S_OK;

        int IPersistFileFormat.GetCurFile(out string ppszFilename, out uint pnFormatIndex)
        {
            ppszFilename = fileName;
            pnFormatIndex = 0;
            return VSConstants.S_OK;
        }

        int IPersistFileFormat.GetFormatList(out string ppszFormatList)
        {
            ppszFormatList = FormatList;
            return VSConstants.S_OK;
        }

        // ---------- IVsPersistDocData ----------

        int IVsPersistDocData.GetGuidEditorType(out Guid pClassID)
        {
            pClassID = typeof(MdzEditorFactory).GUID;
            return VSConstants.S_OK;
        }

        int IVsPersistDocData.IsDocDataDirty(out int pfDirty)
        {
            pfDirty = dirty ? 1 : 0;
            return VSConstants.S_OK;
        }

        int IVsPersistDocData.SetUntitledDocPath(string pszDocDataPath) => VSConstants.S_OK;

        int IVsPersistDocData.LoadDocData(string pszMkDocument)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return ((IPersistFileFormat)this).Load(pszMkDocument, 0, 0);
        }

        int IVsPersistDocData.SaveDocData(VSSAVEFLAGS dwSave, out string pbstrMkDocumentNew, out int pfSaveCanceled)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            pbstrMkDocumentNew = null;
            pfSaveCanceled = 0;
            if (!(GetService(typeof(SVsUIShell)) is IVsUIShell shell)) return VSConstants.E_FAIL;
            if (dirty && !scratchCurrent && pageReady)
            {
                // The editor has edits it hasn't written yet: get them, then save.
                // (Save All or closing Visual Studio stop here; they work when tried again.)
                pfSaveCanceled = 1;
                saveAfterFlush = dwSave;
                RequestFlush();
                return VSConstants.S_OK;
            }
            // Save, Save As and Save Copy As: the shell shows any dialog, then calls IPersistFileFormat.Save.
            return shell.SaveDocDataToFile(dwSave, this, fileName, out pbstrMkDocumentNew, out pfSaveCanceled);
        }

        int IVsPersistDocData.Close() => VSConstants.S_OK;

        int IVsPersistDocData.OnRegisterDocData(uint docCookie, IVsHierarchy pHierNew, uint itemidNew)
        {
            this.docCookie = docCookie;
            return VSConstants.S_OK;
        }

        int IVsPersistDocData.RenameDocData(uint grfAttribs, IVsHierarchy pHierNew, uint itemidNew, string pszMkDocumentNew)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            fileName = pszMkDocumentNew;
            WatchFile();
            ContentsService.Instance?.OnPaneContents(this);
            return VSConstants.S_OK;
        }

        int IVsPersistDocData.IsDocDataReloadable(out int pfReloadable)
        {
            pfReloadable = 1;
            return VSConstants.S_OK;
        }

        int IVsPersistDocData.ReloadDocData(uint grfFlags)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return ((IPersistFileFormat)this).Load(fileName, 0, 0);
        }

        // ---------- IVsWindowFrameNotify3 ----------

        int IVsWindowFrameNotify3.OnClose(ref uint pgrfSaveOptions)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            bool willPrompt = (pgrfSaveOptions & (uint)__FRAMECLOSE.FRAMECLOSE_NoSave) == 0;
            if (dirty && !scratchCurrent && pageReady && willPrompt)
            {
                // Get the editor's last edits before Visual Studio asks to save them.
                closeAfterFlush = true;
                RequestFlush();
                return VSConstants.E_ABORT;
            }
            return VSConstants.S_OK;
        }

        int IVsWindowFrameNotify3.OnShow(int fShow) => VSConstants.S_OK;
        int IVsWindowFrameNotify3.OnMove(int x, int y, int w, int h) => VSConstants.S_OK;
        int IVsWindowFrameNotify3.OnSize(int x, int y, int w, int h) => VSConstants.S_OK;
        int IVsWindowFrameNotify3.OnDockableChange(int fDockable, int x, int y, int w, int h) => VSConstants.S_OK;

        // ---------- Changes on disk ----------

        private void WatchFile()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            UnwatchFile();
            if (fileName != null && GetService(typeof(SVsFileChangeEx)) is IVsFileChangeEx fileChange)
                fileChange.AdviseFileChange(fileName, (uint)(_VSFILECHANGEFLAGS.VSFILECHG_Time | _VSFILECHANGEFLAGS.VSFILECHG_Size), this, out fileChangeCookie);
        }

        private void UnwatchFile()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (fileChangeCookie != 0 && GetService(typeof(SVsFileChangeEx)) is IVsFileChangeEx fileChange)
                fileChange.UnadviseFileChange(fileChangeCookie);
            fileChangeCookie = 0;
        }

        int IVsFileChangeEvents.FilesChanged(uint cChanges, string[] rgpszFile, uint[] rggrfChange)
        {
            // Writers often touch a file more than once (temp file, rename): wait for quiet.
            _ = package.JoinableTaskFactory.RunAsync(async () =>
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (reloadTimer == null)
                {
                    reloadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                    reloadTimer.Tick += (s, e) => { reloadTimer.Stop(); ReloadFromDisk(); };
                }
                reloadTimer.Stop();
                reloadTimer.Start();
            });
            return VSConstants.S_OK;
        }

        int IVsFileChangeEvents.DirectoryChanged(string pszDirectory) => VSConstants.S_OK;

        private void ReloadFromDisk()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (fileName == null || !File.Exists(fileName) || !pageReady) return;
            DateTime writeTime = File.GetLastWriteTimeUtc(fileName);
            if (writeTime == knownWriteTime) return;
            knownWriteTime = writeTime;
            if (dirty)
            {
                int answer = VsShellUtilities.ShowMessageBox(package,
                    Path.GetFileName(fileName) + " was changed outside the editor.\n\nReload it? Your unsaved changes here will be lost. Choose No to keep them; saving will then replace the other changes.",
                    "MDZip", OLEMSGICON.OLEMSGICON_QUERY, OLEMSGBUTTON.OLEMSGBUTTON_YESNO, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_SECOND);
                if (answer != (int)VSConstants.MessageBoxResult.IDYES) return;
            }
            dirty = false;
            SetDirty(false);
            SendOpen();
        }

        protected override void Dispose(bool disposing)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (disposing)
            {
                disposed = true;
                webImagesCanceled.Cancel();
                VSColorTheme.ThemeChanged -= OnThemeChanged;
                ContentsService.Instance?.Unregister(this);
                afterOpen.Clear();
                UnwatchFile();
                flushTimer?.Stop();
                reloadTimer?.Stop();
                webView?.Dispose();
                webView = null;
                bridge?.Dispose();
                bridge = null;
            }
            base.Dispose(disposing);
        }
    }
}
