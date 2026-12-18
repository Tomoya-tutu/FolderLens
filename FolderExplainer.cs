using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FolderHintOverlay;

public enum HintTone
{
    Normal,
    CacheWarning,
    Personal,
    GameOrApp,
    System,
    Empty,
    Protected
}

public sealed record FolderHint(string Text, HintTone Tone, AnalysisTier SourceTier, bool IsManual = false);

public sealed partial class FolderExplainer
{
    private readonly AppDataStore _store;
    private readonly AiClient _aiClient = new();
    private readonly FileNameTranslator _translator;
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _aiInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastFingerprintCheckUtc = new(StringComparer.OrdinalIgnoreCase);
    private SemaphoreSlim _aiSemaphore;

    public event Action? HintUpdated;

    public FolderExplainer(AppDataStore store)
    {
        _store = store;
        _aiSemaphore = new SemaphoreSlim(Math.Clamp(_store.Settings.MaxAiConcurrency, 1, 6));
        _translator = new FileNameTranslator(_store, _aiClient);
        _translator.Updated += () => HintUpdated?.Invoke();
    }

    public AiClient AiClient => _aiClient;
    public FileNameTranslator Translator => _translator;

    public void OnSettingsChanged()
    {
        int max = Math.Clamp(_store.Settings.MaxAiConcurrency, 1, 6);
        _aiSemaphore = new SemaphoreSlim(max, max);
        _translator.NotifySettingsChanged();
        HintUpdated?.Invoke();
    }

    public void ClearCache(bool keepManual = true)
    {
        if (keepManual) _store.ClearNonManualCache();
        else _store.ClearAllCache();
        _inFlight.Clear();
        _aiInFlight.Clear();
        _lastFingerprintCheckUtc.Clear();
        HintUpdated?.Invoke();
    }

    public void ReanalyzeEntry(string pathKey)
    {
        var targetTier = _store.Settings.Tier;
        if (_store.Cache.TryGetValue(pathKey, out var existing))
        {
            existing.IsManualOverride = false;
            existing.TierHistory.Remove(targetTier);
            if (existing.TierHistory.Count == 0)
                _store.Cache.TryRemove(pathKey, out _);
        }
        string flightKey = $"{(int)targetTier}|{pathKey}";
        _inFlight.TryRemove(flightKey, out _);
        _aiInFlight.TryRemove(pathKey, out _);
        _lastFingerprintCheckUtc.TryRemove(flightKey, out _);
        _store.SaveCache(force: true);
        HintUpdated?.Invoke();
    }

    public void SetManualOverride(string pathKey, string folderName, string text, HintTone tone = HintTone.Normal)
    {
        var entry = _store.Cache.GetOrAdd(pathKey, _ => new CachedHintEntry
        {
            PathKey = pathKey,
            FolderName = folderName
        });
        entry.FolderName = folderName;
        entry.Text = text.Trim();
        entry.Tone = tone;
        entry.IsManualOverride = true;
        entry.UpdatedAt = DateTime.Now;
        _store.SaveCache(force: true);
        HintUpdated?.Invoke();
    }

    public FolderHint? GetOrRequestHint(string folderName, string? fullPath)
    {
        // 1. Privacy blacklist check (always evaluated first!)
        if (_store.IsBlacklisted(folderName, fullPath))
        {
            if (_store.Settings.BlacklistMode == BlacklistAction.HideTag)
                return null;

            return new FolderHint(
                string.IsNullOrWhiteSpace(_store.Settings.BlacklistMaskText)
                    ? "个人归档目录（已保护）"
                    : _store.Settings.BlacklistMaskText,
                HintTone.Protected,
                AnalysisTier.L0_Metadata);
        }

        string key = !string.IsNullOrEmpty(fullPath) ? fullPath : folderName;
        var targetTier = _store.Settings.Tier;

        // 2. Check persistent per-tier archive
        TierHintSnapshot? fallbackSnapshot = null;
        AnalysisTier fallbackTier = AnalysisTier.L0_Metadata;

        if (_store.Cache.TryGetValue(key, out var cached))
        {
            // Manual overrides always win across all tiers
            if (cached.IsManualOverride)
                return new FolderHint(cached.Text, cached.Tone, cached.SourceTier, true);

            // Exact match for current tier in per-tier archive!
            if (cached.TierHistory.TryGetValue(targetTier, out var tierSnap) &&
                !string.IsNullOrWhiteSpace(tierSnap.Text))
            {
                if (_store.Settings.AutoReanalyzeOnChange && !string.IsNullOrEmpty(fullPath))
                {
                    ScheduleFingerprintCheckIfDue(key, folderName, fullPath, tierSnap, targetTier);
                }
                return new FolderHint(tierSnap.Text, tierSnap.Tone, targetTier);
            }

            // Pick best available local placeholder while targetTier is being generated
            if (cached.TierHistory.TryGetValue(AnalysisTier.L1_DeepLocal, out var l1Snap))
            {
                fallbackSnapshot = l1Snap;
                fallbackTier = AnalysisTier.L1_DeepLocal;
            }
            else if (cached.TierHistory.TryGetValue(AnalysisTier.L0_Metadata, out var l0Snap))
            {
                fallbackSnapshot = l0Snap;
                fallbackTier = AnalysisTier.L0_Metadata;
            }
        }

        if (string.IsNullOrEmpty(fullPath))
        {
            if (KnownFolders.TryGetValue(folderName, out var knownOnly))
                return new FolderHint(knownOnly.Desc, knownOnly.Tone, AnalysisTier.L0_Metadata);
            return null;
        }

        // 3. Kick off background analysis for targetTier (never deletes other tiers' archives!)
        string flightKey = $"{(int)targetTier}|{key}";
        if (_inFlight.TryAdd(flightKey, 0))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await AnalyzeAndUpgradeAsync(key, folderName, fullPath, targetTier);
                }
                catch
                {
                    // Ignore transient IO / network errors
                }
                finally
                {
                    _inFlight.TryRemove(flightKey, out _);
                }
            });
        }

        // 4. Return best immediate placeholder while scanning/AI is running
        if (fallbackSnapshot != null)
        {
            string suffix = targetTier >= AnalysisTier.L2_LocalAi ? " · AI分析中…" : "";
            return new FolderHint(fallbackSnapshot.Text + suffix, fallbackSnapshot.Tone, fallbackTier);
        }

        if (KnownFolders.TryGetValue(folderName, out var known))
            return new FolderHint(known.Desc, known.Tone, AnalysisTier.L0_Metadata);

        return null;
    }

    private void ScheduleFingerprintCheckIfDue(
        string key, string folderName, string fullPath, TierHintSnapshot tierSnap, AnalysisTier targetTier)
    {
        string checkKey = $"{(int)targetTier}|{key}";
        var now = DateTime.UtcNow;
        if (_lastFingerprintCheckUtc.TryGetValue(checkKey, out var lastCheck) &&
            (now - lastCheck).TotalSeconds < 10.0)
        {
            return;
        }
        _lastFingerprintCheckUtc[checkKey] = now;

        _ = Task.Run(async () =>
        {
            try
            {
                string currentFp = ComputeDirectoryFingerprint(fullPath);
                if (string.IsNullOrEmpty(currentFp)) return;

                // Legacy cache entries without fingerprint: silently backfill without re-running AI
                if (string.IsNullOrEmpty(tierSnap.Fingerprint))
                {
                    tierSnap.Fingerprint = currentFp;
                    _store.SaveCache();
                    return;
                }

                // Only re-run analysis when actual directory contents changed!
                if (!string.Equals(tierSnap.Fingerprint, currentFp, StringComparison.Ordinal))
                {
                    if (_inFlight.TryAdd(checkKey, 0))
                    {
                        try
                        {
                            await AnalyzeAndUpgradeAsync(key, folderName, fullPath, targetTier, currentFp);
                        }
                        finally
                        {
                            _inFlight.TryRemove(checkKey, out _);
                        }
                    }
                }
            }
            catch { }
        });
    }

    public static string ComputeDirectoryFingerprint(string fullPath)
    {
        try
        {
            if (!Directory.Exists(fullPath)) return "";

            long dirTicks = Directory.GetLastWriteTimeUtc(fullPath).Ticks;
            int childCount = 0;
            long maxChildTicks = 0;

            var di = new DirectoryInfo(fullPath);
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = 0
            };

            foreach (var entry in di.EnumerateFileSystemInfos("*", opts))
            {
                childCount++;
                long t = entry.LastWriteTimeUtc.Ticks;
                if (t > maxChildTicks) maxChildTicks = t;
                if (childCount >= 300) break;
            }

            return $"{dirTicks}|{childCount}|{maxChildTicks}";
        }
        catch
        {
            return "";
        }
    }

    private async Task AnalyzeAndUpgradeAsync(
        string key, string folderName, string fullPath, AnalysisTier targetTier, string? precomputedFp = null)
    {
        string fp = precomputedFp ?? ComputeDirectoryFingerprint(fullPath);
        _lastFingerprintCheckUtc[key] = DateTime.UtcNow;

        if (targetTier == AnalysisTier.L0_Metadata)
        {
            var l0 = AnalyzeL0Metadata(folderName, fullPath);
            SaveEntry(key, folderName, l0.Text, l0.Tone, AnalysisTier.L0_Metadata, fp);
            return;
        }

        // For L1, L2, L3: first perform L1 Deep Local inspection so user sees rich local info immediately!
        var (l1Hint, profile) = AnalyzeL1DeepLocal(folderName, fullPath);
        SaveEntry(key, folderName, l1Hint.Text, l1Hint.Tone, AnalysisTier.L1_DeepLocal, fp);

        if (targetTier == AnalysisTier.L1_DeepLocal || profile == null)
            return;

        // Skip calling AI on empty folders (no need to waste tokens/compute)
        if (profile.FileCount == 0 && profile.SubDirCount == 0)
        {
            SaveEntry(key, folderName, l1Hint.Text, l1Hint.Tone, targetTier, fp);
            return;
        }

        // Upgrade via L2 (Local AI) or L3 (Cloud AI)
        bool isCloud = targetTier == AnalysisTier.L3_CloudAi;
        if (!_aiInFlight.TryAdd(key, 0))
            return;

        try
        {
            await _aiSemaphore.WaitAsync();
            try
            {
                // Double-check blacklist and manual override before calling AI
                if (_store.IsBlacklisted(folderName, fullPath))
                    return;
                if (_store.Cache.TryGetValue(key, out var cur) && cur.IsManualOverride)
                    return;

                var aiResult = await _aiClient.ExplainFolderAsync(profile, _store.Settings, isCloud);
                if (aiResult.HasValue && !string.IsNullOrWhiteSpace(aiResult.Value.Summary))
                {
                    SaveEntry(key, folderName, aiResult.Value.Summary, aiResult.Value.Tone, targetTier, fp);
                }
            }
            finally
            {
                _aiSemaphore.Release();
            }
        }
        finally
        {
            _aiInFlight.TryRemove(key, out _);
        }
    }

    private void SaveEntry(string key, string folderName, string text, HintTone tone, AnalysisTier tier, string fingerprint)
    {
        var entry = _store.Cache.GetOrAdd(key, _ => new CachedHintEntry
        {
            PathKey = key,
            FolderName = folderName
        });

        if (entry.IsManualOverride)
            return;

        entry.FolderName = folderName;
        entry.TierHistory[tier] = new TierHintSnapshot
        {
            Text = text,
            Tone = tone,
            Fingerprint = fingerprint,
            UpdatedAt = DateTime.Now
        };

        // Keep top-level fields pointing to the highest-tier archived summary for readability
        if (tier >= entry.SourceTier || string.IsNullOrEmpty(entry.Text))
        {
            entry.Text = text;
            entry.Tone = tone;
            entry.SourceTier = tier;
            entry.Fingerprint = fingerprint;
        }
        entry.UpdatedAt = DateTime.Now;

        _store.SaveCache();
        HintUpdated?.Invoke();
    }

    // ==================== L0: Fast 1-level metadata only ====================
    private static FolderHint AnalyzeL0Metadata(string folderName, string fullPath)
    {
        bool hasKnown = KnownFolders.TryGetValue(folderName, out var known);
        if (!Directory.Exists(fullPath))
            return hasKnown
                ? new FolderHint(known.Desc, known.Tone, AnalysisTier.L0_Metadata)
                : new FolderHint("文件夹", HintTone.Normal, AnalysisTier.L0_Metadata);

        int files = 0, dirs = 0, docs = 0, imgs = 0, vids = 0, archives = 0, code = 0, execs = 0;
        bool truncated = false;

        try
        {
            var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false, AttributesToSkip = 0 };
            foreach (var entry in Directory.EnumerateFileSystemEntries(fullPath, "*", opts))
            {
                if (files + dirs >= 200) { truncated = true; break; }
                if (Directory.Exists(entry)) { dirs++; }
                else
                {
                    files++;
                    ClassifyExtension(Path.GetExtension(entry), ref docs, ref imgs, ref vids, ref archives, ref code, ref execs);
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            return hasKnown
                ? new FolderHint(known.Desc, known.Tone, AnalysisTier.L0_Metadata)
                : new FolderHint("受保护目录（无读取权限）", HintTone.System, AnalysisTier.L0_Metadata);
        }

        if (files == 0 && dirs == 0)
            return hasKnown
                ? new FolderHint($"{known.Desc}（空）", HintTone.Empty, AnalysisTier.L0_Metadata)
                : new FolderHint("空文件夹", HintTone.Empty, AnalysisTier.L0_Metadata);

        string countStr = BuildShortCount(files, dirs, truncated);
        if (hasKnown)
            return new FolderHint($"{known.Desc} · {countStr}", known.Tone, AnalysisTier.L0_Metadata);

        string cat = ClassifyDominant(docs, imgs, vids, archives, code, execs, dirs);
        var tone = InferTone(folderName, docs, imgs, vids, execs);
        return new FolderHint($"{cat} · {countStr}", tone, AnalysisTier.L0_Metadata);
    }

    // ==================== L1: Deep Local Inspection (Offline) ====================
    private (FolderHint Hint, FolderProfile? Profile) AnalyzeL1DeepLocal(string folderName, string fullPath)
    {
        bool hasKnown = KnownFolders.TryGetValue(folderName, out var known);
        if (!Directory.Exists(fullPath))
        {
            var h = hasKnown
                ? new FolderHint(known.Desc, known.Tone, AnalysisTier.L1_DeepLocal)
                : new FolderHint("文件夹", HintTone.Normal, AnalysisTier.L1_DeepLocal);
            return (h, null);
        }

        int maxDepth = Math.Clamp(_store.Settings.LocalScanDepth, 1, 4);
        bool readSnippets = _store.Settings.ReadDocSnippetsInL1;
        var sw = Stopwatch.StartNew();

        int fileCount = 0, dirCount = 0;
        long totalBytes = 0;
        bool truncated = false;
        DateTime? latestWrite = null;
        DateTime? earliestWrite = null;
        int docs = 0, imgs = 0, vids = 0, archives = 0, code = 0, execs = 0;

        var topSubDirs = new List<string>();
        var sampleFiles = new List<string>();
        var detectedApps = new List<string>();
        var extCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var snippets = new List<string>();

        // Special high-precision recognizer: SteamLibrary (reads steamapps/appmanifest_*.acf!)
        var steamGames = TryReadSteamLibraryGames(fullPath);
        if (steamGames.Count > 0)
            detectedApps.AddRange(steamGames);

        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((fullPath, 0));

        try
        {
            while (queue.Count > 0 && !truncated)
            {
                var (curDir, depth) = queue.Dequeue();
                IEnumerable<FileSystemInfo> entries;
                try
                {
                    var di = new DirectoryInfo(curDir);
                    entries = di.EnumerateFileSystemInfos("*", new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = false,
                        AttributesToSkip = 0
                    });
                }
                catch
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    if (fileCount + dirCount >= 600 || sw.ElapsedMilliseconds > 220)
                    {
                        truncated = true;
                        break;
                    }

                    if (entry is DirectoryInfo subDir)
                    {
                        dirCount++;
                        if (depth == 0 && topSubDirs.Count < 10 && !subDir.Name.StartsWith('.'))
                            topSubDirs.Add(subDir.Name);

                        if (depth + 1 < maxDepth && !SkipDeepSubDirs.Contains(subDir.Name))
                            queue.Enqueue((subDir.FullName, depth + 1));
                    }
                    else if (entry is FileInfo fi)
                    {
                        fileCount++;
                        totalBytes += fi.Length;

                        var wt = fi.LastWriteTime;
                        if (wt.Year >= 1995 && wt.Year <= DateTime.Now.Year + 1)
                        {
                            if (!latestWrite.HasValue || wt > latestWrite.Value) latestWrite = wt;
                            if (!earliestWrite.HasValue || wt < earliestWrite.Value) earliestWrite = wt;
                        }

                        var ext = fi.Extension;
                        if (!string.IsNullOrEmpty(ext))
                            extCounts[ext] = extCounts.GetValueOrDefault(ext) + 1;

                        ClassifyExtension(ext, ref docs, ref imgs, ref vids, ref archives, ref code, ref execs);

                        // Detect meaningful main executable names
                        if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                            detectedApps.Count < 6 &&
                            IsMeaningfulExecutable(fi.Name))
                        {
                            string exeBase = Path.GetFileNameWithoutExtension(fi.Name);
                            if (!detectedApps.Contains(exeBase, StringComparer.OrdinalIgnoreCase))
                                detectedApps.Add(exeBase);
                        }

                        // Collect representative human-readable filenames
                        if (sampleFiles.Count < 10 &&
                            !fi.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) &&
                            !fi.Name.StartsWith("~$"))
                        {
                            sampleFiles.Add(fi.Name);
                        }

                        // Peek at small README / 说明.txt / Office doc titles if enabled
                        if (readSnippets && snippets.Count < 2 && depth <= 1)
                        {
                            string? snip = TryExtractLightSnippet(fi);
                            if (!string.IsNullOrWhiteSpace(snip))
                                snippets.Add(snip);
                        }
                    }
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            var h = hasKnown
                ? new FolderHint(known.Desc, known.Tone, AnalysisTier.L1_DeepLocal)
                : new FolderHint("受保护目录（无读取权限）", HintTone.System, AnalysisTier.L1_DeepLocal);
            return (h, null);
        }

        var profile = new FolderProfile(
            folderName, fullPath, fileCount, dirCount, totalBytes,
            latestWrite, earliestWrite, topSubDirs, sampleFiles,
            detectedApps, extCounts, snippets, "");

        if (fileCount == 0 && dirCount == 0)
        {
            var emptyHint = hasKnown
                ? new FolderHint($"{known.Desc}（空）", HintTone.Empty, AnalysisTier.L1_DeepLocal)
                : new FolderHint("空文件夹", HintTone.Empty, AnalysisTier.L1_DeepLocal);
            return (emptyHint, profile);
        }

        string sizeStr = totalBytes >= 1024 * 1024 ? AiClient.FormatBytes(totalBytes) + (truncated ? "+" : "") : "";
        string ageStr = FormatRelativeAge(latestWrite);

        // 1. SteamLibrary special summary
        if (steamGames.Count > 0)
        {
            string preview = string.Join("、", steamGames.Take(2));
            string tail = steamGames.Count > 2 ? $" 等{steamGames.Count}款游戏" : "";
            string sizePart = !string.IsNullOrEmpty(sizeStr) ? $" · {sizeStr}" : "";
            return (new FolderHint($"Steam 游戏库 · {preview}{tail}{sizePart}", HintTone.GameOrApp, AnalysisTier.L1_DeepLocal), profile);
        }

        // 2. Known folder enriched with deep stats (size / sub-items / games)
        if (hasKnown)
        {
            var parts = new List<string> { known.Desc };
            if (known.Tone == HintTone.GameOrApp && topSubDirs.Count > 0 && folderName.Equals("GAMES", StringComparison.OrdinalIgnoreCase))
                parts.Add($"含 {string.Join("、", topSubDirs.Take(3))}");
            else if (known.Tone == HintTone.Personal && earliestWrite.HasValue && latestWrite.HasValue && earliestWrite.Value.Year < latestWrite.Value.Year)
                parts.Add($"{earliestWrite.Value.Year}-{latestWrite.Value.Year}年");

            if (!string.IsNullOrEmpty(sizeStr)) parts.Add(sizeStr);
            else parts.Add(BuildShortCount(fileCount, dirCount, truncated));

            if (!string.IsNullOrEmpty(ageStr) && known.Tone == HintTone.CacheWarning)
                parts.Add(ageStr);

            return (new FolderHint(string.Join(" · ", parts), known.Tone, AnalysisTier.L1_DeepLocal), profile);
        }

        // 3. Smart L1 narrative summary for general folders
        string summary = BuildRichL1Summary(
            folderName, fileCount, dirCount, truncated,
            docs, imgs, vids, archives, code, execs,
            topSubDirs, sampleFiles, detectedApps, snippets,
            earliestWrite, latestWrite, sizeStr, ageStr);

        var tone = InferTone(folderName, docs, imgs, vids, execs);
        return (new FolderHint(summary, tone, AnalysisTier.L1_DeepLocal), profile);
    }

    private static string BuildRichL1Summary(
        string folderName, int files, int dirs, bool truncated,
        int docs, int imgs, int vids, int archives, int code, int execs,
        List<string> topSubDirs, List<string> sampleFiles, List<string> detectedApps,
        List<string> snippets, DateTime? earliest, DateTime? latest,
        string sizeStr, string ageStr)
    {
        var parts = new List<string>();

        // Special office keyword recognition from filenames
        string allNames = string.Join(" ", sampleFiles) + " " + string.Join(" ", topSubDirs);
        string? officeTopic = DetectOfficeTopic(allNames);

        if (snippets.Count > 0 && docs > 0)
        {
            parts.Add(snippets[0]);
        }
        else if (officeTopic != null)
        {
            parts.Add(officeTopic);
        }
        else if (detectedApps.Count > 0 && execs >= 1)
        {
            parts.Add($"程序/游戏 · {string.Join("/", detectedApps.Take(2))}");
        }
        else if (imgs + vids > 0 && docs == 0 && execs == 0 && code == 0)
        {
            string mediaType = vids > imgs ? "视频影音" : (imgs > 0 && vids > 0 ? "照片与视频" : "图片/照片集");
            if (earliest.HasValue && latest.HasValue && earliest.Value.Year < latest.Value.Year)
                parts.Add($"{mediaType} ({earliest.Value.Year}-{latest.Value.Year})");
            else
                parts.Add(mediaType);
        }
        else if (docs > 0 && docs >= imgs && docs >= code)
        {
            var readableDoc = sampleFiles
                .Where(f => DocExts.Contains(Path.GetExtension(f)))
                .Select(Path.GetFileNameWithoutExtension)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Take(2)
                .Select(n => n!.Length > 10 ? n[..10] + "…" : n)
                .ToList();

            if (readableDoc.Count > 0)
                parts.Add($"文档 · 含《{string.Join("》《", readableDoc)}》");
            else
                parts.Add("办公文档资料");
        }
        else
        {
            string cat = ClassifyDominant(docs, imgs, vids, archives, code, execs, dirs);
            if (cat == "多级子目录" && topSubDirs.Count > 0)
                parts.Add($"含 {string.Join("、", topSubDirs.Take(3))}");
            else
                parts.Add(cat);
        }

        if (!string.IsNullOrEmpty(sizeStr))
            parts.Add(sizeStr);
        else
            parts.Add(BuildShortCount(files, dirs, truncated));

        if (!string.IsNullOrEmpty(ageStr))
            parts.Add(ageStr);

        return string.Join(" · ", parts);
    }

    private static List<string> TryReadSteamLibraryGames(string folderPath)
    {
        var games = new List<string>();
        try
        {
            string steamApps = Path.Combine(folderPath, "steamapps");
            if (!Directory.Exists(steamApps))
                return games;

            foreach (var acf in Directory.EnumerateFiles(steamApps, "appmanifest_*.acf").Take(15))
            {
                string text = File.ReadAllText(acf);
                var m = SteamNameRegex().Match(text);
                if (m.Success)
                {
                    string name = m.Groups[1].Value.Trim();
                    if (!string.IsNullOrEmpty(name) &&
                        !name.Contains("Steamworks Common Redistributables", StringComparison.OrdinalIgnoreCase))
                    {
                        games.Add(name);
                    }
                }
            }
        }
        catch { }
        return games;
    }

    private static string? TryExtractLightSnippet(FileInfo fi)
    {
        try
        {
            string ext = fi.Extension.ToLowerInvariant();
            // 1. README / 说明 / small txt/md
            if ((ext == ".txt" || ext == ".md") &&
                fi.Length is > 4 and < 128 * 1024 &&
                (fi.Name.Contains("readme", StringComparison.OrdinalIgnoreCase) ||
                 fi.Name.Contains("说明") ||
                 fi.Name.Contains("备注") ||
                 fi.Name.Contains("清单")))
            {
                using var sr = new StreamReader(fi.FullName, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                char[] buf = new char[220];
                int n = sr.Read(buf, 0, buf.Length);
                if (n > 0)
                {
                    string line = new string(buf, 0, n)
                        .Replace("#", "").Replace("*", "")
                        .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault(l => l.Trim().Length >= 3)?.Trim() ?? "";
                    if (line.Length > 22) line = line[..22] + "…";
                    if (!string.IsNullOrEmpty(line)) return $"说明：{line}";
                }
            }
            // 2. Office OpenXML core.xml title (zero third-party libs!)
            else if ((ext == ".docx" || ext == ".xlsx" || ext == ".pptx") && fi.Length < 10 * 1024 * 1024)
            {
                using var zip = ZipFile.OpenRead(fi.FullName);
                var core = zip.GetEntry("docProps/core.xml");
                if (core != null)
                {
                    using var stream = core.Open();
                    var xml = XDocument.Load(stream);
                    var title = xml.Descendants().FirstOrDefault(e => e.Name.LocalName == "title")?.Value?.Trim();
                    if (!string.IsNullOrWhiteSpace(title) && title.Length >= 2)
                    {
                        if (title.Length > 20) title = title[..20] + "…";
                        return $"文档主题：《{title}》";
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static string? DetectOfficeTopic(string names)
    {
        if (names.Contains("发票") || names.Contains("报销")) return "财务报销与发票资料";
        if (names.Contains("合同") || names.Contains("协议")) return "合同与协议文档";
        if (names.Contains("简历") || names.Contains("面试")) return "招聘/求职简历资料";
        if (names.Contains("报表") || names.Contains("汇总") || names.Contains("台账")) return "统计报表与台账";
        if (names.Contains("课件") || names.Contains("讲义") || names.Contains("习题")) return "学习课件与资料";
        if (names.Contains("截图") || names.Contains("Screenshot", StringComparison.OrdinalIgnoreCase)) return "截图与图像记录";
        return null;
    }

    private static bool IsMeaningfulExecutable(string exeName)
    {
        string lower = exeName.ToLowerInvariant();
        string[] noise = ["unins", "crash", "redist", "setup", "update", "helper", "launcher_helper", "vc_", "dxsetup", "dotnet", "cef"];
        return !noise.Any(n => lower.Contains(n));
    }

    private static string FormatRelativeAge(DateTime? dt)
    {
        if (!dt.HasValue) return "";
        var span = DateTime.Now - dt.Value;
        if (span.TotalDays < 1) return "今天更新";
        if (span.TotalDays < 30) return $"{(int)span.TotalDays}天前";
        if (span.TotalDays < 365) return $"{(int)(span.TotalDays / 30)}个月前";
        return $"{dt.Value.Year}年旧档";
    }

    private static HintTone InferTone(string folderName, int docs, int imgs, int vids, int execs)
    {
        if (folderName.StartsWith("新建文件夹", StringComparison.OrdinalIgnoreCase) ||
            folderName.Contains("缓存", StringComparison.OrdinalIgnoreCase) ||
            folderName.Contains("cache", StringComparison.OrdinalIgnoreCase) ||
            folderName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            return HintTone.CacheWarning;

        if (execs >= 2) return HintTone.GameOrApp;
        if (imgs + vids > 0 && docs == 0 && execs == 0) return HintTone.Personal;
        return HintTone.Normal;
    }

    private static void ClassifyExtension(string ext, ref int docs, ref int imgs, ref int vids, ref int archives, ref int code, ref int execs)
    {
        if (DocExts.Contains(ext)) docs++;
        else if (ImageExts.Contains(ext)) imgs++;
        else if (VideoExts.Contains(ext)) vids++;
        else if (ArchiveExts.Contains(ext)) archives++;
        else if (CodeExts.Contains(ext)) code++;
        else if (ExecExts.Contains(ext)) execs++;
    }

    private static string ClassifyDominant(int docs, int imgs, int vids, int archives, int code, int execs, int dirs)
    {
        int max = Math.Max(Math.Max(Math.Max(docs, imgs), Math.Max(vids, archives)), Math.Max(code, execs));
        if (max == 0)
            return dirs > 0 ? "多级子目录" : "杂项文件";

        if (execs == max && execs >= 1) return "软件/游戏程序目录";
        if (docs == max) return "办公文档资料";
        if (imgs == max) return "图片/照片素材";
        if (vids == max) return "视频/影音文件";
        if (archives == max) return "压缩包归档";
        if (code == max) return "代码/项目文件";
        return "混合文件目录";
    }

    private static string BuildShortCount(int files, int dirs, bool truncated)
    {
        string plus = truncated ? "+" : "";
        if (files > 0 && dirs > 0) return $"{dirs}目录/{files}{plus}文件";
        if (dirs > 0) return $"{dirs}{plus}个子目录";
        return $"{files}{plus}个文件";
    }

    private static readonly Dictionary<string, (string Desc, HintTone Tone)> KnownFolders =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [".temp"] = ("软件临时缓存 · 通常可清理", HintTone.CacheWarning),
            ["temp"] = ("临时文件目录 · 可按需清理", HintTone.CacheWarning),
            ["tmp"] = ("临时缓存目录 · 可按需清理", HintTone.CacheWarning),
            ["msdownld.tmp"] = ("微软安装残留缓存 · 通常可删", HintTone.CacheWarning),
            ["BaiduNetdiskDownload"] = ("百度网盘默认下载目录", HintTone.Normal),
            ["WeChat Files"] = ("微信聊天记录与接收文件", HintTone.Personal),
            ["Tencent Files"] = ("QQ 聊天记录与接收文件", HintTone.Personal),
            ["DingTalk"] = ("钉钉办公文件与缓存", HintTone.Normal),
            ["SteamLibrary"] = ("Steam 游戏安装库", HintTone.GameOrApp),
            ["WeGameApps"] = ("腾讯 WeGame 游戏安装目录", HintTone.GameOrApp),
            ["rail_user_data"] = ("WeGame/腾讯游戏平台用户数据", HintTone.GameOrApp),
            ["GAMES"] = ("游戏存放目录", HintTone.GameOrApp),
            ["orgin games"] = ("Origin / EA 游戏安装目录", HintTone.GameOrApp),
            ["Origin Games"] = ("Origin / EA 游戏安装目录", HintTone.GameOrApp),
            ["Delta Force"] = ("《三角洲行动》游戏目录", HintTone.GameOrApp),
            ["Valheim"] = ("《英灵神殿》游戏目录", HintTone.GameOrApp),
            ["Epic Games"] = ("Epic 平台游戏安装目录", HintTone.GameOrApp),
            ["Program Files"] = ("64位软件安装目录 · 勿随意删除", HintTone.System),
            ["Program Files (x86)"] = ("32位软件安装目录 · 勿随意删除", HintTone.System),
            ["ProgramData"] = ("软件共享配置与数据目录", HintTone.System),
            ["Windows"] = ("Windows 核心系统目录 · 勿动", HintTone.System),
            ["Users"] = ("系统用户个人文件目录", HintTone.System),
            ["PerfLogs"] = ("Windows 性能日志目录", HintTone.System),
            ["AppData"] = ("应用配置与本地缓存目录", HintTone.System),
            ["Documents"] = ("个人文档目录", HintTone.Personal),
            ["Downloads"] = ("浏览器默认下载目录", HintTone.Normal),
            ["Desktop"] = ("桌面文件目录", HintTone.Normal),
            ["Pictures"] = ("图片与截图目录", HintTone.Personal),
            ["Videos"] = ("视频与录屏目录", HintTone.Personal),
            ["Music"] = ("音频与音乐目录", HintTone.Personal),
            ["node_modules"] = ("Node.js 依赖包 · 体积大可重建", HintTone.CacheWarning),
            [".git"] = ("Git 版本控制元数据", HintTone.System),
            [".vscode"] = ("VS Code 工作区配置", HintTone.System),
            ["回忆"] = ("个人照片/珍藏归档", HintTone.Personal),
        };

    private static readonly HashSet<string> SkipDeepSubDirs = new(StringComparer.OrdinalIgnoreCase)
        { "node_modules", ".git", "WinSxS", "$RECYCLE.BIN", "System Volume Information" };

    private static readonly HashSet<string> DocExts = new(StringComparer.OrdinalIgnoreCase)
        { ".doc", ".docx", ".pdf", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".csv", ".wps" };

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".raw", ".psd" };

    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".ts" };

    private static readonly HashSet<string> ArchiveExts = new(StringComparer.OrdinalIgnoreCase)
        { ".zip", ".rar", ".7z", ".tar", ".gz", ".iso" };

    private static readonly HashSet<string> CodeExts = new(StringComparer.OrdinalIgnoreCase)
        { ".cs", ".py", ".js", ".ts", ".tsx", ".jsx", ".cpp", ".c", ".h", ".java", ".go", ".rs", ".json", ".yaml", ".yml" };

    private static readonly HashSet<string> ExecExts = new(StringComparer.OrdinalIgnoreCase)
        { ".exe", ".dll", ".msi", ".bat", ".cmd" };

    [GeneratedRegex(@"""name""\s+""([^""]+)""")]
    private static partial Regex SteamNameRegex();
}
