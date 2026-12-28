using ErsatzTV.Core.Domain;
using ErsatzTV.Core.Domain.Scheduling;
using ErsatzTV.Core.Interfaces.Repositories;
using ErsatzTV.Core.Interfaces.Scheduling;
using ErsatzTV.Core.Scheduling;
using ErsatzTV.Core.Tests.Fakes;
using NSubstitute;
using NUnit.Framework;
using Shouldly;
using Testably.Abstractions.Testing;

namespace ErsatzTV.Core.Tests.Scheduling.ClassicScheduling;

// At 00:00 UTC, zones behind UTC are still on the previous local evening.
// Classic builds must keep using that local calendar day, including 6 PM-midnight.
[TestFixture]
public class EveningUtcGapTests : PlayoutBuilderTestBase
{
    [Test]
    public async Task Build_Starting_At_Utc_Midnight_Should_Fill_The_Local_Evening()
    {
        DateTimeOffset localEvening = LocalEveningCrossingUtcMidnight();
        if (localEvening.Offset >= TimeSpan.Zero)
        {
            Assert.Ignore("This gap only appears when local evening falls on the next UTC date.");
        }

        (PlayoutBuilder builder, Playout playout, PlayoutReferenceData referenceData) = WeekendData();

        // Same instant as 6 PM local, but expressed in UTC the way a 00:00 UTC clock reads.
        DateTimeOffset utcStart = localEvening.ToUniversalTime();
        utcStart.Offset.ShouldBe(TimeSpan.Zero);
        utcStart.DayOfWeek.ShouldNotBe(localEvening.DayOfWeek);

        Either<BaseError, PlayoutBuildResult> result = await builder.Build(
            utcStart,
            playout,
            referenceData,
            PlayoutBuildMode.Reset,
            CancellationToken);

        result.IsRight.ShouldBeTrue();
        List<PlayoutItem> items = result.RightToSeq().Head().AddedItems;
        DateTimeOffset eveningFinish = localEvening.AddHours(6);

        items.Any(i => i.MediaItemId >= 500 && i.StartOffset < eveningFinish && i.FinishOffset > localEvening)
            .ShouldBeTrue(
                $"local evening {localEvening:ddd yyyy-MM-dd HH:mm zzz} was a gap after UTC start {utcStart:o}. " +
                $"TZ={TimeZoneInfo.Local.Id}");
    }

    [Test]
    public async Task Local_Weekend_Build_Should_Fill_Saturday_And_Sunday_Evenings()
    {
        (PlayoutBuilder builder, Playout playout, PlayoutReferenceData referenceData) = WeekendData();
        DateTimeOffset saturdayAfternoon = Local(2026, 12, 26, 15, 0, 0);

        Either<BaseError, PlayoutBuildResult> result = await builder.Build(
            saturdayAfternoon,
            playout,
            referenceData,
            PlayoutBuildMode.Reset,
            CancellationToken);

        result.IsRight.ShouldBeTrue();
        List<PlayoutItem> items = result.RightToSeq().Head().AddedItems;

        EveningCovered(items, Local(2026, 12, 26, 18, 0, 0)).ShouldBeTrue("Saturday evening was a gap");
        EveningCovered(items, Local(2026, 12, 27, 18, 0, 0)).ShouldBeTrue("Sunday evening was a gap");
    }

    private static bool EveningCovered(IEnumerable<PlayoutItem> items, DateTimeOffset eveningStart)
    {
        DateTimeOffset eveningFinish = eveningStart.AddHours(6);
        return items.Any(i => i.MediaItemId >= 500 && i.StartOffset < eveningFinish && i.FinishOffset > eveningStart);
    }

    private (PlayoutBuilder, Playout, PlayoutReferenceData) WeekendData()
    {
        var weekday = CollectionOf(1, 101);
        var weekendMorning = CollectionOf(2, 301);
        var weekendNoon = CollectionOf(3, 401);
        var weekendEvening = CollectionOf(4, 501);
        var weekendNight = CollectionOf(5, 601);

        var collectionRepo = new FakeMediaCollectionRepository(
            Map(
                (1, weekday.MediaItems.ToList()),
                (2, weekendMorning.MediaItems.ToList()),
                (3, weekendNoon.MediaItems.ToList()),
                (4, weekendEvening.MediaItems.ToList()),
                (5, weekendNight.MediaItems.ToList())));

        IConfigElementRepository configRepo = Substitute.For<IConfigElementRepository>();
        configRepo
            .GetValue<int>(
                Arg.Is<ConfigElementKey>(k => k.Key == ConfigElementKey.PlayoutDaysToBuild.Key),
                Arg.Any<CancellationToken>())
            .Returns(Some(3));

        var builder = new PlayoutBuilder(
            configRepo,
            collectionRepo,
            new FakeTelevisionRepository(),
            Substitute.For<IArtistRepository>(),
            Substitute.For<IMultiEpisodeShuffleCollectionEnumeratorFactory>(),
            new MockFileSystem(),
            Substitute.For<IRerunHelper>(),
            Logger);

        var weekdaySchedule = Schedule(
            66,
            "Weekday",
            Duration(1205, 0, weekday, TimeSpan.Zero, TimeSpan.FromHours(24)));

        var weekendSchedule = Schedule(
            67,
            "Weekend",
            Duration(1209, 0, weekendMorning, TimeSpan.Zero, TimeSpan.FromHours(12)),
            Duration(1210, 1, weekendNoon, TimeSpan.FromHours(12), TimeSpan.FromHours(6)),
            Duration(1215, 2, weekendEvening, TimeSpan.FromHours(18), TimeSpan.FromHours(2)),
            Duration(1211, 3, weekendNight, TimeSpan.FromHours(20), TimeSpan.FromHours(4)));

        var playout = new Playout
        {
            Id = 54,
            ScheduleKind = PlayoutScheduleKind.Classic,
            ProgramSchedule = weekdaySchedule,
            Channel = new Channel(Guid.Empty) { Id = 1, Name = "Holiday Rush" },
            Items = [],
            ProgramScheduleAnchors = [],
            ProgramScheduleAlternates = [],
            FillGroupIndices = []
        };

        var referenceData = new PlayoutReferenceData(
            playout.Channel,
            Option<Deco>.None,
            [],
            [],
            weekdaySchedule,
            [
                new ProgramScheduleAlternate
                {
                    Id = 8,
                    Index = 1,
                    PlayoutId = playout.Id,
                    ProgramSchedule = weekendSchedule,
                    ProgramScheduleId = weekendSchedule.Id,
                    DaysOfWeek = [DayOfWeek.Saturday, DayOfWeek.Sunday],
                    DaysOfMonth = AlternateScheduleSelector.AllDaysOfMonth(),
                    MonthsOfYear = AlternateScheduleSelector.AllMonthsOfYear()
                }
            ],
            [],
            TimeSpan.Zero);

        return (builder, playout, referenceData);
    }

    private static ProgramSchedule Schedule(int id, string name, params ProgramScheduleItem[] items)
    {
        var schedule = new ProgramSchedule
        {
            Id = id,
            Name = name,
            FixedStartTimeBehavior = FixedStartTimeBehavior.Flexible,
            Items = [..items]
        };

        foreach (ProgramScheduleItem item in schedule.Items)
        {
            item.ProgramSchedule = schedule;
            item.ProgramScheduleId = schedule.Id;
        }

        return schedule;
    }

    private static Collection CollectionOf(int id, int mediaBase) =>
        new()
        {
            Id = id,
            Name = $"Collection {id}",
            MediaItems = Enumerable.Range(0, 48)
                .Map(i => (MediaItem)TestMovie(
                    mediaBase + i,
                    TimeSpan.FromHours(1),
                    new DateTime(2000, 1, 1).AddDays(i)))
                .ToList()
        };

    private static ProgramScheduleItemDuration Duration(
        int id,
        int index,
        Collection collection,
        TimeSpan start,
        TimeSpan duration) =>
        new()
        {
            Id = id,
            Index = index,
            CollectionType = CollectionType.Collection,
            Collection = collection,
            CollectionId = collection.Id,
            StartTime = start,
            PlayoutDuration = duration,
            PlaybackOrder = PlaybackOrder.Chronological,
            TailMode = TailMode.Filler
        };

    private static DateTimeOffset LocalEveningCrossingUtcMidnight()
    {
        // 2026-12-26 is a Saturday. Use 6 PM local when that instant is the next UTC date;
        // otherwise use the local clock time of 00:00 UTC.
        DateTimeOffset sixPm = Local(2026, 12, 26, 18, 0, 0);
        if (sixPm.ToUniversalTime().Date > sixPm.Date)
        {
            return sixPm;
        }

        DateTime utcMidnight = new(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc);
        return new DateTimeOffset(utcMidnight).ToLocalTime();
    }

    private static DateTimeOffset Local(int year, int month, int day, int hour, int minute, int second)
    {
        var unspecified = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, TimeZoneInfo.Local.GetUtcOffset(unspecified));
    }
}
