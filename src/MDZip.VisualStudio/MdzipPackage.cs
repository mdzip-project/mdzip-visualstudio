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
    /// Registers the MDZip editor for .mdz files, and Tools > Connect MDZip to
    /// Copilot (McpSetup.cs). Visual Studio loads this package the first time
    /// a .mdz file is opened or the command is used.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [InstalledProductRegistration("#111", "#112", "0.2.2")]
    [Guid(PackageGuidString)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    [ProvideEditorFactory(typeof(MdzEditorFactory), 110, TrustLevel = __VSEDITORTRUSTLEVEL.ETL_AlwaysTrusted)]
    [ProvideEditorExtension(typeof(MdzEditorFactory), ".mdz", 50, NameResourceID = 110)]
    // LOGVIEWID_Primary (the empty GUID): the one view this editor has.
    [ProvideEditorLogicalView(typeof(MdzEditorFactory), "{00000000-0000-0000-0000-000000000000}")]
    public sealed class MdzipPackage : AsyncPackage
    {
        public const string PackageGuidString = "4e1f6b7a-2c3d-4b8e-9f0a-6d5c4b3a2e1f";
        // Matches MdzipCommands.vsct.
        private static readonly Guid CommandSet = new Guid("b3d6e2a1-5f47-4c8e-9a2b-7e1c0d4f6a35");
        private const int ConnectCopilotId = 0x0100;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            RegisterEditorFactory(new MdzEditorFactory(this));
            if (await GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commands)
                commands.AddCommand(new MenuCommand((s, e) => McpSetup.Run(this), new CommandID(CommandSet, ConnectCopilotId)));
            // Off the UI thread: after an update, refresh the server copy Copilot runs.
            await TaskScheduler.Default;
            McpSetup.RefreshInstalledServer();
        }
    }
}
