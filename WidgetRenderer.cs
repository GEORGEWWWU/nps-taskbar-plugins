using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Win32;
using SkiaSharp;

namespace NpsTaskbarWidget;

/// <summary>命中区：一个矩形 + 一个动作名。</summary>
internal readonly record struct HitInfo(SKRect Rect, string Action);

/// <summary>一帧的命中布局（由最后一次 Draw 填充，命中检测直接用）。</summary>
internal sealed class FrameLayout
{
    public readonly List<HitInfo> Hits = new();

    public void Clear() => Hits.Clear();

    public void Add(SKRect rect, string action) => Hits.Add(new HitInfo(rect, action));

    /// <summary>后加入的优先（小按钮压在封面之上）。</summary>
    public string? HitTest(float x, float y)
    {
        for (int i = Hits.Count - 1; i >= 0; i--)
            if (Hits[i].Rect.Contains(x, y)) return Hits[i].Action;
        return null;
    }
}

/// <summary>
/// 第二行（歌词 / 通知正文）的构成。
///
/// 歌词只画原词一行 —— 灵动岛那边是「原词 + 译文」两行，但任务栏上这块地方只有一行的高度，
/// 拼起来会变成又长又挤的杂烩，所以这里只取原词。
/// </summary>
internal readonly struct Line2Spec
{
    /// <summary>本行正文。</summary>
    public readonly string Text;
    /// <summary>上一句（换句动画时向上滑出的那一行；没有则为空）。</summary>
    public readonly string Prev;
    public readonly float PrevScan;
    /// <summary>卡拉 OK 扫光进度 0~1；&lt; 0 表示这一行不做扫光。</summary>
    public readonly float Scan;
    /// <summary>换句动画进度 0~1（已 ease-out），1 = 动画结束。</summary>
    public readonly float Anim;
    /// <summary>换句动画的上下位移距离（逻辑像素）。</summary>
    public readonly float Step;

    public Line2Spec(string text, float scan = -1f, string prev = "", float anim = 1f, float step = 0f, float prevScan = -1f)
    {
        Text = text ?? "";
        Prev = prev ?? "";
        PrevScan = prevScan;
        Scan = scan;
        Anim = anim;
        Step = step;
    }

    public bool IsEmpty => string.IsNullOrEmpty(Text);
    public bool Animating => Anim < 1f && Step > 0f && !string.IsNullOrEmpty(Prev);
}

/// <summary>排版方案（逻辑像素）。Build 与 Draw 共用它，保证窗口尺寸和画出来的内容一致。</summary>
internal sealed class Plan
{
    public enum Kind { Standby, Media, Notice }

    public Kind Mode = Kind.Standby;
    public bool Small;
    public float W, H;

    /// <summary>任务栏太矮时退化成单行。</summary>
    public bool TwoLines;

    /// <summary>第二行的文案（Build 时算好，Draw 直接用，避免两边算得不一致）。</summary>
    public Line2Spec Line2;

    public bool ShowCover;
    public float CoverSize;

    public float InfoWidth;

    public bool ShowControls;
    public float CtrlBtn;

    /// <summary>第一行「歌手 - 歌名」；第二行歌词 / 通知的发送者与内容。</summary>
    public float Line1Size, Line2Size;
    public float TimeSize, DateSize;

    /// <summary>
    /// 标题或歌词超出一行可视宽 → 需要滚动。窗口线程据此切快拍重绘，
    /// 否则 500ms 慢拍下文字会 17px 一跳，看不成滚动。
    /// </summary>
    public bool NeedsScroll;

    public float NoticeIconSize;
}

internal static class WidgetRenderer
{
    // ---- 布局常量（逻辑像素）----
    private const float Pad = 6f;
    private const float GapCover = 8f;
    private const float GapCtrl = 8f;
    private const float BtnGap = 2f;
    private const float LineGap = 2f;
    private const float TwoLineMinHeight = 28f;

    /// <summary>两行文字用的共享画笔（只跑在窗口线程上；每次使用都重设字号 / 字体 / 颜色）。</summary>
    private static readonly SKPaint TextPaint = new() { IsAntialias = true };

    /// <summary>
    /// 换句动画的上下位移（逻辑像素）。灵动岛用 10px，但任务栏这块两行是紧贴着的，
    /// 10px 会让滑出的旧句直接压到「歌手 - 歌名」上，所以收一点。
    /// </summary>
    private const float LineAnimStep = 8f;

    // ---- 标题跑马灯（与宿主 Renderer.MediaWidget.MediaTitleScrollOffset 同款）----
    // 匀速向左滚，滚完一整条 + 几个空格宽后接下一轮。
    // 速度从 34 降到 22 px/s：慢一点更好读，但慢速对「亚像素抖」更敏感，
    // 所以偏移必须整像素量化（见 TitleScrollOffset 末尾），并且滚动期间关掉 SubpixelText。
    private const float TitleMarqueeSpeed = 22f;
    private const string TitleMarqueeGap = "     ";

    private static string _marqueeText = "";
    private static long _marqueeTickMs;
    private static float _marqueeOffset;

    /// <summary>标题超出可视宽后的横向偏移（设备像素）；放得下就是 0。</summary>
    private static float TitleScrollOffset(string text, float textWidth, float viewWidth,
                                           float gap, float speedPerSec)
    {
        if (string.IsNullOrEmpty(text) || textWidth <= viewWidth)
        {
            _marqueeText = text;
            _marqueeOffset = 0f;
            return 0f;
        }

        long now = Environment.TickCount64;
        if (_marqueeText != text)
        {
            // 换曲 / 换标题从 0 开始，别接着上一首的位置滚。
            _marqueeText = text;
            _marqueeOffset = 0f;
            _marqueeTickMs = now;
            return 0f;
        }

        long dtMs = now - _marqueeTickMs;
        _marqueeTickMs = now;
        // 长间隔多半是系统休眠 / 长时间没重绘：跳过这一拍，别让文字瞬移一大段。
        if (dtMs > 0 && dtMs < 500)
            _marqueeOffset += dtMs * 0.001f * speedPerSec;

        float period = textWidth + gap;
        if (period <= 0f) return 0f;
        _marqueeOffset %= period;
        if (_marqueeOffset < 0f) _marqueeOffset = 0f;

        // 整像素量化：亚像素平移会让字形边缘每帧重新抗锯齿，慢速滚动时肉眼看就是「闪」，
        // 中文笔画密，比英文明显得多。落到整像素后每 1~2 帧跳一次，但完全不闪。
        return MathF.Round(_marqueeOffset);
    }

    /// <summary>
    /// 歌词横向滚动量（与宿主 Renderer.Media.LyricScrollOffset 同款）：
    /// 把「progress 对应的那个字」放在可视区 40% 处，并夹在 [0, 文字宽 - 可视宽]。
    /// </summary>
    private static float LyricScrollOffset(float textWidth, float viewWidth, float progress)
    {
        if (viewWidth <= 1f || textWidth <= viewWidth + 0.5f) return 0f;
        float maxScroll = textWidth - viewWidth;
        float want = textWidth * Math.Clamp(progress, 0f, 1f) - viewWidth * 0.4f;
        // 整像素量化：半像素档仍会触到亚像素抗锯齿，中文边缘照样抖；落到整像素才真的不闪。
        return MathF.Round(Math.Clamp(want, 0f, maxScroll));
    }

    /// <summary>
    /// 生成排版方案。crossLogical = 任务栏窄边长度（逻辑像素）。
    /// 高度刻意留出上下边距（cross − 11），不让内容贴着任务栏上下边界。
    /// mouseOver：鼠标是否在组件上 —— 媒体控件只在 hover 时才占位，平时不占空间。
    /// </summary>
    public static void Build(Plan plan, Snapshot snap, float crossLogical, bool mouseOver)
    {
        plan.Small = crossLogical < 40f;
        plan.H = Math.Clamp(crossLogical - 11f, 20f, 42f);
        plan.TwoLines = plan.H >= TwoLineMinHeight;

        if (snap.Notice != null) BuildNotice(plan, snap);
        else if (snap.HasMedia) BuildMedia(plan, snap, mouseOver);
        else BuildStandby(plan);
    }

    // ---------------- 待机：时间 + 日期（单行） ----------------

    private static void BuildStandby(Plan plan)
    {
        plan.Mode = Plan.Kind.Standby;
        plan.TwoLines = false;
        plan.ShowCover = false;
        plan.ShowControls = false;
        plan.NeedsScroll = false;
        plan.Line2 = default;
        plan.TimeSize = MathF.Max(11f, MathF.Round(plan.H * 0.54f, 1));
        plan.DateSize = plan.TimeSize;

        // 一律走逐 run 兜底测量：日期 / 星期在不同区域设置下可能是任意文字
        float timeW = FontFallback.Measure(TimeText(), PluginFont.SemiBold, plan.TimeSize);
        float dateW = FontFallback.Measure(DateText(), PluginFont.SemiBold, plan.DateSize);

        plan.InfoWidth = timeW + 8f + dateW;
        plan.W = Pad * 2f + plan.InfoWidth;
    }

    // ---------------- 媒体：两行 ----------------

    private static void BuildMedia(Plan plan, Snapshot snap, bool mouseOver)
    {
        plan.Mode = Plan.Kind.Media;
        var m = snap.Media;

        plan.Line1Size = plan.TwoLines ? 13f : 12f;
        bool lyricsVisible = plan.TwoLines && snap.ShowLyrics && m.HasSeenLyrics;
        plan.Line2Size = lyricsVisible ? 11.5f : 0f;
        plan.Line2 = lyricsVisible
            ? new Line2Spec(m.Lyric, m.LyricScan, m.PrevLyric, m.LyricAnim, LineAnimStep, m.PrevLyricScan)
            : default;

        plan.ShowCover = true;
        plan.CoverSize = Math.Clamp(plan.H - 5f, 18f, 34f);

        // 媒体控件只在鼠标进来时才占位：平时组件是「封面 + 两行文字」的紧凑形态，
        // hover 时整体向左扩出控件区（贴托盘锚定，视觉上像抽屉拉出来）。
        // 媒体控件：常显（默认）或「鼠标进来才占位」—— 由右键菜单里的三档决定。
        plan.ShowControls = snap.ControlsVisible(mouseOver);
        plan.CtrlBtn = Math.Clamp(plan.H - 15f, 15f, 22f);

        float maxInfo = plan.Small ? 130f : 200f;
        // 宽度只由歌名和歌词设置决定，避免不同长度的歌词把窗口左右推移。
        float minInfo = lyricsVisible ? (plan.Small ? 96f : 130f) : (plan.Small ? 50f : 70f);
        float titleWidth = FontFallback.Measure(Line1Full(m), PluginFont.SemiBold, plan.Line1Size);
        plan.InfoWidth = Math.Clamp(titleWidth, minInfo, maxInfo);
        plan.NeedsScroll = titleWidth > plan.InfoWidth + 0.5f;

        float total = Pad + plan.CoverSize + GapCover + plan.InfoWidth + Pad;
        if (plan.ShowControls) total += GapCtrl + plan.CtrlBtn * 3f + BtnGap * 2f;
        plan.W = total;
    }

    // ---------------- 通知：两行（发送者 + 内容） ----------------

    private static void BuildNotice(Plan plan, Snapshot snap)
    {
        plan.Mode = Plan.Kind.Notice;
        var n = snap.Notice!;

        plan.NoticeIconSize = Math.Clamp(plan.H - 8f, 16f, 30f);
        plan.Line1Size = plan.TwoLines ? 13f : 12f;
        plan.Line2Size = plan.TwoLines ? 11.5f : 0f;

        plan.Line2 = plan.TwoLines ? new Line2Spec(NoticeBody(n)) : default;

        plan.ShowCover = false;
        plan.ShowControls = false;

        float titleW = FontFallback.Measure(NoticeSender(n), PluginFont.SemiBold, plan.Line1Size);
        float w = titleW;
        if (!plan.Line2.IsEmpty)
            w = MathF.Max(w, MeasureLine2(plan.Line2, plan.Line2Size));
        plan.InfoWidth = Math.Clamp(w, 96f, plan.Small ? 190f : 270f);
        plan.W = Pad * 2f + plan.NoticeIconSize + GapCover + plan.InfoWidth;
        // 通知一律不滚（只有媒体标题 / 歌词滚）：发送者与正文都走省略号截断。
        plan.NeedsScroll = false;
    }

    // ---------------- 绘制 ----------------

    public static void Draw(SKCanvas canvas, Plan plan, Snapshot snap, float scale, bool vertical,
                            FrameLayout layout, string? hovered, bool mouseOver)
    {
        layout.Clear();

        float w = plan.W * scale;
        float h = plan.H * scale;
        float r = MathF.Min(9f, plan.H / 2f) * scale;

        // 竖排任务栏：把内容整体顺时针转 90° 塞进 (h × w) 的画布
        if (vertical)
        {
            canvas.Save();
            canvas.Translate(h, 0f);
            canvas.RotateDegrees(90f);
        }

        var light = Theme.IsLight();
        var fg = light ? new SKColor(20, 20, 20) : new SKColor(246, 246, 246);
        var sub = light ? new SKColor(96, 96, 96) : new SKColor(178, 178, 178);
        var accent = new SKColor(0x4C, 0xC2, 0xFF);

        // 悬停填一层随主题变化的淡色，保留底下的任务栏材质。
        var box = new SKRect(0, 0, w, h);
        if (mouseOver)
        {
            var bg = light ? new SKColor(0, 0, 0, 20) : new SKColor(255, 255, 255, 26);
            using var bgPaint = new SKPaint { IsAntialias = true, Color = bg };
            canvas.DrawRoundRect(box, r, r, bgPaint);
        }

        switch (plan.Mode)
        {
            case Plan.Kind.Standby:
                DrawStandby(canvas, plan, scale, fg, sub);
                break;

            case Plan.Kind.Notice:
                DrawNotice(canvas, plan, snap, scale, fg, sub, accent);
                layout.Add(box, "notice");
                break;

            default:
                DrawMedia(canvas, plan, snap, scale, fg, sub, accent, layout, hovered, light);
                break;
        }

        if (vertical) canvas.Restore();
    }

    private static void DrawStandby(SKCanvas canvas, Plan plan, float scale, SKColor fg, SKColor sub)
    {
        float x = Pad * scale;
        float cy = plan.H * scale / 2f;

        using var paint = new SKPaint { IsAntialias = true, TextSize = plan.TimeSize * scale, Typeface = PluginFont.SemiBold, Color = fg };
        string time = TimeText();
        float timeW = FontFallback.Measure(time, PluginFont.SemiBold, paint.TextSize);
        FontFallback.Draw(canvas, time, x, BaselineFor(paint, cy), paint, fg, 255);

        x += timeW + 8f * scale;
        paint.TextSize = plan.DateSize * scale;
        paint.Typeface = PluginFont.SemiBold;
        FontFallback.Draw(canvas, DateText(), x, BaselineFor(paint, cy), paint, sub, 255);
    }

    private static void DrawMedia(SKCanvas canvas, Plan plan, Snapshot snap, float scale,
                                  SKColor fg, SKColor sub, SKColor accent,
                                  FrameLayout layout, string? hovered, bool light)
    {
        var m = snap.Media;
        float pad = Pad * scale;
        float coverSz = plan.CoverSize * scale;
        float x = pad;
        float midY = plan.H * scale / 2f;

        // ---- 封面 ----
        var coverRect = new SKRect(x, midY - coverSz / 2f, x + coverSz, midY + coverSz / 2f);
        // 按宿主媒体面板的 14 / 54 圆角比例缩放，适配更小的任务栏封面。
        float rc = Math.Clamp(plan.CoverSize * (14f / 54f), 6f, 8f) * scale;
        using (var placeholder = new SKPaint { IsAntialias = true, Color = light ? new SKColor(0, 0, 0, 24) : new SKColor(255, 255, 255, 28) })
            canvas.DrawRoundRect(coverRect, rc, rc, placeholder);

        if (m.Cover != null)
        {
            canvas.Save();
            using (var clip = new SKPath())
            {
                clip.AddRoundRect(coverRect, rc, rc);
                canvas.ClipPath(clip, SKClipOperation.Intersect, true);
            }
            using (var imgPaint = new SKPaint { FilterQuality = SKFilterQuality.Medium, IsAntialias = true })
                canvas.DrawImage(m.Cover, coverRect, imgPaint);
            canvas.Restore();
        }
        else
        {
            DrawMusicNote(canvas, coverRect, light ? new SKColor(0, 0, 0, 90) : new SKColor(255, 255, 255, 110));
        }
        layout.Add(coverRect, "cover");

        x += coverSz + GapCover * scale;

        // ---- 两行：① 歌手 - 歌名　② 歌词 ----
        float infoW = plan.InfoWidth * scale;
        float barH = 2f * scale;
        float barTop = coverRect.Bottom - barH;
        float textBottom = m.HasTimeline ? barTop - scale : plan.H * scale - pad * 0.3f;
        var textRect = new SKRect(x, pad * 0.3f, x + infoW, textBottom);

        DrawTwoLines(canvas, scale, textRect,
            plan.Line1Size * scale, fg,
            m.Title, m.Artist, sub,
            plan.TwoLines ? plan.Line2Size * scale : 0f, sub, fg,
            plan.Line2,
            infoW, reserveSecondLine: plan.Line2Size > 0f,
            lineGap: m.HasTimeline ? 0.5f : LineGap);

        // ---- 时间轴（很细一条）----
        if (m.HasTimeline)
        {
            var trackRect = new SKRect(x, barTop, x + infoW, coverRect.Bottom);
            using (var track = new SKPaint { IsAntialias = true, Color = light ? new SKColor(0, 0, 0, 34) : new SKColor(255, 255, 255, 40) })
                canvas.DrawRoundRect(trackRect, barH / 2f, barH / 2f, track);

            float ratio = Math.Clamp(m.Progress, 0f, 1f);
            if (ratio > 0.001f)
            {
                var fillRect = new SKRect(trackRect.Left, trackRect.Top, trackRect.Left + trackRect.Width * ratio, trackRect.Bottom);
                using var fill = new SKPaint { IsAntialias = true, Color = accent };
                canvas.DrawRoundRect(fillRect, barH / 2f, barH / 2f, fill);
            }
        }

        if (!plan.ShowControls) return;

        // ---- 媒体控件（小巧、圆形 hover）----
        float btn = plan.CtrlBtn * scale;
        float bx = x + infoW + GapCtrl * scale;
        float by = midY - btn / 2f;
        float step = btn + BtnGap * scale;

        DrawButton(canvas, new SKRect(bx, by, bx + btn, by + btn), "prev", fg, accent, layout, hovered);
        bx += step;
        DrawButton(canvas, new SKRect(bx, by, bx + btn, by + btn), "playpause", fg, accent, layout, hovered, m.IsPlaying);
        bx += step;
        DrawButton(canvas, new SKRect(bx, by, bx + btn, by + btn), "next", fg, accent, layout, hovered);
    }

    private static void DrawNotice(SKCanvas canvas, Plan plan, Snapshot snap, float scale,
                                   SKColor fg, SKColor sub, SKColor accent)
    {
        var n = snap.Notice!;
        float pad = Pad * scale;
        float h = plan.H * scale;
        float iconSz = plan.NoticeIconSize * scale;
        float x = pad;

        // ---- 左侧图标：始终占位（拿不到图就画个铃铛底），保证左右结构一致 ----
        var iconRect = new SKRect(x, h / 2f - iconSz / 2f, x + iconSz, h / 2f + iconSz / 2f);
        float irc = 6f * scale;
        canvas.Save();
        using (var clip = new SKPath())
        {
            clip.AddRoundRect(iconRect, irc, irc);
            canvas.ClipPath(clip, SKClipOperation.Intersect, true);
        }
        if (n.Icon != null)
        {
            using var imgPaint = new SKPaint { FilterQuality = SKFilterQuality.Medium, IsAntialias = true };
            canvas.DrawImage(n.Icon, iconRect, imgPaint);
        }
        else
        {
            using (var tile = new SKPaint { IsAntialias = true, Color = accent.WithAlpha(54) })
                canvas.DrawRoundRect(iconRect, irc, irc, tile);
            DrawBell(canvas, iconRect, accent);
        }
        canvas.Restore();

        x += iconSz + GapCover * scale;

        float infoW = plan.InfoWidth * scale;
        DrawTwoLines(canvas, scale, new SKRect(x, pad * 0.3f, x + infoW, h - pad * 0.3f),
            plan.Line1Size * scale, fg,
            NoticeSender(n), null, sub,
            plan.TwoLines ? plan.Line2Size * scale : 0f, sub, sub,
            plan.TwoLines ? plan.Line2 : default,
            infoW, allowScroll: false);
    }

    /// <summary>
    /// 两行文字整体垂直居中。
    /// 第一行是「歌手 - 歌名」：歌手（dimPrefix）用次要色、歌名用主色；
    /// 宽度不够时退化成「歌手 - 歌名」整行的单色省略截断。
    /// 第二行是歌词原词 / 通知正文；<see cref="Line2Spec.Scan"/> ≥ 0 时叠加卡拉 OK 扫光，
    /// <see cref="Line2Spec.Animating"/> 为真时做「上移 + 透明度」的换句动画。
    ///
    /// 所有文本一律经 <see cref="FontFallback"/> 逐 run 兜底，缺字语言（韩 / 泰 / 阿拉伯…）不再画方块。
    /// </summary>
    private static void DrawTwoLines(SKCanvas canvas, float scale, SKRect rect,
                                     float size1, SKColor color1,
                                     string title, string? dimPrefix, SKColor prefixColor,
                                     float size2, SKColor color2, SKColor scanColor,
                                     Line2Spec line2,
                                     float maxWidth, bool allowScroll = true, bool reserveSecondLine = false,
                                     float lineGap = LineGap)
    {
        // 共享画笔：本方法每帧都跑（扫光 30fps 时也一样），每次 new 一支画笔是无谓的原生分配。
        // 所有绘制都显式设置 Typeface / Color，不会被上一帧的状态污染。
        var paint = TextPaint;

        // 标题 / 歌词会横向滚出可视区：整块裁到 rect 内，别让跑马灯压到封面、控件或时间轴上。
        // SubpixelText 在滚动期间会被临时关掉，这里记下原值，finally 一定还原。
        bool prevSubpixel = paint.SubpixelText;
        canvas.Save();
        canvas.ClipRect(rect, SKClipOperation.Intersect, true);
        try
        {
            paint.TextSize = size1;
            paint.Typeface = PluginFont.SemiBold;
            paint.GetFontMetrics(out var fm1);
            float h1 = fm1.Descent - fm1.Ascent;

            bool hasSecond = size2 > 0f && (reserveSecondLine || !line2.IsEmpty);
            float h2 = 0f;
            if (hasSecond)
            {
                paint.TextSize = size2;
                paint.Typeface = PluginFont.Normal;
                paint.GetFontMetrics(out var fm2);
                h2 = fm2.Descent - fm2.Ascent;
            }

            float gap = lineGap * scale;
            float total = h1 + (hasSecond ? gap + h2 : 0f);
            float y = rect.MidY - total / 2f;

            // ---- 第一行 ----
            paint.TextSize = size1;
            paint.Typeface = PluginFont.SemiBold;
            paint.GetFontMetrics(out var m1);
            float baseline1 = y - m1.Ascent;

            var face1 = PluginFont.SemiBold;
            string prefix = string.IsNullOrEmpty(dimPrefix) ? "" : dimPrefix + " - ";
            string full = prefix + title;
            float fullW = FontFallback.Measure(full, face1, size1);

            // 有滚动就不做亚像素定位：慢速滚动时字形边缘每帧重新抗锯齿 = 肉眼可见的「闪」，
            // 中文笔画密尤其明显。静止文字保持亚像素（更平滑）。
            if (allowScroll && fullW > maxWidth) paint.SubpixelText = false;

            if (fullW <= maxWidth)
            {
                // 放得下：保持「歌手次要色 + 歌名主色」的分色画法。
                if (prefix.Length > 0)
                {
                    float pw = FontFallback.Measure(prefix, face1, size1);
                    FontFallback.Draw(canvas, prefix, rect.Left, baseline1, paint, prefixColor, 255);
                    FontFallback.Draw(canvas, title, rect.Left + pw, baseline1, paint, color1, 255);
                }
                else
                {
                    FontFallback.Draw(canvas, title, rect.Left, baseline1, paint, color1, 255);
                }
            }
            else if (!allowScroll)
            {
                // 不允许滚（通知的发送者）：退回省略号截断，别在任务栏上一直转。
                FontFallback.Draw(canvas, FontFallback.Fit(full, face1, size1, maxWidth),
                                  rect.Left, baseline1, paint, color1, 255);
            }
            else
            {
                // 超长：匀速跑马灯。x 与 x+period 两段同画，滚完一条时第二段正好接上，中间没有空档。
                float marqueeGap = MathF.Max(FontFallback.Measure(TitleMarqueeGap, face1, size1), 16f * scale);
                float period = fullW + marqueeGap;
                float scroll = TitleScrollOffset(full, fullW, maxWidth, marqueeGap, TitleMarqueeSpeed * scale);
                float x0 = rect.Left - scroll;
                FontFallback.Draw(canvas, full, x0, baseline1, paint, color1, 255);
                FontFallback.Draw(canvas, full, x0 + period, baseline1, paint, color1, 255);
            }

            if (!hasSecond || (line2.IsEmpty && !line2.Animating)) return;

            // ---- 第二行 ----
            y += h1 + gap;
            if (reserveSecondLine)
                canvas.ClipRect(new SKRect(rect.Left, y - gap * 0.5f, rect.Right, rect.Bottom));
            paint.TextSize = size2;
            paint.Typeface = PluginFont.Normal;
            paint.GetFontMetrics(out var m2);
            float baseline2 = y - m2.Ascent;

            var face2 = PluginFont.Normal;
            paint.SubpixelText = prevSubpixel;
            // 歌词有扫光进度（Scan >= 0）：超长时跟着「唱到的位置」滚；
            // 通知正文没有进度可锚，继续走省略号截断（否则会一直转下去）。
            bool isLyric = line2.Scan >= 0f;
            string main = line2.IsEmpty ? "" : isLyric ? line2.Text : FontFallback.Fit(line2.Text, face2, size2, maxWidth);
            float mainW = isLyric ? FontFallback.Measure(line2.Text, face2, size2) : 0f;
            if (mainW > maxWidth || line2.Animating) paint.SubpixelText = false;
            float mainScroll = isLyric ? LyricScrollOffset(mainW, maxWidth, line2.Scan) : 0f;

            if (!line2.Animating)
            {
                DrawLyricText(canvas, main, rect.Left - mainScroll, baseline2, paint, color2, scanColor, 255, line2.Scan);
                return;
            }

            // ---- 换句动画：旧句向上滑出并淡出，新句从下方滑入并淡入，两段同时进行 ----
            // 缓动与宿主一致，位移按任务栏歌词行高收短。
            float ease = line2.Anim;
            float step = line2.Step * scale;

            byte outAlpha = (byte)(255f * (1f - ease));
            byte inAlpha = (byte)(255f * ease);

            if (outAlpha > 3)
            {
                float prevW = FontFallback.Measure(line2.Prev, face2, size2);
                float prevScroll = LyricScrollOffset(prevW, maxWidth, line2.PrevScan);
                DrawLyricText(canvas, line2.Prev, rect.Left - prevScroll, baseline2 - step * ease,
                              paint, color2, scanColor, outAlpha, line2.PrevScan);
            }
            if (inAlpha > 3)
            {
                DrawLyricText(canvas, main, rect.Left - mainScroll, baseline2 + step * (1f - ease),
                              paint, color2, scanColor, inAlpha, line2.Scan);
            }
        }
        finally
        {
            paint.SubpixelText = prevSubpixel;
            canvas.Restore();
        }
    }

    /// <summary>画当前这句：有扫光进度就走卡拉 OK 两遍法，否则整句实心画一遍。</summary>
    private static void DrawLyricText(SKCanvas canvas, string text, float x, float y,
                                      SKPaint paint, SKColor color, SKColor scanColor,
                                      byte alpha, float scan)
    {
        if (string.IsNullOrEmpty(text)) return;

        if (scan < 0f)
        {
            FontFallback.Draw(canvas, text, x, y, paint, color, alpha);
            return;
        }

        // 卡拉 OK：底板 + 按进度裁剪的高亮（同款做法见 NPS 的 DrawKaraoke）。
        // 高亮用主文本色（跟歌名一样亮），没唱到的部分落在四成亮度上 —— 对比才拉得开。
        FontFallback.DrawScan(canvas, text, x, y, paint, scanColor, alpha, scan);
    }

    private static void DrawButton(SKCanvas canvas, SKRect r, string action, SKColor fg, SKColor accent,
                                   FrameLayout layout, string? hovered, bool playing = false)
    {
        // 不做 hover 底板（那个圆底很丑）：鼠标移上来给手型光标（WM_SETCURSOR）就够了，
        // 只把当前指向的那个图标染成主题色作为极轻的反馈。
        bool isHover = hovered == action;
        var color = isHover ? accent : fg;
        float cx = r.MidX, cy = r.MidY;
        float s = r.Width * 0.26f;    // 图标基准尺寸
        float round = MathF.Max(1f, s * 0.30f);

        // 描边 + 填充同一个颜色：把三角形 / 折线都圆角化，得到 iOS 那种圆润感
        using var fill = new SKPaint
        {
            IsAntialias = true,
            Color = color,
            Style = SKPaintStyle.StrokeAndFill,
            StrokeWidth = round,
            StrokeJoin = SKStrokeJoin.Round,
            StrokeCap = SKStrokeCap.Round,
        };

        switch (action)
        {
            case "playpause" when playing:
                using (var bar = new SKPaint
                {
                    IsAntialias = true,
                    Color = color,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = s * 0.46f,
                    StrokeCap = SKStrokeCap.Round,
                })
                {
                    canvas.DrawLine(cx - s * 0.40f, cy - s * 0.92f, cx - s * 0.40f, cy + s * 0.92f, bar);
                    canvas.DrawLine(cx + s * 0.40f, cy - s * 0.92f, cx + s * 0.40f, cy + s * 0.92f, bar);
                }
                break;

            case "playpause":
                DrawTriangle(canvas, cx + s * 0.60f, cy, s * 1.15f, s * 0.95f, +1, fill);
                break;

            case "prev":
                DrawTriangle(canvas, cx + s * 0.42f, cy, s * 0.90f, s * 0.85f, -1, fill);
                DrawTriangle(canvas, cx - s * 0.42f, cy, s * 0.90f, s * 0.85f, -1, fill);
                break;

            case "next":
                DrawTriangle(canvas, cx - s * 0.42f, cy, s * 0.90f, s * 0.85f, +1, fill);
                DrawTriangle(canvas, cx + s * 0.42f, cy, s * 0.90f, s * 0.85f, +1, fill);
                break;
        }

        layout.Add(r, action);
    }

    /// <summary>画一个指向 dir（+1 右 / -1 左）的圆角三角。</summary>
    private static void DrawTriangle(SKCanvas canvas, float tipX, float cy, float w, float h, int dir, SKPaint paint)
    {
        using var path = new SKPath();
        float backX = tipX - w * dir;
        path.MoveTo(tipX, cy);
        path.LineTo(backX, cy - h);
        path.LineTo(backX, cy + h);
        path.Close();
        canvas.DrawPath(path, paint);
    }

    private static void DrawMusicNote(SKCanvas canvas, SKRect r, SKColor color)
    {
        float cx = r.MidX, cy = r.MidY;
        float s = r.Width * 0.24f;
        using (var dot = new SKPaint { IsAntialias = true, Color = color, Style = SKPaintStyle.Fill })
        {
            canvas.DrawCircle(cx - s * 0.7f, cy + s * 0.75f, s * 0.42f, dot);
            canvas.DrawCircle(cx + s * 0.7f, cy + s * 0.45f, s * 0.42f, dot);
        }
        using var stem = new SKPaint { IsAntialias = true, Color = color, Style = SKPaintStyle.Stroke, StrokeWidth = s * 0.28f };
        canvas.DrawLine(cx - s * 0.42f, cy + s * 0.75f, cx - s * 0.42f, cy - s * 0.9f, stem);
        canvas.DrawLine(cx + s * 0.98f, cy + s * 0.45f, cx + s * 0.98f, cy - s * 1.2f, stem);
        canvas.DrawLine(cx - s * 0.42f, cy - s * 0.9f, cx + s * 0.98f, cy - s * 1.2f, stem);
    }

    private static void DrawBell(SKCanvas canvas, SKRect r, SKColor color)
    {
        float cx = r.MidX, cy = r.MidY;
        float s = r.Width * 0.26f;
        using var paint = new SKPaint
        {
            IsAntialias = true,
            Color = color,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = MathF.Max(1f, s * 0.30f),
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
        };
        using var path = new SKPath();
        path.MoveTo(cx - s * 0.85f, cy + s * 0.42f);
        path.LineTo(cx - s * 0.5f, cy - s * 0.15f);
        path.LineTo(cx - s * 0.5f, cy - s * 0.55f);
        path.QuadTo(cx, cy - s * 1.25f, cx + s * 0.5f, cy - s * 0.55f);
        path.LineTo(cx + s * 0.5f, cy - s * 0.15f);
        path.LineTo(cx + s * 0.85f, cy + s * 0.42f);
        path.Close();
        canvas.DrawPath(path, paint);
        canvas.DrawCircle(cx, cy + s * 0.85f, s * 0.22f, paint);
    }

    private static float BaselineFor(SKPaint paint, float centerY)
    {
        paint.GetFontMetrics(out var fm);
        return centerY - (fm.Ascent + fm.Descent) / 2f;
    }

    // ---- 文案 ----

    /// <summary>第一行完整文案（供测宽用）：歌手 - 歌名。</summary>
    private static string Line1Full(MediaView m)
        => string.IsNullOrEmpty(m.Artist) ? m.Title : m.Artist + " - " + m.Title;

    /// <summary>第二行占宽，口径与 DrawTwoLines 一致。</summary>
    private static float MeasureLine2(Line2Spec s, float size)
        => s.IsEmpty ? 0f : FontFallback.Measure(s.Text, PluginFont.Normal, size);

    private static string NoticeSender(NoticeView n)
    {
        if (!string.IsNullOrEmpty(n.Title)) return n.Title;
        if (!string.IsNullOrEmpty(n.AppName)) return n.AppName;
        return "通知";
    }

    private static string NoticeBody(NoticeView n)
    {
        if (!string.IsNullOrEmpty(n.Body)) return n.Body;
        return string.IsNullOrEmpty(n.Title) ? "" : n.AppName;
    }

    private static string TimeText() => DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// 日期 + 星期。跟随系统区域设置生成 —— 原来的「M月d日 周X」只对中文用户成立，
    /// 换到韩 / 日 / 英 / 阿拉伯等区域就是一段与用户无关的汉字。
    /// </summary>
    private static string DateText()
    {
        var now = DateTime.Now;
        try
        {
            var dtf = CultureInfo.CurrentCulture.DateTimeFormat;
            string md = now.ToString(dtf.MonthDayPattern, CultureInfo.CurrentCulture);
            string week = CultureInfo.CurrentCulture.TwoLetterISOLanguageName == "zh"
                ? Week(now.DayOfWeek)
                : dtf.GetAbbreviatedDayName(now.DayOfWeek);
            if (!string.IsNullOrEmpty(md))
                return string.IsNullOrEmpty(week) ? md : md + " " + week;
        }
        catch { }
        return $"{now.Month}月{now.Day}日 {Week(now.DayOfWeek)}";
    }

    /// <summary>当前区域拿不到星期名时的中文兜底。</summary>
    private static string Week(DayOfWeek d) => d switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        _ => "周日",
    };
}

/// <summary>Windows 明暗主题探测（5 秒缓存，避免每次绘制都读注册表）。</summary>
internal static class Theme
{
    private static bool _cached;
    private static bool _light;
    private static DateTime _cachedAt = DateTime.MinValue;

    public static bool IsLight()
    {
        if (_cached && (DateTime.UtcNow - _cachedAt).TotalSeconds < 5) return _light;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            _light = key?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch { _light = false; }
        _cached = true;
        _cachedAt = DateTime.UtcNow;
        return _light;
    }
}
