using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRThumbnailMaker.App.Localization;
using VRThumbnailMaker.App.Thumbnails;
using VRThumbnailMaker.Core.Models;
using VRThumbnailMaker.Media.Decoding;

namespace VRThumbnailMaker.App.ViewModels;

public sealed partial class WorkspaceViewModel
{
    private readonly string catalogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VRThumbnailMaker", "file-catalog.json");
    public FileCatalog Catalog { get; private set; } = new();
    private bool catalogLoaded;
    private bool catalogScanning;
    private readonly Queue<CatalogLocation> pendingScans = new();
    private readonly SemaphoreSlim catalogSaveGate = new(1);
    public bool CanRegisterLocations => catalogLoaded && (!CatalogBusy || catalogScanning && catalogRequest?.IsCancellationRequested == false);
    private CancellationTokenSource? catalogRequest;
    private Task catalogTask = Task.CompletedTask;
    [ObservableProperty] private bool catalogBusy;
    [ObservableProperty] private bool catalogRenameRunning;
    [ObservableProperty] private bool catalogRenameCanCancel;
    [ObservableProperty] private string catalogRenameStatus = "";
    [ObservableProperty] private double catalogRenameProgress;
    public bool CatalogEditable => !CatalogBusy;
    partial void OnCatalogBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CatalogEditable));
        ReviewCatalogCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanEditLocation));
        OnPropertyChanged(nameof(CanRegisterLocations));
    }
    [ObservableProperty] private string catalogStatus = "";
    [ObservableProperty] private string catalogQuery = "";
    [ObservableProperty] private string catalogFilter = "All";
    [ObservableProperty] private CatalogLocation? catalogLocation;
    [ObservableProperty] private ICollectionView? catalogView;
    [ObservableProperty] private string editCode = "", editNumber = "", editActor = "", editPart = "", editTag = "", actorAlias = "";
    [ObservableProperty] private string locationLabel = "";
    [ObservableProperty] private string editPrefix = "";
    [ObservableProperty] private string customRenameStem = "";
    private sealed record RenameDraft(string Source, string Proposed, CatalogFile? Fields, string? CustomStem = null);
    private readonly Dictionary<CatalogFile, RenameDraft> scheduledRenames = [];
    public bool HasSingleCatalogSelection => CatalogSelection.Count == 1;
    public bool HasScheduledRenames => scheduledRenames.Count > 0;
    public IEnumerable<string> PrefixChoices => Catalog.IgnoredPrefixes.Concat(Catalog.Files.Select(f => f.Prefix)).Where(p => p.Length > 0).Distinct(PathComparer);
    public sealed record ActorSuggestion(string Name, string Origin)
    {
        public override string ToString() => Name;
    }
    public string CatalogEditorTitle => CatalogSelection.Count == 1 ? "Edit file" : "Batch edit";
    public string CatalogEditorTarget => CatalogSelection.Count == 1 ? CatalogSelection[0].Name :
        UiLanguage.Format("Selected files: {0}", CatalogSelection.Count);
    public IEnumerable<string> NumberChoices => Catalog.Files.Select(f => f.Number).Where(n => n.Length > 0).Distinct().Order();
    public ICollectionView ActorCandidates
    {
        get
        {
            var options = ActorChoices.Select(name => new ActorSuggestion(name,
                Catalog.Actors.Contains(name, PathComparer) ? "Confirmed actors" : "Found in filenames")).ToList();
            var view = new ListCollectionView(options);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ActorSuggestion.Origin)));
            return view;
        }
    }
    [ObservableProperty] private IReadOnlyList<CatalogFile> catalogSelection = [];
    public IReadOnlyList<string> CatalogFilters { get; } = ["All", "Rename pending", "Name already applied", "Needs review", "Duplicate candidate", "Name conflict"];
    public IEnumerable<string> ActorChoices => Catalog.Actors.Concat(Catalog.Files.Select(f => f.Actor)).Where(n => n.Length > 0).Distinct(PathComparer);
    public IEnumerable<string> CodeChoices => Catalog.Codes.Concat(Catalog.Files.Select(f => f.Code)).Where(n => n.Length > 0).Distinct(PathComparer);
    public IEnumerable<string> TagChoices => Catalog.Files.SelectMany(f => f.TagList).Distinct(PathComparer).Order();
    public IReadOnlyList<string> PartChoices { get; } = ["", "—", .. Enumerable.Range('A', 26).Select(i => ((char)i).ToString())];
    partial void OnCatalogQueryChanged(string value) => CatalogView?.Refresh();
    partial void OnCatalogFilterChanged(string value) => CatalogView?.Refresh();
    partial void OnCatalogLocationChanged(CatalogLocation? value)
    {
        LocationLabel = value?.Label ?? "";
        CatalogView?.Refresh();
    }
    internal void SelectCatalogFiles(IEnumerable<CatalogFile> files)
    {
        foreach (var previous in CatalogSelection)
            previous.SetEditingName(scheduledRenames.GetValueOrDefault(previous)?.Proposed);
        CatalogSelection = files.ToArray();
        OnPropertyChanged(nameof(CatalogEditorTitle));
        OnPropertyChanged(nameof(CatalogEditorTarget));
        OnPropertyChanged(nameof(HasSingleCatalogSelection));
        NotifySelectionHeader();
        string Common(Func<CatalogFile, string> select) => CatalogSelection.Select(select).Distinct().Take(2).ToArray() is [var value] ? value : "";
        EditCode = Common(f => f.Code);
        EditNumber = Common(f => f.Number);
        EditActor = Common(f => f.Actor);
        EditPart = Common(f => f.Part);
        EditTag = ActorAlias = "";
        EditPrefix = Common(f => f.Prefix);
        CustomRenameStem = CatalogSelection is [var file]
            ? scheduledRenames.GetValueOrDefault(file)?.CustomStem ?? file.CustomNameStem ?? Path.GetFileNameWithoutExtension(file.Name)
            : "";
        UpdateRenamePreview();
    }

    public sealed record DraftName(string Path, string Name, string Proposed);
    public IReadOnlyList<DraftName> CatalogPreview { get; private set; } = [];
    public string RenameSummary { get; private set; } = "";
    public string RenameButtonText => UiLanguage.Format(HasScheduledRenames ? "Review scheduled renames ({0})…" : "Rename files ({0})…", renameCount);
    public bool HasVisibleCatalogFiles => CatalogView is ListCollectionView { Count: > 0 };
    public bool? VisibleSelectionState => CatalogSelection.Count == 0 || !HasVisibleCatalogFiles ? false :
        CatalogView is ListCollectionView view && view.Count == CatalogSelection.Count ? true : null;

    partial void OnCatalogViewChanged(ICollectionView? oldValue, ICollectionView? newValue)
    {
        if (oldValue != null) oldValue.CollectionChanged -= VisibleFilesChanged;
        if (newValue != null) newValue.CollectionChanged += VisibleFilesChanged;
        NotifySelectionHeader();
    }

    private void VisibleFilesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args) => NotifySelectionHeader();
    private void NotifySelectionHeader()
    {
        OnPropertyChanged(nameof(VisibleSelectionState));
        OnPropertyChanged(nameof(HasVisibleCatalogFiles));
    }

    private bool selectionReady;
    private int renameCount;

    private void UpdateRenamePreview()
    {
        List<DraftName> preview = [];
        int changed = 0, applied = 0, blocked = 0;
        foreach (var file in CatalogSelection)
            file.SetEditingName((scheduledRenames.GetValueOrDefault(file) ?? CurrentRenameDraft(file)).Proposed);
        var drafts = ReviewRenameDrafts();
        foreach (var (file, draft) in drafts)
        {
            if (HasScheduledRenames)
                preview.Add(new(draft.Source, Path.GetFileName(draft.Source), draft.Proposed));
            if (draft.Source != file.Path || HasScheduledRenames && !Catalog.Files.Contains(file) ||
                file.Offline && draft.Proposed != file.Name || draft.Proposed.Length == 0) blocked++;
            else if (draft.Proposed == file.Name) applied++;
            else
            {
                changed++;
                if (!HasScheduledRenames) preview.Add(new(file.Path, file.Name, draft.Proposed));
            }
        }
        CatalogPreview = preview;
        renameCount = changed;
        selectionReady = changed > 0 && blocked == 0;
        RenameSummary = drafts.Count == 0 ? UiLanguage.Text("Select files to review their names.") :
            UiLanguage.Format("Rename {0} · Already applied {1} · Needs attention {2}", changed, applied, blocked);
        OnPropertyChanged(nameof(RenameButtonText));
        OnPropertyChanged(nameof(RenameSummary));
        OnPropertyChanged(nameof(CatalogPreview));
        OnPropertyChanged(nameof(HasScheduledRenames));
        ReviewCatalogCommand.NotifyCanExecuteChanged();
    }

    private bool CanReviewCatalog() => CatalogEditable && selectionReady;

    private IReadOnlyDictionary<CatalogFile, RenameDraft> ReviewRenameDrafts() => HasScheduledRenames
        ? scheduledRenames
        : CatalogSelection.ToDictionary(file => file, CurrentRenameDraft);

    private RenameDraft CurrentRenameDraft(CatalogFile file)
    {
        if (file.CustomNameStem is { } stem) return new(file.Path, file.Proposed, null, stem);
        var fields = MakeDraft(file);
        return new(file.Path, fields.Proposed, fields);
    }

    [RelayCommand]
    private void ScheduleCatalogRename(string mode)
    {
        if (CatalogBusy || CatalogSelection is not [var file]) return;
        RenameDraft draft;
        if (mode == "custom")
        {
            var stem = CustomRenameStem;
            if (string.IsNullOrWhiteSpace(stem) || stem.EndsWith(' ') || stem.EndsWith('.') ||
                !IsValidRenameName(stem + Path.GetExtension(file.Path)))
            {
                CatalogStatus = UiLanguage.Text("Invalid Windows filename.");
                return;
            }
            draft = new(file.Path, stem + Path.GetExtension(file.Path), null, stem);
        }
        else
        {
            var fields = MakeDraft(file);
            draft = new(file.Path, fields.Proposed, fields);
            if (!IsValidRenameName(draft.Proposed))
            {
                CatalogStatus = UiLanguage.Text("Resolve missing fields, offline locations and conflicts first.");
                return;
            }
        }
        if (draft.Proposed == file.Name)
        {
            CatalogStatus = UiLanguage.Text("No filename changes.");
            return;
        }
        var staleFile = scheduledRenames.Keys.FirstOrDefault(previous => !ReferenceEquals(previous, file) &&
            PathComparer.Equals(scheduledRenames[previous].Source, file.Path));
        if (staleFile is not null) scheduledRenames.Remove(staleFile);
        scheduledRenames[file] = draft;
        file.SetEditingName(draft.Proposed);
        CatalogStatus = UiLanguage.Format("{0} renames scheduled", scheduledRenames.Count);
        UpdateRenamePreview();
    }

    [RelayCommand]
    private void RemoveScheduledRename(string? path)
    {
        if (CatalogBusy) return;
        var matches = scheduledRenames.Where(entry => path is null || PathComparer.Equals(entry.Value.Source, path)).ToArray();
        foreach (var (file, _) in matches)
        {
            scheduledRenames.Remove(file);
            file.SetEditingName(null);
        }
        CatalogStatus = UiLanguage.Format("{0} renames scheduled", scheduledRenames.Count);
        UpdateRenamePreview();
    }

    private static bool IsValidRenameName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 255 &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !System.Text.RegularExpressions.Regex.IsMatch(name.Split('.')[0].TrimEnd(),
            @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private CatalogFile MakeDraft(CatalogFile f)
    {
        var draft = new CatalogFile
        {
            Path = f.Path,
            Width = f.Width,
            Height = f.Height,
            Tags = f.Tags,
            TagSuffix = Catalog.TagSuffix,
            Code = f.Code,
            Number = f.Number,
            Part = f.Part,
            Actor = f.Actor
        };
        ApplyFields(draft);
        return draft;
    }
    partial void OnEditCodeChanged(string value) => UpdateRenamePreview();
    partial void OnEditNumberChanged(string value) => UpdateRenamePreview();
    partial void OnEditActorChanged(string value) => UpdateRenamePreview();
    partial void OnEditPartChanged(string value) => UpdateRenamePreview();

    private void ApplyFields(CatalogFile f)
    {
        if (!string.IsNullOrWhiteSpace(EditCode)) f.Code = EditCode.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(EditNumber)) f.Number = EditNumber.Trim();
        var enteredActor = EditActor.Trim();
        if (enteredActor.Length > 0 && enteredActor != f.Actor)
            f.Actor = Catalog.Aliases.GetValueOrDefault(enteredActor.ToUpperInvariant(), enteredActor);
        if (!string.IsNullOrWhiteSpace(EditPart)) f.Part = EditPart == "—" ? "" : EditPart.Trim().ToUpperInvariant();
    }

    internal Task OpenOrganizerAsync() => catalogLoaded ? Task.CompletedTask : CatalogAction(async token =>
    {
        Catalog = await Task.Run(() => File.Exists(catalogPath)
            ? JsonSerializer.Deserialize<FileCatalog>(File.ReadAllText(catalogPath)) ?? new() : new(), token);
        foreach (var row in Catalog.Files)
        {
            row.TagSuffix = Catalog.TagSuffix;
            row.ReadNamedActor();
        }
        catalogLoaded = true;
        CatalogStatus = "";
        RefreshCatalog();
        if (Catalog.Locations.Count > 0) await RefreshAllLocationsAsync(token);
    });

    private Task CatalogAction(Func<CancellationToken, Task> work)
    {
        if (CatalogBusy || closed) return catalogTask;
        return catalogTask = Run();
        async Task Run()
        {
            CatalogBusy = true;
            using var request = new CancellationTokenSource();
            catalogRequest = request;
            try { await work(request.Token); }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { CatalogStatus = UiLanguage.Text("Canceled"); }
            catch (Exception error) { CatalogStatus = error.Message; AddLog("Error", "File organizer", error.Message); }
            finally { catalogRequest = null; CatalogBusy = false; }
        }
    }

    private async Task SaveCatalogAsync()
    {
        await catalogSaveGate.WaitAsync();
        try
        {
            var json = JsonSerializer.Serialize(Catalog);
            await Task.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(catalogPath)!);
                var tmp = catalogPath + "." + Guid.NewGuid().ToString("N");
                try { File.WriteAllText(tmp, json); File.Move(tmp, catalogPath, true); }
                finally { File.Delete(tmp); }
            });
        }
        finally { catalogSaveGate.Release(); }
    }

    internal async Task AddCatalogLocationsAsync(IEnumerable<string> paths)
    {
        if (!CanRegisterLocations || closed) return;
        static bool Under(string a, string b) => (a.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .StartsWith(b.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        var added = false;
        try
        {
            foreach (var input in paths)
            {
                var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
                if (Catalog.Locations.Any(l => Under(l.Path, path) || Under(path, l.Path)))
                {
                    CatalogStatus = UiLanguage.Text("Location already covered") + " · " + path;
                    AddLog("Info", path, CatalogStatus);
                    continue;
                }
                var location = new CatalogLocation { Path = path, Label = Path.GetFileName(path) is { Length: > 0 } name ? name : path };
                Catalog.Locations.Add(location);
                pendingScans.Enqueue(location);
                added = true;
            }
        }
        finally
        {
            if (added)
            {
                SyncCatalogFolders();
                if (!CatalogBusy) _ = CatalogAction(DrainScansAsync);
                try { await SaveCatalogAsync(); }
                catch (Exception error) { CatalogStatus = error.Message; AddLog("Error", "File organizer", error.Message); }
            }
        }
    }

    private Task RefreshAllLocationsAsync(CancellationToken token)
    {
        pendingScans.Clear();
        foreach (var location in Catalog.Locations) pendingScans.Enqueue(location);
        return DrainScansAsync(token);
    }

    [RelayCommand] private Task RefreshCatalogFilesAsync() => CatalogAction(RefreshAllLocationsAsync);
    [RelayCommand] private void StopCatalog()
    {
        if (CatalogRenameRunning)
        {
            if (!CatalogRenameCanCancel) return;
            CatalogRenameCanCancel = false;
            CatalogRenameStatus = UiLanguage.Text("Canceling rename…");
        }
        pendingScans.Clear();
        catalogRequest?.Cancel();
        OnPropertyChanged(nameof(CanRegisterLocations));
    }
    [RelayCommand] private void AllLocations()
    {
        if (selectedFolder != null) selectedFolder.IsSelected = false;
        SelectCatalogFolder(null);
    }
    [RelayCommand]
    private Task SaveLocationLabelAsync() => CatalogAction(async _ =>
    {
        if (CatalogLocation is null || string.IsNullOrWhiteSpace(LocationLabel)) return;
        CatalogLocation.Label = LocationLabel.Trim();
        RefreshCatalog(); await SaveCatalogAsync();
    });
    [RelayCommand]
    private Task RemoveCatalogLocationAsync() => CatalogAction(async _ =>
    {
        if (CatalogLocation is not { } location) return;
        if (ConfirmCatalog?.Invoke(UiLanguage.Text("Remove this location from the catalog?") + "\n" + location.Path) != true) return;
        Catalog.Files.RemoveAll(f => PathComparer.Equals(Catalog.RootFor(f.Path), location.Path));
        Catalog.Locations.Remove(location); CatalogLocation = null;
        if (catalogWatchers.Remove(location, out var watcher)) watcher.Dispose();
        dirtyCatalogLocations.Remove(location);
        RefreshCatalog(); await SaveCatalogAsync();
    });

    private async Task DrainScansAsync(CancellationToken token)
    {
        catalogScanning = true;
        OnPropertyChanged(nameof(CanRegisterLocations));
        try
        {
            while (pendingScans.TryDequeue(out var location))
            {
                token.ThrowIfCancellationRequested();
                CatalogStatus = UiLanguage.Text("Scanning") + " · " + location.Path;
                try
                {
                    await WatchCatalogLocationAsync(location, token);
                    await ScanLocationAsync(location, token);
                    location.Offline = false;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    location.Offline = true;
                    AddLog("Error", location.Path, error.Message);
                }
                RefreshCatalog();
                await SaveCatalogAsync();
            }
            CatalogStatus = UiLanguage.Format("{0} files · {1} offline locations", Catalog.Files.Count, Catalog.Locations.Count(l => l.Offline));
        }
        finally
        {
            pendingScans.Clear();
            if (token.IsCancellationRequested && !closed) RefreshCatalog();
            catalogScanning = false;
            OnPropertyChanged(nameof(CanRegisterLocations));
        }
    }

    private async Task ScanLocationAsync(CatalogLocation location, CancellationToken token)
    {
        var prior = Catalog.Files.Where(f => PathComparer.Equals(Catalog.RootFor(f.Path), location.Path)).ToDictionary(f => f.Path, PathComparer);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(Settings.TimeoutSeconds, 1, 600));
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var seen = new HashSet<string>(PathComparer);
        await Task.Run(async () =>
        {
            var updates = new List<Action>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            async Task PublishAsync(bool force = false)
            {
                if (updates.Count == 0 || !force && updates.Count < 32 && clock.ElapsedMilliseconds < 250) return;
                await dispatcher.InvokeAsync(() =>
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var update in updates) update();
                    CatalogView?.Refresh();
                    CatalogStatus = UiLanguage.Format("Scanning {0} · {1} files · {2} folders waiting", location.Label, seen.Count, pendingScans.Count);
                });
                updates.Clear();
                clock.Restart();
            }

            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var path in Directory.EnumerateFiles(location.Path, "*", options))
            {
                token.ThrowIfCancellationRequested();
                if (!VideoExtensions.Contains(Path.GetExtension(path))) continue;
                var file = new FileInfo(path);
                var size = file.Length;
                var stamp = file.LastWriteTimeUtc.Ticks;
                var unchanged = prior.TryGetValue(path, out var old) && old.Size == size && old.Stamp == stamp;
                if (unchanged && old!.Width > 0) { seen.Add(path); continue; }
                if (Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if (ThumbnailGenerator.IsGeneratedMp4(stream)) continue;
                }
                var row = unchanged ? old! : CatalogFile.Parse(path, Catalog.IgnoredPrefixes);
                seen.Add(path);
                if (!unchanged)
                {
                    row.Size = size; row.Stamp = stamp; row.Location = location.Label;
                    row.TagSuffix = Catalog.TagSuffix;
                    // Keep the actor encoded in the filename; aliases belong to an explicit edit.
                    updates.Add(() =>
                    {
                        if (old != null) Catalog.Files.Remove(old);
                        Catalog.Files.Add(row);
                    });
                }
                await PublishAsync(force: seen.Count == 1);
                try
                {
                    using var video = await VideoSession.OpenAsync(path, DecodeBackend.Cpu, null, timeout, token);
                    var info = video.Metadata;
                    updates.Add(() =>
                    {
                        row.Width = info.Video.Width; row.Height = info.Video.Height;
                        row.Seconds = info.Duration?.TotalSeconds ?? 0;
                        row.Changed();
                    });
                }
                catch (Exception error) when (!token.IsCancellationRequested) { PostMediaLog("Info", file.Name, error.Message); }
                await PublishAsync();
            }
            await PublishAsync(force: true);
        }, token);
        token.ThrowIfCancellationRequested();
        Catalog.Files.RemoveAll(f => prior.ContainsKey(f.Path) && !seen.Contains(f.Path));
    }

    private string? catalogSortColumn;
    private ListSortDirection catalogSortDirection = ListSortDirection.Ascending;

    internal ListSortDirection SortCatalog(string column)
    {
        catalogSortDirection = catalogSortColumn == column && catalogSortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending : ListSortDirection.Ascending;
        catalogSortColumn = column;
        if (CatalogView is ListCollectionView view) ApplyCatalogSort(view);
        return catalogSortDirection;
    }

    private void ApplyCatalogSort(ListCollectionView view)
    {
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            view.GroupDescriptions.Clear();
            var column = catalogSortColumn ?? nameof(CatalogFile.Product);
            view.SortDescriptions.Add(new(column, catalogSortDirection));
            if (column == nameof(CatalogFile.Product))
                view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(CatalogFile.Product)));
            if (column == nameof(CatalogFile.LongEdge))
                view.SortDescriptions.Add(new(nameof(CatalogFile.ShortEdge), catalogSortDirection));
            if (column == nameof(CatalogFile.Width))
                view.SortDescriptions.Add(new(nameof(CatalogFile.Height), catalogSortDirection));
            if (column != nameof(CatalogFile.Name))
                view.SortDescriptions.Add(new(nameof(CatalogFile.Name), ListSortDirection.Ascending));
            view.SortDescriptions.Add(new(nameof(CatalogFile.Path), ListSortDirection.Ascending));
        }
    }

    private void RefreshCatalog()
    {
        foreach (var f in Catalog.Files)
        {
            var root = Catalog.RootFor(f.Path);
            var loc = Catalog.Locations.Find(l => PathComparer.Equals(root, l.Path));
            f.Location = loc?.Label ?? ""; f.Offline = loc?.Offline ?? true;
            f.TagSuffix = Catalog.TagSuffix;
            f.Conflict = f.Duplicate = f.Identical = false;
        }
        foreach (var group in Catalog.Files.Where(f => f.Number.Length > 0).GroupBy(f => (f.Product, f.Part)).Where(g => g.Count() > 1))
            foreach (var row in group) row.Duplicate = true;
        foreach (var group in Catalog.Files.Where(f => f.Size > 0).GroupBy(f => f.Size).Where(g => g.Count() > 1))
            foreach (var row in group) row.Duplicate = true;
        foreach (var group in Catalog.Files.Where(f => f.Hash.Length > 0).GroupBy(f => f.Hash).Where(g => g.Count() > 1))
            foreach (var row in group) row.Identical = true;
        var sources = Catalog.Files.Select(f => f.Path).ToHashSet(PathComparer);
        foreach (var group in Catalog.Files.Where(f => f.Proposed.Length > 0).GroupBy(f => Path.Combine(Path.GetDirectoryName(f.Path)!, f.Proposed), PathComparer))
            foreach (var row in group) row.Conflict = group.Count() > 1 || sources.Contains(group.Key) && !PathComparer.Equals(group.Key, row.Path);
        foreach (var f in Catalog.Files) f.Changed();
        UpdateRenamePreview();
        if (CatalogView?.SourceCollection != Catalog.Files)
        {
            var view = new ListCollectionView(Catalog.Files);
            ApplyCatalogSort(view);
            view.Filter = obj => obj is CatalogFile f &&
                (selectedFolder == null || InsideDirectory(f.Path, selectedFolder.Path)) &&
                (CatalogFilter == "All" || CatalogFilter == "Duplicate candidate" && f.Duplicate || CatalogFilter == "Needs review" && !f.ValidFields || f.NamingState == CatalogFilter || f.State == CatalogFilter) &&
                (CatalogQuery.Length == 0 || $"{f.Path} {f.Product} {f.Actor} {f.Tags}".Contains(CatalogQuery, StringComparison.OrdinalIgnoreCase));
            CatalogView = view;
        }
        else CatalogView.Refresh();
        OnPropertyChanged(nameof(Catalog)); SyncCatalogFolders();
        OnPropertyChanged(nameof(NumberChoices)); OnPropertyChanged(nameof(CodeChoices)); OnPropertyChanged(nameof(ActorChoices)); OnPropertyChanged(nameof(ActorCandidates)); OnPropertyChanged(nameof(PrefixChoices)); OnPropertyChanged(nameof(TagChoices));
    }

    [RelayCommand]
    private void ShowRelated()
    {
        var selection = CatalogSelection.ToArray();
        if (selection.Length == 0) return;
        var rows = Catalog.Files.Where(f => selection.Any(s =>
            (s.Number.Length > 0 && f.Product == s.Product && f.Part == s.Part) ||
            (s.Size > 0 && f.Size == s.Size))).OrderBy(f => f.Product).ThenBy(f => f.Name);
        var details = string.Join("\n\n", rows.Select(f =>
            $"{f.Path}\n{f.Details} · {UiLanguage.Text(f.State)}"));
        InspectCatalog?.Invoke(details);
    }
    internal Action<string>? InspectCatalog { get; set; }

    public System.Collections.ObjectModel.ObservableCollection<CatalogFolderNode> CatalogFolders { get; } = [];
    private CatalogFolderNode? selectedFolder;
    public bool CanEditLocation => CatalogEditable && selectedFolder?.IsRoot == true;
    private static bool InsideDirectory(string file, string parent) => file.StartsWith(
        parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal void SelectCatalogFolder(CatalogFolderNode? node)
    {
        if (node?.IsPlaceholder == true) return;
        selectedFolder = node;
        CatalogLocation = node?.IsRoot == true ? node.Location : null;
        OnPropertyChanged(nameof(CanEditLocation));
        CatalogView?.Refresh();
    }

    private void SyncCatalogFolders()
    {
        foreach (var stale in CatalogFolders.Where(n => !Catalog.Locations.Contains(n.Location)).ToArray())
        {
            if (selectedFolder?.Location == stale.Location) AllLocations();
            CatalogFolders.Remove(stale);
        }
        foreach (var location in Catalog.Locations)
        {
            var root = CatalogFolders.FirstOrDefault(n => n.Location == location);
            if (root == null) CatalogFolders.Add(new(location, location.Path));
            else root.RefreshLabel();
        }
    }

    internal async Task ExpandCatalogFolderAsync(CatalogFolderNode node)
    {
        if (node.Loading || node.IsPlaceholder || closed) return;
        node.Loading = true;
        var location = node.Location;
        try
        {
            string[]? live = null;
            try
            {
                live = await Task.Run(() => Directory.EnumerateDirectories(node.Path, "*", new EnumerationOptions
                {
                    IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
                }).ToArray());
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { if (!closed) AddLog("Info", node.Path, error.Message); }
            if (closed || !Catalog.Locations.Contains(location)) return;
            if (live != null)
            {
                location.KnownDirectories.RemoveAll(d => PathComparer.Equals(Path.GetDirectoryName(d), node.Path));
                location.KnownDirectories.AddRange(live);
            }
            var folders = live ?? location.KnownDirectories.Concat(Catalog.Files.Select(f => Path.GetDirectoryName(f.Path)!))
                .Where(d => InsideDirectory(d, node.Path))
                .Select(d => Path.Combine(node.Path, Path.GetRelativePath(node.Path,d).Split(Path.DirectorySeparatorChar)[0]))
                .Distinct(PathComparer).ToArray();
            var keep = folders.ToHashSet(PathComparer);
            foreach (var child in node.Children.Where(c => !keep.Contains(c.Path)).ToArray()) node.Children.Remove(child);
            foreach (var path in folders.Order(StringComparer.CurrentCultureIgnoreCase))
                if (!node.Children.Any(c => PathComparer.Equals(path,c.Path))) node.Children.Add(new(location,path));
            if (live == null && folders.Length == 0) node.Children.Add(new(location, "", true));
        }
        finally { node.Loading = false; }
    }

    [RelayCommand]
    private void EditCatalog(string? action)
    {
        if (CatalogBusy) return;
        if (action == "prefix")
        {
            var prefix = EditPrefix.Trim();
            if (prefix.Length == 0) return;
            if (!Catalog.IgnoredPrefixes.Contains(prefix, PathComparer)) Catalog.IgnoredPrefixes.Add(prefix);
            foreach (var row in Catalog.Files.Where(f => f.Code.Length == 0 && f.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                var parsed = CatalogFile.Parse(row.Path, Catalog.IgnoredPrefixes);
                row.Code = parsed.Code; row.Number = parsed.Number; row.Part = parsed.Part; row.Prefix = parsed.Prefix;
                if (row.Actor.Length == 0) row.Actor = parsed.Actor;
            }
            RefreshCatalog();
            _ = CatalogAction(_ => SaveCatalogAsync());
            return;
        }
        if (action == "rule") { RefreshCatalog(); _ = CatalogAction(_ => SaveCatalogAsync()); return; }
        var selection = CatalogSelection.ToArray();
        if (CatalogBusy || selection.Length == 0) return;
        if (action == "sequence" && selection.Length > 26) { CatalogStatus = UiLanguage.Text("Select up to 26 parts."); return; }
        for (int i = 0; i < selection.Length; i++)
        {
            var f = selection[i];
            if (action == "sequence") f.Part = ((char)('A' + i)).ToString();
            else if (action is "addTag" or "removeTag")
            {
                var tags = f.TagList.ToHashSet(PathComparer);
                foreach (var tag in EditTag.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    if (action == "addTag") tags.Add(tag); else tags.Remove(tag);
                f.Tags = string.Join(", ", tags.Order());
            }
            else
            {
                var previousActor = f.Actor;
                ApplyFields(f);
                if (f.Actor != previousActor) f.HasActorDraft = true;
            }
        }
        if (action == "fields" && ActorAlias.Trim().Length > 0 && EditActor.Trim().Length > 0)
            Catalog.Aliases[ActorAlias.Trim().ToUpperInvariant()] = EditActor.Trim();
        if (action == "fields")
        {
            if (EditActor.Trim().Length > 0 && !Catalog.Actors.Contains(EditActor.Trim(), PathComparer)) Catalog.Actors.Insert(0, EditActor.Trim());
            if (EditCode.Trim().Length > 0 && !Catalog.Codes.Contains(EditCode.Trim().ToUpperInvariant())) Catalog.Codes.Insert(0, EditCode.Trim().ToUpperInvariant());
        }
        RefreshCatalog();
        _ = CatalogAction(_ => SaveCatalogAsync());
    }

    [RelayCommand]
    private Task CompareCatalogAsync() => CatalogAction(async token =>
    {
        var selected = CatalogSelection.ToArray();
        var candidates = Catalog.Files.Where(f => !f.Offline && selected.Any(s => s.Size == f.Size)).GroupBy(f => f.Size).Where(g => g.Count() > 1).SelectMany(g => g).ToArray();
        if (candidates.Length == 0) { CatalogStatus = UiLanguage.Text("No equal-size candidates for selection."); return; }
        foreach (var f in candidates)
        {
            CatalogStatus = UiLanguage.Text("Comparing bytes") + " · " + f.Name;
            f.Hash = await Task.Run(async () =>
            {
                CheckIdentity(f);
                using var stream = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.SequentialScan | FileOptions.Asynchronous);
                var bytes = await SHA256.HashDataAsync(stream, token);
                CheckIdentity(f); return Convert.ToHexString(bytes);
            }, token);
        }
        RefreshCatalog(); await SaveCatalogAsync();
        CatalogStatus = UiLanguage.Format("{0} identical files", candidates.Count(f => f.Identical));
    });

    private static void CheckIdentity(CatalogFile f)
    {
        var info = new FileInfo(f.Path);
        if (!info.Exists || info.Length != f.Size || info.LastWriteTimeUtc.Ticks != f.Stamp)
            throw new IOException(UiLanguage.Text("Source changed. Refresh the catalog.") + "\n" + f.Path);
    }

    [RelayCommand(CanExecute = nameof(CanReviewCatalog))]
    private Task ReviewCatalogAsync() => CatalogAction(async token =>
    {
        try { await ReviewCatalogRenameAsync(token); }
        finally
        {
            CatalogRenameCanCancel = false;
            CatalogRenameRunning = false;
        }
    });

    private void UpdateCatalogRenameProgress(string status, int completed, int total)
    {
        CatalogRenameStatus = UiLanguage.Format(status, completed, total);
        CatalogRenameProgress = 100.0 * completed / total;
    }

    private async Task ReviewCatalogRenameAsync(CancellationToken token)
    {
        var drafts = ReviewRenameDrafts();
        var selected = drafts.Keys.ToArray();
        if (selected.Length == 0) return;
        if (selected.Any(f => !Catalog.Files.Contains(f) || f.Path != drafts[f].Source ||
            drafts[f].Proposed.Length == 0 || f.Offline && f.Name != drafts[f].Proposed))
            throw new IOException(UiLanguage.Text("Resolve missing fields, offline locations and conflicts first."));
        var selectedDestinations = selected.Where(f => drafts[f].Proposed.Length > 0)
            .Select(f => Path.Combine(Path.GetDirectoryName(f.Path)!, drafts[f].Proposed)).ToHashSet(PathComparer);
        var destinations = new HashSet<string>(PathComparer);
        foreach (var file in Catalog.Files)
        {
            var proposed = drafts.TryGetValue(file, out var draft) ? draft.Proposed : file.Proposed;
            if (proposed.Length == 0) continue;
            var path = Path.Combine(Path.GetDirectoryName(file.Path)!, proposed);
            if (!destinations.Add(path) && selectedDestinations.Contains(path))
                throw new IOException(UiLanguage.Text("Conflicting output names") + "\n" + path);
        }
        var edited = selected.Where(f => f.Name != drafts[f].Proposed).ToArray();
        if (edited.Length == 0) { CatalogStatus = UiLanguage.Text("No filename changes."); return; }
        UpdateCatalogRenameProgress("Preparing rename · {0}/{1} videos", 0, edited.Length);
        CatalogRenameRunning = true;
        CatalogRenameCanCancel = true;
        await renameGate.WaitAsync(token);
        try
        {
            List<PreparedRename> plans = [];
            foreach (var f in edited)
            {
                token.ThrowIfCancellationRequested();
                var proposed = drafts[f].Proposed;
                if (!IsValidRenameName(proposed))
                    throw new ArgumentException(UiLanguage.Text("Invalid Windows filename.") + "\n" + proposed);
                var target = Path.Combine(Path.GetDirectoryName(f.Path)!, proposed);
                var item = Media.FirstOrDefault(m => PathComparer.Equals(m.Path, f.Path)) ?? new MediaItem(f.Path, "");
                await ApplyMediaRenameAsync(item, target, false, plans, Media.Contains(item) ? libraryRoot : Catalog.RootFor(f.Path), token);
                token.ThrowIfCancellationRequested();
                UpdateCatalogRenameProgress("Preparing rename · {0}/{1} videos", plans.Count, edited.Length);
            }
            var moves = plans.SelectMany(p => p.Files).ToList();
            if (moves.Select(p => p.Key).Distinct(PathComparer).Count() != moves.Count || moves.Select(p => p.Value).Distinct(PathComparer).Count() != moves.Count)
                throw new IOException(UiLanguage.Text("Conflicting output names"));
            var identities = await Task.Run(() => moves.ToDictionary(m => m.Key, m =>
            {
                token.ThrowIfCancellationRequested();
                var file = new FileInfo(m.Key);
                return (file.Length, file.LastWriteTimeUtc);
            }, PathComparer), token);
            token.ThrowIfCancellationRequested();
            if (closed || ConfirmFileRenames?.Invoke(edited.Length, moves) != true) return;
            if (QueueBusy || CheckingQueue || OutputBusy || PreviewRunning) throw new IOException(UiLanguage.Text("Finish active processing before renaming files."));
            CatalogRenameStatus = UiLanguage.Text("Checking files before rename…");
            CatalogRenameProgress = 0;
            IProgress<int> progress = new Progress<int>(count =>
            {
                if (CatalogRenameCanCancel)
                    UpdateCatalogRenameProgress("Renaming files · {0}/{1}", count, moves.Count);
            });
            await Task.Run(() =>
            {
                foreach (var f in edited)
                {
                    token.ThrowIfCancellationRequested();
                    CheckIdentity(f);
                }
                foreach (var (path, identity) in identities)
                {
                    token.ThrowIfCancellationRequested();
                    var file = new FileInfo(path);
                    if (!file.Exists || (file.Length, file.LastWriteTimeUtc) != identity)
                        throw new IOException(UiLanguage.Text("Source changed. Refresh the catalog.") + "\n" + path);
                }
                progress.Report(0);
                MoveRenameGroup(moves, token, progress);
            }, token);
            CatalogRenameCanCancel = false;
            UpdateCatalogRenameProgress("Updating catalog · {0}/{1} videos", 0, plans.Count);
            foreach (var f in edited)
            {
                var draft = drafts[f];
                f.CustomNameStem = draft.CustomStem;
                if (draft.Fields is { } fields)
                {
                    f.Code = fields.Code;
                    f.Number = fields.Number;
                    f.Part = fields.Part;
                    f.Actor = fields.Actor;
                    f.HasActorDraft = false;
                }
                scheduledRenames.Remove(f);
            }
            for (var i = 0; i < plans.Count; i++)
            {
                await plans[i].Update();
                UpdateCatalogRenameProgress("Updating catalog · {0}/{1} videos", i + 1, plans.Count);
            }
            SelectCatalogFiles(CatalogSelection);
            RefreshCatalog(); await SaveCatalogAsync();
            CatalogStatus = UiLanguage.Format("{0} files renamed", moves.Count);
        }
        finally { renameGate.Release(); }
    }
    internal Func<int, IReadOnlyList<KeyValuePair<string, string>>, bool>? ConfirmFileRenames { get; set; }
    internal Func<string, bool>? ConfirmCatalog { get; set; }
}
