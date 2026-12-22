// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    // A reader depends on a getter's value or, for results without
    // equality semantics, on the evaluation that produced it. When inputs
    // change, dependents verify those edges before running again.
    // Listeners skip changes that re-read to an equal value.
    public partial class NeoClient
    {
        /// <summary>
        /// A memoized getter value reduced to what a shallow comparison needs:
        /// a primitive or string, an enum option id, or a class row id.
        /// Collections and constructed results are never comparable.
        /// </summary>
        internal readonly struct GetterValueSnapshot
        {
            internal readonly bool comparable;
            internal readonly object? scalar;
            internal readonly string? rowId;
            internal readonly NeoValueOwnership rowOwnership;
            internal readonly string? optionId;

            internal GetterValueSnapshot(object? scalar, string? rowId, NeoValueOwnership rowOwnership, string? optionId)
            {
                comparable = true;
                this.scalar = scalar;
                this.rowId = rowId;
                this.rowOwnership = rowOwnership;
                this.optionId = optionId;
            }

            internal bool SameAs(in GetterValueSnapshot other) =>
                comparable && other.comparable
                && Equals(scalar, other.scalar)
                && rowId == other.rowId
                && rowOwnership == other.rowOwnership
                && optionId == other.optionId;
        }

        private GetterValueSnapshot SnapshotGetterValue(GetterMemoEntry entry) =>
            entry.forgotten || entry.valueless
                ? default
                : SnapshotGetterValue(entry.key.memberId, entry.scalar, entry.row, entry.list);

        private GetterValueSnapshot SnapshotGetterValue(
            string memberId,
            object? scalar,
            NeoScript.NSGetterEvaluator.RowReference? row,
            NeoScript.NSGetterEvaluator.MemoizedCollection? list)
        {
            if (row is not null)
            {
                // A stored list keeps its id while its entries change; only a
                // class row's id says whether the reference moved.
                if (!TryGetValue(row.ownership, row.valueId, out MemberValue? value) || value is not ObjectMemberValue)
                    return default;
                return new GetterValueSnapshot(null, row.valueId, row.ownership, null);
            }
            if (list is not null)
            {
                // An enum's memo holds its option id as a one-entry recipe,
                // which a one-string list getter's result also matches.
                if (list is { entries: { Length: 1 } ids, entryMember: null, keys: null, isSet: false, row: null, detached: null, tuple: null }
                    && ids[0] is string optionId
                    && TryGetMember(memberId, out NSPropertyMember? member)
                    && member.getter.typeInfo is EnumTypeInfo)
                    return new GetterValueSnapshot(null, null, default, optionId);
                return default;
            }
            if (scalar is null or string or bool or double or int or long or float)
                return new GetterValueSnapshot(scalar, null, default, null);
            // The next fill reuses the kept text, so take its string.
            return scalar is NeoKeptText kept ? new GetterValueSnapshot(kept.text, null, default, null) : default;
        }

        // ── Notification boundary ───────────────────────────────────────

        // The value each view-watched getter had when the memo forgot it,
        // first forget wins: that is the value the watchers last saw.
        private readonly Dictionary<GetterMemoKey, GetterValueSnapshot> pendingGetterBaselines = new();
        private readonly Dictionary<(NeoMember node, NeoMember getter), GetterMemoKey> pendingGetterChangeKeys = new();
        private readonly Dictionary<GetterMemoKey, bool> resolvedGetterCutoffs = new();

        private void NoteGetterBaseline(GetterMemoKey key, in GetterValueSnapshot before)
        {
            if (before.comparable)
                pendingGetterBaselines.TryAdd(key, before);
        }

        // Which getters a view's handlers re-read. A cutoff only skips a
        // change every listener on the node would have read as equal: none
        // hears every change, and one re-reads this getter.
        private readonly Dictionary<(NeoMemberClass node, string key), int> fieldReadWatches = new();
        private readonly Dictionary<NeoMemberClass, int> anyChangeWatches = new();

        private void RetainGetterWatchShape(NeoMemberClass node, IReadOnlyList<string>? readKeys, int delta)
        {
            if (readKeys is null)
            {
                AdjustWatchCount(anyChangeWatches, node, delta);
                return;
            }
            for (int i = 0; i < readKeys.Count; i++)
                AdjustWatchCount(fieldReadWatches, (node, readKeys[i]), delta);
        }

        private static void AdjustWatchCount<TKey>(Dictionary<TKey, int> counts, TKey key, int delta)
            where TKey : notnull
        {
            counts.TryGetValue(key, out int count);
            count += delta;
            if (count <= 0)
                counts.Remove(key);
            else
                counts[key] = count;
        }

        internal bool RereadsGetter(NeoMemberClass node, string key) =>
            fieldReadWatches.ContainsKey((node, key));

        private bool EveryListenerRereads(NeoMember listened, NeoMember getter)
        {
            // A text's own listeners hear only its text.
            if (ReferenceEquals(listened, getter))
                return true;
            return listened is NeoMemberClass node
                && !anyChangeWatches.ContainsKey(node)
                && node.TryGetSchemaKeyForChild(getter, out string? key)
                && key is not null
                && RereadsGetter(node, key);
        }

        /// <summary>
        /// Whether a queued view change can be dropped: the getter, read
        /// again now, equals the value it had when the memo forgot it.
        /// Reading it re-arms the watch, as the handler's own read would.
        /// </summary>
        private bool GetterChangeUnchanged(NeoMember node, NeoMember getter)
        {
            if (!EveryListenerRereads(node, getter))
                return false;
            if (!pendingGetterChangeKeys.TryGetValue((node, getter), out GetterMemoKey key)
                || !pendingGetterBaselines.TryGetValue(key, out GetterValueSnapshot before))
                return false;
            if (resolvedGetterCutoffs.TryGetValue(key, out bool unchanged))
                return unchanged;
            unchanged = false;
            if (CanMemoizeGetters)
            {
                try
                {
                    // Read as the memo keys it, without the host conversion a
                    // C# read pays; the handler's own read then hits.
                    if (FindMemoizedGetter(key) is null)
                    {
                        if (getter is NeoMemberString text)
                            _ = text.Text;
                        else
                            EvaluateGetterIsolated(key);
                    }
                    if (FindMemoizedGetter(key) is { } entry)
                        unchanged = SnapshotGetterValue(entry).SameAs(before);
                }
                catch (Exception)
                {
                    unchanged = false;
                }
            }
            resolvedGetterCutoffs[key] = unchanged;
            return unchanged;
        }

        private void ClearGetterBaselines()
        {
            pendingGetterBaselines.Clear();
            pendingGetterChangeKeys.Clear();
            resolvedGetterCutoffs.Clear();
        }

        /// <summary>A shallow equality for a subscription's last delivered value.</summary>
        private static bool ShallowGetterValueEquals(object? before, object? after, NeoScript.NSGetterEvaluator.Context ctx)
        {
            if (before is null || after is null)
                return before is null && after is null;
            if (before is string or bool or double or int or long or float)
                return before.Equals(after);
            if (NeoScript.NSGetterEvaluator.EnumSelectionEquals(before, after) is bool sameOption)
                return sameOption;
            if (ReferenceEquals(before, after))
                return true;
            // Class rows by id; a stored list keeps its id while its entries change.
            if (NeoScript.NSGetterEvaluator.FindRowReference(before, ctx, observe: false) is { } left
                && NeoScript.NSGetterEvaluator.FindRowReference(after, ctx, observe: false) is { } right
                && left.valueId == right.valueId && left.ownership == right.ownership
                && ctx.client.TryGetValue(left.ownership, left.valueId, out MemberValue? row) && row is ObjectMemberValue)
                return true;
            return false;
        }

        // ── Dependency nodes ────────────────────────────────────────────

        private int repeatedOrderSlot;

        internal int BeginOrderTest()
        {
            repeatedOrderSlot = 0;
            return !captureEdges || InEffectCapture() ? -1 : getterDepCapture?.Count ?? 0;
        }

        // Replay records one edge per input. Only weaken an exact read
        // when the comparison consumed that specific receiver and getter.
        internal DependencyEdge? OrderInput(int start, GetterMemoKey key)
        {
            if (getterDepCapture is not { } deps)
                return null;
            int slot = deps.Count == start + 1 ? deps.Count : deps.Count == start ? repeatedOrderSlot : 0;
            if (slot == 0 || slot > deps.Count || !deps[slot - 1].entry.key.Equals(key))
                return null;
            var edge = deps[slot - 1];
            edge.entry.replayedIn = getterCaptureId;
            edge.entry.orderSlot = slot;
            return edge;
        }

        internal sealed class DependencyEdge
        {
            internal GetterMemoEntry entry;
            internal readonly GetterValueSnapshot value;
            private readonly long evaluationId;

            internal bool SameEvaluation => evaluationId == entry.evaluationId;

            internal DependencyEdge(GetterMemoEntry entry, GetterValueSnapshot value)
            {
                this.entry = entry;
                this.value = value;
                evaluationId = entry.evaluationId;
            }

            private OrderRange? range;

            internal void RepeatRead() => (range ??= new OrderRange()).exactReads++;

            internal void ObserveOrder(double left, double right, ComparisonOp comparison) =>
                (range ??= new OrderRange()).Observe(value.scalar, left, right, comparison);

            internal bool Matches(in GetterValueSnapshot now) =>
                value.SameAs(now) || (now.comparable && range is { exactReads: 0 } && range.Contains(now.scalar));

            internal bool StillCurrent => SameEvaluation && !entry.forgotten && !entry.abandoned && !entry.suspect;
        }

        // Repeated comparisons intersect their accepted intervals. An
        // ordinary read, including one in the other operand, keeps the
        // dependency exact. Non-numeric edges never need this storage.
        private sealed class OrderRange
        {
            internal int exactReads = 1;
            private int offset;
            private long lower = int.MinValue;
            private long upper = (long)int.MaxValue + 1;

            private static bool Integer(object? value, out int result)
            {
                double n = value switch
                {
                    int i => i,
                    double d => d,
                    _ => double.NaN
                };
                result = unchecked((int)n);
                return result == n;
            }

            internal void Observe(object? scalar, double left, double right, ComparisonOp comparison)
            {
                if (!Integer(scalar, out int input) || left != unchecked((int)left) || right != unchecked((int)right))
                    return;
                // A plain addition shifts the interval modulo 2^32.
                int shift = unchecked((int)left - input);
                if ((lower != int.MinValue || upper != (long)int.MaxValue + 1) && offset != shift)
                    return;
                offset = shift;
                long split = (long)right + (comparison is ComparisonOp.GreaterThan or ComparisonOp.LessThanOrEqualTo ? 1 : 0);
                if (left < split)
                    upper = Math.Min(upper, split);
                else
                    lower = Math.Max(lower, split);
                exactReads--;
            }

            internal bool Contains(object? value)
            {
                if (!Integer(value, out int after))
                    return false;
                int shifted = unchecked(after + offset);
                return lower <= shifted && shifted < upper;
            }
        }

        // The open capture's own reads (not through a node) and the nodes it read.
        private bool captureEdges;
        private List<DependencyEdge>? getterDepCapture;
        // Suspect nodes someone watches: verified before changes are raised.
        private List<GetterMemoEntry> pendingSuspects = new();
        private List<GetterMemoEntry>? spareSuspects;

        private void LinkDependencies(GetterMemoEntry entry, bool node, List<DependencyEdge>? deps)
        {
            // A growing loop can keep every reverse link it already made.
            // Forward edges still take the current values for cutoff checks.
            var previous = entry.deps;
            int kept = 0;
            if (previous != null && deps != null)
                while (kept < previous.Count && kept < deps.Count && ReferenceEquals(previous[kept].entry, deps[kept].entry))
                    kept++;
            if (previous != null && kept != previous.Count)
            {
                entry.depGeneration++;
                kept = 0;
            }
            entry.node = node;
            entry.suspect = false;
            ReleaseReplay(entry);
            entry.deps = deps;
            entry.replayStale = deps != null;
            if (deps == null)
                return;
            for (int i = 0; i < deps.Count; i++)
            {
                var input = deps[i].entry;
                entry.grids = entry.grids.Union(input.grids);
                if (i >= kept)
                    AddDependent(input, entry);
            }
        }

        // Relinking leaves a dependent's older links in its nodes' lists,
        // spent. A list compacts once it doubles, so a stable node read by
        // getters and effects that rerun keeps only their live links.
        private const int MinDependentsCompaction = 8;

        private static readonly Predicate<(GetterMemoEntry dependent, int generation)> IsSpentLink =
            link => link.generation != link.dependent.depGeneration || link.dependent.abandoned;

        private static void AddDependent(GetterMemoEntry node, GetterMemoEntry dependent)
        {
            var links = node.dependents ??= new();
            if (links.Count >= node.dependentsCompactAt)
            {
                links.RemoveAll(IsSpentLink);
                node.dependentsCompactAt = Math.Max(MinDependentsCompaction, links.Count * 2);
            }
            links.Add((dependent, dependent.depGeneration));
        }

        /// <summary>
        /// Whether every node a capture read is still current. A node its own
        /// evaluation or run changed links nothing: the reader indexes every
        /// row it read instead, as one that read no node does.
        /// </summary>
        private static bool AllCurrent(List<DependencyEdge> deps)
        {
            for (int i = 0; i < deps.Count; i++)
                if (!deps[i].SameEvaluation || deps[i].entry is not { forgotten: false, abandoned: false, suspect: false })
                    return false;
            return true;
        }

        // Verification keeps the links to surviving nodes. A reader that
        // runs again retires its old links by changing its generation.
        private void PropagateSuspicion(GetterMemoEntry entry, bool alreadyStale = false)
        {
            var links = entry.dependents!;
            if (entry.abandoned)
                entry.dependents = null;
            for (int i = 0; i < links.Count; i++)
            {
                var (dependent, generation) = links[i];
                if (generation == dependent.depGeneration && !dependent.abandoned)
                    MarkSuspect(dependent, alreadyStale);
            }
        }

        private void MarkSuspect(GetterMemoEntry entry, bool alreadyStale)
        {
            if (entry.abandoned || entry.suspect)
                return;
            if (entry.delayed && entry.schedule == null)
            {
                if (!alreadyStale)
                    Stale(entry);
                PublishGetterChange(entry);
                return;
            }
            if (alreadyStale && entry.delayed && !entry.forgotten && entry.schedule is { } timer)
            {
                // An ordinary read already replaced the edges we would
                // verify. Compare the refreshed answer to its original one.
                if (delayedValues != null && delayedValues.TryGetValue(entry, out var before)
                    && before.SameAs(SnapshotGetterValue(entry)))
                {
                    if (timer.order == 0)
                    {
                        delayedValues.Remove(entry);
                        entry.delayed = false;
                    }
                    return;
                }
                if (!Delay(timer))
                    timer.Release(this);
                return;
            }
            // Verify both timed kinds before starting an interval. Debounce
            // also rechecks later changes during the quiet period.
            if (entry.schedule != null)
            {
                entry.suspect = true;
                // A leading throttle can wake effects in this very drain.
                // View-only checks happen after effects have settled.
                if (scriptRuntimeStarted && !entry.debounce && entry.schedule.order == 0 && entry.dependents is { Count: > 0 })
                    pendingEffectSuspects.Add(entry);
                else
                    pendingSuspects.Add(entry);
                return;
            }
            if (entry.forgotten)
                return;
            entry.suspect = true;
            if (entry.key.kind == DependentKind.Effect)
                pendingEffectSuspects.Add(entry);
            else if (entry.key.kind == DependentKind.Getter && HasGetterWatchers && WatchesGetters(entry.key.rowId))
                pendingSuspects.Add(entry);
            if (entry.dependents is { Count: not 0 })
                PropagateSuspicion(entry);
        }

        private void VerifyPendingSuspects()
        {
            // Verification reads; any change it finds queues for this flush.
            // A read can close a boundary that verifies re-entrantly, and can
            // suspect again what it already verified, so each pass drains a
            // list of its own until nothing new is suspect.
            while (pendingSuspects.Count != 0)
            {
                var draining = pendingSuspects;
                pendingSuspects = spareSuspects ?? new();
                spareSuspects = null;
                int next = 0;
                try
                {
                    for (; next < draining.Count; next++)
                    {
                        GetterMemoEntry entry = draining[next];
                        if (!entry.suspect || entry.abandoned || (entry.forgotten && !entry.delayed))
                            continue;
                        if (!CanMemoizeGetters)
                        {
                            ForgetSuspect(entry);
                            continue;
                        }
                        VerifySuspect(entry);
                    }
                }
                finally
                {
                    // A throw leaves the rest queued for the next flush.
                    for (int i = next; i < draining.Count; i++)
                        pendingSuspects.Add(draining[i]);
                    draining.Clear();
                    spareSuspects = draining;
                }
            }
        }

        // The node's inputs changed its value: it leaves like any changed getter.
        private void ForgetSuspect(GetterMemoEntry entry)
        {
            if (entry.schedule is { } schedule)
            {
                entry.suspect = false;
                InvalidateScheduledGetter(schedule);
                return;
            }
            if (entry.key.kind == DependentKind.Effect)
            {
                ForgetMemoEntry(entry);
                QueueEffect(entry.key);
                return;
            }
            GetterValueSnapshot before = SnapshotGetterValue(entry);
            if (ForgetMemoEntry(entry) && HasGetterWatchers && QueueGetterChange(entry.key))
                NoteGetterBaseline(entry.key, before);
        }

        /// <summary>
        /// Whether a suspect node still holds: every node it read, current
        /// again, equals what it read then. Otherwise forgets it.
        /// </summary>
        private bool VerifySuspect(GetterMemoEntry entry)
        {
            if (!entry.suspect)
                return !entry.forgotten;
            // Getters that read each other across generations can lead
            // verification back here: answer a miss, and the reader evaluates.
            if (entry.verifying)
                return false;
            bool changed = false;
            GridSet grids = entry.gridReads?.IndexedGrids ?? default;
            List<DependencyEdge>? deps = entry.deps;
            if (deps is not null)
            {
                entry.verifying = true;
                try
                {
                    for (int i = 0; i < deps.Count; i++)
                    {
                        DependencyEdge edge = deps[i];
                        if (edge.StillCurrent)
                        {
                            grids = grids.Union(edge.entry.grids);
                            continue;
                        }
                        // A fresh list or constructed object has no cheap equality
                        // check. Keep the reader only if the original evaluation
                        // survived, including verification of its own inputs.
                        if (!edge.value.comparable && !entry.debounce)
                        {
                            GetterMemoEntry source = edge.entry;
                            if (source.forgotten || source.abandoned || (source.suspect && !VerifySuspect(source))
                                || !edge.SameEvaluation)
                            {
                                ForgetSuspect(entry);
                                return false;
                            }
                            grids = grids.Union(source.grids);
                            continue;
                        }
                        GetterMemoEntry? current = CurrentDependency(edge.entry);
                        var value = current is null ? default : SnapshotGetterValue(current);
                        if (current is null || !edge.Matches(value))
                        {
                            if (!entry.debounce)
                            {
                                ForgetSuspect(entry);
                                return false;
                            }
                            // A debounce keeps listening until its deadline.
                            // Refresh every changed edge so another change
                            // can restart the interval before the next run.
                            changed = true;
                            if (current == null)
                                continue;
                            deps[i] = new DependencyEdge(current, value);
                        }
                        if (!ReferenceEquals(edge.entry, current))
                            AddDependent(current, entry);
                        edge.entry = current;
                        grids = grids.Union(current.grids);
                    }
                }
                finally
                {
                    entry.verifying = false;
                }
                if (entry.abandoned || !entry.suspect)
                    return !entry.forgotten && !entry.abandoned;
            }
            entry.suspect = false;
            entry.valueReads = null;
            // A direct reader needs the verified value alone. Delay folding
            // the transitive rows and cells until another capture needs them.
            entry.replayStale = true;
            // A pending grid change must block even direct readers as soon
            // as an input first starts querying a grid.
            entry.grids = grids;
            if (changed)
            {
                if (entry.schedule is { } schedule)
                    InvalidateScheduledGetter(schedule);
                else
                    QueueEffect(entry.key);
            }
            return !entry.forgotten;
        }

        private void RefreshReplay(GetterMemoEntry entry)
        {
            entry.replayStale = false;
            IdBuffer replay = RentReadList();
            if (entry.reads is { } own)
                replay.AddRange(own);
            GridReadBuffer? replayGrid = null;
            if (entry.gridReads != null)
            {
                replayGrid = RentGridReads();
                replayGrid.AddRange(entry.gridReads);
            }
            if (entry.deps != null)
                AppendDependencies(entry.deps, replay, ref replayGrid);
            if (entry.replayReads is { } old)
                ReturnReadList(old);
            entry.replayReads = replay;
            DropReplayGridReads(entry);
            entry.replayGridReads = replayGrid;
        }

        private long replayPass;
        private void AppendDependencies(List<DependencyEdge> deps, IdBuffer rows, ref GridReadBuffer? grid)
        {
            // Visit shared inputs once per consumer, without constructing
            // a transitive buffer on every intermediate node.
            Append(deps, ++replayPass, ref grid);
            KeepDistinct(rows);
            grid?.KeepDistinct(distinctGridReads);

            void Append(List<DependencyEdge> edges, long pass, ref GridReadBuffer? cells)
            {
                foreach (var edge in edges)
                {
                    var input = edge.entry;
                    if (input.visitedInReplay == pass)
                        continue;
                    input.visitedInReplay = pass;
                    if (input.reads != null)
                        rows.AddRange(input.reads);
                    if (input.gridReads != null)
                        (cells ??= RentGridReads()).AddRange(input.gridReads);
                    if (input.deps != null)
                        Append(input.deps, pass, ref cells);
                }
            }
        }

        private void ReleaseReplay(GetterMemoEntry entry)
        {
            if (entry.replayReads is { } old)
                ReturnReadList(old);
            entry.replayReads = null;
            DropReplayGridReads(entry);
        }

        private void DropReplayGridReads(GetterMemoEntry entry)
        {
            if (entry.replayGridReads is { } grid)
            {
                entry.replayGridReads = null;
                ReturnGridReads(grid);
            }
        }

        private GetterMemoEntry? CurrentDependency(GetterMemoEntry dep)
        {
            if (!dep.forgotten && !dep.abandoned)
                return !dep.suspect || VerifySuspect(dep) ? dep : Evaluated(dep);
            if (HeldEntry(dep) is { forgotten: false, valueless: false } held)
                return !held.suspect || VerifySuspect(held) ? held : Evaluated(dep);
            return Evaluated(dep);
        }

        // The entry the memo holds now in a dependency's slot.
        private GetterMemoEntry? HeldEntry(GetterMemoEntry dep)
        {
            getterMemo.TryGetValue(dep.key, out GetterMemoEntry? held);
            return held;
        }

        private GetterMemoEntry? Evaluated(GetterMemoEntry dep)
        {
            EvaluateGetterIsolated(dep.key);
            return HeldEntry(dep) is { forgotten: false, valueless: false, suspect: false } entry ? entry : null;
        }

        /// <summary>Reads a getter by its memo key outside any open capture.</summary>
        private void EvaluateGetterIsolated(GetterMemoKey key)
        {
            if (!TryGetValue(key.ownership, key.rowId, out MemberValue? row)
                || row is not ObjectMemberValue { classId: not null } owner
                || owner.IsRemoved)
                return;
            IdBuffer? reads = getterReadCapture;
            GridReadBuffer? gridReads = getterGridReadCapture;
            IdBuffer? valueReads = getterValueReadCapture;
            HashSet<string>? constructed = getterConstructedRows;
            long captureId = getterCaptureId;
            bool edges = captureEdges;
            List<DependencyEdge>? deps = getterDepCapture;
            HashSet<string>? dependencyReads = capturedValueReads;
            getterReadCapture = null;
            getterGridReadCapture = null;
            getterValueReadCapture = null;
            getterConstructedRows = null;
            getterCaptureId = 0;
            captureEdges = false;
            getterDepCapture = null;
            capturedValueReads = null;
            try
            {
                var ctx = RentDirectFunctionContext(key.readOwnership);
                object? receiver = NeoScript.NSGetterEvaluator.UnwrapRow(owner, ctx, key.ownership);
                object? result = NeoScript.NSGetterEvaluator.DispatchNSGetterById(key.memberId, receiver, ctx);
                ReturnDirectFunctionContext(ctx, result);
            }
            catch (Exception)
            {
                // A failed read leaves no comparable entry: the dependent changed.
            }
            finally
            {
                getterReadCapture = reads;
                getterGridReadCapture = gridReads;
                getterValueReadCapture = valueReads;
                getterConstructedRows = constructed;
                getterCaptureId = captureId;
                captureEdges = edges;
                getterDepCapture = deps;
                capturedValueReads = dependencyReads;
            }
        }
    }
}
