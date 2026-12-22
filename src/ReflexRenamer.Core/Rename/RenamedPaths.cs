namespace ReflexRenamer.Core.Rename;

/// <summary>リネームの記録（元のパスと新しいパス、実行した順）から、別のパスが今どこにあるかを求める。</summary>
public static class RenamedPaths
{
    /// <summary>path 自身か、その上のフォルダの名前が変わっていれば、変わった後のパスを返す。</summary>
    public static string Map(string path, IEnumerable<(string From, string To)> pairs)
    {
        foreach (var (from, to) in pairs)
        {
            if (path.StartsWith(from, StringComparison.OrdinalIgnoreCase) && (path.Length == from.Length || path[from.Length] == '\\'))
            {
                path = to + path[from.Length..];
            }
        }
        return path;
    }
}
