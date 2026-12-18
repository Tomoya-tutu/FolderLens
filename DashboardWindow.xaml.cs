using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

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

        SourceInitialized += (_, _) => ApplyPanelTheme();
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        Closed += (_, _) => SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        LoadSettingsIntoUi();
        RefreshCacheGrid();
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_store.Settings.PanelTheme == PanelThemeMode.FollowSystem)
            Dispatcher.BeginInvoke(ApplyPanelTheme);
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

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        // 开机自启阶段缩放晚到生效时，强制按新 DPI 重新排版，避免字体被系统拉伸发糊
        base.OnDpiChanged(oldDpi, newDpi);
        Dispatcher.BeginInvoke(() =>
        {
            InvalidateMeasure();
            InvalidateVisual();
            RefreshCacheGrid();
        });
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
        RbTranslateOff.IsChecked = s.FileNameTranslateMode == FileNameTranslateMode.Off;
        RbTranslateSuffix.IsChecked = s.FileNameTranslateMode == FileNameTranslateMode.Suffix;
        RbTranslateReplace.IsChecked = s.FileNameTranslateMode == FileNameTranslateMode.Replace;
        RbFolderTranslateOff.IsChecked = s.FolderNameTranslateMode == FileNameTranslateMode.Off;
        RbFolderTranslateSuffix.IsChecked = s.FolderNameTranslateMode == FileNameTranslateMode.Suffix;
        RbFolderTranslateReplace.IsChecked = s.FolderNameTranslateMode == FileNameTranslateMode.Replace;
        ChkPersistent.IsChecked = s.OverlayPersistent;
        RbPanelAuto.IsChecked = s.PanelTheme == PanelThemeMode.FollowSystem;
        RbPanelLight.IsChecked = s.PanelTheme == PanelThemeMode.Light;
        RbPanelDark.IsChecked = s.PanelTheme == PanelThemeMode.Dark;
        ChkAutoStart.IsChecked = StartupManager.IsEnabled();
        ApplyPanelTheme();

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

    private void PanelThemeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        var mode = RbPanelDark.IsChecked == true ? PanelThemeMode.Dark
            : RbPanelLight.IsChecked == true ? PanelThemeMode.Light
            : PanelThemeMode.FollowSystem;

        _store.Settings.PanelTheme = mode;
        _store.SaveSettings();
        ApplyPanelTheme();
        UpdateHeaderStatus();
    }

    public void ApplyPanelTheme()
    {
        bool useDark = _store.Settings.PanelTheme switch
        {
            PanelThemeMode.Dark => true,
            PanelThemeMode.Light => false,
            _ => OverlayWindow.IsWindowsAppsDarkTheme()
        };

        void SetBrush(string key, byte r, byte g, byte b, byte a = 255)
            => Resources[key] = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));

        if (useDark)
        {
            SetBrush("WinBg", 17, 22, 34);
            SetBrush("CardBg", 26, 34, 51);
            SetBrush("CardBorder", 44, 54, 77);
            SetBrush("SubCardBg", 20, 27, 41);
            SetBrush("TextPrimary", 241, 245, 249);
            SetBrush("TextSecondary", 203, 213, 225);
            SetBrush("TextMuted", 148, 163, 184);
            SetBrush("InputBg", 15, 23, 42);
            SetBrush("InputBorder", 55, 65, 81);
            SetBrush("NeutralBtnBg", 35, 45, 66);
            SetBrush("NeutralBtnHover", 46, 59, 86);
            SetBrush("SoftBtnBg", 30, 41, 73);
            SetBrush("SoftBtnHover", 39, 55, 97);
            SetBrush("SoftBtnFg", 147, 197, 253);
            SetBrush("SoftBtnBorder", 46, 66, 114);
            SetBrush("TierCardBg", 22, 29, 44);
            SetBrush("TierCardSelectedBg", 27, 42, 74);
            SetBrush("TabActiveBg", 26, 34, 51);
            SetBrush("GridLineBrush", 35, 45, 66);
            SetBrush("CreditBannerBg", 76, 29, 149, 165);
            SetBrush("CreditBannerBorder", 124, 58, 237);
            SetBrush("CreditBannerFg", 233, 213, 255);
            SetBrush("LinkFg", 96, 165, 250);

            var wm = new LinearGradientBrush { StartPoint = new System.Windows.Point(0, 0), EndPoint = new System.Windows.Point(1, 0) };
            wm.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(232, 26, 34, 51), 0.0));
            wm.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(204, 26, 34, 51), 0.52));
            wm.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(42, 26, 34, 51), 1.0));
            Resources["WatermarkCardBg"] = wm;
        }
        else
        {
            SetBrush("WinBg", 243, 245, 249);
            SetBrush("CardBg", 255, 255, 255);
            SetBrush("CardBorder", 229, 231, 235);
            SetBrush("SubCardBg", 249, 250, 251);
            SetBrush("TextPrimary", 17, 24, 39);
            SetBrush("TextSecondary", 55, 65, 81);
            SetBrush("TextMuted", 107, 114, 128);
            SetBrush("InputBg", 255, 255, 255);
            SetBrush("InputBorder", 209, 213, 219);
            SetBrush("NeutralBtnBg", 249, 250, 251);
            SetBrush("NeutralBtnHover", 243, 244, 246);
            SetBrush("SoftBtnBg", 238, 242, 255);
            SetBrush("SoftBtnHover", 219, 234, 254);
            SetBrush("SoftBtnFg", 30, 64, 175);
            SetBrush("SoftBtnBorder", 219, 234, 254);
            SetBrush("TierCardBg", 250, 250, 250);
            SetBrush("TierCardSelectedBg", 239, 246, 255);
            SetBrush("TabActiveBg", 255, 255, 255);
            SetBrush("GridLineBrush", 243, 244, 246);
            SetBrush("CreditBannerBg", 237, 233, 254, 204);
            SetBrush("CreditBannerBorder", 196, 181, 253);
            SetBrush("CreditBannerFg", 91, 33, 182);
            SetBrush("LinkFg", 37, 99, 235);

            var wm = new LinearGradientBrush { StartPoint = new System.Windows.Point(0, 0), EndPoint = new System.Windows.Point(1, 0) };
            wm.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(224, 255, 255, 255), 0.0));
            wm.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(204, 255, 255, 255), 0.52));
            wm.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(40, 255, 255, 255), 1.0));
            Resources["WatermarkCardBg"] = wm;
        }

        // Apply native Windows 10/11 dark or light title bar
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            int darkVal = useDark ? 1 : 0;
            // Attribute 20 (Win10 20H1+ / Win11), fallback 19 (older Win10)
            if (DwmSetWindowAttribute(hwnd, 20, ref darkVal, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref darkVal, sizeof(int));
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public void SyncAutoStartCheckbox()
    {
        _isLoadingUi = true;
        ChkAutoStart.IsChecked = StartupManager.IsEnabled();
        _isLoadingUi = false;
    }

    public void SyncPersistentCheckbox()
    {
        _isLoadingUi = true;
        ChkPersistent.IsChecked = _store.Settings.OverlayPersistent;
        _isLoadingUi = false;
    }

    private void ChkPersistent_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        _store.Settings.OverlayPersistent = ChkPersistent.IsChecked == true;
        _store.SaveSettings();
        _overlay.ApplySettings();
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

    private void TranslateMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;

        _store.Settings.FileNameTranslateMode = RbTranslateReplace.IsChecked == true
            ? FileNameTranslateMode.Replace
            : RbTranslateSuffix.IsChecked == true
                ? FileNameTranslateMode.Suffix
                : FileNameTranslateMode.Off;

        _store.SaveSettings();
        _explainer.Translator.NotifySettingsChanged();
        _overlay.ApplySettings();
    }

    private void FolderTranslateMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;

        _store.Settings.FolderNameTranslateMode = RbFolderTranslateReplace.IsChecked == true
            ? FileNameTranslateMode.Replace
            : RbFolderTranslateSuffix.IsChecked == true
                ? FileNameTranslateMode.Suffix
                : FileNameTranslateMode.Off;

        _store.SaveSettings();
        _explainer.Translator.NotifySettingsChanged();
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
