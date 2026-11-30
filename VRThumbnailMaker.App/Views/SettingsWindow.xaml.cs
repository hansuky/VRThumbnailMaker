using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VRThumbnailMaker.App.ViewModels;

namespace VRThumbnailMaker.App.Views;

public partial class SettingsWindow : Window
{
    private readonly WorkspaceViewModel workspace;
    private readonly UserSettings draft;
    private TextBox? activePattern;
    private bool valid;

    public string[] Tokens => NamingRule.Tokens;
    public string ExampleSource => workspace.SampleSource;
    public string[] AccelerationModes { get; }
    public string[] GpuOptions { get; }
    public string VideoProcessingStatus => workspace.VideoProcessingStatus;
    public string[] StorageModes { get; } = ["Same as source", "Subfolder inside source", "Separate output folder"];
    public string[] CollisionPolicies { get; } = ["Skip", "Overwrite", "Rename", "Ask"];

    public SettingsWindow(WorkspaceViewModel workspace)
    {
        this.workspace = workspace;
        draft = workspace.Settings.Copy();
        GpuOptions = ["Automatic adapter", .. workspace.Adapters.Select(WorkspaceViewModel.AdapterLabel)];
        AccelerationModes = ["Automatic", .. workspace.DecoderCapabilities.Where(capability => capability.DeviceReady)
            .Select(capability => capability.Backend switch
            {
                Core.Models.DecodeBackend.Nvdec => "NVDEC",
                Core.Models.DecodeBackend.D3D11Va => "D3D11VA",
                Core.Models.DecodeBackend.QuickSync => "Quick Sync",
                _ => "CPU"
            }).Distinct(), "CPU"];
        if (!AccelerationModes.Contains(draft.Acceleration))
            AccelerationModes = [.. AccelerationModes, draft.Acceleration];
        if (!GpuOptions.Contains(draft.Gpu))
        {
            var migrated = workspace.Adapters.FirstOrDefault(adapter => draft.Gpu == $"Adapter {adapter.Index}");
            if (migrated is null) GpuOptions = [.. GpuOptions, draft.Gpu];
            else draft.Gpu = WorkspaceViewModel.AdapterLabel(migrated);
        }
        InitializeComponent();
        DataContext = draft;
        draft.PropertyChanged += (_, _) => Refresh();
        draft.Vr.PropertyChanged += (_, _) => Refresh();
        foreach (var option in draft.Outputs) option.PropertyChanged += (_, _) => Refresh();
        foreach (var rule in draft.Rules) rule.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NamingRule.Pattern)) Refresh();
        };
        Refresh();
    }

    private void Refresh()
    {
        valid = true;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < draft.Rules.Length; index++)
        {
            var rule = draft.Rules[index];
            try
            {
                var name = rule.Resolve(ExampleSource, draft.Outputs[index], draft.Vr);
                if (!names.Add(name)) throw new ArgumentException("Duplicate output name.");
                rule.Preview = name;
            }
            catch (ArgumentException error)
            {
                rule.Preview = error.Message;
                valid = false;
            }
        }

        try
        {
            var name = draft.Rules[0].Resolve(ExampleSource, draft.Outputs[0], draft.Vr);
            StoragePreview.Text = draft.ResolveOutput(ExampleSource, workspace.LibraryRoot, name);
        }
        catch (ArgumentException error)
        {
            StoragePreview.Text = error.Message;
            valid = false;
        }
        ValidationMessage.Text = valid ? "" : "Check the filename rules and storage path.";
    }

    private void RememberPattern(object sender, KeyboardFocusChangedEventArgs e) => activePattern = (TextBox)sender;

    private void InsertToken(object sender, RoutedEventArgs e)
    {
        if (activePattern is null || sender is not Button { Tag: string token }) return;
        var start = activePattern.SelectionStart;
        activePattern.SelectedText = "{" + token + "}";
        activePattern.CaretIndex = start + token.Length + 2;
        activePattern.Focus();
    }

    private void RestoreNaming(object sender, RoutedEventArgs e)
    {
        var defaults = NamingRule.Defaults();
        for (var i = 0; i < defaults.Length; i++) draft.Rules[i].Pattern = defaults[i].Pattern;
    }

    private void BrowseStorage(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Choose output folder" };
        if (picker.ShowDialog(this) == true) draft.OutputFolder = picker.FolderName;
    }

    private async void SaveSettings(object sender, RoutedEventArgs e)
    {
        Refresh();
        if (!valid) return;
        if (HasBindingErrors(this))
        {
            ValidationMessage.Text = "Correct the invalid numeric fields.";
            return;
        }
        if (draft.Concurrency < 1 || draft.NetworkConcurrency < 1 || draft.TimeoutSeconds < 1 ||
            draft.Retries < 0 || draft.RetryDelay < 0 || draft.CacheMegabytes < 1)
        {
            ValidationMessage.Text = "Check concurrency, timeout, retry and cache limits.";
            return;
        }
        try
        {
            SaveButton.IsEnabled = false;
            await draft.SaveAsync();
            workspace.ApplySettings(draft);
            DialogResult = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ValidationMessage.Text = $"Settings could not be saved: {error.Message}";
            SaveButton.IsEnabled = true;
        }
    }

    private static bool HasBindingErrors(DependencyObject element)
    {
        if (Validation.GetHasError(element)) return true;
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(element); i++)
            if (HasBindingErrors(System.Windows.Media.VisualTreeHelper.GetChild(element, i))) return true;
        return false;
    }
}
