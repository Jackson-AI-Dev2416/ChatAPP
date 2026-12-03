using System.Reflection;
using Ts3Messenger.Services;
using ScreenHelper;

const string mutexName = @"Global\ScreenHelper";
using var instanceMutex = new Mutex(true, mutexName, out var ownsMutex);
if (!ownsMutex)
    return;

AppLog.Info($"ScreenHelper {Assembly.GetExecutingAssembly().GetName().Version} 시작");

const int sessionRetrySeconds = 10;

while (true)
{
    var settings = AppSettingsStore.Load();
    var baseUrl = settings.ServerBaseUrl.Trim();
    SavedSessionCookies? saved;
    while (string.IsNullOrWhiteSpace(baseUrl)
           || (saved = SessionCookieStore.Load()) == null
           || string.IsNullOrWhiteSpace(saved.SessionCookie))
    {
        AppLog.Warn("화면 감시: 로그인 세션 대기 중...");
        await Task.Delay(TimeSpan.FromSeconds(sessionRetrySeconds));
        settings = AppSettingsStore.Load();
        baseUrl = settings.ServerBaseUrl.Trim();
    }

    try
    {
        using var api = new ScreenHelperWorkerApi(baseUrl, settings.TrustServerCertificate);
        api.RestoreCookies(saved!.SessionCookie, saved.CsrfCookie);
        var me = await api.MeAsync();
        var store = new OfflineStore(me.id);
        using var watch = new ScreenWatchService(api, store);
        watch.Start();
        await Task.Delay(Timeout.InfiniteTimeSpan);
    }
    catch (Exception ex)
    {
        AppLog.Warn($"ScreenHelper 재시도: {ex.Message}");
        await Task.Delay(TimeSpan.FromSeconds(sessionRetrySeconds));
    }
}