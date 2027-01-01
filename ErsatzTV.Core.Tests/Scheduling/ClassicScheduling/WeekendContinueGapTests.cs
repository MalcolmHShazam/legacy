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

// Hourly Continue builds with a weekday 4-item schedule and a weekend 7-item schedule.
// A weekday pass must not reset the weekend schedule-item index, or Saturday/Sunday
// 6 PM starts jump to midnight and leave the evening empty.
[TestFixture]
public class WeekendContinueGapTests : PlayoutBuilderTestBase
{
    private const int WeekendEveningMediaBase = 500;

    [SetUp]
    public void SetUpWeekendContinueTimeout() =>
        CancellationToken = new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token;

    [Test]
    public async Task Hourly_Continue_Should_Keep_Weekend_Evening_Blocks()
    {
        (PlayoutBuilder builder, Playout playout, PlayoutReferenceData referenceData) = WeekendWeekdayData();

        // Thursday noon + 2-day horizon ends Saturday noon, so Saturday 18:00 is reached
        // by later Friday/Saturday continues whose first pass can still be a weekday.
        DateTimeOffset start = Local(2026, 12, 24, 12, 0, 0);
        start.DayOfWeek.ShouldBe(DayOfWeek.Thursday);

        var liveItems = new List<PlayoutItem>();
        var history = new List<PlayoutItem>();
        int nextId = 1;

        Either<BaseError, PlayoutBuildResult> reset = await builder.Build(
            start,
            playout,
            WithExisting(referenceData, liveItems),
            PlayoutBuildMode.Reset,
            CancellationToken);
        reset.IsRight.ShouldBeTrue();
        Apply(reset.RightToSeq().Head(), liveItems, history, ref nextId);

        // Hourly continues from Thursday afternoon through Sunday night, 2-day horizon.
        for (var hour = 1; hour <= 90; hour++)
        {
            DateTimeOffset now = start.AddHours(hour);
            Either<BaseError, PlayoutBuildResult> continued = await builder.Build(
                now,
                playout,
                WithExisting(referenceData, liveItems),
                PlayoutBuildMode.Continue,
                CancellationToken);
            continued.IsRight.ShouldBeTrue($"continue failed at {now:yyyy-MM-dd HH:mm}");
            Apply(continued.RightToSeq().Head(), liveItems, history, ref nextId);
        }

        DateTimeOffset saturdayEvening = Local(2026, 12, 26, 18, 0, 0);
        DateTimeOffset sundayEvening = Local(2026, 12, 27, 18, 0, 0);
        DateTimeOffset coverageFinish = Local(2026, 12, 27, 23, 0, 0);

        HasGapLongerThan(history, start, coverageFinish, TimeSpan.FromMinutes(5)).ShouldBeFalse(
            GapReport(history, start, coverageFinish));
        EveningHasWeekendMovie(history, saturdayEvening).ShouldBeTrue(
            $"Saturday 18:00 weekend item was not scheduled. {DescribeEvening(history, saturdayEvening)}");
        EveningHasWeekendMovie(history, sundayEvening).ShouldBeTrue(
            $"Sunday 18:00 weekend item was not scheduled. {DescribeEvening(history, sundayEvening)}");
    }

    [Test]
    public async Task Continue_Should_Fill_A_Hole_Before_The_Anchor()
    {
        (PlayoutBuilder builder, Playout playout, PlayoutReferenceData referenceData) = FloodOnlyData();
        DateTimeOffset start = Local(2026, 12, 26, 12, 0, 0);
        DateTimeOffset finish = start.AddHours(8);

        Either<BaseError, PlayoutBuildResult> reset = await builder.Build(
            playout,
            referenceData,
            PlayoutBuildResult.Empty,
            PlayoutBuildMode.Reset,
            start,
            finish,
            CancellationToken);
        reset.IsRight.ShouldBeTrue();

        List<PlayoutItem> items = reset.RightToSeq().Head().AddedItems.OrderBy(i => i.StartOffset).ToList();
        items.ShouldNotBeEmpty();
        int nextId = 1;
        foreach (PlayoutItem item in items)
        {
            item.Id = nextId++;
        }

        // Leave a hole from 14:00 to 18:00 and park the continue anchor after it.
        DateTimeOffset holeStart = start.AddHours(2);
        DateTimeOffset holeFinish = start.AddHours(6);
        List<PlayoutItem> kept = items
            .Where(i => i.FinishOffset <= holeStart || i.StartOffset >= holeFinish)
            .ToList();
        List<PlayoutItem> alreadyStarted = kept.Where(i => i.StartOffset < holeStart).ToList();
        alreadyStarted.ShouldNotBeEmpty();
        Dictionary<int, (DateTimeOffset Start, DateTimeOffset Finish, int MediaItemId)> startedSnapshot =
            alreadyStarted.ToDictionary(i => i.Id, i => (i.StartOffset, i.FinishOffset, i.MediaItemId));

        playout.Anchor.NextStart = holeFinish.UtcDateTime;
        playout.Items = kept;

        Either<BaseError, PlayoutBuildResult> continued = await builder.Build(
            playout,
            WithExisting(referenceData, kept),
            PlayoutBuildResult.Empty,
            PlayoutBuildMode.Continue,
            start.AddHours(3),
            finish,
            CancellationToken);
        continued.IsRight.ShouldBeTrue();

        PlayoutBuildResult result = continued.RightToSeq().Head();
        foreach (PlayoutItem started in alreadyStarted)
        {
            result.ItemsToRemove.ShouldNotContain(started.Id);
            started.StartOffset.ShouldBe(startedSnapshot[started.Id].Start);
            started.FinishOffset.ShouldBe(startedSnapshot[started.Id].Finish);
            started.MediaItemId.ShouldBe(startedSnapshot[started.Id].MediaItemId);
        }

        var merged = kept
            .Where(i => !result.ItemsToRemove.Contains(i.Id))
            .Concat(result.AddedItems)
            .OrderBy(i => i.StartOffset)
            .ToList();

        HasGapLongerThan(merged, start, finish, TimeSpan.FromMinutes(5)).ShouldBeFalse(
            GapReport(merged, start, finish));
        merged.Any(i => i.StartOffset < holeFinish && i.FinishOffset > holeStart).ShouldBeTrue(
            "continue gap fill did not cover the hole before the anchor");
        merged.Where(i => i.StartOffset >= holeStart && i.FinishOffset <= holeFinish)
            .ShouldNotBeEmpty("the hole should be filled all the way to the anchor");
    }

    private static bool EveningHasWeekendMovie(IEnumerable<PlayoutItem> items, DateTimeOffset eveningStart)
    {
        DateTimeOffset eveningFinish = eveningStart.AddHours(2.5);
        return items.Any(i =>
            i.MediaItemId >= WeekendEveningMediaBase &&
            i.MediaItemId < WeekendEveningMediaBase + 48 &&
            i.StartOffset < eveningFinish &&
            i.FinishOffset > eveningStart);
    }

    private static string DescribeEvening(IEnumerable<PlayoutItem> items, DateTimeOffset eveningStart)
    {
        DateTimeOffset eveningFinish = eveningStart.AddHours(6);
        List<string> window = items
            .Where(i => i.FinishOffset > eveningStart && i.StartOffset < eveningFinish)
            .OrderBy(i => i.StartOffset)
            .Select(i => $"{i.StartOffset:ddd HH:mm}-{i.FinishOffset:HH:mm} media {i.MediaItemId}")
            .ToList();
        return window.Count == 0 ? "evening window was empty" : string.Join("; ", window);
    }

    private static void Apply(
        PlayoutBuildResult result,
        List<PlayoutItem> liveItems,
        List<PlayoutItem> history,
        ref int nextId)
    {
        if (result.ClearItems)
        {
            liveItems.Clear();
            history.Clear();
        }

        foreach (DateTimeOffset removeBefore in result.RemoveBefore)
        {
            liveItems.RemoveAll(i => i.FinishOffset < removeBefore);
        }

        liveItems.RemoveAll(i => result.ItemsToRemove.Contains(i.Id));
        history.RemoveAll(i => result.ItemsToRemove.Contains(i.Id));

        foreach (PlayoutItem added in result.AddedItems)
        {
            if (added.Id == 0)
            {
                added.Id = nextId++;
            }

            liveItems.Add(added);
            history.Add(added);
        }
    }

    private static PlayoutReferenceData WithExisting(
        PlayoutReferenceData referenceData,
        List<PlayoutItem> items) =>
        referenceData with { ExistingItems = items.ToList() };

    private (PlayoutBuilder, Playout, PlayoutReferenceData) WeekendWeekdayData()
    {
        var weekdayMorning = CollectionOf(1, 101);
        var weekdayEvening = CollectionOf(2, 201);
        var weekdayFlood = CollectionOf(3, 301);
        var weekdayNight = CollectionOf(4, 401);
        var weekendMorning = CollectionOf(5, 601);
        var weekendMultiple = CollectionOf(6, 701);
        var weekendFlood = CollectionOf(7, 801);
        var weekendNoon = CollectionOf(8, 901);
        var weekendEvening = CollectionOf(9, WeekendEveningMediaBase);
        var weekendNightFlood = CollectionOf(10, 1001);
        var weekendNight = CollectionOf(11, 1101);

        var collectionRepo = new FakeMediaCollectionRepository(
            Map(
                (1, weekdayMorning.MediaItems.ToList()),
                (2, weekdayEvening.MediaItems.ToList()),
                (3, weekdayFlood.MediaItems.ToList()),
                (4, weekdayNight.MediaItems.ToList()),
                (5, weekendMorning.MediaItems.ToList()),
                (6, weekendMultiple.MediaItems.ToList()),
                (7, weekendFlood.MediaItems.ToList()),
                (8, weekendNoon.MediaItems.ToList()),
                (9, weekendEvening.MediaItems.ToList()),
                (10, weekendNightFlood.MediaItems.ToList()),
                (11, weekendNight.MediaItems.ToList())));

        IConfigElementRepository configRepo = Substitute.For<IConfigElementRepository>();
        configRepo
            .GetValue<int>(
                Arg.Is<ConfigElementKey>(k => k.Key == ConfigElementKey.PlayoutDaysToBuild.Key),
                Arg.Any<CancellationToken>())
            .Returns(Some(2));

        var builder = new PlayoutBuilder(
            configRepo,
            collectionRepo,
            new FakeTelevisionRepository(),
            Substitute.For<IArtistRepository>(),
            Substitute.For<IMultiEpisodeShuffleCollectionEnumeratorFactory>(),
            new MockFileSystem(),
            Substitute.For<IRerunHelper>(),
            Logger);

        ProgramSchedule weekdaySchedule = Schedule(
            66,
            "Weekday",
            Duration(1, 0, weekdayMorning, TimeSpan.Zero, TimeSpan.FromHours(18)),
            Multiple(2, 1, weekdayEvening, TimeSpan.FromHours(18), "1"),
            Flood(3, 2, weekdayFlood, null),
            Duration(4, 3, weekdayNight, TimeSpan.FromHours(20.5), TimeSpan.FromHours(3.5)));

        ProgramSchedule weekendSchedule = Schedule(
            67,
            "Weekend",
            Duration(11, 0, weekendMorning, TimeSpan.Zero, TimeSpan.FromHours(10)),
            Multiple(12, 1, weekendMultiple, TimeSpan.FromHours(10), "1"),
            Flood(13, 2, weekendFlood, null),
            Duration(14, 3, weekendNoon, TimeSpan.FromHours(12.5), TimeSpan.FromHours(5.5)),
            Multiple(15, 4, weekendEvening, TimeSpan.FromHours(18), "1"),
            Flood(16, 5, weekendNightFlood, null),
            Duration(17, 6, weekendNight, TimeSpan.FromHours(20.5), TimeSpan.FromHours(3.5)));

        var playout = new Playout
        {
            Id = 54,
            ScheduleKind = PlayoutScheduleKind.Classic,
            ProgramSchedule = weekdaySchedule,
            Channel = new Channel(Guid.Empty) { Id = 1, Name = "Weekend Continue" },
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

    private (PlayoutBuilder, Playout, PlayoutReferenceData) FloodOnlyData()
    {
        var collection = CollectionOf(1, 101);
        var collectionRepo = new FakeMediaCollectionRepository(
            Map((collection.Id, collection.MediaItems.ToList())));

        IConfigElementRepository configRepo = Substitute.For<IConfigElementRepository>();
        var builder = new PlayoutBuilder(
            configRepo,
            collectionRepo,
            new FakeTelevisionRepository(),
            Substitute.For<IArtistRepository>(),
            Substitute.For<IMultiEpisodeShuffleCollectionEnumeratorFactory>(),
            new MockFileSystem(),
            Substitute.For<IRerunHelper>(),
            Logger);

        ProgramSchedule schedule = Schedule(
            11,
            "All Day Flood",
            Flood(1, 1, collection, null));

        var playout = new Playout
        {
            Id = 1,
            ScheduleKind = PlayoutScheduleKind.Classic,
            ProgramSchedule = schedule,
            Channel = new Channel(Guid.Empty) { Id = 1, Name = "Gap Fill Continue" },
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
            schedule,
            [],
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
            TailMode = TailMode.None
        };

    private static ProgramScheduleItemMultiple Multiple(
        int id,
        int index,
        Collection collection,
        TimeSpan start,
        string count) =>
        new()
        {
            Id = id,
            Index = index,
            CollectionType = CollectionType.Collection,
            Collection = collection,
            CollectionId = collection.Id,
            StartTime = start,
            PlaybackOrder = PlaybackOrder.Chronological,
            Count = count
        };

    private static ProgramScheduleItemFlood Flood(
        int id,
        int index,
        Collection collection,
        TimeSpan? start) =>
        new()
        {
            Id = id,
            Index = index,
            CollectionType = CollectionType.Collection,
            Collection = collection,
            CollectionId = collection.Id,
            StartTime = start,
            PlaybackOrder = PlaybackOrder.Chronological
        };

    private static bool HasGapLongerThan(
        List<PlayoutItem> items,
        DateTimeOffset start,
        DateTimeOffset finish,
        TimeSpan threshold)
    {
        DateTimeOffset cursor = start;
        foreach (PlayoutItem item in items.OrderBy(i => i.StartOffset))
        {
            if (item.FinishOffset <= start)
            {
                continue;
            }

            if (item.StartOffset - cursor > threshold)
            {
                return true;
            }

            if (item.FinishOffset > cursor)
            {
                cursor = item.FinishOffset;
            }
        }

        return finish - cursor > threshold;
    }

    private static string GapReport(List<PlayoutItem> items, DateTimeOffset start, DateTimeOffset finish)
    {
        DateTimeOffset cursor = start;
        var gaps = new List<string>();
        foreach (PlayoutItem item in items.OrderBy(i => i.StartOffset))
        {
            if (item.FinishOffset <= start)
            {
                continue;
            }

            if (item.StartOffset - cursor > TimeSpan.FromMinutes(5))
            {
                gaps.Add($"{cursor:ddd HH:mm} -> {item.StartOffset:ddd HH:mm}");
            }

            if (item.FinishOffset > cursor)
            {
                cursor = item.FinishOffset;
            }
        }

        if (finish - cursor > TimeSpan.FromMinutes(5))
        {
            gaps.Add($"{cursor:ddd HH:mm} -> {finish:ddd HH:mm}");
        }

        return gaps.Count == 0 ? "no gaps" : "gaps: " + string.Join(", ", gaps);
    }

    private static DateTimeOffset Local(int year, int month, int day, int hour, int minute, int second)
    {
        var unspecified = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, TimeZoneInfo.Local.GetUtcOffset(unspecified));
    }
}
