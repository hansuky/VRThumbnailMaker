using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace VRThumbnailMaker.App.Controls;

public partial class RangeEditor : UserControl
{
    public static readonly DependencyProperty MinimumProperty = Register(nameof(Minimum), 0);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), 100);
    public static readonly DependencyProperty StepProperty = Register(nameof(Step), 1);
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double),
        typeof(RangeEditor), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public RangeEditor() => InitializeComponent();

    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double Step { get => (double)GetValue(StepProperty); set => SetValue(StepProperty, value); }
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    private static DependencyProperty Register(string name, double initial) =>
        DependencyProperty.Register(name, typeof(double), typeof(RangeEditor), new PropertyMetadata(initial));

    private void CommitOnEnter(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        Commit();
        e.Handled = true;
    }

    private void CommitOnBlur(object sender, KeyboardFocusChangedEventArgs e) => Commit();

    private void Commit()
    {
        var culture = Number.Language.GetSpecificCulture();
        if (double.TryParse(Number.Text, NumberStyles.Float, culture, out var value) && double.IsFinite(value))
            SetCurrentValue(ValueProperty, Math.Clamp(value, Minimum, Math.Max(Minimum, Maximum)));
        Number.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
    }
}
