using System.Globalization;

namespace Synclet.Sync.Core.Naming;

/// <summary>Names of conflict copies: <c>"&lt;base&gt; (Konflikt &lt;device&gt; yyyy-MM-dd HH-mm).&lt;ext&gt;"</c>.</summary>
public static class ConflictNames
{
    private const string Forbidden = "<>:\"/\\|?*";

    public static string Build(string name, string device, DateTime localTime, string fallbackDevice)
    {
        var (stem, ext) = Split(name);
        var d = string.IsNullOrWhiteSpace(device) ? fallbackDevice : device.Trim();
        d = new string(d.Select(c => c < 0x20 || c == 0x7F || Forbidden.Contains(c) ? '-' : c).ToArray());
        var stamp = localTime.ToString("yyyy-MM-dd HH-mm", CultureInfo.InvariantCulture.DateTimeFormat);
        return $"{stem} (Konflikt {d} {stamp}){ext}";
    }

    /// <summary>Splits at the last dot that is neither first nor last: <c>a.tar.gz</c> is <c>a.tar</c> + <c>.gz</c>.</summary>
    public static (string Stem, string Ext) Split(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot <= 0 || dot == name.Length - 1) return (name, "");
        return (name[..dot], name[dot..]);
    }
}
