// Runs the MDZip Search tool window's search outside Visual Studio and prints
// what it found, so it can be compared with the MCP server's mdz_search_text.
// Usage: SearchHarness.exe <folder or .mdz> <query> [--case] [--regex]
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using MDZip.VisualStudio;

static class Program
{
    static int Main(string[] args)
    {
        if (args.Length < 2) { Console.Error.WriteLine("Usage: SearchHarness <folder or .mdz> <query> [--case] [--regex]"); return 2; }
        var pattern = ArchiveSearch.BuildPattern(args[1], args.Contains("--case"), args.Contains("--regex"));
        var clock = Stopwatch.StartNew();
        var archives = File.Exists(args[0]) ? new[] { args[0] }.ToList() : ArchiveSearch.FindArchives(new[] { args[0] }, 1000, CancellationToken.None, out _);
        Console.WriteLine($"{archives.Count} archive(s) in {clock.ElapsedMilliseconds} ms");
        int total = 0;
        foreach (string archive in archives)
        {
            var result = ArchiveSearch.SearchArchive(archive, pattern, 200, CancellationToken.None);
            if (result.Matches.Count == 0 && result.Problem == null) continue;
            Console.WriteLine($"{Path.GetFileName(archive)}: {result.Matches.Count}{(result.Truncated ? "+" : "")}{(result.Problem != null ? "  [" + result.Problem + "]" : "")}");
            foreach (var m in result.Matches.Take(3))
                Console.WriteLine($"   {m.Path}:{m.Line}:{m.Column}  {(m.SnippetStart >= 0 ? m.Snippet.Substring(m.SnippetStart, m.SnippetLength) : "?")}  | {m.Snippet.Substring(0, Math.Min(80, m.Snippet.Length))}");
            total += result.Matches.Count;
        }
        Console.WriteLine($"{total} match(es) in {clock.ElapsedMilliseconds} ms, {Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MB peak");
        return 0;
    }
}
