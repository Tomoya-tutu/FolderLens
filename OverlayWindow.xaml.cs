using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace FolderHintOverlay;

public partial class OverlayWindow : Window
{
    private sealed record OverlayRow(
        VisibleFolderItem Item,
        FolderHint? Hint,
        string? Translation,
        bool IsDarkRow,
        System.Drawing.Color RowBg);

    private readonly AppDataStore _store;
    private readonly FolderExplainer _explainer;
    private readonly ExplorerInspector _inspector = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly IntPtr _boundTargetHwnd;
    private readonly bool _isManager;
    private readonly Action _hintUpdatedHandler;
    private readonly ConcurrentDictionary<IntPtr, OverlayWindow> _surfaces = new();

    private volatile bool _forceRedraw;
    private long _lastHeartbeatTicks;
    private volatile bool _renderedVisible;
    private int _watchdogHidePending;
    private string _lastRenderSignature = "";
    private IntPtr _overlayHwnd;

    private static readonly Typeface ExplorerTypeface = new(
        new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI"),
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);

    public OverlayWindow(AppDataStore store, FolderExplainer explainer)
        : this(store, explainer, IntPtr.Zero)
    {
    }

    public OverlayWindow(AppDataStore store, FolderExplainer explainer, IntPtr boundTargetHwnd)
    {
        InitializeComponent();
        _store = store;
        _explainer = explainer;
        _boundTargetHwnd = boundTargetHwnd;
        _isManager = boundTargetHwnd == IntPtr.Zero;
        _hintUpdatedHandler = () => _forceRedraw = true;
        _explainer.HintUpdated += _hintUpdatedHandler;
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _explainer.HintUpdated -= _hintUpdatedHandler;
            _cts.Cancel();
            if (_isManager)
            {
                foreach (var kv in _surfaces.ToArray())
                {
                    if (_surfaces.TryRemove(kv.Key, out var surface))
                    {
                        try { surface.Close(); } catch { }
                    }
                }
            }
        };
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        // Immediately re-sample and redraw Explorer tags the moment Windows switches Light/Dark theme
        ForceRefreshNow();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        // Re-align overlay immediately when display resolution/scaling settles after boot or monitor switch
        ForceRefreshNow();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        // 开机自启时系统缩放可能晚于程序启动生效，DPI 变化后必须重新计算坐标与字号
        base.OnDpiChanged(oldDpi, newDpi);
        ForceRefreshNow();
    }

    public event Action<IntPtr>? HandleReady;

    public void ForceRefreshNow()
    {
        if (_isManager)
        {
            foreach (var surface in _surfaces.Values)
                surface.ForceRefreshNow();
            return;
        }

        _inspector.ResetHandles();
        _lastRenderSignature = "";
        _forceRedraw = true;
    }

    public void ApplySettings()
    {
        if (_isManager)
        {
            foreach (var surface in _surfaces.Values)
                surface.ApplySettings();
            return;
        }

        if (!_store.Settings.Enabled)
        {
            Dispatcher.BeginInvoke(() =>
            {
                HideOverlay();
                _lastRenderSignature = "";
            });
        }
        else
        {
            _forceRedraw = true;
        }
    }

    private void HideOverlay()
    {
        OverlayCanvas.Children.Clear();
        OverlayCanvas.Clip = null;
        Visibility = Visibility.Hidden;
        _renderedVisible = false;
    }

    // 看门狗只做 Win32 检查和隐藏，不依赖 UIA，轮询线程万一卡死也不会留下过期标签
    internal void WatchdogCheck(long nowTicks)
    {
        if (_isManager) return;

        long hb = Volatile.Read(ref _lastHeartbeatTicks);
        bool stuck = hb != 0 && nowTicks - hb > 2000;
        bool targetGone = !ExplorerInspector.IsTargetWindowUsable(_boundTargetHwnd);
        if (!stuck && !targetGone) return;
        if (!_renderedVisible && !stuck) return;

        _lastRenderSignature = "";
        _forceRedraw = true;
        if (Interlocked.Exchange(ref _watchdogHidePending, 1) != 0) return;

        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _watchdogHidePending, 0);
            long hb2 = Volatile.Read(ref _lastHeartbeatTicks);
            bool stillStuck = hb2 != 0 && Environment.TickCount64 - hb2 > 2000;
            bool stillGone = !ExplorerInspector.IsTargetWindowUsable(_boundTargetHwnd);
            if ((stillStuck || stillGone) && _renderedVisible)
                HideOverlay();
        });
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _overlayHwnd = new WindowInteropHelper(this).Handle;

        int exStyle = GetWindowLong(_overlayHwnd, GWL_EXSTYLE);
        SetWindowLong(
            _overlayHwnd,
            GWL_EXSTYLE,
            exStyle | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);

        Visibility = Visibility.Hidden;

        if (_isManager)
        {
            HandleReady?.Invoke(_overlayHwnd);

            var manager = new Thread(ManagerLoop)
            {
                IsBackground = true,
                Name = "ExplorerOverlayManager"
            };
            manager.SetApartmentState(ApartmentState.STA);
            manager.Start();
            return;
        }

        var worker = new Thread(PollLoop)
        {
            IsBackground = true,
            Name = "ExplorerOverlayPoll"
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    // 常驻模式可同时跟踪多个资源管理器窗口，每个窗口分配一个独立透明覆盖层
    private void ManagerLoop()
    {
        var tracked = new HashSet<IntPtr>();
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                bool persistent = _store.Settings.OverlayPersistent;
                IntPtr fgExplorer = ExplorerInspector.GetForegroundExplorerHwnd();
                if (fgExplorer != IntPtr.Zero)
                    tracked.Add(fgExplorer);

                if (!persistent)
                {
                    tracked.Clear();
                    if (fgExplorer != IntPtr.Zero)
                        tracked.Add(fgExplorer);
                }

                foreach (var h in tracked.ToList())
                {
                    if (!ExplorerInspector.IsExplorerWindow(h))
                        tracked.Remove(h);
                }

                foreach (var kv in _surfaces.ToArray())
                {
                    if (!tracked.Contains(kv.Key) && _surfaces.TryRemove(kv.Key, out var stale))
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            try { stale.Close(); } catch { }
                        });
                    }
                }

                foreach (var h in tracked)
                {
                    if (_surfaces.ContainsKey(h))
                        continue;

                    Dispatcher.Invoke(() =>
                    {
                        if (_cts.IsCancellationRequested || _surfaces.ContainsKey(h) ||
                            !ExplorerInspector.IsExplorerWindow(h))
                            return;

                        var surface = new OverlayWindow(_store, _explainer, h);
                        _surfaces[h] = surface;
                        surface.Show();
                    });
                }

                long nowTicks = Environment.TickCount64;
                foreach (var surface in _surfaces.Values)
                {
                    try { surface.WatchdogCheck(nowTicks); } catch { }
                }

                Thread.Sleep(110);
            }
            catch
            {
                Thread.Sleep(180);
            }
        }
    }

    private void PollLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                Volatile.Write(ref _lastHeartbeatTicks, Environment.TickCount64);

                if (!_store.Settings.Enabled)
                {
                    Thread.Sleep(180);
                    continue;
                }

                long captureStartTicks = Environment.TickCount64;
                var snapshot = _inspector.CaptureExplorer(
                    _boundTargetHwnd, _overlayHwnd, _store.Settings.OverlayPersistent);
                long captureEndTicks = Environment.TickCount64;
                Volatile.Write(ref _lastHeartbeatTicks, captureEndTicks);

                // 抓取耗时过长说明 UIA/窗口状态可能已过期，丢弃结果重新抓取，避免画出旧位置
                if (captureEndTicks - captureStartTicks > 1200)
                {
                    Thread.Sleep(20);
                    continue;
                }

                if (snapshot == null || snapshot.Items.Count == 0)
                {
                    if (_lastRenderSignature != "")
                    {
                        _lastRenderSignature = "";
                        Dispatcher.BeginInvoke(HideOverlay);
                    }
                    Thread.Sleep(110);
                    continue;
                }

                // Always force real-time per-row pixel luminance sampling (100% independent of Dashboard theme!)
                var rowVisuals = SampleRowBackgrounds(snapshot.ViewportPx, snapshot.Items);
                var translateMode = _store.Settings.FileNameTranslateMode;
                var folderTranslateMode = _store.Settings.FolderNameTranslateMode;

                var drawList = new List<OverlayRow>(snapshot.Items.Count);
                var sigBuilder = new System.Text.StringBuilder(512);
                sigBuilder.Append(snapshot.ViewportPx.Left).Append(',')
                          .Append(snapshot.ViewportPx.Top).Append(',')
                          .Append(snapshot.ViewportPx.Width).Append(',')
                          .Append(snapshot.ViewportPx.Height).Append('|')
                          .Append((int)translateMode).Append(':')
                          .Append((int)folderTranslateMode).Append('|');

                foreach (var occ in snapshot.OccludingRectsPx)
                {
                    sigBuilder.Append('O').Append((int)occ.Left).Append(',')
                              .Append((int)occ.Top).Append(',')
                              .Append((int)occ.Width).Append(',')
                              .Append((int)occ.Height).Append(';');
                }
                sigBuilder.Append('|');

                for (int i = 0; i < snapshot.Items.Count; i++)
                {
                    var item = snapshot.Items[i];
                    var visual = i < rowVisuals.Length
                        ? rowVisuals[i]
                        : (FallbackRowColor(), IsWindowsAppsDarkTheme());
                    bool darkRow = visual.Item2;

                    FolderHint? hint = null;
                    string? translation = null;

                    if (item.IsFolder)
                    {
                        if (folderTranslateMode == FileNameTranslateMode.Replace)
                        {
                            // 与文件替代模式一致：只显示译名，不再追加说明标签
                            translation = _explainer.Translator.GetTranslation(item.Name, item.FullPath, isFolder: true);
                            if (string.IsNullOrEmpty(translation)) continue;
                        }
                        else
                        {
                            hint = _explainer.GetOrRequestHint(item.Name, item.FullPath);
                            if (folderTranslateMode != FileNameTranslateMode.Off)
                                translation = _explainer.Translator.GetTranslation(item.Name, item.FullPath, isFolder: true);
                            if (hint == null && string.IsNullOrEmpty(translation)) continue;
                        }
                    }
                    else
                    {
                        if (translateMode == FileNameTranslateMode.Off) continue;
                        translation = _explainer.Translator.GetTranslation(item.Name, item.FullPath);
                        if (string.IsNullOrEmpty(translation)) continue;
                    }

                    drawList.Add(new OverlayRow(item, hint, translation, darkRow, visual.Item1));
                    // Row background color is part of the signature so selection/hover highlight changes repaint the mask
                    sigBuilder.Append(item.IsFolder ? 'D' : 'F').Append(item.Name).Append(':')
                              .Append((int)item.RowTopPx).Append(':')
                              .Append((int)item.NameColumnRightPx).Append(':')
                              .Append(darkRow ? 'D' : 'L').Append(':')
                              .Append(visual.Item1.ToArgb()).Append(':')
                              .Append(hint != null ? hint.Text : "").Append(':')
                              .Append(translation ?? "").Append(':')
                              .Append(hint != null ? (int)hint.Tone : 0).Append(';');
                }

                string sig = sigBuilder.ToString();
                var targetHwnd = snapshot.ExplorerHwnd;
                if (_forceRedraw || sig != _lastRenderSignature)
                {
                    _forceRedraw = false;
                    _lastRenderSignature = sig;
                    var capturedViewport = snapshot.ViewportPx;
                    var capturedOccluders = snapshot.OccludingRectsPx;
                    Dispatcher.BeginInvoke(() => RenderOverlay(targetHwnd, capturedViewport, drawList, capturedOccluders));
                }

                Thread.Sleep(55);
            }
            catch
            {
                Thread.Sleep(150);
            }
        }
    }

    private static (System.Drawing.Color Bg, bool IsDark)[] SampleRowBackgrounds(Rect viewportPx, List<VisibleFolderItem> items)
    {
        var flags = new (System.Drawing.Color Bg, bool IsDark)[items.Count];
        if (items.Count == 0) return flags;

        // Single 1px vertical BitBlt at the left margin of the row highlight band
        // (strictly left of the folder icon and left of our overlay tags)
        int vpTop = (int)Math.Floor(viewportPx.Top);
        int vpHeight = Math.Clamp((int)Math.Ceiling(viewportPx.Height), 1, 4096);
        int sampleX = (int)Math.Round(items[0].RowLeftPx) + 3;

        try
        {
            using var strip = new Bitmap(1, vpHeight, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(strip))
            {
                g.CopyFromScreen(sampleX, vpTop, 0, 0, new System.Drawing.Size(1, vpHeight), CopyPixelOperation.SourceCopy);
            }

            for (int i = 0; i < items.Count; i++)
            {
                int relY = (int)Math.Round(items[i].RowTopPx + items[i].RowHeightPx * 0.5) - vpTop;
                relY = Math.Clamp(relY, 0, vpHeight - 1);
                var c = strip.GetPixel(0, relY);
                double luma = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
                flags[i] = (System.Drawing.Color.FromArgb(255, c.R, c.G, c.B), luma < 140.0);
            }
        }
        catch
        {
            bool fallbackDark = IsWindowsAppsDarkTheme();
            var fallbackColor = FallbackRowColor();
            Array.Fill(flags, (fallbackColor, fallbackDark));
        }

        return flags;
    }

    private static System.Drawing.Color FallbackRowColor()
    {
        return IsWindowsAppsDarkTheme()
            ? System.Drawing.Color.FromArgb(255, 32, 32, 32)
            : System.Drawing.Color.FromArgb(255, 255, 255, 255);
    }

    private void RenderOverlay(
        IntPtr explorerHwnd,
        Rect viewportPx,
        List<OverlayRow> rows,
        List<Rect> occludingRectsPx)
    {
        if (rows.Count == 0 || !_store.Settings.Enabled)
        {
            HideOverlay();
            return;
        }

        if (Visibility != Visibility.Visible)
            Visibility = Visibility.Visible;
        _renderedVisible = true;

        // Position overlay in EXACT physical screen pixels via Win32 SetWindowPos so
        // early-boot DPI mismatch or mixed-DPI multi-monitor setups can NEVER shift the overlay!
        int pxLeft = (int)Math.Round(viewportPx.Left);
        int pxTop = (int)Math.Round(viewportPx.Top);
        int pxWidth = Math.Max(1, (int)Math.Round(viewportPx.Width));
        int pxHeight = Math.Max(1, (int)Math.Round(viewportPx.Height));

        if (_overlayHwnd != IntPtr.Zero)
        {
            SetWindowPos(
                _overlayHwnd,
                IntPtr.Zero,
                pxLeft,
                pxTop,
                pxWidth,
                pxHeight,
                SWP_NOACTIVATE | SWP_NOZORDER);
        }

        // Convert physical pixel offsets into THIS overlay window's own live WPF DIP coordinate space
        var m = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice;
        double scaleX = (m.HasValue && m.Value.M11 > 0.1) ? m.Value.M11 : 1.0;
        double scaleY = (m.HasValue && m.Value.M22 > 0.1) ? m.Value.M22 : 1.0;

        double canvasWidthDip = pxWidth / scaleX;
        double canvasHeightDip = pxHeight / scaleY;

        // Punch out exact rectangles of any native tooltips / menus / topmost windows covering Explorer
        if (occludingRectsPx.Count == 0)
        {
            OverlayCanvas.Clip = null;
        }
        else
        {
            Geometry clipGeom = new RectangleGeometry(new Rect(0, 0, canvasWidthDip, canvasHeightDip));
            foreach (var occPx in occludingRectsPx)
            {
                var localRect = new Rect(
                    (occPx.Left - pxLeft) / scaleX,
                    (occPx.Top - pxTop) / scaleY,
                    occPx.Width / scaleX,
                    occPx.Height / scaleY);

                clipGeom = new CombinedGeometry(
                    GeometryCombineMode.Exclude,
                    clipGeom,
                    new RectangleGeometry(localRect));
            }
            clipGeom.Freeze();
            OverlayCanvas.Clip = clipGeom;
        }

        OverlayCanvas.Children.Clear();

        var s = _store.Settings;
        double tagOpacity = Math.Clamp(s.TagOpacity, 0.25, 1.0);
        double desiredFontSize = Math.Clamp(s.TagFontSize, 9.0, 14.0);
        double tagGap = Math.Clamp(s.TagGapPx, 4.0, 32.0);
        bool isMinimalText = s.VisualStyle == TagVisualStyle.MinimalText;

        foreach (var row in rows)
        {
            var item = row.Item;
            double textLeftLocal = (item.TextLeftPx - pxLeft) / scaleX;
            double rowTopLocal = (item.RowTopPx - pxTop) / scaleY;
            double rowHeightLocal = item.RowHeightPx / scaleY;
            double nameColRightLocal = (item.NameColumnRightPx - pxLeft) / scaleX;

            // Clamp font size to row height so text can NEVER become oversized on any DPI/monitor
            double maxSafeFont = Math.Max(8.5, rowHeightLocal * 0.46);
            double tagFontSize = Math.Min(desiredFontSize, maxSafeFont);
            double explorerNameFontSize = Math.Min(12.0, Math.Max(9.0, rowHeightLocal * 0.48));

            if (!item.IsFolder)
            {
                string translation = row.Translation ?? "";
                if (translation.Length == 0) continue;

                if (s.FileNameTranslateMode == FileNameTranslateMode.Replace)
                {
                    AddReplacedFileName(item, translation, row, textLeftLocal, rowTopLocal,
                        rowHeightLocal, nameColRightLocal, explorerNameFontSize);
                }
                else
                {
                    double nameWidthDip = MeasureTextWidth(item.Name, explorerNameFontSize, scaleX);
                    double tagLeftLocal = textLeftLocal + nameWidthDip + tagGap;
                    double availableWidth = (nameColRightLocal - 8.0) - tagLeftLocal;
                    if (availableWidth < 48) continue;

                    var tagEl = BuildTagElement(translation, HintTone.Normal, row.IsDarkRow,
                        availableWidth, rowHeightLocal, tagOpacity, tagFontSize, isMinimalText);
                    double topLocal = rowTopLocal + Math.Max(0, (rowHeightLocal - tagEl.DesiredSize.Height) / 2.0);
                    Canvas.SetLeft(tagEl, tagLeftLocal);
                    Canvas.SetTop(tagEl, topLocal);
                    OverlayCanvas.Children.Add(tagEl);
                }
                continue;
            }

            var hint = row.Hint;
            string folderTranslation = row.Translation ?? "";
            bool replaceFolderName = s.FolderNameTranslateMode == FileNameTranslateMode.Replace
                                     && folderTranslation.Length > 0;
            bool suffixFolderTranslation = s.FolderNameTranslateMode == FileNameTranslateMode.Suffix
                                           && folderTranslation.Length > 0;

            if (replaceFolderName)
            {
                AddReplacedName(item, folderTranslation, row, textLeftLocal, rowTopLocal,
                    rowHeightLocal, nameColRightLocal, explorerNameFontSize);
            }
            if (hint == null && !suffixFolderTranslation) continue;

            string measureName = replaceFolderName ? folderTranslation : item.Name;
            double nameWidth = MeasureTextWidth(measureName, explorerNameFontSize, scaleX);
            double cursorLocal = textLeftLocal + nameWidth + tagGap;
            double maxRightLocal = nameColRightLocal - 8.0;

            if (suffixFolderTranslation)
            {
                double availableTransWidth = maxRightLocal - cursorLocal;
                if (availableTransWidth >= 48)
                {
                    var transEl = BuildTagElement(folderTranslation, HintTone.Normal, row.IsDarkRow,
                        availableTransWidth, rowHeightLocal, tagOpacity, tagFontSize, isMinimalText);
                    double transTopLocal = rowTopLocal + Math.Max(0, (rowHeightLocal - transEl.DesiredSize.Height) / 2.0);
                    Canvas.SetLeft(transEl, cursorLocal);
                    Canvas.SetTop(transEl, transTopLocal);
                    OverlayCanvas.Children.Add(transEl);
                    cursorLocal += Math.Min(availableTransWidth, transEl.DesiredSize.Width) + tagGap;
                }
            }

            if (hint == null) continue;

            double availableHintWidth = maxRightLocal - cursorLocal;
            // Skip inline hint if name/translation is too long (avoid colliding with Modified Date column)
            if (availableHintWidth < 48)
                continue;

            var hintEl = BuildTagElement(hint.Text, hint.Tone, row.IsDarkRow,
                availableHintWidth, rowHeightLocal, tagOpacity, tagFontSize, isMinimalText);
            double hintTopLocal = rowTopLocal + Math.Max(0, (rowHeightLocal - hintEl.DesiredSize.Height) / 2.0);
            Canvas.SetLeft(hintEl, cursorLocal);
            Canvas.SetTop(hintEl, hintTopLocal);
            OverlayCanvas.Children.Add(hintEl);
        }
    }

    private static FrameworkElement BuildTagElement(
        string text, HintTone tone, bool isDarkRow, double availableWidth, double rowHeightLocal,
        double opacity, double fontSize, bool isMinimalText)
    {
        var (bgBrush, fgBrush) = GetToneBrushes(tone, isDarkRow);

        var tb = new TextBlock
        {
            Text = text,
            FontFamily = ExplorerTypeface.FontFamily,
            FontSize = fontSize,
            Foreground = fgBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = Math.Max(20, availableWidth - (isMinimalText ? 4 : 12)),
            VerticalAlignment = VerticalAlignment.Center
        };

        FrameworkElement element;
        if (isMinimalText)
        {
            tb.Opacity = opacity;
            element = tb;
        }
        else
        {
            element = new Border
            {
                Background = bgBrush,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                Child = tb,
                Opacity = opacity
            };
        }

        element.Measure(new System.Windows.Size(Math.Max(1, availableWidth), Math.Max(1, rowHeightLocal)));
        return element;
    }

    private void AddReplacedFileName(
        VisibleFolderItem item, string translation, OverlayRow row,
        double textLeftLocal, double rowTopLocal, double rowHeightLocal, double nameColRightLocal,
        double fontSize)
    {
        string ext = "";
        if (!string.IsNullOrEmpty(item.FullPath))
        {
            try
            {
                string actual = Path.GetFileName(item.FullPath);
                // 只有当资源管理器确实显示了扩展名时才把扩展名拼回去
                if (actual.Equals(item.Name, StringComparison.OrdinalIgnoreCase))
                    ext = Path.GetExtension(actual);
            }
            catch { }
        }
        else
        {
            ext = Path.GetExtension(item.Name);
        }
        string display = translation + ext;

        AddReplacedName(item, display, row, textLeftLocal, rowTopLocal, rowHeightLocal, nameColRightLocal, fontSize);
    }

    private void AddReplacedName(
        VisibleFolderItem item, string display, OverlayRow row,
        double textLeftLocal, double rowTopLocal, double rowHeightLocal, double nameColRightLocal,
        double fontSize)
    {
        // Inset 1px vertically so Explorer's row borders/highlight edges stay intact
        double left = Math.Max(0, textLeftLocal - 3);
        double width = nameColRightLocal - 6 - left;
        double height = Math.Max(10, rowHeightLocal - 2);
        if (width < 16) return;

        var bgBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(
            row.RowBg.A, row.RowBg.R, row.RowBg.G, row.RowBg.B));
        System.Windows.Media.Brush fgBrush = row.IsDarkRow
            ? System.Windows.Media.Brushes.White
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(17, 24, 39));

        var tb = new TextBlock
        {
            Text = display,
            FontFamily = ExplorerTypeface.FontFamily,
            FontSize = fontSize,
            Foreground = fgBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = Math.Max(12, width - 8),
            Margin = new Thickness(4, 0, 2, 0)
        };

        var patch = new Border
        {
            Background = bgBrush,
            Width = width,
            Height = height,
            Child = tb,
            SnapsToDevicePixels = true
        };

        Canvas.SetLeft(patch, left);
        Canvas.SetTop(patch, rowTopLocal + 1);
        OverlayCanvas.Children.Add(patch);
    }

    private static double MeasureTextWidth(string text, double fontSize, double pixelsPerDip)
    {
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            System.Windows.FlowDirection.LeftToRight,
            ExplorerTypeface,
            fontSize,
            System.Windows.Media.Brushes.Black,
            pixelsPerDip);

        return ft.WidthIncludingTrailingWhitespace;
    }

    public static bool IsWindowsAppsDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val)
                return val == 0;
        }
        catch { }
        return false;
    }

    private static (System.Windows.Media.Brush Bg, System.Windows.Media.Brush Fg) GetToneBrushes(HintTone tone, bool darkBg)
    {
        if (darkBg)
        {
            return tone switch
            {
                HintTone.CacheWarning => (
                    new SolidColorBrush(System.Windows.Media.Color.FromArgb(52, 245, 158, 11)),
                    new SolidColorBrush(System.Windows.Media.Color.FromRgb(253, 224, 71))),
                HintTone.Personal => (
                    new SolidColorBrush(System.Windows.Media.Color.FromArgb(48, 96, 165, 250)),
                    new SolidColorBrush(System.Windows.Media.Color.FromRgb(191, 219, 254))),
                HintTone.Protected => (
                    new SolidColorBrush(System.Windows.Media.Color.FromArgb(48, 168, 85, 247)),
                    new SolidColorBrush(System.Windows.Media.Color.FromRgb(233, 213, 255))),
                HintTone.GameOrApp => (
                    new SolidColorBrush(System.Windows.Media.Color.FromArgb(42, 148, 163, 184)),
                    new SolidColorBrush(System.Windows.Media.Color.FromRgb(226, 232, 240))),
                _ => (
                    new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 148, 163, 184)),
                    new SolidColorBrush(System.Windows.Media.Color.FromRgb(226, 232, 240)))
            };
        }

        // Crisp high-readability palette for light/white list backgrounds
        return tone switch
        {
            HintTone.CacheWarning => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(30, 217, 119, 6)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(146, 64, 14))),
            HintTone.Personal => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(26, 37, 99, 235)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 64, 175))),
            HintTone.Protected => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(26, 126, 34, 206)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(107, 33, 168))),
            HintTone.GameOrApp => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(24, 71, 85, 105)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(51, 65, 85))),
            HintTone.System => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(22, 100, 116, 139)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(71, 85, 105))),
            HintTone.Empty => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(20, 100, 116, 139)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 116, 139))),
            _ => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(22, 71, 85, 105)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(55, 65, 81)))
        };
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
}
