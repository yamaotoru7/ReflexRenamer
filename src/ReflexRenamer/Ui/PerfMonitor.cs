using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Diagnostics.Runtime;

namespace ReflexRenamer.Ui;

/// <summary>
/// 画面の反応の遅さを exe と同じ場所の perf.log に記録する。固まる・もっさりする原因を探す手がかりにする。
/// </summary>
/// <remarks>
/// 2 つの方法で記録する。
/// <list type="bullet">
/// <item>止まりの見張り：別スレッドから一定間隔で画面のスレッドに空の処理を送り、処理されるまでの時間を測る。
/// 止まっている間は画面のスレッドのスタックを繰り返し取り（ClrMD で自プロセスのスナップショットから読む）、
/// 止まりがしきい値以上だったら、どこに時間を使っていたかを集計して書く。長く固まったとき（2 秒以上）は、
/// アプリが強制終了されても残るよう、その場でも書く。</item>
/// <item>処理の計測：<see cref="Measure"/> で囲んだ処理（フォルダを開く、一覧を作る、プレビューなど）の時間を測り、
/// 一番外側の処理がしきい値以上かかったら、入れ子の内訳と一緒に書く。</item>
/// </list>
/// </remarks>
internal sealed class PerfMonitor : IDisposable
{
    /// <summary>ini の [General] PerfLogThreshold（ミリ秒）。これ以上の止まり・処理を記録する。0 で無効。</summary>
    public const string ThresholdKey = "PerfLogThreshold";
    public const int DefaultThresholdMs = 300;
    public const string LogFileName = "perf.log";

    private const int PollMs = 20;
    /// <summary>止まってからスタックを取り始めるまでの時間と、取る間隔の下限。</summary>
    private const int SampleStartMs = 100;
    private const int SampleIntervalMs = 100;
    private const int MaxSamples = 200;
    /// <summary>この長さを超えて止まり続けたら、終わるのを待たずにその場で書く（秒）。</summary>
    private static readonly int[] HangReportSeconds = [2, 10, 30, 60];
    /// <summary>ログがこの大きさを超えたら perf.log.old に回す。</summary>
    private const long MaxLogBytes = 2 * 1024 * 1024;
    /// <summary>処理の内訳に出す下限（ミリ秒）。</summary>
    private const double MinChildMs = 5;
    /// <summary>終了時に、取りかけのスタックを片付けるのを待つ時間の上限（ふつうは 1 秒もかからない）。</summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    private static readonly Lock NotesLock = new();
    private static readonly Queue<string> RecentNotes = new();
    private const int MaxNotes = 10;
    private static readonly Lock WriteLock = new();

    private static PerfMonitor? _current;
    private static int _uiThreadId = -1;
    private static readonly List<Scope> OpenScopes = [];
    private static volatile string _activeScopes = "";

    private readonly SynchronizationContext _ui;
    private readonly int _uiManagedThreadId;
    private readonly TimeSpan _threshold;
    private readonly string _logPath;
    private readonly Thread _thread;
    private volatile bool _stopping;
    // 画面のスレッドが最後に処理した合図の番号（送った番号と比べる）
    private long _answered;

    private PerfMonitor(SynchronizationContext ui, TimeSpan threshold, string logPath)
    {
        _ui = ui;
        _uiManagedThreadId = Environment.CurrentManagedThreadId;
        _threshold = threshold;
        _logPath = logPath;
        _thread = new Thread(Run) { IsBackground = true, Name = "PerfMonitor", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>画面のスレッドから呼ぶ。thresholdMs が 0 以下なら何もしない（null を返す）。</summary>
    public static PerfMonitor? Start(int thresholdMs, string logPath)
    {
        if (thresholdMs <= 0)
        {
            return null;
        }
        if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        }
        _uiThreadId = Environment.CurrentManagedThreadId;
        return _current = new PerfMonitor(SynchronizationContext.Current!, TimeSpan.FromMilliseconds(thresholdMs), logPath);
    }

    /// <summary>
    /// 直前に何をしていたかの記録。止まったときにログに一緒に書く。どのスレッドから呼んでもよい。
    /// </summary>
    public static void Note(string text)
    {
        lock (NotesLock)
        {
            RecentNotes.Enqueue($"{DateTime.Now:HH:mm:ss.fff} {text}");
            while (RecentNotes.Count > MaxNotes)
            {
                RecentNotes.Dequeue();
            }
        }
    }

    /// <summary>
    /// 処理の時間を測る（<c>using var _ = PerfMonitor.Measure("一覧を作る", folder);</c>）。入れ子にでき、一番外側の処理が
    /// しきい値以上かかったら内訳と一緒に書く。画面のスレッド以外から呼んだときは Note だけ残す。
    /// </summary>
    public static Scope? Measure(string name, string? detail = null)
    {
        if (_current is null)
        {
            return null;
        }
        if (Environment.CurrentManagedThreadId != _uiThreadId)
        {
            Note(detail is null ? name : $"{name}: {detail}");
            return null;
        }
        var scope = new Scope(name, detail, OpenScopes.Count == 0 ? null : OpenScopes[^1]);
        if (scope.Parent is null)
        {
            // 内側の処理は外側の記録に含まれるので、直前の操作には外側だけ残す
            Note(scope.Label);
        }
        OpenScopes.Add(scope);
        UpdateActiveScopes();
        return scope;
    }

    private static void UpdateActiveScopes() => _activeScopes = string.Join(" > ", OpenScopes.Select(s => s.Label));

    /// <summary><see cref="Measure"/> が返す計測中の処理。Dispose で終わる。</summary>
    internal sealed class Scope : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly DateTime _startTime = DateTime.Now;
        private bool _disposed;

        internal Scope(string name, string? detail, Scope? parent)
        {
            Label = detail is null ? name : $"{name}: {detail}";
            Parent = parent;
        }

        public string Label { get; }
        public Scope? Parent { get; }
        public TimeSpan Elapsed { get; private set; }
        public List<Scope> Children { get; } = [];

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            Elapsed = Stopwatch.GetElapsedTime(_start);
            // 例外などで内側が閉じられずに残っていても、自分より内側はまとめて閉じる
            int index = OpenScopes.LastIndexOf(this);
            if (index >= 0)
            {
                OpenScopes.RemoveRange(index, OpenScopes.Count - index);
            }
            UpdateActiveScopes();
            if (Parent is not null)
            {
                Parent.Children.Add(this);
            }
            else if (_current is { } monitor && Elapsed >= monitor._threshold)
            {
                var sb = new StringBuilder();
                sb.Append(CultureInfo.InvariantCulture, $"[{_startTime:yyyy-MM-dd HH:mm:ss.fff}] 処理に時間がかかった: {Elapsed.TotalMilliseconds:0} ms").AppendLine();
                AppendTree(sb, this, 1);
                monitor.Write(sb.ToString());
            }
        }

        private static void AppendTree(StringBuilder sb, Scope scope, int depth)
        {
            sb.Append(' ', depth * 2).Append(CultureInfo.InvariantCulture, $"{scope.Elapsed.TotalMilliseconds,7:0} ms  {scope.Label}").AppendLine();
            // 同じ名前の小さな処理が何度も呼ばれたときはまとめる
            foreach (var group in scope.Children.GroupBy(c => c.Children.Count == 0 ? c.Label : c.GetHashCode().ToString(CultureInfo.InvariantCulture)))
            {
                var items = group.ToList();
                if (items.Count == 1)
                {
                    if (items[0].Elapsed.TotalMilliseconds >= MinChildMs)
                    {
                        AppendTree(sb, items[0], depth + 1);
                    }
                    continue;
                }
                double total = items.Sum(c => c.Elapsed.TotalMilliseconds);
                if (total >= MinChildMs)
                {
                    sb.Append(' ', (depth + 1) * 2).Append(CultureInfo.InvariantCulture, $"{total,7:0} ms  {items[0].Label}（{items.Count} 回）").AppendLine();
                }
            }
        }
    }

    public void Dispose()
    {
        _stopping = true;
        if (_current == this)
        {
            _current = null;
        }
        // 取りかけのスタックがあれば、取り終えてスナップショットを片付けるのを待つ
        _thread.Join(StopTimeout);
        SnapshotClones.CleanUp();
    }

    private void Run()
    {
        SnapshotClones.CleanUp();
        long sent = 0;
        var clock = new Stopwatch();
        var samples = new List<string[]>();
        var sampleCost = TimeSpan.Zero;
        long lastSampleAt = 0;
        int hangReports = 0;
        bool stallSeen = false;
        string notesAtStall = "";
        string scopesAtStall = "";
        while (!_stopping)
        {
            if (Interlocked.Read(ref _answered) == sent)
            {
                if (sent > 0 && clock.Elapsed >= _threshold)
                {
                    Write(Summary(clock.Elapsed, samples, sampleCost, notesAtStall, scopesAtStall, hangReports > 0));
                }
                samples.Clear();
                sampleCost = TimeSpan.Zero;
                hangReports = 0;
                lastSampleAt = 0;
                stallSeen = false;
                long id = ++sent;
                clock.Restart();
                try
                {
                    _ui.Post(_ => Interlocked.Exchange(ref _answered, id), null);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                {
                    // 画面が閉じたあと
                    return;
                }
            }
            else
            {
                var elapsed = clock.Elapsed;
                if (elapsed.TotalMilliseconds >= SampleStartMs && samples.Count < MaxSamples
                    && clock.ElapsedMilliseconds - lastSampleAt >= SampleIntervalMs)
                {
                    if (!stallSeen)
                    {
                        stallSeen = true;
                        notesAtStall = RecentNotesText();
                        scopesAtStall = _activeScopes;
                    }
                    long before = Stopwatch.GetTimestamp();
                    // 取っている間に応答が戻っていたら、そのスタックは止まりと関係ないので捨てる
                    var stack = SampleUiStack();
                    if (Interlocked.Read(ref _answered) != sent)
                    {
                        samples.Add(stack);
                    }
                    sampleCost += Stopwatch.GetElapsedTime(before);
                    lastSampleAt = clock.ElapsedMilliseconds;
                }
                if (hangReports < HangReportSeconds.Length && elapsed.TotalSeconds >= HangReportSeconds[hangReports] && !_stopping)
                {
                    hangReports++;
                    Write(HangReport(elapsed, samples, hangReports == 1 ? notesAtStall : null, _activeScopes));
                }
            }
            Thread.Sleep(PollMs);
        }
    }

    private static string RecentNotesText()
    {
        lock (NotesLock)
        {
            return string.Concat(RecentNotes.Select(n => $"  {n}{Environment.NewLine}"));
        }
    }

    /// <summary>長く固まっているときに、その場で書く記録（最新のスタック 1 つ）。</summary>
    private static string HangReport(TimeSpan elapsed, List<string[]> samples, string? notes, string scopes)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 画面のスレッドが {elapsed.TotalSeconds:0.0} 秒応答しない（固まっている）").AppendLine();
        if (scopes.Length > 0)
        {
            sb.Append("実行中の処理: ").AppendLine(scopes);
        }
        if (!string.IsNullOrEmpty(notes))
        {
            sb.AppendLine("直前の操作:").Append(notes);
        }
        sb.AppendLine("最新のスタック:");
        if (samples.Count == 0)
        {
            sb.AppendLine("  （取れなかった）");
        }
        else
        {
            AppendStack(sb, samples[^1], "  ");
        }
        return sb.ToString();
    }

    /// <summary>止まりが終わったときの記録。取ったスタックを集計し、どこで時間を使っていたかを出す。</summary>
    private static string Summary(TimeSpan elapsed, List<string[]> samples, TimeSpan sampleCost, string notes, string scopes, bool wasHang)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 画面のスレッドが {elapsed.TotalMilliseconds:0} ms 止まっていた");
        if (wasHang)
        {
            sb.Append("（上の「応答しない」の続き。応答が戻った）");
        }
        sb.AppendLine();
        if (scopes.Length > 0)
        {
            sb.Append("実行中の処理: ").AppendLine(scopes);
        }
        if (notes.Length > 0)
        {
            sb.AppendLine("直前の操作:").Append(notes);
        }
        if (samples.Count == 0)
        {
            sb.AppendLine("スタック: （取れなかった）");
            return sb.ToString();
        }
        sb.Append(CultureInfo.InvariantCulture, $"スタックの標本: {samples.Count} 個（1 個あたり {sampleCost.TotalMilliseconds / samples.Count:0} ms で取得）").AppendLine();

        // アプリのコードの関数ごとに、その関数を含む標本の数（含む時間の割合）
        var inclusive = samples
            .SelectMany(s => s.Where(IsAppFrame).Distinct())
            .GroupBy(f => f)
            .Select(g => (Frame: g.Key, Count: g.Count()))
            .OrderByDescending(x => x.Count)
            .Take(15)
            .ToList();
        if (inclusive.Count > 0)
        {
            sb.AppendLine("アプリの関数ごとの割合（その関数の中にいた標本の割合）:");
            foreach (var (frame, count) in inclusive)
            {
                sb.Append(CultureInfo.InvariantCulture, $"  {100.0 * count / samples.Count,5:0}%  {frame}").AppendLine();
            }
        }

        // 同じスタックをまとめ、多い順に
        var groups = samples
            .GroupBy(s => string.Join("\n", s))
            .OrderByDescending(g => g.Count())
            .Take(5)
            .ToList();
        sb.AppendLine("多かったスタック:");
        foreach (var group in groups)
        {
            sb.Append(CultureInfo.InvariantCulture, $"  -- {group.Count()}/{samples.Count} 個").AppendLine();
            AppendStack(sb, group.First(), "    ");
        }
        return sb.ToString();
    }

    private static bool IsAppFrame(string frame) => frame.StartsWith("ReflexRenamer.", StringComparison.Ordinal);

    private static void AppendStack(StringBuilder sb, string[] stack, string indent)
    {
        foreach (var frame in stack)
        {
            sb.Append(indent).AppendLine(frame);
        }
    }

    /// <summary>
    /// 画面のスレッドのマネージドのスタック（上が呼び出し先）。メッセージループより下は省く（どのイベントの処理かが分かれば足りる）。
    /// ネイティブ（P/Invoke や COM）の中で止まっているときは、[InlinedCallFrame] の直後のメソッドが呼び出し元。
    /// </summary>
    private string[] SampleUiStack()
    {
        try
        {
            using var target = DataTarget.CreateSnapshotAndAttach(Environment.ProcessId);
            using var runtime = target.ClrVersions[0].CreateRuntime();
            var thread = runtime.Threads.FirstOrDefault(t => t.ManagedThreadId == _uiManagedThreadId);
            if (thread is null)
            {
                return ["（画面のスレッドが見つからない）"];
            }
            var frames = new List<string>();
            foreach (var frame in thread.EnumerateStackTrace())
            {
                string? text = frame.Method?.Signature ?? frame.FrameName;
                if (text is null)
                {
                    continue;
                }
                if (text.StartsWith("System.Windows.Forms.NativeWindow.Callback", StringComparison.Ordinal))
                {
                    frames.Add("…（メッセージループ）");
                    break;
                }
                text = frame.Kind == ClrStackFrameKind.Runtime ? $"[{text}]" : text;
                if (frames.Count == 0 || frames[^1] != text)
                {
                    frames.Add(text);
                }
            }
            return [.. frames];
        }
        catch (Exception ex)
        {
            return [$"（スタックを取れなかった: {ex.GetType().Name}: {ex.Message}）"];
        }
    }

    private void Write(string text)
    {
        lock (WriteLock)
        {
            try
            {
                var info = new FileInfo(_logPath);
                if (info.Exists && info.Length > MaxLogBytes)
                {
                    File.Move(_logPath, _logPath + ".old", overwrite: true);
                }
                File.AppendAllText(_logPath, text + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
