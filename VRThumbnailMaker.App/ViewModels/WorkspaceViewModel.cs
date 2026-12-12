using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace VRThumbnailMaker.App.ViewModels;

public sealed partial class WorkspaceViewModel : ObservableObject
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".wmv", ".ts", ".m2ts", ".mpg", ".mpeg" };
    private readonly Dictionary<string, VrOptions> videoOptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, VrOptions> folderOptions = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? scanCancellation;
    private string? libraryRoot;

    public ObservableCollection<LibraryFolder> Folders { get; } = [];
    public IReadOnlyList<MediaItem> Media { get; private set; }
    public ObservableCollection<QueueItem> Jobs { get; } = [];
    public ObservableCollection<LogEntry> Logs { get; } = [];
    [ObservableProperty] private ICollectionView mediaView;
    public ICollectionView LogView { get; }
    public string[] Filters { get; } = ["All videos", "Has output", "No output"];
    public string[] Levels { get; } = ["All levels", "Info", "Error"];
    public string[] Scopes { get; } = ["This video", "Selected videos", "This folder", "Queued videos", "Global defaults"];
    public string[] Eyes => VrOptions.Eyes;
    public string[] Projections => VrOptions.Projections;

    [ObservableProperty] private UserSettings settings;
    public VrOptions Correction { get; } = new();
    [ObservableProperty] private string pathEntry = "";
    [ObservableProperty] private string query = "";
    [ObservableProperty] private string filter = "All videos";
    [ObservableProperty] private string logQuery = "";
    [ObservableProperty] private string level = "All levels";
    [ObservableProperty] private string scope = "This video";
    [ObservableProperty] private string status = "Choose a folder or enter a local or UNC path";
    [ObservableProperty] private MediaItem? selectedMedia;
    [ObservableProperty] private QueueItem? selectedJob;
    [ObservableProperty] private LogEntry? selectedLog;
    [ObservableProperty] private int tab;
    [ObservableProperty] private int outputTab;
    [ObservableProperty] private string plannedName = "";
    [ObservableProperty] private string plannedPath = "";
    [ObservableProperty] private string connection = "Sample library";
    [ObservableProperty] private double seek;
    [ObservableProperty] private bool sourceOnly;
    [ObservableProperty] private bool correctedOnly;
    [ObservableProperty] private bool showProjectionGuides = true;
    [ObservableProperty] private bool isScanning;

    public OutputOption CurrentOutput => Settings.Outputs[ActiveOutputIndex];
    private int ActiveOutputIndex => Math.Clamp(OutputTab, 0, Settings.Outputs.Length - 1);
    public string Position => TimeSpan.FromSeconds(Seek).ToString(@"mm\:ss\.fff");
    public double Duration => currentFrame?.Metadata.Duration?.TotalSeconds ?? SelectedMedia?.Duration ?? 0;
    public string DurationText => Duration <= 0 ? "—" : TimeSpan.FromSeconds(Duration).ToString(@"hh\:mm\:ss") +
        (SelectedMedia?.Sample == true ? " · sample" : "");
    public string PreviewLabel => SelectedMedia?.Sample == true ? "ILLUSTRATED SAMPLE" : FrameStatus;
    public string SampleSource => SelectedMedia?.Path ?? DefaultSample;
    public string? LibraryRoot => SelectedMedia is null ? null : libraryRoot;
    public const string DefaultSample = @"C:\Sample Media\Alpine\Alpine Lake.mp4";

    public WorkspaceViewModel() : this(null) { }

    internal WorkspaceViewModel(Infrastructure.Caching.QueueStore? storage) : this(storage, null) { }

    internal WorkspaceViewModel(Infrastructure.Caching.QueueStore? storage, string? outputPresetFile)
    {
        if (outputPresetFile is not null)
        {
            catalogPath = Path.Combine(Path.GetDirectoryName(outputPresetFile)!, "file-catalog.json");
            outputPresetPath = outputPresetFile;
            vrPresetPath = Path.Combine(Path.GetDirectoryName(outputPresetFile)!, "vr-presets.json");
            presetSelectionPath = Path.Combine(Path.GetDirectoryName(outputPresetFile)!, "preset-selection.json");
        }
        if (storage is not null) queueStore = storage;
        settings = UserSettings.Load(out var error);
        foreach (var folder in settings.RecentFolders.Take(12)) RecentFolders.Add(folder);
        Correction.PropertyChanged += (_, args) =>
        {
            if (!Correction.IsLoading && args.PropertyName is nameof(VrOptions.InputProjectionPreset) or nameof(VrOptions.OutputProjectionPreset))
                RememberCorrection();
            RefreshPlan();
            OnPropertyChanged(nameof(ViewportTransform));
            OnPropertyChanged(nameof(EyeResolution));
            RequestProjection();
            InvalidateThumbnailPreview();
        };
        AttachOutputs();
        Media = [];
        mediaView = CreateMediaView();
        LogView = CollectionViewSource.GetDefaultView(Logs);
        LogView.Filter = item => item is LogEntry entry && (Level == "All levels" || entry.Level == Level) &&
            $"{entry.Subject} {entry.Message}".Contains(LogQuery, StringComparison.OrdinalIgnoreCase);
        Status = "Choose a folder or enter a local or UNC path";
        Connection = "No folder open";
        LoadVrPresets();
        LoadOutputPresets();
        RestorePresetSelection();
        if (error is not null) AddLog("Error", "Settings", error);
    }

    private ICollectionView CreateMediaView()
    {
        var view = CollectionViewSource.GetDefaultView(Media);
        view.Filter = item => item is MediaItem media &&
            (Filter != "Has output" || media.OutputStatus.EndsWith("matching output(s)", StringComparison.Ordinal)) &&
            (Filter != "No output" || media.OutputStatus == "No matching output found") &&
            media.Name.Contains(Query, StringComparison.OrdinalIgnoreCase);
        if (view is ICollectionViewLiveShaping { CanChangeLiveFiltering: true } live)
        {
            live.LiveFilteringProperties.Add(nameof(MediaItem.OutputStatus));
            live.IsLiveFiltering = true;
        }
        SortLibrary(view);
        return view;
    }

    private void AttachOutputs()
    {
        foreach (var option in Settings.Outputs)
            option.PropertyChanged += OutputChanged;
    }

    private void OutputChanged(object? sender, PropertyChangedEventArgs e)
    {
        RefreshPlan();
        if (ReferenceEquals(sender, CurrentOutput) && e.PropertyName != nameof(OutputOption.Enabled))
            InvalidateThumbnailPreview();
    }

    public void ApplySettings(UserSettings updated)
    {
        foreach (var option in Settings.Outputs)
            option.PropertyChanged -= OutputChanged;
        Settings = updated;
        OnPropertyChanged(nameof(DisplayedCollision));
        OnPropertyChanged(nameof(GpuName));
        AttachOutputs();
        OnPropertyChanged(nameof(CurrentOutput));
        RefreshCorrection();
        RefreshPlan();
        ClearFrame();
        RequestFrame(immediate: true);
        Status = "Settings saved";
        InvalidateThumbnailPreview();
        AddLog("Info", "Settings", Status);
    }

    partial void OnQueryChanged(string value) => MediaView.Refresh();
    partial void OnFilterChanged(string value) => MediaView.Refresh();
    partial void OnLogQueryChanged(string value) => LogView.Refresh();
    partial void OnLevelChanged(string value) => LogView.Refresh();
    partial void OnSeekChanged(double value)
    {
        OnPropertyChanged(nameof(Position));
        if (updatingPlayhead || seekDragging) return;
        CancelPlayback();
        RequestFrame();
    }
    partial void OnOutputTabChanged(int value)
    {
        RefreshOutputPresets();
        OnPropertyChanged(nameof(CurrentOutput));
        RefreshPlan();
        InvalidateThumbnailPreview();
    }

    partial void OnSelectedMediaChanged(MediaItem? value)
    {
        PlayOutputCommand.NotifyCanExecuteChanged();
        InvalidateThumbnailPreview();
        ClearFrame();
        FrameStatus = mediaReady ? "Select a video" : VideoProcessingStatus;
        Seek = 0;
        OnPropertyChanged(nameof(Duration));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(PreviewLabel));
        RefreshCorrection();
        RefreshPlan();
        RequestFrame(immediate: true);
    }

    private void RefreshCorrection()
    {
        var path = SelectedMedia?.Path;
        if (path is not null && videoOptions.TryGetValue(path, out var individual))
            Correction.Load(individual);
        else if (path is not null && FolderCorrection(path) is { } folder)
            Correction.Load(folder);
        else
            Correction.Load(presetSelection.LastCorrection ?? Settings.Vr);
    }

    private VrOptions? FolderCorrection(string path)
    {
        for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            if (folderOptions.TryGetValue(parent, out var options)) return options;
        return null;
    }

    [RelayCommand]
    private void ResetVr() => Correction.Load(Settings.Vr);

    [RelayCommand]
    private void ApplyVr(IList? selection)
    {
        if (Scope == "Global defaults")
            Settings.Vr.Load(Correction);
        else if (Scope == "Selected videos")
        {
            if (selection is null || selection.Count == 0) return;
            foreach (var item in selection.OfType<MediaItem>()) videoOptions[item.Path] = Correction.Copy();
        }
        else if (Scope == "Queued videos")
        {
            if (!ApplyQueuedCorrection()) return;
        }
        else if (SelectedMedia is { } media)
        {
            if (Scope == "This folder")
                folderOptions[libraryRoot ?? Path.GetDirectoryName(media.Path)!] = Correction.Copy();
            else
                videoOptions[media.Path] = Correction.Copy();
        }
        else
            return;
        Status = $"VR settings applied for this session · {Scope}";
    }

    [RelayCommand]
    private async Task OpenPathAsync() => await ScanAsync(PathEntry);

    [RelayCommand]
    private async Task BrowseAsync()
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = Localization.UiLanguage.Text("Open media folder") };
        if (picker.ShowDialog() == true)
        {
            PathEntry = picker.FolderName;
            await ScanAsync(PathEntry);
        }
    }

    [RelayCommand] private void CancelScan() => scanCancellation?.Cancel();

    private async Task ScanAsync(string input)
    {
        ResetLibraryProbes();
        scanCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource();
        scanCancellation = cancellation;
        var token = cancellation.Token;
        var recursive = Settings.IncludeSubfolders;
        IsScanning = true;
        Connection = "Checking folder…";
        try
        {
            var path = input.Trim();
            if (!Path.IsPathFullyQualified(path))
                throw new ArgumentException("Enter an absolute Windows or UNC folder path.");
            path = Path.GetFullPath(path);
            var result = await Task.Run(() =>
            {
                var network = path.StartsWith(@"\\", StringComparison.Ordinal) ||
                    new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network;
                var options = new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = false };
                List<MediaItem> items = [];
                foreach (var file in Directory.EnumerateFiles(path, "*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (VideoExtensions.Contains(Path.GetExtension(file)))
                        items.Add(new(file, "Reading file information…"));
                }
                return (Network: network, Items: items);
            }, token);
            token.ThrowIfCancellationRequested();
            libraryRoot = path;
            var folder = FindFolder(Folders, path);
            if (folder is null)
            {
                folder = NewFolder(path, result.Network);
                Folders.Add(folder);
            }
            RememberFolder(path);
            Media = result.Items;
            MediaView = CreateMediaView();
            SelectedMedia = MediaView.Cast<MediaItem>().FirstOrDefault();
            Connection = result.Network ? "Network · accessible" : "Local · accessible";
            Status = $"{Media.Count:N0} videos found";
            AddLog("Info", path, Status);
            await WatchLibraryAsync(path, recursive, token);
            await ReadFileDetailsAsync(result.Items, path, Settings.Copy(), token);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(scanCancellation, cancellation)) Connection = "Scan canceled";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (!token.IsCancellationRequested)
            {
                Connection = exception is UnauthorizedAccessException ? "Access denied" : "Folder unavailable";
                Status = Connection;
                AddLog("Error", input, exception.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(scanCancellation, cancellation))
            {
                scanCancellation = null;
                IsScanning = false;
            }
        }
    }

    private static LibraryFolder? FindFolder(IEnumerable<LibraryFolder> folders, string path)
    {
        foreach (var folder in folders)
        {
            if (folder.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) return folder;
            if (FindFolder(folder.Children, path) is { } child) return child;
        }
        return null;
    }

    private static async Task ReadFileDetailsAsync(IEnumerable<MediaItem> items, string root, UserSettings settings, CancellationToken token)
    {
        foreach (var batch in items.Chunk(32))
        {
            var updates = await Task.Run(() =>
            {
                var results = new List<(MediaItem Item, string Details, string Output, (long Size, long Stamp)? Identity)>();
                foreach (var item in batch)
                {
                    token.ThrowIfCancellationRequested();
                    var details = "File size unavailable";
                    (long Size, long Stamp)? identity = null;
                    try
                    {
                        var file = new FileInfo(item.Path);
                        identity = (file.Length, file.LastWriteTimeUtc.Ticks);
                        details = $"{identity.Value.Size / (1024d * 1024):N1} MiB · Select to inspect";
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                    int found = 0;
                    int resolved = 0;
                    for (var i = 0; i < settings.Rules.Length; i++)
                    {
                        try
                        {
                            var name = settings.Rules[i].Resolve(item.Path, settings.Outputs[i], settings.Vr);
                            var target = settings.ResolveOutput(item.Path, root, name);
                            resolved++;
                            if (File.Exists(target)) found++;
                        }
                        catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException) { }
                    }
                    var output = found > 0 ? $"{found} matching output(s)" :
                        resolved == settings.Rules.Length ? "No matching output found" : "Output check incomplete";
                    results.Add((item, details, output, identity));
                }
                return results;
            }, token);
            token.ThrowIfCancellationRequested();
            foreach (var update in updates)
            {
                update.Item.SetFileDetails(update.Details);
                update.Item.Identity = update.Identity;
                update.Item.OutputStatus = update.Output;
            }
        }
    }

    [RelayCommand]
    private async Task SelectFolderAsync(LibraryFolder? folder)
    {
        if (folder is null || string.IsNullOrEmpty(folder.Path)) return;
        PathEntry = folder.Path;
        await ScanAsync(folder.Path);
    }

    [RelayCommand]
    private void AddToQueue(IList? selection)
    {
        var items = selection?.OfType<MediaItem>().ToArray() ?? [];
        if (items.Length == 0 && SelectedMedia is { } current) items = [current];
        Enqueue(items);
    }

    private void Enqueue(MediaItem[] items)
    {
        if (!QueueReady || queueClosing) return;
        items = items.Where(item => !item.Sample).ToArray();
        var enabled = Enumerable.Range(0, Settings.Outputs.Length).Where(i => Settings.Outputs[i].Enabled).ToArray();
        if (items.Length == 0 || enabled.Length == 0)
        {
            Status = "Select videos and at least one output.";
            return;
        }
        var destinations = Jobs.SelectMany(job => job.Outputs).SelectMany(output => new[] { output.Path, output.ResultPath ?? output.Path })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sourcePaths = Media.Concat(items).Select(item => item.Path).Concat(Jobs.Select(job => job.Source))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var snapshot = Settings.Copy();
        var pending = new List<QueueItem>();
        try
        {
            foreach (var item in items)
            {
                var correction = item == SelectedMedia ? Correction.Copy()
                    : videoOptions.GetValueOrDefault(item.Path)?.Copy()
                        ?? FolderCorrection(item.Path)?.Copy() ?? Settings.Vr.Copy();
                var outputs = new List<QueueOutput>();
                foreach (var index in enabled)
                {
                    var output = Resolve(item.Path, index, correction, snapshot);
                    if (sourcePaths.Contains(output.Path) || !destinations.Add(output.Path))
                        throw new ArgumentException($"Conflicting destination: {output.Path}");
                    outputs.Add(output);
                }
                pending.Add(new(item.Path, item.Sample, outputs, correction, snapshot.Collision)
                {
                    SourceSize = item.Identity?.Size,
                    SourceStamp = item.Identity?.Stamp
                });
            }
        }
        catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException)
        {
            Status = error.Message;
            AddLog("Error", "Queue", error.Message);
            MessageBox.Show(Application.Current.MainWindow, error.Message, Localization.UiLanguage.Text("Queue"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var count = pending.Sum(job => job.Outputs.Count);
        if (MessageBox.Show(Application.Current.MainWindow, Localization.UiLanguage.Format("Queue {0} video(s) and {1} output(s)?", pending.Count, count),
            Localization.UiLanguage.Text("Queue"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        foreach (var job in pending) Jobs.Add(job);
        SelectedJob = pending[0];
        Tab = 2;
        Status = Localization.UiLanguage.Format("{0} video(s) queued", pending.Count);
        AddLog("Info", "Queue", Status);
        QueueChanged();
        _ = SaveQueueAsync();
    }

    [RelayCommand]
    private void RemoveJob()
    {
        if (SelectedJob is { } job && !activeJobs.ContainsKey(job))
        {
            Jobs.Remove(job);
            AddLog("Info", job.Name, "Removed from queue.");
            SelectedJob = Jobs.FirstOrDefault();
            QueueChanged();
            _ = SaveQueueAsync();
        }
    }

    [RelayCommand]
    private void CopyLog()
    {
        if (SelectedLog is { } entry)
            try { Clipboard.SetText($"{entry.Time} [{entry.Level}] {entry.Subject} — {entry.Message}"); }
            catch (System.Runtime.InteropServices.ExternalException) { Status = "Clipboard is busy."; }
    }

    [RelayCommand] private void ExpandSource() { SourceOnly = !SourceOnly; CorrectedOnly = false; }
    [RelayCommand] private void ExpandCorrected() { CorrectedOnly = !CorrectedOnly; SourceOnly = false; }

    private QueueOutput Resolve(string source, int index, VrOptions correction, UserSettings settings)
    {
        var option = settings.Outputs[index];
        var filename = settings.Rules[index].Resolve(source, option, correction);
        return new(option.Title, settings.ResolveOutput(source, libraryRoot, filename), option) { Pattern = settings.Rules[index].Pattern };
    }

    private void RefreshPlan()
    {
        RefreshExistingOutputs();
        if (SelectedMedia is null)
        {
            PlannedName = "Select a video";
            PlannedPath = "";
            return;
        }
        try
        {
            var output = Resolve(SampleSource, ActiveOutputIndex, Correction, Settings);
            PlannedName = Path.GetFileName(output.Path);
            PlannedPath = output.Path;
        }
        catch (ArgumentException error)
        {
            PlannedName = "Invalid destination";
            PlannedPath = error.Message;
        }
    }

    private void AddLog(string severity, string subject, string message)
    {
        Logs.Insert(0, new(DateTime.Now.ToString("HH:mm:ss"), severity, subject, message));
        if (Logs.Count > 1000) Logs.RemoveAt(Logs.Count - 1);
    }
}
