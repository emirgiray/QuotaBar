using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using QuotaBar.Providers;
using static QuotaBar.Native;

namespace QuotaBar;

/// <summary>
/// Pure Win32 tray app: one hidden popup window that owns the tray icon and draws the quota panel with GDI.
/// No WinForms/WPF, so it starts instantly and stays small in memory.
/// </summary>
internal static unsafe class TrayApp
{
    const uint WM_TRAY = WM_APP + 1, WM_REFRESHED = WM_APP + 2;
    const nuint TimerRefresh = 1, TimerRepaint = 2;
    const int MenuShow = 1, MenuRefresh = 2, MenuAutostart = 3, MenuExit = 4, MenuToggleBase = 100, MenuIntervalBase = 200;
    static readonly int[] Intervals = [1, 2, 5, 10];

    static readonly IProvider[] Providers = [new ClaudeProvider(), new CodexProvider(), new AntigravityProvider()];
    static readonly uint[] Accent = [Rgb(217, 119, 87), Rgb(16, 163, 127), Rgb(79, 142, 247)];
    static readonly ProviderResult?[] Results = new ProviderResult?[3];

    // Palette
    static readonly uint CBg = Rgb(24, 25, 28), CCard = Rgb(34, 36, 40), CText = Rgb(232, 233, 236), CSub = Rgb(150, 155, 164),
        CTrack = Rgb(54, 57, 63), CGood = Rgb(76, 195, 138), CWarn = Rgb(242, 184, 75), CBad = Rgb(240, 106, 106), CLink = Rgb(120, 170, 255);

    static nint _hwnd, _icon, _hInst;
    static uint _taskbarCreated;
    static int _refreshing;
    static long _lastHideTick;
    static DateTimeOffset? _lastRefresh;
    static uint _dpi = 96, _fontDpi;
    static nint _fTitle, _fName, _fText, _fBold, _fSmall;
    static RECT _refreshRect;

    public static int Run(bool showOnStart)
    {
        SetProcessDpiAwarenessContext(-4); // per-monitor v2 (also declared in the manifest)
        _hInst = GetModuleHandleW(0);

        fixed (char* cls = "QuotaBarPanel")
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                style = CS_DROPSHADOW,
                lpfnWndProc = &WndProc,
                hInstance = _hInst,
                hCursor = LoadCursorW(0, 32512), // IDC_ARROW
                lpszClassName = cls,
            };
            RegisterClassExW(wc);
        }
        _hwnd = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_TOPMOST, "QuotaBarPanel", "QuotaBar", WS_POPUP, 0, 0, 10, 10, 0, 0, _hInst, 0);
        var round = 2; // DWMWCP_ROUND (Windows 11; ignored on Windows 10)
        DwmSetWindowAttribute(_hwnd, 33, ref round, sizeof(int));

        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        UpdateTrayIcon(add: true);
        SetTimer(_hwnd, TimerRefresh, (uint)Settings.RefreshMinutes * 60_000, 0);
        StartRefresh();
        if (showOnStart) Show();

        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            TranslateMessage(msg);
            DispatchMessageW(msg);
        }
        return 0;
    }

    [UnmanagedCallersOnly]
    static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            switch (msg)
            {
                case WM_PAINT: Paint(hwnd); return 0;
                case WM_ERASEBKGND: return 1;
                case WM_ACTIVATE when (wParam & 0xFFFF) == 0: Hide(); return 0;
                case WM_KEYDOWN when wParam == 0x1B: Hide(); return 0; // Esc
                case WM_TIMER:
                    if ((nuint)wParam == TimerRefresh) StartRefresh();
                    else if (IsWindowVisible(hwnd) != 0) InvalidateRect(hwnd, 0, 0);
                    return 0;
                case WM_TRAY:
                    switch ((uint)(lParam & 0xFFFF))
                    {
                        case WM_LBUTTONUP: Toggle(); break;
                        case WM_RBUTTONUP: ShowMenu(); break;
                    }
                    return 0;
                case WM_REFRESHED:
                    UpdateTrayIcon(add: false);
                    if (IsWindowVisible(hwnd) != 0) { Resize(); InvalidateRect(hwnd, 0, 0); }
                    return 0;
                case WM_LBUTTONUP:
                    if (_refreshRect.Contains((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF))) StartRefresh();
                    return 0;
                case WM_SETCURSOR:
                    if (GetCursorPos(out var p) != 0 && ScreenToClient(hwnd, ref p) != 0 && _refreshRect.Contains(p.X, p.Y))
                    { SetCursor(LoadCursorW(0, 32649)); return 1; } // IDC_HAND
                    break;
                case WM_DPICHANGED: return 0; // we size and place the window ourselves
                case WM_CLOSE: Hide(); return 0;
                case WM_DESTROY:
                    var nid = NewIconData();
                    Shell_NotifyIconW(NIM_DELETE, ref nid);
                    PostQuitMessage(0);
                    return 0;
            }
            if (msg == _taskbarCreated && msg != 0) { UpdateTrayIcon(add: true); return 0; } // Explorer restarted
        }
        catch
        {
            // Never let an exception unwind into native code.
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    // ------------------------------------------------------------------ refresh

    static void StartRefresh()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        if (IsWindowVisible(_hwnd) != 0) InvalidateRect(_hwnd, 0, 0);
        Fetcher.FetchAllAsync(Providers).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully)
            {
                for (var i = 0; i < Providers.Length; i++) Results[i] = Merge(Results[i], t.Result[i]);
                _lastRefresh = DateTimeOffset.Now;
            }
            Volatile.Write(ref _refreshing, 0);
            PostMessageW(_hwnd, WM_REFRESHED, 0, 0);
        }, TaskScheduler.Default);
    }

    public static Task<ProviderResult[]> FetchAllAsync() => Fetcher.FetchAllAsync(Providers);

    /// <summary>Keeps the last good numbers on screen when a refresh fails (e.g. offline, app closed).</summary>
    static ProviderResult Merge(ProviderResult? prev, ProviderResult cur)
    {
        if (cur.Error == null || cur.Windows.Count > 0 || prev == null || prev.Windows.Count == 0) return cur;
        return new ProviderResult
        {
            Name = cur.Name, Plan = prev.Plan, Windows = prev.Windows, Error = cur.Error,
            FetchedAt = prev.FetchedAt, Stale = true, Note = prev.Note,
        };
    }

    static IEnumerable<(int Index, ProviderResult? Result)> Visible()
    {
        for (var i = 0; i < Providers.Length; i++)
            if (!Settings.IsHidden(Providers[i].Name)) yield return (i, Results[i]);
    }

    // ------------------------------------------------------------------ window

    static void Toggle()
    {
        if (IsWindowVisible(_hwnd) != 0) { Hide(); return; }
        if (Environment.TickCount64 - _lastHideTick < 400) return; // this click just closed it
        Show();
    }

    static void Hide()
    {
        if (IsWindowVisible(_hwnd) == 0) return;
        ShowWindow(_hwnd, SW_HIDE);
        _lastHideTick = Environment.TickCount64;
        KillTimer(_hwnd, TimerRepaint);
    }

    static void Show()
    {
        Resize();
        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
        SetTimer(_hwnd, TimerRepaint, 30_000, 0);
        if (_lastRefresh is not { } t || DateTimeOffset.Now - t > TimeSpan.FromSeconds(30)) StartRefresh();
    }

    /// <summary>Sizes the panel to its content and docks it next to the tray, on the monitor under the cursor.</summary>
    static void Resize()
    {
        GetCursorPos(out var cur);
        var mon = MonitorFromPoint(cur, 2); // MONITOR_DEFAULTTONEAREST
        var mi = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        GetMonitorInfoW(mon, ref mi);
        _dpi = GetDpiForMonitor(mon, 0, out var dx, out _) == 0 ? dx : GetDpiForSystem();

        int w = S(340), h = MeasureHeight(), m = S(12);
        var work = mi.rcWork;
        var x = Math.Clamp(cur.X - w / 2, work.Left + m, work.Right - w - m);
        int y;
        if (cur.Y >= work.Bottom) y = work.Bottom - h - m;            // taskbar at bottom
        else if (cur.Y < work.Top) y = work.Top + m;                  // taskbar at top
        else { y = Math.Clamp(cur.Y - h / 2, work.Top + m, work.Bottom - h - m); // left/right taskbar
            x = cur.X < work.Left ? work.Left + m : cur.X >= work.Right ? work.Right - w - m : x; }
        SetWindowPos(_hwnd, -1 /*HWND_TOPMOST*/, x, y, w, h, SWP_NOACTIVATE);
    }

    static void ShowMenu()
    {
        var menu = CreatePopupMenu();
        AppendMenuW(menu, MF_STRING, MenuShow, "Show quotas");
        AppendMenuW(menu, MF_STRING, MenuRefresh, "Refresh now");
        AppendMenuW(menu, MF_SEPARATOR, 0, null);
        for (var i = 0; i < Providers.Length; i++)
            AppendMenuW(menu, Settings.IsHidden(Providers[i].Name) ? MF_STRING : MF_CHECKED, (nuint)(MenuToggleBase + i), "Show " + Providers[i].Name);
        AppendMenuW(menu, MF_SEPARATOR, 0, null);
        var current = Settings.RefreshMinutes;
        for (var i = 0; i < Intervals.Length; i++)
            AppendMenuW(menu, Intervals[i] == current ? MF_CHECKED : MF_STRING, (nuint)(MenuIntervalBase + i), $"Refresh every {Intervals[i]} min");
        AppendMenuW(menu, MF_SEPARATOR, 0, null);
        AppendMenuW(menu, Settings.StartWithWindows ? MF_CHECKED : MF_STRING, MenuAutostart, "Start with Windows");
        AppendMenuW(menu, MF_STRING, MenuExit, "Exit");

        GetCursorPos(out var p);
        SetForegroundWindow(_hwnd);
        var cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, p.X, p.Y, 0, _hwnd, 0);
        PostMessageW(_hwnd, WM_NULL, 0, 0);
        DestroyMenu(menu);

        switch (cmd)
        {
            case MenuShow: Show(); break;
            case MenuRefresh: StartRefresh(); break;
            case MenuAutostart: Settings.StartWithWindows = !Settings.StartWithWindows; break;
            case MenuExit: DestroyWindow(_hwnd); break;
            case >= MenuIntervalBase and < MenuIntervalBase + 10:
                Settings.RefreshMinutes = Intervals[cmd - MenuIntervalBase];
                SetTimer(_hwnd, TimerRefresh, (uint)Settings.RefreshMinutes * 60_000, 0);
                break;
            case >= MenuToggleBase and < MenuToggleBase + 10:
                var name = Providers[cmd - MenuToggleBase].Name;
                Settings.SetHidden(name, !Settings.IsHidden(name));
                Results[cmd - MenuToggleBase] = null;
                StartRefresh();
                break;
        }
    }

    // ------------------------------------------------------------------ tray icon

    static NOTIFYICONDATAW NewIconData() => new()
    {
        cbSize = (uint)sizeof(NOTIFYICONDATAW),
        hWnd = _hwnd,
        uID = 1,
    };

    static void UpdateTrayIcon(bool add)
    {
        var old = _icon;
        _icon = DrawIcon();
        var nid = NewIconData();
        nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        nid.uCallbackMessage = WM_TRAY;
        nid.hIcon = _icon;
        CopyTo(nid.szTip, 128, Tooltip());
        if (!add || Shell_NotifyIconW(NIM_ADD, ref nid) == 0) Shell_NotifyIconW(NIM_MODIFY, ref nid);
        if (old != 0) DestroyIcon(old);
    }

    static string Tooltip()
    {
        var parts = new List<string>();
        foreach (var (_, r) in Visible())
        {
            if (r == null) continue;
            if (r.Windows.Count == 0) { parts.Add($"{r.Name}: –"); continue; }
            var worst = r.Windows.MinBy(w => w.RemainingPercent)!;
            parts.Add($"{r.Name}: {Math.Round(worst.RemainingPercent)}% left");
        }
        return parts.Count == 0 ? "QuotaBar" : string.Join("\n", parts);
    }

    /// <summary>Draws a small icon: one vertical "battery" bar per provider showing the tightest remaining quota.</summary>
    static nint DrawIcon()
    {
        var size = GetSystemMetricsForDpi(49 /*SM_CXSMICON*/, GetDpiForSystem());
        var bmi = new BITMAPINFOHEADER { biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = size, biHeight = -size, biPlanes = 1, biBitCount = 32 };
        var color = CreateDIBSection(0, bmi, 0, out var bitsPtr, 0, 0);
        var mask = CreateBitmap(size, size, 1, 1, 0);
        var px = (uint*)bitsPtr;
        new Span<uint>(px, size * size).Clear();

        var shown = Visible().ToList();
        var n = Math.Max(1, shown.Count);
        var gap = Math.Max(1, size / 16);
        var barW = Math.Max(2, (size - gap * (n + 1)) / n);
        var left = (size - (barW * n + gap * (n - 1))) / 2;
        int top = size / 16, bottom = size - size / 16;
        for (var b = 0; b < shown.Count; b++)
        {
            var r = shown[b].Result;
            double? rem = r != null && r.Windows.Count > 0 ? r.Windows.Min(w => w.RemainingPercent) : null;
            var fillTop = rem is { } v ? bottom - (int)Math.Round((bottom - top) * v / 100.0) : bottom;
            var fill = rem is { } v2 ? Argb(LevelColor(v2)) : 0u;
            for (var y = top; y < bottom; y++)
                for (var x = left + b * (barW + gap); x < left + b * (barW + gap) + barW; x++)
                    px[y * size + x] = y >= fillTop && rem != null ? fill : 0x70FFFFFF; // translucent white track
        }

        var ii = new ICONINFO { fIcon = 1, hbmColor = color, hbmMask = mask };
        var icon = CreateIconIndirect(ii);
        DeleteObject(color);
        DeleteObject(mask);
        return icon;

        static uint Argb(uint bgr) => 0xFF000000 | ((bgr & 0xFF) << 16) | (bgr & 0xFF00) | ((bgr >> 16) & 0xFF);
    }

    static uint LevelColor(double remaining) => remaining >= 50 ? CGood : remaining >= 20 ? CWarn : CBad;

    // ------------------------------------------------------------------ painting

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int S(int v) => (int)Math.Round(v * _dpi / 96.0);

    const int HeaderH = 34, CardTop = 32, RowH = 50, LineH = 18, CardPad = 8, CardGap = 8, FooterH = 26, Pad = 12;

    static int CardHeight(ProviderResult? r)
    {
        var h = CardTop;
        if (r == null || r.Windows.Count == 0) h += LineH;
        else h += r.Windows.Count * RowH + (r.Stale || r.Note != null ? LineH : 0);
        return h + CardPad;
    }

    static int MeasureHeight()
    {
        var h = Pad + HeaderH;
        var any = false;
        foreach (var (_, r) in Visible()) { h += CardHeight(r) + CardGap; any = true; }
        if (!any) h += LineH + CardGap;
        return S(h + FooterH);
    }

    static void EnsureFonts()
    {
        if (_fontDpi == _dpi) return;
        foreach (var f in new[] { _fTitle, _fName, _fText, _fBold, _fSmall }) if (f != 0) DeleteObject(f);
        static nint Font(int px, int weight) => CreateFontW(-S(px), 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5 /*CLEARTYPE*/, 0, "Segoe UI");
        _fTitle = Font(15, 600); _fName = Font(13, 600); _fText = Font(12, 400); _fBold = Font(12, 600); _fSmall = Font(11, 400);
        _fontDpi = _dpi;
    }

    static void Paint(nint hwnd)
    {
        var hdc = BeginPaint(hwnd, out var ps);
        GetClientRect(hwnd, out var rc);
        int w = rc.Right, h = rc.Bottom;
        var mem = CreateCompatibleDC(hdc);
        var bmp = CreateCompatibleBitmap(hdc, w, h);
        var oldBmp = SelectObject(mem, bmp);
        EnsureFonts();
        SetBkMode(mem, 1); // TRANSPARENT
        var oldPen = SelectObject(mem, GetStockObject(8)); // NULL_PEN

        Fill(mem, new RECT(0, 0, w, h), CBg);
        int x0 = S(Pad), x1 = w - S(Pad), y = S(Pad);

        // Header
        Text(mem, "AI Quotas", new RECT(x0, y, x1, y + S(22)), _fTitle, CText, DT_LEFT);
        var busy = Volatile.Read(ref _refreshing) == 1;
        var link = new RECT(x1 - S(90), y + S(2), x1, y + S(20));
        Text(mem, busy ? "Updating…" : "Refresh", link, _fText, busy ? CSub : CLink, DT_RIGHT);
        _refreshRect = busy ? default : new RECT(link.Left + S(30), link.Top - S(4), link.Right + S(4), link.Bottom + S(4));
        y += S(HeaderH);

        var any = false;
        foreach (var (i, r) in Visible())
        {
            any = true;
            var ch = S(CardHeight(r));
            RoundFill(mem, new RECT(x0 - S(4), y, x1 + S(4), y + ch), S(12), CCard);
            int cx0 = x0 + S(8), cx1 = x1 - S(8), cy = y + S(10);

            // Title row: ● Name ............ Plan
            RoundFill(mem, new RECT(cx0, cy + S(5), cx0 + S(9), cy + S(14)), S(9), Accent[i]);
            Text(mem, Providers[i].Name, new RECT(cx0 + S(16), cy, cx1, cy + S(LineH)), _fName, CText, DT_LEFT);
            if (r?.Plan is { } plan) Text(mem, plan, new RECT(cx0, cy + S(1), cx1, cy + S(LineH)), _fSmall, CSub, DT_RIGHT);
            cy += S(CardTop - 10);

            if (r == null) { Text(mem, "Loading…", new RECT(cx0, cy, cx1, cy + S(LineH)), _fSmall, CSub, DT_LEFT); }
            else if (r.Windows.Count == 0) { Text(mem, r.Error ?? "No data", new RECT(cx0, cy, cx1, cy + S(LineH)), _fSmall, CSub, DT_LEFT); }
            else
            {
                foreach (var q in r.Windows)
                {
                    var rem = q.RemainingPercent;
                    var lvl = LevelColor(rem);
                    Text(mem, q.Label, new RECT(cx0, cy, cx1 - S(80), cy + S(LineH)), _fText, CText, DT_LEFT);
                    Text(mem, $"{Math.Round(rem)}% left", new RECT(cx0, cy, cx1, cy + S(LineH)), _fBold, lvl, DT_RIGHT);
                    var by = cy + S(21);
                    RoundFill(mem, new RECT(cx0, by, cx1, by + S(6)), S(6), CTrack);
                    var fw = (int)Math.Round((cx1 - cx0) * rem / 100.0);
                    if (fw > 0) RoundFill(mem, new RECT(cx0, by, cx0 + Math.Max(fw, S(6)), by + S(6)), S(6), lvl);
                    Text(mem, Util.ResetText(q), new RECT(cx0, by + S(9), cx1, by + S(9 + LineH)), _fSmall, CSub, DT_LEFT);
                    cy += S(RowH);
                }
                if (r.Stale)
                    Text(mem, $"{r.Error} · showing {r.FetchedAt.ToLocalTime():HH:mm}", new RECT(cx0, cy - S(4), cx1, cy + S(LineH - 4)), _fSmall, CWarn, DT_LEFT);
                else if (r.Note != null)
                    Text(mem, r.Note, new RECT(cx0, cy - S(4), cx1, cy + S(LineH - 4)), _fSmall, CSub, DT_LEFT);
            }
            y += ch + S(CardGap);
        }
        if (!any) { Text(mem, "All providers are hidden — right-click the tray icon.", new RECT(x0, y, x1, y + S(LineH)), _fSmall, CSub, DT_LEFT); y += S(LineH + CardGap); }

        var footer = _lastRefresh is { } t ? $"Updated {t.ToLocalTime():HH:mm} · every {Settings.RefreshMinutes} min · right-click for options" : "Fetching…";
        Text(mem, footer, new RECT(x0, h - S(FooterH), x1, h - S(8)), _fSmall, CSub, DT_LEFT);

        BitBlt(hdc, 0, 0, w, h, mem, 0, 0, 0x00CC0020 /*SRCCOPY*/);
        SelectObject(mem, oldPen);
        SelectObject(mem, oldBmp);
        DeleteObject(bmp);
        DeleteDC(mem);
        EndPaint(hwnd, ps);
    }

    static void Fill(nint hdc, RECT r, uint color)
    {
        var br = CreateSolidBrush(color);
        FillRect(hdc, r, br);
        DeleteObject(br);
    }

    static void RoundFill(nint hdc, RECT r, int radius, uint color)
    {
        var br = CreateSolidBrush(color);
        var old = SelectObject(hdc, br);
        RoundRect(hdc, r.Left, r.Top, r.Right + 1, r.Bottom + 1, radius, radius);
        SelectObject(hdc, old);
        DeleteObject(br);
    }

    static void Text(nint hdc, string s, RECT r, nint font, uint color, uint align)
    {
        var old = SelectObject(hdc, font);
        SetTextColor(hdc, color);
        DrawTextW(hdc, s, s.Length, ref r, align | DT_SINGLELINE | DT_VCENTER | DT_NOPREFIX | DT_END_ELLIPSIS);
        SelectObject(hdc, old);
    }
}
