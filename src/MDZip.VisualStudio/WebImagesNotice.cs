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

    /// <summary>
    /// The images-from-the-web bar of one tab (the editor or a comparison):
    /// which page it loads, the count the page reports, and the bar's actions.
    /// The page blocks images from the web unless Tools > Options > MDZip
    /// says to show them or this tab was told to (Show Images); then the tab
    /// loads <c>&lt;page&gt;-web-images.html</c>, the same page with them allowed.
    /// </summary>
    internal sealed class WebImagesBar
    {
        private readonly MdzipPackage package;
        private readonly string page;
        private readonly Func<IVsWindowFrame> frame;
        private readonly Action<Uri> navigate;
        private readonly Action<Action> beforeReload;
        private WebImagesNotice blocked;
        private WebImagesNotice alwaysOn;
        private int count;
        private bool here;

        /// <param name="page">"index" or "compare".</param>
        /// <param name="navigate">Loads the page at this address (the tab resets its own state first).</param>
        /// <param name="beforeReload">Runs the reload it's given once nothing would be lost (saving first, say), or doesn't.</param>
        public WebImagesBar(MdzipPackage package, string page, Func<IVsWindowFrame> frame, Action<Uri> navigate, Action<Action> beforeReload)
        {
            this.package = package;
            this.page = page;
            this.frame = frame;
            this.navigate = navigate;
            this.beforeReload = beforeReload;
        }

        private MdzipOptions Options => package.GetDialogPage(typeof(MdzipOptions)) as MdzipOptions;

        /// <summary>The page to load now.</summary>
        public Uri PageUri => new Uri("https://" + FileBridge.PageHost + "/" + page + (here || Options?.ShowWebImages == true ? "-web-images" : "") + ".html");

        /// <summary>The page blocked this many images from the web (0: none, or it showed something new).</summary>
        public void OnBlocked(int blockedCount)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (blockedCount == count) return;
            count = blockedCount;
            // Closed with its ✕: stays closed until the page reloads.
            if (blocked != null && !blocked.IsOpen) return;
            blocked?.Close();
            blocked = null;
            if (count > 0) blocked = WebImagesNotice.ShowBlocked(frame(), count, Clicked);
        }

        private void Clicked(string action)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            switch (action)
            {
                case WebImagesNotice.ShowImages:
                    ShowHere();
                    break;
                case WebImagesNotice.AlwaysShow:
                    if (Options is MdzipOptions options)
                    {
                        options.ShowWebImages = true;
                        options.SaveSettingsToStorage();
                    }
                    // The setting is on even if the reload is put off; then this tab shows them when reopened.
                    ShowHere();
                    blocked?.Close();
                    blocked = null;
                    // Say where the choice is kept, so it can be undone.
                    if (alwaysOn?.IsOpen != true) alwaysOn = WebImagesNotice.ShowAlwaysOn(frame(), Clicked);
                    break;
                case WebImagesNotice.Settings:
                    package.ShowOptionPage(typeof(MdzipOptions));
                    break;
            }
        }

        private void ShowHere()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            beforeReload(() =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                here = true;
                blocked?.Close();
                blocked = null;
                count = 0;
                navigate(PageUri);
            });
        }
    }
}
