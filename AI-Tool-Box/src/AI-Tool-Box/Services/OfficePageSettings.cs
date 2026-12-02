namespace AI_Tool_Box.Services;

/// <summary>设计尺寸不随窗口缩放变化；CSS px 按 96 DPI 转换为 Office 单位。</summary>
public sealed record OfficePageSettings(double WidthPx, double HeightPx, double MarginPx)
{
    /// <summary>默认宽屏幻灯片。</summary>
    public static OfficePageSettings Slide { get; } = new(960, 540, 30);
    /// <summary>A4 文档，四边 20mm。</summary>
    public static OfficePageSettings Document { get; } = new(210 * 96d / 25.4, 297 * 96d / 25.4, 20 * 96d / 25.4);
    /// <summary>CSS px → EMU。</summary>
    public static long Emu(double px) => checked((long)Math.Round(px * 9525d));
    /// <summary>CSS px → twip。</summary>
    public static int Twips(double px) => checked((int)Math.Round(px * 15d));
}
