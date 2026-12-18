using System.Collections.Concurrent;
using System.IO;

namespace FolderHintOverlay;

/// <summary>
/// 文件名翻译服务：只读翻译当前可见文件名，结果持久化到 translations.json。
/// 后台合并成小批次请求当前配置的 L2 本地 / L3 云端模型，失败自动退避重试。
/// </summary>
public sealed class FileNameTranslator : IDisposable
{
    private readonly AppDataStore _store;
    private readonly AiClient _ai;
    private readonly ConcurrentQueue<PendingItem> _pending = new();
    private readonly ConcurrentDictionary<string, byte> _queued = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _retryAfterUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _cts = new();

    public event Action? Updated;

    private readonly record struct PendingItem(string Key, string FileName, string BaseName);

    public FileNameTranslator(AppDataStore store, AiClient ai)
    {
        _store = store;
        _ai = ai;
        _ = Task.Run(WorkerLoopAsync);
    }

    public string? GetTranslation(string fileName, string? fullPath, bool isFolder = false)
    {
        var mode = isFolder
            ? _store.Settings.FolderNameTranslateMode
            : _store.Settings.FileNameTranslateMode;
        if (mode == FileNameTranslateMode.Off)
            return null;

        string? baseName = ResolveBaseName(fileName, fullPath, isFolder);
        if (string.IsNullOrWhiteSpace(baseName))
            return null;

        string key = fileName.ToLowerInvariant();
        if (_store.TranslationCache.TryGetValue(key, out var cached))
            return string.IsNullOrWhiteSpace(cached) ? null : cached;

        // 黑名单文件名绝不发给任何 AI
        if (_store.IsBlacklisted(fileName, fullPath))
            return null;

        if (!NeedsTranslation(baseName))
        {
            _store.TranslationCache[key] = "";
            _store.SaveTranslations();
            return null;
        }

        if (_retryAfterUtc.TryGetValue(key, out var retryAfter) && DateTime.UtcNow < retryAfter)
            return null;

        if (_queued.TryAdd(key, 0))
        {
            _pending.Enqueue(new PendingItem(key, fileName, baseName));
            _wake.Release();
        }
        return null;
    }

    public void NotifySettingsChanged()
    {
        _retryAfterUtc.Clear();
        if (!_pending.IsEmpty)
            _wake.Release();
    }

    private async Task WorkerLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(_cts.Token).ConfigureAwait(false);
                // 稍微攒一下，把同一屏可见文件合成一批再请求，减少 AI 调用次数
                await Task.Delay(160, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var batch = new List<PendingItem>();
            var seenBases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool modeOff = _store.Settings.FileNameTranslateMode == FileNameTranslateMode.Off &&
                           _store.Settings.FolderNameTranslateMode == FileNameTranslateMode.Off;

            while (batch.Count < 12 && _pending.TryDequeue(out var item))
            {
                _queued.TryRemove(item.Key, out _);
                if (modeOff) continue;
                if (_store.TranslationCache.ContainsKey(item.Key)) continue;
                if (!seenBases.Add(item.BaseName)) continue;
                batch.Add(item);
            }

            if (!_pending.IsEmpty)
                _wake.Release();

            if (batch.Count == 0)
                continue;

            bool? isCloud = ResolveProvider(_store.Settings);
            if (isCloud == null)
            {
                SetBackoff(batch, 15);
                continue;
            }

            try
            {
                var baseNames = batch.Select(x => x.BaseName).ToList();
                var map = await _ai.TranslateFileNamesAsync(baseNames, _store.Settings, isCloud.Value, _cts.Token)
                    .ConfigureAwait(false);

                bool any = false;
                foreach (var item in batch)
                {
                    if (map.TryGetValue(item.BaseName, out var translated))
                    {
                        string clean = NormalizeTranslation(item.BaseName, translated);
                        _store.TranslationCache[item.Key] = clean;
                        any = true;
                    }
                    else
                    {
                        _retryAfterUtc[item.Key] = DateTime.UtcNow.AddSeconds(25);
                    }
                }

                if (any)
                {
                    _store.SaveTranslations(force: true);
                    Updated?.Invoke();
                }
            }
            catch
            {
                SetBackoff(batch, 25);
            }
        }
    }

    private void SetBackoff(List<PendingItem> batch, int seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        foreach (var item in batch)
            _retryAfterUtc[item.Key] = until;
    }

    private static bool? ResolveProvider(AppSettings s)
    {
        if (s.Tier == AnalysisTier.L3_CloudAi) return true;
        if (s.Tier == AnalysisTier.L2_LocalAi) return false;

        // L0 / L1 档位：自动选用已配置的那一边
        bool cloudReady = !string.IsNullOrWhiteSpace(s.CloudAiBaseUrl) &&
                          !string.IsNullOrWhiteSpace(s.CloudAiApiKey) &&
                          !string.IsNullOrWhiteSpace(s.CloudAiModel);
        if (!string.IsNullOrWhiteSpace(s.LocalAiModel)) return false;
        if (cloudReady) return true;
        if (!string.IsNullOrWhiteSpace(s.LocalAiBaseUrl)) return false; // 本地未填模型名时尝试自动拉取
        return null;
    }

    private static string? ResolveBaseName(string fileName, string? fullPath, bool isFolder)
    {
        string displayName = (fileName ?? "").Trim();
        if (displayName.Length == 0) return null;

        // 文件夹名整体作为主名，名字里的点不是扩展名
        if (isFolder)
            return displayName;

        if (!string.IsNullOrWhiteSpace(fullPath))
        {
            try
            {
                string actual = Path.GetFileName(fullPath);
                if (actual.Equals(displayName, StringComparison.OrdinalIgnoreCase))
                    return ExtractBaseName(actual);

                // 资源管理器隐藏了扩展名：UIA 显示名本身就是主名，名字里的点不是扩展名
                return displayName;
            }
            catch { }
        }

        return ExtractBaseName(displayName);
    }

    private static string? ExtractBaseName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        string ext = Path.GetExtension(fileName);
        string baseName = ext.Length > 0 ? fileName[..^ext.Length] : fileName;
        return string.IsNullOrWhiteSpace(baseName) ? null : baseName.Trim();
    }

    private static bool NeedsTranslation(string baseName)
    {
        bool hasAsciiLetter = false;
        foreach (char c in baseName)
        {
            if (c >= '\u4e00' && c <= '\u9fff') return false; // 已含中文
            if (c >= '\u3400' && c <= '\u4dbf') return false;
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) hasAsciiLetter = true;
        }
        return hasAsciiLetter;
    }

    private static string NormalizeTranslation(string baseName, string raw)
    {
        string text = (raw ?? "").Trim().Trim('"', '“', '”', '\'', ' ');
        if (text.Length == 0) return "";
        if (text.Length > 40) text = text[..40];

        static string Compact(string s)
        {
            var chars = new List<char>(s.Length);
            foreach (char c in s)
            {
                if (char.IsWhiteSpace(c) || c == '_' || c == '-' || c == '.') continue;
                chars.Add(char.ToLowerInvariant(c));
            }
            return new string(chars.ToArray());
        }

        // 译文和原名实质相同（专有名词/已中文）就不显示，避免冗余标签
        if (Compact(text) == Compact(baseName)) return "";
        return text;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _wake.Release(); } catch { }
        _cts.Dispose();
        _wake.Dispose();
    }
}
