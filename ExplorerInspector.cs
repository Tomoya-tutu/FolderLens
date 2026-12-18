using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;

namespace FolderHintOverlay;

public sealed record VisibleFolderItem(
    string Name,
    string? FullPath,
    bool IsFolder,
    double RowLeftPx,
    double TextLeftPx,
    double RowTopPx,
    double RowHeightPx,
    double NameColumnRightPx);

public sealed record ExplorerSnapshot(
    IntPtr ExplorerHwnd,
    string? CurrentDirectory,
    Rect ViewportPx,
    List<VisibleFolderItem> Items,
    List<Rect> OccludingRectsPx);

public sealed class ExplorerInspector
{
    private IntPtr _lastExplorerHwnd;
    private IntPtr _lastDirectUiHwnd;
    private string _lastWindowTitle = "";
    private string? _cachedDir;
    private DateTime _lastDirCheckUtc = DateTime.MinValue;

    // 常驻模式：记录最近一次激活的资源管理器窗口，失焦后继续跟踪它
    private IntPtr _stickyExplorerHwnd;
    private uint _stickyExplorerPid;

    // 目录内容快照缓存：兼容资源管理器“隐藏已知文件扩展名”时 UIA 名字缺少 .xxx 的情况
    private Dictionary<string, (string FullPath, bool IsFolder)> _dirLookupExact = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, (string FullPath, bool IsFolder)> _dirLookupByDisplay = new(StringComparer.OrdinalIgnoreCase);
    private string? _dirLookupFor;
    private DateTime _dirLookupUtc = DateTime.MinValue;

    public void ResetHandles()
    {
        _lastExplorerHwnd = IntPtr.Zero;
        _lastDirectUiHwnd = IntPtr.Zero;
        _lastWindowTitle = "";
        _cachedDir = null;
        _lastDirCheckUtc = DateTime.MinValue;
        _dirLookupFor = null;
        _dirLookupUtc = DateTime.MinValue;
    }

    private (string FullPath, bool IsFolder)? LookupDirectoryEntry(string dir, string displayName)
    {
        var now = DateTime.UtcNow;
        if (!string.Equals(_dirLookupFor, dir, StringComparison.OrdinalIgnoreCase) ||
            (now - _dirLookupUtc).TotalSeconds > 3.0)
        {
            RefreshDirectoryLookup(dir, now);
        }

        if (_dirLookupExact.TryGetValue(displayName, out var exact))
            return exact;
        if (_dirLookupByDisplay.TryGetValue(displayName, out var byDisplay))
            return byDisplay;

        // 刚新建的文件可能还没进缓存，直接再探测一次
        var candidate = Path.Combine(dir, displayName);
        if (Directory.Exists(candidate)) return (candidate, true);
        if (File.Exists(candidate)) return (candidate, false);
        return null;
    }

    private void RefreshDirectoryLookup(string dir, DateTime now)
    {
        _dirLookupFor = dir;
        _dirLookupUtc = now;
        _dirLookupExact = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
        _dirLookupByDisplay = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var di = new DirectoryInfo(dir);
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = 0
            };

            foreach (var entry in di.EnumerateFileSystemInfos("*", opts))
            {
                if (entry is DirectoryInfo)
                {
                    _dirLookupExact[entry.Name] = (entry.FullName, true);
                }
                else
                {
                    _dirLookupExact[entry.Name] = (entry.FullName, false);
                    string baseName = Path.GetFileNameWithoutExtension(entry.Name);
                    if (!string.IsNullOrEmpty(baseName) && !_dirLookupByDisplay.ContainsKey(baseName))
                        _dirLookupByDisplay[baseName] = (entry.FullName, false);
                }
            }
        }
        catch
        {
            // 目录不可读时保留空表，后续按旧逻辑跳过
        }
    }

    public ExplorerSnapshot? CaptureActiveExplorer(IntPtr ignoreOverlayHwnd, bool keepOnBlur = false)
    {
        IntPtr fg = GetForegroundWindow();
        IntPtr target = IntPtr.Zero;
        bool targetIsForeground = false;

        if (fg != IntPtr.Zero && !IsIconic(fg))
        {
            string fgClass = GetWindowClassName(fg);
            if (string.Equals(fgClass, "CabinetWClass", StringComparison.Ordinal) ||
                string.Equals(fgClass, "#32770", StringComparison.Ordinal))
            {
                target = fg;
                targetIsForeground = true;
                RememberStickyExplorer(fg);
            }
        }

        if (target == IntPtr.Zero)
        {
            if (!keepOnBlur)
                return null;

            target = ResolveStickyExplorer();
            if (target == IntPtr.Zero)
                return null;
        }

        // 所属资源管理器被最小化、关闭或切到其他虚拟桌面时隐藏
        if (!IsWindowVisible(target) || IsIconic(target) || IsWindowCloaked(target))
            return null;

        string cls = GetWindowClassName(target);
        bool isExplorer = string.Equals(cls, "CabinetWClass", StringComparison.Ordinal);
        bool isFileDialog = string.Equals(cls, "#32770", StringComparison.Ordinal);
        if (!isExplorer && !isFileDialog)
        {
            ClearStickyExplorer();
            return null;
        }

        // Hide cleanly while a right-click context menu or popup menu is open
        if (targetIsForeground && IsInMenuMode(fg))
            return null;

        var (directUiHwnd, listElem) = FindActiveListElement(target);
        if (directUiHwnd == IntPtr.Zero || listElem == null)
            return null;

        Rect listRect;
        try
        {
            listRect = listElem.Current.BoundingRectangle;
            if (listRect.IsEmpty || listRect.Width < 50 || listRect.Height < 30)
                return null;
        }
        catch
        {
            return null;
        }

        // Find Header to get exact top clip (below column headers) and Name column right boundary
        double clipTop = listRect.Top;
        double nameColRight = listRect.Right;
        bool isDetailsView = false;

        try
        {
            var header = listElem.FindFirst(
                TreeScope.Children,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Header));

            if (header != null)
            {
                var hRect = header.Current.BoundingRectangle;
                if (!hRect.IsEmpty && hRect.Height > 0)
                {
                    clipTop = Math.Max(clipTop, hRect.Bottom);
                    isDetailsView = true;
                }

                var headerItems = header.FindAll(
                    TreeScope.Children,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.HeaderItem));

                if (headerItems.Count > 0)
                {
                    // First column is usually Name ("名称" / "Name")
                    var firstColRect = headerItems[0].Current.BoundingRectangle;
                    if (!firstColRect.IsEmpty && firstColRect.Right > listRect.Left + 40)
                    {
                        nameColRight = Math.Min(listRect.Right, firstColRect.Right);
                    }
                }
            }
        }
        catch
        {
            // Continue with fallback bounds
        }

        // Only draw inline labels in Details view (where there's a Name column with horizontal space)
        if (!isDetailsView)
            return null;

        var viewport = new Rect(
            listRect.Left,
            clipTop,
            Math.Max(0, listRect.Width),
            Math.Max(0, listRect.Bottom - clipTop));

        if (viewport.Height < 10)
            return null;

        // 重命名输入框激活时完全隐藏覆盖层，绝不遮挡正在编辑的文件名
        if (targetIsForeground && IsInlineRenameActive(viewport))
            return null;

        string? currentDir = isFileDialog
            ? ResolveFileDialogPath(target)
            : GetCurrentDirectoryCached(target);

        var items = new List<VisibleFolderItem>();

        try
        {
            var itemCache = new CacheRequest();
            itemCache.Add(AutomationElement.NameProperty);
            itemCache.Add(AutomationElement.BoundingRectangleProperty);
            itemCache.Add(AutomationElement.IsOffscreenProperty);
            itemCache.TreeScope = TreeScope.Element;

            AutomationElementCollection listItems;
            using (itemCache.Activate())
            {
                listItems = listElem.FindAll(
                    TreeScope.Children,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
            }

            double? cachedNameTextLeft = null;
            double? cachedNameColRight = null;

            foreach (AutomationElement item in listItems)
            {
                Rect rowRect;
                string name;
                try
                {
                    if (item.Cached.IsOffscreen)
                        continue;

                    rowRect = item.Cached.BoundingRectangle;
                    if (rowRect.IsEmpty || rowRect.Bottom <= viewport.Top || rowRect.Top >= viewport.Bottom)
                        continue;

                    name = item.Cached.Name;
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                }
                catch
                {
                    continue;
                }

                string? fullPath = null;
                bool isFolder = false;
                bool fileSystemKnown = false;

                if (!string.IsNullOrEmpty(currentDir))
                {
                    // 资源管理器开启“隐藏已知文件扩展名”时，UIA 名字可能没有 .xxx，
                    // 所以通过目录快照同时匹配完整名与去扩展名显示名，避免漏掉文件
                    var resolved = LookupDirectoryEntry(currentDir, name);
                    if (resolved == null)
                        continue;

                    fullPath = resolved.Value.FullPath;
                    isFolder = resolved.Value.IsFolder;
                    fileSystemKnown = true;
                }

                // Fallback or verify item type via UIA + get exact Name cell Left & Right
                double textLeft = cachedNameTextLeft ?? (rowRect.Left + 36);
                double itemNameColRight = cachedNameColRight ?? nameColRight;

                if (cachedNameTextLeft == null || !fileSystemKnown)
                {
                    try
                    {
                        var subCache = new CacheRequest();
                        subCache.Add(AutomationElement.AutomationIdProperty);
                        subCache.Add(AutomationElement.BoundingRectangleProperty);
                        subCache.Add(ValuePattern.Pattern);
                        subCache.Add(ValuePattern.ValueProperty);
                        subCache.TreeScope = TreeScope.Element;

                        using (subCache.Activate())
                        {
                            var children = item.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition);
                            foreach (AutomationElement child in children)
                            {
                                var autoId = child.Cached.AutomationId;
                                if (autoId == "System.ItemNameDisplay")
                                {
                                    var nr = child.Cached.BoundingRectangle;
                                    if (!nr.IsEmpty && nr.Left > 0)
                                    {
                                        textLeft = nr.Left;
                                        cachedNameTextLeft = nr.Left;
                                        if (nr.Right > nr.Left + 40)
                                        {
                                            itemNameColRight = Math.Min(viewport.Right, nr.Right);
                                            cachedNameColRight = itemNameColRight;
                                        }
                                    }
                                }
                                else if (!fileSystemKnown && autoId == "System.ItemTypeText")
                                {
                                    if (child.TryGetCachedPattern(ValuePattern.Pattern, out var patObj) &&
                                        patObj is ValuePattern vp)
                                    {
                                        var typeText = vp.Cached.Value ?? "";
                                        if (typeText.Contains("文件夹", StringComparison.OrdinalIgnoreCase) ||
                                            typeText.Contains("Folder", StringComparison.OrdinalIgnoreCase))
                                        {
                                            isFolder = true;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Best-effort UIA child inspection
                    }
                }

                items.Add(new VisibleFolderItem(
                    name,
                    fullPath,
                    isFolder,
                    rowRect.Left,
                    textLeft,
                    rowRect.Top,
                    rowRect.Height,
                    itemNameColRight));
            }
        }
        catch
        {
            _lastDirectUiHwnd = IntPtr.Zero;
            return null;
        }

        var occluders = CollectOccludingRectsAbove(
            target, ignoreOverlayHwnd, viewport,
            includeAllAboveWindows: !targetIsForeground, foregroundHwnd: fg);
        return new ExplorerSnapshot(target, currentDir, viewport, items, occluders);
    }

    private void RememberStickyExplorer(IntPtr hwnd)
    {
        if (hwnd == _stickyExplorerHwnd) return;
        GetWindowThreadProcessId(hwnd, out uint pid);
        _stickyExplorerHwnd = hwnd;
        _stickyExplorerPid = pid;
    }

    private void ClearStickyExplorer()
    {
        _stickyExplorerHwnd = IntPtr.Zero;
        _stickyExplorerPid = 0;
    }

    private IntPtr ResolveStickyExplorer()
    {
        var hwnd = _stickyExplorerHwnd;
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        if (!IsWindow(hwnd))
        {
            ClearStickyExplorer();
            return IntPtr.Zero;
        }
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (_stickyExplorerPid != 0 && pid != _stickyExplorerPid)
        {
            ClearStickyExplorer();
            return IntPtr.Zero;
        }
        return hwnd;
    }

    private static bool IsInlineRenameActive(Rect viewport)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused == null) return false;
            if (!focused.Current.ControlType.Equals(ControlType.Edit)) return false;
            var r = focused.Current.BoundingRectangle;
            return !r.IsEmpty && r.IntersectsWith(viewport);
        }
        catch
        {
            return false;
        }
    }

    private static List<Rect> CollectOccludingRectsAbove(
        IntPtr explorerHwnd, IntPtr ignoreOverlayHwnd, Rect viewport,
        bool includeAllAboveWindows = false, IntPtr foregroundHwnd = default)
    {
        var result = new List<Rect>();
        IntPtr cur = GetWindow(explorerHwnd, GW_HWNDPREV);
        int safety = 0;
        double vpArea = Math.Max(1.0, viewport.Width * viewport.Height);

        while (cur != IntPtr.Zero && safety++ < 400)
        {
            if (cur != ignoreOverlayHwnd && IsWindowVisible(cur) && !IsIconic(cur) && !IsWindowCloaked(cur))
            {
                string cls = GetWindowClassName(cur);
                bool isKnownPopup =
                    cls.Equals("tooltips_class32", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("#32768", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("ComboLBox", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("Auto-Suggest Dropdown", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("Xaml_WindowedPopupClass", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("Microsoft.UI.Content.PopupWindowSiteBridge", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("PopupHost", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("DropDown", StringComparison.OrdinalIgnoreCase);

                bool isIgnoredHelper =
                    cls.Equals("IME", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("MSCTFIME UI", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("_SearchEditBoxFakeWindow", StringComparison.OrdinalIgnoreCase);

                int exStyle = GetWindowLong(cur, GWL_EXSTYLE);
                bool isTopmost = (exStyle & WS_EX_TOPMOST) != 0;
                bool isClickThrough = (exStyle & WS_EX_TRANSPARENT) != 0;
                bool isToolWindow = (exStyle & WS_EX_TOOLWINDOW) != 0;
                bool hasTitle = GetWindowTextLength(cur) > 0;
                bool isOwnedByExplorer = GetWindow(cur, GW_OWNER) == explorerHwnd;

                // 常驻模式下资源管理器失焦时，任何位于其上方的普通应用窗口都应遮住标签；
                // 无标题的边框窗口仅当前台窗口本身才计入，避免误把隐藏系统助手当遮挡物
                bool isAboveNormalWindow = includeAllAboveWindows &&
                    !isClickThrough && !isIgnoredHelper &&
                    (hasTitle || (!isToolWindow && cur == foregroundHwnd));

                // Clip known Explorer/WinUI3 popups & menus, visible non-click-through windows owned by
                // this Explorer window (e.g. Win11 XAML flyouts/context menus), real titled topmost windows,
                // or any normal window stacked above the Explorer while it is unfocused (常驻模式)
                // (never clip nameless hidden Win10/11 IME or system helper windows!)
                if (isKnownPopup ||
                    (isOwnedByExplorer && !isClickThrough && !isIgnoredHelper) ||
                    (isTopmost && !isClickThrough && hasTitle) ||
                    isAboveNormalWindow)
                {
                    if (GetWindowRect(cur, out var r))
                    {
                        double w = r.Right - r.Left;
                        double h = r.Bottom - r.Top;
                        if (w > 8 && h > 8)
                        {
                            double pad = (isKnownPopup || isOwnedByExplorer) ? 2.0 : 0.0;
                            var ocRect = new Rect(r.Left - pad, r.Top - pad, w + pad * 2, h + pad * 2);
                            if (ocRect.IntersectsWith(viewport))
                            {
                                // Guard against invisible fullscreen overlays accidentally masking the entire list
                                var inter = Rect.Intersect(ocRect, viewport);
                                double coverRatio = (inter.Width * inter.Height) / vpArea;
                                bool isSuspiciousFullscreenHelper = !isKnownPopup && coverRatio > 0.85 &&
                                    isToolWindow && !isOwnedByExplorer;

                                bool isZeroAlpha = !isKnownPopup && (exStyle & WS_EX_LAYERED) != 0 &&
                                    GetLayeredWindowAttributes(cur, out _, out byte alpha, out uint flags) &&
                                    (flags & LWA_ALPHA) != 0 && alpha == 0;

                                if (!isSuspiciousFullscreenHelper && !isZeroAlpha)
                                    result.Add(ocRect);
                            }
                        }
                    }
                }
            }

            cur = GetWindow(cur, GW_HWNDPREV);
        }

        return result;
    }

    private static bool IsWindowCloaked(IntPtr hwnd)
    {
        try
        {
            int cloaked = 0;
            int hr = DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out cloaked, sizeof(int));
            return hr == 0 && cloaked != 0;
        }
        catch
        {
            return false;
        }
    }

    private (IntPtr DirectUiHwnd, AutomationElement? ListElement) FindActiveListElement(IntPtr explorerHwnd)
    {
        if (explorerHwnd == _lastExplorerHwnd &&
            _lastDirectUiHwnd != IntPtr.Zero &&
            IsWindowVisible(_lastDirectUiHwnd))
        {
            var cachedList = TryFindList(_lastDirectUiHwnd);
            if (cachedList != null)
                return (_lastDirectUiHwnd, cachedList);
        }

        var candidates = new List<IntPtr>();
        EnumChildWindows(explorerHwnd, (child, _) =>
        {
            if (IsWindowVisible(child) && GetWindowClassName(child) == "DirectUIHWND")
                candidates.Add(child);
            return true;
        }, IntPtr.Zero);

        foreach (var dui in candidates)
        {
            var list = TryFindList(dui);
            if (list != null)
            {
                _lastExplorerHwnd = explorerHwnd;
                _lastDirectUiHwnd = dui;
                return (dui, list);
            }
        }

        _lastExplorerHwnd = explorerHwnd;
        _lastDirectUiHwnd = IntPtr.Zero;
        return (IntPtr.Zero, null);
    }

    private static AutomationElement? TryFindList(IntPtr directUiHwnd)
    {
        try
        {
            var root = AutomationElement.FromHandle(directUiHwnd);
            if (root == null) return null;

            return root.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.List));
        }
        catch
        {
            return null;
        }
    }

    private string? ResolveFileDialogPath(IntPtr dialogHwnd)
    {
        // Common File/Folder dialogs (#32770) expose the current path in:
        // Breadcrumb Parent -> ToolbarWindow32 text, e.g. "地址: H:\Endfield_Extract" or "Address: H:\..."
        string? rawAddr = null;

        EnumChildWindows(dialogHwnd, (child, _) =>
        {
            if (!IsWindowVisible(child)) return true;
            if (GetWindowClassName(child) == "ToolbarWindow32")
            {
                string txt = GetWindowTitle(child);
                if (txt.StartsWith("地址:", StringComparison.Ordinal) ||
                    txt.StartsWith("地址：", StringComparison.Ordinal) ||
                    txt.StartsWith("Address:", StringComparison.OrdinalIgnoreCase))
                {
                    rawAddr = txt;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);

        if (string.IsNullOrWhiteSpace(rawAddr))
            return null;

        int colonIdx = rawAddr.IndexOfAny([':', '：']);
        if (colonIdx < 0 || colonIdx + 1 >= rawAddr.Length)
            return null;

        string pathPart = rawAddr[(colonIdx + 1)..].Trim();
        if (string.IsNullOrEmpty(pathPart))
            return null;

        if (Directory.Exists(pathPart))
            return pathPart;

        // Map localized well-known shell folder display names in the address bar
        return pathPart switch
        {
            "桌面" or "Desktop" => Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            "文档" or "Documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "图片" or "Pictures" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "视频" or "Videos" => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            "音乐" or "Music" => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            "下载" or "Downloads" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            _ => null
        };
    }

    private string? GetCurrentDirectoryCached(IntPtr explorerHwnd)
    {
        string title = GetWindowTitle(explorerHwnd);
        bool titleChanged = !string.Equals(title, _lastWindowTitle, StringComparison.Ordinal);

        if (!titleChanged &&
            explorerHwnd == _lastExplorerHwnd &&
            !string.IsNullOrEmpty(_cachedDir) &&
            (DateTime.UtcNow - _lastDirCheckUtc).TotalMilliseconds < 400)
        {
            return _cachedDir;
        }

        _lastWindowTitle = title;
        _lastDirCheckUtc = DateTime.UtcNow;
        _cachedDir = ResolveExplorerPath(explorerHwnd);
        return _cachedDir;
    }

    private static string? ResolveExplorerPath(IntPtr explorerHwnd)
    {
        try
        {
            string windowTitle = GetWindowTitle(explorerHwnd);
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return null;

            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell == null) return null;

            string? fallbackMatch = null;
            foreach (var win in shell.Windows())
            {
                try
                {
                    long hwndVal = (long)win.HWND;
                    if (new IntPtr(hwndVal) != explorerHwnd)
                        continue;

                    string? path = win.Document?.Folder?.Self?.Path as string;
                    if (string.IsNullOrWhiteSpace(path))
                        continue;

                    fallbackMatch ??= path;

                    // In Win11 multi-tab Explorer, match the tab whose folder name is in the window title
                    string folderName = win.Document?.Folder?.Self?.Name as string ?? "";
                    if (!string.IsNullOrEmpty(folderName) &&
                        windowTitle.Contains(folderName, StringComparison.OrdinalIgnoreCase))
                    {
                        return path;
                    }
                }
                catch
                {
                    // Skip non-filesystem shell windows
                }
            }

            return fallbackMatch;
        }
        catch
        {
            return null;
        }
    }

    private static string GetWindowClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetWindowTitle(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static bool IsInMenuMode(IntPtr hwnd)
    {
        uint tid = GetWindowThreadProcessId(hwnd, out _);
        if (tid == 0) return false;

        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(tid, ref info))
            return false;

        // GUI_INMENUMODE (0x04) | GUI_POPUPMENUMODE (0x10)
        return (info.flags & 0x14) != 0;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    private const uint GW_HWNDPREV = 3;
    private const uint GW_OWNER = 4;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const uint LWA_ALPHA = 0x02;
    private const int DWMWA_CLOAKED = 14;

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);
}
