using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using SolutionEvents = Microsoft.VisualStudio.Shell.Events.SolutionEvents;
using Microsoft.VisualStudio.Shell.Interop;
using Newtonsoft.Json.Linq;
using Microsoft.VisualStudio.Threading;
using Task = System.Threading.Tasks.Task;
using TaskScheduler = System.Threading.Tasks.TaskScheduler;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// View > Other Windows > MDZip Search (also Tools > MDZip > Search MDZip
    /// Archives): finds text in the Markdown of every .mdz in the solution's
    /// folder, a folder you pick, or one archive, and lists the matches by
    /// archive and document. Visual Studio's own Find in Files can't look
    /// inside archives. A result opens its archive in the MDZip editor at the
    /// last heading above the match (the editor has no "go to line").
    /// </summary>
    [Guid("9a3f6c12-4e8b-4d75-a1c0-2b7e5f9d8c34")]
    public sealed class SearchToolWindow : ToolWindowPane
    {
        public SearchToolWindow() : base(null)
        {
            Caption = "MDZip Search";
            BitmapImageMoniker = KnownMonikers.Search;
            Content = new SearchControl();
        }

        internal SearchControl Control => (SearchControl)Content;

        /// <summary>Shows the window, searching <paramref name="archive"/> only when given.</summary>
        public static void ShowFor(MdzipPackage package, string archive)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            package.RunReported("open MDZip Search", async () =>
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                var window = await package.FindToolWindowAsync(typeof(SearchToolWindow), 0, true, package.DisposalToken) as SearchToolWindow;
                if (window?.Frame is IVsWindowFrame frame)
                {
                    frame.Show();
                    window.Control.Prepare(package, archive);
                }
            });
        }
    }

    internal sealed class SearchControl : DockPanel
    {
        private const int MaxArchives = 1000;
        private const int MaxResults = 2000;
        private const int MaxPerArchive = 200;

        private enum Scope { Solution, Folder, Archive }

        private readonly TextBox query = new TextBox();
        private readonly CheckBox matchCase = new CheckBox();
        private readonly CheckBox useRegex = new CheckBox();
        private readonly Button searchButton = new Button();
        private readonly Button cancelButton = new Button();
        private readonly ComboBox scopeBox = new ComboBox();
        private readonly TextBlock status = new TextBlock();
        private readonly TreeView results = new TreeView();
        private MdzipPackage package;
        private string folder;
        private string archive;
        private CancellationTokenSource running;

        public SearchControl()
        {
            SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

            var row = new DockPanel { Margin = new Thickness(6, 6, 6, 3) };
            searchButton.Content = "Search";
            searchButton.MinWidth = 70;
            searchButton.Margin = new Thickness(4, 0, 0, 0);
            searchButton.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
            searchButton.Click += (s, e) => Run();
            cancelButton.Content = "Stop";
            cancelButton.MinWidth = 60;
            cancelButton.Margin = new Thickness(4, 0, 0, 0);
            cancelButton.Visibility = Visibility.Collapsed;
            cancelButton.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
            cancelButton.Click += (s, e) => running?.Cancel();
            foreach (UIElement element in new UIElement[] { cancelButton, searchButton })
            {
                DockPanel.SetDock(element, Dock.Right);
                row.Children.Add(element);
            }
            query.Padding = new Thickness(2);
            query.ToolTip = "Text to find in the Markdown documents of .mdz archives. Enter searches.";
            query.SetResourceReference(StyleProperty, VsResourceKeys.TextBoxStyleKey);
            query.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { Run(); e.Handled = true; }
                else if (e.Key == Key.Escape) { running?.Cancel(); e.Handled = true; }
            };
            row.Children.Add(query);
            SetDock(row, Dock.Top);
            Children.Add(row);

            var scopeRow = new DockPanel { Margin = new Thickness(6, 0, 6, 3) };
            var label = new TextBlock { Text = "Look in:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            label.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            DockPanel.SetDock(label, Dock.Left);
            scopeRow.Children.Add(label);
            scopeBox.SetResourceReference(StyleProperty, VsResourceKeys.ComboBoxStyleKey);
            scopeBox.SelectionChanged += OnScopeChanged;
            scopeRow.Children.Add(scopeBox);
            SetDock(scopeRow, Dock.Top);
            Children.Add(scopeRow);

            var optionsRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 2, 6, 3) };
            foreach ((CheckBox box, string text) in new[] { (matchCase, "Match case"), (useRegex, "Use regular expressions") })
            {
                box.Content = text;
                box.Margin = new Thickness(0, 0, 14, 0);
                box.SetResourceReference(StyleProperty, VsResourceKeys.CheckBoxStyleKey);
                optionsRow.Children.Add(box);
            }
            SetDock(optionsRow, Dock.Top);
            Children.Add(optionsRow);

            status.Margin = new Thickness(8, 2, 8, 4);
            status.TextWrapping = TextWrapping.Wrap;
            status.Opacity = 0.85;
            status.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            SetDock(status, Dock.Top);
            Children.Add(status);

            results.BorderThickness = new Thickness(0);
            results.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            results.SetResourceReference(StyleProperty, VsResourceKeys.ThemedDialogTreeViewStyleKey);
            results.MouseDoubleClick += (s, e) => { if (OpenSelected()) e.Handled = true; };
            results.KeyDown += (s, e) => { if (e.Key == Key.Enter && OpenSelected()) e.Handled = true; };
            Children.Add(results);

            FillScopes();
            // Visual Studio restores this window before it opens the solution or folder.
            scopeBox.DropDownOpened += (s, e) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                archive = ContentsService.Instance?.Active?.FilePath ?? archive;
                FillScopes();
            };
            SolutionEvents.OnAfterOpenSolution += (s, e) => RefreshScopesSoon();
            SolutionEvents.OnAfterCloseSolution += (s, e) => RefreshScopesSoon();
            SolutionEvents.OnAfterOpenFolder += (s, e) => RefreshScopesSoon();
            SolutionEvents.OnAfterCloseFolder += (s, e) => RefreshScopesSoon();
        }

        private void RefreshScopesSoon()
        {
#pragma warning disable VSTHRD001, VSTHRD110 // waits for idle so the new folder is in place; nothing depends on it
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() => FillScopes()));
#pragma warning restore VSTHRD001, VSTHRD110
        }

        public void Prepare(MdzipPackage owner, string onlyArchive)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            package = owner;
            archive = onlyArchive ?? ContentsService.Instance?.Active?.FilePath ?? archive;
            // "Search MDZip Archives" means all of them, even after a search of just one.
            bool wasArchive = (scopeBox.SelectedItem as ScopeItem)?.Scope == Scope.Archive;
            FillScopes(onlyArchive != null ? Scope.Archive : wasArchive ? Scope.Solution : (Scope?)null);
            query.Focus();
            query.SelectAll();
        }

        // ---------- Scope ----------

        private sealed class ScopeItem
        {
            public Scope Scope;
            public string Label;
            public override string ToString() => Label;
        }

        private bool fillingScopes;

        private void FillScopes(Scope? select = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Scope current = select ?? (scopeBox.SelectedItem as ScopeItem)?.Scope ?? Scope.Solution;
            string solutionDir = SolutionFolder();
            if (archive == null) archive = ContentsService.Instance?.Active?.FilePath;
            var items = new List<ScopeItem>
            {
                new ScopeItem { Scope = Scope.Solution, Label = solutionDir != null ? "Solution folder (" + solutionDir + ")" : "Solution folder (no solution or folder open)" },
                new ScopeItem { Scope = Scope.Folder, Label = folder != null ? "Folder: " + folder : "Choose a folder..." },
            };
            if (archive != null) items.Add(new ScopeItem { Scope = Scope.Archive, Label = "This archive: " + Path.GetFileName(archive) });
            fillingScopes = true;
            try
            {
                scopeBox.ItemsSource = items;
                scopeBox.SelectedItem = items.FirstOrDefault(i => i.Scope == current) ?? items[0];
            }
            finally { fillingScopes = false; }
        }

        private void OnScopeChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (fillingScopes || !(scopeBox.SelectedItem is ScopeItem item) || item.Scope != Scope.Folder) return;
            if (folder == null || e.RemovedItems.Count > 0) PickFolder();
        }

        private bool PickFolder()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog { Description = "Search the .mdz files in this folder and the folders in it:", SelectedPath = folder ?? SolutionFolder() ?? "" })
            {
                if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) folder = dialog.SelectedPath;
            }
            FillScopes(folder != null ? Scope.Folder : Scope.Solution);
            return folder != null;
        }

        internal static string SolutionFolder()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // Also the folder itself when Visual Studio has a folder open instead of a solution.
            if (Package.GetGlobalService(typeof(SVsSolution)) is IVsSolution solution
                && solution.GetSolutionInfo(out string dir, out _, out _) == 0 && !string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                return dir.TrimEnd('\\');
            return null;
        }

        // ---------- Running ----------

        private void Run()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (package == null) package = MdzipPackage.Instance;
            Regex pattern;
            try { pattern = ArchiveSearch.BuildPattern(query.Text, matchCase.IsChecked == true, useRegex.IsChecked == true); }
            catch (ArgumentException ex)
            {
                status.Text = ex.Message;
                return;
            }

            var scope = (scopeBox.SelectedItem as ScopeItem)?.Scope ?? Scope.Solution;
            string root = null;
            if (scope == Scope.Solution)
            {
                root = SolutionFolder();
                if (root == null)
                {
                    status.Text = "Open a solution or folder, or choose a folder to look in.";
                    return;
                }
            }
            else if (scope == Scope.Folder)
            {
                if (folder == null && !PickFolder()) return;
                root = folder;
            }
            else if (archive == null || !File.Exists(archive))
            {
                status.Text = "That archive isn't there any more.";
                return;
            }

            running?.Cancel();
            var cts = new CancellationTokenSource();
            running = cts;
            results.Items.Clear();
            status.Text = scope == Scope.Archive ? "Searching..." : "Finding archives...";
            searchButton.Visibility = Visibility.Collapsed;
            cancelButton.Visibility = Visibility.Visible;
            string only = scope == Scope.Archive ? archive : null;
            bool anyDirty = ContentsService.Instance?.Panes.Any(p => p.IsDirty) == true;
            _ = package.JoinableTaskFactory.RunAsync(() => SearchAsync(pattern, root, only, anyDirty, cts));
        }

        private async Task SearchAsync(Regex pattern, string root, string only, bool anyDirty, CancellationTokenSource cts)
        {
            CancellationToken cancel = cts.Token;
            int total = 0, archivesWithMatches = 0, searched = 0, problems = 0;
            bool archivesTruncated = false, resultsTruncated = false;
            try
            {
                await TaskScheduler.Default;
                List<string> archives = only != null
                    ? new List<string> { only }
                    : ArchiveSearch.FindArchives(new[] { root }, MaxArchives, cancel, out archivesTruncated);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(cancel);
                if (archives.Count == 0)
                {
                    status.Text = "No .mdz files in " + root + ".";
                    return;
                }
                status.Text = "Searching " + archives.Count + " archive" + (archives.Count == 1 ? "" : "s") + "...";

                // A few archives at a time; results show as each one finishes, in order.
                const int Batch = 4;
                for (int i = 0; i < archives.Count && !resultsTruncated; i += Batch)
                {
                    cancel.ThrowIfCancellationRequested();
                    int room = MaxResults - total;
                    await TaskScheduler.Default;
                    var batch = archives.Skip(i).Take(Batch)
                        .Select(a => Task.Run(() => ArchiveSearch.SearchArchive(a, pattern, Math.Min(only != null ? MaxResults : MaxPerArchive, room), cancel), cancel))
                        .ToArray();
                    ArchiveSearch.ArchiveResult[] done = await Task.WhenAll(batch);
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(cancel);
                    foreach (ArchiveSearch.ArchiveResult result in done)
                    {
                        searched++;
                        if (result.Problem != null) problems++;
                        if (result.Matches.Count == 0 && result.Problem == null) continue;
                        int keep = Math.Min(result.Matches.Count, MaxResults - total);
                        if (keep < result.Matches.Count || (only != null && result.Truncated)) resultsTruncated = true;
                        result.Matches.RemoveRange(keep, result.Matches.Count - keep);
                        total += keep;
                        if (keep > 0) archivesWithMatches++;
                        results.Items.Add(ArchiveItem(result));
                        if (total >= MaxResults) { resultsTruncated = true; break; }
                    }
                    status.Text = "Searching... " + searched + " of " + archives.Count + " archives, " + total + " match" + (total == 1 ? "" : "es") + " so far.";
                }

                var summary = total == 0 ? "No matches" : total + " match" + (total == 1 ? "" : "es") + " in " + archivesWithMatches + " archive" + (archivesWithMatches == 1 ? "" : "s");
                summary += only != null ? "." : ", " + searched + " archive" + (searched == 1 ? "" : "s") + " searched.";
                if (resultsTruncated) summary += " Showing the first " + total + "; narrow the search to see the rest.";
                if (archivesTruncated) summary += " Only the first " + MaxArchives + " archives were searched; choose a smaller folder.";
                if (problems > 0) summary += " " + problems + " archive" + (problems == 1 ? "" : "s") + " had problems (shown in the list).";
                if (anyDirty) summary += " Open files with unsaved changes were searched as last saved.";
                status.Text = summary;
            }
            catch (OperationCanceledException)
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                status.Text = "Stopped. " + total + " match" + (total == 1 ? "" : "es") + " in " + searched + " archive" + (searched == 1 ? "" : "s") + " searched.";
            }
            catch (Exception ex)
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                status.Text = "The search failed: " + ex.Message;
            }
            finally
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (running == cts)
                {
                    running = null;
                    searchButton.Visibility = Visibility.Visible;
                    cancelButton.Visibility = Visibility.Collapsed;
                }
            }
        }

        // ---------- Results ----------

        private sealed class Target
        {
            public string Archive;
            public string Path;
            public int Line;
        }

        private TreeViewItem ArchiveItem(ArchiveSearch.ArchiveResult result)
        {
            var item = Item(KnownMonikers.Package, Path.GetFileName(result.Archive), result.Matches.Count > 0 ? result.Matches.Count.ToString() : null, new Target { Archive = result.Archive });
            item.ToolTip = result.Archive;
            item.IsExpanded = true;
            if (result.Problem != null)
            {
                var problem = Item(KnownMonikers.StatusWarning, result.Problem, null, null);
                item.Items.Add(problem);
            }
            foreach (IGrouping<string, ArchiveSearch.Match> doc in result.Matches.GroupBy(m => m.Path))
            {
                var docItem = Item(KnownMonikers.MarkdownFile, doc.Key, doc.Count().ToString(), new Target { Archive = result.Archive, Path = doc.Key });
                docItem.IsExpanded = true;
                foreach (ArchiveSearch.Match match in doc) docItem.Items.Add(MatchItem(result.Archive, match));
                item.Items.Add(docItem);
            }
            return item;
        }

        private TreeViewItem Item(Microsoft.VisualStudio.Imaging.Interop.ImageMoniker moniker, string text, string count, Target target)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new CrispImage { Moniker = moniker, Width = 16, Height = 16, Margin = new Thickness(0, 0, 5, 0) });
            panel.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            if (count != null) panel.Children.Add(new TextBlock { Text = "  " + count, Opacity = 0.65, VerticalAlignment = VerticalAlignment.Center });
            var item = new TreeViewItem { Header = panel, Tag = target };
            TreeTheme.Apply(item);
            return item;
        }

        private TreeViewItem MatchItem(string archivePath, ArchiveSearch.Match match)
        {
            var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            var lineNumber = new Run(match.Line + ": ");
            lineNumber.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.SystemGrayTextBrushKey);
            text.Inlines.Add(lineNumber);
            string snippet = match.Snippet.Length == 0 ? " " : match.Snippet;
            if (match.SnippetStart >= 0 && match.SnippetLength > 0)
            {
                text.Inlines.Add(new Run(snippet.Substring(0, match.SnippetStart)));
                var hit = new Run(snippet.Substring(match.SnippetStart, match.SnippetLength)) { FontWeight = FontWeights.Bold };
                hit.SetResourceReference(TextElement.BackgroundProperty, EnvironmentColors.SystemHighlightBrushKey);
                hit.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.SystemHighlightTextBrushKey);
                text.Inlines.Add(hit);
                text.Inlines.Add(new Run(snippet.Substring(match.SnippetStart + match.SnippetLength)));
            }
            else text.Inlines.Add(new Run(snippet));
            var item = new TreeViewItem { Header = text, Tag = new Target { Archive = archivePath, Path = match.Path, Line = match.Line } };
            item.ToolTip = match.Path + ", line " + match.Line + ", column " + match.Column;
            TreeTheme.Apply(item);
            return item;
        }

        private bool OpenSelected()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!((results.SelectedItem as TreeViewItem)?.Tag is Target target) || target.Archive == null) return false;
            if (package == null) package = MdzipPackage.Instance;
            try
            {
                VsShellUtilities.OpenDocument(package, target.Archive);
            }
            catch (Exception ex)
            {
                status.Text = "Couldn't open " + target.Archive + ": " + ex.Message;
                return true;
            }
            if (target.Path != null) ShowInEditor(target, 0);
            return true;
        }

        // The editor normally exists as soon as OpenDocument returns; if not, try again shortly.
        private void ShowInEditor(Target target, int attempt)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            MdzEditorPane pane = ContentsService.Instance?.FindPane(target.Archive);
            if (pane != null)
            {
                pane.Activate();
                pane.Act(new JObject { ["action"] = "open", ["path"] = target.Path, ["line"] = target.Line });
                return;
            }
            if (attempt >= 10) return;
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            timer.Tick += (s, e) => { ThreadHelper.ThrowIfNotOnUIThread(); timer.Stop(); ShowInEditor(target, attempt + 1); };
            timer.Start();
        }
    }
}
