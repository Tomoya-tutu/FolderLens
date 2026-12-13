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
        Loaded += OnLoaded;
        Closed += (_, _) => _cts.Cancel();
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

                var drawList = new List<(VisibleFolderItem Item, FolderHint Hint)>(snapshot.Items.Count);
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

                foreach (var item in snapshot.Items)
                {
                    var hint = _explainer.GetOrRequestHint(item.Name, item.FullPath);
                    if (hint == null) continue;

                    drawList.Add((item, hint));
                    sigBuilder.Append(item.Name).Append(':')
                              .Append((int)item.RowTopPx).Append(':')
                              .Append((int)item.NameColumnRightPx).Append(':')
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

    private void RenderOverlay(
        IntPtr explorerHwnd,
        Rect viewportPx,
        List<(VisibleFolderItem Item, FolderHint Hint)> items,
        List<Rect> occludingRectsPx)
    {
        if (items.Count == 0 || !_store.Settings.Enabled)
        {
            OverlayCanvas.Children.Clear();
            Visibility = Visibility.Hidden;
            return;
        }

        uint winDpi = GetDpiForWindow(explorerHwnd);
        double scale = winDpi >= 96 ? winDpi / 96.0 : (PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1.0);

        double vpLeftDip = viewportPx.Left / scale;
        double vpTopDip = viewportPx.Top / scale;
        double vpWidthDip = viewportPx.Width / scale;
        double vpHeightDip = viewportPx.Height / scale;

        Left = vpLeftDip;
        Top = vpTopDip;
        Width = Math.Max(1, vpWidthDip);
        Height = Math.Max(1, vpHeightDip);

        // Punch out exact rectangles of any native tooltips / menus / topmost windows covering Explorer
        if (occludingRectsPx.Count == 0)
        {
            OverlayCanvas.Clip = null;
        }
        else
        {
            Geometry clipGeom = new RectangleGeometry(new Rect(0, 0, Width, Height));
            foreach (var occPx in occludingRectsPx)
            {
                var localRect = new Rect(
                    (occPx.Left / scale) - vpLeftDip,
                    (occPx.Top / scale) - vpTopDip,
                    occPx.Width / scale,
                    occPx.Height / scale);

                clipGeom = new CombinedGeometry(
                    GeometryCombineMode.Exclude,
                    clipGeom,
                    new RectangleGeometry(localRect));
            }
            clipGeom.Freeze();
            OverlayCanvas.Clip = clipGeom;
        }

        if (Visibility != Visibility.Visible)
            Visibility = Visibility.Visible;

        OverlayCanvas.Children.Clear();

        var s = _store.Settings;
        double tagOpacity = Math.Clamp(s.TagOpacity, 0.25, 1.0);
        double tagFontSize = Math.Clamp(s.TagFontSize, 9.0, 14.0);
        double tagGap = Math.Clamp(s.TagGapPx, 4.0, 32.0);
        bool isMinimalText = s.VisualStyle == TagVisualStyle.MinimalText;
        bool isDarkTheme = IsWindowsAppsDarkTheme();

        foreach (var (item, hint) in items)
        {
            double textLeftDip = item.TextLeftPx / scale;
            double rowTopDip = item.RowTopPx / scale;
            double rowHeightDip = item.RowHeightPx / scale;
            double nameColRightDip = item.NameColumnRightPx / scale;

            double nameWidthDip = MeasureTextWidth(item.Name, 12.0, scale);

            double tagLeftLocal = (textLeftDip - vpLeftDip) + nameWidthDip + tagGap;
            double maxRightLocal = (nameColRightDip - vpLeftDip) - 8.0;
            double availableWidth = maxRightLocal - tagLeftLocal;

            // Skip inline tag if folder name is too long (avoid colliding with Modified Date column)
            if (availableWidth < 48)
                continue;

            var (bgBrush, fgBrush) = GetToneBrushes(hint.Tone, isDarkTheme);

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

            element.Measure(new System.Windows.Size(Math.Max(1, availableWidth), Math.Max(1, rowHeightDip)));
            double elHeight = element.DesiredSize.Height;
            double topLocal = (rowTopDip - vpTopDip) + Math.Max(0, (rowHeightDip - elHeight) / 2.0);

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

    private static bool IsWindowsAppsDarkTheme()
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

    private static (System.Windows.Media.Brush Bg, System.Windows.Media.Brush Fg) GetToneBrushes(HintTone tone, bool darkTheme)
    {
        if (darkTheme)
        {
            return tone switch
            {
                HintTone.CacheWarning => (
                    new SolidColorBrush(System.Windows.Media.Color.FromArgb(44, 245, 158, 11)),
                    new SolidColorBrush(System.Windows.Media.Color.FromRgb(252, 211, 77))),
                HintTone.Personal => (
                    new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 96, 165, 250)),
                    new SolidColorBrush(System.Windows.Media.Color.FromRgb(147, 197, 253))),
                HintTone.Protected => (
                    new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 168, 85, 247)),
                    new SolidColorBrush(System.Windows.Media.Color.FromRgb(216, 180, 254))),
                _ => (
                    new SolidColorBrush(System.Windows.Media.Color.FromArgb(34, 203, 213, 225)),
                    new SolidColorBrush(System.Windows.Media.Color.FromRgb(203, 213, 225)))
            };
        }

        return tone switch
        {
            HintTone.CacheWarning => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(26, 217, 119, 6)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(146, 64, 14))),
            HintTone.Personal => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(22, 37, 99, 235)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(55, 85, 140))),
            HintTone.Protected => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(22, 126, 34, 206)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(107, 33, 168))),
            HintTone.GameOrApp => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(20, 107, 114, 128)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(75, 85, 99))),
            HintTone.System => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(20, 100, 116, 139)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 116, 139))),
            HintTone.Empty => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(16, 148, 163, 184)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(120, 130, 145))),
            _ => (
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(18, 100, 116, 139)),
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(85, 95, 110)))
        };
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);
}
