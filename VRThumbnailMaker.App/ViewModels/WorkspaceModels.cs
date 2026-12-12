using System.IO;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using VRThumbnailMaker.Core.Models;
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

    internal static string ResolutionTier(int width, int height)
    {
        if (width <= 0 || height <= 0) return "";
        var longEdge = Math.Max(width, height);
        return longEdge switch
        {
            11520 or 12288 => "12K",
            9600 or 10240 => "10K",
            7680 or 8192 => "8K",
            6720 or 7168 => "7K",
            6144 => "6K",
            5760 => "5.7K",
            5120 => "5K",
            3840 or 4096 => "4K",
            4320 when Math.Min(width, height) == 2160 => "4K",
            2880 or 3072 => "3K",
            2560 when Math.Min(width, height) == 1440 => "QHD",
            2048 => "2K",
            1920 when Math.Min(width, height) == 1080 => "FHD",
            1280 when Math.Min(width, height) == 720 => "HD",
            _ => ""
        };
    }

    internal void SetVideoDetails(string value)
    {
        hasVideoDetails = true;
        // Older library-cache entries start with the encoded dimensions as well.
        var dimensions = value.Split('·', 2)[0].Split('×');
        var tier = dimensions.Length == 2 && int.TryParse(dimensions[0], out var width) &&
            int.TryParse(dimensions[1], out var height) ? ResolutionTier(width, height) : "";
        Details = tier.Length == 0 ? value : $"{tier} · {value}";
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
    [ObservableProperty] private string? collisionOverride;
    public bool RetryRequested { get; set; }
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset? Finished { get; set; }
}

public sealed partial class QueueItem(string source, bool sample, IReadOnlyList<QueueOutput> outputs, VrOptions correction, string collision) : ObservableObject
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Source { get; private set; } = source;
    internal void RenameSource(string value) { Source = value; OnPropertyChanged(nameof(Source)); OnPropertyChanged(nameof(Name)); }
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
    [ObservableProperty] private string stereoLayout = "Auto";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaximumSourceHorizontal), nameof(MaximumSourceVertical))]
    private string inputMode = "Legacy";
    private InputProjection SelectedInputProjection => Enum.TryParse<InputProjection>(InputMode, out var input) ? input : InputProjection.Legacy;
    public int MaximumSourceHorizontal => ProjectionGeometry.SourceFovLimits(SelectedInputProjection).Horizontal;
    public int MaximumSourceVertical => ProjectionGeometry.SourceFovLimits(SelectedInputProjection).Vertical;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaximumOutputFov))]
    [NotifyPropertyChangedFor(nameof(UsesLegacyOutput))]
    [NotifyPropertyChangedFor(nameof(AllowsOrientation))]
    [NotifyPropertyChangedFor(nameof(AllowsManualFov))]
    private string outputMode = "Legacy";
    [ObservableProperty] private double sourceHorizontal = 180;
    [ObservableProperty] private double sourceVertical = 180;
    [ObservableProperty] private double outputVertical;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AllowsManualFov))]
    private bool useSourceFov;
    [ObservableProperty] private double paniniDistance = 1;
    [ObservableProperty] private double verticalCompression;
    [ObservableProperty] private double lensCenterX = .5;
    [ObservableProperty] private double lensCenterY = .5;
    [ObservableProperty] private double lensRadius = .5;
    [ObservableProperty] private bool useRightLens;
    [ObservableProperty] private double rightLensCenterX = .5;
    [ObservableProperty] private double rightLensCenterY = .5;
    [ObservableProperty] private double rightLensRadius = .5;
    [ObservableProperty] private double maskLeft;
    [ObservableProperty] private double maskTop;
    [ObservableProperty] private double maskRight;
    [ObservableProperty] private double maskBottom;
    public static string[] StereoLayouts { get; } = ["Auto", "Mono", "SBS", "Top-Bottom"];
    public static string[] InputModes { get; } = ["Legacy", "Auto", "Rectilinear", "Equirectangular", "Cylindrical",
        "Equidistant", "Equisolid", "Stereographic", "Orthographic", "Cubemap", "Eac"];
    public static string[] OutputModes { get; } = ["Legacy", "Rectilinear", "Cylindrical", "Panini", "Equirectangular", "Original"];
    public static string[] InputProjectionPresets { get; } = ["SBS Equirectangular 180°", "SBS Equirectangular 360°",
        "SBS Fisheye 180°", "SBS Fisheye 190°", "SBS Fisheye 200°", "SBS Fisheye 220°"];
    public static string[] OutputProjectionPresets { get; } = ["Natural View", "Wide View 110°", "Ultra Wide View",
        "Wide Panorama", "Full Panorama", "Full Spherical View", "Original Single Eye"];
    internal bool IsLoading { get; private set; }
    private string? inputProjectionPreset;
    private string? outputProjectionPreset;
    [System.Text.Json.Serialization.JsonIgnore]
    public string? InputProjectionPreset
    {
        get => inputProjectionPreset;
        set
        {
            if (inputProjectionPreset == value) return;
            inputProjectionPreset = value;
            ApplyInputProjectionPreset(value);
            OnPropertyChanged();
        }
    }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? OutputProjectionPreset
    {
        get => outputProjectionPreset;
        set
        {
            if (outputProjectionPreset == value) return;
            outputProjectionPreset = value;
            ApplyOutputProjectionPreset(value);
            OnPropertyChanged();
        }
    }
    public string? SavedInputProjectionPreset { get => inputProjectionPreset; init => inputProjectionPreset = value; }
    public string? SavedOutputProjectionPreset { get => outputProjectionPreset; init => outputProjectionPreset = value; }

    private void ApplyInputProjectionPreset(string? value)
    {
        if (IsLoading || value is null || !InputProjectionPresets.Contains(value)) return;
        StereoLayout = "SBS";
        if (Eye == "None") Eye = "Left";
        InputMode = value.Contains("Fisheye", StringComparison.Ordinal) ? "Equidistant" : "Equirectangular";
        SourceHorizontal = value switch
        {
            "SBS Equirectangular 360°" => 360,
            "SBS Fisheye 190°" => 190,
            "SBS Fisheye 200°" => 200,
            "SBS Fisheye 220°" => 220,
            _ => 180
        };
        SourceVertical = InputMode == "Equidistant" ? SourceHorizontal : 180;
    }

    private void ApplyOutputProjectionPreset(string? value)
    {
        if (IsLoading || value is null || !OutputProjectionPresets.Contains(value)) return;
        var (mode, horizontal) = value switch
        {
            "Natural View" => ("Rectilinear", 90d),
            "Wide View 110°" => ("Rectilinear", 110d),
            "Ultra Wide View" => ("Panini", 130d),
            "Wide Panorama" => ("Panini", 150d),
            "Full Panorama" => ("Cylindrical", 180d),
            "Full Spherical View" => ("Equirectangular", SourceHorizontal),
            _ => ("Original", Fov)
        };
        OutputMode = mode;
        if (mode == "Original" && Eye == "None") Eye = "Auto";
        Fov = horizontal;
        OutputVertical = value == "Full Spherical View" ? Math.Min(SourceVertical, 180) : 0;
        UseSourceFov = value == "Full Spherical View";
        PaniniDistance = 1;
        VerticalCompression = 0;
    }
    public double MaximumOutputFov => OutputMode switch
    {
        "Rectilinear" => 179,
        "Cylindrical" or "Equirectangular" => 360,
        _ => VrTransform.MaximumHorizontalFov
    };
    public bool UsesLegacyOutput => OutputMode == "Legacy";
    public bool AllowsOrientation => OutputMode != "Original";
    public bool AllowsManualFov => AllowsOrientation && !(OutputMode == "Equirectangular" && UseSourceFov);

    public static string[] Eyes { get; } = ["Auto", "Left", "Right", "None"];
    public static string[] Projections { get; } = ["Auto", "Fisheye 180°", "Equirectangular 180°", "None"];

    [ObservableProperty] private bool wideView;
    [ObservableProperty] private double centerMagnification = 100;
    [ObservableProperty] private double edgeStretchCorrection;
    [ObservableProperty] private string edgeMode = "Horizontal";
    public static string[] EdgeModes { get; } = ["Horizontal", "Radial"];
    [ObservableProperty] private string previewAspect = "16:9";

    public static string[] PreviewAspects { get; } = ["16:9", "4:3", "3:4", "1:1", "9:16", "21:9"];

    public VrOptions Copy() { var copy = new VrOptions(); copy.Load(this); return copy; }

    public void Load(VrOptions source)
    {
        IsLoading = true;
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
        StereoLayout = source.StereoLayout;
        InputMode = source.InputMode;
        OutputMode = source.OutputMode;
        SourceHorizontal = source.SourceHorizontal;
        SourceVertical = source.SourceVertical;
        OutputVertical = source.OutputVertical;
        UseSourceFov = source.UseSourceFov;
        PaniniDistance = source.PaniniDistance;
        VerticalCompression = source.VerticalCompression;
        LensCenterX = source.LensCenterX;
        LensCenterY = source.LensCenterY;
        LensRadius = source.LensRadius;
        UseRightLens = source.UseRightLens;
        RightLensCenterX = source.RightLensCenterX;
        RightLensCenterY = source.RightLensCenterY;
        RightLensRadius = source.RightLensRadius;
        MaskLeft = source.MaskLeft;
        MaskTop = source.MaskTop;
        MaskRight = source.MaskRight;
        MaskBottom = source.MaskBottom;
        InputProjectionPreset = source.InputProjectionPreset;
        OutputProjectionPreset = source.OutputProjectionPreset;
        IsLoading = false;
    }
}

public sealed partial class OutputOption : ObservableObject
{
    public string Title { get; init; } = "";
    public string Type { get; init; } = "";
    public string Extension => Type == "sheet" ? SavePng ? "png" : "jpg" : Format.ToString().ToLowerInvariant();
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Extension), nameof(ShowImageQuality))]
    private bool savePng;
    public bool IsMp4 => IsAnimated && Format == AnimationFormat.Mp4;
    public bool IsGif => IsAnimated && Format == AnimationFormat.Gif;
    public bool ShowImageQuality => !IsMp4 && !IsGif && !(Type == "sheet" && SavePng);
    public bool ShowFps => HasFps || IsMp4;
    public bool ShowLoop => IsAnimated && !IsMp4;
    public bool ShowAdvancedVideoOptions => IsMp4 && Encoder != "libopenh264";
    public bool IsBitrate => Encoder == "libopenh264" || RateMode == "Bitrate";
    public bool IsQuality => !IsBitrate;
    public static AnimationFormat[] AnimationFormats { get; } = [AnimationFormat.WebP, AnimationFormat.Gif, AnimationFormat.Mp4];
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
        if (!output.IsAnimated && !Pattern.Contains("{ext}", StringComparison.Ordinal) &&
            Path.GetExtension(result).ToLowerInvariant() is ".jpg" or ".png")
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
