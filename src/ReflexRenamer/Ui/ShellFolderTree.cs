using System.Runtime.InteropServices;
using ReflexRenamer.Core.Rename;

namespace ReflexRenamer.Ui;

/// <summary>
/// 左側のフォルダツリー。オリジナル版と同じく、シェルの名前空間（デスクトップを根に、ホーム、PC、ドライブ…）を
/// IShellFolder で列挙する。隠しフォルダも含める（オリジナル版は $RECYCLE.BIN も表示する）。
/// </summary>
public sealed class ShellFolderTree : TreeView
{
    private readonly ImageList _images = new() { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(16, 16) };
    private bool _selecting;
    // 目的のフォルダへの道筋の子だけを入れたノード（ネットワーク）。展開されたときに残りを読む
    private readonly HashSet<TreeNode> _partial = [];
    // 別スレッドで子を読んでいるノード（ネットワーク）
    private readonly HashSet<TreeNode> _loading = [];
    private static readonly object LoadingTag = new();

    /// <summary>別スレッドで読んでいる間に子として出す文言。</summary>
    public string LoadingText { get; set; } = "Loading...";

    public ShellFolderTree()
    {
        HideSelection = false;
        ShowLines = false;
        FullRowSelect = true;
        HotTracking = true;
        ItemHeight = Font.Height + 6;
        ImageList = _images;
        BeforeExpand += (_, e) =>
        {
            var node = e.Node!;
            using var perf = PerfMonitor.Measure("ツリーを展開する", (node.Tag as ShellNode)?.Path ?? node.Text);
            if (node.Tag is ShellNode { IsNetwork: true } network)
            {
                // ネットワークの一覧は機器の検索で 30 秒ほどかかるので、別スレッドで読む。
                // 道筋を開くために展開したとき（SelectPath の中）は読まない。ユーザーが展開したときに読む
                if (!_selecting && (IsUnloaded(node) || _partial.Remove(node)))
                {
                    LoadChildrenAsync(node, network);
                }
                return;
            }
            LoadChildren(node);
        };
        AfterSelect += (_, e) =>
        {
            // ユーザーの操作で選んだときだけ（コードからの選択や、ツリーが最初の項目を自動で選んだときは除く）
            if (!_selecting && e.Action != TreeViewAction.Unknown && e.Node?.Tag is ShellNode { Path: { } path } && Directory.Exists(path))
            {
                FolderSelected?.Invoke(path);
            }
        };
        RefreshTree();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetWindowTheme(Handle, "Explorer", null);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        ItemHeight = Font.Height + 6;
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    internal static extern int SetWindowTheme(nint hwnd, string? appName, string? idList);

    public event Action<string>? FolderSelected;

    public void RefreshTree()
    {
        using var perf = PerfMonitor.Measure("ツリーを作り直す");
        string? selected = (SelectedNode?.Tag as ShellNode)?.Path;
        BeginUpdate();
        foreach (TreeNode n in Nodes)
        {
            DisposeNode(n);
        }
        Nodes.Clear();
        _partial.Clear();
        _loading.Clear();
        Shell.SHGetDesktopFolder(out var desktop);
        var root = ShellNode.Desktop(desktop);
        var rootNode = CreateNode(root);
        Nodes.Add(rootNode);
        LoadChildren(rootNode);
        rootNode.Expand();
        EndUpdate();
        if (selected is not null)
        {
            SelectPath(selected);
        }
    }

    /// <summary>
    /// リネームの実行（または元に戻す）で変わったフォルダを、ツリーに反映する。変わった場所の子だけを読み直し、
    /// 展開と選択は新しい名前のフォルダに引き継ぐ（FolderSelected は起こさない）。
    /// </summary>
    /// <param name="pairs">元のパスと新しいパス（実行した順）。</param>
    /// <param name="moved">元のフォルダがなくなる操作（リネーム、移動）か。コピーなどでは false。</param>
    public void ApplyChanges(IReadOnlyList<(string From, string To)> pairs, bool moved)
    {
        if (pairs.Count == 0)
        {
            return;
        }
        using var perf = PerfMonitor.Measure("ツリーに変更を反映する", $"{pairs.Count} 件");
        string Map(string path) => moved ? RenamedPaths.Map(path, pairs) : path;

        var byPath = new Dictionary<string, List<TreeNode>>(StringComparer.OrdinalIgnoreCase);
        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in Descendants(Nodes))
        {
            if (node.Tag is not ShellNode { Path: { } path })
            {
                continue;
            }
            if (!byPath.TryGetValue(path, out var same))
            {
                byPath[path] = same = [];
            }
            same.Add(node);
            if (node.IsExpanded)
            {
                expanded.Add(Map(path));
            }
        }

        // 名前が同じでも中身が別のフォルダに入れ替わっていることがあるので、関係したパスのノードは作り直す
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (from, to) in pairs)
        {
            if (moved)
            {
                touched.Add(from);
            }
            touched.Add(to);
            foreach (string changed in new[] { from, to })
            {
                // 振り分けで作られたフォルダなど、まだツリーにないものは、ツリーにある上のフォルダを読み直す
                string? parent = Path.GetDirectoryName(changed);
                while (parent is not null && !byPath.ContainsKey(parent))
                {
                    parent = Path.GetDirectoryName(parent);
                }
                if (parent is not null)
                {
                    parents.Add(parent);
                }
            }
        }

        string? selected = (SelectedNode?.Tag as ShellNode)?.Path;
        // 子を外すと表示位置が飛ぶので、一番上に見えている項目を覚えておく（外れたときは、名前の変わった後の項目）
        var top = TopNode;
        string? topPath = top?.Tag is ShellNode { Path: { } shown } ? Map(shown) : null;
        bool selectionLost = false;
        bool wasSelecting = _selecting;
        _selecting = true;
        BeginUpdate();
        try
        {
            // 上のフォルダから。読み直しで外れたノード（名前の変わったフォルダの下）は飛ばす
            foreach (var node in parents.OrderBy(p => p.Length).SelectMany(p => byPath[p]))
            {
                if (node.TreeView == this && Directory.Exists(((ShellNode)node.Tag!).Path))
                {
                    selectionLost |= UpdateChildren(node, touched, expanded);
                }
            }
        }
        finally
        {
            EndUpdate();
            _selecting = wasSelecting;
        }
        if (selectionLost && selected is not null && Directory.Exists(Map(selected)))
        {
            SelectPath(Map(selected));
        }
        if (top is not null && top.TreeView != this)
        {
            top = Descendants(Nodes).FirstOrDefault(n => string.Equals((n.Tag as ShellNode)?.Path, topPath, StringComparison.OrdinalIgnoreCase));
        }
        if (top is not null)
        {
            TopNode = top;
        }
    }

    /// <summary>ノードの子を今のフォルダの中身に合わせる。選択中のノードが外れたら、node を選んで true を返す。</summary>
    private bool UpdateChildren(TreeNode node, HashSet<string> touched, HashSet<string> expanded)
    {
        var shell = (ShellNode)node.Tag!;
        if (node.Nodes.Count == 0 || IsUnloaded(node))
        {
            // まだ読んでいない（または空だった）フォルダは「＋」の有無だけを直す
            bool any;
            try
            {
                any = Directory.EnumerateDirectories(shell.Path!).Any();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
            if (any != node.Nodes.Count > 0)
            {
                node.Nodes.Clear();
                if (any)
                {
                    node.Nodes.Add(new TreeNode("\0"));
                }
            }
            return false;
        }

        static string Key(ShellNode s) => s.Path ?? "\0" + s.Name;
        bool wasExpanded = node.IsExpanded;
        bool selectionLost = false;
        var fresh = shell.Children().ToList();
        var freshKeys = fresh.Select(Key).ToHashSet(StringComparer.Ordinal);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in node.Nodes.Cast<TreeNode>().ToList())
        {
            if (child.Tag is ShellNode old && freshKeys.Contains(Key(old)) && !(old.Path is { } path && touched.Contains(path)))
            {
                kept.Add(Key(old));
                continue;
            }
            for (var s = SelectedNode; s is not null; s = s.Parent)
            {
                if (s == child)
                {
                    SelectedNode = node;
                    selectionLost = true;
                    break;
                }
            }
            child.Remove();
            DisposeNode(child);
        }
        for (int i = 0; i < fresh.Count; i++)
        {
            if (kept.Contains(Key(fresh[i])))
            {
                fresh[i].Dispose();
                continue;
            }
            var child = CreateNode(fresh[i]);
            node.Nodes.Insert(i, child);
            RestoreExpanded(child, expanded);
        }
        // 子がいったんなくなると閉じてしまう
        if (wasExpanded && !node.IsExpanded)
        {
            node.Expand();
        }
        return selectionLost;
    }

    private static void RestoreExpanded(TreeNode node, HashSet<string> expanded)
    {
        if (node.Tag is not ShellNode { Path: { } path } || !expanded.Contains(path))
        {
            return;
        }
        node.Expand();
        foreach (TreeNode child in node.Nodes)
        {
            RestoreExpanded(child, expanded);
        }
    }

    private static IEnumerable<TreeNode> Descendants(TreeNodeCollection nodes)
    {
        foreach (TreeNode node in nodes)
        {
            yield return node;
            foreach (var below in Descendants(node.Nodes))
            {
                yield return below;
            }
        }
    }

    /// <summary>パスに対応するノードまで展開して選ぶ（FolderSelected は起こさない）。</summary>
    public void SelectPath(string path)
    {
        using var perf = PerfMonitor.Measure("ツリーでフォルダを選ぶ", path);
        string full = Path.GetFullPath(path).TrimEnd('\\');
        // 目的のフォルダの PIDL（デスクトップから。D:\ なら PC > D:、\\server\share ならネットワーク > server > share）。
        // 仮想フォルダは、この PIDL の祖先になっているものだけをたどる（ほかの仮想フォルダ（メディアサーバー、コントロールパネル、
        // ネットワークなど）を総当たりで読むと、それだけで数十秒かかる）
        if (Shell.SHParseDisplayName(full.Length == 2 && full[1] == ':' ? full + "\\" : full, 0, out nint target, 0, out _) != 0)
        {
            target = 0;
        }
        _selecting = true;
        try
        {
            var node = Find(Nodes, full, target);
            if (node is not null)
            {
                SelectedNode = node;
                // 開いたフォルダ自体も展開して、サブフォルダを見せる
                node.Expand();
                node.EnsureVisible();
            }
        }
        finally
        {
            _selecting = false;
            if (target != 0)
            {
                Shell.ILFree(target);
            }
        }
    }

    private TreeNode? Find(TreeNodeCollection nodes, string full, nint target)
    {
        // 先にパスが前方一致するフォルダの配下を探し、見つからなければ仮想フォルダ（PC など）の中身を探す。
        // ルートのデスクトップは実体のパスを持つが、PC やドライブを子に持つので仮想フォルダと同じに扱う
        var virtuals = new List<TreeNode>();
        foreach (TreeNode node in nodes)
        {
            if (node.Tag is not ShellNode shell)
            {
                continue;
            }
            string? p = shell.Path?.TrimEnd('\\');
            if (p is not null && p.Equals(full, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }
            if (p is null || node.Parent is null)
            {
                virtuals.Add(node);
            }
            else if (full.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase) && FindIn(node, full, target) is { } found)
            {
                return found;
            }
        }
        foreach (var node in virtuals)
        {
            if (node.Parent is not null && target != 0 && !((ShellNode)node.Tag!).IsAncestorOf(target))
            {
                continue;
            }
            if (FindIn(node, full, target) is { } found)
            {
                return found;
            }
        }
        return null;
    }

    private TreeNode? FindIn(TreeNode node, string full, nint target)
    {
        var shell = (ShellNode)node.Tag!;
        if (target != 0 && shell.IsNetwork)
        {
            // ネットワークの一覧は機器の検索で 30 秒ほどかかるうえ、IP アドレスで開いたサーバーは出てこないので、
            // 読み込まずに道筋の子（\\server）だけを入れる。残りは展開されたときに読む（読み込み中なら、終わったときに足される）
            if (IsUnloaded(node))
            {
                node.Nodes.Clear();
                _partial.Add(node);
            }
            bool present = node.Nodes.Cast<TreeNode>().Any(n => n.Tag is ShellNode s && (s.IsAncestorOf(target) || s.Is(target)));
            if (!present && shell.ChildToward(target) is { } child)
            {
                node.Nodes.Add(CreateNode(child));
            }
        }
        LoadChildren(node);
        var found = Find(node.Nodes, full, target);
        if (found is not null)
        {
            node.Expand();
        }
        return found;
    }

    private TreeNode CreateNode(ShellNode shell)
    {
        var node = new TreeNode(shell.Name) { Tag = shell, ImageKey = shell.IconKey(_images), SelectedImageKey = shell.IconKey(_images) };
        if (shell.HasSubfolders)
        {
            node.Nodes.Add(new TreeNode("\0"));
        }
        return node;
    }

    private static bool IsUnloaded(TreeNode node) => node.Nodes.Count == 1 && node.Nodes[0].Text == "\0";

    /// <summary>
    /// 子を別スレッドで読み、読み終わったら足す（すでにある子は足さない）。読んでいる間は「読み込み中」の項目を出す。
    /// 別スレッドでは自前のデスクトップから PIDL でたどり直す（画面のスレッドの IShellFolder は別スレッドから使えない）。
    /// </summary>
    private void LoadChildrenAsync(TreeNode node, ShellNode shell)
    {
        if (!_loading.Add(node))
        {
            return;
        }
        if (IsUnloaded(node))
        {
            node.Nodes.Clear();
        }
        node.Nodes.Add(new TreeNode(LoadingText) { Tag = LoadingTag, ForeColor = SystemColors.GrayText, ImageKey = "<none>", SelectedImageKey = "<none>" });
        nint parent = Shell.ILClone(shell.AbsolutePidl);
        string name = node.Text;
        var thread = new Thread(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            List<ShellNode.LoadedChild> loaded;
            try
            {
                loaded = ShellNode.EnumerateOnThisThread(parent);
            }
            finally
            {
                Shell.ILFree(parent);
            }
            PerfMonitor.Note($"サブフォルダを読んだ（別スレッド、{clock.ElapsedMilliseconds} ms）: {name}");
            try
            {
                BeginInvoke(() => AddLoadedChildren(node, shell, loaded));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // ツリーが閉じたあと
                loaded.ForEach(l => Shell.ILFree(l.Absolute));
            }
        })
        { IsBackground = true, Name = "ShellFolderTree" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void AddLoadedChildren(TreeNode node, ShellNode shell, List<ShellNode.LoadedChild> loaded)
    {
        _loading.Remove(node);
        if (IsDisposed || node.TreeView != this || !ReferenceEquals(node.Tag, shell))
        {
            // 読んでいる間にツリーが作り直された
            loaded.ForEach(l => Shell.ILFree(l.Absolute));
            return;
        }
        using var perf = PerfMonitor.Measure("サブフォルダを足す", $"{node.Text}、{loaded.Count} 件");
        BeginUpdate();
        foreach (var marker in node.Nodes.Cast<TreeNode>().Where(n => n.Tag == LoadingTag).ToList())
        {
            marker.Remove();
        }
        var existing = node.Nodes.Cast<TreeNode>().Select(n => n.Tag).OfType<ShellNode>().ToList();
        foreach (var item in loaded)
        {
            if (shell.Adopt(item) is not { } child)
            {
                continue;
            }
            if (existing.Any(e => e.SameAs(child)))
            {
                child.Dispose();
                continue;
            }
            node.Nodes.Add(CreateNode(child));
        }
        EndUpdate();
    }

    private void LoadChildren(TreeNode node)
    {
        if (node.Tag is not ShellNode shell || !IsUnloaded(node))
        {
            return;
        }
        node.Nodes.Clear();
        using var perf = PerfMonitor.Measure("サブフォルダを読む", shell.Path ?? node.Text);
        foreach (var child in shell.Children())
        {
            node.Nodes.Add(CreateNode(child));
        }
    }

    private static void DisposeNode(TreeNode node)
    {
        (node.Tag as ShellNode)?.Dispose();
        foreach (TreeNode c in node.Nodes)
        {
            DisposeNode(c);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (TreeNode n in Nodes)
            {
                DisposeNode(n);
            }
            _images.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>シェル名前空間の1フォルダ。絶対 PIDL と、その IShellFolder を持つ。</summary>
internal sealed class ShellNode : IDisposable
{
    private readonly Shell.IShellFolder? _parent;
    private readonly nint _absolutePidl;
    private readonly nint _childPidl;

    private ShellNode(Shell.IShellFolder? parent, nint absolutePidl, nint childPidl, string name, string? path, bool hasSubfolders)
    {
        _parent = parent;
        _absolutePidl = absolutePidl;
        _childPidl = childPidl;
        Name = name;
        Path = path;
        HasSubfolders = hasSubfolders;
    }

    public string Name { get; }

    /// <summary>ファイルシステム上のパス。仮想フォルダなら null。</summary>
    public string? Path { get; }

    public bool HasSubfolders { get; }

    public static ShellNode Desktop(Shell.IShellFolder desktop)
    {
        Shell.SHGetKnownFolderIDList(Shell.FolderIdDesktop, 0, 0, out nint pidl);
        return new ShellNode(null, pidl, 0, Shell.DisplayName(pidl, Shell.SigdnNormalDisplay), Shell.DisplayName(pidl, Shell.SigdnFileSysPath), true) { Folder = desktop };
    }

    private Shell.IShellFolder? Folder { get; set; }

    private Shell.IShellFolder? Bind()
    {
        if (Folder is null && _parent is not null)
        {
            var iid = Shell.IidShellFolder;
            if (_parent.BindToObject(_childPidl, 0, ref iid, out object o) == 0)
            {
                Folder = (Shell.IShellFolder)o;
            }
        }
        return Folder;
    }

    public IEnumerable<ShellNode> Children()
    {
        var folder = Bind();
        // エクスプローラーのナビゲーション ウィンドウと同じ列挙（ホーム、ギャラリー、OneDrive、PC…）。隠しフォルダも含める
        if (folder is null || folder.EnumObjects(0, Shell.ShcontfFolders | Shell.ShcontfIncludeHidden | Shell.ShcontfNavigationEnum, out var enumerator) != 0 || enumerator is null)
        {
            return [];
        }
        var children = new List<nint>();
        var pidls = new nint[1];
        while (enumerator.Next(1, pidls, out uint fetched) == 0 && fetched == 1)
        {
            children.Add(pidls[0]);
        }
        // シェルの並び順（名前順。ドライブやライブラリは種類ごと）にする
        children.Sort((a, b) => (short)(folder.CompareIDs(0, a, b) & 0xFFFF));

        var result = new List<ShellNode>(children.Count);
        bool remote = IsRemote(Path);
        foreach (nint child in children)
        {
            result.Add(Create(folder, child, remote));
        }
        return result;
    }

    /// <summary>
    /// 共有フォルダ（\\server\share やネットワークドライブ）の下か。そこではサブフォルダの有無を 1 件ずつ問い合わせると
    /// 1 件 10 ms 以上かかるので、問い合わせずに「＋」を出す（展開して空なら消える。エクスプローラーと同じ）。
    /// </summary>
    private static bool IsRemote(string? path)
    {
        if (path is null || path.Length < 2)
        {
            return false;
        }
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }
        try
        {
            return path[1] == ':' && new DriveInfo(path[..1]).DriveType == DriveType.Network;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>このフォルダの子（child はこのフォルダからの相対 PIDL で、所有権を移す）。</summary>
    private ShellNode Create(Shell.IShellFolder folder, nint child, bool assumeSubfolders = false)
    {
        nint absolute = Shell.ILCombine(_absolutePidl, child);
        uint attributes = Shell.SfgaoHasSubfolder | Shell.SfgaoFolder;
        if (!assumeSubfolders)
        {
            folder.GetAttributesOf(1, [child], ref attributes);
        }
        return new ShellNode(
            folder,
            absolute,
            child,
            Shell.DisplayName(absolute, Shell.SigdnNormalDisplay),
            Shell.DisplayName(absolute, Shell.SigdnFileSysPath),
            (attributes & Shell.SfgaoHasSubfolder) != 0);
    }

    public nint AbsolutePidl => _absolutePidl;

    /// <summary>別スレッドで読んだ子（絶対 PIDL と、名前などの情報）。</summary>
    internal readonly record struct LoadedChild(nint Absolute, string Name, string? Path, bool HasSubfolders);

    /// <summary>
    /// parent（絶対 PIDL）の子を、呼んだスレッドで読む（別スレッド用。デスクトップから PIDL でたどり直す）。
    /// 返す PIDL は呼び出し側が <see cref="Adopt"/> するか解放する。
    /// </summary>
    public static List<LoadedChild> EnumerateOnThisThread(nint parent)
    {
        var result = new List<LoadedChild>();
        if (Shell.SHGetDesktopFolder(out var desktop) != 0)
        {
            return result;
        }
        var folder = desktop;
        if (Marshal.ReadInt16(parent) != 0)
        {
            var iid = Shell.IidShellFolder;
            if (desktop.BindToObject(parent, 0, ref iid, out object o) != 0)
            {
                return result;
            }
            folder = (Shell.IShellFolder)o;
        }
        if (folder.EnumObjects(0, Shell.ShcontfFolders | Shell.ShcontfIncludeHidden | Shell.ShcontfNavigationEnum, out var enumerator) != 0 || enumerator is null)
        {
            return result;
        }
        var children = new List<nint>();
        var pidls = new nint[1];
        while (enumerator.Next(1, pidls, out uint fetched) == 0 && fetched == 1)
        {
            children.Add(pidls[0]);
        }
        children.Sort((a, b) => (short)(folder.CompareIDs(0, a, b) & 0xFFFF));
        foreach (nint child in children)
        {
            uint attributes = Shell.SfgaoHasSubfolder | Shell.SfgaoFolder;
            folder.GetAttributesOf(1, [child], ref attributes);
            nint absolute = Shell.ILCombine(parent, child);
            Shell.ILFree(child);
            result.Add(new LoadedChild(
                absolute,
                Shell.DisplayName(absolute, Shell.SigdnNormalDisplay),
                Shell.DisplayName(absolute, Shell.SigdnFileSysPath),
                (attributes & Shell.SfgaoHasSubfolder) != 0));
        }
        return result;
    }

    /// <summary>別スレッドで読んだ子を、このフォルダの子にする（画面のスレッドで呼ぶ。PIDL の所有権を移す）。</summary>
    public ShellNode? Adopt(LoadedChild loaded)
    {
        var folder = Bind();
        if (folder is null)
        {
            Shell.ILFree(loaded.Absolute);
            return null;
        }
        nint child = Shell.ILClone(Shell.ILFindLastID(loaded.Absolute));
        return new ShellNode(folder, loaded.Absolute, child, loaded.Name, loaded.Path, loaded.HasSubfolders);
    }

    /// <summary>target（絶対 PIDL）がこのフォルダ自身か。</summary>
    public bool Is(nint target) => Shell.ILIsEqual(_absolutePidl, target);

    /// <summary>target（絶対 PIDL）がこのフォルダの下にあるか。</summary>
    public bool IsAncestorOf(nint target) => Shell.ILIsParent(_absolutePidl, target, false);

    /// <summary>ネットワーク（FOLDERID_NetworkFolder）か。</summary>
    public bool IsNetwork => _isNetwork ??= CheckNetwork();

    private bool? _isNetwork;

    private bool CheckNetwork()
    {
        if (Path is not null || Shell.SHGetKnownFolderIDList(Shell.FolderIdNetwork, 0, 0, out nint network) != 0)
        {
            return false;
        }
        bool same = Shell.ILIsEqual(_absolutePidl, network);
        Shell.ILFree(network);
        return same;
    }

    /// <summary>target（このフォルダの下の絶対 PIDL）に向かう直下の子。列挙はしない。</summary>
    public ShellNode? ChildToward(nint target)
    {
        var folder = Bind();
        nint rest = Shell.ILFindChild(_absolutePidl, target);
        if (folder is null || rest == 0 || Marshal.ReadInt16(rest) == 0)
        {
            return null;
        }
        nint child = Shell.ILCloneFirst(rest);
        return child == 0 ? null : Create(folder, child);
    }

    /// <summary>同じ親の下の同じフォルダか。</summary>
    public bool SameAs(ShellNode other) =>
        _parent is not null && ReferenceEquals(_parent, other._parent) && (short)(_parent.CompareIDs(0, _childPidl, other._childPidl) & 0xFFFF) == 0;

    public string IconKey(ImageList images)
    {
        // 通常のフォルダはアイコンを共有し、ドライブや仮想フォルダは個別にする
        string key = Path is not null && Path.Length > 3 ? "<folder>" : Name;
        if (!images.Images.ContainsKey(key))
        {
            var info = new Shell.ShFileInfo();
            if (Shell.SHGetFileInfo(_absolutePidl, 0, ref info, (uint)Marshal.SizeOf<Shell.ShFileInfo>(), Shell.ShgfiPidl | Shell.ShgfiIcon | Shell.ShgfiSmallIcon) != 0 && info.Icon != 0)
            {
                using var icon = Icon.FromHandle(info.Icon);
                images.Images.Add(key, (Icon)icon.Clone());
                Shell.DestroyIcon(info.Icon);
            }
        }
        return key;
    }

    public void Dispose()
    {
        if (_childPidl != 0)
        {
            Shell.ILFree(_childPidl);
        }
        if (_absolutePidl != 0)
        {
            Shell.ILFree(_absolutePidl);
        }
    }
}

/// <summary>シェル名前空間の API。</summary>
internal static class Shell
{
    public const uint ShcontfFolders = 0x20;
    public const uint ShcontfIncludeHidden = 0x80;
    public const uint ShcontfNavigationEnum = 0x1000;
    public const uint SfgaoFolder = 0x20000000;
    public const uint SfgaoHasSubfolder = 0x80000000;
    public const uint SigdnNormalDisplay = 0;
    public const uint SigdnFileSysPath = 0x80058000;
    public const uint ShgfiIcon = 0x100;
    public const uint ShgfiSmallIcon = 0x1;
    public const uint ShgfiPidl = 0x8;

    public static readonly Guid IidShellFolder = new("000214E6-0000-0000-C000-000000000046");
    public static readonly Guid FolderIdDesktop = new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
    public static readonly Guid FolderIdNetwork = new("D20BEEC4-5CA8-4905-AE3B-BF251EA09B53");

    public static string DisplayName(nint pidl, uint sigdn)
    {
        if (SHGetNameFromIDList(pidl, sigdn, out nint name) != 0 || name == 0)
        {
            return sigdn == SigdnFileSysPath ? null! : "";
        }
        string s = Marshal.PtrToStringUni(name)!;
        Marshal.FreeCoTaskMem(name);
        return s;
    }

    [ComImport]
    [Guid("000214E6-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellFolder
    {
        [PreserveSig]
        int ParseDisplayName(nint hwnd, nint bindContext, [MarshalAs(UnmanagedType.LPWStr)] string displayName, out uint eaten, out nint pidl, ref uint attributes);

        [PreserveSig]
        int EnumObjects(nint hwnd, uint flags, out IEnumIDList? enumerator);

        [PreserveSig]
        int BindToObject(nint pidl, nint bindContext, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object obj);

        [PreserveSig]
        int BindToStorage(nint pidl, nint bindContext, ref Guid riid, out nint obj);

        [PreserveSig]
        int CompareIDs(nint lParam, nint pidl1, nint pidl2);

        [PreserveSig]
        int CreateViewObject(nint hwnd, ref Guid riid, out nint obj);

        [PreserveSig]
        int GetAttributesOf(uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] nint[] pidls, ref uint attributes);

        [PreserveSig]
        int GetUIObjectOf(nint hwnd, uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] nint[] pidls, ref Guid riid, nint reserved, out nint obj);

        [PreserveSig]
        int GetDisplayNameOf(nint pidl, uint flags, nint name);

        [PreserveSig]
        int SetNameOf(nint hwnd, nint pidl, [MarshalAs(UnmanagedType.LPWStr)] string name, uint flags, out nint newPidl);
    }

    [ComImport]
    [Guid("000214F2-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IEnumIDList
    {
        [PreserveSig]
        int Next(uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] nint[] pidls, out uint fetched);

        [PreserveSig]
        int Skip(uint count);

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int Clone(out IEnumIDList enumerator);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct ShFileInfo
    {
        public nint Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string TypeName;
    }

    [DllImport("shell32")]
    public static extern int SHGetDesktopFolder(out IShellFolder folder);

    [DllImport("shell32")]
    public static extern int SHGetKnownFolderIDList(in Guid folderId, uint flags, nint token, out nint pidl);

    [DllImport("shell32")]
    public static extern int SHGetNameFromIDList(nint pidl, uint sigdn, out nint name);

    [DllImport("shell32")]
    public static extern nint ILCombine(nint parent, nint child);

    [DllImport("shell32")]
    public static extern void ILFree(nint pidl);

    [DllImport("shell32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ILIsParent(nint parent, nint below, [MarshalAs(UnmanagedType.Bool)] bool immediate);

    [DllImport("shell32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ILIsEqual(nint pidl1, nint pidl2);

    [DllImport("shell32")]
    public static extern nint ILFindChild(nint parent, nint child);

    [DllImport("shell32")]
    public static extern nint ILCloneFirst(nint pidl);

    [DllImport("shell32")]
    public static extern nint ILClone(nint pidl);

    [DllImport("shell32")]
    public static extern nint ILFindLastID(nint pidl);

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    public static extern int SHParseDisplayName(string name, nint bindContext, out nint pidl, uint attributesIn, out uint attributesOut);

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    public static extern nint SHGetFileInfo(nint pidl, uint attributes, ref ShFileInfo info, uint size, uint flags);

    [DllImport("user32")]
    public static extern bool DestroyIcon(nint icon);
}
