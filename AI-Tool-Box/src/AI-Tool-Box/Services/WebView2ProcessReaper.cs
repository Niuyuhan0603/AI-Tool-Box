using Serilog;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AI_Tool_Box.Services;

/// <summary>
/// 退出阶段的 WebView2 进程强制回收。
/// 通过 Toolhelp32 进程快照构建「父 PID → 子 PID」关系，从本进程 PID 出发遍历全部后代
/// （子 / 孙 / 重孙），只结束其中名为 msedgewebview2 的进程，因此不会误杀其他应用（含系统组件）的 WebView2。
/// 不使用 WMI，避免引入 System.Management 依赖。
/// </summary>
public static class WebView2ProcessReaper
{
    private static readonly ILogger _logger = Serilog.Log.ForContext(typeof(WebView2ProcessReaper));

    /// <summary>串行化回收流程，避免正常退出与 ProcessExit 兜底同时执行时重复 Kill。</summary>
    private static readonly object Gate = new();

    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    /// <summary>强制结束后最多再等待的时间（与默认 grace 300ms 合计约 800ms）。</summary>
    private const int KillSettleMs = 500;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// 结束指定进程的全部后代中名为 <paramref name="exeName"/> 的进程。
    /// 先 <see cref="Process.CloseMainWindow"/> 并等待 <paramref name="graceMs"/>，仍未退出才 <see cref="Process.Kill"/>。
    /// 幂等：可重复调用，已退出的进程自动跳过，异常全部吞掉，不会抛出。
    /// </summary>
    /// <param name="rootPid">根进程 PID（本应用传 <see cref="Environment.ProcessId"/>）。</param>
    /// <param name="exeName">目标进程名（不含 .exe，默认 msedgewebview2）。</param>
    /// <param name="graceMs">礼貌关闭后的等待时间。</param>
    /// <returns>被强制结束的进程数量。</returns>
    public static int KillDescendants(int rootPid, string exeName = "msedgewebview2", int graceMs = 300)
    {
        int killed = 0;
        lock (Gate)
        {
            List<int> targets;
            try
            {
                if (rootPid <= 4 || string.IsNullOrWhiteSpace(exeName))
                {
                    return 0;
                }

                targets = FindDescendants(rootPid, exeName);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "枚举 WebView2 后代进程失败（退出阶段可忽略）");
                return 0;
            }

            if (targets.Count == 0)
            {
                _logger.Information("WebView2 进程回收：未发现 {Exe} 子进程（根 PID {Pid}）", exeName, rootPid);
                return 0;
            }

            var alive = new List<Process>(targets.Count);
            foreach (int pid in targets)
            {
                try
                {
                    var process = Process.GetProcessById(pid);
                    if (process.HasExited)
                    {
                        process.Dispose();
                        continue;
                    }
                    alive.Add(process);
                }
                catch (Exception ex)
                {
                    // 进程可能恰好已退出（ArgumentException）/ 权限不足，均跳过
                    _logger.Debug(ex, "获取 msedgewebview2 进程 {Pid} 失败（可能已退出）", pid);
                }
            }

            if (alive.Count == 0)
            {
                _logger.Information("WebView2 进程回收：{Exe} 子进程已全部退出（共 {Count} 个）", exeName, targets.Count);
                return 0;
            }

            // 1) 先礼貌关闭（msedgewebview2 通常无主窗口，返回 false 无副作用）
            foreach (var process in alive)
            {
                try
                {
                    process.CloseMainWindow();
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "请求关闭 msedgewebview2 进程 {Pid} 失败", SafeId(process));
                }
            }

            // 2) 给内核自行退出的时间（同时让用户数据目录/Cookie 落盘）
            WaitForExit(alive, Math.Clamp(graceMs, 50, 800));

            // 3) 仍存活则强制结束
            foreach (var process in alive)
            {
                try
                {
                    if (process.HasExited)
                    {
                        continue;
                    }
                    process.Kill();
                    killed++;
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "强制结束 msedgewebview2 进程 {Pid} 失败", SafeId(process));
                }
            }

            // 4) 最多再等 500ms 让 Kill 生效（整体控制在约 800ms 内）
            WaitForExit(alive, KillSettleMs);

            foreach (var process in alive)
            {
                process.Dispose();
            }

            if (killed > 0)
            {
                _logger.Information("WebView2 进程回收：清理 {Count} 个 msedgewebview2 子进程（根 PID {Pid}）", killed, rootPid);
            }
            else
            {
                _logger.Information("WebView2 进程回收：{Count} 个 msedgewebview2 子进程已自行退出", alive.Count);
            }
        }

        return killed;
    }

    /// <summary>构建进程快照并从 <paramref name="rootPid"/> 向下遍历，收集所有匹配的子孙进程 PID。</summary>
    private static List<int> FindDescendants(int rootPid, string exeName)
    {
        var result = new List<int>();
        var children = new Dictionary<uint, List<uint>>();
        var names = new Dictionary<uint, string>();

        IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
        {
            _logger.Debug("创建进程快照失败：{Error}", Marshal.GetLastWin32Error());
            return result;
        }

        try
        {
            int entrySize = Marshal.SizeOf<PROCESSENTRY32W>();
            var entry = new PROCESSENTRY32W { dwSize = (uint)entrySize, szExeFile = string.Empty };
            if (!Process32FirstW(snapshot, ref entry))
            {
                return result;
            }

            do
            {
                uint pid = entry.th32ProcessID;
                uint parentPid = entry.th32ParentProcessID;
                if (pid == 0)
                {
                    continue;
                }

                names[pid] = entry.szExeFile ?? string.Empty;
                if (!children.TryGetValue(parentPid, out var siblings))
                {
                    siblings = new List<uint>();
                    children[parentPid] = siblings;
                }
                siblings.Add(pid);

                entry.dwSize = (uint)entrySize;
            }
            while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }

        // 广度优先遍历全部后代（子 / 孙 / 重孙…），只收集名称匹配的进程
        var visited = new HashSet<uint> { (uint)rootPid };
        var queue = new Queue<uint>();
        queue.Enqueue((uint)rootPid);
        while (queue.Count > 0)
        {
            uint current = queue.Dequeue();
            if (!children.TryGetValue(current, out var kids))
            {
                continue;
            }

            foreach (uint kid in kids)
            {
                if (!visited.Add(kid))
                {
                    continue;
                }
                queue.Enqueue(kid);
                if (names.TryGetValue(kid, out var name) && IsTargetName(name, exeName))
                {
                    result.Add((int)kid);
                }
            }
        }

        return result;
    }

    /// <summary>比较进程名（忽略大小写与 .exe 后缀）。</summary>
    private static bool IsTargetName(string? processName, string exeName)
    {
        if (string.IsNullOrEmpty(processName))
        {
            return false;
        }

        return string.Equals(TrimExeSuffix(processName), TrimExeSuffix(exeName), StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimExeSuffix(string name)
        => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    /// <summary>轮询等待给定进程全部退出，最多等待 <paramref name="totalMs"/> 毫秒。</summary>
    private static void WaitForExit(List<Process> processes, int totalMs)
    {
        int waited = 0;
        while (waited < totalMs)
        {
            bool allExited = true;
            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        allExited = false;
                        break;
                    }
                }
                catch
                {
                    // HasExited 失败视为已退出
                }
            }

            if (allExited)
            {
                return;
            }

            Thread.Sleep(25);
            waited += 25;
        }
    }

    private static int SafeId(Process process)
    {
        try
        {
            return process.Id;
        }
        catch
        {
            return -1;
        }
    }
}
