namespace Ts3Messenger.Services;

/// <summary>
/// Windowed message list: only materialize rows near the viewport (not full ItemsControl rebuild).
/// </summary>
internal sealed class ChatMessageVirtualizer
{
    public const int MinRowsToVirtualize = 55;
    public const int OverscanRows = 18;
    public const double DefaultRowHeight = 58;

    public int RenderFrom { get; private set; }
    public int RenderTo { get; private set; }

    public (int from, int to) ComputeRange(int messageCount, double verticalOffset, double viewportHeight)
    {
        if (messageCount <= MinRowsToVirtualize)
            return (0, messageCount);

        var visible = Math.Max(8, (int)Math.Ceiling(viewportHeight / DefaultRowHeight));
        var anchor = (int)Math.Floor(verticalOffset / DefaultRowHeight);
        var from = Math.Max(0, anchor - OverscanRows);
        var to = Math.Min(messageCount, anchor + visible + OverscanRows);
        if (to - from < visible + OverscanRows)
            from = Math.Max(0, to - visible - OverscanRows * 2);
        return (from, to);
    }

    public bool TryUpdateRange(int messageCount, double verticalOffset, double viewportHeight, bool forceFull)
    {
        if (messageCount <= MinRowsToVirtualize)
        {
            var fullFrom = 0;
            var fullTo = messageCount;
            if (!forceFull && fullFrom == RenderFrom && fullTo == RenderTo)
                return false;
            RenderFrom = fullFrom;
            RenderTo = fullTo;
            return true;
        }

        var (from, to) = ComputeRange(messageCount, verticalOffset, viewportHeight);
        if (!forceFull && from == RenderFrom && to == RenderTo)
            return false;
        RenderFrom = from;
        RenderTo = to;
        return true;
    }

    public void Reset()
    {
        RenderFrom = 0;
        RenderTo = 0;
    }

    public void SetRenderedRange(int from, int to)
    {
        RenderFrom = from;
        RenderTo = to;
    }
}