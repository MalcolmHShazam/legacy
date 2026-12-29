using ErsatzTV.Core.Domain;
using ErsatzTV.Core.Domain.Filler;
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

[TestFixture]
public class ClassicGapFillTests : PlayoutBuilderTestBase
{
    [Test]
    public async Task Fixed_Start_Wait_Should_Be_Filled_With_Schedule_Content()
    {
        (PlayoutBuilder builder, Playout playout, PlayoutReferenceData referenceData) = StrictMorningFlood();
        DateTimeOffset start = LocalMidnight();
        DateTimeOffset finish = start.AddHours(12);

        Either<BaseError, PlayoutBuildResult> result = await builder.Build(
            playout,
            referenceData,
            PlayoutBuildResult.Empty,
            PlayoutBuildMode.Reset,
            start,
            finish,
            CancellationToken);

        result.IsRight.ShouldBeTrue();
        List<PlayoutItem> items = result.RightToSeq().Head().AddedItems.OrderBy(i => i.StartOffset).ToList();

        items.ShouldNotBeEmpty();
        items[0].StartOffset.ShouldBe(start);
        HasGapLongerThan(items, start, finish, TimeSpan.FromMinutes(5)).ShouldBeFalse();
        items.Where(i => i.StartOffset < start.AddHours(7)).ShouldAllBe(i => i.FillerKind == FillerKind.None);
        items.Any(i => i.StartOffset == start.AddHours(7)).ShouldBeTrue();
        items.Last().FinishOffset.ShouldBeGreaterThanOrEqualTo(finish);
    }

    [Test]
    public async Task Dynamic_Flood_Schedule_Should_Stay_Unchanged()
    {
        var collection = CollectionOf(1, 101, TimeSpan.FromHours(1), 12);
        (PlayoutBuilder builder, Playout playout, PlayoutReferenceData referenceData) = FloodOnly(collection);
        DateTimeOffset start = LocalMidnight();
        DateTimeOffset finish = start.AddHours(6);

        Either<BaseError, PlayoutBuildResult> result = await builder.Build(
            playout,
            referenceData,
            PlayoutBuildResult.Empty,
            PlayoutBuildMode.Reset,
            start,
            finish,
            CancellationToken);

        result.IsRight.ShouldBeTrue();
        List<PlayoutItem> items = result.RightToSeq().Head().AddedItems;

        items.Count.ShouldBe(6);
        items.Select(i => i.MediaItemId).ToList().ShouldBe([101, 102, 103, 104, 105, 106]);
        for (var i = 0; i < items.Count; i++)
        {
            items[i].StartOffset.ShouldBe(start.AddHours(i));
            items[i].FinishOffset.ShouldBe(start.AddHours(i + 1));
            items[i].FillerKind.ShouldBe(FillerKind.None);
        }
    }

    [Test]
    public async Task Opt_Out_Should_Leave_The_Fixed_Start_Gap()
    {
        (PlayoutBuilder builder, Playout playout, PlayoutReferenceData referenceData) = StrictMorningFlood(
            fillGaps: false);
        DateTimeOffset start = LocalMidnight();
        DateTimeOffset finish = start.AddHours(12);

        Either<BaseError, PlayoutBuildResult> result = await builder.Build(
            playout,
            referenceData,
            PlayoutBuildResult.Empty,
            PlayoutBuildMode.Reset,
            start,
            finish,
            CancellationToken);

        result.IsRight.ShouldBeTrue();
        List<PlayoutItem> items = result.RightToSeq().Head().AddedItems.OrderBy(i => i.StartOffset).ToList();

        items.ShouldNotBeEmpty();
        items[0].StartOffset.ShouldBe(start.AddHours(7));
        HasGapLongerThan(items, start, finish, TimeSpan.FromMinutes(5)).ShouldBeTrue();
    }

    [Test]
    public async Task Gap_Fill_Should_Stop_At_The_Next_Fixed_Start()
    {
        (PlayoutBuilder builder, Playout playout, PlayoutReferenceData referenceData) = StrictMorningFlood();
        DateTimeOffset start = LocalMidnight();
        DateTimeOffset morning = start.AddHours(7);

        Either<BaseError, PlayoutBuildResult> result = await builder.Build(
            playout,
            referenceData,
            PlayoutBuildResult.Empty,
            PlayoutBuildMode.Reset,
            start,
            start.AddHours(12),
            CancellationToken);

        result.IsRight.ShouldBeTrue();
        List<PlayoutItem> items = result.RightToSeq().Head().AddedItems.OrderBy(i => i.StartOffset).ToList();

        items.Where(i => i.FinishOffset <= morning).ShouldNotBeEmpty();
        items.Where(i => i.StartOffset < morning).ShouldAllBe(i => i.FinishOffset <= morning);
        items.First(i => i.StartOffset >= morning).StartOffset.ShouldBe(morning);
    }

    [Test]
    public async Task Gap_Fill_Should_Advance_The_Collection_Enumerator()
    {
        (PlayoutBuilder builder, Playout playout, PlayoutReferenceData referenceData) = StrictMorningFlood();
        DateTimeOffset start = LocalMidnight();
        DateTimeOffset morning = start.AddHours(7);

        Either<BaseError, PlayoutBuildResult> result = await builder.Build(
            playout,
            referenceData,
            PlayoutBuildResult.Empty,
            PlayoutBuildMode.Reset,
            start,
            start.AddHours(12),
            CancellationToken);

        result.IsRight.ShouldBeTrue();
        List<PlayoutItem> items = result.RightToSeq().Head().AddedItems.OrderBy(i => i.StartOffset).ToList();

        List<int> filledIds = items.Where(i => i.StartOffset < morning).Select(i => i.MediaItemId).ToList();
        int morningId = items.First(i => i.StartOffset == morning).MediaItemId;

        filledIds.ShouldNotBeEmpty();
        filledIds.ShouldNotContain(morningId);
        filledIds.Distinct().Count().ShouldBe(filledIds.Count);
    }

    [Test]
    public async Task Duration_Tail_Without_Filler_Should_Be_Filled()
    {
        var collection = CollectionOf(1, 201, TimeSpan.FromMinutes(45), 8);
        var schedule = new ProgramSchedule
        {
            Id = 10,
            Name = "Duration",
            FixedStartTimeBehavior = FixedStartTimeBehavior.Flexible,
            Items =
            [
                new ProgramScheduleItemDuration
                {
                    Id = 1,
                    Index = 1,
                    CollectionType = CollectionType.Collection,
                    Collection = collection,
                    CollectionId = collection.Id,
                    StartTime = null,
                    PlayoutDuration = TimeSpan.FromHours(2),
                    PlaybackOrder = PlaybackOrder.Chronological,
                    TailMode = TailMode.Filler
                }
            ]
        };
        schedule.Items[0].ProgramSchedule = schedule;

        (PlayoutBuilder builder, Playout playout, PlayoutReferenceData referenceData) = BuildData(
            schedule,
            collection);

        DateTimeOffset start = LocalMidnight();
        DateTimeOffset finish = start.AddHours(2);

        Either<BaseError, PlayoutBuildResult> result = await builder.Build(
            playout,
            referenceData,
            PlayoutBuildResult.Empty,
            PlayoutBuildMode.Reset,
            start,
            finish,
            CancellationToken);

        result.IsRight.ShouldBeTrue();
        List<PlayoutItem> items = result.RightToSeq().Head().AddedItems.OrderBy(i => i.StartOffset).ToList();

        items[0].StartOffset.ShouldBe(start);
        HasGapLongerThan(items, start, finish, TimeSpan.FromMinutes(5)).ShouldBeFalse();
        items.Last().FinishOffset.ShouldBeGreaterThanOrEqualTo(finish);
    }

    private (PlayoutBuilder, Playout, PlayoutReferenceData) StrictMorningFlood(bool fillGaps = true)
    {
        var collection = CollectionOf(1, 101, TimeSpan.FromMinutes(30), 48);
        var schedule = new ProgramSchedule
        {
            Id = 10,
            Name = "Morning Flood",
            FixedStartTimeBehavior = FixedStartTimeBehavior.Strict,
            Items =
            [
                new ProgramScheduleItemFlood
                {
                    Id = 1,
                    Index = 1,
                    CollectionType = CollectionType.Collection,
                    Collection = collection,
                    CollectionId = collection.Id,
                    StartTime = TimeSpan.FromHours(7),
                    PlaybackOrder = PlaybackOrder.Chronological
                }
            ]
        };
        schedule.Items[0].ProgramSchedule = schedule;
        return BuildData(schedule, collection, fillGaps);
    }

    private (PlayoutBuilder, Playout, PlayoutReferenceData) FloodOnly(Collection collection)
    {
        var schedule = new ProgramSchedule
        {
            Id = 11,
            Name = "All Day Flood",
            Items =
            [
                new ProgramScheduleItemFlood
                {
                    Id = 1,
                    Index = 1,
                    CollectionType = CollectionType.Collection,
                    Collection = collection,
                    CollectionId = collection.Id,
                    StartTime = null,
                    PlaybackOrder = PlaybackOrder.Chronological
                }
            ]
        };
        schedule.Items[0].ProgramSchedule = schedule;
        return BuildData(schedule, collection);
    }

    private (PlayoutBuilder, Playout, PlayoutReferenceData) BuildData(
        ProgramSchedule schedule,
        Collection collection,
        bool fillGaps = true)
    {
        var collectionRepo = new FakeMediaCollectionRepository(
            Map((collection.Id, collection.MediaItems.ToList())));

        IConfigElementRepository configRepo = Substitute.For<IConfigElementRepository>();
        configRepo
            .GetValue<bool>(
                Arg.Is<ConfigElementKey>(k => k.Key == ConfigElementKey.PlayoutFillClassicGaps.Key),
                Arg.Any<CancellationToken>())
            .Returns(Some(fillGaps));

        var builder = new PlayoutBuilder(
            configRepo,
            collectionRepo,
            new FakeTelevisionRepository(),
            Substitute.For<IArtistRepository>(),
            Substitute.For<IMultiEpisodeShuffleCollectionEnumeratorFactory>(),
            new MockFileSystem(),
            Substitute.For<IRerunHelper>(),
            Logger);

        var playout = new Playout
        {
            Id = 1,
            ScheduleKind = PlayoutScheduleKind.Classic,
            ProgramSchedule = schedule,
            Channel = new Channel(Guid.Empty) { Id = 1, Name = "Gap Fill" },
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

    private static Collection CollectionOf(int id, int mediaBase, TimeSpan duration, int count) =>
        new()
        {
            Id = id,
            Name = $"Collection {id}",
            MediaItems = Enumerable.Range(0, count)
                .Map(i => (MediaItem)TestMovie(
                    mediaBase + i,
                    duration,
                    new DateTime(2000, 1, 1).AddDays(i)))
                .ToList()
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

    private static DateTimeOffset LocalMidnight()
    {
        var unspecified = new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, TimeZoneInfo.Local.GetUtcOffset(unspecified));
    }
}
