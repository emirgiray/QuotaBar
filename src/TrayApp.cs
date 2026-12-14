using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using QuotaBar.Providers;
using static QuotaBar.Native;

namespace QuotaBar;

/// <summary>
/// Pure Win32 tray app: one popup window that owns the tray icon and draws the quota panel (and an
/// in-panel settings view) with GDI. No WinForms/WPF, so it starts instantly and stays small in memory.
/// </summary>
internal static unsafe class TrayApp
{
    const uint WM_TRAY = WM_APP + 1, WM_REFRESHED = WM_APP + 2;
    const nuint TimerRefresh = 1, TimerRepaint = 2;
    static readonly int[] Intervals = [1, 2, 5, 10];

    static readonly IProvider[] Providers = [new ClaudeProvider(), new CodexProvider(), new AntigravityProvider()];
    static readonly uint[] Accent = [Rgb(217, 119, 87), Rgb(16, 163, 127), Rgb(79, 142, 247)];
    static readonly ProviderResult?[] Results = new ProviderResult?[3];

    // Segoe MDL2 Assets glyphs (present on Windows 10 and 11)
    const string GlyphRefresh = "", GlyphSettings = "", GlyphMin = "", GlyphClose = "",
        GlyphBack = "", GlyphCheck = "";

    // Palette
    static readonly uint CBg = Rgb(24, 25, 28), CCard = Rgb(34, 36, 40), CText = Rgb(232, 233, 236), CSub = Rgb(150, 155, 164),
        CTrack = Rgb(54, 57, 63), CBtn = Rgb(48, 51, 57), CGood = Rgb(76, 195, 138), CWarn = Rgb(242, 184, 75),
        CBad = Rgb(240, 106, 106), CWhite = Rgb(255, 255, 255);

    enum View { Quotas, Settings }

    static nint _hwnd, _icon, _hInst;
    static uint _taskbarCreated;
    static int _refreshing;
    static long _lastHideTick;
    static DateTimeOffset? _lastRefresh;
    static uint _dpi = 96, _fontDpi;
    static nint _fTitle, _fName, _fText, _fBold, _fSmall, _fIcon;

    static View _view = View.Quotas;
    static int _scroll, _scrollMax, _vpTop, _vpBottom;
    static readonly List<(RECT Rect, Action Act)> _hot = new();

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
        if (showOnStart) { _view = View.Quotas; Show(); }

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
                        case WM_RBUTTONUP: OpenSettings(); break;
                    }
                    return 0;
                case WM_REFRESHED:
                    UpdateTrayIcon(add: false);
                    // Re-fit to content but keep the panel where it is, so a refresh never jumps to the cursor.
                    if (IsWindowVisible(hwnd) != 0) { SizeTo(atCursor: false); InvalidateRect(hwnd, 0, 0); }
                    return 0;
                case WM_LBUTTONUP:
                    HandleClick((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                    return 0;
                case WM_MOUSEWHEEL:
                    if (_scrollMax > 0)
                    {
                        var delta = (short)((wParam >> 16) & 0xFFFF);
                        _scroll = Math.Clamp(_scroll - delta / 120 * S(42), 0, _scrollMax);
                        InvalidateRect(hwnd, 0, 0);
                    }
                    return 0;
                case WM_SETCURSOR:
                    if (GetCursorPos(out var p) != 0 && ScreenToClient(hwnd, ref p) != 0 && OverHot(p.X, p.Y))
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

    static bool OverHot(int x, int y) { foreach (var h in _hot) if (h.Rect.Contains(x, y)) return true; return false; }

    static void HandleClick(int x, int y)
    {
        for (var i = _hot.Count - 1; i >= 0; i--)
            if (_hot[i].Rect.Contains(x, y)) { _hot[i].Act(); return; }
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

    /// <summary>The windows of a provider that should appear, after per-model and "hide full" filtering.</summary>
    static List<QuotaWindow> Shown(int i, ProviderResult? r)
    {
        if (r == null) return [];
        var name = Providers[i].Name;
        var list = new List<QuotaWindow>();
        foreach (var w in r.Windows)
            if (!Settings.IsWindowHidden(name, w.Label) && !(Settings.HideFull && w.RemainingPercent >= 100))
                list.Add(w);
        return list;
    }

    // ------------------------------------------------------------------ window show/hide/size

    static void Toggle()
    {
        if (IsWindowVisible(_hwnd) != 0)
        {
            if (_view == View.Quotas) Hide();
            else SwitchView(View.Quotas);
            return;
        }
        if (Environment.TickCount64 - _lastHideTick < 400) return; // this click just closed it
        _view = View.Quotas;
        Show();
    }

    static void OpenSettings()
    {
        _view = View.Settings;
        _scroll = 0;
        if (IsWindowVisible(_hwnd) != 0) { SizeTo(atCursor: false); InvalidateRect(_hwnd, 0, 0); }
        else Show();
    }

    static void SwitchView(View v)
    {
        _view = v;
        _scroll = 0;
        SizeTo(atCursor: false);
        InvalidateRect(_hwnd, 0, 0);
    }

    /// <summary>Re-fit the panel to its content (keeping its place) and repaint — used after a settings change.</summary>
    static void Relayout() { SizeTo(atCursor: false); InvalidateRect(_hwnd, 0, 0); }

    static void Hide()
    {
        if (IsWindowVisible(_hwnd) == 0) return;
        ShowWindow(_hwnd, SW_HIDE);
        _lastHideTick = Environment.TickCount64;
        KillTimer(_hwnd, TimerRepaint);
    }

    static void Show()
    {
        _scroll = 0;
        SizeTo(atCursor: true);
        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
        SetTimer(_hwnd, TimerRepaint, 30_000, 0);
        if (_lastRefresh is not { } t || DateTimeOffset.Now - t > TimeSpan.FromSeconds(30)) StartRefresh();
    }

    static void Quit() => DestroyWindow(_hwnd);

    /// <summary>Sizes the panel to its content. atCursor docks it next to the tray; otherwise it keeps its place.</summary>
    static void SizeTo(bool atCursor)
    {
        POINT anchor;
        if (atCursor) GetCursorPos(out anchor);
        else { GetWindowRect(_hwnd, out var wr); anchor = new POINT { X = wr.Left, Y = wr.Top }; }

        var mon = MonitorFromPoint(anchor, 2); // MONITOR_DEFAULTTONEAREST
        var mi = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        GetMonitorInfoW(mon, ref mi);
        _dpi = GetDpiForMonitor(mon, 0, out var dx, out _) == 0 ? dx : GetDpiForSystem();
        var work = mi.rcWork;

        int w = S(340), m = S(12);
        int want = S(Pad + HeaderH) + MeasureContent() + (_view == View.Quotas ? S(FooterH) : S(8));
        int h = Math.Min(want, work.Bottom - work.Top - 2 * m);

        int x, y;
        if (atCursor)
        {
            GetCursorPos(out var cur);
            x = Math.Clamp(cur.X - w / 2, work.Left + m, work.Right - w - m);
            if (cur.Y >= work.Bottom) y = work.Bottom - h - m;          // taskbar at bottom
            else if (cur.Y < work.Top) y = work.Top + m;                // taskbar at top
            else { y = Math.Clamp(cur.Y - h / 2, work.Top + m, work.Bottom - h - m); // left/right taskbar
                x = cur.X < work.Left ? work.Left + m : cur.X >= work.Right ? work.Right - w - m : x; }
        }
        else
        {
            GetWindowRect(_hwnd, out var wr);
            x = Math.Clamp(wr.Left, work.Left + m, work.Right - w - m);
            y = Math.Clamp(wr.Top, work.Top + m, work.Bottom - h - m);
        }
        SetWindowPos(_hwnd, -1 /*HWND_TOPMOST*/, x, y, w, h, SWP_NOACTIVATE);
    }

    // ------------------------------------------------------------------ tray icon

    static NOTIFYICONDATAW NewIconData() => new() { cbSize = (uint)sizeof(NOTIFYICONDATAW), hWnd = _hwnd, uID = 1 };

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
        foreach (var (i, r) in Visible())
        {
            if (r == null) continue;
            var shown = Shown(i, r);
            if (shown.Count == 0) { parts.Add($"{r.Name}: –"); continue; }
            parts.Add($"{r.Name}: {Math.Round(shown.Min(w => w.RemainingPercent))}% left");
        }
        return parts.Count == 0 ? "QuotaBar" : string.Join("\n", parts);
    }

    /// <summary>Tray icon: one vertical bar per visible provider showing its tightest remaining quota.</summary>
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
            var list = Shown(shown[b].Index, shown[b].Result);
            double? rem = list.Count > 0 ? list.Min(w => w.RemainingPercent) : null;
            var fillTop = rem is { } v ? bottom - (int)Math.Round((bottom - top) * v / 100.0) : bottom;
            var fill = rem is { } v2 ? Argb(LevelColor(v2)) : 0u;
            for (var yy = top; yy < bottom; yy++)
                for (var xx = left + b * (barW + gap); xx < left + b * (barW + gap) + barW; xx++)
                    px[yy * size + xx] = yy >= fillTop && rem != null ? fill : 0x70FFFFFF;
        }

        var ii = new ICONINFO { fIcon = 1, hbmColor = color, hbmMask = mask };
        var icon = CreateIconIndirect(ii);
        DeleteObject(color);
        DeleteObject(mask);
        return icon;

        static uint Argb(uint bgr) => 0xFF000000 | ((bgr & 0xFF) << 16) | (bgr & 0xFF00) | ((bgr >> 16) & 0xFF);
    }

    static uint LevelColor(double remaining) => remaining >= 50 ? CGood : remaining >= 20 ? CWarn : CBad;

    // ------------------------------------------------------------------ layout metrics

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int S(int v) => (int)Math.Round(v * _dpi / 96.0);

    const int HeaderH = 40, CardTop = 32, RowH = 50, LineH = 18, CardPad = 10, CardGap = 8, FooterH = 24, Pad = 12;
    const int SecH = 26, OptRow = 28, PillRow = 36, ModelRow = 26, QuitRow = 50;

    static int CardHeight(int i, ProviderResult? r)
    {
        var shown = Shown(i, r);
        var h = CardTop;
        if (r == null || shown.Count == 0) h += LineH;
        else h += shown.Count * RowH + (r.Stale || r.Note != null ? LineH : 0);
        return h + CardPad;
    }

    static int MeasureContent() => _view == View.Quotas ? MeasureQuotas() : MeasureSettings();

    static int MeasureQuotas()
    {
        var h = 0;
        var any = false;
        foreach (var (i, r) in Visible()) { h += S(CardHeight(i, r)) + S(CardGap); any = true; }
        if (!any) h += S(LineH + CardGap);
        return h;
    }

    static int MeasureSettings()
    {
        int h = S(SecH) + 2 * S(OptRow) + S(PillRow);          // General: header + 2 toggles + interval
        foreach (var (i, r) in Visible().Concat(HiddenProviders()))
        {
            h += S(SecH) + S(OptRow);                            // provider header + show toggle
            if (!Settings.IsHidden(Providers[i].Name) && r != null)
                h += r.Windows.Count * S(ModelRow);
        }
        return h + S(QuitRow);
    }

    static IEnumerable<(int Index, ProviderResult? Result)> HiddenProviders()
    {
        for (var i = 0; i < Providers.Length; i++)
            if (Settings.IsHidden(Providers[i].Name)) yield return (i, Results[i]);
    }

    static IEnumerable<(int Index, ProviderResult? Result)> AllProviders()
    {
        for (var i = 0; i < Providers.Length; i++) yield return (i, Results[i]);
    }

    static void EnsureFonts()
    {
        if (_fontDpi == _dpi) return;
        foreach (var f in new[] { _fTitle, _fName, _fText, _fBold, _fSmall, _fIcon }) if (f != 0) DeleteObject(f);
        static nint Font(int px, int weight, string face = "Segoe UI") =>
            CreateFontW(-S(px), 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5 /*CLEARTYPE*/, 0, face);
        _fTitle = Font(15, 600); _fName = Font(13, 600); _fText = Font(12, 400); _fBold = Font(12, 600);
        _fSmall = Font(11, 400); _fIcon = Font(13, 400, "Segoe MDL2 Assets");
        _fontDpi = _dpi;
    }

    // ------------------------------------------------------------------ painting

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
        _hot.Clear();

        Fill(mem, new RECT(0, 0, w, h), CBg);
        int x0 = S(Pad), x1 = w - S(Pad), top = S(Pad);

        // Header buttons (right to left), always clickable.
        int rightX = x1 + S(2);
        rightX = HeaderButton(mem, rightX, top, GlyphClose, Quit);
        rightX = HeaderButton(mem, rightX, top, GlyphMin, Hide);
        rightX = _view == View.Quotas
            ? HeaderButton(mem, rightX, top, GlyphSettings, () => SwitchView(View.Settings))
            : HeaderButton(mem, rightX, top, GlyphBack, () => SwitchView(View.Quotas));
        if (_view == View.Quotas)
        {
            var busy = Volatile.Read(ref _refreshing) == 1;
            rightX = HeaderButton(mem, rightX, top, GlyphRefresh, busy ? () => { } : StartRefresh, busy ? CSub : CText);
        }
        Text(mem, _view == View.Quotas ? "AI Quotas" : "Settings", new RECT(x0, top, rightX, top + S(26)), _fTitle, CText, DT_LEFT);

        // Content viewport (scrolls between header and footer).
        int headerBottom = S(Pad + HeaderH);
        int footerTop = _view == View.Quotas ? h - S(FooterH) : h - S(4);
        _vpTop = headerBottom; _vpBottom = footerTop;

        int contentH = MeasureContent();
        _scrollMax = Math.Max(0, contentH - (_vpBottom - _vpTop));
        _scroll = Math.Clamp(_scroll, 0, _scrollMax);

        var saved = SaveDC(mem);
        IntersectClipRect(mem, 0, _vpTop, w, _vpBottom);
        int y = _vpTop - _scroll;
        if (_view == View.Quotas) DrawQuotas(mem, x0, x1, ref y);
        else DrawSettings(mem, x0, x1, ref y);
        RestoreDC(mem, saved);

        if (_scrollMax > 0) DrawScrollbar(mem, x1 + S(6), contentH);

        if (_view == View.Quotas)
        {
            var footer = _lastRefresh is { } t
                ? $"Updated {t.ToLocalTime():HH:mm} · every {Settings.RefreshMinutes} min"
                : "Fetching…";
            Text(mem, footer, new RECT(x0, h - S(FooterH), x1, h - S(6)), _fSmall, CSub, DT_LEFT);
        }

        BitBlt(hdc, 0, 0, w, h, mem, 0, 0, 0x00CC0020 /*SRCCOPY*/);
        SelectObject(mem, oldPen);
        SelectObject(mem, oldBmp);
        DeleteObject(bmp);
        DeleteDC(mem);
        EndPaint(hwnd, ps);
    }

    static void DrawQuotas(nint mem, int x0, int x1, ref int y)
    {
        var any = false;
        foreach (var (i, r) in Visible())
        {
            any = true;
            var shown = Shown(i, r);
            var ch = S(CardHeight(i, r));
            RoundFillHot(mem, new RECT(x0 - S(4), y, x1 + S(4), y + ch), S(12), CCard);
            int cx0 = x0 + S(8), cx1 = x1 - S(8), cy = y + S(10);

            RoundFill(mem, new RECT(cx0, cy + S(5), cx0 + S(9), cy + S(14)), S(9), Accent[i]);
            Text(mem, Providers[i].Name, new RECT(cx0 + S(16), cy, cx1, cy + S(LineH)), _fName, CText, DT_LEFT);
            if (r?.Plan is { } plan) Text(mem, plan, new RECT(cx0, cy + S(1), cx1, cy + S(LineH)), _fSmall, CSub, DT_RIGHT);
            cy += S(CardTop - 10);

            if (r == null) Text(mem, "Loading…", new RECT(cx0, cy, cx1, cy + S(LineH)), _fSmall, CSub, DT_LEFT);
            else if (shown.Count == 0)
                Text(mem, r.Windows.Count > 0 ? "All hidden or full" : r.Error ?? "No data",
                    new RECT(cx0, cy, cx1, cy + S(LineH)), _fSmall, CSub, DT_LEFT);
            else
            {
                foreach (var q in shown)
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
        if (!any)
            Text(mem, "All providers are hidden — open Settings (⚙) to re-enable one.",
                new RECT(x0, y, x1, y + S(LineH * 2)), _fSmall, CSub, DT_LEFT);
    }

    static void DrawSettings(nint mem, int x0, int x1, ref int y)
    {
        Section(mem, x0, x1, ref y, "GENERAL");
        OptionRow(mem, x0, x1, ref y, "Start with Windows", Settings.StartWithWindows, CGood, 0,
            () => { Settings.StartWithWindows = !Settings.StartWithWindows; InvalidateRect(_hwnd, 0, 0); });
        OptionRow(mem, x0, x1, ref y, "Hide full / unused quotas", Settings.HideFull, CGood, 0,
            () => { Settings.HideFull = !Settings.HideFull; Relayout(); });
        IntervalRow(mem, x0, x1, ref y);

        foreach (var (i, r) in AllProviders())
        {
            var name = Providers[i].Name;
            SectionDot(mem, x0, x1, ref y, name, Accent[i]);
            var visible = !Settings.IsHidden(name);
            OptionRow(mem, x0, x1, ref y, "Show " + name, visible, Accent[i], 0, () =>
            {
                Settings.SetHidden(name, visible);
                if (!Settings.IsHidden(name)) { Results[i] = null; StartRefresh(); }
                Relayout();
            });
            if (visible && r != null)
                foreach (var win in r.Windows)
                {
                    var label = win.Label;
                    var on = !Settings.IsWindowHidden(name, label);
                    OptionRow(mem, x0, x1, ref y, label, on, Accent[i], S(18), () =>
                    {
                        Settings.SetWindowHidden(name, label, on);
                        InvalidateRect(_hwnd, 0, 0); // only affects the quotas view's height, not this one
                    }, small: true);
                }
        }

        // Quit button
        int qh = S(QuitRow);
        var qr = new RECT(x0, y + S(8), x1, y + qh - S(8));
        RoundFill(mem, qr, S(8), CBtn);
        Text(mem, "Quit QuotaBar", qr, _fText, CBad, DT_CENTER);
        AddContentHot(qr, Quit);
        y += qh;
    }

    // ---- settings widgets ----

    static void Section(nint mem, int x0, int x1, ref int y, string title)
    {
        Text(mem, title, new RECT(x0, y + S(6), x1, y + S(SecH)), _fSmall, CSub, DT_LEFT);
        y += S(SecH);
    }

    static void SectionDot(nint mem, int x0, int x1, ref int y, string title, uint accent)
    {
        RoundFill(mem, new RECT(x0, y + S(10), x0 + S(8), y + S(18)), S(8), accent);
        Text(mem, title, new RECT(x0 + S(14), y + S(4), x1, y + S(SecH)), _fName, CText, DT_LEFT);
        y += S(SecH);
    }

    static void OptionRow(nint mem, int x0, int x1, ref int y, string label, bool on, uint accent, int indent, Action toggle, bool small = false)
    {
        int rh = small ? S(ModelRow) : S(OptRow);
        int bx = x0 + indent, box = S(16), byy = y + (rh - box) / 2;
        CheckBox(mem, new RECT(bx, byy, bx + box, byy + box), on, accent);
        Text(mem, label, new RECT(bx + box + S(8), y, x1, y + rh), small ? _fText : _fText, on ? CText : CSub, DT_LEFT);
        AddContentHot(new RECT(x0, y, x1, y + rh), toggle);
        y += rh;
    }

    static void IntervalRow(nint mem, int x0, int x1, ref int y)
    {
        int rh = S(PillRow);
        Text(mem, "Refresh every", new RECT(x0, y, x1, y + rh), _fText, CText, DT_LEFT);
        int pw = S(34), ph = S(24), gap = S(6), px = x1 - (pw * Intervals.Length + gap * (Intervals.Length - 1));
        int pyy = y + (rh - ph) / 2;
        var cur = Settings.RefreshMinutes;
        foreach (var iv in Intervals)
        {
            var r = new RECT(px, pyy, px + pw, pyy + ph);
            var sel = iv == cur;
            RoundFill(mem, r, S(7), sel ? CGood : CBtn);
            Text(mem, iv + "m", r, _fSmall, sel ? CBg : CText, DT_CENTER);
            var v = iv;
            AddContentHot(r, () =>
            {
                Settings.RefreshMinutes = v;
                SetTimer(_hwnd, TimerRefresh, (uint)v * 60_000, 0);
                InvalidateRect(_hwnd, 0, 0);
            });
            px += pw + gap;
        }
        y += rh;
    }

    static void CheckBox(nint mem, RECT box, bool on, uint accent)
    {
        if (on)
        {
            RoundFill(mem, box, S(4), accent);
            Text(mem, GlyphCheck, box, _fIcon, CWhite, DT_CENTER);
        }
        else RoundFill(mem, box, S(4), CTrack);
    }

    static int HeaderButton(nint mem, int rightX, int topY, string glyph, Action act, uint color = 0)
    {
        int sz = S(28);
        var r = new RECT(rightX - sz, topY, rightX, topY + sz);
        Text(mem, glyph, r, _fIcon, color == 0 ? CText : color, DT_CENTER);
        _hot.Add((r, act));
        return r.Left - S(2);
    }

    static void DrawScrollbar(nint mem, int x, int contentH)
    {
        int vpH = _vpBottom - _vpTop;
        int thumbH = Math.Max(S(24), vpH * vpH / contentH);
        int thumbY = _vpTop + (_scrollMax == 0 ? 0 : (vpH - thumbH) * _scroll / _scrollMax);
        RoundFill(mem, new RECT(x, thumbY, x + S(3), thumbY + thumbH), S(3), CTrack);
    }

    // ---- primitives ----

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

    /// <summary>A card background that also makes the whole card swallow clicks (so they don't fall through).</summary>
    static void RoundFillHot(nint hdc, RECT r, int radius, uint color)
    {
        RoundFill(hdc, r, radius, color);
        AddContentHot(r, () => { });
    }

    static void Text(nint hdc, string s, RECT r, nint font, uint color, uint align)
    {
        var old = SelectObject(hdc, font);
        SetTextColor(hdc, color);
        DrawTextW(hdc, s, s.Length, ref r, align | DT_SINGLELINE | DT_VCENTER | DT_NOPREFIX | DT_END_ELLIPSIS);
        SelectObject(hdc, old);
    }

    static void AddContentHot(RECT r, Action a)
    {
        int t = Math.Max(r.Top, _vpTop), b = Math.Min(r.Bottom, _vpBottom);
        if (b > t) _hot.Add((new RECT(r.Left, t, r.Right, b), a));
    }
}
