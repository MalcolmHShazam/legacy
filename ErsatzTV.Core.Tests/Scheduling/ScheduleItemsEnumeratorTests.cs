using ErsatzTV.Core.Domain;
using ErsatzTV.Core.Scheduling;
using NUnit.Framework;
using Shouldly;

namespace ErsatzTV.Core.Tests.Scheduling;

[TestFixture]
public class ScheduleItemsEnumeratorTests
{
    [Test]
    public void Ordered_Enumerator_Should_Not_Mutate_Shared_Index_From_A_Longer_Schedule()
    {
        List<ProgramScheduleItem> weekdayItems = Items(4);
        var saved = new CollectionEnumeratorState { Seed = 17, Index = 4, Started = true };

        var enumerator = new OrderedScheduleItemsEnumerator(weekdayItems, saved);

        saved.Index.ShouldBe(4);
        saved.Seed.ShouldBe(17);
        enumerator.Current.Index.ShouldBe(0);
        enumerator.State.Index.ShouldBe(0);
    }

    [Test]
    public void Ordered_Enumerator_Should_Still_Wrap_When_The_Same_Schedule_Shrinks()
    {
        List<ProgramScheduleItem> items = Items(4);
        var saved = new CollectionEnumeratorState { Seed = 17, Index = 4, Started = true };

        var enumerator = new OrderedScheduleItemsEnumerator(items, saved);
        enumerator.MoveNext();

        enumerator.State.Index.ShouldBe(1);
        enumerator.Current.Index.ShouldBe(1);
    }

    [Test]
    public void Shuffled_Enumerator_Should_Not_Mutate_Shared_Index_From_A_Longer_Schedule()
    {
        List<ProgramScheduleItem> weekdayItems = Items(4);
        var saved = new CollectionEnumeratorState { Seed = 17, Index = 4, Started = true };

        var enumerator = new ShuffledScheduleItemsEnumerator(weekdayItems, saved);

        saved.Index.ShouldBe(4);
        saved.Seed.ShouldBe(17);
        enumerator.State.Index.ShouldBe(0);
    }

    private static List<ProgramScheduleItem> Items(int count) =>
        Enumerable.Range(0, count)
            .Select(i => (ProgramScheduleItem)new ProgramScheduleItemFlood
            {
                Id = i + 1,
                Index = i,
                CollectionType = CollectionType.Collection,
                CollectionId = 1
            })
            .ToList();
}
