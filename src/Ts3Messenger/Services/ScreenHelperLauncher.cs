using System.Diagnostics;
using System.IO;

namespace Ts3Messenger.Services;

/// <summary>Starts the headless screen-capture worker (ScreenHelper.exe) in the user session.</summary>
public static class ScreenHelperLauncher
{
    private const string ProcessName = "ScreenHelper";
    private const string LegacyProcessName = "Ts3ScreenWatch";
    private static readonly Mutex Gate = new(false, @"Global\ScreenHelperLaunch");

    public static void EnsureRunning()
    {
        if (Process.GetProcessesByName(ProcessName).Length > 0)
            return;
        if (!Gate.WaitOne(0))
            return;

        try
        {
            if (Process.GetProcessesByName(ProcessName).Length > 0)
                return;

            TryStopLegacy();

            var baseDir = AppContext.BaseDirectory;
            var exe = Path.Combine(baseDir, "ScreenHelper.exe");
            if (!File.Exists(exe))
            {
                AppLog.Warn($"화면 감시 워커 없음: {exe}");
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = baseDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            AppLog.Info("ScreenHelper 기동");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"ScreenHelper 기동 실패: {ex.Message}");
        }
        finally
        {
            Gate.ReleaseMutex();
        }
    }

    private static void TryStopLegacy()
    {
        foreach (var p in Process.GetProcessesByName(LegacyProcessName))
        {
            try
            {
                p.Kill(entireProcessTree: true);
                AppLog.Info("이전 Ts3ScreenWatch 프로세스 종료");
            }
            catch
            {
                // ignore
            }
        }
    }
}