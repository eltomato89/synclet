using System.Globalization;
using System.Resources;

namespace Synclet.Sync.Core.Localization;

/// <summary>
/// Texts of the sync core (<c>CoreStrings.resx</c> = German, <c>CoreStrings.en.resx</c> = English), by the UI culture
/// the runtime was given: German for <c>de</c>, English otherwise (like the shared UI).
/// </summary>
internal static class CoreStrings
{
    private static readonly ResourceManager Resources =
        new("Synclet.Sync.Core.Localization.CoreStrings", typeof(CoreStrings).Assembly);

    public static string Format(CultureInfo ui, string key, params object?[] args)
    {
        var culture = ui.TwoLetterISOLanguageName == "de" ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo("en");
        return string.Format(ui, Resources.GetString(key, culture) ?? key, args);
    }
}
