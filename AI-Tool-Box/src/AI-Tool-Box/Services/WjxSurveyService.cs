using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>一道问卷题目（问卷星公开页面解析结果）。</summary>
public sealed class SurveyQuestion
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>single / multiple / text / textarea / dropdown / scale / matrix。</summary>
    public string Type { get; set; } = "single";
    public bool Required { get; set; }
    public List<string> Options { get; set; } = [];
    /// <summary>矩阵题的行标题；非矩阵题为空。</summary>
    public List<string> Rows { get; set; } = [];
    public int ScaleMin { get; set; } = 1;
    public int ScaleMax { get; set; } = 5;

    [JsonIgnore]
    public string TypeLabel => Type switch
    {
        "single" => "单选题",
        "multiple" => "多选题",
        "dropdown" => "下拉题",
        "scale" => "量表/评分",
        "matrix" => "矩阵题",
        "textarea" => "多行填空",
        _ => "填空题"
    };

    [JsonIgnore]
    public string OptionsPreview
    {
        get
        {
            if (Rows.Count > 0)
            {
                return $"矩阵行：{string.Join(" / ", Rows.Take(5))}" +
                       (Rows.Count > 5 ? $" … 共 {Rows.Count} 行" : "");
            }

            var text = string.Join(" / ", Options.Take(8));
            return Options.Count > 8 ? $"{text} … 共 {Options.Count} 项" : text;
        }
    }
}

/// <summary>问卷结构。</summary>
public sealed class SurveyDefinition
{
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public List<SurveyQuestion> Questions { get; set; } = [];
}

/// <summary>一个候选答案及其权重。</summary>
public sealed class AnswerWeight
{
    public string Text { get; set; } = "";
    public double Weight { get; set; }
    /// <summary>矩阵题的行标题；普通题为 null。</summary>
    public string? Row { get; set; }
}

/// <summary>一道题的权重分布。</summary>
public sealed class QuestionWeights
{
    public string QuestionId { get; set; } = "";
    public List<AnswerWeight> Answers { get; set; } = [];
}

/// <summary>整份问卷的权重分布（AI 一次性生成后缓存，不再逐份调用模型）。</summary>
public sealed class SurveyWeightProfile
{
    public string Summary { get; set; } = "";
    public List<QuestionWeights> Questions { get; set; } = [];
}

/// <summary>一份本地模拟答卷。</summary>
public sealed class SurveyResponse
{
    public int Index { get; set; }
    public Dictionary<string, string> Answers { get; set; } = new();
}

/// <summary>问卷星公开问卷导入 + AI 权重生成 + 本地模拟答卷。不会向问卷星提交任何数据。</summary>
public sealed class WjxSurveyService
{
    private static readonly HttpClient Http = CreateHttpClient();

    private readonly IAiQuickService _ai;
    private readonly ILogger _logger;

    static WjxSurveyService()
    {
        // 问卷星页面偶尔使用 GBK/GB18030；注册代码页编码提供器后按 meta charset 解码。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public WjxSurveyService(IAiQuickService ai, ILogger logger)
    {
        _ai = ai ?? throw new ArgumentNullException(nameof(ai));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>读取公开问卷页面并解析题目；只做 GET，不提交任何答卷。</summary>
    public async Task<SurveyDefinition> FetchAsync(string rawUrl, CancellationToken ct = default)
    {
        var url = NormalizeUrl(rawUrl);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
            "(KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        request.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var html = DecodeHtml(bytes, response.Content.Headers.ContentType?.CharSet);
        var survey = Parse(html, url);
        _logger.Information("问卷导入成功：{Title}，共 {Count} 题（{Url}）",
            survey.Title, survey.Questions.Count, url);
        return survey;
    }

    /// <summary>不调用 AI 的完全离线权重：选择题均匀分布，填空题使用本地通用答案。</summary>
    public SurveyWeightProfile BuildUniformProfile(SurveyDefinition survey)
    {
        var profile = new SurveyWeightProfile { Summary = "本地均匀权重（完全离线，未调用 AI）" };
        foreach (var q in survey.Questions)
        {
            profile.Questions.Add(BuildUniformQuestion(q));
        }
        return profile;
    }

    /// <summary>一次 AI 调用生成所有题目的候选答案与权重；随后本地采样，不再调用模型。</summary>
    public async Task<SurveyWeightProfile> GenerateWeightsWithAiAsync(
        SurveyDefinition survey, string persona, IProgress<string>? stream = null, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            title = survey.Title,
            questions = survey.Questions.Select(q => new
            {
                id = q.Id,
                title = q.Title,
                type = q.Type,
                options = q.Options.Take(40).ToArray(),
                rows = q.Rows.Take(40).ToArray(),
                scale = q.Type == "scale" ? new { min = q.ScaleMin, max = q.ScaleMax } : null
            })
        });

        const string instruction = """
你是问卷数据模拟助手。请根据用户给出的目标人群与填写要求，为问卷每一道题生成“可能被选择的答案及权重”，只输出 JSON，不要 Markdown 或解释。
规则：
1. single / dropdown / scale：每个选项一条答案，weight 总和为 1。
2. multiple：每个选项一条答案，weight 是 0~1 的选择概率。
3. text / textarea：生成 3~8 个符合目标人群的可能答案，weight 总和为 1。
4. matrix：每个 row 的每个 option 各生成一条答案，必须带 row 字段；同一 row 内 weight 总和为 1。
5. 不要编造不存在的选项；答案 text 必须来自 options（矩阵题来自 options，row 来自 rows）。
6. id 必须使用给定的题号，weight 必须是 0~1 的小数（不要写百分号）。
7. 输出格式：
{"summary":"一句话说明生成权重时的目标人群倾向","questions":[{"id":"题号","answers":[{"text":"选项或答案","weight":0.5,"row":null}]}]}
""";

        var content = string.IsNullOrWhiteSpace(persona)
            ? $"目标人群 / 填写要求：（未填写，按一般人群估计）\n\n问卷结构 JSON：\n{payload}"
            : $"目标人群 / 填写要求：{persona.Trim()}\n\n问卷结构 JSON：\n{payload}";

        var raw = await _ai.AskAsync(instruction, content, stream, ct);
        _logger.Information("AI 权重原始输出（{Chars} 字）：{Raw}", raw.Length, raw);
        var parsed = ParseAiProfile(raw);
        _logger.Information("AI 权重解析结果：{Count} 题", parsed?.Questions.Count ?? 0);
        return MergeWithFallback(survey, parsed);
    }

    /// <summary>按权重本地采样，生成指定数量的模拟答卷（不联网、不提交）。</summary>
    public List<SurveyResponse> Simulate(
        SurveyDefinition survey, SurveyWeightProfile profile, int count)
    {
        count = Math.Clamp(count, 1, 5000);
        var byQuestion = profile.Questions
            .GroupBy(q => q.QuestionId)
            .ToDictionary(g => g.Key, g => g.First().Answers);

        var list = new List<SurveyResponse>(count);
        for (var i = 0; i < count; i++)
        {
            var response = new SurveyResponse { Index = i + 1 };
            foreach (var q in survey.Questions)
            {
                if (!byQuestion.TryGetValue(q.Id, out var answers) || answers.Count == 0)
                {
                    continue;
                }

                response.Answers[q.Id] = q.Type switch
                {
                    "multiple" => PickMultiple(answers, q.Required),
                    "matrix" => PickMatrix(q, answers),
                    _ => PickOne(answers)
                };
            }
            list.Add(response);
        }
        return list;
    }

    /// <summary>导出 CSV 文本（本地文件）。</summary>
    public string ToCsv(SurveyDefinition survey, IReadOnlyList<SurveyResponse> responses)
    {
        var sb = new StringBuilder();
        sb.Append("序号");
        foreach (var q in survey.Questions)
        {
            sb.Append(',').Append(EscapeCsv($"{q.Id}. {q.Title}"));
        }
        sb.AppendLine();

        foreach (var r in responses)
        {
            sb.Append(r.Index.ToString(CultureInfo.InvariantCulture));
            foreach (var q in survey.Questions)
            {
                r.Answers.TryGetValue(q.Id, out var answer);
                sb.Append(',').Append(EscapeCsv(answer ?? string.Empty));
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>导出答卷 JSON 文本（本地文件）。</summary>
    public string ToResponsesJson(SurveyDefinition survey, IReadOnlyList<SurveyResponse> responses)
        => JsonSerializer.Serialize(new
        {
            survey = survey.Title,
            sourceUrl = survey.Url,
            generatedAt = DateTimeOffset.Now,
            samples = responses
        }, new JsonSerializerOptions { WriteIndented = true });

    /// <summary>导出权重 JSON 文本（本地文件）。</summary>
    public string ToWeightsJson(SurveyDefinition survey, SurveyWeightProfile profile)
        => JsonSerializer.Serialize(new
        {
            survey = survey.Title,
            sourceUrl = survey.Url,
            profile.Summary,
            questions = profile.Questions
        }, new JsonSerializerOptions { WriteIndented = true });

    /// <summary>生成用于界面预览的表格文本。</summary>
    public string BuildPreview(SurveyDefinition survey, IReadOnlyList<SurveyResponse> responses, int maxRows = 20)
    {
        var sb = new StringBuilder();
        sb.Append("#".PadRight(4));
        foreach (var q in survey.Questions)
        {
            sb.Append(TrimForPreview(q.Title, 14).PadRight(16));
        }
        sb.AppendLine();

        foreach (var r in responses.Take(maxRows))
        {
            sb.Append(r.Index.ToString(CultureInfo.InvariantCulture).PadRight(4));
            foreach (var q in survey.Questions)
            {
                r.Answers.TryGetValue(q.Id, out var answer);
                sb.Append(TrimForPreview(answer ?? "-", 14).PadRight(16));
            }
            sb.AppendLine();
        }

        if (responses.Count > maxRows)
        {
            sb.AppendLine($"… 其余 {responses.Count - maxRows} 份未显示（导出文件包含全部）");
        }
        return sb.ToString();
    }

    // ===== 解析 =====

    private static SurveyDefinition Parse(string html, string url)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var title = CleanText(doc.GetElementbyId("divTitle")?.InnerText)
                    ?? CleanText(doc.DocumentNode.SelectSingleNode("//div[contains(@class,'survey-title')]")?.InnerText)
                    ?? CleanText(doc.DocumentNode.SelectSingleNode("//title")?.InnerText)
                    ?? "未命名问卷";

        var nodes = doc.DocumentNode.SelectNodes("//div[contains(@class,'ui-field-contain')]")
                    ?? doc.DocumentNode.SelectNodes("//div[contains(@class,'div_question')]");

        var survey = new SurveyDefinition { Title = title, Url = url };
        if (nodes is null)
        {
            ThrowNoQuestions(html);
        }

        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var node in nodes!)
        {
            index++;
            var question = ParseQuestion(node, index);
            if (question is null)
            {
                continue;
            }

            if (!usedIds.Add(question.Id))
            {
                question.Id = $"{question.Id}_{index}";
                usedIds.Add(question.Id);
            }
            survey.Questions.Add(question);
        }

        if (survey.Questions.Count == 0)
        {
            ThrowNoQuestions(html);
        }
        return survey;
    }

    private static SurveyQuestion? ParseQuestion(HtmlNode node, int index)
    {
        var titleNode = node.SelectSingleNode(".//div[contains(@class,'topichtml')]")
                        ?? node.SelectSingleNode(".//div[contains(@class,'div_title_question')]")
                        ?? node.SelectSingleNode(".//div[contains(@class,'field-label')]");
        var title = CleanText(titleNode?.InnerText);
        if (string.IsNullOrWhiteSpace(title) || title is "页眉" or "分页")
        {
            return null;
        }

        var typeAttr = node.GetAttributeValue("type", "");
        var textarea = node.SelectSingleNode(".//textarea");
        var checkbox = node.SelectNodes(".//input[@type='checkbox']");
        var radio = node.SelectNodes(".//input[@type='radio']");
        var select = node.SelectSingleNode(".//select");
        var range = node.SelectSingleNode(".//input[@type='range']");
        var table = node.SelectSingleNode(".//table");
        var slider = node.SelectSingleNode(".//div[contains(@class,'ui-slider')]")
                     ?? node.SelectSingleNode(".//div[contains(@class,'ui-rating')]");

        var question = new SurveyQuestion
        {
            Id = ResolveQuestionId(node, index),
            Title = title,
            Required = node.GetAttributeValue("req", "0") == "1"
                       || node.SelectSingleNode(".//span[contains(@class,'req')]") is not null
                       || (node.GetAttributeValue("class", "").Contains("required", StringComparison.OrdinalIgnoreCase))
        };

        if (textarea is not null)
        {
            question.Type = "textarea";
            return question;
        }
        if (checkbox is not null && checkbox.Count > 0)
        {
            question.Type = "multiple";
            question.Options = ParseOptions(node, "checkbox");
            return question.Options.Count == 0 ? null : question;
        }
        if (select is not null)
        {
            question.Type = "dropdown";
            question.Options = ParseDropdownOptions(select);
            return question.Options.Count == 0 ? null : question;
        }
        if (range is not null || (slider is not null && radio is null))
        {
            question.Type = "scale";
            question.ScaleMin = ParseInt(range?.GetAttributeValue("min", "")) ?? 1;
            question.ScaleMax = ParseInt(range?.GetAttributeValue("max", "")) ?? 5;
            if (question.ScaleMax - question.ScaleMin > 20)
            {
                question.ScaleMax = question.ScaleMin + 10;
            }
            for (var i = question.ScaleMin; i <= question.ScaleMax; i++)
            {
                question.Options.Add(i.ToString(CultureInfo.InvariantCulture));
            }
            return question;
        }
        if (radio is not null && radio.Count > 0)
        {
            if (IsMatrix(node, table))
            {
                question.Type = "matrix";
                ParseMatrix(table!, question);
                return question.Rows.Count == 0 || question.Options.Count == 0 ? null : question;
            }

            question.Type = "single";
            question.Options = ParseOptions(node, "radio");
            return question.Options.Count == 0 ? null : question;
        }
        if (node.SelectSingleNode(".//input[@type='text' or @type='number' or @type='tel']") is not null)
        {
            question.Type = typeAttr == "2" ? "textarea" : "text";
            return question;
        }

        // 兜底：用 type 属性判断常见题型
        question.Type = typeAttr switch
        {
            "4" => "multiple",
            "5" => "dropdown",
            "6" => "matrix",
            "7" => "scale",
            _ => "text"
        };
        return question.Type is "multiple" or "dropdown" or "matrix" or "scale" ? null : question;
    }

    private static string ResolveQuestionId(HtmlNode node, int index)
    {
        var topic = node.GetAttributeValue("topic", "");
        if (!string.IsNullOrWhiteSpace(topic))
        {
            return topic.Trim();
        }
        var match = Regex.Match(node.GetAttributeValue("id", ""), @"\d+");
        return match.Success ? match.Value : index.ToString(CultureInfo.InvariantCulture);
    }

    private static List<string> ParseOptions(HtmlNode node, string inputType)
    {
        var result = new List<string>();
        var optionNodes = node.SelectNodes(
            $".//div[contains(@class,'ui-{inputType}')] | .//li[.//input[@type='{inputType}']]");
        if (optionNodes is not null)
        {
            foreach (var option in optionNodes)
            {
                var label = option.SelectSingleNode(".//div[contains(@class,'label')]")
                            ?? option.SelectSingleNode(".//label");
                var text = CleanText(label?.InnerText ?? option.InnerText);
                AddOption(result, text);
            }
        }

        if (result.Count == 0)
        {
            var inputs = node.SelectNodes($".//input[@type='{inputType}']");
            if (inputs is not null)
            {
                foreach (var input in inputs)
                {
                    var text = CleanText(input.ParentNode?.InnerText);
                    AddOption(result, text);
                }
            }
        }
        return result;
    }

    private static List<string> ParseDropdownOptions(HtmlNode select)
    {
        var result = new List<string>();
        var options = select.SelectNodes(".//option");
        if (options is null)
        {
            return result;
        }
        foreach (var option in options)
        {
            var text = CleanText(option.InnerText);
            if (string.IsNullOrWhiteSpace(text) || text is "请选择" or "请选择...")
            {
                continue;
            }
            AddOption(result, text);
        }
        return result;
    }

    private static void AddOption(List<string> result, string text)
    {
        text = text.Trim().TrimEnd('*', '＊').Trim();
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200)
        {
            return;
        }
        if (!result.Contains(text, StringComparer.Ordinal))
        {
            result.Add(text);
        }
    }

    private static bool IsMatrix(HtmlNode node, HtmlNode? table)
    {
        if (table is null)
        {
            return false;
        }
        var rows = table.SelectNodes(".//tr");
        if (rows is null || rows.Count < 2)
        {
            return false;
        }
        var header = rows[0].SelectNodes("./th|./td");
        return header is not null && header.Count >= 3; // 行标题 + 至少两列
    }

    private static void ParseMatrix(HtmlNode table, SurveyQuestion question)
    {
        var rows = table.SelectNodes(".//tr");
        if (rows is null || rows.Count < 2)
        {
            return;
        }

        var header = rows[0].SelectNodes("./th|./td");
        if (header is not null)
        {
            foreach (var cell in header.Skip(1))
            {
                var text = CleanText(cell.InnerText);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    question.Options.Add(text);
                }
            }
        }

        foreach (var row in rows.Skip(1))
        {
            var cells = row.SelectNodes("./td|./th");
            if (cells is null || cells.Count == 0)
            {
                continue;
            }
            var rowName = CleanText(cells[0].InnerText);
            if (string.IsNullOrWhiteSpace(rowName))
            {
                continue;
            }
            question.Rows.Add(rowName);

            if (question.Options.Count == 0)
            {
                foreach (var cell in cells.Skip(1))
                {
                    var text = CleanText(cell.InnerText);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        question.Options.Add(text);
                    }
                }
            }
        }
    }

    private static void ThrowNoQuestions(string html)
    {
        if (html.Contains("jqmobo", StringComparison.OrdinalIgnoreCase)
            || html.Contains("joinnew", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "这个链接是移动版页面，题目由脚本动态加载。请使用电脑版问卷链接（通常以 /vm/ 或 /jq/ 开头）后重试。");
        }
        throw new InvalidOperationException(
            "没有在页面中找到题目。可能问卷已关闭、需要登录，或链接不是问卷星公开问卷。");
    }

    // ===== 权重合并 =====

    private static SurveyWeightProfile MergeWithFallback(
        SurveyDefinition survey, SurveyWeightProfile? profile)
    {
        var fallback = new SurveyWeightProfile { Summary = "本地均匀权重（AI 未覆盖的题目使用）" };
        foreach (var q in survey.Questions)
        {
            fallback.Questions.Add(BuildUniformQuestion(q));
        }

        if (profile is null || profile.Questions.Count == 0)
        {
            return fallback;
        }

        var result = new SurveyWeightProfile
        {
            Summary = string.IsNullOrWhiteSpace(profile.Summary) ? "AI 生成权重" : profile.Summary
        };

        for (var i = 0; i < survey.Questions.Count; i++)
        {
            var q = survey.Questions[i];
            var given = profile.Questions.FirstOrDefault(x => x.QuestionId == q.Id);
            if (given is null && profile.Questions.Count == survey.Questions.Count)
            {
                // 兼容模型把 id 写成“第1题/1.”等：题量一致时按题目顺序兜底
                given = profile.Questions[i];
            }
            var normalized = given is null ? null : NormalizeQuestion(q, given.Answers);
            result.Questions.Add(normalized ?? fallback.Questions.First(x => x.QuestionId == q.Id));
        }
        return result;
    }

    private static QuestionWeights? NormalizeQuestion(SurveyQuestion q, List<AnswerWeight> answers)
    {
        if (answers.Count == 0)
        {
            return null;
        }

        if (q.Type == "matrix")
        {
            var result = new List<AnswerWeight>();
            foreach (var row in q.Rows)
            {
                var rowAnswers = new List<AnswerWeight>();
                foreach (var a in answers)
                {
                    if (!string.Equals(MatchOption(q.Rows, a.Row), row, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    var option = MatchOption(q.Options, a.Text);
                    if (option is null || rowAnswers.Any(x => x.Text == option))
                    {
                        continue;
                    }
                    rowAnswers.Add(new AnswerWeight { Text = option, Row = row, Weight = Math.Max(0, a.Weight) });
                }

                if (rowAnswers.Count == 0)
                {
                    foreach (var option in q.Options)
                    {
                        result.Add(new AnswerWeight
                        {
                            Text = option,
                            Row = row,
                            Weight = 1.0 / q.Options.Count
                        });
                    }
                }
                else
                {
                    var total = rowAnswers.Sum(a => a.Weight);
                    foreach (var a in rowAnswers)
                    {
                        a.Weight = total <= 0 ? 1.0 / rowAnswers.Count : a.Weight / total;
                        result.Add(a);
                    }
                }
            }
            return result.Count == 0 ? null : new QuestionWeights { QuestionId = q.Id, Answers = result };
        }

        if (q.Type is "text" or "textarea")
        {
            var list = answers
                .Where(a => !string.IsNullOrWhiteSpace(a.Text))
                .Select(a => new AnswerWeight { Text = a.Text.Trim(), Weight = Math.Max(0, a.Weight) })
                .ToList();
            if (list.Count == 0)
            {
                return null;
            }
            var total = list.Sum(a => a.Weight);
            foreach (var a in list)
            {
                a.Weight = total <= 0 ? 1.0 / list.Count : a.Weight / total;
            }
            return new QuestionWeights { QuestionId = q.Id, Answers = list };
        }

        var filtered = new List<AnswerWeight>();
        foreach (var a in answers)
        {
            var option = MatchOption(q.Options, a.Text);
            if (option is null || filtered.Any(x => x.Text == option))
            {
                continue;
            }
            filtered.Add(new AnswerWeight { Text = option, Weight = Math.Max(0, a.Weight) });
        }
        if (filtered.Count == 0)
        {
            return null;
        }

        if (q.Type == "multiple")
        {
            // 兼容模型用百分数（如 40）表示多选概率
            if (filtered.Any(a => a.Weight > 1))
            {
                foreach (var a in filtered)
                {
                    a.Weight /= 100.0;
                }
            }
            foreach (var a in filtered)
            {
                a.Weight = Math.Clamp(a.Weight, 0, 1);
            }
            if (filtered.All(a => a.Weight <= 0))
            {
                foreach (var a in filtered)
                {
                    a.Weight = 0.5;
                }
            }
            return new QuestionWeights { QuestionId = q.Id, Answers = filtered };
        }

        var sum = filtered.Sum(a => a.Weight);
        foreach (var a in filtered)
        {
            a.Weight = sum <= 0 ? 1.0 / filtered.Count : a.Weight / sum;
        }
        return new QuestionWeights { QuestionId = q.Id, Answers = filtered };
    }

    private static QuestionWeights BuildUniformQuestion(SurveyQuestion q)
    {
        var weights = new List<AnswerWeight>();

        if (q.Type == "matrix")
        {
            foreach (var row in q.Rows)
            {
                foreach (var option in q.Options)
                {
                    weights.Add(new AnswerWeight
                    {
                        Text = option,
                        Row = row,
                        Weight = 1.0 / Math.Max(1, q.Options.Count)
                    });
                }
            }
        }
        else if (q.Type is "text" or "textarea")
        {
            var candidates = GuessTextAnswers(q.Title);
            for (var i = 0; i < candidates.Count; i++)
            {
                weights.Add(new AnswerWeight
                {
                    Text = candidates[i],
                    Weight = i switch { 0 => 0.5, 1 => 0.3, _ => 0.2 }
                });
            }
            var total = weights.Sum(a => a.Weight);
            foreach (var a in weights)
            {
                a.Weight /= total;
            }
        }
        else if (q.Options.Count > 0)
        {
            var weight = q.Type == "multiple" ? 0.5 : 1.0 / q.Options.Count;
            foreach (var option in q.Options)
            {
                weights.Add(new AnswerWeight { Text = option, Weight = weight });
            }
        }

        if (weights.Count == 0)
        {
            weights.Add(new AnswerWeight { Text = "（无选项）", Weight = 1 });
        }

        return new QuestionWeights { QuestionId = q.Id, Answers = weights };
    }

    private static List<string> GuessTextAnswers(string title)
    {
        if (title.Contains("姓名")) return ["张三", "李四", "王五"];
        if (title.Contains("年龄")) return ["18", "25", "35"];
        if (title.Contains("手机") || title.Contains("电话")) return ["13800000000", "13900000000", "13700000000"];
        if (title.Contains("邮箱") || title.Contains("E-mail", StringComparison.OrdinalIgnoreCase)) return ["example@example.com", "test@example.com"];
        if (title.Contains("QQ")) return ["100000000", "200000000"];
        if (title.Contains("学号")) return ["20260001", "20260002", "20260003"];
        if (title.Contains("学校") || title.Contains("大学")) return ["示例大学", "某某大学"];
        if (title.Contains("专业")) return ["计算机科学与技术", "工商管理", "汉语言文学"];
        if (title.Contains("职业")) return ["学生", "职员", "自由职业"];
        if (title.Contains("收入")) return ["3000", "5000", "8000"];
        if (title.Contains("城市") || title.Contains("地区")) return ["北京", "上海", "广州"];
        return ["一般", "满意", "无"];
    }

    // 兼容不同模型输出的 JSON 键名（大小写、中英文、id 为数字或字符串、weight 为 "25%" 等）
    private static readonly string[] IdKeys = ["id", "questionId", "question_id", "qid", "题号", "编号"];
    private static readonly string[] AnswersKeys = ["answers", "options", "weights", "答案", "选项"];
    private static readonly string[] TextKeys = ["text", "answer", "option", "content", "value", "答案", "选项", "内容"];
    private static readonly string[] WeightKeys = ["weight", "probability", "prob", "p", "w", "权重", "概率"];
    private static readonly string[] RowKeys = ["row", "rowTitle", "row_title", "rowName", "行", "子项"];
    private static readonly string[] SummaryKeys = ["summary", "说明", "概述"];

    /// <summary>
    /// 容错解析 AI 返回的权重 JSON：不依赖固定字段名/类型，避免模型把 id 写成数字、
    /// 把 weight 写成 "25%" 或把答案写成 {选项:权重} 时整份解析失败而回退成均匀权重。
    /// </summary>
    private static SurveyWeightProfile? ParseAiProfile(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstLine = text.IndexOf('\n');
            if (firstLine >= 0)
            {
                text = text[(firstLine + 1)..];
            }
            var fence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (fence >= 0)
            {
                text = text[..fence];
            }
        }

        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            throw new InvalidOperationException("AI 没有返回可解析的 JSON，请重试或改用本地均匀权重。");
        }

        using var doc = JsonDocument.Parse(text[start..(end + 1)]);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("AI 返回的 JSON 根节点不是对象。");
        }

        var profile = new SurveyWeightProfile();
        if (TryGetProperty(root, out var summaryEl, SummaryKeys))
        {
            profile.Summary = ElementToText(summaryEl) ?? "";
        }
        if (string.IsNullOrWhiteSpace(profile.Summary))
        {
            profile.Summary = "AI 生成权重";
        }

        if (TryGetProperty(root, out var questionsEl, "questions", "data", "题目", "答案"))
        {
            if (questionsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in questionsEl.EnumerateArray())
                {
                    AddQuestionFromElement(item, profile);
                }
            }
            else if (questionsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in questionsEl.EnumerateObject())
                {
                    AddQuestionFromKeyValue(prop.Name, prop.Value, profile);
                }
            }
        }
        else
        {
            // 模型直接以题号为键：{"1":[...],"2":[...]}
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                {
                    AddQuestionFromKeyValue(prop.Name, prop.Value, profile);
                }
            }
        }

        return profile.Questions.Count == 0 ? null : profile;
    }

    private static void AddQuestionFromElement(JsonElement item, SurveyWeightProfile profile)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        if (!TryGetProperty(item, out var idEl, IdKeys))
        {
            return;
        }
        var id = ElementToText(idEl);
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }
        if (TryGetProperty(item, out var answersEl, AnswersKeys))
        {
            AddAnswers(id.Trim(), answersEl, profile);
        }
    }

    private static void AddQuestionFromKeyValue(string id, JsonElement value, SurveyWeightProfile profile)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            AddAnswers(id.Trim(), value, profile);
            return;
        }
        if (value.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        if (TryGetProperty(value, out var answersEl, AnswersKeys))
        {
            AddAnswers(id.Trim(), answersEl, profile);
            return;
        }
        // {"1":{"选项A":0.4,"选项B":0.6}} 形式：对象本身即 选项→权重
        AddAnswers(id.Trim(), value, profile);
    }

    private static void AddAnswers(string id, JsonElement answersEl, SurveyWeightProfile profile)
    {
        var qw = new QuestionWeights { QuestionId = id };

        if (answersEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in answersEl.EnumerateArray())
            {
                if (a.ValueKind == JsonValueKind.Object)
                {
                    var text = TryGetProperty(a, out var t, TextKeys) ? ElementToText(t) : null;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        continue;
                    }
                    var weight = TryGetProperty(a, out var w, WeightKeys) ? ElementToDouble(w) : 0;
                    var row = TryGetProperty(a, out var r, RowKeys) ? ElementToText(r) : null;
                    qw.Answers.Add(new AnswerWeight
                    {
                        Text = text!.Trim(),
                        Weight = weight,
                        Row = string.IsNullOrWhiteSpace(row) ? null : row!.Trim()
                    });
                }
                else
                {
                    var text = ElementToText(a);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        qw.Answers.Add(new AnswerWeight { Text = text!.Trim(), Weight = 0 });
                    }
                }
            }
        }
        else if (answersEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in answersEl.EnumerateObject())
            {
                if (prop.Value.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                {
                    qw.Answers.Add(new AnswerWeight { Text = prop.Name.Trim(), Weight = ElementToDouble(prop.Value) });
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    var text = TryGetProperty(prop.Value, out var t, TextKeys) ? ElementToText(t) : prop.Name;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        continue;
                    }
                    var weight = TryGetProperty(prop.Value, out var w, WeightKeys) ? ElementToDouble(w) : 0;
                    var row = TryGetProperty(prop.Value, out var r, RowKeys) ? ElementToText(r) : null;
                    qw.Answers.Add(new AnswerWeight
                    {
                        Text = text!.Trim(),
                        Weight = weight,
                        Row = string.IsNullOrWhiteSpace(row) ? null : row!.Trim()
                    });
                }
            }
        }

        if (qw.Answers.Count > 0)
        {
            profile.Questions.Add(qw);
        }
    }

    private static bool TryGetProperty(JsonElement element, out JsonElement value, params string[] names)
    {
        foreach (var prop in element.EnumerateObject())
        {
            if (names.Any(n => string.Equals(prop.Name, n, StringComparison.OrdinalIgnoreCase)))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? ElementToText(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.GetRawText(),
        JsonValueKind.True => "true",
        _ => null
    };

    private static double ElementToDouble(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var number))
        {
            return number;
        }
        if (element.ValueKind == JsonValueKind.String)
        {
            var text = (element.GetString() ?? "").Trim();
            var isPercent = text.EndsWith('%');
            text = text.TrimEnd('%').Trim();
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return isPercent ? parsed / 100.0 : parsed;
            }
        }
        return 0;
    }

    // ===== 本地采样 =====

    private static string PickOne(List<AnswerWeight> answers)
    {
        var total = answers.Sum(a => Math.Max(0, a.Weight));
        if (total <= 0)
        {
            return answers[Random.Shared.Next(answers.Count)].Text;
        }

        var roll = Random.Shared.NextDouble() * total;
        foreach (var answer in answers)
        {
            roll -= Math.Max(0, answer.Weight);
            if (roll <= 0)
            {
                return answer.Text;
            }
        }
        return answers[^1].Text;
    }

    private static string PickMultiple(List<AnswerWeight> answers, bool required)
    {
        var selected = answers
            .Where(a => Random.Shared.NextDouble() < Math.Clamp(a.Weight, 0, 1))
            .Select(a => a.Text)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (selected.Count == 0 && required && answers.Count > 0)
        {
            selected.Add(PickOne(answers));
        }
        return string.Join("、", selected);
    }

    private static string PickMatrix(SurveyQuestion question, List<AnswerWeight> answers)
    {
        var parts = new List<string>();
        foreach (var row in question.Rows)
        {
            var rowAnswers = answers
                .Where(a => string.Equals(a.Row ?? "", row, StringComparison.Ordinal))
                .ToList();
            if (rowAnswers.Count > 0)
            {
                parts.Add($"{row}: {PickOne(rowAnswers)}");
            }
        }
        return string.Join("；", parts);
    }

    // ===== 工具 =====

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
                                    | DecompressionMethods.Brotli,
            AllowAutoRedirect = true
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(40) };
    }

    private static string NormalizeUrl(string raw)
    {
        raw = (raw ?? "").Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidOperationException("请输入问卷星链接。");
        }
        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            raw = "https://" + raw;
        }
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("链接格式不正确。");
        }

        var host = uri.Host.ToLowerInvariant();
        var allowed = new[] { "wjx.cn", "wjx.top", "wjx.com", "sojump.com" };
        if (!allowed.Any(d => host == d || host.EndsWith("." + d, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("仅支持问卷星（wjx.cn / wjx.top）的公开问卷链接。");
        }

        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            uri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
        }
        return uri.ToString();
    }

    private static string DecodeHtml(byte[] bytes, string? charset)
    {
        try
        {
            var encoding = !string.IsNullOrWhiteSpace(charset)
                ? Encoding.GetEncoding(charset.Trim('"'))
                : Encoding.UTF8;
            return encoding.GetString(bytes);
        }
        catch
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }

    /// <summary>把 AI 返回的答案/行名匹配到问卷里的真实选项（容忍 A. 前缀、空格、全半角差异）。</summary>
    private static string? MatchOption(IReadOnlyList<string> options, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var raw = text.Trim();
        foreach (var option in options)
        {
            if (string.Equals(option, raw, StringComparison.Ordinal))
            {
                return option;
            }
        }

        var normalized = NormalizeOption(raw);
        foreach (var option in options)
        {
            if (string.Equals(NormalizeOption(option), normalized, StringComparison.Ordinal))
            {
                return option;
            }
        }

        // 包含匹配：AI 偶尔会写“选项A（描述）”或省略括号内说明
        foreach (var option in options)
        {
            var no = NormalizeOption(option);
            if (no.Length >= 2 && normalized.Length >= 2
                && (normalized.Contains(no, StringComparison.Ordinal) || no.Contains(normalized, StringComparison.Ordinal)))
            {
                return option;
            }
        }
        return null;
    }

    private static string NormalizeOption(string text)
    {
        text = text.Trim();
        // 去掉“A.”“A、”“(A)”等字母前缀；不剥数字前缀，避免误伤“1.5 小时”这类内容
        text = Regex.Replace(text, @"^\s*[A-Za-z][\.\、\)）:：]\s*", "");
        text = Regex.Replace(text, @"^\s*[\(（][A-Za-z]{1,3}[\)）]\s*", "");
        text = Regex.Replace(text, @"\s+", "");
        return text.Trim().ToLowerInvariant();
    }

    private static string CleanText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }
        text = HtmlEntity.DeEntitize(text);
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.TrimStart('*', '＊', ' ').Trim();
    }

    private static int? ParseInt(string? text)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static string EscapeCsv(string value)
    {
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
        {
            return '"' + value.Replace("\"", "\"\"") + '"';
        }
        return value;
    }

    private static string TrimForPreview(string value, int length)
        => value.Length <= length ? value : value[..length] + "…";
}
