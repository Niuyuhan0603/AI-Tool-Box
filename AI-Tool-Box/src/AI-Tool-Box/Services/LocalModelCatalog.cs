using System.Text.Json;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>GGUF/旧 Ollama 模型目录；目录扫描不等于运行时加载成功。</summary>
internal static class LocalModelCatalog
{
    private static string? _root;
    internal static string ModelsRoot => _root ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI-Tool-Box", "models");

    internal static void SetModelRoot(string? root) => _root = string.IsNullOrWhiteSpace(root) ? null : root.Trim();

    internal static List<(string Name, string Path)> EnumerateModelFiles()
    {
        var result = new List<(string Name, string Path)>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var root = ModelsRoot;
        var manifests = Path.Combine(root, "manifests");
        if (Directory.Exists(manifests))
        {
            foreach (var file in Scan(manifests, "*"))
            {
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(file));
                    var relative = Path.GetRelativePath(manifests, file).Split(Path.DirectorySeparatorChar);
                    if (relative.Length < 2 || !json.RootElement.TryGetProperty("layers", out var layers)) continue;
                    foreach (var layer in layers.EnumerateArray())
                    {
                        if (!layer.TryGetProperty("mediaType", out var type)
                            || !string.Equals(type.GetString(), "application/vnd.ollama.image.model", StringComparison.Ordinal)) continue;
                        var digest = layer.GetProperty("digest").GetString();
                        if (digest is null || !System.Text.RegularExpressions.Regex.IsMatch(digest, "^sha256:[a-fA-F0-9]{64}$")) continue;
                        var path = Path.Combine(root, "blobs", digest.Replace(':', '-'));
                        var name = relative[^2] + ":" + relative[^1];
                        if (relative.Length >= 4 && relative[^3] != "library") name = relative[^3] + "/" + name;
                        Add(name, path);
                    }
                }
                catch (Exception ex) { Log.Warning(ex, "读取模型 manifest 失败：{File}", file); }
            }
        }
        foreach (var directory in new[] { root, Path.Combine(AppContext.BaseDirectory, "Assets", "models") })
        {
            foreach (var path in Scan(directory, "*.gguf")) Add(Path.GetFileNameWithoutExtension(path), path);
        }
        return result;

        void Add(string name, string path)
        {
            if (!File.Exists(path) || paths.Contains(path)) return;
            var info = GgufInspector.Inspect(path);
            if (info.IsProjector) return;
            if (!names.Add(name)) name = Path.GetRelativePath(root, path);
            paths.Add(path);
            result.Add((name, path));
        }
    }

    internal static List<string> EnumerateModelNames() => EnumerateModelFiles().Select(m => m.Name).ToList();

    internal static string ResolveModelPath(string model)
    {
        if (File.Exists(model))
        {
            if (GgufInspector.Inspect(model).IsProjector) throw new InvalidOperationException("mmproj 是视觉投影，不能作为主模型加载。");
            return Path.GetFullPath(model);
        }
        var matches = EnumerateModelFiles().Where(m => string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Name, model + ":latest", StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0].Path
            : throw new FileNotFoundException($"未找到唯一模型「{model}」（目录：{ModelsRoot}），请重新扫描并选择，不会自动替换为其他模型。");
    }

    internal static string? FindProjector(string modelPath)
    {
        var directory = Path.GetDirectoryName(modelPath);
        if (directory is null) return null;
        var matches = Scan(directory, "*.gguf").Where(p => Path.GetDirectoryName(p) == directory
            && GgufInspector.Inspect(p).IsProjector).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static IEnumerable<string> Scan(string root, string pattern)
    {
        try
        {
            return Directory.Exists(root) ? Directory.EnumerateFiles(root, pattern,
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint }).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray()
                : Array.Empty<string>();
        }
        catch (Exception ex) { Log.Warning(ex, "扫描模型目录失败：{Root}", root); return Array.Empty<string>(); }
    }
}
