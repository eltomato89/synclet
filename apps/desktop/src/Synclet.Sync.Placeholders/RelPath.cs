namespace Synclet.Sync.Placeholders;

/// <summary>
/// Paths relative to the sync root: separated by <c>/</c>, without leading or trailing separator; the sync root
/// itself is <c>""</c>. The first component is a space folder. Pure string logic; comparisons are ordinal (the engine
/// never creates two siblings whose names differ only in case).
/// </summary>
public static class RelPath
{
    public static string Normalize(string path) => path.Replace('\\', '/').Trim('/');

    public static string Combine(string parent, string name) =>
        string.IsNullOrEmpty(parent) ? name : parent + "/" + name;

    public static string Parent(string path)
    {
        var i = path.LastIndexOf('/');
        return i < 0 ? "" : path[..i];
    }

    public static string Name(string path)
    {
        var i = path.LastIndexOf('/');
        return i < 0 ? path : path[(i + 1)..];
    }

    /// <summary>Is <paramref name="path"/> equal to or below <paramref name="ancestor"/> (with the given comparison)?</summary>
    public static bool IsSameOrDescendant(string path, string ancestor, StringComparison comparison = StringComparison.Ordinal) =>
        string.IsNullOrEmpty(ancestor)
        || string.Equals(path, ancestor, comparison)
        || path.StartsWith(ancestor + "/", comparison);

    /// <summary>Replaces the prefix <paramref name="oldPrefix"/> of <paramref name="path"/> by <paramref name="newPrefix"/>.</summary>
    public static string Rebase(string path, string oldPrefix, string newPrefix) =>
        path.Length == oldPrefix.Length ? newPrefix : Combine(newPrefix, path[(oldPrefix.Length + 1)..]);
}
