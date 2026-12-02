using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;

namespace VRThumbnailMaker.App.Localization;

[MarkupExtensionReturnType(typeof(object))]
public sealed class LocExtension : MarkupExtension, IMultiValueConverter
{
    public string? Key { get; set; }
    public string? Path { get; set; }
    public string? Format { get; set; }
    public string? Empty { get; set; }
    public RelativeSource? RelativeSource { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new MultiBinding { Mode = BindingMode.OneWay, Converter = this };
        binding.Bindings.Add(new Binding(nameof(UiLanguage.Culture)) { Source = UiLanguage.Current });
        if (Key is null)
        {
            var value = Path is null ? new Binding() : new Binding(Path);
            if (RelativeSource is not null) value.RelativeSource = RelativeSource;
            binding.Bindings.Add(value);
        }
        return binding.ProvideValue(serviceProvider);
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values[0] is not CultureInfo language) return DependencyProperty.UnsetValue;
        var key = Key ?? (values[1] switch { string value => value, Enum value => value.ToString(), _ => Empty });
        if (key is null) return "";
        var text = UiLanguage.Translate(key, language);
        return Format is null ? text : string.Format(language, UiLanguage.Translate(Format, language), text);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
