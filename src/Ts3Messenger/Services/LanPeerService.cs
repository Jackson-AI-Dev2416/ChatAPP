using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Ts3Messenger.Models;

namespace Ts3Messenger.Services;

internal sealed class LanPeerInfo
{
    public string UserId { get; set; } = "";
    public string LoginId { get; set; } = "";
    public string Ip { get; set; } = "";
    public int TcpPort { get; set; }
    public DateTime LastSeenUtc { get; set; }
}

internal sealed class LanEnvelope
{
    public string Type { get; set; } = "";
    public string UserId { get; set; } = "";
    public string LoginId { get; set; } = "";
    public string LanIp { get; set; } = "";
    public int TcpPort { get; set; }
    public string RoomId { get; set; } = "";
    public string SenderUserId { get; set; } = "";
    public string? ClientMessageId { get; set; }
    public string? Body { get; set; }
    public DateTime SentAt { get; set; }
    public string? TransferId { get; set; }
    public string? Host { get; set; }
    public int Port { get; set; }
    public string? FileName { get; set; }
    public long FileSize { get; set; }
    public string? Mime { get; set; }
    public string? Caption { get; set; }
    public bool IsFolder { get; set; }
    public bool IsSnapshot { get; set; }
    public string? MessageId { get; set; }
    public string? TargetUserId { get; set; }
    public List<TransferItem> Items { get; set; } = [];
}

internal sealed class LanPeerService : IAsyncDisposable
{
    public const int UdpPort = 45123;
    public const int TcpPort = 45124;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan PeerTtl = TimeSpan.FromSeconds(12);

    private readonly ConcurrentDictionary<string, LanPeerInfo> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly UserMe _me;
    private CancellationTokenSource? _cts;
    private UdpClient? _udp;
    private TcpListener? _tcp;

    public event Action<LanEnvelope>? PacketReceived;
    public event Action? PeersChanged;

    public LanPeerService(UserMe me) => _me = me;

    public IReadOnlyDictionary<string, LanPeerInfo> Peers => _peers;

    public bool IsPeerFresh(string userId) =>
        _peers.TryGetValue(ChatIds.NormalizeUserId(userId), out var peer)
        && DateTime.UtcNow - peer.LastSeenUtc < PeerTtl;

    public string? LookupIp(string userId) =>
        _peers.TryGetValue(ChatIds.NormalizeUserId(userId), out var peer)
            ? peer.Ip
            : null;

    public async Task StartAsync()
    {
        _cts = new CancellationTokenSource();
        try
        {
            _udp = new UdpClient();
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, UdpPort));
            _udp.EnableBroadcast = true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"LAN UDP 바인드 실패: {ex.Message}");
        }

        try
        {
            _tcp = new TcpListener(IPAddress.Any, TcpPort);
            _tcp.Start();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"LAN TCP 바인드 실패: {ex.Message}");
        }

        var ct = _cts.Token;
        if (_udp != null)
            _ = Task.Run(() => ReceiveUdpAsync(ct), ct);
        if (_tcp != null)
            _ = Task.Run(() => AcceptTcpAsync(ct), ct);
        _ = Task.Run(() => BeaconLoopAsync(ct), ct);
        await Task.CompletedTask;
    }

    public async Task SendToUsersAsync(IEnumerable<string> userIds, LanEnvelope envelope, string? fallbackIp = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in userIds)
        {
            var id = ChatIds.NormalizeUserId(raw);
            if (string.IsNullOrEmpty(id) || id == ChatIds.NormalizeUserId(_me.id) || !seen.Add(id))
                continue;
            var ip = LookupIp(id) ?? fallbackIp;
            if (string.IsNullOrWhiteSpace(ip))
                continue;
            var port = _peers.TryGetValue(id, out var peer) ? peer.TcpPort : TcpPort;
            try
            {
                await SendTcpAsync(ip, port, envelope);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"LAN 전송 실패: {ex.Message}");
            }
        }
    }

    public JsonElement BuildTransferJson(LanEnvelope env)
    {
        var items = env.Items.Select(i => new { path = i.Path, size = i.Size }).ToList();
        if (items.Count == 0 && !string.IsNullOrEmpty(env.FileName))
            items.Add(new { path = env.FileName, size = env.FileSize });
        var payload = new
        {
            id = env.TransferId,
            room_id = env.RoomId,
            sender_user_id = env.SenderUserId,
            file_name = env.FileName,
            file_size_bytes = env.FileSize,
            mime_type = env.Mime,
            status = "pending",
            created_at = env.SentAt.ToString("o"),
            caption = env.Caption,
            is_folder = env.IsFolder,
            item_count = Math.Max(1, items.Count),
            items,
            recipients = new[]
            {
                new
                {
                    user_id = ChatIds.NormalizeUserId(_me.id),
                    status = "pending",
                    delivered_at = (string?)null,
                    bytes_done = 0L,
                },
            },
        };
        return JsonSerializer.SerializeToElement(payload);
    }

    public JsonElement BuildOutgoingTransferJson(
        string transferId,
        string roomId,
        string fileName,
        long size,
        string? mime,
        string? caption,
        bool isFolder,
        IReadOnlyList<TransferItem> items,
        IReadOnlyList<string> recipientUserIds)
    {
        var itemRows = items.Select(i => new { path = i.Path, size = i.Size }).ToList();
        if (itemRows.Count == 0)
            itemRows.Add(new { path = fileName, size });
        var payload = new
        {
            id = transferId,
            room_id = roomId,
            sender_user_id = _me.id,
            file_name = fileName,
            file_size_bytes = size,
            mime_type = mime,
            status = "pending",
            created_at = DateTime.UtcNow.ToString("o"),
            caption,
            is_folder = isFolder,
            item_count = Math.Max(1, itemRows.Count),
            items = itemRows,
            recipients = recipientUserIds.Select(id => new
            {
                user_id = ChatIds.NormalizeUserId(id),
                status = "pending",
                delivered_at = (string?)null,
                bytes_done = 0L,
            }).ToList(),
        };
        return JsonSerializer.SerializeToElement(payload);
    }

    private async Task BeaconLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var hello = new LanEnvelope
                {
                    Type = "hello",
                    UserId = _me.id,
                    LoginId = _me.login_id,
                    LanIp = FileTransferTcpService.PickLanAddress(),
                    TcpPort = TcpPort,
                };
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(hello, Json));
                if (_udp != null)
                    await _udp.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, UdpPort));
            }
            catch (Exception ex)
            {
                AppLog.Warn($"LAN 출석 실패: {ex.Message}");
            }

            try
            {
                await Task.Delay(2000, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ReceiveUdpAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp != null)
        {
            try
            {
                var result = await _udp.ReceiveAsync(ct);
                var env = JsonSerializer.Deserialize<LanEnvelope>(result.Buffer, Json);
                if (env == null || env.Type != "hello")
                    continue;
                var id = ChatIds.NormalizeUserId(env.UserId);
                if (string.IsNullOrEmpty(id) || id == ChatIds.NormalizeUserId(_me.id))
                    continue;
                var ip = result.RemoteEndPoint.Address.ToString();
                if (!string.IsNullOrWhiteSpace(env.LanIp))
                    ip = env.LanIp;
                _peers[id] = new LanPeerInfo
                {
                    UserId = id,
                    LoginId = env.LoginId,
                    Ip = ip,
                    TcpPort = env.TcpPort > 0 ? env.TcpPort : TcpPort,
                    LastSeenUtc = DateTime.UtcNow,
                };
                PeersChanged?.Invoke();
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"LAN UDP 수신: {ex.Message}");
            }
        }
    }

    private async Task AcceptTcpAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _tcp != null)
        {
            try
            {
                var client = await _tcp.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleTcpAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"LAN TCP accept: {ex.Message}");
            }
        }
    }

    private async Task HandleTcpAsync(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        try
        {
            await using var stream = client.GetStream();
            var env = await ReadEnvelopeAsync(stream, ct);
            if (env == null)
                return;
            if (!string.IsNullOrEmpty(env.SenderUserId))
            {
                var id = ChatIds.NormalizeUserId(env.SenderUserId);
                var ip = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString();
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(ip))
                {
                    _peers.AddOrUpdate(
                        id,
                        _ => new LanPeerInfo
                        {
                            UserId = id,
                            Ip = ip,
                            TcpPort = TcpPort,
                            LastSeenUtc = DateTime.UtcNow,
                        },
                        (_, existing) =>
                        {
                            existing.Ip = ip;
                            existing.LastSeenUtc = DateTime.UtcNow;
                            return existing;
                        });
                }
            }

            PacketReceived?.Invoke(env);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"LAN TCP 처리: {ex.Message}");
        }
    }

    private static async Task SendTcpAsync(string ip, int port, LanEnvelope envelope)
    {
        using var client = new TcpClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await client.ConnectAsync(IPAddress.Parse(ip), port, cts.Token);
        await using var stream = client.GetStream();
        var json = JsonSerializer.SerializeToUtf8Bytes(envelope, Json);
        var header = BitConverter.GetBytes(json.Length);
        await stream.WriteAsync(header, cts.Token);
        await stream.WriteAsync(json, cts.Token);
        await stream.FlushAsync(cts.Token);
    }

    private static async Task<LanEnvelope?> ReadEnvelopeAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[4];
        await ReadExactAsync(stream, header, ct);
        var len = BitConverter.ToInt32(header, 0);
        if (len <= 0 || len > 2_000_000)
            return null;
        var body = new byte[len];
        await ReadExactAsync(stream, body, ct);
        return JsonSerializer.Deserialize<LanEnvelope>(body, Json);
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (n == 0)
                throw new IOException("LAN socket closed");
            offset += n;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _tcp?.Stop();
        _udp?.Dispose();
        _cts?.Dispose();
        _cts = null;
        await Task.CompletedTask;
    }
}
