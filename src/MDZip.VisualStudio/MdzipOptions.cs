using System.ComponentModel;
using Microsoft.VisualStudio.Shell;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// Tools > Options > MDZip > General. The bar that says images from the
    /// web weren't loaded links here, so its Always Show isn't a hidden switch.
    /// </summary>
    public sealed class MdzipOptions : DialogPage
    {
        [Category("Images")]
        [DisplayName("Show images from the web")]
        [Description("Load the images a document links to on the web. Off: they aren't loaded, to protect your privacy, because loading one tells its website that you opened the document. Applies to documents opened after the change.")]
        [DefaultValue(false)]
        public bool ShowWebImages { get; set; }
    }
}
