using System.Text.RegularExpressions;

namespace ReflexRenamer.Core.Rename;

/// <summary>ファイル一覧を集めるときの条件（リネームページの「ターゲット」欄）。</summary>
public sealed record CollectOptions
{
    public bool Files { get; init; } = true;

    public bool Folders { get; init; }

    /// <summary>
    /// ワイルドカード。<c>;</c> で区切って複数指定でき、区切りごとに順に列挙する（重複も残す）。
    /// <c>.</c> を含まない語は拡張子とみなす（<c>jpg</c> は <c>*.jpg</c>）。
    /// フォルダには書いたとおりに適用する（<c>su*</c> は su で始まるフォルダ）。
    /// </summary>
    public string Filter { get; init; } = "*";

    public bool Recursive { get; init; }

    /// <summary>サブフォルダをたどる深さ。0 は無制限。</summary>
    public int Depth { get; init; }

    /// <summary>保護されたオペレーティング システム ファイル（隠し属性かつシステム属性）を表示しない。既定はオン。</summary>
    public bool HideProtectedOsFiles { get; init; } = true;

    /// <summary>各フォルダの中の並び順。既定はエクスプローラーと同じ（フォルダーが先）。オリジナル版の並びは <see cref="FileOrder.Ntfs"/>。</summary>
    public FileOrder Order { get; init; } = FileOrder.Explorer;
}

/// <summary>
/// 指定フォルダからリネーム対象の一覧を集める。構成はオリジナル版の実測に合わせ、各フォルダの中の並びは <see cref="CollectOptions.Order"/> で決める。
/// <list type="bullet">
/// <item>サブフォルダをたどらないときは、フィルタの区切りごとに、Order の順（エクスプローラー順ではフォルダーが先、オリジナル版の順ではフォルダとファイルを混ぜて NTFS の列挙順）</item>
/// <item>たどるときは、各フォルダの中でサブフォルダ、ファイルの順（どちらもフィルタの区切りごと）に並べ、そのあとでサブフォルダの中へ深さ優先で潜る（フィルタに一致しないフォルダの中もたどる）</item>
/// </list>
/// フォルダへのフィルタはオリジナル版と違う。オリジナル版は、<c>.</c> を含まない語をフォルダにも拡張子として適用し、たどるときはフォルダをすべて出す。
/// </summary>
public static class FileCollector
{
    public static List<FileItem> Collect(string folder, CollectOptions options)
    {
        var filters = ParseFilter(options.Filter);

        var result = new List<FileItem>();
        if (options.Recursive)
        {
            CollectRecursive(new DirectoryInfo(folder), options, filters, 1, result);
        }
        else
        {
            var entries = Entries(new DirectoryInfo(folder), options).ToList();
            foreach (var filter in filters)
            {
                foreach (var entry in entries)
                {
                    if ((entry is DirectoryInfo ? options.Folders : options.Files) && filter.IsMatch(entry))
                    {
                        result.Add(ToItem(entry));
                    }
                }
            }
        }
        return result;
    }

    private static void CollectRecursive(DirectoryInfo dir, CollectOptions options, List<NameFilter> filters, int level, List<FileItem> result)
    {
        var entries = Entries(dir, options).ToList();
        var subdirs = entries.OfType<DirectoryInfo>().ToList();
        if (options.Folders)
        {
            foreach (var filter in filters)
            {
                result.AddRange(subdirs.Where(filter.IsMatch).Select(ToItem));
            }
        }
        if (options.Files)
        {
            var files = entries.OfType<FileInfo>().ToList();
            foreach (var filter in filters)
            {
                foreach (var f in files)
                {
                    if (filter.IsMatch(f))
                    {
                        result.Add(ToItem(f));
                    }
                }
            }
        }
        if (options.Depth > 0 && level > options.Depth)
        {
            return;
        }
        foreach (var d in subdirs)
        {
            CollectRecursive(d, options, filters, level + 1, result);
        }
    }

    private static IEnumerable<FileSystemInfo> Entries(DirectoryInfo dir, CollectOptions options)
    {
        IEnumerable<FileSystemInfo> entries;
        try
        {
            entries = dir.EnumerateFileSystemInfos().ToList();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return [];
        }
        if (options.HideProtectedOsFiles)
        {
            const FileAttributes protectedOs = FileAttributes.Hidden | FileAttributes.System;
            entries = entries.Where(e => (e.Attributes & protectedOs) != protectedOs);
        }
        var order = options.Order;
        return order.FoldersFirst
            ? entries.OrderBy(e => e is FileInfo).ThenBy(e => e.Name, order)
            : entries.OrderBy(e => e.Name, order);
    }

    /// <summary>
    /// ファイル指定モード：ドロップされたパスの一覧から対象を作る。フォルダはサブフォルダ以下も対象のときだけ中に入る。
    /// </summary>
    public static List<FileItem> CollectSpecified(IEnumerable<string> paths, CollectOptions options)
    {
        var filters = ParseFilter(options.Filter);
        var result = new List<FileItem>();
        foreach (var path in paths)
        {
            FileSystemInfo entry = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (!entry.Exists)
            {
                continue;
            }
            if (Accepts(entry, options, filters))
            {
                result.Add(ToItem(entry));
            }
            if (entry is DirectoryInfo dir && options.Recursive)
            {
                CollectRecursive(dir, options, filters, 1, result);
            }
        }
        return result;
    }

    private static bool Accepts(FileSystemInfo entry, CollectOptions options, List<NameFilter> filters) =>
        (entry is DirectoryInfo ? options.Folders : options.Files) && filters.Any(f => f.IsMatch(entry));

    /// <summary>フィルタの区切り 1 つ分。ファイルとフォルダでパターンが違うことがある。</summary>
    private sealed record NameFilter(Regex File, Regex Folder)
    {
        public bool IsMatch(FileSystemInfo entry) => (entry is DirectoryInfo ? Folder : File).IsMatch(entry.Name);
    }

    /// <summary>
    /// フィルタ欄の文字列を区切りごとのパターンにする。空なら <c>*</c>。
    /// <c>.</c> を含まない語は、<c>*</c> 以外なら前に <c>*.</c> を付けて拡張子の指定にする（オリジナル版の実測：<c>a*</c> は <c>a.jpg</c> に一致しない）。
    /// フォルダ名にはふつう拡張子がないので、フォルダには書いたとおりのパターンを使う（移植版独自）。
    /// </summary>
    private static List<NameFilter> ParseFilter(string filter)
    {
        var patterns = filter
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToList();
        if (patterns.Count == 0)
        {
            patterns.Add("*");
        }
        return patterns.Select(p => new NameFilter(ToFindPattern(p == "*" || p.Contains('.') ? p : "*." + p), ToFindPattern(p))).ToList();
    }

    /// <summary>
    /// FindFirstFile と同じく、末尾の <c>.*</c> は拡張子がない名前にも一致させる（<c>*.*</c> はすべての名前に一致する）。
    /// </summary>
    private static Regex ToFindPattern(string pattern)
    {
        if (!pattern.EndsWith(".*", StringComparison.Ordinal))
        {
            return WildcardPattern.ToRegex(pattern);
        }
        var withExt = WildcardPattern.ToRegex(pattern);
        var withoutExt = WildcardPattern.ToRegex(pattern[..^2]);
        return new Regex($"(?:{withExt})|(?:{withoutExt})", withExt.Options);
    }

    private static FileItem ToItem(FileSystemInfo e) => e switch
    {
        FileInfo f => new FileItem(f.FullName, false, f.Length, f.CreationTime, f.LastWriteTime, f.LastAccessTime),
        _ => new FileItem(e.FullName, true, 0, e.CreationTime, e.LastWriteTime, e.LastAccessTime),
    };
}
