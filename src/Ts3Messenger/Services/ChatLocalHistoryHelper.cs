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
            if (!map.TryGetValue(m.Id, out var existing))
            {
                map[m.Id] = m;
                continue;
            }

            if (m.SentAt > existing.SentAt)
            {
                existing.SentAt = m.SentAt;
                existing.Body = m.Body;
                existing.PlainText = m.PlainText;
                existing.EditedAt = m.EditedAt;
            }

            if (m.IsMine)
                existing.DeliveryState = DeliveryStateMerge.PreferHigher(existing.DeliveryState, m.DeliveryState);
            map[m.Id] = existing;
        }

        return map.Values
            .OrderBy(m => m.SentAt)
            .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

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