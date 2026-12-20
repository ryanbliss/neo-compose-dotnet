// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using UnityEngine;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        // Both schedules use the host clock. No queue or timer exists until a
        // change actually has to wait.
        internal abstract class Deadline : IComparable<Deadline>
        {
            internal readonly NeoEffectKind kind;
            internal readonly double interval;
            internal readonly bool usesFrames;
            internal double deadline;
            internal long order;
            internal int index;

            protected Deadline(NeoEffectKind kind, float? seconds, float? milliseconds, int? frames)
            {
                this.kind = kind;
                double time = seconds ?? (milliseconds ?? 0) / 1000d;
                usesFrames = time == 0;
                interval = usesFrames ? Math.Max(1, frames ?? 0) : time;
            }

            public int CompareTo(Deadline other)
            {
                int comparison = deadline.CompareTo(other.deadline);
                return comparison != 0 ? comparison : order.CompareTo(other.order);
            }

            internal abstract void Release(NeoClient client);
        }

        private sealed class EffectSchedule : Deadline
        {
            internal readonly EffectState state;
            internal bool initialized;
            internal bool pending;
            internal bool suspended;
            internal bool disconnected;
            internal bool flush;

            internal EffectSchedule(EffectState state, NSFunctionMember? member = null)
                : base(member?.Effect ?? NeoEffectKind.Auto, member?.effectSeconds, member?.effectMilliseconds, member?.effectFrames)
            {
                this.state = state;
            }

            internal override void Release(NeoClient client) => client.Enqueue(state);
        }

        private sealed class TimedGetterEntry : GetterMemoEntry
        {
            internal readonly GetterSchedule timer;

            internal TimedGetterEntry(NSPropertyMember member)
            {
                timer = new GetterSchedule(this, member);
                debounce = member.memo == NeoEffectKind.Debounce;
            }
        }

        internal sealed class GetterSchedule : Deadline
        {
            internal readonly GetterMemoEntry entry;

            internal GetterSchedule(GetterMemoEntry entry, NSPropertyMember member)
                : base(member.memo!.Value, member.effectSeconds, member.effectMilliseconds, member.effectFrames)
            {
                this.entry = entry;
            }

            internal override void Release(NeoClient client)
            {
                if (kind == NeoEffectKind.Throttle)
                    deadline = client.Now(this) + interval;
                client.PublishGetterChange(entry);
            }
        }

        // View watchers need the last published value. A timed reader also
        // needs it if an ordinary read replaces its edges before publication.
        private Dictionary<GetterMemoEntry, GetterValueSnapshot>? delayedValues;

        private void PublishGetterChange(GetterMemoEntry entry)
        {
            entry.delayed = false;
            if (entry.dependents is { Count: > 0 })
                PropagateSuspicion(entry, alreadyStale: !entry.abandoned);
            bool queued = HasGetterWatchers && QueueGetterChange(entry.key);
            if (delayedValues != null && delayedValues.Remove(entry, out var before) && queued)
                NoteGetterBaseline(entry.key, before);
        }

        // An indexed min-heap keeps one slot per pending deadline. A
        // debounce slides its existing slot instead of allocating a new node.
        private sealed class DeadlineQueue
        {
            private readonly List<Deadline> items = new();
            private long nextOrder;

            internal int Count => items.Count;
            internal Deadline? Min => items.Count == 0 ? null : items[0];

            internal void Schedule(Deadline item)
            {
                int index = item.index;
                if (item.order == 0)
                {
                    index = items.Count;
                    items.Add(item);
                }
                item.order = ++nextOrder;
                Place(index, item);
            }

            internal void Remove(Deadline item)
            {
                int last = items.Count - 1;
                var tail = items[last];
                items.RemoveAt(last);
                item.order = 0;
                if (item.index != last)
                    Place(item.index, tail);
            }

            private void Place(int index, Deadline item)
            {
                int start = index;
                while (index > 0)
                {
                    int parent = (index - 1) / 2;
                    if (items[parent].CompareTo(item) <= 0)
                        break;
                    Set(index, items[parent]);
                    index = parent;
                }
                if (index == start)
                {
                    while (index < items.Count / 2)
                    {
                        int child = index * 2 + 1;
                        if (child + 1 < items.Count && items[child + 1].CompareTo(items[child]) < 0)
                            child++;
                        if (items[child].CompareTo(item) >= 0)
                            break;
                        Set(index, items[child]);
                        index = child;
                    }
                }
                Set(index, item);
            }

            private void Set(int index, Deadline item)
            {
                items[index] = item;
                item.index = index;
            }
        }

        private DeadlineQueue? frameEffects;
        private DeadlineQueue? timeEffects;
        private bool tickingEffects;
        private double effectSeconds;
        private int effectFrame;

        private double Now(Deadline schedule)
        {
            if (schedule.usesFrames)
                return Application.isPlaying ? Time.frameCount : effectFrame;
            return Application.isPlaying ? Time.unscaledTimeAsDouble : effectSeconds;
        }

        private void ScheduleChange(EffectSchedule schedule)
        {
            if (schedule.disconnected)
                return;
            if (schedule.suspended)
            {
                schedule.pending = true;
                return;
            }
            if (schedule.kind == NeoEffectKind.Auto || !Delay(schedule))
            {
                Enqueue(schedule.state);
                return;
            }
            // Ignore further invalidations until the guaranteed trailing
            // run revives these links. Removing every reader from a shared
            // row one at a time would make a single write quadratic.
            if (!schedule.pending && schedule.kind == NeoEffectKind.Throttle && schedule.state.dependency is { } entry)
                ForgetMemoEntry(entry);
            schedule.pending = true;
        }

        private bool Delay(Deadline schedule)
        {
            double now = Now(schedule);
            if (schedule.kind == NeoEffectKind.Throttle)
            {
                if (schedule.order != 0)
                    return true;
                if (now >= schedule.deadline)
                    return false;
            }
            else
            {
                if (schedule.order != 0 && schedule.deadline == now + schedule.interval)
                    return true;
                schedule.deadline = now + schedule.interval;
            }
            var queue = schedule.usesFrames ? frameEffects ??= new() : timeEffects ??= new();
            queue.Schedule(schedule);
            if (!tickingEffects && Application.isPlaying)
                TickEffects();
            return true;
        }

        // A read may refill any stale getter in this chain. Keep the
        // notification baseline until the source actually publishes.
        private void InvalidateScheduledGetter(GetterSchedule schedule)
        {
            if (schedule.entry.forgotten && !schedule.entry.delayed)
                return;
            if (schedule.entry.sequenceGeneration is { Live: true } group)
            {
                RetireSequenceGeneration(group);
                return;
            }
            Stale(schedule.entry);
            if (!Delay(schedule))
                schedule.Release(this);
        }

        private void Stale(GetterMemoEntry entry, bool indirect = false)
        {
            if (entry.forgotten)
                return;
            if (!entry.delayed && ((indirect && entry.schedule != null) || getterWatchersByRow.ContainsKey(entry.key.rowId)))
                (delayedValues ??= new()).Add(entry, SnapshotGetterValue(entry));
            entry.delayed = true;
            entry.ForgetResult();
            entry.replayedIn = 0;
            entry.suspect = false;
            if (entry.dependents is not { } links)
                return;
            foreach (var (reader, generation) in links)
            {
                if (reader.key.kind == DependentKind.Getter && generation == reader.depGeneration && !reader.abandoned && !reader.forgotten)
                    Stale(reader, indirect: true);
            }
        }

        private static void BeginScheduledRun(EffectSchedule schedule, double now)
        {
            schedule.pending = false;
            schedule.flush = false;
            if (schedule.initialized && schedule.kind == NeoEffectKind.Throttle)
                schedule.deadline = now + schedule.interval;
            schedule.initialized = true;
        }

        private void CancelDeadline(Deadline schedule)
        {
            if (schedule.order == 0)
                return;
            (schedule.usesFrames ? frameEffects : timeEffects)!.Remove(schedule);
        }

        private async void TickEffects()
        {
            tickingEffects = true;
            try
            {
                while (frameEffects is { Count: > 0 } || timeEffects is { Count: > 0 })
                {
                    await Awaitable.NextFrameAsync();
                    AdvanceEffects(Time.frameCount, Time.unscaledTimeAsDouble);
                }
            }
            finally
            {
                tickingEffects = false;
            }
        }

        internal void AdvanceEffects(int frame, double seconds)
        {
            effectFrame = frame;
            effectSeconds = seconds;
            if (!(frameEffects?.Min?.deadline <= frame || timeEffects?.Min?.deadline <= seconds))
                return;
            HoldGetterChanges();
            try
            {
                ReleaseDue(frameEffects, frame);
                ReleaseDue(timeEffects, seconds);
            }
            finally
            {
                ReleaseGetterChanges();
            }

            void ReleaseDue(DeadlineQueue? queue, double now)
            {
                while (queue?.Min is { } due && due.deadline <= now)
                {
                    queue.Remove(due);
                    due.Release(this);
                }
            }
        }

        private void UnsubscribeEffect(EffectState state)
        {
            if (state.dependency is { } entry)
            {
                DropDependent(entry);
                state.dependency = null;
            }
        }

        // A newly attached receiver may still be waiting for this transaction's
        // activation pass. Only that row may inherit its pending controls.
        private List<(ObjectMemberValue row, string member, string control)>? activationControls;

        internal void ControlEffect(string id, string memberId, string control)
        {
            if (dirtyEffectRowSet.Contains(id))
            {
                if (ResolveValueRow(id) is ObjectMemberValue { IsRemoved: false } row)
                    (activationControls ??= new()).Add((row, memberId, control));
                return;
            }
            if (!effectInstances.TryGetValue(id, out var instance))
                return;
            var key = new GetterMemoKey(instance.ownership, id, memberId, instance.ownership, DependentKind.Effect);
            if (!effectsByKey.TryGetValue(key, out var state))
                return;
            var schedule = state.schedule ??= new EffectSchedule(state);
            switch (control)
            {
                case "Pause":
                    schedule.suspended = true;
                    schedule.flush = false;
                    schedule.pending |= state.queued;
                    CancelDeadline(schedule);
                    return;
                case "Stop":
                    schedule.suspended = true;
                    schedule.disconnected = true;
                    schedule.pending = false;
                    schedule.flush = false;
                    CancelDeadline(schedule);
                    UnsubscribeEffect(state);
                    return;
                case "Resume":
                    if (!schedule.suspended)
                        return;
                    schedule.suspended = false;
                    schedule.pending |= schedule.disconnected;
                    schedule.disconnected = false;
                    break;
                case "Flush":
                    if (schedule.disconnected)
                        return;
                    schedule.flush = schedule.pending;
                    CancelDeadline(schedule);
                    break;
                default:
                    throw new ArgumentException("Unknown effect control.", nameof(control));
            }
            if (schedule.pending)
                Enqueue(state);
        }
    }
}
