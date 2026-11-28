using System;
using System.Collections.Generic;
using SkiaSharp;

namespace NpsTaskbarWidget;

/// <summary>
/// 「任意语言文本」的缺字兜底层 + 逐 run 排版引擎。
///
/// 为什么需要它：组件的文字画笔取自宿主的 FontConfig（默认 Microsoft YaHei UI），
/// 它只覆盖中文 + 拉丁 + 西里尔。韩文（谚文）、泰文、阿拉伯文、希伯来文、天城文
/// 以及各种少数民族文字在这里全部没有字形，SKPaint.DrawText 会直接画成方块（豆腐）。
///
/// 做法（与 NPS 的 Renderer.BuildTextRuns + LyricsFont 同源，此处精简为插件自用）：
///   · 先把整串文本按「码点该用哪套字体」切成若干连续片段（run），每段绑定一套字体面；
///   · 缺字时交给系统字体服务（SKFontManager.MatchCharacter）去回答，而不是硬编码字体族名
///     —— 硬编码既覆盖不全，又会在用户机器上没装那套字体时静默退回默认字体继续画方块；
///   · 测量与绘制走同一套 run，保证「量出来的宽 == 画出来的宽」，不会出现截断位置错位。
///
/// 性能纪律（常驻渲染路径）：
///   · run 结果按 (文本, 字号) 缓存，同一句歌词每帧只算一次；
///   · 码点 → 字体的决议按码点缓存（含负缓存：系统也给不出时记 null，绝不反复询问）；
///   · 字体面一律弱引用持有、绝不手动 Dispose —— SkiaSharp 的实例注册表会让
///     MatchCharacter 返回的字面与宿主 / 别处正在用的是同一个托管对象，
///     手动 Dispose 就是 use-after-dispose；交给 GC 终结器回收最安全。
/// </summary>
internal static class FontFallback
{
    /// <summary>卡拉 OK 底板的不透明度（高亮部分为全不透明）。</summary>
    public const byte KaraokeDimAlpha = 100;

    internal readonly struct Run
    {
        public readonly string Text;
        public readonly SKTypeface Type;
        public readonly float X;

        public Run(string text, SKTypeface type, float x)
        {
            Text = text;
            Type = type;
            X = x;
        }
    }

    private sealed class Entry
    {
        public SKTypeface Base = null!;
        public float Size;
        public float Width;
        public readonly List<Run> Runs = new(4);
    }

    // ---- 排版缓存： (文本, 字号) → runs ----
    private static readonly Dictionary<(string Text, float Size), Entry> _cache = new(64);
    private static readonly List<(string Text, float Size)> _order = new(64);
    private const int CacheCap = 64;

    // ---- 截断结果缓存： (文本, 字号, 可用宽) → 截断后的文本 ----
    // 画一帧最多问两次截断，而「这句太长了」会在整句播放期间反复成立；
    // 不缓存的话每帧都要在 Fit 里做一轮二分式回归试探（每步一个子串），那是热路径上最贵的分配源。
    private sealed class FitEntry
    {
        public SKTypeface Face = null!;
        public string Result = "";
    }

    private static readonly Dictionary<(string Text, float Size, float MaxWidth), FitEntry> _fits = new(32);
    private static readonly Queue<(string Text, float Size, float MaxWidth)> _fitOrder = new(32);
    private const int FitCacheCap = 32;

    /// <summary>排版/测量用的共享画笔（只在窗口线程上跑，用完即改 TextSize/Typeface，无需每次 new）。</summary>
    private static readonly SKPaint RunPaint = new() { IsAntialias = true };

    /// <summary>Fit 回归试探用的共享条目，避免每一步都新建对象。</summary>
    private static readonly Entry Scratch = new();

    // ---- 码点 → 该用哪套字体（弱引用；null = 负缓存）----
    private static readonly Dictionary<int, WeakReference<SKTypeface>?> _perCp = new(96);
    private static readonly Queue<int> _cpOrder = new(96);
    private const int PerCpCap = 512;
    private static SKTypeface? _cpBase;

    private static SKTypeface? _emoji;
    private static bool _emojiTried;

    /// <summary>Segoe UI Emoji（懒加载一次；拿不到就返回 null，走其它兜底）。</summary>
    private static SKTypeface? Emoji
    {
        get
        {
            if (!_emojiTried)
            {
                _emojiTried = true;
                try { _emoji = SKTypeface.FromFamilyName("Segoe UI Emoji"); } catch { _emoji = null; }
            }
            return _emoji;
        }
    }

    // ==================== 对外接口 ====================

    /// <summary>逐 run 兜底后的文本宽度。<paramref name="face"/> 为空时用宿主常规字体。</summary>
    public static float Measure(string? text, SKTypeface? face, float size)
    {
        if (string.IsNullOrEmpty(text) || size <= 0f) return 0f;
        var bf = face ?? PluginFont.Normal;
        if (bf == null) return 0f;
        return GetEntry(text!, bf, size).Width;
    }

    /// <summary>逐 run 绘制整串文本（每段用自己那套字体）。</summary>
    public static void Draw(SKCanvas canvas, string? text, float x, float y,
                            SKPaint paint, SKColor color, byte alpha)
    {
        if (string.IsNullOrEmpty(text)) return;
        var bf = paint.Typeface ?? PluginFont.Normal;
        if (bf == null) return;

        var entry = GetEntry(text!, bf, paint.TextSize);
        paint.Color = color.WithAlpha(alpha);

        var runs = entry.Runs;
        for (int i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            paint.Typeface = run.Type;
            canvas.DrawText(run.Text, x + run.X, y, paint);
        }
        paint.Typeface = bf;
        paint.Color = color;
    }

    /// <summary>
    /// 卡拉 OK 扫光：先铺一层半透明底板，再按 <paramref name="progress"/> 裁剪高亮覆盖上去。
    /// 与 NPS 的 DrawKaraoke 同一套做法（硬件裁剪，比逐字上色更省、边缘也更锐）。
    /// </summary>
    public static void DrawScan(SKCanvas canvas, string? text, float x, float y,
                                SKPaint paint, SKColor color, byte alpha, float progress)
    {
        if (string.IsNullOrEmpty(text)) return;
        var bf = paint.Typeface ?? PluginFont.Normal;
        if (bf == null) return;

        var entry = GetEntry(text!, bf, paint.TextSize);
        var runs = entry.Runs;
        if (runs.Count == 0) return;

        // 1. 底板：整句先画暗的
        byte dim = (byte)Math.Clamp(alpha * (KaraokeDimAlpha / 255f), 1f, 255f);
        paint.Color = color.WithAlpha(dim);
        for (int i = 0; i < runs.Count; i++)
        {
            paint.Typeface = runs[i].Type;
            canvas.DrawText(runs[i].Text, x + runs[i].X, y, paint);
        }

        // 2. 高亮：按进度裁出左侧一段重画
        float p = progress < 0f ? 0f : (progress > 1f ? 1f : progress);
        if (p > 0.002f)
        {
            paint.Typeface = bf;            // 取度量用基础字体，别用循环里剩下的那套
            paint.GetFontMetrics(out var fm);
            float scanW = entry.Width * p;
            canvas.Save();
            canvas.ClipRect(new SKRect(x, y + fm.Ascent - 2f, x + scanW, y + fm.Descent + 2f),
                            SKClipOperation.Intersect, true);
            paint.Color = color.WithAlpha(alpha);
            for (int i = 0; i < runs.Count; i++)
            {
                paint.Typeface = runs[i].Type;
                canvas.DrawText(runs[i].Text, x + runs[i].X, y, paint);
            }
            canvas.Restore();
        }

        paint.Typeface = bf;
        paint.Color = color;
    }

    /// <summary>按兜底宽度截断并加省略号。结果按 (文本, 字号, 可用宽) 缓存。</summary>
    public static string Fit(string? text, SKTypeface? face, float size, float maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var bf = face ?? PluginFont.Normal;
        if (bf == null || maxWidth <= 0f) return "";

        var key = (text!, size, maxWidth);
        if (_fits.TryGetValue(key, out var cached) && ReferenceEquals(cached.Face, bf))
            return cached.Result;

        string result = ComputeFit(text!, bf, size, maxWidth);

        if (cached == null)
        {
            if (_fits.Count >= FitCacheCap && _fitOrder.Count > 0)
                _fits.Remove(_fitOrder.Dequeue());
            cached = new FitEntry();
            _fits[key] = cached;
            _fitOrder.Enqueue(key);
        }
        cached.Face = bf;
        cached.Result = result;
        return result;
    }

    private static string ComputeFit(string text, SKTypeface face, float size, float maxWidth)
    {
        // 走得下就不用截：走的是已缓存的测量，稳态下零额外开销
        if (Measure(text, face, size) <= maxWidth) return text;

        // 回归试探：用共享条目测量，不经过排版缓存（免得把缓存灌满一堆半截子串）
        for (int n = text.Length - 1; n > 0; n--)
        {
            string t = string.Concat(text.AsSpan(0, n), "…");
            if (MeasureInto(t, face, size) <= maxWidth) return t;
        }
        return "…";
    }

    // ==================== 缓存 ====================

    private static Entry GetEntry(string text, SKTypeface baseFace, float size)
    {
        var key = (text, size);
        if (_cache.TryGetValue(key, out var entry))
        {
            if (ReferenceEquals(entry.Base, baseFace)) return entry;
        }
        else
        {
            if (_cache.Count >= CacheCap) Evict();
            entry = new Entry();
            _cache[key] = entry;
            _order.Add(key);
        }

        BuildRuns(text, baseFace, size, entry);
        return entry;
    }

    private static void Evict()
    {
        while (_order.Count > 0)
        {
            var k = _order[0];
            _order.RemoveAt(0);
            if (_cache.Remove(k)) return;
        }
        _cache.Clear();
    }

    /// <summary>用共享条目测宽，不进排版缓存（只给 Fit 的回归试探用）。</summary>
    private static float MeasureInto(string text, SKTypeface baseFace, float size)
    {
        BuildRuns(text, baseFace, size, Scratch);
        return Scratch.Width;
    }

    // ==================== 逐码点切 run ====================

    private static void BuildRuns(string text, SKTypeface baseFace, float size, Entry entry)
    {
        entry.Runs.Clear();
        entry.Base = baseFace;
        entry.Size = size;
        entry.Width = 0f;
        if (string.IsNullOrEmpty(text)) return;

        var paint = RunPaint;
        paint.TextSize = size;
        paint.Typeface = baseFace;

        int start = 0;
        SKTypeface? current = null;

        for (int i = 0; i < text.Length; i++)
        {
            int cp = text[i];
            int charLen = 1;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length)
            {
                cp = char.ConvertToUtf32(text, i);
                charLen = 2;
            }

            bool missing = baseFace.GetGlyph(cp) == 0;
            bool forcedEmoji = false;

            // 变体选择符 / 零宽连字 / 键帽 / 肤色修饰符：必须与前面的字符绑在一起当 Emoji，
            // 否则会被基础字体抢走，画成一串散落的符号。
            if (cp == 0xFE0F || cp == 0xFE0E || cp == 0x200D || cp == 0x20E3) forcedEmoji = true;
            if (cp >= 0x1F3FB && cp <= 0x1F3FF) forcedEmoji = true;
            if (!missing && !forcedEmoji && i + charLen < text.Length)
            {
                char next = text[i + charLen];
                if (next == '\uFE0F' || next == '\u200D' || next == '\u20E3') forcedEmoji = true;
            }

            var type = ResolveTypeface(cp, baseFace, missing, forcedEmoji);
            current ??= type;

            if (!ReferenceEquals(type, current))
            {
                string sub = text.Substring(start, i - start);
                entry.Runs.Add(new Run(sub, current, entry.Width));
                paint.Typeface = current;
                entry.Width += paint.MeasureText(sub);
                current = type;
                start = i;
            }

            if (charLen == 2) i++;
        }

        if (start < text.Length && current != null)
        {
            string sub = text.Substring(start);
            entry.Runs.Add(new Run(sub, current, entry.Width));
            paint.Typeface = current;
            entry.Width += paint.MeasureText(sub);
        }
    }

    private static SKTypeface ResolveTypeface(int cp, SKTypeface baseFace, bool missing, bool forcedEmoji)
    {
        if (!missing && !forcedEmoji) return baseFace;

        var emoji = Emoji;
        if (forcedEmoji && emoji != null) return emoji;
        if (emoji != null && IsEmojiCodePoint(cp) && emoji.GetGlyph(cp) != 0) return emoji;

        if (missing)
        {
            var multi = ResolveSystem(cp, baseFace);
            if (multi != null) return multi;
        }

        var fallback = PluginFont.Fallback;
        if (fallback != null && fallback.GetGlyph(cp) != 0) return fallback;

        return emoji ?? baseFace;
    }

    private static bool IsEmojiCodePoint(int cp)
        => (cp >= 0x1F000 && cp <= 0x1FAFF)
        || (cp >= 0x2600 && cp <= 0x27BF)
        || (cp >= 0x2B00 && cp <= 0x2BFF)
        || (cp >= 0xFE00 && cp <= 0xFE0F)
        || cp == 0x200D || cp == 0x20E3;

    // ==================== 缺字 → 系统字体 ====================

    /// <summary>问系统要一套真正含该字形的字体；结果按码点缓存（含负缓存）。</summary>
    private static SKTypeface? ResolveSystem(int cp, SKTypeface baseFace)
    {
        // 基础字体变了（用户换字体）⇒ 之前的决定全部作废
        if (!ReferenceEquals(baseFace, _cpBase))
        {
            _cpBase = baseFace;
            _perCp.Clear();
            _cpOrder.Clear();
        }

        if (_perCp.TryGetValue(cp, out var cached))
        {
            if (cached == null) return null;
            if (cached.TryGetTarget(out var alive)) return alive;
            // 弱引用已被回收：落到下面重算
        }

        var face = Lookup(cp, baseFace);
        Store(cp, face);
        return face;
    }

    private static void Store(int cp, SKTypeface? face)
    {
        if (!_perCp.ContainsKey(cp))
        {
            if (_perCp.Count >= PerCpCap && _cpOrder.Count > 0)
                _perCp.Remove(_cpOrder.Dequeue());
            _cpOrder.Enqueue(cp);
        }

        _perCp[cp] = face == null ? null : new WeakReference<SKTypeface>(face);
    }

    private static SKTypeface? Lookup(int cp, SKTypeface baseFace)
    {
        // ① 带上当前字体族作提示，让系统在风格关系上做最优选择
        var hit = Match(cp, baseFace.FamilyName);
        if (hit != null) return hit;

        // ② 不带提示，全字体集里挑（中文机器上这条路能拿到韩文 / 泰文等）
        hit = Match(cp, null);
        if (hit != null) return hit;

        // ③ 末选：枚举已安装字体族逐个问（每个新码点只走一次，随后进负缓存）
        try
        {
            foreach (var family in SKFontManager.Default.GetFontFamilies())
            {
                if (string.IsNullOrEmpty(family)) continue;
                using var probe = SKTypeface.FromFamilyName(family);
                if (probe == null || probe.GetGlyph(cp) == 0) continue;

                var kept = SKTypeface.FromFamilyName(family);
                if (kept != null && kept.GetGlyph(cp) != 0) return kept;
                kept?.Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("[TaskbarWidget] 枚举系统字体失败: " + ex.Message);
        }
        return null;
    }

    private static SKTypeface? Match(int cp, string? familyName)
    {
        try
        {
            var face = familyName == null
                ? SKFontManager.Default.MatchCharacter(cp)
                : SKFontManager.Default.MatchCharacter(familyName, cp);
            // MatchCharacter 偶尔会返回并不含该字形的面，自己再确认一次
            if (face != null && face.GetGlyph(cp) != 0) return face;
        }
        catch { }
        return null;
    }
}
