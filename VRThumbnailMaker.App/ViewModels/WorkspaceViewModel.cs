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
    public string[] Filters { get; } = ["All videos", "Sample only", "Disk only"];
    public string[] Levels { get; } = ["All levels", "Info", "Error"];
    public string[] Scopes { get; } = ["This video", "This folder", "All videos"];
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
    [ObservableProperty] private string status = "Sample library · media engine offline";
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

    public WorkspaceViewModel()
    {
        settings = UserSettings.Load(out var error);
        Correction.PropertyChanged += (_, _) =>
        {
            RefreshPlan();
            OnPropertyChanged(nameof(ViewportTransform));
            RequestProjection();
        };
        AttachOutputs();
        Media =
        [
            new(DefaultSample, "7680 × 3840  ·  HEVC  ·  02:48", true, 168),
            new(@"C:\Sample Media\Alpine\Glacier Valley.mkv", "5760 × 2880  ·  HEVC  ·  04:16", true, 256),
            new(@"C:\Sample Media\Alpine\Pine Ridge.mp4", "3840 × 1920  ·  H.264  ·  01:56", true, 116)
        ];
        mediaView = CreateMediaView();
        LogView = CollectionViewSource.GetDefaultView(Logs);
        LogView.Filter = item => item is LogEntry entry && (Level == "All levels" || entry.Level == Level) &&
            $"{entry.Subject} {entry.Message}".Contains(LogQuery, StringComparison.OrdinalIgnoreCase);
        Folders.Add(new(@"C:\Sample Media\Alpine", false));
        Folders.Add(new(@"\\NAS\VR180", true));
        SelectedMedia = Media[0];
        AddLog("Info", "Workspace", "Sample library loaded. Continuous playback and batch processing are offline.");
        LoadVrPresets();
        if (error is not null) AddLog("Error", "Settings", error);
    }

    private ICollectionView CreateMediaView()
    {
        var view = CollectionViewSource.GetDefaultView(Media);
        view.Filter = item => item is MediaItem media &&
            (Filter != "Sample only" || media.Sample) && (Filter != "Disk only" || !media.Sample) &&
            media.Name.Contains(Query, StringComparison.OrdinalIgnoreCase);
        return view;
    }

    private void AttachOutputs()
    {
        foreach (var option in Settings.Outputs)
            option.PropertyChanged += OutputChanged;
    }

    private void OutputChanged(object? sender, PropertyChangedEventArgs e) => RefreshPlan();

    public void ApplySettings(UserSettings updated)
    {
        foreach (var option in Settings.Outputs)
            option.PropertyChanged -= OutputChanged;
        Settings = updated;
        AttachOutputs();
        OnPropertyChanged(nameof(CurrentOutput));
        RefreshCorrection();
        RefreshPlan();
        ClearFrame();
        RequestFrame(immediate: true);
        Status = "Settings saved";
        AddLog("Info", "Settings", Status);
    }

    partial void OnQueryChanged(string value) => MediaView.Refresh();
    partial void OnFilterChanged(string value) => MediaView.Refresh();
    partial void OnLogQueryChanged(string value) => LogView.Refresh();
    partial void OnLevelChanged(string value) => LogView.Refresh();
    partial void OnSeekChanged(double value)
    {
        OnPropertyChanged(nameof(Position));
        RequestFrame();
    }
    partial void OnOutputTabChanged(int value)
    {
        OnPropertyChanged(nameof(CurrentOutput));
        RefreshPlan();
    }

    partial void OnSelectedMediaChanged(MediaItem? value)
    {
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
        else if (path is not null && folderOptions.TryGetValue(Path.GetDirectoryName(path)!, out var folder))
            Correction.Load(folder);
        else
            Correction.Load(Settings.Vr);
    }

    [RelayCommand]
    private void ResetVr() => Correction.Load(Settings.Vr);

    [RelayCommand]
    private void ApplyVr()
    {
        if (Scope == "All videos")
            Settings.Vr.Load(Correction);
        else if (SelectedMedia is { } media)
        {
            if (Scope == "This folder")
                folderOptions[Path.GetDirectoryName(media.Path)!] = Correction.Copy();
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
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Open media folder" };
        if (picker.ShowDialog() == true)
        {
            PathEntry = picker.FolderName;
            await ScanAsync(PathEntry);
        }
    }

    [RelayCommand] private void CancelScan() => scanCancellation?.Cancel();

    private async Task ScanAsync(string input)
    {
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
                        items.Add(new(file, "Metadata engine offline"));
                }
                return (Network: network, Items: items);
            }, token);
            token.ThrowIfCancellationRequested();
            libraryRoot = path;
            var folder = FindFolder(Folders, path);
            if (folder is null)
            {
                folder = new(path, result.Network);
                Folders.Add(folder);
            }
            PopulateFolders(folder, result.Items);
            Media = result.Items;
            MediaView = CreateMediaView();
            SelectedMedia = MediaView.Cast<MediaItem>().FirstOrDefault();
            Connection = result.Network ? "Network · accessible" : "Local · accessible";
            Status = $"{Media.Count:N0} videos found";
            AddLog("Info", path, Status);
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

    private static void PopulateFolders(LibraryFolder root, IEnumerable<MediaItem> items)
    {
        var folders = new Dictionary<string, LibraryFolder>(StringComparer.OrdinalIgnoreCase) { [root.Path] = root };
        foreach (var item in items)
        {
            var directory = Path.GetDirectoryName(item.Path)!;
            var relative = Path.GetRelativePath(root.Path, directory);
            if (relative == ".") continue;
            var parent = root;
            foreach (var name in relative.Split(Path.DirectorySeparatorChar))
            {
                var path = Path.Combine(parent.Path, name);
                if (!folders.TryGetValue(path, out var child))
                {
                    child = parent.Children.FirstOrDefault(existing => existing.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                    if (child is null)
                    {
                        child = new(path, root.Network, IsChild: true);
                        parent.Children.Add(child);
                    }
                    folders[path] = child;
                }
                parent = child;
            }
        }
    }

    private static async Task ReadFileDetailsAsync(IEnumerable<MediaItem> items, string root, UserSettings settings, CancellationToken token)
    {
        foreach (var batch in items.Chunk(32))
        {
            var updates = await Task.Run(() =>
            {
                var results = new List<(MediaItem Item, string Details, string Output)>();
                foreach (var item in batch)
                {
                    token.ThrowIfCancellationRequested();
                    var details = "File size unavailable";
                    try { details = $"{new FileInfo(item.Path).Length / (1024d * 1024):N1} MiB · Select to inspect"; }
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
                        catch (ArgumentException) { }
                    }
                    var output = found > 0 ? $"{found} matching output(s)" :
                        resolved == settings.Rules.Length ? "No matching output found" : "Output check incomplete";
                    results.Add((item, details, output));
                }
                return results;
            }, token);
            token.ThrowIfCancellationRequested();
            foreach (var update in updates)
            {
                update.Item.SetFileDetails(update.Details);
                update.Item.OutputStatus = update.Output;
            }
        }
    }

    [RelayCommand]
    private async Task SelectFolderAsync(LibraryFolder? folder)
    {
        if (folder is null || folder.Path == @"C:\Sample Media\Alpine" || folder.Path == @"\\NAS\VR180") return;
        PathEntry = folder.Path;
        await ScanAsync(folder.Path);
    }

    [RelayCommand]
    private void AddToQueue(IList? selection)
    {
        var items = selection?.OfType<MediaItem>().ToArray() ?? [];
        if (items.Length == 0 && SelectedMedia is { } current) items = [current];
        var enabled = Enumerable.Range(0, Settings.Outputs.Length).Where(i => Settings.Outputs[i].Enabled).ToArray();
        if (items.Length == 0 || enabled.Length == 0)
        {
            Status = "Select videos and at least one output.";
            return;
        }
        var destinations = Jobs.SelectMany(job => job.Outputs).Select(output => output.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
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
                        ?? folderOptions.GetValueOrDefault(Path.GetDirectoryName(item.Path)!)?.Copy() ?? Settings.Vr.Copy();
                var outputs = new List<QueueOutput>();
                foreach (var index in enabled)
                {
                    var output = Resolve(item.Path, index, correction, snapshot);
                    if (sourcePaths.Contains(output.Path) || !destinations.Add(output.Path))
                        throw new ArgumentException($"Conflicting destination: {output.Path}");
                    outputs.Add(output);
                }
                pending.Add(new(item.Path, item.Sample, outputs, correction, snapshot.Collision));
            }
        }
        catch (ArgumentException error)
        {
            Status = error.Message;
            AddLog("Error", "Queue", error.Message);
            return;
        }
        foreach (var job in pending) Jobs.Add(job);
        SelectedJob = pending[0];
        Tab = 2;
        Status = $"{pending.Count} video(s) queued · engine offline";
        AddLog("Info", "Queue", Status);
    }

    [RelayCommand]
    private void RemoveJob()
    {
        if (SelectedJob is { } job)
        {
            Jobs.Remove(job);
            AddLog("Info", job.Name, "Removed from queue.");
            SelectedJob = Jobs.FirstOrDefault();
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
        return new(option.Title, settings.ResolveOutput(source, libraryRoot, filename), option);
    }

    private void RefreshPlan()
    {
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
