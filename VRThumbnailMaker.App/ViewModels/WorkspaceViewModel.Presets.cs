using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRThumbnailMaker.App.Localization;

namespace VRThumbnailMaker.App.ViewModels;

public sealed record VrPreset(string Name, VrOptions Options)
{
    [JsonIgnore] public bool BuiltIn { get; init; }
    [JsonIgnore] public string OriginLabel => BuiltIn ? "Built-in preset" : "User preset";
}

public sealed partial class WorkspaceViewModel
{
    private readonly string vrPresetPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VRThumbnailMaker", "vr-presets.json");
    private readonly string presetSelectionPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VRThumbnailMaker", "preset-selection.json");
    private PresetSelection presetSelection = new(null, false, new(StringComparer.Ordinal));
    private bool presetSelectionChanged;
    private bool restoringPresetSelection;

    private sealed record PresetSelection(string? Vr, bool VrBuiltIn, Dictionary<string, string> Outputs,
        VrOptions? LastCorrection = null);

    public ObservableCollection<VrPreset> VrPresets { get; } = [];
    [ObservableProperty] private VrPreset? selectedVrPreset;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveVrPresetCommand))]
    [NotifyCanExecuteChangedFor(nameof(RenameVrPresetCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateVrPresetCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteVrPresetCommand))]
    private bool vrPresetBusy;
    [ObservableProperty] private string vrPresetName = "";
    [ObservableProperty] private string presetStatus = "";

    private void LoadVrPresets()
    {
        VrPresets.Add(new("2D original", new VrOptions { Eye = "None", Projection = "None" }) { BuiltIn = true });
        VrPresets.Add(new("VR180 equirectangular", new VrOptions { Eye = "Left", Projection = "Equirectangular 180°" }) { BuiltIn = true });
        VrPresets.Add(new("VR180 fisheye", new VrOptions { Eye = "Left", Projection = "Fisheye 180°" }) { BuiltIn = true });
        VrPresets.Add(new("VR180 radial wide framing", new VrOptions
        {
            Eye = "Left", Projection = "Equirectangular 180°", Fov = 120,
            EdgeMode = "Radial", EdgeStretchCorrection = 45
        }) { BuiltIn = true });
        VrPresets.Add(new("SBS left original 1:1", new VrOptions
        {
            Eye = "Left", Projection = "None", PreviewAspect = "1:1"
        }) { BuiltIn = true });
        VrPresets.Add(new("VR180 equirectangular 1:1", new VrOptions
        {
            Eye = "Left", Projection = "Equirectangular 180°", PreviewAspect = "1:1"
        }) { BuiltIn = true });
        VrPresets.Add(new("VR180 fisheye 1:1", new VrOptions
        {
            Eye = "Left", Projection = "Fisheye 180°", PreviewAspect = "1:1"
        }) { BuiltIn = true });
        VrPresets.Add(new("VR180 radial wide framing 1:1", new VrOptions
        {
            Eye = "Left", Projection = "Equirectangular 180°", PreviewAspect = "1:1", Fov = 120,
            EdgeMode = "Radial", EdgeStretchCorrection = 45
        }) { BuiltIn = true });
        try
        {
            if (File.Exists(vrPresetPath))
                foreach (var preset in JsonSerializer.Deserialize<VrPreset[]>(File.ReadAllText(vrPresetPath)) ?? [])
                    if (preset is not null && !string.IsNullOrWhiteSpace(preset.Name) && preset.Options is not null)
                        VrPresets.Add(preset);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            PresetStatus = "Presets could not be read.";
            AddLog("Error", "VR Presets", error.Message);
        }
    }

    private void RestorePresetSelection()
    {
        try
        {
            if (File.Exists(presetSelectionPath) &&
                JsonSerializer.Deserialize<PresetSelection>(File.ReadAllText(presetSelectionPath)) is { Outputs: not null } saved)
                presetSelection = saved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            AddLog("Error", "Presets", error.Message);
        }

        var rememberedVr = VrPresets.FirstOrDefault(preset => preset.Name == presetSelection.Vr &&
            preset.BuiltIn == presetSelection.VrBuiltIn);
        SelectPresetWithoutApplying(() => SelectedVrPreset = rememberedVr ?? VrPresets.FirstOrDefault());
        if ((presetSelection.LastCorrection ?? rememberedVr?.Options) is { } correction)
        {
            presetSelection = presetSelection with { LastCorrection = correction };
            Correction.Load(correction);
        }
        foreach (var current in Settings.Outputs.ToArray())
        {
            var name = presetSelection.Outputs.GetValueOrDefault(current.Type);
            var saved = outputPresets.FirstOrDefault(preset => preset.Name == name && preset.ForType(current.Type) is not null);
            if (saved?.ForType(current.Type) is { } option)
                ReplaceOutputWithPreset(current, option);
        }
        RefreshOutputPresets(resetEditor: false);
        presetSelectionChanged = false;
    }

    private void SelectPresetWithoutApplying(Action select)
    {
        var wasRestoring = restoringPresetSelection;
        restoringPresetSelection = true;
        try { select(); }
        finally { restoringPresetSelection = wasRestoring; }
    }

    internal async Task SavePresetSelectionAsync()
    {
        if (!presetSelectionChanged) return;
        var snapshot = presetSelection with { Outputs = new(presetSelection.Outputs) };
        try { await WritePresetsAsync(presetSelectionPath, snapshot); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AddLog("Error", "Presets", error.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveVrPreset))]
    private async Task SaveVrPresetAsync()
    {
        var name = VrPresetName.Trim();
        if (!IsAvailableVrName(name))
        {
            PresetStatus = name.Length == 0 ? "Enter a preset name." : "That name is already in use.";
            return;
        }

        var preset = new VrPreset(name, Correction.Copy());
        await ChangeVrPresetAsync(null, preset, "Preset saved.");
    }

    private bool CanSaveVrPreset() => !VrPresetBusy;
    private bool CanManageVrPreset() => !VrPresetBusy && SelectedVrPreset is { BuiltIn: false };

    private bool IsAvailableVrName(string name, VrPreset? except = null) =>
        name.Length is > 0 and <= 80 && !VrPresets.Any(preset => !ReferenceEquals(preset, except) &&
            (preset.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                preset.BuiltIn && UiLanguage.Text(preset.Name).Equals(name, StringComparison.OrdinalIgnoreCase)));

    [RelayCommand(CanExecute = nameof(CanManageVrPreset))]
    private async Task RenameVrPresetAsync()
    {
        if (!CanManageVrPreset() || SelectedVrPreset is not { } preset) return;
        var name = VrPresetName.Trim();
        if (!IsAvailableVrName(name, preset))
        {
            PresetStatus = "Enter a new preset name.";
            return;
        }
        if (name != preset.Name)
            await ChangeVrPresetAsync(preset, preset with { Name = name }, "Preset renamed.");
    }

    [RelayCommand(CanExecute = nameof(CanManageVrPreset))]
    private Task UpdateVrPresetAsync() => CanManageVrPreset() && SelectedVrPreset is { } preset
        ? ChangeVrPresetAsync(preset, preset with { Options = Correction.Copy() }, "Preset updated.")
        : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanManageVrPreset))]
    private Task DeleteVrPresetAsync() => CanManageVrPreset() && SelectedVrPreset is { } preset && ConfirmPresetDeletion(preset.Name)
        ? ChangeVrPresetAsync(preset, null, "Preset deleted.")
        : Task.CompletedTask;

    private static bool ConfirmPresetDeletion(string name) => MessageBox.Show(Application.Current.MainWindow,
        string.Format(UiLanguage.Text("Delete the preset “{0}”?"), name), UiLanguage.Text("Delete preset"),
        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private async Task ChangeVrPresetAsync(VrPreset? original, VrPreset? replacement, string status)
    {
        var users = VrPresets.Where(item => !item.BuiltIn && !ReferenceEquals(item, original));
        var updated = (replacement is null ? users : users.Append(replacement)).ToArray();
        VrPresetBusy = true;
        try
        {
            await WritePresetsAsync(vrPresetPath, updated);
            var wasSelected = original is null || ReferenceEquals(SelectedVrPreset, original);
            SelectPresetWithoutApplying(() =>
            {
                if (original is not null)
                {
                    var index = VrPresets.IndexOf(original);
                    if (replacement is null) VrPresets.RemoveAt(index);
                    else VrPresets[index] = replacement;
                }
                else if (replacement is not null) VrPresets.Add(replacement);
                if (wasSelected) SelectedVrPreset = replacement;
            });
            if (wasSelected)
            {
                presetSelection = presetSelection with { Vr = replacement?.Name, VrBuiltIn = false };
                RememberCorrection();
            }
            VrPresetName = "";
            PresetStatus = status;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            PresetStatus = "Preset could not be saved.";
            AddLog("Error", "VR Presets", error.Message);
        }
        finally { VrPresetBusy = false; }
    }

    private static Task WritePresetsAsync<T>(string path, T presets) => Task.Run(async () =>
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(presets));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    });

    [RelayCommand(CanExecute = nameof(CanLoadVrPreset))]
    private void ApplyVrPreset()
    {
        if (SelectedVrPreset is not { } preset) return;
        Correction.Load(preset.Options);
        RememberCorrection();
        PresetStatus = $"Loaded · {preset.Name}";
    }

    private bool CanLoadVrPreset() => SelectedVrPreset is not null;

    partial void OnSelectedVrPresetChanged(VrPreset? value)
    {
        ApplyVrPresetCommand.NotifyCanExecuteChanged();
        RenameVrPresetCommand.NotifyCanExecuteChanged();
        UpdateVrPresetCommand.NotifyCanExecuteChanged();
        DeleteVrPresetCommand.NotifyCanExecuteChanged();
        if (value is null || restoringPresetSelection) return;
        presetSelection = presetSelection with { Vr = value.Name, VrBuiltIn = value.BuiltIn };
        presetSelectionChanged = true;
        ApplyVrPreset();
    }

    private void RememberCorrection()
    {
        presetSelection = presetSelection with { LastCorrection = Correction.Copy() };
        presetSelectionChanged = true;
    }
}
