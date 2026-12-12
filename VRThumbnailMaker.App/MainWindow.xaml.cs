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
        workspace.ConfirmRename = message => MessageBox.Show(this, message, UiLanguage.Text("Rename video and outputs"),
            MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;
        workspace.ConfirmFileRenames = ConfirmFileRenames;
        workspace.ConfirmCatalog = message => OrganizerDialog(message, true);
        workspace.InspectCatalog = message => OrganizerDialog(message, false);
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

    private void QueueRowContextOpening(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;
        ShowQueueRowMenu((FrameworkElement)sender, true);
    }

    private void OpenQueueRowMenu(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ShowQueueRowMenu((FrameworkElement)sender, false);
    }

    private void ShowQueueRowMenu(FrameworkElement anchor, bool atMouse)
    {
        if (anchor.DataContext is not QueueItem job) return;
        workspace.SelectedJob = job;
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("PresetMenu"),
            ItemContainerStyle = (Style)FindResource("PresetMenuAction"),
            PlacementTarget = anchor,
            Placement = atMouse ? System.Windows.Controls.Primitives.PlacementMode.MousePoint : System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        void Add(string label, System.Windows.Input.ICommand command, string? parameter = null)
        {
            var item = new MenuItem { Header = UiLanguage.Text(label) };
            item.Click += (_, _) =>
            {
                if (!workspace.Jobs.Contains(job)) return;
                workspace.SelectedJob = job;
                if (command.CanExecute(parameter)) command.Execute(parameter);
            };
            menu.Items.Add(item);
        }
        if (job.Status is "Pending" or "Paused")
        {
            Add("Move up", workspace.MoveQueueCommand, "up");
            Add("Move down", workspace.MoveQueueCommand, "down");
        }
        if (job.Outputs.Any(o => o.Status is "Failed" or "Interrupted" or "Cancelled"))
            Add("Retry", workspace.RetryQueueCommand, "job");
        if (job.Outputs.Any(o => o.Status is "Preparing" or "Running" or "Pending" or "Paused" or "Awaiting decision"))
            Add("Cancel selected job", workspace.CancelQueueCommand, "selected");
        if (job.Status is not ("Preparing" or "Running" or "Pausing" or "Cancelling"))
            Add("Remove", workspace.RemoveJobCommand);
        if (menu.Items.Count > 0) menu.IsOpen = true;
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

    private async void RenameLibraryVideo(object sender, RoutedEventArgs e)
    {
        if (workspace.SelectedMedia is not { Sample: false } media) return;
        var title = UiLanguage.Text("Rename video and outputs");
        var dialog = new Window { Owner = this, Title = title, Width = 430, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var panel = new StackPanel { Margin = new Thickness(16) };
        var name = new TextBox { Text = System.IO.Path.GetFileNameWithoutExtension(media.Path) };
        panel.Children.Add(new TextBlock { Text = media.Name, Margin = new Thickness(0,0,0,8) });
        panel.Children.Add(name);
        var next = new Button { Content = UiLanguage.Text("Review changes"), IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right };
        next.Click += (_, _) => dialog.DialogResult = true;
        panel.Children.Add(next);
        dialog.Content = panel;
        dialog.ContentRendered += (_, _) => { name.Focus(); name.SelectAll(); };
        if (dialog.ShowDialog() == true) await workspace.RenameLibraryVideoAsync(media, name.Text);
    }

    private bool ConfirmFileRenames(int videos, IReadOnlyList<KeyValuePair<string, string>> moves)
    {
        var dialog = new Window { Owner = this, Title = UiLanguage.Text("Rename files"), Width = 640,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        var body = new StackPanel { Margin = new Thickness(16) };
        body.Children.Add(new TextBlock { Text = UiLanguage.Format("{0} videos · {1} outputs", videos, moves.Count - videos),
            Style = (Style)FindResource("Heading") });
        foreach (var move in moves.Take(2))
            body.Children.Add(new TextBlock { Text = $"{System.IO.Path.GetFileName(move.Key)} → {System.IO.Path.GetFileName(move.Value)}",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) });
        if (moves.Count > 2) body.Children.Add(new TextBlock { Text = UiLanguage.Format("And {0} more", moves.Count - 2),
            Style = (Style)FindResource("Muted") });
        var details = new Expander { Header = UiLanguage.Text("Show all paths"), Margin = new Thickness(0, 10, 0, 8) };
        details.Expanded += (_, _) =>
        {
            details.Content ??= new TextBox { IsReadOnly = true, Height = 170, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Text = string.Join("\n\n", moves.Select(m => m.Key + "\n → " + m.Value)) };
        };
        body.Children.Add(details);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(new Button { Content = UiLanguage.Text("Cancel"), IsCancel = true });
        var apply = new Button { Content = UiLanguage.Format("Rename {0} files", moves.Count), Style = (Style)FindResource("Primary") };
        apply.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(apply);
        body.Children.Add(actions);
        dialog.Content = body;
        return dialog.ShowDialog() == true;
    }

    private bool OrganizerDialog(string message, bool review)
    {
        var dialog = new Window { Owner = this, Title = UiLanguage.Text(review ? "Review changes" : "Related files"), Width = 700, Height = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var body = new DockPanel { Margin = new Thickness(12) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = UiLanguage.Text(review ? "Cancel" : "Close"), IsCancel = true };
        var apply = new Button { Content = UiLanguage.Text("Apply") };
        apply.Click += (_,_) => dialog.DialogResult = true;
        actions.Children.Add(cancel);
        if (review) actions.Children.Add(apply);
        DockPanel.SetDock(actions,Dock.Bottom); body.Children.Add(actions);
        body.Children.Add(new TextBox { Text = message, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = body;
        return dialog.ShowDialog() == true;
    }

    private void CatalogFolderChanged(object sender, RoutedPropertyChangedEventArgs<object> e) =>
        workspace.SelectCatalogFolder(e.NewValue as CatalogFolderNode);

    private async void CatalogFolderExpanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { DataContext: CatalogFolderNode node })
            await workspace.ExpandCatalogFolderAsync(node);
    }

    private async void AddOrganizerFolder(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = UiLanguage.Text("Add folder"), Multiselect = true };
        if (picker.ShowDialog(this) == true) await workspace.AddCatalogLocationsAsync(picker.FolderNames);
    }

    private GridViewColumnHeader? sortedOrganizerHeader;
    private void SortOrganizerColumn(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Tag: string column } header) return;
        var direction = workspace.SortCatalog(column);
        if (sortedOrganizerHeader != null)
            System.Windows.Automation.AutomationProperties.SetItemStatus(sortedOrganizerHeader, "");
        System.Windows.Automation.AutomationProperties.SetItemStatus(header,
            direction == System.ComponentModel.ListSortDirection.Ascending ? " ▲" : " ▼");
        sortedOrganizerHeader = header;
        e.Handled = true;
    }

    private void OrganizerSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        workspace.SelectCatalogFiles(OrganizerList.SelectedItems.Cast<CatalogFile>());

    private void ToggleOrganizerSelection(object sender, RoutedEventArgs e)
    {
        if (workspace.VisibleSelectionState == true) OrganizerList.UnselectAll();
        else OrganizerList.SelectAll();
        e.Handled = true;
    }

    private async void OpenOrganizerFileLocation(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: CatalogFile file })
            await workspace.OpenCatalogFileLocationAsync(file.Path);
    }

    private void EditSingleFile(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CatalogFile file }) return;
        OrganizerList.UnselectAll();
        OrganizerList.SelectedItem = file;
        if (InspectorPane.Visibility != Visibility.Visible)
            TogglePanel(InspectorColumn, InspectorPane, InspectorSplitter, ShowInspector, 205, ref inspectorWidth);
        InspectorPane.UpdateLayout();
        FindCodeEditor(InspectorPane)?.FocusEditor();
        e.Handled = true;
    }

    private static Controls.CatalogSuggestBox? FindCodeEditor(DependencyObject parent)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is Controls.CatalogSuggestBox { Name: "SingleFileCode" } editor) return editor;
            if (FindCodeEditor(child) is { } match) return match;
        }
        return null;
    }

    private void OrganizerCheck(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: CatalogFile file } check) return;
        if (check.IsChecked == true) OrganizerList.SelectedItems.Add(file);
        else OrganizerList.SelectedItems.Remove(file);
        e.Handled = true;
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
