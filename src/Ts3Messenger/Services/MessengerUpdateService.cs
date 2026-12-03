using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using Ts3Messenger.Windows;

namespace Ts3Messenger.Services;

/// <summary>Server manifest; user confirms update before download, elevated install, and app exit.</summary>
public static class MessengerUpdateService
{
    private static int _checking;

    public static void CheckForUpdatesAsync(string serverBaseUrl)
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await CheckForUpdatesCoreAsync(serverBaseUrl);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"업데이트 확인: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _checking, 0);
            }
        });
    }

    private static async Task CheckForUpdatesCoreAsync(string serverBaseUrl)
    {
        var current = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
        var settings = AppSettingsStore.Load();
        var handler = new HttpClientHandler();
        if (settings.TrustServerCertificate)
        {
            handler.ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }

        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri(serverBaseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromMinutes(15),
        };
        await CompareAndPromptAsync(http, current);
    }

    private static async Task CompareAndPromptAsync(HttpClient http, Version current)
    {
        await using var stream = await http.GetStreamAsync("messenger/release.json");
        var doc = await JsonDocument.ParseAsync(stream);
        var root = doc.RootElement;
        var latestText = root.GetProperty("version").GetString() ?? "";
        if (!Version.TryParse(latestText, out var latest) || latest <= current)
            return;

        var setupUrl = root.GetProperty("setup_url").GetString();
        if (string.IsNullOrWhiteSpace(setupUrl))
            return;
        if (setupUrl.StartsWith('/'))
            setupUrl = new Uri(http.BaseAddress!, setupUrl).AbsoluteUri;

        var notes = root.TryGetProperty("notes", out var notesEl)
            ? notesEl.GetString()
            : null;

        var message =
            $"새 버전 {latest}이(가) 배포되었습니다.\n\n" +
            "「갱신」을 누르면 앱이 종료된 뒤 설치가 진행되고, 완료 후 메신저가 다시 실행됩니다.";
        if (!string.IsNullOrWhiteSpace(notes))
            message += $"\n\n{notes.Trim()}";

        var app = Application.Current;
        if (app == null)
            return;

        await app.Dispatcher.InvokeAsync(() =>
            AppDialog.ShowMandatory(message, "앱이 갱신되었습니다.", "갱신"));

        TrayApplicationService.Instance.SetTrayStatus("Downloading update…");
        string setupPath;
        try
        {
            setupPath = await DownloadSetupAsync(http, setupUrl);
        }
        catch (Exception ex)
        {
            TrayApplicationService.Instance.SetTrayStatus(null);
            AppLog.Warn($"업데이트 다운로드: {ex.Message}");
            await app.Dispatcher.InvokeAsync(() =>
                AppDialog.Show(
                    "설치 파일을 받지 못했습니다. 네트워크와 서버 주소를 확인한 뒤 다시 로그인하세요.",
                    "앱이 갱신되었습니다.",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning));
            return;
        }

        TrayApplicationService.Instance.SetTrayStatus(null);
        await app.Dispatcher.InvokeAsync(() => LaunchInstallerAndExit(setupPath, latest));
    }

    private static async Task<string> DownloadSetupAsync(HttpClient http, string setupUrl)
    {
        var dir = Path.Combine(Path.GetTempPath(), "Ts3MessengerUpdate");
        Directory.CreateDirectory(dir);
        var setupPath = Path.Combine(dir, "TS3Messenger-Setup.exe");
        await using (var file = File.Create(setupPath))
        {
            await using var remote = await http.GetStreamAsync(setupUrl);
            await remote.CopyToAsync(file);
        }

        return setupPath;
    }

    private static void LaunchInstallerAndExit(string setupPath, Version latest)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = setupPath,
                Arguments = "/silent /norestart",
                UseShellExecute = true,
                Verb = "runas",
            });
            AppLog.Info($"업데이트 {latest} 설치기 실행 (관리자 승인)");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"업데이트 설치기 실행 실패: {ex.Message}");
            AppDialog.Show(
                "설치를 시작하지 못했습니다. UAC(관리자) 승인이 필요합니다.",
                "앱이 갱신되었습니다.",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        foreach (var main in Application.Current.Windows.OfType<MainWindow>().ToList())
            main.PrepareForRealClose();

        TrayApplicationService.Instance.RequestExit();
    }
}