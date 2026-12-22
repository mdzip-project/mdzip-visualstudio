using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Web.WebView2.Core;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// Moves the file's bytes between the page and disk without passing them
    /// through the host process. Archives can be hundreds of MB, and WebView2
    /// buffers a request body in the host several times over (a 146 MB upload
    /// cost devenv about 1.2 GB), so:
    ///   - the page reads the file from GET https://mdzip-file.vs/file,
    ///     streamed from disk;
    ///   - the page writes its edited bytes to a scratch file through a
    ///     writable file handle (File System Access API) the host gives it;
    ///   - Save copies the scratch file over the real one.
    /// No Visual Studio types here, so test/HostHarness runs the same code.
    /// </summary>
    public sealed class FileBridge : IDisposable
    {
        public const string PageHost = "mdzip.vs";
        public const string FileHost = "mdzip-file.vs";
        private const string CorsHeaders = "Access-Control-Allow-Origin: https://" + PageHost + "\r\nAccess-Control-Allow-Methods: GET";

        private readonly CoreWebView2 core;
        private readonly Func<string> getFileName;
        private readonly string scratchPath;
        private readonly Dictionary<string, string> served = new Dictionary<string, string>();
        private readonly Dictionary<string, byte[]> downloads = new Dictionary<string, byte[]>();

        /// <summary>True once the page has written edited bytes to the scratch file since the file was loaded.</summary>
        public bool HasEdits { get; private set; }

        public FileBridge(CoreWebView2 core, Func<string> getFileName)
        {
            this.core = core;
            this.getFileName = getFileName;
            string dir = Path.Combine(Path.GetTempPath(), "MDZip.VisualStudio");
            Directory.CreateDirectory(dir);
            scratchPath = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".mdz");
            core.AddWebResourceRequestedFilter("https://" + FileHost + "/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
        }

        /// <summary>
        /// Sends a message to the page with a writable handle to an empty
        /// scratch file, which the page fills with its bytes after edits.
        /// </summary>
        public void PostWithScratchHandle(string json)
        {
            HasEdits = false;
            File.WriteAllBytes(scratchPath, new byte[0]);
            CoreWebView2FileSystemHandle handle = core.Environment.CreateWebFileSystemFileHandle(scratchPath, CoreWebView2FileSystemHandlePermission.ReadWrite);
            core.PostWebMessageAsJson(json, new List<object> { handle });
        }

        /// <summary>
        /// A URL the page can read <paramref name="path"/> from, streamed from
        /// disk like the archive itself (GET /add/&lt;token&gt;). Used to add
        /// files to the archive: a file handle won't do, because Chromium
        /// refuses to read files under AppData through one (an Outlook
        /// attachment, say). The URL works until the editor closes.
        /// </summary>
        public string ServeFile(string path)
        {
            string token = Guid.NewGuid().ToString("N");
            lock (served) served[token] = Path.GetFullPath(path);
            return "https://" + FileHost + "/add/" + token;
        }

        /// <summary>
        /// A URL the page can read a downloaded image from, once (GET
        /// /image/&lt;token&gt;), for Download Web Images: images can be up to
        /// 20 MB, and a URL keeps them out of the JSON messages.
        /// </summary>
        public string ServeBytes(byte[] bytes)
        {
            string token = Guid.NewGuid().ToString("N");
            lock (downloads) downloads[token] = bytes;
            return "https://" + FileHost + "/image/" + token;
        }

        /// <summary>Forgets downloaded images the page hasn't read (a canceled download).</summary>
        public void ForgetDownloads()
        {
            lock (downloads) downloads.Clear();
        }

        /// <summary>
        /// Sends a message with a writable handle to a folder to extract
        /// into, when <paramref name="writableFolder"/> isn't null.
        /// </summary>
        public void PostWithHandles(string json, string writableFolder)
        {
            var handles = new List<object>();
            if (writableFolder != null)
                handles.Add(core.Environment.CreateWebFileSystemDirectoryHandle(writableFolder, CoreWebView2FileSystemHandlePermission.ReadWrite));
            if (handles.Count == 0) core.PostWebMessageAsJson(json);
            else core.PostWebMessageAsJson(json, handles);
        }

        /// <summary>The page finished writing the scratch file (it sends 'written').</summary>
        public void MarkWritten()
        {
            HasEdits = new FileInfo(scratchPath).Length > 0;
        }

        /// <summary>
        /// Writes the editor's bytes to <paramref name="target"/>: the scratch
        /// file after edits, otherwise a copy of the loaded file (Save As).
        /// </summary>
        public void SaveTo(string target)
        {
            string source = HasEdits ? scratchPath : getFileName();
            if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) return;
            // Copy beside the target and swap it in, so a failed copy never leaves a half-written file.
            string temp = target + ".mdzip-saving";
            File.Copy(source, temp, true);
            if (File.Exists(target)) File.Replace(temp, target, null, true);
            else File.Move(temp, target);
        }

        private void OnWebResourceRequested(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            CoreWebView2Environment env = core.Environment;
            var uri = new Uri(e.Request.Uri);
            string path = uri.AbsolutePath;
            string method = e.Request.Method;

            if (!uri.Host.Equals(FileHost, StringComparison.OrdinalIgnoreCase)) return;

            if (method == "OPTIONS")
            {
                e.Response = env.CreateWebResourceResponse(null, 204, "No Content", CorsHeaders);
                return;
            }
            if (method == "GET" && path.StartsWith("/image/", StringComparison.Ordinal))
            {
                byte[] image;
                lock (downloads)
                {
                    string token = path.Substring(7);
                    if (downloads.TryGetValue(token, out image)) downloads.Remove(token);
                }
                e.Response = image == null
                    ? env.CreateWebResourceResponse(null, 404, "Not Found", CorsHeaders)
                    : env.CreateWebResourceResponse(new MemoryStream(image, false), 200, "OK", CorsHeaders + "\r\nContent-Type: application/octet-stream");
                return;
            }
            string servedPath = null;
            if (method == "GET" && path.StartsWith("/add/", StringComparison.Ordinal))
            {
                lock (served) served.TryGetValue(path.Substring(5), out servedPath);
                if (servedPath == null)
                {
                    e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", CorsHeaders);
                    return;
                }
            }
            if (method == "GET" && (path == "/file" || servedPath != null))
            {
                try
                {
                    // Streamed from disk, so a big archive isn't held in memory here.
                    var stream = new FileStream(servedPath ?? getFileName(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
                    e.Response = env.CreateWebResourceResponse(stream, 200, "OK", CorsHeaders + "\r\nContent-Type: application/octet-stream");
                }
                catch (Exception ex)
                {
                    e.Response = env.CreateWebResourceResponse(null, 500, "Error", CorsHeaders + "\r\nX-Error: " + (ex.Message ?? "").Replace('\r', ' ').Replace('\n', ' '));
                }
                return;
            }
            e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", CorsHeaders);
        }

        public void Dispose()
        {
            try { File.Delete(scratchPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
