using System.Windows;
using System.Windows.Controls;
using VRThumbnailMaker.App.ViewModels;
using VRThumbnailMaker.App.Views;

namespace VRThumbnailMaker.App;

public partial class MainWindow : Window
{
    private readonly WorkspaceViewModel workspace = new();
    private GridLength libraryWidth;
    private GridLength inspectorWidth;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = workspace;
        Loaded += InitializeMedia;
        Closed += (_, _) => _ = workspace.CloseMediaAsync();
    }

    private async void InitializeMedia(object sender, RoutedEventArgs e)
    {
        Loaded -= InitializeMedia;
        await workspace.InitializeMediaAsync();
    }

    private void OpenSettings(object sender, RoutedEventArgs e)
    {
        var settings = new SettingsWindow(workspace) { Owner = this };
        settings.ShowDialog();
    }

    private void FolderChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is LibraryFolder folder && workspace.SelectFolderCommand.CanExecute(folder))
            workspace.SelectFolderCommand.Execute(folder);
    }

    private void ToggleLibrary(object sender, RoutedEventArgs e) =>
        TogglePanel(LibraryColumn, LibraryPane, LibrarySplitter, ShowLibrary, 155, ref libraryWidth);

    private void ToggleInspector(object sender, RoutedEventArgs e) =>
        TogglePanel(InspectorColumn, InspectorPane, InspectorSplitter, ShowInspector, 205, ref inspectorWidth);

    private static void TogglePanel(ColumnDefinition column, UIElement panel, GridSplitter splitter,
        Button expand, int minimum, ref GridLength savedWidth)
    {
        var collapse = panel.Visibility == Visibility.Visible;
        if (collapse) savedWidth = new GridLength(column.ActualWidth);
        column.MinWidth = collapse ? 25 : minimum;
        column.Width = collapse ? new GridLength(25) : savedWidth;
        panel.Visibility = splitter.Visibility = collapse ? Visibility.Collapsed : Visibility.Visible;
        expand.Visibility = collapse ? Visibility.Visible : Visibility.Collapsed;
        if (collapse) expand.Focus();
    }
}
