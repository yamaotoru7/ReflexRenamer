using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ReflexRenamer.Ui;

/// <summary>
/// <see cref="PerfMonitor"/> がスタックを取るときに作る自プロセスの複製（スレッドのない ReflexRenamer.exe）の後片付け。
/// </summary>
/// <remarks>
/// 複製はふつう取り終えたときに消えるが、アプリを閉じたあとも残り、exe や dll をつかみ続けて入れ替えられなくなったことがある
/// （2026-12-22。ほかのプロセスが複製のハンドルを持っていると残る。何が持っていたかは不明）。残っていたら、終了時と次の起動時に終わらせる。
/// </remarks>
internal static class SnapshotClones
{
    /// <summary>自分が作った複製と、親のアプリがもういない複製を終わらせる。スタックを取っていないときに呼ぶ。</summary>
    public static void CleanUp()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (exe is null)
            {
                return;
            }
            var processes = List();
            var alive = processes.Select(p => p.Id).ToHashSet();
            foreach (var p in processes)
            {
                // 起動したばかりのプロセスも一瞬スレッドがないので、親が動いているもの（自分以外）には触らない
                if (p.Threads == 0 && p.Id != Environment.ProcessId
                    && string.Equals(p.Name, Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase)
                    && (p.Parent == Environment.ProcessId || !alive.Contains(p.Parent)))
                {
                    Terminate(p.Id, exe);
                }
            }
        }
        catch (Win32Exception)
        {
            // 片付けられなくてもアプリの動作には影響しない
        }
    }

    private static void Terminate(int id, string exe)
    {
        nint process = OpenProcess(ProcessTerminate | ProcessQueryLimitedInformation, false, id);
        if (process == 0)
        {
            return;
        }
        try
        {
            // 別の場所に置いた同じ名前の exe は対象にしない
            var path = new char[1024];
            int length = path.Length;
            if (QueryFullProcessImageName(process, 0, path, ref length)
                && string.Equals(new string(path, 0, length), exe, StringComparison.OrdinalIgnoreCase))
            {
                TerminateProcess(process, 0);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private static List<(int Id, int Parent, int Threads, string Name)> List()
    {
        nint snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == -1)
        {
            throw new Win32Exception();
        }
        try
        {
            var result = new List<(int, int, int, string)>();
            var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
            for (bool ok = Process32First(snapshot, ref entry); ok; ok = Process32Next(snapshot, ref entry))
            {
                result.Add((entry.ProcessId, entry.ParentProcessId, entry.Threads, entry.ExeFile));
            }
            return result;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    private const uint Th32csSnapProcess = 0x2;
    private const uint ProcessTerminate = 0x1;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public int Size;
        public int Usage;
        public int ProcessId;
        public nint DefaultHeapId;
        public int ModuleId;
        public int Threads;
        public int ParentProcessId;
        public int PriorityClassBase;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, int processId);

    [DllImport("kernel32", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode)]
    private static extern bool Process32First(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode)]
    private static extern bool Process32Next(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32")]
    private static extern nint OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(nint process, int flags, [Out] char[] path, ref int length);

    [DllImport("kernel32")]
    private static extern bool TerminateProcess(nint process, uint exitCode);

    [DllImport("kernel32")]
    private static extern bool CloseHandle(nint handle);
}
