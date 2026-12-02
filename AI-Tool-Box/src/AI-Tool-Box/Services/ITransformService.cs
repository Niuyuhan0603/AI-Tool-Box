namespace AI_Tool_Box.Services;

/// <summary>PDF 版式 JSON → DOCX 的写出结果。</summary>
/// <param name="Written">是否已写出 DOCX（false 时 <paramref name="Strategy"/> 为失败原因）。</param>
/// <param name="Strategy">本次实际采用的还原策略（供状态栏说明）。</param>
/// <param name="TableCount">识别出的表格数量。</param>
/// <param name="TableCoverage">表格占文本区块面积的比例（0..1；无表格为 0）。</param>
public sealed record PdfDocxWriteResult(bool Written, string Strategy, int TableCount = 0, double TableCoverage = 0)
{
    /// <summary>失败结果（不写文件）。</summary>
    public static PdfDocxWriteResult Fail(string reason) => new(false, reason);
}

/// <summary>文件转换（Word ↔ PDF；视频格式 → MP4；直链/m3u8 下载合并）。</summary>
public interface ITransformService
{
    // Word ↔ PDF 简易实现（纯文本提取 + 最小 PDF writer / DOCX writer；零第三方库）
    Task<string> DocxExtractTextAsync(string docxPath, CancellationToken ct = default);
    Task<string> DocxToHtmlAsync(string docxPath, CancellationToken ct = default);
    Task WriteDocxFromLinesAsync(string outDocx, IEnumerable<string> lines, string title = "", CancellationToken ct = default);

    /// <summary>Markdown（标题/段落/列表/表格/引用/代码块）→ 结构化 DOCX（Open XML SDK）。供 PDF→DOCX 使用。</summary>
    Task WriteDocxFromMarkdownAsync(string outDocx, string markdown, string title = "", CancellationToken ct = default);

    /// <summary>PDF 版式 JSON（lit.exe --format json）→ 高保真 DOCX：**表格优先**用 blocks[].rows 重建真实表格，
    /// 非表格文字按文字项坐标还原字体族/字号/粗体/斜体/下划线；无 blocks 时回退列锚点启发式。
    /// 扫描件（文字项多为 OCR）或无可排版内容时 Written=false，调用方应改用 Markdown 路径。</summary>
    Task<PdfDocxWriteResult> WriteDocxFromPdfLayoutAsync(string outDocx, string json, string title = "", CancellationToken ct = default);

    /// <summary>EPUB → 可打印 HTML 片段（按 spine 阅读顺序拼接章节正文，剥离脚本/样式/图片引用）。
    /// 供「EPUB → PDF」使用：由页面把 HTML 交给 WebView2 打印为 PDF（保留中文）。</summary>
    Task<string> EpubToHtmlAsync(string epubPath, CancellationToken ct = default);
    Task<string> PdfExtractTextAsync(string pdfPath, CancellationToken ct = default);
    Task WriteSimplePdfFromLinesAsync(string outPdf, IEnumerable<string> lines, string title = "", CancellationToken ct = default);

    // FFmpeg（视频 → MP4；路径解析见 FfmpegLocator）
    string? LocateFfmpeg();
    Task<string> ConvertToMp4Async(string input, string output, IProgress<double>? progress = null, CancellationToken ct = default);

    /// <summary>通用音视频格式互转：按输出扩展名自动选择 ffmpeg 参数。</summary>
    Task<string> ConvertMediaAsync(string input, string output, IProgress<double>? progress = null, CancellationToken ct = default);

    // NCM（网易云加密音频）→ MP3/FLAC（个人格式转换；输出目录缺省为源文件所在目录）
    Task<NcmConvertResult> ConvertNcmAsync(string ncmPath, string? outputDir = null, CancellationToken ct = default);

    // 直链视频分块下载（HTTP Range）、m3u8 用 ISnifferService.DownloadAsync 复用
    Task<string> DownloadHttpRangeAsync(string url, string savePath, int concurrency = 64, long chunkSize = 4 * 1024 * 1024,
        IProgress<double>? progress = null, CancellationToken ct = default);
}
