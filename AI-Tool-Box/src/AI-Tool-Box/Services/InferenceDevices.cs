using System.Diagnostics;
using System.Globalization;
using System.Text;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>nvidia-smi 只读设备信息。</summary>
internal sealed record GpuDeviceInfo(int Index, string Name, long MemoryMb)
{
    internal string DisplayName => $"{Name}（{MemoryMb} MB）";
}

/// <summary>异步枚举显卡；UI 构造时只读缓存，不同步等待外部进程。</summary>
internal static class InferenceDevices
{
    internal const string Auto = "auto";
    internal const string Cpu = "CPU";
    private static IReadOnlyList<GpuDeviceInfo> _cache = Array.Empty<GpuDeviceInfo>();
    internal static IReadOnlyList<GpuDeviceInfo> Enumerate() => _cache;
    internal static string Describe(string? selected) => selected == Cpu ? "CPU（不卸载 GPU 层）" :
        $"{selected ?? Auto}：加载时由 llama.cpp 检测 CUDA 并适配显存；切换后下一次加载生效";

    internal static async Task<IReadOnlyList<GpuDeviceInfo>> RefreshAsync(CancellationToken ct = default)
    {
        try
        {
            using var process = new Process { StartInfo = new ProcessStartInfo("nvidia-smi.exe",
                "--query-gpu=index,name,memory.total --format=csv,noheader,nounits")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8 } };
            process.Start();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var registration = timeout.Token.Register(() => LlamaCppLocator.Kill(process));
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var text = await output.ConfigureAwait(false);
            await error.ConfigureAwait(false);
            var result = new List<GpuDeviceInfo>();
            foreach (var line in text.Split('\n'))
            {
                var parts = line.Split(',');
                if (parts.Length == 3 && int.TryParse(parts[0].Trim(), out var index)
                    && long.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb))
                    result.Add(new GpuDeviceInfo(index, parts[1].Trim(), mb));
            }
            _cache = result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Log.Debug(ex, "nvidia-smi 不可用，仍允许 llama.cpp 自行检测设备"); }
        return _cache;
    }
}
