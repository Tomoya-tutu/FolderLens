using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FolderHintOverlay;

public enum AnalysisTier
{
    L0_Metadata = 0,
    L1_DeepLocal = 1,
    L2_LocalAi = 2,
    L3_CloudAi = 3
}

public enum BlacklistAction
{
    HideTag = 0,
    ShowGenericMask = 1
}

public enum TagVisualStyle
{
    SoftPill = 0,
    MinimalText = 1
}

public enum FileNameTranslateMode
{
    Off = 0,
    Suffix = 1,
    Replace = 2
}

public enum PanelThemeMode
{
    FollowSystem = 0,
    Light = 1,
    Dark = 2
}

public enum AiPromptStyle
{
    ConciseOffice = 0,
    DetailedTech = 1,
    CleanupAdvisor = 2
}

public sealed class AppSettings
{
    public bool Enabled { get; set; } = true;
    public AnalysisTier Tier { get; set; } = AnalysisTier.L1_DeepLocal;

    // Appearance
    public double TagOpacity { get; set; } = 0.82;
    public double TagFontSize { get; set; } = 11.2;
    public double TagGapPx { get; set; } = 12.0;
    public TagVisualStyle VisualStyle { get; set; } = TagVisualStyle.SoftPill;
    public PanelThemeMode PanelTheme { get; set; } = PanelThemeMode.FollowSystem;

    // 常驻显示：资源管理器失去焦点后仍保留标签，被上层窗口遮挡或所属窗口最小化时自动隐藏
    public bool OverlayPersistent { get; set; } = true;

    // 文件名称翻译显示模式（仅对文件生效，不改名、不移动原文件）
    public FileNameTranslateMode FileNameTranslateMode { get; set; } = FileNameTranslateMode.Suffix;

    // 文件夹名称翻译显示模式（与文件独立设置，不改名、不移动原目录）
    public FileNameTranslateMode FolderNameTranslateMode { get; set; } = FileNameTranslateMode.Suffix;

    // Cache & Change Detection
    public bool AutoReanalyzeOnChange { get; set; } = true;

    // Global Hotkeys
    public bool HotkeysEnabled { get; set; } = true;
    public string HotkeyToggleOverlay { get; set; } = "Ctrl+Alt+H";
    public string HotkeyForceRefresh { get; set; } = "Ctrl+Alt+R";
    public string HotkeyOpenDashboard { get; set; } = "Ctrl+Alt+P";

    // L1 Deep Local options
    public int LocalScanDepth { get; set; } = 2;
    public bool ReadDocSnippetsInL1 { get; set; } = true;

    // L2 Local AI (KoboldCpp / Ollama / LM Studio / llama.cpp)
    public string LocalAiBaseUrl { get; set; } = "http://127.0.0.1:5001/v1";
    public string LocalAiModel { get; set; } = "";
    public string LocalAiApiKey { get; set; } = "local";

    // L3 Cloud AI (OpenAI-compatible: DeepSeek / SiliconFlow / DashScope / OpenAI)
    public string CloudAiBaseUrl { get; set; } = "https://api.deepseek.com/v1";
    public string CloudAiModel { get; set; } = "deepseek-chat";
    public string CloudAiApiKey { get; set; } = "";

    // Shared AI options
    public bool SendSnippetsToAi { get; set; } = false;
    public bool DisableAiThinking { get; set; } = true;
    public int MaxAiConcurrency { get; set; } = 1;
    public AiPromptStyle PromptStyle { get; set; } = AiPromptStyle.ConciseOffice;

    // Privacy & Anti-awkwardness
    public bool EnablePrivacySanitizer { get; set; } = true;
    public BlacklistAction BlacklistMode { get; set; } = BlacklistAction.ShowGenericMask;
    public string BlacklistMaskText { get; set; } = "个人归档目录（已保护）";
    public List<string> BlacklistKeywords { get; set; } =
    [
        "学习资料",
        "私密",
        "机密",
        "confidential",
        "private",
        "r18",
        "nsfw"
    ];
}

public sealed class TierHintSnapshot
{
    public string Text { get; set; } = "";
    public HintTone Tone { get; set; } = HintTone.Normal;
    public string Fingerprint { get; set; } = "";
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

public sealed class CachedHintEntry
{
    public string PathKey { get; set; } = "";
    public string FolderName { get; set; } = "";
    public string Text { get; set; } = "";
    public HintTone Tone { get; set; } = HintTone.Normal;
    public AnalysisTier SourceTier { get; set; } = AnalysisTier.L0_Metadata;
    public bool IsManualOverride { get; set; }
    public string Fingerprint { get; set; } = "";
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    // Independent archive slot per tier (L0 / L1 / L2 / L3) so switching tiers never loses L2/L3 history!
    public Dictionary<AnalysisTier, TierHintSnapshot> TierHistory { get; set; } = new();
}

public sealed class AppDataStore
{
    private static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FolderHintOverlay");

    private static readonly string SettingsPath = Path.Combine(DataDir, "settings.json");
    private static readonly string CachePath = Path.Combine(DataDir, "cache.json");
    private static readonly string TranslationsPath = Path.Combine(DataDir, "translations.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _saveLock = new();
    private DateTime _lastCacheSaveUtc = DateTime.MinValue;
    private DateTime _lastTranslationsSaveUtc = DateTime.MinValue;

    public AppSettings Settings { get; private set; }
    public ConcurrentDictionary<string, CachedHintEntry> Cache { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, string> TranslationCache { get; } = new(StringComparer.OrdinalIgnoreCase);

    public AppDataStore()
    {
        Directory.CreateDirectory(DataDir);
        Settings = LoadSettings();
        LoadCache();
        LoadTranslations();
    }

    public string GetDataDirectory() => DataDir;

    private static AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
                if (loaded != null) return loaded;
            }
        }
        catch { }

        return new AppSettings();
    }

    public void SaveSettings()
    {
        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                File.WriteAllText(SettingsPath, JsonSerializer.Serialize(Settings, JsonOpts));
            }
            catch { }
        }
    }

    private void LoadCache()
    {
        try
        {
            if (!File.Exists(CachePath)) return;
            var json = File.ReadAllText(CachePath);
            var list = JsonSerializer.Deserialize<List<CachedHintEntry>>(json, JsonOpts);
            if (list == null) return;
            foreach (var item in list)
            {
                if (string.IsNullOrEmpty(item.PathKey)) continue;

                // Seamless migration of existing cache.json entries into per-tier archive slots
                item.TierHistory ??= new();
                if (!item.IsManualOverride && !string.IsNullOrEmpty(item.Text) && !item.TierHistory.ContainsKey(item.SourceTier))
                {
                    item.TierHistory[item.SourceTier] = new TierHintSnapshot
                    {
                        Text = item.Text,
                        Tone = item.Tone,
                        Fingerprint = item.Fingerprint,
                        UpdatedAt = item.UpdatedAt
                    };
                }

                Cache[item.PathKey] = item;
            }
        }
        catch { }
    }

    public void SaveCache(bool force = false)
    {
        if (!force && (DateTime.UtcNow - _lastCacheSaveUtc).TotalSeconds < 2.0)
            return;

        lock (_saveLock)
        {
            try
            {
                _lastCacheSaveUtc = DateTime.UtcNow;
                Directory.CreateDirectory(DataDir);
                var list = Cache.Values.OrderByDescending(x => x.UpdatedAt).ToList();
                File.WriteAllText(CachePath, JsonSerializer.Serialize(list, JsonOpts));
            }
            catch { }
        }
    }

    public void ClearNonManualCache()
    {
        foreach (var kv in Cache)
        {
            if (!kv.Value.IsManualOverride)
                Cache.TryRemove(kv.Key, out _);
        }
        SaveCache(force: true);
    }

    public void ClearAllCache()
    {
        Cache.Clear();
        SaveCache(force: true);
    }

    private void LoadTranslations()
    {
        try
        {
            if (!File.Exists(TranslationsPath)) return;
            var json = File.ReadAllText(TranslationsPath);
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOpts);
            if (dict == null) return;
            foreach (var kv in dict)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                    TranslationCache[kv.Key] = kv.Value ?? "";
            }
        }
        catch { }
    }

    public void SaveTranslations(bool force = false)
    {
        if (!force && (DateTime.UtcNow - _lastTranslationsSaveUtc).TotalSeconds < 2.0)
            return;

        lock (_saveLock)
        {
            try
            {
                _lastTranslationsSaveUtc = DateTime.UtcNow;
                Directory.CreateDirectory(DataDir);
                var dict = TranslationCache.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                File.WriteAllText(TranslationsPath, JsonSerializer.Serialize(dict, JsonOpts));
            }
            catch { }
        }
    }

    public bool IsBlacklisted(string folderName, string? fullPath)
    {
        foreach (var kw in Settings.BlacklistKeywords)
        {
            var trimmed = kw.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            if (folderName.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrEmpty(fullPath) && fullPath.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
