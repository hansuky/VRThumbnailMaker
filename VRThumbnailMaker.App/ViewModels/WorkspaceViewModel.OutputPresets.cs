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
    [JsonIgnore] public string OriginLabel => BuiltIn ? "Built-in preset" : "User preset";

    internal OutputOption? ForType(string type)
    {
        // Older presets contain every output, with enabled formats indicating the intended tabs.
        var option = Outputs.FirstOrDefault(output => output.Type == type);
        return Outputs.Length == 1 || option?.Enabled == true || Outputs.All(output => !output.Enabled) ? option : null;
    }
}

public sealed partial class WorkspaceViewModel
{
    private readonly string outputPresetPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VRThumbnailMaker", "output-presets.json");

    private readonly List<OutputPreset> outputPresets = [];
    public IReadOnlyList<OutputPreset> OutputPresets => outputPresets.Where(preset => preset.ForType(CurrentOutput.Type) is not null).ToArray();
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyOutputPresetCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteOutputPresetCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateOutputPresetCommand))]
    [NotifyCanExecuteChangedFor(nameof(RenameOutputPresetCommand))]
    private OutputPreset? selectedOutputPreset;
    [ObservableProperty] private string outputPresetName = "";
    [ObservableProperty] private string outputPresetStatus = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveOutputPresetCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteOutputPresetCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateOutputPresetCommand))]
    [NotifyCanExecuteChangedFor(nameof(RenameOutputPresetCommand))]
    private bool outputPresetBusy;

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
        AddDefault("Square JPEG contact sheet (1:1)", 0, option =>
        {
            SetSquareOutput(option, 1080);
            option.Cols = 3;
            option.Rows = 3;
        });
        AddDefault("Square WebP slideshow (1:1)", 1, option =>
        {
            SetSquareOutput(option, 720);
            option.SceneCount = 8;
            option.SceneMilliseconds = 700;
        });
        AddDefault("Square WebP clips (1:1)", 2, option =>
        {
            SetSquareOutput(option, 720);
            option.ClipCount = 3;
            option.ClipSeconds = 1;
            option.Quality = 82;
        });
        AddDefault("Square moving WebP grid (1:1)", 3, option =>
        {
            SetSquareOutput(option, 720);
            option.Cols = 2;
            option.Rows = 2;
            option.Fps = 10;
            option.MotionSeconds = 2;
            option.Quality = 82;
        });
        try
        {
            if (!File.Exists(outputPresetPath)) return;
            foreach (var preset in JsonSerializer.Deserialize<OutputPreset[]>(File.ReadAllText(outputPresetPath)) ?? [])
            {
                if (preset is null || string.IsNullOrWhiteSpace(preset.Name) || !CanUsePreset(preset.Outputs) ||
                    outputPresets.Any(existing => existing.Name.Equals(preset.Name, StringComparison.OrdinalIgnoreCase) &&
                        preset.Outputs.Any(option => preset.ForType(option.Type) is not null && existing.ForType(option.Type) is not null)))
                    continue;
                outputPresets.Add(preset);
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
        var option = UserSettings.CreateOutputs()[selected];
        configure(option);
        outputPresets.Add(new(name, [option]) { BuiltIn = true });
    }

    private static void SetSquareOutput(OutputOption option, int size)
    {
        option.Width = size;
        option.Height = size;
        option.Aspect = "1:1";
    }

    private bool CanUsePreset(OutputOption[]? outputs) =>
        outputs is { Length: > 0 } &&
        outputs.All(option => option is not null && Settings.Outputs.Any(current => current.Type == option.Type)) &&
        outputs.Select(option => option.Type).Distinct().Count() == outputs.Length;

    private static OutputOption CopyOutput(OutputOption output) =>
        JsonSerializer.Deserialize<OutputOption>(JsonSerializer.Serialize(output))!;

    partial void OnSelectedOutputPresetChanged(OutputPreset? value)
    {
        if (!restoringPresetSelection && value?.ForType(CurrentOutput.Type) is not null)
            ApplyOutputPreset();
    }

    private void RefreshOutputPresets(bool resetEditor = true)
    {
        var name = presetSelection.Outputs.GetValueOrDefault(CurrentOutput.Type);
        var options = OutputPresets;
        UpdateOutputPresetList(options.FirstOrDefault(preset => preset.Name == name) ?? options.FirstOrDefault());
        if (!resetEditor) return;
        OutputPresetName = "";
        OutputPresetStatus = "";
    }

    private void UpdateOutputPresetList(OutputPreset? selection) => SelectPresetWithoutApplying(() =>
    {
        OnPropertyChanged(nameof(OutputPresets));
        SelectedOutputPreset = selection;
    });

    [RelayCommand(CanExecute = nameof(CanSaveOutputPreset))]
    private async Task SaveOutputPresetAsync()
    {
        if (OutputPresetBusy) return;
        var name = OutputPresetName.Trim();
        if (!IsAvailableOutputName(name))
        {
            OutputPresetStatus = "Enter a new preset name.";
            return;
        }

        var type = CurrentOutput.Type;
        var preset = new OutputPreset(name, [CopyOutput(CurrentOutput)]);
        var updated = outputPresets.Where(item => !item.BuiltIn).Append(preset).ToArray();
        OutputPresetBusy = true;
        try
        {
            await WritePresetsAsync(outputPresetPath, updated);
            outputPresets.Add(preset);
            RememberOutputPreset(type, preset.Name);
            if (CurrentOutput.Type == type)
            {
                UpdateOutputPresetList(preset);
                OutputPresetName = "";
                OutputPresetStatus = "Output preset saved.";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            OutputPresetStatus = "Preset could not be saved.";
            AddLog("Error", "Output Presets", error.Message);
        }
        finally { OutputPresetBusy = false; }
    }

    private bool CanSaveOutputPreset() => !OutputPresetBusy;

    private bool IsAvailableOutputName(string name, OutputPreset? except = null) =>
        name.Length is > 0 and <= 80 && !OutputPresets.Any(preset => !ReferenceEquals(preset, except) &&
            (preset.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                preset.BuiltIn && UiLanguage.Text(preset.Name).Equals(name, StringComparison.OrdinalIgnoreCase)));

    [RelayCommand(CanExecute = nameof(CanDeleteOutputPreset))]
    private async Task RenameOutputPresetAsync()
    {
        if (!CanDeleteOutputPreset() || SelectedOutputPreset is not { } preset ||
            preset.ForType(CurrentOutput.Type) is not { } option) return;
        var name = OutputPresetName.Trim();
        if (!IsAvailableOutputName(name, preset))
        {
            OutputPresetStatus = "Enter a new preset name.";
            return;
        }
        if (name == preset.Name) return;

        var type = option.Type;
        var renamed = new OutputPreset(name, [option]);
        var remaining = preset.Outputs.Where(item => item.Type != type && preset.ForType(item.Type) is not null).ToArray();
        var users = outputPresets.Where(item => !item.BuiltIn && !ReferenceEquals(item, preset)).Append(renamed);
        var updated = (remaining.Length == 0 ? users : users.Append(preset with { Outputs = remaining })).ToArray();
        OutputPresetBusy = true;
        try
        {
            await WritePresetsAsync(outputPresetPath, updated);
            outputPresets.RemoveAll(item => !item.BuiltIn);
            outputPresets.AddRange(updated);
            if (presetSelection.Outputs.GetValueOrDefault(type) == preset.Name ||
                CurrentOutput.Type == type && ReferenceEquals(SelectedOutputPreset, preset))
                RememberOutputPreset(type, name);
            RefreshOutputPresets();
            OutputPresetStatus = "Preset renamed.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            OutputPresetStatus = "Preset could not be saved.";
            AddLog("Error", "Output Presets", error.Message);
        }
        finally { OutputPresetBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanDeleteOutputPreset))]
    private async Task UpdateOutputPresetAsync()
    {
        if (!CanDeleteOutputPreset() || SelectedOutputPreset is not { } preset) return;
        var type = CurrentOutput.Type;
        var replacement = preset with { Outputs = preset.Outputs.Select(option =>
            option.Type == type ? CopyOutput(CurrentOutput) : option).ToArray() };
        // Preserve the membership of presets saved before output tabs were separated.
        replacement.Outputs.Single(option => option.Type == type).Enabled =
            preset.Outputs.Single(option => option.Type == type).Enabled;
        var index = outputPresets.IndexOf(preset);
        var updated = outputPresets.Where(item => !item.BuiltIn).Select(item =>
            ReferenceEquals(item, preset) ? replacement : item).ToArray();
        OutputPresetBusy = true;
        try
        {
            await WritePresetsAsync(outputPresetPath, updated);
            outputPresets[index] = replacement;
            if (CurrentOutput.Type == type && ReferenceEquals(SelectedOutputPreset, preset))
            {
                UpdateOutputPresetList(replacement);
                OutputPresetStatus = "Preset updated.";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            OutputPresetStatus = "Preset could not be saved.";
            AddLog("Error", "Output Presets", error.Message);
        }
        finally { OutputPresetBusy = false; }
    }

    private bool CanDeleteOutputPreset() => !OutputPresetBusy &&
        SelectedOutputPreset is { BuiltIn: false } preset && preset.ForType(CurrentOutput.Type) is not null;

    [RelayCommand(CanExecute = nameof(CanDeleteOutputPreset))]
    private Task DeleteOutputPresetAsync() =>
        CanDeleteOutputPreset() && SelectedOutputPreset is { } preset && ConfirmPresetDeletion(preset.Name)
            ? RemoveOutputPresetAsync(preset, CurrentOutput.Type)
            : Task.CompletedTask;

    private async Task RemoveOutputPresetAsync(OutputPreset preset, string type)
    {
        var remaining = preset.Outputs.Where(option => option.Type != type && preset.ForType(option.Type) is not null).ToArray();
        var updated = outputPresets.Where(item => !item.BuiltIn && !ReferenceEquals(item, preset)).ToList();
        if (remaining.Length > 0) updated.Add(preset with { Outputs = remaining });

        OutputPresetBusy = true;
        try
        {
            await WritePresetsAsync(outputPresetPath, updated.ToArray());
            outputPresets.RemoveAll(item => !item.BuiltIn);
            outputPresets.AddRange(updated);
            if (presetSelection.Outputs.GetValueOrDefault(type) == preset.Name)
            {
                presetSelection.Outputs.Remove(type);
                presetSelectionChanged = true;
            }
            if (CurrentOutput.Type == type && ReferenceEquals(SelectedOutputPreset, preset))
                UpdateOutputPresetList(null);
            else
                RefreshOutputPresets(resetEditor: false);
            if (CurrentOutput.Type == type) OutputPresetStatus = "Output preset deleted.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            OutputPresetStatus = "Preset could not be deleted.";
            AddLog("Error", "Output Presets", error.Message);
        }
        finally { OutputPresetBusy = false; }
    }

    private bool CanApplyOutputPreset() => SelectedOutputPreset?.ForType(CurrentOutput.Type) is not null;

    [RelayCommand(CanExecute = nameof(CanApplyOutputPreset))]
    private void ApplyOutputPreset()
    {
        var current = CurrentOutput;
        if (SelectedOutputPreset is not { } preset || preset.ForType(current.Type) is not { } option) return;
        RememberOutputPreset(current.Type, preset.Name);
        ReplaceOutputWithPreset(current, option);
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(CurrentOutput));
        RefreshPlan();
        InvalidateThumbnailPreview();
        OutputPresetStatus = "Output preset loaded.";
    }

    private void RememberOutputPreset(string type, string name)
    {
        presetSelection.Outputs[type] = name;
        presetSelectionChanged = true;
    }

    private void ReplaceOutputWithPreset(OutputOption current, OutputOption option)
    {
        var replacement = CopyOutput(option);
        replacement.Enabled = current.Enabled;
        current.PropertyChanged -= OutputChanged;
        Settings.Outputs = Settings.Outputs.Select(item => ReferenceEquals(item, current) ? replacement : item).ToArray();
        replacement.PropertyChanged += OutputChanged;
    }
}
