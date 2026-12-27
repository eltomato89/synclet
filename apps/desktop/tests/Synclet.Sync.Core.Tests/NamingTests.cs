using System.Globalization;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Naming;

namespace Synclet.Sync.Core.Tests;

public class NamingTests
{
    [Theory]
    [InlineData(".DS_Store")]
    [InlineData(".Spotlight-V100")]
    [InlineData(".Trashes")]
    [InlineData(".fseventsd")]
    [InlineData(".TemporaryItems")]
    [InlineData(".localized")]
    [InlineData("Thumbs.db")]
    [InlineData("desktop.ini")]
    [InlineData("$RECYCLE.BIN")]
    [InlineData("@eaDir")]
    [InlineData("#recycle")]
    [InlineData("lost+found")]
    [InlineData("._x")]
    [InlineData("~$x.docx")]
    [InlineData("~WRL0001.tmp")]
    [InlineData("~wrl1.TMP")]
    [InlineData(".~lock.a.odt#")]
    [InlineData(".synclet-tmp-1")]
    [InlineData(".synclet-trash-1")]
    public void IsIgnored_matches_every_server_rule(string name) => Assert.True(IgnoreRules.IsIgnored(name));

    [Theory]
    [InlineData("a.tmp")]
    [InlineData("Bericht.docx")]
    [InlineData(".env")]
    [InlineData("~Notiz.txt")]
    [InlineData(".~lock.ohne-raute")]
    public void IsIgnored_keeps_normal_names(string name) => Assert.False(IgnoreRules.IsIgnored(name));

    [Theory]
    [InlineData(".goutputstream-ABC123")]
    [InlineData("lu123.tmp")]
    [InlineData("datei.txt~")]
    [InlineData(".~lock.a.odt#")]
    [InlineData("~$a.docx")]
    [InlineData("~WRD0000.tmp")]
    [InlineData("~wrf1234.TMP")]
    [InlineData("~WRL0001.tmp")]
    [InlineData("A1B2C3D4")]
    [InlineData("a1b2c3d4.tmp")]
    [InlineData("0F9E8D7C.TMP")]
    public void IsTemporary_detects_editor_scratch_files(string name) => Assert.True(IgnoreRules.IsTemporary(name));

    [Theory]
    [InlineData("notiz.txt")]
    [InlineData("~WR.tmp")]
    [InlineData("~WRD0000.txt")]
    [InlineData("A1B2C3D")]
    [InlineData("A1B2C3D4E")]
    [InlineData("A1B2C3G4")]
    [InlineData("A1B2C3D4.txt")]
    [InlineData("A1B2C3D4.tmp.docx")]
    public void IsTemporary_keeps_normal_names(string name) => Assert.False(IgnoreRules.IsTemporary(name));

    [Theory]
    [InlineData("20261130")]
    [InlineData("A1B2C3D4")]
    [InlineData("A1B2C3D4.tmp")]
    public void IsTemporary_8_hex_rules_apply_to_files_only(string name)
    {
        Assert.True(IgnoreRules.IsTemporary(name, isFolder: false));
        Assert.False(IgnoreRules.IsTemporary(name, isFolder: true));
    }

    [Theory]
    [InlineData("20261130", false, true)]
    [InlineData("20261130", true, false)] // a normal folder anyway
    [InlineData("A1B2C3D4.tmp", false, true)]
    [InlineData("notes~", false, true)]
    [InlineData("backup~", true, true)]
    [InlineData("lu12ab.tmp", false, true)]
    [InlineData("~WRD0000.tmp", false, false)]
    [InlineData(".goutputstream-XY12", false, false)]
    [InlineData("~$a~", false, false)]
    [InlineData("a.txt", false, false)]
    public void IsScratchName_is_a_temporary_name_a_user_may_give(string name, bool isFolder, bool expected) =>
        Assert.Equal(expected, IgnoreRules.IsScratchName(name, isFolder));

    private static readonly DateTime Stamp = new(2026, 11, 29, 14, 5, 0);

    [Theory]
    [InlineData("Bericht.docx", "DevTux", "Bericht (Konflikt DevTux 2026-11-29 14-05).docx")]
    [InlineData(".env", "DevTux", ".env (Konflikt DevTux 2026-11-29 14-05)")]
    [InlineData("a.", "DevTux", "a. (Konflikt DevTux 2026-11-29 14-05)")]
    [InlineData("a.tar.gz", "DevTux", "a.tar (Konflikt DevTux 2026-11-29 14-05).gz")]
    [InlineData("Notizen", "DevTux", "Notizen (Konflikt DevTux 2026-11-29 14-05)")]
    [InlineData("a.txt", "a/b:c", "a (Konflikt a-b-c 2026-11-29 14-05).txt")]
    [InlineData("a.txt", "  ", "a (Konflikt Linux 2026-11-29 14-05).txt")]
    public void ConflictNames_follow_the_spec(string name, string device, string expected) =>
        Assert.Equal(expected, ConflictNames.Build(name, device, Stamp, "Linux"));

    [Fact]
    public void ConflictNames_use_the_fallback_device_of_the_platform() =>
        Assert.Equal("a (Konflikt Windows 2026-11-29 14-05).txt", ConflictNames.Build("a.txt", "", Stamp, "Windows"));

    [Theory]
    [InlineData("a.tar.gz", "a.tar", ".gz")]
    [InlineData(".env", ".env", "")]
    [InlineData("a.", "a.", "")]
    [InlineData("x", "x", "")]
    public void ConflictNames_Split(string name, string stem, string ext) =>
        Assert.Equal((stem, ext), ConflictNames.Split(name));

    [Fact]
    public void NameKey_folds_normalization_and_case() =>
        Assert.Equal(NameKey.Of("Grüsse"), NameKey.Of("GRÜSSE"));

    private static SyncSpace Space(string id, string kind, string name) => new(id, kind, name, "root-" + id, true, null);

    [Fact]
    public void SpaceNames_name_the_personal_space_by_ui_language()
    {
        var spaces = new[] { Space("p", "personal", "ignored") };
        Assert.Equal(["Meine Dateien"], SpaceNames.Assign(spaces, new CultureInfo("de-DE")));
        Assert.Equal(["My Files"], SpaceNames.Assign(spaces, new CultureInfo("en-US")));
    }

    [Fact]
    public void SpaceNames_number_duplicates()
    {
        var spaces = new[] { Space("a", "shared", "Fotos"), Space("b", "shared", "Fotos"), Space("c", "shared", "fotos") };
        Assert.Equal(["Fotos", "Fotos (2)", "fotos (3)"], SpaceNames.Assign(spaces, new CultureInfo("de-DE")));
    }

    [Fact]
    public void SpaceNames_personal_keeps_its_name_even_when_listed_later()
    {
        var spaces = new[] { Space("a", "shared", "Meine Dateien"), Space("p", "personal", "x") };
        Assert.Equal(["Meine Dateien (2)", "Meine Dateien"], SpaceNames.Assign(spaces, new CultureInfo("de-DE")));
    }

    [Theory]
    [InlineData("Bericht.docx", "Bericht.docx")]
    [InlineData("a<b>c.txt", "a＜b＞c.txt")]
    [InlineData("a:b.txt", "a：b.txt")]
    [InlineData("Was?.pdf", "Was？.pdf")]
    [InlineData("x*y|z\"q.txt", "x＊y｜z＂q.txt")]
    [InlineData("tab\there", "tab_here")]
    [InlineData("Ende.", "Ende．")]
    [InlineData("Ende ", "Ende_")]
    [InlineData("CON.txt", "CON_.txt")]
    [InlineData("CON", "CON_")]
    [InlineData("LPT9.tar.gz", "LPT9_.tar.gz")]
    [InlineData("CONSOLE.txt", "CONSOLE.txt")]
    [InlineData("", "_")]
    [InlineData("..", "_")]
    public void WindowsNames_ToLocal_maps_to_valid_names(string server, string local)
    {
        Assert.Equal(local, WindowsNames.ToLocal(server));
        Assert.True(WindowsNames.IsValidLocal(local));
    }

    [Theory]
    [InlineData("a:b.txt")]
    [InlineData("CON.txt")]
    [InlineData("Was?.pdf")]
    [InlineData("a/b\\c")]
    [InlineData("Ende.")]
    [InlineData("Bericht.docx")]
    public void WindowsNames_round_trip_through_ToServer(string server) =>
        Assert.Equal(server, WindowsNames.ToServer(WindowsNames.ToLocal(server)));

    [Fact]
    public void WindowsNames_IsValidLocal_rejects_invalid_names()
    {
        Assert.False(WindowsNames.IsValidLocal("a:b"));
        Assert.False(WindowsNames.IsValidLocal("CON.txt"));
        Assert.False(WindowsNames.IsValidLocal("x."));
        Assert.False(WindowsNames.IsValidLocal(""));
    }

    public static TheoryData<string> LongNames => new()
    {
        "a" + new string(' ', 254) + "b",
        "a" + new string('.', 254) + "b",
        "CON" + new string(' ', 300) + "x.txt", // reserved only after the cut
        "CON" + new string(' ', 248) + ".txt", // 255 characters: the added underscore must stay
        "CON." + new string('x', 249) + "..x",
        "a." + new string('x', 252) + "😀", // extension longer than the limit
        new string('x', 250) + "😀.txt",
    };

    [Theory]
    [MemberData(nameof(LongNames))]
    public void WindowsNames_ToLocal_of_a_long_name_is_valid(string server)
    {
        var mapped = WindowsNames.ToLocal(server);

        Assert.InRange(mapped.Length, 1, 255);
        Assert.False(mapped[^1] is ' ' or '.', "trailing dot or space");
        Assert.False(char.IsHighSurrogate(mapped[^1]), "split surrogate pair");
        Assert.True(WindowsNames.IsValidLocal(mapped));
        Assert.NotEqual("CON", mapped.Split('.')[0].TrimEnd(' '));
    }

    [Fact]
    public void WindowsNames_ToLocal_truncates_long_names_keeping_the_extension()
    {
        var mapped = WindowsNames.ToLocal(new string('a', 300) + ".pdf");
        Assert.Equal(255, mapped.Length);
        Assert.EndsWith(".pdf", mapped);
    }
}
