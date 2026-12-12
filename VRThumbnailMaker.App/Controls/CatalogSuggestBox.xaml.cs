using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace VRThumbnailMaker.App.Controls;

public partial class CatalogSuggestBox : UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string),
        typeof(CatalogSuggestBox), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    public static readonly DependencyProperty CandidatesProperty = DependencyProperty.Register(nameof(Candidates), typeof(IEnumerable),
        typeof(CatalogSuggestBox), new PropertyMetadata(null, CandidatesChanged));
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public IEnumerable? Candidates { get => (IEnumerable?)GetValue(CandidatesProperty); set => SetValue(CandidatesProperty, value); }
    private ListCollectionView? matches;
    private bool choosing;

    public CatalogSuggestBox()
    {
        InitializeComponent();
        Unloaded += (_, _) => ChoicesPopup.IsOpen = false;
    }

    public void FocusEditor() { Editor.Focus(); Editor.SelectAll(); }

    private static void CandidatesChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var box = (CatalogSuggestBox)sender;
        var values = (args.NewValue as IEnumerable)?.Cast<object>().ToList() ?? [];
        var view = new ListCollectionView(values);
        if (args.NewValue is ListCollectionView grouped)
            foreach (var group in grouped.GroupDescriptions) view.GroupDescriptions.Add(group);
        box.matches = view;
        box.Choices.ItemsSource = view;
        if (box.ChoicesPopup.IsOpen) box.ShowMatches(box.Editor.Text);
    }

    private void ShowMatches(string query)
    {
        if (matches == null) return;
        matches.Filter = item => item.ToString()?.Contains(query.Trim(), StringComparison.CurrentCultureIgnoreCase) == true;
        Choices.SelectedIndex = -1;
        ChoicesPopup.IsOpen = matches.Count > 0 && Editor.IsKeyboardFocused;
    }

    private void EditorChanged(object sender, TextChangedEventArgs e)
    {
        if (!choosing && Editor.IsKeyboardFocused) ShowMatches(Editor.Text);
    }

    private void ToggleList(object sender, RoutedEventArgs e)
    {
        if (ChoicesPopup.IsOpen) { ChoicesPopup.IsOpen = false; return; }
        Editor.Focus();
        ShowMatches("");
    }

    private void EditorBlur(object sender, KeyboardFocusChangedEventArgs e) => ChoicesPopup.IsOpen = false;

    private void EditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ChoicesPopup.IsOpen) { ChoicesPopup.IsOpen = false; e.Handled = true; }
        else if (e.Key is Key.Down or Key.Up)
        {
            if (!ChoicesPopup.IsOpen) ShowMatches(Editor.Text);
            if (!ChoicesPopup.IsOpen) return;
            var index = Choices.SelectedIndex;
            Choices.SelectedIndex = index < 0 ? (e.Key == Key.Down ? 0 : Choices.Items.Count - 1)
                : Math.Clamp(index + (e.Key == Key.Down ? 1 : -1), 0, Choices.Items.Count - 1);
            Choices.ScrollIntoView(Choices.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && ChoicesPopup.IsOpen)
        {
            if (Choices.SelectedItem is { } item) Accept(item);
            else ChoicesPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void ChooseWithMouse(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject target && ItemsControl.ContainerFromElement(Choices,target) is ListBoxItem row)
        {
            e.Handled = true;
            Accept(row.Content);
        }
    }

    private void Accept(object item)
    {
        choosing = true;
        try
        {
            Editor.SetCurrentValue(TextBox.TextProperty, item.ToString() ?? "");
            Editor.CaretIndex = Editor.Text.Length;
            ChoicesPopup.IsOpen = false;
        }
        finally { choosing = false; }
    }
}
