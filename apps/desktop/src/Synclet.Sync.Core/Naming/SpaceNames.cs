using System.Globalization;
using Synclet.Sync.Core.Api;

namespace Synclet.Sync.Core.Naming;

/// <summary>Display names of an account's spaces, unique per name key.</summary>
public static class SpaceNames
{
    public const string PersonalKind = "personal";

    public static string PersonalName(CultureInfo ui) =>
        ui.TwoLetterISOLanguageName == "de" ? "Meine Dateien" : "My Files";

    /// <summary>
    /// One name per space, in the order of <paramref name="spaces"/>. The personal space is named by the UI
    /// language and claims its name first; later duplicates get " (2)", " (3)", ...
    /// </summary>
    public static IReadOnlyList<string> Assign(IReadOnlyList<SyncSpace> spaces, CultureInfo ui)
    {
        var result = new string[spaces.Count];
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var order = Enumerable.Range(0, spaces.Count)
            .OrderBy(i => spaces[i].Kind == PersonalKind ? 0 : 1)
            .ThenBy(i => i);
        foreach (var i in order)
        {
            var wanted = spaces[i].Kind == PersonalKind ? PersonalName(ui) : spaces[i].Name;
            var name = wanted;
            for (var n = 2; !taken.Add(NameKey.Of(name)); n++) name = $"{wanted} ({n})";
            result[i] = name;
        }
        return result;
    }
}
