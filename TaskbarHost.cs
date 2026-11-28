using System;
using System.Runtime.InteropServices;
using System.Threading;
using NotchPeninsula;
using SkiaSharp;

namespace NpsTaskbarWidget;

/// <summary>
/// 任务栏组件的宿主：在一个独立的后台 STA 线程上创建窗口、把它挂到 Windows 任务栏上、
/// 定位、自绘、处理鼠标。
///
/// 为什么要有独立线程：
///   窗口挂在 explorer 的任务栏上（SetParent 到 Shell_TrayWnd），任务栏会给子窗口发一堆
///   同步消息。如果这条消息链跑在 NPS 的 UI 线程上，任何一次卡顿都会让整个任务栏跟着卡
///   —— 这正是 FluentFlyout 反复踩到的坑。把窗口放在自己的线程上，配合消息屏蔽，
///   最坏情况也只影响这一个组件，宿主照常运行。
///
/// 定位逻辑整体照搬 FluentFlyout 的 Windows/TaskbarWindow.xaml.cs：
///   WS_POPUP→WS_CHILD + SetParent、父窗口 client 坐标换算、GetDpiForWindow 缩放、
///   竖排任务栏旋转、托盘 TrayNotifyWnd 对齐、HWND_TOP 压过任务栏的 XAML 内容层、
///   以及屏蔽 WM_GETOBJECT / WM_SHOWWINDOW / WM_WINDOWPOSCHANGING / WM_NCCALCSIZE /
///   WM_IME_* 这套「防卡死消息」（被别人拿来当卡死根因的那几条）。
/// </summary>
internal sealed class TaskbarHost : IDisposable
{
    private const string WindowClass = "NpsTaskbarWidgetWnd";
    private const uint TimerId = 1;
    private const uint TimerPeriodMs = 500;

    /// <summary>只在文字或扫光正在移动时重绘，约 30 帧/秒。</summary>
    private const uint AnimationPeriodMs = 33;
    internal const int TransitionMs = 200;

    /// <summary>重新定位的最小间隔。定位涉及 SetWindowPos + 重算贴托盘位置，别做太勤。</summary>
    private const double RepositionIntervalSeconds = 1.5;

    /// <summary>透明区域不会收到鼠标消息，停在空白区域时按坐标探测悬停。</summary>
    private const uint HoverPollMs = 50;
    private const int WmAppRedraw = Native.WM_APP + 1;
    private const int WmAppPositioned = Native.WM_APP + 2;

    private readonly Model _model;
    private readonly Action<string> _log;

    private Thread? _thread;
    private volatile bool _stop;
    /// <summary>已进入关窗流程：此后一律不再重建窗口（见 OnTimer 的注释）。</summary>
    private volatile bool _stopping;
    private readonly ManualResetEventSlim _started = new(false);
    private int _redrawPending;

    // ---- 以下字段只在窗口线程上访问 ----
    private IntPtr _hwnd;
    private IntPtr _taskbar;
    private IntPtr _tray;
    private float _scale = 1f;
    private bool _vertical;
    private float _crossLogical = 48f;
    private string? _hovered;
    private bool _mouseOver;
    private bool _trackingLeave;
    private bool _selfPositioning;
    private DateTime _lastReposition = DateTime.MinValue;
    private uint _timerMs = TimerPeriodMs;
    private long _lastClockMinute = -1;
    private int _noticeIconRevision;
    private bool _lastLightTheme;
    private bool _framePresented;
    private (int Min, int Max) _verticalOffsetRange;

    /// <summary>
    /// 首次挂载成功的时刻。启动后 3 秒内 explorer 的任务栏还在重建 / 挪位，
    /// 这段时间每 500ms 重新定位，避免按临时矩形定位后长时间停在原处。
    /// </summary>
    private long _attachedAtMs;

    /// <summary>上一帧用的那份快照。重绘节奏的判断直接复用它，省掉每次再克隆一份状态。</summary>
    private Snapshot? _lastSnapshot;
    private Snapshot? _outgoing;
    private long _transitionStart;

    private readonly Plan _plan = new();
    private readonly Plan _outgoingPlan = new();
    private readonly FrameLayout _layout = new();

    // 双缓冲 GDI 资源
    private IntPtr _memDc, _dib, _oldDib, _bits;
    private int _bufW, _bufH;
    private SKSurface? _surface;

    private static Native.WndProcDelegate? _wndProcDelegate; // 必须静态持有，否则被 GC 回收

    internal TaskbarHost(Model model, Action<string> log)
    {
        _model = model;
        _log = log;
    }

    public void Start()
    {
        if (_thread != null) return;
        _thread = new Thread(ThreadProc)
        {
            IsBackground = true,
            Name = "NpsTaskbarWidget",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _started.Wait(3000);
    }

    public void PostRedraw()
    {
        var h = _hwnd;
        if (h == IntPtr.Zero || Interlocked.Exchange(ref _redrawPending, 1) != 0) return;
        if (!Native.PostMessageW(h, WmAppRedraw, IntPtr.Zero, IntPtr.Zero))
            Interlocked.Exchange(ref _redrawPending, 0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _stop = true;
        _stopping = true;
        var hwndAtEntry = _hwnd;
        try
        {
            if (hwndAtEntry != IntPtr.Zero) Native.PostMessageW(hwndAtEntry, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }

        try { _thread?.Join(3000); } catch { }
        bool aliveAfterFirstJoin = _thread?.IsAlive == true;
        bool existsAfterFirstJoin = hwndAtEntry != IntPtr.Zero && Native.IsWindow(hwndAtEntry);

        // 兜底：窗口线程要是没退干净，窗口就会带着「指向即将被卸载的程序集」的窗口过程活着，
        // 之后任务栏任何一次消息派发都会踩到已释放的代码 —— 表现就是重载插件时的
        // System.ExecutionEngineException (0x80131506)。所以这里必须把窗口销毁、把窗口类注销，
        // 让 ALC 卸载之后不再有任何回调指向旧代码。
        // 注意：DestroyWindow 只能由创建窗口的那个线程调用，跨线程调只会失败 —— 所以真正
        // 可靠的销毁路径是上面那条 WM_CLOSE，这里只是尽力而为。
        try
        {
            if (existsAfterFirstJoin) Native.DestroyWindow(hwndAtEntry);
        }
        catch { }

        try { _thread?.Join(1000); } catch { }

        // 注销成功才能松掉委托引用：窗口类还挂着的时候松手，函数指针就指向被回收的 thunk 了。
        bool unregistered = false;
        try { unregistered = Native.UnregisterClassW(WindowClass, Native.GetModuleHandleW(null)); } catch { }
        if (unregistered) _wndProcDelegate = null;

        // 正常情况静默；只有没退干净才留一行日志（这类残留正是「重载崩溃」的根源，必须可查）。
        if (aliveAfterFirstJoin || existsAfterFirstJoin || !unregistered)
            _log($"Dispose 未完全收干净：线程仍存活={aliveAfterFirstJoin} 窗口仍存在={existsAfterFirstJoin} "
                 + $"窗口类已注销={unregistered}");

        _thread = null;
    }

    private bool _disposed;

    // ======================= 线程 =======================

    private void ThreadProc()
    {
        try
        {
            // 任务栏是 Per-Monitor-V2 的，子窗口要跟它同一套 DPI 语义
            try { Native.SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch { }

            RegisterClass();

            _hwnd = CreateWindow();
            if (_hwnd == IntPtr.Zero)
            {
                _log($"窗口创建失败，LastError={Marshal.GetLastWin32Error()}");
                return;
            }

            Attach();
            _timerMs = TimerPeriodMs;
            Native.SetTimer(_hwnd, new UIntPtr(TimerId), _timerMs, IntPtr.Zero);
            UpdateTimerTempo();
            _started.Set();

            while (!_stop)
            {
                int r = Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0);
                if (r == 0) break;
                if (r < 0) break;
                Native.TranslateMessage(ref msg);
                Native.DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            _log("窗口线程异常: " + ex.Message);
        }
        finally
        {
            ReleaseBuffer();
            _started.Set();
        }
    }

    private void RegisterClass()
    {
        if (_wndProcDelegate != null) return;
        _wndProcDelegate = WndProc;

        var wc = new Native.WNDCLASSEXW
        {
            cbSize = Marshal.SizeOf<Native.WNDCLASSEXW>(),
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = Native.GetModuleHandleW(null),
            hCursor = Native.LoadCursorW(IntPtr.Zero, Native.IDC_ARROW),
            lpszClassName = Marshal.StringToHGlobalUni(WindowClass),
        };
        Native.RegisterClassExW(ref wc);
    }

    private IntPtr CreateWindow() =>
        Native.CreateWindowExW(
            Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW,
            WindowClass, "NPS 任务栏组件", Native.WS_POPUP,
            0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

    // ======================= 任务栏挂载 / 定位 =======================

    private void Attach()
    {
        var taskbar = Native.FindWindowW("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero)
        {
            _log("没找到系统任务栏，稍后自动重试");
            // 从「第一次尝试挂载」就开始预热：之后 3 秒内每拍都会重试，直到任务栏出现。
            _attachedAtMs = Environment.TickCount64;
            return;
        }

        _taskbar = taskbar;
        _tray = IntPtr.Zero;

        // WS_POPUP → WS_CHILD：不让它作为一个独立浮窗压在任务栏上。
        // 成为任务栏的子窗口后，它会跟着任务栏一起显示 / 隐藏 / 移位，也不会跑到全屏应用上面去。
        int style = Native.GetWindowLongW(_hwnd, Native.GWL_STYLE);
        style = (style & ~Native.WS_POPUP) | Native.WS_CHILD;
        Native.SetWindowLongW(_hwnd, Native.GWL_STYLE, style);

        Native.SetParent(_hwnd, taskbar);

        Reposition();
        Native.ShowWindow(_hwnd, Native.SW_SHOWNA);
        Redraw();

        _attachedAtMs = Environment.TickCount64;

        Native.GetWindowRect(_hwnd, out var r);
        _log($"已挂载到任务栏：hwnd=0x{_hwnd.ToInt64():X} rect=({r.Left},{r.Top})-({r.Right},{r.Bottom})");
    }

    private void Reposition(Snapshot? snapshot = null)
    {
        if (_hwnd == IntPtr.Zero || !Native.IsWindow(_hwnd)) return;

        var taskbar = Native.FindWindowW("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero) return;

        if (taskbar != _taskbar)
        {
            _taskbar = taskbar;
            _tray = IntPtr.Zero;
        }

        if (Native.GetParent(_hwnd) != taskbar)
        {
            Native.SetParent(_hwnd, taskbar);
            _log("任务栏句柄变化，已重新挂载");
        }

        uint dpi = Native.GetDpiForWindow(taskbar);
        // 启动瞬间 explorer 任务栏还在重建，GetDpiForWindow 可能暂时返回 0。
        // 直接 return 会让组件停在 Attach 那一刻按临时矩形算出的错误位置（实测落在屏幕顶部 y=11），
        // 而且之后 OnTimer 每拍都在这里 return，永远纠正不回来 —— 表现就是「必须重载插件才显示」。
        // 用 96 兜底，让这一拍也能走完整套定位；下一拍 dpi 正常了会自然重算到正确位置。
        if (dpi == 0) dpi = 96;
        float scale = dpi / 96f;
        _scale = scale;

        if (!Native.GetWindowRect(taskbar, out var tb)) return;
        int tbW = tb.Right - tb.Left;
        int tbH = tb.Bottom - tb.Top;
        if (tbW <= 0 || tbH <= 0) return;

        bool vertical = tbH > tbW;
        _vertical = vertical;
        float crossLogical = (vertical ? tbW : tbH) / scale;
        _crossLogical = crossLogical;

        var snap = snapshot ?? _model.Snapshot();
        if (!snap.Enabled) return;
        BuildPlans(snap);
        var (winW, winH) = FrameSize();

        // 父窗口 client 坐标系中的任务栏原点（有些配置下 client 原点不是 (0,0)）
        var org = new Native.POINT { X = tb.Left, Y = tb.Top };
        Native.ScreenToClient(taskbar, ref org);

        int primarySize = vertical ? tbH : tbW;   // 主轴长度
        int crossSize = vertical ? tbW : tbH;     // 窄轴长度
        int physicalPrimary = vertical ? winH : winW;
        int physicalCross = vertical ? winW : winH;

        int crossPos = (crossSize - physicalCross) / 2;
        int primaryPos;

        switch (_model.Position)
        {
            case 0: // 任务栏开头
                primaryPos = (int)(20 * scale);
                break;

            case 1: // 居中
                primaryPos = (primarySize - physicalPrimary) / 2;
                break;

            default: // 任务栏末尾：贴着系统托盘排
                primaryPos = AlignToTray(taskbar, tb, scale, vertical, physicalPrimary, primarySize);
                break;
        }

        if (primaryPos < 0) primaryPos = 0;

        // 左右微调：叠加在「开头 / 居中 / 末尾」算出来的基准位置上，再夹回任务栏范围，
        // 免得偏出去被任务栏裁掉一半（或跑到屏幕外）。
        int basePos = primaryPos;
        int offset = _model.Offset;
        int desired = offset == 0 ? basePos : basePos + (int)MathF.Round(offset * scale);

        int maxPos = primarySize - physicalPrimary;
        if (maxPos < 0) maxPos = 0;

        int clamped = desired;
        if (clamped < 0) clamped = 0;
        if (clamped > maxPos) clamped = maxPos;

        // 撞到任务栏边界就把偏移一起收回来：否则继续点只会累加一堆「点了却没动」的数，
        // 回头反向点还得先点回这些看不见的量。
        if (clamped != desired && _outgoing == null)
            _model.Offset = (int)MathF.Round((clamped - basePos) / scale);

        primaryPos = clamped;

        int x = org.X + (vertical ? crossPos : primaryPos);
        int baseY = vertical ? primaryPos : crossPos;
        _verticalOffsetRange = (-baseY, Math.Max(0, tbH - winH) - baseY);
        int y = org.Y + baseY + Math.Clamp(_model.VerticalOffset, _verticalOffsetRange.Min, _verticalOffsetRange.Max);

        // HWND_TOP + 不传 SWP_NOZORDER：任务栏的 XAML 内容层会盖住整条任务栏，
        // 不置顶的话组件会被它挡在后面（FluentFlyout 原注释）。
        _selfPositioning = true;
        Native.SetWindowPos(_hwnd, Native.HWND_TOP, x, y, winW, winH,
            Native.SWP_NOACTIVATE | Native.SWP_ASYNCWINDOWPOS | Native.SWP_SHOWWINDOW);
        // 排在这次定位请求之后复位标志（消息 FIFO，保证 WM_WINDOWPOSCHANGING 期间标志仍为 true）
        Native.PostMessageW(_hwnd, WmAppPositioned, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>贴到系统托盘左侧（竖排任务栏则贴托盘上方）。</summary>
    private int AlignToTray(IntPtr taskbar, Native.RECT tb, float scale, bool vertical, int physicalPrimary, int primarySize)
    {
        try
        {
            if (_tray == IntPtr.Zero)
                _tray = Native.FindWindowExW(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);

            if (_tray != IntPtr.Zero && Native.GetWindowRect(_tray, out var tr))
            {
                int trayOffset = vertical ? tr.Top - tb.Top : tr.Left - tb.Left;
                // 竖排时托盘必须位于下半段，否则说明取到的东西不对，退回兜底
                if (!vertical)
                    return trayOffset - physicalPrimary - (int)(6 * scale);
                if (trayOffset > (tb.Bottom - tb.Top) / 2)
                    return trayOffset - physicalPrimary - (int)(2 * scale);
            }
        }
        catch { }

        // 兜底：靠任务栏末尾对齐
        return primarySize - physicalPrimary - (int)(20 * scale);
    }

    private void RecreateWindow()
    {
        if (_stopping || _stop) return;
        _log("组件窗口已失效（多半是 Explorer 重启），正在重建");
        _taskbar = IntPtr.Zero;
        _tray = IntPtr.Zero;
        _trackingLeave = _mouseOver = false;
        _hovered = null;
        _framePresented = false;
        _outgoing = null;
        _lastSnapshot = null;
        Interlocked.Exchange(ref _redrawPending, 0);
        _hwnd = CreateWindow();
        if (_hwnd == IntPtr.Zero) return;
        Attach();
        // 定时器属于旧窗口，跟它一起没了：新窗口必须重新挂一个，
        // 否则重建之后组件只剩鼠标事件能触发重绘，时间 / 歌词都不再自己走（Explorer 重启后表现为「卡死」）。
        _timerMs = TimerPeriodMs;
        Native.SetTimer(_hwnd, new UIntPtr(TimerId), _timerMs, IntPtr.Zero);
        UpdateTimerTempo();
    }

    // ======================= 绘制 =======================

    private void Redraw()
    {
        if (_hwnd == IntPtr.Zero || !Native.IsWindow(_hwnd)) return;

        var snap = _model.Snapshot();
        long now = Environment.TickCount64;
        if (_lastSnapshot is { Enabled: true } previous && snap.Enabled && !SameView(previous, snap))
        {
            var outgoing = _outgoing;
            // 快速反向切换时交换前后画面，让当前透明度连续。
            if (outgoing != null && SameView(outgoing, snap))
                _transitionStart = now - (TransitionMs - Math.Clamp(now - _transitionStart, 0, TransitionMs));
            else
                _transitionStart = now;
            _outgoing = previous;
        }
        if (now - _transitionStart >= TransitionMs || !snap.Enabled) _outgoing = null;
        _lastSnapshot = snap;
        _framePresented = false;
        if (!snap.Enabled)
        {
            _trackingLeave = _mouseOver = false;
            _hovered = null;
            Native.ShowWindow(_hwnd, Native.SW_HIDE);
            return;
        }

        BuildPlans(snap);
        var (winW, winH) = FrameSize();
        if (winW != _bufW || winH != _bufH)
        {
            // 尺寸变化时重新对齐托盘，沿用同一份媒体快照。
            Reposition(snap);
            (winW, winH) = FrameSize();
        }

        if (!EnsureBuffer(winW, winH) || _surface == null) return;

        var canvas = _surface.Canvas;
        int saveCount = canvas.SaveCount;
        try
        {
            _lastLightTheme = Theme.IsLight();
            _lastClockMinute = DateTime.Now.Ticks / TimeSpan.TicksPerMinute;
            _noticeIconRevision = ToastVisual.IconRevision(snap.Notice);
            canvas.Clear(SKColors.Transparent);
            if (_outgoing is { } outgoing)
            {
                float progress = Math.Clamp((now - _transitionStart) / (float)TransitionMs, 0f, 1f);
                progress = progress * progress * (3f - 2f * progress);
                byte incomingOpacity = (byte)MathF.Round(255f * progress);
                if (incomingOpacity < 255)
                    WidgetRenderer.Draw(canvas, _outgoingPlan, outgoing, _scale, _vertical, null, null, _mouseOver,
                                        (byte)(255 - incomingOpacity), ViewOffset(_outgoingPlan));
                if (incomingOpacity > 0)
                    WidgetRenderer.Draw(canvas, _plan, snap, _scale, _vertical, _layout, _hovered, _mouseOver,
                                        incomingOpacity, ViewOffset(_plan));
                else _layout.Clear();
            }
            else WidgetRenderer.Draw(canvas, _plan, snap, _scale, _vertical, _layout, _hovered, _mouseOver);
            canvas.Flush();
        }
        catch (Exception ex)
        {
            _log("绘制失败: " + ex.Message);
            return;
        }
        finally
        {
            canvas.RestoreToCount(saveCount);
        }

        var blend = new Native.BLENDFUNCTION
        {
            BlendOp = Native.AC_SRC_OVER,
            SourceConstantAlpha = 255,
            AlphaFormat = Native.AC_SRC_ALPHA,
        };
        var src = new Native.POINT();
        var size = new Native.SIZE { cx = winW, cy = winH };
        _framePresented = Native.UpdateLayeredWindow(_hwnd, IntPtr.Zero, IntPtr.Zero,
            ref size, _memDc, ref src, 0, ref blend, Native.ULW_ALPHA);
        if (!_framePresented && !_blitFailedLogged)
        {
            _blitFailedLogged = true;
            _log($"UpdateLayeredWindow 失败，LastError={Marshal.GetLastWin32Error()}（组件可能不可见）");
        }
    }

    private bool _blitFailedLogged;

    private static bool SameView(Snapshot first, Snapshot second)
    {
        if (first.Notice is { } notice)
            return second.Notice is { } next && (ReferenceEquals(notice, next)
                || (notice.NoticeId != 0 && notice.NoticeId == next.NoticeId));
        return second.Notice == null && first.HasMedia == second.HasMedia;
    }

    private void BuildPlans(Snapshot snap)
    {
        WidgetRenderer.Build(_plan, snap, _crossLogical, _mouseOver);
        if (_outgoing is { } outgoing)
            WidgetRenderer.Build(_outgoingPlan, outgoing, _crossLogical, _mouseOver);
    }

    private float FrameWidth => _outgoing == null ? _plan.W : Math.Max(_plan.W, _outgoingPlan.W);

    private float ViewOffset(Plan plan) => (FrameWidth - plan.W) * _scale * (_model.Position / 2f);

    private (int Width, int Height) FrameSize()
        => (Math.Max(8, (int)MathF.Ceiling((_vertical ? _plan.H : FrameWidth) * _scale)),
            Math.Max(8, (int)MathF.Ceiling((_vertical ? FrameWidth : _plan.H) * _scale)));

    private bool EnsureBuffer(int w, int h)
    {
        if (_surface != null && _bufW == w && _bufH == h) return true;
        ReleaseBuffer();

        var screenDc = Native.GetDC(IntPtr.Zero);
        try
        {
            _memDc = Native.CreateCompatibleDC(screenDc);
            var bmi = new Native.BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h,          // 负高度 = 自上而下，和 Skia 的行序一致
                biPlanes = 1,
                biBitCount = 32,
                biCompression = Native.BI_RGB,
            };
            _dib = Native.CreateDIBSection(screenDc, ref bmi, Native.DIB_RGB_COLORS, out _bits, IntPtr.Zero, 0);
        }
        finally
        {
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }

        if (_dib == IntPtr.Zero || _memDc == IntPtr.Zero)
        {
            _log("GDI 缓冲创建失败");
            ReleaseBuffer();
            return false;
        }

        _oldDib = Native.SelectObject(_memDc, _dib);
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        _surface = SKSurface.Create(info, _bits, w * 4);
        if (_oldDib == IntPtr.Zero || _oldDib == new IntPtr(-1) || _surface == null)
        {
            ReleaseBuffer();
            return false;
        }
        _bufW = w;
        _bufH = h;
        return true;
    }

    private void ReleaseBuffer()
    {
        _surface?.Dispose();
        _surface = null;
        try
        {
            if (_memDc != IntPtr.Zero && _oldDib != IntPtr.Zero && _oldDib != new IntPtr(-1))
                Native.SelectObject(_memDc, _oldDib);
            if (_dib != IntPtr.Zero) Native.DeleteObject(_dib);
            if (_memDc != IntPtr.Zero) Native.DeleteDC(_memDc);
        }
        catch { }

        _memDc = _dib = _oldDib = _bits = IntPtr.Zero;
        _bufW = _bufH = 0;
    }

    // ======================= 消息 =======================

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch ((int)msg)
            {
                // ---- 防卡死：这几条消息是任务栏 / 辅助功能工具收集信息时发的，
                //      放行会让组件甚至整条任务栏卡住（Nilesoft Shell、Windhawk 等实测）。
                //      照搬 FluentFlyout 的处理：直接吞掉，不往下传。
                case Native.WM_GETOBJECT:
                case Native.WM_SHOWWINDOW:
                case Native.WM_NCCALCSIZE:
                case Native.WM_IME_SETCONTEXT:
                case Native.WM_IME_NOTIFY:
                    return IntPtr.Zero;

                case Native.WM_WINDOWPOSCHANGING:
                    // 只吞「别人」引起的重排风暴；自己定位时的那次必须放行，否则窗口挪不动
                    if (!_selfPositioning) return IntPtr.Zero;
                    break;

                case Native.WM_ERASEBKGND:
                    return new IntPtr(1);

                case WmAppRedraw:
                    Interlocked.Exchange(ref _redrawPending, 0);
                    Redraw();
                    UpdateTimerTempo();
                    return IntPtr.Zero;

                case WmAppPositioned:
                    _selfPositioning = false;
                    return IntPtr.Zero;

                case Native.WM_TIMER:
                    OnTimer();
                    return IntPtr.Zero;

                case Native.WM_SETCURSOR:
                    if ((lParam.ToInt64() & 0xFFFF) == 1)
                    {
                        SetWidgetCursor(hwnd);
                        return new IntPtr(1);
                    }
                    break;

                case Native.WM_MOUSEMOVE:
                    OnMouseMove(hwnd, lParam);
                    return IntPtr.Zero;

                case Native.WM_MOUSELEAVE:
                    _trackingLeave = false;
                    if (UpdateHoverFromCursor()) Redraw();
                    UpdateTimerTempo();
                    return IntPtr.Zero;

                case Native.WM_LBUTTONUP:
                    OnLeftClick(hwnd, lParam);
                    return IntPtr.Zero;

                case Native.WM_RBUTTONUP:
                    ShowContextMenu();
                    return IntPtr.Zero;

                case Native.WM_CLOSE:
                    _stopping = true;
                    Native.KillTimer(hwnd, new UIntPtr(TimerId));
                    Native.DestroyWindow(hwnd);
                    return IntPtr.Zero;

                case Native.WM_DESTROY:
                    Native.KillTimer(hwnd, new UIntPtr(TimerId));
                    _hwnd = IntPtr.Zero;
                    Native.PostQuitMessage(0);
                    return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            _log("窗口消息处理异常: " + ex.Message);
        }

        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void OnTimer()
    {
        // 卸载过程中不能重建窗口，避免窗口过程继续引用将要卸载的程序集。
        if (_stopping || _stop) return;

        if (_hwnd == IntPtr.Zero || !Native.IsWindow(_hwnd))
        {
            RecreateWindow();
            return;
        }

        var utcNow = DateTime.UtcNow;
        bool startupWarmup = _attachedAtMs != 0 && Environment.TickCount64 - _attachedAtMs < 3000;
        double repositionInterval = startupWarmup ? TimerPeriodMs / 1000.0 : RepositionIntervalSeconds;
        bool reposition = (utcNow - _lastReposition).TotalSeconds >= repositionInterval;
        bool geometryChanged = false;
        if (reposition)
        {
            _lastReposition = utcNow;
            var geometry = (_scale, _vertical, _crossLogical);
            Reposition(_lastSnapshot);
            geometryChanged = geometry != (_scale, _vertical, _crossLogical);
        }

        var snap = _lastSnapshot;
        if (snap is { Enabled: false }) return;

        bool hoverChanged = (!_trackingLeave || reposition) && UpdateHoverFromCursor();
        var now = DateTime.Now;
        bool clockChanged = _plan.Mode == Plan.Kind.Standby && _lastClockMinute != now.Ticks / TimeSpan.TicksPerMinute;
        bool noticeChanged = snap?.Notice is { } notice
            && (now >= notice.UntilLocal || _noticeIconRevision != ToastVisual.IconRevision(notice));
        bool themeChanged = reposition && _lastLightTheme != Theme.IsLight();
        if (!_framePresented || geometryChanged || hoverChanged || clockChanged || noticeChanged || themeChanged
            || NeedsAnimation())
        {
            Redraw();
        }

        UpdateTimerTempo();
    }

    private void UpdateTimerTempo()
    {
        uint period = NeedsAnimation() ? AnimationPeriodMs
                    : _lastSnapshot is { Enabled: true } && !_trackingLeave ? HoverPollMs
                    : TimerPeriodMs;
        if (_timerMs == period || _hwnd == IntPtr.Zero) return;
        if (Native.SetTimer(_hwnd, new UIntPtr(TimerId), period, IntPtr.Zero) != UIntPtr.Zero)
            _timerMs = period;
    }

    private bool NeedsAnimation()
    {
        if (_outgoing != null) return true;
        if (_lastSnapshot is not { Enabled: true } snap || _plan.Mode != Plan.Kind.Media) return false;
        return _plan.NeedsScroll || _plan.Line2.Animating
            || (snap.Media.IsPlaying && !_plan.Line2.IsEmpty && _plan.Line2.Scan is >= 0f and < 1f);
    }

    private static (int X, int Y) Coords(IntPtr lParam)
    {
        long v = lParam.ToInt64();
        return (unchecked((short)(v & 0xFFFF)), unchecked((short)((v >> 16) & 0xFFFF)));
    }

    private void OnMouseMove(IntPtr hwnd, IntPtr lParam)
    {
        TrackMouseLeave(hwnd);
        var (x, y) = Coords(lParam);
        if (SetHover(true, x, y)) Redraw();
        UpdateTimerTempo();
    }

    private void TrackMouseLeave(IntPtr hwnd)
    {
        if (_trackingLeave) return;
        var tracking = new Native.TRACKMOUSEEVENT
        {
            cbSize = Marshal.SizeOf<Native.TRACKMOUSEEVENT>(),
            dwFlags = Native.TME_LEAVE,
            hwndTrack = hwnd,
        };
        _trackingLeave = Native.TrackMouseEvent(ref tracking);
    }

    private bool UpdateHoverFromCursor()
    {
        if (!Native.IsWindowVisible(_hwnd)) return SetHover(false, 0, 0);
        if (!Native.GetCursorPos(out var pt) || !Native.GetWindowRect(_hwnd, out var rect)) return false;

        // 圆角透明像素和悬停展开时的重排可能触发误报，按当前窗口矩形复核。
        bool inside = pt.X >= rect.Left && pt.X < rect.Right && pt.Y >= rect.Top && pt.Y < rect.Bottom;
        if (inside)
        {
            IntPtr hitWindow = Native.WindowFromPoint(pt);
            inside = hitWindow == _hwnd || hitWindow == _taskbar
                || (hitWindow != IntPtr.Zero && Native.IsChild(_taskbar, hitWindow));
        }
        return SetHover(inside, pt.X - rect.Left, pt.Y - rect.Top);
    }

    private bool SetHover(bool inside, int x, int y)
    {
        string? hit = inside ? _layout.HitTest(x, y) : null;
        if (hit == "notice") hit = null;

        bool changed = inside != _mouseOver || hit != _hovered;
        _mouseOver = inside;
        _hovered = hit;
        return changed;
    }

    /// <summary>每次进入客户区都显式设置光标，避免继承任务栏父窗口的忙碌光标。</summary>
    private void SetWidgetCursor(IntPtr hwnd)
    {
        var cursor = Native.IDC_ARROW;
        try
        {
            if (Native.GetCursorPos(out var pt) && Native.ScreenToClient(hwnd, ref pt))
            {
                string? action = _layout.HitTest(pt.X, pt.Y);
                if (action is "prev" or "playpause" or "next" or "cover" or "notice")
                    cursor = Native.IDC_HAND;
            }
        }
        catch { }
        Native.SetCursor(Native.LoadCursorW(IntPtr.Zero, cursor));
    }

    private void OnLeftClick(IntPtr hwnd, IntPtr lParam)    {
        var (x, y) = Coords(lParam);
        string? action = _layout.HitTest(x, y);
        if (action == null) return;

        switch (action)
        {
            case "prev": Transport(m => m.Previous()); break;
            case "playpause": Transport(m => m.TogglePlayPause()); break;
            case "next": Transport(m => m.Next()); break;
            case "cover": OpenPlaybackApp(); break;
            case "notice": _model.PushNotice(null); Redraw(); UpdateTimerTempo(); break;
        }
    }

    private void Transport(Action<MediaController> action)
    {
        try
        {
            var m = MediaController.Instance;
            if (m != null) action(m);
        }
        catch (Exception ex)
        {
            _log("媒体控制失败: " + ex.Message);
        }
    }

    private void OpenPlaybackApp()
    {
        var media = _model.Snapshot().Media;
        if (!media.IsActive || string.IsNullOrWhiteSpace(media.AppId)) return;
        if (PlaybackAppLauncher.TryOpen(media.AppId)) return;
        Transport(m => m.OpenCurrentApp());
        _log($"已交由宿主尝试打开媒体应用「{media.AppId}」");
    }

    private void AdjustVerticalOffset(int step)
    {
        int current = Math.Clamp(_model.VerticalOffset, _verticalOffsetRange.Min, _verticalOffsetRange.Max);
        _model.VerticalOffset = Math.Clamp(current + step, _verticalOffsetRange.Min, _verticalOffsetRange.Max);
        _onSettingsChanged?.Invoke();
    }

    // ======================= 右键菜单 =======================

    private void ShowContextMenu()
    {
        IntPtr hMenu = IntPtr.Zero;
        try
        {
            hMenu = Native.CreatePopupMenu();
            if (hMenu == IntPtr.Zero) return;

            var media = _model.Snapshot().Media;
            bool playing = media.IsPlaying;

            Native.AppendMenuW(hMenu, Native.MF_STRING, new UIntPtr(1), playing ? "暂停" : "播放");
            Native.AppendMenuW(hMenu, Native.MF_STRING, new UIntPtr(2), "上一曲");
            Native.AppendMenuW(hMenu, Native.MF_STRING, new UIntPtr(3), "下一曲");
            Native.AppendMenuW(hMenu, Native.MF_SEPARATOR, UIntPtr.Zero, null);

            int pos = _model.Position;
            Native.AppendMenuW(hMenu, Native.MF_STRING | (pos == 0 ? Native.MF_CHECKED : 0), new UIntPtr(10), "位置：任务栏开头");
            Native.AppendMenuW(hMenu, Native.MF_STRING | (pos == 1 ? Native.MF_CHECKED : 0), new UIntPtr(11), "位置：居中");
            Native.AppendMenuW(hMenu, Native.MF_STRING | (pos == 2 ? Native.MF_CHECKED : 0), new UIntPtr(12), "位置：任务栏末尾（贴托盘）");

            // ---- 位置微调子菜单：在当前位置基础上左右挪 ----
            int offset = _model.Offset;
            int verticalOffset = _model.VerticalOffset;
            IntPtr hAdjust = Native.CreatePopupMenu();
            if (hAdjust != IntPtr.Zero)
            {
                Native.AppendMenuW(hAdjust, Native.MF_STRING | Native.MF_GRAYED, new UIntPtr(16),
                    offset == 0 ? "当前偏移：0 px" : $"当前偏移：{(offset > 0 ? "+" : "")}{offset} px");
                Native.AppendMenuW(hAdjust, Native.MF_SEPARATOR, UIntPtr.Zero, null);
                Native.AppendMenuW(hAdjust, Native.MF_STRING, new UIntPtr(17), "◀◀  向左移 50 px");
                Native.AppendMenuW(hAdjust, Native.MF_STRING, new UIntPtr(13), "◀    向左移 10 px");
                Native.AppendMenuW(hAdjust, Native.MF_STRING, new UIntPtr(14), "▶    向右移 10 px");
                Native.AppendMenuW(hAdjust, Native.MF_STRING, new UIntPtr(18), "▶▶  向右移 50 px");
                Native.AppendMenuW(hAdjust, Native.MF_STRING, new UIntPtr(25), "▲    向上移 2 px");
                Native.AppendMenuW(hAdjust, Native.MF_STRING, new UIntPtr(26), "▼    向下移 2 px");
                Native.AppendMenuW(hAdjust, Native.MF_SEPARATOR, UIntPtr.Zero, null);
                Native.AppendMenuW(hAdjust, Native.MF_STRING | Native.MF_GRAYED, new UIntPtr(27), $"上下偏移：{verticalOffset:+0;-0;0} px");
                Native.AppendMenuW(hAdjust, Native.MF_STRING | (offset == 0 && verticalOffset == 0 ? Native.MF_GRAYED : 0), new UIntPtr(15), "偏移归零");

                Native.AppendMenuW(hMenu, Native.MF_POPUP,
                    new UIntPtr(unchecked((ulong)hAdjust.ToInt64())), "位置微调");
            }

            Native.AppendMenuW(hMenu, Native.MF_SEPARATOR, UIntPtr.Zero, null);

            // 媒体控件三档：常显 / 仅悬停 / 隐藏。
            // 之前只有「悬停才显示」，问题是那块的命中区在任务栏这种分层子窗口上并不可靠 ——
            // 鼠标得先压到文字上才展开，展开后又容易在移向按钮的路上缩回去，实际很难点。
            // 默认改成常显；想要旧观感就切到「仅悬停」。
            int controlsMode = _model.ControlsMode;
            Native.AppendMenuW(hMenu, Native.MF_STRING | (controlsMode == Model.ControlsAlways ? Native.MF_CHECKED : 0),
                new UIntPtr(22), "媒体控件：常显");
            Native.AppendMenuW(hMenu, Native.MF_STRING | (controlsMode == Model.ControlsHover ? Native.MF_CHECKED : 0),
                new UIntPtr(23), "媒体控件：仅悬停时显示");
            Native.AppendMenuW(hMenu, Native.MF_STRING | (controlsMode == Model.ControlsHidden ? Native.MF_CHECKED : 0),
                new UIntPtr(24), "媒体控件：隐藏");
            Native.AppendMenuW(hMenu, Native.MF_STRING | (_model.ShowLyrics ? Native.MF_CHECKED : 0), new UIntPtr(21), "显示歌词行");
            Native.AppendMenuW(hMenu, Native.MF_SEPARATOR, UIntPtr.Zero, null);

            Native.AppendMenuW(hMenu, Native.MF_STRING | (media.IsActive && !string.IsNullOrWhiteSpace(media.AppId) ? 0 : Native.MF_GRAYED),
                new UIntPtr(30), "打开正在播放的应用");
            Native.AppendMenuW(hMenu, Native.MF_SEPARATOR, UIntPtr.Zero, null);
            Native.AppendMenuW(hMenu, Native.MF_STRING, new UIntPtr(40), "关闭组件（在插件中心重新启用可恢复）");

            Native.GetCursorPos(out var pt);
            // TrackPopupMenu 的经典要求：先把本窗口设为前台，否则菜单点不掉
            Native.SetForegroundWindow(_hwnd);

            uint cmd = Native.TrackPopupMenu(
                hMenu,
                Native.TPM_LEFTALIGN | Native.TPM_RIGHTBUTTON | Native.TPM_RETURNCMD | Native.TPM_NONOTIFY,
                pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);

            Native.PostMessageW(_hwnd, Native.WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (cmd != 0) HandleMenuCommand((int)cmd);
        }
        catch (Exception ex)
        {
            _log("弹出菜单失败: " + ex.Message);
        }
        finally
        {
            if (hMenu != IntPtr.Zero) Native.DestroyMenu(hMenu);
        }
    }

    private void HandleMenuCommand(int cmd)
    {
        switch (cmd)
        {
            case 1: Transport(m => m.TogglePlayPause()); break;
            case 2: Transport(m => m.Previous()); break;
            case 3: Transport(m => m.Next()); break;

            case 10: _model.Position = 0; _onSettingsChanged?.Invoke(); break;
            case 11: _model.Position = 1; _onSettingsChanged?.Invoke(); break;
            case 12: _model.Position = 2; _onSettingsChanged?.Invoke(); break;

            case 13: _model.Offset -= 10; _onSettingsChanged?.Invoke(); break;
            case 14: _model.Offset += 10; _onSettingsChanged?.Invoke(); break;
            case 17: _model.Offset -= 50; _onSettingsChanged?.Invoke(); break;
            case 18: _model.Offset += 50; _onSettingsChanged?.Invoke(); break;
            case 15: _model.Offset = _model.VerticalOffset = 0; _onSettingsChanged?.Invoke(); break;
            case 25: AdjustVerticalOffset(-2); break;
            case 26: AdjustVerticalOffset(2); break;

            case 22: _model.ControlsMode = Model.ControlsAlways; _onSettingsChanged?.Invoke(); break;
            case 23: _model.ControlsMode = Model.ControlsHover; _onSettingsChanged?.Invoke(); break;
            case 24: _model.ControlsMode = Model.ControlsHidden; _onSettingsChanged?.Invoke(); break;
            case 21: _model.ShowLyrics = !_model.ShowLyrics; _onSettingsChanged?.Invoke(); break;

            case 30: OpenPlaybackApp(); return;

            case 40:
                // 只把自己的窗口先收掉（宿主卸载还有一小段），**不写任何设置**：
                // 「关没关」由宿主的禁用列表说了算，写 enabled=0 会让重新启用永远拉不起来。
                _model.Enabled = false;
                // 再请宿主把本插件整体禁用（插件中心那个开关会同步关掉）。
                // ⚠️ 必须甩到别的线程：宿主卸载本插件时 Dispose 会 Join 这个窗口线程，
                //    在这里同步调用就是「自己等自己」，必然卡死。
                var disable = _onDisableRequested;
                if (disable != null)
                    ThreadPool.QueueUserWorkItem(_ => { try { disable(); } catch { } });
                break;
        }

        Reposition();
        Redraw();
        UpdateTimerTempo();
    }

    private Action? _onSettingsChanged;
    private Action? _onDisableRequested;

    /// <summary>菜单里改了配置时回调出去（插件用它写回宿主的注册表设置）。</summary>
    public void SetSettingsChangedHandler(Action handler) => _onSettingsChanged = handler;

    /// <summary>
    /// 「关闭组件」菜单项的回调。菜单跑在窗口线程上，实现方必须在后台线程调用宿主
    /// （见 case 40 的注释），否则卸载时自己等自己。
    /// </summary>
    public void SetDisableHandler(Action handler) => _onDisableRequested = handler;
}
