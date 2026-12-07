using System.Text.Json;
using AI_Tool_Box.Models;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>右侧栏 AI 辅助设置服务契约（档案列表持久化；API-Key 由 IApiKeyService 以 assist:{Id} 名存 DPAPI）。</summary>
public interface IAiAssistSettingsService
{
    /// <summary>当前设置（含提供商档案）。</summary>
    AiAssistSettings Settings { get; }

    /// <summary>写入磁盘。</summary>
    void Save();
}

/// <summary>右侧栏 AI 辅助设置服务：持久化到 %LOCALAPPDATA%\AI-Tool-Box\ai_assist_settings.json。</summary>
public sealed class AiAssistSettingsService : IAiAssistSettingsService
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AI-Tool-Box", "ai_assist_settings.json");

    /// <summary>当前配置版本：2 = 2026-12 厂商与模型预置。</summary>
    private const int CurrentSettingsVersion = 2;

    private readonly ILogger _logger;

    /// <summary>当前设置（构造时从磁盘加载，失败则用默认档案）。</summary>
    public AiAssistSettings Settings { get; private set; }

    /// <summary>初始化并加载设置。</summary>
    public AiAssistSettingsService(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Settings = Load();
        // 后台纠正本地免鉴权档案里的“伪模型名”（旧版本预填的 qwen3:8b 之类），避免各页面发出不存在的模型
        _ = HealLocalModelsAsync();
    }

    /// <summary>
    /// 从本机读取实际可用模型（回环地址直接枚举本地 GGUF，远端免鉴权服务走 /api/tags）；
    /// 档案里记录的模型不存在时改用第一个真实模型。本机无模型则保持原值不动。
    /// </summary>
    private async Task HealLocalModelsAsync()
    {
        var changed = BackfillProfileModels();
        changed |= RebrandLegacyProfiles();
        changed |= RefreshOutdatedPresetModels();
        foreach (var profile in Settings.Profiles.Where(p => p.NoKeyRequired))
        {
            var models = OllamaService.IsLoopbackEndpoint(profile.BaseUrl)
                ? LocalModelCatalog.EnumerateModelNames()
                : (IReadOnlyList<string>)await OllamaService.ListModelsAtAsync(profile.BaseUrl);
            if (models.Count == 0) continue;
            if (models.Contains(profile.DefaultModel ?? string.Empty)) continue;

            profile.DefaultModel = models[0];
            changed = true;
            _logger.Information("本地模型自动校正：{Profile} → {Model}（本机可用 {Count} 个）",
                profile.DisplayName, models[0], models.Count);
        }
        if (changed) Save();
    }

    /// <summary>旧版本档案只记录了 DefaultModel：按基地址从预置表补齐 Models，供各页选择器显示。</summary>
    private bool BackfillProfileModels()
    {
        var changed = false;
        foreach (var p in Settings.Profiles)
        {
            if (p.Models.Count > 0 || p.NoKeyRequired) continue;
            var preset = AiProviderPresets.All.FirstOrDefault(x =>
                !x.NoKeyRequired &&
                string.Equals(x.BaseUrl.TrimEnd('/'), (p.BaseUrl ?? string.Empty).TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase));
            if (preset is null || preset.Models.Count == 0) continue;
            p.Models.AddRange(preset.Models);
            changed = true;
        }
        return changed;
    }

    /// <summary>一次性升级旧版预置模型列表（例如 deepseek-chat / glm-4.5 / gpt-4o）。
    /// 只在 SettingsVersion &lt; 2 时执行，避免覆盖用户之后的自定义模型。</summary>
    private bool RefreshOutdatedPresetModels()
    {
        if (Settings.SettingsVersion >= CurrentSettingsVersion)
        {
            return false;
        }

        foreach (var p in Settings.Profiles.Where(p => !p.NoKeyRequired))
        {
            var preset = AiProviderPresets.All.FirstOrDefault(x =>
                !x.NoKeyRequired &&
                string.Equals(x.BaseUrl.TrimEnd('/'), (p.BaseUrl ?? string.Empty).TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase));
            if (preset is null || preset.Models.Count == 0)
            {
                continue;
            }

            p.Models.Clear();
            p.Models.AddRange(preset.Models);
            if (!p.Models.Contains(p.DefaultModel ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                p.DefaultModel = preset.Models[0];
            }

            _logger.Information("AI 预置模型已升级：{Profile} → {Models}",
                p.DisplayName, string.Join(", ", p.Models));
        }

        Settings.SettingsVersion = CurrentSettingsVersion;
        return true;
    }

    /// <summary>旧版本把本地档案命名为“本地 Ollama（免鉴权）”，现已改为“本地 AI 推理（免鉴权）”。</summary>
    private bool RebrandLegacyProfiles()
    {
        var changed = false;
        foreach (var p in Settings.Profiles.Where(p => p.NoKeyRequired))
        {
            if (!p.DisplayName.Contains("本地 Ollama", StringComparison.Ordinal)) continue;
            p.DisplayName = "本地 AI 推理（免鉴权）";
            changed = true;
        }
        return changed;
    }

    private AiAssistSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var s = JsonSerializer.Deserialize<AiAssistSettings>(json);
                if (s is not null && s.Profiles.Count > 0)
                {
                    if (string.IsNullOrEmpty(s.SelectedProfileId) || s.Profiles.All(p => p.Id != s.SelectedProfileId))
                    {
                        s.SelectedProfileId = s.Profiles[0].Id;
                    }
                    _logger.Information("右侧栏AI辅助设置已加载：{Count} 个提供商档案", s.Profiles.Count);
                    return s;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "右侧栏AI辅助设置加载失败，使用默认配置");
        }

        var def = new AiAssistSettings { SelectedProfileId = "", SettingsVersion = CurrentSettingsVersion };
        def.SelectedProfileId = def.Profiles[0].Id;
        return def;
    }

    /// <summary>写入磁盘（原子替换）。</summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, overwrite: true);
            _logger.Information("右侧栏AI辅助设置已保存：{File}", FilePath);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "右侧栏AI辅助设置保存失败");
            throw;
        }
    }
}
