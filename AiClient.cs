using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FolderHintOverlay;

public sealed record FolderProfile(
    string FolderName,
    string FullPath,
    int FileCount,
    int SubDirCount,
    long TotalBytes,
    DateTime? LatestWriteTime,
    DateTime? EarliestWriteTime,
    List<string> TopSubDirs,
    List<string> SampleFiles,
    List<string> DetectedAppsOrGames,
    Dictionary<string, int> ExtensionCounts,
    List<string> Snippets,
    string LocalSummaryFallback);

public sealed record AiTestResult(bool Success, string Message, long LatencyMs);
public sealed record ModelFetchResult(bool Success, List<string> Models, long LatencyMs, string Message);

public sealed partial class AiClient
{
    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(60)
    };

    public async Task<ModelFetchResult> FetchModelsAsync(string baseUrl, string apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return new ModelFetchResult(false, [], 0, "请先填写接口地址 (Base URL)");

        string endpoint = baseUrl.Trim().TrimEnd('/');
        if (endpoint.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            endpoint = endpoint[..^"/chat/completions".Length];
        endpoint += "/models";

        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using var resp = await SharedHttp.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
                return new ModelFetchResult(false, [], sw.ElapsedMilliseconds, $"HTTP {(int)resp.StatusCode}：连接失败");

            var models = new List<string>();
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("data", out var dataElem) && dataElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dataElem.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out var idProp))
                    {
                        var id = idProp.GetString();
                        if (!string.IsNullOrWhiteSpace(id))
                            models.Add(id);
                    }
                }
            }

            if (models.Count == 0)
                return new ModelFetchResult(true, models, sw.ElapsedMilliseconds, $"连接成功 ({sw.ElapsedMilliseconds}ms)，但未返回模型列表");

            return new ModelFetchResult(
                true,
                models,
                sw.ElapsedMilliseconds,
                $"连接成功 ({sw.ElapsedMilliseconds}ms)，检测到 {models.Count} 个模型，已自动填入第一个");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ModelFetchResult(false, [], sw.ElapsedMilliseconds, $"连接失败：{ex.Message}");
        }
    }

    public async Task<AiTestResult> TestConnectionAsync(bool isCloud, AppSettings settings, CancellationToken ct = default)
    {
        var (baseUrl, model, apiKey) = ResolveEndpoint(isCloud, settings);
        if (string.IsNullOrWhiteSpace(baseUrl))
            return new AiTestResult(false, "请先填写 API 地址。", 0);

        if (isCloud && string.IsNullOrWhiteSpace(apiKey))
            return new AiTestResult(false, "云端 AI 需要填写 API Key。", 0);

        // Auto-discover model ID for local endpoints if left empty
        if (!isCloud && string.IsNullOrWhiteSpace(model))
        {
            var fetched = await FetchModelsAsync(baseUrl, apiKey, ct);
            if (fetched.Success && fetched.Models.Count > 0)
                model = fetched.Models[0];
            else
                return new AiTestResult(false, "未填写模型 ID，且自动拉取失败：" + fetched.Message, fetched.LatencyMs);
        }

        if (string.IsNullOrWhiteSpace(model))
            return new AiTestResult(false, "请填写模型名称。", 0);

        var sw = Stopwatch.StartNew();
        try
        {
            string reply = await SendChatCompletionAsync(
                baseUrl,
                model,
                apiKey,
                "你是Windows文件夹命名解释助手。直接输出：[标签类型] 一句话中文说明（8~22字）。标签类型只能是 [NORMAL] [CACHE] [PERSONAL] [APP] [SYSTEM]。",
                "文件夹名: SteamLibrary，包含子目录 steamapps、common，体积 120GB。请一句话解释用途。",
                isCloud,
                settings.DisableAiThinking,
                ct);

            sw.Stop();
            var parsed = ParseTaggedReply(reply.Trim());
            string display = string.IsNullOrWhiteSpace(parsed.Summary) ? "(模型返回空正文，请尝试关闭思考链)" : parsed.Summary;
            return new AiTestResult(!string.IsNullOrWhiteSpace(parsed.Summary), $"推理成功！示例：{display}", sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new AiTestResult(false, $"连接失败：{ex.Message}", sw.ElapsedMilliseconds);
        }
    }

    public async Task<(string Summary, HintTone Tone)?> ExplainFolderAsync(
        FolderProfile profile,
        AppSettings settings,
        bool isCloud,
        CancellationToken ct = default)
    {
        var (baseUrl, model, apiKey) = ResolveEndpoint(isCloud, settings);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model))
            return null;
        if (isCloud && string.IsNullOrWhiteSpace(apiKey))
            return null;

        string systemPrompt = BuildSystemPrompt(settings.PromptStyle);
        string userPrompt = BuildUserPrompt(profile, settings, isCloud);

        string raw = await SendChatCompletionAsync(
            baseUrl, model, apiKey, systemPrompt, userPrompt, isCloud, settings.DisableAiThinking, ct);

        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var parsed = ParseTaggedReply(raw.Trim());
        return string.IsNullOrWhiteSpace(parsed.Summary) ? null : parsed;
    }

    // ==================== 文件名翻译 ====================
    public async Task<Dictionary<string, string>> TranslateFileNamesAsync(
        IReadOnlyList<string> baseNames,
        AppSettings settings,
        bool isCloud,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (baseNames.Count == 0) return result;

        var (baseUrl, model, apiKey) = ResolveEndpoint(isCloud, settings);
        if (string.IsNullOrWhiteSpace(baseUrl))
            return result;
        if (isCloud && string.IsNullOrWhiteSpace(apiKey))
            return result;

        // 本地模型未填写模型名时自动拉取第一个已加载的模型
        if (!isCloud && string.IsNullOrWhiteSpace(model))
        {
            var fetched = await FetchModelsAsync(baseUrl, apiKey, ct);
            if (fetched.Success && fetched.Models.Count > 0)
                model = fetched.Models[0];
            else
                return result;
        }
        if (string.IsNullOrWhiteSpace(model))
            return result;

        var sb = new StringBuilder();
        for (int i = 0; i < baseNames.Count; i++)
            sb.AppendLine($"{i + 1}. {baseNames[i]}");

        const string systemPrompt =
            "你是 Windows 文件名翻译助手。把用户给出的文件主名翻译成简洁、自然的简体中文。\n" +
            "规则：\n" +
            "1. 遇到连写、下划线、连字符、驼峰或符号连接的英文文件名，请先按语义合理断词再翻译（例如 GetUserProfile 拆为 Get User Profile，X Bot@Backflip 拆为 X Bot @ Backflip）。\n" +
            "2. 保留数字、日期、版本号、常见品牌/角色/专有名词（如 X Bot）和符号；不要翻译扩展名；不要添加解释。\n" +
            "3. 输出格式严格为每行一条：序号|译文（序号必须与输入一致）。\n" +
            "4. 如果某个名称本身就是中文或没有可翻译的英文单词，输出 序号|原名称。";

        string raw = await SendChatCompletionAsync(
            baseUrl, model, apiKey, systemPrompt, sb.ToString(), isCloud, settings.DisableAiThinking, ct,
            maxTokens: Math.Clamp(80 + baseNames.Count * 28, 160, 1024));

        if (string.IsNullOrWhiteSpace(raw))
            return result;

        raw = ThinkTagRegex().Replace(raw, "");
        foreach (var rawLine in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var m = TranslateLineRegex().Match(rawLine.Trim());
            if (!m.Success) continue;
            if (!int.TryParse(m.Groups[1].Value, out int idx)) continue;
            if (idx < 1 || idx > baseNames.Count) continue;

            string translated = m.Groups[2].Value.Trim().Trim('"', '“', '”', '\'', ' ');
            if (translated.Length > 48) translated = translated[..48];
            result[baseNames[idx - 1]] = translated;
        }

        return result;
    }

    private static (string BaseUrl, string Model, string ApiKey) ResolveEndpoint(bool isCloud, AppSettings s)
    {
        return isCloud
            ? (s.CloudAiBaseUrl.Trim(), s.CloudAiModel.Trim(), s.CloudAiApiKey.Trim())
            : (s.LocalAiBaseUrl.Trim(), s.LocalAiModel.Trim(), string.IsNullOrWhiteSpace(s.LocalAiApiKey) ? "local" : s.LocalAiApiKey.Trim());
    }

    private static string BuildSystemPrompt(AiPromptStyle style)
    {
        string styleGuide = style switch
        {
            AiPromptStyle.DetailedTech => "偏向准确的技术/软件/内容分类，可附带关键软件名或体积亮点。",
            AiPromptStyle.CleanupAdvisor => "重点判断该目录是核心资料、软件程序还是可清理的临时缓存/旧归档，并给出简短处置建议（如“可删”“勿动”）。",
            _ => "面向普通中文 Windows 用户，用通俗易懂、精准精炼的一句话说明这个文件夹里是什么。"
        };

        return
            "你是 Windows 资源管理器行内文件夹标签生成助手。\n" +
            $"风格要求：{styleGuide}\n" +
            "输出格式严格遵守：[标签类型] 一句话中文说明\n" +
            "其中 [标签类型] 只能是以下五个之一：[NORMAL] [CACHE] [PERSONAL] [APP] [SYSTEM]\n" +
            "字数限制：中文说明控制在 8~24 个字以内，单行输出，不要引号，不要多余解释。\n" +
            "示例：[CACHE] 微软安装残留缓存 · 占用120MB可安全清理";
    }

    private static string BuildUserPrompt(FolderProfile p, AppSettings settings, bool isCloud)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"文件夹名: {p.FolderName}");
        sb.AppendLine($"统计: {p.SubDirCount}个子目录, {p.FileCount}个文件, 约 {FormatBytes(p.TotalBytes)}");
        if (p.LatestWriteTime.HasValue)
            sb.AppendLine($"最近修改: {p.LatestWriteTime.Value:yyyy-MM-dd}");

        if (p.DetectedAppsOrGames.Count > 0)
            sb.AppendLine($"识别到的程序/游戏: {string.Join(", ", p.DetectedAppsOrGames.Take(6))}");

        if (p.TopSubDirs.Count > 0)
            sb.AppendLine($"主要子目录: {string.Join(", ", p.TopSubDirs.Take(10))}");

        if (p.ExtensionCounts.Count > 0)
        {
            var topExts = p.ExtensionCounts.OrderByDescending(kv => kv.Value).Take(6)
                .Select(kv => $"{kv.Key}({kv.Value})");
            sb.AppendLine($"主要文件类型: {string.Join(", ", topExts)}");
        }

        if (p.SampleFiles.Count > 0)
            sb.AppendLine($"代表文件名: {string.Join(", ", p.SampleFiles.Take(10))}");

        if (settings.SendSnippetsToAi && p.Snippets.Count > 0)
            sb.AppendLine($"内容摘要片段: {string.Join(" | ", p.Snippets.Take(2))}");

        string prompt = sb.ToString();
        if (isCloud && settings.EnablePrivacySanitizer)
            prompt = SanitizeForCloud(prompt);

        return prompt;
    }

    private static (string Summary, HintTone Tone) ParseTaggedReply(string raw)
    {
        raw = ThinkTagRegex().Replace(raw, "").Trim();
        int nl = raw.IndexOfAny(['\r', '\n']);
        if (nl > 0) raw = raw[..nl].Trim();

        HintTone tone = HintTone.Normal;
        if (raw.StartsWith("[CACHE]", StringComparison.OrdinalIgnoreCase))
        {
            tone = HintTone.CacheWarning;
            raw = raw[7..].Trim();
        }
        else if (raw.StartsWith("[PERSONAL]", StringComparison.OrdinalIgnoreCase))
        {
            tone = HintTone.Personal;
            raw = raw[10..].Trim();
        }
        else if (raw.StartsWith("[APP]", StringComparison.OrdinalIgnoreCase))
        {
            tone = HintTone.GameOrApp;
            raw = raw[5..].Trim();
        }
        else if (raw.StartsWith("[SYSTEM]", StringComparison.OrdinalIgnoreCase))
        {
            tone = HintTone.System;
            raw = raw[8..].Trim();
        }
        else if (raw.StartsWith("[NORMAL]", StringComparison.OrdinalIgnoreCase))
        {
            tone = HintTone.Normal;
            raw = raw[8..].Trim();
        }

        raw = raw.Trim('"', '“', '”', '\'', ' ');
        if (raw.Length > 42)
            raw = raw[..42] + "…";

        return (raw, tone);
    }

    private static async Task<string> SendChatCompletionAsync(
        string baseUrl,
        string model,
        string apiKey,
        string systemPrompt,
        string userPrompt,
        bool isCloud,
        bool disableThinking,
        CancellationToken ct,
        int maxTokens = 320)
    {
        string endpoint = baseUrl.TrimEnd('/');
        if (!endpoint.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            endpoint += "/chat/completions";

        var bodyDict = new Dictionary<string, object>
        {
            ["model"] = model,
            ["temperature"] = 0.2,
            ["max_tokens"] = disableThinking ? maxTokens : Math.Max(maxTokens, 1024),
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            }
        };

        // For local reasoning models (KoboldCpp / Qwen3.x / llama.cpp / Ollama), suppress long thinking chains for 3x faster labels
        if (!isCloud && disableThinking)
        {
            bodyDict["reasoning_effort"] = "none";
            bodyDict["chat_template_kwargs"] = new { enable_thinking = false };
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        req.Content = new StringContent(JsonSerializer.Serialize(bodyDict), Encoding.UTF8, "application/json");

        using var resp = await SharedHttp.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            string snippet = body.Length > 180 ? body[..180] : body;
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {snippet}");
        }

        using var doc = JsonDocument.Parse(body);
        var msg = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
        string content = msg.TryGetProperty("content", out var cProp) ? (cProp.GetString() ?? "") : "";
        return content;
    }

    public static string SanitizeForCloud(string text)
    {
        text = EmailRegex().Replace(text, "[邮箱已脱敏]");
        text = IdCardRegex().Replace(text, "[证件号已脱敏]");
        text = PhoneRegex().Replace(text, "[手机号已脱敏]");
        text = LongDigitsRegex().Replace(text, "[长数字已脱敏]");
        return text;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return idx >= 2 ? $"{val:F1}{units[idx]}" : $"{val:F0}{units[idx]}";
    }

    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)]
    private static partial Regex ThinkTagRegex();

    [GeneratedRegex(@"^\s*(\d+)\s*[.、|｜:：]\s*(.+?)\s*$")]
    private static partial Regex TranslateLineRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b\d{17}[\dXx]\b")]
    private static partial Regex IdCardRegex();

    [GeneratedRegex(@"(?<!\d)1[3-9]\d{9}(?!\d)")]
    private static partial Regex PhoneRegex();

    [GeneratedRegex(@"\d{12,}")]
    private static partial Regex LongDigitsRegex();
}
