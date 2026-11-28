using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace NpsTaskbarWidget;

internal static class PlaybackAppLauncher
{
    public static bool TryOpen(string appId)
    {
        appId = appId.Trim();
        if (appId.Length == 0) return false;

        // 打包应用按 AUMID 交给 Windows 激活，包内入口名不能当作进程名。
        if (appId.Contains('!')) return TryOpenRegisteredApp(appId);

        string? exePath = null;
        bool isPath = Path.IsPathFullyQualified(appId);
        if (isPath && appId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(appId))
            exePath = appId;

        string name = isPath ? Path.GetFileName(appId) : appId;
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];

        // 部分桌面播放器以反向域名作为 AUMID，进程名通常是最后一段。
        string[] processNames = !isPath && !appId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && name.Contains('.')
            ? [name, name[(name.LastIndexOf('.') + 1)..]]
            : [name];
        foreach (string processName in processNames)
        {
            if (processName.Length == 0 || processName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
            var processes = Process.GetProcessesByName(processName);
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        if (isPath && !string.Equals(process.MainModule?.FileName, appId, StringComparison.OrdinalIgnoreCase))
                            continue;

                        IntPtr window = process.MainWindowHandle;
                        if (window != IntPtr.Zero)
                        {
                            if (Native.IsIconic(window)) Native.ShowWindowAsync(window, Native.SW_RESTORE);
                            if (Native.SetForegroundWindow(window)) return true;
                        }
                        exePath ??= process.MainModule?.FileName;
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                    {
                        // 进程退出或没有权限时继续检查同名进程。
                    }
                }
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }

        if (!isPath && TryOpenRegisteredApp(appId)) return true;
        return exePath != null && TryShellOpen(exePath, Path.GetDirectoryName(exePath));
    }

    private static bool TryOpenRegisteredApp(string appId)
        => appId.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
           && TryShellOpen(@"shell:AppsFolder\" + appId);

    private static bool TryShellOpen(string target, string? directory = null)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(target)
            {
                UseShellExecute = true,
                WorkingDirectory = directory ?? "",
            });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
