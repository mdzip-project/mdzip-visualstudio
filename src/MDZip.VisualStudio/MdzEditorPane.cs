using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Controls;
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
    public sealed class MdzEditorPane : WindowPane, IVsPersistDocData, IPersistFileFormat
    {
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

        public MdzEditorPane(MdzipPackage package) : base(package)
        {
            this.package = package;
            Content = root;
        }

        protected override void Initialize()
        {
            base.Initialize();
            VSColorTheme.ThemeChanged += OnThemeChanged;
            _ = package.JoinableTaskFactory.RunAsync(InitWebViewAsync);
        }

        private async System.Threading.Tasks.Task InitWebViewAsync()
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            try
            {
                webView = new WebView2();
                root.Children.Add(webView);
                string userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MDZip.VisualStudio", "WebView2");
                CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, userData);
                await webView.EnsureCoreWebView2Async(environment);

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
                webView.Source = new Uri("https://" + HostName + "/index.html");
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
                case "ready":
                    pageReady = true;
                    SendOpen();
                    break;
                case "dirty":
                    SetDirty((bool?)message["dirty"] ?? false);
                    break;
                case "written":
                    bridge?.MarkWritten();
                    break;
                case "save":
                    // Ctrl+S inside the editor: it flushed and posted the bytes first.
                    SaveThroughShell(VSSAVEFLAGS.VSSAVE_Save);
                    break;
                case "error":
                    ShowError((string)message["message"] ?? "Unknown error");
                    break;
            }
        }

        // ---------- Messages to the editor ----------

        private void Post(JObject message)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            webView?.CoreWebView2?.PostWebMessageAsJson(message.ToString(Formatting.None));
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
            };
            try { bridge?.PostWithScratchHandle(message.ToString(Formatting.None)); }
            catch (Exception ex) { ShowError("The MDZip editor couldn't open " + fileName + ": " + ex.Message); }
        }

        private void OnThemeChanged(ThemeChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Post(new JObject { ["type"] = "colorScheme", ["colorScheme"] = CurrentColorScheme() });
        }

        private static string CurrentColorScheme()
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

        private int SaveThroughShell(VSSAVEFLAGS flags)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(GetService(typeof(SVsUIShell)) is IVsUIShell shell)) return VSConstants.E_FAIL;
            return shell.SaveDocDataToFile(flags, this, fileName, out _, out _);
        }

        private void ShowError(string text)
        {
            VsShellUtilities.ShowMessageBox(package, text, "MDZip", OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
        }

        private static void OpenExternal(string uri)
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

        int Microsoft.VisualStudio.OLE.Interop.IPersist.GetClassID(out Guid pClassID) => ((IPersistFileFormat)this).GetClassID(out pClassID);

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
                bridge.SaveTo(target);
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
                Post(new JObject { ["type"] = "persisted" });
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
            fileName = pszMkDocumentNew;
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

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                VSColorTheme.ThemeChanged -= OnThemeChanged;
                webView?.Dispose();
                webView = null;
                bridge?.Dispose();
                bridge = null;
            }
            base.Dispose(disposing);
        }
    }
}
