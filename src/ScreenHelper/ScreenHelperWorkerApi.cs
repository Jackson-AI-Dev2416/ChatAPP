using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ts3Messenger.Models;
using Ts3Messenger.Services;

namespace ScreenHelper;

internal sealed class ScreenHelperWorkerApi : IDisposable, IScreenWatchApi
{
    private static readonly JsonSerializerOptions ApiJson = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _http;
    private readonly CookieContainer _cookies = new();
    private string _csrf = "";

    public ScreenHelperWorkerApi(string baseUrl, bool trustServerCertificate)
    {
        var handler = new HttpClientHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
        };
        if (trustServerCertificate)
        {
            handler.ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }

        _http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/") };
        _http.DefaultRequestHeaders.Add("X-TS3-Client", "TS3-Messenger");
        _http.Timeout = TimeSpan.FromSeconds(25);
    }

    public void RestoreCookies(string sessionValue, string csrfValue)
    {
        var uri = _http.BaseAddress!;
        if (!string.IsNullOrWhiteSpace(sessionValue))
            _cookies.Add(uri, new Cookie("ts3_session", sessionValue, "/"));
        if (!string.IsNullOrWhiteSpace(csrfValue))
        {
            _cookies.Add(uri, new Cookie("ts3_csrf", csrfValue, "/"));
            _csrf = csrfValue;
        }
    }

    public async Task<UserMe> MeAsync() =>
        await _http.GetFromJsonAsync<UserMe>("api/v1/auth/me", ApiJson)
        ?? throw new InvalidOperationException("auth/me empty");

    public async Task<ScreenCapturePolicy> GetScreenCapturePolicyAsync()
    {
        var row = await _http.GetFromJsonAsync<ScreenCapturePolicy>(
            "api/v1/screen-captures/policy", ApiJson);
        return row ?? new ScreenCapturePolicy();
    }

    public async Task UploadScreenCapturesAsync(
        DateTime capturedAtUtc,
        IReadOnlyList<ScreenWatchCaptureHelper.MonitorFrame> frames)
    {
        if (frames.Count == 0)
            return;
        if (string.IsNullOrEmpty(_csrf))
            await EnsureCsrfAsync();

        var manifest = frames.Select(f => new { monitor_index = f.Index, monitor_count = f.Count }).ToList();
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(capturedAtUtc.ToString("o")), "captured_at");
        content.Add(new StringContent(JsonSerializer.Serialize(manifest)), "manifest");
        foreach (var frame in frames)
        {
            var part = new ByteArrayContent(frame.Jpeg);
            part.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            content.Add(part, "files", $"monitor-{frame.Index}.jpg");
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, "api/v1/screen-captures") { Content = content };
        req.Headers.Add("X-CSRF-Token", _csrf);
        var res = await _http.SendAsync(req);
        res.EnsureSuccessStatusCode();
    }

    private async Task EnsureCsrfAsync()
    {
        var res = await _http.GetAsync("api/v1/auth/csrf");
        res.EnsureSuccessStatusCode();
        foreach (Cookie c in _cookies.GetCookies(_http.BaseAddress!))
        {
            if (c.Name == "ts3_csrf")
                _csrf = c.Value;
        }
    }

    public void Dispose() => _http.Dispose();
}