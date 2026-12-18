namespace Ts3Messenger.Services;

/// <summary>
/// Group rooms: every member can receive the same file at the same time.
/// Recipient status is tracked so the sender shows "sent" only after each member finishes.
/// </summary>
internal sealed class GroupFileSendCoordinator
{
    private sealed class TransferQueue
    {
        public List<string> RecipientOrder { get; set; } = [];
        public Dictionary<string, string> RecipientStatus { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? ActiveRecipientId;
        public bool SessionRunning;
    }

    private readonly Dictionary<string, TransferQueue> _queues = new(StringComparer.OrdinalIgnoreCase);

    public void SyncRecipients(string transferId, IReadOnlyList<(string UserId, string Status)> recipients)
    {
        if (recipients.Count <= 1)
        {
            _queues.Remove(transferId);
            return;
        }

        var q = GetOrCreate(transferId);
        q.RecipientOrder = recipients.Select(r => ChatIds.NormalizeUserId(r.UserId)).Distinct().ToList();
        foreach (var (userId, status) in recipients)
        {
            var norm = ChatIds.NormalizeUserId(userId);
            q.RecipientStatus[norm] = NormalizeStatus(status);
        }
    }

    public bool IsGroupTransfer(string transferId) =>
        _queues.TryGetValue(transferId, out var q) && q.RecipientOrder.Count > 1;

    public bool AnyPending(string transferId)
    {
        if (!_queues.TryGetValue(transferId, out var q))
            return false;
        return q.RecipientOrder.Any(id => NeedsDelivery(q, id));
    }

    public bool AllRecipientsCompleted(string transferId)
    {
        if (!_queues.TryGetValue(transferId, out var q) || q.RecipientOrder.Count <= 1)
            return false;
        return q.RecipientOrder.All(id => IsTerminal(q.RecipientStatus.GetValueOrDefault(id, "pending")));
    }

    public (int Done, int Total)? Progress(string transferId)
    {
        if (!_queues.TryGetValue(transferId, out var q) || q.RecipientOrder.Count == 0)
            return null;
        var done = q.RecipientOrder.Count(id =>
            q.RecipientStatus.GetValueOrDefault(id, "") is "completed");
        return (done, q.RecipientOrder.Count);
    }

    public void OnRecipientAccepted(string transferId, string userId)
    {
        if (!_queues.TryGetValue(transferId, out var q))
            return;
        var norm = ChatIds.NormalizeUserId(userId);
        var cur = q.RecipientStatus.GetValueOrDefault(norm, "pending");
        if (IsTerminal(cur))
            return;
        q.RecipientStatus[norm] = "accepted";
    }

    public string? BeginNextSession(string transferId)
    {
        if (!_queues.TryGetValue(transferId, out var q) || q.SessionRunning)
            return null;

        var next = PickNextRecipient(q);
        if (next == null)
            return null;

        q.ActiveRecipientId = next;
        q.SessionRunning = true;
        q.RecipientStatus[next] = "in_progress";
        return next;
    }

    public void EndSession(string transferId, bool success)
    {
        if (!_queues.TryGetValue(transferId, out var q))
            return;

        if (!string.IsNullOrEmpty(q.ActiveRecipientId))
        {
            var active = q.ActiveRecipientId;
            if (success)
                q.RecipientStatus[active] = "completed";
            else if (q.RecipientStatus.GetValueOrDefault(active) == "in_progress")
                q.RecipientStatus[active] = "accepted";
        }

        q.ActiveRecipientId = null;
        q.SessionRunning = false;
    }

    public string? ActiveRecipient(string transferId) =>
        _queues.TryGetValue(transferId, out var q) ? q.ActiveRecipientId : null;

    public bool IsActiveRecipient(string transferId, string userId)
    {
        if (!_queues.TryGetValue(transferId, out var q))
            return true;
        if (q.RecipientOrder.Count <= 1)
            return true;
        var norm = ChatIds.NormalizeUserId(userId);
        return string.Equals(q.ActiveRecipientId, norm, StringComparison.OrdinalIgnoreCase);
    }

    public int? QueuePosition(string transferId, string userId)
    {
        if (!_queues.TryGetValue(transferId, out var q) || q.RecipientOrder.Count <= 1)
            return null;
        var norm = ChatIds.NormalizeUserId(userId);
        var waiting = q.RecipientOrder
            .Where(id => NeedsDelivery(q, id))
            .ToList();
        var idx = waiting.IndexOf(norm);
        return idx >= 0 ? idx + 1 : null;
    }

    public void Remove(string transferId) => _queues.Remove(transferId);

    public void Retarget(string fromId, string toId)
    {
        if (string.IsNullOrEmpty(fromId)
            || string.IsNullOrEmpty(toId)
            || string.Equals(fromId, toId, StringComparison.OrdinalIgnoreCase))
            return;
        if (!_queues.Remove(fromId, out var queue))
            return;
        _queues[toId] = queue;
    }

    public List<string> PendingRecipientIds(string transferId)
    {
        if (!_queues.TryGetValue(transferId, out var q))
            return [];
        return q.RecipientOrder.Where(id => NeedsDelivery(q, id)).ToList();
    }

    private TransferQueue GetOrCreate(string transferId) =>
        _queues.GetOrCreate(transferId, _ => new TransferQueue());

    private static string? PickNextRecipient(TransferQueue q)
    {
        foreach (var id in q.RecipientOrder)
        {
            if (NeedsDelivery(q, id))
                return id;
        }

        return null;
    }

    private static bool NeedsDelivery(TransferQueue q, string id)
    {
        var status = q.RecipientStatus.GetValueOrDefault(id, "pending");
        return status is "pending" or "accepted" or "in_progress" or "paused";
    }

    private static bool IsTerminal(string status) =>
        status is "completed" or "failed" or "rejected" or "cancelled" or "expired";

    private static string NormalizeStatus(string status) =>
        status is "expired" ? "pending" : status;
}

internal static class GroupFileSendCoordinatorExtensions
{
    public static TValue GetOrCreate<TKey, TValue>(
        this Dictionary<TKey, TValue> dict,
        TKey key,
        Func<TKey, TValue> factory)
        where TKey : notnull
    {
        if (dict.TryGetValue(key, out var existing))
            return existing;
        var created = factory(key);
        dict[key] = created;
        return created;
    }
}