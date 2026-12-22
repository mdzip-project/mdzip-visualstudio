using System;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// The bar across the top of an .mdz editor when images from the web
    /// weren't loaded, as Outlook's and File Explorer's previews do. Its
    /// actions are MdzEditorPane's; this only shows the bar and reports clicks.
    /// </summary>
    internal sealed class WebImagesNotice : IVsInfoBarUIEvents
    {
        public const string ShowImages = "Show Images";
        public const string AlwaysShow = "Always Show";
        public const string Settings = "Settings";

        private readonly IVsInfoBarUIElement element;
        private readonly Action<string> clicked;
        private uint cookie;

        private WebImagesNotice(IVsInfoBarUIElement element, Action<string> clicked)
        {
            this.element = element;
            this.clicked = clicked;
        }

        public bool IsOpen => cookie != 0;

        /// <summary>"3 images from the web weren't loaded, to protect your privacy."</summary>
        public static string BlockedText(int count) =>
            (count == 1 ? "1 image" : count + " images") + " from the web " + (count == 1 ? "wasn't" : "weren't") + " loaded, to protect your privacy.";

        /// <summary>Shows the bar for <paramref name="count"/> blocked images.</summary>
        public static WebImagesNotice ShowBlocked(IVsWindowFrame frame, int count, Action<string> clicked)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return Show(frame, new InfoBarModel(
                new[] { new InfoBarTextSpan(BlockedText(count) + " ") },
                new IVsInfoBarActionItem[] { new InfoBarButton(ShowImages), new InfoBarButton(AlwaysShow), new InfoBarHyperlink(Settings) },
                KnownMonikers.StatusInformation, isCloseButtonVisible: true), clicked);
        }

        /// <summary>After Always Show: says where the choice is kept, so it can be undone.</summary>
        public static WebImagesNotice ShowAlwaysOn(IVsWindowFrame frame, Action<string> clicked)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return Show(frame, new InfoBarModel(
                new[] { new InfoBarTextSpan("Images from the web now show in MDZip editors. To turn this off, clear Show images from the web in Tools > Options > MDZip. ") },
                new IVsInfoBarActionItem[] { new InfoBarHyperlink(Settings) },
                KnownMonikers.StatusInformation, isCloseButtonVisible: true), clicked);
        }

        private static WebImagesNotice Show(IVsWindowFrame frame, InfoBarModel model, Action<string> clicked)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (frame == null
                || ErrorHandler.Failed(frame.GetProperty((int)__VSFPROPID7.VSFPROPID_InfoBarHost, out object value)) || !(value is IVsInfoBarHost host)
                || !(Package.GetGlobalService(typeof(SVsInfoBarUIFactory)) is IVsInfoBarUIFactory factory)) return null;
            var notice = new WebImagesNotice(factory.CreateInfoBar(model), clicked);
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

        void IVsInfoBarUIEvents.OnActionItemClicked(IVsInfoBarUIElement infoBarUIElement, IVsInfoBarActionItem actionItem)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            clicked(actionItem.Text);
        }
    }
}
