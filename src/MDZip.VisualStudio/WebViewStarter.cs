using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Controls;
using Microsoft.VisualStudio.Shell;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Task = System.Threading.Tasks.Task;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// Starts the WebView2 of an editor or compare tab. Tabs share one
    /// environment, and so one browser process, where they can. A tab can
    /// close while its browser starts (Visual Studio closes and reopens tabs
    /// as it restores a session): that isn't an error. Any other failure goes
    /// to Visual Studio's activity log, and is tried again with a new
    /// environment before it's reported.
    ///
    /// A browser process serves only windows set up like the first one it
    /// started for, DPI awareness included, and Visual Studio can host a tool
    /// window (the compare tab) differently from a document (the editor).
    /// Such a tab is refused with ERROR_INVALID_STATE, so it gets a browser of
    /// its own, with a user data folder of its own.
    /// </summary>
    internal static class WebViewStarter
    {
        private const int Attempts = 3;
        private const int InvalidState = unchecked((int)0x8007139F);
        // One per user data folder: WebView2, WebView2-2, ...
        private static readonly Task<CoreWebView2Environment>[] environments = new Task<CoreWebView2Environment>[Attempts];

        /// <summary>
        /// Puts a started WebView2 in <paramref name="root"/>. <paramref name="use"/> gets each control as
        /// it's made, so the tab can dispose it. False when the tab closed meanwhile.
        /// </summary>
        public static async Task<bool> StartAsync(Panel root, Action<WebView2> use, Func<bool> isClosed)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            int folder = 0;
            for (int attempt = 1; ; attempt++)
            {
                if (isClosed()) return false;
                var view = new WebView2();
                root.Children.Add(view);
                use(view);
                Task<CoreWebView2Environment> shared = environments[folder] ?? (environments[folder] = CreateAsync(folder));
                try
                {
#pragma warning disable VSTHRD003 // Started on this thread, by the first tab.
                    await view.EnsureCoreWebView2Async(await shared);
#pragma warning restore VSTHRD003
                    return !isClosed();
                }
                catch (Exception ex)
                {
                    if (isClosed()) return false;
                    ActivityLog.TryLogError("MDZip", "WebView2 didn't start (attempt " + attempt + " of " + Attempts + "): " + ex);
                    // Refused by a browser set up for other windows: try the next folder's.
                    // Any other failure: start this folder's browser again.
                    if (ex.HResult == InvalidState && folder < Attempts - 1) folder++;
                    else if (environments[folder] == shared) environments[folder] = null;
                    root.Children.Remove(view);
                    view.Dispose();
                    if (attempt == Attempts) throw;
                }
                await Task.Delay(400 * attempt);
            }
        }

        private static async Task<CoreWebView2Environment> CreateAsync(int folder)
        {
            string userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MDZip.VisualStudio", folder == 0 ? "WebView2" : "WebView2-" + (folder + 1));
            CoreWebView2Environment created = await CoreWebView2Environment.CreateAsync(null, userData);
            // Once its browser process is gone, the next tab needs a new one.
            created.BrowserProcessExited += (s, e) => environments[folder] = null;
            return created;
        }
    }
}
