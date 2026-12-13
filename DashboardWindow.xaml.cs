using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FolderHintOverlay;

public sealed class CacheRowView
{
    public string PathKey { get; init; } = "";
    public string FolderName { get; init; } = "";
    public string Text { get; init; } = "";
    public string TierLabel { get; init; } = "";
    public string ManualLabel { get; init; } = "";
    public DateTime UpdatedAt { get; init; }
}

public partial class DashboardWindow : Window
{
    private readonly AppDataStore _store;
    private readonly FolderExplainer _explainer;
    private readonly OverlayWindow _overlay;
    private readonly GlobalHotkeyManager _hotkeys;
    private readonly Action _quitAppAction;
    private bool _isLoadingUi = true;
    private bool _allowRealClose;

    public DashboardWindow(
        AppDataStore store,
        FolderExplainer explainer,
        OverlayWindow overlay,
        GlobalHotkeyManager hotkeys,
        Action quitAppAction)
    {
        InitializeComponent();
        _store = store;
        _explainer = explainer;
        _overlay = overlay;
        _hotkeys = hotkeys;
        _quitAppAction = quitAppAction;

        _explainer.HintUpdated += () =>
        {
            if (IsVisible)
                Dispatcher.BeginInvoke(RefreshCacheGrid);
        };

        LoadSettingsIntoUi();
        RefreshCacheGrid();
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowRealClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void LoadSettingsIntoUi()
    {
        _isLoadingUi = true;
        var s = _store.Settings;

        RbTierL0.IsChecked = s.Tier == AnalysisTier.L0_Metadata;
        RbTierL1.IsChecked = s.Tier == AnalysisTier.L1_DeepLocal;
        RbTierL2.IsChecked = s.Tier == AnalysisTier.L2_LocalAi;
        RbTierL3.IsChecked = s.Tier == AnalysisTier.L3_CloudAi;

        SelectComboByTag(DepthCombo, s.LocalScanDepth.ToString());
        ChkReadSnippetsL1.IsChecked = s.ReadDocSnippetsInL1;

        OpacitySlider.Value = Math.Clamp(s.TagOpacity, 0.3, 1.0);
        FontSizeSlider.Value = Math.Clamp(s.TagFontSize, 9.5, 13.5);
        GapSlider.Value = Math.Clamp(s.TagGapPx, 6, 28);
        UpdateSliderLabels();

        RbStylePill.IsChecked = s.VisualStyle == TagVisualStyle.SoftPill;
        RbStyleText.IsChecked = s.VisualStyle == TagVisualStyle.MinimalText;
        ChkAutoStart.IsChecked = StartupManager.IsEnabled();

        TxtLocalUrl.Text = s.LocalAiBaseUrl;
        TxtLocalKey.Text = s.LocalAiApiKey;
        TxtLocalModel.Text = s.LocalAiModel;

        TxtCloudUrl.Text = s.CloudAiBaseUrl;
        TxtCloudModel.Text = s.CloudAiModel;
        TxtCloudKey.Password = s.CloudAiApiKey;

        SelectComboByTag(PromptStyleCombo, s.PromptStyle.ToString());
        SelectComboByTag(ConcurrencyCombo, s.MaxAiConcurrency.ToString());
        ChkDisableThinking.IsChecked = s.DisableAiThinking;
        ChkSendSnippetsToAi.IsChecked = s.SendSnippetsToAi;

        RbBlacklistMask.IsChecked = s.BlacklistMode == BlacklistAction.ShowGenericMask;
        RbBlacklistHide.IsChecked = s.BlacklistMode == BlacklistAction.HideTag;
        TxtBlacklistMask.Text = s.BlacklistMaskText;
        ChkCloudSanitize.IsChecked = s.EnablePrivacySanitizer;
        ChkAutoReanalyzeOnChange.IsChecked = s.AutoReanalyzeOnChange;

        ChkHotkeysEnabled.IsChecked = s.HotkeysEnabled;
        TxtHkToggle.Text = s.HotkeyToggleOverlay;
        TxtHkRefresh.Text = s.HotkeyForceRefresh;
        TxtHkDashboard.Text = s.HotkeyOpenDashboard;
        RefreshHotkeyStatus();

        RefreshBlacklistBox();
        UpdateHeaderStatus();

        _isLoadingUi = false;
    }

    public void UpdateHeaderStatus()
    {
        var s = _store.Settings;
        if (s.Enabled)
        {
            string tierName = s.Tier switch
            {
                AnalysisTier.L0_Metadata => "L0 极速元数据",
                AnalysisTier.L1_DeepLocal => "L1 本地深度",
                AnalysisTier.L2_LocalAi => $"L2 本地AI ({s.LocalAiModel})",
                AnalysisTier.L3_CloudAi => $"L3 云端AI ({s.CloudAiModel})",
                _ => "运行中"
            };
            StatusBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 252, 231));
            StatusBadgeText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 101, 52));
            StatusBadgeText.Text = $"运行中 · {tierName}";
            ToggleEnableBtn.Content = "暂停显示";
        }
        else
        {
            StatusBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(243, 244, 246));
            StatusBadgeText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(107, 114, 128));
            StatusBadgeText.Text = "已暂停";
            ToggleEnableBtn.Content = "恢复显示";
        }
    }

    public void SyncAutoStartCheckbox()
    {
        _isLoadingUi = true;
        ChkAutoStart.IsChecked = StartupManager.IsEnabled();
        _isLoadingUi = false;
    }

    private void ChkAutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        bool want = ChkAutoStart.IsChecked == true;
        var (ok, msg) = StartupManager.SetEnabled(want);
        if (!ok)
        {
            _isLoadingUi = true;
            ChkAutoStart.IsChecked = StartupManager.IsEnabled();
            _isLoadingUi = false;
        }
        FooterStatusText.Text = msg;
    }

    private void BtnForceRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (!_store.Settings.Enabled)
        {
            _store.Settings.Enabled = true;
            _store.SaveSettings();
            UpdateHeaderStatus();
        }
        _overlay.ForceRefreshNow();
        FooterStatusText.Text = "已重置资源管理器挂接并触发强制重绘。";
    }

    public void RefreshHotkeyStatus()
    {
        var r = _hotkeys.LastReport;
        TxtHotkeyStatus.Text = r.Summary;
        TxtHotkeyStatus.Foreground = (r.ToggleOk && r.RefreshOk && r.DashboardOk)
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 101, 52))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(180, 83, 9));
    }

    private void HotkeySetting_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        _store.Settings.HotkeysEnabled = ChkHotkeysEnabled.IsChecked == true;
        _store.SaveSettings();
        _hotkeys.ApplySettings(_store.Settings);
        RefreshHotkeyStatus();
    }

    private void HotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;
        if (sender is not System.Windows.Controls.TextBox tb) return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Back || key == Key.Delete)
        {
            tb.Text = "";
            CommitHotkeysFromUi();
            return;
        }

        string formatted = GlobalHotkeyManager.FormatShortcut(Keyboard.Modifiers, key);
        if (string.IsNullOrEmpty(formatted)) return;

        tb.Text = formatted;
        CommitHotkeysFromUi();
    }

    private void BtnClearHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn) return;
        switch (btn.Tag?.ToString())
        {
            case "Toggle": TxtHkToggle.Text = ""; break;
            case "Refresh": TxtHkRefresh.Text = ""; break;
            case "Dashboard": TxtHkDashboard.Text = ""; break;
        }
        CommitHotkeysFromUi();
    }

    private void BtnResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        ChkHotkeysEnabled.IsChecked = true;
        TxtHkToggle.Text = "Ctrl+Alt+H";
        TxtHkRefresh.Text = "Ctrl+Alt+R";
        TxtHkDashboard.Text = "Ctrl+Alt+P";
        CommitHotkeysFromUi();
    }

    private void CommitHotkeysFromUi()
    {
        var s = _store.Settings;
        s.HotkeysEnabled = ChkHotkeysEnabled.IsChecked == true;
        s.HotkeyToggleOverlay = TxtHkToggle.Text.Trim();
        s.HotkeyForceRefresh = TxtHkRefresh.Text.Trim();
        s.HotkeyOpenDashboard = TxtHkDashboard.Text.Trim();
        _store.SaveSettings();
        _hotkeys.ApplySettings(s);
        RefreshHotkeyStatus();
    }

    private void ToggleEnableBtn_Click(object sender, RoutedEventArgs e)
    {
        _store.Settings.Enabled = !_store.Settings.Enabled;
        _store.SaveSettings();
        _overlay.ApplySettings();
        UpdateHeaderStatus();
    }

    private void TierRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;

        var newTier = RbTierL0.IsChecked == true ? AnalysisTier.L0_Metadata
            : RbTierL1.IsChecked == true ? AnalysisTier.L1_DeepLocal
            : RbTierL2.IsChecked == true ? AnalysisTier.L2_LocalAi
            : AnalysisTier.L3_CloudAi;

        if (_store.Settings.Tier == newTier) return;

        _store.Settings.Tier = newTier;
        _store.SaveSettings();

        // Never delete other tiers' archives when switching up or down!
        _explainer.OnSettingsChanged();
        _overlay.ApplySettings();
        UpdateHeaderStatus();
        RefreshCacheGrid();
        FooterStatusText.Text = $"已切换到 {newTier}（所有档位历史存档均已保留，切回原档位秒恢复）。";
    }

    private void VisualSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi) return;
        _store.Settings.TagOpacity = Math.Round(OpacitySlider.Value, 2);
        _store.Settings.TagFontSize = Math.Round(FontSizeSlider.Value, 1);
        _store.Settings.TagGapPx = Math.Round(GapSlider.Value, 0);
        UpdateSliderLabels();
        _store.SaveSettings();
        _overlay.ApplySettings();
    }

    private void UpdateSliderLabels()
    {
        OpacityValText.Text = $"{(int)Math.Round(OpacitySlider.Value * 100)}%";
        FontSizeValText.Text = $"{FontSizeSlider.Value:F1}";
        GapValText.Text = $"{(int)Math.Round(GapSlider.Value)}px";
    }

    private void SettingsControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;

        var s = _store.Settings;
        if (DepthCombo.SelectedItem is ComboBoxItem depthItem && int.TryParse(depthItem.Tag?.ToString(), out int d))
            s.LocalScanDepth = d;

        s.ReadDocSnippetsInL1 = ChkReadSnippetsL1.IsChecked == true;
        s.VisualStyle = RbStyleText.IsChecked == true ? TagVisualStyle.MinimalText : TagVisualStyle.SoftPill;
        s.BlacklistMode = RbBlacklistHide.IsChecked == true ? BlacklistAction.HideTag : BlacklistAction.ShowGenericMask;
        s.EnablePrivacySanitizer = ChkCloudSanitize.IsChecked == true;
        s.AutoReanalyzeOnChange = ChkAutoReanalyzeOnChange.IsChecked == true;

        _store.SaveSettings();
        _explainer.OnSettingsChanged();
        _overlay.ApplySettings();
    }

    private void TxtBlacklistMask_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        _store.Settings.BlacklistMaskText = TxtBlacklistMask.Text.Trim();
        _store.SaveSettings();
        _overlay.ApplySettings();
    }

    // ==================== AI Presets & Testing ====================
    private void JumpToAiTab_Click(object sender, RoutedEventArgs e)
    {
        MainTabs.SelectedIndex = 1;
    }

    private void PresetKoboldCpp_Click(object sender, RoutedEventArgs e)
    {
        TxtLocalUrl.Text = "http://127.0.0.1:5001/v1";
        TxtLocalKey.Text = "local";
        BtnFetchLocalModels_Click(sender, e);
    }

    private void PresetOllama_Click(object sender, RoutedEventArgs e)
    {
        TxtLocalUrl.Text = "http://127.0.0.1:11434/v1";
        TxtLocalKey.Text = "ollama";
        BtnFetchLocalModels_Click(sender, e);
    }

    private void PresetLmStudio_Click(object sender, RoutedEventArgs e)
    {
        TxtLocalUrl.Text = "http://127.0.0.1:1234/v1";
        TxtLocalKey.Text = "lm-studio";
        BtnFetchLocalModels_Click(sender, e);
    }

    private void PresetLlamaCpp_Click(object sender, RoutedEventArgs e)
    {
        TxtLocalUrl.Text = "http://127.0.0.1:8080/v1";
        TxtLocalKey.Text = "local";
        BtnFetchLocalModels_Click(sender, e);
    }

    private async void BtnFetchLocalModels_Click(object sender, RoutedEventArgs e)
    {
        BtnFetchLocalModels.IsEnabled = false;
        TxtLocalTestResult.Text = "正在测速并拉取模型列表...";
        TxtLocalTestResult.Foreground = System.Windows.Media.Brushes.Gray;

        var res = await _explainer.AiClient.FetchModelsAsync(TxtLocalUrl.Text.Trim(), TxtLocalKey.Text.Trim());
        if (res.Success && res.Models.Count > 0)
        {
            TxtLocalModel.Text = res.Models[0];
            SaveAiFieldsToStore();
        }

        TxtLocalTestResult.Text = res.Success ? $"✓ {res.Message}" : res.Message;
        TxtLocalTestResult.Foreground = res.Success
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 101, 52))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(185, 28, 28));
        BtnFetchLocalModels.IsEnabled = true;
    }

    private void PresetDeepSeek_Click(object sender, RoutedEventArgs e)
    {
        TxtCloudUrl.Text = "https://api.deepseek.com/v1";
        TxtCloudModel.Text = "deepseek-chat";
    }

    private void PresetSiliconFlow_Click(object sender, RoutedEventArgs e)
    {
        TxtCloudUrl.Text = "https://api.siliconflow.cn/v1";
        TxtCloudModel.Text = "Qwen/Qwen2.5-7B-Instruct";
    }

    private void PresetDashScope_Click(object sender, RoutedEventArgs e)
    {
        TxtCloudUrl.Text = "https://dashscope.aliyuncs.com/compatible-mode/v1";
        TxtCloudModel.Text = "qwen-turbo";
    }

    private void PresetOpenAi_Click(object sender, RoutedEventArgs e)
    {
        TxtCloudUrl.Text = "https://api.openai.com/v1";
        TxtCloudModel.Text = "gpt-4o-mini";
    }

    private void SaveAiFieldsToStore()
    {
        var s = _store.Settings;
        s.LocalAiBaseUrl = TxtLocalUrl.Text.Trim();
        s.LocalAiApiKey = string.IsNullOrWhiteSpace(TxtLocalKey.Text) ? "local" : TxtLocalKey.Text.Trim();
        s.LocalAiModel = TxtLocalModel.Text.Trim();
        s.CloudAiBaseUrl = TxtCloudUrl.Text.Trim();
        s.CloudAiModel = TxtCloudModel.Text.Trim();
        s.CloudAiApiKey = TxtCloudKey.Password.Trim();
        s.DisableAiThinking = ChkDisableThinking.IsChecked == true;
        s.SendSnippetsToAi = ChkSendSnippetsToAi.IsChecked == true;

        if (PromptStyleCombo.SelectedItem is ComboBoxItem psItem &&
            Enum.TryParse<AiPromptStyle>(psItem.Tag?.ToString(), out var style))
            s.PromptStyle = style;

        if (ConcurrencyCombo.SelectedItem is ComboBoxItem cItem &&
            int.TryParse(cItem.Tag?.ToString(), out int conc))
            s.MaxAiConcurrency = conc;

        _store.SaveSettings();
        _explainer.OnSettingsChanged();
        UpdateHeaderStatus();
    }

    private void BtnSaveAiConfig_Click(object sender, RoutedEventArgs e)
    {
        SaveAiFieldsToStore();
        FooterStatusText.Text = "AI 模型配置已保存并生效。";
    }

    private async void BtnTestLocalAi_Click(object sender, RoutedEventArgs e)
    {
        SaveAiFieldsToStore();
        BtnTestLocalAi.IsEnabled = false;
        TxtLocalTestResult.Text = "正在测试本地 AI...";
        TxtLocalTestResult.Foreground = System.Windows.Media.Brushes.Gray;

        var res = await _explainer.AiClient.TestConnectionAsync(isCloud: false, _store.Settings);
        TxtLocalTestResult.Text = $"{res.Message} ({res.LatencyMs}ms)";
        TxtLocalTestResult.Foreground = res.Success
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 101, 52))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(185, 28, 28));
        BtnTestLocalAi.IsEnabled = true;
    }

    private async void BtnTestCloudAi_Click(object sender, RoutedEventArgs e)
    {
        SaveAiFieldsToStore();
        BtnTestCloudAi.IsEnabled = false;
        TxtCloudTestResult.Text = "正在测试云端 AI...";
        TxtCloudTestResult.Foreground = System.Windows.Media.Brushes.Gray;

        var res = await _explainer.AiClient.TestConnectionAsync(isCloud: true, _store.Settings);
        TxtCloudTestResult.Text = $"{res.Message} ({res.LatencyMs}ms)";
        TxtCloudTestResult.Foreground = res.Success
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 101, 52))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(185, 28, 28));
        BtnTestCloudAi.IsEnabled = true;
    }

    // ==================== Blacklist Management ====================
    private void RefreshBlacklistBox()
    {
        LstBlacklist.ItemsSource = null;
        LstBlacklist.ItemsSource = _store.Settings.BlacklistKeywords.ToList();
    }

    private void BtnAddKeyword_Click(object sender, RoutedEventArgs e)
    {
        string kw = TxtNewKeyword.Text.Trim();
        if (string.IsNullOrEmpty(kw)) return;

        if (!_store.Settings.BlacklistKeywords.Contains(kw, StringComparer.OrdinalIgnoreCase))
        {
            _store.Settings.BlacklistKeywords.Add(kw);
            _store.SaveSettings();
            RefreshBlacklistBox();
            _overlay.ApplySettings();
        }
        TxtNewKeyword.Clear();
    }

    private void BtnRemoveKeyword_Click(object sender, RoutedEventArgs e)
    {
        if (LstBlacklist.SelectedItem is not string selected) return;
        _store.Settings.BlacklistKeywords.Remove(selected);
        _store.SaveSettings();
        RefreshBlacklistBox();
        _overlay.ApplySettings();
    }

    // ==================== Cache & Manual Override ====================
    private void RefreshCacheGrid()
    {
        string filter = TxtCacheSearch?.Text?.Trim() ?? "";
        var currentTier = _store.Settings.Tier;

        var rows = _store.Cache.Values
            .OrderByDescending(x => x.UpdatedAt)
            .Select(x =>
            {
                string displayText = x.IsManualOverride
                    ? x.Text
                    : (x.TierHistory.TryGetValue(currentTier, out var curSnap) && !string.IsNullOrEmpty(curSnap.Text)
                        ? curSnap.Text
                        : x.Text);

                string tierBadges = x.TierHistory.Count > 0
                    ? string.Join("/", x.TierHistory.Keys.OrderBy(t => t).Select(t => $"L{(int)t}"))
                    : $"L{(int)x.SourceTier}";

                return new CacheRowView
                {
                    PathKey = x.PathKey,
                    FolderName = x.FolderName,
                    Text = displayText,
                    TierLabel = tierBadges,
                    ManualLabel = x.IsManualOverride ? "是" : "",
                    UpdatedAt = x.UpdatedAt
                };
            })
            .Where(x => string.IsNullOrEmpty(filter) ||
                        x.FolderName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                        x.Text.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                        x.PathKey.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();

        CacheGrid.ItemsSource = rows;
    }

    private void TxtCacheSearch_TextChanged(object sender, TextChangedEventArgs e) => RefreshCacheGrid();

    private void BtnRefreshCache_Click(object sender, RoutedEventArgs e) => RefreshCacheGrid();

    private void BtnClearAutoCache_Click(object sender, RoutedEventArgs e)
    {
        _explainer.ClearCache(keepManual: true);
        RefreshCacheGrid();
        FooterStatusText.Text = "已清空自动缓存（保留手动锁定备注），切回资源管理器将按当前档位重新分析。";
    }

    private void BtnOpenDataDir_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = _store.GetDataDirectory(),
            UseShellExecute = true
        });
    }

    private void CacheGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CacheGrid.SelectedItem is CacheRowView row)
            TxtEditHint.Text = row.Text;
    }

    private void BtnSaveManualHint_Click(object sender, RoutedEventArgs e)
    {
        if (CacheGrid.SelectedItem is not CacheRowView row) return;
        string newText = TxtEditHint.Text.Trim();
        if (string.IsNullOrEmpty(newText)) return;

        _explainer.SetManualOverride(row.PathKey, row.FolderName, newText);
        RefreshCacheGrid();
        FooterStatusText.Text = $"已锁定“{row.FolderName}”的手动备注。";
    }

    private void BtnReanalyzeSelected_Click(object sender, RoutedEventArgs e)
    {
        if (CacheGrid.SelectedItem is not CacheRowView row) return;
        _explainer.ReanalyzeEntry(row.PathKey);
        RefreshCacheGrid();
        FooterStatusText.Text = $"已重置“{row.FolderName}”，切回资源管理器将按当前档位重新生成说明。";
    }

    private void BtnOpenGithub_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://github.com/Tomoya-tutu/FolderLens",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void BtnCopyQq_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText("2219425196");
            BtnCopyQq.Content = "已复制 ✓";
            FooterStatusText.Text = "已复制作者 QQ：2219425196";
        }
        catch { }
    }

    private void BtnQuitApp_Click(object sender, RoutedEventArgs e) => _quitAppAction();

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tag)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }
}
