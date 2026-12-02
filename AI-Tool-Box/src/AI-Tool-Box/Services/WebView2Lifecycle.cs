using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Serilog;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace AI_Tool_Box.Services;

/// <summary>
/// 全进程 WebView2 生命周期统一收尾。
/// 背景：本应用存在多处 WebView2 宿主（主窗口 HiddenWebHost 常驻 WebShell、各功能页预览、
/// 错题本导入独立窗口、内测扩展测试页的静态控件等），其中相当一部分在页面切走后仍被缓存/静态字段持有，
/// 退出时若不显式 Close，会导致 msedgewebview2 子进程残留。
/// 本类通过弱引用登记所有存活的 WebView2，在应用退出钩子中统一 Close 并释放，避免逐个页面遗漏。
/// </summary>
public static class WebView2Lifecycle
{
    private static readonly ILogger _logger = Serilog.Log.ForContext(typeof(WebView2Lifecycle));

    /// <summary>保护登记表与关闭流程启动状态。</summary>
    private static readonly object Gate = new();

    /// <summary>存活 WebView2 弱引用表：页面被导航缓存复用时不阻止回收，真正销毁后自然消失。</summary>
    private static readonly List<WeakReference<WebView2>> Live = new();

    /// <summary>已登记实例的判重表（弱键，不延长控件生命周期）。</summary>
    private static readonly ConditionalWeakTable<WebView2, object> Registered = new();

    private static readonly object RegisteredToken = new();

    /// <summary>统一关闭任务（幂等：重复调用返回同一任务，避免重复 Close 抛异常）。</summary>
    private static Task? _shutdownTask;

    /// <summary>是否已进入应用退出清理流程；宿主可在 Loaded/NavigationStarting 中据此跳过新建 WebView2。
    /// 退出入口（窗口关闭 / 托盘退出）应在调用 <see cref="ShutdownAllAsync"/> 之前置 true，阻止退出过程中再拉起内核进程。</summary>
    public static bool IsShuttingDown { get; set; }

    /// <summary>登记一个存活的 WebView2（在控件 Loaded / 创建完成后调用）。</summary>
    /// <param name="webView">WebView2 控件。</param>
    public static void Register(WebView2? webView)
    {
        if (webView is null)
        {
            return;
        }

        // 关闭流程已开始：迟到的控件直接关闭，避免退出过程中又拉起新的内核进程
        if (IsShuttingDown)
        {
            CloseOne(webView);
            return;
        }

        lock (Gate)
        {
            if (Registered.TryGetValue(webView, out _))
            {
                return;
            }
            Registered.Add(webView, RegisteredToken);
            // 顺手清理已被 GC 回收的弱引用，避免登记表无限增长
            Live.RemoveAll(w => !w.TryGetTarget(out _));
            Live.Add(new WeakReference<WebView2>(webView));
        }
    }

    /// <summary>注销一个已确认销毁的 WebView2（如关闭标签页、独立窗口关闭）。</summary>
    /// <param name="webView">WebView2 控件。</param>
    public static void Unregister(WebView2? webView)
    {
        if (webView is null)
        {
            return;
        }

        lock (Gate)
        {
            Registered.Remove(webView);
            Live.RemoveAll(w => !w.TryGetTarget(out var target) || ReferenceEquals(target, webView));
        }
    }

    /// <summary>关闭并释放全部已登记 WebView2（应用退出钩子调用；幂等）。</summary>
    /// <returns>关闭流程完成的任务（等待内核回收的短延时包含在内）。</returns>
    public static Task ShutdownAllAsync()
    {
        lock (Gate)
        {
            return _shutdownTask ??= ShutdownCoreAsync();
        }
    }

    /// <summary>统计本机 msedgewebview2 进程数量并写入日志（不杀进程：可能包含系统/其他应用的 WebView2）。</summary>
    /// <returns>当前 msedgewebview2 进程数；统计失败返回 0。</returns>
    public static int LogResidualProcessCount()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName("msedgewebview2");
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "统计 msedgewebview2 进程失败");
            return 0;
        }

        try
        {
            int count = processes.Length;
            if (count > 0)
            {
                // 注意：该名称可能同时属于其他应用，仅记录数量便于确认，绝不强制结束
                _logger.Information("WebView2 收尾后本机仍有 msedgewebview2 进程 {Count} 个（可能含其他应用，未强制结束）", count);
            }
            else
            {
                _logger.Information("WebView2 收尾后未检测到残留 msedgewebview2 进程");
            }
            return count;
        }
        finally
        {
            foreach (var p in processes)
            {
                p.Dispose();
            }
        }
    }

    private static async Task ShutdownCoreAsync()
    {
        IsShuttingDown = true;

        List<WebView2> targets = new();
        lock (Gate)
        {
            foreach (var weak in Live)
            {
                if (weak.TryGetTarget(out var webView))
                {
                    targets.Add(webView);
                }
            }
            Live.Clear();
            Registered.Clear();
        }

        if (targets.Count == 0)
        {
            _logger.Information("WebView2 收尾：没有需要关闭的活动实例");
            LogResidualProcessCount();
            return;
        }

        _logger.Information("WebView2 收尾：开始关闭 {Count} 个活动实例", targets.Count);

        // Close 必须在 UI 线程调用：UI 线程直接关闭，否则调度到控件所属 DispatcherQueue
        foreach (var webView in targets)
        {
            CloseOne(webView);
        }

        // 给内核短暂时间回收子进程（上限约 0.6s）。
        // ConfigureAwait(false)：允许退出路径（UI 线程关闭窗口）同步等待本任务而不死锁。
        await Task.Delay(600).ConfigureAwait(false);

        LogResidualProcessCount();
    }

    /// <summary>在正确的线程上关闭单个 WebView2，并吞掉退出阶段的关闭异常。</summary>
    private static void CloseOne(WebView2 webView)
    {
        try
        {
            var dispatcher = webView.DispatcherQueue;
            if (dispatcher is not null && !dispatcher.HasThreadAccess)
            {
                dispatcher.TryEnqueue(DispatcherQueuePriority.High, () => CloseOne(webView));
                return;
            }

            // WebView2.Close 会同时释放 CoreWebView2 与 WinUI 宿主（CoreWebView2 本身没有 Close 方法）
            webView.Close();
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "关闭 WebView2 实例失败（退出阶段可忽略）");
        }
    }
}
