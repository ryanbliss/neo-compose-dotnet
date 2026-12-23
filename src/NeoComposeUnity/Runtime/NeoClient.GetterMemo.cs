// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        // NSProperty getters are pure functions of their receiver row and the
        // rows and grid cells they read, so a result stays valid until one of
        // those changes. Constructed results retain their in-memory identity;
        // scalars, stored row references and derived lists keep their existing
        // representation. A constructed result becomes Session rows only when
        // a caller needs rows, never merely because the memo keeps it.
        //
        // The memo is also the getters' only dependency tracking: dropping an
        // entry because something it read changed is what tells the views
        // watching its receiver row that the getter changed (WatchGetters).
        // The same read index holds effects (P97 §3.1): a change queues an
        // effect where it forgets a getter.

        internal enum DependentKind : byte
        {
            Getter, Effect
        }

        internal readonly struct GetterMemoKey : IEquatable<GetterMemoKey>
        {
            public readonly NeoValueOwnership ownership;
            public readonly string rowId;
            public readonly string memberId;
            public readonly NeoValueOwnership readOwnership;
            public readonly DependentKind kind;
            // Hashed once: every memo lookup hashes the key.
            private readonly int hash;

            public GetterMemoKey(
                NeoValueOwnership ownership,
                string rowId,
                string memberId,
                NeoValueOwnership readOwnership,
                DependentKind kind = DependentKind.Getter)
            {
                this.ownership = ownership;
                this.rowId = rowId;
                this.memberId = memberId;
                this.readOwnership = readOwnership;
                this.kind = kind;
                hash = unchecked(
                    (((rowId.GetHashCode() * 31 + memberId.GetHashCode()) * 31 + (int)ownership) * 31 + (int)readOwnership) * 2
                    + (int)kind);
            }

            public bool Equals(GetterMemoKey other) =>
                hash == other.hash && ownership == other.ownership && readOwnership == other.readOwnership
                && kind == other.kind && rowId == other.rowId && memberId == other.memberId;
            public override bool Equals(object? obj) => obj is GetterMemoKey other && Equals(other);
            public override int GetHashCode() => hash;
        }

        // The instance whose string field a read is resolving, from the
        // field's dispatch to the string's text variables. Armed for one
        // read: the dispatch arms it, and the resolve takes it. Arming is
        // a flag because it costs no GC write barrier; the reference stays
        // until another instance's read replaces it.
        internal NeoScript.NSGetterEvaluator.RowReference? textReceiver;
        // The record the read took the field from, which the variables read as `this`.
        internal object? textReceiverThis;
        internal bool textReceiverArmed;

        // A class, so a hit hands back one reference: copying a struct of
        // references out of the table costs a GC write barrier per field.
        internal class GetterMemoEntry
        {
            internal GetterSchedule? schedule => (this as TimedGetterEntry)?.timer;

            // Only mutable vector results need a fresh value on each memo hit.
            internal bool copyScalar;
            internal object? ReadScalar() => copyScalar ? NeoScript.NSGetterEvaluator.GetterScalarCopy(scalar) : scalar;
            public object? scalar;
            public NeoScript.NSGetterEvaluator.RowReference? row;
            // A container recipe keeps shared entry identities and live slot origins.
            // Derived containers are rebuilt for each caller.
            public NeoScript.NSGetterEvaluator.MemoizedCollection? list;
            // The rows and grid cells the evaluation read, each once, in order.
            // They are the entry's invalidation set, and a hit under dependency
            // capture (an NSProperty compute) reports them as the evaluation
            // would have.
            public IdBuffer? reads;
            public GridReadBuffer? gridReads;
            // The result's own ids: its shared read key, or its rows. A
            // caller's write to them forgets the entry. Each evaluation
            // returns a new result, so they stay out of reads, which a
            // revival compares.
            internal IdBuffer? ownResult;
            // Every value id the evaluation reported to a dependency capture
            // (an animation segment source, a nested constructor). A hit
            // reports the same ids, so a capture sees exactly what the
            // evaluation would have told it. Null when no capture listened:
            // the entry then answers only reads no capture observes.
            public string[]? valueReads;
            // Set once the memo forgets the entry: something it read changed,
            // or a read is replacing it. A row reference that kept it skips
            // it; a forgotten entry never hits until the memo revives it.
            public bool forgotten;
            // The getter capture this entry's reads were last replayed into.
            public long replayedIn;
            internal int orderSlot;
            public GetterMemoKey key;
            // A forgotten entry stays in the memo, retired, with its reads
            // and the index lists that hold it. Evaluating the getter again
            // over the same rows and cells revives it, indexing nothing. Grid
            // readers are numbered by generation, so a new set of grid reads
            // leaves the old ones dead in their lists.
            public int rowMemberships;
            public int gridMemberships;
            public int gridGeneration;
            // Out of the memo for good: a change to a row it read dropped a
            // list holding it, or a new entry replaced it.
            public bool abandoned;
            // A watched getter whose result the memo can't keep, or whose
            // read failed, still keeps its reads, so a change reaches its
            // watchers. It never hits.
            public bool valueless;
            internal SequenceGeneration? sequenceGeneration;
            internal List<object?>? sequenceValues;
            internal HashSet<string>? sequenceRows;
            internal HashSet<GridRead>? sequenceGridReads;
            // A getter with tracked dependencies can itself be a node. `reads` then holds
            // only the rows it read itself (its index set), and replayReads
            // every row, for enclosing captures that fold.
            internal IdBuffer? replayReads;
            internal List<DependencyEdge>? deps;
            internal List<(GetterMemoEntry dependent, int generation)>? dependents;
            internal int dependentsCompactAt;
            // A verified node's grid reads with the cells its dependencies
            // read now, for enclosing captures that fold.
            internal GridReadBuffer? replayGridReads;
            // Verification updates links without replacing the result. Only a
            // fresh evaluation can invalidate a reader of an opaque result.
            internal long evaluationId;
            internal bool replayStale;
            internal GridSet grids;
            internal long visitedInReplay;
            internal int depGeneration;
            internal bool suspect;
            internal bool node;

            // Keep the entry flags in one byte on ordinary entries.
            [Flags]
            private enum EntryFlags : byte
            {
                Checking = 1,
                Debounce = 2,
                Delayed = 4,
            }

            private EntryFlags flags;
            internal bool verifying
            {
                get => (flags & EntryFlags.Checking) != 0;
                set => SetFlag(EntryFlags.Checking, value);
            }
            internal bool debounce
            {
                get => (flags & EntryFlags.Debounce) != 0;
                set => SetFlag(EntryFlags.Debounce, value);
            }
            // The value may already have been read again while the original
            // change is still waiting for an upstream notification. An equal
            // input leaves the original baseline in place for the next change.
            internal bool delayed
            {
                get => (flags & EntryFlags.Delayed) != 0;
                set => SetFlag(EntryFlags.Delayed, value);
            }

            private void SetFlag(EntryFlags flag, bool value) =>
                flags = value ? flags | flag : flags & ~flag;

            // An entry that read a grid answers only while no grid change is
            // pending: a write can move the grid's indexes before the change
            // that names the cells it moved.
            public bool readsGrid => !grids.Empty;

            internal void ForgetResult()
            {
                forgotten = true;
                copyScalar = false;
                scalar = null;
                row = null;
                list = null;
                valueReads = null;
            }
        }

        // A grid query's read: one cell, or with no cell the receiver's
        // placement. Row reads are bare ids, so the reads nearly every getter
        // records copy a reference rather than this struct.
        internal readonly struct GridRead
        {
            public readonly INeoTileGridContent content;
            public readonly UnityEngine.Vector2Int? cell;
            public readonly bool tile;
            public readonly string placementId;
            public readonly string? layerId;

            public GridRead(INeoTileGridContent content, string placementId, UnityEngine.Vector2Int? cell, bool tile, string? layerId = null)
            {
                this.content = content;
                this.cell = cell;
                this.tile = tile;
                this.placementId = placementId;
                this.layerId = layerId;
            }
        }

        // A grid cell a getter queried, named the way a grid change names it.
        // The caller hashes the grid id once for all the cells it names.
        private readonly struct GridCellRead : IEquatable<GridCellRead>
        {
            private readonly string grid;
            private readonly UnityEngine.Vector2Int cell;
            private readonly bool tile;
            private readonly int hash;

            public GridCellRead(string grid, int gridHash, UnityEngine.Vector2Int cell, bool tile)
            {
                this.grid = grid;
                this.cell = cell;
                this.tile = tile;
                hash = unchecked((cell.GetHashCode() * 31 + gridHash) * 2 + (tile ? 1 : 0));
            }

            public bool Equals(GridCellRead other) =>
                hash == other.hash && cell == other.cell && tile == other.tile && grid == other.grid;
            public override bool Equals(object? obj) => obj is GridCellRead other && Equals(other);
            public override int GetHashCode() => hash;
        }

        private readonly Dictionary<GetterMemoKey, GetterMemoEntry> getterMemo = new();
        // The entries that read each row, cell, placement and grid. Lists may
        // still hold abandoned entries and past grid generations, dead
        // members the counts say when to sweep.
        private readonly Dictionary<string, List<GetterMemoEntry>> getterMemoEntriesByRow = new(StringComparer.Ordinal);
        private readonly Dictionary<GridCellRead, List<GridMemoReader>> getterMemoEntriesByGridCell = new();
        // A query reads its receiver's placement, so moving it changes the result.
        private readonly Dictionary<string, List<GridMemoReader>> getterMemoEntriesByPlacement = new(StringComparer.Ordinal);
        private readonly Dictionary<(string grid, string layer), List<GridMemoReader>> getterMemoEntriesByLayer = new();
        private readonly Dictionary<string, List<GridMemoReader>> getterMemoEntriesByGrid = new(StringComparer.Ordinal);
        private readonly HashSet<string> dirtyMemoRows = new(StringComparer.Ordinal);
        private readonly HashSet<GridCellRead> dirtyMemoCells = new();
        private readonly HashSet<string> dirtyMemoPlacements = new(StringComparer.Ordinal);
        private readonly HashSet<(string grid, string layer)> dirtyMemoLayers = new();
        private readonly HashSet<string> dirtyMemoGrids = new(StringComparer.Ordinal);
        private int memoIndexEntries;
        private int deadMemoIndexEntries;
        // Open while a write has changed a grid's indexes but not yet
        // published the change that forgets the getters that read them.
        private int gridChangesPending;
        // ReadTrackedReference and ReadTrackedEntry consume the resolved row.
        // A bare lookup leaves tracking to the eventual consumer.
        private IdBuffer? getterReadCapture;
        // Opened by a capture's first grid read.
        private GridReadBuffer? getterGridReadCapture;
        private HashSet<string>? getterConstructedRows;
        internal bool IsCapturingGetterReads => getterReadCapture is not null;
        internal bool TracksRowReads => IsCapturingGetterReads || ActiveSequenceOwners != null;
        // Appended as read, duplicates and all: only an entry that can hit
        // replays them, so only it pays to make them distinct.
        private IdBuffer? currentGetterValueReadCapture;
        private IdBuffer? getterValueReadCapture
        {
            get => currentGetterValueReadCapture;
            set => SetReadScope(ref currentGetterValueReadCapture, value);
        }
        private readonly IdCompactor distinctIds = new();
        private readonly HashSet<GridRead> distinctGridReads = new(GridReadIdentity.Instance);
        // Every write forgets the getters that read the row and the next
        // evaluation records them again, so the read lists and index lists
        // are recycled instead of reallocated each frame.
        private readonly Stack<IdBuffer> readListPool = new();
        private readonly Stack<GridReadBuffer> gridReadPool = new();
        private readonly Stack<List<GetterMemoEntry>> memoEntryListPool = new();
        private readonly Stack<List<GridMemoReader>> gridMemoReaderListPool = new();

        private readonly struct GridMemoReader
        {
            internal readonly GetterMemoEntry entry;
            internal readonly int generation;

            internal GridMemoReader(GetterMemoEntry entry)
            {
                this.entry = entry;
                generation = entry.gridGeneration;
            }

            internal bool IsLive => generation == entry.gridGeneration;
        }

        internal readonly struct GetterCaptureFrame
        {
            internal readonly IdBuffer? reads;
            internal readonly GridReadBuffer? gridReads;
            internal readonly IdBuffer? valueReads;
            internal readonly HashSet<string>? constructedRows;
            internal readonly long id;
            // Dependency nodes: the capture's own reads and the nodes it read.
            internal readonly bool edges;
            internal readonly List<DependencyEdge>? deps;
            internal readonly long enclosingId;

            internal GetterCaptureFrame(IdBuffer? reads, GridReadBuffer? gridReads, IdBuffer? valueReads, HashSet<string>? constructedRows, long id,
                bool edges = false, List<DependencyEdge>? deps = null, long enclosingId = 0)
            {
                this.reads = reads;
                this.gridReads = gridReads;
                this.valueReads = valueReads;
                this.constructedRows = constructedRows;
                this.id = id;
                this.edges = edges;
                this.deps = deps;
                this.enclosingId = enclosingId;
            }
        }

        // Numbers each capture, so a reader can tell whether a row is
        // already in the open one. Zero while none is open.
        private long getterCaptureId;

        /// <summary>The open getter capture's id, or 0 outside one.</summary>
        internal long GetterCaptureId => getterCaptureId;
        private long lastGetterCaptureId;
        // A nested call may replace a getter while an enclosing capture
        // still holds an edge to the old evaluation.
        // Native callbacks and verification can suspend a capture without
        // ending it. Keep replaced inputs alive until its edges are consumed.
        private int openGetterCaptures;
        private List<GetterMemoEntry>? retiredDuringCapture;

        /// <summary>
        /// Starts recording reads for a getter being memoized; returns the
        /// enclosing capture. Value ids are recorded only while a dependency
        /// capture listens: most getters are read with none open. A
        /// reads-only capture leaves them to the enclosing one, for a
        /// dependent that keeps only its reads.
        /// </summary>
        internal GetterCaptureFrame BeginGetterReadCapture(bool edges = true, bool readsOnly = false)
        {
            var previous = new GetterCaptureFrame(getterReadCapture, getterGridReadCapture, getterValueReadCapture, getterConstructedRows, getterCaptureId,
                captureEdges, getterDepCapture);
            openGetterCaptures++;
            getterCaptureId = ++lastGetterCaptureId;
            getterConstructedRows = null;
            getterGridReadCapture = null;
            getterReadCapture = RentReadList();
            captureEdges = edges;
            getterDepCapture = null;
            if (!readsOnly && CapturesValueReads)
                getterValueReadCapture = RentReadList();
            return previous;
        }

        private IdBuffer RentReadList() => readListPool.Count != 0 ? readListPool.Pop() : new IdBuffer();

        private void ReturnReadList(IdBuffer ids)
        {
            ids.Clear();
            readListPool.Push(ids);
        }

        private GridReadBuffer OpenGridReadCapture() =>
            getterGridReadCapture ??= RentGridReads();

        private GridReadBuffer RentGridReads() =>
            gridReadPool.Count != 0 ? gridReadPool.Pop() : new GridReadBuffer();

        private bool CapturesValueReads
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => capturedValueReads is not null || getterValueReadCapture is not null;
        }

        /// <summary>
        /// Stops the current capture, folding its reads into the enclosing
        /// one, and returns it. The caller hands it to <see cref="MemoizeGetter"/>
        /// or <see cref="RecycleGetterCapture"/>.
        /// </summary>
        internal GetterCaptureFrame EndGetterReadCapture(GetterCaptureFrame previous)
        {
            // A capture no dependency capture listened to left the value list as it was.
            IdBuffer? valueReads = ReferenceEquals(getterValueReadCapture, previous.valueReads)
                ? null
                : getterValueReadCapture;
            List<DependencyEdge>? deps = getterDepCapture;
            // Accumulating into a freshly constructed result does not make
            // that result an input, and the capture keeps each read once.
            // Compact before enclosing captures inherit the reads, without
            // scanning the Session store.
            if (getterConstructedRows is { } constructed)
            {
                if (getterReadCapture is { } reads)
                    RemoveConstructed(reads, constructed);
                if (valueReads is { } ids)
                    RemoveConstructed(ids, constructed);
            }
            if (getterReadCapture is not null)
                KeepDistinct(getterReadCapture);
            var capture = new GetterCaptureFrame(getterReadCapture, getterGridReadCapture, valueReads, getterConstructedRows, getterCaptureId,
                captureEdges, deps, previous.id);
            openGetterCaptures--;
            if (retiredDuringCapture is { Count: > 0 } retired)
            {
                if (deps != null && !AllCurrent(deps))
                    capture = Flatten(capture);
                if (openGetterCaptures == 0)
                {
                    foreach (var entry in retired)
                        ReleaseMemoInputs(entry);
                    retired.Clear();
                }
            }
            captureEdges = previous.edges;
            getterDepCapture = previous.deps;
            capture.gridReads?.KeepDistinct(distinctGridReads);
            getterConstructedRows = previous.constructedRows;
            getterCaptureId = previous.id;
            getterReadCapture = previous.reads;
            getterGridReadCapture = previous.gridReads;
            getterValueReadCapture = previous.valueReads;
            // A getter reports one dependency when it is memoized. Raw
            // captures have no such step, so forward their reads now.
            if (!capture.edges)
                ForwardReads(capture);
            if (capture.valueReads is { Count: not 0 })
                previous.valueReads?.AddRange(capture.valueReads);
            return capture;
        }

        private void ForwardReads(in GetterCaptureFrame capture)
        {
            if (getterReadCapture == null || getterCaptureId != capture.enclosingId)
                return;
            if (capture.reads is { Count: > 0 } reads)
                getterReadCapture.AddRange(reads);
            if (capture.gridReads != null)
                OpenGridReadCapture().AddRange(capture.gridReads);
        }

        // Only consumers without dependency edges need a flat set. A failed
        // getter can still be watched for the reads that let it recover.
        private GetterCaptureFrame Flatten(GetterCaptureFrame capture)
        {
            if (capture.deps == null || capture.reads == null)
                return capture;
            var grid = capture.gridReads;
            AppendDependencies(capture.deps, capture.reads, ref grid);
            return new GetterCaptureFrame(capture.reads, grid, capture.valueReads, capture.constructedRows,
                capture.id, capture.edges, enclosingId: capture.enclosingId);
        }

        private static void RemoveConstructed(IdBuffer ids, HashSet<string> constructed)
        {
            string[] items = ids.items;
            int kept = 0;
            for (int i = 0; i < ids.Count; i++)
            {
                string id = items[i];
                if (!constructed.Contains(id))
                    items[kept++] = id;
            }
            ids.Truncate(kept);
        }

        // Only eager construction needs row bookkeeping. Detached results
        // neither allocate this set nor publish rows when they enter the memo.
        private void NoteGetterConstruction(List<MemberValue> rows)
        {
            if (getterReadCapture is null)
                return;
            getterConstructedRows ??= new HashSet<string>(StringComparer.Ordinal);
            foreach (MemberValue row in rows)
                getterConstructedRows.Add(row.id);
        }

        internal bool HasSharedGetterAncestor(string valueId)
        {
            // Called only for an already-owned source that would otherwise
            // be rejected. Ordinary parentless imports never walk ancestors.
            HashSet<string> visited = RentIdSet();
            try
            {
                do
                {
                    if (ExistingValueNode(valueId)?.sharedGetterResult == true)
                        return true;
                } while (visited.Add(valueId)
                    && TryFindOwnedParent(NeoValueOwnership.Session, valueId, out valueId!));
                return false;
            }
            finally
            {
                ReturnIdSet(visited);
            }
        }

        // The own ids of the result MemoizeGetter is about to keep for the
        // capture numbered pendingOwnResultCapture.
        private IdBuffer? pendingOwnResult;
        private long pendingOwnResultCapture;

        /// <summary>
        /// A memoized getter's result is shared by every read until a caller
        /// writes to it. The entry listens to the result, so that write
        /// forgets the entry: the writer keeps the old result, and the next
        /// read evaluates a new one. A memo hit costs nothing more.
        /// </summary>
        internal void ReadOwnResult(in GetterCaptureFrame capture, string id)
        {
            if (pendingOwnResultCapture != capture.id)
            {
                pendingOwnResult?.Clear();
                pendingOwnResultCapture = capture.id;
            }
            (pendingOwnResult ??= RentReadList()).Add(id);
        }

        internal void ReadOwnResult(in GetterCaptureFrame capture, NeoScript.NeoScriptObject result) =>
            ReadOwnResult(capture, result.SharedReadKey());

        private IdBuffer? TakeOwnResult(long captureId)
        {
            IdBuffer? ids = pendingOwnResult;
            if (ids is not { Count: not 0 } || pendingOwnResultCapture != captureId)
                return null;
            pendingOwnResult = null;
            return ids;
        }

        /// <summary>
        /// Lists <paramref name="entry"/> under its result's own ids. A
        /// revived entry stops listening to its old result, which a caller
        /// may still hold and write.
        /// </summary>
        private void KeepOwnResult(GetterMemoEntry entry, IdBuffer? ids)
        {
            if (entry.ownResult is { } old)
            {
                entry.ownResult = null;
                for (int i = 0; i < old.Count; i++)
                    UnindexRowReader(old.items[i], entry);
                ReturnReadList(old);
            }
            if (ids is null)
                return;
            KeepDistinct(ids);
            entry.ownResult = ids;
            for (int i = 0; i < ids.Count; i++)
                IndexRowReader(ids.items[i], entry);
        }

        internal void ShareConstructedGetterRow(
            NeoScript.NSGetterEvaluator.RowReference row,
            object? result,
            NeoScript.NSGetterEvaluator.Context ctx,
            GetterCaptureFrame capture,
            bool markEscaped = true)
        {
            if (row.ownership != NeoValueOwnership.Session)
                return;
            if (capture.constructedRows?.Contains(row.valueId) == true)
            {
                if (markEscaped)
                    ctx.allocationTracker.MarkEscaped(result, ctx);
            }
            // A nested getter's shared result is returned again.
            else if (ExistingValueNode(row.valueId)?.sharedGetterResult != true)
                return;
            // Protect the returned owned graph, including a returned child,
            // from adoption by an assignment into a stored member.
            var pending = new Stack<(string valueId, Member? member)>();
            TryInferMemberForValueId(row.valueId, out Member? member);
            pending.Push((row.valueId, member));
            while (pending.Count != 0)
            {
                var next = pending.Pop();
                NeoValueNode? node = ValueNode(next.valueId);
                if (node is null)
                    continue;
                // Initial writes belong to construction. Publish those
                // before installing the result's mutation listener, or
                // they would invalidate the getter that produced it.
                if (scriptWriteBatch != null)
                    ObserveScriptWrites(next.valueId, node);
                node.sharedGetterResult = true;
                ReadOwnResult(in capture, next.valueId);
                if (TryGetValue(NeoValueOwnership.Session, next.valueId, out MemberValue? value))
                    foreach (var child in EnumerateOwnedChildLinks(value!, next.member))
                        pending.Push(child);
            }
        }

        /// <summary>
        /// The getters that read <paramref name="id"/> read <paramref name="rows"/>
        /// instead, which now hold what it named.
        /// </summary>
        internal void MoveGetterReaders(string id, List<MemberValue> rows)
        {
            if (!getterMemoEntriesByRow.TryGetValue(id, out List<GetterMemoEntry>? entries))
                return;
            foreach (GetterMemoEntry entry in entries)
            {
                if (entry.abandoned)
                    continue;
                bool own = entry.ownResult?.Contains(id) == true;
                IdBuffer target = own ? entry.ownResult! : entry.reads!;
                foreach (MemberValue row in rows)
                {
                    target.Add(row.id);
                    if (!own)
                        entry.replayReads?.Add(row.id);
                    IndexRowReader(row.id, entry);
                }
            }
        }

        /// <summary>Returns a capture no memo entry kept to the pools.</summary>
        internal void RecycleGetterCapture(GetterCaptureFrame capture)
        {
            if (capture.edges && getterReadCapture != null && getterCaptureId == capture.enclosingId)
            {
                capture = Flatten(capture);
                ForwardReads(capture);
            }
            if (capture.reads is not null)
                ReturnReadList(capture.reads);
            if (capture.gridReads is not null)
                ReturnGridReads(capture.gridReads);
            if (capture.valueReads is not null)
                ReturnReadList(capture.valueReads);
        }

        private void ReturnGridReads(GridReadBuffer reads)
        {
            reads.Clear();
            gridReadPool.Push(reads);
        }

        /// <summary>A value-store read, reported to the active dependency captures.</summary>
        // Every row read lands here, mostly with no capture open, so the
        // check inlines into the reader.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void NoteValueRead(string id, NeoValueNode? node = null)
        {
            if (readScopes == 0)
                return;
            SetRemovals?.Observe(id);
            NoteSequenceRow(id);
            if (CommittableScriptWrites is { } batch && batch.Touches(id, node))
                CommitTouched(batch, id);
            CaptureValueRead(id);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CaptureValueRead(string id)
        {
            if (capturedValueReads is null && getterValueReadCapture is null)
                return;
            ConsumedValueReads?.Add(id);
            getterValueReadCapture?.Add(id);
            if (readFrame is not null)
                NoteMutableRead(id);
        }

        /// <summary>
        /// A read of what a held script batch holds pending, reported to the
        /// active captures without committing it.
        /// </summary>
        internal void NotePendingRead(string id, NeoValueNode? node = null)
        {
            NoteSequenceRow(id);
            ConsumedValueReads?.Add(id);
            getterValueReadCapture?.Add(id);
            if (readFrame is not null)
                NoteMutableRead(id);
            CaptureRowRead(id, node);
        }

        // A value lookup and its dependency capture share one visibility
        // decision. Only a read of a changed row can publish the batch.
        private MemberValue? ObserveValue(string id, ref NeoValueNode? node, NeoValueOwnership? ownership)
        {
            var pending = BindForRead(id, ref node, ownership);
            if (pending == null && readScopes != 0)
                CaptureCommittedRead(id);
            return pending;
        }

        private MemberValue? BindForRead(string id, ref NeoValueNode? node, NeoValueOwnership? ownership)
        {
            SetRemovals?.Observe(id);
            if (node is not { live: true })
                node = ValueNode(id);
            if (CommittableScriptWrites is { } batch && batch.Touches(id, node))
            {
                if (PendingLeaf(id, ownership, node) is { } pending)
                    return pending;
                CommitTouched(batch, id);
                node = ValueNode(id);
            }
            return null;
        }

        private void CaptureCommittedRead(string id)
        {
            NoteSequenceRow(id);
            CaptureValueRead(id);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void NoteRowRead(MemberValue row, NeoValueNode? node)
        {
            if (readScopes == 0 && getterReadCapture == null)
                return;
            if (node?.id != row.id)
                node = null;
            if (RequiresObservation(row.id, node) || NeedsGetterRead(node))
                ObserveRow(row.id, node, row);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void NoteRowRead(string id, NeoValueNode? node = null)
        {
            if (RequiresObservation(id, node) || NeedsGetterRead(node))
                ObserveRow(id, node, null);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool NeedsGetterRead(NeoValueNode? node) =>
            getterReadCapture != null && (node == null || node.capturedIn != getterCaptureId);

        private void ObserveRow(string id, NeoValueNode? node, MemberValue? row)
        {
            SetRemovals?.Observe(id);
            if (CommittableScriptWrites is { } batch && batch.Touches(id, node))
            {
                // The value lookup already recorded a pending leaf.
                if (row != null && batch.SuppliesLeaf(row))
                    return;
                CommitTouched(batch, id);
            }
            NoteSequenceRow(id);
            CaptureRowRead(id, node);
        }

        /// <summary>Resolves a script value and records its row as a getter input.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal MemberValue? ReadTrackedReference(string id, ref NeoValueNode? node, NeoValueOwnership ownership)
        {
            var row = ReadReplayReference(id, ref node, ownership);
            if (row != null)
                NoteResolvedRow(id, row, node);
            return row;
        }

        /// <summary>Reads and tracks the current entry, leaving a missing entry to its retained snapshot.</summary>
        internal MemberValue? ReadTrackedEntry(NeoValueOwnership ownership, string id, ref NeoValueNode? node)
        {
            var row = ReadOwnRow(ownership, id, ref node);
            if (row != null)
                NoteResolvedRow(id, row, node);
            return row;
        }

        // ReadReplayReference and ReadOwnRow already settle pending writes and
        // report sequence reads. A candidate or constructor can supply a row
        // directly, so keep full observation there.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void NoteResolvedRow(string id, MemberValue row, NeoValueNode? node)
        {
            if (readScopes != 0 && (ReadsCandidate || ReadsConstruction))
                NoteRowRead(row, node);
            else if (getterReadCapture != null)
                // Use the same string as NotePendingRead, even before a node exists.
                CaptureRowRead(id, node);
        }

        // Like the random seed, localization is one input to the read index.
        // Reuse its dependency edges so nested readers and their watchers
        // follow locale changes without checking a revision on every memo hit.
        internal const string LocaleDependency = "\0localization";
        internal long LocalizationReads
        {
            get; private set;
        }

        internal NeoLocalization ReadLocalization()
        {
            LocalizationReads++;
            NoteRowRead(LocaleDependency);
            return Localization;
        }

        private void InvalidateLocalizedReads() => InvalidateGetterMemoForRow(LocaleDependency);

        private void CaptureRowRead(string id, NeoValueNode? node)
        {
            if (getterReadCapture is { } reads && (node == null || node.capturedIn != getterCaptureId))
            {
                if (node != null)
                    node.capturedIn = getterCaptureId;
                RecordRowRead(reads, id);
            }
        }

        internal void NoteValueReads(IEnumerable<string> ids)
        {
            if (ActiveSequenceOwners is not null)
                foreach (string id in ids)
                    NoteSequenceRow(id);
            ConsumedValueReads?.UnionWith(ids);
            getterValueReadCapture?.AddRange(ids);
            if (readFrame is not null)
                foreach (string id in ids)
                    NoteMutableRead(id);
        }

        private static void RecordRowRead(IdBuffer reads, string rowId)
        {
            // A member read notes its receiver before each child; a repeat of
            // the previous read adds nothing to the invalidation set.
            int count = reads.Count;
            if (count != 0 && ReferenceEquals(reads.items[count - 1], rowId))
                return;
            reads.Add(rowId);
        }

        internal void NoteGridRead(INeoTileGridContent content, string placementId, UnityEngine.Vector2Int? cell, bool tile)
        {
            var read = new GridRead(content, placementId, cell, tile);
            NoteSequenceGrid(read);
            if (getterReadCapture is not null)
                OpenGridReadCapture().Add(read);
        }

        internal void NoteGridLayerRead(INeoTileGridContent content, string layerId, bool tile)
        {
            var read = new GridRead(content, content.Primitive.GridValueId, null, tile, layerId);
            NoteSequenceGrid(read);
            if (getterReadCapture is not null)
                OpenGridReadCapture().Add(read);
        }

        /// <summary>Reports a memoized getter's recorded reads as if it had run.</summary>
        // Every memo hit calls this, and usually nothing observes its reads.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void ReplayGetterReads(GetterMemoEntry entry)
        {
            if (ActiveSequenceOwners is not null || getterReadCapture is not null
                || capturedValueReads is not null || getterValueReadCapture is not null)
                ReplayObservedGetterReads(entry);
        }

        private void ReplayObservedGetterReads(GetterMemoEntry entry)
        {
            if (ActiveSequenceOwners is { } owners)
            {
                if (entry.replayStale)
                    RefreshReplay(entry);
                // A memo replay cannot run user code between individual reads.
                // Check the owning generation once for the whole dependency set.
                for (int i = 0; i < owners.Count; i++)
                {
                    var group = owners[i];
                    if (CanAppendSequence(group))
                        foreach (var sink in group.Entries)
                            AppendSequenceReads(sink, entry.replayReads ?? entry.reads, entry.replayGridReads ?? entry.gridReads);
                }
            }
            if (getterReadCapture is null && capturedValueReads is null && getterValueReadCapture is null)
                return;
            if (entry.valueReads is { } ids && (capturedValueReads is not null || getterValueReadCapture is not null))
            {
                // Only a getter capture is open: it takes the ids as they are.
                if (capturedValueReads is null && scriptWriteBatch is null)
                    getterValueReadCapture!.AddRange(ids);
                else
                    foreach (string id in ids)
                        NoteValueRead(id);
            }
            // A capture already holds the reads of an entry it replayed.
            if (getterReadCapture is null)
                return;
            if (entry.replayedIn == getterCaptureId)
            {
                if (entry.orderSlot != 0)
                {
                    repeatedOrderSlot = entry.orderSlot;
                    getterDepCapture![entry.orderSlot - 1].RepeatRead();
                }
                return;
            }
            entry.orderSlot = 0;
            entry.replayedIn = getterCaptureId;
            if (captureEdges && entry.node)
            {
                (getterDepCapture ??= new List<DependencyEdge>()).Add(new DependencyEdge(entry, SnapshotGetterValue(entry)));
                return;
            }
            AppendReplay(entry);
        }

        private void AppendReplay(GetterMemoEntry entry)
        {
            if (entry.replayStale)
                RefreshReplay(entry);
            if ((entry.replayReads ?? entry.reads) is { } replay)
                getterReadCapture!.AddRange(replay);
            if ((entry.replayGridReads ?? entry.gridReads) is { } gridReads)
                OpenGridReadCapture().AddRange(gridReads);
        }

        /// <summary>
        /// False while any read must observe proposed rather than committed
        /// state, or committed rather than a held script batch's pending
        /// state, as a plan commit under one does. Dependency captures (<see cref="CaptureValueReads"/>)
        /// do not disable memoization: a hit replays the entry's recorded reads.
        /// </summary>
        internal bool CanMemoizeGetters
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                return !Random.IsContentScope && SetRemovals is null && candidateReplay is null
                    && candidateReadPlan is null
                    && replayAllocationScope is null
                    && !isReplayingVirtualInstance
                    && commitsUnderScriptBatch == 0
                    && (departedReads == DepartedReads.None || departedNodes.Count == 0);
            }
        }

        internal GetterMemoEntry? FindMemoizedGetter(GetterMemoKey key) => FindMemoizedGetter(key, out _);

        /// <summary>
        /// Also says whether evaluating <paramref name="key"/> again can skip
        /// a capture of its own: a live valueless entry already holds its
        /// reads, so none changed and the result again can't be kept. An
        /// enclosing capture still records the reads as they happen.
        /// </summary>
        internal GetterMemoEntry? FindMemoizedGetter(GetterMemoKey key, out bool holdsValuelessReads)
        {
            holdsValuelessReads = false;
            if (!getterMemo.TryGetValue(key, out GetterMemoEntry? entry) || entry.forgotten)
                return null;
            if (entry.suspect && !VerifySuspect(entry))
                return null;
            if (entry.valueless)
            {
                holdsValuelessReads = HoldsCurrentReads(entry);
                return null;
            }
            if (entry.valueReads is null && CapturesValueReads)
                return null;
            return entry.readsGrid ? CurrentGridReader(key, entry) : entry;
        }

        /// <summary>
        /// Whether an entry a caller kept (a node's or row reference's slot)
        /// still answers without asking the memo: one that read a grid must
        /// ask while a grid input is pending, and one
        /// that kept no value ids while a dependency capture listens.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool HoldsCurrentReads(GetterMemoEntry entry) =>
            !entry.suspect
            && (!entry.readsGrid || (gridChangesPending == 0 && !PendingGridRead(entry)))
            && (entry.valueReads is not null || entry.valueless || !CapturesValueReads);

        // A getter can read thousands of cells and nested getters in one
        // grid. A publication check only needs the distinct grid ids.
        // Most sets contain just one id. Larger ones use the same immutable
        // index as list snapshots, so a checkpoint never aliases a mutable set.
        internal readonly struct GridSet
        {
            private readonly object? ids;

            private GridSet(object ids) => this.ids = ids;

            internal bool Empty => ids == null;

            internal GridSet With(string id)
            {
                if (ids is Membership several)
                    return new GridSet(several.Set(id, true));
                if (ids is string single)
                    return single == id ? this : new GridSet(Membership.Pair(single, id));
                return new GridSet(id);
            }

            internal GridSet Union(GridSet input)
            {
                if (Empty)
                    return input;
                if (input.ids is string single)
                    return With(single);
                if (input.ids is not Membership several || ReferenceEquals(ids, input.ids))
                    return this;
                if (ids is string current)
                    return input.With(current);
                return ids is Membership own && own.Count < several.Count ? input.Include(own) : Include(several);
            }

            private GridSet Include(Membership page)
            {
                if (page.Split(out var left, out var right))
                    return Include(left).Include(right);
                var result = this;
                foreach (string id in page.Page)
                    result = result.With(id);
                return result;
            }

            internal bool Contains(string id) => ids is Membership several ? several.Contains(id) : (string?)ids == id;

            internal bool Pending(NeoWriteBatch batch)
            {
                if (ids is string single)
                    return batch.Affects(single);
                return ids is Membership several && Pending(several, batch);
            }

            private static bool Pending(Membership page, NeoWriteBatch batch)
            {
                if (page.Split(out var left, out var right))
                    return Pending(left, batch) || Pending(right, batch);
                foreach (string id in page.Page)
                    if (batch.Affects(id))
                        return true;
                return false;
            }
        }

        private bool PendingGridRead(GetterMemoEntry entry) =>
            CommittableScriptWrites is { AffectsGrid: true } batch && entry.grids.Pending(batch);

        private GetterMemoEntry? CurrentGridReader(GetterMemoKey key, GetterMemoEntry entry)
        {
            // The grid's indexes already changed, but the change that
            // forgets what read them is not yet published.
            if (gridChangesPending != 0)
                return null;
            if (!PendingGridRead(entry))
                return entry;
            // The batch forgets the getters that read what it touches, but a
            // grid query reads through indexes it can't name.
            CommitScriptWritesForGrid();
            return getterMemo.TryGetValue(key, out var refreshed) && !refreshed.forgotten && !refreshed.valueless ? refreshed : null;
        }

        /// <summary>
        /// Memoizes a getter's result and returns the entry, or null while a
        /// pending grid change holds the entry it would replace.
        /// </summary>
        internal GetterMemoEntry? MemoizeGetter(
            GetterMemoKey key,
            object? scalar,
            NeoScript.NSGetterEvaluator.RowReference? row,
            GetterCaptureFrame capture,
            NeoScript.NSGetterEvaluator.MemoizedCollection? list = null)
        {
            IdBuffer? ownResult = TakeOwnResult(capture.id);
            if (scalar is NeoScript.NeoScriptObject { sharedGetterResult: true } result)
                (ownResult ??= RentReadList()).Add(result.SharedReadKey());
            // A hit on a nested getter reads the result it shares, where its
            // evaluation read nothing. The entry listens to its own result
            // anyway, so reads leave it out and compare alike either way.
            if (ownResult is not null)
            {
                if (capture.reads is { Count: not 0 } reads)
                    RemoveOwnResult(reads, ownResult);
            }
            GetterMemoEntry? entry = Memoize(key, capture, valueless: false, scalar, row, list);
            if (entry is null)
            {
                if (ownResult is not null)
                    ReturnReadList(ownResult);
                return null;
            }
            KeepOwnResult(entry, ownResult);
            entry.copyScalar = scalar is NeoVector2Value;
            entry.scalar = scalar;
            entry.row = row;
            entry.list = list;
            return entry;
        }

        /// <summary>
        /// Keeps the reads of a getter whose result the memo can't keep, for
        /// the views watching its receiver; recycles them when none does.
        /// </summary>
        internal void MemoizeGetterReads(GetterMemoKey key, GetterCaptureFrame capture)
        {
            // A live entry stays even where it can't vouch for its reads: a
            // pending grid change refuses a new entry and forgets this one,
            // and committing a held batch forgets it if it touched what it read.
            if (!WatchesGetters(key.rowId)
                || (getterMemo.TryGetValue(key, out GetterMemoEntry? kept) && !kept.forgotten && kept.valueless))
                RecycleGetterCapture(capture);
            else
                Memoize(key, capture, valueless: true);
        }

        // Copies out each id's first occurrence; the caller clears ids.
        private string[] Distinct(IdBuffer ids)
        {
            distinctIds.KeepDistinct(ids);
            return ids.ToArray();
        }

        // A capture holds every nested read, a row once per member read
        // through it. The entry keeps each read once, so indexing, forgetting
        // and every replay into an enclosing capture walk only distinct ones.
        private void KeepDistinct(IdBuffer reads) => distinctIds.KeepDistinct(reads);

        /// <summary>
        /// The grid reads a capture recorded, in order. An array rather than
        /// a List, so a scan compares reads in place: copying one out copies
        /// its references, each behind a GC write barrier.
        /// </summary>
        internal sealed class GridReadBuffer
        {
            // A getter's few queries mostly reread the same cells, so a
            // capture this small scans its kept reads rather than hashing.
            private const int ScannedDistinctLimit = 32;

            internal GridSet IndexedGrids;
            private GridRead[] items = new GridRead[8];
            private int count;

            internal int Count => count;

            internal ref readonly GridRead this[int index] => ref items[index];

            internal void Add(in GridRead read)
            {
                if (count == items.Length)
                    Array.Resize(ref items, count * 2);
                items[count++] = read;
            }

            internal void AddRange(GridReadBuffer reads)
            {
                int needed = count + reads.count;
                if (needed > items.Length)
                {
                    int size = items.Length * 2;
                    while (size < needed)
                        size *= 2;
                    Array.Resize(ref items, size);
                }
                Array.Copy(reads.items, 0, items, count, reads.count);
                count = needed;
            }

            /// <summary>Compacts each read's first occurrence to the front.</summary>
            internal void KeepDistinct(HashSet<GridRead> seen)
            {
                int kept = 0;
                for (int i = 0; i < count; i++)
                {
                    ref readonly GridRead read = ref items[i];
                    if (count <= ScannedDistinctLimit ? Holds(read, kept) : !seen.Add(read))
                        continue;
                    if (kept != i)
                        items[kept] = read;
                    kept++;
                }
                seen.Clear();
                Array.Clear(items, kept, count - kept);
                count = kept;
            }

            // Whether the first `length` reads hold one equal to read.
            private bool Holds(in GridRead read, int length)
            {
                for (int i = 0; i < length; i++)
                {
                    if (Same(items[i], read))
                        return true;
                }
                return false;
            }

            internal bool SameReads(GridReadBuffer other)
            {
                if (other.count != count)
                    return false;
                for (int i = 0; i < count; i++)
                {
                    if (!Same(items[i], other.items[i]))
                        return false;
                }
                return true;
            }

            internal static bool Same(in GridRead x, in GridRead y) =>
                ReferenceEquals(x.placementId, y.placementId) && ReferenceEquals(x.content, y.content) && x.cell == y.cell && x.tile == y.tile && x.layerId == y.layerId;

            internal void Clear()
            {
                Array.Clear(items, 0, count);
                IndexedGrids = default;
                count = 0;
            }
        }

        /// <summary>
        /// The ids a capture recorded, in order. A sealed buffer rather than a
        /// List: Mono shares List code across reference types and inlines
        /// none of its calls, and every row read appends here.
        /// </summary>
        internal sealed class IdBuffer
        {
            internal string[] items = new string[16];
            private int count;

            internal int Count => count;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal void Add(string id)
            {
                if (count == items.Length)
                    Array.Resize(ref items, count * 2);
                items[count++] = id;
            }

            internal void AddRange(IdBuffer ids) => AddRange(ids.items, ids.count);

            internal void AddRange(string[] ids) => AddRange(ids, ids.Length);

            internal void AddRange(IEnumerable<string> ids)
            {
                foreach (string id in ids)
                    Add(id);
            }

            internal void AddRange(string[] ids, int length)
            {
                int needed = count + length;
                if (needed > items.Length)
                {
                    int size = items.Length * 2;
                    while (size < needed)
                        size *= 2;
                    Array.Resize(ref items, size);
                }
                Array.Copy(ids, 0, items, count, length);
                count = needed;
            }

            internal bool Contains(string id) => Array.IndexOf(items, id, 0, count) >= 0;

            internal string[] ToArray()
            {
                var ids = new string[count];
                Array.Copy(items, ids, count);
                return ids;
            }

            /// <summary>Keeps the first <paramref name="kept"/> ids.</summary>
            internal void Truncate(int kept)
            {
                Array.Clear(items, kept, count - kept);
                count = kept;
            }

            internal void Clear() => Truncate(0);
        }

        // Compacts each id's first occurrence to the front of a list. Ids
        // compare by reference: rows and values are read through the ids they
        // store, so one row's reads share one string, and nothing hashes its
        // characters. An id read through a copy is merely kept twice. Open
        // addressing over a table at most half full that holds kept
        // positions stamped by pass, so a pass stores no references, which
        // each cost a write barrier, and clears nothing.
        private sealed class IdCompactor
        {
            private int[] positions = new int[256];
            private int[] passes = new int[256];
            private int pass;

            internal void KeepDistinct(IdBuffer buffer)
            {
                string[] ids = buffer.items;
                int count = buffer.Count;
                int size = positions.Length;
                while (size < count * 2)
                    size *= 2;
                if (size != positions.Length)
                {
                    positions = new int[size];
                    passes = new int[size];
                    pass = 0;
                }
                if (++pass == int.MaxValue)
                {
                    Array.Clear(passes, 0, passes.Length);
                    pass = 1;
                }
                int mask = size - 1;
                int kept = 0;
                for (int i = 0; i < count; i++)
                {
                    string id = ids[i];
                    int slot = RuntimeHelpers.GetHashCode(id) & mask;
                    while (passes[slot] == pass && !ReferenceEquals(ids[positions[slot]], id))
                        slot = (slot + 1) & mask;
                    if (passes[slot] == pass)
                        continue;
                    passes[slot] = pass;
                    positions[slot] = kept;
                    if (kept != i)
                        ids[kept] = id;
                    kept++;
                }
                buffer.Truncate(kept);
            }
        }

        private sealed class GridReadIdentity : IEqualityComparer<GridRead>
        {
            internal static readonly GridReadIdentity Instance = new();

            public bool Equals(GridRead x, GridRead y) => GridReadBuffer.Same(x, y);

            public int GetHashCode(GridRead read) => unchecked(
                RuntimeHelpers.GetHashCode(read.placementId) * 31 + (read.cell?.GetHashCode() ?? 0));
        }

        // Returns the entry for the caller to fill with the result.
        private GetterMemoEntry? Memoize(GetterMemoKey key, GetterCaptureFrame capture, bool valueless,
            object? scalar = null, NeoScript.NSGetterEvaluator.RowReference? row = null, NeoScript.NSGetterEvaluator.MemoizedCollection? list = null)
        {
            getterMemo.TryGetValue(key, out GetterMemoEntry? entry);
            // Even a constructed result can stay cached when its inputs
            // still answer the same. A reader needs one edge even for a
            // getter with only direct reads, instead of copying every row.
            NSPropertyMember? property = null;
            bool node = capture.edges && key.kind == DependentKind.Getter
                && TryGetMember(key.memberId, out property) && !valueless
                && (capture.deps == null || AllCurrent(capture.deps));
            if (!node)
                capture = Flatten(capture);
            // The pending change must still find the entry that read the old
            // grid, to forget it and tell its watchers.
            if (gridChangesPending != 0 && entry is { forgotten: false, readsGrid: true })
            {
                RecycleGetterCapture(capture);
                return null;
            }
            string[]? valueReads = null;
            if (capture.valueReads is not null)
            {
                // A valueless entry never hits, so nothing replays its ids.
                if (!valueless)
                    valueReads = capture.valueReads.Count != 0 ? Distinct(capture.valueReads) : Array.Empty<string>();
                ReturnReadList(capture.valueReads);
            }
            // Whoever kept an entry that held a value answers from it, so it
            // never comes back valueless.
            if (valueless && entry is { valueless: false })
            {
                DropDependent(entry);
                entry = null;
            }
            if (capture.edges && !node)
                ForwardReads(capture);
            GetterValueSnapshot nodeValue = node ? SnapshotGetterValue(key.memberId, scalar, row, list) : default;
            GetterMemoEntry dependent = IndexDependent(key, entry, capture, property);
            dependent.evaluationId = capture.id;
            if (!ReferenceEquals(dependent, entry))
                getterMemo[key] = dependent;
            if (node || dependent.node || dependent.deps != null)
                LinkDependencies(dependent, node, node ? capture.deps : null);
            if (node && getterReadCapture != null && getterCaptureId == capture.enclosingId)
            {
                dependent.replayedIn = getterCaptureId;
                dependent.orderSlot = 0;
                if (captureEdges)
                    (getterDepCapture ??= new List<DependencyEdge>()).Add(new DependencyEdge(dependent, nodeValue));
                else
                    AppendReplay(dependent);
            }
            dependent.valueless = valueless;
            dependent.valueReads = valueReads;
            return dependent;
        }

        /// <summary>
        /// Indexes a capture's reads, keeping existing subscriptions when possible.
        /// The returned entry owns the capture's read lists.
        /// </summary>
        private GetterMemoEntry IndexDependent(GetterMemoKey key, GetterMemoEntry? previous, GetterCaptureFrame capture, NSPropertyMember? property = null)
        {
            IdBuffer? reads = capture.reads;
            if (reads is { Count: 0 })
            {
                ReturnReadList(reads);
                reads = null;
            }
            GetterMemoEntry entry;
            if (previous is not null)
                ForgetMemoEntry(previous);
            if (previous is not null && ReuseRowReaders(previous, reads))
            {
                entry = previous;
                entry.forgotten = false;
            }
            else
            {
                if (previous is not null)
                    AbandonMemoEntry(previous);
                entry = property?.memo is NeoEffectKind.Throttle or NeoEffectKind.Debounce
                    ? new TimedGetterEntry(property)
                    : new GetterMemoEntry();
                entry.key = key;
                entry.reads = reads;
                // An effect depends on what it read alone (P97 §3.1).
                if (key.kind == DependentKind.Getter)
                    IndexRowReader(key.rowId, entry);
                if (reads is not null)
                {
                    string[] ids = reads.items;
                    for (int i = 0; i < reads.Count; i++)
                        IndexRowReader(ids[i], entry);
                }
            }
            if (ReferenceEquals(entry, previous) && SameGridReads(entry.gridReads, capture.gridReads))
            {
                if (entry.deps != null)
                    entry.grids = entry.gridReads?.IndexedGrids ?? default;
                // The grid lists still hold the entry too.
                if (capture.gridReads is not null)
                    ReturnGridReads(capture.gridReads);
            }
            else
            {
                DropGridReaders(entry);
                entry.grids = default;
                entry.gridReads = capture.gridReads;
                if (entry.gridReads is not null)
                    IndexGridReads(entry);
            }
            if (deadMemoIndexEntries > MinDeadMemoIndexSweep && deadMemoIndexEntries * 2 > memoIndexEntries)
                SweepMemoIndexes();
            return entry;
        }

        /// <summary>Takes an entry out of every index for good.</summary>
        private void DropDependent(GetterMemoEntry entry)
        {
            ForgetMemoEntry(entry);
            AbandonMemoEntry(entry);
        }

        // An effect has no readers of its own. Keep its row subscriptions
        // through branch and loop changes. A getter, on the other hand, can
        // still supply its old inputs to an enclosing capture.
        private bool ReuseRowReaders(GetterMemoEntry entry, IdBuffer? reads)
        {
            IdBuffer? old = entry.reads;
            bool tracked = entry.key.kind == DependentKind.Effect || entry.schedule != null || entry.delayed;
            if (old == null || reads == null)
            {
                if (old == reads)
                    return true;
                if (!tracked)
                    return false;
                if (old != null)
                {
                    for (int i = 0; i < old.Count; i++)
                        UnindexRowReader(old.items[i], entry);
                    ReturnReadList(old);
                }
                if (reads != null)
                    for (int i = 0; i < reads.Count; i++)
                        IndexRowReader(reads.items[i], entry);
                entry.reads = reads;
                return true;
            }
            if (!tracked && old.Count != reads.Count)
                return false;
            int common = Math.Min(old.Count, reads.Count);
            int first = 0;
            while (first < common && old.items[first] == reads.items[first])
                first++;
            if (first == common && old.Count == reads.Count)
            {
                ReturnReadList(reads);
                return true;
            }
            if (!tracked)
                return false;

            int before = old.Count;
            int after = reads.Count;
            while (before > first && after > first && old.items[before - 1] == reads.items[after - 1])
            {
                before--;
                after--;
            }
            if (before == first || after == first)
            {
                for (int i = first; i < before; i++)
                    UnindexRowReader(old.items[i], entry);
                for (int i = first; i < after; i++)
                    IndexRowReader(reads.items[i], entry);
            }
            else
                ReplaceRowReaders(entry, old.items.AsSpan(first, before - first), reads.items.AsSpan(first, after - first));
            entry.reads = reads;
            ReturnReadList(old);
            return true;
        }

        // KeepDistinct compacts by reference. Equal ids held as separate
        // strings can have several subscriptions, each of which must balance.
        private Dictionary<string, int>? remainingReaders;

        private void ReplaceRowReaders(GetterMemoEntry entry, ReadOnlySpan<string> before, ReadOnlySpan<string> after)
        {
            var remaining = remainingReaders ??= new(StringComparer.Ordinal);
            foreach (string id in before)
                remaining[id] = remaining.GetValueOrDefault(id) + 1;
            foreach (string id in after)
            {
                if (!remaining.Remove(id, out int count))
                    IndexRowReader(id, entry);
                else if (count > 1)
                    remaining[id] = count - 1;
            }
            foreach (var pair in remaining)
                for (int i = 0; i < pair.Value; i++)
                    UnindexRowReader(pair.Key, entry);
            remaining.Clear();
        }

        private static bool SameGridReads(GridReadBuffer? previous, GridReadBuffer? reads)
        {
            if (previous is null || reads is null)
                return previous is null && reads is null;
            return previous.SameReads(reads);
        }

        private void IndexRowReader(string id, GetterMemoEntry entry)
        {
            if (!getterMemoEntriesByRow.TryGetValue(id, out List<GetterMemoEntry>? entries))
            {
                // Only the first subscription can change the retirement
                // guard. A row installed later checks the reverse index.
                if (rowIndex.TryGetValue(id, out var slot) && slot.row != null && !slot.observed)
                {
                    slot.observed = true;
                    rowIndex[id] = slot;
                }
                getterMemoEntriesByRow[id] = entries = memoEntryListPool.Count != 0
                    ? memoEntryListPool.Pop()
                    : new List<GetterMemoEntry>();
            }
            entries.Add(entry);
            entry.rowMemberships++;
            memoIndexEntries++;
        }

        private void RemoveOwnResult(IdBuffer reads, IdBuffer ownResult)
        {
            // A result is mostly one shared read key; a large row graph is looked up by set.
            HashSet<string>? own = null;
            if (ownResult.Count > 8)
            {
                own = RentIdSet();
                for (int i = 0; i < ownResult.Count; i++)
                    own.Add(ownResult.items[i]);
            }
            string[] items = reads.items;
            int kept = 0;
            for (int i = 0; i < reads.Count; i++)
            {
                string id = items[i];
                if (!(own?.Contains(id) ?? ownResult.Contains(id)))
                    items[kept++] = id;
            }
            reads.Truncate(kept);
            if (own is not null)
                ReturnIdSet(own);
        }

        private void UnindexRowReader(string id, GetterMemoEntry entry)
        {
            if (!getterMemoEntriesByRow.TryGetValue(id, out List<GetterMemoEntry>? entries) || !entries.Remove(entry))
                return;
            entry.rowMemberships--;
            memoIndexEntries--;
            if (entries.Count != 0)
                return;
            getterMemoEntriesByRow.Remove(id);
            memoEntryListPool.Push(entries);
        }

        private void IndexDirectGrid(GetterMemoEntry entry, string grid, GridMemoReader reader)
        {
            var reads = entry.gridReads!;
            if (reads.IndexedGrids.Contains(grid))
                return;
            reads.IndexedGrids = reads.IndexedGrids.With(grid);
            entry.grids = reads.IndexedGrids;
            IndexGridReader(getterMemoEntriesByGrid, grid, reader);
        }

        private void IndexGridReads(GetterMemoEntry entry)
        {
            var reader = new GridMemoReader(entry);
            string? indexedGrid = null;
            int gridHash = 0;
            GridReadBuffer reads = entry.gridReads!;
            for (int i = 0; i < reads.Count; i++)
            {
                ref readonly GridRead read = ref reads[i];
                string grid = read.content.Primitive.GridValueId;
                // A query records each cell under one grid.
                if (!ReferenceEquals(grid, indexedGrid))
                {
                    IndexDirectGrid(entry, grid, reader);
                    indexedGrid = grid;
                    gridHash = grid.GetHashCode();
                }
                if (read.layerId is string layerId)
                    IndexGridReader(getterMemoEntriesByLayer, (grid, layerId), reader);
                else if (read.cell is UnityEngine.Vector2Int cell)
                    IndexGridReader(getterMemoEntriesByGridCell, new GridCellRead(grid, gridHash, cell, read.tile), reader);
                else
                    IndexGridReader(getterMemoEntriesByPlacement, read.placementId, reader);
            }
        }

        private void IndexGridReader<TRead>(Dictionary<TRead, List<GridMemoReader>> index, TRead read, GridMemoReader reader) where TRead : notnull
        {
            if (!index.TryGetValue(read, out List<GridMemoReader>? readers))
                index[read] = readers = gridMemoReaderListPool.Count != 0
                    ? gridMemoReaderListPool.Pop()
                    : new List<GridMemoReader>();
            readers.Add(reader);
            reader.entry.gridMemberships++;
            memoIndexEntries++;
        }

        /// <summary>
        /// Drops a memoized getter without telling its watchers: a read is
        /// replacing it. Returns whether the memo held it.
        /// </summary>
        internal bool ForgetMemoizedGetter(GetterMemoKey key) =>
            getterMemo.TryGetValue(key, out GetterMemoEntry? entry) && ForgetMemoEntry(entry);

        // Retires the entry: the index lists keep it, to revive or until a
        // change to a row it read abandons it, so forgetting costs the same
        // however many rows and cells the getter read.
        private bool ForgetMemoEntry(GetterMemoEntry entry)
        {
            if (entry.sequenceGeneration is { Live: true } group)
            {
                RetireSequenceGeneration(group);
                return true;
            }
            if (entry.forgotten)
                return false;
            entry.ForgetResult();
            entry.suspect = false;
            if (entry.dependents is { Count: not 0 })
                PropagateSuspicion(entry);
            // A revived entry's reads may differ from those a capture still
            // open took from it.
            entry.replayedIn = 0;
            // Nothing replays a forgotten entry. It keeps its reads to compare
            // with the next evaluation's.
            return true;
        }

        // A forgotten entry the memo will not revive; the caller removes or
        // replaces its memo slot. Its readers die.
        private void AbandonMemoEntry(GetterMemoEntry entry)
        {
            if (entry.schedule != null)
                CancelDeadline(entry.schedule);
            entry.abandoned = true;
            // Abandonment removes the last path to a pending notification.
            // Publish before severing its dependent links, even on a miss.
            if (entry.delayed)
            {
                entry.ForgetResult();
                PublishGetterChange(entry);
            }
            if (entry.forgotten)
                entry.dependents = null;
            entry.depGeneration++;
            if (entry.node && openGetterCaptures != 0)
            {
                (retiredDuringCapture ??= new()).Add(entry);
                return;
            }
            ReleaseMemoInputs(entry);
        }

        private void ReleaseMemoInputs(GetterMemoEntry entry)
        {
            ReleaseReplay(entry);
            entry.deps = null;
            deadMemoIndexEntries += entry.rowMemberships;
            if (entry.key.kind == DependentKind.Getter)
                dirtyMemoRows.Add(entry.key.rowId);
            if (entry.reads is { } reads)
            {
                for (int i = 0; i < reads.Count; i++)
                    dirtyMemoRows.Add(reads.items[i]);
                entry.reads = null;
                ReturnReadList(reads);
            }
            if (entry.ownResult is { } ownResult)
            {
                for (int i = 0; i < ownResult.Count; i++)
                    dirtyMemoRows.Add(ownResult.items[i]);
                entry.ownResult = null;
                ReturnReadList(ownResult);
            }
            DropGridReaders(entry);
        }

        // Kills the entry's grid readers where their lists hold them.
        private void DropGridReaders(GetterMemoEntry entry)
        {
            if (entry.gridReads is not { } gridReads)
                return;
            entry.gridReads = null;
            deadMemoIndexEntries += entry.gridMemberships;
            entry.gridMemberships = 0;
            entry.gridGeneration++;
            for (int i = 0; i < gridReads.Count; i++)
            {
                ref readonly GridRead read = ref gridReads[i];
                string grid = read.content.Primitive.GridValueId;
                dirtyMemoGrids.Add(grid);
                if (read.layerId is string layer)
                    dirtyMemoLayers.Add((grid, layer));
                else if (read.cell is UnityEngine.Vector2Int cell)
                    dirtyMemoCells.Add(new GridCellRead(grid, grid.GetHashCode(), cell, read.tile));
                else
                    dirtyMemoPlacements.Add(read.placementId);
            }
            ReturnGridReads(gridReads);
        }

        private const int MinDeadMemoIndexSweep = 4096;

        // Sweep only buckets whose entries died. Unrelated world/catalog reads
        // may dominate the index, and must not make a small interaction pay for
        // scanning every bucket. Retired entries still revive as before.
        private void SweepMemoIndexes()
        {
            SweepMemoIndex(getterMemoEntriesByRow, dirtyMemoRows, entries => entries.RemoveAll(entry => entry.abandoned), memoEntryListPool);
            SweepMemoIndex(getterMemoEntriesByGridCell, dirtyMemoCells, readers => readers.RemoveAll(reader => !reader.IsLive), gridMemoReaderListPool);
            SweepMemoIndex(getterMemoEntriesByPlacement, dirtyMemoPlacements, readers => readers.RemoveAll(reader => !reader.IsLive), gridMemoReaderListPool);
            SweepMemoIndex(getterMemoEntriesByLayer, dirtyMemoLayers, readers => readers.RemoveAll(reader => !reader.IsLive), gridMemoReaderListPool);
            SweepMemoIndex(getterMemoEntriesByGrid, dirtyMemoGrids, readers => readers.RemoveAll(reader => !reader.IsLive), gridMemoReaderListPool);
        }

        private void SweepMemoIndex<TRead, TReader>(
            Dictionary<TRead, List<TReader>> index,
            HashSet<TRead> dirty,
            Func<List<TReader>, int> removeDead,
            Stack<List<TReader>> pool) where TRead : notnull
        {
            foreach (TRead read in dirty)
            {
                if (!index.TryGetValue(read, out List<TReader>? readers))
                    continue;
                DropDeadReaders(removeDead(readers));
                if (readers.Count == 0)
                {
                    index.Remove(read);
                    pool.Push(readers);
                }
            }
            dirty.Clear();
        }

        // Forgetting may re-enter the memo through a watcher, so each pass
        // collects the readers first, into a reused list.
        private readonly List<GetterMemoEntry> memoInvalidationScratch = new();

        /// <summary>Drops every memoized getter that read one of the changed rows.</summary>
        private void InvalidateGetterMemoForRows(IReadOnlyCollection<(NeoValueOwnership ownership, string valueId)> changed,
            bool heldByScript = false, NeoWritePlan? plan = null, CandidateReplay? replay = null)
        {
            if (NeoScript.NSGetterEvaluator.HasStoredEqualityIndexes(this))
                foreach (var (ownership, valueId) in changed)
                    NeoScript.NSGetterEvaluator.InvalidateStoredEquality(this, ownership, valueId);
            // A plan-less script batch holds only leaves already handled
            // by Touch. No row in it can invalidate another getter here.
            if ((!HasReadDependents || heldByScript && plan == null) && !Random.HasStoredInstances)
                return;
            foreach (var (ownership, valueId) in changed)
            {
                ForgetRandomInstance(valueId, ownership);
                // A held leaf becomes visible at Touch. Subsequent writes
                // touch it again and replace its options. A failed batch
                // invalidates provisional reads separately.
                if (!heldByScript || plan != null && !plan.Options((ownership, valueId)).VisibleLeaf)
                    InvalidateRowReaders(valueId, false, plan, replay);
            }
        }

        private void ForgetRandomInstance(string id, NeoValueOwnership ownership)
        {
            if (Random.ForgetInstance(id, ownership))
                InvalidateGetterMemoForRow($"{NeoScript.NeoRandomContract.Seed}:{ownership}:{id}");
        }

        /// <summary>Drops every memoized getter that read one row.</summary>
        internal void InvalidateGetterMemoForRow(string valueId, bool containerChange = false) =>
            InvalidateRowReaders(valueId, containerChange, null, null);

        private void InvalidateRowReaders(string valueId, bool containerChange, NeoWritePlan? plan, CandidateReplay? replay)
        {
            if (!HasReadDependents || !getterMemoEntriesByRow.Remove(valueId, out List<GetterMemoEntry>? entries))
                return;
            // A getter that read the row leaves the memo for good, retired or
            // not: no list would tell a revived entry the row changed again.
            // An effect keeps listening to its last run's reads until it runs
            // again. Timed getters also keep listening between reads, until
            // a change to the receiver itself retires the schedule. A change
            // to its members leaves the receiver and its deadline in place.
            // A plan reports both ends of a membership change. Check for
            // a real write only when a timed getter watches its own id.
            bool MembershipOnly() => containerChange || plan != null && !plan.WritesRow(valueId)
                && (replay == null || !replay.HiddenVirtualIds.Contains(valueId) && !replay.Values.ContainsKey(valueId));
            int kept = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                GetterMemoEntry entry = entries[i];
                if (entry.abandoned)
                    continue;
                if (entry.key.kind == DependentKind.Effect || (entry.schedule != null && (entry.key.rowId != valueId || MembershipOnly())))
                {
                    memoInvalidationScratch.Add(entry);
                    entries[kept++] = entry;
                    continue;
                }
                if (!entry.forgotten && !entry.delayed)
                    memoInvalidationScratch.Add(entry);
                getterMemo.Remove(entry.key);
                AbandonMemoEntry(entry);
            }
            DropDeadReaders(entries.Count - kept);
            KeepListed(getterMemoEntriesByRow, valueId, entries, kept, memoEntryListPool);
            dirtyMemoRows.Remove(valueId);
            ForgetChangedGetters();
        }

        internal bool ReadsGrid(string grid) => HasReadDependents && getterMemoEntriesByGrid.ContainsKey(grid);

        /// <summary>Drops every memoized getter that read a cell or placement the grid change names.</summary>
        internal void InvalidateGetterMemoForGridChange(NeoTileGridChangedArgs change)
        {
            string grid = change.GridValueId;
            if (!HasReadDependents || !getterMemoEntriesByGrid.ContainsKey(grid))
                return;
            int gridHash = grid.GetHashCode();
            IReadOnlyList<NeoObjectLayerChangedArgs> objectLayers = change.ObjectLayers;
            for (int i = 0; i < objectLayers.Count; i++)
            {
                NeoObjectLayerChangedArgs layer = objectLayers[i];
                CollectGridReaders(getterMemoEntriesByLayer, dirtyMemoLayers, (grid, layer.LayerId));
                IReadOnlyList<NeoObjectInstanceId> instances = layer.ChangedInstances;
                for (int j = 0; j < instances.Count; j++)
                    CollectGridReaders(getterMemoEntriesByPlacement, dirtyMemoPlacements, instances[j].Value);
                CollectCellReaders(grid, gridHash, layer.ChangedCells, tile: false);
            }
            IReadOnlyList<NeoTileLayerChangedArgs> tileLayers = change.TileLayers;
            for (int i = 0; i < tileLayers.Count; i++)
            {
                CollectGridReaders(getterMemoEntriesByLayer, dirtyMemoLayers, (grid, tileLayers[i].LayerId));
                CollectCellReaders(grid, gridHash, tileLayers[i].ChangedCells, tile: true);
            }
            ForgetChangedGetters();
        }

        private void CollectCellReaders(string grid, int gridHash, IReadOnlyList<UnityEngine.Vector2Int> cells, bool tile)
        {
            for (int i = 0; i < cells.Count; i++)
                CollectGridReaders(getterMemoEntriesByGridCell, dirtyMemoCells, new GridCellRead(grid, gridHash, cells[i], tile));
        }

        /// <summary>Drops every memoized getter that read a grid whose indexes changed without naming what.</summary>
        internal void InvalidateGetterMemoForGrid(string gridValueId)
        {
            if (!HasReadDependents)
                return;
            CollectGridReaders(getterMemoEntriesByGrid, dirtyMemoGrids, gridValueId);
            ForgetChangedGetters();
        }

        private bool HasReadDependents
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                return getterMemo.Count != 0 || effectsByKey.Count != 0;
            }
        }

        private void CollectGridReaders<TRead>(Dictionary<TRead, List<GridMemoReader>> index, HashSet<TRead> dirty, TRead read) where TRead : notnull
        {
            dirty.Remove(read);
            if (!index.Remove(read, out List<GridMemoReader>? readers))
                return;
            // Every live reader stays listed: a forgotten getter that reads
            // the same cells again revives, and the next change must find it.
            int kept = 0;
            for (int i = 0; i < readers.Count; i++)
            {
                GridMemoReader reader = readers[i];
                if (!reader.IsLive)
                    continue;
                memoInvalidationScratch.Add(reader.entry);
                readers[kept++] = reader;
            }
            DropDeadReaders(readers.Count - kept);
            KeepListed(index, read, readers, kept, gridMemoReaderListPool);
        }

        // Lists the first kept readers again under the key, or recycles the list.
        private static void KeepListed<TRead, TReader>(
            Dictionary<TRead, List<TReader>> index,
            TRead read,
            List<TReader> readers,
            int kept,
            Stack<List<TReader>> pool) where TRead : notnull
        {
            if (kept != 0)
            {
                readers.RemoveRange(kept, readers.Count - kept);
                index.Add(read, readers);
                return;
            }
            readers.Clear();
            pool.Push(readers);
        }

        /// <summary>
        /// Forgets the collected entries, one collected twice once, and tells
        /// the watchers of their receivers; queues the collected effects.
        /// </summary>
        private void ForgetChangedGetters()
        {
            // Released where nothing else holds them: the effects run, then
            // the watchers hear the settled getters.
            HoldGetterChanges();
            try
            {
                for (int i = 0; i < memoInvalidationScratch.Count; i++)
                {
                    GetterMemoEntry entry = memoInvalidationScratch[i];
                    if (entry.key.kind == DependentKind.Effect)
                    {
                        // A forgotten effect already owes a run. Only a
                        // debounce can still move its deadline.
                        if (!entry.forgotten || entry.debounce)
                            QueueEffect(entry.key);
                    }
                    else if (!entry.abandoned && entry.schedule is { } schedule)
                        InvalidateScheduledGetter(schedule);
                    else
                    {
                        GetterValueSnapshot before = getterWatchersByRow.Count != 0
                            && getterWatchersByRow.ContainsKey(entry.key.rowId)
                            ? SnapshotGetterValue(entry)
                            : default;
                        if (ForgetMemoEntry(entry) && HasGetterWatchers && QueueGetterChange(entry.key))
                            NoteGetterBaseline(entry.key, before);
                    }
                }
                memoInvalidationScratch.Clear();
            }
            finally
            {
                ReleaseGetterChanges();
            }
        }

        private void DropDeadReaders(int count)
        {
            memoIndexEntries -= count;
            deadMemoIndexEntries -= count;
        }

        /// <summary>
        /// Drops every memoized getter, telling the watchers of each. Effects
        /// keep their reads: the caller names what changed for them.
        /// </summary>
        internal void InvalidateGetterMemo()
        {
            HoldGetterChanges();
            try
            {
                foreach (GetterMemoEntry entry in getterMemo.Values)
                {
                    if (!entry.delayed && ForgetMemoEntry(entry) && HasGetterWatchers)
                        QueueGetterChange(entry.key);
                    AbandonMemoEntry(entry);
                }
                getterMemo.Clear();
                pendingSuspects.Clear();
                if (effectsByKey.Count != 0)
                    return;
                getterMemoEntriesByRow.Clear();
                getterMemoEntriesByGridCell.Clear();
                getterMemoEntriesByPlacement.Clear();
                getterMemoEntriesByGrid.Clear();
                getterMemoEntriesByLayer.Clear();
                dirtyMemoRows.Clear();
                dirtyMemoCells.Clear();
                dirtyMemoPlacements.Clear();
                dirtyMemoLayers.Clear();
                dirtyMemoGrids.Clear();
                memoIndexEntries = 0;
                deadMemoIndexEntries = 0;
            }
            finally
            {
                ReleaseGetterChanges();
            }
        }

        // Keep first-subscription order across distinct views of the same row.
        // Each node already fans one change out to all its subscribed handlers.
        private sealed class GetterWatch
        {
            internal readonly NeoMemberClass Node;
            internal int Count;
            internal int AllFields;
            internal string? LastField;
            // A computed property, or a string that declares text variables.
            internal NeoMember? LastGetter;

            internal GetterWatch(NeoMemberClass node) => Node = node;
        }

        // What hears the getters memoized on one row.
        private sealed class GetterWatchers
        {
            internal readonly List<GetterWatch> Views = new(1);
            // The listened wrappers of the row's texts, by member id.
            internal Dictionary<string, List<NeoMemberString>>? Texts;
        }

        private readonly Dictionary<string, GetterWatchers> getterWatchersByRow = new(StringComparer.Ordinal);
        // The row each listened text is watched on.
        private readonly Dictionary<NeoMemberString, string> watchedTexts = new();
        private List<(NeoMember node, NeoMember getter)> pendingGetterChanges = new();
        private List<(NeoMember node, NeoMember getter)>? spareGetterChanges;
        private readonly HashSet<(NeoMember node, NeoMember getter)> pendingGetterChangeSet = new();
        private int getterChangeHolds;

        /// <summary>
        /// Raises <paramref name="node"/>'s OnChanged, with the getter's node
        /// as the changed child, whenever the memo drops a getter on
        /// <paramref name="rowId"/> because something it read changed. A
        /// watch hears a getter once per read: the first change drops the
        /// entry, and the next read records it again.
        /// </summary>
        internal IDisposable WatchGetters(string rowId, NeoMemberClass node, IReadOnlyList<string>? readKeys = null, bool allFields = false)
        {
            GetterWatchers watchers = GetterWatchersOf(rowId);
            GetterWatch? watch = null;
            foreach (var candidate in watchers.Views)
                if (ReferenceEquals(candidate.Node, node))
                {
                    watch = candidate;
                    break;
                }
            if (watch is null)
                watchers.Views.Add(watch = new GetterWatch(node));
            watch.Count++;
            if (allFields || readKeys is null)
                watch.AllFields++;
            RetainGetterWatchShape(node, readKeys, 1);
            return new NeoDisposableSubscription(() =>
            {
                RetainGetterWatchShape(node, readKeys, -1);
                watch.LastGetter = null;
                if (allFields || readKeys is null)
                    watch.AllFields--;
                if (--watch.Count != 0)
                    return;
                watchers.Views.Remove(watch);
                DropUnusedGetterWatchers(rowId, watchers);
            });
        }

        private GetterWatchers GetterWatchersOf(string rowId)
        {
            if (!getterWatchersByRow.TryGetValue(rowId, out GetterWatchers? watchers))
            {
                // The first subscriber should only hear about reads made after it subscribed.
                RetireUnwatchedSequenceRow(rowId);
                getterWatchersByRow[rowId] = watchers = new GetterWatchers();
            }
            return watchers;
        }

        private void DropUnusedGetterWatchers(string rowId, GetterWatchers watchers)
        {
            if (watchers.Views.Count == 0 && watchers.Texts is null)
                getterWatchersByRow.Remove(rowId);
            RetireUnwatchedSequenceRow(rowId);
        }

        /// <summary>
        /// Raises a string wrapper's own OnChanged whenever the memo drops
        /// its text because something a variable read changed.
        /// </summary>
        internal void WatchText(NeoMemberString text)
        {
            // The memo keeps the text under its owner, or its own row without one.
            if (text.isDisposed
                || (NeoTextOwner.Of(text).MemoOwnerId(out _) ?? text.CommittedRow?.id) is not string rowId)
                return;
            watchedTexts.Add(text, rowId);
            var texts = GetterWatchersOf(rowId).Texts ??= new(StringComparer.Ordinal);
            if (!texts.TryGetValue(text.member.id, out List<NeoMemberString>? listened))
                texts[text.member.id] = listened = new(1);
            listened.Add(text);
            text.ReadForWatch();
        }

        internal void UnwatchText(NeoMemberString text)
        {
            if (!watchedTexts.Remove(text, out string? rowId)
                || !getterWatchersByRow.TryGetValue(rowId, out GetterWatchers? watchers)
                || watchers.Texts is not { } texts
                || !texts.TryGetValue(text.member.id, out List<NeoMemberString>? listened))
                return;
            listened.Remove(text);
            if (listened.Count == 0)
                texts.Remove(text.member.id);
            if (texts.Count == 0)
                watchers.Texts = null;
            DropUnusedGetterWatchers(rowId, watchers);
        }

        /// <summary>Whether a view or a NeoScript subscription watches the getters on <paramref name="rowId"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool WatchesGetters(string rowId) =>
            (getterWatchersByRow.Count != 0 && getterWatchersByRow.ContainsKey(rowId))
            || (getterSubscriptionsByRow.Count != 0 && getterSubscriptionsByRow.ContainsKey(rowId));

        private bool HasGetterWatchers => getterWatchersByRow.Count != 0 || getterSubscriptionsByRow.Count != 0;

        // Returns whether a view watching the getter has its change queued.
        private bool QueueGetterChange(GetterMemoKey key)
        {
            QueueGetterSubscription(key);
            if (!getterWatchersByRow.TryGetValue(key.rowId, out GetterWatchers? watchers))
                return false;
            bool queued = false;
            List<GetterWatch> views = watchers.Views;
            for (int i = 0; i < views.Count; i++)
            {
                GetterWatch watch = views[i];
                NeoMemberClass node = watch.Node;
                // Repeated writes often invalidate the same getter. A rebuilt node
                // can replace the child, and disposing a listener clears the match.
                NeoMember? getter = watch.LastGetter;
                if (getter is null || getter.member.id != key.memberId || !node.HoldsChildAt(watch.LastField!, getter))
                {
                    if (node.KeyForChild(key.memberId) is not string field
                        || (watch.AllFields == 0 && !RereadsGetter(node, field))
                        || !node.TryGet(field, out getter)
                        || getter is not (NeoMemberNSProperty or NeoMemberString)
                        || getter.member.id != key.memberId)
                        continue;
                    watch.LastField = field;
                    watch.LastGetter = getter;
                }
                if (getter is NeoMemberString { FillsText: false })
                    continue;
                QueueGetterChange(node, getter, key);
                queued = true;
            }
            if (watchers.Texts is { } texts && texts.TryGetValue(key.memberId, out List<NeoMemberString>? listened))
            {
                foreach (NeoMemberString text in listened)
                {
                    if (!text.FillsText)
                        continue;
                    QueueGetterChange(text, text, key);
                    queued = true;
                }
            }
            return queued;
        }

        private void QueueGetterChange(NeoMember node, NeoMember getter, GetterMemoKey key)
        {
            if (!pendingGetterChangeSet.Add((node, getter)))
                return;
            pendingGetterChanges.Add((node, getter));
            pendingGetterChangeKeys[(node, getter)] = key;
        }

        /// <summary>
        /// Raises the queued getter changes. Inside a commit they join its
        /// change batch; a leaf, placement or partition write holds them
        /// until every index it touches is current.
        /// </summary>
        private void FlushGetterChanges()
        {
            if (getterChangeHolds != 0)
                return;
            if (pendingSuspects.Count != 0)
                VerifyPendingSuspects();
            if (pendingGetterChanges.Count != 0)
                RaiseGetterChanges();
            ArmGetterSubscriptions();
            if (pendingGetterSubscriptions.Count != 0)
                DispatchGetterSubscriptions();
        }

        private void RaiseGetterChanges()
        {
            // A listener's own write queues and raises its own changes.
            var draining = pendingGetterChanges;
            pendingGetterChanges = spareGetterChanges ?? new();
            spareGetterChanges = null;
            pendingGetterChangeSet.Clear();
            BeginChangeBatch();
            try
            {
                foreach (var (node, getter) in draining)
                    if (!node.isDisposed && !GetterChangeUnchanged(node, getter))
                        RaiseChanged(node, getter);
            }
            finally
            {
                ClearGetterBaselines();
                draining.Clear();
                spareGetterChanges = draining;
                EndChangeBatch();
            }
        }

        internal void HoldGetterChanges() => getterChangeHolds++;

        // A dialogue never starts or ends its turn inside NeoScript; one
        // requested or ended there waits for the outermost exit (P105 §1.3).
        private bool dialogueTurnPending;

        internal void RunDialogueTurn()
        {
            if (getterChangeHolds != 0)
            {
                dialogueTurnPending = true;
                return;
            }
            DialoguesApi?.RunTurn();
        }

        /// <summary>
        /// The outermost release runs the pending effects, still held so
        /// their own writes join this boundary, then raises the getter changes.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void ReleaseGetterChanges()
        {
            // An idle boundary has nothing to drain or raise.
            if (getterChangeHolds > 1
                || (pendingGetterChanges.Count == 0 && pendingGetterSubscriptions.Count == 0 && pendingGetterArms.Count == 0
                    && pendingSuspects.Count == 0
                    && !EffectsPending && !userChangesPending && !dialogueTurnPending && pendingFieldChanges is null))
                getterChangeHolds--;
            else
                ReleaseOutermostGetterChanges();
        }

        private void ReleaseOutermostGetterChanges()
        {
            try
            {
                if (getterChangeHolds == 1 && EffectsPending)
                    DrainEffects();
            }
            finally
            {
                if (--getterChangeHolds == 0)
                {
                    if (pendingSuspects.Count != 0)
                        VerifyPendingSuspects();
                    // Prepare every invalidated getter's reference subscriptions
                    // before user callbacks, even when only a selection control changed.
                    bool batchFields = changeBatchDepth == 0
                        && (pendingFieldChanges is not null || pendingGetterChanges.Count != 0);
                    if (batchFields)
                        BeginChangeBatch();
                    try
                    {
                        try
                        {
                            if (pendingGetterChanges.Count != 0)
                                RaiseGetterChanges();
                        }
                        finally
                        {
                            if (batchFields)
                                EndChangeBatch();
                        }
                        FlushGetterChanges();
                    }
                    finally
                    {
                        try
                        {
                            FlushUserChanges();
                        }
                        finally
                        {
                            // A throwing listener must not strand a queued dialogue.
                            if (dialogueTurnPending)
                            {
                                dialogueTurnPending = false;
                                DialoguesApi?.RunTurn();
                            }
                        }
                    }
                }
            }
        }

        /// <summary>Opens a window in which grid indexes changed ahead of the change that names them.</summary>
        internal void BeginGridChange() => gridChangesPending++;

        internal void EndGridChange() => gridChangesPending--;
    }
}
