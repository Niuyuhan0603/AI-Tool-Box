using AI_Tool_Box.Services;
using Serilog;
using Xunit;
using Xunit.Abstractions;

namespace AI_Tool_Box.Core.Tests;

public sealed class NativeFactAttribute : FactAttribute
{
    public NativeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AITB_NATIVE_TESTS") != "1") Skip = "设置 AITB_NATIVE_TESTS=1 并提供 AITB_MODEL_ROOT/AITB_LLAMA_SERVER 才运行本机模型验证。";
    }
}
public sealed class NativeRuntimeTests(ITestOutputHelper output)
{
    [NativeFact]
    public async Task ActualInstalledModelsLoadAndStreamWithoutWhitelistRejection()
    {
        var settings = NativeSettings.FromEnvironment();
        using var runtime = new LlamaCppService(new LoggerConfiguration().CreateLogger(), settings);
        var models = await runtime.ListModelInfosAsync();
        Assert.DoesNotContain(models, m => m.Name.Contains("mmproj", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(models, m => m.Architecture == "qwen35" && m.Compatible);
        var requested = Environment.GetEnvironmentVariable("AITB_TEST_MODEL") ?? "MiniCPM-V-4_7-1B-Q4_K_M";
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        Assert.True(await runtime.WarmupAsync(requested, timeout.Token), runtime.LastStartFailure);
        output.WriteLine(runtime.DeviceSummary);
        var answer = new System.Text.StringBuilder();
        await runtime.GenerateStreamAsync(requested, "只回答：你好。不要思考。", s => answer.Append(s), timeout.Token);
        Assert.NotEmpty(answer.ToString());
        output.WriteLine("回答：" + answer);
        var second = new System.Text.StringBuilder();
        await runtime.GenerateChatStreamAsync(requested, new[] {
            new AI_Tool_Box.Models.ChatTurn { Role = "user", Content = "我的名字是小明。" },
            new AI_Tool_Box.Models.ChatTurn { Role = "assistant", Content = "你好，小明。" },
            new AI_Tool_Box.Models.ChatTurn { Role = "user", Content = "我的名字是什么？请简短回答。" } }, s => second.Append(s), timeout.Token);
        Assert.NotEmpty(second.ToString());
        output.WriteLine("多轮：" + second);
        runtime.StopServe();
        Assert.False(runtime.IsServeProcessRunning);
    }

    [NativeFact]
    public async Task ActualMultimodalOcrUsesConfiguredPair()
    {
        var settings = NativeSettings.FromEnvironment();
        using var runtime = new LlamaCppService(new LoggerConfiguration().CreateLogger(), settings);
        var service = new MtmdOcrService(new LoggerConfiguration().CreateLogger(), settings, runtime);
        var probe = service.Probe();
        Assert.True(probe.Available, probe.Message);
        Assert.Equal(settings.MtmdModelPath, probe.ModelPath);
        Assert.Equal(settings.MtmdMmprojPath, probe.MmprojPath);
        var image = Environment.GetEnvironmentVariable("AITB_OCR_TEST_IMAGE") ?? throw new InvalidOperationException("缺少测试图片路径。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var text = await service.RecognizeAsync(image, "逐行识别图片中的文字。只输出文字。", timeout.Token);
        output.WriteLine("OCR：" + text);
        Assert.Contains("测试", text);
        Assert.Contains("12345", text);
    }
}

internal sealed class NativeSettings : IAppSettingsService
{
    internal static NativeSettings FromEnvironment()
    {
        var root = Environment.GetEnvironmentVariable("AITB_MODEL_ROOT") ?? throw new InvalidOperationException("AITB_MODEL_ROOT 未指定。");
        var exe = Environment.GetEnvironmentVariable("AITB_LLAMA_SERVER") ?? throw new InvalidOperationException("AITB_LLAMA_SERVER 未指定。");
        return new NativeSettings { ModelDirectory = root, LlamaServerPath = exe,
            MtmdCliPath = Path.Combine(Path.GetDirectoryName(exe)!, "llama-mtmd-cli.exe"),
            MtmdModelPath = Path.Combine(root, "MiniCPM-V-4.7-1B", "MiniCPM-V-4_7-1B-Q4_K_M.gguf"),
            MtmdMmprojPath = Path.Combine(root, "MiniCPM-V-4.7-1B", "mmproj-model-f16.gguf"),
            InferenceDevice = Environment.GetEnvironmentVariable("AITB_TEST_DEVICE") ?? "CUDA0" };
    }
    public int SnifferThreadCount { get; set; } = 4;
    public int TransformThreadCount { get; set; } = 2;
    public int OcrThreadCount { get; set; } = 2;
    public int LanTransferThreadCount { get; set; } = 4;
    public int DownloadThreadCount { get; set; } = 8;
    public string? VpnDefaultNode { get; set; }
    public int LocalContextSize { get; set; } = 2048;
    public string ModelDirectory { get; set; } = "";
    public string InferenceDevice { get; set; } = "CPU";
    public string LlamaServerPath { get; set; } = "";
    public string CloseBehavior { get; set; } = "exit";
    public string MtmdCliPath { get; set; } = "";
    public string MtmdModelPath { get; set; } = "";
    public string MtmdMmprojPath { get; set; } = "";
    public int MtmdGpuLayers { get; set; } = 99;
    public string OfficeBundlePath { get; set; } = "";
#pragma warning disable CS0067
    public event EventHandler? Changed;
#pragma warning restore CS0067
}
