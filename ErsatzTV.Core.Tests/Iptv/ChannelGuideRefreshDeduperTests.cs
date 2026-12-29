using ErsatzTV.Core.Iptv;
using NUnit.Framework;
using Shouldly;

namespace ErsatzTV.Core.Tests.Iptv;

[TestFixture]
public class ChannelGuideRefreshDeduperTests
{
    [Test]
    public void TryQueue_Should_Accept_The_First_Request_For_A_Channel()
    {
        var deduper = new ChannelGuideRefreshDeduper();

        deduper.TryQueue("1").ShouldBeTrue();
    }

    [Test]
    public void TryQueue_Should_Skip_A_Duplicate_Request_Until_Refresh_Starts()
    {
        var deduper = new ChannelGuideRefreshDeduper();

        deduper.TryQueue("1").ShouldBeTrue();
        deduper.TryQueue("1").ShouldBeFalse();
        deduper.TryQueue("2").ShouldBeTrue();

        deduper.MarkStarted("1");

        deduper.TryQueue("1").ShouldBeTrue();
    }

    [Test]
    public void TryQueue_Should_Reject_Blank_Channel_Numbers()
    {
        var deduper = new ChannelGuideRefreshDeduper();

        deduper.TryQueue(" ").ShouldBeFalse();
        deduper.TryQueue(null).ShouldBeFalse();
    }
}
