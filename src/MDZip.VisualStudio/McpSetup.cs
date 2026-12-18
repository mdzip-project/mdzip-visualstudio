using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// Tools > MDZip > Connect ...: adds the MDZip MCP server
    /// (@mdzip/mcp-server, shipped in Mcp/) to an AI app's MCP settings, so
    /// it can list, read, search and edit .mdz files. The editor reloads a
    /// file it has open when one of them changes it.
    ///
    /// Each app keeps its settings in its own file and format (see Clients).
    /// Visual Studio 2026 has no API for an extension to offer an MCP server
    /// to Copilot, so Copilot in Visual Studio gets it through
    /// %USERPROFILE%\.mcp.json too.
    ///
    /// The server is copied to %LOCALAPPDATA%\MDZip.VisualStudio\mcp, because
    /// the extension's own folder changes with every update, and refreshed
    /// there whenever the extension loads. It runs on Node.js: the one on PATH
    /// if there is one (20 or later), otherwise the copy Visual Studio ships.
    /// </summary>
    internal static class McpSetup
    {
        public const string ServerName = "MDZip";
        // The server's own default since 0.5 (it was 100 MB before, which
        // refused books.mdz). Kept explicit so an older copy behaves the same.
        private const string MaxFileMb = "1024";

        internal enum Format { VisualStudio, McpServers, CopilotCli, CodexToml }

        internal sealed class Client
        {
            public string Name;
            public Format Format;
            public Func<string> ConfigPath;
            /// <summary>Only update a config the app has already created (Claude Code's holds much more than servers).</summary>
            public bool MustExist;
            public string NextSteps;
        }

        private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        internal static readonly Client CopilotVisualStudio = new Client
        {
            Name = "Copilot in Visual Studio",
            Format = Format.VisualStudio,
            ConfigPath = () => Path.Combine(Home, ".mcp.json"),
            NextSteps = "Open GitHub Copilot Chat, switch to Agent mode, select Tools and tick the MDZip tools (they start turned off; Select all tools ticks them all).\n\nThen ask, for example, \"Summarize notes.mdz\" or \"Add a section to report.mdz\", with the file's full path.",
        };

        internal static readonly Client ClaudeCode = new Client
        {
            Name = "Claude Code",
            Format = Format.McpServers,
            ConfigPath = () => Path.Combine(Home, ".claude.json"),
            MustExist = true,
            NextSteps = "Start a new Claude Code session; the MDZip tools are available in every project.",
        };

        internal static readonly Client Codex = new Client
        {
            Name = "Codex",
            Format = Format.CodexToml,
            ConfigPath = () => Path.Combine(Home, ".codex", "config.toml"),
            NextSteps = "Restart Codex or start a new Codex session.",
        };

        internal static readonly Client Cursor = new Client
        {
            Name = "Cursor",
            Format = Format.McpServers,
            ConfigPath = () => Path.Combine(Home, ".cursor", "mcp.json"),
            NextSteps = "In Cursor, check Settings > MCP: the MDZip server should be listed and turned on.",
        };

        internal static readonly Client CopilotCli = new Client
        {
            Name = "the GitHub Copilot app and CLI",
            Format = Format.CopilotCli,
            ConfigPath = () =>
            {
                string copilotHome = Environment.GetEnvironmentVariable("COPILOT_HOME");
                return Path.Combine(string.IsNullOrWhiteSpace(copilotHome) ? Path.Combine(Home, ".copilot") : copilotHome.Trim(), "mcp-config.json");
            },
            NextSteps = "Start a new Copilot CLI session, or restart the GitHub Copilot app.",
        };

        internal static readonly Client[] Clients = { CopilotVisualStudio, ClaudeCode, Codex, Cursor, CopilotCli };

        private static string ExtensionServer =>
            Path.Combine(Path.GetDirectoryName(typeof(McpSetup).Assembly.Location), "Mcp", "mdzip-mcp-server.js");

        private static string InstalledDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MDZip.VisualStudio", "mcp");

        internal static string InstalledServer => Path.Combine(InstalledDir, "mdzip-mcp-server.js");

        /// <summary>After an update, keep the copy the AI apps run the same as the extension's.</summary>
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

        public static void Connect(IServiceProvider services, Client client)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string node = FindNode();
            if (node == null)
            {
                Show(services, "The MDZip MCP server needs Node.js 20 or later, and none was found.\n\nInstall it from https://nodejs.org, then try again.", OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK);
                return;
            }
            string path = client.ConfigPath();
            if (client.MustExist && !File.Exists(path))
            {
                Show(services, "Couldn't find " + path + ".\n\nStart " + client.Name + " once so it creates its settings, then try again.", OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK);
                return;
            }

            string existing;
            try { existing = File.Exists(path) ? File.ReadAllText(path) : ""; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Show(services, "Couldn't read " + path + ": " + ex.Message, OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK);
                return;
            }

            string updated;
            bool replacing;
            try { updated = Upsert(client.Format, existing, node, out replacing); }
            catch (JsonException ex)
            {
                Show(services, path + " isn't valid JSON, so it was left alone:\n\n" + ex.Message, OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK);
                return;
            }

            string question =
                "This will " + (replacing ? "replace the existing" : "add the") + " \"" + ServerName + "\" MCP server in\n" + path + "\n\n" +
                Snippet(client.Format, node) + "\n\n" +
                client.Name + " can then read, search and edit .mdz files. Other settings in the file are kept, and a copy of it is saved as .bak.\n\nContinue?";
            if (Show(services, question, OLEMSGICON.OLEMSGICON_QUERY, OLEMSGBUTTON.OLEMSGBUTTON_OKCANCEL) != (int)Microsoft.VisualStudio.VSConstants.MessageBoxResult.IDOK)
                return;

            try
            {
                CopyServer();
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                // The app may have saved its settings while the question was open (Claude Code does often), so start from what's there now.
                updated = Upsert(client.Format, File.Exists(path) ? File.ReadAllText(path) : "", node, out _);
                if (File.Exists(path)) File.Copy(path, path + ".bak", true);
                File.WriteAllText(path, updated, new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                Show(services, "Couldn't set up the MDZip MCP server: " + ex.Message, OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK);
                return;
            }

            Show(services, "Done. " + client.NextSteps + "\n\nIf you have the file open here, it reloads when the AI changes it.", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK);
        }

        /// <summary>Tools > MDZip > Copy MCP Server Settings: the mcpServers form most apps read.</summary>
        public static void CopySnippet(IServiceProvider services)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string node = FindNode() ?? "node";
            try { CopyServer(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            string snippet = Json(new JObject { ["mcpServers"] = new JObject { [ServerName] = Entry(Format.McpServers, node) } });
            System.Windows.Clipboard.SetText(snippet);
            Show(services, "Copied to the clipboard:\n\n" + snippet + "\n\nPaste it into your AI app's MCP settings (merge it into an existing \"mcpServers\" key).", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK);
        }

        /// <summary>Tools > MDZip > MCP Server Status: the server, Node.js, and which apps are connected.</summary>
        public static void ShowStatus(IServiceProvider services)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var text = new StringBuilder();
            text.AppendLine("MDZip MCP server " + (ServerVersion() ?? "(version unknown)") + ", shipped with this extension.");
            string node = FindNode();
            text.AppendLine(node != null ? "Node.js: " + node : "Node.js 20 or later: not found. Install it from https://nodejs.org.");
            text.AppendLine();
            foreach (Client client in Clients)
            {
                string path = client.ConfigPath();
                string state = IsConnected(client, path) ? "connected" : "not connected";
                text.AppendLine(Capitalize(client.Name) + ": " + state + "  (" + path + ")");
            }
            text.AppendLine();
            text.Append("Connect an app from Tools > MDZip.");
            Show(services, text.ToString(), OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK);
        }

        private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);

        private static bool IsConnected(Client client, string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                string text = File.ReadAllText(path);
                if (client.Format == Format.CodexToml)
                    return Regex.IsMatch(text, @"^\s*\[mcp_servers\." + ServerName + @"\]", RegexOptions.Multiline);
                JObject config = JObject.Parse(text);
                string key = client.Format == Format.VisualStudio ? "servers" : "mcpServers";
                return config[key] is JObject servers && servers[ServerName] != null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                return false;
            }
        }

        private static string ServerVersion()
        {
            // Written by webview/scripts/copy-mcp.cjs next to the server.
            try { return File.ReadAllText(Path.Combine(Path.GetDirectoryName(ExtensionServer), "VERSION")).Trim(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; }
        }

        // ---------- Config formats ----------

        private static JArray Args() => new JArray(InstalledServer, "--max-file-mb", MaxFileMb);

        internal static JObject Entry(Format format, string node)
        {
            switch (format)
            {
                case Format.CopilotCli:
                    return new JObject { ["type"] = "local", ["command"] = node, ["args"] = Args(), ["tools"] = new JArray("*") };
                default:
                    return new JObject { ["type"] = "stdio", ["command"] = node, ["args"] = Args() };
            }
        }

        private static string Snippet(Format format, string node)
        {
            if (format == Format.CodexToml) return CodexBlock(node);
            return Json(Entry(format, node));
        }

        /// <summary>The config text with the MDZip server added or replaced. Throws JsonException for JSON that doesn't parse.</summary>
        internal static string Upsert(Format format, string existing, string node, out bool replacing)
        {
            if (format == Format.CodexToml)
            {
                string without = RemoveCodexTables(existing, out replacing).TrimEnd();
                return (without.Length == 0 ? "" : without + "\n\n") + CodexBlock(node) + "\n";
            }
            JObject config = string.IsNullOrWhiteSpace(existing) ? new JObject() : ParseExactly(existing);
            string key = format == Format.VisualStudio ? "servers" : "mcpServers";
            if (!(config[key] is JObject servers))
            {
                servers = new JObject();
                config[key] = servers;
            }
            replacing = servers[ServerName] != null;
            servers[ServerName] = Entry(format, node);
            return Json(config) + Environment.NewLine;
        }

        // Not JToken.ToString(Formatting): that overload is new in Newtonsoft.Json 13.0.4, and Visual Studio decides which version we get.
        private static string Json(JObject value) => JsonConvert.SerializeObject(value, Formatting.Indented);

        // JObject.Parse would rewrite the app's own dates and round its long decimals.
        private static JObject ParseExactly(string json)
        {
            using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Decimal })
            {
                JObject config = JObject.Load(reader);
                while (reader.Read())
                    if (reader.TokenType != JsonToken.Comment) throw new JsonReaderException("There is extra text after the end of the JSON.");
                return config;
            }
        }

        private static string CodexBlock(string node)
        {
            string args = string.Join(", ", Args().Select(a => JsonConvert.ToString((string)a)));
            return "[mcp_servers." + ServerName + "]\ncommand = " + JsonConvert.ToString(node) + "\nargs = [" + args + "]";
        }

        // Drops [mcp_servers.MDZip] and its sub-tables, keeping everything else as it was.
        private static string RemoveCodexTables(string text, out bool removedAny)
        {
            removedAny = false;
            string target = "mcp_servers." + ServerName;
            var kept = new List<string>();
            bool removing = false;
            foreach (string line in text.Split('\n'))
            {
                // Both [table] and [[array of tables]] end the table before them.
                Match table = Regex.Match(line.TrimEnd('\r'), @"^\s*\[\[?\s*([^\[\]].*?)\s*\]\]?\s*(?:#.*)?$");
                if (table.Success)
                {
                    string name = table.Groups[1].Value.Replace("\"" + ServerName + "\"", ServerName);
                    removing = name == target || name.StartsWith(target + ".", StringComparison.Ordinal);
                    if (removing) removedAny = true;
                }
                if (!removing) kept.Add(line);
            }
            return string.Join("\n", kept);
        }

        // ---------- Server copy and Node.js ----------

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
        internal static string FindNode()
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
