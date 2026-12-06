using System.Windows;
using System.Windows.Controls;
using VRThumbnailMaker.App.Localization;
using VRThumbnailMaker.App.ViewModels;
using VRThumbnailMaker.App.Views;

namespace VRThumbnailMaker.App;

public partial class MainWindow : Window
{
    private readonly WorkspaceViewModel workspace;
    private GridLength libraryWidth;
    private GridLength inspectorWidth;
    private bool closing;
    private bool mediaClosed;

    public MainWindow() : this(new WorkspaceViewModel()) { }

    internal MainWindow(WorkspaceViewModel workspace)
    {
        this.workspace = workspace;
        UiLanguage.Current.Apply(workspace.Settings.Language);
        InitializeComponent();
        workspace.Selection = MediaList.SelectedItems;
        DataContext = workspace;
        Loaded += InitializeMedia;
        Closing += CloseWorkspace;
    }

    private async void CloseWorkspace(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (mediaClosed) return;
        e.Cancel = true;
        if (closing) return;
        var finish = true;
        if (workspace.HasActiveQueue)
        {
            var preference = workspace.Settings.QueueExitBehavior;
            if (preference == "Cancel jobs and exit") finish = false;
            else if (preference != "Finish jobs and exit")
            {
                var choice = MessageBox.Show(this,
                    UiLanguage.Text("Queue is running. Yes: finish and exit. No: cancel jobs and exit."),
                    UiLanguage.Text("Queue"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (choice == MessageBoxResult.Cancel) return;
                finish = choice == MessageBoxResult.Yes;
            }
        }
        closing = true;
        try
        {
            await workspace.CloseQueueAsync(finish);
            await workspace.CloseMediaAsync();
            await workspace.SaveRecentFoldersAsync();
            await workspace.SavePresetSelectionAsync();
        }
        catch (Exception error) { System.Diagnostics.Trace.TraceError(error.ToString()); }
        finally
        {
            await System.Windows.Threading.Dispatcher.Yield();
            mediaClosed = true;
            if (!Dispatcher.HasShutdownStarted) Close();
        }
    }

    private async void InitializeMedia(object sender, RoutedEventArgs e)
    {
        Loaded -= InitializeMedia;
        _ = workspace.RestoreQueueAsync();
        _ = workspace.DiscoverDrivesAsync();
        await workspace.InitializeMediaAsync();
        foreach (var item in MediaList.Items.OfType<MediaItem>())
            if (MediaList.ItemContainerGenerator.ContainerFromItem(item) is not null)
                _ = workspace.LoadLibraryItemAsync(item);
    }

    private void OpenPresetMenu(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }

    private void PresetMenuOpened(object sender, RoutedEventArgs e)
    {
        foreach (var item in ((ContextMenu)sender).Items.OfType<MenuItem>())
            if (item.Tag is System.Windows.Input.ICommand command)
                item.IsEnabled = command.CanExecute(null);
    }

    private void EnterPresetName(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: System.Windows.Input.ICommand command } item || !command.CanExecute(null)) return;
        bool vr = command == workspace.SaveVrPresetCommand || command == workspace.RenameVrPresetCommand;
        bool rename = command == workspace.RenameVrPresetCommand || command == workspace.RenameOutputPresetCommand;
        var title = item.Header.ToString() ?? "";
        var dialog = new Window
        {
            Owner = this, Title = title, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height, Width = 320, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        var name = new TextBox { MaxLength = 80, Text = rename ? (vr ? workspace.SelectedVrPreset?.Name : workspace.SelectedOutputPreset?.Name) ?? "" : "" };
        var label = new Label { Content = UiLanguage.Text("Preset name"), Target = name, Foreground = (System.Windows.Media.Brush)FindResource("TextBrush") };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,12,0,0) };
        var cancel = new Button { Content = UiLanguage.Text("Cancel"), IsCancel = true };
        var accept = new Button { Content = title, IsDefault = true, IsEnabled = name.Text.Trim().Length > 0 };
        name.TextChanged += (_, _) => accept.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        accept.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(cancel);
        actions.Children.Add(accept);
        panel.Children.Add(label);
        panel.Children.Add(name);
        panel.Children.Add(actions);
        dialog.Content = panel;
        dialog.ContentRendered += (_, _) => { name.Focus(); name.SelectAll(); };
        if (dialog.ShowDialog() != true || !command.CanExecute(null)) return;
        if (vr) workspace.VrPresetName = name.Text.Trim();
        else workspace.OutputPresetName = name.Text.Trim();
        command.Execute(null);
    }

    private void OpenSettings(object sender, RoutedEventArgs e) => ShowSettings();

    public System.Windows.Input.ICommand OpenStorageSettingsCommand =>
        openStorageSettingsCommand ??= new CommunityToolkit.Mvvm.Input.RelayCommand(() => ShowSettings(openStorage: true));

    private System.Windows.Input.ICommand? openStorageSettingsCommand;

    private void ShowSettings(bool openStorage = false)
    {
        var settings = new SettingsWindow(workspace, openStorage) { Owner = this };
        settings.ShowDialog();
    }

    private void SeekDragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e) =>
        workspace.StartSeekDrag();

    private void SeekDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) =>
        workspace.FinishSeekDrag();

    private void FolderChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is LibraryFolder folder && workspace.SelectFolderCommand.CanExecute(folder))
            workspace.SelectFolderCommand.Execute(folder);
    }

    private async void FolderExpanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { DataContext: LibraryFolder folder })
            await workspace.ExpandFolderAsync(folder);
    }

    private async void LoadMediaRow(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MediaItem item })
            await workspace.LoadLibraryItemAsync(item);
    }

    private async void MediaRowChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MediaItem prior) prior.LibraryVisible = false;
        if (sender is FrameworkElement { IsLoaded: true } && e.NewValue is MediaItem item)
            await workspace.LoadLibraryItemAsync(item);
    }

    private void UnloadMediaRow(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MediaItem item }) item.LibraryVisible = false;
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
