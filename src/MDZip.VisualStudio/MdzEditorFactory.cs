using System;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using IOleServiceProvider = Microsoft.VisualStudio.OLE.Interop.IServiceProvider;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// Creates an <see cref="MdzEditorPane"/> for each .mdz file Visual Studio opens.
    /// The pane is both the document data and the view.
    /// </summary>
    [Guid(EditorFactoryGuidString)]
    public sealed class MdzEditorFactory : IVsEditorFactory, IDisposable
    {
        public const string EditorFactoryGuidString = "7c2d9e4f-1a3b-4c5d-8e6f-0a1b2c3d4e5f";

        private readonly MdzipPackage package;
        private ServiceProvider serviceProvider;

        public MdzEditorFactory(MdzipPackage package)
        {
            this.package = package;
        }

        public int SetSite(IOleServiceProvider psp)
        {
            serviceProvider = new ServiceProvider(psp);
            return VSConstants.S_OK;
        }

        public int MapLogicalView(ref Guid rguidLogicalView, out string pbstrPhysicalView)
        {
            pbstrPhysicalView = null;
            return rguidLogicalView == VSConstants.LOGVIEWID_Primary ? VSConstants.S_OK : VSConstants.E_NOTIMPL;
        }

        public int Close() => VSConstants.S_OK;

        public int CreateEditorInstance(
            uint grfCreateDoc,
            string pszMkDocument,
            string pszPhysicalView,
            IVsHierarchy pvHier,
            uint itemid,
            IntPtr punkDocDataExisting,
            out IntPtr ppunkDocView,
            out IntPtr ppunkDocData,
            out string pbstrEditorCaption,
            out Guid pguidCmdUI,
            out int pgrfCDW)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ppunkDocView = IntPtr.Zero;
            ppunkDocData = IntPtr.Zero;
            pbstrEditorCaption = null;
            pguidCmdUI = typeof(MdzEditorFactory).GUID;
            pgrfCDW = 0;

            if ((grfCreateDoc & (VSConstants.CEF_OPENFILE | VSConstants.CEF_SILENT)) == 0)
                return VSConstants.E_INVALIDARG;
            // The file is already open with a different editor's document data.
            if (punkDocDataExisting != IntPtr.Zero)
                return VSConstants.VS_E_INCOMPATIBLEDOCDATA;

            var pane = new MdzEditorPane(package);
            ppunkDocView = Marshal.GetIUnknownForObject(pane);
            ppunkDocData = Marshal.GetIUnknownForObject(pane);
            pbstrEditorCaption = string.Empty;
            return VSConstants.S_OK;
        }

        public void Dispose()
        {
            serviceProvider?.Dispose();
            serviceProvider = null;
        }
    }
}
