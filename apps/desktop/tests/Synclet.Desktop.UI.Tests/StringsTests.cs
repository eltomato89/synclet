using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using System.Reflection;
using Synclet.Desktop.UI.Localization;
using Synclet.Sync.Core.Api;

namespace Synclet.Desktop.UI.Tests;

[Collection("Strings")]
public class StringsTests
{
    private static Dictionary<string, string> Load(CultureInfo culture)
    {
        var set = Strings.Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)
            ?? throw new InvalidOperationException($"No resources for '{culture.Name}'.");
        return set.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);
    }

    [Fact]
    public void Strings_exist_in_de_and_en()
    {
        var de = Load(CultureInfo.InvariantCulture);
        var en = Load(CultureInfo.GetCultureInfo("en"));

        Assert.NotEmpty(de);
        Assert.Equal(de.Keys.Order(), en.Keys.Order());
        foreach (var (key, value) in de)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), key);
            Assert.False(string.IsNullOrWhiteSpace(en[key]), key);
            // Same placeholders in both languages.
            Assert.Equal(Placeholders(value), Placeholders(en[key]));
        }

        // Every key the code and the views use exists.
        foreach (var key in UsedKeys()) Assert.True(de.ContainsKey(key), $"Missing resource key '{key}'.");

        // Dynamic keys: "Problem_" + a server error code (ProblemViewModel); each must name a real code.
        var codes = typeof(SyncErrorCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToHashSet();
        foreach (var key in de.Keys.Where(k => k.StartsWith("Problem_", StringComparison.Ordinal) && k != "Problem_General"))
            Assert.Contains(key["Problem_".Length..], codes);
    }

    [Fact]
    public void Core_error_codes_the_ui_translates_have_texts_in_de_and_en()
    {
        var de = Load(CultureInfo.InvariantCulture);
        var en = Load(CultureInfo.GetCultureInfo("en"));
        string[] mapped =
        [
            SyncErrorCodes.TooLarge, SyncErrorCodes.InsufficientStorage, SyncErrorCodes.InvalidName,
            SyncErrorCodes.Forbidden, SyncErrorCodes.NameConflict, SyncErrorCodes.SpaceUnavailable,
            SyncErrorCodes.FileChanging,
        ];
        foreach (var code in mapped)
        {
            Assert.True(de.ContainsKey("Problem_" + code), $"Missing German text for '{code}'.");
            Assert.True(en.ContainsKey("Problem_" + code), $"Missing English text for '{code}'.");
        }
    }

    [Fact]
    public void Culture_follows_the_system_language()
    {
        Assert.Equal(CultureInfo.InvariantCulture, Strings.Resolve(CultureInfo.GetCultureInfo("de-AT")));
        Assert.Equal("en", Strings.Resolve(CultureInfo.GetCultureInfo("en-US")).Name);
        Assert.Equal("en", Strings.Resolve(CultureInfo.GetCultureInfo("fr-FR")).Name);
        Assert.Equal("Konto hinzufügen", Strings.Resources.GetString("Main_AddAccount", CultureInfo.InvariantCulture));
        Assert.Equal("Add Account", Strings.Resources.GetString("Main_AddAccount", CultureInfo.GetCultureInfo("en")));
    }

    private static string[] Placeholders(string text) =>
        Regex.Matches(text, @"\{\d+\}").Select(m => m.Value).Distinct().Order().ToArray();

    /// <summary>
    /// Keys referenced in the UI sources: <c>{l:Loc Key}</c> in XAML and every C# string literal shaped like a key
    /// (<c>"Area_Name"</c>), so keys passed around as arguments (<c>ReportError("Offline_PinFailed", e)</c>) count too.
    /// </summary>
    private static IEnumerable<string> UsedKeys()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Synclet.Desktop.UI"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var src = Path.Combine(dir.FullName, "src", "Synclet.Desktop.UI");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
                     .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".axaml", StringComparison.Ordinal))
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(text, @"\{l:Loc\s+(\w+)\}|""([A-Z][A-Za-z0-9]*_[A-Za-z0-9_]+)"""))
                keys.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        }
        Assert.NotEmpty(keys);
        return keys;
    }
}
