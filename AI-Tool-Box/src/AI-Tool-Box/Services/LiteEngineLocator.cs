using System.IO;

namespace AI_Tool_Box.Services;

/// <summary>LiteParse2.0（lit.exe）引擎目录定位：供 OCR 服务与 PDF 命令行服务共用。</summary>
internal static class LiteEngineLocator
{
    /// <summary>按 ① 应用自带 Assets\LiteParse（发布/构建时从仓库 LiteParse2.0 复制）
    /// → ② 应用根目录 LiteParse2.0（便携放置）→ ③ 应用上级目录 LiteParse2.0（开发运行兜底）顺序探测含 lit.exe 的目录。</summary>
    public static string Resolve()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Assets", "LiteParse"),
            Path.Combine(AppContext.BaseDirectory, "LiteParse2.0"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "LiteParse2.0")),
        };
        foreach (var dir in candidates)
        {
            try
            {
                if (File.Exists(Path.Combine(dir, "lit.exe"))) return dir;
            }
            catch
            {
                // 路径非法/无权限 → 尝试下一个候选
            }
        }
        return candidates[0];
    }
}
