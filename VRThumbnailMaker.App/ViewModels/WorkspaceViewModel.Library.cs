using System.IO;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Infrastructure.Caching;
using VRThumbnailMaker.Media.Decoding;

namespace VRThumbnailMaker.App.ViewModels;

public sealed partial class WorkspaceViewModel
{
    private readonly SemaphoreSlim libraryProbeGate = new(1, 1);
    private CancellationTokenSource libraryProbes = new();
    private bool recentFoldersChanged;
    public System.Collections.IList? Selection { get; set; }
    public System.Collections.ObjectModel.ObservableCollection<string> RecentFolders { get; } = [];
    public string[] LibrarySortChoices { get; } = ["Name ↑", "Name ↓", "Output status"];
    [ObservableProperty] private string librarySort = "Name ↑";
    [ObservableProperty] private string? recentFolder;

    partial void OnLibrarySortChanged(string value) => SortLibrary(MediaView);
    private void SortLibrary(System.ComponentModel.ICollectionView view)
    {
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            if (LibrarySort == "Output status")
                view.SortDescriptions.Add(new(nameof(MediaItem.OutputStatus), System.ComponentModel.ListSortDirection.Ascending));
            view.SortDescriptions.Add(new(nameof(MediaItem.Name), LibrarySort == "Name ↓"
                ? System.ComponentModel.ListSortDirection.Descending : System.ComponentModel.ListSortDirection.Ascending));
        }
    }

    [RelayCommand] private Task RefreshLibraryAsync() => ScanAsync(libraryRoot ?? PathEntry);

    [RelayCommand]
    private async Task OpenRecentAsync()
    {
        if (RecentFolder is not { } path) return;
        PathEntry = path;
        await ScanAsync(path);
    }

    private void RememberFolder(string path)
    {
        RecentFolders.Remove(path);
        RecentFolders.Insert(0, path);
        while (RecentFolders.Count > 12) RecentFolders.RemoveAt(RecentFolders.Count - 1);
        Settings.RecentFolders = RecentFolders.ToArray();
        recentFoldersChanged = true;
    }

    internal async Task SaveRecentFoldersAsync()
    {
        if (!recentFoldersChanged) return;
        try { await Settings.SaveAsync(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceError(error.ToString()); }
    }

    internal async Task DiscoverDrivesAsync()
    {
        try
        {
            var drives = await Task.Run(() => DriveInfo.GetDrives().Select(drive =>
                NewFolder(drive.Name, drive.DriveType == DriveType.Network)).ToArray());
            if (closed) return;
            foreach (var drive in drives)
                if (!Folders.Any(existing => existing.Path.Equals(drive.Path, StringComparison.OrdinalIgnoreCase)))
                    Folders.Add(drive);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!closed) AddLog("Error", "Drives", error.Message);
        }
    }

    private static LibraryFolder NewFolder(string path, bool network, bool child = false)
    {
        var folder = new LibraryFolder(path, network, child);
        folder.Children.Add(new LibraryFolder("", network, true));
        return folder;
    }

    internal async Task ExpandFolderAsync(LibraryFolder folder)
    {
        if (folder.Loaded || folder.Path.Length == 0) return;
        folder.Loaded = true;
        try
        {
            var children = await Task.Run(() => Directory.EnumerateDirectories(folder.Path).Order(StringComparer.CurrentCultureIgnoreCase)
                .Select(path => NewFolder(path, folder.Network, child: true)).ToArray());
            if (closed) return;
            folder.Children.Clear();
            foreach (var child in children) folder.Children.Add(child);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            folder.Loaded = false;
            if (!closed) AddLog("Error", folder.Path, error.Message);
        }
    }

    private void ResetLibraryProbes()
    {
        libraryProbes.Cancel();
        libraryProbes.Dispose();
        libraryProbes = new();
    }

    internal async Task LoadLibraryItemAsync(MediaItem item)
    {
        item.LibraryVisible = true;
        if (!mediaReady || closed || item.LibraryLoaded || item.LibraryLoading || item.Sample) return;
        item.LibraryLoading = true;
        var token = libraryProbes.Token;
        var settings = Settings;
        var root = libraryRoot;
        try
        {
            await libraryProbeGate.WaitAsync(token);
            try
            {
                if (!item.LibraryVisible && item != SelectedMedia) return;
                var result = await Task.Run(async () =>
                {
                    var file = new FileInfo(item.Path);
                    var size = file.Length;
                    var stamp = file.LastWriteTimeUtc.Ticks;
                    var cache = settings.CacheEnabled ? new LibraryCache(settings.CachePath, settings.CacheMegabytes) : null;
                    (string Details, byte[]? Preview)? entry = null;
                    try { entry = cache?.Read(item.Path, size, stamp); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                    { PostMediaLog("Error", "Library cache", error.Message); }
                    var existing = ExistingThumbnail(item.Path, root, settings);
                    if (entry is { } cached) return (cached.Details, Image: existing ?? DecodeThumbnail(cached.Preview));
                    using var video = await VideoSession.OpenAsync(item.Path, DecodeBackend.Cpu, null,
                        TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 1, 600)), token);
                    var info = video.Metadata.Video;
                    var details = $"{info.Width} × {info.Height} · {info.Codec} · {info.FramesPerSecond:0.##} fps · {video.Metadata.Duration:hh\\:mm\\:ss} · {size / 1048576d:N1} MiB";
                    byte[]? preview = null;
                    BitmapSource? bitmap = existing;
                    if (bitmap is null)
                    {
                        try
                        {
                            var frame = await video.ExtractAsync(TimeSpan.Zero, FrameSeekMode.Keyframe, 144, 90, token);
                            bitmap = ToBitmap(frame);
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(bitmap));
                            using var stream = new MemoryStream();
                            encoder.Save(stream);
                            preview = stream.ToArray();
                        }
                        catch (Exception error) when (error is IOException or InvalidOperationException or NotSupportedException)
                        { PostMediaLog("Info", item.Name, $"Thumbnail unavailable: {error.Message}"); }
                    }
                    try { cache?.Write(item.Path, size, stamp, details, preview); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                    { PostMediaLog("Error", "Library cache", error.Message); }
                    return (Details: details, Image: bitmap);
                }, token);
                if (!token.IsCancellationRequested && !closed)
                {
                    item.SetVideoDetails(result.Details);
                    item.Thumbnail = result.Image;
                    item.LibraryLoaded = true;
                }
            }
            finally { libraryProbeGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!closed && !token.IsCancellationRequested)
            {
                item.LibraryLoaded = true;
                AddLog("Info", item.Name, $"Library probe: {error.Message}");
            }
        }
        finally { item.LibraryLoading = false; }
    }

    private static BitmapSource? ExistingThumbnail(string source, string? root, UserSettings settings)
    {
        try
        {
            var name = settings.Rules[0].Resolve(source, settings.Outputs[0], settings.Vr);
            var file = new FileInfo(settings.ResolveOutput(source, root, name));
            return file.Exists && file.Length <= 16 * 1024 * 1024 ? DecodeThumbnail(File.ReadAllBytes(file.FullName)) : null;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    private static BitmapSource? DecodeThumbnail(byte[]? bytes)
    {
        if (bytes is null) return null;
        try
        {
            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.DecodePixelWidth = 144;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or System.Runtime.InteropServices.COMException or NotSupportedException)
        { return null; }
    }
}
