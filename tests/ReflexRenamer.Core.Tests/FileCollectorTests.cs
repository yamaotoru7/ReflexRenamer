using ReflexRenamer.Core.Rename;

namespace ReflexRenamer.Core.Tests;

public sealed class FileCollectorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ReflexRenamerTests", Guid.NewGuid().ToString("N"));

    public FileCollectorTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        foreach (var n in new[] { "b.txt", "a.jpg", "sub/c.txt", "file10.txt", "file2.txt" })
        {
            File.WriteAllText(Path.Combine(_dir, n), n);
        }
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void SpecifiedPathsKeepOrderAndApplyFilter()
    {
        var items = FileCollector.CollectSpecified([Path.Combine(_dir, "b.txt"), Path.Combine(_dir, "a.jpg"), Path.Combine(_dir, "missing.txt")], new CollectOptions { Filter = "*.txt" });
        Assert.Equal(["b.txt"], items.Select(i => i.Name));
    }

    [Fact]
    public void SpecifiedFolderIsExpandedOnlyWhenRecursive()
    {
        string sub = Path.Combine(_dir, "sub");
        Assert.Empty(FileCollector.CollectSpecified([sub], new CollectOptions()));
        var items = FileCollector.CollectSpecified([sub], new CollectOptions { Recursive = true, Folders = true });
        Assert.Equal(["sub", "c.txt"], items.Select(i => i.Name));
    }

    [Fact]
    public void NaturalOrderComparesNumbersNumerically()
    {
        var names = new[] { "file10.txt", "file2.txt", "a.jpg" }.OrderBy(n => n, NaturalOrder.Instance).ToArray();
        Assert.Equal(["a.jpg", "file2.txt", "file10.txt"], names);
    }

    [Fact]
    public void ExplorerOrderPutsSymbolsFirstAndComparesNumbersNumerically()
    {
        var names = new[] { "file10.txt", "abc", "_title", "000", "file2.txt", "README", "report" }.OrderBy(n => n, FileOrder.Explorer).ToArray();
        Assert.Equal(["_title", "000", "abc", "file2.txt", "file10.txt", "README", "report"], names);
    }

    [Fact]
    public void DefaultOrderIsExplorerWithFoldersFirst()
    {
        var items = FileCollector.Collect(_dir, new CollectOptions { Folders = true });
        Assert.Equal("sub,a.jpg,b.txt,file2.txt,file10.txt", string.Join(",", items.Select(i => i.Name)));
    }

    // 以下はオリジナル版の実測（compare explore-target-filter）に合わせたフィルタの規則。フォルダへの適用だけはオリジナル版と違い、書いたとおりの名前で絞る

    [Theory]
    [InlineData("*", "a.jpg,b.txt,file10.txt,file2.txt,sub")]
    [InlineData("", "a.jpg,b.txt,file10.txt,file2.txt,sub")]
    [InlineData("*.*", "a.jpg,b.txt,file10.txt,file2.txt,sub")]
    [InlineData("jpg", "a.jpg")]
    [InlineData("txt;jpg", "b.txt,file10.txt,file2.txt,a.jpg")]
    [InlineData("*.TXT;*.txt", "b.txt,file10.txt,file2.txt,b.txt,file10.txt,file2.txt")]
    [InlineData("*;*.jpg", "a.jpg,b.txt,file10.txt,file2.txt,sub,a.jpg")]
    [InlineData("a*", "")]
    [InlineData("sub", "sub")]
    [InlineData("su*", "sub")]
    [InlineData("SU?", "sub")]
    [InlineData("su", "")]
    [InlineData("txt;su*", "b.txt,file10.txt,file2.txt,sub")]
    [InlineData("?.txt;", "b.txt")]
    public void FilterIsListedPerPatternAndAppliesToFolders(string filter, string expected)
    {
        var items = FileCollector.Collect(_dir, new CollectOptions { Folders = true, Filter = filter, Order = FileOrder.Ntfs });
        Assert.Equal(expected, string.Join(",", items.Select(i => i.Name)));
    }

    [Fact]
    public void RecursiveAppliesFilterToFoldersButLooksInsideAll()
    {
        var items = FileCollector.Collect(_dir, new CollectOptions { Folders = true, Recursive = true, Filter = "*.txt;*.jpg", Order = FileOrder.Ntfs });
        Assert.Equal("b.txt,file10.txt,file2.txt,a.jpg,c.txt", string.Join(",", items.Select(i => i.Name)));
        var none = FileCollector.Collect(_dir, new CollectOptions { Folders = true, Recursive = true, Filter = "x*", Order = FileOrder.Ntfs });
        Assert.Empty(none);
        // 一致しないフォルダ（sub）の中でも、一致するフォルダは出る
        Directory.CreateDirectory(Path.Combine(_dir, "sub", "deep"));
        var deep = FileCollector.Collect(_dir, new CollectOptions { Folders = true, Recursive = true, Filter = "de*" });
        Assert.Equal(["deep"], deep.Select(i => i.Name));
    }

    [Theory]
    [InlineData("*", "sub")]
    [InlineData("su*", "sub")]
    [InlineData("*.txt", "")]
    public void SpecifiedFolderIsFiltered(string filter, string expected)
    {
        var items = FileCollector.CollectSpecified([Path.Combine(_dir, "sub")], new CollectOptions { Folders = true, Filter = filter });
        Assert.Equal(expected, string.Join(",", items.Select(i => i.Name)));
    }
}
