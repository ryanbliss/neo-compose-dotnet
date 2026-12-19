// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        private object? sequenceSchema;
        private readonly HashSet<string> sequenceInterfaces = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, SequenceGeneration>> sequenceGenerations = new(StringComparer.Ordinal);
        private IReadOnlyList<SequenceGeneration>? currentActiveSequenceOwners;
        internal IReadOnlyList<SequenceGeneration>? ActiveSequenceOwners
        {
            get => currentActiveSequenceOwners;
            set => SetReadScope(ref currentActiveSequenceOwners, value);
        }

        // Most types are no interface: that answer inlines at the caller.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool IsSequenceType(TypeInfo type) =>
            type is InterfaceTypeInfo protocol && IsSequenceInterface(protocol);

        private bool IsSequenceInterface(InterfaceTypeInfo protocol)
        {
            if (!ReferenceEquals(sequenceSchema, SchemaResolution))
            {
                sequenceSchema = SchemaResolution;
                sequenceInterfaces.Clear();
                var children = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (var declaration in data.interfaces.Values)
                    foreach (InterfaceConstruction parentConstruction in declaration.extendsInterfaces ?? new List<InterfaceConstruction>())
                    {
                        string parent = parentConstruction.interfaceId;
                        if (!children.TryGetValue(parent, out var descendants))
                            children[parent] = descendants = new();
                        descendants.Add(declaration.id);
                    }
                var queue = new Queue<string>();
                queue.Enqueue(NeoSequenceContract.Enumerable);
                queue.Enqueue(NeoSequenceContract.Enumerator);
                while (queue.Count != 0)
                {
                    string id = queue.Dequeue();
                    if (!sequenceInterfaces.Add(id) || !children.TryGetValue(id, out var descendants))
                        continue;
                    foreach (string child in descendants)
                        queue.Enqueue(child);
                }
            }
            return sequenceInterfaces.Contains(protocol.interfaceId);
        }

        // The group itself is the generation's identity. It is never revived,
        // even when the existing memo reuses an entry with identical reads.
        internal sealed class SequenceGeneration
        {
            internal readonly string Row;
            internal readonly string Getter;
            // The usual case has just one read ownership.
            internal readonly List<GetterMemoEntry> Entries = new(1);
            internal string? LastRow;
            internal bool Live = true;
            internal Instruction[]? replayBody;
            internal bool volatileSource;
            internal SequenceGeneration(string row, string getter)
            {
                Row = row;
                Getter = getter;
            }
        }

        internal SequenceGeneration? MemoizeSequenceReads(GetterMemoKey key, GetterCaptureFrame capture, Instruction[]? replayBody = null)
        {
            string canonical = TryGetMember(key.memberId, out Member? member) ? CanonicalListenerMemberId(member) : key.memberId;
            if ((replayBody == null && !WatchesGetters(key.rowId)) || !TracksCommittedSequences)
            {
                RetireSequenceGetter(key.rowId, canonical);
                RecycleGetterCapture(capture);
                return null;
            }
            if (!sequenceGenerations.TryGetValue(key.rowId, out var groups))
                sequenceGenerations[key.rowId] = groups = new(StringComparer.Ordinal);
            if (!groups.TryGetValue(canonical, out var group))
                groups[canonical] = group = new SequenceGeneration(key.rowId, canonical);
            if (group.replayBody != null && replayBody != null && !ReferenceEquals(group.replayBody, replayBody))
            {
                RetireSequenceGeneration(group);
                return MemoizeSequenceReads(key, capture, replayBody);
            }
            group.replayBody ??= replayBody;
            if (getterMemo.TryGetValue(key, out var existing) && !existing.forgotten && ReferenceEquals(existing.sequenceGeneration, group))
            {
                AppendSequenceReads(existing, capture.reads, capture.gridReads);
                RecycleGetterCapture(capture);
            }
            else
            {
                GetterMemoEntry? entry = Memoize(key, capture, valueless: true);
                if (entry is null)
                    return null;
                entry.sequenceGeneration = group;
                group.Entries.Add(entry);
                group.LastRow = null;
            }
            return group;
        }

        // Removed rows can wait for a lifecycle hook until the end of the
        // transaction. Ordinary readers still see the current grid and rows.
        private bool TracksCommittedSequences => CanMemoizeGetters && gridChangesPending == 0
            && (departedReads == DepartedReads.None || departedNodes.Count == 0);

        internal bool CanReplaySequence => TracksCommittedSequences && !CapturesValueReads;

        internal bool PrepareSequenceReplay(GetterMemoEntry entry)
        {
            if (!CanReplaySequence)
                return false;
            // Row edits retire the generation at Touch. Index reads also
            // need to see deferred placements before reusing a yield.
            if (entry.readsGrid && PendingGridRead(entry))
                CommitScriptWritesForGrid();
            return !entry.forgotten && !entry.suspect && SharesDepartedView(entry);
        }

        internal GetterMemoEntry? SequenceEntry(GetterMemoKey key) =>
            getterMemo.TryGetValue(key, out var entry) && !entry.forgotten && entry.sequenceGeneration is { Live: true }
                ? entry : null;

        // A custom enumerator can perform arbitrary work, even when reached
        // through another generator. Keep tracking its reads for listeners.
        internal void ObserveVolatileSequence()
        {
            if (ActiveSequenceOwners is { } owners)
                for (int i = 0; i < owners.Count; i++)
                    owners[i].volatileSource = true;
        }

        private void AppendSequenceReads(GetterMemoEntry entry, IdBuffer? reads, GridReadBuffer? grid)
        {
            if (reads != null)
                for (int i = 0; i < reads.Count; i++)
                    AppendSequenceRow(entry, reads.items[i]);
            if (grid != null)
                for (int i = 0; i < grid.Count; i++)
                    AppendSequenceGrid(entry, grid[i]);
        }

        private bool CanAppendSequence(SequenceGeneration group)
        {
            if (!group.Live)
                return false;
            if ((group.replayBody != null || WatchesGetters(group.Row)) && TracksCommittedSequences)
                return true;
            RetireSequenceGeneration(group);
            return false;
        }

        // Every row read asks, nearly always outside a sequence.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void NoteSequenceRow(string id)
        {
            if (ActiveSequenceOwners is { } owners)
                NoteSequenceRow(id, owners);
        }

        private void NoteSequenceRow(string id, IReadOnlyList<SequenceGeneration> owners)
        {
            for (int i = 0; i < owners.Count; i++)
            {
                SequenceGeneration group = owners[i];
                // Resolving, unwrapping and reading a field can all report
                // the same row. A newly attached entry resets the hint.
                if (!CanAppendSequence(group) || ReferenceEquals(group.LastRow, id))
                    continue;
                group.LastRow = id;
                foreach (GetterMemoEntry entry in group.Entries)
                    AppendSequenceRow(entry, id);
            }
        }

        private void NoteSequenceGrid(in GridRead read)
        {
            if (ActiveSequenceOwners is not { } owners)
                return;
            for (int i = 0; i < owners.Count; i++)
            {
                SequenceGeneration group = owners[i];
                if (!CanAppendSequence(group))
                    continue;
                foreach (GetterMemoEntry entry in group.Entries)
                    AppendSequenceGrid(entry, read);
            }
        }

        private void AppendSequenceRow(GetterMemoEntry entry, string id)
        {
            if (entry.sequenceRows is null)
            {
                entry.sequenceRows = RentIdSet();
                entry.sequenceRows.Add(entry.key.rowId);
                if (entry.reads is { } previous)
                    for (int i = 0; i < previous.Count; i++)
                        entry.sequenceRows.Add(previous.items[i]);
            }
            if (!entry.sequenceRows.Add(id))
                return;
            (entry.reads ??= RentReadList()).Add(id);
            IndexRowReader(id, entry);
        }

        private void AppendSequenceGrid(GetterMemoEntry entry, in GridRead read)
        {
            if (entry.sequenceGridReads is null)
            {
                entry.sequenceGridReads = new(GridReadIdentity.Instance);
                if (entry.gridReads is { } previous)
                    for (int i = 0; i < previous.Count; i++)
                    {
                        entry.sequenceGridReads.Add(previous[i]);
                    }
            }
            if (!entry.sequenceGridReads.Add(read))
                return;
            (entry.gridReads ??= new GridReadBuffer()).Add(read);
            string grid = read.content.Primitive.GridValueId;
            var reader = new GridMemoReader(entry);
            // Sequence entries flatten their inputs into direct reads.
            IndexDirectGrid(entry, grid, reader);
            if (read.layerId is string layerId)
                IndexGridReader(getterMemoEntriesByLayer, (grid, layerId), reader);
            else if (read.cell is UnityEngine.Vector2Int cell)
                IndexGridReader(getterMemoEntriesByGridCell, new GridCellRead(grid, grid.GetHashCode(), cell, read.tile), reader);
            else
                IndexGridReader(getterMemoEntriesByPlacement, read.placementId, reader);
        }

        private void RetireSequenceGeneration(SequenceGeneration group)
        {
            if (!group.Live)
                return;
            group.Live = false;
            group.replayBody = null;
            if (sequenceGenerations.TryGetValue(group.Row, out var groups))
            {
                groups.Remove(group.Getter);
                if (groups.Count == 0)
                    sequenceGenerations.Remove(group.Row);
            }
            GetterMemoEntry? notify = null;
            foreach (GetterMemoEntry entry in group.Entries)
            {
                entry.sequenceGeneration = null;
                entry.sequenceValues = null;
                if (entry.sequenceRows is { } rows)
                {
                    entry.sequenceRows = null;
                    ReturnIdSet(rows);
                }
                entry.sequenceGridReads = null;
                if (ForgetMemoEntry(entry))
                    notify ??= entry;
            }
            group.Entries.Clear();
            if (notify is not null && HasGetterWatchers)
                QueueGetterChange(notify.key);
        }

        private void RetireSequenceGetter(string row, string getter)
        {
            if (sequenceGenerations.TryGetValue(row, out var groups) && groups.TryGetValue(getter, out var group))
                RetireSequenceGeneration(group);
        }

        private void RetireUnwatchedSequenceRow(string row)
        {
            if (WatchesGetters(row) || !sequenceGenerations.TryGetValue(row, out var groups))
                return;
            // Only this row is visited. Retirement removes entries from its map.
            foreach (SequenceGeneration group in new List<SequenceGeneration>(groups.Values))
                RetireSequenceGeneration(group);
        }
    }
}
