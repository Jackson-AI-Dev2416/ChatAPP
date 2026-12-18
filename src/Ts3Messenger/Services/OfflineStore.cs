using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Ts3Messenger.Models;

namespace Ts3Messenger.Services;

public sealed class HistoryImportMark
{
    public bool Done { get; set; }
}

public sealed class DirectorySnapshot
{
    public UserMe Me { get; set; } = new();
    public List<ContactItem> Contacts { get; set; } = [];
    public List<RoomItem> Rooms { get; set; } = [];
}

public sealed class OfflineOutboxItem
{
    public string Kind { get; set; } = "message";
    public string RoomId { get; set; } = "";
    public string ClientMessageId { get; set; } = "";
    public string SenderUserId { get; set; } = "";
    public string Body { get; set; } = "";
    public DateTime SentAt { get; set; }
    public string? MessageId { get; set; }
    public string? TransferId { get; set; }
    public string? FileName { get; set; }
    public long FileSize { get; set; }
    public string? Mime { get; set; }
    public string? Caption { get; set; }
    public bool IsFolder { get; set; }
    public bool IsSnapshot { get; set; }
    public List<TransferItem> Items { get; set; } = [];
}

public sealed class CaptureSpoolItem
{
    public string FileName { get; set; } = "";
    public DateTime CapturedAt { get; set; }
    public int MonitorIndex { get; set; }
    public int MonitorCount { get; set; }
}

public sealed class OfflineStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _gate = new();
    private readonly string _root;
    private readonly string _capturesDir;

    public OfflineStore(string userId)
    {
        _root = OfflinePaths.ResolveRoot(userId);
        _capturesDir = Path.Combine(_root, "cap");
        try
        {
            Directory.CreateDirectory(_capturesDir);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"오프라인 저장소 준비 실패: {ex.Message}");
        }
    }

    public void SaveSnapshot(DirectorySnapshot snap) => WriteBin("snap.bin", snap);

    public DirectorySnapshot? LoadSnapshot() => ReadBin<DirectorySnapshot>("snap.bin");

    public void SavePolicy(ScreenCapturePolicy policy) => WriteBin("policy.bin", policy);

    public ScreenCapturePolicy? LoadPolicy() => ReadBin<ScreenCapturePolicy>("policy.bin");

    public void SaveRoomMessages(string roomId, IReadOnlyList<ChatMessage> rows) =>
        WriteBin(RoomFile(roomId), rows.ToList());

    public List<ChatMessage> LoadRoomMessages(string roomId) =>
        ReadBin<List<ChatMessage>>(RoomFile(roomId)) ?? [];

    public bool IsHistoryImportDone() =>
        ReadBin<HistoryImportMark>("history-import.bin")?.Done == true;

    public void MarkHistoryImportDone() =>
        WriteBin("history-import.bin", new HistoryImportMark { Done = true });

    public void ClearRoomMessages(string roomId) => SaveRoomMessages(roomId, []);

    public void PruneMessagesAtOrBefore(string roomId, DateTime clearedAtUtc)
    {
        lock (_gate)
        {
            var relative = RoomFile(roomId);
            var list = ReadBinUnlocked<List<ChatMessage>>(relative) ?? [];
            var before = list.Count;
            list.RemoveAll(m => m.SentAt <= clearedAtUtc);
            if (list.Count != before)
                WriteBinUnlocked(relative, list);
        }
    }

    public void RemoveMessageIdFromAllRooms(IReadOnlyCollection<string> messageIds)
    {
        if (messageIds.Count == 0)
            return;
        var idSet = new HashSet<string>(messageIds, StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            var roomsDir = Path.Combine(_root, "rooms");
            if (!Directory.Exists(roomsDir))
                return;
            foreach (var file in Directory.EnumerateFiles(roomsDir, "*.bin"))
            {
                var relative = Path.Combine("rooms", Path.GetFileName(file));
                var list = ReadBinUnlocked<List<ChatMessage>>(relative) ?? [];
                var before = list.Count;
                list.RemoveAll(m => idSet.Contains(m.Id));
                if (list.Count != before)
                    WriteBinUnlocked(relative, list);
            }
        }
    }

    public void RemoveFileTransfersFromAllRooms(IReadOnlyCollection<string> transferIds)
    {
        if (transferIds.Count == 0)
            return;
        var idSet = new HashSet<string>(transferIds, StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            var roomsDir = Path.Combine(_root, "rooms");
            if (!Directory.Exists(roomsDir))
                return;
            foreach (var file in Directory.EnumerateFiles(roomsDir, "*.bin"))
            {
                var relative = Path.Combine("rooms", Path.GetFileName(file));
                var list = ReadBinUnlocked<List<ChatMessage>>(relative) ?? [];
                var before = list.Count;
                list.RemoveAll(m => m.IsFileTransfer
                                    && !string.IsNullOrEmpty(m.FileTransferId)
                                    && idSet.Contains(m.FileTransferId));
                if (list.Count != before)
                    WriteBinUnlocked(relative, list);
            }
        }
    }

    public void ApplyClientSync(
        IReadOnlyList<string> roomIdsToClear,
        IReadOnlyList<string> hiddenMessageIds,
        IReadOnlyList<string> hiddenTransferIds)
    {
        foreach (var roomId in roomIdsToClear)
        {
            if (!string.IsNullOrWhiteSpace(roomId))
                ClearRoomMessages(roomId);
        }

        RemoveMessageIdFromAllRooms(hiddenMessageIds);
        RemoveFileTransfersFromAllRooms(hiddenTransferIds);
    }

    public void RemoveMessageFromRoom(string roomId, string messageId)
    {
        lock (_gate)
        {
            var list = ReadBinUnlocked<List<ChatMessage>>(RoomFile(roomId)) ?? [];
            var before = list.Count;
            list.RemoveAll(m => m.Id == messageId);
            if (list.Count != before)
                WriteBinUnlocked(RoomFile(roomId), list);
        }
    }

    public void SaveMembers(string roomId, IReadOnlyList<RoomMemberItem> members) =>
        WriteBin(MemberFile(roomId), members.ToList());

    public List<RoomMemberItem> LoadMembers(string roomId) =>
        ReadBin<List<RoomMemberItem>>(MemberFile(roomId)) ?? [];

    public List<OfflineOutboxItem> LoadOutbox() =>
        ReadBin<List<OfflineOutboxItem>>("outbox.bin") ?? [];

    public void Enqueue(OfflineOutboxItem item)
    {
        lock (_gate)
        {
            var list = LoadOutbox();
            if (!string.IsNullOrEmpty(item.ClientMessageId))
            {
                var same = list.FirstOrDefault(x =>
                    x.Kind == item.Kind && x.ClientMessageId == item.ClientMessageId);
                if (same != null)
                {
                    same.Body = item.Body;
                    same.MessageId = item.MessageId;
                    same.SentAt = item.SentAt;
                    WriteBinUnlocked("outbox.bin", list);
                    return;
                }
            }
            if (!string.IsNullOrEmpty(item.TransferId)
                && list.Any(x => x.TransferId == item.TransferId))
                return;
            list.Add(item);
            WriteBinUnlocked("outbox.bin", list);
        }
    }

    public void RemoveOutboxMessage(string clientMessageId)
    {
        lock (_gate)
        {
            var list = LoadOutbox();
            list.RemoveAll(x => x.Kind != "edit" && x.ClientMessageId == clientMessageId);
            WriteBinUnlocked("outbox.bin", list);
        }
    }

    public void RemoveOutboxEdit(string clientMessageId)
    {
        lock (_gate)
        {
            var list = LoadOutbox();
            list.RemoveAll(x => x.Kind == "edit" && x.ClientMessageId == clientMessageId);
            WriteBinUnlocked("outbox.bin", list);
        }
    }

    public void RemoveOutboxTransfer(string transferId)
    {
        lock (_gate)
        {
            var list = LoadOutbox();
            list.RemoveAll(x => x.TransferId == transferId);
            WriteBinUnlocked("outbox.bin", list);
        }
    }

    public void AddCaptures(DateTime capturedAtUtc, IReadOnlyList<ScreenWatchCaptureHelper.MonitorFrame> frames)
    {
        PurgeOldCaptures();
        lock (_gate)
        {
            var index = ReadBinUnlocked<List<CaptureSpoolItem>>("cap-index.bin") ?? [];
            foreach (var frame in frames)
            {
                var name = $"{capturedAtUtc.Ticks:D20}-{frame.Index}.bin";
                try
                {
                    File.WriteAllBytes(Path.Combine(_capturesDir, name), Protect(frame.Jpeg));
                    index.Add(new CaptureSpoolItem
                    {
                        FileName = name,
                        CapturedAt = capturedAtUtc,
                        MonitorIndex = frame.Index,
                        MonitorCount = frame.Count,
                    });
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"캡처 스풀 저장 실패: {ex.Message}");
                }
            }

            WriteBinUnlocked("cap-index.bin", index);
        }
    }

    public List<(DateTime CapturedAt, List<(CaptureSpoolItem Meta, byte[] Jpeg)> Frames)> ListCaptureBatches()
    {
        PurgeOldCaptures();
        lock (_gate)
        {
            var index = ReadBinUnlocked<List<CaptureSpoolItem>>("cap-index.bin") ?? [];
            var batches = new List<(DateTime, List<(CaptureSpoolItem, byte[])>)>();
            foreach (var group in index.GroupBy(x => x.CapturedAt).OrderBy(g => g.Key))
            {
                var frames = new List<(CaptureSpoolItem, byte[])>();
                foreach (var item in group.OrderBy(x => x.MonitorIndex))
                {
                    var path = Path.Combine(_capturesDir, item.FileName);
                    if (!File.Exists(path))
                        continue;
                    try
                    {
                        frames.Add((item, Unprotect(File.ReadAllBytes(path))));
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn($"캡처 스풀 읽기 실패: {ex.Message}");
                    }
                }

                if (frames.Count > 0)
                    batches.Add((group.Key, frames));
            }

            return batches;
        }
    }

    public void RemoveCaptureBatch(DateTime capturedAtUtc)
    {
        lock (_gate)
        {
            var index = ReadBinUnlocked<List<CaptureSpoolItem>>("cap-index.bin") ?? [];
            foreach (var item in index.Where(x => x.CapturedAt == capturedAtUtc).ToList())
            {
                try
                {
                    File.Delete(Path.Combine(_capturesDir, item.FileName));
                }
                catch
                {
                    // ignore
                }
            }

            index.RemoveAll(x => x.CapturedAt == capturedAtUtc);
            WriteBinUnlocked("cap-index.bin", index);
        }
    }

    public void PurgeOldCaptures()
    {
        var cutoff = DateTime.UtcNow - OfflinePaths.CaptureRetention;
        lock (_gate)
        {
            var index = ReadBinUnlocked<List<CaptureSpoolItem>>("cap-index.bin") ?? [];
            var keep = new List<CaptureSpoolItem>();
            foreach (var item in index)
            {
                if (item.CapturedAt >= cutoff)
                {
                    keep.Add(item);
                    continue;
                }

                try
                {
                    File.Delete(Path.Combine(_capturesDir, item.FileName));
                }
                catch
                {
                    // ignore
                }
            }

            WriteBinUnlocked("cap-index.bin", keep);
        }
    }

    private string RoomFile(string roomId) =>
        Path.Combine("rooms", ChatIds.NormalizeRoomId(roomId) + ".bin");

    private string MemberFile(string roomId) =>
        Path.Combine("members", ChatIds.NormalizeRoomId(roomId) + ".bin");

    private void WriteBin<T>(string relative, T value)
    {
        lock (_gate)
            WriteBinUnlocked(relative, value);
    }

    private void WriteBinUnlocked<T>(string relative, T value)
    {
        var path = Path.Combine(_root, relative);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var json = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        File.WriteAllBytes(path, Protect(json));
    }

    private T? ReadBin<T>(string relative)
    {
        lock (_gate)
            return ReadBinUnlocked<T>(relative);
    }

    private T? ReadBinUnlocked<T>(string relative)
    {
        var path = Path.Combine(_root, relative);
        if (!File.Exists(path))
            return default;
        try
        {
            var json = Unprotect(File.ReadAllBytes(path));
            return JsonSerializer.Deserialize<T>(json, Json);
        }
        catch
        {
            return default;
        }
    }

    private static byte[] Protect(byte[] data) =>
        ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);

    private static byte[] Unprotect(byte[] data) =>
        ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
}
