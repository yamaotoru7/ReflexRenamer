using System.Runtime.InteropServices;

namespace ReflexRenamer.Core.Rename;

/// <summary>
/// ファイル名の並び順。
/// <list type="bullet">
/// <item><see cref="Explorer"/>：エクスプローラーと同じ（<c>StrCmpLogicalW</c>。ロケールの照合順で、記号 → 数字 → 文字、数字の並びは数値として比べる）。移植版の既定</item>
/// <item><see cref="Ntfs"/>：オリジナル版の並び。並べ替えをせず、NTFS の列挙順（名前を大文字にしたコード順）。正解データとの照合に使う</item>
/// </list>
/// </summary>
public sealed partial class FileOrder : IComparer<string>
{
    public static readonly FileOrder Explorer = new(explorer: true);

    public static readonly FileOrder Ntfs = new(explorer: false);

    private readonly bool _explorer;

    private FileOrder(bool explorer) => _explorer = explorer;

    /// <summary>エクスプローラーと同じく、フォルダーをファイルより先に並べるか。</summary>
    public bool FoldersFirst => _explorer;

    public int Compare(string? x, string? y) => _explorer
        ? StrCmpLogicalW(x ?? "", y ?? "")
        : string.CompareOrdinal(x?.ToUpperInvariant(), y?.ToUpperInvariant());

    [LibraryImport("shlwapi", EntryPoint = "StrCmpLogicalW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int StrCmpLogicalW(string psz1, string psz2);
}
