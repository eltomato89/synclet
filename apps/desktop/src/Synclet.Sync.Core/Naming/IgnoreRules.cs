namespace Synclet.Sync.Core.Naming;

/// <summary>Which names are never synced (SYNC_API §4.3) and which local files are editor scratch files.</summary>
public static class IgnoreRules
{
    private static readonly HashSet<string> IgnoredExact = new(StringComparer.Ordinal)
    {
        ".DS_Store", ".Spotlight-V100", ".Trashes", ".fseventsd", ".TemporaryItems", ".localized",
        "Thumbs.db", "desktop.ini", "$RECYCLE.BIN", "@eaDir", "#recycle", "lost+found",
    };

    /// <summary>The server refuses these names; clients skip them locally and never upload them.</summary>
    public static bool IsIgnored(string name)
    {
        if (IgnoredExact.Contains(name)) return true;
        if (name.StartsWith("._", StringComparison.Ordinal)) return true;
        if (name.StartsWith("~$", StringComparison.Ordinal)) return true;
        if (name.StartsWith("~WRL", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith(".~lock.", StringComparison.Ordinal) && name.EndsWith('#')) return true;
        if (name.StartsWith(".synclet-tmp-", StringComparison.Ordinal)) return true;
        if (name.StartsWith(".synclet-trash-", StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// Transient local files that must not be uploaded although the server would accept the name
    /// (GIO/LibreOffice/Office scratch files, editor backups). Word saves through <c>~WRD0000.tmp</c>/<c>~WRL0001.tmp</c>
    /// (any <c>~WR?…tmp</c>), Excel through 8 hex digits without extension or with <c>.tmp</c>; the 8-hex rules apply
    /// to files only (a folder named <c>20261130</c> is a normal folder).
    /// </summary>
    public static bool IsTemporary(string name, bool isFolder)
    {
        if (isFolder) return IsTemporaryName(name);
        return IsTemporaryName(name) || IsExcelTemp(name);
    }

    /// <summary><see cref="IsTemporary(string, bool)"/> for a file.</summary>
    public static bool IsTemporary(string name) => IsTemporary(name, isFolder: false);

    /// <summary>
    /// A temporary name (<see cref="IsTemporary(string, bool)"/>) that a user may just as well give: a trailing <c>~</c>,
    /// 8 hex digits (<c>20261130</c>), LibreOffice's <c>lu….tmp</c>. Such an item is a scratch item only while it is new
    /// or still changing.
    /// </summary>
    public static bool IsScratchName(string name, bool isFolder) =>
        !IsIgnored(name) && !IsWordTemp(name)
        && ((name.EndsWith('~') && name.Length > 1) || IsLibreOfficeTemp(name) || (!isFolder && IsExcelTemp(name)));

    private static bool IsTemporaryName(string name)
    {
        if (name.StartsWith(".goutputstream-", StringComparison.Ordinal)) return true;
        if (name.EndsWith('~') && name.Length > 1) return true;
        if (name.StartsWith(".~lock.", StringComparison.Ordinal) && name.EndsWith('#')) return true;
        if (name.StartsWith("~$", StringComparison.Ordinal)) return true;
        if (IsLibreOfficeTemp(name)) return true;
        if (IsWordTemp(name)) return true;
        return false;
    }

    // "~WR" + at least one character + ".tmp" (~WRD, ~WRF, ~WRL …), any case.
    private static bool IsWordTemp(string name) =>
        name.Length > 7
        && name.StartsWith("~WR", StringComparison.OrdinalIgnoreCase)
        && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

    // Exactly 8 hex digits, without extension or with ".tmp".
    private static bool IsExcelTemp(string name)
    {
        var stem = name.Length == 12 && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ? name.AsSpan(0, 8) : name.AsSpan();
        if (stem.Length != 8) return false;
        foreach (var c in stem)
            if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }

    // LibreOffice writes "lu<digits/letters>.tmp" while saving.
    private static bool IsLibreOfficeTemp(string name)
    {
        if (!name.StartsWith("lu", StringComparison.Ordinal) || !name.EndsWith(".tmp", StringComparison.Ordinal)) return false;
        var middle = name.AsSpan(2, name.Length - 6);
        if (middle.Length == 0) return false;
        foreach (var c in middle)
            if (!char.IsAsciiLetterOrDigit(c)) return false;
        return true;
    }
}
