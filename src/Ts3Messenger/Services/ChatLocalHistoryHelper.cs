using Ts3Messenger.Models;

namespace Ts3Messenger.Services;

internal static class DeliveryStateMerge
{
    public static MessageDeliveryState PreferHigher(MessageDeliveryState a, MessageDeliveryState b) =>
        a >= b ? a : b;
}

internal static class ChatLocalHistoryHelper
{
    public const int MessagePageSize = 40;

    public static List<ChatMessage> MergeAndSort(IEnumerable<ChatMessage> a, IEnumerable<ChatMessage> b)
    {
        var map = new Dictionary<string, ChatMessage>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in a.Concat(b))
        {
            if (string.IsNullOrEmpty(m.Id))
                continue;
            var key = MergeKey(m);
            if (!map.TryGetValue(key, out var existing))
            {
                map[key] = m;
                continue;
            }

            if (IsServerMessageId(m.Id) && !IsServerMessageId(existing.Id))
                existing.Id = m.Id;
            if (string.IsNullOrEmpty(existing.ClientMessageId))
                existing.ClientMessageId = m.ClientMessageId;
            if (m.SentAt > existing.SentAt)
            {
                existing.SentAt = m.SentAt;
                existing.Body = m.Body;
                existing.PlainText = m.PlainText;
                existing.EditedAt = m.EditedAt;
            }

            if (m.IsMine)
                existing.DeliveryState = DeliveryStateMerge.PreferHigher(existing.DeliveryState, m.DeliveryState);
            var mergedKey = MergeKey(existing);
            if (!string.Equals(mergedKey, key, StringComparison.OrdinalIgnoreCase))
                map.Remove(key);
            map[mergedKey] = existing;
        }

        return map.Values
            .OrderBy(m => m.SentAt)
            .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>LAN copy and server copy of one send share the client id.</summary>
    private static string MergeKey(ChatMessage message) =>
        !string.IsNullOrEmpty(message.ClientMessageId)
            ? "c:" + message.ClientMessageId
            : "i:" + message.Id;

    private static bool IsServerMessageId(string? id) =>
        !string.IsNullOrEmpty(id) && Guid.TryParse(id, out _) && id.Contains('-');

    public static List<ChatMessage> TakeLatestWindow(IReadOnlyList<ChatMessage> rows, int count = MessagePageSize)
    {
        if (rows.Count <= count)
            return rows.ToList();
        return rows
            .OrderBy(m => m.SentAt)
            .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .TakeLast(count)
            .ToList();
    }

    public static List<ChatMessage> RelevantLocalSlice(
        IReadOnlyList<ChatMessage> local,
        IReadOnlyList<ChatMessage> serverPage)
    {
        if (serverPage.Count == 0)
            return TakeLatestWindow(local);
        var oldest = serverPage.Min(m => m.SentAt);
        var serverIds = new HashSet<string>(serverPage.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);
        return local
            .Where(m => m.SentAt >= oldest.AddSeconds(-1) || !serverIds.Contains(m.Id))
            .ToList();
    }
}