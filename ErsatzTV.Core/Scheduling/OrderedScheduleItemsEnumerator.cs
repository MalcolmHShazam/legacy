using ErsatzTV.Core.Domain;
using ErsatzTV.Core.Interfaces.Scheduling;

namespace ErsatzTV.Core.Scheduling;

public class OrderedScheduleItemsEnumerator : IScheduleItemsEnumerator
{
    private readonly List<ProgramScheduleItem> _sortedScheduleItems;

    public OrderedScheduleItemsEnumerator(
        IEnumerable<ProgramScheduleItem> scheduleItems,
        CollectionEnumeratorState state)
    {
        _sortedScheduleItems = scheduleItems.OrderBy(i => i.Index).ToList();

        // Clamp a local copy only. The incoming state is shared across alternate
        // schedules; a shorter schedule must not rewrite an index saved for another.
        int index = state.Index;
        int seed = state.Seed;
        if (index >= _sortedScheduleItems.Count)
        {
            index = 0;
            seed = 0;
        }

        State = new CollectionEnumeratorState { Seed = seed, Started = state.Started };

        while (State.Index < index)
        {
            MoveNext();
        }
    }

    public CollectionEnumeratorState State { get; }

    public ProgramScheduleItem Current => _sortedScheduleItems[State.Index];

    public void MoveNext()
    {
        State.Index = (State.Index + 1) % _sortedScheduleItems.Count;
        State.Started = true;
    }

    public ProgramScheduleItem Peek(int offset) =>
        _sortedScheduleItems[(State.Index + offset) % _sortedScheduleItems.Count];
}
