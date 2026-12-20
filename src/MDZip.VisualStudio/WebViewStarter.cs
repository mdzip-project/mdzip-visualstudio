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
    /// Starts the WebView2 of an editor or compare tab. All tabs share one
    /// environment. A tab can close while its browser starts (Visual Studio
    /// closes and reopens tabs as it restores a session): that isn't an error.
    /// Any other failure goes to Visual Studio's activity log, and is tried
    /// again with a new environment before it's reported.
    /// </summary>
    internal static class WebViewStarter
    {
        private const int Attempts = 3;
        private static Task<CoreWebView2Environment> environment;

        /// <summary>
        /// Puts a started WebView2 in <paramref name="root"/>. <paramref name="use"/> gets each control as
        /// it's made, so the tab can dispose it. False when the tab closed meanwhile.
        /// </summary>
        public static async Task<bool> StartAsync(Panel root, Action<WebView2> use, Func<bool> isClosed)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            for (int attempt = 1; ; attempt++)
            {
                if (isClosed()) return false;
                var view = new WebView2();
                root.Children.Add(view);
                use(view);
                Task<CoreWebView2Environment> shared = environment ?? (environment = CreateAsync());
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
                    if (environment == shared) environment = null;
                    root.Children.Remove(view);
                    view.Dispose();
                    if (attempt == Attempts) throw;
                }
                await Task.Delay(400 * attempt);
            }
        }

        private static async Task<CoreWebView2Environment> CreateAsync()
        {
            string userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MDZip.VisualStudio", "WebView2");
            CoreWebView2Environment created = await CoreWebView2Environment.CreateAsync(null, userData);
            // Once its browser process is gone, the next tab needs a new one.
            created.BrowserProcessExited += (s, e) => environment = null;
            return created;
        }
    }
}
