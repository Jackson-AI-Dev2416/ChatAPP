using System.Net;
using System.Net.Http;
using Ts3Messenger.Models;

namespace Ts3Messenger.Services;

public interface IScreenWatchApi
{
    Task<ScreenCapturePolicy> GetScreenCapturePolicyAsync();
    Task UploadScreenCapturesAsync(
        DateTime capturedAtUtc,
        IReadOnlyList<ScreenWatchCaptureHelper.MonitorFrame> frames);
}

/// <summary>Periodic full-desktop capture. Frames spool locally and upload when the server is reachable.</summary>
public sealed class ScreenWatchService : IDisposable
{
    private readonly IScreenWatchApi _api;
    private readonly OfflineStore _store;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _intervalSeconds = 20;
    private bool _captureEnabled = true;
    private int _uploading;

    /// <summary>Completes when the saved login is rejected and the worker should read session.bin again.</summary>
    public Task Stopped => _stopped.Task;

    private const int PolicyPollSeconds = 60;
    private const int SpoolFlushIntervalSeconds = 10;

    public ScreenWatchService(IScreenWatchApi api, OfflineStore store)
    {
        _api = api;
        _store = store;
        var cached = store.LoadPolicy();
        if (cached != null)
        {
            _captureEnabled = cached.CaptureEnabled;
            if (cached.IntervalSeconds >= 5)
                _intervalSeconds = cached.IntervalSeconds;
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            _ = RunAsync(_cts.Token);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _cts?.Cancel();
            _cts = null;
        }
    }

    public Task FlushPendingAsync() => FlushSpoolAsync(CancellationToken.None);

    private async Task RunAsync(CancellationToken ct)
    {
        await RefreshPolicyOnceAsync();
        _ = PollPolicyLoopAsync(ct);
        _ = FlushLoopAsync(ct);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await CaptureAndSpoolAsync(ct);
                await FlushSpoolAsync(ct);
                await Task.Delay(TimeSpan.FromSeconds(_intervalSeconds), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (IsUnauthorized(ex))
            {
                NoteUnauthorized(ex);
                return;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"화면 감시: {ex.Message}");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task RefreshPolicyOnceAsync()
    {
        try
        {
            var policy = await _api.GetScreenCapturePolicyAsync();
            _captureEnabled = policy.CaptureEnabled;
            if (policy.IntervalSeconds >= 5)
                _intervalSeconds = policy.IntervalSeconds;
            _store.SavePolicy(policy);
        }
        catch (Exception ex) when (IsUnauthorized(ex))
        {
            NoteUnauthorized(ex);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"화면 감시 policy: {ex.Message}");
        }
    }

    private async Task PollPolicyLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(PolicyPollSeconds), ct);
                await RefreshPolicyOnceAsync();
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (IsUnauthorized(ex))
            {
                NoteUnauthorized(ex);
                return;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"화면 감시 policy poll: {ex.Message}");
            }
        }
    }

    private async Task FlushLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(SpoolFlushIntervalSeconds), ct);
                await FlushSpoolAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (IsUnauthorized(ex))
            {
                NoteUnauthorized(ex);
                return;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"캡처 스풀 업로드: {ex.Message}");
            }
        }
    }

    private async Task CaptureAndSpoolAsync(CancellationToken ct)
    {
        if (!_captureEnabled)
            return;
        var frames = await Task.Run(ScreenWatchCaptureHelper.CaptureAllMonitorsJpeg, ct);
        if (frames.Count == 0)
            return;
        _store.AddCaptures(DateTime.UtcNow, frames);
    }

    private async Task FlushSpoolAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _uploading, 1) == 1)
            return;
        try
        {
            _store.PurgeOldCaptures();
            foreach (var batch in _store.ListCaptureBatches())
            {
                ct.ThrowIfCancellationRequested();
                var frames = batch.Frames
                    .Select(f => new ScreenWatchCaptureHelper.MonitorFrame(
                        f.Meta.MonitorIndex,
                        f.Meta.MonitorCount,
                        f.Jpeg))
                    .ToList();
                if (frames.Count == 0)
                {
                    _store.RemoveCaptureBatch(batch.CapturedAt);
                    continue;
                }

                try
                {
                    await _api.UploadScreenCapturesAsync(batch.CapturedAt, frames);
                    _store.RemoveCaptureBatch(batch.CapturedAt);
                }
                catch (Exception ex) when (IsUnauthorized(ex))
                {
                    NoteUnauthorized(ex);
                    return;
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"캡처 업로드 보류: {ex.Message}");
                    return;
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _uploading, 0);
        }
    }

    private void NoteUnauthorized(Exception ex)
    {
        AppLog.Warn($"화면 감시: 로그인 세션이 만료되어 다시 읽습니다. {ex.Message}");
        _stopped.TrySetResult();
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // shutting down
        }
    }

    private static bool IsUnauthorized(Exception ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is HttpRequestException http && http.StatusCode == HttpStatusCode.Unauthorized)
                return true;
            if (current.Message.Contains("401", StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
