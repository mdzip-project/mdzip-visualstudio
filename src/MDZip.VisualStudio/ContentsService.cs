using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Settings;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Shell.Settings;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// Keeps track of the open MDZip editors and which one the MDZip Contents
    /// tool window shows: the .mdz in the active document tab. While some other
    /// document is in front, it keeps showing the last archive, as long as that
    /// archive is still open (as VS Code's MDZip Contents view does).
    /// </summary>
    internal sealed class ContentsService : IVsSelectionEvents, IDisposable
    {
        public static ContentsService Instance { get; private set; }

        private const string SettingsCollection = "MDZip";
        private const string NavigationSetting = "NavigationPaneInEditor";
        private const string CompareRenderedSetting = "CompareRendered";

        private readonly MdzipPackage package;
        private readonly List<MdzEditorPane> panes = new List<MdzEditorPane>();
        private readonly WritableSettingsStore settings;
        private IVsMonitorSelection monitor;
        private uint selectionCookie;
        private bool contentsShownThisSession;

        /// <summary>The editor the Contents tool window shows, or null.</summary>
        public MdzEditorPane Active { get; private set; }

        /// <summary>The active editor changed, or its file list did.</summary>
        public event EventHandler Changed;

        private ContentsService(MdzipPackage package)
        {
            this.package = package;
            try { settings = new ShellSettingsManager(package).GetWritableSettingsStore(SettingsScope.UserSettings); }
            catch (Exception) { settings = null; }
        }

        public static void Initialize(MdzipPackage package)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Instance != null) return;
            Instance = new ContentsService(package);
            if (Package.GetGlobalService(typeof(SVsShellMonitorSelection)) is IVsMonitorSelection monitor)
            {
                Instance.monitor = monitor;
                monitor.AdviseSelectionEvents(Instance, out Instance.selectionCookie);
            }
        }

        /// <summary>
        /// Show the editor's own contents pane too (Tools > MDZip > Show Contents
        /// Pane in the Editor). Off by default: the MDZip Contents tool window
        /// replaces it.
        /// </summary>
        public bool NavigationInEditor
        {
            get => GetSetting(NavigationSetting);
            set
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                SetSetting(NavigationSetting, value);
                foreach (MdzEditorPane pane in panes) pane.SetNavigationVisible(value);
            }
        }

        /// <summary>Comparisons open rendered rather than as source: the last choice made in one.</summary>
        public bool CompareRendered
        {
            get => GetSetting(CompareRenderedSetting);
            set => SetSetting(CompareRenderedSetting, value);
        }

        private bool GetSetting(string name)
        {
            try { return settings != null && settings.CollectionExists(SettingsCollection) && settings.GetBoolean(SettingsCollection, name, false); }
            catch (Exception) { return false; }
        }

        private void SetSetting(string name, bool value)
        {
            try
            {
                if (settings == null) return;
                if (!settings.CollectionExists(SettingsCollection)) settings.CreateCollection(SettingsCollection);
                settings.SetBoolean(SettingsCollection, name, value);
            }
            catch (Exception) { }
        }

        public IReadOnlyList<MdzEditorPane> Panes => panes;

        public MdzEditorPane FindPane(string path) =>
            panes.FirstOrDefault(p => p.FilePath != null && string.Equals(Path.GetFullPath(p.FilePath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));

        public void Register(MdzEditorPane pane)
        {
            if (!panes.Contains(pane)) panes.Add(pane);
        }

        public void Unregister(MdzEditorPane pane)
        {
            panes.Remove(pane);
            if (Active == pane)
            {
                Active = null;
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }

        public void OnPaneContents(MdzEditorPane pane)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Active == null) SetActive(pane);
            else if (Active == pane) Changed?.Invoke(this, EventArgs.Empty);
        }

        private void SetActive(MdzEditorPane pane)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Active == pane) return;
            Active = pane;
            Changed?.Invoke(this, EventArgs.Empty);
            if (pane != null && !contentsShownThisSession)
            {
                // The first archive opened in a session brings the window up, without taking focus.
                contentsShownThisSession = true;
                package.RunReported("open MDZip Contents", async () =>
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    ToolWindowPane window = await package.FindToolWindowAsync(typeof(ContentsToolWindow), 0, true, package.DisposalToken);
                    (window?.Frame as IVsWindowFrame)?.ShowNoActivate();
                });
            }
        }

        // ---------- IVsSelectionEvents ----------

        public int OnElementValueChanged(uint elementid, object varValueOld, object varValueNew)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (elementid == (uint)VSConstants.VSSELELEMID.SEID_DocumentFrame && varValueNew is IVsWindowFrame frame
                && ErrorHandler.Succeeded(frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out object view))
                && view is MdzEditorPane pane)
            {
                SetActive(pane);
            }
            return VSConstants.S_OK;
        }

        public int OnSelectionChanged(IVsHierarchy pHierOld, uint itemidOld, IVsMultiItemSelect pMISOld, ISelectionContainer pSCOld, IVsHierarchy pHierNew, uint itemidNew, IVsMultiItemSelect pMISNew, ISelectionContainer pSCNew) => VSConstants.S_OK;

        public int OnCmdUIContextChanged(uint dwCmdUICookie, int fActive) => VSConstants.S_OK;

        public void Dispose()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (monitor != null && selectionCookie != 0) monitor.UnadviseSelectionEvents(selectionCookie);
            selectionCookie = 0;
            Instance = null;
        }
    }
}
