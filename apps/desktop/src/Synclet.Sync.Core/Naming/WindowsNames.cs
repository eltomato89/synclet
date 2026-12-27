using System.Text;

namespace Synclet.Sync.Core.Naming;

/// <summary>
/// Windows file name rules. Server names may contain characters Windows forbids; they are mapped
/// deterministically (and, for the visible cases, reversibly) to a valid local name.
/// Pure string logic, so it is testable on every platform.
/// </summary>
public static class WindowsNames
{
    public const int MaxComponentLength = 255;

    // Look-alike full-width characters (as OneDrive and Nextcloud do).
    private static readonly Dictionary<char, char> ToLocalMap = new()
    {
        ['<'] = '＜',
        ['>'] = '＞',
        [':'] = '：',
        ['"'] = '＂',
        ['/'] = '／',
        ['\\'] = '＼',
        ['|'] = '｜',
        ['?'] = '？',
        ['*'] = '＊',
    };

    private static readonly Dictionary<char, char> ToServerMap = ToLocalMap.ToDictionary(p => p.Value, p => p.Key);

    private const char FullWidthDot = '．';

    private static readonly HashSet<string> Reserved = BuildReserved();

    private static HashSet<string> BuildReserved()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CON", "PRN", "AUX", "NUL" };
        foreach (var digit in "123456789¹²³")
        {
            set.Add("COM" + digit);
            set.Add("LPT" + digit);
        }
        return set;
    }

    /// <summary>Is the name usable unchanged as a Windows file name?</summary>
    public static bool IsValidLocal(string name) => name.Length > 0 && ToLocal(name) == name;

    /// <summary>Server name to a valid local name. Deterministic.</summary>
    public static string ToLocal(string serverName)
    {
        if (string.IsNullOrEmpty(serverName) || serverName == "." || serverName == "..") return "_";

        var sb = new StringBuilder(serverName.Length);
        foreach (var c in serverName)
        {
            if (c < 0x20 || c == 0x7F) sb.Append('_');
            else if (ToLocalMap.TryGetValue(c, out var r)) sb.Append(r);
            else sb.Append(c);
        }

        // Cut first: the cut can leave a trailing dot or space, or a reserved name.
        var result = ReplaceTrailing(Truncate(sb.ToString(), MaxComponentLength));
        if (IsReserved(result))
        {
            result = Truncate(result, MaxComponentLength - 1);
            var dot = result.IndexOf('.');
            result = ReplaceTrailing(dot >= 0 ? result[..dot] + "_" + result[dot..] : result + "_");
        }
        return result;
    }

    /// <summary>Trailing dots and spaces are not allowed on Windows.</summary>
    private static string ReplaceTrailing(string name)
    {
        var end = name.Length;
        while (end > 0 && (name[end - 1] is '.' or ' ')) end--;
        return name[..end] + name[end..].Replace('.', FullWidthDot).Replace(' ', '_');
    }

    /// <summary>
    /// Local name back to the server name: undoes the full-width replacements, a full-width trailing dot
    /// and the underscore of a reserved device name. Lossy mappings (control characters, trailing spaces,
    /// truncation) cannot be undone; the state database holds the real server name for those.
    /// </summary>
    public static string ToServer(string localName)
    {
        var sb = new StringBuilder(localName.Length);
        foreach (var c in localName) sb.Append(ToServerMap.TryGetValue(c, out var r) ? r : c);

        var end = sb.Length;
        while (end > 0 && sb[end - 1] == FullWidthDot) end--;
        for (var i = end; i < sb.Length; i++) sb[i] = '.';

        var s = sb.ToString();
        var dot = s.IndexOf('.');
        var stem = dot >= 0 ? s[..dot] : s;
        if (stem.EndsWith('_') && Reserved.Contains(stem[..^1]))
            s = stem[..^1] + (dot >= 0 ? s[dot..] : "");
        return s;
    }

    private static bool IsReserved(string name)
    {
        var dot = name.IndexOf('.');
        var stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        return Reserved.Contains(stem);
    }

    private static string Truncate(string name, int max)
    {
        if (name.Length <= max) return name;
        var (stem, ext) = ConflictNames.Split(name);
        return ext.Length >= max ? Cut(name, max) : Cut(stem, max - ext.Length) + ext;
    }

    /// <summary>At most the first <paramref name="max"/> characters, without splitting a surrogate pair.</summary>
    public static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        if (max <= 0) return "";
        return text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];
    }
}
