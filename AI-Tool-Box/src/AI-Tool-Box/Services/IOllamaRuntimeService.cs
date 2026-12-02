namespace AI_Tool_Box.Services;

/// <summary>本地推理运行时管理契约；保留旧接口名称以兼容已有功能页与设置。</summary>
public interface IOllamaRuntimeService
{
    /// <summary>已定位的 llama-server.exe；未找到时为 null。</summary>
    string? ExecutablePath { get; }

    /// <summary>由本应用启动的推理进程是否已加载模型并仍在运行。</summary>
    bool IsServeProcessRunning { get; }

    /// <summary>最近一次预热失败原因。</summary>
    string? LastStartFailure => null;

    /// <summary>持久化用户指定的 llama-server.exe 路径。</summary>
    void SetExecutablePath(string path);

    /// <summary>从设置、多模态 CLI 同目录、模型目录与 PATH 定位完整运行时。</summary>
    string? Detect();

    /// <summary>检查本应用管理的本机推理进程状态，不依赖 Ollama 的 11434 端口。</summary>
    Task<bool> IsServerRunningAsync(CancellationToken ct = default);

    /// <summary>启动运行时并预热默认主模型；选中模型的预热由实现提供。</summary>
    Task<bool> StartServeAsync(CancellationToken ct = default);

    /// <summary>只停止本应用创建的子进程并释放模型，不结束用户其他推理进程。</summary>
    void StopServe();

    /// <summary>保留兼容契约；当前不自动下载模型，返回 false 并提示用户放入 GGUF。</summary>
    Task<bool> PullModelAsync(string model, IProgress<string>? output = null, CancellationToken ct = default);

    /// <summary>保留兼容契约；当前不删除用户模型文件，返回 false。</summary>
    Task<bool> DeleteModelAsync(string model, CancellationToken ct = default);
}
