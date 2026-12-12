using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;

namespace VRThumbnailMaker.App.ViewModels;

public sealed partial class WorkspaceViewModel
{
    private readonly Dictionary<CatalogLocation, FileSystemWatcher> catalogWatchers = [];
    private readonly HashSet<CatalogLocation> dirtyCatalogLocations = [];
    private DispatcherTimer? catalogRefreshTimer;

    internal async Task OpenCatalogFileLocationAsync(string path)
    {
        try
        {
            await Task.Run(() =>
            {
                using var explorer = Process.Start(new ProcessStartInfo("explorer.exe")
                {
                    Arguments = $"/select,\"{path}\"",
                    UseShellExecute = false
                });
            });
        }
        catch (Win32Exception error)
        {
            CatalogStatus = error.Message;
            AddLog("Error", path, error.Message);
        }
    }

    private async Task WatchCatalogLocationAsync(CatalogLocation location, CancellationToken token)
    {
        if (catalogWatchers.ContainsKey(location)) return;
        var dispatcher = Dispatcher.CurrentDispatcher;
        try
        {
            var watcher = await Task.Run(() =>
            {
                var monitor = new FileSystemWatcher(location.Path)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                };
                monitor.Created += (_, change) => Notify(change.FullPath);
                monitor.Deleted += (_, change) => Notify(change.FullPath);
                monitor.Renamed += (_, change) => Notify(change.FullPath, change.OldFullPath);
                monitor.Error += (_, error) => dispatcher.InvokeAsync(() =>
                {
                    if (!IsCurrent()) return;
                    catalogWatchers.Remove(location);
                    monitor.Dispose();
                    AddLog("Error", location.Path, error.GetException().Message);
                    ScheduleCatalogRefresh(location);
                });
                try
                {
                    monitor.EnableRaisingEvents = true;
                    return monitor;
                }
                catch
                {
                    monitor.Dispose();
                    throw;
                }

                bool IsCurrent() => !closed && catalogWatchers.GetValueOrDefault(location) == monitor;
                void Notify(string path, string? oldPath = null)
                {
                    if (!MightAffectCatalog(path) && (oldPath is null || !MightAffectCatalog(oldPath))) return;
                    dispatcher.InvokeAsync(() =>
                    {
                        if (IsCurrent()) ScheduleCatalogRefresh(location);
                    });
                }
            }, token);
            if (closed || token.IsCancellationRequested) watcher.Dispose();
            else catalogWatchers.Add(location, watcher);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception or NotSupportedException)
        {
            AddLog("Error", location.Path, error.Message);
        }
    }

    private static bool MightAffectCatalog(string path) =>
        !Path.HasExtension(path) || VideoExtensions.Contains(Path.GetExtension(path));

    private void ScheduleCatalogRefresh(CatalogLocation location)
    {
        dirtyCatalogLocations.Add(location);
        if (catalogRefreshTimer is null)
        {
            catalogRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            catalogRefreshTimer.Tick += RefreshChangedCatalogLocations;
        }
        catalogRefreshTimer.Stop();
        catalogRefreshTimer.Start();
    }

    private void RefreshChangedCatalogLocations(object? sender, EventArgs e)
    {
        if (CatalogBusy) return;
        catalogRefreshTimer?.Stop();
        foreach (var location in dirtyCatalogLocations)
            if (Catalog.Locations.Contains(location)) pendingScans.Enqueue(location);
        dirtyCatalogLocations.Clear();
        if (pendingScans.Count > 0) _ = CatalogAction(DrainScansAsync);
    }

    private void StopCatalogWatchers()
    {
        catalogRefreshTimer?.Stop();
        foreach (var watcher in catalogWatchers.Values) watcher.Dispose();
        catalogWatchers.Clear();
        dirtyCatalogLocations.Clear();
    }
}
