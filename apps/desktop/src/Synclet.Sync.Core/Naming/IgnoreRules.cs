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
    /// (GIO/LibreOffice/Office scratch files, editor backups).
    /// </summary>
    public static bool IsTemporary(string name)
    {
        if (name.StartsWith(".goutputstream-", StringComparison.Ordinal)) return true;
        if (name.EndsWith('~') && name.Length > 1) return true;
        if (name.StartsWith(".~lock.", StringComparison.Ordinal) && name.EndsWith('#')) return true;
        if (name.StartsWith("~$", StringComparison.Ordinal)) return true;
        if (IsLibreOfficeTemp(name)) return true;
        return false;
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
