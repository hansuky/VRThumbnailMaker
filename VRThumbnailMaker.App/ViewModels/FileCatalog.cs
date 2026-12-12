using System.IO;

using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;

namespace VRThumbnailMaker.App.ViewModels;

public sealed partial class CatalogFile : ObservableObject
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public long Stamp { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double Seconds { get; set; }
    public string Hash { get; set; } = "";
    public string Code { get; set; } = "";
    public string Number { get; set; } = "";
    public string Part { get; set; } = "";
    public string Actor { get; set; } = "";
    public bool HasActorDraft { get; set; }

    internal void ReadNamedActor()
    {
        if (HasActorDraft || Name == Proposed) return;
        var named = Parse(Path).Actor;
        if (named.Length > 0) Actor = named;
    }
    public string Tags { get; set; } = "";
    public string Prefix { get; set; } = "";
    public string? CustomNameStem { get; set; }
    [JsonIgnore] public string Name => System.IO.Path.GetFileName(Path);
    [JsonIgnore] public string Product => Code.Length == 0 ? "—" : $"{Code}-{Number}";
    [JsonIgnore] public string Tier => MediaItem.ResolutionTier(Width, Height);
    [JsonIgnore] public string Resolution => Tier.Length > 0 ? Tier : Width > 0 ? $"{Width}x{Height}" : "";
    [JsonIgnore] public string NamingSortText => Localization.UiLanguage.Text(NamingState);
    [JsonIgnore] public string StatusSortText => Localization.UiLanguage.Text(State);
    [JsonIgnore] public int LongEdge => Math.Max(Width, Height);
    [JsonIgnore] public int ShortEdge => Math.Min(Width, Height);
    [JsonIgnore] public string Dimensions => $"{Width} × {Height}";
    [JsonIgnore] public string DurationText => TimeSpan.FromSeconds(Seconds).ToString(@"hh\:mm\:ss");
    [JsonIgnore] public string SizeText => $"{Size / 1048576d:N1} MiB";
    [JsonIgnore] public string Details => $"{Width} × {Height} · {TimeSpan.FromSeconds(Seconds):hh\\:mm\\:ss} · {Size / 1048576d:N1} MiB";
    [JsonIgnore] public string Location { get; set; } = "";
    [JsonIgnore] public string TagSuffix { get; set; } = "";
    [JsonIgnore]
    public string Proposed => CustomNameStem is not null ? CustomNameStem + System.IO.Path.GetExtension(Path) : PatternName;
    [JsonIgnore]
    public string PatternName => !ValidFields ? "" : $"{Product}{(Part.Length == 0 ? "" : "-" + Part)}_{Resolution}_{Actor}" +
        (TagSuffix.Length > 0 && TagList.Contains(TagSuffix, StringComparer.OrdinalIgnoreCase) ? "_" + TagSuffix : "") + System.IO.Path.GetExtension(Path);
    [JsonIgnore] public IEnumerable<string> TagList => Tags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    [JsonIgnore]
    public bool ValidFields => Regex.IsMatch(Code, "^[A-Z0-9]+$") && Regex.IsMatch(Number, "^[0-9]+$") &&
        Regex.IsMatch(Part, "^[A-Z]?$") && Resolution.Length > 0 && !string.IsNullOrWhiteSpace(Actor);
    private string? editingName;
    [JsonIgnore] public string NamingState => (editingName ?? Proposed) switch
    {
        "" => "Needs review",
        var name when name == Name => "Name already applied",
        _ => "Rename pending"
    };
    internal void SetEditingName(string? name)
    {
        if (editingName == name) return;
        editingName = name;
        OnPropertyChanged(nameof(NamingState));
    }

    [JsonIgnore] public bool Duplicate { get; set; }
    [JsonIgnore] public bool Identical { get; set; }
    [JsonIgnore] public bool Conflict { get; set; }
    [JsonIgnore] public bool Offline { get; set; }
    [JsonIgnore]
    public string State => Offline ? "Offline" : Conflict ? "Name conflict" : Identical ? "Identical bytes" :
        Duplicate ? "Duplicate candidate" : !ValidFields ? "Needs review" : "";
    internal void Changed() => OnPropertyChanged(string.Empty);

    internal static CatalogFile Parse(string path, IEnumerable<string>? ignoredPrefixes = null)
    {
        var row = new CatalogFile { Path = path };
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        var prefix = ignoredPrefixes?.Where(p => p.Length > 0 && stem.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Length).FirstOrDefault();
        if (prefix is not null) { row.Prefix = prefix; stem = stem[prefix.Length..]; }
        var at = stem.LastIndexOf('@');
        if (at >= 0) { row.Prefix += stem[..(at + 1)]; stem = stem[(at + 1)..]; }
        var match = Regex.Match(stem, @"^(?:(?<code>[0-9]*[a-z][a-z0-9]*)[ -](?<number>\d+)|(?<code>[0-9]*[a-z][a-z0-9]*?)(?<number>\d+))(?=$|[ _.-])(?<tail>.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return row;
        row.Code = match.Groups["code"].Value.ToUpperInvariant();
        row.Number = match.Groups["number"].Value;
        var tail = match.Groups["tail"].Value;
        var part = Regex.Match(tail, @"^[ _.-]+(?:part\s*)?(?<p>[a-z]|\d{1,2})(?=$|[ _.-])", RegexOptions.IgnoreCase);
        if (part.Success)
        {
            var p = part.Groups["p"].Value;
            if (!int.TryParse(p, out var n)) row.Part = p.ToUpperInvariant();
            else if (n is >= 1 and <= 26) row.Part = ((char)('A' + n - 1)).ToString();
            tail = tail[part.Length..];
        }
        var actor = Regex.Match(tail, @"^_(?:\d+(?:\.\d+)?K|\d+x\d+|FHD|QHD|HD)_(?<actor>[^_]+)(?:_.*)?$", RegexOptions.IgnoreCase);
        if (actor.Success) row.Actor = actor.Groups["actor"].Value;
        else if (row.Part.Length > 0 && tail.StartsWith('_'))
        {
            // Some sources put the performer immediately after the part, without a resolution field.
            var name = tail[1..].Trim();
            if (Regex.IsMatch(name, @"^\p{L}[\p{L}\p{M}]*(?:[ '’.-]+[\p{L}\p{M}]+)*$") &&
                !Regex.IsMatch(name, @"\b(?:HD|FHD|QHD|UHD|SBS|VR|HEVC|AVC|HDR|SDR|remux|preview|sample|trailer|uncensored|decensored)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                row.Actor = name;
        }
        return row;
    }
}

public sealed partial class CatalogFolderNode : ObservableObject
{
    public CatalogFolderNode(CatalogLocation location, string path, bool placeholder = false)
    {
        Location = location;
        Path = path;
        IsPlaceholder = placeholder;
        if (!placeholder) Children.Add(new CatalogFolderNode(location, "", true));
    }
    public CatalogLocation Location { get; }
    public string Path { get; }
    public bool IsPlaceholder { get; }
    public bool IsRoot => Path == Location.Path;
    public string Label => IsPlaceholder ? "…" : IsRoot ? Location.ToString() : System.IO.Path.GetFileName(Path);
    public System.Collections.ObjectModel.ObservableCollection<CatalogFolderNode> Children { get; } = [];
    [ObservableProperty] private bool isSelected;
    internal bool Loading { get; set; }
    internal void RefreshLabel() => OnPropertyChanged(nameof(Label));
}

public sealed class CatalogLocation
{
    public string Path { get; set; } = "";
    public string Label { get; set; } = "";
    public bool Offline { get; set; }
    public List<string> KnownDirectories { get; set; } = [];
    public override string ToString() => Offline ? $"{Label} · {Localization.UiLanguage.Text("Offline")}" : Label;
}

public sealed class FileCatalog
{
    public List<CatalogLocation> Locations { get; set; } = [];
    public List<CatalogFile> Files { get; set; } = [];
    public List<string> IgnoredPrefixes { get; set; } = [];
    public List<string> Actors { get; set; } = [];
    public List<string> Codes { get; set; } = [];
    public Dictionary<string, string> Aliases { get; set; } = [];
    public string TagSuffix { get; set; } = "";
    internal string? RootFor(string path) => Locations.FirstOrDefault(l =>
        path.StartsWith(System.IO.Path.TrimEndingDirectorySeparator(l.Path).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))?.Path;
    internal void TrackRename(string source, string target)
    {
        var row = Files.Find(f => string.Equals(f.Path, source, StringComparison.OrdinalIgnoreCase));
        if (row is null) return;
        row.Path = target;
        if (row.CustomNameStem is not null && row.Name != row.Proposed) row.CustomNameStem = null;
        row.HasActorDraft = false;
        row.ReadNamedActor();
        row.Changed();
    }
}
