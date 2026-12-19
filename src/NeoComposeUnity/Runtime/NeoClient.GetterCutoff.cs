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
            return default;
        }

        // ── Notification boundary ───────────────────────────────────────

        // The value each view-watched getter had when the memo forgot it,
        // first forget wins: that is the value the watchers last saw.
        private readonly Dictionary<GetterMemoKey, GetterValueSnapshot> pendingGetterBaselines = new();
        private readonly Dictionary<(NeoMemberClass node, NeoMemberNSProperty getter), GetterMemoKey> pendingGetterChangeKeys = new();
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

        private bool EveryListenerRereads(NeoMemberClass node, NeoMemberNSProperty getter) =>
            !anyChangeWatches.ContainsKey(node)
            && node.TryGetSchemaKeyForChild(getter, out string? key)
            && key is not null
            && RereadsGetter(node, key);

        /// <summary>
        /// Whether a queued view change can be dropped: the getter, read
        /// again now, equals the value it had when the memo forgot it.
        /// Reading it re-arms the watch, as the handler's own read would.
        /// </summary>
        private bool GetterChangeUnchanged(NeoMemberClass node, NeoMemberNSProperty getter)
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
                        EvaluateGetterIsolated(key);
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
        }

        // The open capture's own reads (not through a node) and the nodes it read.
        private IdBuffer? currentGetterOwnReadCapture;
        private IdBuffer? getterOwnReadCapture
        {
            get => currentGetterOwnReadCapture;
            set => SetReadScope(ref currentGetterOwnReadCapture, value);
        }
        private List<DependencyEdge>? getterDepCapture;
        // Suspect nodes someone watches: verified before changes are raised.
        private List<GetterMemoEntry> pendingSuspects = new();
        private List<GetterMemoEntry>? spareSuspects;

        /// <summary>
        /// Records what a freshly indexed entry depends on. A node keeps the
        /// full reads for replay; anything else drops node bookkeeping.
        /// </summary>
        private void LinkDependencies(GetterMemoEntry entry, bool node, IdBuffer? replayReads, List<DependencyEdge>? deps)
        {
            entry.depGeneration++;
            entry.node = node;
            entry.suspect = false;
            if (entry.replayReads is { } old && !ReferenceEquals(old, replayReads))
                ReturnReadList(old);
            entry.replayReads = null;
            DropReplayGridReads(entry);
            entry.deps = null;
            if (!node)
            {
                if (replayReads is not null)
                    ReturnReadList(replayReads);
                return;
            }
            entry.replayReads = replayReads;
            entry.deps = deps;
            if (deps is null)
                return;
            for (int i = 0; i < deps.Count; i++)
                AddDependent(deps[i].entry, entry);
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

        // A forgotten node makes every live dependent suspect. The links are
        // spent: a dependent links again when it is verified or recomputed.
        private void PropagateSuspicion(GetterMemoEntry entry)
        {
            var links = entry.dependents!;
            entry.dependents = null;
            for (int i = 0; i < links.Count; i++)
            {
                var (dependent, generation) = links[i];
                if (generation == dependent.depGeneration && !dependent.abandoned)
                    MarkSuspect(dependent);
            }
        }

        private void MarkSuspect(GetterMemoEntry entry)
        {
            if (entry.forgotten || entry.abandoned || entry.suspect)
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
                        if (!entry.suspect || entry.forgotten || entry.abandoned)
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
            List<DependencyEdge>? deps = entry.deps;
            if (deps is not null)
            {
                entry.verifying = true;
                try
                {
                    for (int i = 0; i < deps.Count; i++)
                    {
                        DependencyEdge edge = deps[i];
                        // A fresh list or constructed object has no cheap equality
                        // check. Keep the reader only if the original evaluation
                        // survived, including verification of its own inputs.
                        if (!edge.value.comparable)
                        {
                            GetterMemoEntry source = edge.entry;
                            if (source.forgotten || source.abandoned || (source.suspect && !VerifySuspect(source))
                                || !edge.SameEvaluation)
                            {
                                ForgetSuspect(entry);
                                return false;
                            }
                            continue;
                        }
                        GetterMemoEntry? current = CurrentDependency(edge.entry);
                        if (current is null || !SnapshotGetterValue(current).SameAs(edge.value))
                        {
                            ForgetSuspect(entry);
                            return false;
                        }
                        edge.entry = current;
                    }
                }
                finally
                {
                    entry.verifying = false;
                }
                if (entry.forgotten || entry.abandoned || !entry.suspect)
                    return !entry.forgotten && !entry.abandoned;
            }
            // Still a node: relink, and rebuild the full reads from the
            // current dependencies for enclosing captures that fold. Its own
            // grid reads already hold every cell it read then, so the replay
            // adds the cells its dependencies read now. The value ids it
            // kept may name rows a dependency no longer reads: a dependency
            // capture evaluates it again.
            entry.suspect = false;
            entry.depGeneration++;
            entry.valueReads = null;
            IdBuffer replay = RentReadList();
            if (entry.reads is { } own)
                replay.AddRange(own);
            DropReplayGridReads(entry);
            GridReadBuffer? replayGrid = null;
            if (deps is not null)
            {
                for (int i = 0; i < deps.Count; i++)
                {
                    GetterMemoEntry dep = deps[i].entry;
                    AddDependent(dep, entry);
                    if ((dep.replayReads ?? dep.reads) is { } depReads)
                        replay.AddRange(depReads);
                    if ((dep.replayGridReads ?? dep.gridReads) is { } depGrid)
                    {
                        if (replayGrid is null)
                        {
                            replayGrid = RentGridReads();
                            if (entry.gridReads is { } ownGrid)
                                replayGrid.AddRange(ownGrid);
                        }
                        replayGrid.AddRange(depGrid);
                    }
                }
            }
            KeepDistinct(replay);
            if (entry.replayReads is { } old)
                ReturnReadList(old);
            entry.replayReads = replay;
            replayGrid?.KeepDistinct(distinctGridReads);
            entry.replayGridReads = replayGrid;
            return true;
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
            IdBuffer? own = getterOwnReadCapture;
            List<DependencyEdge>? deps = getterDepCapture;
            HashSet<string>? dependencyReads = capturedValueReads;
            getterReadCapture = null;
            getterGridReadCapture = null;
            getterValueReadCapture = null;
            getterConstructedRows = null;
            getterCaptureId = 0;
            getterOwnReadCapture = null;
            getterDepCapture = null;
            capturedValueReads = null;
            try
            {
                var ctx = CreateGetterContext(key.readOwnership);
                ctx.BindRoot(NeoScriptValueMarshaller.ResolveRoot(this, ctx));
                object? receiver = NeoScript.NSGetterEvaluator.UnwrapRow(owner, ctx, key.ownership);
                NeoScript.NSGetterEvaluator.DispatchNSGetterById(key.memberId, receiver, ctx);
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
                getterOwnReadCapture = own;
                getterDepCapture = deps;
                capturedValueReads = dependencyReads;
            }
        }
    }
}
