using System.Resources;
using Synclet.Desktop.UI.Localization;

namespace Synclet.Windows.App.Localization;

/// <summary>
/// Texts of the Windows app (<c>AppStrings.resx</c> = German, <c>AppStrings.en.resx</c> = English), in the language
/// the shared UI chose (<see cref="Strings.Culture"/>).
/// </summary>
internal static class AppStrings
{
    private static readonly ResourceManager Resources =
        new("Synclet.Windows.App.Localization.AppStrings", typeof(AppStrings).Assembly);

    public static string? Find(string key) => Resources.GetString(key, Strings.Culture);

    public static string Get(string key) => Find(key) ?? key;

    public static string Format(string key, params object?[] args) => string.Format(Strings.FormatCulture, Get(key), args);
}
