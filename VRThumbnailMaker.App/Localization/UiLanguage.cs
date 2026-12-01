using System.ComponentModel;
using System.Globalization;
using System.Resources;

namespace VRThumbnailMaker.App.Localization;

internal sealed class UiLanguage : INotifyPropertyChanged
{
    private static readonly ResourceManager Strings = new(
        "VRThumbnailMaker.App.Localization.Strings", typeof(UiLanguage).Assembly);
    private static readonly CultureInfo WindowsLanguage = CultureInfo.CurrentUICulture;

    public static UiLanguage Current { get; } = new();

    public CultureInfo Culture { get; private set; } = Resolve("auto");

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Apply(string? preference)
    {
        var culture = Resolve(preference);
        if (Culture.Equals(culture)) return;
        Culture = culture;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Culture)));
    }

    public static string Text(string key) => Translate(key, Current.Culture);
    public static string Format(string key, params object[] values) => string.Format(Current.Culture, Text(key), values);

    public static string Translate(string key, CultureInfo culture) =>
        Strings.GetString(key, culture) ?? key;

    private static CultureInfo Resolve(string? preference) => CultureInfo.GetCultureInfo(
        preference switch
        {
            "ko" => "ko",
            "en" => "en",
            _ => WindowsLanguage.TwoLetterISOLanguageName == "ko" ? "ko" : "en"
        });
}
