using System.Text.Json;
using System.Text.Json.Serialization;
using ErsatzTV.Core.Domain;
using ErsatzTV.Core.Domain.Filler;
using ErsatzTV.Core.Extensions;
using ErsatzTV.Core.Interfaces.Repositories;
using ErsatzTV.Core.Interfaces.Scheduling;
using LanguageExt.UnsafeValueAccess;
using Microsoft.Extensions.Logging;

namespace ErsatzTV.Core.Scheduling;

/// <summary>
/// Safety net for classic playouts: when the builder leaves a hole longer than
/// <see cref="MinimumGap"/>, fill it with real schedule content so the channel
/// never streams an offline slate over an empty guide window.
/// </summary>
internal static class ClassicPlayoutGapFill
{
    public static readonly TimeSpan MinimumGap = TimeSpan.FromMinutes(5);

    public const string EnvironmentVariable = "ETV_FILL_CLASSIC_GAPS";

    private const int MaxItemsPerGap = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    public static async Task<bool> IsEnabledAsync(
        IConfigElementRepository configElementRepository,
        CancellationToken cancellationToken)
    {
        string env = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(env))
        {
            if (IsFalse(env))
            {
                return false;
            }

            if (IsTrue(env))
            {
                return true;
            }
        }

        Option<bool> configured = await configElementRepository.GetValue<bool>(
            ConfigElementKey.PlayoutFillClassicGaps,
            cancellationToken);
        return configured.IfNone(true);
    }

    public static DateTimeOffset CoverageStart(
        PlayoutBuildResult result,
        DateTimeOffset playoutStart,
        DateTimeOffset currentTime,
        IEnumerable<PlayoutItem> existingItems)
    {
        if (result.ClearItems)
        {
            return result.AddedItems.Count > 0
                ? result.AddedItems.Max(i => i.FinishOffset)
                : playoutStart;
        }

        // Continue must not rewrite time already covered by items that stay in the
        // database. When the anchor jumped ahead of the last saved finish, start
        // from that finish so the hole can be filled all the way to the anchor.
        List<PlayoutItem> kept =
        [
            ..existingItems.Where(i => !result.ItemsToRemove.Contains(i.Id)),
            ..result.AddedItems
        ];

        // An item that starts at the anchor does not cover a hole before the anchor.
        if (kept.Any(i => i.StartOffset < currentTime && i.FinishOffset > currentTime))
        {
            return currentTime;
        }

        Option<DateTimeOffset> lastFinish = kept
            .Where(i => i.StartOffset < currentTime && i.FinishOffset <= currentTime)
            .Map(i => i.FinishOffset)
            .OrderByDescending(f => f)
            .HeadOrNone();

        foreach (DateTimeOffset finish in lastFinish)
        {
            if (currentTime - finish > MinimumGap)
            {
                return finish;
            }
        }

        return currentTime;
    }

    public static List<(DateTimeOffset Start, DateTimeOffset Finish)> FindInteriorGaps(
        IEnumerable<PlayoutItem> existingItems,
        IEnumerable<PlayoutItem> addedItems,
        IReadOnlySet<int> itemsToRemove,
        DateTimeOffset now,
        DateTimeOffset anchor)
    {
        List<PlayoutItem> kept = existingItems
            .Where(i => !itemsToRemove.Contains(i.Id))
            .Concat(addedItems)
            .Where(i => i.FinishOffset > now && i.StartOffset < anchor)
            .OrderBy(i => i.StartOffset)
            .ThenBy(i => i.FinishOffset)
            .ToList();

        var gaps = new List<(DateTimeOffset Start, DateTimeOffset Finish)>();
        DateTimeOffset cursor = now;

        foreach (PlayoutItem item in kept)
        {
            // Never rewrite an item that has already started, including one covering now.
            if (item.StartOffset <= now)
            {
                if (item.FinishOffset > cursor)
                {
                    cursor = item.FinishOffset;
                }

                continue;
            }

            DateTimeOffset gapFinish = item.StartOffset < anchor ? item.StartOffset : anchor;
            if (gapFinish - cursor > MinimumGap)
            {
                gaps.Add((cursor, gapFinish));
            }

            if (item.FinishOffset > cursor)
            {
                cursor = item.FinishOffset;
            }
        }

        if (anchor - cursor > MinimumGap)
        {
            gaps.Add((cursor, anchor));
        }

        return gaps;
    }

    public static ProgramSchedule ScheduleForGap(
        ProgramSchedule primary,
        IEnumerable<ProgramScheduleAlternate> alternates,
        DateTimeOffset gapStart) =>
        AlternateScheduleSelector
            .GetScheduleForDate(alternates, gapStart.ToLocalTime())
            .Match(s => s.ProgramSchedule, primary);

    public static ProgramScheduleItem ItemMatchingGapStart(
        ProgramSchedule schedule,
        DateTimeOffset gapStart)
    {
        List<ProgramScheduleItem> ordered = schedule.Items.OrderBy(i => i.Index).ToList();
        TimeSpan timeOfDay = gapStart.ToLocalTime().TimeOfDay;
        return ordered
                   .Where(i => i.StartTime.HasValue && i.StartTime.Value <= timeOfDay)
                   .OrderByDescending(i => i.StartTime)
                   .FirstOrDefault()
               ?? ordered.FirstOrDefault();
    }

    public static List<PlayoutItem> FillWithSchedule(
        int playoutId,
        Dictionary<CollectionKey, IMediaCollectionEnumerator> collectionEnumerators,
        ProgramSchedule schedule,
        DateTimeOffset gapStart,
        DateTimeOffset gapFinish,
        int nextGuideGroup,
        ILogger logger)
    {
        var items = new List<PlayoutItem>();
        if (gapFinish - gapStart <= MinimumGap || schedule?.Items is null || schedule.Items.Count == 0)
        {
            return items;
        }

        List<ProgramScheduleItem> ordered = schedule.Items.OrderBy(i => i.Index).ToList();
        ProgramScheduleItem startItem = ItemMatchingGapStart(schedule, gapStart);
        int startIndex = Math.Max(0, ordered.FindIndex(i => i.Id == startItem.Id));
        DateTimeOffset currentTime = gapStart;
        int guideGroup = nextGuideGroup;

        for (int i = startIndex; i < ordered.Count && currentTime < gapFinish; i++)
        {
            ProgramScheduleItem scheduleItem = ordered[i];
            DateTimeOffset blockFinish = NextBlockFinish(ordered, i, currentTime, gapFinish);
            if (blockFinish - currentTime <= TimeSpan.Zero)
            {
                continue;
            }

            CollectionKey key = CollectionKey.ForScheduleItem(scheduleItem);
            if (!collectionEnumerators.TryGetValue(key, out IMediaCollectionEnumerator enumerator) ||
                enumerator.Current.IsNone)
            {
                continue;
            }

            logger.LogInformation(
                "Filling classic playout gap from {GapStart} to {GapFinish} with {ScheduleItem}",
                currentTime,
                blockFinish,
                scheduleItem.Index);

            int scheduled = 0;
            while (enumerator.Current.IsSome && currentTime < blockFinish && scheduled < MaxItemsPerGap)
            {
                MediaItem mediaItem = enumerator.Current.ValueUnsafe();
                TimeSpan itemDuration = mediaItem.GetDurationForPlayout();
                if (itemDuration <= TimeSpan.Zero)
                {
                    enumerator.MoveNext(currentTime);
                    scheduled++;
                    continue;
                }

                TimeSpan remaining = blockFinish - currentTime;
                TimeSpan playDuration = itemDuration < remaining ? itemDuration : remaining;
                TimeSpan inPoint = InPointForMediaItem(mediaItem);

                items.Add(
                    new PlayoutItem
                    {
                        PlayoutId = playoutId,
                        MediaItemId = IdForMediaItem(mediaItem),
                        Start = currentTime.UtcDateTime,
                        Finish = currentTime.Add(playDuration).UtcDateTime,
                        InPoint = inPoint,
                        OutPoint = inPoint + playDuration,
                        GuideGroup = guideGroup++,
                        FillerKind = scheduleItem.GuideMode == GuideMode.Filler ||
                                     enumerator.CurrentIncludeInProgramGuide == false
                            ? FillerKind.GuideMode
                            : FillerKind.None,
                        CustomTitle = scheduleItem.CustomTitle,
                        PreferredAudioLanguageCode = scheduleItem.PreferredAudioLanguageCode,
                        PreferredAudioTitle = scheduleItem.PreferredAudioTitle,
                        PreferredSubtitleLanguageCode = scheduleItem.PreferredSubtitleLanguageCode,
                        SubtitleMode = scheduleItem.SubtitleMode,
                        ChapterTitle = ChapterTitleForMediaItem(mediaItem),
                        PlayoutItemWatermarks = [],
                        PlayoutItemGraphicsElements = [],
                        SchedulingContext = JsonSerializer.Serialize(
                            new ClassicSchedulingContext(
                                "GapFill",
                                scheduleItem.ProgramScheduleId,
                                scheduleItem.Id,
                                null,
                                enumerator.SchedulingContextName,
                                enumerator.State.Seed,
                                enumerator.State.Index),
                            JsonOptions)
                    });

                currentTime = currentTime.Add(playDuration);
                enumerator.MoveNext(currentTime);
                scheduled++;
            }
        }

        return items;
    }

    private static DateTimeOffset NextBlockFinish(
        List<ProgramScheduleItem> ordered,
        int index,
        DateTimeOffset currentTime,
        DateTimeOffset gapFinish)
    {
        DateTime localDate = currentTime.ToLocalTime().Date;
        for (int i = index + 1; i < ordered.Count; i++)
        {
            if (!ordered[i].StartTime.HasValue)
            {
                continue;
            }

            DateTime nextLocal = localDate.Add(ordered[i].StartTime.Value);
            var nextStart = new DateTimeOffset(nextLocal, TimeZoneInfo.Local.GetUtcOffset(nextLocal));
            if (nextStart > currentTime)
            {
                return nextStart < gapFinish ? nextStart : gapFinish;
            }
        }

        return gapFinish;
    }

    public static Tuple<PlayoutBuilderState, List<PlayoutItem>> Fill(
        PlayoutBuilderState state,
        Dictionary<CollectionKey, IMediaCollectionEnumerator> collectionEnumerators,
        ProgramSchedule activeSchedule,
        ProgramScheduleItem preferredItem,
        DateTimeOffset gapStart,
        DateTimeOffset gapFinish,
        ILogger logger)
    {
        var items = new List<PlayoutItem>();
        if (gapFinish - gapStart <= MinimumGap)
        {
            return Tuple(state, items);
        }

        Option<FillSource> maybeSource = SelectSource(
            collectionEnumerators,
            activeSchedule,
            preferredItem);
        if (maybeSource.IsNone)
        {
            logger.LogWarning(
                "Unable to fill classic playout gap from {GapStart} to {GapFinish}; no schedule content was available",
                gapStart,
                gapFinish);
            return Tuple(state, items);
        }

        FillSource source = maybeSource.ValueUnsafe();
        DateTimeOffset currentTime = gapStart;
        PlayoutBuilderState nextState = state;
        var scheduled = 0;

        logger.LogInformation(
            "Filling classic playout gap from {GapStart} to {GapFinish} with {ScheduleItem}",
            gapStart,
            gapFinish,
            source.ScheduleItem.Index);

        while (source.Enumerator.Current.IsSome && currentTime < gapFinish && scheduled < MaxItemsPerGap)
        {
            MediaItem mediaItem = source.Enumerator.Current.ValueUnsafe();
            TimeSpan itemDuration = mediaItem.GetDurationForPlayout();
            if (itemDuration <= TimeSpan.Zero)
            {
                source.Enumerator.MoveNext(currentTime);
                scheduled++;
                continue;
            }

            TimeSpan remaining = gapFinish - currentTime;
            TimeSpan playDuration = itemDuration < remaining ? itemDuration : remaining;
            TimeSpan inPoint = InPointForMediaItem(mediaItem);

            var playoutItem = new PlayoutItem
            {
                PlayoutId = state.PlayoutId,
                MediaItemId = IdForMediaItem(mediaItem),
                Start = currentTime.UtcDateTime,
                Finish = currentTime.Add(playDuration).UtcDateTime,
                InPoint = inPoint,
                OutPoint = inPoint + playDuration,
                GuideGroup = nextState.NextGuideGroup,
                FillerKind = source.ScheduleItem.GuideMode == GuideMode.Filler ||
                             source.Enumerator.CurrentIncludeInProgramGuide == false
                    ? FillerKind.GuideMode
                    : FillerKind.None,
                CustomTitle = source.ScheduleItem.CustomTitle,
                PreferredAudioLanguageCode = source.ScheduleItem.PreferredAudioLanguageCode,
                PreferredAudioTitle = source.ScheduleItem.PreferredAudioTitle,
                PreferredSubtitleLanguageCode = source.ScheduleItem.PreferredSubtitleLanguageCode,
                SubtitleMode = source.ScheduleItem.SubtitleMode,
                ChapterTitle = ChapterTitleForMediaItem(mediaItem),
                PlayoutItemWatermarks = [],
                PlayoutItemGraphicsElements = [],
                SchedulingContext = JsonSerializer.Serialize(
                    new ClassicSchedulingContext(
                        "GapFill",
                        source.ScheduleItem.ProgramScheduleId,
                        source.ScheduleItem.Id,
                        null,
                        source.Enumerator.SchedulingContextName,
                        source.Enumerator.State.Seed,
                        source.Enumerator.State.Index),
                    JsonOptions)
            };

            foreach (ProgramScheduleItemWatermark watermark in source.ScheduleItem.ProgramScheduleItemWatermarks ?? [])
            {
                playoutItem.PlayoutItemWatermarks.Add(
                    new PlayoutItemWatermark
                    {
                        PlayoutItem = playoutItem,
                        WatermarkId = watermark.WatermarkId
                    });
            }

            foreach (ProgramScheduleItemGraphicsElement graphicsElement in
                     source.ScheduleItem.ProgramScheduleItemGraphicsElements ?? [])
            {
                playoutItem.PlayoutItemGraphicsElements.Add(
                    new PlayoutItemGraphicsElement
                    {
                        PlayoutItem = playoutItem,
                        GraphicsElementId = graphicsElement.GraphicsElementId
                    });
            }

            items.Add(playoutItem);
            currentTime = playoutItem.FinishOffset;
            nextState = nextState with { NextGuideGroup = nextState.IncrementGuideGroup };
            source.Enumerator.MoveNext(playoutItem.StartOffset);
            scheduled++;
        }

        currentTime = FillRemainderWithFallback(
            state,
            collectionEnumerators,
            source.ScheduleItem,
            items,
            currentTime,
            gapFinish,
            nextState);

        return Tuple(nextState with { CurrentTime = state.CurrentTime }, items);
    }

    private static DateTimeOffset FillRemainderWithFallback(
        PlayoutBuilderState state,
        Dictionary<CollectionKey, IMediaCollectionEnumerator> collectionEnumerators,
        ProgramScheduleItem scheduleItem,
        List<PlayoutItem> items,
        DateTimeOffset currentTime,
        DateTimeOffset gapFinish,
        PlayoutBuilderState nextState)
    {
        if (currentTime >= gapFinish || scheduleItem.FallbackFiller is null)
        {
            return currentTime;
        }

        CollectionKey fillerKey = CollectionKey.ForFillerPreset(scheduleItem.FallbackFiller);
        if (!collectionEnumerators.TryGetValue(fillerKey, out IMediaCollectionEnumerator enumerator))
        {
            return currentTime;
        }

        while (enumerator.Current.IsSome && currentTime < gapFinish)
        {
            MediaItem mediaItem = enumerator.Current.ValueUnsafe();
            TimeSpan itemDuration = mediaItem.GetDurationForPlayout();
            if (itemDuration <= TimeSpan.Zero)
            {
                break;
            }

            TimeSpan remaining = gapFinish - currentTime;
            TimeSpan playDuration = itemDuration < remaining ? itemDuration : remaining;
            TimeSpan inPoint = InPointForMediaItem(mediaItem);

            var playoutItem = new PlayoutItem
            {
                PlayoutId = state.PlayoutId,
                MediaItemId = IdForMediaItem(mediaItem),
                Start = currentTime.UtcDateTime,
                Finish = currentTime.Add(playDuration).UtcDateTime,
                InPoint = inPoint,
                OutPoint = inPoint + playDuration,
                GuideGroup = nextState.NextGuideGroup,
                FillerKind = FillerKind.Fallback,
                DisableWatermarks = !scheduleItem.FallbackFiller.AllowWatermarks,
                ChapterTitle = ChapterTitleForMediaItem(mediaItem),
                SchedulingContext = JsonSerializer.Serialize(
                    new ClassicSchedulingContext(
                        "GapFill",
                        scheduleItem.ProgramScheduleId,
                        scheduleItem.Id,
                        scheduleItem.FallbackFillerId,
                        enumerator.SchedulingContextName,
                        enumerator.State.Seed,
                        enumerator.State.Index),
                    JsonOptions)
            };

            items.Add(playoutItem);
            currentTime = playoutItem.FinishOffset;
            enumerator.MoveNext(playoutItem.StartOffset);
        }

        return currentTime;
    }

    private static Option<FillSource> SelectSource(
        Dictionary<CollectionKey, IMediaCollectionEnumerator> collectionEnumerators,
        ProgramSchedule activeSchedule,
        ProgramScheduleItem preferredItem)
    {
        foreach (FillSource preferred in SourceForItem(collectionEnumerators, preferredItem))
        {
            return preferred;
        }

        foreach (ProgramScheduleItem floodOrShuffle in activeSchedule.Items
                     .OrderBy(i => i.Index)
                     .Where(IsFloodOrShuffle))
        {
            foreach (FillSource source in SourceForItem(collectionEnumerators, floodOrShuffle))
            {
                return source;
            }
        }

        foreach (ProgramScheduleItem scheduleItem in activeSchedule.Items.OrderBy(i => i.Index))
        {
            foreach (FillSource source in SourceForItem(collectionEnumerators, scheduleItem))
            {
                return source;
            }
        }

        foreach ((CollectionKey _, IMediaCollectionEnumerator enumerator) in collectionEnumerators)
        {
            if (enumerator.Current.IsSome)
            {
                ProgramScheduleItem fallbackItem = preferredItem ?? activeSchedule.Items.OrderBy(i => i.Index).FirstOrDefault();
                if (fallbackItem is not null)
                {
                    return new FillSource(fallbackItem, enumerator);
                }
            }
        }

        return None;
    }

    private static Option<FillSource> SourceForItem(
        Dictionary<CollectionKey, IMediaCollectionEnumerator> collectionEnumerators,
        ProgramScheduleItem scheduleItem)
    {
        if (scheduleItem is null)
        {
            return None;
        }

        CollectionKey key = CollectionKey.ForScheduleItem(scheduleItem);
        if (collectionEnumerators.TryGetValue(key, out IMediaCollectionEnumerator enumerator) &&
            enumerator.Current.IsSome)
        {
            return new FillSource(scheduleItem, enumerator);
        }

        return None;
    }

    private static bool IsFloodOrShuffle(ProgramScheduleItem item) =>
        item is ProgramScheduleItemFlood ||
        item.PlaybackOrder is PlaybackOrder.Shuffle or PlaybackOrder.ShuffleInOrder or PlaybackOrder.Random;

    private static bool IsFalse(string value) =>
        value.Equals("0", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("false", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("off", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("no", StringComparison.OrdinalIgnoreCase);

    private static bool IsTrue(string value) =>
        value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("on", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("yes", StringComparison.OrdinalIgnoreCase);

    private static TimeSpan InPointForMediaItem(MediaItem mediaItem) =>
        mediaItem switch
        {
            ChapterMediaItem c => c.MediaVersion.InPoint,
            _ => TimeSpan.Zero
        };

    private static int IdForMediaItem(MediaItem mediaItem) =>
        mediaItem switch
        {
            ChapterMediaItem c => c.MediaItemId,
            _ => mediaItem.Id
        };

    private static string ChapterTitleForMediaItem(MediaItem mediaItem) =>
        mediaItem switch
        {
            ChapterMediaItem c => c.MediaVersion.Title,
            _ => null
        };

    private sealed record FillSource(ProgramScheduleItem ScheduleItem, IMediaCollectionEnumerator Enumerator);
}
