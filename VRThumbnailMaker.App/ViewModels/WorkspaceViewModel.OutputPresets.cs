using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRThumbnailMaker.App.Localization;

namespace VRThumbnailMaker.App.ViewModels;

public sealed record OutputPreset(string Name, OutputOption[] Outputs)
{
    [JsonIgnore] public bool BuiltIn { get; init; }
}

public sealed partial class WorkspaceViewModel
{
    private static readonly string OutputPresetPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VRThumbnailMaker", "output-presets.json");

    public ObservableCollection<OutputPreset> OutputPresets { get; } = [];
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyOutputPresetCommand))]
    private OutputPreset? selectedOutputPreset;
    [ObservableProperty] private string outputPresetName = "";
    [ObservableProperty] private string outputPresetStatus = "";

    private void LoadOutputPresets()
    {
        AddDefault("Standard JPEG contact sheet", 0, _ => { });
        AddDefault("Quick JPEG contact sheet", 0, option =>
        {
            option.Width = 1280;
            option.Height = 720;
            option.Cols = 3;
            option.Rows = 2;
            option.Quality = 82;
        });
        AddDefault("WebP slideshow", 1, option =>
        {
            option.Width = 960;
            option.Height = 540;
            option.SceneCount = 8;
            option.SceneMilliseconds = 700;
        });
        AddDefault("Short WebP clips", 2, option =>
        {
            option.Width = 960;
            option.Height = 540;
            option.ClipCount = 3;
            option.ClipSeconds = 1;
            option.Quality = 82;
        });
        AddDefault("Moving WebP grid", 3, option =>
        {
            option.Width = 960;
            option.Height = 540;
            option.Cols = 2;
            option.Rows = 2;
            option.Fps = 10;
            option.MotionSeconds = 2;
            option.Quality = 82;
        });
        SelectedOutputPreset = OutputPresets[0];

        try
        {
            if (!File.Exists(OutputPresetPath)) return;
            foreach (var preset in JsonSerializer.Deserialize<OutputPreset[]>(File.ReadAllText(OutputPresetPath)) ?? [])
            {
                if (preset is null || string.IsNullOrWhiteSpace(preset.Name) || !CanUsePreset(preset.Outputs) ||
                    OutputPresets.Any(existing => existing.Name.Equals(preset.Name, StringComparison.OrdinalIgnoreCase)))
                    continue;
                OutputPresets.Add(preset);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            OutputPresetStatus = "Presets could not be read.";
            AddLog("Error", "Output Presets", error.Message);
        }
    }

    private void AddDefault(string name, int selected, Action<OutputOption> configure)
    {
        var outputs = UserSettings.CreateOutputs();
        for (var index = 0; index < outputs.Length; index++) outputs[index].Enabled = index == selected;
        configure(outputs[selected]);
        OutputPresets.Add(new(name, outputs) { BuiltIn = true });
    }

    private bool CanUsePreset(OutputOption[]? outputs) =>
        outputs is not null && outputs.Length == Settings.Outputs.Length &&
        Settings.Outputs.All(current => outputs.Count(option => option?.Type == current.Type) == 1);

    private static OutputOption[] CopyOutputs(OutputOption[] outputs) =>
        JsonSerializer.Deserialize<OutputOption[]>(JsonSerializer.Serialize(outputs))!;

    [RelayCommand]
    private async Task SaveOutputPresetAsync()
    {
        var name = OutputPresetName.Trim();
        if (name.Length is 0 or > 80 || OutputPresets.Any(preset => preset.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            preset.BuiltIn && UiLanguage.Text(preset.Name).Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            OutputPresetStatus = "Enter a new preset name.";
            return;
        }

        var preset = new OutputPreset(name, CopyOutputs(Settings.Outputs));
        var updated = OutputPresets.Where(item => !item.BuiltIn).Append(preset).ToArray();
        try
        {
            await WritePresetsAsync(OutputPresetPath, updated);
            OutputPresets.Add(preset);
            SelectedOutputPreset = preset;
            OutputPresetName = "";
            OutputPresetStatus = "Output preset saved.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            OutputPresetStatus = "Preset could not be saved.";
            AddLog("Error", "Output Presets", error.Message);
        }
    }

    private bool CanApplyOutputPreset() => SelectedOutputPreset is not null;

    [RelayCommand(CanExecute = nameof(CanApplyOutputPreset))]
    private void ApplyOutputPreset()
    {
        if (SelectedOutputPreset is not { } preset || !CanUsePreset(preset.Outputs)) return;
        var optionsByType = CopyOutputs(preset.Outputs).ToDictionary(option => option.Type);
        foreach (var option in Settings.Outputs)
            option.PropertyChanged -= OutputChanged;
        Settings.Outputs = Settings.Outputs.Select(option => optionsByType[option.Type]).ToArray();
        AttachOutputs();
        OnPropertyChanged(nameof(Settings));
        var firstEnabled = Array.FindIndex(Settings.Outputs, option => option.Enabled);
        if (!CurrentOutput.Enabled && firstEnabled >= 0 && OutputTab != firstEnabled) OutputTab = firstEnabled;
        else
        {
            OnPropertyChanged(nameof(CurrentOutput));
            RefreshPlan();
            RefreshThumbnailPreview();
        }
        OutputPresetStatus = "Output preset loaded.";
    }
}
