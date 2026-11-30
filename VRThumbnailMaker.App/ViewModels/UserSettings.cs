using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace VRThumbnailMaker.App.ViewModels;

public sealed partial class UserSettings : ObservableObject
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VRThumbnailMaker", "settings.json");

    [ObservableProperty] private bool includeSubfolders = true;
    [ObservableProperty] private string acceleration = "Automatic";
    [ObservableProperty] private string gpu = "Automatic adapter";
    [ObservableProperty] private bool cpuFallback = true;
    [ObservableProperty] private int concurrency = 2;
    [ObservableProperty] private int networkConcurrency = 1;
    [ObservableProperty] private int timeoutSeconds = 30;
    [ObservableProperty] private int retries = 2;
    [ObservableProperty] private int retryDelay = 5;
    [ObservableProperty] private bool cacheEnabled = true;
    [ObservableProperty] private string cachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VRThumbnailMaker", "Cache");
    [ObservableProperty] private int cacheMegabytes = 512;
    [ObservableProperty] private string storageMode = "Same as source";
    [ObservableProperty] private string subfolder = "Thumbnails";
    [ObservableProperty] private string outputFolder = "";
    [ObservableProperty] private bool preserveStructure;
    [ObservableProperty] private string collision = "Skip";
    public VrOptions Vr { get; set; } = new();
    public NamingRule[] Rules { get; set; } = NamingRule.Defaults();
    public OutputOption[] Outputs { get; set; } = CreateOutputs();

    public static OutputOption[] CreateOutputs() =>
    [
        new() { Title = "A · Contact Sheet", Type = "sheet", Enabled = true },
        new() { Title = "B · Scene WebP", Type = "slideshow" },
        new() { Title = "C · Clip WebP", Type = "preview" },
        new() { Title = "D · Motion Grid", Type = "grid" }
    ];

    public static UserSettings Load(out string? error)
    {
        error = null;
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(SettingsPath)) ?? new();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            error = $"Settings could not be loaded: {exception.Message}";
        }
        return new();
    }

    public UserSettings Copy() => JsonSerializer.Deserialize<UserSettings>(JsonSerializer.Serialize(this))!;

    public async Task SaveAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        var temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, SettingsPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    public string ResolveOutput(string source, string? libraryRoot, string filename)
    {
        var sourceFolder = Path.GetDirectoryName(source) ?? throw new ArgumentException("Source folder unavailable.");
        var folder = sourceFolder;
        if (StorageMode == "Subfolder inside source")
        {
            if (string.IsNullOrWhiteSpace(Subfolder) || Subfolder is "." or ".." ||
                Subfolder.EndsWith('.') || Subfolder.EndsWith(' ') || Subfolder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("Enter a valid subfolder name.");
            folder = Path.Combine(sourceFolder, Subfolder);
        }
        else if (StorageMode == "Separate output folder")
        {
            if (!Path.IsPathFullyQualified(OutputFolder))
                throw new ArgumentException("Enter an absolute local or UNC output path.");
            folder = Path.GetFullPath(OutputFolder);
            if (PreserveStructure && !string.IsNullOrWhiteSpace(libraryRoot))
            {
                var relative = Path.GetRelativePath(libraryRoot, sourceFolder);
                if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(@"..\", StringComparison.Ordinal))
                    throw new ArgumentException("Source is outside the selected library root.");
                folder = Path.Combine(folder, relative);
            }
        }
        var output = Path.GetFullPath(Path.Combine(folder, filename));
        if (string.Equals(Path.GetFullPath(source), output, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Output would replace the source.");
        return output;
    }
}
