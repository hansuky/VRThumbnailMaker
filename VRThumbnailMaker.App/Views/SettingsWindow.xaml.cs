using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VRThumbnailMaker.App.Localization;
using VRThumbnailMaker.Infrastructure.Caching;
using VRThumbnailMaker.App.ViewModels;

namespace VRThumbnailMaker.App.Views;

public partial class SettingsWindow : Window
{
    private readonly WorkspaceViewModel workspace;
    private readonly UserSettings draft;
    private TextBox? activePattern;
    private bool valid;

    public string[] Tokens => NamingRule.Tokens;
    public LanguageOption[] Languages { get; } =
    [
        new("auto", "Automatic (Windows display language)"),
        new("ko", "한국어"),
        new("en", "English")
    ];
    public sealed record LanguageOption(string Code, string Label);
    public string ExampleSource => workspace.SampleSource;
    public string[] AccelerationModes { get; }
    public string[] GpuOptions { get; }
    public string VideoProcessingStatus => workspace.VideoProcessingStatus;
    public string[] StorageModes { get; } = ["Same as source", "Subfolder inside source", "Separate output folder"];
    public string[] CollisionPolicies { get; } = ["Skip", "Overwrite", "Rename", "Ask"];
    public string[] QueueExitOptions { get; } = ["Ask", "Finish jobs and exit", "Cancel jobs and exit"];

    public SettingsWindow(WorkspaceViewModel workspace, bool openStorage = false)
    {
        this.workspace = workspace;
        draft = workspace.Settings.Copy();
        if (!Languages.Any(option => option.Code == draft.Language)) draft.Language = "auto";
        if (!QueueExitOptions.Contains(draft.QueueExitBehavior)) draft.QueueExitBehavior = "Ask";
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
        if (openStorage) StorageTab.IsSelected = true;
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
                rule.Preview = UiLanguage.Text(error.Message);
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
            StoragePreview.Text = UiLanguage.Text(error.Message);
            valid = false;
        }
        ValidationMessage.Text = valid ? "" : UiLanguage.Text("Check the filename rules and storage path.");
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
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = UiLanguage.Text("Choose output folder") };
        if (picker.ShowDialog(this) == true) draft.OutputFolder = picker.FolderName;
    }

    private async void SaveSettings(object sender, RoutedEventArgs e)
    {
        Refresh();
        if (!valid) return;
        if (HasBindingErrors(this))
        {
            ValidationMessage.Text = UiLanguage.Text("Correct the invalid numeric fields.");
            return;
        }
        if (draft.Concurrency < 1 || draft.NetworkConcurrency < 1 || draft.TimeoutSeconds < 1 ||
            draft.Concurrency > 8 || draft.NetworkConcurrency > 8 || draft.TimeoutSeconds > 600 ||
            draft.Retries is < 0 or > 10 || draft.RetryDelay is < 0 or > 300 ||
            draft.CacheMegabytes is < 1 or > 16384 || !Path.IsPathFullyQualified(draft.CachePath) ||
            draft.CachePath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            ValidationMessage.Text = UiLanguage.Text("Check concurrency, timeout, retry and cache limits.");
            return;
        }
        try
        {
            SaveButton.IsEnabled = false;
            await draft.SaveAsync();
            UiLanguage.Current.Apply(draft.Language);
            workspace.ApplySettings(draft);
            DialogResult = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ValidationMessage.Text = string.Format(UiLanguage.Text("Settings could not be saved: {0}"), error.Message);
            SaveButton.IsEnabled = true;
        }
    }

    private async void ReadCacheUsage(object sender, RoutedEventArgs e) => await RefreshCacheAsync(false);

    private async void ClearCache(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, UiLanguage.Text("Clear the library cache?"),
            UiLanguage.Text("Cache"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await RefreshCacheAsync(true);
    }

    private async Task RefreshCacheAsync(bool clear)
    {
        var path = draft.CachePath;
        var limit = draft.CacheMegabytes;
        ClearCacheButton.IsEnabled = false;
        try
        {
            var size = await Task.Run(() =>
            {
                if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                    throw new ArgumentException("Choose a local cache folder.");
                if (!File.Exists(Path.Combine(path, "library.sqlite"))) return 0L;
                var cache = new LibraryCache(path, limit);
                if (clear) cache.Clear();
                return cache.SizeBytes();
            });
            CacheUsage.Text = UiLanguage.Format("Library cache usage: {0:N1} MB", size / (1024d * 1024d));
        }
        catch (Exception error) { CacheUsage.Text = UiLanguage.Text(error.Message); }
        finally { ClearCacheButton.IsEnabled = true; }
    }

    private static bool HasBindingErrors(DependencyObject element)
    {
        if (Validation.GetHasError(element)) return true;
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(element); i++)
            if (HasBindingErrors(System.Windows.Media.VisualTreeHelper.GetChild(element, i))) return true;
        return false;
    }
}
