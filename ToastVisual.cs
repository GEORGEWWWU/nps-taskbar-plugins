using NotchPeninsula.Plugins;
using SkiaSharp;

namespace NpsTaskbarWidget;

internal static class ToastVisual
{
    // 新宿主提供无拷贝绘制。旧宿主仍可以加载插件并显示通知文本。
    private static readonly Action<ToastNotice, SKCanvas, SKRect, SKPaint>? DrawIcon =
        typeof(ToastNotice).GetMethod("DrawIcon", [typeof(SKCanvas), typeof(SKRect), typeof(SKPaint)])
            ?.CreateDelegate<Action<ToastNotice, SKCanvas, SKRect, SKPaint>>();
    private static readonly Func<ToastNotice, int>? GetIconRevision =
        typeof(ToastNotice).GetProperty("IconRevision")?.GetMethod?.CreateDelegate<Func<ToastNotice, int>>();
    private static readonly Func<ToastNotice, TimeSpan>? GetDuration =
        typeof(ToastNotice).GetProperty("Duration")?.GetMethod?.CreateDelegate<Func<ToastNotice, TimeSpan>>();

    public static int IconRevision(NoticeView? notice)
        => notice?.Source is { } source ? GetIconRevision?.Invoke(source) ?? 0 : 0;

    public static void Draw(NoticeView notice, SKCanvas canvas, SKRect rect, SKPaint paint)
    {
        if (notice.Source is { } source) DrawIcon?.Invoke(source, canvas, rect, paint);
    }

    public static TimeSpan DisplayTime(ToastNotice notice)
        => GetDuration is { } duration
            ? TimeSpan.FromMilliseconds(Math.Max(100, duration(notice).TotalMilliseconds - TaskbarHost.TransitionMs))
            : TimeSpan.FromSeconds(5);
}
