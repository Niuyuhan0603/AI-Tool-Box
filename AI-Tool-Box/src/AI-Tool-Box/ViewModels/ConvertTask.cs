using CommunityToolkit.Mvvm.ComponentModel;

namespace AI_Tool_Box.ViewModels;

/// <summary>批量转换任务状态。</summary>
public enum ConvertTaskState
{
    /// <summary>排队中（尚未开始）。</summary>
    Queued = 0,
    /// <summary>执行中。</summary>
    Running = 1,
    /// <summary>已完成。</summary>
    Done = 2,
    /// <summary>失败（含取消）。</summary>
    Failed = 3,
}

/// <summary>批量转换任务：一个输入文件 = 一个任务，独立进度与状态。</summary>
public partial class ConvertTask : ObservableObject
{
    /// <param name="inputPath">源文件路径。</param>
    /// <param name="outputPath">输出文件路径。</param>
    /// <param name="mode">该任务对应的转换模式。</param>
    /// <param name="kindLabel">界面显示用的类型标签（如 "Word→PDF"）。</param>
    public ConvertTask(string inputPath, string outputPath, TransformMode mode, string kindLabel)
    {
        InputPath = inputPath;
        OutputPath = outputPath;
        Mode = mode;
        Kind = kindLabel;
    }

    /// <summary>源文件路径。</summary>
    public string InputPath { get; }

    /// <summary>输出文件路径。</summary>
    public string OutputPath { get; }

    /// <summary>转换模式（决定用哪条转换管线）。</summary>
    public TransformMode Mode { get; }

    /// <summary>界面显示用的类型标签。</summary>
    public string Kind { get; }

    /// <summary>源文件名（列表显示用）。</summary>
    public string FileName => System.IO.Path.GetFileName(InputPath);

    [ObservableProperty] private ConvertTaskState _state = ConvertTaskState.Queued;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _message = "排队中";
}
