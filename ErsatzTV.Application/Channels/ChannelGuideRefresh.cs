using System.Threading.Channels;
using ErsatzTV.Core.Iptv;

namespace ErsatzTV.Application.Channels;

public static class ChannelGuideRefresh
{
    public static Task QueueAsync(
        ChannelWriter<IBackgroundServiceRequest> workerChannel,
        ChannelGuideRefreshDeduper deduper,
        string channelNumber,
        CancellationToken cancellationToken) =>
        QueueAsync(workerChannel, deduper, [channelNumber], cancellationToken);

    public static async Task QueueAsync(
        ChannelWriter<IBackgroundServiceRequest> workerChannel,
        ChannelGuideRefreshDeduper deduper,
        IEnumerable<string> channelNumbers,
        CancellationToken cancellationToken)
    {
        foreach (string channelNumber in channelNumbers.Distinct())
        {
            if (!deduper.TryQueue(channelNumber))
            {
                continue;
            }

            try
            {
                await workerChannel.WriteAsync(new RefreshChannelData(channelNumber), cancellationToken);
            }
            catch
            {
                deduper.MarkStarted(channelNumber);
                throw;
            }
        }
    }
}
