using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MDZip.VisualStudio;

/// <summary>
/// Checks GitFile.cs against real repositories with a real merge. Needs git
/// and mdz (MDZip CLI 2.2 or later) on PATH.
/// Usage: GitHarness.exe &lt;empty work folder&gt; &lt;base.mdz&gt; &lt;ours.mdz&gt; &lt;theirs.mdz&gt;
/// </summary>
static class Program
{
    private static int failed;

    static int Main(string[] args)
    {
        RunAsync(Path.GetFullPath(args[0]), args.Skip(1).Select(Path.GetFullPath).ToArray()).GetAwaiter().GetResult();
        Console.WriteLine(failed == 0 ? "all passed" : failed + " failed");
        return failed;
    }

    static async Task RunAsync(string work, string[] versions)
    {
        Attributes();

        string outside = Path.Combine(work, "outside");
        Directory.CreateDirectory(outside);
        File.Copy(versions[0], Path.Combine(outside, "a.mdz"), true);
        Check("outside a repository: no .git above", !GitFile.MayBeInRepository(Path.Combine(outside, "a.mdz")));
        string error = null;
        try { await new GitFile(Path.Combine(outside, "a.mdz")).GetRootAsync(); } catch (GitException ex) { error = ex.Message; }
        Check("outside a repository: says so", error == "a.mdz isn't in a Git repository.");

        // A folder and file name with spaces, brackets and non-ASCII letters.
        string repo = Path.Combine(work, "repo one");
        string folder = Path.Combine(repo, "docs é");
        string path = Path.Combine(folder, "my [guide] ü.mdz");
        string temp = Path.Combine(work, "version.mdz");
        Directory.CreateDirectory(folder);
        Git(repo, "init -q -b main");
        Git(repo, "config user.name Test");
        Git(repo, "config user.email test@example.com");
        File.WriteAllText(Path.Combine(repo, ".gitattributes"), "*.txt text\r\n");
        Git(repo, "add -A");
        Git(repo, "commit -q -m start");
        var file = new GitFile(path);
        File.Copy(versions[0], path);
        Check("in a repository", GitFile.MayBeInRepository(path) && string.Equals(await file.GetRootAsync(), repo, StringComparison.OrdinalIgnoreCase));
        Check("a file that isn't committed", !await file.SaveCommittedAsync(temp));
        Commit(repo, "base");
        Check("the committed version", await file.SaveCommittedAsync(temp) && Same(temp, versions[0]));
        Check("no conflict yet", (await file.GetStagesAsync()).Count == 0);

        // A merge Git can't do on its own.
        Git(repo, "switch -q -c incoming/topic");
        File.Copy(versions[2], path, true);
        Commit(repo, "theirs");
        Git(repo, "switch -q main");
        File.Copy(versions[1], path, true);
        Commit(repo, "ours");
        Check("the committed version follows the branch", await file.SaveCommittedAsync(temp) && Same(temp, versions[1]));
        Git(repo, "merge incoming/topic", true);
        HashSet<int> stages = await file.GetStagesAsync();
        Check("all three sides while unmerged", stages.SetEquals(new[] { 1, 2, 3 }));
        bool sides = true;
        for (int stage = 1; stage <= 3; stage++)
        {
            await file.SaveStageAsync(stage, temp);
            sides &= Same(temp, versions[stage - 1]);
        }
        Check("each side's bytes", sides);
        (string ours, string theirs) = await file.GetBranchNamesAsync();
        Check("branch names: " + ours + ", " + theirs, ours == "main" && theirs == "incoming/topic");
        Check("Git left our version alone", await file.IsUntouchedAsync());
        Check("the driver isn't set up", !await file.IsDriverSetUpAsync());

        await file.KeepSideAsync(GitFile.Theirs, stages);
        Check("take incoming", Same(path, versions[2]) && (await file.GetStagesAsync()).Count == 0);
        Git(repo, "merge --abort");
        Git(repo, "merge incoming/topic", true);

        // Set up the driver, then merge again.
        Check("mdz has merge", await GitFile.IsCliReadyAsync());
        string attributes = await file.SetUpDriverAsync();
        Check(".gitattributes changed", attributes == Path.Combine(repo, ".gitattributes") && File.ReadAllText(attributes) == "*.txt text\r\n*.mdz merge=mdz diff=mdz\r\n");
        Check("the driver is set up", await file.IsDriverSetUpAsync());
        Check("setting it up twice changes nothing", await file.SetUpDriverAsync() == null);
        await file.MergeAgainAsync();
        Check("merged document by document", !await file.IsUntouchedAsync() && (await file.GetStagesAsync()).Count == 3);
        byte[] merged = File.ReadAllBytes(path);
        File.Copy(versions[1], path, true);
        await file.MergeAgainAsync();
        Check("merging again brings the conflicts back", File.ReadAllBytes(path).Length == merged.Length);
        // With diff=mdz set up, versions must still come back as archives, not text.
        await file.SaveStageAsync(GitFile.Base, temp);
        Check("archives, not their text", Same(temp, versions[0]));
        await file.MarkResolvedAsync();
        Check("marked as resolved", (await file.GetStagesAsync()).Count == 0);
        Git(repo, "commit -q -m merged");

        // Deleted on one side.
        Git(repo, "switch -q -c deleted");
        File.Delete(path);
        Commit(repo, "deleted");
        Git(repo, "switch -q main");
        File.Copy(versions[0], path, true);
        Commit(repo, "changed");
        Git(repo, "merge deleted", true);
        stages = await file.GetStagesAsync();
        Check("deleted there, changed here", stages.SetEquals(new[] { 1, 2 }));
        await file.KeepSideAsync(GitFile.Theirs, stages);
        Check("taking the deletion", !File.Exists(path) && (await file.GetStagesAsync()).Count == 0);
    }

    static void Attributes()
    {
        Check("attributes: new file", GitFile.AddMergeAttribute("", out bool diff) == "*.mdz merge=mdz diff=mdz\n" && diff);
        Check("attributes: no newline at the end", GitFile.AddMergeAttribute("*.png binary", out _) == "*.png binary\n*.mdz merge=mdz diff=mdz\n");
        Check("attributes: added to the line", GitFile.AddMergeAttribute("*.mdz diff=mdz \n*.a b\n", out diff) == "*.mdz diff=mdz merge=mdz\n*.a b\n" && !diff);
        foreach (string own in new[] { "*.mdz merge=binary\n", "*.mdz -merge\n", "*.mdz merge=mdz diff=mdz\r\n" })
            Check("attributes: left alone: " + own.Trim(), GitFile.AddMergeAttribute(own, out _) == own);
    }

    static void Commit(string repo, string message)
    {
        Git(repo, "add -A");
        Git(repo, "commit -q -m " + message);
    }

    static void Git(string repo, string args, bool mayFail = false)
    {
        var info = new ProcessStartInfo("git", args) { WorkingDirectory = repo, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        using (Process process = Process.Start(info))
        {
            Task<string> error = process.StandardError.ReadToEndAsync();
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0 && !mayFail) throw new Exception("git " + args + ": " + error.Result);
        }
    }

    static bool Same(string a, string b) => File.ReadAllBytes(a).SequenceEqual(File.ReadAllBytes(b));

    static void Check(string what, bool ok)
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + what);
        if (!ok) failed++;
    }
}
