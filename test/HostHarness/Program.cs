// Test harness for large files: runs the editor page in WebView2 with the
// extension's FileBridge, opens a file, types an edit, presses Ctrl+S and
// saves to <out> the way the extension does (FileBridge.SaveTo). The whole process tree runs in a
// job object that is killed above the memory limit.
// Usage: HostHarness.exe <file.mdz> <out.mdz> [limitMB=6000] [ctrl-s|flush|handles]
//   ctrl-s: press Ctrl+S in the page after typing (the page asks to save)
//   flush:  right after typing, ask the page for its edits the way a save from
//           Visual Studio's menus does, and save when it says they're current
//   handles: what the MDZip Contents window needs from the host: add a file
//           from disk (served by FileBridge), extract the whole archive through
//           a writable folder handle, then save and check both on disk.
//           HARNESS_ADD_DIR sets where the added file and the extract folder go
//           (default %TEMP%)
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using MDZip.VisualStudio;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

static class Program
{
    static string file, output, mode, extractDir;
    static StreamWriter log;
    static readonly Stopwatch clock = Stopwatch.StartNew();

    [STAThread]
    static int Main(string[] args)
    {
        file = Path.GetFullPath(args[0]);
        output = Path.GetFullPath(args[1]);
        long limitMB = args.Length > 2 ? long.Parse(args[2]) : 6000;
        mode = args.Length > 3 ? args[3] : "ctrl-s";
        log = new StreamWriter(output + ".log") { AutoFlush = true };
        JobLimit.Apply(limitMB * 1024 * 1024);
        Log($"file {new FileInfo(file).Length / 1048576} MB, limit {limitMB} MB");

        var form = new Form { Width = 1200, Height = 800, Text = "MDZip host harness" };
        var webView = new WebView2 { Dock = DockStyle.Fill };
        form.Controls.Add(webView);
        form.Load += async (s, e) => await Run(form, webView);
        var timeout = new Timer { Interval = 180000 };
        timeout.Tick += (s, e) => { Log("TIMEOUT"); Environment.Exit(3); };
        timeout.Start();
        Application.Run(form);
        return 0;
    }

    static void Log(string text)
    {
        long mb = Process.GetCurrentProcess().PrivateMemorySize64 / 1048576;
        log.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0}s  host {mb} MB  {text}");
    }

    static async Task Run(Form form, WebView2 webView)
    {
        string userData = Path.Combine(Path.GetTempPath(), "mdzip-host-harness");
        var env = await CoreWebView2Environment.CreateAsync(null, userData);
        await webView.EnsureCoreWebView2Async(env);
        CoreWebView2 core = webView.CoreWebView2;
        string webDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\..\..\src\MDZip.VisualStudio\WebView"));
        core.SetVirtualHostNameToFolderMapping(FileBridge.PageHost, webDir, CoreWebView2HostResourceAccessKind.Allow);
        var bridge = new FileBridge(core, () => file);
        core.ProcessFailed += (s, e) => { Log("PROCESS FAILED " + e.ProcessFailedKind + " " + e.Reason); Environment.Exit(4); };

        core.WebMessageReceived += async (s, e) =>
        {
            string json = e.WebMessageAsJson;
            Log("page: " + (json.Length > 200 ? json.Substring(0, 200) : json));
            if (json.Contains("\"ready\""))
                bridge.PostWithScratchHandle("{\"type\":\"open\",\"fileName\":\"" + Path.GetFileName(file) + "\",\"colorScheme\":\"dark\"}");
            else if (mode == "handles" && json.Contains("\"opened\""))
            {
                // Add Files: a real file on disk, through a read-only handle.
                string added = Path.Combine(Environment.GetEnvironmentVariable("HARNESS_ADD_DIR") ?? Path.GetTempPath(), "mdzip-harness-added.png");
                File.WriteAllBytes(added, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
                Log("addFiles from a URL the bridge serves");
                string url = bridge.ServeFile(added);
                bridge.PostWithHandles("{\"type\":\"act\",\"id\":1,\"action\":\"addFiles\",\"dir\":\"harness\",\"files\":[{\"name\":\"mdzip-harness-added.png\",\"url\":\"" + url + "\"}]}", null);
            }
            else if (mode == "handles" && json.Contains("\"acted\"") && json.Contains("\"id\":1"))
            {
                // Extract: the whole archive into a real folder, through a writable handle.
                extractDir = Path.Combine(Environment.GetEnvironmentVariable("HARNESS_ADD_DIR") ?? Path.GetTempPath(), "mdzip-harness-extract");
                if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
                Directory.CreateDirectory(extractDir);
                Log("extract through a folder handle");
                bridge.PostWithHandles("{\"type\":\"act\",\"id\":2,\"action\":\"extract\",\"folders\":[\"\"]}", extractDir);
            }
            else if (mode == "handles" && json.Contains("\"acted\"") && json.Contains("\"id\":2"))
            {
                int files = Directory.GetFiles(extractDir, "*", SearchOption.AllDirectories).Length;
                bool image = File.Exists(Path.Combine(extractDir, "harness", "mdzip-harness-added.png"));
                Log($"extracted {files} files to disk; the added image is there: {image}");
                if (!image || files < 2) { Log("RESULT extract failed"); Environment.Exit(7); }
                Log("flush, then save");
                core.PostWebMessageAsJson("{\"type\":\"flush\"}");
            }
            else if (mode == "handles" && json.Contains("\"written\""))
            {
                bridge.MarkWritten();
                if (!json.Contains("\"current\":true")) return;
                bridge.SaveTo(output);
                bridge.Dispose();
                using (ZipArchive zip = ZipFile.OpenRead(output))
                {
                    bool inArchive = zip.Entries.Any(z => z.FullName == "harness/mdzip-harness-added.png");
                    Log($"RESULT saved {new FileInfo(output).Length / 1048576.0:0.0} MB; the added image is in the saved archive: {inArchive}");
                    Environment.Exit(inArchive ? 0 : 8);
                }
            }
            else if (json.Contains("\"opened\""))
            {
                await Task.Delay(3000);
                Log("typing");
                webView.Focus();
                await core.ExecuteScriptAsync("(() => { const el = document.querySelector('.cm-content'); el.focus(); document.execCommand('insertText', false, 'hello '); return !!el; })()");
                if (mode == "flush")
                {
                    Log("flush (no wait after typing)");
                    core.PostWebMessageAsJson("{\"type\":\"flush\"}");
                    return;
                }
                await Task.Delay(5000);
                Log("Ctrl+S");
                await core.ExecuteScriptAsync("window.dispatchEvent(new KeyboardEvent('keydown', { key: 's', ctrlKey: true, bubbles: true }))");
            }
            else if (json.Contains("\"written\""))
            {
                bridge.MarkWritten();
                if (mode == "flush" && json.Contains("\"current\":true"))
                {
                    bridge.SaveTo(output);
                    bridge.Dispose();
                    Log($"RESULT saved after flush {new FileInfo(output).Length / 1048576.0:0.0} MB");
                    Environment.Exit(0);
                }
            }
            else if (json.Contains("\"save\""))
            {
                if (!bridge.HasEdits) { Log("RESULT save with no edits written"); Environment.Exit(5); }
                bridge.SaveTo(output);
                bridge.Dispose();
                Log($"RESULT saved {new FileInfo(output).Length / 1048576.0:0.0} MB");
                await Task.Delay(3000);
                Log("done");
                Environment.Exit(0);
            }
            else if (json.Contains("\"error\""))
            {
                Log("RESULT error");
                Environment.Exit(6);
            }
        };
        webView.Source = new Uri("https://" + FileBridge.PageHost + "/index.html");
    }
}

// Puts this process (and the WebView2 processes it starts) in a job that is
// killed when its committed memory goes over the limit.
static class JobLimit
{
    public static void Apply(long bytes)
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = 0x200 /* JOB_MEMORY */ | 0x2000 /* KILL_ON_JOB_CLOSE */;
        info.JobMemoryLimit = (UIntPtr)(ulong)bytes;
        int size = Marshal.SizeOf(info);
        IntPtr ptr = Marshal.AllocHGlobal(size);
        Marshal.StructureToPtr(info, ptr, false);
        if (!SetInformationJobObject(job, 9, ptr, (uint)size)) throw new Exception("SetInformationJobObject " + Marshal.GetLastWin32Error());
        if (!AssignProcessToJobObject(job, Process.GetCurrentProcess().Handle)) throw new Exception("AssignProcessToJobObject " + Marshal.GetLastWin32Error());
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION { public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass; }
    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS { public ulong a, b, c, d, e, f; }
    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION { public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation; public IO_COUNTERS IoInfo; public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }

    [DllImport("kernel32", SetLastError = true)] static extern IntPtr CreateJobObject(IntPtr a, string name);
    [DllImport("kernel32", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, uint size);
    [DllImport("kernel32", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
