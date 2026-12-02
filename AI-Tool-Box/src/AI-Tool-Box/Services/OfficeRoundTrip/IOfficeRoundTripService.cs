namespace AI_Tool_Box.Services.OfficeRoundTrip;

/// <summary>BetterOffice（Rust OOXML → WASM）资源包探测状态。</summary>
public enum OfficeRoundTripStatus
{
    /// <summary>资源包完整且桥接页可用，可执行 Office ↔ HTML 转换。</summary>
    Available,

    /// <summary>资源包未安装：目录不存在，或缺少 index.html / betteroffice.js。</summary>
    NotInstalled,

    /// <summary>已放置资源，但运行期桥接不可用（betteroffice.js 未暴露 window.BetterOffice 等）。</summary>
    Incomplete,
}

/// <summary>探测结果快照：状态、资源目录、版本、缺失文件与说明文本。</summary>
/// <param name="Status">当前可用性状态。</param>
/// <param name="BundlePath">实际使用的资源目录（设置项优先，否则 Assets\betteroffice）。</param>
/// <param name="Version">读取自 version.json 的版本号；文件缺失或无法解析时为 null。</param>
/// <param name="MissingFiles">缺失的必需文件清单（相对文件名）。</param>
/// <param name="Message">面向用户的说明：就绪提示，或安装/修复指引。</param>
public sealed record OfficeRoundTripProbe(
    OfficeRoundTripStatus Status,
    string BundlePath,
    string? Version,
    IReadOnlyList<string> MissingFiles,
    string Message)
{
    /// <summary>是否可直接调用转换 API。</summary>
    public bool IsAvailable => Status == OfficeRoundTripStatus.Available;
}

/// <summary>BetterOffice 不可用（未安装 / 不完整 / 初始化失败）时抛出，附带探测结果与安装说明。</summary>
public sealed class OfficeRoundTripUnavailableException : InvalidOperationException
{
    /// <summary>构造异常。</summary>
    /// <param name="probe">探测结果。</param>
    /// <param name="message">覆盖默认说明（为空时使用 probe.Message）。</param>
    public OfficeRoundTripUnavailableException(OfficeRoundTripProbe probe, string? message = null)
        : base(string.IsNullOrWhiteSpace(message) ? probe.Message : message)
    {
        Probe = probe;
    }

    /// <summary>触发本次失败的探测结果。</summary>
    public OfficeRoundTripProbe Probe { get; }
}

/// <summary>
/// Office 文件 ↔ HTML 高保真转换的可插拔适配层。
/// 实现以隐藏 WebView2 承载 Assets\betteroffice\index.html，由同目录 betteroffice.js 提供实际转换能力；
/// 资源包未放入时仅报告状态，不伪造任何转换结果。
/// </summary>
public interface IOfficeRoundTripService
{
    /// <summary>同步探测资源包是否可用（文件 IO，不启动 WebView2）。</summary>
    OfficeRoundTripProbe Probe();

    /// <summary>把 .docx / .pptx / .xlsx 转换为 HTML 片段。</summary>
    /// <param name="officeFilePath">Office 文件绝对或相对路径。</param>
    /// <param name="ct">取消令牌；同时受 60 秒单次调用超时约束。</param>
    /// <exception cref="OfficeRoundTripUnavailableException">资源包未安装 / 不完整 / WebView2 初始化失败。</exception>
    Task<string> ToHtmlAsync(string officeFilePath, CancellationToken ct = default);

    /// <summary>把 HTML 写回 Office 文件字节（targetExt 支持 .docx / .pptx / .xlsx）。</summary>
    /// <param name="html">HTML 源文本。</param>
    /// <param name="targetExt">目标扩展名，可带或不带点。</param>
    /// <param name="ct">取消令牌；同时受 60 秒单次调用超时约束。</param>
    /// <exception cref="OfficeRoundTripUnavailableException">资源包未安装 / 不完整 / WebView2 初始化失败。</exception>
    Task<byte[]> FromHtmlAsync(string html, string targetExt, CancellationToken ct = default);
}
