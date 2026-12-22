using ReflexRenamer.Core.Rename;

namespace ReflexRenamer.Core.Tests;

public class RenamedPathsTests
{
    [Theory]
    [InlineData(@"C:\a", @"C:\b")]
    [InlineData(@"C:\A\x", @"C:\b\x")]
    [InlineData(@"C:\ab", @"C:\ab")]
    [InlineData(@"C:\", @"C:\")]
    public void フォルダ自身と配下だけが変わる(string path, string expected) =>
        Assert.Equal(expected, RenamedPaths.Map(path, [(@"C:\a", @"C:\b")]));

    [Fact]
    public void 深い階層から順に変えた記録をたどる() =>
        Assert.Equal(@"C:\b\y\z", RenamedPaths.Map(@"C:\a\x\z", [(@"C:\a\x", @"C:\a\y"), (@"C:\a", @"C:\b")]));

    [Fact]
    public void 空いた名前に別のフォルダが入っても混同しない()
    {
        (string, string)[] pairs = [(@"C:\b", @"C:\c"), (@"C:\a", @"C:\b")];
        Assert.Equal(@"C:\c", RenamedPaths.Map(@"C:\b", pairs));
        Assert.Equal(@"C:\b", RenamedPaths.Map(@"C:\a", pairs));
    }
}
