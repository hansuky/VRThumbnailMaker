using System.Globalization;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using VRThumbnailMaker.Media.Thumbnails;

namespace VRThumbnailMaker.App.ViewModels;

public sealed partial class OutputOption
{
    private const string CustomAspect = "Custom ratio";
    private const string KeepWidth = "Calculate height from width";
    private const string KeepHeight = "Calculate width from height";
    public static string[] CellAspects { get; } = [.. VrOptions.PreviewAspects, CustomAspect];
    public static string[] SizeModes { get; } = ["Manual size", KeepWidth, KeepHeight];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditWidth), nameof(CanEditHeight))]
    private string sizeMode = "Manual size";

    [ObservableProperty]
    [property: JsonIgnore]
    private string autoSizeStatus = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedCellAspect), nameof(IsCustomAspect))]
    private bool customAspectSelected;

    private bool adjustingSize;

    [JsonIgnore] public bool CanEditWidth => SizeMode != KeepHeight;
    [JsonIgnore] public bool CanEditHeight => SizeMode != KeepWidth;
    [JsonIgnore] public bool IsCustomAspect => CustomAspectSelected || !IsPresetAspect(Aspect);
    [JsonIgnore]
    public string SelectedCellAspect
    {
        get => IsCustomAspect ? CustomAspect : Aspect;
        set
        {
            if (value == CustomAspect) CustomAspectSelected = true;
            else if (IsPresetAspect(value))
            {
                Aspect = value;
                CustomAspectSelected = false;
            }
        }
    }

    private static bool IsPresetAspect(string? value) => value is not null && VrOptions.PreviewAspects.Contains(value);

    internal static bool TryGetAspect(string? text, out double ratio)
    {
        ratio = 0;
        var parts = text?.Split(':');
        if (parts is not { Length: 2 } ||
            !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.CurrentCulture, out var width) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.CurrentCulture, out var height) ||
            !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
            return false;
        ratio = width / height;
        return ratio is >= .1 and <= 10;
    }

    partial void OnAspectChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedCellAspect));
        OnPropertyChanged(nameof(IsCustomAspect));
        RecalculateSize();
    }

    partial void OnSizeModeChanged(string value) => RecalculateSize();
    partial void OnWidthChanged(int value) => RecalculateSize();
    partial void OnHeightChanged(int value) => RecalculateSize();
    partial void OnRowsChanged(int value) => RecalculateSize();
    partial void OnColsChanged(int value) => RecalculateSize();
    partial void OnGapChanged(int value) => RecalculateSize();
    partial void OnMarginChanged(int value) => RecalculateSize();
    partial void OnVideoInfoChanged(bool value) => RecalculateSize();
    partial void OnFormatChanged(AnimationFormat value) => RecalculateSize();

    private int HeaderHeight(int outputHeight) => IsGrid && VideoInfo ? Math.Clamp(outputHeight / 20, 24, 80) : 0;

    private void RecalculateSize()
    {
        if (adjustingSize) return;
        if (CanEditWidth && CanEditHeight)
        {
            AutoSizeStatus = "";
            return;
        }

        var columns = IsGrid ? Cols : 1;
        var rows = IsGrid ? Rows : 1;
        if (!TryGetAspect(Aspect, out var cellAspect) || columns < 1 || rows < 1 ||
            (long)columns * rows > 4096 || IsGrid && (Gap < 0 || Margin < 0))
        {
            AutoSizeStatus = "Check the cell ratio, rows, columns and spacing.";
            return;
        }

        var horizontalInsets = IsGrid ? 2d * Margin + (columns - 1d) * Gap : 0;
        var verticalInsets = IsGrid ? 2d * Margin + (rows - 1d) * Gap : 0;
        var gridAspect = columns * cellAspect / rows;
        var increment = IsMp4 ? 2 : 1;
        double RoundPixels(double value) => Math.Round(value / increment, MidpointRounding.AwayFromZero) * increment;
        var nextWidth = RoundPixels(Width);
        var nextHeight = RoundPixels(Height);

        if (SizeMode == KeepWidth)
        {
            var needed = (nextWidth - horizontalInsets) / gridAspect + verticalInsets;
            // The metadata header depends on canvas height. Iterate until its pixel size stabilizes.
            nextHeight = RoundPixels(needed);
            for (var i = 0; i < 8 && nextHeight is >= 0 and <= 8192; i++)
            {
                var withHeader = RoundPixels(needed + HeaderHeight((int)nextHeight));
                if (withHeader == nextHeight) break;
                nextHeight = withHeader;
            }
        }
        else if (nextHeight is >= 32 and <= 8192)
        {
            nextWidth = RoundPixels((nextHeight - verticalInsets - HeaderHeight((int)nextHeight)) * gridAspect + horizontalInsets);
        }

        if (nextWidth is < 32 or > 8192 || nextHeight is < 32 or > 8192 || nextWidth * nextHeight > 34_000_000 ||
            nextWidth - horizontalInsets < columns || nextHeight - verticalInsets - HeaderHeight((int)nextHeight) < rows)
        {
            AutoSizeStatus = "The calculated size does not fit the output limits.";
            return;
        }

        adjustingSize = true;
        try
        {
            Width = (int)nextWidth;
            Height = (int)nextHeight;
            AutoSizeStatus = "";
        }
        finally { adjustingSize = false; }
    }
}
