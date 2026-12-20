using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// What the compare and merge commands need from Git for one .mdz file:
    /// its committed version, the versions in a conflict, resolving it, and
    /// setting up the `mdz merge` driver. Runs git.exe in the file's folder.
    /// No Visual Studio types here, so test/GitHarness runs the same code.
    /// </summary>
    internal sealed class GitFile
    {
        /// <summary>The index stages of an unmerged file.</summary>
        public const int Base = 1, Ours = 2, Theirs = 3;
        private const string MergeDriver = "mdz merge %O %A %B --marker-size %L --path %P";

        /// <summary>Visual Studio's own git.exe, used when there's none on PATH.</summary>
        public static string FallbackGit { get; set; }

        private readonly string folder;
        private readonly string name;
        // "./name" is relative to the folder Git runs in, and keeps Git from reading special characters in the name.
        private string Here => "./" + name;

        public string FilePath { get; }

        public GitFile(string path)
        {
            FilePath = Path.GetFullPath(path);
            folder = Path.GetDirectoryName(FilePath);
            name = Path.GetFileName(FilePath);
        }

        /// <summary>A quick look for a .git above the file, so files outside any repository cost nothing.</summary>
        public static bool MayBeInRepository(string path)
        {
            try
            {
                for (string dir = Path.GetDirectoryName(Path.GetFullPath(path)); dir != null; dir = Path.GetDirectoryName(dir))
                    if (Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git"))) return true;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is NotSupportedException || ex is UnauthorizedAccessException) { }
            return false;
        }

        // ---------- Reading ----------

        /// <summary>The repository's top folder. Throws, saying so, when the file isn't in one.</summary>
        public async Task<string> GetRootAsync()
        {
            Result result = await GitAsync("rev-parse", "--show-toplevel");
            if (result.Code == 0) return Path.GetFullPath(result.Text.Trim());
            if (result.Error.Contains("not a git repository")) throw new GitException(name + " isn't in a Git repository.");
            throw new GitException(result.Message("git rev-parse"));
        }

        /// <summary>Saves the version in the last commit to <paramref name="target"/>; false when the last commit doesn't have the file.</summary>
        public async Task<bool> SaveCommittedAsync(string target)
        {
            await GetRootAsync();
            if ((await GitAsync("rev-parse", "--verify", "--quiet", "HEAD:" + Here)).Code != 0) return false;
            await SaveBlobAsync("HEAD:" + Here, target);
            return true;
        }

        /// <summary>Saves one side of a conflict to <paramref name="target"/>.</summary>
        public Task SaveStageAsync(int stage, string target) => SaveBlobAsync(":" + stage + ":" + Here, target);

        // `cat-file blob` never runs textconv (repositories with `*.mdz diff=mdz` would get text, not the archive).
        private async Task SaveBlobAsync(string blob, string target)
        {
            (await GitToAsync(target, "cat-file", "blob", blob)).ThrowIfFailed("git cat-file");
            // In a repository that keeps .mdz files in Git LFS, that's only a pointer: the filters fetch the file.
            if (IsLfsPointer(target)) (await GitToAsync(target, "cat-file", "--filters", blob)).ThrowIfFailed("git cat-file");
        }

        private static bool IsLfsPointer(string path)
        {
            if (new FileInfo(path).Length > 1024) return false;
            return File.ReadAllText(path).StartsWith("version https://git-lfs.github.com/", StringComparison.Ordinal);
        }

        /// <summary>The sides Git holds for the file while it's unmerged (1 base, 2 ours, 3 theirs); empty when it isn't.</summary>
        public async Task<HashSet<int>> GetStagesAsync()
        {
            var stages = new HashSet<int>();
            Result result = await GitAsync("ls-files", "-u", "--", Here);
            if (result.Code != 0) return stages;
            foreach (Match match in Regex.Matches(result.Text, @"^\d+ [0-9a-f]+ ([123])\t", RegexOptions.Multiline))
                stages.Add(int.Parse(match.Groups[1].Value));
            return stages;
        }

        /// <summary>The branch being merged into and the one coming in, or null where Git has no name for it.</summary>
        public async Task<(string Ours, string Theirs)> GetBranchNamesAsync()
        {
            async Task<string> Name(params string[] args)
            {
                Result result = await GitAsync(args);
                string value = result.Text.Trim();
                return result.Code != 0 || value.Length == 0 || value == "HEAD" || value == "undefined" ? null : value;
            }
            string theirs = await Name("name-rev", "--name-only", "--exclude=tags/*", "MERGE_HEAD");
            if (theirs != null && theirs.StartsWith("remotes/", StringComparison.Ordinal)) theirs = theirs.Substring("remotes/".Length);
            return (await Name("rev-parse", "--abbrev-ref", "HEAD"), theirs);
        }

        /// <summary>The file is exactly our side: Git couldn't merge it and left it alone.</summary>
        public async Task<bool> IsUntouchedAsync()
        {
            // Both as Git would store them, so line-ending or LFS filters don't matter.
            Result ours = await GitAsync("rev-parse", "--verify", "--quiet", ":" + Ours + ":" + Here);
            Result file = await GitAsync("hash-object", "--", Here);
            return ours.Code == 0 && file.Code == 0 && ours.Text.Trim() == file.Text.Trim();
        }

        // ---------- Resolving ----------

        /// <summary>Marks the file resolved (git add).</summary>
        public async Task MarkResolvedAsync() => (await GitAsync("add", "--", Here)).ThrowIfFailed("git add");

        /// <summary>Takes one side's whole file (or its deletion) and marks the file resolved.</summary>
        public async Task KeepSideAsync(int stage, HashSet<int> stages)
        {
            if (stages.Contains(stage))
            {
                (await GitAsync("checkout", stage == Ours ? "--ours" : "--theirs", "--", Here)).ThrowIfFailed("git checkout");
                await MarkResolvedAsync();
            }
            else
            {
                // That side deleted the file.
                (await GitAsync("rm", "--quiet", "--", Here)).ThrowIfFailed("git rm");
            }
        }

        /// <summary>Throws away the resolutions and merges the file again, with the driver when it's set up.</summary>
        public async Task MergeAgainAsync() => (await GitAsync("checkout", "-m", "--", Here)).ThrowIfFailed("git checkout -m");

        // ---------- The merge driver ----------

        /// <summary>Whether Git merges this file with `mdz merge` in this clone.</summary>
        public async Task<bool> IsDriverSetUpAsync()
        {
            Result attribute = await GitAsync("check-attr", "merge", "--", Here);
            if (attribute.Code != 0 || !Regex.IsMatch(attribute.Text, @": merge: mdz\s*$", RegexOptions.Multiline)) return false;
            Result driver = await GitAsync("config", "--get", "merge.mdz.driver");
            return driver.Code == 0 && driver.Text.Trim().Length > 0;
        }

        /// <summary>Whether the `mdz` Git will run is there and has `merge` (MDZip CLI 2.2 or later).</summary>
        public static async Task<bool> IsCliReadyAsync()
        {
            string mdz = FindOnPath("mdz.exe");
            return mdz != null && (await RunAsync(mdz, Path.GetTempPath(), null, "merge", "--help")).Code == 0;
        }

        /// <summary>
        /// Sets up the driver for the repository: in this clone's Git config, and
        /// merge=mdz for *.mdz in .gitattributes. Returns the .gitattributes path
        /// if it changed (to be committed), else null.
        /// </summary>
        public async Task<string> SetUpDriverAsync()
        {
            string root = await GetRootAsync();
            async Task Config(string key, string value) => (await GitAsync("config", key, value)).ThrowIfFailed("git config");
            await Config("merge.mdz.name", "MDZip archive merge");
            await Config("merge.mdz.driver", MergeDriver);

            string path = Path.Combine(root, ".gitattributes");
            string before = File.Exists(path) ? File.ReadAllText(path) : "";
            string after = AddMergeAttribute(before, out bool addedDiff);
            if (after != before) File.WriteAllText(path, after, new UTF8Encoding(false));
            if (addedDiff && (await GitAsync("config", "--get", "diff.mdz.textconv")).Text.Trim().Length == 0)
            {
                // diff=mdz does nothing useful without it.
                await Config("diff.mdz.textconv", "mdz textconv");
                await Config("diff.mdz.cachetextconv", "true");
            }
            return after != before ? path : null;
        }

        /// <summary>
        /// .gitattributes text with merge=mdz on its *.mdz line, or with that line
        /// added. A line that already says how to merge is left alone.
        /// </summary>
        public static string AddMergeAttribute(string text, out bool addedDiff)
        {
            addedDiff = false;
            string newline = text.Contains("\r\n") ? "\r\n" : "\n";
            List<string> lines = text.Length == 0 ? new List<string>() : text.Replace("\r\n", "\n").Split('\n').ToList();
            int index = lines.FindIndex(line => Regex.IsMatch(line, @"^\s*\*\.mdz(\s|$)"));
            if (index >= 0)
            {
                if (Regex.IsMatch(lines[index], @"\s[-!]?merge(=|\s|$)")) return text;
                lines[index] = lines[index].TrimEnd() + " merge=mdz";
            }
            else
            {
                addedDiff = true;
                if (lines.Count > 0 && lines[lines.Count - 1].Length == 0) lines.RemoveAt(lines.Count - 1);
                lines.Add("*.mdz merge=mdz diff=mdz");
                lines.Add("");
            }
            return string.Join(newline, lines);
        }

        // ---------- Running ----------

        private sealed class Result
        {
            public int Code;
            public string Text = "";
            public string Error = "";

            public string Message(string what) => Error.Trim().Length > 0 ? Error.Trim() : what + " failed (exit code " + Code + ").";

            public void ThrowIfFailed(string what)
            {
                if (Code != 0) throw new GitException(Message(what));
            }
        }

        private Task<Result> GitAsync(params string[] args) => GitToAsync(null, args);

        private Task<Result> GitToAsync(string outputFile, params string[] args)
        {
            string git = FindOnPath("git.exe") ?? (File.Exists(FallbackGit) ? FallbackGit : null);
            if (git == null) throw new GitException("Git isn't installed, or isn't on the PATH.");
            return RunAsync(git, folder, outputFile, args);
        }

        // Only whole paths from PATH: never a git.exe or mdz.exe sitting in the repository being looked at.
        private static string FindOnPath(string exe)
        {
            foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try
                {
                    string dir = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
                    if (dir.Length < 3 || dir[1] != ':' && !dir.StartsWith(@"\\", StringComparison.Ordinal)) continue;
                    string path = Path.Combine(dir, exe);
                    if (File.Exists(path)) return path;
                }
                catch (ArgumentException) { }
            }
            return null;
        }

        // Runs a program off the calling thread; its output goes to a file (bytes as they are) or comes back as text.
        private static Task<Result> RunAsync(string exe, string folder, string outputFile, params string[] args) => Task.Run(async () =>
        {
            var info = new ProcessStartInfo(exe, string.Join(" ", args.Select(Quote)))
            {
                WorkingDirectory = folder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            info.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            // The messages this class looks for are the English ones.
            info.EnvironmentVariables["LC_ALL"] = "C.UTF-8";
            using (Process process = Process.Start(info))
            {
                process.StandardInput.Close();
                Task<string> error = process.StandardError.ReadToEndAsync();
                string text = "";
                if (outputFile != null)
                {
                    using (var file = new FileStream(outputFile, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                        await process.StandardOutput.BaseStream.CopyToAsync(file).ConfigureAwait(false);
                }
                else text = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                var result = new Result { Text = text, Error = await error.ConfigureAwait(false) };
                process.WaitForExit();
                result.Code = process.ExitCode;
                return result;
            }
        });

        // None of the arguments here hold a quote or end in a backslash.
        private static string Quote(string arg) => arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t' }) < 0 ? arg : "\"" + arg + "\"";
    }

    /// <summary>Git said no; the message is fit to show.</summary>
    internal sealed class GitException : Exception
    {
        public GitException(string message) : base(message) { }
    }
}
