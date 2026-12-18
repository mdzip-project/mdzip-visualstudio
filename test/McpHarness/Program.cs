using System;
using MDZip.VisualStudio;
using Newtonsoft.Json;

/// <summary>
/// Checks that Tools > MDZip > Connect adds or replaces only the MDZip server
/// in an AI app's settings text. Touches no real settings file.
/// </summary>
static class Program
{
    private static int failed;
    private const string Node = @"C:\Program Files\nodejs\node.exe";

    static int Main()
    {
        foreach (McpSetup.Client client in McpSetup.Clients)
        {
            string first = McpSetup.Upsert(client.Format, "", Node, out bool replacing);
            Check(client.Name + ": adds to an empty file", !replacing && first.Contains("MDZip") && first.Contains("1024"));
            string again = McpSetup.Upsert(client.Format, first, Node, out replacing);
            Check(client.Name + ": replacing gives the same file", replacing && again == first);
        }

        string json = "{\"started\":\"2026-12-17T20:30:00.000Z\",\"cost\":0.12345678901234567890,\"mcpServers\":{\"other\":{\"command\":\"x\"},\"MDZip\":{\"command\":\"old\"}},\"projects\":{\"F:/a\":{\"mcpServers\":{}}}}";
        string updated = McpSetup.Upsert(McpSetup.Format.McpServers, json, Node, out bool replaced);
        Check("JSON: replaces MDZip", replaced && !updated.Contains("\"old\""));
        Check("JSON: keeps the other server and settings", updated.Contains("\"other\"") && updated.Contains("\"F:/a\""));
        Check("JSON: keeps dates as written", updated.Contains("\"2026-12-17T20:30:00.000Z\""));
        Check("JSON: keeps long decimals", updated.Contains("0.12345678901234567890"));
        Throws("JSON: refuses a broken file", "{\"mcpServers\":");
        Throws("JSON: refuses extra text", "{} {}");

        string toml = "model = \"m\"\n\n[mcp_servers.\"MDZip\"]\ncommand = \"old\"\nargs = [\n  \"a\",\n]\n\n[mcp_servers.MDZip.env]\nA = \"old\"\n\n[[hooks]]\nname = \"keep1\"\n\n[projects.'C:\\x[1]']\ntrust = \"keep2\"\n\n[mcp_servers.MDZipOther]\ncommand = \"keep3\"\n";
        updated = McpSetup.Upsert(McpSetup.Format.CodexToml, toml, Node, out replaced);
        Check("TOML: replaces MDZip and its sub-tables", replaced && !updated.Contains("old"));
        Check("TOML: keeps everything else", updated.StartsWith("model = \"m\"") && updated.Contains("[[hooks]]\nname = \"keep1\"") && updated.Contains("[projects.'C:\\x[1]']\ntrust = \"keep2\"") && updated.Contains("[mcp_servers.MDZipOther]\ncommand = \"keep3\""));
        Check("TOML: one MDZip table", updated.Split(new[] { "[mcp_servers.MDZip]" }, StringSplitOptions.None).Length == 2);

        Console.WriteLine(failed == 0 ? "all passed" : failed + " failed");
        return failed;
    }

    static void Throws(string what, string json)
    {
        bool threw = false;
        try { McpSetup.Upsert(McpSetup.Format.McpServers, json, Node, out _); }
        catch (JsonException) { threw = true; }
        Check(what, threw);
    }

    static void Check(string what, bool ok)
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + what);
        if (!ok) failed++;
    }
}
