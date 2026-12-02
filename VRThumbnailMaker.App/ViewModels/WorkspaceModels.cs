using System.IO;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using VRThumbnailMaker.Media.Thumbnails;
using VRThumbnailMaker.Media.Encoding;

namespace VRThumbnailMaker.App.ViewModels;

public sealed partial class MediaItem(string path, string details, bool sample = false, double duration = 0) : ObservableObject
{
    public string Path { get; } = path;
    public bool Sample { get; } = sample;
    public double Duration { get; } = duration;
    public string Name => System.IO.Path.GetFileName(Path);
    [ObservableProperty] private string details = details;
    [ObservableProperty] private string outputStatus = sample ? "Sample · no output" : "Output check pending";
    [ObservableProperty] private System.Windows.Media.Imaging.BitmapSource? thumbnail;
    internal bool LibraryLoading { get; set; }
    internal bool LibraryLoaded { get; set; }
    internal bool LibraryVisible { get; set; }
    internal (long Size, long Stamp)? Identity { get; set; }

    private bool hasVideoDetails;

    internal void SetFileDetails(string value)
    {
        if (!hasVideoDetails)
            Details = value;
    }

    internal void SetVideoDetails(string value)
    {
        hasVideoDetails = true;
        Details = value;
    }
}

public sealed record LibraryFolder(string Path, bool Network, bool IsChild = false)
{
    internal bool Loaded { get; set; }
    public System.Collections.ObjectModel.ObservableCollection<LibraryFolder> Children { get; } = [];
    public string Label => IsChild ? System.IO.Path.GetFileName(Path) : $"{(Network ? "Network" : "Local")}  ·  {Path}";
}

public sealed partial class QueueOutput(string label, string path, OutputOption settings) : ObservableObject
{
    public string Label { get; } = label;
    public string Path { get; private set; } = path;
    internal void SetPath(string value) { Path = value; OnPropertyChanged(nameof(Path)); }
    public OutputOption Settings { get; } = settings;
    public string Pattern { get; init; } = "";
    [ObservableProperty] private string status = "Pending";
    [ObservableProperty] private int progress;
    [ObservableProperty] private string? resultPath;
    [ObservableProperty] private string? error;
    [ObservableProperty] private long? resultBytes;
    [ObservableProperty] private string? actualEncoder;
    [ObservableProperty] private string? encoderFallback;
    [ObservableProperty] private double? encodingSeconds;
    public string? CollisionOverride { get; set; }
    public bool RetryRequested { get; set; }
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset? Finished { get; set; }
}

public sealed partial class QueueItem(string source, bool sample, IReadOnlyList<QueueOutput> outputs, VrOptions correction, string collision) : ObservableObject
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Source { get; } = source;
    public bool Sample { get; } = sample;
    public IReadOnlyList<QueueOutput> Outputs { get; } = outputs;
    public VrOptions Correction { get; set; } = correction;
    public string Collision { get; } = collision;
    public DateTimeOffset Registered { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset? Finished { get; set; }
    public long? SourceSize { get; set; }
    public long? SourceStamp { get; set; }
    public int Retries { get; set; }
    public string Name => Path.GetFileName(Source);
    [ObservableProperty] private string status = "Pending";
    [ObservableProperty] private int progress;
    [ObservableProperty] private string stage = "";
    [ObservableProperty] private string elapsed = "";
}

public sealed record LogEntry(string Time, string Level, string Subject, string Message);

public sealed partial class VrOptions : ObservableObject
{
    [ObservableProperty] private string eye = "Auto";
    [ObservableProperty] private string projection = "Auto";
    [ObservableProperty] private double fov = 90;
    [ObservableProperty] private double yaw;
    [ObservableProperty] private double pitch;
    [ObservableProperty] private double roll;

    public static string[] Eyes { get; } = ["Auto", "Left", "Right", "None"];
    public static string[] Projections { get; } = ["Auto", "Fisheye 180°", "Equirectangular 180°", "None"];

    [ObservableProperty] private bool wideView;
    [ObservableProperty] private double centerMagnification = 100;
    [ObservableProperty] private double edgeStretchCorrection;
    [ObservableProperty] private string edgeMode = "Horizontal";
    public static string[] EdgeModes { get; } = ["Horizontal", "Radial"];
    [ObservableProperty] private string previewAspect = "16:9";

    public static string[] PreviewAspects { get; } = ["16:9", "4:3", "1:1", "9:16", "21:9"];

    public VrOptions Copy() { var copy = new VrOptions(); copy.Load(this); return copy; }

    public void Load(VrOptions source)
    {
        Eye = source.Eye;
        Projection = source.Projection;
        WideView = source.WideView;
        CenterMagnification = source.CenterMagnification;
        EdgeStretchCorrection = source.EdgeStretchCorrection;
        EdgeMode = source.EdgeMode;
        PreviewAspect = source.PreviewAspect;
        Fov = source.Fov;
        Yaw = source.Yaw;
        Pitch = source.Pitch;
        Roll = source.Roll;
    }
}

public sealed partial class OutputOption : ObservableObject
{
    public string Title { get; init; } = "";
    public string Type { get; init; } = "";
    public string Extension => Type == "sheet" ? "jpg" : Format.ToString().ToLowerInvariant();
    public bool IsMp4 => IsAnimated && Format == AnimationFormat.Mp4;
    public bool IsGif => IsAnimated && Format == AnimationFormat.Gif;
    public bool ShowImageQuality => !IsMp4 && !IsGif;
    public bool ShowFps => HasFps || IsMp4;
    public bool ShowLoop => IsAnimated && !IsMp4;
    public bool ShowAdvancedVideoOptions => IsMp4 && Encoder != "libopenh264";
    public bool IsBitrate => Encoder == "libopenh264" || RateMode == "Bitrate";
    public bool IsQuality => !IsBitrate;
    public static AnimationFormat[] AnimationFormats { get; } = Enum.GetValues<AnimationFormat>();
    public static string[] VideoCodecs { get; } = ["H.264", "HEVC", "AV1"];
    public static string[] EncoderDevices { get; } = ["Automatic", "GPU", "CPU"];
    public static string[] RateModes { get; } = ["Quality", "Bitrate"];
    public static string[] Speeds { get; } = ["Fast", "Balanced", "Slow"];
    public static int[] GifColorCounts { get; } = [16, 32, 64, 128, 256];
    public static string[] DitherModes { get; } = ["None", "Bayer"];
    [System.Text.Json.Serialization.JsonIgnore]
    public string[] AvailableEncoders => ["Automatic", .. AnimationEncoder.Available(Codec, EncoderDevice, cpuFallback: true)];
    internal void RefreshEncoders() => OnPropertyChanged(nameof(AvailableEncoders));
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Extension), nameof(IsMp4), nameof(IsGif), nameof(ShowImageQuality), nameof(ShowFps), nameof(ShowLoop), nameof(ShowAdvancedVideoOptions))]
    private AnimationFormat format;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(AvailableEncoders))] private string codec = "H.264";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(AvailableEncoders))] private string encoderDevice = "Automatic";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAdvancedVideoOptions), nameof(IsBitrate), nameof(IsQuality))]
    private string encoder = "Automatic";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBitrate), nameof(IsQuality))]
    private string rateMode = "Quality";
    [ObservableProperty] private int videoQuality = 23;
    [ObservableProperty] private int bitrate = 2000;
    [ObservableProperty] private string speed = "Balanced";
    [ObservableProperty] private int gifColors = 256;
    [ObservableProperty] private string gifDither = "Bayer";
    public bool IsGrid => Type is "sheet" or "grid";
    public bool IsSlideshow => Type == "slideshow";
    public bool IsClip => Type == "preview";
    public bool HasFps => Type is "preview" or "grid";
    public bool IsGridAnimation => Type == "grid";
    public bool IsAnimated => Type != "sheet";
    [ObservableProperty] private bool enabled;
    [ObservableProperty] private int cols = 4;
    [ObservableProperty] private int rows = 3;
    [ObservableProperty] private int width = 1920;
    [ObservableProperty] private int height = 1080;
    [ObservableProperty] private string aspect = "16:9";
    [ObservableProperty] private int gap = 4;
    [ObservableProperty] private int margin = 8;
    [ObservableProperty] private int sceneCount = 12;
    [ObservableProperty] private double excludeStart;
    [ObservableProperty] private double excludeEnd;
    [ObservableProperty] private string background = "#101318";
    [ObservableProperty] private bool timestamps = true;
    [ObservableProperty] private bool videoInfo;
    [ObservableProperty] private int quality = 90;
    [ObservableProperty] private int fps = 12;
    [ObservableProperty] private int sceneMilliseconds = 1000;
    [ObservableProperty] private double clipSeconds = 2;
    [ObservableProperty] private int clipCount = 4;
    [ObservableProperty] private double motionSeconds = 3;
    [ObservableProperty] private bool loop = true;
}

public sealed partial class NamingRule : ObservableObject
{
    public string Title { get; init; } = "";
    [ObservableProperty] private string pattern = "";
    [ObservableProperty] [property: System.Text.Json.Serialization.JsonIgnore] private string preview = "";

    public static NamingRule[] Defaults() =>
    [
        new() { Title = "A · Contact Sheet", Pattern = "{filename}.jpg" },
        new() { Title = "B · Scene WebP", Pattern = "{filename}.slideshow.webp" },
        new() { Title = "C · Clip WebP", Pattern = "{filename}.preview.webp" },
        new() { Title = "D · Motion Grid", Pattern = "{filename}.grid.webp" }
    ];

    public static string[] Tokens { get; } = ["filename", "type", "cols", "rows", "width", "height", "eye", "fov", "fps", "date", "format", "codec", "ext"];

    public string Resolve(string source, OutputOption output, VrOptions vr, DateTime? date = null)
    {
        Dictionary<string, string?> values = new(StringComparer.Ordinal)
        {
            ["filename"] = Path.GetFileNameWithoutExtension(source),
            ["type"] = output.Type, ["ext"] = output.Extension,
            ["format"] = output.Extension,
            ["codec"] = output.IsMp4 ? output.Codec switch { "H.264" => "h264", "HEVC" => "hevc", "AV1" => "av1", _ => null } : null,
            ["cols"] = output.IsGrid ? output.Cols.ToString() : null,
            ["rows"] = output.IsGrid ? output.Rows.ToString() : null,
            ["width"] = output.Width.ToString(), ["height"] = output.Height.ToString(),
            ["eye"] = vr.Eye.ToLowerInvariant(), ["fov"] = FormattableString.Invariant($"{vr.Fov:0.#}"),
            ["fps"] = output.ShowFps ? output.Fps.ToString() : null,
            ["date"] = (date ?? DateTime.Today).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
        };

        var result = Regex.Replace(Pattern, @"\{([^{}]+)\}", match =>
            values.TryGetValue(match.Groups[1].Value, out var value) && value is not null
                ? value : throw new ArgumentException($"Unavailable variable: {match.Value}"));
        if (output.IsAnimated && !Pattern.Contains("{ext}", StringComparison.Ordinal) &&
            Path.GetExtension(result).ToLowerInvariant() is ".webp" or ".gif" or ".mp4")
            result = Path.ChangeExtension(result, output.Extension);
        if (result.Length is < 1 or > 255 || result.EndsWith('.') || result.EndsWith(' ') ||
            result.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || result.Contains('{') || result.Contains('}') ||
            Regex.IsMatch(result.Split('.')[0].TrimEnd(), @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$", RegexOptions.IgnoreCase))
            throw new ArgumentException("Invalid Windows filename.");
        if (!Path.GetExtension(result).Equals("." + output.Extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Expected .{output.Extension} extension.");
        return result;
    }
}
