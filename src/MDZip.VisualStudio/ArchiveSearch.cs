using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// Finds text in the Markdown documents of .mdz archives, for the MDZip
    /// Search tool window (SearchToolWindow.cs). Archives are read from disk as
    /// they are (an open archive's unsaved edits aren't included), one at a
    /// time per call, with nothing extracted, cached or indexed.
    ///
    /// The limits match the MDZip MCP server's: an archive of up to 1 GB, and
    /// a document is read only up to a cap, however big its header claims it
    /// is, so a damaged or hostile archive can't exhaust memory. No Visual
    /// Studio types here, so it can be tested on its own.
    /// </summary>
    public static class ArchiveSearch
    {
        public const long MaxArchiveBytes = 1024L * 1024 * 1024;
        public const int MaxDocumentBytes = 64 * 1024 * 1024;
        private const int SnippetLength = 240;

        private static readonly HashSet<string> SkippedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".vs", ".hg", ".svn", "node_modules", "bin", "obj", "packages", ".idea",
        };

        public sealed class Match
        {
            /// <summary>The document's path inside the archive.</summary>
            public string Path;
            /// <summary>1-based.</summary>
            public int Line;
            /// <summary>1-based, in the line.</summary>
            public int Column;
            /// <summary>The line, trimmed and cut to 240 characters.</summary>
            public string Snippet;
            /// <summary>Where the match is in <see cref="Snippet"/>, for highlighting; -1 when it was cut off.</summary>
            public int SnippetStart;
            public int SnippetLength;
        }

        public sealed class ArchiveResult
        {
            public string Archive;
            public readonly List<Match> Matches = new List<Match>();
            /// <summary>Why the archive couldn't be searched, or a document skipped; null when all went well.</summary>
            public string Problem;
            /// <summary>More matches than the limit: the rest weren't kept.</summary>
            public bool Truncated;
        }

        /// <summary>The pattern for a query, or throws ArgumentException for a regular expression that doesn't parse.</summary>
        public static Regex BuildPattern(string query, bool caseSensitive, bool regex)
        {
            if (string.IsNullOrEmpty(query)) throw new ArgumentException("Enter something to search for.");
            var options = RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
            return new Regex(regex ? query : Regex.Escape(query), options, TimeSpan.FromSeconds(1));
        }

        /// <summary>The .mdz files under the folders, skipping build output and tool folders, up to <paramref name="max"/>.</summary>
        public static List<string> FindArchives(IEnumerable<string> roots, int max, CancellationToken cancel, out bool truncated)
        {
            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            truncated = false;
            var pending = new Stack<string>(roots.Where(Directory.Exists).Select(Path.GetFullPath).Reverse());
            while (pending.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                string dir = pending.Pop();
                if (!seen.Add(dir)) continue;
                try
                {
                    foreach (string file in Directory.EnumerateFiles(dir, "*.mdz").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    {
                        if (found.Count >= max) { truncated = true; return found; }
                        found.Add(file);
                    }
                    var subdirs = Directory.EnumerateDirectories(dir)
                        .Where(d =>
                        {
                            string name = Path.GetFileName(d);
                            if (SkippedFolders.Contains(name)) return false;
                            // Junctions and links could loop.
                            try { return (new DirectoryInfo(d).Attributes & FileAttributes.ReparsePoint) == 0; }
                            catch (IOException) { return false; }
                        })
                        .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase);
                    foreach (string sub in subdirs) pending.Push(sub);
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }
            return found;
        }

        private static bool IsMarkdown(string path) =>
            path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase);

        /// <summary>Searches one archive's Markdown documents, keeping at most <paramref name="maxMatches"/>.</summary>
        public static ArchiveResult SearchArchive(string archive, Regex pattern, int maxMatches, CancellationToken cancel)
        {
            var result = new ArchiveResult { Archive = archive };
            try
            {
                var info = new FileInfo(archive);
                if (info.Length > MaxArchiveBytes)
                {
                    result.Problem = "Skipped: larger than 1 GB.";
                    return result;
                }
                // Unpacked, an archive may be at most 10 times its size (and 10 GB).
                long budget = Math.Min(info.Length * 10 + MaxDocumentBytes, MaxArchiveBytes * 10);
                using (var stream = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    foreach (ZipArchiveEntry entry in zip.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal))
                    {
                        cancel.ThrowIfCancellationRequested();
                        string path = entry.FullName.Replace('\\', '/');
                        if (path.EndsWith("/") || !IsMarkdown(path)) continue;
                        string text = ReadText(entry, ref budget, out string problem);
                        if (text == null)
                        {
                            result.Problem = problem + " (" + path + ")";
                            if (budget <= 0) break;
                            continue;
                        }
                        if (SearchText(path, text, pattern, result, maxMatches, cancel)) break;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (InvalidDataException ex) { result.Problem = "Not a valid .mdz (ZIP) file: " + ex.Message; }
            catch (IOException ex) { result.Problem = ex.Message; }
            catch (UnauthorizedAccessException ex) { result.Problem = ex.Message; }
            return result;
        }

        // Reads at most MaxDocumentBytes, whatever the entry's header says.
        private static string ReadText(ZipArchiveEntry entry, ref long budget, out string problem)
        {
            problem = null;
            if (entry.Length > MaxDocumentBytes)
            {
                problem = "Skipped a document larger than 64 MB";
                return null;
            }
            using (Stream input = entry.Open())
            using (var buffer = new MemoryStream())
            {
                var chunk = new byte[81920];
                int read;
                while ((read = input.Read(chunk, 0, chunk.Length)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    budget -= read;
                    if (buffer.Length > MaxDocumentBytes)
                    {
                        problem = "Skipped a document larger than 64 MB";
                        return null;
                    }
                    if (budget <= 0)
                    {
                        problem = "Stopped: the archive unpacks to far more than its size";
                        return null;
                    }
                }
                byte[] bytes = buffer.ToArray();
                int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
                return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
            }
        }

        /// <summary>Adds the matches in one document. True when the limit was reached.</summary>
        internal static bool SearchText(string path, string text, Regex pattern, ArchiveResult result, int maxMatches, CancellationToken cancel)
        {
            int lineNumber = 0;
            using (var reader = new StringReader(text))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    lineNumber++;
                    if ((lineNumber & 1023) == 0) cancel.ThrowIfCancellationRequested();
                    System.Text.RegularExpressions.Match found;
                    try { found = pattern.Match(line); }
                    catch (RegexMatchTimeoutException) { continue; }
                    // One result per line, at its first match, as VS Code's search lists them.
                    if (!found.Success || (found.Length == 0 && line.Length == 0)) continue;
                    if (result.Matches.Count >= maxMatches)
                    {
                        result.Truncated = true;
                        return true;
                    }
                    result.Matches.Add(MakeMatch(path, lineNumber, line, found.Index, found.Length));
                }
            }
            return false;
        }

        private static Match MakeMatch(string path, int lineNumber, string line, int index, int length)
        {
            // Trim the line, then keep up to 240 characters around the match.
            int lead = line.Length - line.TrimStart().Length;
            string trimmed = line.Trim();
            int at = Math.Max(0, index - lead);
            int from = 0;
            if (trimmed.Length > SnippetLength)
            {
                from = Math.Max(0, Math.Min(at - 40, trimmed.Length - SnippetLength));
                trimmed = trimmed.Substring(from, SnippetLength);
            }
            int start = at - from;
            bool visible = start >= 0 && start < trimmed.Length;
            return new Match
            {
                Path = path,
                Line = lineNumber,
                Column = index + 1,
                Snippet = trimmed,
                SnippetStart = visible ? start : -1,
                SnippetLength = visible ? Math.Min(length, trimmed.Length - start) : 0,
            };
        }
    }
}
