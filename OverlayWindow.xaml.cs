using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace FolderHintOverlay;

public partial class OverlayWindow : Window
{
    private readonly AppDataStore _store;
    private readonly FolderExplainer _explainer;
    private readonly ExplorerInspector _inspector = new();
    private readonly CancellationTokenSource _cts = new();

    private volatile bool _forceRedraw;
    private string _lastRenderSignature = "";
    private IntPtr _overlayHwnd;

    private static readonly Typeface ExplorerTypeface = new(
        new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI"),
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);

    public OverlayWindow(AppDataStore store, FolderExplainer explainer)
    {
        InitializeComponent();
        _store = store;
        _explainer = explainer;
        _explainer.HintUpdated += () => _forceRedraw = true;
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _cts.Cancel();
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
        _inspector.ResetHandles();
        _lastRenderSignature = "";
        _forceRedraw = true;
    }

    public void ApplySettings()
    {
        if (!_store.Settings.Enabled)
        {
            Dispatcher.BeginInvoke(() =>
            {
                OverlayCanvas.Children.Clear();
                Visibility = Visibility.Hidden;
                _lastRenderSignature = "";
            });
        }
        else
        {
            _forceRedraw = true;
        }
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
        HandleReady?.Invoke(_overlayHwnd);

        var worker = new Thread(PollLoop)
        {
            IsBackground = true,
            Name = "ExplorerOverlayPoll"
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    private void PollLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                if (!_store.Settings.Enabled)
                {
                    Thread.Sleep(180);
                    continue;
                }

                var snapshot = _inspector.CaptureActiveExplorer(_overlayHwnd);

                if (snapshot == null || snapshot.Items.Count == 0)
                {
                    if (_lastRenderSignature != "")
                    {
                        _lastRenderSignature = "";
                        Dispatcher.BeginInvoke(() =>
                        {
                            OverlayCanvas.Children.Clear();
                            Visibility = Visibility.Hidden;
                        });
                    }
                    Thread.Sleep(110);
                    continue;
                }

                // Always force real-time per-row pixel luminance sampling (100% independent of Dashboard theme!)
                bool[] rowIsDark = SampleRowDarkFlags(snapshot.ViewportPx, snapshot.Items);

                var drawList = new List<(VisibleFolderItem Item, FolderHint Hint, bool IsDarkRow)>(snapshot.Items.Count);
                var sigBuilder = new System.Text.StringBuilder(512);
                sigBuilder.Append(snapshot.ViewportPx.Left).Append(',')
                          .Append(snapshot.ViewportPx.Top).Append(',')
                          .Append(snapshot.ViewportPx.Width).Append(',')
                          .Append(snapshot.ViewportPx.Height).Append('|');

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
                    var hint = _explainer.GetOrRequestHint(item.Name, item.FullPath);
                    if (hint == null) continue;

                    bool darkRow = i < rowIsDark.Length && rowIsDark[i];
                    drawList.Add((item, hint, darkRow));
                    sigBuilder.Append(item.Name).Append(':')
                              .Append((int)item.RowTopPx).Append(':')
                              .Append((int)item.NameColumnRightPx).Append(':')
                              .Append(darkRow ? 'D' : 'L').Append(':')
                              .Append(hint.Text).Append(':')
                              .Append((int)hint.Tone).Append(';');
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

    private static bool[] SampleRowDarkFlags(Rect viewportPx, List<VisibleFolderItem> items)
    {
        var flags = new bool[items.Count];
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
                flags[i] = luma < 140.0;
            }
        }
        catch
        {
            bool fallbackDark = IsWindowsAppsDarkTheme();
            Array.Fill(flags, fallbackDark);
        }

        return flags;
    }

    private void RenderOverlay(
        IntPtr explorerHwnd,
        Rect viewportPx,
        List<(VisibleFolderItem Item, FolderHint Hint, bool IsDarkRow)> items,
        List<Rect> occludingRectsPx)
    {
        if (items.Count == 0 || !_store.Settings.Enabled)
        {
            OverlayCanvas.Children.Clear();
            Visibility = Visibility.Hidden;
            return;
        }

        if (Visibility != Visibility.Visible)
            Visibility = Visibility.Visible;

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

        foreach (var (item, hint, isDarkRow) in items)
        {
            double textLeftLocal = (item.TextLeftPx - pxLeft) / scaleX;
            double rowTopLocal = (item.RowTopPx - pxTop) / scaleY;
            double rowHeightLocal = item.RowHeightPx / scaleY;
            double nameColRightLocal = (item.NameColumnRightPx - pxLeft) / scaleX;

            // Clamp font size to row height so text can NEVER become oversized on any DPI/monitor
            double maxSafeFont = Math.Max(8.5, rowHeightLocal * 0.46);
            double tagFontSize = Math.Min(desiredFontSize, maxSafeFont);
            double explorerNameFontSize = Math.Min(12.0, Math.Max(9.0, rowHeightLocal * 0.48));

            double nameWidthDip = MeasureTextWidth(item.Name, explorerNameFontSize, scaleX);

            double tagLeftLocal = textLeftLocal + nameWidthDip + tagGap;
            double maxRightLocal = nameColRightLocal - 8.0;
            double availableWidth = maxRightLocal - tagLeftLocal;

            // Skip inline tag if folder name is too long (avoid colliding with Modified Date column)
            if (availableWidth < 48)
                continue;

            var (bgBrush, fgBrush) = GetToneBrushes(hint.Tone, isDarkRow);

            var tb = new TextBlock
            {
                Text = hint.Text,
                FontFamily = ExplorerTypeface.FontFamily,
                FontSize = tagFontSize,
                Foreground = fgBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = Math.Max(20, availableWidth - (isMinimalText ? 4 : 12)),
                VerticalAlignment = VerticalAlignment.Center
            };

            FrameworkElement element;
            if (isMinimalText)
            {
                tb.Opacity = tagOpacity;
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
                    Opacity = tagOpacity
                };
            }

            element.Measure(new System.Windows.Size(Math.Max(1, availableWidth), Math.Max(1, rowHeightLocal)));
            double elHeight = element.DesiredSize.Height;
            double topLocal = rowTopLocal + Math.Max(0, (rowHeightLocal - elHeight) / 2.0);

            Canvas.SetLeft(element, tagLeftLocal);
            Canvas.SetTop(element, topLocal);
            OverlayCanvas.Children.Add(element);
        }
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
