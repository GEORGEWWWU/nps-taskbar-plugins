using System;
using System.Diagnostics;
using SkiaSharp;

namespace NpsTaskbarWidget;

/// <summary>任务栏组件要展示的一份媒体状态（从宿主数据桥拷过来的纯托管副本）。</summary>
internal sealed class MediaView
{
    public bool IsActive;
    public bool IsPlaying;
    public string Title = "";
    public string Artist = "";
    public string AppId = "";
    public string Lyric = "";
    public string LyricTranslation = "";
    public bool HasLyricTranslation;
    public bool HasSeenLyrics;

    /// <summary>
    /// 宿主报告的「当前歌词行」进度 0~1。
    /// 用于识别普通歌词的重复句，并校准没有逐字时间轴时的扫光速度。
    /// </summary>
    public float LyricProgress;

    /// <summary>
    /// 实际用于绘制的扫光进度 0~1（由 <see cref="Model.Snapshot"/> 按本地时钟线性算出）。
    /// &lt; 0 表示这次不做扫光。
    /// </summary>
    public float LyricScan;

    /// <summary>上一句歌词（换句时做上移淡出用；换歌为空）。</summary>
    public string PrevLyric = "";
    public float PrevLyricScan = -1f;

    /// <summary>换句动画进度 0~1（已做 ease-out），1 = 动画结束。</summary>
    public float LyricAnim = 1f;

    public bool HasTimeline;
    public double DurationSeconds;
    public double PositionSeconds;
    public float Progress;
    public string Elapsed = "0:00";
    public string Total = "0:00";
    public long CoverVersion;

    /// <summary>已解码的封面（宿主只发 PNG 字节，解码在插件这边做）。</summary>
    public SKImage? Cover;

    /// <summary>
    /// 宿主给的**本行逐字时间轴**（yrc）。null = 这首歌没有逐字歌词 / 这一行没有时间戳。
    /// 有它就按宿主同一套算法算扫光，扫光与灵动岛逐字对齐。
    /// </summary>
    public NotchPeninsula.Plugins.LyricWordTimeline? LyricTimeline;

    /// <summary>宿主报的「本行已播放毫秒」（含歌词延迟，暂停不涨）。</summary>
    public double LyricLineElapsedMs;

    public MediaView Clone() => (MediaView)MemberwiseClone();
}

/// <summary>一条系统通知。</summary>
internal sealed class NoticeView
{
    /// <summary>宿主给的稳定标识：同一条通知的补充（图标后到）会复用同一个 Id。</summary>
    public long NoticeId;
    public string AppName = "";
    public string Title = "";
    public string Body = "";
    /// <summary>应用 AUMID：logo 由插件经 host.GetAppLogo 独立获取（四级解析 + 宿主缓存）。</summary>
    public string Aumid = "";
    public SKImage? Icon;
    public DateTime UntilLocal;
}

/// <summary>
/// 组件共享状态。
///
/// 线程模型：媒体事件在宿主的采样线程上投递，通知事件在宿主 UI 线程上投递，
/// 而绘制 / 命中都在本插件自己的窗口线程上。所以所有写入走 <see cref="UpdateMedia"/> /
/// <see cref="PushNotice"/>，读取走 <see cref="Snapshot"/>，内部统一用一把锁保护。
/// </summary>
internal sealed class Model
{
    private readonly object _lock = new();

    private MediaView _media = new();
    private NoticeView? _notice;

    // ---- 歌词时钟与换句动画 ----
    private const double DefaultLineSeconds = 3.0;
    private const double MinLineSeconds = 1.0;
    private const double MaxLineSeconds = 15.0;
    private const double SyncSeconds = 0.6;
    private const double LineAnimSeconds = 0.35;

    private long _lyricClockAt = Stopwatch.GetTimestamp();
    private double _lineElapsedSeconds;
    private double _lastLineSeconds;
    private double _lineScan;
    private double _lineScanRate;
    private double _wordElapsedMs;
    private double _wordClockRate = 1.0;

    private string _prevLyric = "";
    private float _prevLyricScan = -1f;
    private long? _lineChangedAt;

    // ---- 配置（持久化在宿主的注册表设置里）----
    private int _position = 2;          // 0=任务栏开头 1=居中 2=任务栏末尾
    private int _offset;                // 在 Position 基础上的左右微调（逻辑像素，正 = 向任务栏末尾方向）
    private int _verticalOffset;        // 屏幕上下微调（物理像素，正 = 向下）
    private int _controlsMode = ControlsAlways; // 媒体控件：0=隐藏 2=常显 3=仅悬停
    private bool _showLyrics = true;
    private bool _enabled = true;       // 右键「关闭组件」用

    /// <summary>微调范围（逻辑像素）。实际还会被任务栏边界二次夹紧，这里只是别让它无限累加。</summary>
    public const int OffsetLimit = 600;

    /// <summary>媒体控件：隐藏。</summary>
    public const int ControlsHidden = 0;
    /// <summary>媒体控件：常显（默认 —— 靠悬停才出现实在不好点，见 README）。</summary>
    public const int ControlsAlways = 2;
    /// <summary>媒体控件：只有鼠标在组件上时才占位（旧的默认行为）。</summary>
    public const int ControlsHover = 3;

    public static int NormalizeControlsMode(int mode) => mode switch
    {
        0 => ControlsHidden,
        3 => ControlsHover,
        _ => ControlsAlways,   // 1 是旧版的「显示（悬停展开）」→ 现在归到常显
    };

    public int Position { get { lock (_lock) return _position; } set { lock (_lock) _position = value; } }
    public int Offset
    {
        get { lock (_lock) return _offset; }
        set { lock (_lock) _offset = Math.Clamp(value, -OffsetLimit, OffsetLimit); }
    }
    public int VerticalOffset
    {
        get { lock (_lock) return _verticalOffset; }
        set { lock (_lock) _verticalOffset = Math.Clamp(value, -OffsetLimit, OffsetLimit); }
    }
    public int ControlsMode
    {
        get { lock (_lock) return _controlsMode; }
        set { lock (_lock) _controlsMode = NormalizeControlsMode(value); }
    }
    public bool ShowLyrics { get { lock (_lock) return _showLyrics; } set { lock (_lock) _showLyrics = value; } }
    public bool Enabled { get { lock (_lock) return _enabled; } set { lock (_lock) _enabled = value; } }

    public string Title { get { lock (_lock) return _media.Title; } }

    /// <summary>宿主推来一份新的媒体快照。返回 true = 内容确实变了（需要重绘）。</summary>
    public bool UpdateMedia(MediaView next)
    {
        lock (_lock)
        {
            bool changed = next.CoverVersion != _media.CoverVersion
                           || !ReferenceEquals(next.Cover, _media.Cover)
                           || !ReferenceEquals(next.LyricTimeline, _media.LyricTimeline)
                           || Math.Abs(next.LyricLineElapsedMs - _media.LyricLineElapsedMs) > 1.0
                           || next.Title != _media.Title
                           || next.Artist != _media.Artist
                           || next.Lyric != _media.Lyric
                           || next.LyricTranslation != _media.LyricTranslation
                           || next.IsPlaying != _media.IsPlaying
                           || next.IsActive != _media.IsActive
                           || Math.Abs(next.Progress - _media.Progress) > 0.002f
                           || next.Elapsed != _media.Elapsed
                           || next.Total != _media.Total
                           || next.HasTimeline != _media.HasTimeline;

            bool lyricChanged = UpdateLyricClock(next);
            _media = next;
            return changed || lyricChanged;
        }
    }

    /// <summary>校准歌词时钟及换句动画（调用方必须已持锁）。</summary>
    private bool UpdateLyricClock(MediaView next)
    {
        long now = Stopwatch.GetTimestamp();
        double sinceSample = Stopwatch.GetElapsedTime(_lyricClockAt, now).TotalSeconds;
        double played = _media.IsPlaying ? sinceSample : 0.0;
        double positionDelta = next.PositionSeconds - _media.PositionSeconds;
        bool trackChanged = next.Title != _media.Title || next.Artist != _media.Artist
                            || next.AppId != _media.AppId || next.IsActive != _media.IsActive;
        next.HasSeenLyrics = !string.IsNullOrEmpty(next.Lyric) || (!trackChanged && _media.HasSeenLyrics);
        bool seeked = !trackChanged && next.HasTimeline && _media.HasTimeline
                      && (positionDelta < -0.45 || positionDelta > played + 0.9);
        bool wordLineChanged = next.LyricTimeline != null && _media.LyricTimeline != null
                               && !ReferenceEquals(next.LyricTimeline, _media.LyricTimeline);
        // 普通歌词没有行标识，只在进度明显从句尾回到句首时识别重复唱词。
        bool repeated = next.LyricTimeline == null && _media.LyricTimeline == null
                        && _media.LyricProgress > 0.65f && next.LyricProgress < 0.3f;
        bool lineChanged = next.Lyric != _media.Lyric || wordLineChanged || repeated;
        bool restartClock = trackChanged || seeked || lineChanged;

        double previousWordMs = _wordElapsedMs + played * 1000.0 * _wordClockRate;
        double previousScan = Math.Min(1.0, _lineScan + played * _lineScanRate);
        _lineElapsedSeconds += played;
        if (trackChanged)
        {
            _lastLineSeconds = 0.0;
        }
        else if (lineChanged && !seeked && !string.IsNullOrEmpty(_media.Lyric)
                 && _lineElapsedSeconds is >= MinLineSeconds and <= MaxLineSeconds)
        {
            _lastLineSeconds = _lastLineSeconds == 0.0
                ? _lineElapsedSeconds
                : (_lastLineSeconds + _lineElapsedSeconds) * 0.5;
        }

        if (restartClock)
        {
            _prevLyric = lineChanged && !trackChanged && !seeked ? _media.Lyric : "";
            _prevLyricScan = _media.LyricTimeline?.ProgressAt(previousWordMs) ?? (float)previousScan;
            _lineChangedAt = string.IsNullOrEmpty(_prevLyric) ? null : now;
            _lineElapsedSeconds = 0.0;
        }

        _lyricClockAt = now;
        if (next.LyricTimeline != null)
        {
            bool hasAnchor = !restartClock && _media.LyricTimeline != null;
            _wordElapsedMs = hasAnchor ? previousWordMs : next.LyricLineElapsedMs;
            // 从当前显示位置续播，利用小幅变速消化宿主快照的误差。
            double correction = (next.LyricLineElapsedMs - _wordElapsedMs) / (SyncSeconds * 1000.0);
            _wordClockRate = 1.0 + Math.Clamp(correction, -0.3, 0.3);
        }
        else
        {
            double targetScan = Math.Clamp(next.LyricProgress, 0f, 1f);
            if (restartClock)
                _lineScan = targetScan;
            else
                _lineScan = _media.LyricTimeline?.ProgressAt(previousWordMs) ?? previousScan;

            double nominalRate = 1.0 / (_lastLineSeconds > 0.0 ? _lastLineSeconds : DefaultLineSeconds);
            double correction = (targetScan - _lineScan) / SyncSeconds;
            _lineScanRate = Math.Clamp(nominalRate + correction, nominalRate * 0.25, nominalRate * 2.0);
        }

        return restartClock;
    }

    private float KaraokeScan(long now)
    {
        if (string.IsNullOrEmpty(_media.Lyric)) return -1f;

        double played = _media.IsPlaying ? Stopwatch.GetElapsedTime(_lyricClockAt, now).TotalSeconds : 0.0;
        return _media.LyricTimeline?.ProgressAt(_wordElapsedMs + played * 1000.0 * _wordClockRate)
               ?? (float)Math.Min(1.0, _lineScan + played * _lineScanRate);
    }

    /// <summary>换句动画进度 0~1（ease-out cubic，与灵动岛同一套缓动）。</summary>
    private float LyricAnim(long now)
    {
        if (_lineChangedAt is not long started) return 1f;
        float t = (float)Math.Min(1.0, Stopwatch.GetElapsedTime(started, now).TotalSeconds / LineAnimSeconds);
        float inv = 1f - t;
        return 1f - inv * inv * inv;
    }

    // ---- 应用 logo 独立获取 ----
    private Func<string?, SKBitmap?>? _logoResolver;

    /// <summary>
    /// 注入「AUMID → 应用 logo」解析器（实现为 host.GetAppLogo：四级解析 + 宿主统一缓存）。
    /// 通知首帧时解析可能还没完成（返回 null），Snapshot 每次懒重取 —— 命中缓存的那一刻
    /// 填进 NoticeView.Icon，之后不再调用（Copy 只发生一次）。
    /// </summary>
    public void SetLogoResolver(Func<string?, SKBitmap?>? resolver) => _logoResolver = resolver;

    public void PushNotice(NoticeView? notice)
    {
        lock (_lock)
        {
            if (notice != null && _notice != null
                && notice.NoticeId != 0 && _notice.NoticeId == notice.NoticeId)
            {
                // 同一条通知的补充帧（图标解析完成）：沿用原截止时间，别把 5 秒重新计时
                notice.UntilLocal = _notice.UntilLocal;
            }
            _notice = notice;
        }
    }

    /// <summary>当前生效的通知（过期自动作废）。</summary>
    public NoticeView? ActiveNotice()
    {
        lock (_lock)
        {
            if (_notice == null) return null;
            if (DateTime.Now >= _notice.UntilLocal) { _notice = null; return null; }
            return _notice;
        }
    }

    /// <summary>取一份只读快照给渲染线程用（引用拷贝，很便宜）。</summary>
    public Snapshot Snapshot()
    {
        lock (_lock)
        {
            var notice = _notice;
            if (notice != null && DateTime.Now >= notice.UntilLocal) { _notice = null; notice = null; }

            long now = Stopwatch.GetTimestamp();
            var media = _media.Clone();
            media.LyricScan = KaraokeScan(now);

            // 通知 logo 懒重取：首帧解析中（Icon=null）时每次快照再试一次，宿主缓存命中即填。
            if (_notice != null && _notice.Icon == null
                && !string.IsNullOrEmpty(_notice.Aumid))
            {
                if (_logoResolver?.Invoke(_notice.Aumid) is { } logo) _notice.Icon = SKImage.FromBitmap(logo);
            }
            media.LyricAnim = LyricAnim(now);
            media.PrevLyric = _prevLyric;
            media.PrevLyricScan = _prevLyricScan;

            return new Snapshot
            {
                Media = media,
                Notice = notice,
                Position = _position,
                Offset = _offset,
                ControlsMode = _controlsMode,
                ShowLyrics = _showLyrics,
                Enabled = _enabled,
            };
        }
    }
}

internal sealed class Snapshot
{
    public MediaView Media = new();
    public NoticeView? Notice;
    public int Position;
    public int Offset;
    public int ControlsMode;
    public bool ShowLyrics;
    public bool Enabled;

    public bool HasMedia => Media.IsActive;
    public bool ShowingNotice => Notice != null;

    /// <summary>本帧要不要给媒体控件占位（常显，或悬停展开）。</summary>
    public bool ControlsVisible(bool mouseOver)
        => ControlsMode == Model.ControlsAlways
           || (ControlsMode == Model.ControlsHover && mouseOver);
}
