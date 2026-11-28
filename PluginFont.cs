using System;
using NotchPeninsula;
using SkiaSharp;

namespace NpsTaskbarWidget;

/// <summary>
/// 字体解析器：直接用宿主（灵动岛）的字体，插件不自带任何字体文件。
/// 每次现取、绝不缓存 —— 宿主换字体会 Dispose 旧字体面，缓存下来就是 use-after-dispose。
/// </summary>
internal static class PluginFont
{
    public static SKTypeface? Normal
    {
        get
        {
            try { return FontConfig.Normal; } catch { }
            try { return FontConfig.Fallback; } catch { }
            return null;
        }
    }

    public static SKTypeface? Bold
    {
        get
        {
            try { return FontConfig.Bold; } catch { }
            return Normal;
        }
    }

    public static SKTypeface? SemiBold
    {
        get
        {
            try { return FontConfig.SemiBold; } catch { }
            return Normal;
        }
    }

    /// <summary>
    /// 缺字兜底字体（恒为系统字体）。用户选了自定义字体时，缺字先走这里，
    /// 再由 <see cref="FontFallback"/> 去问系统要一套真正含该字形的字体。
    /// </summary>
    public static SKTypeface? Fallback
    {
        get
        {
            try { return FontConfig.Fallback; } catch { }
            return Normal;
        }
    }

    public static event Action? Changed
    {
        add { try { FontConfig.Changed += value; } catch { } }
        remove { try { FontConfig.Changed -= value; } catch { } }
    }
}
