using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// Tools > Connect MDZip to Copilot (MCP): adds the MDZip MCP server
    /// (@mdzip/mcp-server, shipped in Mcp/) to %USERPROFILE%\.mcp.json, the
    /// file Visual Studio's Copilot reads MCP servers from for every solution.
    /// Copilot can then list, read, search and edit .mdz files; the editor
    /// reloads a file it has open when Copilot changes it.
    ///
    /// The server is copied to %LOCALAPPDATA%\MDZip.VisualStudio\mcp, because
    /// the extension's own folder changes with every update, and refreshed
    /// there whenever the extension loads. It runs on Node.js: the one on PATH
    /// if there is one (20 or later), otherwise the copy Visual Studio ships.
    /// </summary>
    internal static class McpSetup
    {
        public const string ServerName = "MDZip";
        // The server refuses archives over 100 MB by default. The editor
        // handles far bigger ones (books.mdz, 146 MB: the server lists, reads
        // and searches it in under a second at about 270 MB of memory), so
        // allow up to 1 GB, the unpacked limit being 10 times that.
        private const string MaxFileMb = "1024";

        private static string ExtensionServer =>
            Path.Combine(Path.GetDirectoryName(typeof(McpSetup).Assembly.Location), "Mcp", "mdzip-mcp-server.js");

        private static string InstalledDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MDZip.VisualStudio", "mcp");

        private static string InstalledServer => Path.Combine(InstalledDir, "mdzip-mcp-server.js");

        private static string ConfigPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".mcp.json");

        /// <summary>After an update, keep the copy Copilot runs the same as the extension's.</summary>
        public static void RefreshInstalledServer()
        {
            try
            {
                if (!File.Exists(InstalledServer) || !File.Exists(ExtensionServer)) return;
                var from = new FileInfo(ExtensionServer);
                var to = new FileInfo(InstalledServer);
                if (from.Length != to.Length || from.LastWriteTimeUtc > to.LastWriteTimeUtc) CopyServer();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public static void Run(IServiceProvider services)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string node = FindNode();
            if (node == null)
            {
                Show(services, "The MDZip tools for Copilot need Node.js 20 or later, and none was found.\n\nInstall it from https://nodejs.org, then run Tools > Connect MDZip to Copilot again.", OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK);
                return;
            }

            JObject config;
            try
            {
                config = File.Exists(ConfigPath) ? JObject.Parse(File.ReadAllText(ConfigPath)) : new JObject();
            }
            catch (JsonException ex)
            {
                Show(services, ConfigPath + " isn't valid JSON, so it was left alone:\n\n" + ex.Message, OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK);
                return;
            }

            var entry = new JObject
            {
                ["type"] = "stdio",
                ["command"] = node,
                ["args"] = new JArray(InstalledServer, "--max-file-mb", MaxFileMb),
            };
            if (!(config["servers"] is JObject servers))
            {
                servers = new JObject();
                config["servers"] = servers;
            }
            string action = servers[ServerName] == null ? "add" : "replace the existing";
            string question =
                "This will " + action + " the \"" + ServerName + "\" MCP server in\n" + ConfigPath + "\n\n" +
                entry.ToString(Formatting.Indented) + "\n\n" +
                "Copilot in every solution can then read, search and edit .mdz files (it asks before each tool call). Other servers in the file are kept.\n\nContinue?";
            if (Show(services, question, OLEMSGICON.OLEMSGICON_QUERY, OLEMSGBUTTON.OLEMSGBUTTON_OKCANCEL) != (int)Microsoft.VisualStudio.VSConstants.MessageBoxResult.IDOK)
                return;

            try
            {
                CopyServer();
                servers[ServerName] = entry;
                if (File.Exists(ConfigPath)) File.Copy(ConfigPath, ConfigPath + ".bak", true);
                File.WriteAllText(ConfigPath, config.ToString(Formatting.Indented) + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Show(services, "Couldn't set up the MDZip MCP server: " + ex.Message, OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK);
                return;
            }

            Show(services,
                "Done. To use it: open GitHub Copilot Chat, switch to Agent mode, select Tools and tick the MDZip tools (they start turned off).\n\n" +
                "Then ask, for example, \"Summarize notes.mdz\" or \"Add a section to report.mdz\", with the file's full path. If you have the file open here, it reloads when Copilot changes it.",
                OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK);
        }

        private static void CopyServer()
        {
            Directory.CreateDirectory(InstalledDir);
            string from = Path.GetDirectoryName(ExtensionServer);
            foreach (string name in new[] { "mdzip-mcp-server.js", "THIRD_PARTY_NOTICES.md", "LICENSE" })
            {
                string source = Path.Combine(from, name);
                if (File.Exists(source)) File.Copy(source, Path.Combine(InstalledDir, name), true);
            }
        }

        // Node 20 or later: on PATH first (so the user's choice wins), then the
        // copy Visual Studio ships with its web workloads.
        private static string FindNode()
        {
            var candidates = (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator)
                .Where(dir => dir.Length > 0)
                .Select(dir => { try { return Path.Combine(dir.Trim('"'), "node.exe"); } catch (ArgumentException) { return null; } })
                .Where(path => path != null)
                .ToList();
            string devenv = Process.GetCurrentProcess().MainModule?.FileName;
            if (devenv != null)
            {
                string vsRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(devenv), "..", ".."));
                candidates.Add(Path.Combine(vsRoot, "MSBuild", "Microsoft", "VisualStudio", "NodeJs", "node.exe"));
            }
            return candidates.FirstOrDefault(path => File.Exists(path) && NodeMajorVersion(path) >= 20);
        }

        private static int NodeMajorVersion(string node)
        {
            try
            {
                var info = new ProcessStartInfo(node, "--version") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                using (Process process = Process.Start(info))
                {
                    string text = process.StandardOutput.ReadToEnd().Trim();
                    if (!process.WaitForExit(5000)) return 0;
                    return int.TryParse(text.TrimStart('v').Split('.')[0], out int major) ? major : 0;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
            {
                return 0;
            }
        }

        private static int Show(IServiceProvider services, string text, OLEMSGICON icon, OLEMSGBUTTON buttons) =>
            VsShellUtilities.ShowMessageBox(services, text, "MDZip", icon, buttons, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
    }
}
