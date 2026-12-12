using System.IO;
using System.Windows;
using System.Windows.Controls;
using VRThumbnailMaker.App.Localization;

namespace VRThumbnailMaker.App.Views;

internal partial class OutputConflictWindow : Window
{
    private string? policy;

    private OutputConflictWindow(string[] paths, string? initial)
    {
        InitializeComponent();
        Paths.ItemsSource = paths;
        Summary.Text = UiLanguage.Format("{0} output file(s) already exist", paths.Length);
        foreach (var option in Choices.Children.OfType<RadioButton>())
            option.IsChecked = Equals(option.Tag, initial);
    }

    // Null cancels the run. Only paths verified before the dialog receive an override.
    internal static async Task<Dictionary<string, string>?> ConfirmAsync(
        IReadOnlyDictionary<string, string> targets, Func<bool> stillActive, CancellationToken token = default)
    {
        var existing = await Task.Run(() => targets.Keys.Where(path =>
        {
            token.ThrowIfCancellationRequested();
            return File.Exists(path);
        }).ToArray(), token);
        if (!stillActive() || token.IsCancellationRequested) return null;
        if (existing.Length == 0) return new(StringComparer.OrdinalIgnoreCase);
        var initial = targets[existing[0]];
        var window = new OutputConflictWindow(existing, existing.All(path => targets[path] == initial) ? initial : null)
        { Owner = Application.Current.MainWindow };
        if (window.ShowDialog() != true) return null;
        return existing.ToDictionary(path => path, _ => window.policy!, StringComparer.OrdinalIgnoreCase);
    }

    private void Choose(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is RadioButton { Tag: string value })
        {
            policy = value;
            StartButton.IsEnabled = true;
        }
    }

    private void Start(object sender, RoutedEventArgs e) => DialogResult = true;
}
