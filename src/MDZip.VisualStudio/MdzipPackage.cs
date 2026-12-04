using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// Registers the MDZip editor for .mdz files. Visual Studio loads this
    /// package the first time a .mdz file is opened.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [InstalledProductRegistration("#111", "#112", "0.1.0")]
    [Guid(PackageGuidString)]
    [ProvideEditorFactory(typeof(MdzEditorFactory), 110, TrustLevel = __VSEDITORTRUSTLEVEL.ETL_AlwaysTrusted)]
    [ProvideEditorExtension(typeof(MdzEditorFactory), ".mdz", 50, NameResourceID = 110)]
    // LOGVIEWID_Primary (the empty GUID): the one view this editor has.
    [ProvideEditorLogicalView(typeof(MdzEditorFactory), "{00000000-0000-0000-0000-000000000000}")]
    public sealed class MdzipPackage : AsyncPackage
    {
        public const string PackageGuidString = "4e1f6b7a-2c3d-4b8e-9f0a-6d5c4b3a2e1f";

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            RegisterEditorFactory(new MdzEditorFactory(this));
        }
    }
}
