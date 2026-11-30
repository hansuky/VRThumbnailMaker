using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace VRThumbnailMaker.App.ViewModels;

public sealed record VrPreset(string Name, VrOptions Options);

public sealed partial class WorkspaceViewModel
{
    private static readonly string PresetPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VRThumbnailMaker", "vr-presets.json");

    public ObservableCollection<VrPreset> VrPresets { get; } = [];
    [ObservableProperty] private VrPreset? selectedVrPreset;
    [ObservableProperty] private string vrPresetName = "";
    [ObservableProperty] private string presetStatus = "";

    private void LoadVrPresets()
    {
        try
        {
            if (File.Exists(PresetPath))
                foreach (var preset in JsonSerializer.Deserialize<VrPreset[]>(File.ReadAllText(PresetPath)) ?? [])
                    VrPresets.Add(preset);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            PresetStatus = "Presets could not be read.";
            AddLog("Error", "VR Presets", error.Message);
        }
    }

    [RelayCommand]
    private async Task SaveVrPresetAsync()
    {
        var name = VrPresetName.Trim();
        if (name.Length == 0 || VrPresets.Any(preset => preset.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            PresetStatus = name.Length == 0 ? "Enter a preset name." : "That name is already in use.";
            return;
        }

        var preset = new VrPreset(name, Correction.Copy());
        var updated = VrPresets.Append(preset).ToArray();
        try
        {
            await Task.Run(async () =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PresetPath)!);
                var temporary = PresetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(updated));
                    File.Move(temporary, PresetPath, overwrite: true);
                }
                finally
                {
                    File.Delete(temporary);
                }
            });
            VrPresets.Add(preset);
            SelectedVrPreset = preset;
            VrPresetName = "";
            PresetStatus = $"Saved · {name}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            PresetStatus = "Preset could not be saved.";
            AddLog("Error", "VR Presets", error.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanLoadVrPreset))]
    private void ApplyVrPreset()
    {
        if (SelectedVrPreset is not { } preset) return;
        Correction.Load(preset.Options);
        PresetStatus = $"Loaded · {preset.Name}";
    }

    private bool CanLoadVrPreset() => SelectedVrPreset is not null;

    partial void OnSelectedVrPresetChanged(VrPreset? value) => ApplyVrPresetCommand.NotifyCanExecuteChanged();
}
