using System.Collections.Concurrent;

namespace ErsatzTV.Core.Iptv;

// Coalesce duplicate guide refreshes for the same channel while one is already queued.
// Call MarkStarted before rewriting the cache file so a later change can queue a follow-up.
public sealed class ChannelGuideRefreshDeduper
{
    private readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.Ordinal);

    public bool TryQueue(string channelNumber) =>
        !string.IsNullOrWhiteSpace(channelNumber) && _pending.TryAdd(channelNumber, 0);

    public void MarkStarted(string channelNumber)
    {
        if (!string.IsNullOrWhiteSpace(channelNumber))
        {
            _pending.TryRemove(channelNumber, out _);
        }
    }
}
