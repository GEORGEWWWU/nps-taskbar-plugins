using NotchPeninsula;

namespace NpsTaskbarWidget;

/// <summary>
/// 日志转发：写进宿主的 app.log（%LocalAppData%\NotchPeninsula\app.log）。
/// 插件排错第一手工具就是这个文件；每条都兜异常，日志写失败绝不影响组件本身。
/// </summary>
internal static class Log
{
    public static void Info(string message)
    {
        try { Logger.Info(message); } catch { }
    }

    public static void Warn(string message)
    {
        try { Logger.Warn(message); } catch { }
    }
}
