using System.Globalization;
using System.Resources;

namespace Synclet.Desktop.UI.Localization;

/// <summary>
/// The UI texts (<c>Strings.resx</c> = German, <c>Strings.en.resx</c> = English). German for a German system
/// language, English for every other.
/// </summary>
public static class Strings
{
    public static readonly ResourceManager Resources =
        new("Synclet.Desktop.UI.Localization.Strings", typeof(Strings).Assembly);

    private static CultureInfo _culture = Resolve(CultureInfo.CurrentUICulture);

    /// <summary>The culture of the texts; set once at startup (defaults to the system language).</summary>
    public static CultureInfo Culture
    {
        get => _culture;
        set => _culture = Resolve(value);
    }

    /// <summary>German (the neutral resources) for "de-*", English for everything else.</summary>
    public static CultureInfo Resolve(CultureInfo ui) =>
        ui.TwoLetterISOLanguageName == "de" ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo("en");

    /// <summary>The text of <paramref name="key"/>; a missing key shows as the key itself.</summary>
    public static string Get(string key) => Resources.GetString(key, _culture) ?? key;

    public static string Format(string key, params object?[] args) =>
        string.Format(FormatCulture, Get(key), args);

    /// <summary>Culture for numbers and dates in the texts.</summary>
    public static CultureInfo FormatCulture =>
        _culture.Equals(CultureInfo.InvariantCulture) ? CultureInfo.GetCultureInfo("de") : _culture;
}
