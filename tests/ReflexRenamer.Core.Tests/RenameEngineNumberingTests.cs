using ReflexRenamer.Core.Rename;

namespace ReflexRenamer.Core.Tests;

/// <summary>「フォルダごとにリセット」の連番。</summary>
public class RenameEngineNumberingTests
{
    private static string Preview(string replace, bool reset, params (string Path, int Day)[] files)
    {
        var options = new RenameOptions { Search = "*", Replace = replace, NumberStart = 1, ResetNumberByFolder = reset };
        var items = files.Select(f => new FileItem(f.Path, false, 0, new DateTime(2026, 1, f.Day), new DateTime(2026, 1, f.Day), new DateTime(2026, 1, f.Day)));
        return string.Join(",", new RenameEngine(options).Preview(items).Select(r => r.NewName));
    }

    [Theory]
    [InlineData(true, "1_a,2_b,1_c,2_d")]
    [InlineData(false, "1_a,2_b,3_c,4_d")]
    public void その場のリネームでは今のフォルダごとに数える(bool reset, string expected) =>
        Assert.Equal(expected, Preview(@"?_\0", reset, (@"C:\t\A\a", 1), (@"C:\t\A\b", 1), (@"C:\t\B\c", 1), (@"C:\t\B\d", 1)));

    [Theory]
    [InlineData(true, "01/1,02/1,01/2,02/2")]
    [InlineData(false, "01/1,02/2,01/3,02/4")]
    public void 振り分けるときは行き先のフォルダごとに数える(bool reset, string expected) =>
        Assert.Equal(expected, Preview(@"\d/?", reset, (@"C:\t\a", 1), (@"C:\t\b", 2), (@"C:\t\c", 1), (@"C:\t\d", 2)));

    [Fact]
    public void 別のフォルダから同じ行き先に集めるときは通しで数える() =>
        Assert.Equal("../all/1,../all/2", Preview("../all/?", true, (@"C:\t\A\a", 1), (@"C:\t\B\b", 1)));

    [Fact]
    public void フォルダ名に連番を使っても1件ごとにはリセットしない() =>
        Assert.Equal("d1/1,d2/2", Preview("d?/?", true, (@"C:\t\a", 1), (@"C:\t\b", 1)));
}
