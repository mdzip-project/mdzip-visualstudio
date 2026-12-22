using System;
using System.ComponentModel.Design;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Task = System.Threading.Tasks.Task;
using TaskScheduler = System.Threading.Tasks.TaskScheduler;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// Registers the MDZip editor for .mdz files, the MDZip Contents and MDZip
    /// Search tool windows, and Tools > MDZip (McpSetup.cs). Visual Studio
    /// loads this package the first time a .mdz file is opened or one of its
    /// commands or windows is used.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [InstalledProductRegistration("#111", "#112", "1.0.0")]
    [Guid(PackageGuidString)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    // Tools > Options > MDZip > General (MdzipOptions.cs).
    [ProvideOptionPage(typeof(MdzipOptions), "MDZip", "General", 0, 0, true)]
    [ProvideEditorFactory(typeof(MdzEditorFactory), 110, TrustLevel = __VSEDITORTRUSTLEVEL.ETL_AlwaysTrusted)]
    [ProvideEditorExtension(typeof(MdzEditorFactory), ".mdz", 50, NameResourceID = 110)]
    // LOGVIEWID_Primary (the empty GUID): the one view this editor has.
    [ProvideEditorLogicalView(typeof(MdzEditorFactory), "{00000000-0000-0000-0000-000000000000}")]
    // Contents docks with Solution Explorer; Search with the Output window.
    [ProvideToolWindow(typeof(ContentsToolWindow), Style = VsDockStyle.Tabbed, Window = "3ae79031-e1bc-11d0-8f78-00a0c9110057")]
    [ProvideToolWindow(typeof(SearchToolWindow), Style = VsDockStyle.Tabbed, Window = "34e76e81-ee4a-11d0-ae2e-00a0c90fffc3")]
    // Comparisons and merges open as document tabs, and aren't reopened with the next session.
    [ProvideToolWindow(typeof(ComparePane), Style = VsDockStyle.MDI, MultiInstances = true, Transient = true)]
    // Solution Explorer's commands show for an .mdz even before this package has loaded (VisibilityConstraints in the .vsct).
    [ProvideUIContextRule("e2b7c9f4-6d13-4a58-b0e7-9c3d5f1a8b46", "MDZip file selected", "Mdz", new[] { "Mdz" }, new[] { "HierSingleSelectionName:.mdz$" })]
    public sealed class MdzipPackage : AsyncPackage
    {
        public const string PackageGuidString = "4e1f6b7a-2c3d-4b8e-9f0a-6d5c4b3a2e1f";
        // Matches MdzipCommands.vsct.
        public static readonly Guid CommandSet = new Guid("b3d6e2a1-5f47-4c8e-9a2b-7e1c0d4f6a35");

        public static MdzipPackage Instance { get; private set; }

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            Instance = this;
            ContentsService.Initialize(this);
            RegisterEditorFactory(new MdzEditorFactory(this));
            if (await GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commands)
            {
                AddCommand(commands, PackageIds.ConnectCopilot, () => McpSetup.Connect(this, McpSetup.CopilotVisualStudio));
                AddCommand(commands, PackageIds.ConnectClaudeCode, () => McpSetup.Connect(this, McpSetup.ClaudeCode));
                AddCommand(commands, PackageIds.ConnectCodex, () => McpSetup.Connect(this, McpSetup.Codex));
                AddCommand(commands, PackageIds.ConnectCursor, () => McpSetup.Connect(this, McpSetup.Cursor));
                AddCommand(commands, PackageIds.ConnectCopilotCli, () => McpSetup.Connect(this, McpSetup.CopilotCli));
                AddCommand(commands, PackageIds.CopyMcpSnippet, () => McpSetup.CopySnippet(this));
                AddCommand(commands, PackageIds.McpStatus, () => McpSetup.ShowStatus(this));
                AddCommand(commands, PackageIds.ShowContents, () => ShowToolWindow(typeof(ContentsToolWindow)));
                AddCommand(commands, PackageIds.ShowSearch, () => SearchToolWindow.ShowFor(this, null));
                AddCommand(commands, PackageIds.ShowContentsView, () => ShowToolWindow(typeof(ContentsToolWindow)));
                AddCommand(commands, PackageIds.ShowSearchView, () => SearchToolWindow.ShowFor(this, null));

                var navigation = new OleMenuCommand((s, e) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    ContentsService.Instance.NavigationInEditor = !ContentsService.Instance.NavigationInEditor;
                }, new CommandID(CommandSet, PackageIds.NavigationInEditor));
                navigation.BeforeQueryStatus += (s, e) => navigation.Checked = ContentsService.Instance?.NavigationInEditor == true;
                commands.AddCommand(navigation);

                // The active .mdz: the editor page asks first, then Visual Studio downloads (WebImageFetch.cs).
                var webImages = new OleMenuCommand((s, e) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    ContentsService.Instance?.Active?.DownloadWebImages();
                }, new CommandID(CommandSet, PackageIds.DownloadWebImages));
                webImages.BeforeQueryStatus += (s, e) => webImages.Enabled = ContentsService.Instance?.Active != null;
                commands.AddCommand(webImages);

                ContentsCommands.Register(this, commands);
                CompareCommands.Register(this, commands);
            }
            // Off the UI thread: after an update, refresh the server copy the AI apps run.
            await TaskScheduler.Default;
            McpSetup.RefreshInstalledServer();
        }

        private void AddCommand(OleMenuCommandService commands, int id, Action run) =>
            commands.AddCommand(new MenuCommand((s, e) => { ThreadHelper.ThrowIfNotOnUIThread(); run(); }, new CommandID(CommandSet, id)));

        /// <summary>Starts async work from a command, and says so if it fails (it would be lost otherwise).</summary>
        public void RunReported(string what, Func<Task> work)
        {
            _ = JoinableTaskFactory.RunAsync(async () =>
            {
                try { await work(); }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    await JoinableTaskFactory.SwitchToMainThreadAsync();
                    ActivityLog.TryLogError("MDZip", "Couldn't " + what + ": " + ex);
                    // The details, for a bug report: the activity log is only kept when Visual Studio starts with /log.
                    bool logged = WriteToOutput("Couldn't " + what + ": " + ex);
                    VsShellUtilities.ShowMessageBox(this, "Couldn't " + what + ": " + ex.Message + (logged ? "\n\nThe details are in the Output window (Show output from: MDZip)." : ""), "MDZip", OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
                }
            });
        }

        private static readonly Guid OutputPane = new Guid("6c1f3b0e-6a51-4d8e-9a3b-2f7e0c4d8b14");

        // Writes a line to the MDZip pane of the Output window. False if there's no Output window.
        private bool WriteToOutput(string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(GetService(typeof(SVsOutputWindow)) is IVsOutputWindow output)) return false;
            Guid pane = OutputPane;
            if (ErrorHandler.Failed(output.GetPane(ref pane, out IVsOutputWindowPane window)) || window == null)
            {
                output.CreatePane(ref pane, "MDZip", 1, 1);
                if (ErrorHandler.Failed(output.GetPane(ref pane, out window)) || window == null) return false;
            }
            window.OutputStringThreadSafe(DateTime.Now.ToString("HH:mm:ss") + "  " + text + Environment.NewLine);
            return true;
        }

        private void ShowToolWindow(Type type)
        {
            RunReported("open the window", async () =>
            {
                await JoinableTaskFactory.SwitchToMainThreadAsync();
                ToolWindowPane window = await FindToolWindowAsync(type, 0, true, DisposalToken);
                if (window?.Frame is IVsWindowFrame frame) ErrorHandler.ThrowOnFailure(frame.Show());
            });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                ContentsService.Instance?.Dispose();
                if (Instance == this) Instance = null;
            }
            base.Dispose(disposing);
        }
    }
}
