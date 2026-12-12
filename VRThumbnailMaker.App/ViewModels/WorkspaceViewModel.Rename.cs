using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using VRThumbnailMaker.App.Localization;
using VRThumbnailMaker.App.Thumbnails;

namespace VRThumbnailMaker.App.ViewModels;

public sealed partial class WorkspaceViewModel
{
    internal Func<string, bool>? ConfirmRename { get; set; }
    private FileSystemWatcher? libraryWatcher;
    private readonly SemaphoreSlim renameGate = new(1);
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    private async Task WatchLibraryAsync(string root, bool recursive, CancellationToken token)
    {
        libraryWatcher?.Dispose();
        libraryWatcher = null;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        try
        {
            var watcher = await Task.Run(() =>
            {
                var monitor = new FileSystemWatcher(root) { IncludeSubdirectories = recursive, NotifyFilter = NotifyFilters.FileName };
                monitor.Renamed += (_, change) => dispatcher.InvokeAsync(async () =>
                {
                    await renameGate.WaitAsync();
                    try
                    {
                        if (closed || libraryWatcher != monitor || !VideoExtensions.Contains(Path.GetExtension(change.FullPath)) ||
                            !PathComparer.Equals(Path.GetDirectoryName(change.OldFullPath), Path.GetDirectoryName(change.FullPath))) return;
                        while (!closed && libraryWatcher == monitor && (QueueBusy || CheckingQueue || OutputBusy || PreviewRunning))
                            await Task.Delay(400);
                        if (closed || libraryWatcher != monitor) return;
                        var item = Media.FirstOrDefault(m => m.Path.Equals(change.OldFullPath, StringComparison.Ordinal));
                        if (item is not null && await Task.Run(() => File.Exists(change.FullPath)))
                            await ApplyMediaRenameAsync(item, change.FullPath, external: true);
                    }
                    catch (Exception error) { ReportRenameError(error); }
                    finally { renameGate.Release(); }
                });
                monitor.Error += (_, error) => dispatcher.InvokeAsync(() => AddLog("Error", root, error.GetException().Message));
                try { monitor.EnableRaisingEvents = true; return monitor; }
                catch { monitor.Dispose(); throw; }
            }, token);
            if (token.IsCancellationRequested || closed) watcher.Dispose();
            else libraryWatcher = watcher;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        { AddLog("Error", root, error.Message); }
    }

    internal async Task RenameLibraryVideoAsync(MediaItem item, string stem)
    {
        await renameGate.WaitAsync();
        try
        {
            if (closed || !Media.Contains(item) || item.Sample) return;
            var name = stem + Path.GetExtension(item.Path);
            if (string.IsNullOrWhiteSpace(stem) || stem.EndsWith('.') || stem.EndsWith(' ') ||
                name.Length > 255 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(name.Split('.')[0].TrimEnd(), @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$", RegexOptions.IgnoreCase))
                throw new ArgumentException(UiLanguage.Text("Invalid Windows filename."));
            var target = Path.Combine(Path.GetDirectoryName(item.Path)!, name);
            if (target != item.Path) await ApplyMediaRenameAsync(item, target, external: false);
        }
        catch (Exception error) { ReportRenameError(error); }
        finally { renameGate.Release(); }
    }

    private void ReportRenameError(Exception error)
    {
        AddLog("Error", "Rename", error.Message);
        if (!closed) MessageBox.Show(Application.Current.MainWindow, error.Message, UiLanguage.Text("Rename video and outputs"),
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private sealed record PreparedRename(List<KeyValuePair<string, string>> Files, Func<Task> Update);
    private async Task ApplyMediaRenameAsync(MediaItem item, string target, bool external,
        List<PreparedRename>? batch = null, string? organizerRoot = null, CancellationToken token = default)
    {
        var source = item.Path;
        var jobs = Jobs.Where(job => PathComparer.Equals(job.Source, source)).ToArray();
        var current = item == SelectedMedia ? Correction : videoOptions.GetValueOrDefault(source) ?? FolderCorrection(source) ?? Settings.Vr;
        var moves = new Dictionary<string, string>(PathComparer);
        var templates = new Dictionary<string, OutputOption>(PathComparer);
        var queuedPaths = new Dictionary<QueueOutput, string>();
        var known = savedOutputPaths.GetValueOrDefault(source) ?? [];
        var sourceRenamed = external;
        bool Busy() => QueueBusy || CheckingQueue || OutputBusy || PreviewRunning;
        try
        {
            void Add(string oldPath, string newPath, OutputOption option)
            {
                if (PathComparer.Equals(oldPath, source) || PathComparer.Equals(newPath, target)) return;
                if (moves.TryGetValue(oldPath, out var prior) && !PathComparer.Equals(prior, newPath))
                    throw new IOException(UiLanguage.Text("Conflicting output names") + "\n" + oldPath);
                moves[oldPath] = newPath;
                templates[oldPath] = option;
            }
            for (int i = 0; i < Settings.Outputs.Length; i++)
            {
                var root = organizerRoot ?? libraryRoot;
                var rule = Settings.Rules[i];
                var option = Settings.Outputs[i];
                var oldPath = Settings.ResolveOutput(source, root, rule.Resolve(source, option, current));
                var newPath = Settings.ResolveOutput(target, root, rule.Resolve(target, option, current));
                // A shared output directory can contain a single result for several same-stem sources.
                if (Media.Select(m => m.Path).Concat(Catalog.Files.Select(f => f.Path)).Any(other => !PathComparer.Equals(other, source) && PathComparer.Equals(Path.GetFileNameWithoutExtension(other),
                    Path.GetFileNameWithoutExtension(source)) && PathComparer.Equals(oldPath, Settings.ResolveOutput(other,
                        Catalog.RootFor(other) ?? root, Path.GetFileName(oldPath))))) continue;
                Add(oldPath, newPath, Settings.Outputs[i]);
                foreach (var actual in known)
                    if (NumberedOutput(actual, oldPath, newPath) is { } renamed)
                        Add(actual, renamed, Settings.Outputs[i]);
            }
            foreach (var job in jobs)
                foreach (var output in job.Outputs)
                {
                    if (string.IsNullOrEmpty(output.Pattern)) continue;
                    var rule = new NamingRule { Pattern = output.Pattern };
                    var before = rule.Resolve(source, output.Settings, job.Correction, job.Registered.LocalDateTime);
                    var after = rule.Resolve(target, output.Settings, job.Correction, job.Registered.LocalDateTime);
                    if (!PathComparer.Equals(before, Path.GetFileName(output.Path))) continue;
                    var dest = Path.Combine(Path.GetDirectoryName(output.Path)!, after);
                    queuedPaths[output] = dest;
                    Add(output.Path, dest, output.Settings);
                    if (output.ResultPath is { } actual && NumberedOutput(actual, output.Path, dest) is { } renamed)
                        Add(actual, renamed, output.Settings);
                }
            var files = await Task.Run(() => moves.Where(pair =>
            {
                token.ThrowIfCancellationRequested();
                return pair.Key != pair.Value && File.Exists(pair.Key) &&
                    ThumbnailGenerator.IsExistingOutput(pair.Key, GetThumbnailOptions(templates[pair.Key]));
            }).ToList(), token);
            if (external)
                foreach (var file in files) known.Add(file.Key);
            if (!external) files.Add(new(source, target));
            if (files.Count == 0) return;
            if (Busy()) throw new IOException(UiLanguage.Text("Finish active processing before renaming files."));
            await Task.Run(() =>
            {
                var destinations = new HashSet<string>(PathComparer);
                foreach (var (from, to) in files)
                {
                    token.ThrowIfCancellationRequested();
                    if (!destinations.Add(to) || Directory.Exists(to) || File.Exists(to) && !PathComparer.Equals(from, to))
                        throw new IOException(UiLanguage.Text("Destination already exists") + "\n" + to);
                }
            }, token);
            if (batch is not null)
            {
                batch.Add(new(files, async () => { ApplyOutputPaths(files); await UpdateSourceAsync(); }));
                return;
            }
            if (closed || !Media.Contains(item)) return;
            var title = UiLanguage.Text("Rename video and outputs");
            var message = (external ? UiLanguage.Text("Rename matching outputs for the renamed video?") : title) +
                "\n\n" + string.Join("\n\n", files.Select(p => p.Key + "\n → " + p.Value));
            if (ConfirmRename?.Invoke(message) != true) return;
            if (Busy()) throw new IOException(UiLanguage.Text("Finish active processing before renaming files."));
            await Task.Run(() => MoveRenameGroup(files));
            sourceRenamed = true;
            ApplyOutputPaths(files);
        }
        finally
        {
            if (sourceRenamed) await UpdateSourceAsync();
        }

        void ApplyOutputPaths(List<KeyValuePair<string, string>> files)
        {
            foreach (var (from, to) in files)
            {
                if (from == source) continue;
                known.Remove(from);
                known.Add(to);
                foreach (var output in jobs.SelectMany(job => job.Outputs))
                    if (PathComparer.Equals(output.ResultPath, from)) output.ResultPath = to;
            }
            foreach (var (output, path) in queuedPaths) output.SetPath(path);
        }
        async Task UpdateSourceAsync()
        {
            if (savedOutputPaths.Remove(source) || known.Count > 0) savedOutputPaths[target] = known;
            if (videoOptions.Remove(source, out var options)) videoOptions[target] = options;
            foreach (var job in jobs) job.RenameSource(target);
            foreach (var (output, path) in queuedPaths)
                if (output.ResultPath is null && output.Finished is null) output.SetPath(path);
            foreach (var key in snapshots.Keys.Where(k => PathComparer.Equals(k.Path, source)).ToArray())
                if (snapshots.Remove(key, out var snapshot)) snapshots[(target, key.Type)] = snapshot;
            var selected = SelectedMedia;
            var updated = new MediaItem(target, item.Details) { Identity = item.Identity, Thumbnail = item.Thumbnail };
            if (Media.Contains(item))
            {
                Media = Media.Select(m => ReferenceEquals(m, item) ? updated : m).ToArray();
                MediaView = CreateMediaView();
                SelectedMedia = selected == item ? updated : selected;
                await ReadFileDetailsAsync([updated], libraryRoot!, Settings.Copy(), CancellationToken.None);
                RefreshExistingOutputs();
            }
            if (jobs.Length > 0) await SaveQueueAsync();
            Catalog.TrackRename(source, target);
        }
    }

    private static string? NumberedOutput(string actual, string planned, string target)
    {
        if (PathComparer.Equals(actual, planned)) return target;
        if (!PathComparer.Equals(Path.GetDirectoryName(actual), Path.GetDirectoryName(planned)) ||
            !PathComparer.Equals(Path.GetExtension(actual), Path.GetExtension(planned))) return null;
        var stem = Path.GetFileNameWithoutExtension(planned);
        var result = Path.GetFileNameWithoutExtension(actual);
        if (!result.StartsWith(stem, StringComparison.OrdinalIgnoreCase) || !Regex.IsMatch(result[stem.Length..], @"^ \([1-9]\d*\)$")) return null;
        return Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target) + result[stem.Length..] + Path.GetExtension(target));
    }

    internal static void MoveRenameGroup(IReadOnlyList<KeyValuePair<string, string>> files,
        CancellationToken token = default, IProgress<int>? progress = null)
    {
        var completed = new Stack<KeyValuePair<string, string>>();
        try
        {
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                File.Move(file.Key, file.Value);
                completed.Push(file);
                progress?.Report(completed.Count);
            }
            token.ThrowIfCancellationRequested();
        }
        catch (Exception original)
        {
            List<Exception> errors = [original];
            foreach (var file in completed)
            {
                try { File.Move(file.Value, file.Key); }
                catch (Exception rollback) { errors.Add(new IOException(file.Value, rollback)); }
            }
            if (errors.Count > 1) throw new AggregateException(errors);
            throw;
        }
    }
}
