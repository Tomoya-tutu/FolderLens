using System.Drawing;
using System.IO;
using System.Windows;
using WinForms = System.Windows.Forms;

namespace FolderHintOverlay;

public partial class App : System.Windows.Application
{
    private const string MutexName = "FolderHintOverlay_SingleInstance_Mutex_v1";
    private const string ShowEventName = "FolderHintOverlay_ShowDashboard_Event_v1";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showDashboardEvent;
    private readonly CancellationTokenSource _ipcCts = new();

    private AppDataStore? _store;
    private FolderExplainer? _explainer;
    private OverlayWindow? _overlayWindow;
    private DashboardWindow? _dashboardWindow;
    private GlobalHotkeyManager? _hotkeys;
    private WinForms.NotifyIcon? _trayIcon;

    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "error.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        // DPI 感知（PerMonitorV2）已在 app.manifest 中声明，进程启动即生效，
        // 这样开机自启时系统缩放晚于程序启动也能正常跟随，不再锁死 96 DPI 导致字体发糊。

        // Single-instance check: if already running, wake existing dashboard and exit
        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ShowEventName);
                ev.Set();
            }
            catch { }
            Shutdown();
            return;
        }

        _showDashboardEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        StartShowDashboardListener();

        DispatcherUnhandledException += (_, args) =>
        {
            try { File.AppendAllText(LogPath, $"[{DateTime.Now}] Dispatcher: {args.Exception}\r\n"); } catch { }
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            try { File.AppendAllText(LogPath, $"[{DateTime.Now}] Domain: {args.ExceptionObject}\r\n"); } catch { }
        };

        base.OnStartup(e);

        _store = new AppDataStore();
        StartupManager.RefreshPathIfEnabled();
        _explainer = new FolderExplainer(_store);
        _hotkeys = new GlobalHotkeyManager();

        _hotkeys.ToggleOverlayPressed += ToggleOverlayEnabled;
        _hotkeys.ForceRefreshPressed += ForceRefreshOverlay;
        _hotkeys.OpenDashboardPressed += ToggleDashboardVisibility;

        _overlayWindow = new OverlayWindow(_store, _explainer);
        _overlayWindow.HandleReady += hwnd =>
        {
            _hotkeys.Attach(hwnd);
            _hotkeys.ApplySettings(_store.Settings);
            _dashboardWindow?.RefreshHotkeyStatus();
        };
        _overlayWindow.Show();

        _dashboardWindow = new DashboardWindow(_store, _explainer, _overlayWindow, _hotkeys, Shutdown);
        SetupTrayIcon();

        // Open control panel on startup unless --minimized is passed
        if (!e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)))
        {
            ShowDashboard();
        }
    }

    private void StartShowDashboardListener()
    {
        var t = new Thread(() =>
        {
            while (!_ipcCts.IsCancellationRequested)
            {
                if (_showDashboardEvent?.WaitOne(400) == true)
                {
                    Dispatcher.BeginInvoke(ShowDashboard);
                }
            }
        })
        { IsBackground = true };
        t.Start();
    }

    private void ToggleOverlayEnabled()
    {
        if (_store == null) return;
        _store.Settings.Enabled = !_store.Settings.Enabled;
        _store.SaveSettings();
        _overlayWindow?.ApplySettings();
        if (_store.Settings.Enabled)
            _overlayWindow?.ForceRefreshNow();
        _dashboardWindow?.UpdateHeaderStatus();
    }

    private void ForceRefreshOverlay()
    {
        if (_store == null) return;
        if (!_store.Settings.Enabled)
        {
            _store.Settings.Enabled = true;
            _store.SaveSettings();
            _dashboardWindow?.UpdateHeaderStatus();
        }
        _overlayWindow?.ForceRefreshNow();
    }

    private void ToggleDashboardVisibility()
    {
        if (_dashboardWindow == null) return;
        if (_dashboardWindow.IsVisible && _dashboardWindow.IsActive)
            _dashboardWindow.Hide();
        else
            ShowDashboard();
    }

    private void ShowDashboard()
    {
        if (_dashboardWindow == null) return;
        if (!_dashboardWindow.IsVisible)
            _dashboardWindow.Show();
        if (_dashboardWindow.WindowState == WindowState.Minimized)
            _dashboardWindow.WindowState = WindowState.Normal;
        _dashboardWindow.Activate();
        _dashboardWindow.Topmost = true;
        _dashboardWindow.Topmost = false;
        _dashboardWindow.UpdateHeaderStatus();
    }

    private void SetupTrayIcon()
    {
        var menu = new WinForms.ContextMenuStrip();

        var openPanelItem = new WinForms.ToolStripMenuItem("打开控制面板");
        openPanelItem.Font = new Font(openPanelItem.Font, System.Drawing.FontStyle.Bold);
        openPanelItem.Click += (_, _) => ShowDashboard();
        menu.Items.Add(openPanelItem);

        var toggleItem = new WinForms.ToolStripMenuItem("暂停/恢复标签显示");
        toggleItem.Click += (_, _) =>
        {
            if (_store == null) return;
            _store.Settings.Enabled = !_store.Settings.Enabled;
            _store.SaveSettings();
            _overlayWindow?.ApplySettings();
            _dashboardWindow?.UpdateHeaderStatus();
        };
        menu.Items.Add(toggleItem);

        var persistentItem = new WinForms.ToolStripMenuItem("常驻显示（失焦不隐藏）")
        {
            CheckOnClick = true,
            Checked = _store?.Settings.OverlayPersistent ?? true
        };
        persistentItem.Click += (_, _) =>
        {
            if (_store == null) return;
            _store.Settings.OverlayPersistent = persistentItem.Checked;
            _store.SaveSettings();
            _overlayWindow?.ApplySettings();
            _dashboardWindow?.SyncPersistentCheckbox();
        };
        menu.Opening += (_, _) => persistentItem.Checked = _store?.Settings.OverlayPersistent ?? true;
        menu.Items.Add(persistentItem);

        menu.Items.Add(new WinForms.ToolStripSeparator());

        var autoStartItem = new WinForms.ToolStripMenuItem("开机自动启动")
        {
            CheckOnClick = true,
            Checked = StartupManager.IsEnabled()
        };
        autoStartItem.Click += (_, _) =>
        {
            var (ok, _) = StartupManager.SetEnabled(autoStartItem.Checked);
            if (!ok) autoStartItem.Checked = StartupManager.IsEnabled();
            _dashboardWindow?.SyncAutoStartCheckbox();
        };
        menu.Opening += (_, _) => autoStartItem.Checked = StartupManager.IsEnabled();
        menu.Items.Add(autoStartItem);

        var clearCacheItem = new WinForms.ToolStripMenuItem("清空自动缓存并重算");
        clearCacheItem.Click += (_, _) => _explainer?.ClearCache(keepManual: true);
        menu.Items.Add(clearCacheItem);

        menu.Items.Add(new WinForms.ToolStripSeparator());

        var exitItem = new WinForms.ToolStripMenuItem("退出程序");
        exitItem.Click += (_, _) => Shutdown();
        menu.Items.Add(exitItem);

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = SystemIcons.Information,
            Visible = true,
            Text = "AI 文件夹说明 (双击打开面板)",
            ContextMenuStrip = menu
        };

        _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(ShowDashboard);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _ipcCts.Cancel();
        _explainer?.Translator.Dispose();
        _store?.SaveSettings();
        _store?.SaveCache(force: true);
        _store?.SaveTranslations(force: true);

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _hotkeys?.Dispose();
        _dashboardWindow?.ForceClose();
        _overlayWindow?.Close();
        _showDashboardEvent?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
