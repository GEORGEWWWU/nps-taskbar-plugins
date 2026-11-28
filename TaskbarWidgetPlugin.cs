using System;
using NotchPeninsula;
using NotchPeninsula.Plugins;
using SkiaSharp;

namespace NpsTaskbarWidget;

/// <summary>
/// NPS 任务栏组件插件入口。
///
/// 做三件事：
///   1) 订阅宿主只读数据桥（PluginDataBridge）拿 SMTC 快照与系统通知；
///   2) 起一个任务栏窗口（TaskbarHost），把它挂到 Windows 任务栏上；
///   3) 把数据喂给窗口，自绘「待机时间日期 / 媒体控制 / 消息通知」。
///
/// 刻意不在灵动岛上注册任何 IWidget：这个插件的产物就是任务栏上那一条，
/// 岛上的显示开关与它无关（要停用直接在插件中心禁用即可）。
/// </summary>
public sealed class TaskbarWidgetPlugin : INotchPlugin, IDisposable
{
    private IPluginHost? _host;
    private readonly Model _model = new();
    private TaskbarHost? _host2;
    private bool _disposed;

    // ---- 封面解码缓存 ----
    //
    // 宿主只在**缩略图引用**变了时重新编码 PNG 并涨一次 CoverVersion，所以判「要不要重解码」
    // 不能只看版本号：
    //   ① 同一版本也可能先后给不同字节（宿主先把兜底的应用图标贴上来，真封面后到）；
    //   ② 解码失败绝不能用 null 覆盖已有封面，否则这张图在下一版到来前永远空着
    //      —— 用户看到的就是「明明有封面，任务栏只有一个图标」。
    // 因此按「版本号 + 字节数组引用」双判，并在失败时保留旧图等下一拍重试。
    private readonly object _coverLock = new();
    private long _coverVersion = -1;
    private byte[]? _coverBytes;
    private SKImage? _coverImage;

    /// <summary>退役封面：绘制线程可能还在画上一帧的那张，直接 Dispose 就是 use-after-dispose。</summary>
    private readonly Queue<SKImage> _retiredCovers = new();
    private const int RetiredCoverKeep = 8;
    private const int CoverMaxPixels = 192;

    public string Id => "com.notchpeninsula.taskbarwidget";
    public string DisplayName => "NPSTaskbarWidget";
    // ⚠ 这个版本号要和插件市场（nps.georgewu.top）上「任务栏组件」那条目的 version 保持一致：
    //    插件中心按它显示已装版本、和市场版本对账，两边不一致就会出现「装了新版却还显示旧版本」
    //    或者反过来提示可更新。改完记得同步 NpsTaskbarWidget.csproj 的 <Version>。
    public string Version => "1.3.3";
    public string Author => "Ryenryen";

    public void Initialize(IPluginHost host)
    {
        _host = host;
        Log.Info("[TaskbarWidget] 正在初始化任务栏组件");

        // ---- 读取持久化配置 ----
        _model.Position = ParseInt(host.GetSetting("position", "2"), 2, 0, 2);
        _model.Offset = ParseInt(host.GetSetting("offset", "0"), 0, -Model.OffsetLimit, Model.OffsetLimit);
        _model.VerticalOffset = ParseInt(host.GetSetting("verticalOffset", "0"), 0, -Model.OffsetLimit, Model.OffsetLimit);
        // controls：0=隐藏 2=常显 3=仅悬停。旧版只有 "1"（显示，但必须悬停才展开）——
        // 那一档实际很难点，所以 "1" 现在归到常显；想要旧观感可在右键菜单切到「仅悬停」。
        _model.ControlsMode = Model.NormalizeControlsMode(ParseInt(host.GetSetting("controls", "2"), 2, 0, 3));
        _model.ShowLyrics = host.GetSetting("lyrics", "1") != "0";
        // 「组件是否显示」不持久化：插件只要被加载就该显示。
        // 右键「关闭组件」走的是 host.DisableSelf()（宿主禁用列表），不是这个开关 ——
        // 以前把 enabled=0 写进设置，导致用户在插件中心重新启用、甚至重载插件后，
        // Initialize 一读又是 0，窗口直接 SW_HIDE，怎么都拉不起来。
        _model.Enabled = true;

        // ---- 任务栏窗口 ----
        _host2 = new TaskbarHost(_model, Log.Warn);
        _host2.SetSettingsChangedHandler(SaveSettings);
        // 「关闭组件」不只是本插件内部停用：要连插件中心那个开关一起关掉，
        // 否则中心还显示「运行中」、重启又被拉起来，两边对不上。
        _host2.SetDisableHandler(() =>
        {
            try { _host?.DisableSelf(); }
            catch (Exception ex) { Log.Warn("[TaskbarWidget] 请求宿主禁用失败: " + ex.Message); }
        });
        // 通知 logo 独立获取：走宿主四级解析 + 统一缓存（与岛内 Toast 同源），插件侧懒重取。
        _model.SetLogoResolver(aumid =>
        {
            try { return _host?.GetAppLogo(aumid); }
            catch { return null; }   // 老宿主没有这个成员：退回占位图
        });
        _host2.Start();

        // ---- 订阅宿主数据 ----
        try
        {
            PluginDataBridge.MediaChanged += OnMedia;
            PluginDataBridge.SystemNotification += OnNotification;
            PluginDataBridge.EnsureStarted();

            // 订阅那一刻可能已经有一份快照了，先取一次，避免要等下一拍才有画面
            var current = PluginDataBridge.CurrentMedia;
            if (current != null) OnMedia(current);
        }
        catch (Exception ex)
        {
            Log.Warn("[TaskbarWidget] 订阅宿主数据失败: " + ex.Message);
        }

        // 宿主换字体 → 组件文字也要重画
        try { PluginFont.Changed += OnFontChanged; } catch { }
    }

    private void OnFontChanged()
    {
        try { _host2?.PostRedraw(); } catch { }
    }

    // ---- 宿主 → 组件 ----

    private void OnMedia(MediaSnapshot s)
    {
        try
        {
            if (_disposed) return;

            var view = new MediaView
            {
                IsActive = s.IsActive,
                IsPlaying = s.IsPlaying,
                Title = s.Title,
                Artist = s.Artist,
                AppId = s.AppId,
                Lyric = s.Lyric,
                LyricTranslation = s.LyricTranslation,
                HasLyricTranslation = s.HasLyricTranslation,
                LyricProgress = s.LyricProgress,
                LyricTimeline = s.LyricTimeline,
                LyricLineElapsedMs = s.LyricLineElapsedMs,
                HasTimeline = s.HasTimeline,
                DurationSeconds = s.Duration.TotalSeconds,
                PositionSeconds = s.Position.TotalSeconds,
                Progress = s.TimelineProgress,
                Elapsed = s.Elapsed,
                Total = s.Total,
                CoverVersion = s.CoverVersion,
                Cover = ResolveCover(s),
            };

            if (_model.UpdateMedia(view)) _host2?.PostRedraw();
        }
        catch (Exception ex)
        {
            Log.Warn("[TaskbarWidget] 处理媒体数据失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 取当前封面（按「版本号 + 字节引用」缓存解码结果）。
    /// 宿主发的是 PNG 字节的安全拷贝，解码在本插件这边做。
    /// </summary>
    private SKImage? ResolveCover(MediaSnapshot s)
    {
        lock (_coverLock)
        {
            bool sameBytes = ReferenceEquals(s.CoverPng, _coverBytes);
            if (s.CoverVersion == _coverVersion && sameBytes) return _coverImage;

            _coverVersion = s.CoverVersion;
            _coverBytes = s.CoverPng;

            if (s.CoverPng == null || s.CoverPng.Length == 0)
            {
                // 宿主明确表示「这一版没有封面」（换曲清空 / 或这一版还没编出图）：
                // 跟着清掉，别把上一首的图留在屏上。
                RetireCover(_coverImage);
                _coverImage = null;
                return null;
            }

            var decoded = DecodeCover(s.CoverPng);
            if (decoded != null)
            {
                RetireCover(_coverImage);
                _coverImage = decoded;
            }
            // 解码失败：保留旧图，下一拍（字节 / 版本再变）重试，绝不留空
            return _coverImage;
        }
    }

    /// <summary>退役一张封面。绘制线程可能还在用上一帧的引用，所以留几代再 Dispose。</summary>
    private void RetireCover(SKImage? image)
    {
        if (image == null) return;
        _retiredCovers.Enqueue(image);
        while (_retiredCovers.Count > RetiredCoverKeep)
        {
            try { _retiredCovers.Dequeue().Dispose(); } catch { }
        }
    }

    private void OnNotification(ToastNotice n)
    {
        try
        {
            if (_disposed) return;

            // 组件已关闭时不打扰
            if (!_model.Enabled) return;

            var notice = new NoticeView
            {
                NoticeId = n.NoticeId,
                AppName = n.AppName,
                Title = n.Title,
                Body = n.Body,
                Aumid = n.Aumid ?? "",
                Icon = Decode(n.IconPng),   // 宿主不再推 logo 位图（null）：由 Snapshot 懒取 host.GetAppLogo
                UntilLocal = DateTime.Now.AddSeconds(5),
            };

            _model.PushNotice(notice);
            _host2?.PostRedraw();
        }
        catch (Exception ex)
        {
            Log.Warn("[TaskbarWidget] 处理通知失败: " + ex.Message);
        }
    }

    private static SKImage? Decode(byte[]? png)
    {
        if (png == null || png.Length == 0) return null;
        try { return SKImage.FromEncodedData(png); }
        catch { return null; }
    }

    private static SKImage? DecodeCover(byte[] png)
    {
        var image = Decode(png);
        if (image == null) return null;
        int maxDimension = Math.Max(image.Width, image.Height);
        if (maxDimension <= CoverMaxPixels) return image;

        // 封面最大显示为 34 DIP。按任务栏需要的像素量保存缩图，避免缓存原尺寸专辑图。
        using (image)
        {
            float scale = (float)CoverMaxPixels / maxDimension;
            int width = Math.Max(1, (int)MathF.Round(image.Width * scale));
            int height = Math.Max(1, (int)MathF.Round(image.Height * scale));
            using var scaled = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var pixels = scaled.PeekPixels();
            if (!image.ScalePixels(pixels, SKFilterQuality.Medium, SKImageCachingHint.Disallow))
                return null;

            scaled.SetImmutable();
            return SKImage.FromBitmap(scaled);
        }
    }

    private void SaveSettings()
    {
        var host = _host;
        if (host == null) return;
        try
        {
            host.SetSetting("position", _model.Position.ToString());
            host.SetSetting("offset", _model.Offset.ToString());
            host.SetSetting("verticalOffset", _model.VerticalOffset.ToString());
            host.SetSetting("controls", _model.ControlsMode.ToString());
            host.SetSetting("lyrics", _model.ShowLyrics ? "1" : "0");
            // 不再写 "enabled"：它会让「关闭 → 重新启用」变成单向操作（详见 Initialize 的注释）。
        }
        catch (Exception ex)
        {
            Log.Warn("[TaskbarWidget] 保存设置失败: " + ex.Message);
        }
    }

    private static int ParseInt(string s, int fallback, int min, int max)
        => int.TryParse(s, out var v) ? Math.Clamp(v, min, max) : fallback;

    public void Dispose()
    {
        _disposed = true;

        try { PluginDataBridge.MediaChanged -= OnMedia; } catch { }
        try { PluginDataBridge.SystemNotification -= OnNotification; } catch { }
        try { PluginFont.Changed -= OnFontChanged; } catch { }

        try { _host2?.Dispose(); } catch { }
        _host2 = null;

        // 窗口线程已经退了，这时才敢真的释放封面位图
        lock (_coverLock)
        {
            try { _coverImage?.Dispose(); } catch { }
            _coverImage = null;
            while (_retiredCovers.Count > 0)
            {
                try { _retiredCovers.Dequeue().Dispose(); } catch { }
            }
        }

        Log.Info("[TaskbarWidget] 已卸载任务栏组件");
    }
}
