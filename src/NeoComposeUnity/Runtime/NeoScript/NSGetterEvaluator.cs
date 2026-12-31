// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript.Numerics;
using NeoCompose.Runtime.NeoScript.Hashing;
using Newtonsoft.Json.Linq;
using UnityEngine;
using JsonMember = NeoCompose.Runtime.Json.Member;
using JsonEnum = NeoCompose.Runtime.Json.Enum;

namespace NeoCompose.Runtime.NeoScript
{
    /// <summary>
    /// The bound-delegate targets currently executing, innermost last.
    /// </summary>
    internal sealed class NeoDelegateFrameStack
    {
        internal const int MaxDepth = 64;

        // Parallel arrays, not a list of tuples: building, adding and
        // clearing a tuple frame each stored both references, and every
        // reference store pays a write barrier. A pop leaves its slot
        // behind, so re-entering the same frame stores nothing; the ids it
        // keeps reachable are the schema's and rows' own strings.
        private string[] memberIds = new string[4];
        private string?[] valueIds = new string?[4];
        private int count;

        internal int Count => count;

        internal string MemberId(int index) => memberIds[index];

        internal string? ValueId(int index) => valueIds[index];

        internal bool Contains(string memberId, string? valueId)
        {
            for (int i = 0; i < count; i++)
            {
                if (NSGetterEvaluator.SameId(memberIds[i], memberId)
                    && NSGetterEvaluator.SameId(valueIds[i], valueId))
                {
                    return true;
                }
            }
            return false;
        }

        internal void Push(string memberId, string? valueId)
        {
            if (count == memberIds.Length)
            {
                Array.Resize(ref memberIds, count * 2);
                Array.Resize(ref valueIds, count * 2);
            }
            if (!ReferenceEquals(memberIds[count], memberId))
                memberIds[count] = memberId;
            if (!ReferenceEquals(valueIds[count], valueId))
                valueIds[count] = valueId;
            count++;
        }

        internal void Pop() => count--;
    }

    /// <summary>
    /// Tracks Session-backed class values created by NeoScript constructor
    /// intrinsics for one logical invocation. Nested NSFunction/setter/getter
    /// executions share the tracker, so a temporary returned into its caller
    /// is not collected before the caller can attach or return it.
    /// </summary>
    internal sealed class NeoScriptAllocationTracker
    {
        // Most invocations only read existing rows; constructor bookkeeping is
        // needed only after an invocation actually creates a Session graph.
        private HashSet<string>? _allocatedRootIds;
        private Dictionary<string, JsonMember>? retainedRootMembers;
        private HashSet<string> allocatedRootIds => _allocatedRootIds ??= new();
        private HashSet<string>? _escapedRootIds;
        private HashSet<string>? adoptedEscapedRoots;
        private HashSet<string> escapedRootIds => _escapedRootIds ??= new();
        private HashSet<string>? _completedAllocationRootIds;
        private HashSet<string> completedAllocationRootIds => _completedAllocationRootIds ??= new();
        private Dictionary<string, string>? _constructedParentByChildId;
        private Dictionary<string, string> constructedParentByChildId => _constructedParentByChildId ??= new();
        private HashSet<string>? _parentlessAllocatedRootIds;
        private HashSet<string> parentlessAllocatedRootIds => _parentlessAllocatedRootIds ??= new();
        private int activeExecutions;
        internal LocalCollectionSelections? LocalSelections;
        /// <summary>The lists and stored list ids whose Sort comparison is running.</summary>
        internal HashSet<object>? ActiveSorts;
        private DeferredCompletion? deferredCompletion;
        internal bool HasDeferredCompletion => deferredCompletion is not null;

        // Once a root set exists, even an empty one can have associated
        // escape and parent maps for ReclaimCompletedRoots to clear.
        internal bool HasCleanup => _allocatedRootIds != null || LocalSelections != null
            || placements is { Count: > 0 } || HasDetachedEntries;

        internal sealed class DeferredCompletion
        {
            internal readonly NeoScriptAllocationTracker Tracker;
            internal readonly NSGetterEvaluator.Context Context;
            internal List<(object? value, NSGetterEvaluator.Context context)>? Returns;

            internal DeferredCompletion(NeoScriptAllocationTracker tracker, NSGetterEvaluator.Context context)
            {
                Tracker = tracker;
                Context = context;
            }

            internal void Remember(in NeoScriptExecutionResult result, NSGetterEvaluator.Context context)
            {
                if (result.Returned && result.ReturnValue is not null)
                    (Returns ??= new()).Add((result.ReturnValue, context));
            }

            internal void PreserveReturns(Dictionary<string, NeoScriptAllocationTracker>? retainedOwners)
            {
                Exception? failure = null;
                if (Returns is not null)
                    foreach (var item in Returns)
                        try
                        {
                            Tracker.MarkEscaped(item.value, item.context, retainedOwners);
                        }
                        catch (Exception error) { failure ??= error; }
                if (failure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }

            internal void Complete()
            {
                if (ReferenceEquals(Tracker.deferredCompletion, this))
                    Tracker.deferredCompletion = null;
                Returns = null;
                if (Tracker.activeExecutions == 0 && Tracker.deferredCompletion is null)
                    Tracker.ReclaimCompletedRoots(Context.client, Context);
            }
        }

        internal void DeferCompletion(NeoWriteBatch batch, NSGetterEvaluator.Context context,
            in NeoScriptExecutionResult result)
        {
            deferredCompletion = batch.DeferCompletion(this, context);
            deferredCompletion.Remember(in result, context);
        }
        private NeoTimestamp? constructionTimestamp;

        internal int ActiveExecutionCount => activeExecutions;

        /// <summary>
        /// A pure getter's result on a detached receiver, valid while the
        /// receiver's <see cref="NeoScriptObject.stamp"/> holds.
        /// </summary>
        internal struct PureGetterResult
        {
            internal NSGetterEvaluator.GetterMemberSite? site;
            internal NeoScriptObject? receiver;
            internal object? value;
            internal double number;
            internal int stamp;
            internal bool bareCaller;
        }

        internal const int PureGetterResultSlots = 8;
        /// <summary>Direct-mapped by call site; cleared when the outermost execution exits.</summary>
        internal PureGetterResult[]? pureGetterResults;
        /// <summary>
        /// Counts getter evaluations a cached result could not stand for. It
        /// only grows, so an evaluation that left it unchanged ran only pure
        /// getters on detached receivers.
        /// </summary>
        internal int impureGetterReads;
        internal NeoScriptExecutor.GeneratorRetention? ActiveGeneratorRetention;
        /// <summary>
        /// Counts outermost executions, so a detached temporary created by an
        /// earlier one is never registered with a later one's cleanup.
        /// </summary>
        internal int Generation
        {
            get; private set;
        }
        // Conservative lifetime gate for direct synchronous frame reuse. Any
        // operation that can retain context state keeps its ordinary lifetime.
        internal bool ReusableContext = true;
        private NeoDelegateFrameStack? delegateFrames;
        internal NeoDelegateFrameStack DelegateFrames
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => delegateFrames ?? CreateDelegateFrames();
        }

        private NeoDelegateFrameStack CreateDelegateFrames() => delegateFrames = new();
        private List<NeoScriptObject>? listBuffered;

        internal void EnterExecution()
        {
            if (activeExecutions == 0)
            {
                Generation++;
                constructionTimestamp = null;
                _completedAllocationRootIds?.Clear();
                if (deferredCompletion is null)
                {
                    retainedRootMembers?.Clear();
                    _constructedParentByChildId?.Clear();
                    _parentlessAllocatedRootIds?.Clear();
                }
            }
            activeExecutions++;
        }

        internal NeoTimestamp ConstructionTimestamp =>
            constructionTimestamp ??= NeoTimestamp.Now();

        internal void RegisterSessionRoot(NeoClient client, string valueId, JsonMember? retainedMember = null)
        {
            ReusableContext = false;
            if (string.IsNullOrEmpty(valueId))
                return;
            allocatedRootIds.Add(valueId);
            // P127 §8.1. No stored slot holds the root while this invocation
            // runs. Outside one, a root is the host's.
            if (activeExecutions > 0)
                client.NoteExecutionRoot(valueId);
            if (retainedMember is not null)
                (retainedRootMembers ??= new())[valueId] = retainedMember;
            if (!constructedParentByChildId.ContainsKey(valueId))
            {
                parentlessAllocatedRootIds.Add(valueId);
            }
        }

        internal bool IsAllocatedSessionRoot(string valueId) =>
            !string.IsNullOrEmpty(valueId)
            && (_allocatedRootIds?.Contains(valueId) == true
                || _completedAllocationRootIds?.Contains(valueId) == true);

        /// <summary>
        /// Records the owned edges a constructor graph already validated. The
        /// allocation tracker needs these only until the outermost NeoScript
        /// frame exits; retaining them lets escape/cleanup walk the just-built
        /// graph directly instead of rediscovering every parent by scanning the
        /// complete and continually growing Session store.
        /// </summary>
        /// <returns>The empty or consumed table the next construction can reuse.</returns>
        internal Dictionary<string, string> RegisterConstructedParents(
            Dictionary<string, string> parentByChildId)
        {
            // The first graph can hand over its index intact. Later graphs
            // may adopt an escaped or parentless root and must record that.
            if (parentByChildId.Count != 0 && _constructedParentByChildId is null
                && _escapedRootIds is not { Count: > 0 } && _parentlessAllocatedRootIds is not { Count: > 0 })
            {
                _constructedParentByChildId = parentByChildId;
                return new Dictionary<string, string>(Math.Min(parentByChildId.Count, 64));
            }
            foreach (var pair in parentByChildId)
            {
                RegisterConstructedParent(pair.Key, pair.Value);
            }
            return parentByChildId;
        }

        internal void RegisterConstructedParent(
            string childValueId,
            string parentValueId)
        {
            if (_escapedRootIds?.Contains(childValueId) == true)
                (adoptedEscapedRoots ??= new()).Add(childValueId);
            constructedParentByChildId[childValueId] = parentValueId;
            parentlessAllocatedRootIds.Remove(childValueId);
        }

        internal bool IsKnownParentlessAllocatedRoot(string valueId) =>
            _parentlessAllocatedRootIds?.Contains(valueId) == true;

        /// <summary>
        /// A fresh parentless constructor root was already validated and
        /// partition-stamped together with every owned descendant before it
        /// was published. Synchronous NeoScript mutation preserves those
        /// storage invariants, so attaching it without moving its root to a
        /// different partition/container can reuse that proof instead of
        /// walking the complete graph again.
        /// </summary>
        internal bool IsKnownNormalizedParentlessGraph(
            string valueId,
            MemberValue row,
            string? expectedMapKey,
            string? expectedContainerId) =>
            _parentlessAllocatedRootIds?.Contains(valueId) == true
            && row.mapKey == expectedMapKey
            && row.containerId == expectedContainerId;

        /// <summary>
        /// A value crossing a function-call boundary is no longer owned by
        /// the current NeoScript frame. Mark its complete constructed graph as
        /// escaped; a later parent assignment may still move/import it.
        /// </summary>
        internal void MarkEscaped(object? value, NSGetterEvaluator.Context ctx,
            Dictionary<string, NeoScriptAllocationTracker>? retainedOwners = null)
        {
            // Most getters return existing rows. With no temporary roots,
            // there is nothing to retain and no owned-parent graph to scan.
            if ((_allocatedRootIds is null || _allocatedRootIds.Count == 0) && retainedOwners is null)
                return;
            MarkEscaped(value, ctx, new HashSet<object>(NSGetterEvaluator.ReferenceEqualityComparer.Instance), new Dictionary<string, HashSet<string>?>(StringComparer.Ordinal),
                retainedOwners: retainedOwners);
        }

        /// <summary>
        /// A generator's captured bindings outlive the execution that creates
        /// it. An in-memory object among them may become rows before the
        /// generator first runs, so it escapes even when this execution holds
        /// no temporaries yet.
        /// </summary>
        internal void MarkCaptured(Dictionary<string, object?> bindings, NSGetterEvaluator.Context ctx)
        {
            var visited = new HashSet<object>(NSGetterEvaluator.ReferenceEqualityComparer.Instance);
            var ownedChildren = new Dictionary<string, HashSet<string>?>(StringComparer.Ordinal);
            foreach (object? value in bindings.Values)
            {
                MarkEscaped(value, ctx, visited, ownedChildren);
            }
        }

        internal void MarkEscaped(
            object? value,
            NSGetterEvaluator.Context ctx,
            HashSet<object>? visited,
            Dictionary<string, HashSet<string>?> ownedChildren,
            NeoScriptExecutor.GeneratorRetention? retention = null,
            Dictionary<string, NeoScriptAllocationTracker>? retainedOwners = null)
        {
            // Either component of a projected pair can own rows.
            if (value is NSGetterEvaluator.RuntimePair pair)
            {
                MarkEscaped(pair.Key, ctx, visited, ownedChildren, retention, retainedOwners);
                MarkEscaped(pair.Value, ctx, visited, ownedChildren, retention, retainedOwners);
                return;
            }
            if (value is null || value is string || value.GetType().IsValueType)
            {
                return;
            }
            // A detached graph holds no rows yet. Looking for its row would
            // make it rows, so it only remembers that it escaped, for the
            // rows it may become later in this execution.
            if (PendingOwner(value) is { } pending)
            {
                pending.Root().escaped = true;
                return;
            }
            var reference = NSGetterEvaluator.FindRowReference(value, ctx);
            string? valueId = reference?.valueId;
            bool session = reference?.ownership == NeoValueOwnership.Session;
            var rowOwners = session ? retainedOwners : null;
            if (valueId is not null)
            {
                if ((_allocatedRootIds is null || _allocatedRootIds.Count == 0) && retainedOwners is null)
                    return;
                if (!session && NSGetterEvaluator.HasOnlyStoredFields(value))
                    return;
            }
            if (!(retention is null ? visited!.Add(value) : retention.Visit(value)))
                return;
            // The source (including an authored comparer) must outlive the call
            // that returns its view. Never enumerate a lazy or foreign sequence here.
            if (value is NSGetterEvaluator.CollectionView view)
            {
                MarkEscaped(view.Source(ctx), ctx, visited, ownedChildren, retention, retainedOwners);
                return;
            }
            if (value is LocalList list)
            {
                list.MarkRetained(ctx, visited, ownedChildren, retention, retainedOwners);
                return;
            }
            if (value is NeoScriptObject { attachedId: { } attachedId })
            {
                // An attached graph escapes through its root like any
                // constructed row.
                MarkAllocationGroupEscaped(attachedId, ctx, ownedChildren, rowOwners);
                return;
            }

            if (valueId is not null)
            {
                if (session)
                    MarkAllocationGroupEscaped(valueId, ctx, ownedChildren, rowOwners);
                if (NSGetterEvaluator.HasOnlyStoredFields(value))
                    return;
            }

            // A local collection also owns its comparer. Initializers may
            // return it before the enclosing constructor attaches its rows.
            if (value is RuntimeSet set)
                MarkEscaped(set.Equality?.Comparer, ctx, visited, ownedChildren, retention, retainedOwners);
            if (value is RuntimeDictionary runtimeDictionary)
            {
                MarkEscaped(runtimeDictionary.Equality.Comparer, ctx, visited, ownedChildren, retention, retainedOwners);
                foreach (int i in runtimeDictionary.Table.Slots())
                {
                    if (runtimeDictionary.HasValueKeys)
                        MarkEscaped(runtimeDictionary.Table.KeyAt(i), ctx, visited, ownedChildren, retention, retainedOwners);
                    MarkEscaped(runtimeDictionary.Table.ValueAt(i), ctx, visited, ownedChildren, retention, retainedOwners);
                }
                return;
            }
            if (value is System.Collections.IDictionary dictionary)
            {
                foreach (System.Collections.DictionaryEntry entry in dictionary)
                {
                    MarkEscaped(entry.Key, ctx, visited, ownedChildren, retention, retainedOwners);
                    MarkEscaped(entry.Value, ctx, visited, ownedChildren, retention, retainedOwners);
                }
                return;
            }
            if (value is System.Collections.IEnumerable enumerable)
            {
                foreach (object? entry in enumerable)
                {
                    MarkEscaped(entry, ctx, visited, ownedChildren, retention, retainedOwners);
                }
            }
        }

        /// <summary>
        /// The detached object that <paramref name="value"/> is or belongs to:
        /// the object itself, or the owner of a vector or color its slot handed
        /// out. Looking for that leaf's row would make its owner rows. Null
        /// when the value is rows or belongs to no detached object.
        /// </summary>
        private static NeoScriptObject? PendingOwner(object value)
        {
            object? owner = value switch
            {
                NeoScriptObject detached => detached,
                NeoVector2Value vector => vector.detachedOwner,
                NeoColorValue color => color.detachedOwner,
                _ => null,
            };
            return owner is NeoScriptObject { attachedId: null } pending ? pending : null;
        }

        private void MarkAllocationGroupEscaped(
            string valueId,
            NSGetterEvaluator.Context ctx,
            Dictionary<string, HashSet<string>?> ownedChildren,
            Dictionary<string, NeoScriptAllocationTracker>? retainedOwners)
        {
            if ((_allocatedRootIds is null || _allocatedRootIds.Count == 0) && retainedOwners is null)
                return;
            // A NeoScript return may expose any object-shaped row in a
            // constructor graph (for example a nested Class, List, or
            // Dictionary), rather than the constructor's root object itself.
            // Follow authoritative owned-parent edges back to every staged
            // constructor root so the complete allocation group survives the
            // terminal cleanup.
            var visited = new HashSet<string>();
            string cursor = valueId;
            while (visited.Add(cursor))
            {
                if (_allocatedRootIds?.Contains(cursor) == true)
                    escapedRootIds.Add(cursor);
                if (retainedOwners?.TryGetValue(cursor, out var owner) == true)
                    owner.escapedRootIds.Add(cursor);
                if (!TryFindConstructedOrStoredParent(
                        ctx.client,
                        cursor,
                        ownedChildren,
                        out string? parentValueId)
                    || string.IsNullOrEmpty(parentValueId)
                    || parentValueId.StartsWith("member:", StringComparison.Ordinal)
                    || parentValueId.StartsWith("static:", StringComparison.Ordinal))
                {
                    break;
                }
                cursor = parentValueId;
            }
        }

        /// <param name="terminalResult">The body's result; <c>default</c>, a fallthrough, when it has none.</param>
        internal void ExitExecution(
            NeoClient client,
            NSGetterEvaluator.Context ctx,
            in NeoScriptExecutionResult terminalResult)
        {
            if (activeExecutions <= 0)
            {
                throw new InvalidOperationException(
                    "NeoScript allocation tracker execution depth underflow.");
            }
            activeExecutions--;
            if (activeExecutions != 0)
                return;
            // Cached getter results hold their receivers only while the
            // execution that read them runs.
            if (pureGetterResults is not null)
                Array.Clear(pureGetterResults, 0, pureGetterResults.Length);
            SealListBuffers();
            if (client.DeferScriptAllocationCompletion(this, ctx, in terminalResult))
                return;
            // A successful commit can register retained roots and remap a return.
            // Remember it before a pending completion drains during that commit.
            deferredCompletion?.Remember(in terminalResult, ctx);
            client.CommitScriptWrites();
            if (terminalResult.Returned)
                MarkEscaped(terminalResult.ReturnValue, ctx);
            ReclaimCompletedRoots(client, ctx);
        }

        // Keep a placed temporary accessible by id until the execution ends.
        // Only a move, a removal or an escaping use needs a durable alias.
        private Dictionary<string, NeoScriptObject>? placements;

        internal void Place(NeoScriptObject local) =>
            (placements ??= new())[local.attachedId!] = local;

        internal void IndexPlacement(NSGetterEvaluator.Context ctx, string id)
        {
            if (placements?.Remove(id, out var local) == true && local.attachedId == id)
            {
                if (local.privatePlacement is { pendingChild: { } nested })
                    _ = nested.attachedId;
                NSGetterEvaluator.RememberAttachedObject(local, id, ctx);
            }
        }

        private Dictionary<string, (NeoValueOwnership store, JsonMember member, bool tombstone)>? detachedEntries;

        internal bool HasDetachedEntries => detachedEntries is { Count: > 0 };
        internal NeoValueOwnership? DetachedStore(string id) =>
            detachedEntries?.TryGetValue(id, out var entry) == true ? entry.store : null;

        internal void Detached(string id, NeoValueOwnership store, JsonMember member, bool tombstone)
        {
            (detachedEntries ??= new())[id] = (store, member, tombstone);
        }

        private void ReclaimCompletedRoots(NeoClient client, NSGetterEvaluator.Context ctx)
        {
            if (placements is { Count: > 0 })
            {
                // No Save snapshot needs to retain a script frame. Escaping
                // aliases have already asked for their row identity.
                foreach (var placement in placements.Values)
                    if (placement.privatePlacement is { pendingChild: not null } fields)
                        fields.pendingChild = null;
                placements.Clear();
            }
            if (detachedEntries is { Count: > 0 })
            {
                NeoWritePlan? removal = null;
                foreach (var entry in detachedEntries)
                {
                    var (store, member, tombstone) = entry.Value;
                    if (client.RetireLater(entry.Key, store, member, tombstone))
                        continue;
                    removal ??= new NeoWritePlan(client);
                    if (removal.Resolve(store, entry.Key) is { containerId: null or MemberValue.NoContainer }
                        && !client.TryFindOwnedParent(store, entry.Key, out _))
                        client.StageOwnedRemoval(removal, store, entry.Key, member, tombstone);
                }
                if (removal is not null && removal.Rows.Count != 0)
                    removal.Commit();
                detachedEntries.Clear();
            }
            // Selection occurrences are execution-local. Escaped public handles
            // retain their fixed target through the ordinary root policy below.
            LocalSelections = null;
            if (_allocatedRootIds is null)
                return;
            completedAllocationRootIds.UnionWith(allocatedRootIds);

            var ownedChildren = new Dictionary<string, HashSet<string>?>(StringComparer.Ordinal);
            // A captured value can acquire a temporary parent after capture. Only its
            // final owner must survive, so follow the committed edge during cleanup.
            if (adoptedEscapedRoots is not null)
                foreach (string adopted in adoptedEscapedRoots)
                    MarkAllocationGroupEscaped(adopted, ctx, ownedChildren, retainedOwners: null);
            foreach (string valueId in NeoCollections.Snapshot(allocatedRootIds))
            {
                // A root a write moved out of Session left nothing to reclaim,
                // and proving it parentless would search its new parent.
                if (!client.HoldsSessionRoot(valueId))
                    continue;
                // Strict construction ownership is a tree. A constructor root
                // with any live owned parent is therefore reclaimed or kept as
                // part of that parent's top-level graph; evaluating its whole
                // ancestor chain again would duplicate the same decision for
                // every nested constructor in an eager initializer.
                bool hasParent = TryFindConstructedOrStoredParent(
                        client,
                        valueId,
                        ownedChildren,
                        out string? _);
                if (hasParent)
                {
                    continue;
                }
                if (escapedRootIds.Contains(valueId))
                    continue;
                // External/global owners were ruled out above. Force-reclaim
                // the invocation-minted owned graph instead of ordinary
                // reachability GC: storage-key rows in unloaded partitions
                // are conservatively protected by normal GC, but these fresh
                // rows cannot belong to an unloaded authored graph.
                IReadOnlyCollection<string> removed =
                    client.RemoveTemporaryWritableValueGraph(
                        NeoValueOwnership.Session,
                        valueId,
                        retainedRootMembers is not null && retainedRootMembers.TryGetValue(valueId, out var retainedMember) ? retainedMember : null);
                if (removed.Count == 0)
                    continue;
                client.DisposeWrappersTouchingRows(removed);
                NSGetterEvaluator.EvictCachedRows(
                    ctx,
                    NeoValueOwnership.Session,
                    removed);
            }
            // An escaped root is the host's now, and a reclaimed one is gone.
            client.ForgetExecutionRoots(allocatedRootIds);
            _allocatedRootIds?.Clear();
            retainedRootMembers?.Clear();
            _escapedRootIds?.Clear();
            adoptedEscapedRoots?.Clear();
            _constructedParentByChildId?.Clear();
            _parentlessAllocatedRootIds?.Clear();
        }

        /// <summary>
        /// Remembers a detached object that took an append buffer, so the
        /// outermost exit seals it. Outside any execution nothing exits; the
        /// object's next read seals it instead.
        /// </summary>
        internal void NoteListBuffer(NeoScriptObject value)
        {
            if (activeExecutions == 0 || value.listBuffersNoted)
                return;
            value.listBuffersNoted = true;
            (listBuffered ??= new()).Add(value);
        }

        private void SealListBuffers()
        {
            if (listBuffered is null)
                return;
            for (int index = 0; index < listBuffered.Count; index++)
            {
                NeoScriptObject value = listBuffered[index];
                value.listBuffersNoted = false;
                NeoGeneratedTypesSupport.SealDetachedLists(value);
            }
            listBuffered.Clear();
        }

        private bool TryFindConstructedOrStoredParent(
            NeoClient client,
            string childValueId,
            Dictionary<string, HashSet<string>?> ownedChildren,
            out string? parentValueId)
        {
            if (constructedParentByChildId.TryGetValue(
                    childValueId,
                    out var constructedParent)
                && client.StillHasOwnedChildReference(
                    NeoValueOwnership.Session,
                    constructedParent,
                    childValueId,
                    ownedChildren))
            {
                parentValueId = constructedParent;
                return true;
            }
            constructedParentByChildId.Remove(childValueId);
            return client.TryFindOwnedParent(
                NeoValueOwnership.Session,
                childValueId,
                out parentValueId);
        }
    }

    /// <summary>
    /// Optional P58 proof counters. Production contexts leave this unset;
    /// performance fixtures attach one to verify operator-local preparation.
    /// </summary>
    internal sealed class CollectionCallbackPreparationMetrics
    {
        internal int BodyValidations
        {
            get; set;
        }
        internal int BindingPlanCreations
        {
            get; set;
        }
    }

    /// <summary>
    /// Pure, stateless walker that evaluates a compiled
    /// <see cref="FunctionWithReturnType"/> NSProperty. C# port of the TS
    /// <c>evaluateNSGetter</c> in
    /// <c>src/view-models/neoscript-evaluator/evaluateNSGetter.ts</c> —
    /// feature-by-feature parity for instructions, all 14 pointer
    /// kinds, both operations, all 6 collection functions, schema-key
    /// dispatch with override walking, runtime <c>is</c> checks, and
    /// stringification.
    ///
    /// <para>Entry point:
    /// <see cref="Evaluate(FunctionWithReturnType, Context)"/>. Throws
    /// <see cref="NSGetterRuntimeError"/> on missing values, missing
    /// schema keys, out-of-bounds indices, type mismatches, force-unwrap
    /// of null, or a thrown statement. Wrapped by
    /// <see cref="NeoMemberNSProperty.Compute"/>'s try/catch.</para>
    /// </summary>
    public static partial class NSGetterEvaluator
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
            object, Dictionary<string, int>> ListIdentityIndexes = new();
        // What a collection the evaluator built says about its entries: the
        // entry member of the source whose value ids a Where result, or a
        // mutated local copy of one, re-emits, or HeldValues when its entries
        // are values. The common entry member alone allocates nothing.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
            object, object> DerivedCollections = new();

        /// <summary>
        /// A literal, a local mutation of one, and a query that resolved its
        /// entries hold values: a string entry there names no row.
        /// </summary>
        private sealed class HeldValues
        {
            internal static readonly HeldValues WithoutEntryMember = new(null);

            internal readonly JsonMember? entryMember;

            internal HeldValues(JsonMember? entryMember)
            {
                this.entryMember = entryMember;
            }
        }

        /// <summary>
        /// Per-evaluation context: the project, the bound
        /// <c>__this__</c> / <c>__root__</c> values, and a cycle-detection
        /// stack of NSProperty member ids currently being evaluated.
        /// </summary>
        public class Context
        {
            /// <summary><see cref="ArithmeticValue.BareNumber"/>, read without its static field's helper call.</summary>
            internal readonly object bareNumber = ArithmeticValue.BareNumber;
            /// <summary>
            /// The number a getter returned as <see cref="bareNumber"/> to a
            /// caller that asked for it. Set as the body returns, and read
            /// by that caller before anything else evaluates.
            /// </summary>
            internal double returnedNumber;
            internal int NestedQueryDepth;
            public NeoRandom Random
            {
                get; set;
            }
            internal sealed class CallFrameStack : IReadOnlyList<string>
            {
                private readonly IReadOnlyList<string> parent;
                private readonly string value;
                // Frames never change and call paths repeat, so a frame keeps
                // the frames pushed from it: one per distinct callee. Callees
                // are schema ids and names, so the set is bounded; a frame
                // with more than a few dozen, like the root every class
                // constructs from, keeps the rest by name. A reference scan
                // of those few dozen is cheaper than hashing an id.
                private CallFrameStack?[]? children;
                private Dictionary<string, CallFrameStack>? wideChildren;
                private const int ScannedChildren = 32;
                // Whether value is also a frame of parent: 0 not yet known,
                // 1 no, 2 yes. Both are immutable, so it is found once.
                private byte repeats;

                /// <summary>
                /// Whether this frame's value is already one of its parent's
                /// frames: the cycle a getter call checks for before it
                /// pushes this frame.
                /// </summary>
                internal bool RepeatsParent
                {
                    get
                    {
                        if (repeats == 0)
                            repeats = ParentContains() ? (byte)2 : (byte)1;
                        return repeats == 2;
                    }
                }

                private bool ParentContains()
                {
                    if (parent is CallFrameStack frame)
                        return frame.Contains(value);
                    for (int i = 0; i < parent.Count; i++)
                    {
                        if (parent[i] == value)
                            return true;
                    }
                    return false;
                }

                private CallFrameStack(
                    IReadOnlyList<string> parent,
                    string value)
                {
                    this.parent = parent;
                    this.value = value;
                    Count = parent.Count + 1;
                }

                private CallFrameStack()
                {
                    parent = Array.Empty<string>();
                    value = null!;
                }

                /// <summary>
                /// An empty stack. A context starting from a client's root
                /// shares its first frames too, instead of allocating them.
                /// </summary>
                internal static CallFrameStack CreateRoot() => new();

                /// <summary>Walks the frames once; indexing each would walk its parents again.</summary>
                internal bool Contains(string item)
                {
                    IReadOnlyList<string> frames = this;
                    while (frames is CallFrameStack frame)
                    {
                        // A root holds no frames, and nothing under it does.
                        if (frame.Count == 0)
                            return false;
                        if (frame.value == item)
                            return true;
                        frames = frame.parent;
                    }
                    for (int i = 0; i < frames.Count; i++)
                    {
                        if (frames[i] == item)
                            return true;
                    }
                    return false;
                }

                private const int SiteFrames = 8;

                /// <summary>
                /// <see cref="Push(IReadOnlyList{string}, string)"/> for one
                /// site, which keeps the frames it pushed, one per parent: a
                /// parent too wide to scan, like the root every class
                /// constructs from, would otherwise hash the value.
                /// </summary>
                internal static IReadOnlyList<string> Push(
                    IReadOnlyList<string> parent,
                    string value,
                    ref CallFrameStack?[]? siteFrames)
                {
                    CallFrameStack?[] frames = siteFrames ??= new CallFrameStack?[SiteFrames];
                    int used = 0;
                    for (; used < frames.Length && frames[used] is { } frame; used++)
                    {
                        if (ReferenceEquals(frame.parent, parent) && ReferenceEquals(frame.value, value))
                            return frame;
                    }
                    IReadOnlyList<string> pushed = Push(parent, value);
                    if (used < frames.Length && pushed is CallFrameStack stack)
                        frames[used] = stack;
                    return pushed;
                }

                internal static IReadOnlyList<string> Push(IReadOnlyList<string> parent, string value)
                {
                    if (parent is not CallFrameStack frame)
                        return new CallFrameStack(parent, value);
                    CallFrameStack?[] children = frame.children ??= new CallFrameStack?[4];
                    // A call site pushes the same id instance every time, so
                    // a reference scan finds it without comparing contents.
                    int used = 0;
                    for (; used < children.Length && children[used] is { } child; used++)
                    {
                        if (ReferenceEquals(child.value, value))
                            return child;
                    }
                    if (frame.wideChildren is not null && frame.wideChildren.TryGetValue(value, out CallFrameStack? wide))
                        return wide;
                    for (int i = 0; i < used; i++)
                    {
                        if (children[i]!.value == value)
                            return children[i]!;
                    }
                    var pushed = new CallFrameStack(frame, value);
                    if (used == children.Length && used < ScannedChildren)
                    {
                        Array.Resize(ref frame.children, used * 2);
                        children = frame.children;
                    }
                    if (used < children.Length)
                        children[used] = pushed;
                    else
                        (frame.wideChildren ??= new Dictionary<string, CallFrameStack>()).Add(value, pushed);
                    return pushed;
                }

                public int Count
                {
                    get;
                }

                public string this[int index] => index == Count - 1
                    ? value
                    : parent[index];

                public IEnumerator<string> GetEnumerator()
                {
                    for (int index = 0; index < Count; index++)
                    {
                        yield return this[index];
                    }
                }

                IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            }

            /// <summary>
            /// The call, object-initializer and increment handlers an expression context
            /// runs with. One reference, so a frame installs and restores both
            /// with one store, and one object rather than a delegate per handler.
            /// </summary>
            internal abstract class ExpressionHandlers
            {
                internal abstract object? Call(CallFunctionPointer pointer, NeoScriptScope scope, Context ctx);

                internal abstract object? Initialize(ObjectInitializerPointer pointer, NeoScriptScope scope, Context ctx);

                internal abstract object? Increment(IncrementPointer pointer, NeoScriptScope scope, Context ctx);
            }

            public NeoClient client
            {
                get;
            }
            public object? thisValue
            {
                get => thisValueField;
                private set => thisValueField = value;
            }
            // A plain field so ClearDirectInvocation's null store pays no
            // write barrier; one through the setter does.
            private object? thisValueField;
            public object? rootValue
            {
                get; private set;
            }
            public object? contextValue
            {
                get; private set;
            }
            public INeoDialogueMemoryStore? memoryStore
            {
                get; private set;
            }
            /// <summary>
            /// Stack of NSProperty member ids currently in-flight. Threaded
            /// through callGetter recursion via fresh-copy children so a
            /// cycle (`A.x` calls `B.y` calls `A.x` on a different receiver)
            /// trips before the runtime stack overflows.
            /// </summary>
            public IReadOnlyCollection<string> getterCallStack
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => getterCallStackFrame < 0
                    ? getterCallStackField
                    : frameStack!.frames[getterCallStackFrame].getterCallStack!;
            }
            private IReadOnlyCollection<string> getterCallStackField;
            // The frame holding the running getter's stack, or -1 for the
            // field, for the same reason as functionCallStackFrame.
            private int getterCallStackFrame = -1;
            /// <summary>
            /// Stack of NSProperty member ids whose setters are currently
            /// executing. Kept separate from <see cref="getterCallStack"/>,
            /// but preserved by every child context so setter→getter→setter
            /// recursion is detected by the shared NeoScript executor.
            /// </summary>
            public IReadOnlyCollection<string> setterCallStack
            {
                get; private set;
            }
            /// <summary>
            /// Ordered stack of NSFunction member ids currently executing.
            /// Unlike getter/setter cycle sets, recursion is valid and is only
            /// rejected once the runtime depth cap is reached.
            /// </summary>
            public IReadOnlyList<string> functionCallStack => CurrentFunctionCallStack ?? NoFunctionCalls;
            // Null while no function runs, so ClearDirectInvocation's constant
            // null store pays no write barrier; storing the empty stack does.
            private IReadOnlyList<string>? functionCallStackField;
            // The frame holding the running function's stack, or -1 for
            // functionCallStackField. A frame at one depth usually enters the
            // same stack again, so keeping it there skips the write barriers
            // that storing it here, and restoring the caller's, pay.
            private int functionCallStackFrame = -1;
            private IReadOnlyList<string>? CurrentFunctionCallStack
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => functionCallStackFrame < 0
                    ? functionCallStackField
                    : frameStack!.frames[functionCallStackFrame].functionCallStack;
            }
            // Skips the interface call Count goes through for the usual
            // frame stack and for an empty one.
            internal int functionDepth
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get
                {
                    IReadOnlyList<string>? stack = CurrentFunctionCallStack;
                    return stack is CallFrameStack frames
                        ? frames.Count
                        : stack?.Count ?? 0;
                }
            }
            // A field load, where each Array.Empty call goes through a stub.
            private static readonly string[] NoFunctionCalls = System.Array.Empty<string>();
            /// <summary>
            /// Ordered bound-delegate targets currently executing. The
            /// allocation tracker shares it, so nested evaluator contexts
            /// retain cycle detection across closure and member-target
            /// boundaries.
            /// </summary>
            internal NeoDelegateFrameStack delegateCallStack
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => allocationTracker.DelegateFrames;
            }
            /// <summary>
            /// P43 §7.2.3 — ordered names of the classes currently under
            /// construction. Deliberately separate from
            /// <see cref="functionCallStack"/>: a constructor chain recurses
            /// through member initializers and nested <c>new</c> expressions
            /// rather than through NSFunction calls, so the NSFunction cap
            /// never sees it. Bounded by
            /// <see cref="NeoGeneratedTypesSupport.MaxConstructionDepth"/>.
            /// </summary>
            public IReadOnlyList<string> constructionStack
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => constructionStackFrame < 0
                    ? constructionStackField
                    : frameStack!.frames[constructionStackFrame].constructionStack!;
            }
            private IReadOnlyList<string> constructionStackField;
            // The frame holding the running construction's stack, or -1 for
            // the field, for the same reason as functionCallStackFrame.
            private int constructionStackFrame = -1;
            internal NeoValueOwnership valueOwnership
            {
                get;
            }

            /// <summary>
            /// Caches <c>valueId → unwrapped</c> CLR shape for every
            /// row touched during evaluation. Critical for two
            /// behaviors that the TS evaluator gets for free (because
            /// JS objects round-trip by reference):
            ///
            /// <list type="bullet">
            ///   <item><description><c>resolveValueIfId</c> returning the
            ///   *same* heap object for the same id, so chains like
            ///   <c>this.foo.bar</c> read through one receiver
            ///   instance.</description></item>
            ///   <item><description>Reference-equality lookups in
            ///   <see cref="FindRowClassIdByReference"/> /
            ///   <see cref="FindRowIdByReference"/> matching the
            ///   receiver back to its source row — needed for
            ///   <c>is</c>-checks against Classes and for
            ///   stringification of Class / List / Dictionary results.
            ///   </description></item>
            /// </list>
            ///
            /// Shared across the parent Context and every child built
            /// via <see cref="WithThis"/> and the frames run on it
            /// so a callGetter's inner evaluation sees the same row
            /// identities the outer evaluation built up.
            /// </summary>
            internal Dictionary<RowKey, RowViews> rowUnwrapCache
            {
                get;
            }

            /// <summary>
            /// Reverse index of <see cref="rowUnwrapCache"/>: maps an
            /// unwrapped object back to the <c>valueId</c> that
            /// produced it. Built lazily as rows are unwrapped — only
            /// populated for object-shaped values (records, arrays)
            /// where reference equality is meaningful. Primitives
            /// (string / number / bool) skip the index because
            /// reference equality on boxed primitives would
            /// false-positive.
            /// </summary>
            internal RowReferences rowReverseIndex
            {
                get;
            }
            // Records carry this reference already. Once the aliases have
            // been indexed, the weak table no longer needs a duplicate.
            internal bool TryRowReference(object alias, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RowReference? row)
            {
                if (alias is NeoObjectRecord record && ReferenceEquals(record.referenceIndex, rowReverseIndex))
                {
                    row = record.reference;
                    return row != null;
                }
                return rowReverseIndex.TryGetValue(alias, out row);
            }

            // Shared with the context's family, like its frames.
            private CollectionRowCache? collectionRows;

            /// <summary>The row a list, set or dictionary aliases, or null.</summary>
            internal RowReference? CollectionRowReference(object collection) =>
                (collectionRows ??= new CollectionRowCache()).Find(collection, rowReverseIndex);

            /// <summary>The detached slot a list aliases, or null.</summary>
            internal NeoGeneratedTypesSupport.DetachedCollectionOrigin? ArrayDetachedOrigin(object?[] array) =>
                (collectionRows ??= new CollectionRowCache()).Detached(array, rowReverseIndex);

            /// <summary>
            /// Records a list the evaluator just allocated, so its reads skip
            /// both alias lookups. Only a list no unwrap or slot has seen
            /// qualifies: those register an alias without moving the epoch.
            /// </summary>
            internal void NoteFreshList(object?[] list)
            {
                if (list.Length > 0)
                    (collectionRows ??= new CollectionRowCache()).NoteFresh(list, rowReverseIndex);
            }
            internal RowAliasIndex rowAliases => rowReverseIndex.aliases ?? rowReverseIndex.BuildAliases();
            internal RowAliasIndex? BuiltRowAliases => rowReverseIndex.aliases;

            internal ExpressionHandlers? expressionHandlers
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => expressionHandlersFrame < 0
                    ? expressionHandlersField
                    : frameStack!.frames[expressionHandlersFrame].expressionHandlers;
                private set => expressionHandlersField = value;
            }
            // A plain field for the same reason as thisValueField.
            private ExpressionHandlers? expressionHandlersField;
            // The frame holding the bound handlers, or -1 for the field, for
            // the same reason as functionCallStackFrame.
            private int expressionHandlersFrame = -1;
            /// <summary>
            /// True while a constructor body's own statements run. The body
            /// runs immediate, but a property it assigns gets a setter frame
            /// that may call a deferred Function. Frames, forks and collection
            /// callbacks clear it.
            /// </summary>
            internal bool constructorBody;
            /// <summary>
            /// Writable-context spec §7. The collection arguments of the
            /// constructor body whose own statements run, scoped exactly as
            /// <see cref="constructorBody"/>.
            /// </summary>
            internal object[]? constructorArguments;
            internal Dictionary<string, SchemaPlacement?> schemaPlacementCache
            {
                get;
            }
            internal Dictionary<(string classId, string schemaKey), string?> callableDispatchCache
            {
                get;
            }
            private Dictionary<(string classId, NeoValueOwnership? ownership, string rowId), IReadOnlyDictionary<string, NeoGenericEnvEntry>>? genericEnvironmentCacheStore;
            // Most invocations never resolve a receiver-bound generic
            // signature, so the cache is created on first use. Frames forked
            // before that keep their own; the resolution is a pure function
            // of the receiver, so a miss only repeats work.
            internal Dictionary<(string classId, NeoValueOwnership? ownership, string rowId), IReadOnlyDictionary<string, NeoGenericEnvEntry>>
                genericEnvironmentCache => genericEnvironmentCacheStore ??= new();
            internal NeoScriptAllocationTracker allocationTracker
            {
                get; private set;
            }
            // Only closures created directly in a declaration initializer capture this receiver.
            internal object? initializerClosureOwner;
            internal ClassMember? initializerPlacement
            {
                get; set;
            }
            /// <summary>Generic env of the instance whose member initializer is evaluating.</summary>
            internal IReadOnlyDictionary<string, NeoGenericEnvEntry>? initializerGenericEnv
            {
                get; set;
            }
            // Initializers replay authored declarations. Their generic environment
            // is always present, even for nongeneric classes, and follows the
            // initializer frame through nested construction and back on exit.
            internal bool IsEvaluatingInitializer => initializerGenericEnv is not null;
            /// <summary>
            /// P110 §5. The running generic function's type arguments, by
            /// position. Its own type parameters read them by index.
            /// </summary>
            internal TypeInfo[]? functionTypeArguments;
            internal TypeBinding? staticConstruction;
            internal TypeBinding? interfaceConstruction;
            /// <param name="slotOwnerEnv">
            /// The environment the slot's arguments read the owner's params
            /// in: where the slot was read, or the instance being initialized
            /// (P127 §1.2). Null for a replayed root, whose flat stamp carries
            /// them.
            /// </param>
            internal bool TryGetConstructionClassContext(
                ClassTypeInfo classInfo,
                out IReadOnlyDictionary<string, TypeBinding>? classArguments,
                out IReadOnlyDictionary<string, TypeBinding>? storedGenericBindings,
                out IReadOnlyDictionary<string, NeoGenericEnvEntry>? slotOwnerEnv)
            {
                string classId = classInfo.classId;
                storedGenericBindings = null;
                slotOwnerEnv = initializerPlacement?.ownerEnvironment ?? initializerGenericEnv;
                // A base slot closes a derived class's own params too:
                // `new ListBox<T>()` in `Box<List<T>>`.
                if (initializerPlacement?.classArguments is { } placementArguments
                    && (initializerPlacement.DeclaredClassId == classId
                        || NeoGeneratedTypesSupport.BaseSlotCloses(
                            client,
                            initializerPlacement.DeclaredClassId,
                            placementArguments,
                            classInfo,
                            slotOwnerEnv)))
                {
                    classArguments = placementArguments;
                    return true;
                }
                // P113 §1. An interface slot's arguments close the open row it determines.
                if (initializerPlacement?.DeclaredInterfaceId is not null
                    && client.SlotClassArguments(initializerPlacement, classId) is { } slotArguments)
                {
                    classArguments = slotArguments;
                    return true;
                }
                slotOwnerEnv = null;
                return client.TryGetReplayingVirtualInstanceClassContext(
                    classId, out classArguments, out storedGenericBindings);
            }
            internal CollectionCallbackPreparationMetrics?
                collectionCallbackPreparationMetrics
            {
                get; set;
            }

            private Action<NeoScriptDebugEvent>? debugSink;
            private bool hasDebugSink;

            /// <summary>Follows the client's sink, which can change while a pooled context waits, until one is set here.</summary>
            public Action<NeoScriptDebugEvent>? DebugSink
            {
                get => hasDebugSink ? debugSink : client.ScriptDebugSink;
                set
                {
                    debugSink = value;
                    hasDebugSink = true;
                }
            }
            internal readonly NeoScriptTraceState trace = new();

            public Context(
                NeoClient client,
                object? thisValue,
                object? rootValue,
                object? contextValue = null,
                INeoDialogueMemoryStore? memoryStore = null,
                IReadOnlyCollection<string>? getterCallStack = null,
                Dictionary<RowKey, RowViews>? rowUnwrapCache = null,
                RowReferences? rowReverseIndex = null,
                NeoValueOwnership valueOwnership = NeoValueOwnership.Save,
                IReadOnlyCollection<string>? setterCallStack = null,
                IReadOnlyList<string>? functionCallStack = null,
                Dictionary<string, SchemaPlacement?>? schemaPlacementCache = null,
                Dictionary<(string classId, string schemaKey), string?>? callableDispatchCache = null,
                Dictionary<
                    (string classId, NeoValueOwnership? ownership, string rowId),
                    IReadOnlyDictionary<string, NeoGenericEnvEntry>>?
                    genericEnvironmentCache = null,
                IReadOnlyList<string>? constructionStack = null)
            {
                this.client = client;
                Random = client.Random;
                this.thisValue = thisValue;
                this.rootValue = rootValue;
                this.contextValue = contextValue;
                this.memoryStore = memoryStore;
                getterCallStackField = getterCallStack ?? client.EmptyCallFrames;
                this.setterCallStack = setterCallStack ?? client.EmptyCallFrames;
                this.rowUnwrapCache = rowUnwrapCache ?? new Dictionary<RowKey, RowViews>();
                this.rowReverseIndex = rowReverseIndex
                    ?? new RowReferences();
                this.valueOwnership = valueOwnership;
                functionCallStackField = functionCallStack;
                // Placements depend on the exported schema, not the receiver or
                // invocation. Share them across getters and clear with schema caches.
                this.schemaPlacementCache = schemaPlacementCache
                    ?? client.ScriptSchemaPlacements;
                this.callableDispatchCache = callableDispatchCache
                    ?? client.ScriptCallableDispatch;
                genericEnvironmentCacheStore = genericEnvironmentCache;
                constructionStackField = constructionStack
                    ?? client.EmptyCallFrames;
                allocationTracker = new NeoScriptAllocationTracker();
            }

            // Invocation-local caches, allocations, and handlers intentionally stay shared.
            // Only receiver bindings and immutable call stacks differ between frames.
            internal Context CaptureOutFrame()
            {
                Context frame = Fork();
                // An out field assignment retains the caller's constructor privileges.
                frame.constructorBody = constructorBody;
                frame.constructorArguments = constructorArguments;
                return frame;
            }

            private Context Fork()
            {
                allocationTracker.ReusableContext = false;
                // Shared, like ShareFrames' family: a fork of its own would
                // build a fresh cache on its first collection read.
                collectionRows ??= new CollectionRowCache();
                var fork = (Context)MemberwiseClone();
                fork.constructorBody = false;
                fork.constructorArguments = null;
                // A fork can outlive the frames it was made in.
                if (functionCallStackFrame >= 0)
                {
                    fork.functionCallStackField = CurrentFunctionCallStack;
                    fork.functionCallStackFrame = -1;
                }
                if (expressionHandlersFrame >= 0)
                {
                    fork.expressionHandlersField = expressionHandlers;
                    fork.expressionHandlersFrame = -1;
                }
                if (getterCallStackFrame >= 0)
                {
                    fork.getterCallStackField = getterCallStack;
                    fork.getterCallStackFrame = -1;
                }
                if (constructionStackFrame >= 0)
                {
                    fork.constructionStackField = constructionStack;
                    fork.constructionStackFrame = -1;
                }
                return fork;
            }

            internal void ClearDirectInvocation()
            {
                thisValueField = null;
                if (initializerClosureOwner is not null)
                    initializerClosureOwner = null;
                // These are properties: a null store through an inlined
                // setter still pays a write barrier, so skip clear ones.
                if (contextValue is not null)
                    contextValue = null;
                if (memoryStore is not null)
                    memoryStore = null;
                if (initializerPlacement is not null)
                    initializerPlacement = null;
                if (initializerGenericEnv is not null)
                    initializerGenericEnv = null;
                if (functionTypeArguments is not null)
                    functionTypeArguments = null;
                staticConstruction = null;
                interfaceConstruction = null;
                // A C# setter entered its setter here.
                if (!ReferenceEquals(setterCallStack, client.EmptyCallFrames))
                    setterCallStack = client.EmptyCallFrames;
                genericEnvironmentCacheStore?.Clear();
                immediateExpressionContext = null;
                immediateExpressionSource = null;
                immediateExpressionState = null;
                immediateExpressionOptions = null;
                // The function binding stays: the next direct function call
                // usually binds the same call stack and handlers, and
                // skipping those stores skips their write barriers. Any
                // other renter clears it first.
            }

            /// <summary>Drops the call stack and handlers a direct function call left bound.</summary>
            internal void ClearFunctionBinding()
            {
                functionCallStackField = null;
                expressionHandlersField = null;
            }

            /// <summary>
            /// Binds the root or receiver on a context no frame has seen yet.
            /// The fork-per-binding helpers below exist for contexts already in
            /// use; a freshly created one is bound in place.
            /// </summary>
            internal void BindRoot(object? value) => rootValue = value;
            internal void BindThis(object? value) => thisValue = value;
            internal void BindDialogue(object? receiver, object dialogue, INeoDialogueMemoryStore? memory)
            {
                thisValue = receiver;
                contextValue = dialogue;
                memoryStore = memory;
            }

            // Only for a newly created direct-call context that no frame has seen.
            internal void BindFunction(IReadOnlyList<string> directCallStack, object? receiver)
            {
                if (!ReferenceEquals(functionCallStackField, directCallStack))
                    functionCallStackField = directCallStack;
                // A pooled context comes back with a null receiver, which a
                // static call keeps: skip that store's write barrier.
                if (!ReferenceEquals(thisValueField, receiver))
                    thisValueField = receiver;
            }

            /// <summary>
            /// The immediate-mode expression context built from THIS frame, so
            /// nested statement blocks (if/else branches, loop bodies) reuse it
            /// instead of forking a context and two handler closures per block.
            /// <see cref="immediateExpressionSource"/> pins the owner: a fork
            /// copies these fields but fails the identity check and rebuilds.
            /// </summary>
            internal Context? immediateExpressionContext;
            internal Context? immediateExpressionSource;
            internal object? immediateExpressionState;
            internal object? immediateExpressionOptions;

            internal NeoScriptExecutor.ErrorHandlerFrame? errorHandler;
            internal NSGetterRuntimeError? caughtError;

            internal Context WithErrorHandler(NeoScriptExecutor.ErrorHandlerFrame? handler, NSGetterRuntimeError? caught = null)
            {
                Context child = Fork();
                child.errorHandler = handler;
                child.caughtError = caught;
                return child;
            }

            internal Context WithThis(object? value)
            {
                Context child = Fork();
                child.thisValue = value;
                return child;
            }

            internal Context WithRoot(object? value)
            {
                Context child = Fork();
                child.rootValue = value;
                return child;
            }

            internal Context WithContext(object? value)
            {
                Context child = Fork();
                child.contextValue = value;
                return child;
            }

            internal Context WithMemoryStore(INeoDialogueMemoryStore? value)
            {
                Context child = Fork();
                child.memoryStore = value;
                return child;
            }

            internal Context WithExpressionHandlers(ExpressionHandlers handlers)
            {
                Context child = Fork();
                child.expressionHandlers = handlers;
                return child;
            }

            internal Context WithSetterPushed(string memberId, object? receiver)
            {
                Context child = Fork();
                child.PushSetter(memberId, receiver);
                return child;
            }

            /// <summary>Enters a setter on a context its caller owns outright, without a fork.</summary>
            internal void PushSetter(string memberId, object? receiver)
            {
                setterCallStack = NextSetterStack(memberId);
                thisValue = receiver;
            }

            private IReadOnlyList<string> NextSetterStack(string memberId) => CallFrameStack.Push(
                setterCallStack as IReadOnlyList<string> ?? NeoCollections.Snapshot(setterCallStack), memberId);

            internal int EnterSetter(string memberId, object? receiver)
            {
                var next = NextSetterStack(memberId);
                int frame = EnterThis(receiver);
                frameStack!.frames[frame].callerSetters = setterCallStack;
                setterCallStack = next;
                return frame;
            }

            internal Context WithFunctionPushed(
                string memberId, IReadOnlyList<string> directCallStack, object? receiver, TypeInfo[]? typeArguments)
            {
                Context child = Fork();
                child.functionCallStackField = PushFunction(child.functionCallStackField, memberId, directCallStack);
                child.thisValue = receiver;
                child.functionTypeArguments = typeArguments;
                return child;
            }

            /// <summary>Binds a generic callee's type arguments inside the frame its call entered.</summary>
            internal void BindFunctionTypeArguments(TypeInfo[]? typeArguments)
            {
                if (!ReferenceEquals(functionTypeArguments, typeArguments))
                    functionTypeArguments = typeArguments;
            }

            /// <summary>
            /// The state a synchronous frame changes on the context it runs in,
            /// restored by <see cref="ExitFunction"/>. Saved frames live on a
            /// <see cref="FrameStack"/> rather than in each caller's locals,
            /// which Mono zeroes on every call.
            /// </summary>
            internal struct FunctionFrame
            {
                internal object? thisValue;
                // The function stack and handlers the frame entered, and the
                // frames holding the caller's.
                internal IReadOnlyList<string>? functionCallStack;
                internal ExpressionHandlers? expressionHandlers;
                internal IReadOnlyCollection<string>? callerSetters;
                internal int callerFunctionCallStackFrame;
                internal int callerExpressionHandlersFrame;
                internal int callerGetterCallStackFrame;
                internal int callerConstructionStackFrame;
                // Whether the frame replaced this: most calls keep it, and
                // saving it anyway write-barriers.
                internal bool thisSaved;
                internal Context? immediateExpressionContext;
                internal Context? immediateExpressionSource;
                internal object? immediateExpressionState;
                internal object? immediateExpressionOptions;
                internal object? initializerClosureOwner;
                internal ClassMember? initializerPlacement;
                internal IReadOnlyDictionary<string, NeoGenericEnvEntry>? initializerGenericEnv;
                internal TypeInfo[]? functionTypeArguments;
                internal TypeBinding? staticConstruction;
                internal TypeBinding? interfaceConstruction;
                // Entered by getter and construction frames only.
                internal IReadOnlyCollection<string>? getterCallStack;
                internal IReadOnlyList<string>? constructionStack;
                internal bool constructorBody;
                internal object[]? constructorArguments;
            }

            /// <summary>
            /// Saved frames, innermost last. Frames complete before their
            /// callers continue, so contexts sharing a row cache, which already
            /// run on one thread, share one stack. Exit clears a frame, so an
            /// entered one starts empty, except for its call stacks, handlers
            /// and saved <c>this</c>: those stay for the next frame at that
            /// depth, which usually stores the same ones and so skips their
            /// write barriers.
            /// </summary>
            internal sealed class FrameStack
            {
                internal FunctionFrame[] frames = new FunctionFrame[8];
                internal int depth;
            }

            private FrameStack? frameStack;

            private FrameStack Frames => frameStack ??= new FrameStack();

            /// <summary>Runs this new context's frames on <paramref name="family"/>'s stack.</summary>
            internal void ShareFrames(Context family)
            {
                frameStack = family.Frames;
                collectionRows = family.collectionRows ??= new CollectionRowCache();
            }

            internal void ShareAllocations(Context family) => allocationTracker = family.allocationTracker;

            /// <summary>
            /// Runs a synchronous function frame on this context instead of a
            /// fork: nothing retains a frame that completes before its caller
            /// continues, so the caller's state only needs to come back.
            /// Returns the frame <see cref="ExitFunction"/> restores.
            /// </summary>
            internal int EnterFunction(string memberId, IReadOnlyList<string> directCallStack, object? receiver)
            {
                IReadOnlyList<string> stack = PushFunction(CurrentFunctionCallStack, memberId, directCallStack);
                int frame = EnterThis(receiver);
                ref FunctionFrame entered = ref frameStack!.frames[frame];
                if (!ReferenceEquals(entered.functionCallStack, stack))
                    entered.functionCallStack = stack;
                functionCallStackFrame = frame;
                return frame;
            }

            /// <summary>
            /// Whether a constructor body still runs for <paramref name="owner"/>,
            /// so its readonly members still accept writes (P112 §3.6).
            /// </summary>
            internal bool IsConstructing(object owner)
            {
                if (constructorBody && SameReceiver(thisValueField, owner))
                    return true;
                if (frameStack is not { } stack)
                    return false;
                // A frame saves its caller's state; one that kept `this` saved none.
                object? callerThis = thisValueField;
                for (int i = stack.depth - 1; i >= 0; i--)
                {
                    ref FunctionFrame saved = ref stack.frames[i];
                    if (saved.thisSaved)
                        callerThis = saved.thisValue;
                    if (saved.constructorBody && SameReceiver(callerThis, owner))
                        return true;
                }
                return false;
            }

            private bool SameReceiver(object? receiver, object owner) =>
                ReferenceEquals(receiver, owner)
                || receiver is not null
                    && FindRowIdByReference(owner, this) is { } ownerId
                    && FindRowIdByReference(receiver, this) == ownerId;

            /// <summary>
            /// <see cref="EnterFunction"/> without a call-stack frame, for a
            /// synchronous body that runs against another <c>this</c>.
            /// </summary>
            internal int EnterThis(object? receiver)
            {
                FrameStack stack = Frames;
                int frame = stack.depth;
                if (frame == stack.frames.Length)
                    Array.Resize(ref stack.frames, frame * 2);
                stack.depth = frame + 1;
                // Mono write-barriers every reference stored here: the
                // usually-null fields keep the null exit left them.
                ref FunctionFrame saved = ref stack.frames[frame];
                saved.callerFunctionCallStackFrame = functionCallStackFrame;
                saved.callerExpressionHandlersFrame = expressionHandlersFrame;
                saved.callerGetterCallStackFrame = getterCallStackFrame;
                saved.callerConstructionStackFrame = constructionStackFrame;
                // The immediate expression fields are set and cleared together.
                if (immediateExpressionContext is not null)
                {
                    saved.immediateExpressionContext = immediateExpressionContext;
                    saved.immediateExpressionSource = immediateExpressionSource;
                    saved.immediateExpressionState = immediateExpressionState;
                    saved.immediateExpressionOptions = immediateExpressionOptions;
                    immediateExpressionContext = null;
                    immediateExpressionSource = null;
                    immediateExpressionState = null;
                    immediateExpressionOptions = null;
                }
                if (initializerClosureOwner is not null)
                {
                    saved.initializerClosureOwner = initializerClosureOwner;
                    initializerClosureOwner = null;
                }
                if (initializerPlacement is not null)
                    saved.initializerPlacement = initializerPlacement;
                if (initializerGenericEnv is not null)
                    saved.initializerGenericEnv = initializerGenericEnv;
                if (functionTypeArguments is not null)
                    saved.functionTypeArguments = functionTypeArguments;
                if (staticConstruction is not null)
                {
                    saved.staticConstruction = staticConstruction;
                    staticConstruction = null;
                }
                if (interfaceConstruction is not null)
                {
                    saved.interfaceConstruction = interfaceConstruction;
                    interfaceConstruction = null;
                }
                saved.constructorBody = constructorBody;
                constructorBody = false;
                if (constructorArguments is not null)
                {
                    saved.constructorArguments = constructorArguments;
                    constructorArguments = null;
                }
                if (!ReferenceEquals(thisValue, receiver))
                {
                    if (!ReferenceEquals(saved.thisValue, thisValue))
                        saved.thisValue = thisValue;
                    saved.thisSaved = true;
                    thisValue = receiver;
                }
                return frame;
            }

            /// <summary>
            /// Installs a function body's expression handlers inside
            /// <paramref name="frame"/>, which restores the caller's on exit;
            /// -1 binds them on a context no frame restores.
            /// </summary>
            internal void BindFrameHandlers(int frame, ExpressionHandlers handlers)
            {
                // Every call rebinds the same prebuilt handlers; an unchanged
                // field skips its write barrier.
                if (ReferenceEquals(expressionHandlers, handlers))
                    return;
                if (frame >= 0)
                {
                    ref FunctionFrame entered = ref frameStack!.frames[frame];
                    if (!ReferenceEquals(entered.expressionHandlers, handlers))
                        entered.expressionHandlers = handlers;
                    expressionHandlersFrame = frame;
                }
                else
                {
                    expressionHandlersField = handlers;
                }
            }

            /// <summary>
            /// A call from an empty stack takes the function's prebuilt
            /// one-frame stack: only pushed frames retain their callees.
            /// </summary>
            private static IReadOnlyList<string> PushFunction(
                IReadOnlyList<string>? stack,
                string memberId,
                IReadOnlyList<string> directCallStack) =>
                stack is null || stack.Count == 0 ? directCallStack : CallFrameStack.Push(stack, memberId);

            /// <summary>Restores the state <paramref name="frame"/> saved.</summary>
            internal void ExitFunction(int frame)
            {
                // Every frame is exited in a finally, so frame is the top one.
                FrameStack stack = frameStack!;
                stack.depth = frame;
                ref FunctionFrame saved = ref stack.frames[frame];
                // Most fields come back unchanged. Skipping those writes skips
                // their GC write barriers, which cost more than the compare.
                // Clearing the frame stores constant nulls, which skip them,
                // and so does restoring a caller's null.
                if (saved.thisSaved)
                {
                    if (saved.thisValue is { } callerThis)
                        thisValueField = callerThis;
                    else
                        thisValueField = null;
                    saved.thisSaved = false;
                }
                if (saved.callerSetters != null)
                {
                    setterCallStack = saved.callerSetters;
                    saved.callerSetters = null;
                }
                functionCallStackFrame = saved.callerFunctionCallStackFrame;
                expressionHandlersFrame = saved.callerExpressionHandlersFrame;
                getterCallStackFrame = saved.callerGetterCallStackFrame;
                constructionStackFrame = saved.callerConstructionStackFrame;
                if (!ReferenceEquals(immediateExpressionContext, saved.immediateExpressionContext))
                    immediateExpressionContext = saved.immediateExpressionContext;
                if (!ReferenceEquals(immediateExpressionSource, saved.immediateExpressionSource))
                    immediateExpressionSource = saved.immediateExpressionSource;
                if (!ReferenceEquals(immediateExpressionState, saved.immediateExpressionState))
                    immediateExpressionState = saved.immediateExpressionState;
                if (!ReferenceEquals(immediateExpressionOptions, saved.immediateExpressionOptions))
                    immediateExpressionOptions = saved.immediateExpressionOptions;
                if (saved.immediateExpressionContext is not null)
                {
                    saved.immediateExpressionContext = null;
                    saved.immediateExpressionSource = null;
                    saved.immediateExpressionState = null;
                    saved.immediateExpressionOptions = null;
                }
                if (!ReferenceEquals(initializerClosureOwner, saved.initializerClosureOwner))
                    initializerClosureOwner = saved.initializerClosureOwner;
                if (saved.initializerClosureOwner is not null)
                    saved.initializerClosureOwner = null;
                if (!ReferenceEquals(initializerPlacement, saved.initializerPlacement))
                    initializerPlacement = saved.initializerPlacement;
                saved.initializerPlacement = null;
                if (!ReferenceEquals(initializerGenericEnv, saved.initializerGenericEnv))
                    initializerGenericEnv = saved.initializerGenericEnv;
                saved.initializerGenericEnv = null;
                if (!ReferenceEquals(functionTypeArguments, saved.functionTypeArguments))
                    functionTypeArguments = saved.functionTypeArguments;
                saved.functionTypeArguments = null;
                if (!ReferenceEquals(staticConstruction, saved.staticConstruction))
                    staticConstruction = saved.staticConstruction;
                if (!ReferenceEquals(interfaceConstruction, saved.interfaceConstruction))
                    interfaceConstruction = saved.interfaceConstruction;
                saved.staticConstruction = null;
                saved.interfaceConstruction = null;
                constructorBody = saved.constructorBody;
                if (!ReferenceEquals(constructorArguments, saved.constructorArguments))
                    constructorArguments = saved.constructorArguments;
                saved.constructorArguments = null;
            }

            /// <summary>
            /// Opens a getter frame on this context instead of a fork: a
            /// getter completes before its caller continues, so nothing
            /// retains the frame.
            /// </summary>
            internal int EnterGetter(string memberId, object? receiver) =>
                EnterGetter(PushGetter(memberId), receiver);

            /// <summary>The getter call stack with <paramref name="memberId"/> pushed on it.</summary>
            internal IReadOnlyList<string> PushGetter(string memberId)
            {
                // The usual stack is a pushed frame: a class test is cheaper
                // than the interface test.
                IReadOnlyCollection<string> current = getterCallStack;
                return CallFrameStack.Push(
                    current as CallFrameStack ?? current as IReadOnlyList<string> ?? NeoCollections.Snapshot(current), memberId);
            }

            /// <summary><see cref="EnterGetter(string, object)"/> with the stack <see cref="PushGetter"/> built.</summary>
            internal int EnterGetter(IReadOnlyList<string> stack, object? receiver)
            {
                int frame = EnterThis(receiver);
                ref FunctionFrame entered = ref frameStack!.frames[frame];
                if (!ReferenceEquals(entered.getterCallStack, stack))
                    entered.getterCallStack = stack;
                getterCallStackFrame = frame;
                return frame;
            }

            /// <summary>
            /// Opens a construction frame on this context instead of a fork:
            /// a constructor cannot await, so nothing retains the frame once
            /// the construction returns.
            /// </summary>
            /// <param name="receiver">The frame's <c>this</c>.</param>
            internal int EnterConstruction(string label, object? receiver) =>
                EnterConstructionStack(CallFrameStack.Push(constructionStack, label), receiver);

            /// <param name="siteFrames">The construction site's frames, see <see cref="CallFrameStack.Push(IReadOnlyList{string}, string, ref CallFrameStack?[])"/>.</param>
            internal int EnterConstruction(string label, ref CallFrameStack?[]? siteFrames) =>
                EnterConstructionStack(CallFrameStack.Push(constructionStack, label, ref siteFrames), thisValue);

            private int EnterConstructionStack(IReadOnlyList<string> stack, object? receiver)
            {
                int frame = EnterThis(receiver);
                ref FunctionFrame entered = ref frameStack!.frames[frame];
                if (!ReferenceEquals(entered.constructionStack, stack))
                    entered.constructionStack = stack;
                constructionStackFrame = frame;
                return frame;
            }

        }

        /// <summary>
        /// Reference equality for visited collections and patched aliases
        /// on netstandard2.1.
        /// </summary>
        internal sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new();
            bool IEqualityComparer<object>.Equals(object? x, object? y) => ReferenceEquals(x, y);
            int IEqualityComparer<object>.GetHashCode(object obj) =>
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }

        // Contexts sharing aliases share both lookup directions. Allocate
        // the weak table only for values that cannot carry their own row.
        public sealed class RowReferences
        {
            private ConditionalWeakTable<object, RowReference>? entries;
            internal RowAliasIndex? aliases;

            internal RowAliasIndex BuildAliases()
            {
                var index = new RowAliasIndex();
                if (entries != null)
                    foreach (var pair in entries)
                        index.Add(pair.Key, pair.Value);
                return aliases = index;
            }

            internal ConditionalWeakTable<object, RowReference> Entries => entries ??= new();
            internal void Add(object key, RowReference row) => Entries.Add(key, row);
            internal void Remove(object key) => entries?.Remove(key);
            internal bool TryGetValue(object key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RowReference? value)
            {
                value = null;
                return entries != null && entries.TryGetValue(key, out value);
            }
        }

        /// <summary>
        /// Lists and dictionaries a context family looked up in its row
        /// reverse index, and lists in the detached-origin table, as of
        /// <see cref="CollectionAliasEpoch"/>: a weak-table lookup takes a
        /// lock and hashes the collection, and frames read the same ones
        /// again and again (an enum value is a shared one-entry list). A
        /// collection becomes an alias only when first unwrapped or exposed,
        /// so a miss stays a miss until the epoch moves. Direct-mapped by identity hash, which Mono's non-moving GC
        /// derives from the address without a call.
        /// </summary>
        private sealed class CollectionRowCache
        {
            private struct Entry
            {
                internal object? collection;
                internal RowReference? row;
                internal NeoGeneratedTypesSupport.DetachedCollectionOrigin? detached;
                internal int epoch;
                internal bool detachedKnown;
            }

            private const int Capacity = 64;
            private const int IndexShift = 26;
            // Short-lived contexts often only read a single collection.
            // Keep its slot here until a second distinct collection arrives.
            private Entry first;
            private Entry[]? entries;
            private RowReferences? table;

            internal RowReference? Find(object collection, RowReferences index) =>
                Slot(collection, index).row;

            internal void NoteFresh(object?[] array, RowReferences index)
            {
                ref Entry entry = ref EntryFor(array, index);
                entry.collection = array;
                entry.row = null;
                entry.detached = null;
                entry.detachedKnown = true;
                entry.epoch = CollectionAliasEpoch;
            }

            internal NeoGeneratedTypesSupport.DetachedCollectionOrigin? Detached(
                object?[] array,
                RowReferences index)
            {
                ref Entry entry = ref Slot(array, index);
                if (!entry.detachedKnown)
                {
                    NeoGeneratedTypesSupport.TryGetDetachedCollectionOrigin(array, out entry.detached);
                    entry.detachedKnown = true;
                }
                return entry.detached;
            }

            private ref Entry Slot(object collection, RowReferences index)
            {
                int current = CollectionAliasEpoch;
                ref Entry entry = ref EntryFor(collection, index);
                if (entry.epoch != current || !ReferenceEquals(entry.collection, collection))
                {
                    index.TryGetValue(collection, out RowReference? row);
                    if (row is null && collection is object?[] array
                        && runtimeLists.Find(array) is { } identity)
                        row = ReferenceEquals(identity.referenceIndex, index) ? identity.reference : null;
                    entry.collection = collection;
                    entry.row = row;
                    entry.detached = null;
                    entry.detachedKnown = false;
                    entry.epoch = current;
                }
                return ref entry;
            }

            private ref Entry EntryFor(object collection, RowReferences index)
            {
                if (!ReferenceEquals(table, index))
                {
                    first = default;
                    if (entries != null)
                        Array.Clear(entries, 0, Capacity);
                    table = index;
                }
                if (entries is null)
                {
                    if (first.collection is null || ReferenceEquals(first.collection, collection))
                        return ref first;
                    entries = new Entry[Capacity];
                    entries[IndexOf(first.collection)] = first;
                    first = default;
                }
                return ref entries[IndexOf(collection)];
            }

            private static int IndexOf(object collection) =>
                (int)((uint)RuntimeHelpers.GetHashCode(collection) * 2654435769u >> IndexShift);
        }

        internal sealed class RowAliasIndex
        {
            private readonly Dictionary<RowKey, List<WeakReference<object>>> rows = new();
            // Evicted fixed-size unwraps: their reads and writes go through
            // their row, so a write skips them, but a move, shadow or removal
            // still finds them. A key here always has a (maybe empty) list in rows.
            private readonly Dictionary<RowKey, List<WeakReference<object>>> settled = new();
            internal Dictionary<RowKey, List<WeakReference<object>>>.KeyCollection Keys => rows.Keys;

            // An evicted row's bucket can be reused after the last consumer returns.
            private readonly Stack<List<WeakReference<object>>> spare = new();
            private int enumerating;
            internal void Add(object alias, RowReference row)
            {
                RowKey key = RowCacheRowKey(row.ownership, row.valueId);
                if (!rows.TryGetValue(key, out var aliases))
                {
                    if (spare.Count != 0)
                    {
                        aliases = spare.Pop();
                        aliases[0].SetTarget(alias);
                        rows.Add(key, aliases);
                        return;
                    }
                    rows.Add(key, aliases = new(1));
                }
                aliases.Add(new WeakReference<object>(alias));
            }

            internal bool HasLive(Context ctx, RowKey key)
            {
                return rows.TryGetValue(key, out var aliases) && (Live(aliases) || settled.TryGetValue(key, out var kept) && Live(kept));
                bool Live(List<WeakReference<object>> values)
                {
                    foreach (var weak in values)
                        if (weak.TryGetTarget(out var alias) && ctx.TryRowReference(alias, out var row)
                            && row.ownership == key.ownership && row.valueId == key.rowId)
                            return true;
                    return false;
                }
            }

            internal void Evict(Context ctx, RowKey key)
            {
                if (rows.Count == 0 || !rows.Remove(key, out var aliases))
                    return;
                Clear(aliases);
                if (settled.Remove(key, out var kept))
                    Clear(kept);
                if (aliases.Count == 1 && spare.Count < 2048 && enumerating == 0)
                {
                    aliases[0].SetTarget(null!);
                    spare.Push(aliases);
                }
                void Clear(List<WeakReference<object>> values)
                {
                    foreach (var weak in values)
                        if (weak.TryGetTarget(out var alias))
                            RemoveRowReference(ctx, alias);
                }
            }

            /// <summary>
            /// Moves an evicted unwrap out of the aliases a write patches. A
            /// fixed-size array the row outgrew is never the canonical view
            /// again, so patching it on each write only costs time.
            /// </summary>
            internal void Settle(object alias, RowReference row)
            {
                RowKey key = RowCacheRowKey(row.ownership, row.valueId);
                if (!rows.TryGetValue(key, out var aliases) || RemoveAlias(aliases, alias) is not { } weak)
                    return;
                if (!settled.TryGetValue(key, out var kept))
                    settled[key] = kept = new();
                // A frequently resized row can outlive thousands of snapshots
                // without the global cache ever filling. Prune before growing.
                else if (kept.Count == kept.Capacity && enumerating == 0)
                    kept.RemoveAll(Collected);
                kept.Add(weak);
            }

            internal void Remove(object alias, RowReference row)
            {
                RowKey key = RowCacheRowKey(row.ownership, row.valueId);
                if (!rows.TryGetValue(key, out var aliases))
                    return;
                RemoveAlias(aliases, alias);
                if (settled.TryGetValue(key, out var kept))
                    RemoveAlias(kept, alias);
                DropIfEmpty(key, aliases);
            }

            internal IEnumerable<object> Get(NeoValueOwnership ownership, string id)
            {
                RowKey key = RowCacheRowKey(ownership, id);
                return rows.TryGetValue(key, out var aliases) ? Enumerate(key, aliases) : Array.Empty<object>();
            }

            // Avoid allocating an iterator per store for every unobserved row.
            private IEnumerable<object> Enumerate(RowKey key, List<WeakReference<object>> aliases)
            {
                enumerating++;
                try
                {
                    for (int i = aliases.Count - 1; i >= 0; i--)
                        if (aliases[i].TryGetTarget(out var target))
                            yield return target;
                        else
                            aliases.RemoveAt(i);
                    if (settled.TryGetValue(key, out var kept))
                    {
                        for (int i = kept.Count - 1; i >= 0; i--)
                            if (kept[i].TryGetTarget(out var target))
                                yield return target;
                            else
                                kept.RemoveAt(i);
                    }
                    if (rows.TryGetValue(key, out var current) && ReferenceEquals(current, aliases))
                        DropIfEmpty(key, aliases);
                }
                finally
                {
                    enumerating--;
                }
            }

            /// <summary><see cref="Get"/> without its enumerator.</summary>
            internal void GetInto(NeoValueOwnership ownership, string id, List<object> into)
            {
                RowKey key = RowCacheRowKey(ownership, id);
                if (!rows.TryGetValue(key, out var aliases))
                    return;
                Collect(aliases, into);
                if (settled.TryGetValue(key, out var kept))
                    Collect(kept, into);
                DropIfEmpty(key, aliases);
            }

            /// <summary>The aliases a write patches: <see cref="GetInto"/> without the settled ones.</summary>
            internal bool OnlyView(RowKey key, object view) =>
                !rows.TryGetValue(key, out var aliases) || aliases.Count == 0
                || aliases.Count == 1 && aliases[0].TryGetTarget(out var alias) && ReferenceEquals(view, alias);

            internal void GetPatchableInto(NeoValueOwnership ownership, string id, List<object> into)
            {
                RowKey key = RowCacheRowKey(ownership, id);
                if (!rows.TryGetValue(key, out var aliases))
                    return;
                Collect(aliases, into);
                DropIfEmpty(key, aliases);
            }

            internal void DetachRuntimeList(Context ctx, NeoValueOwnership ownership, string id, RuntimeListIdentity identity)
            {
                RowKey key = RowCacheRowKey(ownership, id);
                if (!rows.TryGetValue(key, out var aliases))
                    return;
                bool Detaches(WeakReference<object> weak)
                {
                    if (!weak.TryGetTarget(out var alias))
                        return true;
                    if (!ReferenceEquals(alias, identity)
                        && !(alias is object?[] array && runtimeLists.Find(array) is { } held
                            && ReferenceEquals(held, identity)))
                        return false;
                    RemoveRowReference(ctx, alias);
                    return true;
                }
                aliases.RemoveAll(Detaches);
                if (settled.TryGetValue(key, out var kept))
                    kept.RemoveAll(Detaches);
                DropIfEmpty(key, aliases);
            }

            internal void Remove(NeoValueOwnership ownership, string id)
            {
                RowKey key = RowCacheRowKey(ownership, id);
                rows.Remove(key);
                settled.Remove(key);
            }

            internal bool Contains(RowKey key) => rows.ContainsKey(key);

            private static WeakReference<object>? RemoveAlias(List<WeakReference<object>> aliases, object alias)
            {
                WeakReference<object>? found = null;
                for (int i = aliases.Count - 1; i >= 0; i--)
                {
                    if (!aliases[i].TryGetTarget(out var target))
                    {
                        aliases.RemoveAt(i);
                    }
                    else if (ReferenceEquals(target, alias))
                    {
                        found = aliases[i];
                        aliases.RemoveAt(i);
                    }
                }
                return found;
            }

            private static void Collect(List<WeakReference<object>> aliases, List<object> into)
            {
                for (int i = aliases.Count - 1; i >= 0; i--)
                    if (aliases[i].TryGetTarget(out var target))
                        into.Add(target);
                    else
                        aliases.RemoveAt(i);
            }

            private void DropIfEmpty(RowKey key, List<WeakReference<object>> aliases)
            {
                if (aliases.Count != 0)
                    return;
                if (settled.TryGetValue(key, out var kept))
                {
                    if (kept.Count != 0)
                        return;
                    settled.Remove(key);
                }
                rows.Remove(key);
            }

            private static readonly Predicate<WeakReference<object>> Collected = alias => !alias.TryGetTarget(out _);
            private readonly List<RowKey> emptied = new();

            /// <summary>
            /// Drops collected aliases. A row that is read again after each
            /// cache bound but never written would otherwise keep one dead
            /// reference per bound. The bound prunes right after it clears
            /// the cache, while the unwraps it dropped are still alive, so
            /// each prune reclaims the previous bound's aliases.
            /// </summary>
            internal void Prune()
            {
                foreach (var entry in settled)
                    entry.Value.RemoveAll(Collected);
                foreach (var entry in rows)
                {
                    entry.Value.RemoveAll(Collected);
                    if (entry.Value.Count == 0)
                        emptied.Add(entry.Key);
                }
                foreach (RowKey key in emptied)
                    DropIfEmpty(key, rows[key]);
                emptied.Clear();
            }
        }

        // Moves after any list or dictionary becomes or stops being a row
        // alias, or a list becomes a detached-slot alias, so a variable can
        // remember what its list aliased as of a count.
        private static int collectionAliasEpoch = 1;

        internal static int CollectionAliasEpoch => collectionAliasEpoch;

        internal static void NoteCollectionAlias() => collectionAliasEpoch++;

        private static void SetRowReference(Context ctx, object alias, RowReference row)
        {
            PreserveIdentityHash(ctx, alias, row.valueId);
            // Reads only need object-to-row lookup. Build the reverse alias lists
            // on the first write that must update existing CLR aliases.
            RowAliasIndex? aliases = ctx.BuiltRowAliases;
            if (aliases is not null && ctx.TryRowReference(alias, out var previous))
                aliases.Remove(alias, previous);
            ctx.rowReverseIndex.Remove(alias);
            AttachTupleHandle(ctx.client, alias, row.valueId);
            ctx.client.MarkScriptViews(row.valueId);
            ctx.rowReverseIndex.Add(alias, row);
            if (alias is object?[] or RuntimeSet or IDictionary<string, object?>)
                NoteCollectionAlias();
            aliases?.Add(alias, row);
            if (alias is RuntimeListIdentity list)
            {
                list.reference = row;
                list.referenceIndex = ctx.rowReverseIndex;
            }
            if (alias is NeoObjectRecord record)
            {
                record.reference = row;
                record.referenceIndex = ctx.rowReverseIndex;
            }
        }

        // A just-materialized unwrap: no entry to replace, and no variable
        // could have remembered it as a plain list, so the epoch stays.
        private static void AddFreshRowReference(Context ctx, object alias, RowReference row)
        {
            AttachTupleHandle(ctx.client, alias, row.valueId);
            var aliases = ctx.BuiltRowAliases;
            if (aliases == null || alias is not NeoObjectRecord)
                ctx.rowReverseIndex.Add(alias, row);
            aliases?.Add(alias, row);
            if (alias is NeoObjectRecord record)
            {
                record.reference = row;
                record.referenceIndex = ctx.rowReverseIndex;
            }
        }

        private static void RemoveRowReference(Context ctx, object alias)
        {
            ctx.rowReverseIndex.Remove(alias);
            if (alias is RuntimeListIdentity list && ReferenceEquals(list.referenceIndex, ctx.rowReverseIndex))
            {
                list.reference = null;
                list.referenceIndex = null;
            }
            if (alias is object?[] or RuntimeSet or IDictionary<string, object?>)
                NoteCollectionAlias();
            if (alias is NeoObjectRecord record && ReferenceEquals(record.referenceIndex, ctx.rowReverseIndex))
            {
                record.reference = null;
                record.referenceIndex = null;
                record.ReleaseChildren();
            }
        }

        /// <summary>Ownership-qualified row identity used as an allocation-free cache key.</summary>
        public readonly struct RowKey : IEquatable<RowKey>
        {
            internal readonly NeoValueOwnership ownership;
            // Hashed once, so a key that probes several tables hashes its id
            // once. It fills the struct's padding beside the ownership.
            private readonly int hash;
            internal readonly string rowId;
            internal RowKey(NeoValueOwnership ownership, string rowId) : this(ownership, rowId, rowId.GetHashCode()) { }
            internal RowKey(NeoValueOwnership ownership, string rowId, int rowHash)
            {
                this.ownership = ownership;
                this.rowId = rowId;
                hash = unchecked(rowHash * 31 + (int)ownership);
            }
            public bool Equals(RowKey other) => ownership == other.ownership && SameId(rowId, other.rowId);
            public override bool Equals(object? obj) => obj is RowKey other && Equals(other);
            public override int GetHashCode() => hash;
        }

        // The view and its declaration live in the same entry. Most rows
        // have just one declaration, and eviction removes them all at once.
        internal readonly struct View
        {
            internal readonly string? member;
            internal readonly object? value;
            internal View(string? member, object? value)
            {
                this.member = member;
                this.value = value;
            }
        }
        public struct RowViews
        {
            private View first;
            private List<View>? extra;
            internal int Count
            {
                get; private set;
            }
            internal View this[int i] => i == 0 ? first : extra![i - 1];
            private int Index(string? member)
            {
                if (Count == 0)
                    return -1;
                if (SameId(first.member, member))
                    return 0;
                for (int i = 1; i < Count; i++)
                    if (SameId(this[i].member, member))
                        return i;
                return -1;
            }
            internal bool TryGet(string? member, out object? value)
            {
                int i = Index(member);
                value = i < 0 ? null : this[i].value;
                return i >= 0;
            }
            internal void Set(View item)
            {
                int i = Index(item.member);
                if (i < 0)
                    i = Count++;
                if (i == 0)
                    first = item;
                else if (extra == null || i > extra.Count)
                    (extra ??= new()).Add(item);
                else
                    extra[i - 1] = item;
            }
            internal void Remove(string? member)
            {
                int i = Index(member);
                if (i < 0)
                    return;
                if (--Count == 0)
                    first = default;
                else
                {
                    if (i == 0)
                    {
                        first = extra![Count - 1];
                        i = Count;
                    }
                    extra!.RemoveAt(i - 1);
                }
            }
        }

        public sealed class RowReference
        {
            public string valueId
            {
                get;
            }
            public NeoValueOwnership ownership
            {
                get;
            }
            public string? classId
            {
                get;
            }
            internal JsonMember? member
            {
                get;
            }
            // Only collection aliases need entry caches. Class references
            // already have their complete member and class identity. One
            // whose string fields fill variables keeps their texts in the
            // field it leaves empty, as a TextCache, so neither a reference
            // nor a collection's cache is larger for them.
            private CollectionCache? collection;
            private class CollectionCache
            {
                internal MemberValue? source;
                internal object? membership;
                internal bool collectionMembersResolved;
                internal JsonMember? collectionMember;
                internal JsonMember? entryMember;
                internal bool heldTypeResolved;
                internal CollectionTypeInfo? heldType;
                internal EntrySlot[]? entryNodes;
                internal string? key;
                internal NeoValueNode? keyedNode;
            }

            private sealed class TextCache : CollectionCache
            {
                internal TextSlot[] slots = new TextSlot[2];
                internal int count;
            }

            /// <summary>The row's value node, kept so repeated reads skip the id lookup.</summary>
            internal NeoValueNode? node;
            private NeoClassNode? classNode;
            // The class id instance classNode was last matched to: row class
            // ids are separate strings from the schema's, so reads of the same
            // row compare by reference instead of by content.
            private string? classNodeKey;

            /// <summary>The class node <see cref="ClassNode"/> kept for this exact <paramref name="classId"/> string, or null.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal NeoClassNode? CachedClassNode(string classId) =>
                classNode is { live: true } cached && ReferenceEquals(classNodeKey, classId) ? cached : null;

            /// <summary>The class node of <paramref name="classId"/>, kept across reads of this row.</summary>
            internal NeoClassNode ClassNode(NeoClient client, string classId)
            {
                if (classNode is { live: true } cached && ReferenceEquals(classNodeKey, classId))
                    return cached;
                if (classNode is not { live: true } current || !SameId(current.Id, classId))
                    classNode = client.ResolveClassNode(classId);
                classNodeKey = classId;
                return classNode;
            }

            public RowReference(
                string valueId,
                NeoValueOwnership ownership,
                string? classId = null,
                JsonMember? member = null)
            {
                this.valueId = valueId;
                this.ownership = ownership;
                this.classId = classId;
                this.member = member;
            }

            private struct EntrySlot
            {
                internal string id;
                internal NeoValueNode node;
            }

            // Keep the hot getters on this receiver even when their id hashes collide.
            // An identity hash avoids hashing the whole id. Another string
            // instance can miss this hint, but the client compares ids by value.
            // Null ends a probe chain. A forgotten entry can be reused but cannot end it.
            private NeoClient.GetterMemoEntry?[]? getterSlots;
            private const int GetterSlots = 8;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static int GetterIndex(string id) =>
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(id) & (GetterSlots - 1);

            internal NeoClient.GetterMemoEntry? MemoizedGetter(string memberId, NeoValueOwnership readOwnership)
            {
                if (getterSlots is not { } slots)
                    return null;
                int start = GetterIndex(memberId);
                for (int i = 0; i < GetterSlots; i++)
                {
                    var entry = slots[(start + i) & (GetterSlots - 1)];
                    if (entry == null)
                        break;
                    if (!entry.forgotten && entry.key.readOwnership == readOwnership && SameId(entry.key.memberId, memberId))
                        return entry;
                }
                return null;
            }

            internal void RememberGetter(string memberId, NeoClient.GetterMemoEntry entry)
            {
                var slots = getterSlots ??= new NeoClient.GetterMemoEntry?[GetterSlots];
                int start = GetterIndex(memberId);
                for (int i = 0; i < GetterSlots; i++)
                {
                    int index = (start + i) & (GetterSlots - 1);
                    if (ReferenceEquals(slots[index], entry))
                        return;
                    if (slots[index] is not { forgotten: false })
                    {
                        slots[index] = entry;
                        return;
                    }
                }
                slots[start] = entry;
            }

            private struct TextSlot
            {
                internal string rowId;
                internal NeoValueOwnership readOwnership;
                internal NeoKeptText text;
            }

            // The texts this row keeps of its string fields, by row id.
            // Apart from the getters, so texts never crowd a getter out. A
            // slot keeps its text after the memo forgets it, so the next
            // fill reuses it.
            private const int MaxTextSlots = 8;

            /// <summary>
            /// The text this instance last kept of its string field stored at
            /// <paramref name="rowId"/>, current or not.
            /// </summary>
            internal NeoKeptText? KeptText(string rowId, NeoValueOwnership readOwnership)
            {
                if (collection is not TextCache cache)
                    return null;
                TextSlot[] slots = cache.slots;
                for (int i = 0; i < cache.count; i++)
                {
                    ref TextSlot slot = ref slots[i];
                    // A site passes the same id instance every time.
                    if (slot.readOwnership == readOwnership
                        && (ReferenceEquals(slot.rowId, rowId) || slot.rowId == rowId))
                        return slot.text;
                }
                return null;
            }

            internal void KeepText(string rowId, NeoValueOwnership readOwnership, NeoKeptText text)
            {
                if (collection is not TextCache cache)
                {
                    // A reference that already caches as a collection alias
                    // keeps no text: its reads take the memo's own lookup.
                    if (collection is not null)
                        return;
                    collection = cache = new TextCache();
                }
                for (int i = 0; i < cache.count; i++)
                {
                    ref TextSlot slot = ref cache.slots[i];
                    if (slot.readOwnership == readOwnership && string.Equals(slot.rowId, rowId))
                    {
                        if (!ReferenceEquals(slot.text, text))
                            slot.text = text;
                        return;
                    }
                }
                // Bounded: further texts take the memo's own lookup.
                if (cache.count == MaxTextSlots)
                    return;
                if (cache.count == cache.slots.Length)
                    Array.Resize(ref cache.slots, cache.count * 2);
                cache.slots[cache.count++] = new TextSlot
                {
                    rowId = rowId,
                    readOwnership = readOwnership,
                    text = text,
                };
            }

            // Probing one position in a large list must not allocate a slot
            // for every row. Collisions evict a hint; the id verifies every hit.
            private const int EntrySlots = 64;

            internal NeoValueNode? EntryNode(int index, object? id)
            {
                index &= EntrySlots - 1;
                return collection?.entryNodes is { } slots && index < slots.Length && ReferenceEquals(slots[index].id, id)
                    ? slots[index].node
                    : null;
            }

            internal void RememberEntryNode(int index, int count, object? id, NeoValueNode? node)
            {
                if (id is not string entryId || node is not { live: true })
                    return;
                index &= EntrySlots - 1;
                count = Math.Min(count, EntrySlots);
                ref var entryNodes = ref (collection ??= new()).entryNodes;
                if (entryNodes is null || entryNodes.Length < count)
                    Array.Resize(ref entryNodes, count);
                ref EntrySlot slot = ref entryNodes[index];
                // A repeat read finds its own slot; rewriting it would only
                // pay two GC write barriers.
                if (ReferenceEquals(slot.node, node) && ReferenceEquals(slot.id, entryId))
                    return;
                slot.id = entryId;
                slot.node = node;
            }

            // A dictionary row's last read entry node, so a repeated key
            // read skips the entry's id lookup. It holds while the entry
            // is that exact id string and its node lives.

            internal NeoValueNode? KeyedEntryNode(string id) =>
                collection is { } cache && ReferenceEquals(cache.key, id) ? cache.keyedNode : null;

            internal void RememberKeyedEntryNode(string id, NeoValueNode? node)
            {
                if (node is not { live: true })
                    return;
                var cache = collection ??= new();
                if (ReferenceEquals(cache.keyedNode, node) && ReferenceEquals(cache.key, id))
                    return;
                cache.key = id;
                cache.keyedNode = node;
            }

            /// <summary>The row's member, inferred once when the read carried none.</summary>
            internal JsonMember? CollectionMember(NeoClient client)
            {
                if (classId != null && member is not (ListMember or DictionaryMember))
                    return member;
                return ResolveCollectionMembers(client).collectionMember;
            }

            /// <summary>
            /// The declared entry member of a List or Dictionary row, resolved
            /// on the first entry read. Authored String entries carry no
            /// localization mode, so only this member says an entry stores a
            /// text id; entry reads pass it as a member read passes its own.
            /// </summary>
            internal JsonMember? EntryMember(NeoClient client)
            {
                return ResolveCollectionMembers(client).entryMember;
            }

            internal void RecordCollectionSource(NeoClient client, MemberValue source)
            {
                var cache = collection ??= new();
                cache.source = source;
                if (member is ListMember list && client.IsUnorderedList(list))
                    cache.membership = client.MembershipVersion(source);
            }

            internal MemberValue? CollectionSource => collection?.source;

            internal bool IsCurrentCollection(NeoClient client) =>
                collection?.source is { } source
                && ReferenceEquals(source, client.ReadValue(ownership, valueId, ref node))
                && (member is not ListMember list || !client.IsUnorderedList(list)
                    || collection.membership != null && ReferenceEquals(collection.membership, client.MembershipVersion(source)));

            /// <summary>The row's own collection type, built once: its member and bindings don't change.</summary>
            internal CollectionTypeInfo? HeldType(NeoClient client)
            {
                if (member is ClassMember || member == null && classId != null)
                    return null;
                var cache = collection ??= new();
                if (!cache.heldTypeResolved)
                {
                    cache.heldType = StoredCollectionType(this, client);
                    cache.heldTypeResolved = true;
                }
                return cache.heldType;
            }

            private CollectionCache ResolveCollectionMembers(NeoClient client)
            {
                var cache = collection ??= new();
                if (cache.collectionMembersResolved)
                    return cache;
                cache.collectionMembersResolved = true;
                cache.collectionMember = member;
                if (member == null && classId == null)
                    client.TryInferMemberForValueId(valueId, out cache.collectionMember);
                if (cache.collectionMember is ListMember or DictionaryMember
                    && client.TryGetValue(ownership, valueId, out MemberValue? row))
                    cache.entryMember = client.TryResolveCollectionEntryMember(cache.collectionMember, row);
                return cache;
            }
        }

        // ---------------------------------------------------------------
        // Entry
        // ---------------------------------------------------------------

        /// <summary>
        /// Walks <paramref name="getter"/> and returns the produced
        /// value. Throws <see cref="NSGetterRuntimeError"/> if the
        /// function falls off the end without an explicit return.
        /// </summary>
        public static object? Evaluate(FunctionWithReturnType getter, Context ctx) =>
            Evaluate(getter, ctx, Array.Empty<object?>());

        /// <summary>
        /// Evaluates a getter-shaped initializer with its optional class-header
        /// constructor parameters bound after <c>__this__</c>/<c>__root__</c>.
        /// P61 keeps these parameterized bodies only in declaration graphs;
        /// the declared-constructor path supplies the values when it creates a
        /// concrete instance.
        /// </summary>
        /// <param name="handlerFrame">
        /// The frame the body runs in, or -1 for a context of its own: the
        /// immediate handlers are installed there, as an in-place function
        /// call installs them, instead of on a fork of the context per
        /// evaluation. Null leaves the context's handlers alone.
        /// </param>
        /// <param name="bareResult">Whether the caller takes a number as <see cref="Context.returnedNumber"/>.</param>
        internal static object? Evaluate(
            FunctionWithReturnType getter,
            Context ctx,
            object?[] argumentValues,
            int? handlerFrame = null,
            bool bareResult = false)
        {
            NeoScriptScopeLayout layout = getter.scopeLayout ??= new NeoScriptScopeLayout(getter);
            var scope = layout.RentScope();
            bool completed = false;
            try
            {
                // Declared parameters bind by slot, without hashing their names.
                if (layout.thisSlot >= 0)
                    scope.SetParameter(layout.thisSlot, ctx.thisValue);
                else
                    scope["__this__"] = ctx.thisValue;
                if (layout.rootSlot >= 0)
                    scope.SetParameter(layout.rootSlot, ctx.rootValue);
                else
                    scope["__root__"] = ctx.rootValue;
                // Only a dialogue body declares __context__. Any other body
                // gets it as a dynamic binding when there is one, as a
                // setter's does.
                if (layout.contextSlot >= 0)
                    scope.SetParameter(layout.contextSlot, ctx.contextValue);
                else if (ctx.contextValue is not null)
                    scope["__context__"] = ctx.contextValue;
                if (argumentValues.Length > 0
                    && (getter.parameters?.Length ?? 0) != argumentValues.Length + 2)
                {
                    throw new NSGetterRuntimeError(
                        $"Initializer declares {Math.Max(0, (getter.parameters?.Length ?? 0) - 2)} constructor parameter(s), but received {argumentValues.Length} value(s).");
                }
                for (int i = 0; i < argumentValues.Length; i++)
                {
                    scope.SetParameter(i + 2, CoerceNumericBinding(argumentValues[i], getter.parameters![i + 2].typeInfo, "getter argument", ctx));
                }
                // Getters, actions, setters, and NSFunctions now share the same
                // effect-capable executor. Writability is a compile/runtime target
                // property, not a reason to maintain a second pure interpreter.
                // Immediate options let every getter frame share the client's
                // prebuilt expression handlers instead of closing over its own.
                NeoScriptExecutionOptions options = NeoScriptExecutionOptions.ForImmediate(ctx.client);
                if (handlerFrame is int frame)
                    NeoScriptExecutor.PrepareFunctionContext(ctx, options, frame);
                // A body that only returns an expression, in a frame holding
                // the immediate handlers, skips the statement block and its
                // result unless its return suspends.
                NeoScriptExecutionResult result;
                if (getter.ReturnExpression is { } expression
                    && options is { AllowDeferredFunctionCalls: false, immediateHandlers: { } handlers }
                    && ReferenceEquals(ctx.expressionHandlers, handlers))
                {
                    if (NeoScriptExecutor.TryExecuteReturnExpression(
                        ctx.client, getter, expression, scope, ctx, options, bareResult, out object? returned, out result))
                    {
                        completed = true;
                        return returned;
                    }
                }
                else
                {
                    result = NeoScriptExecutor.Execute(
                        ctx.client,
                        getter,
                        scope,
                        ctx,
                        options);
                }
                if (result.IsPaused)
                {
                    throw new NSGetterRuntimeError(
                        $"Getter suspended on deferred Function '{result.SuspendedMemberId}'. Deferred calls are not supported by synchronous property evaluation.");
                }
                if (result.Returned)
                {
                    // `return intExpr;` on a Decimal-typed getter class-checks via
                    // exact int widening; the runtime number becomes a canonical
                    // decimal string here (mirrors the TS evaluator's return seam).
                    completed = true;
                    return result.ReturnValue;
                }
                throw new NSGetterRuntimeError("Function ended without a return statement");
            }
            finally
            {
                if (completed)
                    layout.ReturnScope(scope, ctx.client);
                else
                    layout.AbandonScope(scope);
            }
        }

        /// <summary>
        /// Materialises the unwrapped CLR shape for an
        /// <see cref="MemberValue"/> row through the per-context
        /// cache + reverse index. Public so external callers (notably
        /// <see cref="NeoMemberNSProperty.Compute"/>) can pre-warm the
        /// cache when binding <c>__this__</c> to a known row — without
        /// going through the cache, <c>is</c>-checks against Class
        /// classes and runtime-override dispatch on the receiver wouldn't
        /// fire because reference equality would never round-trip.
        /// </summary>
        public static object? UnwrapRow(MemberValue row, Context ctx) =>
            TrackAndUnwrap(row, ctx, ctx.valueOwnership);

        public static object? UnwrapRow(
            MemberValue row,
            Context ctx,
            NeoValueOwnership ownership) =>
            TrackAndUnwrap(row, ctx, ownership);

        internal static object? UnwrapRow(
            MemberValue row,
            Context ctx,
            NeoValueOwnership ownership,
            JsonMember member) =>
            TrackAndUnwrap(row, ctx, ownership, member);

        internal static object? UnwrapRow(
            MemberValue row,
            Context ctx,
            NeoValueOwnership ownership,
            NeoValueNode? node) =>
            TrackAndUnwrap(row, ctx, ownership, node: node);

        internal static object? UnwrapRow(
            MemberValue row,
            Context ctx,
            NeoValueOwnership ownership,
            JsonMember? member,
            NeoValueNode? node) =>
            TrackAndUnwrap(row, ctx, ownership, member, node);

        // Stored fields contain row IDs. Only the local overlay can hold
        // references to additional temporary objects.
        internal static bool HasOnlyStoredFields(object value) => value is NeoObjectRecord { HasLocalFields: false };

        /// <summary>Whether <paramref name="value"/> is a record this context unwrapped from a row.</summary>
        internal static bool IsRowRecord(object? value, Context ctx) =>
            value is NeoObjectRecord { reference: not null } record
                && ReferenceEquals(record.referenceIndex, ctx.rowReverseIndex);

        /// <summary>The node of row <paramref name="valueId"/> when <paramref name="value"/> is a record unwrapped from it.</summary>
        internal static NeoValueNode? RecordNode(object? value, string valueId, Context ctx) =>
            value is NeoObjectRecord { reference: { } rowRef } record
                && ReferenceEquals(record.referenceIndex, ctx.rowReverseIndex)
                && SameId(rowRef.valueId, valueId)
                ? rowRef.node
                : null;

        internal static object? EvaluatePointer(
            Pointer pointer,
            Dictionary<string, object?> scope,
            Context ctx)
        {
            return EvalPointer(pointer, new NeoScriptScope(scope), ctx);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static object? EvaluatePointer(
            Pointer pointer,
            NeoScriptScope scope,
            Context ctx)
        {
            return EvalPointer(pointer, scope, ctx);
        }

        // ---------------------------------------------------------------
        // Pointers — 14 kinds
        // ---------------------------------------------------------------

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static object? EvalPointer(Pointer pointer, NeoScriptScope scope, Context ctx)
        {
            if (pointer is VariablePointer variable && scope.TryReadOwnValue(variable, out var own) && IsSettled(own, ctx))
                return SettleLocal(own, ctx);
            if (pointer is ValuePointer { primitiveResolved: true } literal)
                return RuntimeCollection(literal.primitive, ctx);
            return RuntimeCollection(pointer.source is null
                ? EvalPointerCore(pointer, scope, ctx)
                : EvalPointerAtSource(pointer, scope, ctx), ctx);
        }

        // An owned insertion needs the candidate identity, not a published
        // collection snapshot. Keep every other expression on its normal read path.
        internal static object? EvaluateCollectionInsertionArgument(
            Pointer pointer, TypeInfo entryType, NeoScriptScope scope, Context ctx)
        {
            object? value = pointer.source is null
                ? EvalPointerCore(pointer, scope, ctx)
                : EvalPointerAtSource(pointer, scope, ctx);
            if (entryType.type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary
                && value is not null
                && ctx.client.PendingScriptWrites?.HasCurrentCollectionAttachment(value, ctx) == true)
                return value;
            return RuntimeCollection(value, ctx);
        }

        // A consumer can borrow a direct getter result. Its receiver, arguments
        // and nested getters still return ordinary caller-owned collections.
        internal interface IGetterConsumer
        {
            object? Read(MemoizedCollection memo, Context ctx);
        }

        internal static object? EvaluateLoopGetter(CallGetterPointer call, NeoScriptScope scope, Context ctx, CollectionSnapshot snapshot)
        {
            var value = EvaluateConsumedGetter(call, scope, ctx, snapshot);
            return ReferenceEquals(value, snapshot.borrowedList) ? value : RuntimeCollection(value, ctx);
        }

        private static object? EvaluateConsumedGetter(CallGetterPointer call, NeoScriptScope scope, Context ctx, IGetterConsumer consumer) =>
            call.source is null ? EvalCallGetter(call, scope, ctx, consumer: consumer) : EvalPointerAtSource(call, scope, ctx, consumer);

        private static object? EvalPointerAtSource(Pointer pointer, NeoScriptScope scope, Context ctx, IGetterConsumer? consumer = null)
        {
            if (pointer is FunctionPointer { function: VectorConstructorFunction vector })
                return EvalVectorAtSource(pointer, vector.info, scope, ctx);
            long previous = ctx.trace.CurrentPosition;
            ctx.trace.Position(pointer.source);
            try
            {
                return consumer is null
                    ? EvalPointerCore(pointer, scope, ctx)
                    : EvalCallGetter((CallGetterPointer)pointer, scope, ctx, consumer: consumer);
            }
            catch (Exception error) when (ctx.trace.Attach(error))
            {
                throw;
            }
            finally
            {
                ctx.trace.Position(previous);
            }
        }

        private static object? EvalPointerCore(
            Pointer pointer,
            NeoScriptScope scope,
            Context ctx)
        {
            switch (pointer)
            {
                case VariablePointer vrp:
                    return EvalVariable(vrp, scope, ctx);
                case ValuePointer vp:
                    return vp.primitiveResolved ? vp.primitive : EvalValueLiteral(vp, ctx);
                case CallFunctionPointer functionCall:
                    return EvalFunctionCall(functionCall, scope, ctx);
                case KeyOfPointer kop:
                    return EvalKeyOf(
                        kop.keyOf,
                        scope,
                        ctx,
                        kop.optional == true,
                        kop.memberId is not null);
                case OperationPointer op:
                    return EvalOperation(op.operation, scope, ctx);
                case CallGetterPointer cgp:
                    return EvalCallGetter(cgp, scope, ctx);
                case IsCheckPointer icp:
                    return Box(EvalTypeTest(icp, scope, ctx));
                default:
                    return EvalOtherPointer(pointer, scope, ctx);
            }
        }

        private static object? EvalOtherPointer(Pointer pointer, NeoScriptScope scope, Context ctx)
        {
            switch (pointer)
            {
                case ReferencePointer rp:
                    return EvalReference(rp, ctx);
                case FunctionPointer fp:
                    return EvalFunction(fp.function, scope, ctx);
                // Every interpolation hole and string concatenation operand.
                case FormatPointer format:
                    return EvalFormat(format, scope, ctx);
                case VariantPointer variantPointer:
                    return EvalVariant(variantPointer);
                case StaticMemberPointer staticPointer:
                    return ReadStaticMember(staticPointer, ctx);
                case RowOfPointer rowOf:
                    return EvalRowOf(rowOf, scope, ctx);
                case DerefPointer deref:
                    return ReadThroughReference(EvalPointer(deref.pointer, scope, ctx), ctx);
                case RangePointer range:
                    return EvalRange(range, scope, ctx);
                case SequenceConversionPointer conversion:
                    return EvalSequenceConversion(conversion, scope, ctx);
                case ListLiteralPointer llp:
                    return EvalListLiteral(llp, scope, ctx);
                case CollectionComparerPointer comparer:
                    return EvalCollectionComparer(comparer, scope, ctx);
                case DictLiteralPointer dlp:
                    return EvalDictLiteral(dlp, scope, ctx);
                case ForceUnwrapPointer fup:
                    return EvalForceUnwrap(fup, scope, ctx);
                case TypeParameterStaticPointer staticParameter:
                    return EvalTypeParameterStatic(staticParameter, scope, ctx);
                case MemberTargetPointer target:
                    return CacheMethodGroup(BindMemberTarget(target, scope, ctx), target.cache, ctx);
                case CoalescePointer cp:
                    {
                        var left = EvalPointer(cp.left, scope, ctx);
                        if (left is not null)
                            return left;
                        return EvalPointer(cp.right, scope, ctx);
                    }
                case ObjectInitializerPointer initializer:
                    return ctx.expressionHandlers is { } handlers
                        ? handlers.Initialize(initializer, scope, ctx)
                        : NeoScriptExecutor.EvaluateImmediateObjectInitializer(initializer, scope, ctx);
                case IncrementPointer increment:
                    return ctx.expressionHandlers is { } incrementHandlers
                        ? incrementHandlers.Increment(increment, scope, ctx)
                        : NeoScriptExecutor.EvaluateImmediateIncrement(increment, scope, ctx);
                case SwitchExpressionPointer selection:
                    return EvalSwitchExpression(selection, scope, ctx);
                case ConditionalPointer conditional:
                    {
                        var condition = EvalPointer(conditional.condition, scope, ctx);
                        return EvalPointer(
                            JsTruthy(condition)
                                ? conditional.whenTrue
                                : conditional.whenFalse,
                            scope,
                            ctx);
                    }
                case DelegateClosurePointer closurePointer:
                    return EvalDelegateClosure(closurePointer, scope, ctx);
                case ToBoolPointer tbp:
                    {
                        var v = EvalPointer(tbp.pointer, scope, ctx);
                        return Box(JsTruthy(v));
                    }
                case StringifyPointer sp:
                    {
                        var v = EvalPointer(sp.pointer, scope, ctx);
                        string result = FormatForInterp(v, sp.sourceType, ctx);
                        return result;
                    }
                case TileConvertPointer convert:
                    return EvalTileConvert(convert, scope, ctx);
                case CallDelegatePointer delegateCall:
                    return EvalDelegateCall(delegateCall, scope, ctx);
                case CallActionPointer actionCall:
                    // An NSAction is void by construction; the enclosing
                    // functionCall instruction discards this (P62 §3.1).
                    EvalCallAction(actionCall, scope, ctx);
                    return null;
                case FunctionErrorCheckPointer functionErrorCheck:
                    return EvalFunctionErrorCheck(functionErrorCheck, scope, ctx);
                case BoxPointer box:
                    return EvalBox(box, scope, ctx);
                case CastPointer cast:
                    return EvalCast(cast, scope, ctx);
                case ConvertPointer convert:
                    return EvalConvert(convert, scope, ctx);
                case DefaultPointer defaultPointer:
                    return EvalDefault(defaultPointer, ctx);
                case TypeOfPointer typeOf:
                    return EvalTypeOf(typeOf, ctx);
                case NewObjectPointer:
                    return NeoBox.NewObject();
                case ObjectMemberPointer objectMember:
                    return EvalObjectMember(objectMember, scope, ctx);
                case TypeMemberPointer typeMember:
                    return EvalTypeMember(typeMember, scope, ctx);
                case OutPointer output:
                    return NeoScriptExecutor.EvaluateOut(output, scope, ctx);
                case LetPointer let:
                    {
                        var child = scope.CreateBlock();
                        foreach (Variable binding in let.bindings)
                            child.SetLocal(binding.id, CoerceNumericBinding(EvalPointer(binding.pointer, child, ctx), binding.typeInfo, "let binding", ctx));
                        return EvalPointer(let.pointer, child, ctx);
                    }
                case PrimitiveMemberPointer primitive:
                    return EvalPrimitiveMember(primitive, scope, ctx);
                case GlobalizationMemberPointer globalization:
                    return EvalGlobalizationMember(globalization, scope, ctx);
                default:
                    throw new NSGetterRuntimeError(
                        $"Unknown pointer kind {NeoDiagnostic.NameOf(pointer)}");
            }
        }

        // A switch made entirely of single enum constants can route by id.
        // Keep the result pointer live, including any reads or calls it makes.
        private static Dictionary<string, Pointer>? IndexOptions(SwitchExpressionPointer selection)
        {
            if (selection.selectorTypeInfo is not EnumTypeInfo type ||
                type.enumId == NeoPrimitiveConformance.NumberStylesEnumId)
                return null;
            var entries = new Dictionary<string, Pointer>(selection.arms.Length, StringComparer.Ordinal);
            foreach (var arm in selection.arms)
            {
                if (arm.guard != null || arm.pattern.kind != "constant"
                    || arm.pattern.constant?.typeInfo is not EnumTypeInfo option || option.enumId != type.enumId
                    || arm.pattern.constant.value is not JArray { Count: 1 } ids
                    || ids[0] is not JValue { Value: string id } || BindingsOf(selection, arm) != SwitchArmBindings.None)
                    return null;
                entries.TryAdd(id, arm.value);
            }
            return entries;
        }

        internal static Pointer? SelectedArm(SwitchExpressionPointer selection, object? selected)
        {
            if (selection.byOption == null)
                return null;
            string? id = selected is object?[] { Length: 1 } array ? array[0] as string : selected as string;
            return id != null && selection.byOption.TryGetValue(id, out var match) ? match : null;
        }

        private static object? EvalSwitchExpression(
            SwitchExpressionPointer selection,
            NeoScriptScope scope,
            Context ctx)
        {
            object? selected = EvalPointer(selection.selector, scope, ctx);
            if (!selection.checkedOptions)
            {
                selection.byOption = IndexOptions(selection);
                selection.checkedOptions = true;
            }
            if (SelectedArm(selection, selected) is { } match)
                return EvalPointer(match, scope, ctx);
            foreach (SwitchExpressionArm arm in selection.arms)
            {
                SwitchExpressionPattern pattern = arm.pattern;
                bool matches = pattern.kind == "discard";
                if (pattern.kind == "constant")
                    matches = JsEqual(selected, EvalPointer(pattern.constantPointer ??= new ValuePointer { type = PointerKind.Value, value = pattern.constant! }, scope, ctx), ctx);
                if (pattern.kind == "type")
                    matches = selected is not null && RuntimeTypeCheck(selected, pattern.checkType!, ctx, site: pattern.site ??= new TypeCheckSite());
                if (!matches)
                    continue;
                SwitchArmBindings binds = arm.binds ??= BindingsOf(selection, arm);
                NeoScriptScope child = binds == SwitchArmBindings.None ? scope : BindSwitchArm(selection, pattern, binds, scope, selected);
                bool passed = arm.guard is null || Equals(EvalPointer(arm.guard, child, ctx), true);
                object? value = passed ? EvalPointer(arm.value, child, ctx) : null;
                if (binds != SwitchArmBindings.None && ReferenceEquals(child, scope))
                {
                    // The bindings end with the arm, so a frame that suspends
                    // later does not keep them.
                    scope.ClearOwnSlot(selection.selectorBinding);
                    scope.ClearOwnSlot(pattern.runtimeBinding);
                }
                if (passed)
                    return value;
            }
            throw new NSGetterRuntimeError("Switch expression is not exhaustive for the runtime value.");
        }

        /// <summary>What a switch arm binds before its guard and value run.</summary>
        [Flags]
        internal enum SwitchArmBindings
        {
            None = 0,
            Selector = 1,
            Pattern = 2,
            /// <summary>The arm runs in a block of its own, which holds every binding.</summary>
            Block = 4,
        }

        // The frame's slots hold what the arm reads. A frame that declares no
        // slot for it (a try block, a closure's capture) takes a block instead.
        private static NeoScriptScope BindSwitchArm(
            SwitchExpressionPointer selection,
            SwitchExpressionPattern pattern,
            SwitchArmBindings binds,
            NeoScriptScope scope,
            object? selected)
        {
            object? bound = pattern.bindingId is null ? null : IsCheckBinding(selected, pattern.checkType!);
            if ((binds & SwitchArmBindings.Block) == 0
                && ((binds & SwitchArmBindings.Selector) == 0
                    || scope.TrySetOwnSlot(selection.selectorId, ref selection.selectorBinding, selected))
                && ((binds & SwitchArmBindings.Pattern) == 0
                    || scope.TrySetOwnSlot(pattern.bindingId!, ref pattern.runtimeBinding, bound)))
            {
                return scope;
            }
            NeoScriptScope block = scope.CreateBlock();
            block.SetLocal(selection.selectorId, selected);
            if (pattern.bindingId is { } binding)
                block.SetLocal(binding, bound);
            return block;
        }

        // An arm binds the selector and its pattern only when it reads them.
        // It needs a block only for an out declaration, which ends with the
        // arm, or for a literal that may capture the scope. IR the walker
        // does not know keeps the block.
        private static SwitchArmBindings BindingsOf(SwitchExpressionPointer selection, SwitchExpressionArm arm)
        {
            string selectorId = selection.selectorId;
            string? bindingId = arm.pattern.bindingId;
            var binds = SwitchArmBindings.None;
            Func<Pointer, bool> collect = pointer =>
            {
                switch (pointer)
                {
                    case VariablePointer variable when variable.variableId == selectorId:
                        binds |= SwitchArmBindings.Selector;
                        break;
                    case VariablePointer variable when variable.variableId == bindingId:
                        binds |= SwitchArmBindings.Pattern;
                        break;
                    case OutPointer:
                    case ValuePointer literal when literal.valueTemplate is not null || literal.value.value is Newtonsoft.Json.Linq.JContainer:
                        binds |= SwitchArmBindings.Block;
                        break;
                }
                return false;
            };
            try
            {
                if (arm.guard is not null)
                    NeoScriptIrWalker.AnyPointer(arm.guard, collect);
                NeoScriptIrWalker.AnyPointer(arm.value, collect);
                return binds;
            }
            catch (NotSupportedException)
            {
                return SwitchArmBindings.Block;
            }
        }

        /// <summary>A literal that isn't a converted primitive.</summary>
        private static object? EvalValueLiteral(ValuePointer vp, Context ctx)
        {
            if (vp.value.typeInfo is EnumTypeInfo { enumId: NeoPrimitiveConformance.NumberStylesEnumId })
            {
                object? enumLiteral = UnwrapJToken(vp.value.value);
                if (enumLiteral is object?[] { Length: 1 } options)
                    enumLiteral = options[0];
                vp.primitive = enumLiteral is string option
                    ? NeoNumberStyles.OptionValue(option) ?? throw new NSGetterRuntimeError($"Unknown NumberStyles option '{option}'.")
                    : enumLiteral;
                vp.primitiveIsNumber = TryAsDouble(vp.primitive, out vp.primitiveNumber);
                vp.primitiveResolved = true;
                return vp.primitive;
            }
            if (vp.primitiveEntries is object?[] template)
            {
                // Nothing writes an enum value in place: a slot keeps a bare
                // id or its own copy, a row its own strings, and a local list
                // mutation copies. So every evaluation shares one array.
                if (vp.value.typeInfo is EnumTypeInfo)
                {
                    ctx.NoteFreshList(template);
                    return MarkEnumValue(template);
                }
                object?[] copy = CopyEntries(template);
                ctx.NoteFreshList(copy);
                return copy;
            }
            switch (vp.valueTemplate)
            {
                case NeoDelegateValue delegateTemplate:
                    if (vp.cache is null && !delegateTemplate.IsClosure && delegateTemplate.memberId is not null)
                        return EvalMemberTargetLiteral(vp, delegateTemplate, ctx);
                    var callable = delegateTemplate.PersistedCopy();
                    if (vp.value.typeInfo.type == MemberKind.NSDelegate && callable.delegateType is null)
                    {
                        TypeBinding? delegateType = vp.closedDelegateType;
                        if (delegateType is null)
                        {
                            delegateType = RuntimeDelegateType(vp.value.typeInfo, ctx);
                            if (NamesNoTypeParameter(vp.value.typeInfo))
                                vp.closedDelegateType = delegateType;
                        }
                        callable.delegateType = delegateType;
                    }
                    callable = BindDelegateLiteral(callable, ctx);
                    return callable.IsClosure ? CacheLiteralClosure(delegateTemplate, callable, ctx) : CacheMethodGroup(callable, vp.cache, ctx);
                case NeoActionValue actionTemplate:
                    return actionTemplate.PersistedCopy();
            }
            if (NeoDelegateValueConverter.LooksLikeValue(vp.value.value))
            {
                vp.valueTemplate = vp.value.value!.ToObject<NeoDelegateValue>(NeoInterningJsonReader.ProjectSerializer)!;
                return EvalValueLiteral(vp, ctx);
            }
            // Clear() lowers to an action literal assignment. Preserve
            // its listener-set type instead of unwrapping it as a map.
            if (vp.value.typeInfo.type == MemberKind.NSAction)
            {
                vp.valueTemplate = vp.value.value?.ToObject<NeoActionValue>(NeoInterningJsonReader.ProjectSerializer) ?? new NeoActionValue();
                return EvalValueLiteral(vp, ctx);
            }
            JToken? literal = vp.value.value;
            if (literal is null
                || literal.Type is JTokenType.Null
                    or JTokenType.Undefined
                    or JTokenType.Boolean
                    or JTokenType.Integer
                    or JTokenType.Float
                    or JTokenType.String)
            {
                // Primitive literals unwrap to immutable CLR values:
                // convert the token once, not on every evaluation. A float
                // literal may be a stored float symbol (P127 §12.1), such as
                // a folded float.NaN.
                vp.primitive = vp.value.typeInfo.type == MemberKind.Float && NeoStoredFloat.TryDecode(literal, out double stored)
                    ? stored
                    : UnwrapJToken(literal);
                vp.primitiveIsNumber = TryAsDouble(vp.primitive, out vp.primitiveNumber);
                vp.primitiveResolved = true;
                return vp.primitive;
            }
            // An array literal of primitives converts once; see above for
            // which evaluations share it.
            if (literal is Newtonsoft.Json.Linq.JArray entries && IsPrimitiveArray(entries))
            {
                vp.primitiveEntries = (object?[])UnwrapJToken(literal)!;
                return EvalValueLiteral(vp, ctx);
            }
            if (literal is JObject && vp.value.typeInfo.type is MemberKind.Vector2 or MemberKind.Vector2Int or MemberKind.Vector3 or MemberKind.Vector3Int)
            {
                NeoVector2Value vector = vp.value.typeInfo.type is MemberKind.Vector3 or MemberKind.Vector3Int
                    ? literal.ToObject<NeoVector3Value>()!
                    : literal.ToObject<NeoVector2Value>()!;
                return RoundVectorIngress(vector, vp.value.typeInfo.type);
            }
            return UnwrapJToken(literal);
        }

        private static object? ClosureThis(Context ctx) => ctx.initializerClosureOwner switch
        {
            ObjectMemberValue row => UnwrapRow(row, ctx, NeoValueOwnership.Session),
            { } owner => owner,
            null => ctx.thisValue,
        };

        private static NeoDelegateValue BindDelegateLiteral(NeoDelegateValue value, Context ctx)
        {
            if (value.IsClosure)
            {
                ctx.allocationTracker.ReusableContext = false;
                value.declaringConstruction = ClosureConstruction(value.action!, ctx, value.site);
                value.typeArguments = RuntimeTypesOf(ctx.functionTypeArguments);
                return value.Capture(ClosureThis(ctx), ctx.rootValue, ctx.functionTypeArguments);
            }

            // Bind implicit and explicit this.Member literals at creation,
            // as the web evaluator does. Invocation may have a different this.
            if (value.valueId is null
                && ctx.client.TryGetMember(value.memberId!, out JsonMember? member)
                && member.Modifier != NeoMemberModifierKind.Static)
            {
                value.valueId = FindRowIdByReference(ClosureThis(ctx), ctx);
            }
            return value;
        }

        /// <summary>
        /// Declares a local from a member target literal, reusing the site's
        /// last copy (<see cref="EvalMemberTargetLiteral"/>). Only for a slot
        /// the body reads solely to call (<see cref="NeoScriptScopeLayout.IsVectorPrivate"/>),
        /// so no one can compare that copy by reference. False, having
        /// evaluated nothing, when the general path must run.
        /// </summary>
        internal static bool TryEvalReusedMemberTarget(Pointer pointer, Context ctx, out object? value)
        {
            if (pointer is ValuePointer { cache: null, valueTemplate: NeoDelegateValue { IsClosure: false, memberId: not null } template } vp)
            {
                value = EvalMemberTargetLiteral(vp, template, ctx, reuse: true);
                return true;
            }
            value = null;
            return false;
        }

        /// <summary>
        /// A member target literal with no method group cache, bound as
        /// <see cref="EvalValueLiteral"/> and <see cref="BindDelegateLiteral"/>
        /// do. A copy differs from the template only in its type and receiver
        /// id, and delegates compare by those fields (<see cref="DelegateEquals"/>).
        /// Each conversion is a new delegate, as reference equality sees it, so
        /// the site returns its last copy, while both still match, only when
        /// <paramref name="reuse"/> says no one else can hold that copy.
        /// </summary>
        private static NeoDelegateValue EvalMemberTargetLiteral(ValuePointer vp, NeoDelegateValue template, Context ctx, bool reuse = false)
        {
            TypeBinding? delegateType = template.delegateType;
            if (vp.value.typeInfo.type == MemberKind.NSDelegate && delegateType is null)
            {
                delegateType = vp.closedDelegateType;
                if (delegateType is null)
                {
                    delegateType = RuntimeDelegateType(vp.value.typeInfo, ctx);
                    if (NamesNoTypeParameter(vp.value.typeInfo))
                        vp.closedDelegateType = delegateType;
                }
            }
            string? valueId = template.valueId;
            if (valueId is null
                && ctx.client.TryGetMember(template.memberId!, out JsonMember? member)
                && member.Modifier != NeoMemberModifierKind.Static)
            {
                valueId = FindRowIdByReference(ClosureThis(ctx), ctx);
            }
            // Compare the held copy's own fields: a row that stores it may
            // have rebound them since.
            BoundMemberTarget? bound = reuse ? vp.boundMemberTarget : null;
            object resolution = ctx.client.SchemaResolution;
            if (bound is { target: { } last }
                && ReferenceEquals(bound.resolution, resolution)
                && delegateType is not null
                && ReferenceEquals(last.delegateType, delegateType)
                && last.valueId == valueId
                && last.memberId == template.memberId
                && ReferenceEquals(last.staticConstruction, template.staticConstruction)
                && ReferenceEquals(last.interfaceConstruction, template.interfaceConstruction))
            {
                return last;
            }
            var callable = template.PersistedCopy();
            callable.delegateType = delegateType;
            callable.valueId = valueId;
            if (reuse)
            {
                bound ??= vp.boundMemberTarget = new BoundMemberTarget();
                if (!ReferenceEquals(bound.resolution, resolution))
                {
                    bound.resolution = resolution;
                    ctx.client.RememberSchemaResolutionSite(bound);
                }
                bound.target = callable;
            }
            return callable;
        }

        /// <summary>
        /// The copy <see cref="EvalMemberTargetLiteral"/> last bound at a
        /// site. A call caches the function it resolved on the copy, which
        /// holds the client, so the client forgets it as it does any site.
        /// </summary>
        internal sealed class BoundMemberTarget : ISchemaResolutionSite
        {
            /// <summary>The schema resolution <see cref="target"/> was bound under.</summary>
            internal object? resolution;
            internal NeoDelegateValue? target;

            void ISchemaResolutionSite.ForgetResolution()
            {
                resolution = null;
                target = null;
            }
        }

        /// <summary>A variable read, following a row-backed or attached alias.</summary>
        private static object? EvalVariable(VariablePointer vrp, NeoScriptScope scope, Context ctx)
        {
            if (scope.TryReadOwnValue(vrp, out object? own) && IsSettled(own, ctx))
                return own;
            // A number has no held write to settle: the read below boxes it the same way.
            if (scope.TryReadOwnNumber(vrp, out double ownNumber))
                return Box(ownNumber);
            // A list already known to alias no row is all the read below
            // yields for it when no held write could commit.
            if (!ctx.client.HoldsScriptAliases && scope.ReadRememberedList(vrp, ctx.rowReverseIndex) is { } rememberedList)
                return rememberedList;
            RowReference? listRef = null;
            var v = scope.ReadVariable(vrp, ctx.rowReverseIndex, out bool found, out bool remembered, ref listRef);
            if (!found)
            {
                throw new NSGetterRuntimeError(
                    $"Variable '{vrp.variableId}' is not in scope");
            }
            if (v is not null and not NeoObjectRecord && ctx.client.CommitRemovedScriptAlias(v, ctx))
                return EvalVariable(vrp, scope, ctx);
            // Row-backed list aliases retain provenance even when a
            // mutation replaces their fixed-size CLR array.
            if (AsList(v) is { } entries)
            {
                if (remembered && listRef is null)
                    return v;
                int epoch = CollectionAliasEpoch;
                if (!remembered && ctx.CollectionRowReference(entries) is { } indexed)
                {
                    listRef = indexed;
                    scope.RememberListAlias(vrp, entries, ctx.rowReverseIndex, epoch, listRef);
                }
                if (listRef is not null
                    && ctx.client.ReadValue(listRef.ownership, listRef.valueId, ref listRef.node) is ArrayMemberValue { value: not null } listRow)
                {
                    if (ctx.allocationTracker.LocalSelections?.Find(entries) is not null
                        && runtimeLists.Find(entries) is { } identity)
                        return ReadAssignedList(identity, listRow, listRef, ctx);
                    return TrackAndUnwrap(listRow, ctx, listRef.ownership, listRef.member, listRef.node);
                }
                if (ctx.ArrayDetachedOrigin(entries) is { } detachedArray)
                    return ReadDetachedCollectionAlias(detachedArray, ctx) ?? v;
                if (listRef is null)
                    scope.RememberListAlias(vrp, entries, ctx.rowReverseIndex, epoch, null);
            }
            else if (v is NeoScriptObject { attachedId: not null } attached)
            {
                return ForwardDetached(attached, ctx);
            }
            return v;
        }

        /// <summary>A value reference's row.</summary>
        private static NeoValueNodeSite ReferenceSite(ReferencePointer rp, Context ctx)
        {
            NeoValueNodeSite? site = rp.valueNode;
            if (site is null || !ReferenceEquals(site.schemaResolution, ctx.client.SchemaResolution))
            {
                rp.valueNode = site = new NeoValueNodeSite(ctx.client.SchemaResolution);
                ctx.client.RememberSchemaResolutionSite(rp);
            }
            return site;
        }

        private static object? EvalReference(ReferencePointer rp, Context ctx)
        {
            var site = ReferenceSite(rp, ctx);
            return ReadReference(rp.valueId, rp.withProvenance == true, ref site.node, ctx);
        }

        /// <summary>The row a reference to <paramref name="valueId"/> reads.</summary>
        /// <param name="held">The id's value node, where the caller keeps one.</param>
        internal static object? ReadReference(string valueId, bool withProvenance, ref NeoValueNode? held, Context ctx)
        {
            var ownership = ResolveOwnershipForValueId(ctx, valueId, ref held);
            NeoValueNode? node = held;
            MemberValue? row = null;
            if (withProvenance
                && FindRowIdByReference(ctx.thisValue, ctx) is string receiverId)
            {
                NeoValueOwnership receiverOwnership =
                    FindRowOwnershipByReference(ctx.thisValue, ctx)
                    ?? ctx.valueOwnership;
                try
                {
                    if (ctx.client.TryResolveProvenanceReference(
                            receiverOwnership,
                            receiverId,
                            valueId,
                            out MemberValue? provenanceRow,
                            out NeoValueOwnership provenanceOwnership))
                    {
                        row = provenanceRow;
                        ownership = provenanceOwnership;
                        node = null;
                    }
                }
                catch (InvalidOperationException error)
                {
                    throw new NSGetterRuntimeError(error.Message, error);
                }
            }
            if (row != null)
                return TrackAndUnwrap(row, ctx, ownership, node: node);
            row = ctx.client.ReadTrackedReference(valueId, ref node, ownership);
            if (ctx.client.LoadReferencedPartition(valueId, row))
                return ReadReference(valueId, withProvenance, ref held, ctx);
            if (row is null)
            {
                throw new NSGetterRuntimeError(
                    $"Missing value reference: {valueId}");
            }
            return UnwrapTrackedRow(row, ctx, ownership, null, node);
        }

        /// <summary>A variant reference pair.</summary>
        private static object? EvalVariant(VariantPointer variantPointer)
        {
            // P67 §6. The pair is the value; resolution to a record
            // happens in the two intrinsics that consume it, so an
            // unused variant reference costs nothing.
            if (string.IsNullOrEmpty(variantPointer.classId))
            {
                throw new NSGetterRuntimeError(
                    "Variant reference carries no classId.");
            }
            return new NeoVariantReference(
                variantPointer.classId,
                variantPointer.variantId,
                variantPointer.rowValueId);
        }

        /// <summary>
        /// A static member site's bound value. An unconstructed site keeps
        /// its binding for the schema resolution it resolved under.
        /// </summary>
        private static object? ReadStaticMember(StaticMemberPointer site, Context ctx)
        {
            if (site.staticConstruction is not null)
                return ReadStaticMember(site.memberId, ctx, site.staticConstruction);
            NeoClient client = ctx.client;
            NeoStaticBinding? binding = site.binding;
            if (binding is null || !ReferenceEquals(site.bindingResolution, client.SchemaResolution))
            {
                binding = StaticBindingOf(site.memberId, null, ctx);
                site.binding = binding;
                site.bindingResolution = client.SchemaResolution;
                client.RememberSchemaResolutionSite(site);
            }
            return ReadStaticBinding(binding, null, ctx);
        }

        /// <summary>A static member's bound value.</summary>
        private static object? ReadStaticMember(string memberId, Context ctx, TypeInfo? construction = null) =>
            ReadStaticBinding(StaticBindingOf(memberId, construction, ctx), construction, ctx);

        private static NeoStaticBinding StaticBindingOf(string memberId, TypeInfo? construction, Context ctx)
        {
            if (!ctx.client.TryGetMember(
                    memberId,
                    out JsonMember? staticMember)
                || staticMember.Modifier != NeoMemberModifierKind.Static)
            {
                throw new NSGetterRuntimeError(
                    $"Static member '{memberId}' was not found.");
            }
            return ResolveStaticBinding(memberId, construction, ctx);
        }

        private static object? ReadStaticBinding(NeoStaticBinding binding, TypeInfo? construction, Context ctx)
        {
            JsonMember staticMember = binding.Member;
            NeoValueOwnership ownership = binding.Ownership;
            string? staticValueId = binding.ValueId;
            if (staticValueId is null)
                return construction is not null && ctx.client.IsInitializingStaticConstruction(RuntimeTypeOf(CloseContextType(construction, ctx)))
                    ? DefaultOf(NeoTypeRules.BindingTypeInfo(ctx.client, staticMember)!, ctx.client) : null;
            MemberValue? staticRow = binding.ReadRow(staticValueId);
            if (staticRow is null)
            {
                throw new NSGetterRuntimeError(
                    $"Static member '{staticMember.name}' is bound to missing value '{staticValueId}'.");
            }
            object? value = TrackAndUnwrap(
                staticRow,
                ctx,
                ownership,
                staticMember,
                binding.RowNode);
            return staticMember is LookupMember lookup && value is object?[] ids
                ? ReadLookupSelection(ids, lookup, ctx)
                : value;
        }

        /// <summary>A list literal's entries.</summary>
        private static object? EvalListLiteral(ListLiteralPointer llp, NeoScriptScope scope, Context ctx)
        {
            var arr = new object?[llp.entries.Length];
            // A generic entry type binds at runtime, so its strings show only in the entries.
            bool strings = HoldsStringValues(llp.typeInfo?.entryTypeInfo);
            for (int i = 0; i < llp.entries.Length; i++)
            {
                arr[i] = CoerceNumericBinding(EvalPointer(llp.entries[i], scope, ctx), llp.typeInfo?.entryTypeInfo, "list entry", ctx);
                strings |= arr[i] is string;
            }
            if (llp.typeInfo is { type: MemberKind.Set, entryTypeInfo: { } entryType })
                return CreatedCollection(EqualitySetQuery(new FunctionCollectionQueryInfo { op = "ToSet", equality = new EqualitySite { type = entryType } }, arr, scope, ctx),
                    MemberKind.Set, entryType, ctx);
            return CreatedCollection(KeepDerived(arr, null, strings), MemberKind.List, llp.typeInfo?.entryTypeInfo, ctx);
        }

        /// <summary>A dictionary literal's entries.</summary>
        private static object? EvalDictLiteral(DictLiteralPointer dlp, NeoScriptScope scope, Context ctx)
        {
            object? source = dlp.copyFrom is null ? null : EvalPointer(dlp.copyFrom, scope, ctx);
            int capacity = dlp.capacity is null ? 0 : NeoCompose.Runtime.NeoScript.Numerics.NeoInt32.Wrap(Number(EvalPointer(dlp.capacity, scope, ctx)!));
            BoundEquality equality = BindEquality(dlp.equality ?? new EqualitySite
            {
                type = dlp.typeInfo?.keyTypeInfo ?? new PrimitiveTypeInfo { type = MemberKind.String, required = true },
            }, scope, ctx);
            if (capacity < 0)
                throw NeoCompose.Runtime.NeoScript.Hashing.NeoHashingErrors.CapacityRange();
            if (dlp.copyFrom is not null && source is null)
                throw new NSGetterRuntimeError("Value cannot be null. (Parameter 'dictionary')", NeoErrorContract.NeoArgumentNullError);
            if (source is RuntimeDictionary original
                && equality.Default.Type.Equals(original.Equality.Default.Type)
                && SameObject(equality.Comparer ?? DefaultComparer(equality.Default.Type, NeoComparerFamilyKind.Equality, ctx),
                    original.Equality.Comparer ?? DefaultComparer(original.Equality.Default.Type, NeoComparerFamilyKind.Equality, ctx), ctx))
                return CreatedCollection(KeepDerived(new RuntimeDictionary(equality,
                    NeoCompose.Runtime.NeoScript.Hashing.NeoHashTable<object?, object?>.CopyDictionary(original.Table, equality, equality.KeyText, sameComparer: true)),
                    null, HoldsStringValues(dlp.typeInfo?.entryTypeInfo)), MemberKind.Dictionary, dlp.typeInfo?.entryTypeInfo, ctx, dlp.typeInfo?.keyEnumId, dlp.typeInfo?.keyTypeInfo);
            var dict = new RuntimeDictionary(equality, capacity);
            if (source is not null && (source is ScriptSequence or object?[] || FindRowClassIdByReference(source, ctx) is not null))
            {
                var pairs = new CollectionCursor(QueryEnumerable(source, ctx), ctx);
                try
                {
                    while (pairs.MoveNextUnresolved())
                    {
                        var pair = PairFields(pairs.ResolveEntry(ctx), ctx);
                        if (pair.Key is null)
                            throw new NSGetterRuntimeError("Value cannot be null. (Parameter 'key')", NeoErrorContract.NeoArgumentNullError);
                        dict.AddKey(dlp.typeInfo?.keyEnumId is not null && pair.Key is object?[] option ? option[0] : pair.Key, pair.Value);
                    }
                }
                catch (Exception error) when (pairs.CaptureFailure(error))
                {
                    throw;
                }
                finally
                {
                    pairs.Dispose();
                }
            }
            else if (source is not null)
            {
                var cursor = new CollectionCursor(source, ctx);
                try
                {
                    while (cursor.MoveNextUnresolved())
                        dict.AddKey(cursor.Key, cursor.ResolveEntry(ctx));
                }
                catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                finally { cursor.Dispose(); }
            }
            bool strings = HoldsStringValues(dlp.typeInfo?.entryTypeInfo);
            foreach (var entry in dlp.entries)
            {
                var k = EvalPointer(entry.key, scope, ctx);
                object? key = dict.HasValueKeys ? k : k is object?[] { Length: 1 } options ? (string)options[0]! : k;
                object? value = CoerceNumericBinding(EvalPointer(entry.value, scope, ctx), dlp.typeInfo?.entryTypeInfo, "dictionary entry", ctx);
                dict.SetKey(key, value);
                strings |= value is string;
            }
            return CreatedCollection(KeepDerived(dict, null, strings), MemberKind.Dictionary, dlp.typeInfo?.entryTypeInfo, ctx, dlp.typeInfo?.keyEnumId, dlp.typeInfo?.keyTypeInfo);
        }

        /// <summary>A force-unwrapped value, which must not be null.</summary>
        private static object? EvalForceUnwrap(ForceUnwrapPointer fup, NeoScriptScope scope, Context ctx)
        {
            var v = EvalPointer(fup.pointer, scope, ctx);
            if (v is null)
            {
                throw new NSGetterRuntimeError(
                    $"Unexpectedly found null while force-unwrapping a value (unwrapped pointer kind: {DescribePointer(fup.pointer)})", NeoErrorContract.NeoNullReferenceError);
            }
            return v;
        }

        /// <summary>A getter call, dispatched on the receiver's runtime Class.</summary>
        /// <param name="bareResult">Whether the caller takes a number as <see cref="Context.returnedNumber"/>.</param>
        private static object? EvalCallGetter(CallGetterPointer cgp, NeoScriptScope scope, Context ctx, bool bareResult = false, IGetterConsumer? consumer = null)
        {
            if (cgp.interfaceMember is not null)
                return ReadInterfaceProperty(cgp, scope, ctx);
            if (ResolveGetterMember(cgp, ctx) is NSPropertyMember { extension: not null } extension)
            {
                object? receiver = EvalCallReceiver(cgp.receiver, scope, ctx);
                if (!cgp.receiver.IsStatic && cgp.optional == true && receiver is null)
                    return null;
                if (cgp.receiver.IsStatic != (extension.Modifier == NeoMemberModifierKind.Static))
                    throw new NSGetterRuntimeError($"Extension getter '{extension.name}' has the wrong receiver mode.");
                if (!cgp.receiver.IsStatic && receiver is null && extension.extension.receiverType.required)
                    throw new NSGetterRuntimeError("Cannot invoke an extension getter on a null receiver.", NeoErrorContract.NeoNullReferenceError);
                TypeInfo[]? table = NeoExtensionRuntime.BindProperty(extension, cgp.typeArguments, receiver, ctx);
                return DispatchNSGetterById(cgp.memberId, receiver, ctx, extension, typeArguments: table,
                    receiverGeneric: extension.extension.genericParameterCount > 0);
            }
            // Most sites dispatch virtually: a null check skips the compare.
            bool baseDispatch = cgp.dispatch is not null && cgp.dispatch == "base";
            bool isStatic = cgp.receiver.IsStatic;
            if (baseDispatch && isStatic)
                throw new NSGetterRuntimeError("Base dispatch requires an instance receiver.");
            if (isStatic)
            {
                JsonMember? member = ResolveGetterMember(cgp, ctx);
                ValidateStaticCallableReceiver(
                    cgp.receiver,
                    cgp.memberId,
                    "getter",
                    member);
                return DispatchNSGetterById(
                    cgp.memberId,
                    receiver: null,
                    ctx,
                    member as NSPropertyMember,
                    staticConstruction: (cgp.receiver.staticConstruction ?? cgp.staticConstruction) is not { } construction
                        ? null
                        : RuntimeTypeAtSite(construction, ref cgp.closedStaticConstruction, ctx));
            }
            var innerThis = EvalCallReceiver(cgp.receiver, scope, ctx);
            if (innerThis is null)
            {
                if (cgp.optional == true)
                    return null;
                throw new NSGetterRuntimeError(NullReferenceMessage, NeoErrorContract.NeoNullReferenceError);
            }
            if (cgp.memberId == NeoSequenceContract.Current)
            {
                ctx.allocationTracker.impureGetterReads++;
                return ReadSequenceCurrent(innerThis, ctx);
            }
            // A local object's pure getter may answer from the result its
            // fields last produced; a negative slot marks a site that read
            // a getter that is not pure.
            if (innerThis is NeoScriptObject { sharedGetterResult: false } local
                && local.attachedId is null
                && cgp.pureResultSlot >= 0)
            {
                return EvalPureGetterCandidate(cgp, local, ctx, baseDispatch, bareResult);
            }
            JsonMember accessor = GetterAccessor(cgp, FindRowClassIdByReference(innerThis, ctx), baseDispatch || cgp.direct, ctx);
            if (accessor is NSPropertyMember property)
            {
                if (innerThis is NeoObjectRecord { reference: { } row } record && property.getter is { } getter &&
                    getter.instructions is { Length: 2 } && getter.HasValidatedBody && ctx.client.CanReuseRow(row.node) &&
                    ReferenceEquals(record.referenceIndex, ctx.rowReverseIndex)
                    && !ctx.client.HoldsScriptAliases &&
                    TryBoundLayer(getter, row, ctx, out var layer))
                    return layer;
                return DispatchNSGetterById(accessor.id, innerThis, ctx, property, bareResult: bareResult, consumer: consumer);
            }
            return ReadPlacedGetter(cgp, accessor, innerThis, ctx);
        }

        /// <summary>A getter call whose accessor is a stored member placed in the schema.</summary>
        private static object? ReadPlacedGetter(CallGetterPointer cgp, JsonMember accessor, object innerThis, Context ctx)
        {
            ctx.allocationTracker.impureGetterReads++;
            SchemaPlacement? placement = FindSchemaPlacementCached(accessor.id, ctx);
            if (placement is not null)
                return ReadDispatchedGetterValue(DispatchSchemaMember(innerThis, placement.schemaKey, ctx, cgp, accessorMember: accessor), cgp, innerThis, ctx);
            throw new NSGetterRuntimeError($"Getter '{accessor.name}' has no implementation.");
        }

        // if (this.GetArea<T>() is not T grid) ...; return grid.Content.Layer;
        // Only the successful branch is a direct projection.
        private static bool TryBoundLayer(FunctionWithReturnType getter, RowReference row, Context ctx, out object? layer)
        {
            layer = null;
            if (getter.instructions[1] is not ReturnInstruction { pointer: FunctionPointer { function: WorldLayerFunction { info: { source: "grid", receiverPointer: VariablePointer variable } info } } }
                || getter.instructions[0] is not IfInstruction { branches.Length: 1, elseInstructions: null } guard
                || guard.branches[0].expression is not { connective: null, condition: { type: "equalTo", operand2: ValuePointer { primitive: false }, operand1: IsCheckPointer check } }
                || check.bindingId != variable.variableId || check.checkType is not ClassTypeInfo { typeArguments: null } expected
                || check.pointer is not CallFunctionPointer
                {
                    receiver.pointer: VariablePointer { variableId: "__this__" }, interfaceMember: null, args.Length: 0,
                    typeArguments.Length: 1, resolvedTargets: { nativeFunction: { intrinsic: true } } target
                } call
                || call.typeArguments[0] is not ClassTypeInfo { typeArguments: null } requested
                || requested.classId != expected.classId || !ReferenceEquals(target.schemaResolution, ctx.client.SchemaResolution)
                || target.receiverClassId != row.classId || !NeoScriptGridQueries.IsAreaQuery(target.memberId)
                || ctx.client.IndexedGridOf(row.valueId, out _) is not string grid
                || ctx.client.ResolveValueRow(grid) is not ObjectMemberValue { classId: { } gridClass } || gridClass != expected.classId)
                return false;
            layer = ctx.client.ScriptGridQueries.BoundLayer(grid, gridClass, info.layerClassId);
            if (layer != null)
                ctx.allocationTracker.impureGetterReads++;
            return layer != null;
        }

        // Lower short-circuit tests when every input is a memoized scalar
        // or a literal. Check the whole input set before drawing any random
        // values. A cold getter or a different override uses the interpreter.
        internal sealed class Predicate
        {
            private readonly List<(CallGetterPointer call, bool asNumber)> inputs = new();
            private readonly List<(int left, int right, ComparisonOp op)> tests = new();
            private readonly List<double> literals = new();
            private readonly BooleanOperation source;
            private readonly object schema;
            private FunctionWithReturnType? nested;
            private Pointer? expression;
            private Predicate(BooleanOperation op, object schema)
            {
                this.source = op;
                this.schema = schema;
            }
            internal static Predicate? Build(BooleanOperation op, Context ctx)
            {
                var plan = new Predicate(op, ctx.client.SchemaResolution);
                return plan.Lower(op.expression, -1) && plan.inputs.Count is > 0 and <= 8 ? plan : null;
            }
            private bool Lower(BooleanExpression e, int parameter)
            {
                for (; ; e = e.connective.to)
                {
                    var c = e.condition;
                    if (c.operandType != null || c.isDecimal == true || c.reference || c.@delegate)
                        return false;
                    if (c.tested is { } b)
                    {
                        if (!Lower(b, parameter))
                            return false;
                    }
                    else if (c.type == "equalTo" && c.operand2 is ValuePointer { primitive: true }
                        && c.operand1 is CallFunctionPointer { receiver.IsStatic: true, args.Length: 1, resolvedTargets: { function: { IsStatic: true, CanRunInline: true } callee } site } invocation
                        && callee.ArgumentTypes.Length == 1 && callee.ArgumentTypes[0].type == MemberKind.Float && callee.ReturnTypeInfo.type == MemberKind.Bool && nested == null
                        && site.schemaResolution == schema && callee.Action.ReturnExpression is OperationPointer { operation: BooleanOperation inner } ret)
                    {
                        nested = callee.Action;
                        expression = ret;
                        int arg = Operand(invocation.args[0], parameter, true);
                        if (arg < 0 || !Lower(inner.expression, arg))
                            return false;
                    }
                    else
                    {
                        if (c.type is not ("greaterThan" or "lessThan" or "greaterThanOrEqualTo" or "equalTo"))
                            return false;
                        int x = Operand(c.operand1, parameter, c.type != "equalTo"), y = Operand(c.operand2, parameter, c.type != "equalTo");
                        if (x == -1 || y == -1)
                            return false;
                        tests.Add((x, y, c.type switch
                        {
                            "lessThan" => ComparisonOp.LessThan,
                            "greaterThan" => ComparisonOp.GreaterThan,
                            "greaterThanOrEqualTo" => ComparisonOp.GreaterThanOrEqualTo,
                            _ => ComparisonOp.EqualTo
                        }));
                    }
                    if (e.connective == null)
                        return true;
                    if (e.connective.type != "&&")
                        return false;
                }
            }
            private int Operand(Pointer pointer, int param, bool numeric)
            {
                if (pointer is VariablePointer { variableId: "__arg_0__" })
                    return param;
                if (pointer is ValuePointer { primitiveResolved: true } v && (numeric ? v.primitive is double : v.primitive is bool))
                {
                    literals.Add(numeric ? (double)v.primitive! : (bool)v.primitive! ? 1 : 0);
                    return -2 - literals.Count;
                }
                if (pointer is CallFunctionPointer { receiver.IsStatic: true, args.Length: 0, resolvedTargets: { nativeFunction: { intrinsic: true }, memberId: NeoRandomContract.Value } target }
                    && numeric && target.schemaResolution == schema)
                    return -2;
                if (param < 0 && pointer is CallGetterPointer { receiver.pointer: VariablePointer { variableId: "__this__" }, interfaceMember: null, getterMemberSite: { getters: { member: NSPropertyMember { extension: null } prop } access } g }
                    && g.schemaResolution == schema)
                {
                    inputs.Add(((CallGetterPointer)pointer, numeric));
                    return inputs.Count - 1;
                }
                return -1;
            }
            internal bool TryRun(BooleanOperation current, object receiver, Context ctx, out object? answer)
            {
                answer = null;
                var client = ctx.client;
                if (current != source || schema != client.SchemaResolution || nested?.ReturnExpression != expression || ctx.functionDepth >= NeoNSFunctionRuntime.MaxCallableDepth - 1
                    || !client.ReadsWithoutCapture || !client.CanMemoizeGetters || client.HoldsScriptAliases ||
                    receiver is not NeoObjectRecord { reference: { } row } record || !ReferenceEquals(record.referenceIndex, ctx.rowReverseIndex)
                    || !ReferenceEquals(record.Source, client.ReadReplayReference(row.valueId, ref row.node, row.ownership)))
                    return false;
                Span<double> data = stackalloc double[8];
                for (int n = 0; n < inputs.Count; n++)
                {
                    var (call, numeric) = inputs[n];
                    // A different client can replace or release the shared IR site's cache.
                    if (!ReferenceEquals(call.getterMemberSite?.schemaResolution, schema))
                        return false;
                    var member = GetterAccessor(call, row.classId, call.dispatch == "base" || call.direct, ctx);
                    if (member is not NSPropertyMember { extension: null } property)
                        return false;
                    var id = property.id;
                    var memo = row.MemoizedGetter(id, ctx.valueOwnership);
                    if (memo == null)
                    {
                        memo = client.FindMemoizedGetter(GetterMemoKeyOf(row, id, ctx), out _);
                        if (memo != null)
                            row.RememberGetter(id, memo);
                    }
                    if (memo == null || memo.forgotten || !client.HoldsCurrentReads(memo))
                        return false;
                    if (numeric && memo.scalar is double number && (double)(float)number == number)
                        data[n] = number;
                    else if (!numeric && memo.scalar is bool flag)
                        data[n] = flag ? 1 : 0;
                    else
                        return false;
                }
                for (int i = 0; i < tests.Count; i++)
                {
                    var (l, r, op) = tests[i];
                    double x = l >= 0 ? data[l] : l == -2 ? ctx.Random.Value() : literals[-l - 3];
                    double y = r >= 0 ? data[r] : r == -2 ? ctx.Random.Value() : literals[-r - 3];
                    if (!(op switch
                    {
                        ComparisonOp.LessThan => x < y,
                        ComparisonOp.GreaterThan => x > y,
                        ComparisonOp.GreaterThanOrEqualTo => x >= y,
                        _ => x == y
                    }))
                    {
                        answer = Box(false);
                        return true;
                    }
                }
                answer = Box(true);
                return true;
            }
        }

        private static int pureResultSlots;

        /// <summary>
        /// <see cref="EvalCallGetter"/> on a detached receiver that is no
        /// shared getter result. A pure getter's result is reused while the
        /// receiver's stamp shows no slot changed: the body reads only those
        /// slots, and getters that do the same, so evaluating it again
        /// returns the same value and leaves nothing behind.
        /// </summary>
        private static object? EvalPureGetterCandidate(
            CallGetterPointer cgp,
            NeoScriptObject local,
            Context ctx,
            bool baseDispatch,
            bool bareResult)
        {
            NeoScriptAllocationTracker tracker = ctx.allocationTracker;
            // Only inside an execution, whose exit clears the table, so the
            // getter's own execution would be a nested one, and with no held
            // write that a read could settle.
            bool cacheable = tracker.ActiveExecutionCount != 0 && !ctx.client.HoldsScriptAliases;
            int slot = cgp.pureResultSlot;
            if (cacheable && slot > 0 && tracker.pureGetterResults is { } results)
            {
                ref NeoScriptAllocationTracker.PureGetterResult cached = ref results[slot - 1];
                // The site's member resolution names the schema the result
                // was dispatched under.
                if (ReferenceEquals(cached.receiver, local)
                    && cached.stamp == local.stamp
                    && ReferenceEquals(cached.site, cgp.getterMemberSite)
                    && cached.bareCaller == bareResult)
                {
                    if (ArithmeticValue.IsBare(cached.value))
                        ctx.returnedNumber = cached.number;
                    return cached.value;
                }
            }
            JsonMember accessor = GetterAccessor(cgp, local.plan.classId, baseDispatch || cgp.direct, ctx);
            if (accessor is not NSPropertyMember property)
                return ReadPlacedGetter(cgp, accessor, local, ctx);
            FunctionWithReturnType? getter = property.getter;
            if (getter is null || property.memo == NeoEffectKind.None || !IsPureGetter(getter, ctx.client))
            {
                // Settled under this schema: the site stops looking.
                if (getter is not null && ReferenceEquals(getter.pureGetterSchema, ctx.client.SchemaResolution))
                    cgp.pureResultSlot = -1;
                return DispatchNSGetterById(accessor.id, local, ctx, property, bareResult: bareResult);
            }
            int stamp = local.stamp;
            int impure = tracker.impureGetterReads;
            object? value = DispatchNSGetterById(accessor.id, local, ctx, property, bareResult: bareResult, pureRead: true);
            if (cacheable
                && tracker.impureGetterReads == impure
                && local.stamp == stamp
                && local.attachedId is null
                && !local.sharedGetterResult
                && !ctx.client.HoldsScriptAliases
                && (ArithmeticValue.IsBare(value) || value is null or string or bool or double or float or int or long))
            {
                if (slot == 0)
                    cgp.pureResultSlot = slot = (pureResultSlots++ & (NeoScriptAllocationTracker.PureGetterResultSlots - 1)) + 1;
                NeoScriptAllocationTracker.PureGetterResult[] table = tracker.pureGetterResults
                    ??= new NeoScriptAllocationTracker.PureGetterResult[NeoScriptAllocationTracker.PureGetterResultSlots];
                ref NeoScriptAllocationTracker.PureGetterResult entry = ref table[slot - 1];
                entry.site = cgp.getterMemberSite;
                entry.receiver = local;
                entry.value = value;
                entry.number = ArithmeticValue.IsBare(value) ? ctx.returnedNumber : 0;
                entry.stamp = stamp;
                entry.bareCaller = bareResult;
            }
            return value;
        }

        /// <summary>
        /// Whether <paramref name="getter"/> is pure over its receiver: a
        /// single returned expression of a Bool, Int, Float or String type
        /// built only from literals, operators, and reads of the receiver's
        /// own Bool, Int, Float, String or enum fields and plain getters.
        /// A getter one of those calls dispatches at run time, so callers
        /// also count what <see cref="DispatchNSGetterById"/> evaluates.
        /// </summary>
        internal static bool IsPureGetter(FunctionWithReturnType getter, NeoClient client)
        {
            // An unvalidated body has no return expression yet; its first
            // evaluation sets it.
            if (getter.ReturnExpression is not { } expression)
                return false;
            object resolution = client.SchemaResolution;
            if (ReferenceEquals(getter.pureGetterSchema, resolution))
                return getter.pureGetter;
            getter.pureGetter = getter.typeInfo is PrimitiveTypeInfo { type: MemberKind.Bool or MemberKind.Int or MemberKind.Float or MemberKind.String }
                && IsPureGetterExpression(expression, client);
            getter.pureGetterSchema = resolution;
            return getter.pureGetter;
        }

        private static bool IsPureGetterExpression(Pointer expression, NeoClient client)
        {
            // `this` may only be the receiver of a field read or getter call.
            int receivers = 0;
            int thisReads = 0;
            try
            {
                bool impure = NeoScriptIrWalker.AnyPointer(expression, pointer =>
                {
                    switch (pointer)
                    {
                        case VariablePointer variable:
                            if (variable.variableId != "__this__")
                                return true;
                            thisReads++;
                            return false;
                        case KeyOfPointer keyOf:
                            if (!IsOwnPrimitiveField(keyOf, client))
                                return true;
                            receivers++;
                            return false;
                        case CallGetterPointer call:
                            if (!IsOwnPlainGetter(call, client))
                                return true;
                            receivers++;
                            return false;
                        default:
                            return CollectionCallbackShape.MayRunScript(pointer);
                    }
                });
                return !impure && receivers == thisReads;
            }
            catch (NotSupportedException)
            {
                return false;
            }
        }

        private static bool IsThis(Pointer? pointer) => pointer is VariablePointer { variableId: "__this__" };

        // Pure getter classification is a candidate check. An actual getter
        // dispatch during evaluation vetoes caching through impureGetterReads.
        private static bool IsOwnPrimitiveField(KeyOfPointer keyOf, NeoClient client) =>
            IsThis(keyOf.keyOf.pointer)
            && keyOf.keyOf.key is ValuePointer
            && !keyOf.keyOf.storedKey
            && keyOf.memberId is { } memberId
            && client.TryGetMember(memberId, out JsonMember? member)
            && member is BoolMember or Json.IntMember or FloatMember or StringMember or EnumMember
            && member.Modifier != NeoMemberModifierKind.Static;

        // Unlike purity analysis, an immediate read has to prove up front
        // that the receiver dispatches to the declared storage field.
        private static JsonMember? StoredFieldOnThis(KeyOfPointer field, string? classId, NeoClient client)
        {
            if (classId == null || field.keyOf.storedKey
                || field.keyOf.key is not ValuePointer { value.value: Newtonsoft.Json.Linq.JValue { Value: string key } })
                return null;
            var entry = client.ResolveClassNode(classId).SurfaceMember(key);
            return entry != null && entry.memberId == field.memberId ? entry.member : null;
        }

        private static bool IsOwnPlainGetter(CallGetterPointer call, NeoClient client) =>
            call.interfaceMember is null
            && call.typeArguments is null
            && call.staticConstruction is null
            && !call.receiver.IsStatic
            && IsThis(call.receiver.pointer)
            && client.TryGetMember(call.memberId, out JsonMember? member)
            && member is NSPropertyMember { extension: null }
            && member.Modifier != NeoMemberModifierKind.Static;

        /// <summary>A stored override reads as the getter contract at this call site.</summary>
        private static object? ReadDispatchedGetterValue(
            object? value, CallGetterPointer site, object? receiver, Context ctx)
        {
            if (value is not NSSlotReference reference)
                return value;
            ResolveGetterMember(site, ctx);
            if (site.getterMemberSite?.returnTypeInfo is not { } expected)
                return value;
            if (NeoNSFunctionRuntime.ContainsGeneric(expected))
            {
                expected = NeoGenericResolution.SubstituteTypeInfo(ctx.client, expected,
                    NeoNSFunctionRuntime.ResolveReceiverGenericEnv(ctx.client, receiver, ctx, "A getter contract"));
            }
            int readLayers = 1;
            TypeInfo? actualTarget = reference.Target;
            while (actualTarget is ReferenceTypeInfo actualReference)
            {
                readLayers++;
                actualTarget = actualReference.targetTypeInfo;
            }
            while (expected is ReferenceTypeInfo expectedReference)
            {
                readLayers--;
                expected = expectedReference.targetTypeInfo;
            }
            // Retain the reference layers and identity promised by the getter.
            while (readLayers-- > 0 && value is NSSlotReference)
                value = ReadThroughReference(value, ctx);
            return value;
        }

        /// <summary>
        /// The accessor a read through <paramref name="site"/> runs on a
        /// receiver of <paramref name="classId"/>. A site usually reads one
        /// Class, so it keeps the last answer beside its member.
        /// </summary>
        private static JsonMember GetterAccessor(CallGetterPointer site, string? classId, bool direct, Context ctx)
        {
            // The caller resolved the site's member under this schema resolution.
            GetterMemberSite cached = site.getterMemberSite!;
            var head = cached.getters;
            if (classId != null)
                for (var target = head; target != null; target = target.next)
                    if (SameId(target.classId, classId))
                        return target.member;
            JsonMember accessor = NeoInterfaceDispatch.Of(ctx.client).ClassAccessor(classId, site.memberId, "get", direct);
            if (classId != null && (head?.count ?? 0) < CallSiteTarget.MaxTargets)
                cached.getters = new AccessorTarget(classId, accessor, head);
            return accessor;
        }

        /// <summary>
        /// A getter call site's member, resolved once per schema resolution
        /// rather than looked up by id on every read.
        /// </summary>
        private static JsonMember? ResolveGetterMember(CallGetterPointer site, Context ctx)
        {
            NeoClient client = ctx.client;
            GetterMemberSite? cached = site.getterMemberSite;
            if (cached is not null && ReferenceEquals(cached.schemaResolution, client.SchemaResolution))
                return cached.member;
            client.TryGetMember(site.memberId, out JsonMember? member);
            site.getterMemberSite = new GetterMemberSite(
                client.SchemaResolution, member, ResolveGetterReturnTypeInfo(member, client));
            client.RememberSchemaResolutionSite(site);
            return member;
        }

        // Keep the captured lookup delegate outside the allocation-free cache-hit path.
        private static TypeInfo? ResolveGetterReturnTypeInfo(JsonMember? member, NeoClient client)
            => member is NSPropertyMember property
                ? property.returnTypeInfo ?? NeoSchemaClassInheritance.WalkExtendsMemberChain(
                    property.id,
                    id => client.TryGetMember(id, out JsonMember? ancestor) ? ancestor : null,
                    ancestor => ancestor is NSPropertyMember inherited ? inherited.returnTypeInfo : null,
                    requireKind: MemberKind.NSProperty)
                : null;

        /// <summary>
        /// The member a setter write through <paramref name="site"/> runs:
        /// on an instance receiver, the receiver Class's member at the site's
        /// schema placement, else the site's own. Resolved through the site's
        /// caches, as a dispatched read is.
        /// </summary>
        internal static string ResolveSetterMember(
            CallGetterPointer site,
            object? receiver,
            Context ctx,
            out JsonMember? member)
        {
            member = ResolveGetterMember(site, ctx);
            if (NeoExtensionRuntime.Descriptor(member) is not null || site.receiver?.IsStatic == true)
                return site.memberId;
            member = NeoInterfaceDispatch.Of(ctx.client).ClassAccessor(
                FindRowClassIdByReference(receiver, ctx), site.memberId, "set", site.direct || site.dispatch == "base");
            return member.id;
        }

        // As with method calls, a site traversing a heterogeneous collection
        // keeps each receiver class together with its selected implementation.
        internal sealed class AccessorTarget
        {
            internal readonly string classId;
            internal readonly JsonMember member;
            internal readonly AccessorTarget? next;
            internal readonly int count;

            internal AccessorTarget(string classId, JsonMember member, AccessorTarget? next)
            {
                this.classId = classId;
                this.member = member;
                this.next = next;
                count = (next?.count ?? 0) + 1;
            }
        }

        /// <summary>A getter call site's member under one schema resolution.</summary>
        internal sealed class GetterMemberSite
        {
            internal readonly object schemaResolution;
            internal readonly JsonMember? member;
            internal readonly TypeInfo? returnTypeInfo;
            internal AccessorTarget? getters;

            internal GetterMemberSite(object schemaResolution, JsonMember? member, TypeInfo? returnTypeInfo)
            {
                this.schemaResolution = schemaResolution;
                this.member = member;
                this.returnTypeInfo = returnTypeInfo;
            }
        }

        internal static TypeInfo CloseContextType(TypeInfo type, Context ctx)
        {
            // A function's type arguments are compiled types: the compiler hands
            // a dialogue set over as Set<string>. A class param closes to its
            // binding as script reads it (SubstituteScriptTypeInfo, P105).
            if (ctx.functionTypeArguments is { } arguments)
                type = NeoFunctionTypeArguments.Bind(type, arguments);
            if (!NeoNSFunctionRuntime.ContainsGeneric(type))
                return type;
            if ((ctx.staticConstruction ?? ctx.interfaceConstruction) is { } construction)
            {
                type = NeoGenericResolution.SubstituteScriptTypeInfo(ctx.client, type, NeoInterfaceDispatch.Of(ctx.client).Environment(construction));
                if (!NeoNSFunctionRuntime.ContainsGeneric(type))
                    return type;
            }
            if (ctx.thisValue is { } receiver)
                type = NeoGenericResolution.SubstituteScriptTypeInfo(ctx.client, type,
                    NeoNSFunctionRuntime.ResolveReceiverGenericEnv(ctx.client, receiver, ctx, "A runtime type"));
            if (ctx.initializerGenericEnv is { } environment && NeoNSFunctionRuntime.ContainsGeneric(type))
                type = NeoGenericResolution.SubstituteScriptTypeInfo(ctx.client, type, environment);
            return type;
        }

        /// <summary>A delegate closure over its evaluated captures.</summary>
        private static object? EvalDelegateClosure(DelegateClosurePointer closurePointer, NeoScriptScope scope, Context ctx)
        {
            ctx.allocationTracker.ReusableContext = false;
            object? identityTarget = closurePointer.placement == "this" ? ClosureThis(ctx)
                : closurePointer.target is null ? null : EvalPointer(closurePointer.target, scope, ctx);
            Pointer[] capturePointers =
                closurePointer.captures ?? Array.Empty<Pointer>();
            var captures = new object?[capturePointers.Length];
            for (int i = 0; i < captures.Length; i++)
            {
                captures[i] = EvalPointer(
                    capturePointers[i],
                    scope,
                    ctx);
                int parameterIndex = closurePointer.action.parameters.Length - captures.Length + i;
                if (captures[i] is object?[] list
                    && CloseContextType(closurePointer.action.parameters[parameterIndex].typeInfo, ctx).type == MemberKind.List)
                    CaptureRuntimeList(list);
            }
            int[] typed = closurePointer.storedNumberCaptures ??= StoredNumberCaptures(closurePointer);
            TypeInfo?[]? captureTypes = closurePointer.closedCaptureTypes;
            if (captureTypes is null && typed.Length > 0)
            {
                captureTypes = new TypeInfo?[captures.Length];
                foreach (int i in typed)
                {
                    captureTypes[i] = CloseContextType(
                        closurePointer.action.parameters[closurePointer.action.parameters.Length - captures.Length + i].typeInfo,
                        ctx);
                }
            }
            return CacheClosure(new NeoDelegateValue
            {
                code = closurePointer.code,
                action = closurePointer.action,
                captures = captures,
                captureTypes = captureTypes,
                typeArguments = RuntimeTypesOf(ctx.functionTypeArguments),
                declaringConstruction = ClosureConstruction(closurePointer.action, ctx, closurePointer.site),
                site = closurePointer.site,
                placement = closurePointer.placement,
                identityTarget = identityTarget,
                identityTargetBound = true,
                delegateType = closurePointer.typeInfo is null ? null : RuntimeDelegateType(closurePointer.typeInfo, ctx),
            }.Capture(ClosureThis(ctx), ctx.rootValue, ctx.functionTypeArguments), ctx);
        }

        private static TypeBinding? ClosureConstruction(FunctionWithReturnType action, Context ctx, string? site = null)
        {
            if (site is not null)
                return DelegateSiteConstruction(ClosureOwner(site), ctx);
            if ((ctx.staticConstruction ?? ctx.interfaceConstruction) is { } construction)
                return construction;
            if (ctx.thisValue is not null && action.parameters.Length != 0 && action.parameters[0]?.typeInfo is ClassTypeInfo declaring
                && ctx.client.TryGetClass(declaring.classId, out var owner) && owner.genericParams is { Count: > 0 })
            {
                foreach (TypeBinding ancestor in NeoInterfaceDispatch.Of(ctx.client).ClassChain(RuntimeTypeOfValue(ctx.thisValue, null, ctx)))
                {
                    if (ancestor.Head!.ClassId == declaring.classId && ancestor.Bindings is { Count: > 0 })
                        return ancestor;
                }
            }
            return null;
        }

        /// <summary>
        /// The captures of <paramref name="closurePointer"/> whose declared
        /// type can hold a float or a decimal. When none of those types names
        /// a type parameter, their closed types are the declared ones, which
        /// the pointer keeps for every closure it makes.
        /// </summary>
        private static int[] StoredNumberCaptures(DelegateClosurePointer closurePointer)
        {
            int count = closurePointer.captures?.Length ?? 0;
            Variable[] parameters = closurePointer.action.parameters;
            var typed = new List<int>();
            bool open = false;
            for (int i = 0; i < count; i++)
            {
                TypeInfo type = parameters[parameters.Length - count + i].typeInfo;
                if (!NeoStoredNumberJsonConverter.MayHoldStoredNumber(type))
                    continue;
                typed.Add(i);
                open |= NeoTypeRules.ContainsParameter(type);
            }
            if (typed.Count > 0 && !open)
            {
                var closed = new TypeInfo?[count];
                foreach (int i in typed)
                {
                    closed[i] = parameters[parameters.Length - count + i].typeInfo;
                }
                closurePointer.closedCaptureTypes = closed;
            }
            return typed.ToArray();
        }

        /// <summary>A delegate invocation.</summary>
        private static object? EvalDelegateCall(CallDelegatePointer delegateCall, NeoScriptScope scope, Context ctx)
        {
            object? callable = EvalPointer(delegateCall.@delegate, scope, ctx);
            if (callable is null)
            {
                if (delegateCall.optional == true)
                    return null;
                throw new NSGetterRuntimeError("Cannot invoke a null NeoDelegate value.", NeoErrorContract.NeoNullReferenceError);
            }
            // A closure copies its arguments into its own scope. Any other
            // target hands the array on, so it gets one of its own.
            if (callable is NeoDelegateValue { IsClosure: true } closure)
                return CallClosure(closure, delegateCall.args, scope, ctx);
            // A member target already resolved to an NSFunction binds its
            // arguments into the callee's scope, as a closure does.
            if (callable is NeoDelegateValue { builtIn: null, resolvedTarget: { function: { } resolved } } functionTarget
                && ReferenceEquals(resolved.SchemaResolution, ctx.client.SchemaResolution))
                return CallFunctionTarget(functionTarget, delegateCall.args, scope, ctx);
            var args = new object?[delegateCall.args.Length];
            for (int i = 0; i < args.Length; i++)
            {
                args[i] = EvalPointer(delegateCall.args[i], scope, ctx);
            }
            return InvokeDelegate(callable, args, ctx);
        }

        private static object? CallClosure(NeoDelegateValue closure, Pointer[] arguments, NeoScriptScope scope, Context ctx)
        {
            object?[] args = NeoArgumentArrays.Rent(arguments.Length);
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    args[i] = EvalPointer(arguments[i], scope, ctx);
                }
                return InvokeDelegateClosure(closure, args, ctx);
            }
            finally
            {
                NeoArgumentArrays.Return(args);
            }
        }

        private static object? CallFunctionTarget(NeoDelegateValue target, Pointer[] arguments, NeoScriptScope scope, Context ctx)
        {
            object?[] args = NeoArgumentArrays.Rent(arguments.Length);
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    args[i] = EvalPointer(arguments[i], scope, ctx);
                }
                return InvokeDelegateMemberTarget(target, args, ctx);
            }
            finally
            {
                NeoArgumentArrays.Return(args);
            }
        }

        /// <summary>
        /// Compact description of a pointer for error messages: enough to
        /// locate the failing expression (getter/member ids) from a log line
        /// without re-running the script.
        /// </summary>
        private static string DescribePointer(Pointer pointer)
        {
            switch (pointer)
            {
                case CallGetterPointer cgp:
                    return $"callGetter {cgp.memberId}";
                case KeyOfPointer kop:
                    return $"keyOf {EvalPointerKeyLabel(kop)}";
                case VariablePointer vp:
                    return $"variable {vp.variableId}";
                case ReferencePointer rp:
                    return $"reference {rp.valueId}";
                case StaticMemberPointer staticMember:
                    return $"staticMember {staticMember.memberId}";
                case VariantPointer variant:
                    return $"variant {variant.variantId ?? "Base"} of {variant.classId}";
                case CallFunctionPointer functionCall:
                    return $"functionCall {functionCall.memberId ?? functionCall.memberKey}";
                case CallDelegatePointer:
                    return "delegateCall";
                case CallActionPointer:
                    return "actionCall";
                default:
                    return NeoDiagnostic.NameOf(pointer);
            }
        }

        private static string EvalPointerKeyLabel(KeyOfPointer pointer)
        {
            if (pointer.keyOf.key is ValuePointer valueKey
                && valueKey.value?.value?.Type == Newtonsoft.Json.Linq.JTokenType.String)
            {
                return valueKey.value.value.ToString();
            }
            return "<dynamic>";
        }

        /// <param name="function">The call site's resolved signature, or null to resolve it per call.</param>
        /// <param name="site">The call, whose type arguments a generic native receives; null for a delegate call.</param>
        /// <param name="ownsArguments">Whether <paramref name="args"/> is a call site's rented buffer.</param>
        internal static object? InvokeNativeFunction(string memberId, NeoClient.ResolvedNativeFunction? function,
            object? receiver, object?[] args, Context ctx, CallFunctionPointer? site = null, bool ownsArguments = false,
            string receiverKind = CallReceiverKind.Instance, TypeBinding? delegateConstruction = null, TypeInfo[]? delegateTypeArguments = null, NeoScriptScope? caller = null)
        {
            TypeInfo[]? typeArguments = function?.signature.genericParams is null
                ? null
                : delegateTypeArguments ?? NativeTypeArguments(function, site, ctx);
            if (function?.layerMethod.operation != null)
                return NeoWorldLayerRuntime.Invoke(function.layerMethod, receiver, args, typeArguments, ctx, caller, site);
            if (function?.gridQuery == true)
            {
                ctx.client.ScriptGridQueries.TryInvoke(memberId, receiver, args, typeArguments, ctx, out object? gridResult);
                return gridResult;
            }
            if (function is null || function.intrinsic)
            {
                TypeInfo? writtenConstruction = site?.receiver.staticConstruction ?? site?.staticConstruction;
                TypeBinding? staticConstruction = writtenConstruction is null
                    ? delegateConstruction ?? ctx.staticConstruction
                    : RuntimeTypeAtSite(writtenConstruction, ref site!.closedStaticConstruction, ctx);
                if (TryComparerCall(memberId, receiver, args, ctx, staticConstruction, out object? comparerResult))
                    return comparerResult;
                if (TryInvokeRandom(memberId, site?.receiver.kind ?? receiverKind, receiver, args, ctx, out object? result))
                {
                    ctx.client.ObserveVolatileSequence();
                    return result;
                }
                if (function == null && NeoWorldLayerRuntime.TryInvoke(memberId, receiver, args, typeArguments, ctx, out result, caller, site))
                    return result;
                if (NeoLayerLinkRuntime.TryInvoke(memberId, receiver, args, ctx, out result, caller, site))
                    return result;
                if (NeoCellPatternRuntime.TryInvoke(memberId, receiver, args, ctx, out result))
                    return result;
                if (function == null && ctx.client.ScriptGridQueries.TryInvoke(memberId, receiver, args, typeArguments, ctx, out result))
                    return result;
            }
            ctx.client.ObserveVolatileSequence();
            args = ResolveHostArguments(args, ctx, ref ownsArguments);
            if (function is null)
            {
                function = ctx.client.ResolveNativeFunction(memberId);
                if (function.signature.genericParams is not null)
                    typeArguments = delegateTypeArguments ?? NativeTypeArguments(function, site, ctx);
            }
            return ctx.client.InvokeNativeFunction(function, receiver, args, typeArguments, ownsArguments);
        }

        /// <summary>P110 §5. A generic native call's type arguments, resolved in the caller's frame.</summary>
        internal static TypeInfo[] NativeTypeArguments(
            NeoClient.ResolvedNativeFunction function,
            CallFunctionPointer? site,
            Context ctx)
        {
            if (site?.typeArguments is null && function.defaultTypeArguments is { } defaults)
                return defaults;
            return NeoFunctionTypeArguments.ForCall(
                site?.typeArguments,
                site is not null && site.TypeArgumentsForward,
                function.signature.genericParams,
                function.name,
                ctx.functionTypeArguments)!;
        }

        // Both getter evaluation and function execution dispatch the same
        // contracts. An ordinary class call needs none of their adapters.
        internal static bool TrySpecialCall(CallFunctionPointer pointer, object? receiver, NeoScriptScope scope,
            Context ctx, out object? result, out NeoInterfaceDispatch.Implementation? implementation)
        {
            implementation = null;
            if (pointer.effectControl is { } control)
            {
                if (receiver == null)
                    throw new NSGetterRuntimeError(NullReferenceMessage, NeoErrorContract.NeoNullReferenceError);
                // Resolve the override without caching a callable target. A later
                // control at this site must never inline the effect body.
                if (FindRowReference(receiver, ctx) is { } row
                    && ResolveFunctionMemberId(pointer, receiver, ctx, out _, out _) is { } memberId)
                    ctx.client.ControlEffect(row.valueId, memberId, control);
                result = null;
                return true;
            }
            if (receiver is NeoBuiltInComparer or NeoBox && TryComparerPointer(pointer, receiver, scope, ctx, out result))
                return true;
            if (pointer.interfaceMember != null && TryCollectionCall(pointer.interfaceMember, receiver, pointer.args, scope, ctx, out result))
                return true;
            if ((receiver is ScriptCursor || pointer.memberId == NeoSequenceContract.GetEnumerator)
                && TrySequenceCall(pointer, receiver, ctx, out result))
                return true;
            result = null;
            return pointer.interfaceMember != null && TryPrimitiveInterfaceCall(pointer, receiver, scope, ctx, out result, out implementation);
        }

        internal static void EvaluateArguments(CallFunctionPointer pointer, object?[] args, NeoScriptScope scope, Context ctx, CallSiteTarget? target)
        {
            for (int i = 0; i < pointer.args.Length; i++)
            {
                args[i] = i == 0 && pointer.interfaceMember == null && target?.nativeFunction?.gridQuery == true
                    ? NeoScriptGridQueries.PatternArgument(target, pointer.args[i], scope, ctx)
                    : EvalPointer(pointer.args[i], scope, ctx);
            }
        }

        private static object? EvalFunctionCall(
            CallFunctionPointer pointer,
            NeoScriptScope scope,
            Context ctx)
        {
            if (ctx.expressionHandlers is { } handlers)
            {
                return handlers.Call(pointer, scope, ctx);
            }
            var receiver = EvalCallReceiver(pointer.receiver, scope, ctx);
            if (pointer.optional == true && receiver is null)
            {
                if (!pointer.receiver.IsStatic)
                    return null;
            }
            if (TrySpecialCall(pointer, receiver, scope, ctx, out var answer, out var implementation))
                return answer;
            CallSiteTarget? target = ResolveCallTarget(pointer, receiver, ctx, implementation: implementation);
            if (target?.function is { } resolved)
            {
                return NeoNSFunctionRuntime.InvokeImmediate(
                    ctx.client,
                    resolved,
                    receiver,
                    Array.Empty<object?>(),
                    ctx,
                    site: pointer,
                    siteScope: scope,
                    interfaceImplementation: implementation);
            }
            object?[] args = RentArguments(pointer);
            try
            {
                EvaluateArguments(pointer, args, scope, ctx, target);
                if (target is null)
                {
                    return EvaluateMissingMemberFallback(pointer, receiver, args, ctx);
                }
                if (target.native is not null)
                {
                    return InvokeNativeFunction(target.memberId, target.nativeFunction, receiver,
                        FillNativeCallSiteArguments(ctx.client, target.memberId, target.nativeFunction?.signature, args, pointer), ctx,
                        site: pointer, ownsArguments: true);
                }
                if (!ctx.client.TryGetMember(target.memberId, out JsonMember? _))
                {
                    throw new NSGetterRuntimeError(
                        $"Function member '{target.memberId}' was not found.");
                }
                throw new NSGetterRuntimeError(
                    $"Member '{target.memberId}' is not a callable Function member.");
            }
            finally
            {
                ReturnArguments(pointer, args);
            }
        }

        /// <summary>
        /// A call site's argument buffer, sized to its arguments. The site
        /// owns one buffer: a reentrant or concurrent call through the same
        /// site finds it in use and allocates its own. Arguments never
        /// outlive the call — callees copy what they keep. The buffer stays
        /// on the site and a flag tracks its use, so a call stores no
        /// reference into the site (Mono write-barriers each one).
        /// </summary>
        internal static object?[] RentArguments(CallFunctionPointer call)
        {
            if (call.args.Length == 0)
                return Array.Empty<object?>();
            if (call.argumentBufferInUse)
                return new object?[call.args.Length];
            call.argumentBufferInUse = true;
            return call.argumentBuffer ??= new object?[call.args.Length];
        }

        internal static void ReturnArguments(CallFunctionPointer call, object?[] args)
        {
            // A reentrant call's own array is garbage once it returns.
            if (!ReferenceEquals(args, call.argumentBuffer))
                return;
            NeoArgumentArrays.Clear(args);
            call.argumentBufferInUse = false;
        }

        /// <summary>
        /// P65 §2.5 for native call sites: the fill happens in the evaluator
        /// BEFORE dispatch, so <c>PrepareNativeFunctionInvocation</c> always
        /// receives full arity and its exact-match check stands. A member
        /// whose effective signature cannot resolve passes through untouched —
        /// the existing broken-signature error keeps firing inside dispatch,
        /// exactly as before. NSFunction calls need no twin here: their fill
        /// is callee-side in <c>NeoNSFunctionRuntime.ExecuteResolved</c>.
        /// Internal because the linked-frame executor's twin dispatch
        /// (<c>NeoScriptExecutor.EvalFunctionCall</c>) fills through the same
        /// seam.
        /// </summary>
        internal static object?[] FillNativeCallSiteArguments(
            string memberId,
            object?[] args,
            Context ctx)
        {
            ctx.client.TryResolveFunctionMember(memberId, out FunctionMember? signature);
            return FillNativeCallSiteArguments(ctx.client, memberId, signature, args);
        }

        /// <summary>
        /// <see cref="FillNativeCallSiteArguments(string, object?[], Context)"/>
        /// for a call site that already resolved its signature, or null when
        /// it has none.
        /// </summary>
        internal static object?[] FillNativeCallSiteArguments(
            NeoClient client,
            string memberId,
            FunctionMember? signature,
            object?[] args,
            CallFunctionPointer? site = null)
        {
            if (signature is null)
                return args;
            // A full call has nothing to fill.
            if (args.Length == signature.argumentTypes.Length)
                return args;
            FunctionArgumentTypeInfo[] parameters = (site is null ? null : StaticCalleeArguments(client, site))
                ?? CallableArguments(client, memberId)
                ?? signature.argumentTypes;
            if (!NeoParameterDefaults.HasAnyDefault(parameters))
                return args;
            string subject = $"Function '{signature.name}' ({memberId})";
            NeoParameterDefaults.ValidateArity(args.Length, parameters, subject);
            var filled = new object?[parameters.Length];
            Array.Copy(args, filled, args.Length);
            // A native signature has no frame to close a type parameter in.
            for (int index = args.Length; index < filled.Length; index++)
                filled[index] = ParameterDefault(client, parameters[index], parameters[index], subject);
            return filled;
        }

        /// <summary>
        /// #2395. The parameters of the declaration <paramref name="site"/>
        /// binds to statically: the receiver's static type's member,
        /// <c>base</c>'s, or the interface member. C# fills a short call from
        /// its defaults, not the dispatched override's. Null for a static
        /// receiver or a target with no readable signature.
        /// </summary>
        internal static FunctionArgumentTypeInfo[]? StaticCalleeArguments(NeoClient client, CallFunctionPointer site)
        {
            if (ReferenceEquals(site.staticCalleeResolution, client.SchemaResolution))
                return site.staticCalleeArguments;
            FunctionArgumentTypeInfo[]? arguments = ResolveStaticCalleeArguments(client, site);
            site.staticCalleeArguments = arguments;
            site.staticCalleeResolution = client.SchemaResolution;
            return arguments;
        }

        private static FunctionArgumentTypeInfo[]? ResolveStaticCalleeArguments(NeoClient client, CallFunctionPointer site)
        {
            if (site.interfaceMember is { } declared)
            {
                if (!client.TryGetInterface(declared.interfaceId, out Interface? owner))
                    return null;
                foreach (KeyValuePair<string, InterfaceMember> entry in owner.members)
                {
                    if ((entry.Value.id ?? entry.Key) == declared.memberId)
                        return entry.Value.argumentTypes?.ToArray();
                }
                return null;
            }
            if (site.receiver.IsStatic || site.memberId is not string memberId)
                return null;
            return CallableArguments(client, memberId);
        }

        /// <summary>
        /// #2395, #2410. A callable's parameters, with the defaults and names
        /// of the nearest row in its override chain that redeclares them.
        /// Null when the chain declares no signature.
        /// </summary>
        internal static FunctionArgumentTypeInfo[]? CallableArguments(NeoClient client, string memberId)
        {
            return CallableSignature(client, memberId)?.ArgumentTypes;
        }

        /// <summary>
        /// A callable's signature: each row redeclares its own defaults and
        /// names over its parent's. #2487. Every row walked is cached for the
        /// schema, so resolving every row of a chain N deep takes N steps.
        /// </summary>
        internal static NeoChainSignature? CallableSignature(NeoClient client, string memberId)
        {
            if (client.TryGetCallableSignature(memberId, out NeoChainSignature? cached))
                return cached;
            var unresolved = new List<JsonMember>();
            HashSet<string>? visited = null;
            NeoChainSignature? inherited = null;
            string? cursor = memberId;
            // C# puts no limit on override depth; only a cycle stops the walk.
            while (!string.IsNullOrEmpty(cursor))
            {
                if (unresolved.Count > 0
                    && client.TryGetCallableSignature(cursor!, out inherited))
                {
                    break;
                }
                if (!client.TryGetMember(cursor!, out JsonMember? current))
                    break;
                if (current is not NSFunctionMember && current is not FunctionMember)
                    break;
                // Most calls stop at their own row, so the guard allocates on the first hop.
                if (unresolved.Count > 0)
                {
                    visited ??= new HashSet<string>(StringComparer.Ordinal) { memberId };
                    if (!visited.Add(cursor!))
                    {
                        throw new NSGetterRuntimeError(
                            $"Circular override chain detected at '{cursor}' while resolving '{memberId}'.");
                    }
                }
                unresolved.Add(current);
                cursor = current.extendsMemberId;
            }
            NeoChainSignature? signature = inherited;
            for (int index = unresolved.Count - 1; index >= 0; index--)
            {
                signature = RefineCallableSignature(unresolved[index], signature);
                client.CacheCallableSignature(unresolved[index].id, signature);
            }
            return signature;
        }

        private static NeoChainSignature? RefineCallableSignature(
            JsonMember row,
            NeoChainSignature? inherited)
        {
            return row switch
            {
                NSFunctionMember script => RefineCallableSignature(
                    script.id,
                    script.returnTypeInfo,
                    script.argumentTypes,
                    script.argumentDefaults,
                    script.argumentNames,
                    script.genericParams,
                    inherited),
                FunctionMember native => RefineCallableSignature(
                    native.id,
                    native.returnTypeInfo,
                    native.argumentTypes,
                    native.argumentDefaults,
                    native.argumentNames,
                    native.genericParams,
                    inherited),
                _ => null,
            };
        }

        private static NeoChainSignature? RefineCallableSignature(
            string rowId,
            TypeInfo? returnTypeInfo,
            FunctionArgumentTypeInfo[]? declared,
            ParameterDefaultValue?[]? defaults,
            string[]? names,
            FunctionGenericParam[]? genericParams,
            NeoChainSignature? inherited)
        {
            FunctionArgumentTypeInfo[]? arguments = declared ?? inherited?.ArgumentTypes;
            if (arguments is null)
                return null;
            return new NeoChainSignature(
                returnTypeInfo ?? inherited?.ReturnTypeInfo,
                NeoParameterDefaults.WithOverrides(
                    arguments, defaults, names, $"Override '{rowId}'"),
                genericParams ?? inherited?.GenericParams);
        }

        /// <summary>
        /// Invokes a closure or bound callable-member target. Public so
        /// generated SDK surfaces and animation runtime code use the same
        /// dispatch as the <c>callDelegate</c> IR pointer.
        /// </summary>
        public static object? InvokeDelegate(
            object value,
            object?[] args,
            Context ctx,
            object? ownerReceiver = null,
            NeoValueOwnership? receiverOwnership = null)
        {
            NeoDelegateValue delegateValue = value switch
            {
                NeoDelegateValue typed => typed,
                JObject json => json.ToObject<NeoDelegateValue>(NeoInterningJsonReader.ProjectSerializer)!,
                _ => throw new NSGetterRuntimeError(
                    "NeoDelegate value is neither a closure nor a bound member target."),
            };
            args ??= Array.Empty<object?>();
            if (delegateValue.IsClosure)
            {
                return InvokeDelegateClosure(delegateValue, args, ctx);
            }
            if (delegateValue.builtIn is { } builtIn)
            {
                return InvokePrimitiveDelegate(builtIn, args, ctx);
            }
            if (!delegateValue.IsMemberTarget)
            {
                throw new NSGetterRuntimeError(
                    "NeoDelegate value is neither a closure nor a bound member target.");
            }
            return InvokeDelegateMemberTarget(delegateValue, args, ctx, ownerReceiver, receiverOwnership);
        }

        /// <summary>
        /// Fires every listener of an NSAction value in stored order
        /// (P62 §3.1). Public so generated SDK surfaces invoke actions
        /// through the same dispatch as the <c>callAction</c> IR pointer.
        /// An empty — or absent — listener set is a successful no-op, never
        /// the null-target throw a delegate raises; a throwing listener stops
        /// the invocation fail-fast with its frame named in the error.
        /// </summary>
        /// <param name="ownerReceiver">
        /// The row this action was read off, when the caller can name it. A
        /// listener stored with a null <c>valueId</c> runs against it
        /// (P62 §3.3); pass null and those listeners stay receiver-less.
        /// </param>
        /// <param name="actionFrame">
        /// The <c>{actionMemberName}[{owningRowId ?? "default"}]</c> frame a
        /// failing listener is reported under. Built lazily and identically
        /// on both runtimes: naming the owning row is wasted work — and an
        /// extra chance to throw — on the path where nothing fails.
        /// </param>
        public static void InvokeAction(
            object? value,
            object?[] args,
            Context ctx,
            object? ownerReceiver = null,
            Func<string>? actionFrame = null) =>
            InvokeListeners(value, args, ctx, ownerReceiver, actionFrame);

        /// <param name="frame">
        /// Names the failing frame only when a listener fails: the action
        /// <see cref="Pointer"/> an IR call read the action through (named
        /// against <paramref name="ownerReceiver"/>), a caller's
        /// <see cref="Func{TResult}"/>, or null for the unnamed fallback. A
        /// pointer needs no closure, so the IR call allocates nothing for it.
        /// </param>
        private static void InvokeListeners(
            object? value,
            object?[]? args,
            Context ctx,
            object? ownerReceiver,
            object? frame)
        {
            NeoActionValue? actionValue = CoerceActionValue(value);
            if (actionValue is null)
                return;
            // A User action's listeners are User behaviour, which runs only
            // in the user client (P104 §3.1).
            if (ownerReceiver is not null
                && !ctx.client.IsUserClient
                && FindRowOwnershipByReference(ownerReceiver, ctx) == NeoValueOwnership.User)
                throw new NSGetterRuntimeError(NeoClient.UserDataWriteError);
            args ??= Array.Empty<object?>();
            object? lexicalOwner = ownerReceiver;
            foreach (NeoDelegateValue listener in actionValue.listeners)
            {
                if (listener?.valueId is null)
                {
                    lexicalOwner = InitializerActionOwner(value, ownerReceiver, ctx);
                    break;
                }
            }
            for (int index = 0; index < actionValue.listeners.Count; index++)
            {
                NeoDelegateValue listener = actionValue.listeners[index];
                if (listener is null || !listener.IsMemberTarget)
                {
                    throw new NSGetterRuntimeError(
                        $"{ActionFrameName(frame, ownerReceiver, ctx)} listener {index} is not a member target; only member targets are valid listeners.");
                }
                try
                {
                    InvokeDelegateMemberTarget(
                        listener,
                        args,
                        ctx,
                        lexicalOwner);
                }
                catch (Exception error)
                    when (NeoScriptErrorClassification.IsRewrappable(error))
                {
                    // Fail-fast: the remaining listeners do not run, and the
                    // error names the frame that failed. A nested action
                    // fan-out wraps again, so the message spells the whole
                    // listener path (P62 §3.1).
                    //
                    // Only an ordinary authored-catchable error is renamed. A
                    // pre-execution validation failure, a native-unavailable
                    // fault and a deferred-Function fault propagate as
                    // themselves, so the host handling that keys on their
                    // class still applies. A listener's failed text keeps its
                    // name, so a text that raised the action does not raise
                    // it again to find its own.
                    var runtimeError = (NSGetterRuntimeError)error;
                    var wrapped = new NSGetterRuntimeError(
                        $"{ActionFrameName(frame, ownerReceiver, ctx)} listener {index} threw: {runtimeError.DiagnosticMessage}");
                    wrapped.NamedByText = runtimeError.NamedByText;
                    if (runtimeError.NeoScriptFrames is { } frames)
                        wrapped.Data["neoScriptFrames"] = frames;
                    throw wrapped;
                }
            }
        }

        /// <summary>
        /// The frame a failing listener is reported under. A caller that
        /// cannot name the member or the owning row gets the same fallback
        /// label the TS evaluator uses for a non-member action pointer.
        /// </summary>
        private static string ActionFrameName(
            object? frame,
            object? owner,
            Context ctx) => frame switch
            {
                Pointer pointer => ActionInvocationFrame(pointer, owner, ctx),
                Func<string> describe => describe(),
                _ => "action[default]",
            };

        /// <summary>
        /// Normalizes an evaluated NSAction value. A missing value is null:
        /// the rest state — the empty listener set — because an action is
        /// never nullable (P62 §2.1), and firing it does nothing.
        /// </summary>
        private static NeoActionValue? CoerceActionValue(object? value)
        {
            switch (value)
            {
                case null:
                    return null;
                case NeoActionValue typed:
                    return typed;
                case JObject json:
                    return json.ToObject<NeoActionValue>(NeoInterningJsonReader.ProjectSerializer);
                default:
                    throw new NSGetterRuntimeError(
                        $"NSAction value is not a listener set; received {NeoDiagnostic.NameOf(value)}.");
            }
        }

        /// <summary>
        /// P60: a stored closure no longer carries the receiver it was
        /// authored on, so its <c>this</c> is the nearest instance owning its
        /// row whose class matches the closure's <c>this</c> type, as in
        /// <c>new Holder&lt;int&gt;().Make()</c> from a static. Mirrors the
        /// web's <c>delegateClosureLexicalThis</c>. A closure without a Class
        /// <c>this</c>, or one a host invokes without reading it from a row,
        /// keeps the caller's receiver.
        /// </summary>
        private static object? PersistedClosureLexicalThis(
            NeoDelegateValue value,
            FunctionWithReturnType action,
            Context ctx)
        {
            if (value.declaringConstruction is not null && action.parameters[0].typeInfo.type is not (MemberKind.Class or MemberKind.Interface))
                return null;
            if (action.parameters[0].typeInfo is not ClassTypeInfo thisType)
                return ctx.thisValue;
            RowReference? closureRow = FindRowReference(value, ctx);
            if (closureRow is null)
                return ctx.thisValue;
            string valueId = closureRow.valueId;
            NeoValueOwnership ownership = closureRow.ownership;
            while (ctx.client.TryFindOwnedParent(ownership, valueId, out string? parentId, out ownership))
            {
                valueId = parentId;
                if (ctx.client.TryGetValue(ownership, valueId, out ObjectMemberValue? owner)
                    && owner.classId is string ownerClassId
                    && ctx.client.ClassChainContains(ownerClassId, thisType.classId))
                {
                    return UnwrapRow(owner, ctx, ownership);
                }
            }
            throw new NSGetterRuntimeError(
                $"Stored NeoDelegate closure value '{closureRow.valueId}' has no owning '{thisType.classId}' instance; lexical this cannot be reconstructed from ownership.");
        }

        private static object? InvokeDelegateClosure(
            NeoDelegateValue value,
            object?[] args,
            Context ctx)
        {
            FunctionWithReturnType action = value.action
                ?? throw new NSGetterRuntimeError(
                    "NeoDelegate closure has source code but no compiled action.");
            object?[] captures = value.captures ?? Array.Empty<object?>();
            if (action.parameters is null
                || action.parameters.Length != args.Length + captures.Length + 2)
            {
                throw new NSGetterRuntimeError(
                    $"NeoDelegate closure parameter envelope does not match {args.Length} call arguments and {captures.Length} captures.");
            }
            object? lexicalThis = value.hasLexicalEnvironment
                ? value.lexicalThis
                : PersistedClosureLexicalThis(value, action, ctx);
            object? lexicalRoot = value.hasLexicalEnvironment
                ? value.lexicalRoot
                : ctx.rootValue;
            // A closure completes before its caller continues, so like an
            // immediate NSFunction it runs in a frame on the caller's context.
            // Only another root needs a fork: frames do not save the root.
            Context nestedCtx = ctx;
            int frame = -1;
            if (ReferenceEquals(lexicalRoot, ctx.rootValue))
            {
                frame = ctx.EnterThis(lexicalThis);
            }
            else
            {
                nestedCtx = ctx.WithThis(lexicalThis);
                nestedCtx.BindRoot(lexicalRoot);
            }
            // The body reads the type arguments of the frame that made it.
            nestedCtx.BindFunctionTypeArguments(value.lexicalTypeArguments ?? NeoTypeBindings.ToTypeInfos(value.typeArguments));
            nestedCtx.staticConstruction = lexicalThis is null ? value.declaringConstruction : null;
            nestedCtx.interfaceConstruction = lexicalThis is not null && value.declaringConstruction?.Head?.Type == MemberKind.Interface ? value.declaringConstruction : null;
            NeoScriptScopeLayout layout = action.scopeLayout ??= new NeoScriptScopeLayout(action);
            var scope = layout.RentScope();
            bool completed = false;
            try
            {
                var options = NeoScriptExecutionOptions.ForImmediate(ctx.client);
                NeoScriptExecutor.PrepareFunctionContext(nestedCtx, options, frame);
                scope.SetParameter(0, lexicalThis);
                scope.SetParameter(1, lexicalRoot);
                for (int i = 0; i < args.Length; i++)
                {
                    TypeInfo type = action.parameters[i + 2].typeInfo;
                    if (args[i] is null)
                    {
                        TypeInfo closed = CloseContextType(type, nestedCtx);
                        if (closed.required && closed.type != MemberKind.Null && !NeoTypeRules.IsValueKind(closed.type))
                            throw new NSGetterRuntimeError($"Delegate argument {i + 1} cannot be null.", NeoErrorContract.NeoNullReferenceError);
                    }
                    scope.SetParameter(i + 2,
                        NeoScriptValueMarshaller.Normalize(
                            ctx.client,
                            ctx.valueOwnership,
                            args[i],
                            type,
                            nestedCtx,
                            NeoScriptValueMarshaller.ValueSubject.Closure("argument", i)));
                }
                for (int i = 0; i < captures.Length; i++)
                {
                    int parameterIndex = i + args.Length + 2;
                    // Live captures are already evaluator values. Re-marshalling a
                    // dictionary would copy it and lose writes visible to filters.
                    scope.SetParameter(parameterIndex, value.hasLexicalEnvironment ? captures[i] :
                        NeoScriptValueMarshaller.Normalize(
                            ctx.client,
                            ctx.valueOwnership,
                            StoredCapture(value, i, action.parameters[parameterIndex].typeInfo, nestedCtx),
                            action.parameters[parameterIndex].typeInfo,
                            nestedCtx,
                            NeoScriptValueMarshaller.ValueSubject.Closure("capture", i)));
                }
                NeoScriptExecutionResult result = NeoScriptExecutor.Execute(
                    ctx.client,
                    action,
                    scope,
                    nestedCtx,
                    options);
                if (result.IsPaused)
                {
                    result.Deferred?.DisposeFromOwner("NeoDelegate closure suspended");
                    throw new NSGetterRuntimeError(
                        "NeoDelegate closure suspended; delegate calls require an immediate callable target.");
                }
                completed = true;
                return result.ReturnValue;
            }
            finally
            {
                if (frame >= 0)
                    ctx.ExitFunction(frame);
                if (completed)
                    layout.ReturnScope(scope, ctx.client);
                else
                    layout.AbandonScope(scope);
            }
        }

        /// <summary>
        /// A loaded closure's capture read back by its closed static type, so
        /// a float's symbol string is its double again (P127 §12.1). The
        /// closure keeps the decoded capture, so later calls skip the decode.
        /// </summary>
        private static object? StoredCapture(NeoDelegateValue value, int index, TypeInfo type, Context ctx)
        {
            object? capture = value.captures![index];
            if (capture is not (string or object?[] or IDictionary<string, object?>)
                || !NeoStoredNumberJsonConverter.MayHoldStoredNumber(type))
                return capture;
            object?[] decoded = value.decodedCaptures ??= new object?[value.captures.Length];
            return decoded[index] ??= NeoStoredNumberJsonConverter.ReadTyped(capture, CloseContextType(type, ctx));
        }

        /// <param name="ownerReceiver">
        /// Receiver for declaration-bound action listeners and selectors.
        /// Explicitly bound delegate targets keep their own receiver.
        /// </param>
        // The stack holds ids; names are only spelled out for an error.
        private static string DescribeDelegateCallStack(
            Context ctx,
            string memberId,
            string? valueId)
        {
            var text = new System.Text.StringBuilder();
            NeoDelegateFrameStack frames = ctx.delegateCallStack;
            for (int i = 0; i < frames.Count; i++)
                AppendDelegateFrame(text, ctx, frames.MemberId(i), frames.ValueId(i));
            AppendDelegateFrame(text, ctx, memberId, valueId);
            return text.ToString();
        }

        private static string DescribeDelegateFrame(
            Context ctx,
            string memberId,
            string? valueId)
        {
            var text = new System.Text.StringBuilder();
            AppendDelegateFrame(text, ctx, memberId, valueId);
            return text.ToString();
        }

        private static void AppendDelegateFrame(
            System.Text.StringBuilder text,
            Context ctx,
            string memberId,
            string? valueId)
        {
            if (text.Length != 0)
                text.Append(" -> ");
            string name = ctx.client.TryGetMember(memberId, out JsonMember? member)
                ? member.name
                : memberId;
            text.Append(name).Append('[').Append(valueId ?? "default").Append(']');
        }

        // The same listener can dispatch on different owners. Keep the
        // declaration for identity and share the direct-call signature cache.
        internal sealed class DelegateTarget : CallSiteTarget
        {
            internal readonly JsonMember declaration;

            internal DelegateTarget(NeoClient client, JsonMember declaration, string? classId, string effectiveId)
                : base(client, classId, effectiveId, null)
            {
                this.declaration = declaration;
            }
        }

        private static object? InvokeDelegateMemberTarget(
            NeoDelegateValue target,
            object?[] args,
            Context ctx,
            object? ownerReceiver = null,
            NeoValueOwnership? receiverOwnership = null)
        {
            string memberId = target.memberId!;
            DelegateTarget? cached = target.resolvedTarget;
            if (cached is not null && (!ReferenceEquals(cached.schemaResolution, ctx.client.SchemaResolution)
                || !SameId(cached.declaration.id, memberId)))
                cached = null;
            JsonMember? member = cached?.declaration;
            if (member is null && !ctx.client.TryGetMember(memberId, out member))
                throw new NSGetterRuntimeError($"NeoDelegate target member '{memberId}' does not exist.");
            bool extension = NeoExtensionRuntime.Descriptor(member) is not null;
            if (extension && member.Modifier != NeoMemberModifierKind.Static && target.valueId is null)
                throw new NSGetterRuntimeError("Extension delegate has no bound receiver.");
            ListenerOwnerTarget? binding = null;
            string? receiverClassId = null;
            object? receiver = null;
            if (target.valueId is not null)
            {
                NeoValueNode? node = null;
                NeoValueOwnership ownership = receiverOwnership ?? ResolveOwnershipForValueId(
                    ctx,
                    target.valueId,
                    ref node);
                MemberValue row = ctx.client.ReadValue(ownership, target.valueId, ref node)
                    ?? throw new NSGetterRuntimeError(
                        $"NeoDelegate target '{member.name}' has missing receiver value '{target.valueId}'.");
                receiverClassId = row.classId;
                receiver = TrackAndUnwrap(row, ctx, ownership, node: node);
            }
            else if (ownerReceiver is not null)
            {
                // P62 §3.3. A listener stored with a null `valueId` names no
                // row of its own, and both authored forms produce exactly
                // that: a declaration default cannot name a row, and
                // `this.OnX += this.Handler` lowers to it because the
                // resolver has no static row identity for `this`. Such a
                // listener runs against the row that owns the action —
                // otherwise the spec's `= [PlayHitFlash]` example would
                // execute `this.FlashFrames = 4` against a null `this`.
                //
                // Nested initializers can name an enclosing owner's method.
                // Only owned ancestors with the same canonical member supply it.
                receiver = ListenerReceiverOnOwner(target, ownerReceiver, ctx, out receiverClassId, out binding);
            }

            if (member is NSFunctionMember or FunctionMember)
            {
                string? classId = receiver is not null && !extension
                    && member.Modifier is NeoMemberModifierKind.Virtual or NeoMemberModifierKind.Abstract
                    ? receiverClassId ?? FindRowClassIdByReference(receiver, ctx)
                    : null;
                if (cached is null || !SameId(cached.receiverClassId, classId))
                {
                    // Owner binding already found the class. Reuse its shared
                    // target when a listener alternates between owners.
                    if (binding?.function is { } bound && ReferenceEquals(bound.declaration, member))
                        cached = bound;
                    else
                    {
                        cached = NeoInterfaceDispatch.Of(ctx.client).DelegateFunction(member, classId);
                        if (binding is not null)
                            binding.function = cached;
                    }
                    target.resolvedTarget = cached;
                }
                memberId = cached.memberId;
            }

            // The cycle key is the bare target frame. A listener position is
            // reported in the fan-out's message, never folded into the key:
            // the same (member, row) re-entered at a different listener index
            // is the same frame, and the TS evaluator keys it that way too.
            NeoDelegateFrameStack frames = ctx.delegateCallStack;
            if (frames.Contains(memberId, target.valueId))
            {
                throw new NSGetterRuntimeError(
                    $"NeoDelegate target cycle: {DescribeDelegateCallStack(ctx, memberId, target.valueId)}.");
            }
            if (frames.Count >= NeoDelegateFrameStack.MaxDepth)
            {
                throw new NeoScriptControlError(
                    $"NeoDelegate call stack exceeded {NeoDelegateFrameStack.MaxDepth} frames: {DescribeDelegateCallStack(ctx, memberId, target.valueId)}.");
            }

            frames.Push(memberId, target.valueId);
            try
            {
                if (cached?.native is { } native)
                {
                    var nativeFunction = cached.nativeFunction;
                    if (nativeFunction?.signature.Dispatch == NeoFunctionDispatchKind.Asynchronous)
                    {
                        throw new NeoDeferredFunctionRuntimeError(
                            $"NeoDelegate target Function '{member.name}' is deferred; delegates require an immediate callable target.");
                    }
                    return InvokeNativeFunction(memberId, nativeFunction, receiver, args, ctx,
                        receiverKind: native.Modifier == NeoMemberModifierKind.Static ? CallReceiverKind.Static : CallReceiverKind.Instance,
                        delegateConstruction: target.staticConstruction,
                        delegateTypeArguments: NeoTypeBindings.ToTypeInfos(target.typeArguments));
                }
                if (cached?.function is { } function)
                {
                    return NeoNSFunctionRuntime.InvokeImmediate(
                        ctx.client,
                        function,
                        receiver,
                        args,
                        ctx,
                        typeArguments: NeoTypeBindings.ToTypeInfos(target.typeArguments),
                        boundStaticConstruction: target.staticConstruction,
                        boundInterfaceConstruction: target.interfaceConstruction);
                }
                if (member is DelegateMember delegateMember)
                {
                    NeoDelegateValue nested = ResolveDelegateTargetValue(
                        delegateMember,
                        receiver,
                        ctx);
                    return InvokeDelegate(nested, args, ctx);
                }
                if (member is ActionMember actionMember)
                {
                    // An NSAction listener target is fan-out, not a single
                    // callable: invoking it invokes its own listeners
                    // (P62 §2.1), guarded by the same cycle detection and
                    // 64-frame cap this frame already pushed.
                    // The nested action's own owner is the receiver this
                    // member target resolved against, not the outer action's.
                    InvokeActionTarget(actionMember, receiver, args, ctx, memberId, target.valueId);
                    return null;
                }
                throw new NSGetterRuntimeError(
                    $"NeoDelegate target '{member.name}' resolves to non-callable member kind {member.kind}.");
            }
            finally
            {
                frames.Pop();
            }
        }

        // Its own method so the frame-describing lambda's closure is
        // allocated only on this branch, not on every member-target call.
        private static void InvokeActionTarget(
            ActionMember actionMember,
            object? receiver,
            object?[] args,
            Context ctx,
            string memberId,
            string? valueId)
        {
            InvokeAction(
                ResolveActionTargetValue(actionMember, receiver, ctx),
                args,
                ctx,
                receiver,
                () => DescribeDelegateFrame(ctx, memberId, valueId));
        }

        private static NeoDelegateValue ResolveDelegateTargetValue(
            DelegateMember member,
            object? receiver,
            Context ctx)
        {
            if (receiver is not null)
            {
                SchemaPlacement? placement = FindSchemaPlacementCached(
                    member.id,
                    ctx);
                if (placement is null
                    || receiver is not IDictionary<string, object?> record
                    || !record.TryGetValue(placement.schemaKey, out object? raw))
                {
                    throw new NSGetterRuntimeError(
                        $"NeoDelegate target '{member.name}' is missing from its receiver.");
                }
                object? resolved = ResolveValueIfId(
                    raw,
                    ctx,
                    member: member);
                if (resolved is NeoDelegateValue target)
                    return target;
                throw new NSGetterRuntimeError(
                    $"NeoDelegate target '{member.name}' has an invalid stored value.");
            }

            var visited = new HashSet<string>();
            DelegateMember? cursor = member;
            while (cursor is not null && visited.Add(cursor.id))
            {
                if (cursor.defaultValue?.value is NeoDelegateValue value)
                {
                    return value;
                }
                if (string.IsNullOrEmpty(cursor.extendsMemberId)
                    || !ctx.client.TryGetMember(
                        cursor.extendsMemberId,
                        out DelegateMember? parent))
                {
                    break;
                }
                cursor = parent;
            }
            throw new NSGetterRuntimeError(
                $"NeoDelegate target '{member.name}' has no declaration default.");
        }

        /// <summary>
        /// Evaluates an action call pointer and reports the row it read the
        /// action off (P62 §3.3), mirroring the TS
        /// <c>readActionWithOwner</c>.
        ///
        /// <para>Null-<c>valueId</c> listeners bind to that row (see
        /// <see cref="InvokeDelegateMemberTarget"/>) and it also names the
        /// invocation frame, so it must be identified without evaluating the
        /// receiver subexpression a second time: re-deriving it from the
        /// pointer shape would double every side effect on the way to the
        /// action and would drop the owner entirely for a deeper chain
        /// (<c>this.Child.OnEnter()</c>, <c>this.Rooms[0].OnEnter()</c>).
        /// The receiver is therefore reported out of the one evaluation that
        /// already happens. A pointer that is not a key access — a static
        /// action, a variable holding one — has no owning row to lend, and
        /// reports null.</para>
        /// </summary>
        private static object? ReadActionWithOwner(
            Pointer pointer,
            NeoScriptScope scope,
            Context ctx,
            out object? owner)
        {
            if (pointer is not KeyOfPointer keyOfPointer)
            {
                owner = null;
                return EvalPointer(pointer, scope, ctx);
            }
            owner = null;
            return EvalKeyOfReceiver(
                EvalPointer(keyOfPointer.keyOf.pointer, scope, ctx),
                keyOfPointer.keyOf,
                scope,
                ctx,
                keyOfPointer.optional == true,
                ref owner,
                reportReceiver: true,
                declaredMember: keyOfPointer.memberId is not null);
        }

        /// <summary>
        /// The action member's display name for a call pointer, or the
        /// generic label when the pointer names no member (a variable or a
        /// computed expression). Mirrors the TS <c>actionPointerLabel</c>.
        /// </summary>
        private static string ActionPointerLabel(Pointer pointer, Context ctx)
        {
            string? memberId = pointer switch
            {
                StaticMemberPointer staticPointer => staticPointer.memberId,
                KeyOfPointer keyOfPointer => keyOfPointer.memberId,
                _ => null,
            };
            if (string.IsNullOrEmpty(memberId))
                return "action";
            return ctx.client.TryGetMember(memberId!, out JsonMember? member)
                ? member.name
                : memberId!;
        }

        private static void EvalCallAction(
            CallActionPointer actionCall,
            NeoScriptScope scope,
            Context ctx)
        {
            object? actionValue = ReadActionWithOwner(
                actionCall.action,
                scope,
                ctx,
                out object? owner);
            object?[] args = actionCall.args.Length == 0
                ? Array.Empty<object?>()
                : new object?[actionCall.args.Length];
            for (int i = 0; i < args.Length; i++)
            {
                args[i] = EvalPointer(actionCall.args[i], scope, ctx);
            }
            InvokeListeners(actionValue, args, ctx, owner, actionCall.action);
        }

        /// <summary>
        /// The <c>{actionMemberName}[{owningRowId ?? "default"}]</c> frame a
        /// failing listener is reported under — the <i>action</i> member and
        /// the row it fanned out from, never the listener's own identity, so
        /// both entry points and both runtimes name the same frame for the
        /// same failure (P62 §3.1).
        ///
        /// <para>Built lazily from the owner
        /// <see cref="ReadActionWithOwner"/> captured: naming the row is pure
        /// bookkeeping that the overwhelmingly common no-failure path should
        /// not pay for.</para>
        /// </summary>
        private static string ActionInvocationFrame(
            Pointer pointer,
            object? owner,
            Context ctx)
        {
            string name = ActionPointerLabel(pointer, ctx);
            if (owner is null)
                return $"{name}[default]";
            return FindRowReference(owner, ctx) is { } row
                ? $"{name}[{row.valueId}]"
                : $"{name}[default]";
        }

        private static object? InitializerActionOwner(object? action, object? fallback, Context ctx)
        {
            RowReference? actionRef = FindRowReference(action, ctx);
            if (actionRef is null || !ctx.client.TryGetValue(actionRef.ownership, actionRef.valueId, out MemberValue? actionRow))
                return fallback;
            string? lexicalMember = NeoGeneratedTypesSupport.InitializerActionOwnerMember(ctx.client, actionRow);
            if (lexicalMember is null || FindSchemaPlacementCached(lexicalMember, ctx) is not { } placement
                || !ctx.client.TryGetMember(lexicalMember, out JsonMember? declaration))
                return fallback;
            RowReference? ownerRef = FindRowReference(fallback, ctx);
            if (ownerRef is null)
                return fallback;
            string current = ownerRef.valueId;
            NeoValueOwnership ownership = ownerRef.ownership;
            string canonical = ctx.client.CanonicalListenerMemberId(declaration);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (ctx.client.TryFindOwnedParent(ownership, current, out string? parentId, out ownership))
            {
                if (!visited.Add(parentId))
                    break;
                if (ctx.client.TryGetValue(ownership, parentId, out ObjectMemberValue? parent)
                    && ctx.client.ResolveClassChildRow(parent, placement.schemaKey) is MemberValue child && child.id == current
                    && ctx.client.TryResolveOwnedChildMember(parent, null, placement.schemaKey) is JsonMember member
                    && SameId(ctx.client.CanonicalListenerMemberId(member), canonical))
                    return UnwrapRow(parent, ctx, ownership);
                current = parentId;
            }
            throw new NSGetterRuntimeError($"Listener initializer '{declaration.name}' has no owning instance.");
        }

        private static object? ListenerReceiverOnOwner(
            NeoDelegateValue listener,
            object ownerReceiver,
            Context ctx,
            out string? runtimeClassId,
            out ListenerOwnerTarget? binding)
        {
            binding = null;
            runtimeClassId = null;
            if (AsObjectRecord(ownerReceiver) is null)
                return null;
            RowReference? ownerRef = FindRowReference(ownerReceiver, ctx);
            runtimeClassId = ownerRef is not null
                ? ClassIdOfRowReference(ownerRef, ctx)
                : FindRowClassIdByReference(ownerReceiver, ctx);
            if (string.IsNullOrEmpty(runtimeClassId))
                return null;
            NeoClassNode classNode;
            try
            {
                classNode = ownerRef is not null
                    ? ownerRef.ClassNode(ctx.client, runtimeClassId!)
                    : ctx.client.ResolveClassNode(runtimeClassId!);
            }
            catch (CircularInheritanceError)
            {
                return null;
            }
            ListenerOwnerTarget? targets = listener.ownerTargets as ListenerOwnerTarget;
            if (targets is not null
                && !ReferenceEquals(targets.schemaResolution, ctx.client.SchemaResolution))
            {
                targets = null;
            }
            for (ListenerOwnerTarget? target = targets; target is not null; target = target.next)
            {
                if (ReferenceEquals(target.classNode, classNode))
                {
                    binding = target;
                    return target.binds ? ownerReceiver : null;
                }
            }
            bool binds = FindSchemaPlacementCached(listener.memberId!, ctx) is { } placement
                && classNode.SurfaceMember(placement.schemaKey) is { } entry
                && ctx.client.TryGetMember(entry.memberId, out JsonMember? effective)
                && ctx.client.TryGetMember(listener.memberId!, out JsonMember? declared)
                && SameId(ctx.client.CanonicalListenerMemberId(effective), ctx.client.CanonicalListenerMemberId(declared));
            if ((targets?.count ?? 0) < CallSiteTarget.MaxTargets)
            {
                listener.ownerTargets = binding = new ListenerOwnerTarget(
                    ctx.client.SchemaResolution,
                    classNode,
                    binds,
                    targets);
            }
            return binds ? ownerReceiver : null;
        }

        /// <summary>
        /// Whether a null-<c>valueId</c> listener binds to an owner of one
        /// Class. Like <see cref="MemberSiteTarget"/>, a listener chains one
        /// target per owner Class and holds while the schema resolution does.
        /// </summary>
        private sealed class ListenerOwnerTarget
        {
            internal readonly object schemaResolution;
            internal readonly NeoClassNode classNode;
            internal readonly bool binds;
            internal DelegateTarget? function;
            internal readonly ListenerOwnerTarget? next;
            internal readonly int count;

            internal ListenerOwnerTarget(
                object schemaResolution,
                NeoClassNode classNode,
                bool binds,
                ListenerOwnerTarget? next)
            {
                this.schemaResolution = schemaResolution;
                this.classNode = classNode;
                this.binds = binds;
                this.next = next;
                count = (next?.count ?? 0) + 1;
            }
        }

        /// <summary>
        /// Reads the listener set an NSAction member target resolves to —
        /// the receiver's stored row when there is one, otherwise the nearest
        /// declaration default up the override chain. Unlike
        /// <see cref="ResolveDelegateTargetValue"/> an absent value is not an
        /// error: the empty set is an action's rest state (P62 §2.1).
        /// </summary>
        private static NeoActionValue ResolveActionTargetValue(
            ActionMember member,
            object? receiver,
            Context ctx)
        {
            if (receiver is not null)
            {
                SchemaPlacement? placement = FindSchemaPlacementCached(
                    member.id,
                    ctx);
                if (placement is null
                    || receiver is not IDictionary<string, object?> record
                    || !record.TryGetValue(placement.schemaKey, out object? raw))
                {
                    throw new NSGetterRuntimeError(
                        $"NSAction target '{member.name}' is missing from its receiver.");
                }
                object? resolved = ResolveValueIfId(
                    raw,
                    ctx,
                    member: member);
                if (resolved is null)
                    return new NeoActionValue();
                if (resolved is NeoActionValue target)
                    return target;
                throw new NSGetterRuntimeError(
                    $"NSAction target '{member.name}' has an invalid stored value.");
            }

            if (member.Modifier == NeoMemberModifierKind.Static)
            {
                // A static action has no receiver to read through, but it
                // does have a live row: subscriptions write to it, so the
                // declaration default is not what a fan-out through it means.
                // Read it exactly as a staticMember pointer would, and mirror
                // the TS ordering — receiver, then static, then declaration
                // default.
                return StaticActionListeners(member, ctx);
            }

            var visited = new HashSet<string>();
            ActionMember? cursor = member;
            while (cursor is not null && visited.Add(cursor.id))
            {
                if (cursor.defaultValue?.value is NeoActionValue value)
                {
                    return value;
                }
                if (string.IsNullOrEmpty(cursor.extendsMemberId)
                    || !ctx.client.TryGetMember(
                        cursor.extendsMemberId,
                        out ActionMember? parent))
                {
                    break;
                }
                cursor = parent;
            }
            return new NeoActionValue();
        }

        /// <summary>
        /// The listener set bound to a static NSAction member. An unbound
        /// static member is the rest state — the empty set — the same answer
        /// the TS <c>evalStaticMember</c> gives a non-required member with no
        /// active binding.
        /// </summary>
        private static NeoActionValue StaticActionListeners(
            ActionMember member,
            Context ctx)
        {
            NeoValueOwnership ownership =
                ctx.client.ResolveStaticOwnership(member);
            if (!ctx.client.TryResolveStaticBinding(
                    member.id,
                    out _,
                    out _,
                    out string? staticValueId))
            {
                return new NeoActionValue();
            }
            if (!ctx.client.TryGetOverlaidValue(
                    ownership,
                    staticValueId,
                    out MemberValue? staticRow))
            {
                throw new NSGetterRuntimeError(
                    $"NSAction target '{member.name}' is bound to missing static value '{staticValueId}'.");
            }
            if (staticRow is not ActionMemberValue actionRow)
            {
                throw new NSGetterRuntimeError(
                    $"NSAction target '{member.name}' is bound to value '{staticValueId}', which is not a listener set.");
            }
            return actionRow.value ?? new NeoActionValue();
        }

        /// <summary>
        /// One resolved target of a call site. Resolution reads only the
        /// schema and, for interface dispatch, the receiver's runtime Class,
        /// so it holds while the client's schema resolution does. A site
        /// dispatched on several Classes chains one target per Class.
        /// </summary>
        internal class CallSiteTarget
        {
            // Bounds a site that sees an unusual number of runtime Classes.
            internal const int MaxTargets = 16;

            internal readonly object schemaResolution;
            /// <summary>The runtime Class the target was dispatched on, or null when the receiver did not decide it.</summary>
            internal readonly string? receiverClassId;
            internal readonly string memberId;
            /// <summary>The NSFunction <see cref="memberId"/> names; null for a native Function.</summary>
            internal readonly NeoResolvedNSFunction? function;
            /// <summary>The native Function <see cref="memberId"/> names; null for an NSFunction or a missing member.</summary>
            internal readonly FunctionMember? native;
            /// <summary>The signature <see cref="native"/> calls fill and validate against: its own, or the one it extends.</summary>
            internal readonly NeoClient.ResolvedNativeFunction? nativeFunction;
            // Owned by this resolved site, so a schema change drops the snapshot.
            internal volatile NeoCellPatternOffsets? constantPattern;
            internal readonly CallSiteTarget? next;
            internal readonly bool forwardsCollectionCursor;
            internal readonly int count;

            internal CallSiteTarget(
                NeoClient client,
                string? receiverClassId,
                string memberId,
                CallSiteTarget? next,
                bool acquireCursor = false)
            {
                schemaResolution = client.SchemaResolution;
                this.receiverClassId = receiverClassId;
                this.memberId = memberId;
                if (client.TryGetMember(memberId, out NSFunctionMember? _))
                {
                    function = NeoNSFunctionRuntime.ResolveSignature(client, memberId);
                    forwardsCollectionCursor = acquireCursor && ForwardsCollectionCursor(receiverClassId, function, client);
                }
                else
                {
                    client.TryGetMember(memberId, out native);
                    client.TryResolveNativeFunction(memberId, out nativeFunction);
                }
                this.next = next;
                count = (next?.count ?? 0) + 1;
            }
        }

        /// <summary>
        /// <see cref="ResolveFunctionMemberId"/> through the call site's
        /// cached targets, or null when the call has no target. A repeat call
        /// on a runtime Class the site has seen costs class-id comparisons.
        /// </summary>
        /// <param name="receiverRow">The receiver's row, when the caller just read it.</param>
        /// <param name="implementation">An interface call's implementation, when the caller just resolved it.</param>
        internal static CallSiteTarget? ResolveCallTarget(
            CallFunctionPointer pointer,
            object? receiver,
            Context ctx,
            MemberValue? receiverRow = null,
            NeoInterfaceDispatch.Implementation? implementation = null)
        {
            if (pointer.interfaceMember is not null)
            {
                implementation ??= ResolveInterfaceCall(pointer, receiver, ctx);
                return implementation.CallTarget ??= new CallSiteTarget(ctx.client, null, implementation.MemberId, null);
            }
            // Targets are immutable and published with one reference write,
            // so a site shared across clients or threads reads a whole chain.
            CallSiteTarget? targets = pointer.resolvedTargets;
            if (targets is not null
                && !ReferenceEquals(targets.schemaResolution, ctx.client.SchemaResolution))
            {
                targets = null;
            }
            string? receiverClassId = null;
            bool receiverClassKnown = false;
            for (CallSiteTarget? target = targets; target is not null; target = target.next)
            {
                if (target.receiverClassId is not null)
                {
                    if (!receiverClassKnown)
                    {
                        receiverClassId = FindRowClassIdByReference(receiver, ctx, receiverRow);
                        receiverClassKnown = true;
                    }
                    if (!SameId(target.receiverClassId, receiverClassId))
                        continue;
                }
                return target;
            }
            string? memberId = ResolveFunctionMemberId(
                pointer,
                receiver,
                ctx,
                out string? dispatchClassId,
                out bool cacheable);
            if (memberId is null)
                return null;
            ValidateValueEqualitySignature(pointer, memberId, ctx);
            bool acquireCursor = ReferenceEquals(pointer, AcquireCall);
            if (!cacheable || (targets?.count ?? 0) >= CallSiteTarget.MaxTargets)
            {
                // Not a dispatch the site can answer from its chain, but its
                // last answer still serves the same member on the same class.
                CallSiteTarget? last = pointer.uncachedTarget;
                bool remembered = last is not null
                    && ReferenceEquals(last.schemaResolution, ctx.client.SchemaResolution);
                if (remembered && SameId(last!.memberId, memberId) && SameId(last.receiverClassId, dispatchClassId))
                    return last;
                var created = new CallSiteTarget(ctx.client, dispatchClassId, memberId, null, acquireCursor);
                pointer.uncachedTarget = created;
                if (!remembered)
                    ctx.client.RememberSchemaResolutionSite(pointer);
                return created;
            }
            var resolved = new CallSiteTarget(ctx.client, dispatchClassId, memberId, targets, acquireCursor);
            pointer.resolvedTargets = resolved;
            if (targets is null)
                ctx.client.RememberSchemaResolutionSite(pointer);
            return resolved;
        }

        /// <param name="dispatchClassId">The receiver's runtime Class when it decided the target.</param>
        /// <param name="cacheable">False when the answer depends on more of the receiver than its Class.</param>
        private static string? ResolveFunctionMemberId(
            CallFunctionPointer pointer,
            object? receiver,
            Context ctx,
            out string? dispatchClassId,
            out bool cacheable)
        {
            dispatchClassId = null;
            cacheable = true;
            if (pointer.memberId is not null && ctx.client.TryGetMember(pointer.memberId, out JsonMember? selected)
                && NeoExtensionRuntime.Descriptor(selected) is not null)
            {
                if (pointer.receiver.IsStatic != (selected.Modifier == NeoMemberModifierKind.Static))
                    throw new NSGetterRuntimeError($"Extension function '{selected.name}' has the wrong receiver mode.");
                return pointer.memberId;
            }
            if (pointer.dispatch == "base" || pointer.direct)
            {
                if (pointer.receiver.IsStatic)
                    throw new NSGetterRuntimeError("Base dispatch requires an instance receiver.");
                if (string.IsNullOrEmpty(pointer.memberId))
                    throw new NSGetterRuntimeError("Base dispatch requires an explicit memberId.");
                if (pointer.memberKey is not null)
                    throw new NSGetterRuntimeError("Base dispatch cannot contain memberKey.");
                return pointer.memberId;
            }
            if (pointer.receiver.IsStatic)
            {
                string targetMemberId = pointer.memberId
                    ?? pointer.receiver.memberId
                    ?? throw new NSGetterRuntimeError(
                        "Static Function call is missing its callable member id.");
                ValidateStaticCallableReceiver(
                    pointer.receiver,
                    targetMemberId,
                    "Function",
                    ctx);
                if (!string.IsNullOrEmpty(pointer.memberKey))
                {
                    throw new NSGetterRuntimeError(
                        "Static Function call must dispatch by memberId, not memberKey.");
                }
                return targetMemberId;
            }
            string? schemaKey = pointer.memberKey;
            if (string.IsNullOrEmpty(schemaKey)
                && !string.IsNullOrEmpty(pointer.memberId))
            {
                SchemaPlacement? placement = FindSchemaPlacementCached(
                    pointer.memberId!, ctx);
                if (placement is null)
                    return pointer.memberId!;
                schemaKey = placement.schemaKey;
            }
            if (string.IsNullOrEmpty(schemaKey))
            {
                throw new NSGetterRuntimeError(
                    "Function call is missing both memberId and memberKey.");
            }

            string? runtimeClassId = FindRowClassIdByReference(receiver, ctx);
            if (string.IsNullOrEmpty(runtimeClassId))
            {
                cacheable = false;
                if (!string.IsNullOrEmpty(pointer.memberId))
                {
                    return pointer.memberId!;
                }
                if (pointer.missingMemberFallback == "valueEquality")
                    return null;
                throw new NSGetterRuntimeError(
                    $"Cannot resolve interface Function member '{schemaKey}' because the receiver has no runtime class.");
            }

            dispatchClassId = runtimeClassId;
            (string, string) dispatchCacheKey = (runtimeClassId!, schemaKey!);
            if (ctx.callableDispatchCache.TryGetValue(
                    dispatchCacheKey, out string? cachedMemberId))
            {
                if (cachedMemberId is null)
                {
                    if (pointer.missingMemberFallback == "valueEquality")
                        return null;
                    throw new NSGetterRuntimeError(
                        $"Runtime class '{runtimeClassId}' does not implement Function member '{schemaKey}'.");
                }
                return cachedMemberId;
            }

            try
            {
                ctx.client.ResolveClassInheritanceChain(runtimeClassId!);
            }
            catch (CircularInheritanceError)
            {
                throw new NSGetterRuntimeError(
                    $"Cannot resolve Function member '{schemaKey}' because runtime class '{runtimeClassId}' has circular inheritance.");
            }
            if (ctx.client.ResolveInstanceSurfaceMember(runtimeClassId!, schemaKey!) is { } entry)
            {
                if (!TryResolveCallableKind(ctx.client, entry.memberId))
                {
                    throw new NSGetterRuntimeError(
                        $"Runtime class '{runtimeClassId}' member '{schemaKey}' is not a Function member.");
                }
                ctx.callableDispatchCache[dispatchCacheKey] = entry.memberId;
                return entry.memberId;
            }
            ctx.callableDispatchCache[dispatchCacheKey] = null;
            if (pointer.missingMemberFallback == "valueEquality")
                return null;
            throw new NSGetterRuntimeError(
                $"Runtime class '{runtimeClassId}' does not implement Function member '{schemaKey}'.");
        }

        internal static object? EvaluateMissingMemberFallback(
            CallFunctionPointer pointer,
            object? receiver,
            object?[] args, Context ctx)
        {
            if (pointer.missingMemberFallback != "valueEquality" || args.Length != 1)
            {
                throw new NSGetterRuntimeError(
                    "Function call has no runtime member and no valid missing-member fallback.");
            }
            return Box(JsEqual(receiver, args[0], ctx));
        }

        internal static void ValidateValueEqualitySignature(
            CallFunctionPointer pointer,
            string memberId,
            Context ctx)
        {
            if (pointer.missingMemberFallback != "valueEquality")
                return;
            TypeInfo? returnTypeInfo;
            int argumentCount;
            if (ctx.client.TryGetMember(memberId, out NSFunctionMember? nsFunction))
            {
                NeoResolvedNSFunction resolved = NeoNSFunctionRuntime.ResolveSignature(
                    ctx.client,
                    nsFunction!.id);
                returnTypeInfo = resolved.ReturnTypeInfo;
                argumentCount = resolved.ArgumentTypes.Length;
            }
            else if (ctx.client.TryResolveFunctionMember(
                         memberId,
                         out FunctionMember? function))
            {
                returnTypeInfo = function!.returnTypeInfo;
                argumentCount = function.argumentTypes.Length;
            }
            else
            {
                throw new NSGetterRuntimeError(
                    $"Generic Equals member '{memberId}' has no resolvable signature.");
            }
            if (argumentCount != 1)
            {
                throw new NSGetterRuntimeError(
                    $"Generic Equals member '{memberId}' must take exactly one argument; found {argumentCount}.");
            }
            if (returnTypeInfo.type != MemberKind.Bool)
            {
                throw new NSGetterRuntimeError(
                    $"Generic Equals member '{memberId}' must return bool.");
            }
        }

        internal static object? EvalCallReceiver(
            CallReceiver receiver,
            NeoScriptScope scope,
            Context ctx)
        {
            if (receiver is null)
            {
                throw new NSGetterRuntimeError("Callable pointer is missing its receiver.");
            }
            if (receiver.IsStatic)
                return null;
            if (receiver.IsInstance && receiver.pointer is { } target && TryReadOwnLocal(target, scope, ctx, out var own) && IsSettled(own, ctx))
                return own;
            if (!receiver.IsInstance || receiver.pointer is null)
            {
                throw new NSGetterRuntimeError(
                    $"Unsupported call receiver kind '{receiver.kind ?? "<missing>"}'.");
            }
            return EvalPointer(receiver.pointer, scope, ctx);
        }

        /// <summary>
        /// What the frame's own value slot holds for a local, as stored,
        /// when no held write waits to settle.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadOwnLocal(Pointer pointer, NeoScriptScope scope, Context ctx, out object? value)
        {
            if (pointer is VariablePointer variable
                && !ctx.client.HoldsScriptAliases
                && scope.TryReadOwnValue(variable, out value))
            {
                return true;
            }
            value = null;
            return false;
        }

        private static void ValidateStaticCallableReceiver(
            CallReceiver receiver,
            string targetMemberId,
            string callableKind,
            Context ctx)
        {
            ctx.client.TryGetMember(targetMemberId, out JsonMember? member);
            ValidateStaticCallableReceiver(receiver, targetMemberId, callableKind, member);
        }

        /// <param name="member">The member <paramref name="targetMemberId"/> names, if any.</param>
        private static void ValidateStaticCallableReceiver(
            CallReceiver receiver,
            string targetMemberId,
            string callableKind,
            JsonMember? member)
        {
            if (string.IsNullOrEmpty(receiver.memberId))
            {
                throw new NSGetterRuntimeError(
                    $"Static {callableKind} call receiver is missing its member id.");
            }
            if (!ReferenceEquals(receiver.memberId, targetMemberId) && receiver.memberId != targetMemberId)
            {
                throw new NSGetterRuntimeError(
                    $"Static {callableKind} call receiver '{receiver.memberId}' does not match target '{targetMemberId}'.");
            }
            if (member is null || (member.Modifier != NeoMemberModifierKind.Static && !NeoRandomContract.IsSharedNative(targetMemberId)))
            {
                throw new NSGetterRuntimeError(
                    $"Static {callableKind} target '{targetMemberId}' is missing or is not static.");
            }
        }

        private static bool EvalFunctionErrorCheck(
            FunctionErrorCheckPointer pointer,
            NeoScriptScope scope,
            Context ctx)
        {
            try
            {
                EvalFunctionCall(pointer.call, scope, ctx.WithErrorHandler(null));
                return pointer.mode == FunctionErrorCheckKind.DoesNotThrow;
            }
            catch (NeoDeferredFunctionRuntimeError)
            {
                throw;
            }
            catch (NeoFunctionCallSuspended)
            {
                throw;
            }
            catch (Exception error)
            {
                Exception failure = NormalizeError(error, ctx);
                if (!NeoScriptErrorClassification.IsAuthoredCatchable(failure))
                    throw failure;
                return pointer.mode == FunctionErrorCheckKind.Throws;
            }
        }

        private static bool TryResolveCallableKind(NeoClient client, string memberId)
        {
            var visited = new HashSet<string>();
            string? cursor = memberId;
            MemberKind? expectedType = null;
            while (!string.IsNullOrEmpty(cursor) && visited.Add(cursor))
            {
                if (!client.TryGetMember(cursor!, out JsonMember? member))
                    return false;
                expectedType ??= member.kind;
                if (member.kind != expectedType
                    || (member.kind != MemberKind.Function
                        && member.kind != MemberKind.NSFunction))
                {
                    return false;
                }
                if (member is FunctionMember or NSFunctionMember)
                    return true;
                cursor = member.extendsMemberId;
            }
            return false;
        }

        private static SchemaPlacement? FindSchemaPlacementCached(
            string memberId,
            Context ctx)
        {
            if (ctx.schemaPlacementCache.TryGetValue(
                    memberId, out SchemaPlacement? cached))
            {
                return cached;
            }
            SchemaPlacement? placement = ctx.client.FindSchemaPlacement(memberId);
            ctx.schemaPlacementCache[memberId] = placement;
            return placement;
        }

        /// <summary>
        /// A getter call site's schema placement. It reads only the schema, so
        /// it holds while the client's schema resolution does.
        /// </summary>
        internal sealed class PlacementSite
        {
            internal readonly object schemaResolution;
            internal readonly SchemaPlacement? placement;

            internal PlacementSite(object schemaResolution, SchemaPlacement? placement)
            {
                this.schemaResolution = schemaResolution;
                this.placement = placement;
            }
        }

        private static SchemaPlacement? FindSchemaPlacementCached(
            CallGetterPointer site,
            Context ctx)
        {
            // Immutable and published with one reference write, as call-site
            // targets are.
            PlacementSite? cached = site.placementSite;
            if (cached is not null
                && ReferenceEquals(cached.schemaResolution, ctx.client.SchemaResolution))
            {
                return cached.placement;
            }
            SchemaPlacement? placement = FindSchemaPlacementCached(site.memberId, ctx);
            site.placementSite = new PlacementSite(ctx.client.SchemaResolution, placement);
            ctx.client.RememberSchemaResolutionSite(site);
            return placement;
        }

        // ---------------------------------------------------------------
        // KeyOf — schema-key dispatch with runtime-classId override hook
        // ---------------------------------------------------------------

        private static object? EvalKeyOf(
            KeyOf keyOf,
            NeoScriptScope scope,
            Context ctx,
            bool optional,
            bool declaredMember)
        {
            object? receiver;
            // A component read consumes the vector here. Whole-vector reads
            // need the ordinary row alias so a subsequent component write persists.
            if (keyOf.pointer is KeyOfPointer { keyOf: { key: ValuePointer { primitiveResolved: true, primitive: "Position" }, pointer: VariablePointer source } } &&
                keyOf.key is ValuePointer { primitiveResolved: true, primitive: string axis } &&
                scope.ReadObject(source) is NeoScriptObject { privatePlacement.Position: { } position } fresh &&
                fresh.HasCurrentPlacement(ctx.client) &&
                fresh.tracker == ctx.allocationTracker && fresh.trackerGeneration == fresh.tracker.Generation &&
                axis is "x" or "y" or "z")
                return Box((double)(float)(axis == "x" ? position.x : axis == "y" ? position.y : position.z));
            if (TryReadOwnLocal(keyOf.pointer, scope, ctx, out receiver))
            {
                if (!declaredMember && receiver is NeoObjectRecord { reference: { classId: null } dictionary }
                    && ctx.client.PendingScriptWrites is { HasCollections: true } batch
                    && Answers(batch, dictionary.ownership, dictionary.valueId, PendingRead.Entry) is { } held)
                    return ReadPendingEntry(held, keyOf.key, scope, ctx);
                // A local's object in slots, with no held write to settle,
                // is the receiver the general path reads. No other value
                // there is an unread list: a list slot holds that.
                if (!IsSettled(receiver, ctx))
                    receiver = EvalPointer(keyOf.pointer, scope, ctx);
            }
            // A declared field has a class or interface receiver. Only
            // an index expression can read a pending collection directly.
            else if (!declaredMember && ctx.client.PendingScriptWrites is { HasCollections: true })
            {
                if (EvalPendingCollection(keyOf.pointer, PendingRead.Entry, scope, ctx, out receiver) is { } pending)
                    return ReadPendingEntry(pending, keyOf.key, scope, ctx);
            }
            else
            {
                if (UnreadLocalList(keyOf.pointer, scope, ctx) is { } unread
                    && TryReadUnreadListEntry(unread, keyOf.key, scope, ctx, out object? entry))
                    return entry;
                if (keyOf.pointer is ReferencePointer or KeyOfPointer
                    && (keyOf.key is ValuePointer { primitive: double or int } or ValuePointer { value.typeInfo.type: MemberKind.Int } or VariablePointer))
                {
                    if (ListOperand(keyOf.pointer, scope, ctx, out receiver) is { } backing)
                    {
                        if ((keyOf.key is VariablePointer variable && scope.TryReadNumber(variable, out double offset))
                            || (keyOf.key is ValuePointer literalKey && TryAsDouble(EvalPointer(literalKey, scope, ctx), out offset)))
                        {
                            var ids = NeoMemberList.ResolveEntryValueIds(ctx.client, backing.row, ctx.client.IsUnorderedList(backing.member));
                            string id = ids[ListPosition(ids.Count, offset)];
                            var member = ctx.client.TryResolveCollectionEntryMember(backing.member, backing.row);
                            return ResolveValueIfId(id, ctx, backing.ownership, member);
                        }
                        receiver = TrackAndUnwrap(backing.row, ctx, backing.ownership, backing.member);
                    }
                }
                else
                    receiver = EvalPointer(keyOf.pointer, scope, ctx);
            }
            return TryReadCurrentField(receiver, keyOf, ctx, out var stored)
                ? stored : OtherKey(receiver, keyOf, scope, ctx, optional, declaredMember);
        }

        // Read a previously resolved storage slot only while the record still
        // represents the current row in this context. No accessor dispatch.
        private static bool TryReadCurrentField(object? receiver, KeyOf keyOf, Context ctx, out object? stored)
        {
            stored = null;
            return receiver is NeoObjectRecord { reference: { } row } obj
                && keyOf.key is ValuePointer { primitiveResolved: true } literal
                && keyOf.resolvedMembers != null && ReferenceEquals(obj.referenceIndex, ctx.rowReverseIndex)
                && SameId(obj.valueId, row.valueId) && obj.valueOwnership == row.ownership
                // Check the source first so the unwrap cannot cache a stale row.
                && ReferenceEquals(obj.Source, ctx.client.ReadTrackedReference(row.valueId, ref row.node, row.ownership))
                // A current record can lack a node memo on its first read or after a refresh.
                && ReferenceEquals(obj, UnwrapTrackedRow(obj.Source, ctx, row.ownership, row.member, row.node))
                && TryReadStoredField(obj, row, obj.Source, keyOf, literal.primitive, ctx, out stored);
        }

        private static object? OtherKey(object? receiver, KeyOf keyOf, NeoScriptScope scope, Context ctx, bool optional, bool declaredMember)
        {
            object? unused = null;
            return EvalKeyOfReceiver(
                receiver,
                keyOf,
                scope,
                ctx,
                optional,
                ref unused,
                reportReceiver: false,
                declaredMember: declaredMember);
        }

        /// <summary>
        /// Reads <paramref name="pointer"/> off a receiver the caller already
        /// evaluated, so a write that inspected the receiver first does not
        /// evaluate it a second time.
        /// </summary>
        internal static object? EvaluateKeyOf(
            KeyOfPointer pointer,
            object? receiver,
            NeoScriptScope scope,
            Context ctx,
            bool missingAsNull = false)
        {
            object? unused = null;
            return EvalKeyOfReceiver(
                receiver,
                pointer.keyOf,
                scope,
                ctx,
                pointer.optional == true,
                ref unused,
                reportReceiver: false, missingAsNull: missingAsNull,
                declaredMember: pointer.memberId is not null);
        }

        /// <param name="reportedReceiver">
        /// Receives the evaluated receiver when
        /// <paramref name="reportReceiver"/> is set (P62 §3.3). An action
        /// call needs the row it read the action off, and this is the only
        /// way to get it without evaluating the receiver subexpression a
        /// second time. Reported after unwrapping, so the caller sees the
        /// same row the key access dispatched against.
        /// </param>
        private static object? EvalKeyOfReceiver(
            object? receiver,
            KeyOf keyOf,
            NeoScriptScope scope,
            Context ctx,
            bool optional,
            ref object? reportedReceiver,
            bool reportReceiver,
            bool missingAsNull = false,
            bool declaredMember = false)
        {
            if (optional && receiver is null)
                return null;
            // A record this context unwrapped reads its row here rather than
            // in UnwrapGeneratedValue, so dispatch on a constant key takes
            // the receiver's Class from that row instead of reading it again.
            // The sealed receivers are tested first: each is one compare,
            // where an array test is a call.
            MemberValue? receiverRow = null;
            var constantKey = keyOf.key as ValuePointer;
            if (receiver is NeoObjectRecord unwrappedRecord)
            {
                if (unwrappedRecord.reference is { } unwrappedRef
                    && ReferenceEquals(unwrappedRecord.referenceIndex, ctx.rowReverseIndex)
                    && SameId(unwrappedRef.valueId, unwrappedRecord.valueId)
                    && unwrappedRef.ownership == unwrappedRecord.valueOwnership)
                {
                    receiverRow = ctx.client.ReadTrackedReference(unwrappedRef.valueId, ref unwrappedRef.node, unwrappedRef.ownership);
                    if (receiverRow is not null)
                    {
                        receiver = UnwrapTrackedRow(receiverRow, ctx, unwrappedRef.ownership, unwrappedRef.member, unwrappedRef.node);
                        if (!ReferenceEquals(receiver, unwrappedRecord) || constantKey is null)
                        {
                            receiverRow = null;
                        }
                        else if (TryReadStoredField(unwrappedRecord, unwrappedRef, receiverRow, keyOf, constantKey.primitive, ctx, out object? stored))
                        {
                            if (reportReceiver)
                                reportedReceiver = receiver;
                            return stored;
                        }
                    }
                }
                else
                {
                    receiver = UnwrapGeneratedValue(receiver, ctx);
                }
            }
            else if (receiver is NeoScriptObject local)
            {
                if (local.attachedId is not null)
                {
                    receiver = ForwardDetached(local, ctx);
                }
                else if (constantKey is { primitiveResolved: true }
                    && FindDetachedSlotSite(keyOf.detachedSlots, local.plan, constantKey.primitive) is { } slotSite
                    && TryReadDetachedSite(local, slotSite, ctx, out object? slotValue))
                {
                    if (reportReceiver)
                        reportedReceiver = receiver;
                    return slotValue;
                }
            }
            else
            {
                // A list unwraps to itself.
                if (AsList(receiver) is { } list)
                {
                    if (reportReceiver)
                        reportedReceiver = receiver;
                    return ReadListEntry(list, keyOf.key, scope, ctx);
                }
                if (receiver is CollectionView view)
                {
                    return EvalKeyOfReceiver(
                        view.Source(ctx), keyOf, scope, ctx, optional, ref reportedReceiver, reportReceiver, missingAsNull, declaredMember);
                }
                if (receiver is NeoPlacementOutcome outcome)
                {
                    return EvalPointer(keyOf.key, scope, ctx) switch
                    {
                        "Ok" => Box(outcome.Ok),
                        "ErrorCode" => outcome.ErrorCode,
                        "Message" => outcome.Message,
                        _ => throw new NSGetterRuntimeError("Unknown placement result field.")
                    };
                }
                if (receiver is RuntimePair pair)
                {
                    return EvalPointer(keyOf.key, scope, ctx) switch
                    {
                        "Key" => pair.Key,
                        "Value" => pair.Value,
                        _ => throw new NSGetterRuntimeError("Unknown KeyValuePair member.")
                    };
                }
                if (receiver is NeoSequences.IHostCollection host)
                    return host.Invoke("GetItem", new[] { EvalPointer(keyOf.key, scope, ctx) }, ctx);
                receiver = UnwrapGeneratedValue(receiver, ctx);
            }
            if (reportReceiver)
                reportedReceiver = receiver;
            var storedReceiver = receiver as NeoObjectRecord;
            if (storedReceiver is null && AsList(receiver) is { } arr)
                return ReadListEntry(arr, keyOf.key, scope, ctx);
            object? key = constantKey is { primitiveResolved: true }
                ? constantKey.primitive
                : EvalPointer(keyOf.key, scope, ctx);
            if (constantKey is null && receiver is NeoObjectRecord { detachedTo: { } released })
            {
                receiver = RuntimeCollection(released, ctx);
                receiverRow = null;
                storedReceiver = receiver as NeoObjectRecord;
                if (reportReceiver)
                    reportedReceiver = receiver;
            }
            if (receiver is null)
            {
                throw new NSGetterRuntimeError(
                    $"Cannot read property '{key}' of null", NeoErrorContract.NeoNullReferenceError);
            }

            string k = key as string ?? key?.ToString() ?? "null";
            if (storedReceiver is null)
            {
                if (receiver is NeoGeneratedClassValue { valueId: null } defaultView
                    && defaultView.BackingNode.TryGet<NeoMember>(k, out var defaultMember))
                {
                    if (defaultMember.member is NSPropertyMember { getter: not null } defaultGetter)
                        return DispatchNSGetterById(defaultMember.member.id, defaultView, ctx, defaultGetter, null);
                    if (defaultMember.value is { } defaultRow)
                        return UnwrapRow(defaultRow, ctx);
                    return null;
                }
                if (receiver is NeoScriptObject detached)
                {
                    if (TryReadDetachedMember(detached, k, ctx, out object? detachedValue, keyOf))
                        return detachedValue;
                    receiver = ForwardDetached(detached, ctx);
                }
            }
            // Components and channels are the only single-character keys
            // a vector or colour answers.
            if (k.Length == 1)
            {
                char single = k[0];
                if (single is 'x' or 'y' or 'z')
                {
                    if (TryReadVectorComponent(receiver, k, out double component))
                    {
                        return Box(component);
                    }
                }
                // P42 §3. Colour channels read exactly like vector components.
                // Before P42 a `ColorMemberValue` unwrapped to a bare
                // `NeoColorValue`, which is neither a vector nor an
                // `IDictionary`, so `Tint.a` fell through to the "cannot index
                // into" throw below while the TS evaluator read it happily.
                // A stored record is a colour only with exactly four entries.
                else if (single is 'r' or 'g' or 'b' or 'a'
                    && receiver is not NeoObjectRecord { Count: not 4 }
                    && TryReadColorComponent(receiver, k, out float channel))
                {
                    return Box(channel);
                }
            }
            // Tested by length first: a member key rarely has two characters.
            // A declared member named Id hides the row id.
            if (k.Length == 2 && k == "Id" && !declaredMember)
            {
                if (receiver is INeoValueReference reference
                    && !string.IsNullOrEmpty(reference.valueId))
                {
                    return reference.valueId;
                }
                if (FindRowReference(receiver, ctx) is { } row
                    && ClassIdOfRowReference(row, ctx) is not null)
                    return row.valueId;
            }

            // Dict / Class record: receiver is Dictionary<string, ...>.
            if (AsObjectRecord(receiver) is { } record)
            {
                // A Dictionary record this read just unwrapped, with no held
                // write for a row lookup to commit, finds its own reference at
                // each lookup below, and schema dispatch finds no Class there.
                RowReference? storedDictionary = receiverRow is not null
                    && receiver is NeoObjectRecord { reference: { classId: null, member: DictionaryMember } heldReference } heldRecord
                    && ReferenceEquals(heldRecord.referenceIndex, ctx.rowReverseIndex)
                    && string.IsNullOrEmpty(receiverRow.classId)
                    && !ctx.client.HoldsScriptAliases
                        ? heldReference
                        : null;
                // A deconstructed value already has the stored key. An explicit
                // dictionary index, even inside the same loop, still resolves equality.
                if ((storedDictionary ?? FindRowReference(receiver, ctx)) is { } dictionaryReference
                    && dictionaryReference.CollectionMember(ctx.client) is DictionaryMember declaration
                    && (!keyOf.storedKey || declaration.keyMemberId is not null)
                    && ctx.client.ReadValue(dictionaryReference.ownership, dictionaryReference.valueId, ref dictionaryReference.node) is ObjectMemberValue dictionaryRow)
                {
                    // A key can call native code outside this context. Its
                    // dictionary view may still point at the previous row.
                    if (storedReceiver is not null && !ReferenceEquals(storedReceiver.Source, dictionaryRow))
                        storedReceiver.Refresh(dictionaryRow);
                    if (dictionaryRow.comparer is not null || declaration.keyMemberId is not null)
                    {
                        string? matched = StoredDictionaryKey(dictionaryRow, dictionaryReference.ownership, key, ctx, out _, declaration);
                        if (matched is null && declaration.keyMemberId is not null)
                        {
                            if (missingAsNull)
                                return null;
                            throw NeoCollectionErrors.KeyNotFound(PayloadText(key, DictionaryKeyType(declaration, ctx.client, dictionaryRow), ctx));
                        }
                        k = matched ?? k;
                        // A scripted comparer may have run.
                        storedDictionary = null;
                    }
                }
                if (storedDictionary is null)
                {
                    // Schema-dispatch if the receiver is a tracked Class row.
                    object? dispatched = DispatchSchemaMember(
                        receiver,
                        k,
                        ctx,
                        keyOf,
                        receiverRow);
                    if (Dispatched(dispatched))
                        return dispatched;
                }
                object? at;
                bool found = record is RuntimeDictionary runtime
                    ? keyOf.storedKey && !runtime.HasValueKeys
                        ? runtime.TryGetStoredValue(k, out at)
                        : runtime.TryGetKeyValue(key, out at)
                    : record.TryGetValue(k, out at);
                if (found)
                {
                    // A primitive is its own value: only a value id
                    // resolves through the record's row.
                    if (at is not string entryId)
                        return ReadNestedCollectionAlias(at, ctx);
                    if (storedDictionary is not null)
                    {
                        // The row keeps the entry's node, so a repeat read of
                        // the key looks no id up.
                        NeoValueNode? entryNode = storedDictionary.KeyedEntryNode(entryId);
                        object? entry = ResolveValueIfId(
                            entryId,
                            ctx,
                            RowOwnership(storedDictionary, receiver),
                            CollectionEntryMember(storedDictionary, receiver, ctx),
                            ref entryNode);
                        storedDictionary.RememberKeyedEntryNode(entryId, entryNode);
                        return entry;
                    }
                    RowReference? recordRef = FindRowReference(receiver, ctx);
                    if (recordRef is null && HoldsValues(receiver))
                        return at;
                    return ResolveValueIfId(
                        at,
                        ctx,
                        RowOwnership(recordRef, receiver),
                        CollectionEntryMember(recordRef, receiver, ctx));
                }
                if (missingAsNull)
                    return null;
                if (record is RuntimeDictionary { HasValueKeys: true } typed)
                    throw NeoCollectionErrors.KeyNotFound(typed.Equality.KeyText(key));
                if (!declaredMember && FindRowClassIdByReference(receiver, ctx, receiverRow) is null)
                    throw KeyNotFound((HeldCollectionType(record, ctx) as CollectionTypeInfo)?.keyEnumId, k, ctx);
                throw new NSGetterRuntimeError($"Missing key '{k}' on object", NeoErrorContract.NeoKeyNotFoundError);
            }

            throw new NSGetterRuntimeError(
                $"Cannot index into {ReceiverTypeName(receiver)} with key '{key}'");
        }

        // List indexing: numeric keys are positional; String keys are
        // exact stable value ids (including numeric-looking strings).
        private static object? ReadListEntry(object?[] list, Pointer keyPointer, NeoScriptScope scope, Context ctx)
        {
            if (ctx.client.CommitRemovedScriptAlias(list, ctx)
                && RuntimeCollection(list, ctx) is object?[] current)
                return ReadListEntry(current, keyPointer, scope, ctx);
            // A primitive entry is its own value: only a value id
            // resolves through the list's row.
            object? entry = RawListEntry(ref list, keyPointer, scope, ctx, out int index);
            if (entry is not string)
                return ReadNestedCollectionAlias(entry, ctx);
            if (FindRowReference(list, ctx) is { } listRef)
                return ReadListEntry(list, listRef, index, entry, ctx);
            return HoldsValues(list) ? entry : ResolveValueIfId(entry, ctx, null, CollectionEntryMember(null, list, ctx));
        }

        private static object? ReadListEntry(object?[] list, RowReference listRef, int index, object entry, Context ctx)
        {
            NeoValueNode? node = listRef.EntryNode(index, entry);
            object? value = ResolveValueIfId(entry, ctx, listRef.ownership, CollectionEntryMember(listRef, list, ctx), ref node);
            listRef.RememberEntryNode(index, list.Length, entry, node);
            return value;
        }

        /// <summary>
        /// The list a slot local holds when no read has taken it, or null.
        /// Its snapshot would be a fresh array that aliases no row or
        /// detached slot and resolves to itself, so a read can answer from
        /// the list without taking one.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static LocalList? UnreadLocalList(Pointer pointer, NeoScriptScope scope, Context ctx)
        {
            // The usual local, a value in the frame's own slot, is no list
            // without the call that would walk the chain.
            if (pointer is not VariablePointer variable || scope.HoldsOwnNonList(variable))
                return null;
            return UnreadLocalListOf(variable, scope, ctx);
        }

        private static LocalList? UnreadLocalListOf(VariablePointer variable, NeoScriptScope scope, Context ctx)
        {
            if (ctx.client.HoldsScriptAliases || scope.MaterializesRoot)
                return null;
            if (scope.ReadLocalList(variable) is not { Read: false } list)
                return null;
            if (list.IdentityOrigin is not { } origin)
                return list;
            // A linked snapshot reads as its identity: the same list only
            // while this one still grows it and no row of this index backs it.
            return runtimeLists.Find(origin) is { } identity
                && ReferenceEquals(identity.growing, list)
                && (identity.reference is null || !ReferenceEquals(identity.referenceIndex, ctx.rowReverseIndex))
                ? list
                : null;
        }

        /// <summary>
        /// <see cref="ReadListEntry"/> on an unread local list, for a key that
        /// reads a number without running code. False, having changed
        /// nothing, when the general read must decide.
        /// </summary>
        private static bool TryReadUnreadListEntry(LocalList list, Pointer keyPointer, NeoScriptScope scope, Context ctx, out object? entry)
        {
            double position;
            if (keyPointer is VariablePointer indexVariable)
            {
                if (!scope.TryReadNumber(indexVariable, out position))
                {
                    entry = null;
                    return false;
                }
            }
            else if (keyPointer is ValuePointer literalKey && ResolvedNumberLiteral(literalKey, ctx) is double literal)
                position = literal;
            else
            {
                entry = null;
                return false;
            }
            entry = list.EntryAt(ListPosition(list.Count, position));
            if (entry is not string)
            {
                entry = ReadNestedCollectionAlias(entry, ctx);
                return true;
            }
            // A value id resolves through the snapshot's entry member.
            return list.HoldsValues;
        }

        /// <summary>
        /// A literal's converted primitive, converting an Int or Float
        /// number as its first evaluation would. Otherwise null until that
        /// evaluation. Without this, a first read through a literal key
        /// would take the general path, which marks the list read for good.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object? ResolvedNumberLiteral(ValuePointer literal, Context ctx)
        {
            if (literal.primitiveResolved)
                return literal.primitive;
            if (literal.value.typeInfo.type is MemberKind.Int or MemberKind.Float
                && literal.value.value is JValue { Type: JTokenType.Integer or JTokenType.Float })
            {
                return EvalValueLiteral(literal, ctx);
            }
            return null;
        }

        /// <summary>Whether evaluating <paramref name="pointer"/> can run code that changes a collection.</summary>
        internal static bool RunsCode(Pointer pointer)
        {
            if (pointer is ValuePointer or VariablePointer)
                return false;
            return pointer is not OperationPointer { operation: ArithmeticOperation operation } || RunsCode(operation.arithmetic.pointers);
        }

        internal static bool RunsCode(Pointer[] pointers)
        {
            foreach (Pointer pointer in pointers)
                if (RunsCode(pointer))
                    return true;
            return false;
        }

        // A selection mutation needs the row id before the read resolves the selection.
        internal static object? RawListEntry(object?[] list, Pointer keyPointer, NeoScriptScope scope, Context ctx) =>
            RawListEntry(ref list, keyPointer, scope, ctx, out _);

        private static object? RawListEntry(ref object?[] list, Pointer keyPointer, NeoScriptScope scope, Context ctx, out int idx)
        {
            // A number variable indexes without boxing its value.
            if (keyPointer is VariablePointer indexVariable && scope.TryReadNumber(indexVariable, out double position))
            {
                idx = ListPosition(list.Length, position);
            }
            else
            {
                var key = EvalPointer(keyPointer, scope, ctx);
                // Evaluate the key once. Its code can change the size or order
                // of this list, or move it to another slot.
                if (RunsCode(keyPointer) && CurrentList(list, ctx) is object?[] current)
                    list = ReadNestedCollectionAlias(current, ctx) as object?[] ?? current;
                if (key is string valueId)
                {
                    Dictionary<string, int> identity = ListIdentityIndexes.GetValue(
                        list,
                        entries => BuildListIdentityIndex((object?[])entries));
                    if (!identity.TryGetValue(valueId, out idx))
                    {
                        throw new NSGetterRuntimeError(
                            $"Value id '{valueId}' is not a member of this List");
                    }
                }
                else if (TryAsDouble(key, out position))
                {
                    idx = ListPosition(list.Length, position);
                }
                else
                {
                    throw new NSGetterRuntimeError($"List index must be an integer; got '{key}'", NeoErrorContract.NeoIndexOutOfRangeError);
                }
            }
            return list[idx];
        }

        // A collection held in a local container follows its owner just as
        // a variable alias does, even when a write replaces the owner's array.
        private static object? ReadNestedCollectionAlias(object? value, Context ctx)
        {
            // An exact type is one compare, where an array test is a call.
            if (value is null or double or string or bool or NeoObjectRecord)
                return value;
            if (value is object?[] array)
            {
                if (ctx.CollectionRowReference(array) is { member: ListMember or LookupMember } row
                    && ctx.client.ReadValue(row.ownership, row.valueId, ref row.node) is ArrayMemberValue { value: not null } current)
                    return TrackAndUnwrap(current, ctx, row.ownership, row.member, row.node);
                // A detached field owns the live slot even when capturing
                // the list also registered its original array as a local.
                if (ctx.ArrayDetachedOrigin(array) is { } origin)
                    return ReadDetachedCollectionAlias(origin, ctx);
                return runtimeLists.Find(array) is { reference: null } local ? local.Snapshot() : array;
            }
            if (value is IDictionary<string, object?> and not NeoScriptObject
                && FindRowReference(value, ctx) is { member: DictionaryMember } dictionary
                && ctx.client.ReadValue(dictionary.ownership, dictionary.valueId, ref dictionary.node) is ObjectMemberValue { value: not null } record)
                return TrackAndUnwrap(record, ctx, dictionary.ownership, dictionary.member, dictionary.node);
            return value;
        }

        /// <summary>What a read of a pending collection asks, which decides the collections it can answer.</summary>
        internal enum PendingRead
        {
            /// <summary>The entry count: a List, Dictionary or multi-select Lookup.</summary>
            Count,
            /// <summary>One entry by position, id or key: a List or Dictionary.</summary>
            Entry,
            /// <summary>Whether an entry has a given id or Set key: a List, Set or multi-select Lookup.</summary>
            Membership,
            /// <summary>The collection a mutation changes: any pending collection.</summary>
            Target,
        }

        /// <summary>
        /// The held write batch's pending collection <paramref name="pointer"/>
        /// names, found without reading it, when it can answer
        /// <paramref name="read"/> (see <see cref="Answers"/>); otherwise
        /// null, with <paramref name="value"/> the pointer's value. A read commits a
        /// pending collection, whose row costs its length to store, so N
        /// reads among N mutations would cost N².
        /// </summary>
        internal static NeoWriteBatch.PendingCollection? EvalPendingCollection(
            Pointer pointer,
            PendingRead read,
            NeoScriptScope scope,
            Context ctx,
            out object? value) =>
            FindPending(pointer, read, scope, ctx, evaluate: true, out value, out _, out _);

        /// <summary>
        /// The receiver of an index assignment. A pending collection's cached
        /// view names its row as well as a fresh read would, and doesn't
        /// commit the held batch.
        /// </summary>
        internal static object? EvalEntryReceiver(Pointer pointer, NeoScriptScope scope, Context ctx)
        {
            if (EvalPendingCollection(pointer, PendingRead.Entry, scope, ctx, out object? value) is not { } pending)
                return value;
            return PendingView(pending, pending.CollectionMember, ctx)
                ?? ResolveValueIfId(pending.Row.id, ctx, pending.Ownership, pending.CollectionMember);
        }

        private static object? PendingView(NeoWriteBatch.PendingCollection pending, Member? member, Context ctx) =>
            ctx.rowUnwrapCache.TryGetValue(RowCacheRowKey(pending.Ownership, pending.Row.id), out var views)
            && views.TryGet(member?.id, out object? view)
                ? view
                : null;

        /// <summary>
        /// The pending collection a mutation of <paramref name="pointer"/>
        /// targets, found without reading it. Otherwise null, with
        /// <paramref name="receiver"/> the key's receiver, and, when the
        /// target is an entry of a pending collection, <paramref name="owner"/>
        /// its store and row id, and <paramref name="entry"/> the entry.
        /// </summary>
        internal static NeoWriteBatch.PendingCollection? FindPendingTarget(
            Pointer pointer,
            NeoScriptScope scope,
            Context ctx,
            out object? receiver,
            out (NeoValueOwnership Ownership, string? EntryId)? owner,
            out object? entry) =>
            FindPending(pointer, PendingRead.Target, scope, ctx, evaluate: false, out entry, out receiver, out owner);

        /// <summary>The pending collection at root reference <paramref name="valueId"/>.</summary>
        internal static NeoWriteBatch.PendingCollection? PendingReference(NeoWriteBatch batch, string valueId, Context ctx) =>
            batch.HasCollection(valueId) ? batch.Collection(ResolveOwnershipForValueId(ctx, valueId), valueId) : null;

        /// <param name="evaluate">Whether a miss evaluates the pointer's value; an entry of a pending collection always does.</param>
        private static NeoWriteBatch.PendingCollection? FindPending(
            Pointer pointer,
            PendingRead read,
            NeoScriptScope scope,
            Context ctx,
            bool evaluate,
            out object? value,
            out object? receiver,
            out (NeoValueOwnership Ownership, string? EntryId)? owner)
        {
            NeoWriteBatch batch = ctx.client.PendingScriptWrites!;
            receiver = null;
            owner = null;
            if (pointer is KeyOfPointer keyOf)
            {
                // The receiver resolves the same way, so an entry of a pending
                // collection reads through its pending row.
                if (keyOf.memberId != null)
                    receiver = EvalPointer(keyOf.keyOf.pointer, scope, ctx);
                else if (FindPending(keyOf.keyOf.pointer, PendingRead.Entry, scope, ctx, evaluate: true, out receiver, out _, out _) is { } outer)
                {
                    string? entryId = PendingEntryId(outer, keyOf.keyOf.key, scope, ctx);
                    owner = (outer.Ownership, entryId);
                    // Evaluating the key can call a function that commits the held batch.
                    if (entryId is not null && ctx.client.PendingScriptWrites is { } current
                        && Answers(current, outer.Ownership, entryId, read) is { } nested)
                    {
                        value = null;
                        return nested;
                    }
                    value = entryId is null ? outer.Row.id : ResolvePendingEntry(outer, entryId, ctx);
                    return null;
                }
                // Evaluating the receiver can call a function that commits the held batch.
                if (ctx.client.PendingScriptWrites is not { } live)
                {
                    value = evaluate ? EvaluateKeyOf(keyOf, receiver, scope, ctx) : null;
                    return null;
                }
                batch = live;
                if (keyOf.keyOf.key is ValuePointer
                    && EvalPointer(keyOf.keyOf.key, scope, ctx) is string key
                    && PendingMember(batch, receiver, keyOf.keyOf, key, ctx, read) is { } member)
                {
                    value = null;
                    return member;
                }
                // An entry of a stored list can be pending when the list isn't.
                if (AsList(receiver) is { } list && !ctx.client.CommitRemovedScriptAlias(list, ctx)
                    && ctx.CollectionRowReference(list) is { } listRef)
                {
                    object? raw = RawListEntry(ref list, keyOf.keyOf.key, scope, ctx, out int index);
                    if (raw is not string id)
                    {
                        value = ReadNestedCollectionAlias(raw, ctx);
                        return null;
                    }
                    if (RunsCode(keyOf.keyOf.key))
                    {
                        // The index has already run. Follow the original list,
                        // even if its field now points to a different one.
                        if (ctx.CollectionRowReference(list) is not { } current)
                        {
                            value = HoldsValues(list) ? raw : ResolveValueIfId(raw, ctx, null, CollectionEntryMember(null, list, ctx));
                            return null;
                        }
                        listRef = current;
                    }
                    owner = (listRef.ownership, id);
                    if (ctx.client.PendingScriptWrites is { } held && Answers(held, listRef.ownership, id, read) is { } entry)
                    {
                        value = null;
                        return entry;
                    }
                    value = ReadListEntry(list, listRef, index, id, ctx);
                    return null;
                }
                value = evaluate ? EvaluateKeyOf(keyOf, receiver, scope, ctx) : null;
                // A local collection's entry can view a pending dictionary, as a variable can.
                if (value is NeoObjectRecord { reference: { classId: null } dictionary }
                    && ctx.client.PendingScriptWrites is { } writes
                    && Answers(writes, dictionary.ownership, dictionary.valueId, read) is { } viewed)
                {
                    value = null;
                    return viewed;
                }
                return null;
            }
            if (pointer is ReferencePointer reference
                && PendingReference(batch, reference.valueId, ctx) is { } referenced
                && Answers(batch, referenced, read))
            {
                value = null;
                return referenced;
            }
            if (pointer is StaticMemberPointer staticMember
                && ResolveStaticBinding(staticMember.memberId, staticMember.staticConstruction, ctx) is { ValueId: { } staticValueId } staticBinding
                && batch.Collection(staticBinding.Ownership, staticValueId) is { } bound
                && Answers(batch, bound, read, staticBinding.Member))
            {
                value = null;
                return bound;
            }
            if (pointer is FunctionPointer { function: TupleElementFunction tupleElement })
            {
                object? raw = EvalTupleElement(tupleElement.info, scope, ctx, refreshCollection: false);
                // Evaluating the tuple can call a function that commits the
                // held batch, and so does an element that batch removed.
                if (raw is not null && ctx.client.CommitRemovedScriptAlias(raw, ctx)
                    || ctx.client.PendingScriptWrites is not { } live)
                {
                    value = evaluate ? RuntimeCollection(ReadNestedCollectionAlias(raw, ctx), ctx) : raw;
                    return null;
                }
                batch = live;
                if (batch.PendingAttachment(raw, ctx) is { } inserted && Answers(batch, inserted, read))
                {
                    value = null;
                    return inserted;
                }
                RowReference? alias = PendingCollectionAlias(raw, ctx);
                if (alias is not null && Answers(batch, alias.ownership, alias.valueId, read) is { } pending)
                {
                    value = null;
                    return pending;
                }
                value = evaluate ? RuntimeCollection(ReadNestedCollectionAlias(raw, ctx), ctx) : raw;
                return null;
            }
            if (pointer is VariablePointer variable)
            {
                RowReference? alias = null;
                object? raw = scope.ReadVariable(variable, ctx.rowReverseIndex, out bool found, out bool remembered, ref alias);
                if (raw is NeoObjectRecord { detachedTo: { } local })
                    raw = local;
                if (found && raw is not null && ctx.client.CommitRemovedScriptAlias(raw, ctx))
                {
                    value = evaluate ? EvalPointer(pointer, scope, ctx) : null;
                    return null;
                }
                if (found && batch.PendingAttachment(raw, ctx) is { } inserted && Answers(batch, inserted, read))
                {
                    value = null;
                    return inserted;
                }
                RowReference? aliasReference = !found ? null
                    : remembered && raw is object?[]? alias : PendingCollectionAlias(raw, ctx);
                if (aliasReference is not null && Answers(batch, aliasReference.ownership, aliasReference.valueId, read) is { } aliased)
                {
                    value = null;
                    return aliased;
                }
                // Only a list alias or a detached object reads anything more.
                if (found && raw is not object?[] && raw is not NeoScriptObject)
                {
                    value = raw;
                    return null;
                }
            }
            value = evaluate ? EvalPointer(pointer, scope, ctx) : null;
            return null;
        }

        // Probing a held write must not attach an unrelated local object
        // just to discover that it has no collection row.
        private static RowReference? PendingCollectionAlias(object? value, Context ctx) =>
            value switch
            {
                NeoScriptObject or NeoObjectRecord { reference.classId: not null } => null,
                object?[] entries => ctx.CollectionRowReference(entries),
                _ => FindRowReference(value, ctx),
            };

        /// <summary>
        /// Find a pending collection by field id without reading the collection
        /// row, which would publish it before the caller can use the edit.
        /// </summary>
        private static NeoWriteBatch.PendingCollection? PendingMember(
            NeoWriteBatch batch, object? receiver, KeyOf site, string key, Context ctx, PendingRead read)
        {
            if (receiver is NeoScriptObject { attachedId: null })
                return null;
            RowReference? reference = FindRowReference(receiver, ctx);
            string? receiverId = reference?.valueId ?? (receiver as INeoValueReference)?.valueId;
            if (string.IsNullOrEmpty(receiverId))
                return null;
            var ownership = reference?.ownership ?? ResolveOwnershipForValueId(ctx, receiverId!);
            if (!ctx.client.TryGetOverlaidValue(ownership, receiverId!, out MemberValue? receiverRow)
                || receiverRow is not ObjectMemberValue row)
                return null;
            string? id = row.StoredFieldId(key, expand: false);
            if (id == null && row.classId != null)
                ctx.client.TryGetVirtualClassChildValueId(receiverId!, key, out id);
            if (id == null || !batch.MayContainCollection(id))
                return null;
            if (batch.Collection(ownership, id) is { } pending)
                return Answers(batch, pending, read) ? pending : null;
            // The writer can route a declared field to another store. A
            // freshly constructed Session child would already have matched
            // above, so this miss needs only the declared ownership.
            if (row.classId is not { Length: > 0 } classId
                || !TryResolveSurfaceMember(site, reference, classId, key, ctx, out var member, out _))
                return null;
            // Generic substitution preserves the declared storage.
            var declared = ctx.client.ChildOwnership(member, ownership);
            return declared == ownership ? null : Answers(batch, declared, id, read);
        }

        /// <summary>The pending collection at <paramref name="id"/> when it answers <paramref name="read"/>.</summary>
        private static NeoWriteBatch.PendingCollection? Answers(NeoWriteBatch batch, NeoValueOwnership ownership, string id, PendingRead read) =>
            batch.Collection(ownership, id) is { } pending && Answers(batch, pending, read) ? pending : null;

        /// <param name="member">The collection's member, when the read knows it: a static's row has no parent to infer it from.</param>
        private static bool Answers(
            NeoWriteBatch batch, NeoWriteBatch.PendingCollection pending, PendingRead read, Member? member = null)
        {
            // A dictionary target needs no member.
            if (read == PendingRead.Target && pending is not NeoWriteBatch.PendingList)
                return true;
            batch.ResolveMembers(pending, member);
            // Its entries name the list, so the pending row doesn't hold them.
            if (pending.CollectionMember is ListMember list && batch.Plan.Client.IsUnorderedList(list))
                return false;
            if (read == PendingRead.Target)
                return true;
            return pending.CollectionMember switch
            {
                SetMember => true,
                ListMember => read != PendingRead.Membership || pending.EntryMember is ClassMember,
                DictionaryMember => read != PendingRead.Membership,
                LookupMember { Selection: NeoMemberSelectionKind.Multi } => read != PendingRead.Entry,
                _ => false,
            };
        }

        /// <summary>A pending List or Dictionary's entry, as <see cref="ReadListEntry"/> and a key read find it.</summary>
        private static object? ReadPendingEntry(
            NeoWriteBatch.PendingCollection pending,
            Pointer keyPointer,
            NeoScriptScope scope,
            Context ctx)
        {
            string? entryId = PendingEntryId(pending, keyPointer, scope, ctx);
            return entryId is null ? pending.Row.id : ResolvePendingEntry(pending, entryId, ctx);
        }

        /// <summary>The id of a pending List or Dictionary entry.</summary>
        private static string? PendingEntryId(
            NeoWriteBatch.PendingCollection pending,
            Pointer keyPointer,
            NeoScriptScope scope,
            Context ctx)
        {
            if (pending is NeoWriteBatch.PendingList indexed
                && keyPointer is VariablePointer indexVariable && scope.TryReadNumber(indexVariable, out double position))
                return indexed[ListPosition(indexed.Count, position)];
            NeoWriteBatch batch = ctx.client.PendingScriptWrites!;
            Member? member = pending.CollectionMember;
            var key = EvalPointer(keyPointer, scope, ctx);
            // Evaluating the key can call a function that commits the held
            // batch, so the entry is the collection's current one.
            if (!ReferenceEquals(batch, ctx.client.PendingScriptWrites))
            {
                if (ctx.client.PendingScriptWrites?.Collection(pending.Ownership, pending.Row.id) is { } current)
                    pending = current;
                else if (!ctx.client.TryGetValue(pending.Ownership, pending.Row.id, out MemberValue? row))
                    throw new NSGetterRuntimeError($"Collection '{pending.Row.id}' has no row.");
                else if (row is ArrayMemberValue array)
                    pending = new NeoWriteBatch.PendingList(array, pending.Ownership, null);
                else
                    return ObjectEntryId(row, key, member, pending.Ownership, ctx);
            }
            return pending is NeoWriteBatch.PendingList list ? PendingListEntry(list, key) : ObjectEntryId(pending.Row, key, member, pending.Ownership, ctx);
        }

        private static string ObjectEntryId(MemberValue row, object? key, Member? member, NeoValueOwnership ownership, Context ctx)
        {
            var dictionary = (ObjectMemberValue)row;
            string? slot = StoredDictionaryKey(dictionary, ownership, key, ctx, out _, member as DictionaryMember);
            if (slot is null && member is DictionaryMember { keyMemberId: not null } typed)
                throw NeoCollectionErrors.KeyNotFound(PayloadText(key, DictionaryKeyType(typed, ctx.client, dictionary), ctx));
            string k = slot ?? key as string ?? key?.ToString() ?? "null";
            if (!dictionary.value!.TryGetValue(k, out string? entryId))
                throw KeyNotFound((member as DictionaryMember)?.keyEnumId, k, ctx);
            return entryId;
        }

        /// <summary>.NET's missing-key failure, which names an enum key by its option.</summary>
        /// <remarks>An enum key is its option id; its value is the one-option selection holding it.</remarks>
        private static NSGetterRuntimeError KeyNotFound(string? keyEnumId, string key, Context ctx) =>
            NeoCollectionErrors.KeyNotFound(DictionaryKeyText(keyEnumId, key, ctx));

        internal static string DictionaryKeyText(string? keyEnumId, string key, Context ctx) =>
            keyEnumId is null ? key : PayloadText(EnumOption(key), TypeBinding.Closed(new TypeHead(MemberKind.Enum, true, enumId: keyEnumId)), ctx);

        private static object? ResolvePendingEntry(NeoWriteBatch.PendingCollection pending, string entryId, Context ctx)
        {
            ctx.client.NotePendingRead(pending.Row.id);
            if (ctx.client.PendingScriptWrites is { } batch
                && ctx.allocationTracker.LocalSelections?.TryRead(pending.Ownership, entryId, batch.Plan, out object? local) == true)
                return local;
            return ResolveValueIfId(entryId, ctx, pending.Ownership, pending.EntryMember);
        }

        private static string PendingListEntry(NeoWriteBatch.PendingList list, object? key)
        {
            if (key is string valueId)
            {
                if (!list.Contains(valueId))
                    throw new NSGetterRuntimeError($"Value id '{valueId}' is not a member of this List");
                return valueId;
            }
            if (TryAsDouble(key, out double position))
                return list[ListPosition(list.Count, position)];
            throw new NSGetterRuntimeError($"List index must be an integer; got '{key}'", NeoErrorContract.NeoIndexOutOfRangeError);
        }

        private static int ListPosition(int length, double position)
        {
            if (!NeoNumbers.IsWhole(position))
                throw new NSGetterRuntimeError($"List index must be an integer; got '{position}'", NeoErrorContract.NeoIndexOutOfRangeError);
            if (position < 0 || position >= length)
                throw NeoCollectionErrors.ListIndexRange();
            return (int)position;
        }

        private static Dictionary<string, int> BuildListIdentityIndex(object?[] entries)
        {
            var index = new Dictionary<string, int>(entries.Length, StringComparer.Ordinal);
            for (int i = 0; i < entries.Length; i++)
            {
                if (entries[i] is not string valueId)
                {
                    throw new NSGetterRuntimeError(
                        $"Schema-backed List entry at position {i} has no stable String value id");
                }
                if (!index.TryAdd(valueId, i))
                {
                    throw new NSGetterRuntimeError(
                        $"Schema-backed List contains duplicate value id '{valueId}'");
                }
            }
            return index;
        }

        // Ordinal equality for ids, which are usually one shared instance:
        // the reference test answers those without a call.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool SameId(string? a, string? b) => ReferenceEquals(a, b) || string.Equals(a, b);

        // DispatchSchemaMember's answers when it read nothing. A plain return
        // rather than a result struct: Mono copies a returned struct that
        // holds a reference through a write-barriered range copy.
        private static readonly object DispatchNoMember = new();
        // The runtime Class declares the member but gave no value.
        private static readonly object DispatchMatchedNoValue = new();

        private static bool Dispatched(object? result) =>
            !ReferenceEquals(result, DispatchNoMember) && !ReferenceEquals(result, DispatchMatchedNoValue);

        /// <summary>A dispatch's value, or null when it read nothing.</summary>
        private static object? DispatchedValue(object? result) => Dispatched(result) ? result : null;

        /// <summary>
        /// Runtime member-access dispatch on a Class record. Mirrors
        /// the TS-side <c>dispatchSchemaMember</c>. Recovers the
        /// receiver's runtime <c>classId</c> by reference-equality
        /// against tracked rows, walks the merged schema for that
        /// type, and dispatches to either an NSProperty (if the merged
        /// entry is one and has a compiled getter) or a stored-field
        /// read.
        /// </summary>
        /// <param name="receiverRow">The receiver's row, when the caller just read it.</param>
        private static object? DispatchSchemaMember(
            object? receiver,
            string schemaKey,
            Context ctx,
            ISchemaResolutionSite? site = null,
            MemberValue? receiverRow = null, JsonMember? accessorMember = null)
        {
            if (accessorMember is not null && receiver is NeoScriptObject { attachedId: null } accessorReceiver)
            {
                // The accessor's own slot answers without making the object rows.
                if (TryReadDetachedAccessor(accessorReceiver, schemaKey, accessorMember, ctx, out object? slotValue))
                    return slotValue;
                receiver = ForwardDetached(accessorReceiver, ctx);
            }
            if (receiver is NeoScriptObject { attachedId: null } detached)
            {
                return TryReadDetachedMember(detached, schemaKey, ctx, out object? detachedValue)
                    ? detachedValue
                    : DispatchSchemaMember(ForwardDetached(detached, ctx), schemaKey, ctx, site);
            }
            if (AsObjectRecord(receiver) is not { } record)
            {
                return DispatchNoMember;
            }

            // Recover the row by reference equality on `.value`. One reverse
            // lookup serves every provenance question this dispatch asks.
            RowReference? receiverRef = FindRowReference(receiver, ctx);
            // FindRowClassIdByReference without repeating the lookup that
            // just missed; a detached receiver returned above.
            string? runtimeClassId = receiverRef is not null
                ? ClassIdOfRowReference(receiverRef, ctx, receiverRow)
                : FindReferencedClassId(receiver, ctx);
            if (string.IsNullOrEmpty(runtimeClassId))
            {
                return DispatchNoMember;
            }
            NeoValueOwnership? receiverOwnership = receiverRef is not null
                ? receiverRef.ownership
                : receiver is NeoObjectRecord receiverRecord ? receiverRecord.valueOwnership : null;

            MergedSchemaEntry? entry = SurfaceRowMember(receiverRef, runtimeClassId!, schemaKey, site, ctx);
            JsonMember? member = accessorMember ?? entry?.member;
            if (accessorMember is null && member is not null && member.id != entry!.memberId)
                member = NeoInterfaceDispatch.Of(ctx.client).ClassAccessor(runtimeClassId, entry.memberId, "get");
            if (member is null)
            {
                return DispatchNoMember;
            }

            if (member is GenericMember
                || member is LookupMember { declaredTypeInfo: { } declared } && NeoNSFunctionRuntime.ContainsGeneric(declared))
            {
                member = NeoGenericResolution.SubstituteMember(
                    ctx.client,
                    member,
                    NeoNSFunctionRuntime.ResolveReceiverGenericEnv(ctx.client, receiver, ctx, $"Member '{member.name}'"));
            }

            if (member.kind == MemberKind.NSProperty)
            {
                if (member is not NSPropertyMember { getter: not null } property)
                {
                    return DispatchMatchedNoValue;
                }
                return DispatchNSGetterById(member.id, receiver, ctx, property, receiverRef);
            }
            if (receiverRef?.valueId is { } receiverId)
                ctx.client.NoteRowRead(receiverId, receiverRef.node);
            // The kind first: no other member pays for a type test.
            if (member.kind == MemberKind.String && member is StringMember { textVariables: not null })
            {
                return ReadTemplatedField(record, receiverRef, receiverOwnership, entry!, member, schemaKey, ctx);
            }
            return ReadResolvedField(record, receiverRef, receiverOwnership, entry!, member, schemaKey, ctx);
        }

        /// <summary>
        /// <see cref="ReadResolvedField"/> for a string whose text fills
        /// variables. They read the receiver, which a row that several
        /// instances read, such as a default, does not name, so the read hands it to
        /// <see cref="ResolveStringVariables"/> beside the shared read path.
        /// </summary>
        private static object? ReadTemplatedField(IDictionary<string, object?> record, RowReference? receiverRef,
            NeoValueOwnership? receiverOwnership, MergedSchemaEntry entry, JsonMember member, string schemaKey, Context ctx)
        {
            NeoClient client = ctx.client;
            if (!ReferenceEquals(client.textReceiver, receiverRef))
                client.textReceiver = receiverRef;
            if (!ReferenceEquals(client.textReceiverThis, record))
                client.textReceiverThis = record;
            client.textReceiverArmed = receiverRef is not null;
            try
            {
                return ReadResolvedField(record, receiverRef, receiverOwnership, entry, member, schemaKey, ctx);
            }
            finally
            {
                // A field that holds no localized text never takes it.
                client.textReceiverArmed = false;
            }
        }

        // Callers track the receiver before reading the field. A site's class
        // cache saves dispatch only, so pins and defaults still apply.
        private static object? ReadResolvedField(IDictionary<string, object?> record, RowReference? receiverRef,
            NeoValueOwnership? receiverOwnership, MergedSchemaEntry entry, JsonMember member, string schemaKey, Context ctx)
        {
            string? receiverRowId = receiverRef?.valueId;
            var client = ctx.client;
            client.ReadReplayField(receiverRowId, schemaKey);
            if (member.storageKey is not null && receiverRowId is not null)
                client.EnsureMemberPartitionLoaded(member, receiverRowId);
            var storedRecord = record as NeoObjectRecord;
            if (storedRecord != null && receiverRef != null &&
                storedRecord.TryCachedSlot(entry, client, receiverRef.node, out int index, out bool isDefault)
                && (!isDefault || receiverRef.member is not ClassMember { Payload: NeoMemberPayloadKind.Partial }
                    && SameId(storedRecord.valueId, receiverRowId) && !storedRecord.ContainsKey(schemaKey)))
            {
                string id = storedRecord.StoredId(index);
                NeoValueNode? node = storedRecord.StoredNode(index);
                object? result = ResolveValueId(id, ctx, receiverRef.ownership, null, member, ref node);
                if (isDefault || !ReferenceEquals(result, id) || !client.IsUnresolvedConstantKey(member, id))
                {
                    storedRecord.RememberStoredNode(index, node);
                    return result;
                }
            }
            return ReadNewField(record, receiverRef, receiverOwnership, entry, member, schemaKey, ctx);
        }
        private static object? ReadNewField(IDictionary<string, object?> record, RowReference? receiverRef,
            NeoValueOwnership? receiverOwnership, MergedSchemaEntry entry, JsonMember member, string schemaKey, Context ctx)
        {
            var client = ctx.client;
            var storedRecord = record as NeoObjectRecord;
            string? receiverRowId = receiverRef?.valueId;
            if (record.TryGetValue(schemaKey, out var at))
            {
                NeoValueNode? childNode = storedRecord?.ChildNode(entry, at);
                object? child = ResolveValueIfId(at, ctx, receiverOwnership, member, ref childNode);
                // An unresolved id comes back as itself. A constant keyed to
                // a row that no longer exists reads its declaration below.
                if (!(ReferenceEquals(child, at) && at is string atId && ctx.client.IsUnresolvedConstantKey(member, atId)))
                {
                    storedRecord?.RememberChildNode(entry, at, childNode);
                    return child;
                }
            }
            if (receiverRef?.member is ClassMember { Payload: NeoMemberPayloadKind.Partial })
            {
                return DispatchMatchedNoValue;
            }
            // P75: a collapse-stamped row stores only the members that differ
            // from its construction — an absent key is usually a VIRTUAL
            // child indexed at its deterministic id, not an authored
            // omission. Resolve it before concluding anything from the
            // absence, exactly as the web evaluator does.
            if (!string.IsNullOrEmpty(receiverRowId))
            {
                // The record remembers its own row's children only.
                var ownRecord = storedRecord is not null
                    && SameId(storedRecord.valueId, receiverRowId)
                        ? storedRecord
                        : null;
                if (client.TryGetVirtualClassChildValueId(receiverRowId!, schemaKey, out string? virtualChildId)
                    && !string.IsNullOrEmpty(virtualChildId))
                {
                    long virtualEpoch = ownRecord == null ? -1 : client.VirtualChildrenStamp(receiverRef?.node);
                    NeoValueNode? childNode = ownRecord?.ChildNode(entry!, virtualChildId);
                    object? child = ResolveValueIfId(virtualChildId, ctx, receiverOwnership, member, ref childNode);
                    if (virtualEpoch >= 0)
                        ownRecord?.RememberChildNode(entry!, virtualChildId, childNode, virtualEpoch);
                    return child;
                }
            }
            // Instances share a constant member's declaration value.
            if (ctx.client.ConstantDeclarationValueId(member) is string declaredValueId)
            {
                NeoValueNode? declaredNode = null;
                return ResolveValueIfId(declaredValueId, ctx, receiverOwnership, member, ref declaredNode);
            }
            // An optional member that declares no value reads null. A generic
            // slot closed over a nullable type is one: its declaration is the
            // required `T`, so construction stores no default row for it.
            if (member.Requirement != NeoMemberRequirementKind.Required
                && MemberValueFactory.DefaultOf(member) is null
                && NeoGeneratedTypesSupport.IsStoredConstructorMember(member))
            {
                return null;
            }
            // A row the sparse index does not cover can omit a null class,
            // object or reference default. Match the generated accessor without
            // hiding missing required fields or evaluating an initializer out of
            // context.
            if (MemberValueFactory.IsLiteralNullClassDefault(member)
                || member is ObjectMember { Requirement: NeoMemberRequirementKind.Optional, defaultValue: { value: null, init: null } }
                || member is LookupMember
                {
                    Requirement: NeoMemberRequirementKind.Optional,
                    Selection: NeoMemberSelectionKind.Single,
                    valueId: null,
                    defaultValue: { init: null, value: null or { Length: 0 } },
                })
            {
                return null;
            }
            return DispatchMatchedNoValue;
        }

        /// <summary>
        /// One Class's schema entry for a member-read site. Like
        /// <see cref="CallSiteTarget"/>, a site chains one target per receiver
        /// Class and holds while the client's schema resolution does.
        /// </summary>
        internal sealed class MemberSiteTarget
        {
            internal readonly object schemaResolution;
            internal readonly NeoClassNode classNode;
            internal readonly string schemaKey;
            internal readonly MergedSchemaEntry? entry;
            /// <summary>
            /// Whether the entry is a member a row stores under its own key,
            /// which <see cref="TryReadStoredField"/> reads without
            /// dispatching: no accessor, generic slot or getter, and no key
            /// a vector, a colour or the row id answers first. One field, so
            /// a read tests it once whatever it holds.
            /// </summary>
            internal readonly StoredRead stored;
            internal bool plain => stored == StoredRead.Plain;
            internal readonly MemberSiteTarget? next;
            internal readonly int count;

            internal MemberSiteTarget(
                object schemaResolution,
                NeoClassNode classNode,
                string schemaKey,
                MergedSchemaEntry? entry,
                MemberSiteTarget? next)
            {
                this.schemaResolution = schemaResolution;
                this.classNode = classNode;
                this.schemaKey = schemaKey;
                this.entry = entry;
                this.next = next;
                count = (next?.count ?? 0) + 1;
                bool keyed = entry?.member is { } member
                    && member.id == entry.memberId
                    && member is not GenericMember
                    && !(member is LookupMember { declaredTypeInfo: { } declared } && NeoNSFunctionRuntime.ContainsGeneric(declared))
                    && member.kind != MemberKind.NSProperty
                    && !(schemaKey.Length == 1 && schemaKey[0] is 'x' or 'y' or 'z' or 'r' or 'g' or 'b' or 'a')
                    && schemaKey != "Id";
                stored = !keyed
                    ? StoredRead.None
                    : entry!.member is StringMember { textVariables: not null }
                        ? StoredRead.Templated
                        : StoredRead.Plain;
            }
        }

        internal enum StoredRead : byte
        {
            None,
            Plain,
            /// <summary>A string whose text fills variables: <see cref="ReadTemplatedField"/> reads it.</summary>
            Templated,
        }

        /// <summary>
        /// <see cref="DispatchSchemaMember"/> for the read a site repeats: a
        /// member the record's row stores, found through what the site, the
        /// record and its row reference already resolved. False, having
        /// changed nothing, leaves the read to the general path.
        /// </summary>
        /// <param name="row">The row <paramref name="rowRef"/> names, already tracked by the caller.</param>
        /// <param name="key">The site's constant key.</param>
        private static bool TryReadStoredField(
            NeoObjectRecord record,
            RowReference rowRef,
            MemberValue row,
            KeyOf site,
            object? key,
            Context ctx,
            out object? value)
        {
            value = null;
            NeoClient client = ctx.client;
            string? classId = row.classId;
            MemberSiteTarget? target = site.resolvedMembers;
            if (target is null
                || string.IsNullOrEmpty(classId)
                || !ReferenceEquals(target.schemaResolution, client.SchemaResolution)
                || !ReferenceEquals(record.reference, rowRef)
                // A held write may release or attach the receiver, which the general read commits.
                || client.HoldsScriptAliases)
            {
                return false;
            }
            while (!SameId(target.classNode.Id, classId) || !ReferenceEquals(target.schemaKey, key))
            {
                target = target.next;
                if (target is null)
                    return false;
            }
            StoredRead stored = target.stored;
            if (stored != StoredRead.Plain)
            {
                if (stored != StoredRead.Templated || !site.storedKey && rowRef.CollectionMember(client) is DictionaryMember)
                    return false;
                MergedSchemaEntry text = target.entry!;
                value = ReadTemplatedField(record, rowRef, rowRef.ownership, text, text.member!, target.schemaKey, ctx);
                return Dispatched(value);
            }
            if (!site.storedKey && rowRef.CollectionMember(client) is DictionaryMember)
                return false;
            MergedSchemaEntry entry = target.entry!;
            value = ReadResolvedField(record, rowRef, rowRef.ownership, entry, entry.member!, target.schemaKey, ctx);
            return Dispatched(value);
        }

        /// <summary>
        /// The member <paramref name="schemaKey"/> names on a row of
        /// <paramref name="classId"/>; null when it has none or its class
        /// inherits circularly. Its own method so the exception region stays
        /// off the caller's frame.
        /// </summary>
        /// <param name="rowRef">The row's reference, when there is one; it keeps the class node.</param>
        private static MergedSchemaEntry? SurfaceRowMember(
            RowReference? rowRef,
            string classId,
            string schemaKey,
            ISchemaResolutionSite? site,
            Context ctx)
        {
            try
            {
                NeoClassNode classNode = rowRef is not null
                    ? rowRef.ClassNode(ctx.client, classId)
                    : ctx.client.ResolveClassNode(classId);
                return SurfaceMember(classNode, schemaKey, site, ctx);
            }
            catch (CircularInheritanceError)
            {
                return null;
            }
        }

        /// <param name="site">A <see cref="KeyOf"/> or <see cref="CallGetterPointer"/>, whose targets cache the entry.</param>
        private static MergedSchemaEntry? SurfaceMember(
            NeoClassNode classNode,
            string schemaKey,
            ISchemaResolutionSite? site,
            Context ctx)
        {
            if (site is null)
                return classNode.SurfaceMember(schemaKey);
            ref MemberSiteTarget? siteTargets = ref site is CallGetterPointer getter
                ? ref getter.resolvedMembers
                : ref ((KeyOf)site).resolvedMembers;
            MemberSiteTarget? targets = siteTargets;
            if (targets is not null
                && !ReferenceEquals(targets.schemaResolution, ctx.client.SchemaResolution))
            {
                targets = null;
            }
            for (MemberSiteTarget? target = targets; target is not null; target = target.next)
            {
                if (ReferenceEquals(target.classNode, classNode)
                    && SameId(target.schemaKey, schemaKey))
                {
                    return target.entry;
                }
            }
            MergedSchemaEntry? entry = classNode.SurfaceMember(schemaKey);
            if ((targets?.count ?? 0) < CallSiteTarget.MaxTargets)
            {
                siteTargets = new MemberSiteTarget(
                    ctx.client.SchemaResolution,
                    classNode,
                    schemaKey,
                    entry,
                    targets);
                if (targets is null)
                    ctx.client.RememberSchemaResolutionSite(site);
            }
            return entry;
        }

        /// <summary>One receiver Class's property setter (or none) for a write site.</summary>
        internal sealed class SetterSiteTarget
        {
            internal readonly object schemaResolution;
            internal readonly string classId;
            internal readonly NSPropertyMember? property;
            internal readonly SetterSiteTarget? next;
            internal readonly int count;

            internal SetterSiteTarget(object schemaResolution, string classId, NSPropertyMember? property, SetterSiteTarget? next)
            {
                this.schemaResolution = schemaResolution;
                this.classId = classId;
                this.property = property;
                this.next = next;
                count = (next?.count ?? 0) + 1;
            }
        }

        /// <summary>
        /// The property setter a write of <paramref name="memberId"/> on a
        /// <paramref name="classId"/> receiver dispatches to, or null for a
        /// stored field. Cached on the site while the schema resolution holds.
        /// </summary>
        internal static NSPropertyMember? SetterAt(KeyOf site, string classId, string memberId, Context ctx)
        {
            SetterSiteTarget? targets = site.setters;
            if (targets is not null && !ReferenceEquals(targets.schemaResolution, ctx.client.SchemaResolution))
                targets = null;
            for (SetterSiteTarget? target = targets; target is not null; target = target.next)
            {
                if (SameId(target.classId, classId))
                    return target.property;
            }
            NSPropertyMember? property = ctx.client.ProjectDataForRuntime.members.ContainsKey(memberId)
                ? NeoInterfaceDispatch.Of(ctx.client).ClassAccessor(classId, memberId, "set") as NSPropertyMember
                : null;
            if ((targets?.count ?? 0) < CallSiteTarget.MaxTargets)
            {
                site.setters = new SetterSiteTarget(ctx.client.SchemaResolution, classId, property, targets);
                if (targets is null)
                    ctx.client.RememberSchemaResolutionSite(site);
            }
            return property;
        }

        /// <summary>
        /// The member <paramref name="key"/> names on a row of
        /// <paramref name="classId"/>, for an access through
        /// <paramref name="site"/> that is not a dispatched read (a write
        /// target). The entry is cached on the site per Class, exactly as
        /// a read's is.
        /// </summary>
        /// <param name="receiver">The row's evaluated object, when the caller has it; its reference keeps the class node.</param>
        internal static bool TryResolveSurfaceMember(
            KeyOf site,
            RowReference? receiver,
            string classId,
            string key,
            Context ctx,
            out JsonMember? member,
            out MergedSchemaEntry? entry)
        {
            member = null;
            entry = SurfaceRowMember(receiver, classId, key, site, ctx);
            if (entry is null)
                return false;
            // The class node resolved the entry's authored member; only a
            // variant target member needs the client's lookup.
            member = entry.member;
            return member is not null || ctx.client.TryGetMember(entry.memberId, out member);
        }

        /// <summary>
        /// The node of the stored child a member read of
        /// <paramref name="entry"/> on <paramref name="receiver"/> remembered,
        /// or null.
        /// </summary>
        internal static NeoValueNode? RememberedChildNode(object? receiver, MergedSchemaEntry entry)
        {
            if (receiver is not NeoObjectRecord record)
                return null;
            return record.TryCachedSlot(entry, null, null, out int index, out bool isDefault) && !isDefault
                ? record.StoredNode(index)
                : null;
        }

        /// <summary>
        /// Cycle-checked recursive evaluation of an NSProperty member by id.
        /// The compiled getter is already projected through its sparse
        /// override chain, including authored-code null clears.
        /// </summary>
        /// <param name="property">The dispatched property when the caller already resolved it.</param>
        /// <param name="receiverRef">The receiver's row reference when the caller already found it.</param>
        /// <param name="bareResult">
        /// Whether the caller takes a number as <see cref="Context.bareNumber"/>
        /// with <see cref="Context.returnedNumber"/>. A memoized read still
        /// returns its value.
        /// </param>
        /// <param name="pureRead">
        /// Whether the caller found <paramref name="getter"/> pure on a
        /// detached receiver; any other evaluation counts against the pure
        /// getter results being computed around it.
        /// </param>
        internal static object? DispatchNSGetterById(
            string memberId,
            object? receiver,
            Context ctx,
            NSPropertyMember? property = null,
            RowReference? receiverRef = null,
            TypeInfo[]? typeArguments = null,
            bool receiverGeneric = false,
            TypeBinding? staticConstruction = null, TypeBinding? interfaceConstruction = null,
            bool bareResult = false,
            bool pureRead = false,
            IGetterConsumer? consumer = null)
        {
            if (!pureRead)
                ctx.allocationTracker.impureGetterReads++;
            // The pushed frame remembers whether it repeats a caller's, so a
            // repeat read of a call path skips walking the stack.
            IReadOnlyList<string> pushed = ctx.PushGetter(memberId);
            if (pushed is Context.CallFrameStack frame ? frame.RepeatsParent : ContainsFrame(ctx.getterCallStack, memberId))
            {
                throw new NSGetterRuntimeError(
                    $"Circular getter call: member '{memberId}' is already being evaluated");
            }
            if (property == null)
                ctx.client.TryGetMember(memberId, out property);
            var getter = property?.getter;
            if (getter is null)
            {
                string name = ctx.client.TryGetMember(memberId, out JsonMember? member)
                    ? member.name
                    : memberId;
                throw new NSGetterRuntimeError(
                    $"Getter '{name}' has no compiled `getter` — save its code to compile it");
            }
            NeoClient client = ctx.client;
            if (staticConstruction is not null)
                client.EnsureStaticConstruction(staticConstruction);
            // Asking whether a getter can be memoized must never give a
            // temporary a storage identity. This applies to lazy bodies too.
            bool sequence = client.IsSequenceType(getter.typeInfo);
            bool memoize = staticConstruction is null && interfaceConstruction is null && !receiverGeneric
                && receiver is not NeoScriptObject { attachedId: null }
                && client.CanMemoizeGetters
                && (receiverRef ??= FindRowReference(receiver, ctx)) is not null
                && property!.memo != NeoEffectKind.None;
            if (memoize && sequence)
            {
                if (client.WatchesGetters(receiverRef!.valueId) || client.CanReplaySequence && CanReplayGenerator(getter))
                    return DispatchSequenceGetter(memberId, receiver, getter, receiverRef, ctx, typeArguments, pushed);
                memoize = false;
            }
            // The memo's locals and exception regions stay off the frame of
            // a read that cannot use it.
            // A static construction ran code since the push; its stack is
            // built again.
            if (!memoize)
                return EvaluateGetterFrame(memberId, receiver, ctx, getter, typeArguments, staticConstruction, interfaceConstruction, bareResult,
                    staticConstruction is null ? pushed : null);
            return DispatchMemoizedGetter(memberId, receiver, ctx, getter, receiverRef!, typeArguments, consumer, pushed);
        }

        /// <summary>A getter body's evaluation in a frame of its own, outside the memo.</summary>
        /// <param name="stack">The getter call stack with this getter pushed, when the caller built it.</param>
        private static object? EvaluateGetterFrame(
            string memberId,
            object? receiver,
            Context ctx,
            FunctionWithReturnType getter,
            TypeInfo[]? typeArguments,
            TypeBinding? staticConstruction,
            TypeBinding? interfaceConstruction,
            bool bareResult = false,
            IReadOnlyList<string>? stack = null)
        {
            int frame = ctx.EnterGetter(stack ?? ctx.PushGetter(memberId), receiver);
            ctx.staticConstruction = staticConstruction;
            ctx.interfaceConstruction = interfaceConstruction;
            if (typeArguments is not null)
                ctx.BindFunctionTypeArguments(typeArguments);
            try
            {
                return Evaluate(getter, ctx, Array.Empty<object?>(), frame, bareResult);
            }
            finally
            {
                ctx.ExitFunction(frame);
            }
        }

        /// <summary>
        /// <see cref="DispatchNSGetterById"/> for a stored receiver whose
        /// getter results the client memoizes, with no static or interface
        /// construction.
        /// </summary>
        private static object? DispatchMemoizedGetter(
            string memberId,
            object? receiver,
            Context ctx,
            FunctionWithReturnType getter,
            RowReference receiverRef,
            TypeInfo[]? typeArguments, IGetterConsumer? consumer, IReadOnlyList<string> pushed)
        {
            NeoClient client = ctx.client;
            bool holdsValuelessReads = false;
            // The row reference's own slot usually answers, so the
            // memo's key, whose two strings each cost a write barrier
            // to store, is only built where the memo itself is read.
            NeoClient.GetterMemoEntry? hit = receiverRef.MemoizedGetter(memberId, ctx.valueOwnership);
            if (hit is not null && !client.HoldsCurrentReads(hit))
                hit = null;
            if (hit is null && (hit = client.FindMemoizedGetter(GetterMemoKeyOf(receiverRef, memberId, ctx), out holdsValuelessReads)) is not null)
                receiverRef.RememberGetter(memberId, hit);
            if (hit is not null)
            {
                if (hit.list is not null)
                {
                    object? resolved = consumer == null ? ResolveMemoizedCollection(hit.list, ctx) : consumer.Read(hit.list, ctx);
                    if (resolved is { } hitList)
                    {
                        client.ReplayGetterReads(hit);
                        return hitList;
                    }
                    client.ForgetMemoizedGetter(GetterMemoKeyOf(receiverRef, memberId, ctx));
                }
                else if (hit.row is null)
                {
                    client.ReplayGetterReads(hit);
                    return hit.ReadScalar();
                }
                else
                {
                    RowReference hitRef = hit.row;
                    if (client.ReadReplayReference(hitRef.valueId, ref hitRef.node, hitRef.ownership) is { } hitRow)
                    {
                        client.ReplayGetterReads(hit);
                        return TrackAndUnwrap(hitRow, ctx, hitRef.ownership, hitRef.member, hitRef.node);
                    }
                    client.ForgetMemoizedGetter(GetterMemoKeyOf(receiverRef, memberId, ctx));
                }
            }
            // A live valueless entry already holds what this evaluation reads.
            if (holdsValuelessReads)
                return EvaluateGetterFrame(memberId, receiver, ctx, getter, typeArguments, null, null, stack: pushed);
            int frame = ctx.EnterGetter(pushed, receiver);
            ctx.staticConstruction = null;
            ctx.interfaceConstruction = null;
            if (typeArguments is not null)
                ctx.BindFunctionTypeArguments(typeArguments);
            NeoClient.GetterCaptureFrame enclosingCapture = client.BeginGetterReadCapture();
            object? result;
            NeoClient.GetterCaptureFrame capture;
            bool evaluated = false;
            try
            {
                result = Evaluate(getter, ctx, Array.Empty<object?>(), frame);
                evaluated = true;
            }
            finally
            {
                ctx.ExitFunction(frame);
                capture = client.EndGetterReadCapture(enclosingCapture);
                // A failed read keeps only what it read, so a watch hears
                // the change that lets it succeed.
                if (!evaluated)
                {
                    if (client.CanMemoizeGetters)
                        client.MemoizeGetterReads(GetterMemoKeyOf(receiverRef!, memberId, ctx), capture);
                    else
                        client.RecycleGetterCapture(capture);
                }
            }
            NeoClient.GetterMemoEntry? memoized = null;
            NeoClient.GetterMemoKey memoKey = GetterMemoKeyOf(receiverRef!, memberId, ctx);
            if (!client.CanMemoizeGetters)
                client.RecycleGetterCapture(capture);
            else if (result is null or string or bool or double or int or long or float)
                memoized = client.MemoizeGetter(memoKey, result, null, capture);
            else if (result is NeoScriptObject { attachedId: null } constructed)
            {
                constructed.ShareGetterResult();
                memoized = client.MemoizeGetter(memoKey, constructed, null, capture);
            }
            else if (FindRowReference(result, ctx) is { } resultRef)
            {
                client.ShareConstructedGetterRow(resultRef, result, ctx, capture);
                memoized = client.MemoizeGetter(memoKey, null, resultRef, capture);
            }
            else if (result is NeoVector2Value { detachedOwner: null })
                memoized = client.MemoizeGetter(memoKey, GetterScalarCopy(result), null, capture);
            else if (result is object?[] or IDictionary<string, object?> or RuntimeSet or RuntimeTuple
                && MemoizableCollection(result, ctx, capture) is { } list)
                memoized = client.MemoizeGetter(memoKey, null, null, capture, list);
            else
                client.MemoizeGetterReads(memoKey, capture);
            if (memoized is not null)
                receiverRef!.RememberGetter(memberId, memoized);
            return result;
        }

        internal static object? GetterScalarCopy(object? scalar) => scalar switch
        {
            NeoVector3Value v => new NeoVector3Value { x = v.x, y = v.y, z = v.z },
            NeoVector2Value v => new NeoVector2Value { x = v.x, y = v.y },
            _ => scalar
        };

        private static NeoClient.GetterMemoKey GetterMemoKeyOf(RowReference receiverRef, string memberId, Context ctx) =>
            new(receiverRef.ownership, receiverRef.valueId, memberId, ctx.valueOwnership);

        internal static bool ContainsFrame(IReadOnlyCollection<string> stack, string memberId)
        {
            if (stack is Context.CallFrameStack pushed)
                return pushed.Count != 0 && pushed.Contains(memberId);
            if (stack is IReadOnlyList<string> frames)
            {
                for (int i = 0; i < frames.Count; i++)
                    if (frames[i] == memberId)
                        return true;
                return false;
            }
            return NeoCollections.ContainsId(stack, memberId);
        }

        // ---------------------------------------------------------------
        // Operations
        // ---------------------------------------------------------------

        private static readonly object BoxedTrue = true;
        private static readonly object BoxedFalse = false;

        internal static object Box(bool value) => value ? BoxedTrue : BoxedFalse;

        // A bool? boxes a new object; a stored bool reads as a shared box.
        internal static object? Box(bool? value) => value is bool set ? Box(set) : null;

        internal static object Box(int value) => NeoNumbers.Box(value);

        internal static object Box(float value) => NeoNumbers.Box(value);

        internal static object Box(double value) => NeoNumbers.Box(value);

        private static object? EvalOperation(
            Operation operation,
            NeoScriptScope scope,
            Context ctx)
        {
            switch (operation)
            {
                case ArithmeticOperation arith:
                    {
                        object? value = EvalArithmetic(arith.arithmetic, scope, ctx, out double number);
                        return ArithmeticValue.Box(value, number);
                    }
                case BooleanOperation boolOp:
                    return Box(EvalBooleanExpression(boolOp.expression, scope, ctx));
                default:
                    throw new NSGetterRuntimeError(
                        $"Unknown operation kind {NeoDiagnostic.NameOf(operation)}");
            }
        }

        // Numeric intermediates remain values on the C# stack. Only crossing
        // back into the reference-valued interpreter requires a box. Strings,
        // decimal math and mixed operands retain the shared conversion path.
        // The hot path carries a value as a returned reference plus an `out`
        // double: <see cref="ArithmeticValue.BareNumber"/> when the double
        // holds it, otherwise the value itself. Neither is a heap store, where
        // a struct's reference field is write-barriered even on the stack.
        internal readonly struct ArithmeticValue
        {
            // The reference a bare number carries: the one instance of a
            // sealed type. A type test compares an address the code holds,
            // where reading a static field calls a runtime helper once
            // Unity loads the assembly as collectible. Evaluation takes the
            // instance from its context for the same reason.
            internal sealed class BareNumberMarker
            {
            }

            internal static readonly BareNumberMarker BareNumber = new();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool IsBare(object? reference) => reference is BareNumberMarker;

            private readonly double number;
            private readonly object? reference;
            internal ArithmeticValue(object? reference, double number)
            {
                this.number = number;
                this.reference = reference;
            }
            // Most values are not numbers: a boxed one converts when read.
            internal ArithmeticValue(object? value)
            {
                number = 0;
                reference = value;
            }
            internal object? Reference => reference;
            internal double Number => NumberOf(reference, number);
            internal bool IsNumber => IsNumeric(reference);
            internal object? Box() => Box(reference, number);

            /// <summary>The value as a number; 0 when <see cref="IsNumeric"/> is false.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static double NumberOf(object? reference, double number) =>
                IsBare(reference) ? number : BoxedNumber(reference);
            private static double BoxedNumber(object? value)
            {
                TryAsDouble(value, out double converted);
                return converted;
            }
            /// <summary>Whether <see cref="NumberOf"/> holds the value: <see cref="TryAsDouble"/>'s types.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool IsNumeric(object? reference) =>
                IsBare(reference)
                || reference is ValueType and (double or float or int or long or short or decimal);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static object? Box(object? reference, double number) =>
                IsBare(reference) ? NSGetterEvaluator.Box(number) : reference;
        }

        /// <returns><see cref="ArithmeticValue.BareNumber"/> when <paramref name="number"/> holds the value.</returns>
        internal static object? EvaluateValue(Pointer pointer, NeoScriptScope scope, Context ctx, out double number)
        {
            // A local is the commonest operand.
            if (pointer is VariablePointer variable)
                return ReadLocal(variable, scope, ctx, out number);
            if (pointer is ValuePointer { primitiveResolved: true } literal)
            {
                // A number literal stays unboxed, so the local it lands in
                // keeps its number slot.
                number = literal.primitiveNumber;
                return literal.primitiveIsNumber ? ctx.bareNumber : literal.primitive;
            }
            if (pointer is OperationPointer { operation: ArithmeticOperation arithmetic })
                return EvalArithmetic(arithmetic.arithmetic, scope, ctx, out number);
            if (pointer is FunctionPointer { function: MathOpFunction math })
                return pointer.source is null ? EvalMathOp(math.info, scope, ctx, out number) : EvalMathAtSource(pointer, math.info, scope, ctx, out number);
            if (pointer is CallGetterPointer getterCall)
                return EvalCallGetterValue(getterCall, scope, ctx, out number);
            // Non-numeric reads retain row-alias refresh and all ordinary
            // interpreter semantics at the shared pointer boundary.
            number = 0;
            return EvalPointer(pointer, scope, ctx);
        }

        /// <summary>
        /// <see cref="EvalPointer"/> for a getter call whose body may hand
        /// back a number unboxed, as <see cref="Context.returnedNumber"/>.
        /// </summary>
        private static object? EvalCallGetterValue(CallGetterPointer pointer, NeoScriptScope scope, Context ctx, out double number)
        {
            object? value;
            if (pointer.source is null)
            {
                value = EvalCallGetter(pointer, scope, ctx, bareResult: true);
            }
            else
            {
                // EvalPointerAtSource's trace handling.
                long previous = ctx.trace.CurrentPosition;
                ctx.trace.Position(pointer.source);
                try
                {
                    value = EvalCallGetter(pointer, scope, ctx, bareResult: true);
                }
                catch (Exception error) when (ctx.trace.Attach(error))
                {
                    throw;
                }
                finally
                {
                    ctx.trace.Position(previous);
                }
            }
            if (ArithmeticValue.IsBare(value))
            {
                number = ctx.returnedNumber;
                return value;
            }
            number = 0;
            return RuntimeCollection(value, ctx);
        }

        /// <summary>
        /// An arithmetic pointer's value, with <see cref="EvalPointerAtSource"/>'s
        /// trace handling and without the box <see cref="EvalOperation"/> adds.
        /// </summary>
        /// <returns><see cref="ArithmeticValue.BareNumber"/> when <paramref name="number"/> holds the value.</returns>
        internal static object? EvaluateArithmeticPointer(
            Pointer pointer, ArithmeticOpInfo info, NeoScriptScope scope, Context ctx, out double number)
        {
            if (pointer.source is null)
                return EvalArithmetic(info, scope, ctx, out number);
            long previous = ctx.trace.CurrentPosition;
            ctx.trace.Position(pointer.source);
            try
            {
                return EvalArithmetic(info, scope, ctx, out number);
            }
            catch (Exception error) when (ctx.trace.Attach(error))
            {
                throw;
            }
            finally
            {
                ctx.trace.Position(previous);
            }
        }

        /// <summary>
        /// <see cref="EvaluateValue"/> for an arithmetic or comparison
        /// operand: a local's number or a numeric literal reads without its
        /// frame.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static object? EvaluateOperand(Pointer pointer, NeoScriptScope scope, Context ctx, out double number)
        {
            if (pointer is VariablePointer variable)
                return ReadLocal(variable, scope, ctx, out number);
            if (pointer is ValuePointer { primitiveResolved: true } literal)
            {
                number = literal.primitiveNumber;
                return literal.primitiveIsNumber ? ctx.bareNumber : literal.primitive;
            }
            // Text length and search results, and a collection's count, are
            // numbers only an operand takes unboxed: elsewhere they keep
            // their int box.
            if (pointer is FunctionPointer { function: var function })
            {
                if (function is TextOpFunction text)
                    return EvalTextOpOperand(pointer, text.info, scope, ctx, out number);
                if (function is CountFunction { info: { function: null } } count)
                    return EvalCountOperand(pointer, count, scope, ctx, out number);
            }
            if (pointer is CallFunctionPointer call && ctx.expressionHandlers is NeoScriptExecutor.ImmediateHandlers)
            {
                try
                {
                    if (TryStaticRandom(call, scope, ctx, out number))
                        return ctx.bareNumber;
                }
                catch (Exception error) when (ctx.trace.Attach(error, pointer.source))
                {
                    throw;
                }
            }
            return EvaluateValue(pointer, scope, ctx, out number);
        }

        /// <summary>
        /// A plain count as an operand: <see cref="EvalPointer"/>'s int box
        /// of <see cref="CountOf"/>, unboxed, with its trace handling. A box
        /// is no collection, so RuntimeCollection returned it as it was.
        /// </summary>
        private static object? EvalCountOperand(Pointer pointer, CountFunction count, NeoScriptScope scope, Context ctx, out double number)
        {
            if (pointer.source is null)
            {
                number = CountOf(count, scope, ctx);
                return ctx.bareNumber;
            }
            long previous = ctx.trace.CurrentPosition;
            ctx.trace.Position(pointer.source);
            try
            {
                number = CountOf(count, scope, ctx);
                return ctx.bareNumber;
            }
            catch (Exception error) when (ctx.trace.Attach(error))
            {
                throw;
            }
            finally
            {
                ctx.trace.Position(previous);
            }
        }

        /// <summary><see cref="EvaluateValue"/> for a local.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object? ReadLocal(VariablePointer variable, NeoScriptScope scope, Context ctx, out double number)
        {
            if (scope.TryReadOwnNumber(variable, out number))
                return ctx.bareNumber;
            return ReadLocalValue(variable, scope, ctx, out number);
        }

        private static object? ReadLocalValue(VariablePointer variable, NeoScriptScope scope, Context ctx, out double number)
        {
            if (scope.TryReadOwnValue(variable, out object? own))
            {
                if (own is double held)
                {
                    number = held;
                    return ctx.bareNumber;
                }
                if (IsSettled(own, ctx))
                {
                    number = 0;
                    return SettleLocal(own, ctx);
                }
            }
            if (scope.TryReadChainedNumber(variable, out number))
                return ctx.bareNumber;
            return EvalPointer(variable, scope, ctx);
        }

        // IsSettled excludes collections. Only a held alias can still
        // require publication, just as for a record returned by a call.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object? SettleLocal(object? value, Context ctx) =>
            ctx.client.HoldsScriptAliases ? RuntimeCollection(value, ctx) : value;

        /// <summary>
        /// Whether a local's value is all <see cref="EvalVariable"/> yields
        /// for it: nothing, a record, text, a boolean, a tuple, a vector or
        /// color payload, or an object still in slots, none of which is a
        /// list alias. All but nothing and a record still commit a held
        /// write that releases what they name.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsSettled(object? value, Context ctx) =>
            value is null or double or NeoObjectRecord { detachedTo: null }
            || (value is string or bool or RuntimeTuple or NeoScriptObject { attachedId: null } || IsVectorPayload(value))
                && !ctx.client.HoldsScriptReleases;

        /// <summary>
        /// <see cref="EvalArithmetic"/>'s result for two unboxed numbers under
        /// an unchecked Int or a Float add, subtract or multiply, which never
        /// throws. False for any other operation.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryApplyNumberStep(ArithmeticOpInfo info, double left, double right, out double number)
        {
            ArithmeticCode code = info.code;
            if (code == ArithmeticCode.Unresolved)
                info.code = code = ArithmeticCodeOf(info);
            switch (code)
            {
                case ArithmeticCode.IntAdd:
                    number = unchecked((int)((long)NeoInt32.Wrap(left) + NeoInt32.Wrap(right)));
                    return true;
                case ArithmeticCode.IntSubtract:
                    number = unchecked((int)((long)NeoInt32.Wrap(left) - NeoInt32.Wrap(right)));
                    return true;
                case ArithmeticCode.IntMultiply:
                    number = unchecked((int)((long)NeoInt32.Wrap(left) * NeoInt32.Wrap(right)));
                    return true;
                case ArithmeticCode.FloatAdd:
                    number = (float)((double)(float)left + (float)right);
                    return true;
                case ArithmeticCode.FloatSubtract:
                    number = (float)((double)(float)left - (float)right);
                    return true;
                case ArithmeticCode.FloatMultiply:
                    number = (float)((double)(float)left * (float)right);
                    return true;
            }
            number = 0;
            return false;
        }

        private static object? EvalArithmetic(ArithmeticOpInfo info, NeoScriptScope scope, Context ctx, out double number)
        {
            ArithmeticCode code = info.code;
            if (code == ArithmeticCode.Unresolved)
                info.code = code = ArithmeticCodeOf(info);
            if (code == ArithmeticCode.Operands)
                return EvalArithmeticOperands(info, scope, ctx, out number);
            Pointer[] pointers = info.pointers;
            object? left = EvaluateOperand(pointers[0], scope, ctx, out double leftNumber);
            object? right = EvaluateOperand(pointers[1], scope, ctx, out double rightNumber);
            // An untyped + with text joins, as the end of this method would:
            // a string operand is never numeric.
            if (code == ArithmeticCode.UntypedAdd && (left is string || right is string))
            {
                number = 0;
                return string.Concat(
                    left as string ?? StringifyOperand(left, leftNumber),
                    right as string ?? StringifyOperand(right, rightNumber));
            }
            if (ArithmeticValue.IsBare(left) && ArithmeticValue.IsBare(right))
            {
                // The usual operation: two unboxed numbers of a stamped type.
                // Each case is its ApplyNumericArithmetic step, inline.
                switch (code)
                {
                    case ArithmeticCode.IntAdd:
                        number = unchecked((int)((long)NeoInt32.Wrap(leftNumber) + NeoInt32.Wrap(rightNumber)));
                        return left;
                    case ArithmeticCode.IntSubtract:
                        number = unchecked((int)((long)NeoInt32.Wrap(leftNumber) - NeoInt32.Wrap(rightNumber)));
                        return left;
                    case ArithmeticCode.IntMultiply:
                        number = unchecked((int)((long)NeoInt32.Wrap(leftNumber) * NeoInt32.Wrap(rightNumber)));
                        return left;
                    case ArithmeticCode.IntDivide:
                        {
                            // A positive divisor neither divides by zero nor overflows.
                            int divisor = NeoInt32.Wrap(rightNumber);
                            number = divisor > 0
                                ? NeoInt32.Wrap(leftNumber) / divisor
                                : NeoInt32.Divide(NeoInt32.Wrap(leftNumber), divisor);
                            return left;
                        }
                    case ArithmeticCode.IntRemainder:
                        {
                            int divisor = NeoInt32.Wrap(rightNumber);
                            int dividend = NeoInt32.Wrap(leftNumber);
                            if (divisor <= 0)
                                number = NeoInt32.Remainder(dividend, divisor);
                            // A parity or bucket test: a power of two masks a
                            // non-negative dividend, with no hardware divide.
                            else if (dividend >= 0 && (divisor & (divisor - 1)) == 0)
                                number = dividend & (divisor - 1);
                            else
                                number = dividend % divisor;
                            return left;
                        }
                    case ArithmeticCode.FloatAdd:
                        number = (float)((double)(float)leftNumber + (float)rightNumber);
                        return left;
                    case ArithmeticCode.FloatSubtract:
                        number = (float)((double)(float)leftNumber - (float)rightNumber);
                        return left;
                    case ArithmeticCode.FloatMultiply:
                        number = (float)((double)(float)leftNumber * (float)rightNumber);
                        return left;
                    case ArithmeticCode.FloatDivide:
                        number = (float)((double)(float)leftNumber / (float)rightNumber);
                        return left;
                }
            }
            return ArithmeticOfValues(info, left, leftNumber, right, rightNumber, ctx, out number);
        }

        /// <summary>
        /// <see cref="EvalArithmetic"/>'s result for two evaluated operands
        /// that its unboxed number steps did not take. An UntypedAdd with
        /// text has already joined.
        /// </summary>
        internal static object? ArithmeticOfValues(
            ArithmeticOpInfo info, object? left, double leftNumber, object? right, double rightNumber, Context ctx, out double number)
        {
            number = 0;
            if (ArithmeticValue.IsNumeric(left) && ArithmeticValue.IsNumeric(right))
            {
                number = ApplyNumericArithmetic(
                    info.type,
                    ArithmeticValue.NumberOf(left, leftNumber),
                    ArithmeticValue.NumberOf(right, rightNumber),
                    info.numeric,
                    info.isChecked == true);
                return ctx.bareNumber;
            }
            // The usual non-numeric +: a string joins its two parts
            // without an operand array or a builder.
            if (info.type == ArithmeticOpKind.Addition && (left is string || right is string))
            {
                return string.Concat(
                    StringifyOperand(left, leftNumber),
                    StringifyOperand(right, rightNumber));
            }
            return ApplyArithmetic(
                info.type,
                new[] { ArithmeticValue.Box(left, leftNumber), ArithmeticValue.Box(right, rightNumber) },
                false,
                info.numeric,
                info.isChecked == true,
                ctx);
        }

        private static ArithmeticCode ArithmeticCodeOf(ArithmeticOpInfo info)
        {
            if (info.isDecimal == true)
                return ArithmeticCode.Operands;
            ArithmeticCode step = StepCodeOf(info);
            if (info.pointers.Length != 2)
            {
                // Each fold of more operands takes the two-operand step.
                info.foldCode = step;
                return ArithmeticCode.Operands;
            }
            return step;
        }

        private static ArithmeticCode StepCodeOf(ArithmeticOpInfo info)
        {
            bool isChecked = info.isChecked == true;
            switch (info.numeric)
            {
                case ArithmeticNumeric.Int:
                    switch (info.type)
                    {
                        case ArithmeticOpKind.Addition:
                            return isChecked ? ArithmeticCode.IntAddChecked : ArithmeticCode.IntAdd;
                        case ArithmeticOpKind.Subtraction:
                            return isChecked ? ArithmeticCode.IntSubtractChecked : ArithmeticCode.IntSubtract;
                        case ArithmeticOpKind.Multiplication:
                            return isChecked ? ArithmeticCode.IntMultiplyChecked : ArithmeticCode.IntMultiply;
                        case ArithmeticOpKind.Division:
                            return ArithmeticCode.IntDivide;
                        case ArithmeticOpKind.Remainder:
                            return ArithmeticCode.IntRemainder;
                    }
                    break;
                case ArithmeticNumeric.Float:
                    switch (info.type)
                    {
                        case ArithmeticOpKind.Addition:
                            return ArithmeticCode.FloatAdd;
                        case ArithmeticOpKind.Subtraction:
                            return ArithmeticCode.FloatSubtract;
                        case ArithmeticOpKind.Multiplication:
                            return ArithmeticCode.FloatMultiply;
                        case ArithmeticOpKind.Division:
                            return ArithmeticCode.FloatDivide;
                        case ArithmeticOpKind.Remainder:
                            return ArithmeticCode.FloatRemainder;
                    }
                    break;
                case null when info.type == ArithmeticOpKind.Addition:
                    return ArithmeticCode.UntypedAdd;
            }
            return ArithmeticCode.Binary;
        }

        // An operation of more operands than this boxes them.
        private const int MaxUnboxedOperands = 8;

        // Every operand evaluates before any folds, so a fold that fails
        // never hides a later operand's effects. Numbers wait on the stack;
        // the first other operand moves them all into an array.
        private static object? EvalArithmeticOperands(ArithmeticOpInfo info, NeoScriptScope scope, Context ctx, out double number)
        {
            Pointer[] pointers = info.pointers;
            int count = pointers.Length;
            Span<double> numbers = stackalloc double[MaxUnboxedOperands];
            object?[]? boxed = info.isDecimal == true || count == 0 || count > MaxUnboxedOperands
                ? new object?[count]
                : null;
            bool pooled = false;
            for (int i = 0; i < count; i++)
            {
                object? operand = EvaluateOperand(pointers[i], scope, ctx, out double operandNumber);
                if (boxed is null)
                {
                    if (ArithmeticValue.IsBare(operand))
                    {
                        numbers[i] = operandNumber;
                        continue;
                    }
                    if (operand is double unboxed)
                    {
                        numbers[i] = unboxed;
                        continue;
                    }
                    // The site's array, taken while in use: a nested
                    // evaluation of the same site allocates its own.
                    boxed = info.operandBuffer ?? new object?[count];
                    info.operandBuffer = null;
                    pooled = true;
                    for (int j = 0; j < i; j++)
                        boxed[j] = Box(numbers[j]);
                }
                boxed[i] = ArithmeticValue.Box(operand, operandNumber);
            }
            if (boxed is not null)
            {
                number = 0;
                object? folded = ApplyArithmetic(info.type, boxed, info.isDecimal == true, info.numeric, info.isChecked == true, ctx);
                if (pooled)
                {
                    // Concatenation and numeric folds keep no operand.
                    NeoArgumentArrays.Clear(boxed);
                    info.operandBuffer = boxed;
                }
                return folded;
            }
            double result = RoundArithmetic(numbers[0], info.numeric);
            if (count == 1 && !IsArithmeticOp(info.type))
                throw new NSGetterRuntimeError($"Unknown arithmetic op '{info.type}'");
            ArithmeticCode step = info.foldCode;
            for (int i = 1; i < count; i++)
            {
                double next = numbers[i];
                // EvalArithmetic's inline steps; any other one folds below.
                switch (step)
                {
                    case ArithmeticCode.IntAdd:
                        result = unchecked((int)((long)NeoInt32.Wrap(result) + NeoInt32.Wrap(next)));
                        continue;
                    case ArithmeticCode.IntSubtract:
                        result = unchecked((int)((long)NeoInt32.Wrap(result) - NeoInt32.Wrap(next)));
                        continue;
                    case ArithmeticCode.IntMultiply:
                        result = unchecked((int)((long)NeoInt32.Wrap(result) * NeoInt32.Wrap(next)));
                        continue;
                    case ArithmeticCode.FloatAdd:
                        result = (float)((double)(float)result + (float)next);
                        continue;
                    case ArithmeticCode.FloatSubtract:
                        result = (float)((double)(float)result - (float)next);
                        continue;
                    case ArithmeticCode.FloatMultiply:
                        result = (float)((double)(float)result * (float)next);
                        continue;
                }
                result = ApplyNumericArithmetic(info.type, result, next, info.numeric, info.isChecked == true);
            }
            number = result;
            return ctx.bareNumber;
        }

        private static object? ApplyArithmetic(
            string op,
            object?[] operands,
            bool isDecimal,
            ArithmeticNumeric? numeric,
            bool isChecked,
            Context ctx)
        {
            if (operands.Length == 0)
            {
                throw new NSGetterRuntimeError("Arithmetic operation with no operands");
            }
            // Decimal-stamped operations route to exact math BEFORE the
            // string dispatch below — decimal runtime values are canonical
            // strings, and without this branch `+` would concatenate them.
            if (isDecimal)
            {
                return ApplyDecimalArithmetic(op, operands);
            }
            // `+` with any string operand concatenates every operand.
            if (op == ArithmeticOpKind.Addition)
            {
                bool allNull = numeric == null;
                foreach (var o in operands)
                {
                    if (o is string)
                        return Concatenate(operands);
                    allNull &= o == null;
                }
                if (allNull)
                    return string.Empty;
            }
            // Numeric path. Coerce every operand to double; ints round-trip.
            double folded = RoundArithmetic(ToArithmeticOperand(operands[0]), numeric);
            if (operands.Length == 1 && !IsArithmeticOp(op))
                throw new NSGetterRuntimeError($"Unknown arithmetic op '{op}'");
            for (int i = 1; i < operands.Length; i++)
            {
                folded = ApplyNumericArithmetic(op, folded, ToArithmeticOperand(operands[i]), numeric, isChecked);
            }
            return folded;
        }

        private static double ToArithmeticOperand(object? operand)
        {
            if (!TryAsDouble(operand, out double d))
            {
                throw new NSGetterRuntimeError(
                    $"Arithmetic operand is not numeric: {ReceiverTypeName(operand)}");
            }
            return d;
        }

        private static bool IsArithmeticOp(string op) =>
            op == ArithmeticOpKind.Addition
            || op == ArithmeticOpKind.Subtraction
            || op == ArithmeticOpKind.Multiplication
            || op == ArithmeticOpKind.Division
            || op == ArithmeticOpKind.Remainder;

        private static double ApplyNumericArithmetic(string op, double left, double right, ArithmeticNumeric? numeric, bool isChecked)
        {
            if (numeric == ArithmeticNumeric.Int)
                return ApplyInt32Arithmetic(op, left, right, isChecked);
            left = RoundArithmetic(left, numeric);
            right = RoundArithmetic(right, numeric);
            // Every ArithmeticOpKind is one character. Switching on it is a
            // jump table; a string switch compares the op to each case in turn.
            switch (op.Length == 1 ? op[0] : '\0')
            {
                case '+':
                    return RoundArithmetic(left + right, numeric);
                case '-':
                    return RoundArithmetic(left - right, numeric);
                case '*':
                    return RoundArithmetic(left * right, numeric);
                // A float divides by zero as IEEE 754 does, to an infinity or
                // NaN. Unstamped IR keeps throwing.
                case '/':
                    if (right == 0 && numeric != ArithmeticNumeric.Float)
                        throw new NeoRuntimeError(NeoErrorClass.NeoDivideByZeroError, "Division by zero");
                    return RoundArithmetic(left / right, numeric);
                case '%':
                    if (right == 0 && numeric != ArithmeticNumeric.Float)
                        throw new NeoRuntimeError(NeoErrorClass.NeoDivideByZeroError, "Modulo by zero");
                    return RoundArithmetic(left % right, numeric);
                default:
                    throw new NSGetterRuntimeError($"Unknown arithmetic op '{op}'");
            }
        }

        /// <summary>
        /// An int step (P127 §3.1): exact, and wrapped to 32 bits unless
        /// <paramref name="isChecked"/>, where leaving the range throws
        /// <c>NeoOverflowError</c>. An int has no -0.
        /// </summary>
        private static double ApplyInt32Arithmetic(string op, double left, double right, bool isChecked)
        {
            int a = NeoInt32.Wrap(left);
            int b = NeoInt32.Wrap(right);
            switch (op.Length == 1 ? op[0] : '\0')
            {
                case '+':
                    return NeoInt32.Add(a, b, isChecked);
                case '-':
                    return NeoInt32.Subtract(a, b, isChecked);
                case '*':
                    return NeoInt32.Multiply(a, b, isChecked);
                case '/':
                    return NeoInt32.Divide(a, b);
                case '%':
                    return NeoInt32.Remainder(a, b);
                default:
                    throw new NSGetterRuntimeError($"Unknown arithmetic op '{op}'");
            }
        }

        /// <summary>A float step rounds to 32 bits, as Unity's own float math does.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double RoundArithmetic(double value, ArithmeticNumeric? numeric) =>
            numeric == ArithmeticNumeric.Float ? (float)value : value;

        // ---------------------------------------------------------------
        // Decimal support (specs/decimal-member.md decision 7 / §6.4).
        // Decimal values travel through the evaluator as canonical decimal
        // strings; all math routes through NeoDecimalMath (the BigInteger
        // core shared with the web's decimal-math.ts via the parity
        // fixture) — native System.Decimal arithmetic is never used here.
        // ---------------------------------------------------------------

        /// <summary>
        /// True when <paramref name="value"/> is a runtime number — the C#
        /// analog of the TS evaluator's <c>typeof value === "number"</c>
        /// guard at the Int→Decimal widening seams.
        /// </summary>
        private static bool IsRuntimeNumber(object? value)
        {
            return value is double or float or int or long or short;
        }

        /// <summary>
        /// Coerces a decimal-stamped operand to a canonical decimal string
        /// (mirror of the TS evaluator's <c>coerceDecimalOperand</c>).
        /// Integer numbers widen exactly (`int` operands in mixed
        /// expressions); strings must already be canonical (they always are
        /// when produced by decimal-typed pointers or ops). Internal so
        /// <see cref="NeoDialogueActionEvaluator"/> reuses the identical
        /// seam for EditMember assignment.
        /// </summary>
        internal static string CoerceDecimalOperand(object? value, string context)
        {
            if (value is string text)
            {
                if (NeoDecimalValues.GetViolation(text) != NeoDecimalValues.Violation.None)
                {
                    throw new NSGetterRuntimeError(
                        $"Decimal {context} operand is not a canonical decimal string: \"{text}\"");
                }
                return text;
            }
            if (TryAsDouble(value, out double number))
            {
                if (double.IsNaN(number))
                {
                    throw new NSGetterRuntimeError(
                        $"Decimal {context} operand is NaN; convert explicitly with ToDecimal(digits).");
                }
                if (double.IsInfinity(number))
                {
                    throw new NSGetterRuntimeError(
                        $"Decimal {context} operand is not finite; convert explicitly with ToDecimal(digits).");
                }
                if (!NeoNumbers.IsWhole(number))
                {
                    throw new NSGetterRuntimeError(
                        $"Decimal {context} operand {number.ToString(CultureInfo.InvariantCulture)} is not an integer; convert explicitly with ToDecimal(digits).");
                }
                if (System.Math.Abs(number) > 9007199254740991d)
                {
                    throw new NSGetterRuntimeError(
                        $"Decimal {context} operand {number.ToString(CultureInfo.InvariantCulture)} exceeds the exactly-representable integer range; convert explicitly with ToDecimal(digits).");
                }
                return ((long)number).ToString(CultureInfo.InvariantCulture);
            }
            throw new NSGetterRuntimeError(
                $"Decimal {context} operand is not numeric: {ReceiverTypeName(value)}");
        }

        private static string ApplyDecimalArithmetic(string op, object?[] operands)
        {
            var decimals = new string[operands.Length];
            for (int i = 0; i < operands.Length; i++)
            {
                decimals[i] = CoerceDecimalOperand(operands[i], "arithmetic");
            }
            // The operators throw NeoOverflowError themselves (P127 §3.4).
            switch (op)
            {
                case ArithmeticOpKind.Addition:
                    {
                        string acc = decimals[0];
                        for (int i = 1; i < decimals.Length; i++)
                            acc = NeoDecimalMath.Add(acc, decimals[i]);
                        return acc;
                    }
                case ArithmeticOpKind.Subtraction:
                    {
                        string acc = decimals[0];
                        for (int i = 1; i < decimals.Length; i++)
                            acc = NeoDecimalMath.Subtract(acc, decimals[i]);
                        return acc;
                    }
                case ArithmeticOpKind.Multiplication:
                    {
                        string acc = decimals[0];
                        for (int i = 1; i < decimals.Length; i++)
                            acc = NeoDecimalMath.Multiply(acc, decimals[i]);
                        return acc;
                    }
                case ArithmeticOpKind.Division:
                    {
                        string acc = decimals[0];
                        for (int i = 1; i < decimals.Length; i++)
                            acc = NeoDecimalMath.Divide(acc, decimals[i]);
                        return acc;
                    }
                case ArithmeticOpKind.Remainder:
                    {
                        string acc = decimals[0];
                        for (int i = 1; i < decimals.Length; i++)
                            acc = NeoDecimalMath.Remainder(acc, decimals[i]);
                        return acc;
                    }
                default:
                    throw new NSGetterRuntimeError(
                        $"Decimal '{op}' is not supported at runtime.");
            }
        }

        /// <summary>
        /// <see cref="EvalBooleanExpression"/> for a statement's test. The
        /// usual one, a lone comparison, skips the connective's frame.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool EvalStatementCondition(BooleanExpression expression, NeoScriptScope scope, Context ctx) =>
            expression.connective is null
                ? EvalCondition(expression.condition, scope, ctx)
                : EvalBooleanExpression(expression, scope, ctx);

        internal static bool EvalBooleanExpression(
            BooleanExpression expression,
            NeoScriptScope scope,
            Context ctx)
        {
            bool head = EvalCondition(expression.condition, scope, ctx);
            if (expression.connective is null)
                return head;
            // The first character tells the two LogicalOpKinds apart, without
            // comparing the operator string to each.
            string? type = expression.connective.type;
            switch (type is { Length: 2 } ? type[0] : '\0')
            {
                case '&':
                    return head && EvalBooleanExpression(expression.connective.to, scope, ctx);
                case '|':
                    return head || EvalBooleanExpression(expression.connective.to, scope, ctx);
                default:
                    throw new NSGetterRuntimeError(
                        $"Unknown logical operator '{expression.connective.type}'");
            }
        }

        /// <summary>
        /// A comparison only reads its operands, so an array literal (an enum
        /// value, say) is unwrapped once per pointer instead of per evaluation.
        /// Elsewhere every evaluation must yield a fresh array: array identity
        /// carries list provenance.
        /// </summary>
        private static object? EvaluateComparand(Pointer pointer, NeoScriptScope scope, Context ctx, out double number)
        {
            if (pointer is ValuePointer { primitiveResolved: false, value: { value: JArray items } literal } vp
                && literal.typeInfo.type != MemberKind.NSAction
                && literal.typeInfo is not EnumTypeInfo { enumId: NeoPrimitiveConformance.NumberStylesEnumId })
            {
                number = 0;
                if (vp.comparand is null)
                {
                    vp.comparand = UnwrapJToken(items);
                    if (literal.typeInfo is EnumTypeInfo && vp.comparand is object?[] enumValue)
                        MarkEnumValue(enumValue);
                }
                return vp.comparand;
            }
            return EvaluateOperand(pointer, scope, ctx, out number);
        }

        // Only narrow the dependency for a direct getter or a plain
        // integer sum. Checked arithmetic must still throw on overflow.
        private static NeoClient.DependencyEdge? ComparisonInput(Context ctx, NeoScriptScope scope, int start, Pointer left)
        {
            if (left is OperationPointer
                {
                    operation: ArithmeticOperation
                    { arithmetic: { code: ArithmeticCode.IntAdd, pointers: { Length: 2 } inputs } }
                }
                && inputs[1] is VariablePointer or ValuePointer)
                left = inputs[0];
            if (left is not CallGetterPointer { receiver.pointer: VariablePointer receiver, interfaceMember: null } getter
                || !scope.TryGetValue(receiver.variableId, out object? value)
                || value is null || !ctx.TryRowReference(value, out var row))
                return null;
            return ctx.client.OrderInput(start, GetterMemoKeyOf(row, getter.memberId, ctx));
        }

        private static bool EvalTypeTest(IsCheckPointer test, NeoScriptScope scope, Context ctx)
        {
            object? value = EvalPointer(test.pointer, scope, ctx);
            if (test.bindingId is { } binding)
            {
                object? bound = IsCheckBinding(value, test.checkType);
                if (!scope.TrySetOwnSlot(binding, ref test.runtimeBinding, bound))
                    scope.SetLocal(binding, bound);
            }
            return RuntimeTypeCheck(value, test.checkType, ctx, site: test.site);
        }

        private static bool EvalCondition(
            Condition condition,
            NeoScriptScope scope,
            Context ctx)
        {
            ComparisonOp op = ComparisonOf(condition);
            // A nested boolean compiles to `(expression) == true`: its own value.
            if (condition.tested is { } tested)
                return EvalBooleanExpression(tested, scope, ctx);
            if (!condition.plain)
            {
                if (condition.enumOption is not null)
                    return EvalEnumCondition(condition, op, scope, ctx);
                object? first = EvaluateComparand(condition.operand1, scope, ctx, out double firstNumber);
                object? second = EvaluateComparand(condition.operand2, scope, ctx, out double secondNumber);
                return CompareOperands(condition, op, first, firstNumber, second, secondNumber, ctx);
            }
            if (condition.operand1 is IsCheckPointer { source: null } test
                && condition.operand2 is ValuePointer { primitiveResolved: true, primitive: bool match }
                && op is ComparisonOp.EqualTo or ComparisonOp.DoesNotEqual)
                return (EvalTypeTest(test, scope, ctx) == match) == (op == ComparisonOp.EqualTo);
            int start = op is ComparisonOp.LessThan or ComparisonOp.GreaterThanOrEqualTo
                or ComparisonOp.GreaterThan or ComparisonOp.LessThanOrEqualTo ? ctx.client.BeginOrderTest() : -1;
            object? left = EvaluateOperand(condition.operand1, scope, ctx, out double leftNumber);
            if (left is bool flag && condition.operand2 is ValuePointer { primitiveResolved: true, primitive: bool expected }
                && op is ComparisonOp.EqualTo or ComparisonOp.DoesNotEqual)
                return (flag == expected) == (op == ComparisonOp.EqualTo);
            var input = start >= 0 ? ComparisonInput(ctx, scope, start, condition.operand1) : null;
            object? right = EvaluateOperand(condition.operand2, scope, ctx, out double rightNumber);
            if (input is not null && ArithmeticValue.IsNumeric(left) && ArithmeticValue.IsNumeric(right))
                input.ObserveOrder(ArithmeticValue.NumberOf(left, leftNumber), ArithmeticValue.NumberOf(right, rightNumber), op);
            if (!ArithmeticValue.IsBare(left) || !ArithmeticValue.IsBare(right))
            {
                // Text is the usual operand that is not a number.
                if (left is string leftText && right is string rightText && !condition.reference)
                {
                    if (op == ComparisonOp.EqualTo)
                        return leftText == rightText;
                    if (op == ComparisonOp.DoesNotEqual)
                        return leftText != rightText;
                }
                return CompareOperands(condition, op, left, leftNumber, right, rightNumber, ctx);
            }
            // The usual comparison: two unboxed numbers. IEEE comparisons
            // preserve NaN and equal infinities.
            return op == ComparisonOp.Unknown
                ? CompareOperands(condition, op, left, leftNumber, right, rightNumber, ctx)
                : CompareNumbers(op, leftNumber, rightNumber);
        }

        internal static bool CompareNumbers(ComparisonOp op, double leftNumber, double rightNumber)
        {
            switch (op)
            {
                case ComparisonOp.EqualTo:
                    return leftNumber == rightNumber;
                case ComparisonOp.DoesNotEqual:
                    return leftNumber != rightNumber;
                case ComparisonOp.GreaterThan:
                    return leftNumber > rightNumber;
                case ComparisonOp.GreaterThanOrEqualTo:
                    return leftNumber >= rightNumber;
                case ComparisonOp.LessThan:
                    return leftNumber < rightNumber;
                case ComparisonOp.LessThanOrEqualTo:
                    return leftNumber <= rightNumber;
                default:
                    throw new ArgumentOutOfRangeException(nameof(op));
            }
        }

        /// <summary>
        /// A value compared to an enum literal for equality. The compiler
        /// typed the other operand as the enum, so its value aliases no
        /// collection: a local reads as its slot holds it, and the literal
        /// settles which equality applies.
        /// </summary>
        private static bool EvalEnumCondition(Condition condition, ComparisonOp op, NeoScriptScope scope, Context ctx)
        {
            Pointer other = ReferenceEquals(condition.enumOption, condition.operand1)
                ? condition.operand2
                : condition.operand1;
            object? option = EvaluateComparand(condition.enumOption!, scope, ctx, out _);
            object? value = other is VariablePointer local && scope.TryReadOwnValue(local, out object? own)
                ? NeoOutReference.Value(own)
                : EvaluateComparand(other, scope, ctx, out _);
            bool equal = value is object?[] selected
                ? EnumValueEquals(selected, option!)
                : JsEqual(value, option, ctx);
            return op == ComparisonOp.EqualTo ? equal : !equal;
        }

        /// <summary><see cref="EvalCondition"/> over its evaluated operands.</summary>
        private static bool CompareOperands(
            Condition condition,
            ComparisonOp op,
            object? left,
            double leftNumber,
            object? right,
            double rightNumber,
            Context ctx)
        {
            if (condition.operandType is { } operandType && op is ComparisonOp.EqualTo or ComparisonOp.DoesNotEqual)
            {
                bool equal = PredefinedEquality(EqualityOperandBinding(operandType, ctx),
                    ArithmeticValue.Box(left, leftNumber), ArithmeticValue.Box(right, rightNumber), ctx);
                return op == ComparisonOp.EqualTo ? equal : !equal;
            }
            if (condition.@delegate && op is ComparisonOp.EqualTo or ComparisonOp.DoesNotEqual)
            {
                object? first = ArithmeticValue.Box(left, leftNumber);
                object? second = ArithmeticValue.Box(right, rightNumber);
                bool equal = first is null || second is null ? first is null && second is null
                    : DelegateEquals((NeoDelegateValue)first, (NeoDelegateValue)second, ctx);
                return op == ComparisonOp.EqualTo ? equal : !equal;
            }
            if (condition.isDecimal != true && ArithmeticValue.IsNumeric(left) && ArithmeticValue.IsNumeric(right))
            {
                // IEEE comparisons preserve NaN and equal infinities without boxing.
                leftNumber = ArithmeticValue.NumberOf(left, leftNumber);
                rightNumber = ArithmeticValue.NumberOf(right, rightNumber);
                if (op != ComparisonOp.Unknown)
                    return CompareNumbers(op, leftNumber, rightNumber);
            }
            var a = ArithmeticValue.Box(left, leftNumber);
            var b = ArithmeticValue.Box(right, rightNumber);
            // Lifted relational operators return false for either null operand.
            if ((a is null || b is null) && op is ComparisonOp.GreaterThan or ComparisonOp.GreaterThanOrEqualTo or ComparisonOp.LessThan or ComparisonOp.LessThanOrEqualTo)
                return false;
            // Decimal comparisons are exact and scale-blind ("1.10" == "1.1").
            if (condition.isDecimal == true)
            {
                bool aIsNull = a is null;
                bool bIsNull = b is null;
                if (aIsNull || bIsNull)
                {
                    switch (op)
                    {
                        case ComparisonOp.EqualTo:
                            return aIsNull && bIsNull;
                        case ComparisonOp.DoesNotEqual:
                            return !(aIsNull && bIsNull);
                        default:
                            return false;
                    }
                }
                int comparison = NeoDecimalMath.Compare(
                    CoerceDecimalOperand(a, "comparison"),
                    CoerceDecimalOperand(b, "comparison"));
                switch (op)
                {
                    case ComparisonOp.EqualTo:
                        return comparison == 0;
                    case ComparisonOp.DoesNotEqual:
                        return comparison != 0;
                    case ComparisonOp.GreaterThan:
                        return comparison > 0;
                    case ComparisonOp.GreaterThanOrEqualTo:
                        return comparison >= 0;
                    case ComparisonOp.LessThan:
                        return comparison < 0;
                    case ComparisonOp.LessThanOrEqualTo:
                        return comparison <= 0;
                    default:
                        throw new NSGetterRuntimeError(
                            $"Unknown comparison operator '{condition.type}'");
                }
            }
            switch (op)
            {
                case ComparisonOp.EqualTo:
                    return condition.reference ? ReferenceEqual(a, b, ctx) : PrimitiveOperatorEqual(a, b, ctx);
                case ComparisonOp.DoesNotEqual:
                    return condition.reference ? !ReferenceEqual(a, b, ctx) : !PrimitiveOperatorEqual(a, b, ctx);
                case ComparisonOp.GreaterThan:
                    return NumericCompare(a, b) > 0;
                case ComparisonOp.GreaterThanOrEqualTo:
                    return NumericCompare(a, b) >= 0;
                case ComparisonOp.LessThan:
                    return NumericCompare(a, b) < 0;
                case ComparisonOp.LessThanOrEqualTo:
                    return NumericCompare(a, b) <= 0;
                default:
                    throw new NSGetterRuntimeError(
                        $"Unknown comparison operator '{condition.type}'");
            }
        }

        // <see cref="ValueOperatorEqual"/>, which compares two strings or two
        // booleans, the usual operands, only after its other kinds.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool PrimitiveOperatorEqual(object? a, object? b, Context ctx)
        {
            if (a is string left && b is string right)
                return left == right;
            if (a is bool first && b is bool second)
                return first == second;
            return ValueOperatorEqual(a, b, ctx);
        }

        // The operator parsed once per condition: a string switch compares
        // it to each case in turn on every evaluation.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ComparisonOp ComparisonOf(Condition condition)
        {
            if (condition.comparison != ComparisonOp.Unresolved)
                return condition.comparison;
            return ResolveComparison(condition);
        }

        private static ComparisonOp ResolveComparison(Condition condition)
        {
            ComparisonOp op = condition.type switch
            {
                OperatorKind.EqualTo => ComparisonOp.EqualTo,
                OperatorKind.DoesNotEqual => ComparisonOp.DoesNotEqual,
                OperatorKind.GreaterThan => ComparisonOp.GreaterThan,
                OperatorKind.GreaterThanOrEqualTo => ComparisonOp.GreaterThanOrEqualTo,
                OperatorKind.LessThan => ComparisonOp.LessThan,
                OperatorKind.LessThanOrEqualTo => ComparisonOp.LessThanOrEqualTo,
                _ => ComparisonOp.Unknown,
            };
            // Comparing a boolean to the literal true through the general
            // path boxes it and yields the same boolean.
            if (op == ComparisonOp.EqualTo
                && condition is { operandType: null, @delegate: false, reference: false }
                && condition.isDecimal != true
                && condition.operand1 is OperationPointer { source: null, operation: BooleanOperation nested }
                && condition.operand2 is ValuePointer { value: { typeInfo: { type: MemberKind.Bool }, value: JValue { Type: JTokenType.Boolean } literal } }
                && (bool)literal)
            {
                condition.tested = nested.expression;
            }
            // An array literal operand unwraps once (EvaluateComparand), and
            // typed, delegate and decimal comparisons box their operands.
            condition.plain = condition is { operandType: null, @delegate: false }
                && condition.isDecimal != true
                && condition.operand1 is not ValuePointer { value: { value: JArray } }
                && condition.operand2 is not ValuePointer { value: { value: JArray } };
            if (op is ComparisonOp.EqualTo or ComparisonOp.DoesNotEqual
                && condition is { operandType: null, @delegate: false, reference: false }
                && condition.isDecimal != true)
            {
                condition.enumOption = IsEnumLiteral(condition.operand2) ? condition.operand2
                    : IsEnumLiteral(condition.operand1) ? condition.operand1
                    : null;
            }
            return condition.comparison = op;
        }

        // The literals EvaluateComparand unwraps once and marks as enum values.
        private static bool IsEnumLiteral(Pointer pointer) =>
            pointer is ValuePointer { value: { value: JArray, typeInfo: EnumTypeInfo { enumId: not NeoPrimitiveConformance.NumberStylesEnumId } } };

        // ---------------------------------------------------------------
        // Functions — 6 kinds
        // ---------------------------------------------------------------

        /// <summary>
        /// P43 §6.1 — evaluates <c>new Foo(Named: …) { X = … }</c> against a
        /// class that declares constructors.
        ///
        /// <para>Every piece of metadata — the class, the merged schema behind
        /// the call-site fields, the resolved overload, its parameter names,
        /// and the whole base chain — is validated before a single argument or
        /// field expression runs, so stale IR cannot trigger argument side
        /// effects. This is the same ordering invariant the
        /// <c>classConstructor</c> arm establishes.</para>
        /// </summary>
        private static object? EvalDeclaredConstructor(
            DeclaredConstructorInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            NeoGeneratedTypesSupport.ConstructionSiteBuffers buffers =
                info.buffers ??= new NeoGeneratedTypesSupport.ConstructionSiteBuffers();
            if (!buffers.TryRent())
                return EvalDeclaredConstructor(info, null, scope, ctx);
            try
            {
                return EvalDeclaredConstructor(info, buffers, scope, ctx);
            }
            finally
            {
                buffers.Return();
            }
        }

        /// <param name="buffers">The site's rented buffers, or null to build fresh ones.</param>
        private static object? EvalDeclaredConstructor(
            DeclaredConstructorInfo info,
            NeoGeneratedTypesSupport.ConstructionSiteBuffers? buffers,
            NeoScriptScope scope,
            Context ctx)
        {
            IReadOnlyList<NeoGeneratedTypesSupport.RuntimeConstructorField> fields =
                buffers?.Fields(info.fields)
                ?? NeoGeneratedTypesSupport.ConstructionSiteBuffers.NewFields(info.fields);
            ClassTypeInfo classInfo = CloseConstructionFunctionArguments(info.schemaClassInfo, ctx);
            ctx.TryGetConstructionClassContext(
                info.schemaClassInfo,
                out IReadOnlyDictionary<string, TypeBinding>?
                    replayClassArguments,
                out IReadOnlyDictionary<string, TypeBinding>?
                    replayGenericBindings,
                out IReadOnlyDictionary<string, NeoGenericEnvEntry>?
                    slotOwnerEnv);
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? enclosingEnv =
                replayClassArguments is null
                    ? EnclosingGenericEnv(classInfo, ctx)
                    : null;
            bool cacheable = replayClassArguments is null
                && replayGenericBindings is null
                && enclosingEnv is null
                && ReferenceEquals(classInfo, info.schemaClassInfo);
            if (!cacheable
                || !NeoGeneratedTypesSupport.TryGetResolvedSite(
                    ctx.client, info, ref info.resolvedSite, out NeoGeneratedTypesSupport.NeoResolvedDeclaredConstructor resolved)
                || resolved.metadata.replayStoredInstance != ctx.IsEvaluatingInitializer)
            {
                var argumentNames = new List<string>(info.args.Length);
                foreach (DeclaredConstructorArgument argument in info.args)
                {
                    argumentNames.Add(argument.name);
                }
                try
                {
                    resolved = NeoGeneratedTypesSupport.ResolveDeclaredConstructor(
                        ctx.client,
                        classInfo,
                        info.constructorId,
                        argumentNames,
                        fields,
                        replayClassArguments,
                        replayGenericBindings,
                        replayStoredInstance: ctx.IsEvaluatingInitializer,
                        enclosingEnv: enclosingEnv,
                        slotOwnerEnv: slotOwnerEnv);
                }
                catch (Exception error)
                    when (error is InvalidOperationException
                        || error is ArgumentException)
                {
                    throw new NSGetterRuntimeError(
                        $"Declared constructor failed: {error.Message}",
                        error);
                }
                if (cacheable)
                    NeoGeneratedTypesSupport.CacheResolvedSite(ctx.client, info, ref info.resolvedSite, resolved);
            }

            object?[] argumentValues = buffers?.Arguments(resolved) ?? resolved.NewArgumentValues();
            // P130 §4: while a root materializes, each argument carries its
            // own reads into the parameter it binds, not into this step.
            bool[]? argumentTaint = NeoClient.MeasuresReads ? new bool[argumentValues.Length] : null;
            for (int i = 0; i < info.args.Length; i++)
            {
                NeoClient.LocalTaint taint = argumentTaint is null ? default : NeoClient.BeginLocalTaint();
                argumentValues[resolved.argumentPositions[i]] = EvalConstructorInput(
                    info.args[i].valuePointer,
                    scope,
                    ctx);
                if (argumentTaint is not null)
                    argumentTaint[resolved.argumentPositions[i]] = NeoClient.EndValueTaint(taint);
            }
            if (argumentTaint is not null)
                NeoClient.NoteArgumentTaint(argumentValues, argumentTaint);

            try
            {
                return ConstructDeclared(
                    resolved,
                    argumentValues,
                    fields,
                    ctx,
                    fields.Count == 0 ? null : FieldValueEvaluator(info, fields, scope),
                    replayClassArguments is not null || replayGenericBindings is not null);
            }
            catch (Exception error)
                when (error is InvalidOperationException
                    || error is ArgumentException)
            {
                throw new NSGetterRuntimeError(
                    $"Declared constructor failed: {error.Message}",
                    error);
            }
        }

        /// <summary>
        /// Writable-context spec §7. The arguments a constructor body's own
        /// frame bound to its declared List, Set or Dictionary parameters, or
        /// null when it has none.
        /// </summary>
        internal static object[]? ConstructorCollectionArguments(FunctionArgumentTypeInfo[]? parameters, object?[] values)
        {
            if (parameters is null)
                return null;
            int count = 0;
            for (int i = 0; i < values.Length && i < parameters.Length; i++)
            {
                if (values[i] is not null && IsCollectionParameter(parameters[i]))
                    count++;
            }
            if (count == 0)
                return null;
            var arguments = new object[count];
            count = 0;
            for (int i = 0; i < values.Length && i < parameters.Length; i++)
            {
                if (values[i] is { } value && IsCollectionParameter(parameters[i]))
                    arguments[count++] = value;
            }
            return arguments;
        }

        /// <summary>
        /// Writable-context spec §7. The value <paramref name="target"/>
        /// stores: its own copy of one of the constructor body's collection
        /// arguments when it owns its collection. Only an assignment in the
        /// body's own frame copies; a function the body calls stores what it
        /// is given. A <c>Reference&lt;…&gt;</c> or Lookup selection stays a
        /// reference edge.
        /// </summary>
        internal static object? OwnedConstructorArgument(object? value, WriteTarget target, Context ctx)
        {
            if (value is null || ctx.constructorArguments is not { } arguments)
                return value;
            string? memberId = target.pointer switch
            {
                KeyOfPointer keyOf => keyOf.memberId,
                StaticMemberPointer staticMember => staticMember.memberId,
                _ => null,
            };
            if (memberId is not null
                && ctx.client.members.TryGetValue(memberId, out Member? member)
                && member is LookupMember)
                return value;
            TypeInfo type = target.typeInfo;
            bool owning = type switch
            {
                CollectionTypeInfo { type: MemberKind.List or MemberKind.Set or MemberKind.Dictionary } => true,
                LookupTypeInfo { collectionMemberId: null, collectionValueId: null } => true,
                _ => false,
            };
            if (!owning)
                return value;
            // A Set argument reads as the runtime set over its entries.
            object? source = value is RuntimeSet set ? set.Source : null;
            foreach (object argument in arguments)
            {
                if (ReferenceEquals(argument, value)
                    || source is not null && ReferenceEquals(argument, source)
                    || argument is RuntimeSet held && ReferenceEquals(held.Source, value))
                    return CopiedConstructorArgument(value, type, ctx);
            }
            return value;
        }

        /// <summary>A List, Set or Dictionary parameter; a <c>Set&lt;T&gt;</c> is a multi Lookup.</summary>
        private static bool IsCollectionParameter(FunctionArgumentTypeInfo parameter) =>
            parameter.type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary
            || parameter.type == MemberKind.Lookup && parameter.entryTypeInfo is not null;

        /// <summary>
        /// Writable-context spec §7. The constructor's own copy of a
        /// collection argument, as a generated C# constructor rematerializes
        /// an <c>IEnumerable</c>: nested collections are copied too, and a
        /// Class entry keeps its identity for the ownership rules to decide
        /// where the copy is stored.
        /// </summary>
        private static object? CopiedConstructorArgument(object? value, TypeInfo type, Context ctx)
        {
            if (value is null)
                return null;
            if (TupleElementsOf(type) is { } elementTypes)
                return value is RuntimeTuple tuple ? CopiedTuple(tuple, elementTypes, ctx) : value;
            if (CollectionEntryTypeOf(type) is not { } entryType)
                return value;
            object? collection = RuntimeCollection(value, ctx);
            if (collection is RuntimeSet set)
                return CopiedRuntimeSet(set, ctx);
            // A Lookup that is no Set holds the ids it selects.
            if (type.type == MemberKind.Lookup)
                return value;
            if (collection is RuntimeDictionary dictionary)
                return CopiedRuntimeDictionary(dictionary, entryType, type, ctx);
            if (collection is IDictionary<string, object?> source)
            {
                var entries = DictionaryCopyTarget(collection, source.Count, ctx);
                var cursor = new CollectionCursor(collection, ctx);
                try
                {
                    while (cursor.MoveNextUnresolved())
                        AddProjectedEntry(entries, cursor.Key, CopiedConstructorArgument(cursor.ResolveEntry(ctx), entryType, ctx));
                }
                catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                finally { cursor.Dispose(); }
                return CreatedCollection(KeepDerived(entries, null, values: true), MemberKind.Dictionary, entryType, ctx, KeyEnumIdOf(type), (NeoTypeRules.Plain(type) as CollectionTypeInfo)?.keyTypeInfo);
            }
            if (collection is not object?[] array)
                return value;
            var list = new object?[array.Length];
            int count = 0;
            var listCursor = new CollectionCursor(collection, ctx);
            try
            {
                while (listCursor.MoveNextUnresolved())
                    list[count++] = CopiedConstructorArgument(listCursor.ResolveEntry(ctx), entryType, ctx);
            }
            catch (Exception error) when (listCursor.CaptureFailure(error)) { throw; }
            finally { listCursor.Dispose(); }
            return CreatedCollection(KeepDerived(list, null, values: true), MemberKind.List, entryType, ctx);
        }

        private static TypeInfo? CollectionEntryTypeOf(TypeInfo type) => type switch
        {
            CollectionTypeInfo collection => collection.entryTypeInfo,
            LookupTypeInfo lookup => lookup.entryTypeInfo,
            FunctionArgumentTypeInfo parameter when IsCollectionParameter(parameter) => parameter.entryTypeInfo,
            _ => null,
        };

        private static TupleElementTypeInfo[]? TupleElementsOf(TypeInfo type) => type switch
        {
            TupleTypeInfo tuple => tuple.elements,
            FunctionArgumentTypeInfo { type: MemberKind.Tuple } parameter => parameter.elements,
            _ => null,
        };

        private static string? KeyEnumIdOf(TypeInfo type) => type switch
        {
            CollectionTypeInfo collection => collection.keyEnumId,
            FunctionArgumentTypeInfo parameter => parameter.keyEnumId,
            _ => null,
        };

        private static RuntimeTuple CopiedTuple(RuntimeTuple tuple, TupleElementTypeInfo[] elementTypes, Context ctx)
        {
            object?[]? elements = null;
            for (int i = 0; i < tuple.Count; i++)
            {
                object? copy = i < elementTypes.Length
                    ? CopiedConstructorArgument(tuple[i], elementTypes[i].typeInfo, ctx)
                    : tuple[i];
                if (ReferenceEquals(copy, tuple[i]))
                    continue;
                elements ??= tuple.ToArray();
                elements[i] = copy;
            }
            return elements is null ? tuple : new RuntimeTuple(elements, tuple.TypeInfo, ctx);
        }

        /// <summary>A Set's copy under its own comparer.</summary>
        private static RuntimeSet CopiedRuntimeSet(RuntimeSet set, Context ctx)
        {
            if (set is { Table: { } table, Equality: { } equality })
                return KeepDerived(
                    new RuntimeSet(NeoHashTable<object?, object?>.CopySet(table, preserveHashes: true, comparer: equality), equality),
                    CollectionEntryMember(set, ctx),
                    true);
            var entries = new object?[set.Count];
            int count = 0;
            var cursor = new CollectionCursor(set, ctx);
            try
            {
                while (cursor.MoveNextUnresolved())
                    entries[count++] = cursor.ResolveEntry(ctx);
            }
            catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
            finally { cursor.Dispose(); }
            return MakeRuntimeSet(entries, set.Reference, set.EnumEntries, ctx, decimalEntries: set.DecimalEntries);
        }

        /// <summary>
        /// A Dictionary's copy under its own comparer. Nested collections are
        /// copied as each entry is inserted: the copy never holds the source's
        /// own entry, so the caller's dictionary keeps writing to its own.
        /// </summary>
        private static object CopiedRuntimeDictionary(RuntimeDictionary dictionary, TypeInfo entryType, TypeInfo type, Context ctx)
        {
            RuntimeDictionary copy;
            if (CollectionEntryTypeOf(entryType) is null && TupleElementsOf(entryType) is null)
            {
                copy = new RuntimeDictionary(
                    dictionary.Equality,
                    NeoHashTable<object?, object?>.CopyDictionary(dictionary.Table, dictionary.Equality, dictionary.Equality.KeyText, sameComparer: true));
            }
            else
            {
                copy = new RuntimeDictionary(dictionary.Equality, dictionary.Count);
                var cursor = new CollectionCursor(dictionary, ctx);
                try
                {
                    while (cursor.MoveNextUnresolved())
                        copy.AddKey(cursor.Key, CopiedConstructorArgument(cursor.ResolveEntry(ctx), entryType, ctx));
                }
                catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                finally { cursor.Dispose(); }
            }
            return CreatedCollection(KeepDerivedOf(dictionary, copy, entryType), MemberKind.Dictionary, entryType, ctx, KeyEnumIdOf(type), (NeoTypeRules.Plain(type) as CollectionTypeInfo)?.keyTypeInfo);
        }

        // Both constructor paths can capture an entry before its previous
        // owner publishes the removal. Settle only a collection containing
        // that entry, before the constructor can copy it into another store.
        private static object? EvalConstructorInput(Pointer pointer, NeoScriptScope scope, Context ctx)
        {
            object? value = EvalPointer(pointer, scope, ctx);
            ObserveTransferredEntries(value, ctx);
            return value;
        }

        internal static void ObserveTransferredEntries(object? value, Context ctx)
        {
            if (!ctx.client.HoldsScriptReleases)
                return;
            bool Released(object? item) => item is NeoObjectRecord { valueId: { } id } record
                && ctx.client.CommitRemovedScriptReference(record.valueOwnership, id);
            if (value is object?[] list)
            {
                foreach (object? entry in list)
                    if (Released(entry))
                        break;
            }
            else if (value is RuntimeDictionary dictionary)
            {
                foreach (int slot in dictionary.Table.Slots())
                    if (Released(dictionary.Table.ValueAt(slot)))
                        break;
            }
        }

        /// <summary>
        /// P43 §6.1 step 4 — the call-site initializer block is evaluated
        /// AFTER the body, as in C# where an object initializer's expressions
        /// run once the constructor has returned. Handing construction a thunk
        /// instead of pre-evaluated values is what keeps that order:
        /// evaluating earlier would make a field expression read pre-body
        /// state. Its own method because C# allocates a closure where its
        /// captures are declared, and most constructions supply no fields.
        /// </summary>
        private static Action<Context, int> FieldValueEvaluator(
            DeclaredConstructorInfo info,
            IReadOnlyList<NeoGeneratedTypesSupport.RuntimeConstructorField> fields,
            NeoScriptScope scope) => (constructionCtx, index) =>
        {
            NeoClient.LocalTaint taint = NeoClient.BeginLocalTaint();
            fields[index].value = EvalConstructorInput(info.fields[index].valuePointer, scope, constructionCtx);
            fields[index].readMutable = NeoClient.EndValueTaint(taint);
        };

        /// <summary>
        /// The construction-frame label for a class id: its schema name, which
        /// is what the TypeScript evaluator pushes and therefore what the
        /// shared depth-cap diagnostic prints. Falls back to the id when the
        /// class is unresolvable, so a diagnostic never becomes a second
        /// failure.
        /// </summary>
        private static string ConstructedClassLabel(Context ctx, string classId)
        {
            return ctx.client.TryGetClass(classId, out NeoSchemaClass? schemaClass)
                ? schemaClass!.name
                : classId;
        }

        /// <summary>
        /// P67 §4.1 through the IR. Thin dispatch into
        /// <see cref="NeoVariantSupport"/> so the typed
        /// <see cref="NeoVariant{T}"/> handle and the evaluator run one
        /// implementation of the construction order, not two.
        /// </summary>
        private static object? EvalVariantInitialize(
            FunctionVariantInitializeInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            NeoVariantReference reference = RequireVariantReference(
                EvalPointer(info.variantPointer, scope, ctx),
                "Initialize");
            try
            {
                VariantRecord? record = NeoVariantSupport.ResolveRecord(
                    ctx.client,
                    reference.classId,
                    reference.variantId);
                (object? lookupRow, string? lookupRowValueId) =
                    ResolveVariantLookupRow(
                        info.rowPointer,
                        reference.rowValueId,
                        scope,
                        ctx);
                if (NeoVariantSupport.TryInitializeRow(ctx.client, record, lookupRow, lookupRowValueId) is { } created)
                {
                    ctx.allocationTracker.RegisterSessionRoot(ctx.client, created.id);
                    return TrackAndUnwrap(created, ctx, NeoValueOwnership.Session, NeoVariantSupport.VariantMember(record, created));
                }
                NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(
                    ctx.client,
                    reference.classId,
                    record,
                    lookupRow,
                    lookupRowValueId);
                MemberValue? row = node.value;
                if (row is null)
                {
                    throw new NSGetterRuntimeError(
                        "Variant Initialize produced no backing row.");
                }
                ctx.allocationTracker.RegisterSessionRoot(ctx.client, row.id);
                return TrackAndUnwrap(row, ctx, NeoValueOwnership.Session, node.member);
            }
            catch (Exception error)
                when (error is InvalidOperationException
                    || error is ArgumentException)
            {
                throw new NSGetterRuntimeError(
                    $"Variant Initialize failed: {error.Message}",
                    error);
            }
        }

        private static bool EvalTileConvert(
            TileConvertPointer pointer,
            NeoScriptScope scope,
            Context ctx)
        {
            object? receiver = EvalPointer(pointer.receiverPointer, scope, ctx);
            if (receiver is null || FindRowReference(receiver, ctx) is not { } source)
                throw new NSGetterRuntimeError("Tile conversion receiver has no backing value row.");
            if (ctx.allocationTracker.IsAllocatedSessionRoot(source.valueId))
                return false;
            string? targetClassId = pointer.targetClassId;
            if (pointer.targetPointer is not null)
            {
                object? target = EvalPointer(pointer.targetPointer, scope, ctx);
                if (target is null || FindRowReference(target, ctx) is not { } targetRow)
                    throw new NSGetterRuntimeError("Tile conversion target has no backing class row.");
                targetClassId = ctx.client.TryGetValue(targetRow.ownership, targetRow.valueId, out ObjectMemberValue? targetValue)
                    ? targetValue.classId : null;
            }
            if (string.IsNullOrWhiteSpace(targetClassId))
                throw new NSGetterRuntimeError("Tile conversion target has no class.");
            try
            {
                ctx.client.ConvertTile(source.ownership, source.valueId, targetClassId!);
                if (ctx.client.TryGetValue(source.ownership, source.valueId, out ObjectMemberValue? converted))
                    RefreshCachedRowAfterWrite(converted, ctx, source.ownership);
                return true;
            }
            catch (NeoPlacementValidationException)
            {
                return false;
            }
            catch (Exception error) when (error is InvalidOperationException || error is ArgumentException)
            {
                throw new NSGetterRuntimeError($"Tile conversion failed for value '{source.valueId}': {error.Message}", error);
            }
        }

        /// <summary>
        /// P67 §4.2 through the IR. Application is in place, so the value is
        /// the receiver expression's own — re-unwrapped rather than rebuilt,
        /// because the rows the application wrote have changed underneath it.
        /// </summary>
        private static object? EvalVariantApply(
            FunctionVariantApplyInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            object? receiver = EvalPointer(info.receiverPointer, scope, ctx);
            if (receiver is null)
            {
                throw new NSGetterRuntimeError("ToVariant receiver is null; narrow or force-unwrap the optional value first.", NeoErrorContract.NeoNullReferenceError);
            }
            if (FindRowReference(receiver, ctx) is not { } source)
            {
                throw new NSGetterRuntimeError(
                    "ToVariant receiver has no backing value row.");
            }
            NeoVariantReference reference = RequireVariantReference(
                EvalPointer(info.variantPointer, scope, ctx),
                "ToVariant");
            try
            {
                VariantRecord? record = NeoVariantSupport.ResolveRecord(
                    ctx.client,
                    reference.classId,
                    reference.variantId);
                (object? lookupRow, string? lookupRowValueId) =
                    ResolveVariantLookupRow(
                        info.rowPointer,
                        reference.rowValueId,
                        scope,
                        ctx);
                if (!ctx.client.TryGetValue(
                        source.ownership,
                        source.valueId,
                        out ObjectMemberValue? row))
                {
                    throw new NSGetterRuntimeError(
                        $"ToVariant receiver row '{source.valueId}' could not be read.");
                }
                var member = new ClassMember
                {
                    id = $"__neo_variant_target_{source.valueId}",
                    name = "VariantTarget",
                    kind = MemberKind.Class,
                    DeclaredClassId = row.classId ?? source.classId ?? string.Empty,
                    createdAt = row.createdAt,
                    updatedAt = row.updatedAt,
                };
                // This view shares cached descendants with the caller's object.
                // Keep it in the client graph; disposing a temporary root also
                // disposes the live object's state after ToVariant returns.
                var node = (NeoMemberClassWritable)NeoMember.CreateWritable(
                    ctx.client,
                    member,
                    source.valueId,
                    source.ownership,
                    bindsOnRead: true);
                NeoVariantSupport.ApplyToNode(
                    ctx.client,
                    record,
                    node,
                    source.ownership,
                    lookupRow,
                    lookupRowValueId,
                    freshlyConstructed: ctx.allocationTracker.IsAllocatedSessionRoot(source.valueId));
                MemberValue? applied = node.value;
                if (applied is not null)
                {
                    // The application wrote through the node, so the receiver's
                    // cached unwrapped shape is stale.
                    RefreshCachedRowAfterWrite(applied, ctx, source.ownership);
                }
                // §4.2 step 4: the value is the receiver itself, never a
                // replacement — so hand back the very object the receiver
                // expression produced.
                return receiver;
            }
            catch (Exception error)
                when (error is InvalidOperationException
                    || error is ArgumentException)
            {
                throw new NSGetterRuntimeError(
                    $"ToVariant failed for value '{source.valueId}': {error.Message}",
                    error);
            }
        }

        private static NeoVariantReference RequireVariantReference(
            object? value,
            string usage)
        {
            if (value is NeoVariantReference reference)
                return reference;
            throw new NSGetterRuntimeError(
                $"{usage} expected a NeoVariant value, got '{NeoDiagnostic.NameOf(value)}'.");
        }

        private static (object? value, string? valueId) ResolveVariantLookupRow(
            Pointer? explicitPointer,
            string? boundRowValueId,
            NeoScriptScope scope,
            Context ctx)
        {
            if (explicitPointer is not null)
            {
                object? value = EvalPointer(explicitPointer, scope, ctx);
                return (value, ValueIdOf(value, ctx));
            }
            if (string.IsNullOrWhiteSpace(boundRowValueId))
                return (null, null);
            NeoValueOwnership ownership = ResolveOwnershipForValueId(
                ctx,
                boundRowValueId!);
            if (!ctx.client.TryGetValue(
                    ownership,
                    boundRowValueId!,
                    out MemberValue? row))
            {
                throw new NSGetterRuntimeError(
                    $"Lookup variant row '{boundRowValueId}' was not found.");
            }
            return (
                TrackAndUnwrap(row, ctx, ownership),
                boundRowValueId);
        }

        // Each operator body lives in its own method: Mono zeroes a method's
        // whole frame on entry, and one switch holding every case's struct
        // locals made every call pay for all of them.
        private static object? EvalFunction(
            Function fn,
            NeoScriptScope scope,
            Context ctx)
        {
            switch (fn)
            {
                // Hot kinds first: each case is a type test.
                case WorldLayerFunction world:
                    return NeoWorldLayerRuntime.ResolveLayer(EvalPointer(world.info.receiverPointer, scope, ctx),
                        world.info.layerClassId, world.info.source, ctx);
                case ListIndexFunction lif:
                    return EvalListIndex(lif.info, scope, ctx);
                case CountFunction cf:
                    return EvalCount(cf, scope, ctx);
                case ContainsFunction cnf:
                    return EvalContains(cnf, scope, ctx);
                case IndexOfFunction iof:
                    return EvalIndexOf(iof, scope, ctx);
                case WhereFunction wf:
                    return EvalWhere(wf, scope, ctx);
                case FirstFunction _:
                case FirstOrDefaultFunction _:
                    return EvalFirst(fn, scope, ctx);
                case SelectFunction sf:
                    return EvalSelect(sf, scope, ctx);
                case CollectionBuiltinFunction builtin:
                    return EvalCollectionBuiltin(builtin.info, scope, ctx);
                case CollectionQueryFunction query:
                    return EvalCollectionQuery(query.info, scope, ctx);
                case MathOpFunction mof:
                    {
                        object? value = EvalMathOp(mof.info, scope, ctx, out double number);
                        return ArithmeticValue.Box(value, number);
                    }
                case TextOpFunction tof:
                    return EvalTextOp(tof.info, scope, ctx);
                case StringOpFunction sof:
                    return EvalStringOp(sof.info, scope, ctx);
                case ClassConstructorFunction constructor:
                    return EvalClassConstructor(constructor, scope, ctx);
                case DeclaredConstructorFunction declared:
                    return EvalDeclaredConstructor(declared.info, scope, ctx);
                case VariantInitializeFunction variantInitialize:
                    return EvalVariantInitialize(variantInitialize.info, scope, ctx);
                case VariantApplyFunction variantApply:
                    return EvalVariantApply(variantApply.info, scope, ctx);
                case ClassCloneFunction ccf:
                    return EvalClassClone(ccf, scope, ctx);
                case VisitCountFunction vcf:
                    {
                        var pointer = EvalPointer(vcf.info.pointer, scope, ctx);
                        return pointer is string text
                            ? NeoDialogueMemoryQueries.VisitCount(ctx.memoryStore, text)
                            : 0;
                    }
                case HasVisitedFunction hvf:
                    {
                        var pointer = EvalPointer(hvf.info.pointer, scope, ctx);
                        return pointer is string text
                            && NeoDialogueMemoryQueries.HasVisited(ctx.memoryStore, text);
                    }
                case DialogueGroupFunction dgf:
                    return EvalDialogueGroupRequest(dgf.info, scope, ctx);
                case DialogueFunction df:
                    return EvalDialogueRequest(df.info, scope, ctx);
                case TupleCreateFunction tuple:
                    return EvalTupleCreate(tuple.info, scope, ctx);
                case TupleElementFunction tuple:
                    return EvalTupleElement(tuple.info, scope, ctx);
                case TupleEqualFunction tuple:
                    return Box(EvalTupleEquality(tuple.info, scope, ctx));
                case BitwiseOpFunction bitwiseOp:
                    return EvalBitwiseOp(bitwiseOp.info, scope, ctx);
                case VectorOpFunction vectorOp:
                    return EvalVectorOp(vectorOp.info, scope, ctx);
                case VectorConstructorFunction vcf:
                    return EvalVectorConstructor(vcf.info, scope, ctx);
                case ImageSliceFunction isf:
                    return EvalImageSlice(isf.info, scope, ctx);
                case DecimalOpFunction dof:
                    return EvalDecimalOp(dof.info, scope, ctx);
                case ListRepeatFunction lrf:
                    return EvalListRepeat(lrf.info, scope, ctx);
                default:
                    throw new NSGetterRuntimeError(
                        $"Unknown function kind {NeoDiagnostic.NameOf(fn)}");
            }
        }

        private static string? DialogueLookupId(Pointer input, NeoScriptScope scope, Context ctx)
        {
            // Dialogue primaries are generated views. Pinned references are script rows.
            // Neither kind of lookup should attach a temporary just to test eligibility.
            object? value = EvalPointer(input, scope, ctx);
            if (value is not NeoGeneratedClassValue view)
                return FindRowIdByReference(value, ctx);
            if (view.IsDisposed || !ReferenceEquals(view.Client, ctx.client))
                return null;
            return view.PendingValue is { } pending ? pending.attachedId : view.valueId;
        }

        /// <summary>
        /// P105 §2.5. A <c>root.Dialogues.&lt;Group&gt;</c> request. Selection
        /// sees the generated view of a lookup entry, the value C# passes.
        /// </summary>
        private static bool EvalDialogueGroupRequest(
            FunctionDialogueGroupInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            if (info.valuePointers is { } inputs)
            {
                if (info.valuePointer != null)
                    throw new NSGetterRuntimeError($"Dialogue group '{info.groupId}' has mixed lookup encodings.");
                var ids = new string?[inputs.Length];
                for (int i = 0; i < inputs.Length; i++)
                    ids[i] = DialogueLookupId(inputs[i], scope, ctx);
                var callback = DialogueOnFinish(info.onFinishPointer, scope, ctx);
                var root = ctx.client.DialoguesApi;
                if (root == null)
                    return false;
                var records = new object?[ids.Length];
                for (int i = 0; i < ids.Length; i++)
                    if (ids[i] is string id)
                        records[i] = root.ResolveValue(id);
                return info.op switch
                {
                    DialogueOp.CanTrigger => root.RequestRoute(info.groupId, records, ids, false, null),
                    DialogueOp.TryTrigger => root.RequestRoute(info.groupId, records, ids, true, callback),
                    _ => throw new NSGetterRuntimeError($"Unknown dialogue request '{info.op}'."),
                };
            }
            string? lookupValueId = info.valuePointer is null
                ? null
                : DialogueLookupId(info.valuePointer, scope, ctx);
            Action? onFinish = DialogueOnFinish(info.onFinishPointer, scope, ctx);
            NeoDialoguesBase? dialogues = ctx.client.DialoguesApi;
            if (dialogues is null)
                return false;
            object? lookup = lookupValueId is null ? null : dialogues.ResolveValue(lookupValueId);
            switch (info.op)
            {
                case DialogueOp.CanTrigger:
                    // A lookup entry with no stored row has nothing to select.
                    if (info.valuePointer is not null && lookupValueId is null)
                        return false;
                    return dialogues.CanTriggerGroup(info.groupId, lookup, lookupValueId);
                case DialogueOp.TryTrigger:
                    return info.valuePointer is null
                        ? dialogues.TryTriggerGroup(info.groupId, onFinish)
                        : dialogues.TryTriggerLookupGroup(info.groupId, lookup, lookupValueId, onFinish);
                default:
                    throw new NSGetterRuntimeError($"Unknown dialogue request '{info.op}'.");
            }
        }

        /// <summary>
        /// P105 §2.5. <c>root.Dialogues.TryTrigger(id)</c>, <c>CanTrigger(id)</c>,
        /// and the <c>NeoDialogueReference</c> methods, which pass the
        /// reference's id.
        /// </summary>
        private static object? EvalDialogueRequest(
            FunctionDialogueInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            object? id = EvalPointer(info.dialogueIdPointer, scope, ctx);
            // `reference?.TryTrigger()` on a null reference short-circuits.
            if (id is null && info.dialogueIdPointer is KeyOfPointer { optional: true })
                return null;
            if (id is not string dialogueId)
            {
                throw new NSGetterRuntimeError(
                    $"{info.op} needs a dialogue id string, but got {ReceiverTypeName(id)}.");
            }
            Action? onFinish = DialogueOnFinish(info.onFinishPointer, scope, ctx);
            NeoDialoguesBase? dialogues = ctx.client.DialoguesApi;
            if (dialogues is null)
                return false;
            switch (info.op)
            {
                case DialogueOp.CanTrigger:
                    return dialogues.CanTrigger(dialogueId);
                case DialogueOp.TryTrigger:
                    return dialogues.TryTrigger(dialogueId, onFinish);
                default:
                    throw new NSGetterRuntimeError($"Unknown dialogue request '{info.op}'.");
            }
        }

        /// <summary>
        /// P105 §2.3. The SDK calls <c>onFinish</c> after the dialogue ends,
        /// as its own outermost execution, so it reads and writes the way
        /// any C# call into NeoScript does.
        /// </summary>
        private static Action? DialogueOnFinish(Pointer? pointer, NeoScriptScope scope, Context ctx)
        {
            if (pointer is null)
                return null;
            object? value = EvalPointer(pointer, scope, ctx);
            if (value is null)
                return null;
            NeoClient client = ctx.client;
            NeoValueOwnership ownership = ctx.valueOwnership;
            return () =>
            {
                Context finishCtx = client.CreateGetterContext(ownership);
                finishCtx.BindRoot(NeoScriptValueMarshaller.ResolveRoot(client, finishCtx));
                InvokeDelegate(value, Array.Empty<object?>(), finishCtx);
            };
        }

        private static ClassTypeInfo CloseConstructionFunctionArguments(ClassTypeInfo classInfo, Context ctx)
        {
            TypeInfo type = ctx.functionTypeArguments is { } arguments
                ? NeoFunctionTypeArguments.Bind(classInfo, arguments) : classInfo;
            if ((ctx.staticConstruction ?? ctx.interfaceConstruction) is { } construction && NeoNSFunctionRuntime.ContainsGeneric(type))
                type = NeoGenericResolution.SubstituteTypeInfo(ctx.client, type, NeoInterfaceDispatch.Of(ctx.client).Environment(construction));
            // Instance and initializer arguments are resolved with the destination slot's
            // environment by the constructor, including recursively nested owners.
            return (ClassTypeInfo)type;
        }

        /// <summary>
        /// `new Box<T>()` inside a generic class closes <c>T</c> through its
        /// receiver, or in a member initializer, through the instance being
        /// initialized. Null when no type argument names an enclosing param.
        /// </summary>
        private static IReadOnlyDictionary<string, NeoGenericEnvEntry>? EnclosingGenericEnv(
            ClassTypeInfo classInfo,
            Context ctx)
        {
            if (!NeoNSFunctionRuntime.ContainsGeneric(classInfo))
                return null;
            if (ctx.thisValue is { } receiver)
            {
                return NeoNSFunctionRuntime.ResolveReceiverGenericEnv(
                    ctx.client,
                    receiver,
                    ctx,
                    "Generic construction");
            }
            return ctx.initializerGenericEnv
                ?? throw new NSGetterRuntimeError(
                    "Cannot close a generic construction's type arguments without its Class receiver.");
        }

        private static object? EvalClassConstructor(
            ClassConstructorFunction constructor,
            NeoScriptScope scope,
            Context ctx)
        {
            FunctionClassConstructorInfo info = constructor.info;
            if (info.fields.Length == 0)
            {
                return EvalClassConstructor(
                    constructor,
                    Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>(),
                    scope,
                    ctx);
            }
            NeoGeneratedTypesSupport.ConstructionSiteBuffers buffers =
                info.buffers ??= new NeoGeneratedTypesSupport.ConstructionSiteBuffers();
            if (!buffers.TryRent())
            {
                return EvalClassConstructor(
                    constructor,
                    NeoGeneratedTypesSupport.ConstructionSiteBuffers.NewFields(info.fields),
                    scope,
                    ctx);
            }
            try
            {
                return EvalClassConstructor(constructor, buffers.Fields(info.fields), scope, ctx);
            }
            finally
            {
                buffers.Return();
            }
        }

        private static object? EvalClassConstructor(
            ClassConstructorFunction constructor,
            NeoGeneratedTypesSupport.RuntimeConstructorField[] fields,
            NeoScriptScope scope,
            Context ctx)
        {
            ClassTypeInfo classInfo = CloseConstructionFunctionArguments(constructor.info.schemaClassInfo, ctx);
            ctx.TryGetConstructionClassContext(
                constructor.info.schemaClassInfo,
                out IReadOnlyDictionary<string, TypeBinding>?
                    replayClassArguments,
                out IReadOnlyDictionary<string, TypeBinding>?
                    replayGenericBindings,
                out IReadOnlyDictionary<string, NeoGenericEnvEntry>?
                    slotOwnerEnv);
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? enclosingEnv =
                replayClassArguments is null
                    ? EnclosingGenericEnv(classInfo, ctx)
                    : null;
            bool cacheable = replayClassArguments is null && enclosingEnv is null
                && ReferenceEquals(classInfo, constructor.info.schemaClassInfo);
            object? site = null;
            if (cacheable)
                NeoGeneratedTypesSupport.TryGetResolvedSite<object>(ctx.client, constructor.info, ref constructor.info.resolvedSite, out site!);
            if (site is DeclaredConstructorInfo inherited)
                return EvalDeclaredConstructor(inherited, scope, ctx);
            if (site is not NeoGeneratedTypesSupport.RuntimeConstructorMetadata metadata
                || metadata.replayStoredInstance != ctx.IsEvaluatingInitializer)
            {
                try
                {
                    // The compiler emits classConstructor for a class without
                    // constructors. A base body still needs declared-call order,
                    // including evaluating the initializer block last.
                    if (NeoGeneratedTypesSupport.HasImplicitBaseConstructor(ctx.client, classInfo.classId))
                    {
                        var call = new DeclaredConstructorInfo
                        {
                            schemaClassInfo = constructor.info.schemaClassInfo,
                            args = Array.Empty<DeclaredConstructorArgument>(),
                            fields = constructor.info.fields,
                        };
                        if (cacheable)
                            NeoGeneratedTypesSupport.CacheResolvedSite(ctx.client, constructor.info, ref constructor.info.resolvedSite, call);
                        return EvalDeclaredConstructor(call, scope, ctx);
                    }
                    metadata = NeoGeneratedTypesSupport
                        .ValidateRuntimeClassConstructorMetadata(
                        ctx.client,
                        classInfo,
                        fields,
                        replayClassArguments,
                        enclosingEnv,
                        replayStoredInstance: ctx.IsEvaluatingInitializer,
                        slotOwnerEnv: slotOwnerEnv);
                }
                catch (Exception error)
                    when (error is InvalidOperationException
                        || error is ArgumentException)
                {
                    throw new NSGetterRuntimeError(
                        $"Class constructor failed: {error.Message}",
                        error);
                }
                if (cacheable)
                    NeoGeneratedTypesSupport.CacheResolvedSite(ctx.client, constructor.info, ref constructor.info.resolvedSite, metadata);
            }
            // P43 §7.2.3 — the schema-derived arm is a construction
            // too, so it opens its own frame before any field runs,
            // exactly where `constructClassValue` opens one in
            // evaluateNSGetter.ts. The framed context is then threaded
            // into the materializer, so a member initializer met while
            // filling defaults counts against the SAME cap instead of
            // starting a fresh stack that can never trip.
            int frame =
                NeoGeneratedTypesSupport.EnterConstructionFrame(
                    ctx,
                    metadata.frameLabel ??= ConstructedClassLabel(
                        ctx,
                        constructor.info.schemaClassInfo.classId),
                    ref metadata.constructionFrames);
            try
            {
                for (int i = 0; i < fields.Length; i++)
                {
                    // Deliberately eval-first, unlike the declared arm:
                    // this IR has no body, so there is nothing for a field
                    // expression to observe, and both runtimes pin the
                    // legacy order here.
                    fields[i].value = EvalConstructorInput(
                        constructor.info.fields[i].valuePointer,
                        scope,
                        ctx);
                }
                try
                {
                    // A plain temporary stays in slots until something
                    // needs its row; see NeoScriptObject.
                    if (replayClassArguments is null
                        && replayGenericBindings is null
                        && !ctx.client.IsReplayingVirtualInstance
                        && !ctx.client.IsPreparingVariant
                        && metadata.DetachedPlan(
                            ctx.client,
                            constructor.info.schemaClassInfo.classId) is { requiresConstructor: false } detachedPlan
                        && NeoGeneratedTypesSupport.CreateDetached(
                            detachedPlan,
                            fields,
                            ctx) is { } detached)
                    {
                        return detached;
                    }
                    NeoGeneratedTypesSupport.RuntimeConstructedClassValue node =
                        NeoGeneratedTypesSupport.CreateRuntimeClassValue(
                            ctx.client,
                            classInfo,
                            fields,
                            metadata,
                            ConstructorReferences(ctx),
                            ctx,
                            replayGenericBindings);
                    ctx.allocationTracker.RegisterSessionRoot(ctx.client, node.value.id);
                    object? unwrapped = TrackAndUnwrap(
                        node.value,
                        ctx,
                        NeoValueOwnership.Session,
                        node.member);
                    return unwrapped;
                }
                catch (Exception error)
                    when (error is InvalidOperationException
                        || error is ArgumentException)
                {
                    throw new NSGetterRuntimeError(
                        $"Class constructor failed: {error.Message}",
                        error);
                }
            }
            finally
            {
                ctx.ExitFunction(frame);
            }
        }

        private static object? EvalClassClone(
            ClassCloneFunction ccf,
            NeoScriptScope scope,
            Context ctx)
        {
            var receiver = EvalPointer(ccf.info.receiverPointer, scope, ctx);
            if (receiver is null)
            {
                throw new NSGetterRuntimeError("Class.Clone receiver is null; narrow or force-unwrap the optional value first.", NeoErrorContract.NeoNullReferenceError);
            }
            if (FindRowReference(receiver, ctx) is not { } source)
            {
                throw new NSGetterRuntimeError(
                    "Class.Clone receiver has no backing value row.");
            }
            try
            {
                string? id = ctx.client.CloneValueReference(source.valueId, source.ownership, source.member,
                    ctx.allocationTracker, out var local);
                if (local is not null)
                    return local;
                string cloneId = id!;
                ctx.allocationTracker.RegisterSessionRoot(ctx.client, cloneId);
                if (!ctx.client.TryGetValue(
                        NeoValueOwnership.Session,
                        cloneId,
                        out MemberValue? cloneRow))
                {
                    throw new NSGetterRuntimeError(
                        $"Class.Clone created value '{cloneId}', but its Session row could not be read.");
                }
                return TrackAndUnwrap(cloneRow, ctx, NeoValueOwnership.Session);
            }
            catch (InvalidOperationException error)
            {
                throw new NSGetterRuntimeError(
                    $"Class.Clone failed for value '{source.valueId}': {error.Message}",
                    error);
            }
        }

        /// <summary>The entry count of a pending collection, without publishing it.</summary>
        private static int PendingCount(NeoWriteBatch.PendingCollection pending, Context ctx)
        {
            ctx.client.NotePendingRead(pending.Row.id);
            if (pending.CollectionMember is DictionaryMember { keyMemberId: not null } typed)
                return DictionaryIndex((ObjectMemberValue)pending.Row, pending.Ownership, typed, ctx).VisibleKeys!.Count;
            return pending is NeoWriteBatch.PendingList list
                ? list.Count
                : ((ObjectMemberValue)pending.Row).value!.Count;
        }

        /// <summary>The count of a count without a predicate.</summary>
        private static int CountOf(CountFunction cf, NeoScriptScope scope, Context ctx)
        {
            // An unread local list counts without taking its snapshot.
            if (UnreadLocalList(cf.info.collectionPointer, scope, ctx) is { } unread)
                return unread.Count;
            object? c;
            if (ctx.client.PendingScriptWrites is { HasCollections: true })
            {
                if (EvalPendingCollection(cf.info.collectionPointer, PendingRead.Count, scope, ctx, out c) is { } pending)
                    return PendingCount(pending, ctx);
            }
            else
            {
                if (ListOperand(cf.info.collectionPointer, scope, ctx, out c) is { } stored)
                    return NeoMemberList.ResolveEntryValueIds(ctx.client, stored.row, ctx.client.IsUnorderedList(stored.member)).Count;
            }
            // A list, the usual collection, is no dictionary: its length
            // skips VisibleCollectionLength's interface test.
            if (AsList(c) is { } array)
                return array.Length;
            if (c is not EnumerableQuery query)
                return VisibleCollectionLength(c, ctx);
            return QuerySize(query, false, ctx)!.Value;
        }

        private static object? EvalCount(
            CountFunction cf,
            NeoScriptScope scope,
            Context ctx)
        {
            var inner = cf.info.function;
            if (inner is null)
                return Box(CountOf(cf, scope, ctx));
            object? c = EvalPointer(cf.info.collectionPointer, scope, ctx);
            bool isList = CollectionIsList(c);
            int count = 0;
            var callback = new PreparedCollectionCallback(
                inner,
                scope,
                ctx,
                isList,
                CollectionCallbackReturnContract.Predicate);
            try
            {
                var cursor = new CollectionCursor(ListQueryReceiver(c, ctx), ctx);
                try
                {
                    while (cursor.MoveNextUnresolved())
                    {
                        if (callback.Test(in cursor, cursor.ResolveEntry(ctx)))
                            count++;
                    }
                    object boxedCount = Box(count);
                    callback.CompleteOperator(boxedCount);
                    return boxedCount;
                }
                catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                finally
                {
                    cursor.Dispose();
                }
            }
            catch (Exception error) when (ctx.trace.Attach(error)) { throw; }
            finally
            {
                callback.Dispose();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static object? CoerceNumericBinding(object? value, TypeInfo? type, string context, Context? ctx = null, bool captureList = true) =>
            type is TupleTypeInfo || type?.type is MemberKind.Generic or MemberKind.List or MemberKind.Tuple or MemberKind.Float or MemberKind.Decimal
                ? BindLocalValue(value, type, context, ctx, captureList)
                : value;

        private static object? BindLocalValue(object? value, TypeInfo type, string context, Context? ctx, bool captureList)
        {
            if (ctx is not null && value is not null && type.type == MemberKind.Generic
                && NeoFunctionTypeArguments.IsFunctionGeneric(type))
            {
                type = NeoFunctionTypeArguments.FrameArgument(type, ctx.functionTypeArguments, ctx.client);
                if (type is CollectionTypeInfo or LookupTypeInfo)
                    value = TagSequenceCollection(value, type, ctx);
            }
            // Typed aliases share membership changes. Stored lists already have
            // row identity and keep their existing read/write paths.
            if (captureList && type?.type == MemberKind.List && value is object?[] list
                && ctx is not null && ctx.client.PendingScriptWrites?.HasCurrentCollectionAttachment(list, ctx) != true
                && FindRowReference(list, ctx) is null)
            {
                // A script can add to what it binds, so it gets a list of its own.
                if (IsHostEmptyArray(list))
                    value = list = NewCollectionEntries(0);
                CaptureRuntimeList(list);
            }
            if (TupleTypeInfo.From(type) is { } tupleType && value is not null)
            {
                if (ctx is not null)
                    tupleType = RuntimeTupleType(tupleType, ctx);
                if (value is not RuntimeTuple tuple)
                    throw new NSGetterRuntimeError($"{context} requires a tuple.");
                if (tuple.Count != tupleType.elements.Length)
                    throw new NSGetterRuntimeError($"{context} has the wrong tuple arity.");
                // A tuple already of this type whose elements all bind as
                // they are is the binding: tuples are immutable.
                object?[]? values = TupleTypeInfo.Same(tupleType, tuple.TypeInfo) ? null : tuple.ToArray();
                for (int i = 0; i < tuple.Count; i++)
                {
                    object? element = CoerceNumericBinding(tuple[i], tupleType.elements[i].typeInfo, context, ctx);
                    if (values is null && !ReferenceEquals(element, tuple[i])
                        && !(element is double bound && tuple[i] is double held && bound.Equals(held)))
                    {
                        values = tuple.ToArray();
                    }
                    if (values is not null)
                        values[i] = element;
                }
                return values is null ? tuple : new RuntimeTuple(values, tupleType, literal: tuple.Literal);
            }
            if (type?.type == MemberKind.Float && TryAsDouble(value, out double number))
            {
                double rounded = (float)number;
                return value is double && rounded == number ? value : Box(rounded);
            }
            if (type?.type == MemberKind.Decimal && IsRuntimeNumber(value))
                return CoerceDecimalOperand(value, context);
            return value;
        }

        internal static bool CollectionValueEqual(object? left, object? right, bool decimalEntries, Context ctx) =>
            decimalEntries && left is string a && right is string b
                ? NeoSetEntryKey.DecimalKey(a) == NeoSetEntryKey.DecimalKey(b)
                : ValueOperatorEqual(left, right, ctx);

        private static object? CollectionSearchTarget(object? target, FunctionCollectionContainsInfo info)
        {
            if (info.@float && TryAsDouble(target, out double number))
                return Box((double)(float)number);
            return info.@decimal && target is not null ? CoerceDecimalOperand(target, "collection search") : target;
        }

        private static object? EvalContains(
            ContainsFunction cnf,
            NeoScriptScope scope,
            Context ctx)
        {
            var previous = ctx.client.ActiveSequenceOwners;
            try
            {
                return ContainsCore(cnf, scope, ctx);
            }
            finally
            {
                ctx.client.ActiveSequenceOwners = previous;
            }
        }

        private static object? ContainsCore(ContainsFunction cnf, NeoScriptScope scope, Context ctx)
        {
            if (cnf.info.keys == true)
            {
                object? dictionary = RuntimeCollection(EvalPointer(cnf.info.collectionPointer, scope, ctx), ctx);
                object? candidate = EvalPointer(cnf.info.valuePointer, scope, ctx);
                if (dictionary is null)
                    throw new NSGetterRuntimeError(NullReferenceMessage, NeoErrorContract.NeoNullReferenceError);
                if (dictionary is RuntimeDictionary typed)
                    return Box(typed.ContainsRuntimeKey(candidate));
                if (FindRowReference(dictionary, ctx) is { } storedReference
                    && ctx.client.ReadValue(storedReference.ownership, storedReference.valueId, ref storedReference.node) is ObjectMemberValue dictionaryRow)
                    return Box(StoredDictionaryKey(dictionaryRow, storedReference.ownership, candidate, ctx, out _) is not null);
                string key = candidate is object?[] { Length: 1 } option ? (string)option[0]!
                    : candidate as string ?? throw new NSGetterRuntimeError("Value cannot be null. (Parameter 'key')", NeoErrorContract.NeoArgumentNullError);
                return Box(dictionary is IDictionary<string, object?> values && values.ContainsKey(key));
            }
            if (cnf.info.equality is { } equalitySite)
            {
                object? collection = EvalPointer(cnf.info.collectionPointer, scope, ctx);
                object? candidate = CollectionSearchTarget(EvalPointer(cnf.info.valuePointer, scope, ctx), cnf.info);
                var equality = BindEquality(equalitySite, scope, ctx);
                collection = RuntimeCollection(collection, ctx);
                if (equalitySite.comparer is null && collection is EnumerableQuery query)
                    return Box(QueryContains(query, candidate, cnf.info, equality, ctx));
                if (equalitySite.comparer is null && TryStoredSetContains(collection, candidate, equality, ctx, out bool storedContains))
                    return Box(storedContains);
                if (equalitySite.comparer is null && collection is RuntimeSet set)
                    return Box(set.Contains(RuntimeSetKey(candidate, set, ctx)));
                return Box(EqualityIndexOf(collection, candidate, equality, false, ctx) >= 0);
            }
            if (cnf.info.collectionPointer is SequenceConversionPointer { operation: "queryEnumerable", optional: false, source: null } conversion
                && ctx.client.PendingScriptWrites is not { HasCollections: true })
                return Box(ContainsInConversion(conversion, cnf.info, scope, ctx));
            object? c;
            NeoWriteBatch.PendingCollection? pending = null;
            if (ctx.client.PendingScriptWrites is { HasCollections: true })
                pending = EvalPendingCollection(cnf.info.collectionPointer, PendingRead.Membership, scope, ctx, out c);
            else
                c = EvalPointer(cnf.info.collectionPointer, scope, ctx);
            NeoWriteBatch? pendingBatch = pending is null ? null : ctx.client.PendingScriptWrites;
            object? target = CollectionSearchTarget(EvalPointer(cnf.info.valuePointer, scope, ctx), cnf.info);
            if (c is EnumerableQuery input)
                return Box(QueryContains(input, target, cnf.info, null, ctx));
            // Evaluating the key may publish the receiver's pending writes.
            // Refresh the captured receiver without evaluating its expression twice.
            if (pending is not null && !ReferenceEquals(pendingBatch, ctx.client.PendingScriptWrites))
            {
                c = ResolveValueIfId(pending.Row.id, ctx, pending.Ownership, pending.CollectionMember);
                pending = null;
            }
            if (pending is { CollectionMember: SetMember })
            {
                ctx.client.NotePendingRead(pending.Row.id);
                return Box(target is not null && PendingSetHolds((NeoWriteBatch.PendingList)pending, target, ctx));
            }
            if (pending?.CollectionMember is EnumMember or DialogueLookupMember)
            {
                ctx.client.NotePendingRead(pending.Row.id);
                if (target is object?[] { Length: 1 } selection)
                    target = selection[0];
                return Box(target is string selected && ((NeoWriteBatch.PendingList)pending).Contains(selected));
            }
            if (pending is not null && cnf.info.reference && target is not null)
            {
                // Pending entries are value ids, so identity needs none read.
                ctx.client.NotePendingRead(pending.Row.id);
                return Box(ReferenceKeyOf(target, ctx) is string referenceId
                    && ((NeoWriteBatch.PendingList)pending).Contains(referenceId));
            }
            if (pending?.CollectionMember is LookupMember lookup && lookup.collectionMemberId is { } collectionId
                && ctx.client.TryGetMember(collectionId, out JsonMember? sourceMember))
            {
                pending.EntryMember ??= ctx.client.TryResolveCollectionEntryMember(sourceMember);
                ctx.client.NotePendingRead(pending.Row.id);
                return Box(target is not null && PendingSetHolds((NeoWriteBatch.PendingList)pending, target, ctx));
            }
            if (pending is not null)
            {
                // An entry with the target's id matches without being read;
                // only a miss compares entries, which reads them all.
                if (ValueIdOf(target, ctx) is { } sought
                    && ((NeoWriteBatch.PendingList)pending).Contains(sought))
                {
                    ctx.client.NotePendingRead(pending.Row.id);
                    return BoxedTrue;
                }
                c = ResolveValueIfId(pending.Row.id, ctx, pending.Ownership, pending.CollectionMember);
            }
            if (c is string s)
            {
                if (target is not string ts)
                {
                    throw new NSGetterRuntimeError("string.Contains argument must be a string", NeoErrorContract.NeoArgumentError);
                }
                return Box(s.Contains(ts));
            }
            if (c is RuntimeSet localSet)
                return Box(localSet.Contains(RuntimeSetKey(target, localSet, ctx)));
            if (pending is null && LookupContains(c, target, ctx, cnf.info.reference) is { } lookupContains)
                return Box(lookupContains);
            if (pending is null && TryStoredSetContains(c, target, null, ctx, out bool contains))
                return Box(contains);
            // A null class entry still has a row id, so null compares values.
            if (cnf.info.reference && target is not null)
                return Box(ReferenceIndexOf(c, target, ctx) >= 0);
            string? targetReferenceId = ValueIdOf(target, ctx);
            if (c is object?[] entries)
            {
                // An entry whose stored id is the target's matches without
                // being read, whatever the entries before it hold, so a list
                // only builds a cursor to compare entries when no id matches.
                if (entries.Length == 0)
                    return BoxedFalse;
                if (targetReferenceId is not null)
                {
                    for (int i = 0; i < entries.Length; i++)
                    {
                        if (entries[i] is string valueId && valueId == targetReferenceId)
                            return BoxedTrue;
                    }
                }
                var listCursor = new CollectionCursor(c, ctx);
                try
                {
                    while (listCursor.MoveNextUnresolved())
                    {
                        if (CollectionValueEqual(listCursor.ResolveEntry(ctx), target, cnf.info.@decimal, ctx))
                            return BoxedTrue;
                    }
                    return BoxedFalse;
                }
                catch (Exception error) when (listCursor.CaptureFailure(error)) { throw; }
                finally
                {
                    listCursor.Dispose();
                }
            }
            return Box(ContainsEntry(c, target, targetReferenceId, cnf.info.@decimal, ctx));
        }

        private static bool ContainsEntry(object? c, object? target, string? targetReferenceId, bool decimalEntries, Context ctx)
        {
            // Value equality calls no script.
            var cursor = new CollectionCursor(c, ctx, borrow: true);
            try
            {
                while (cursor.MoveNextUnresolved())
                {
                    if ((cursor.ValueId is { } valueId && valueId == targetReferenceId)
                        || CollectionValueEqual(cursor.ResolveEntry(ctx), target, decimalEntries, ctx))
                    {
                        return true;
                    }
                }
                return false;
            }
            catch (Exception error) when (cursor.CaptureFailure(error))
            {
                throw;
            }
            finally
            {
                cursor.Dispose();
            }
        }

        internal static string StoredSetProbeKey(JsonMember member, object? value, Context ctx, MemberValue? collectionRow = null) =>
            member is TupleMember tupleMember && value is RuntimeTuple tuple
                ? NeoSetEntryKey.OfRuntimeTuple(tupleMember, tuple, ctx, collectionRow)
                : NeoSetEntryKey.OfPayload(member, value, ctx.client);

        /// <summary>
        /// Whether entries of <paramref name="entryMember"/> may compare by
        /// authored Equals. False for keyed kinds and identity-only classes,
        /// so their Contains skips resolving the entry type.
        /// </summary>
        private static bool MayHaveAuthoredEquality(JsonMember entryMember, Context ctx) =>
            !RuntimeEquality.KeyEquivalentKind(entryMember.kind)
            && !(entryMember is ClassMember member
                && member.TryGetDeclaredClassId(out string classId)
                && HasOnlyIdentityClasses(classId, ctx));

        /// <summary>
        /// Whether a hash can dispatch to script, or a comparison needs more
        /// than a stored key. A tuple asks its elements.
        /// </summary>
        private static bool NeedsEqualityDispatch(TypeBinding type, Context ctx, bool hashOnly)
        {
            switch (type.Head!.Type)
            {
                case MemberKind.Tuple:
                    for (int index = 0; index < type.Bindings!.Count; index++)
                        if (NeedsEqualityDispatch(type.At(index), ctx, hashOnly))
                            return true;
                    return false;
                case MemberKind.List or MemberKind.Set or MemberKind.Dictionary or MemberKind.Lookup:
                    return false;
                case MemberKind.Class:
                    return !HasOnlyIdentityClasses(type.Head.ClassId!, ctx);
                case MemberKind.Object or MemberKind.Interface:
                    return true;
                default:
                    return !hashOnly && !RuntimeEquality.KeyEquivalentKind(type.Head.Type);
            }
        }

        /// <summary>
        /// Whether a script's Set membership of <paramref name="row"/> asks
        /// its equality index: a comparer, or an entry type's authored Equals,
        /// decides. Keys decide the rest, so a stored copy of a list isn't its
        /// source.
        /// </summary>
        internal static bool SetDecidesByEquality(MemberValue row, TypeBinding type, Context ctx) =>
            row.comparer is not null || NeedsEqualityDispatch(type, ctx, hashOnly: false);

        /// <summary>
        /// A stored Set's entry keys, stamped with the evaluation that read
        /// them: a getter capture, or an action's outermost execution.
        /// </summary>
        private sealed class StoredSetKeys
        {
            internal object? scope;
            internal long scopeId;
            internal readonly HashSet<string> keys = new(StringComparer.Ordinal);
        }

        // By resolved row: a write clones the row, so a Set whose membership
        // changes has no keys here. Its unwrapped array can be patched in place.
        private static readonly ConditionalWeakTable<MemberValue, StoredSetKeys> storedSetKeys = new();

        /// <summary>
        /// The keys of stored Set <paramref name="set"/>, read once per
        /// evaluation, so repeated <c>Contains</c> reads each entry row once.
        /// A new evaluation reads them again, so its capture hears the reads.
        /// </summary>
        private static HashSet<string> StoredSetKeysOf(object? set, MemberValue? row, JsonMember entryMember, Context ctx)
        {
            NeoClient client = ctx.client;
            object? scope = null;
            long scopeId = 0;
            // Replays record reads their own way, so they read every time.
            if (!client.IsReplayingVirtualInstance && client.InfersCommittedParents)
            {
                if (client.GetterCaptureId != 0)
                {
                    scope = client;
                    scopeId = client.GetterCaptureId;
                }
                else if (ctx.allocationTracker.ActiveExecutionCount != 0)
                {
                    scope = ctx.allocationTracker;
                    scopeId = ctx.allocationTracker.Generation;
                }
            }
            if (scope is null || row == null)
            {
                return ReadSetKeys(set, entryMember, ctx, new HashSet<string>(StringComparer.Ordinal));
            }
            StoredSetKeys stored = storedSetKeys.GetOrCreateValue(row);
            if (!ReferenceEquals(stored.scope, scope) || stored.scopeId != scopeId)
            {
                stored.keys.Clear();
                ReadSetKeys(set, entryMember, ctx, stored.keys);
                stored.scope = scope;
                stored.scopeId = scopeId;
            }
            return stored.keys;
        }

        /// <summary>
        /// Adds each stored entry's key to <paramref name="keys"/>: the value
        /// id for Class entries, so those read no row.
        /// </summary>
        private static HashSet<string> ReadSetKeys(object? set, JsonMember entryMember, Context ctx, HashSet<string> keys)
        {
            var cursor = new CollectionCursor(set, ctx);
            try
            {
                while (cursor.MoveNextUnresolved())
                {
                    if (entryMember is ClassMember)
                    {
                        if (cursor.ValueId is { } valueId)
                            keys.Add(valueId);
                    }
                    else
                    {
                        keys.Add(NeoSetEntryKey.Of(entryMember, cursor.ReadEntryRow(ctx), ctx.client));
                    }
                }
                return keys;
            }
            catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
            finally
            {
                cursor.Dispose();
            }
        }

        /// <summary>
        /// Whether pending Set <paramref name="set"/> holds an entry whose key
        /// is <paramref name="value"/>'s, answered from the batch so the read
        /// commits nothing.
        /// </summary>
        private static bool PendingSetHolds(NeoWriteBatch.PendingList set, object value, Context ctx)
        {
            JsonMember entryMember = set.EntryMember
                ?? throw new NSGetterRuntimeError($"Set '{set.Row.id}' has no resolved entry member.");
            NeoWritePlan plan = ctx.client.PendingScriptWrites!.Plan;
            return set.CollectionMember is SetMember
                ? set.FindSetEntry(value, entryMember, plan, ctx, null, set.CollectionMember) is not null
                : set.FindStoredEntry(value, entryMember, plan, ctx) is not null;
        }

        private static object? EvalIndexOf(
            IndexOfFunction iof,
            NeoScriptScope scope,
            Context ctx)
        {
            var c = EvalPointer(iof.info.collectionPointer, scope, ctx);
            if (!CollectionIsList(c))
            {
                throw new NSGetterRuntimeError(
                    "IndexOf receiver must be a List value.");
            }
            var target = CollectionSearchTarget(EvalPointer(iof.info.valuePointer, scope, ctx), iof.info);
            if (iof.info.equality is { } equalitySite)
                return Box(EqualityIndexOf(c, target, BindEquality(equalitySite, scope, ctx), iof.info.last == true, ctx));
            if (iof.info.reference && target is not null)
                return Box(ReferenceIndexOf(c, target, ctx));
            string? targetReferenceId = ValueIdOf(target, ctx);
            var cursor = new CollectionCursor(c, ctx);
            try
            {
                while (cursor.MoveNextUnresolved())
                {
                    if ((cursor.ValueId is { } valueId && valueId == targetReferenceId)
                        || CollectionValueEqual(cursor.ResolveEntry(ctx), target, iof.info.@decimal, ctx))
                    {
                        return Box(cursor.Index);
                    }
                }
                return Box(-1);
            }
            catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
            finally
            {
                cursor.Dispose();
            }
        }

        private static object? EvalWhere(
            WhereFunction wf,
            NeoScriptScope scope,
            Context ctx)
        {
            var c = ListQueryReceiver(EvalPointer(wf.info.collectionPointer, scope, ctx), ctx);
            var inner = wf.info.function;
            if (wf.info.lazyElementType is { } element)
                return new QuerySequence("Where", c, element, inner, scope, ctx);
            bool isList = CollectionIsList(c);
            int capacity = CollectionEntryCount(c);
            // A grid query's own result has no other holder: its matches
            // compact into it, behind the entry being read.
            bool inPlace = wf.info.collectionPointer is CallFunctionPointer call
                && NeoScriptGridQueries.ReturnsFreshList(call.memberId)
                && TemporaryLists.TakeExclusive(c);
            object?[]? matches = isList
                ? inPlace ? (object?[])c! : new object?[capacity]
                : null;
            int matchCount = 0;
            var matchedEntries = isList ? null : DictionaryCopyTarget(c, capacity, ctx);
            var callback = new PreparedCollectionCallback(
                inner,
                scope,
                ctx,
                isList,
                CollectionCallbackReturnContract.Predicate);
            try
            {
                var cursor = new CollectionCursor(c, ctx);
                try
                {
                    JsonMember? entryMember = CollectionEntryMember(c, ctx);
                    // A string entry is kept as its value, so a later local Add of
                    // a string cannot pass for a value id.
                    bool values = cursor.Values || entryMember is StringMember or DecimalMember;
                    while (cursor.MoveNextUnresolved())
                    {
                        object? entry = cursor.ResolveEntry(ctx);
                        if (callback.Test(in cursor, entry))
                        {
                            // Re-emit valueId references rather than dereferenced
                            // entries when we have them — matches TS semantic.
                            object? emit = values ? entry : cursor.ValueId ?? entry;
                            if (matches is not null)
                                AppendResult(ref matches, ref matchCount, emit);
                            else
                                AddProjectedEntry(matchedEntries!, cursor.Key, emit);
                        }
                    }
                    object result;
                    if (matches is not null)
                    {
                        object?[] list = TrimResult(matches, matchCount);
                        if (inPlace && !ReferenceEquals(list, c))
                            TemporaryLists.Return((object?[])c!);
                        ctx.NoteFreshList(list);
                        result = list;
                    }
                    else
                    {
                        result = matchedEntries!;
                    }
                    // The source compacted in place already carries its entry member.
                    if (values || !ReferenceEquals(result, c))
                        KeepDerived(result, entryMember, values);
                    callback.CompleteOperator(result);
                    return result;
                }
                catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                finally
                {
                    cursor.Dispose();
                }
            }
            catch (Exception error) when (ctx.trace.Attach(error)) { throw; }
            finally
            {
                callback.Dispose();
            }
        }

        /// <summary>
        /// Operator results fill an array sized to the source collection: a
        /// fresh array per result, since entry metadata is keyed by it.
        /// </summary>
        private static void AppendResult(ref object?[] results, ref int count, object? value)
        {
            if (count == results.Length)
                Array.Resize(ref results, Math.Max(4, count * 2));
            results[count++] = value;
        }

        // Row aliases and element metadata key on array identity. Even an
        // empty result must be distinct from every other collection.
        private static object?[] NewCollectionEntries(int count) => new object?[count];

        private static object?[] TrimResult(object?[] results, int count)
        {
            if (count == 0 && ReferenceEquals(results, Array.Empty<object?>()))
                return NewCollectionEntries(0);
            if (count != results.Length)
                Array.Resize(ref results, count);
            return results;
        }

        private static object? FirstEntryValue(object? collection, object? value, Context ctx)
        {
            if (value is not string)
                return value;
            bool enumeration = collection is RuntimeSet set
                ? set.EnumEntries
                : FindRowReference(collection is EnumerableQuery query ? query.Source : collection, ctx)?.CollectionMember(ctx.client) is EnumMember or DialogueLookupMember;
            return enumeration ? new object?[] { value } : value;
        }

        private static object? EvalFirst(
            Function fn,
            NeoScriptScope scope,
            Context ctx)
        {
            // Both share the optional-predicate shape. Switch on the
            // function class to choose throw-vs-null on no-match.
            bool isFirst = fn is FirstFunction;
            FunctionCollectionOptionalBoolInfo info = isFirst
                ? ((FirstFunction)fn).info
                : ((FirstOrDefaultFunction)fn).info;
            // First reads its query and returns an entry, never the query.
            if (IsLendableQuery(info.collectionPointer, out SequenceConversionPointer conversion))
            {
                EnumerableQuery lent = EvalLentQuery(conversion, scope, ctx);
                try
                {
                    return FirstOf(isFirst, info, lent, scope, ctx);
                }
                finally
                {
                    ReturnQuery(conversion, lent);
                }
            }
            return FirstOf(isFirst, info, ListQueryReceiver(EvalPointer(info.collectionPointer, scope, ctx), ctx), scope, ctx);
        }

        private static object? FirstOf(bool isFirst, FunctionCollectionOptionalBoolInfo info, object? c, NeoScriptScope scope, Context ctx)
        {
            var inner = info.function;
            bool isList = CollectionIsList(c);
            if (inner is null && c is EnumerableQuery { Source: QuerySequence } query)
            {
                if (QueryEndpoint(query, false, ctx, out object? first))
                    return first;
                if (isFirst)
                    throw Ordering.NeoOrderingErrors.NoElements();
                return null;
            }
            if (inner is null)
            {
                var cursor = new CollectionCursor(c, ctx);
                try
                {
                    if (cursor.MoveNextUnresolved())
                        return FirstEntryValue(c, cursor.ResolveEntry(ctx), ctx);
                }
                catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                finally
                {
                    cursor.Dispose();
                }
            }
            else
            {
                var callback = new PreparedCollectionCallback(
                    inner,
                    scope,
                    ctx,
                    isList,
                    CollectionCallbackReturnContract.Predicate);
                try
                {
                    var cursor = new CollectionCursor(c, ctx, borrow: callback.ReadsOnly);
                    try
                    {
                        while (cursor.MoveNextUnresolved())
                        {
                            object? foundValue = cursor.ResolveEntry(ctx);
                            if (callback.Test(in cursor, foundValue))
                            {
                                callback.CompleteOperator(foundValue);
                                return FirstEntryValue(c, foundValue, ctx);
                            }
                        }
                    }
                    catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                    finally
                    {
                        cursor.Dispose();
                    }
                }
                catch (Exception error) when (ctx.trace.Attach(error)) { throw; }
                finally
                {
                    callback.Dispose();
                }
            }
            if (isFirst)
            {
                if (inner is null)
                    throw Ordering.NeoOrderingErrors.NoElements();
                throw new NSGetterRuntimeError("Sequence contains no matching element", NeoErrorContract.NeoInvalidOperationError);
            }
            return null;
        }

        private static object? EvalSelect(
            SelectFunction sf,
            NeoScriptScope scope,
            Context ctx)
        {
            var c = ListQueryReceiver(EvalPointer(sf.info.collectionPointer, scope, ctx), ctx);
            var inner = sf.info.function;
            if (sf.info.lazyElementType is { } element)
                return new QuerySequence("Select", c, element, inner, scope, ctx);
            bool isList = CollectionIsList(c);
            var results = NewCollectionEntries(CollectionEntryCount(c));
            int count = 0;
            var callback = new PreparedCollectionCallback(
                inner,
                scope,
                ctx,
                isList,
                CollectionCallbackReturnContract.Projection);
            try
            {
                var cursor = new CollectionCursor(c, ctx);
                try
                {
                    while (cursor.MoveNextUnresolved())
                    {
                        object? projected = callback.Project(in cursor, cursor.ResolveEntry(ctx));
                        if (!ReferenceEquals(projected, PreparedCollectionCallback.NoProjection))
                            AppendResult(ref results, ref count, projected);
                    }
                    object?[] result = TrimResult(results, count);
                    callback.CompleteOperator(result);
                    return result;
                }
                catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                finally
                {
                    cursor.Dispose();
                }
            }
            catch (Exception error) when (ctx.trace.Attach(error)) { throw; }
            finally
            {
                callback.Dispose();
            }
        }

        /// <summary>
        /// Retains immutable executor configuration and one entry scope for a
        /// collection operator. Locals and expression replay state are reset
        /// independently before each callback entry.
        /// </summary>
        private enum CollectionCallbackReturnContract
        {
            Predicate,
            Projection,
        }

        /// <summary>
        /// What a collection callback's body fixes about every entry it runs
        /// for, read once per body: its instructions are immutable after load.
        /// </summary>
        internal sealed class CollectionCallbackShape
        {
            internal readonly int parameterCount;
            internal readonly TypeInfo returnType;
            internal readonly IsCheckPointer? entryTypeCheck;
            internal readonly bool returnsConstructedVector;
            internal readonly Pointer? expression;
            // The condition a predicate body returns, tested without a box.
            internal readonly BooleanExpression? condition;
            // Whether the body only reads locals and literals, so it runs no
            // script that could change the collection it walks.
            internal readonly bool readsOnly;

            private CollectionCallbackShape(FunctionWithReturnType callback, Variable[] parameters, TypeInfo returnType)
            {
                parameterCount = parameters.Length;
                this.returnType = returnType;
                Instruction[]? statements = callback.instructions;
                if (statements is { Length: 1 }
                    && statements[0] is ReturnInstruction { pointer: IsCheckPointer { pointer: VariablePointer tested } check }
                    && tested.variableId == parameters[parameterCount - 1].id)
                {
                    entryTypeCheck = check;
                    readsOnly = true;
                    return;
                }
                // A body that only returns a vector it constructs hands back
                // a value nothing else holds, which needs no defensive copy.
                returnsConstructedVector = statements is { Length: 1 }
                    && statements[0] is ReturnInstruction { pointer: FunctionPointer { function: VectorConstructorFunction constructor } }
                    && constructor.info.vectorType == returnType.type;
                expression = NeoScriptExecutor.CallbackExpression(callback);
                condition = expression is OperationPointer { operation: BooleanOperation booleanOperation }
                    ? booleanOperation.expression
                    : null;
                readsOnly = expression is not null && ReadsOnly(expression);
            }

            private static bool ReadsOnly(Pointer expression)
            {
                try
                {
                    return !NeoScriptIrWalker.AnyPointer(expression, MayRunScript);
                }
                catch (NotSupportedException)
                {
                    return false;
                }
            }

            // Anything but a local read, a literal, numeric arithmetic, a
            // comparison or a plain branch may run script. Untyped + may
            // format an object as text.
            internal static readonly Func<Pointer, bool> MayRunScript = pointer => pointer switch
            {
                VariablePointer or ValuePointer or ToBoolPointer or ForceUnwrapPointer
                    or CoalescePointer or ConditionalPointer => false,
                OperationPointer { operation: BooleanOperation } => false,
                OperationPointer { operation: ArithmeticOperation { arithmetic: { numeric: not null } } } => false,
                _ => true,
            };

            /// <summary>The body's shape, or the error its metadata raises on every entry.</summary>
            internal static CollectionCallbackShape Of(FunctionWithReturnType callback)
            {
                Variable[] parameters = callback.parameters
                    ?? throw new NSGetterRuntimeError(
                        "Collection callback is missing its parameter metadata.");
                if (parameters.Length < 1)
                {
                    throw new NSGetterRuntimeError(
                        "Collection callback requires at least one parameter.");
                }
                if (parameters.Length > 2)
                {
                    throw new NSGetterRuntimeError(
                        $"Collection callback supports at most two parameters, but received {parameters.Length}.");
                }
                TypeInfo returnType = callback.typeInfo
                    ?? throw new NSGetterRuntimeError(
                        "Collection callback is missing its compiled return type.");
                return callback.collectionCallbackShape = new CollectionCallbackShape(callback, parameters, returnType);
            }
        }

        /// <summary>
        /// A struct, so an operator call allocates nothing for its callback:
        /// the operator owns it as a local and disposes it in a
        /// <c>finally</c>, since a <c>using</c> local is read-only and
        /// <see cref="CompleteOperator"/> writes to it.
        /// </summary>
        private struct PreparedCollectionCallback : IDisposable
        {
            private readonly NeoScriptScope? scope;
            private readonly bool isList;
            private readonly int parameterCount;
            private readonly Context ctx;
            private readonly bool returnsConstructedVector;
            // A body that only returns its entry's type test, like the filter
            // GetObjects<T> lowers to, runs the test without a frame.
            private readonly IsCheckPointer? entryTypeCheck;
            private readonly FunctionWithReturnType body;
            private readonly NeoScriptExecutionOptions? options;
            // A body that only returns an expression, the common lambda
            // shape, evaluates it per entry without a statement frame.
            private readonly Pointer? expression;
            private readonly Context? expressionContext;
            // A predicate returning a condition tests it without a box.
            private readonly BooleanExpression? condition;
            private readonly bool enclosingConstructorBody;
            private readonly object[]? enclosingConstructorArguments;
            private NeoScriptExecutionResult ownerTerminal;
            // An exceptional callback leaves its frame for the operator filter to
            // capture before unwind. Dispose restores depth in the operator's finally.
            private readonly int traceDepth;

            /// <summary>
            /// Whether the body runs no script, so the operator may walk a
            /// local list in place: nothing can change it between reads.
            /// </summary>
            internal readonly bool ReadsOnly => body?.collectionCallbackShape?.readsOnly == true;

            internal PreparedCollectionCallback(
                FunctionWithReturnType callback,
                NeoScriptScope parentScope,
                Context ctx,
                bool isList,
                CollectionCallbackReturnContract returnContract)
            {
                CollectionCallbackShape shape = callback.collectionCallbackShape ?? CollectionCallbackShape.Of(callback);
                TypeInfo callbackReturnType = shape.returnType;
                if (returnContract == CollectionCallbackReturnContract.Predicate
                    && callbackReturnType.type != MemberKind.Bool)
                {
                    throw new NSGetterRuntimeError(
                        "Collection predicate callback must declare a Bool return type.");
                }
                if (returnContract == CollectionCallbackReturnContract.Predicate
                    && !callbackReturnType.required)
                {
                    throw new NSGetterRuntimeError(
                        "Collection predicate callback must declare a required return type.");
                }

                // Only the fields a callback uses are stored: each reference
                // store into the struct costs a GC write barrier.
                this = default;
                // A callback cannot suspend, so nothing retains its scope
                // once the operator ends; it is pooled like a function frame.
                NeoScriptScopeLayout layout = callback.scopeLayout ??= new NeoScriptScopeLayout(callback);
                // Validates the body, so a rejected callback has rented nothing.
                NeoScriptExecutor.EnterCallback(callback, ctx);
                this.ctx = ctx;
                traceDepth = ctx.trace.Depth;
                body = callback;
                parameterCount = shape.parameterCount;
                if (ctx.collectionCallbackPreparationMetrics is not null)
                {
                    ctx.collectionCallbackPreparationMetrics
                        .BindingPlanCreations++;
                    ctx.collectionCallbackPreparationMetrics.BodyValidations++;
                }
                if (shape.entryTypeCheck is { } typeCheck)
                {
                    // The type test runs on the entry alone, in no scope.
                    entryTypeCheck = typeCheck;
                    return;
                }
                returnsConstructedVector = shape.returnsConstructedVector;
                scope = layout.RentScope();
                scope.BindParent(parentScope);
                this.isList = isList;
                body = callback;
                options = NeoScriptExecutionOptions.ForImmediate(ctx.client);
                expression = shape.expression;
                expressionContext = expression is null
                    ? ctx
                    : NeoScriptExecutor.ImmediateExpressionContext(ctx.client, ctx, options);
                condition = returnContract == CollectionCallbackReturnContract.Predicate
                    ? shape.condition
                    : null;
                // A callback runs on its caller's context but is not a
                // constructor body's own statement.
                enclosingConstructorBody = ctx.constructorBody;
                ctx.constructorBody = false;
                enclosingConstructorArguments = ctx.constructorArguments;
                ctx.constructorArguments = null;
            }

            // Project's answer when the body returned nothing.
            internal static readonly object NoProjection = new();

            // Shared, so a projection copies no subject struct per entry.
            private static readonly NeoScriptValueMarshaller.ValueSubject ProjectionSubject =
                "collection projection callback return value";

            /// <summary>
            /// A projection callback's value for one entry, or
            /// <see cref="NoProjection"/> when its body returned nothing.
            /// </summary>
            internal readonly object? Project(in CollectionCursor cursor, object? entry) => ProjectCore(in cursor, entry, false, null);

            internal readonly object? ProjectPair(object? first, object? second) => ProjectCore(default, second, true, first);

            private readonly object? ProjectCore(in CollectionCursor cursor, object? entry, bool pair, object? first)
            {
                ctx.trace.Push(body);
                if (entryTypeCheck is not null)
                    return ctx.trace.Complete(Box(RuntimeTypeCheck(entry, entryTypeCheck.checkType, ctx, site: entryTypeCheck.site)));
                if (pair)
                {
                    scope!.ResetInvocationLocals(parameterCount);
                    scope.SetParameter(0, first);
                    scope.SetParameter(1, entry);
                }
                else
                    BindEntry(in cursor, entry);
                TypeInfo returnType = body.typeInfo!;
                object? value;
                if (expression is null)
                {
                    NeoScriptExecutionResult result = Run();
                    if (!result.Returned)
                        return ctx.trace.Complete(NoProjection);
                    value = result.ReturnValue;
                }
                else
                {
                    value = EvaluateValue(expression, scope!, expressionContext!, out double number);
                    if (ArithmeticValue.IsBare(value))
                    {
                        value = Box(returnType.type == MemberKind.Float ? (double)(float)number : number);
                        // Every number is a Float, including non-finite ordering keys.
                        if (returnType.type == MemberKind.Float
                            || returnType.type == MemberKind.Int && NeoScriptValueMarshaller.IsIntegralNumber(number))
                        {
                            return ctx.trace.Complete(value);
                        }
                    }
                    value = NeoScriptExecutor.CoerceReturnValue(value, returnType, expressionContext!);
                }
                if (returnsConstructedVector)
                    return ctx.trace.Complete(value);
                if (returnType.type == MemberKind.Float && TryAsDouble(value, out double floatValue))
                    return ctx.trace.Complete(Box((double)(float)floatValue));
                if (returnType.type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary or MemberKind.Lookup)
                {
                    // Script collections are already canonical. Validate the callback
                    // result without copying it: projections preserve entry identity.
                    NeoScriptValueMarshaller.ValidateResolvedRuntimeValue(
                        ctx.client, value, returnType, ctx, ProjectionSubject);
                    return ctx.trace.Complete(value);
                }
                return ctx.trace.Complete(NeoScriptValueMarshaller.NormalizeResolved(
                    ctx.client,
                    ctx.valueOwnership,
                    value,
                    returnType,
                    ctx,
                    ProjectionSubject));
            }

            /// <summary>Runs a predicate callback for one entry.</summary>
            internal readonly bool Test(in CollectionCursor cursor, object? entry)
            {
                ctx.trace.Push(body);
                if (entryTypeCheck is not null)
                    return ctx.trace.Complete(RuntimeTypeCheck(entry, entryTypeCheck.checkType, ctx, site: entryTypeCheck.site));
                BindEntry(in cursor, entry, condition is not null);
                if (condition is not null)
                    return ctx.trace.Complete(EvalBooleanExpression(condition, scope!, expressionContext!));
                object? returned = expression is null
                    ? Run().ReturnValue
                    : NeoScriptExecutor.CoerceReturnValue(
                        EvaluatePointer(expression, scope!, expressionContext!),
                        body.typeInfo!, expressionContext!);
                if (returned is not bool passed)
                {
                    throw new NSGetterRuntimeError(
                        "Collection predicate callback returned a value that does not match its required Bool contract.");
                }
                return ctx.trace.Complete(passed);
            }

            // Runs a statement body, which cannot suspend.
            private readonly NeoScriptExecutionResult Run()
            {
                NeoScriptExecutionResult result = NeoScriptExecutor.ExecuteCallback(ctx.client, body, scope!, ctx, options!);
                if (result.IsPaused)
                {
                    result.Deferred?.DisposeFromOwner(
                        "collection callback cannot suspend");
                    throw new NSGetterRuntimeError(
                        "Collection callbacks cannot call deferred Functions.");
                }
                return result;
            }

            /// <param name="numberSlot">
            /// Whether a number entry binds unboxed, which skips a barriered
            /// store: a slot read yields an equal number either way.
            /// </param>
            private readonly void BindEntry(in CollectionCursor cursor, object? entry, bool numberSlot = false)
            {
                scope!.ResetInvocationLocals(parameterCount);
                // Parameter i is layout slot i: (key, entry) or (entry).
                if (parameterCount == 2)
                    scope.SetParameter(0, isList ? Box(cursor.Index) : cursor.Key);
                if (numberSlot && entry is double number)
                    scope.SetParameter(parameterCount - 1, number);
                else
                    scope.SetParameter(parameterCount - 1, entry);
            }

            internal void CompleteOperator(object? returnValue)
            {
                ownerTerminal = NeoScriptExecutionResult.Completed(
                    returned: true, returnValue);
            }

            public readonly void Dispose()
            {
                ctx.trace.RestoreDepth(traceDepth);
                ctx.allocationTracker.ExitExecution(ctx.client, ctx, in ownerTerminal);
                if (entryTypeCheck is not null)
                    return;
                ctx.constructorBody = enclosingConstructorBody;
                ctx.constructorArguments = enclosingConstructorArguments;
                body.scopeLayout!.ReturnScope(scope!);
            }
        }

        // Its own method so the factory's closure is allocated only when a
        // node is created, not on every index read.
        private static NeoMember CreateCommittedListNode(NeoClient client, ListMember listMember, string valueId) =>
            client.CreateCommittedNode(() => NeoMember.Create(client, listMember, valueId));

        // Count and positional reads consume the list here. Keep the stored
        // ids until a caller actually needs an independently writable alias.
        // A field's receiver is evaluated exactly once, including on a miss.
        private static (ArrayMemberValue row, ListMember member, NeoValueOwnership ownership)? ListOperand(
            Pointer pointer, NeoScriptScope scope, Context ctx, out object? collection, string? assetIndex = null)
        {
            collection = null;
            var client = ctx.client;
            if (assetIndex == null && pointer is ReferencePointer { source: null, withProvenance: not true } reference
                && ReferenceSite(reference, ctx) is { } site
                && client.PendingScriptWrites?.Touches(reference.valueId, site.node) != true)
            {
                var ownership = ResolveOwnershipForValueId(ctx, reference.valueId, ref site.node);
                var node = site.node;
                var row = client.ReadTrackedReference(reference.valueId, ref node, ownership)
                    ?? throw new NSGetterRuntimeError($"Missing value reference: {reference.valueId}");
                if (row is ArrayMemberValue { value: not null, valueType: null } array
                    && client.TryInferMemberForValueId(row.id, out JsonMember? declared) && declared is ListMember list)
                {
                    return (array, list, ownership);
                }
                collection = RuntimeCollection(UnwrapTrackedRow(row, ctx, ownership, null, node), ctx);
                return null;
            }
            if (pointer is KeyOfPointer { source: null, keyOf.key: ValuePointer literal } field
                && (assetIndex == null || field.memberId == assetIndex))
            {
                object? receiver = EvalPointer(field.keyOf.pointer, scope, ctx);
                if ((literal.primitiveResolved ? literal.primitive : literal.value?.typeInfo?.type == MemberKind.String
                        ? EvalPointer(literal, scope, ctx) : null) is string key
                    && receiver is NeoObjectRecord { reference: { } parent } record
                    && ReferenceEquals(record.referenceIndex, ctx.rowReverseIndex)
                    && ReferenceEquals(record.Source, ctx.client.ReadTrackedReference(parent.valueId, ref parent.node, parent.ownership))
                    && record.Source.classId is string classId
                    && SurfaceRowMember(parent, classId, key, field.keyOf, ctx) is { member: ListMember list } entry
                    && entry.memberId == list.id && (assetIndex == null || list.id == assetIndex)
                    && record.TryGetValue(key, out var selected) && selected is string id
                    && client.PendingScriptWrites?.Touches(id) != true
                    && client.ChildValueOwnership(list, parent.ownership, id) is var owner
                    && (assetIndex == null || owner == NeoValueOwnership.Asset))
                {
                    ctx.client.ReadReplayField(parent.valueId, key);
                    ctx.client.ReadNestedConstructorResult(id);
                    NeoValueNode? node = null;
                    if (client.ReadTrackedReference(id, ref node, owner) is ArrayMemberValue { value: not null, valueType: null } stored)
                    {
                        return (stored, list, owner);
                    }
                }
                collection = RuntimeCollection(EvaluateKeyOf(field, receiver, scope, ctx), ctx);
            }
            else
                collection = EvalPointer(pointer, scope, ctx);
            return null;
        }

        private static (string valueId, NeoValueOwnership ownership) IndexSource(
            FunctionListIndexInfo info, NeoScriptScope scope, Context ctx)
        {
            if (ListOperand(info.collectionPointer, scope, ctx, out var collection, info.listMemberId) is { } stored)
                return (stored.row.id, stored.ownership);
            if (collection is null)
            {
                throw new NSGetterRuntimeError(
                    $"Cannot use List index '{info.schemaKey}' on null");
            }
            collection = UnwrapGeneratedValue(collection, ctx);
            if (collection is not object?[])
            {
                throw new NSGetterRuntimeError(
                    $"List index '{info.schemaKey}' receiver is not a schema-backed List");
            }
            if (FindRowReference(collection, ctx) is not { } row)
            {
                throw new NSGetterRuntimeError(
                    $"List index '{info.schemaKey}' receiver has no backing value row");
            }
            return (row.valueId, row.ownership);
        }

        private static object? EvalListIndex(
            FunctionListIndexInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            var row = IndexSource(info, scope, ctx);
            if (!ctx.client.TryGetMember(info.listMemberId, out ListMember? listMember))
            {
                throw new NSGetterRuntimeError(
                    $"List index IR references missing List member '{info.listMemberId}'");
            }

            NeoMemberList listNode;
            // An Asset List is immutable for the life of a candidate replay,
            // so its wrapper (and derived index) is resolved through the
            // committed registry rather than rebuilt inside every candidate.
            bool committedAssetList = row.ownership == NeoValueOwnership.Asset;
            bool found = committedAssetList
                ? ctx.client.TryGetCommittedNode(
                    info.listMemberId,
                    row.valueId,
                    row.ownership,
                    out NeoMember? existing)
                : ctx.client.TryGetNode(
                    info.listMemberId,
                    row.valueId,
                    row.ownership,
                    out existing);
            if (found && existing is NeoMemberList existingList)
            {
                listNode = existingList;
            }
            else
            {
                NeoMember created = committedAssetList
                    ? CreateCommittedListNode(ctx.client, listMember, row.valueId)
                    : NeoMember.CreateWritable(
                        ctx.client,
                        listMember,
                        row.valueId,
                        row.ownership);
                if (created is not NeoMemberList createdList)
                {
                    throw new NSGetterRuntimeError(
                        $"List index '{info.schemaKey}' could not materialize its runtime List node");
                }
                listNode = createdList;
            }

            if (info.keyKind != ListIndexKeyKind.String
                && info.keyKind != ListIndexKeyKind.Enum)
            {
                throw new NSGetterRuntimeError(
                    $"List index '{info.schemaKey}' has unknown key kind '{info.keyKind}'");
            }

            try
            {
                NeoRawListIndex index = listNode.GetDerivedIndex(info.schemaKey, info.unique);
                index.ValidateKeyContract(info.keyKind, info.keyEnumId);
                if (info.keyPointer is null)
                {
                    var view = new Dictionary<string, object?>();
                    foreach (string indexedKey in index.Keys)
                    {
                        if (info.unique)
                        {
                            if (index.TryGetUnique(indexedKey, out string? valueId))
                            {
                                view[indexedKey] = ResolveValueIfId(
                                    valueId,
                                    ctx,
                                    row.ownership);
                            }
                            continue;
                        }
                        IReadOnlyList<string> bucket = index.GetMany(indexedKey);
                        var bucketIds = new object?[bucket.Count];
                        for (int i = 0; i < bucket.Count; i++)
                        {
                            bucketIds[i] = ResolveValueIfId(
                                bucket[i],
                                ctx,
                                row.ownership);
                        }
                        view[indexedKey] = bucketIds;
                    }
                    return view;
                }

                object? key = EvalPointer(info.keyPointer, scope, ctx);
                if (key is not string rawKey)
                {
                    throw new NSGetterRuntimeError(
                        $"List index '{info.schemaKey}' key must be a String or Enum option id");
                }
                if (info.unique)
                {
                    if (!index.TryGetUnique(rawKey, out string? valueId))
                        return null;
                    return ResolveValueIfId(valueId, ctx, row.ownership);
                }
                IReadOnlyList<string> valueIds = index.GetMany(rawKey);
                var result = new object?[valueIds.Count];
                for (int i = 0; i < valueIds.Count; i++)
                    result[i] = valueIds[i];
                return result;
            }
            catch (InvalidOperationException error)
            {
                throw new NSGetterRuntimeError(
                    $"List index '{info.schemaKey}' failed: {error.Message}",
                    error);
            }
            catch (KeyNotFoundException error)
            {
                throw new NSGetterRuntimeError(
                    $"List index '{info.schemaKey}' is stale: {error.Message}");
            }
        }

        private static int VisibleCollectionLength(object? c, Context ctx)
        {
            if (c is IDictionary<string, object?> && FindRowReference(c, ctx) is { } reference)
            {
                if (ctx.client.PendingScriptWrites is { HasCollections: true } batch
                    && Answers(batch, reference.ownership, reference.valueId, PendingRead.Count) is { } pending)
                    return PendingCount(pending, ctx);
                if (reference.CollectionMember(ctx.client) is DictionaryMember { keyMemberId: not null } dictionary
                    && ctx.client.ReadValue(reference.ownership, reference.valueId, ref reference.node) is ObjectMemberValue row)
                    return DictionaryIndex(row, reference.ownership, dictionary, ctx).VisibleKeys!.Count;
                // Any other held write reaches the dictionary once it commits.
                ctx.client.ObserveScriptWrites(reference.valueId, reference.node);
            }
            return CollectionLength(c);
        }

        private static int CollectionLength(object? c)
        {
            if (c is RuntimeSet set)
                return set.Count;
            if (c is object?[] arr)
                return arr.Length;
            if (c is IDictionary<string, object?> dict)
                return dict.Count;
            if (c is string s)
                return s.Length;
            throw new NSGetterRuntimeError(
                $"Cannot Count() {ReceiverTypeName(c)}; expected list, dictionary, or string");
        }

        private static int CollectionEntryCount(object? collection)
        {
            if (collection is RuntimeSet set)
                return set.Count;
            if (collection is object?[] list)
                return list.Length;
            if (collection is IDictionary<string, object?> dictionary)
                return dictionary.Count;
            return 0;
        }

        // Native vector construction has no script frame. Its argument calls
        // carry their own locations; only a native failure needs this position.
        private static object EvalVectorAtSource(Pointer pointer, FunctionVectorConstructorInfo info, NeoScriptScope scope, Context ctx)
        {
            try
            {
                return EvalVectorConstructor(info, scope, ctx);
            }
            catch (Exception error) when (ctx.trace.Attach(error, pointer.source)) { throw; }
        }

        private static object EvalVectorConstructor(
            FunctionVectorConstructorInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            VectorShape shape = EvalVectorConstructorComponents(info, scope, ctx, out VectorComponents components);
            return BoxVector(components, shape);
        }

        private static VectorShape BuildVectorConstructorComponents(
            FunctionVectorConstructorInfo info,
            NeoScriptScope scope,
            Context ctx,
            out VectorComponents components)
        {
            components = default;
            Pointer[] pointers = info.componentPointers;
            int arity = pointers.Length;
            // Vectors and colors have at most four components; they stay in locals.
            double x = 0;
            double y = 0;
            double z = 0;
            double w = 0;
            for (int i = 0; i < arity; i++)
            {
                double component = VectorComponent(info.vectorType, pointers[i], scope, ctx);
                if (i == 0)
                    x = component;
                else if (i == 1)
                    y = component;
                else if (i == 2)
                    z = component;
                else if (i == 3)
                    w = component;
            }

            switch (info.vectorType)
            {
                case MemberKind.Vector2:
                    EnsureVectorArity(arity, 2, info.vectorType);
                    components.x = x;
                    components.y = y;
                    return VectorShape.Vector2;
                case MemberKind.Vector2Int:
                    EnsureVectorArity(arity, 2, info.vectorType);
                    RequireIntegerComponent(x, "x");
                    RequireIntegerComponent(y, "y");
                    components.x = x + 0d;
                    components.y = y + 0d;
                    return VectorShape.Vector2;
                case MemberKind.Vector3:
                    EnsureVectorArity(arity, 3, info.vectorType);
                    components.x = x;
                    components.y = y;
                    components.z = z;
                    return VectorShape.Vector3;
                case MemberKind.Vector3Int:
                    EnsureVectorArity(arity, 3, info.vectorType);
                    RequireIntegerComponent(x, "x");
                    RequireIntegerComponent(y, "y");
                    RequireIntegerComponent(z, "z");
                    components.x = x + 0d;
                    components.y = y + 0d;
                    components.z = z + 0d;
                    return VectorShape.Vector3;
                case MemberKind.Color:
                    EnsureVectorArity(arity, 4, info.vectorType);
                    components.x = ColorChannel(x, "r");
                    components.y = ColorChannel(y, "g");
                    components.z = ColorChannel(z, "b");
                    components.w = ColorChannel(w, "a");
                    return VectorShape.Color;
                default:
                    throw new NSGetterRuntimeError($"Unsupported vector constructor '{info.vectorType}'.");
            }
        }

        /// <summary>
        /// P42 decision D2: a colour channel outside <c>[0, 1]</c> is
        /// rejected, never clamped, as <c>NeoColorValueConverter</c> refuses
        /// one on deserialize.
        /// </summary>
        internal static float ColorChannel(double numeric, string channel)
        {
            if (double.IsNaN(numeric) || double.IsInfinity(numeric))
            {
                throw new NSGetterRuntimeError(
                    $"Colour channel '{channel}' must be a finite number.");
            }
            if (numeric < 0d || numeric > 1d)
            {
                throw new NSGetterRuntimeError(
                    $"Colour channel '{channel}' must be within [0, 1]; found {numeric}.");
            }
            return (float)numeric;
        }

        /// <summary>
        /// P42 §2.3. Evaluates the <c>imageSlice</c> intrinsic —
        /// <c>Images.&lt;Name&gt;.Slice(n)</c> — into the same
        /// <c>{ fileId, sliceIndex }</c> record a <see cref="SpriteMemberValue"/>
        /// unwraps to, so the produced value is interchangeable with a stored
        /// sprite everywhere downstream.
        ///
        /// <para>The registry symbol was already resolved to the project file
        /// record id by the compiler, against the project document; the file
        /// half therefore arrives here as a plain string and this evaluator
        /// looks nothing up. <see cref="NeoAssetDatabase"/> enters later, on
        /// the ordinary <c>NeoMemberSprite.Resolve()</c> path, once the record
        /// has been assigned to a sprite member — which is the one place the
        /// two runtimes resolve from different sources and is why
        /// <c>neoscript-registry-parity-fixture.json</c> exists. Validation
        /// order and message text are shared verbatim with the TS
        /// <c>evalImageSlice</c>.</para>
        /// </summary>
        private static object EvalImageSlice(
            FunctionImageSliceInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            if (EvalPointer(info.filePointer, scope, ctx) is not string fileId)
            {
                throw new NSGetterRuntimeError(
                    "Slice(index) requires a project image reference, but its receiver evaluated to a non-string value.",
                    NeoErrorContract.NeoArgumentError);
            }
            if (fileId.Length == 0)
            {
                throw new NSGetterRuntimeError(
                    "Slice(index) requires a project image reference.",
                    NeoErrorContract.NeoArgumentError);
            }
            var rawSliceIndex = EvalPointer(info.sliceIndexPointer, scope, ctx);
            if (!TryAsDouble(rawSliceIndex, out double sliceIndex)
                || double.IsNaN(sliceIndex)
                || double.IsInfinity(sliceIndex))
            {
                throw new NSGetterRuntimeError($"Slice index must be numeric; got {ReceiverTypeName(rawSliceIndex)}.", NeoErrorContract.NeoArgumentError);
            }
            if (!NeoNumbers.IsWhole(sliceIndex))
            {
                throw new NSGetterRuntimeError("Slice index must be a whole number.", NeoErrorContract.NeoArgumentError);
            }
            if (sliceIndex < 0)
            {
                throw new NSGetterRuntimeError("Slice index must be 0 or greater.", NeoErrorContract.NeoArgumentError);
            }
            return new Dictionary<string, object?>
            {
                ["fileId"] = fileId,
                ["sliceIndex"] = (int)sliceIndex,
            };
        }

        /// <summary>
        /// Evaluates a <c>decimalOp</c> builtin
        /// (<c>Round</c>/<c>Divide</c>/<c>ToFloat</c>/<c>ToDecimal</c> —
        /// specs/decimal-member.md decision 7), mirroring the TS
        /// evaluator's <c>NSFunctionType.decimalOp</c> case. All decimal
        /// math flows through <see cref="NeoDecimalMath"/>; its distinct
        /// failure exceptions map onto <see cref="NSGetterRuntimeError"/>
        /// with their messages preserved.
        /// </summary>
        private static object? EvalDecimalOp(
            FunctionDecimalOpInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            var receiverRaw = EvalPointer(info.receiverPointer, scope, ctx);
            if (receiverRaw is null)
            {
                throw new NSGetterRuntimeError($"Decimal {info.op} receiver is null.", NeoErrorContract.NeoNullReferenceError);
            }
            try
            {
                switch (info.op)
                {
                    case DecimalOpKind.Round:
                        return NeoDecimalMath.Round(
                            CoerceDecimalOperand(receiverRaw, "Round"),
                            EvalDecimalOpDigits(info, scope, ctx));
                    case DecimalOpKind.Divide:
                        {
                            if (info.argPointer is null)
                            {
                                throw new NSGetterRuntimeError(
                                    "Decimal Divide is missing its divisor pointer.");
                            }
                            var divisorRaw = EvalPointer(info.argPointer, scope, ctx);
                            if (divisorRaw is null)
                            {
                                throw new NSGetterRuntimeError("Decimal Divide divisor is null.", NeoErrorContract.NeoArgumentError);
                            }
                            return NeoDecimalMath.Divide(
                                CoerceDecimalOperand(receiverRaw, "Divide"),
                                CoerceDecimalOperand(divisorRaw, "Divide"),
                                EvalDecimalOpDigits(info, scope, ctx));
                        }
                    case DecimalOpKind.ToFloat:
                        return (double)(float)NeoDecimalMath.ToFloat(
                            CoerceDecimalOperand(receiverRaw, "ToFloat"));
                    case DecimalOpKind.ToDecimal:
                        {
                            if (!TryAsDouble(receiverRaw, out double floatValue))
                            {
                                throw new NSGetterRuntimeError(
                                    $"ToDecimal receiver must be a float; got {ReceiverTypeName(receiverRaw)}.");
                            }
                            return NeoDecimalMath.FromFloat(
                                floatValue,
                                EvalDecimalOpDigits(info, scope, ctx));
                        }
                    default:
                        throw new NSGetterRuntimeError($"Unknown decimal op '{info.op}'.");
                }
            }
            catch (DecimalOverflowException error)
            {
                throw new NeoRuntimeError(NeoErrorClass.NeoOverflowError, error.Message);
            }
            catch (DecimalDigitsRangeException error)
            {
                throw new NSGetterRuntimeError(error.Message, NeoErrorContract.NeoArgumentError);
            }
            catch (DecimalNonFiniteException error)
            {
                throw new NSGetterRuntimeError(error.Message, NeoErrorContract.NeoArithmeticError);
            }
        }

        /// <summary>
        /// Evaluates a decimalOp's <c>digitsPointer</c> to an integer digit
        /// count (mirror of the TS evaluator's lazy <c>digits()</c> helper —
        /// distinct errors for a missing pointer vs a non-integer value; the
        /// 0..28 range check lives in <see cref="NeoDecimalMath"/>).
        /// </summary>
        private static int EvalDecimalOpDigits(
            FunctionDecimalOpInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            if (info.digitsPointer is null)
            {
                throw new NSGetterRuntimeError(
                    $"Decimal {info.op} is missing its digits pointer.");
            }
            var value = EvalPointer(info.digitsPointer, scope, ctx);
            if (!TryAsDouble(value, out double number) || !NeoNumbers.IsWhole(number))
            {
                throw new NSGetterRuntimeError($"Decimal {info.op} digits argument must be an integer; got {ReceiverTypeName(value)}.", NeoErrorContract.NeoArgumentError);
            }
            return (int)number;
        }

        /// <summary>
        /// Evaluates a <c>stringOp</c> builtin (<c>ToLower</c>/<c>ToUpper</c>/
        /// <c>Trim</c>/<c>StartsWith</c>/<c>EndsWith</c>), mirroring the TS
        /// evaluator's <c>NSFunctionType.stringOp</c> case. This closes a
        /// pre-existing parity gap: the IR kind existed web-side but the
        /// dotnet converter had no <c>stringOp</c> variant, so such a
        /// function failed to deserialize.
        /// </summary>
        private static object EvalStringOp(
            FunctionStringOpInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            var receiver = EvalPointer(info.receiverPointer, scope, ctx);
            if (receiver is not string receiverText)
            {
                throw new NSGetterRuntimeError(
                    $"string.{info.op} receiver must be a string");
            }
            switch (info.op)
            {
                case StringOpKind.ToLower:
                    {
                        string result = Globalization.NeoUnicode.ToLowerInvariant(receiverText);
                        return result;
                    }
                case StringOpKind.ToUpper:
                    {
                        string result = Globalization.NeoUnicode.ToUpperInvariant(receiverText);
                        return result;
                    }
                case StringOpKind.Trim:
                    return NeoText.Trim(receiverText);
                case StringOpKind.Replace:
                    {
                        if (info.argPointer is null)
                            throw new NSGetterRuntimeError("string.Replace requires a search argument.", NeoErrorContract.NeoArgumentError);
                        if (info.replacementPointer is null)
                            throw new NSGetterRuntimeError("string.Replace requires a replacement argument.", NeoErrorContract.NeoArgumentError);
                        var search = EvalPointer(info.argPointer, scope, ctx);
                        var replacement = EvalPointer(info.replacementPointer, scope, ctx);
                        if (search is not string searchText)
                            throw new NSGetterRuntimeError("string.Replace search must be a string.", NeoErrorContract.NeoArgumentError);
                        if (replacement is not string replacementText)
                            throw new NSGetterRuntimeError("string.Replace replacement must be a string.", NeoErrorContract.NeoArgumentError);
                        if (searchText.Length == 0)
                            throw new NSGetterRuntimeError("string.Replace search must not be empty.", NeoErrorContract.NeoArgumentError);
                        return receiverText.Replace(searchText, replacementText);
                    }
                case StringOpKind.StartsWith:
                case StringOpKind.EndsWith:
                    {
                        if (info.argPointer is null)
                        {
                            throw new NSGetterRuntimeError(
                                $"string.{info.op} requires an argument");
                        }
                        var arg = EvalPointer(info.argPointer, scope, ctx);
                        if (arg is not string argText)
                        {
                            throw new NSGetterRuntimeError($"string.{info.op} argument must be a string", NeoErrorContract.NeoArgumentError);
                        }
                        // A shared box: a bool result allocates nothing.
                        return Box(info.op == StringOpKind.StartsWith
                            ? receiverText.StartsWith(argText, StringComparison.Ordinal)
                            : receiverText.EndsWith(argText, StringComparison.Ordinal));
                    }
                default:
                    throw new NSGetterRuntimeError($"Unknown string op {info.op}");
            }
        }

        // ---------------------------------------------------------------
        // String library and number text (P115 §4.3). Arguments are read
        // up front, receiver first, then handed to NeoText, the mirror of
        // the web's text core.
        // ---------------------------------------------------------------

        private static object? EvalTextOp(
            FunctionTextOpInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            TextOpCode code = TextOpCodeOf(info);
            if (code == TextOpCode.Substring)
                return EvalSubstring(info, scope, ctx);
            if (code != TextOpCode.General)
            {
                object? value = EvalTextNumber(info, code, scope, ctx, out double number);
                // ApplyTextOp boxes an int result as an int.
                return ArithmeticValue.IsBare(value) ? Box((int)number) : value;
            }
            // Every op only reads its arguments.
            object?[] args = NeoArgumentArrays.Rent(info.argPointers.Length);
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    args[i] = EvalPointer(info.argPointers[i], scope, ctx);
                }
                if (info.number is string number)
                    return LegacyNumberText(number, info.op, args);
                return ApplyTextOp(info.op, args, ctx);
            }
            finally
            {
                NeoArgumentArrays.Return(args);
            }
        }

        /// <summary>
        /// The ops that read their arguments without an array, at the arity
        /// <see cref="ApplyTextOp"/> reads in full. Anything else is General.
        /// </summary>
        private static TextOpCode TextOpCodeOf(FunctionTextOpInfo info)
        {
            TextOpCode code = info.code;
            if (code != TextOpCode.Unresolved)
                return code;
            int arity = info.argPointers.Length;
            code = TextOpCode.General;
            if (info.number is null)
            {
                switch (info.op)
                {
                    case TextOpKind.Length when arity == 1:
                        code = TextOpCode.Length;
                        break;
                    case TextOpKind.IndexOf when arity == 2:
                        code = TextOpCode.IndexOf;
                        break;
                    case TextOpKind.Substring when arity is 2 or 3:
                        code = TextOpCode.Substring;
                        break;
                }
            }
            info.code = code;
            return code;
        }

        /// <summary>
        /// <c>Length</c> or <c>IndexOf</c> as an unboxed number. Arguments
        /// read as <see cref="EvalTextOp"/> reads them; any it would reject go
        /// to <see cref="ApplyTextOp"/> for the same error.
        /// </summary>
        private static object? EvalTextNumber(FunctionTextOpInfo info, TextOpCode code, NeoScriptScope scope, Context ctx, out double number)
        {
            Pointer[] pointers = info.argPointers;
            object? text = EvalPointer(pointers[0], scope, ctx);
            if (code == TextOpCode.Length)
            {
                if (text is string value)
                {
                    number = value.Length;
                    return ctx.bareNumber;
                }
                number = 0;
                return ApplyTextOpTo(info, text, null, null, ctx);
            }
            object? search = EvalPointer(pointers[1], scope, ctx);
            if (text is string source && search is string sought)
            {
                number = NeoText.IndexOf(source, sought);
                return ctx.bareNumber;
            }
            number = 0;
            return ApplyTextOpTo(info, text, search, null, ctx);
        }

        /// <summary><c>Substring</c> with its int arguments read unboxed.</summary>
        private static object? EvalSubstring(FunctionTextOpInfo info, NeoScriptScope scope, Context ctx)
        {
            Pointer[] pointers = info.argPointers;
            object? text = EvalPointer(pointers[0], scope, ctx);
            object? start = EvaluateValue(pointers[1], scope, ctx, out double startNumber);
            bool hasLength = pointers.Length > 2;
            object? length = null;
            double lengthNumber = 0;
            if (hasLength)
                length = EvaluateValue(pointers[2], scope, ctx, out lengthNumber);
            int count = 0;
            if (text is string value
                && TextIntOperand(start, startNumber, out int startIndex)
                && (!hasLength || TextIntOperand(length, lengthNumber, out count)))
            {
                return NeoText.Substring(value, startIndex, hasLength ? count : (int?)null);
            }
            return ApplyTextOpTo(
                info,
                text,
                ArithmeticValue.Box(start, startNumber),
                hasLength ? ArithmeticValue.Box(length, lengthNumber) : null,
                ctx);
        }

        /// <summary><see cref="TextIntArgument"/>'s test on an <see cref="EvaluateValue"/> result.</summary>
        private static bool TextIntOperand(object? value, double number, out int result)
        {
            if (!ArithmeticValue.IsBare(value) && !TryAsDouble(value, out number)
                || !NeoNumbers.IsWhole(number)
                || number < int.MinValue
                || number > int.MaxValue)
            {
                result = 0;
                return false;
            }
            result = (int)number;
            return true;
        }

        /// <summary><see cref="ApplyTextOp"/> on arguments already read, for its errors.</summary>
        private static object? ApplyTextOpTo(FunctionTextOpInfo info, object? first, object? second, object? third, Context ctx)
        {
            object?[] args = NeoArgumentArrays.Rent(info.argPointers.Length);
            try
            {
                args[0] = first;
                if (args.Length > 1)
                    args[1] = second;
                if (args.Length > 2)
                    args[2] = third;
                return ApplyTextOp(info.op, args, ctx);
            }
            finally
            {
                NeoArgumentArrays.Return(args);
            }
        }

        /// <summary>
        /// A text op as an arithmetic or comparison operand: <c>Length</c>
        /// and <c>IndexOf</c> stay unboxed, at their pointer's trace position.
        /// </summary>
        private static object? EvalTextOpOperand(Pointer pointer, FunctionTextOpInfo info, NeoScriptScope scope, Context ctx, out double number)
        {
            TextOpCode code = TextOpCodeOf(info);
            if (code is not (TextOpCode.Length or TextOpCode.IndexOf))
                return EvaluateValue(pointer, scope, ctx, out number);
            if (pointer.source is null)
                return EvalTextNumber(info, code, scope, ctx, out number);
            long previous = ctx.trace.CurrentPosition;
            ctx.trace.Position(pointer.source);
            try
            {
                return EvalTextNumber(info, code, scope, ctx, out number);
            }
            catch (Exception error) when (ctx.trace.Attach(error))
            {
                throw;
            }
            finally
            {
                ctx.trace.Position(previous);
            }
        }

        private static object? ApplyTextOp(string op, object?[] args, Context ctx)
        {
            const string type = "string";
            switch (op)
            {
                case TextOpKind.Length:
                    return Box(TextStringArgument(args, 0, type, op).Length);
                case TextOpKind.Substring:
                    return NeoText.Substring(
                        TextStringArgument(args, 0, type, op),
                        TextIntArgument(args, 1, type, op),
                        args.Length > 2 ? TextIntArgument(args, 2, type, op) : null);
                case TextOpKind.IndexOf:
                    return Box(NeoText.IndexOf(
                        TextStringArgument(args, 0, type, op),
                        TextStringArgument(args, 1, type, op)));
                case TextOpKind.LastIndexOf:
                    return Box(NeoText.LastIndexOf(
                        TextStringArgument(args, 0, type, op),
                        TextStringArgument(args, 1, type, op)));
                case TextOpKind.Split:
                    return NeoText.Split(
                        TextStringArgument(args, 0, type, op),
                        TextStringArgument(args, 1, type, op));
                case TextOpKind.PadLeft:
                case TextOpKind.PadRight:
                    return NeoText.Pad(
                        op == TextOpKind.PadLeft ? "PadLeft" : "PadRight",
                        TextStringArgument(args, 0, type, op),
                        TextIntArgument(args, 1, type, op),
                        args.Length > 2 ? TextStringArgument(args, 2, type, op) : " ");
                case TextOpKind.TrimStart:
                    return NeoText.TrimStart(TextStringArgument(args, 0, type, op));
                case TextOpKind.TrimEnd:
                    return NeoText.TrimEnd(TextStringArgument(args, 0, type, op));
                case TextOpKind.Join:
                    return NeoText.Join(
                        TextStringArgument(args, 0, type, op),
                        JoinEntries(TextArgument(args, 1, type, op), ctx));
                case TextOpKind.IsNullOrEmpty:
                    return Box(TextNullableStringArgument(args, 0, type, op) is not { Length: > 0 });
                case TextOpKind.IsNullOrWhiteSpace:
                    return Box(NeoText.IsNullOrWhiteSpace(TextNullableStringArgument(args, 0, type, op)));
                default:
                    throw new NSGetterRuntimeError($"Unknown text op '{op}'.");
            }
        }

        /// <summary><c>string.Join</c>'s entries in <c>foreach</c> order.</summary>
        private static string?[] JoinEntries(object? collection, Context ctx)
        {
            var snapshot = new CollectionSnapshot();
            snapshot.Take(collection, ctx);
            var entries = new string?[snapshot.Count];
            for (int i = 0; i < entries.Length; i++)
            {
                object? entry = snapshot.Resolve(i, ctx);
                if (entry is not null && entry is not string)
                    throw new NSGetterRuntimeError("string.Join entries must be strings.", NeoErrorContract.NeoArgumentError);
                entries[i] = (string?)entry;
            }
            return entries;
        }

        // The member an error names is only built when one is thrown.
        private static object? TextArgument(object?[] args, int index, string type, string op)
        {
            if (index >= args.Length)
                throw new NSGetterRuntimeError($"{type}.{TextOpMemberName(op)} is missing argument {index + 1}.");
            return args[index];
        }

        private static string TextStringArgument(object?[] args, int index, string type, string op)
        {
            if (TextArgument(args, index, type, op) is not string text)
                throw new NSGetterRuntimeError($"{type}.{TextOpMemberName(op)} argument {index + 1} must be a string.", NeoErrorContract.NeoArgumentError);
            return text;
        }

        private static string? TextNullableStringArgument(object?[] args, int index, string type, string op)
        {
            if (TextArgument(args, index, type, op) is null)
                return null;
            return TextStringArgument(args, index, type, op);
        }

        private static int TextIntArgument(object?[] args, int index, string type, string op)
        {
            object? value = TextArgument(args, index, type, op);
            if (!TryAsDouble(value, out double number)
                || !NeoNumbers.IsWhole(number)
                || number < int.MinValue
                || number > int.MaxValue)
            {
                throw new NSGetterRuntimeError($"{type}.{TextOpMemberName(op)} argument {index + 1} must be an int.", NeoErrorContract.NeoArgumentError);
            }
            return (int)number;
        }

        /// <summary>A <see cref="TextOpKind"/> as authors write it, for runtime error text.</summary>
        private static string TextOpMemberName(string op)
        {
            switch (op)
            {
                case TextOpKind.Length:
                    return "Length";
                case TextOpKind.Substring:
                    return "Substring";
                case TextOpKind.IndexOf:
                    return "IndexOf";
                case TextOpKind.LastIndexOf:
                    return "LastIndexOf";
                case TextOpKind.Split:
                    return "Split";
                case TextOpKind.PadLeft:
                    return "PadLeft";
                case TextOpKind.PadRight:
                    return "PadRight";
                case TextOpKind.TrimStart:
                    return "TrimStart";
                case TextOpKind.TrimEnd:
                    return "TrimEnd";
                case TextOpKind.Join:
                    return "Join";
                case TextOpKind.IsNullOrEmpty:
                    return "IsNullOrEmpty";
                case TextOpKind.IsNullOrWhiteSpace:
                    return "IsNullOrWhiteSpace";
                case TextOpKind.Parse:
                    return "Parse";
                case TextOpKind.TryParse:
                    return "TryParse";
                default:
                    return op;
            }
        }

        // ---------------------------------------------------------------
        // Math builtins (P69 §5.2). `Math` is a compiler intrinsic, not a
        // class: arguments arrive as plain pointers and results are ordinary
        // numbers — boxed doubles on the float path, canonical decimal
        // strings on the decimal path, exactly like arithmetic operations.
        // ---------------------------------------------------------------

        /// <summary>
        /// P69 §5.3 — the clamp bounds error, shared by the float and the
        /// decimal arm. Like every Math error it names no value: the parity
        /// harness compares these strings byte-for-byte and number
        /// stringification differs between hosts at the extremes.
        /// </summary>
        private const string MathClampBoundsMessage = "Math.Clamp requires min <= max.";

        /// <summary>
        /// Evaluates a <c>mathOp</c> builtin — the <c>Math</c> namespace's
        /// numeric functions — mirroring the TS evaluator's
        /// <c>NSFunctionType.mathOp</c> case. Float arms delegate straight to
        /// <see cref="System.Math"/>; <c>decimal</c>-stamped arms run the
        /// exact decimal core (<see cref="NeoDecimalMath"/>), the same split
        /// arithmetic operations make. Every failure is a plain
        /// <see cref="NSGetterRuntimeError"/>, so authored <c>try</c> can
        /// catch it like division by zero.
        /// </summary>
        private static object? EvalMathAtSource(Pointer pointer, FunctionMathOpInfo info, NeoScriptScope scope, Context ctx, out double number)
        {
            try
            {
                return EvalMathOp(info, scope, ctx, out number);
            }
            catch (Exception error) when (ctx.trace.Attach(error, pointer.source))
            {
                throw;
            }
        }

        private static object? EvalMathOp(
            FunctionMathOpInfo info,
            NeoScriptScope scope,
            Context ctx,
            out double number)
        {
            // A float site whose arity checked once; unboxed numbers need no
            // per-argument test.
            int arity = info.floatArity;
            if (arity == 0)
                return EvalMathOpChecked(info, scope, ctx, out number);
            Pointer[] pointers = info.argPointers;
            object? r0 = EvaluateValue(pointers[0], scope, ctx, out double v0);
            object? r1 = null;
            object? r2 = null;
            double v1 = 0;
            double v2 = 0;
            if (arity > 1)
                r1 = EvaluateValue(pointers[1], scope, ctx, out v1);
            if (arity > 2)
                r2 = EvaluateValue(pointers[2], scope, ctx, out v2);
            if (!ArithmeticValue.IsBare(r0)
                || arity > 1 && !ArithmeticValue.IsBare(r1)
                || arity > 2 && !ArithmeticValue.IsBare(r2))
            {
                return ApplyMathOp(info, info.parsedOp, arity, r0, v0, r1, v1, r2, v2, ctx, out number);
            }
            MathOp op = info.parsedOp;
            if (op == MathOp.Abs && info.numeric == ArithmeticNumeric.Int)
            {
                number = NeoInt32.Abs(NeoInt32.Wrap(v0));
                return ctx.bareNumber;
            }
            number = EvalFloatMathOp(op, info.op, v0, v1, v2);
            return ctx.bareNumber;
        }

        private static object? EvalMathOpChecked(
            FunctionMathOpInfo info,
            NeoScriptScope scope,
            Context ctx,
            out double number)
        {
            MathOp op = MathOf(info);
            int arity = MathOpArity(op);
            if (info.argPointers.Length != arity)
            {
                throw new NSGetterRuntimeError(
                    $"Math.{MathOpFunctionName(info.op)} takes {arity} arguments; got {info.argPointers.Length}.");
            }
            if (info.isDecimal != true)
                info.floatArity = (byte)arity;
            // Math intrinsics take at most three operands. Plain locals, not a
            // span or a capturing helper: either moves them to memory, where
            // every reference store pays a write barrier.
            Pointer[] pointers = info.argPointers;
            object? r0 = EvaluateValue(pointers[0], scope, ctx, out double v0);
            object? r1 = null;
            object? r2 = null;
            double v1 = 0;
            double v2 = 0;
            if (arity > 1)
                r1 = EvaluateValue(pointers[1], scope, ctx, out v1);
            if (arity > 2)
                r2 = EvaluateValue(pointers[2], scope, ctx, out v2);
            return ApplyMathOp(info, op, arity, r0, v0, r1, v1, r2, v2, ctx, out number);
        }

        /// <summary>A math op on its evaluated arguments, validating each.</summary>
        private static object? ApplyMathOp(
            FunctionMathOpInfo info,
            MathOp op,
            int arity,
            object? r0,
            double v0,
            object? r1,
            double v1,
            object? r2,
            double v2,
            Context ctx,
            out double number)
        {
            // Evaluate all arguments before validating any of them.
            if (r0 is null || (arity > 1 && r1 is null) || (arity > 2 && r2 is null))
                throw new NSGetterRuntimeError($"Math.{MathOpFunctionName(info.op)} argument is null.", NeoErrorContract.NeoArgumentError);
            if (info.isDecimal == true)
            {
                var decimalArgs = new object?[arity];
                decimalArgs[0] = ArithmeticValue.Box(r0, v0);
                if (arity > 1)
                    decimalArgs[1] = ArithmeticValue.Box(r1, v1);
                if (arity > 2)
                    decimalArgs[2] = ArithmeticValue.Box(r2, v2);
                number = 0;
                return EvalDecimalMathOp(op, MathOpFunctionName(info.op), decimalArgs);
            }
            v0 = FloatMathArgument(info.op, r0, v0);
            if (arity > 1)
                v1 = FloatMathArgument(info.op, r1, v1);
            if (arity > 2)
                v2 = FloatMathArgument(info.op, r2, v2);
            // Math.Abs(int) negates in int32, so int.MinValue overflows (P127 §3.1).
            // The other int overloads agree with the double arm on every int.
            if (op == MathOp.Abs && info.numeric == ArithmeticNumeric.Int)
            {
                number = NeoInt32.Abs(NeoInt32.Wrap(v0));
                return ctx.bareNumber;
            }
            number = EvalFloatMathOp(op, info.op, v0, v1, v2);
            return ctx.bareNumber;
        }

        private static double FloatMathArgument(string wireOp, object? value, double number)
        {
            if (!ArithmeticValue.IsNumeric(value))
                throw new NSGetterRuntimeError($"Math.{MathOpFunctionName(wireOp)} argument is not numeric: {ReceiverTypeName(value)}.", NeoErrorContract.NeoArgumentError);
            return ArithmeticValue.NumberOf(value, number);
        }

        /// <summary>
        /// The IEEE double arm. Results are boxed doubles even where the
        /// declared type is Int (<c>Round</c>/<c>Floor</c>/<c>Ceiling</c>/
        /// <c>Truncate</c>/<c>Sign</c>) — NeoScript's Int is an integral
        /// Float at runtime — which is exactly why the four Int-returning
        /// conversions reject a non-finite argument up front instead of
        /// minting a value the runtime's integral validation would refuse
        /// downstream (P69 §2.5).
        /// </summary>
        /// <param name="wireOp">The op as the IR spells it, for error messages.</param>
        /// <param name="a">The first operand.</param>
        /// <param name="b">The second operand of a binary or ternary op.</param>
        /// <param name="c">The third operand of a ternary op.</param>
        private static double EvalFloatMathOp(MathOp op, string wireOp, double a, double b, double c)
        {
            switch (op)
            {
                // Mono's Math.Min/Max return the second equal operand. Handle
                // signed zero explicitly to match JavaScript on either ordering.
                case MathOp.Min:
                    return a == 0 && b == 0 ? (BitConverter.DoubleToInt64Bits(a) < 0 ? a : b) : System.Math.Min(a, b);
                case MathOp.Max:
                    return a == 0 && b == 0 ? (BitConverter.DoubleToInt64Bits(a) < 0 ? b : a) : System.Math.Max(a, b);
                case MathOp.Clamp:
                    {
                        // System.Math.Clamp's algorithm, spelled out because the
                        // web has no native clamp and the guard must raise our
                        // message rather than the host's (P69 §2.3). The guard is
                        // a real comparison, so NaN bounds never trip it, and a
                        // NaN value falls through both tests and is returned.
                        double value = a;
                        double min = b;
                        double max = c;
                        if (min > max)
                        {
                            throw new NSGetterRuntimeError(MathClampBoundsMessage, NeoErrorContract.NeoArgumentError);
                        }
                        if (value < min)
                            return min;
                        if (value > max)
                            return max;
                        return value;
                    }
                case MathOp.Round:
                    RequireFiniteMathArgument(wireOp, a);
                    // System.Math.Round(double)'s default midpoint mode is
                    // already ToEven, and half-even is the pinned
                    // cross-runtime contract (P69 §2.4) — the same midpoint
                    // rule decimal.Round(digits) has always used. The web
                    // evaluator hand-rolls it, because JS rounds half up.
                    return System.Math.Round(a);
                case MathOp.Floor:
                    RequireFiniteMathArgument(wireOp, a);
                    return System.Math.Floor(a);
                case MathOp.Ceiling:
                    RequireFiniteMathArgument(wireOp, a);
                    return System.Math.Ceiling(a);
                case MathOp.Truncate:
                    RequireFiniteMathArgument(wireOp, a);
                    return System.Math.Truncate(a);
                case MathOp.Abs:
                    return System.Math.Abs(a);
                case MathOp.Sign:
                    {
                        // System.Math.Sign's three-way answer, not JS's ±0/NaN
                        // one: NaN is a runtime error and both zeros give 0
                        // (P69 §2.6).
                        double value = a;
                        if (double.IsNaN(value))
                        {
                            throw new NSGetterRuntimeError("Math.Sign is undefined for NaN.", NeoErrorContract.NeoArithmeticError);
                        }
                        if (value > 0)
                            return 1d;
                        if (value < 0)
                            return -1d;
                        return 0d;
                    }
                // Correctly rounded by IEEE 754 in both hosts, then to the
                // 32-bit float Sqrt returns. NaN for a negative argument.
                case MathOp.Sqrt:
                    return (double)(float)System.Math.Sqrt(a);
                case MathOp.Pow:
                case MathOp.Exp:
                case MathOp.Log:
                case MathOp.Log10:
                case MathOp.Sin:
                case MathOp.Cos:
                case MathOp.Tan:
                case MathOp.Asin:
                case MathOp.Acos:
                case MathOp.Atan:
                case MathOp.Atan2:
                case MathOp.Lerp:
                case MathOp.InverseLerp:
                case MathOp.MoveTowards:
                case MathOp.Repeat:
                case MathOp.PingPong:
                    return NeoExtendedMath.Evaluate(op, (float)a, (float)b, (float)c);
                default:
                    throw new NSGetterRuntimeError($"Unknown math op '{wireOp}'.");
            }
        }

        /// <summary>
        /// The exact-decimal arm: operands are canonical decimal strings (Int
        /// arguments widen exactly through
        /// <see cref="CoerceDecimalOperand"/>), and results stay decimals —
        /// canonical scale-0 for the integer-valued ops, matching
        /// <c>System.Math.Floor(decimal)</c>'s shape — except <c>Sign</c>,
        /// which is Int-typed on every numeric input.
        /// </summary>
        private static object EvalDecimalMathOp(MathOp op, string name, object?[] args)
        {
            var values = new string[args.Length];
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] is not string && !TryAsDouble(args[i], out _))
                {
                    throw new NSGetterRuntimeError($"Math.{name} argument is not numeric: {ReceiverTypeName(args[i])}.", NeoErrorContract.NeoArgumentError);
                }
                // The widening seam's own messages name the operation, and
                // the web evaluator spells that context `Math.<Fn>`; these
                // strings are parity-compared like every other one.
                values[i] = CoerceDecimalOperand(args[i], $"Math.{name}");
            }
            try
            {
                switch (op)
                {
                    // Ties return the first argument, which is observable:
                    // "1.10" and "1.1" are equal but not interchangeable.
                    case MathOp.Min:
                        return NeoDecimalMath.Min(values[0], values[1]);
                    case MathOp.Max:
                        return NeoDecimalMath.Max(values[0], values[1]);
                    case MathOp.Clamp:
                        {
                            // The §2.3 algorithm again, on exact comparisons; a
                            // decimal is never NaN, so nothing falls through.
                            if (NeoDecimalMath.Compare(values[1], values[2]) > 0)
                            {
                                throw new NSGetterRuntimeError(MathClampBoundsMessage, NeoErrorContract.NeoArgumentError);
                            }
                            if (NeoDecimalMath.Compare(values[0], values[1]) < 0)
                                return values[1];
                            if (NeoDecimalMath.Compare(values[0], values[2]) > 0)
                                return values[2];
                            return values[0];
                        }
                    // Round(decimal) is defined as exactly x.Round(0), so the
                    // two spellings run the same code and can never drift.
                    case MathOp.Round:
                        return NeoDecimalMath.Round(values[0], 0);
                    case MathOp.Floor:
                        return NeoDecimalMath.Floor(values[0]);
                    case MathOp.Ceiling:
                        return NeoDecimalMath.Ceiling(values[0]);
                    case MathOp.Truncate:
                        return NeoDecimalMath.Truncate(values[0]);
                    case MathOp.Abs:
                        return NeoDecimalMath.Abs(values[0]);
                    case MathOp.Sign:
                        return (double)NeoDecimalMath.Compare(values[0], "0");
                    default:
                        // Sqrt is the one op the compiler refuses on decimals:
                        // no exact decimal square root exists (P69 §2.6).
                        throw new NSGetterRuntimeError(
                            $"Math.{name} does not accept decimal arguments.");
                }
            }
            catch (DecimalOverflowException error)
            {
                throw new NeoRuntimeError(NeoErrorClass.NeoOverflowError, error.Message);
            }
        }

        /// <summary>
        /// Guards the Int-returning ops: a non-finite Float would mint an
        /// Int-typed NaN or Infinity, which the runtime's own integral
        /// validation refuses downstream (P69 §2.5). Min/Max/Clamp/Abs/Sqrt
        /// stay Float-typed and keep host non-finite semantics.
        /// </summary>
        private static void RequireFiniteMathArgument(string wireOp, double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                throw new NSGetterRuntimeError($"Math.{MathOpFunctionName(wireOp)} requires a finite argument.", NeoErrorContract.NeoArgumentError);
            }
        }

        /// <summary>
        /// C#-cased name of a <see cref="MathOpKind"/> as it appears in the
        /// runtime error contract (<c>Math.Ceiling …</c>). An unrecognized op
        /// falls back to its wire spelling; the dispatch switch is what
        /// rejects it.
        /// </summary>
        private static string MathOpFunctionName(string op)
        {
            switch (op)
            {
                case MathOpKind.Min:
                    return "Min";
                case MathOpKind.Max:
                    return "Max";
                case MathOpKind.Clamp:
                    return "Clamp";
                case MathOpKind.Round:
                    return "Round";
                case MathOpKind.Floor:
                    return "Floor";
                case MathOpKind.Ceiling:
                    return "Ceiling";
                case MathOpKind.Truncate:
                    return "Truncate";
                case MathOpKind.Abs:
                    return "Abs";
                case MathOpKind.Sign:
                    return "Sign";
                case MathOpKind.Sqrt:
                    return "Sqrt";
                case MathOpKind.Pow:
                    return "Pow";
                case MathOpKind.Exp:
                    return "Exp";
                case MathOpKind.Log:
                    return "Log";
                case MathOpKind.Log10:
                    return "Log10";
                case MathOpKind.Sin:
                    return "Sin";
                case MathOpKind.Cos:
                    return "Cos";
                case MathOpKind.Tan:
                    return "Tan";
                case MathOpKind.Asin:
                    return "Asin";
                case MathOpKind.Acos:
                    return "Acos";
                case MathOpKind.Atan:
                    return "Atan";
                case MathOpKind.Atan2:
                    return "Atan2";
                case MathOpKind.Lerp:
                    return "Lerp";
                case MathOpKind.InverseLerp:
                    return "InverseLerp";
                case MathOpKind.MoveTowards:
                    return "MoveTowards";
                case MathOpKind.Repeat:
                    return "Repeat";
                case MathOpKind.PingPong:
                    return "PingPong";

                default:
                    return op;
            }
        }

        /// <summary>
        /// Declared argument count of a <see cref="MathOpKind"/> — defensive,
        /// since the compiler already enforces arity; an unrecognized op is
        /// treated as unary so the dispatch switch reports it.
        /// </summary>
        private static int MathOpArity(MathOp op)
        {
            switch (op)
            {
                case MathOp.Clamp:
                case MathOp.Lerp:
                case MathOp.InverseLerp:
                case MathOp.MoveTowards:
                    return 3;
                case MathOp.Min:
                case MathOp.Max:
                case MathOp.Pow:
                case MathOp.Atan2:
                case MathOp.Repeat:
                case MathOp.PingPong:
                    return 2;
                default:
                    return 1;
            }
        }

        // The op parsed once per call site: a string switch hashes and
        // compares it on every evaluation.
        private static MathOp MathOf(FunctionMathOpInfo info)
        {
            if (info.parsedOp != MathOp.Unresolved)
                return info.parsedOp;
            return info.parsedOp = info.op switch
            {
                MathOpKind.Min => MathOp.Min,
                MathOpKind.Max => MathOp.Max,
                MathOpKind.Clamp => MathOp.Clamp,
                MathOpKind.Round => MathOp.Round,
                MathOpKind.Floor => MathOp.Floor,
                MathOpKind.Ceiling => MathOp.Ceiling,
                MathOpKind.Truncate => MathOp.Truncate,
                MathOpKind.Abs => MathOp.Abs,
                MathOpKind.Sign => MathOp.Sign,
                MathOpKind.Sqrt => MathOp.Sqrt,
                MathOpKind.Pow => MathOp.Pow,
                MathOpKind.Exp => MathOp.Exp,
                MathOpKind.Log => MathOp.Log,
                MathOpKind.Log10 => MathOp.Log10,
                MathOpKind.Sin => MathOp.Sin,
                MathOpKind.Cos => MathOp.Cos,
                MathOpKind.Tan => MathOp.Tan,
                MathOpKind.Asin => MathOp.Asin,
                MathOpKind.Acos => MathOp.Acos,
                MathOpKind.Atan => MathOp.Atan,
                MathOpKind.Atan2 => MathOp.Atan2,
                MathOpKind.Lerp => MathOp.Lerp,
                MathOpKind.InverseLerp => MathOp.InverseLerp,
                MathOpKind.MoveTowards => MathOp.MoveTowards,
                MathOpKind.Repeat => MathOp.Repeat,
                MathOpKind.PingPong => MathOp.PingPong,

                _ => MathOp.Unknown,
            };
        }

        // ---------------------------------------------------------------
        // List statics (P71 §5.2). `List` is a builtin type, not a class:
        // `List.Repeat` arrives as a compiler intrinsic with two named
        // argument pointers and produces the same untyped entry array a list
        // literal does.
        // ---------------------------------------------------------------

        /// <summary>
        /// Evaluates a <c>listRepeat</c> builtin — <c>List.Repeat(value,
        /// count)</c> — mirroring the TS evaluator's
        /// <c>NSFunctionType.listRepeat</c> case. The value is evaluated
        /// exactly once and the count exactly once, in that order, so side
        /// effects in either operand happen once regardless of how many
        /// entries come out. Every entry is that single evaluated value: for
        /// reference-typed entries this is the same reference repeated,
        /// precisely <c>Enumerable.Repeat</c>'s semantics (P71 §3).
        ///
        /// <para><c>info.entryTypeInfo</c> is the compile-time join result and
        /// is deliberately not consulted here — this runtime stores entries
        /// untyped, exactly as the <see cref="ListLiteralPointer"/> arm does
        /// with its own <c>typeInfo</c>; the field exists for hosts that
        /// materialize typed collections.</para>
        /// </summary>
        private static object EvalListRepeat(
            FunctionListRepeatInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            object? value = CoerceNumericBinding(EvalPointer(info.valuePointer, scope, ctx), info.entryTypeInfo, "repeated entry", ctx);
            double count = IntegerArgument(
                EvalPointer(info.countPointer, scope, ctx),
                "List.Repeat count");
            if (count < 0)
            {
                throw new NSGetterRuntimeError(
                    $"List.Repeat count must be non-negative; got {FormatIntegralArgument(count)}.");
            }
            if (count > int.MaxValue)
            {
                throw new NSGetterRuntimeError(
                    $"List.Repeat count must be at most {int.MaxValue}; got {FormatIntegralArgument(count)}.");
            }
            var entries = new object?[(int)count];
            for (int i = 0; i < entries.Length; i++)
            {
                entries[i] = value;
            }
            return entries;
        }

        /// <summary>
        /// The TS evaluator's <c>numberArg</c>: an argument that must be an
        /// integer, rejected with the same wording on both runtimes. Booleans,
        /// strings, and decimals (canonical strings here) are non-numeric and
        /// fail the same way a fractional double does.
        /// </summary>
        private static double IntegerArgument(object? value, string name)
        {
            if (TryAsDouble(value, out double number)
                && !double.IsNaN(number)
                && !double.IsInfinity(number)
                && NeoNumbers.IsWhole(number))
            {
                return number;
            }
            throw new NSGetterRuntimeError($"{name} must be an integer", NeoErrorContract.NeoArgumentError);
        }

        /// <summary>
        /// Renders an already-integral argument the way the TS evaluator's
        /// template literal does, so the error text is byte-identical:
        /// invariant digits with no decimal point. Magnitudes past
        /// <see cref="long"/> keep round-trip formatting rather than
        /// overflowing the cast.
        /// </summary>
        private static string FormatIntegralArgument(double value)
        {
            return value >= long.MinValue && value <= long.MaxValue
                ? ((long)value).ToString(CultureInfo.InvariantCulture)
                : value.ToString("R", CultureInfo.InvariantCulture);
        }

        // A computed component arrives unboxed, like an arithmetic operand.
        private static double VectorComponent(
            MemberKind vectorType,
            Pointer pointer,
            NeoScriptScope scope,
            Context ctx)
        {
            object? raw = EvaluateValue(pointer, scope, ctx, out double numeric);
            bool integer = vectorType is MemberKind.Vector2Int or MemberKind.Vector3Int;
            if ((!ArithmeticValue.IsBare(raw) && !TryAsDouble(raw, out numeric))
                || (integer && (double.IsNaN(numeric) || double.IsInfinity(numeric))))
            {
                throw new NSGetterRuntimeError(
                    $"{vectorType} component must be numeric; got {ReceiverTypeName(ArithmeticValue.Box(raw, numeric))}.");
            }
            return integer ? numeric : (float)numeric;
        }

        private static void EnsureVectorArity(
            int arity,
            int expected,
            MemberKind vectorType)
        {
            if (arity != expected)
            {
                throw new NSGetterRuntimeError(
                    $"{vectorType} takes {expected} numeric arguments, got {arity}.");
            }
        }

        private static void RequireIntegerComponent(double value, string component)
        {
            if (!NeoNumbers.IsWhole(value))
            {
                throw new NSGetterRuntimeError($"Vector component '{component}' must be an integer.", NeoErrorContract.NeoArgumentError);
            }
        }

        /// <summary>
        /// The slot target of a multi-select Lookup of slot references
        /// (P112 §1.1), whose ids read as references to their rows; else null.
        /// </summary>
        private static TypeInfo? SlotSelection(RowReference? collectionRef, Context ctx, out LookupMember? lookup)
        {
            lookup = collectionRef?.CollectionMember(ctx.client) as LookupMember;
            if (lookup is not { Selection: NeoMemberSelectionKind.Multi })
                return null;
            return LookupSlotTarget(lookup, ctx, collectionRef!.valueId);
        }

        // Stored aliases share the stamp on their node, even when its
        // CLR array changes. Only locals need a separate identity table.
        private static readonly ConditionalWeakTable<object, CollectionVersion> CollectionVersions = new();

        internal sealed class CollectionVersion
        {
            internal bool Invalid;
            internal bool Cleared;
            internal HashSet<string>? Removed;
            internal bool DictionaryChanged;

            internal void Check()
            {
                if (Invalid)
                    throw ModifiedCollection();
            }

            internal bool Skip(object? raw) => Cleared || (Removed is not null && raw is string id && Removed.Contains(id));
        }

        private static NSGetterRuntimeError ModifiedCollection() =>
            new("Collection was modified; enumeration operation may not execute.", NeoErrorContract.NeoInvalidOperationError);

        private static CollectionVersion ObserveEnumeration(object collection, RowReference? row, Context ctx)
        {
            if (row is not null)
            {
                // A live node is the one the client maps the id to. A repeat
                // enumeration can reuse it without another lookup.
                NeoValueNode? node = row.node is { live: true } kept ? kept : ctx.client.ValueNode(row.valueId);
                if (node is not null)
                {
                    if (!ReferenceEquals(row.node, node))
                        row.node = node;
                    return node.enumeration ??= new CollectionVersion();
                }
            }
            // Normalizing a list argument can create a new array. Enumerators
            // in both frames still observe the same list.
            return CollectionVersions.GetValue(SequenceCollectionIdentity(collection), NewCollectionVersion);
        }

        private static readonly ConditionalWeakTable<object, CollectionVersion>.CreateValueCallback NewCollectionVersion = _ => new CollectionVersion();

        internal static void InvalidateEnumeration(object? identity)
        {
            if (identity is NeoValueNode node)
            {
                if (node.enumeration != null)
                {
                    node.enumeration.Invalid = true;
                    node.enumeration = null;
                }
            }
            else if (identity is not null)
            {
                object key = SequenceCollectionIdentity(identity);
                if (CollectionVersions.Find(key) is { } version)
                {
                    version.Invalid = true;
                    CollectionVersions.Remove(key);
                }
            }
        }

        internal static void InvalidateStoredEnumeration(string rowId, Context ctx) =>
            InvalidateEnumeration(ctx.client.ExistingValueNode(rowId));

        internal static void InvalidateCollectionEnumeration(object? collection, Context ctx)
        {
            if (FindRowReference(collection, ctx, observe: false) is { } row)
                InvalidateStoredEnumeration(row.valueId, ctx);
            InvalidateEnumeration(collection);
        }

        internal static void StoredSetRemoval(string rowId, Context ctx, string? removedId)
        {
            if (ctx.client.ExistingValueNode(rowId) is not { } node || node.enumeration is not { } version)
                return;
            if (removedId is null)
            {
                version.Cleared = true;
                version.Removed = null;
            }
            else
                (version.Removed ??= new()).Add(removedId);
        }

        internal static void StoredDictionaryChanged(string rowId, Context ctx)
        {
            if (ctx.client.ExistingValueNode(rowId) is { } node && node.enumeration is { } version)
                version.DictionaryChanged = true;
        }

        /// <summary>
        /// Reusable buffers for raw list entries and their saved rows.
        /// Foreach and sequence cursors use Begin to check for mutations on
        /// each advance and to read dictionaries and local sets live.
        /// </summary>
        internal sealed class CollectionSnapshot : IGetterConsumer
        {
            object? IGetterConsumer.Read(MemoizedCollection memo, Context ctx) => ResolveMemoizedCollection(memo, ctx, this);

            // Cursors can outlive their call, so lease the backing buffer
            // until the cursor finishes, even when it suspends mid-loop.
            [ThreadStatic] private static Stack<CollectionSnapshot>? spare;

            internal static CollectionSnapshot Rent() =>
                spare is { Count: > 0 } ? spare.Pop() : new CollectionSnapshot();

            internal void Return()
            {
                Clear();
                keptNode = null;
                keptVersion = null;
                if (raws.Length <= 4096 && (spare ??= new()).Count < 16)
                    spare.Push(this);
            }

            // The raw entries, copied in one block. Only a row id entry has a
            // retained row and ownership, at its index of the parallel array.
            private object?[] raws = Array.Empty<object?>();
            private RowEntry[]? rows;
            private JsonMember? entryMember;
            private bool values;
            private bool enumEntries;
            private LookupMember? slotLookup;
            private TypeInfo? slotTarget;

            // A struct, so a store skips the covariant array check that a
            // MemberValue[] store of a derived row pays.
            private struct RowEntry
            {
                internal MemberValue? row;
                // Only the retained row can supply this scalar. A pending
                // replacement never overwrites the snapshot's fallback.
                internal object? scalar;
                // The row's value node, so a resolve looks no id up.
                internal NeoValueNode? node;
                internal NeoValueOwnership ownership;
            }

            /// <summary>The entries in use; -1 when no snapshot is taken.</summary>
            internal int Count { get; private set; } = -1;
            internal bool Values => values;
            private CollectionVersion? version;
            // Reuse a snapshot only while it names the same live list
            // and no mutation has invalidated that enumeration.
            private NeoValueNode? keptNode;
            private CollectionVersion? keptVersion;
            private CollectionCursor live;
            private bool useLive;

            internal object? Raw(int index) => useLive ? live.Raw : raws[index];

            internal object?[]? borrowedList;

            // Reusable list snapshots retain row reads and allow the caller to
            // recycle temporary arrays. Dictionary and set removals need a live cursor.
            internal void Begin(object? collection, Context ctx, bool privateSnapshot = false)
            {
                if (borrowedList is { } entries)
                {
                    borrowedList = null;
                    if (entries.Length == 0)
                    {
                        Clear();
                        Count = 0;
                        version = Unshared;
                    }
                    else
                    {
                        Take(entries, ctx, privateSnapshot: true);
                        TemporaryLists.Return(entries);
                    }
                    return;
                }
                // A list, the usual receiver, skips the interface test.
                if (collection is not object?[] && collection is RuntimeSet or IDictionary<string, object?>)
                {
                    live = new CollectionCursor(collection, ctx);
                    useLive = true;
                    values = live.Values;
                    enumEntries = collection is RuntimeSet { EnumEntries: true };
                    Count = 0;
                    return;
                }
                Take(collection, ctx, privateSnapshot);
            }

            internal bool MoveNext(ref int index)
            {
                if (useLive)
                    return live.MoveNextUnresolved();
                version!.Check();
                while (index < Count && version.Skip(raws[index]))
                    index++;
                return index < Count;
            }

            internal void CheckVersion() => version?.Check();

            private static readonly CollectionVersion Unshared = new();

            internal void Take(object? collection, Context ctx, bool privateSnapshot = false)
            {
                // A Set keeps its entries' values.
                values = collection is RuntimeSet;
                enumEntries = collection is RuntimeSet { EnumEntries: true };
                if (collection is RuntimeSet set)
                    collection = set.Snapshot();
                if (collection is not object?[]
                    && collection is not IDictionary<string, object?>)
                {
                    throw new NSGetterRuntimeError(
                        "foreach receiver must be a List, Dictionary, Set/Lookup, or derived collection view.");
                }

                RowReference? collectionRef = FindRowReference(collection, ctx);
                if (keptCount >= 0)
                {
                    if (!values && collection is object?[] list && Reuses(list, collectionRef, ctx))
                        return;
                    keptCount = -1;
                }
                long takenAt = ctx.client.NodeRevision;
                version = privateSnapshot ? Unshared : ObserveEnumeration(collection, collectionRef, ctx);
                keptNode = collectionRef?.node is { live: true } observed ? observed : null;
                keptVersion = version;
                values |= collectionRef is null && HoldsValues(collection);
                JsonMember? collectionMember = collectionRef?.CollectionMember(ctx.client);
                enumEntries |= collectionMember is EnumMember;
                values |= enumEntries;
                entryMember = CollectionEntryMember(collectionRef, collection, ctx);
                slotLookup = collectionMember as LookupMember;
                slotTarget = slotLookup is { Selection: NeoMemberSelectionKind.Multi }
                    ? LookupSlotTarget(slotLookup, ctx, collectionRef?.valueId) : null;
                // With no held write to commit, a second lookup finds the
                // reference the first one did.
                NeoValueOwnership? collectionOwnership = collectionMember is LookupMember
                    ? null
                    : ctx.client.HoldsScriptAliases || collection is NeoScriptObject
                        ? FindRowOwnershipByReference(collection, ctx)
                        : RowOwnership(collectionRef, collection);
                int count = 0;
                if (collection is object?[] array)
                {
                    if (raws.Length < array.Length)
                        raws = new object?[array.Length];
                    Array.Copy(array, raws, array.Length);
                    count = array.Length;
                }
                else
                {
                    count = TakeInsertionOrder((IDictionary<string, object?>)collection);
                }
                for (int index = 0; index < count && !values && slotTarget is null; index++)
                {
                    if (raws[index] is not string id)
                        continue;
                    if (rows is null || rows.Length < raws.Length)
                        Array.Resize(ref rows, raws.Length);
                    // The collection's row keeps each entry's node, as a
                    // cursor's does, so a repeat run looks no id up.
                    ref RowEntry entry = ref rows[index];
                    NeoValueNode? cachedNode = collectionRef?.EntryNode(index, id);
                    NeoValueNode? node = cachedNode;
                    NeoValueOwnership ownership = collectionOwnership ?? ResolveOwnershipForValueId(ctx, id, ref node);
                    entry.scalar = null;
                    entry.row = ctx.client.ReadValue(ownership, id, ref node);
                    entry.node = node;
                    // A cached node the read kept is already remembered.
                    if (node is null || !ReferenceEquals(node, cachedNode))
                        collectionRef?.RememberEntryNode(index, count, id, node);
                    entry.ownership = ownership;
                }
                Count = count;
                // A snapshot taken with pending rows can outlive a rejected
                // batch. Check its actual entries before using it again.
                NeoClient client = ctx.client;
                bool keepable = collection is object?[]
                    && collectionRef?.node is { live: true }
                    && collectionOwnership is not null
                    && slotTarget is null
                    && count <= MaxKeptEntries
                    && client.NodeRevision == takenAt
                    && client.CanReuseRow(collectionRef.node);
                takenAtRevision = !keepable ? 0 : client.HasPendingScriptWrites ? -1 : takenAt + 1;
                if (keepable)
                {
                    keptRef = collectionRef;
                    keptClient = client;
                    keptSchema = client.SchemaResolution;
                    keptEpoch = client.ValuePartitionEpoch;
                }
                // A list of no ids resolves each entry to itself, so the same
                // entries in the same array take as they did.
                keptList = collection is object?[] local
                    && collectionRef is null
                    && count <= MaxKeptEntries
                    && !HasString(local)
                    ? local
                    : null;
            }

            // A finished run's stored list, kept for the next run of this
            // site (see Clear). Bounded so a site holds at most this many
            // rows past its run.
            private const int MaxKeptEntries = 256;
            private int keptCount = -1;
            private long takenAtRevision;
            private RowReference? keptRef;
            private NeoClient? keptClient;
            private object? keptSchema;
            private int keptEpoch;
            private bool keptValues;
            private bool keptEnumEntries;
            // A local list with no ids that the kept run took.
            private object?[]? keptList;

            /// <summary>
            /// Reuse the snapshot while its ids and rows match. Between
            /// commits with no pending writes the ids alone suffice. A local
            /// list of no ids takes again while its array is the one taken,
            /// with its version current and the same entries.
            /// </summary>
            private bool Reuses(object?[] list, RowReference? collectionRef, Context ctx)
            {
                if (keptList is not null)
                {
                    if (collectionRef is not null
                        || !ReferenceEquals(list, keptList)
                        || list.Length != keptCount
                        || keptVersion is not { Invalid: false } current
                        || keptNode is not null)
                    {
                        return false;
                    }
                    for (int index = 0; index < list.Length; index++)
                    {
                        if (!ReferenceEquals(list[index], raws[index]))
                            return false;
                    }
                    version = current;
                    values = keptValues;
                    enumEntries = keptEnumEntries;
                    Count = keptCount;
                    keptCount = -1;
                    return true;
                }
                NeoClient client = ctx.client;
                if (list.Length != keptCount
                    || !ReferenceEquals(collectionRef, keptRef)
                    || !ReferenceEquals(client, keptClient)
                    || collectionRef!.node is not { live: true } node
                    || !ReferenceEquals(node, keptNode)
                    || keptVersion is not { Invalid: false } kept
                    || keptEpoch != client.ValuePartitionEpoch
                    || !ReferenceEquals(keptSchema, client.SchemaResolution)
                    || !client.CanReuseRow(node))
                {
                    return false;
                }
                bool changed = takenAtRevision != client.NodeRevision + 1;
                NeoWriteBatch? batch = client.PendingScriptWrites;
                bool checkRows = !keptValues && (changed || batch != null);
                for (int index = 0; index < list.Length; index++)
                {
                    if (!ReferenceEquals(list[index], raws[index]))
                        return false;
                    if (checkRows && raws[index] is string id)
                    {
                        ref RowEntry entry = ref rows![index];
                        if (entry.node is not { live: true } current || batch?.Marked(current) == true
                            || changed && !ReferenceEquals(entry.row, client.ReadValue(entry.ownership, id, ref entry.node)))
                            return false;
                    }
                }
                takenAtRevision = client.NodeRevision + 1;
                version = kept;
                values = keptValues;
                enumEntries = keptEnumEntries;
                Count = keptCount;
                keptCount = -1;
                return true;
            }

            // A dictionary enumerates in insertion order, as .NET's does.
            private int TakeInsertionOrder(IDictionary<string, object?> dictionary)
            {
                if (raws.Length < dictionary.Count)
                    raws = new object?[dictionary.Count];
                if (dictionary is Dictionary<string, object?> concrete)
                {
                    concrete.Values.CopyTo(raws, 0);
                    return concrete.Count;
                }
                int count = 0;
                foreach (var pair in dictionary)
                    raws[count++] = pair.Value;
                return count;
            }

            private object? EnumEntry(object? entry) =>
                enumEntries && entry is string option ? EnumOption(option) : entry;

            internal object? Resolve(int index, Context ctx)
            {
                if (useLive)
                    return EnumEntry(live.ResolveEntry(ctx));
                if (raws[index] is not string id)
                    return raws[index];
                if (values)
                    return EnumEntry(id);
                // A lookup of scalar slots snapshots references, never their
                // values. Dereferencing still validates the live target's owner.
                if (slotTarget is not null)
                    return SlotReferenceOf(id, slotLookup!, slotTarget);
                ref RowEntry entry = ref rows![index];
                NeoValueOwnership resolvedOwnership = entry.ownership;
                ref NeoValueNode? node = ref entry.node;
                if (entry.scalar is { } scalar && ctx.client.CanReuseRow(node)
                    && ReferenceEquals(entry.row, NeoClient.StoredRow(node, resolvedOwnership)))
                    return scalar;
                MemberValue? currentRow = ctx.client.ReadTrackedEntry(resolvedOwnership, id, ref node);
                if (currentRow is null && ctx.client.FollowSharedRow(id, ref resolvedOwnership))
                    currentRow = ctx.client.ReadTrackedEntry(resolvedOwnership, id, ref node);
                if (currentRow is not null)
                {
                    object? value = EntryValue(currentRow, ctx, resolvedOwnership, entryMember, node);
                    if (currentRow is NumberMemberValue or BoolMemberValue && currentRow.valueType == null
                        && ReferenceEquals(currentRow, entry.row))
                        entry.scalar = value;
                    return value;
                }
                MemberValue? retainedRow = entry.row;
                if (retainedRow is null)
                    return id;
                // An asset or virtual row has no own-store row. Its node
                // keeps the memo when the row is the node's own, as the
                // memo mirrors the cache entry for that id.
                NeoValueNode? retainedNode = node is not null && retainedRow.id == node.id ? node : null;
                ctx.client.NoteRowRead(retainedRow, retainedNode);
                return EntryValue(retainedRow, ctx, resolvedOwnership, entryMember, retainedNode);
            }

            /// <summary>Drops what a finished run held.</summary>
            /// <param name="keep">
            /// Whether a stored list's entries stay for the next run's
            /// <see cref="Reuses"/>. They hold at most <see cref="MaxKeptEntries"/>
            /// rows, until that run replaces them.
            /// </param>
            internal void Clear(bool keep = false)
            {
                borrowedList = null;
                if (keep && (takenAtRevision != 0 || keptList is not null) && !useLive && Count >= 0)
                {
                    keptCount = Count;
                    keptValues = values;
                    keptEnumEntries = enumEntries;
                    version = null;
                    Count = -1;
                    return;
                }
                // A kept run's entries are still held when its count is the only one left.
                int held = Math.Max(Count, keptCount);
                keptCount = -1;
                takenAtRevision = 0;
                keptRef = null;
                keptClient = null;
                keptSchema = null;
                keptList = null;
                if (held > 0)
                {
                    Array.Clear(raws, 0, held);
                    if (rows is not null)
                        Array.Clear(rows, 0, Math.Min(held, rows.Length));
                }
                entryMember = null;
                slotLookup = null;
                slotTarget = null;
                version = null;
                useLive = false;
                live = default;
                Count = -1;
            }
        }

        private static bool CollectionIsList(object? collection)
        {
            if (collection is object?[] or RuntimeSet or EnumerableQuery)
                return true;
            if (collection is IDictionary<string, object?>)
                return false;
            throw new NSGetterRuntimeError(
                "Collection callback receiver must be a present List or Dictionary value.");
        }

        /// <summary>
        /// Walks a collection's entries in iteration order, resolving each
        /// entry as it is reached. A struct with no callback, so an operator
        /// allocates nothing per entry; <see cref="Key"/> boxes only when read.
        /// </summary>
        private struct CollectionCursor : IDisposable
        {
            private readonly object?[]? array;
            // Runtime collections can follow live slots directly. Insertion
            // invalidates a cursor before a free slot can be observed twice.
            private readonly NeoHashTable<object?, object?>? table;
            private int slot;
            private readonly IDictionary<string, object?>? dictionary;
            private readonly NeoClient? dictionaryClient;
            private readonly CollectionVersion? version;
            private readonly RuntimeSet? localSet;
            private readonly LinkedListNode<object?>[]? setNodes;
            private readonly long insertions;
            private readonly object[]? keys;
            private readonly Context? sequenceContext;
            private object? sequenceCursor;
            private object? current;
            private bool abandon;
            private readonly RowReference? collectionRef;
            private readonly JsonMember? entryMember;
            // The entry member's, resolved once rather than per entry.
            private readonly NeoValueOwnership? entryOwnership;
            private readonly int count;
            private readonly bool values;
            // A multi-select Lookup of slot references (P112 §1.1) reads
            // its ids as references to their rows, not as the rows.
            private readonly LookupMember? slotLookup;
            private readonly TypeInfo? slotTarget;

            /// <param name="borrow">
            /// Whether the caller runs no script between reads, so a local
            /// list walks in place instead of as a copy.
            /// </param>
            internal CollectionCursor(object? collection, Context ctx, bool borrow = false)
            {
                // Starting from default leaves the usually-null references
                // unstored: a store through the cursor's byref costs a GC
                // write barrier. The context comes back with each read
                // instead of being kept for the same reason.
                this = default;
                Index = -1;
                if (collection is EnumerableQuery query)
                {
                    // Resolve a retained list at enumeration time, after any resize.
                    object? source = RuntimeCollection(query.Source, ctx);
                    // A local list with no ids to resolve walks as a copy of
                    // itself, which a script cursor would take as well.
                    if (source is object?[] local
                        && FindRowReference(local, ctx) is null
                        && ((values = HoldsValues(local)) || !HasString(local)))
                    {
                        this.array = borrow || local.Length == 0 ? local : (object?[])local.Clone();
                        count = local.Length;
                        // A callback can mutate the list between reads, which
                        // must fail the next advance as a script cursor does.
                        if (!borrow)
                            version = ObserveEnumeration(local, null, ctx);
                        return;
                    }
                    sequenceContext = ctx;
                    sequenceCursor = AcquireSequenceCursor(source, query.ElementType, ctx);
                    values = sequenceCursor is not ScriptCollectionCursor stored || stored.Values;
                    return;
                }
                RowReference? collectionRef = FindRowReference(collection, ctx);
                if (collectionRef is not null)
                {
                    this.collectionRef = collectionRef;
                    // Publication rebuilds an attached local's hash tables, even
                    // after a Remove. Enumerate its row so a rebuild isn't an Add.
                    // Reading a stored dictionary's row publishes its held writes.
                    if (collection is RuntimeSet or RuntimeDictionary or NeoObjectRecord
                        && ctx.client.ReadValue(collectionRef.ownership, collectionRef.valueId, ref collectionRef.node) is { } row)
                        collection = TrackAndUnwrap(row, ctx, collectionRef.ownership, collectionRef.member, collectionRef.node);
                }
                if (CollectionEntryMember(collectionRef, collection, ctx) is { } entryMember)
                {
                    this.entryMember = entryMember;
                    entryOwnership = ctx.client.ConcreteDeclaredOwnership(entryMember);
                }
                if (SlotSelection(collectionRef, ctx, out LookupMember? lookup) is { } target)
                {
                    slotLookup = lookup;
                    slotTarget = target;
                }
                // A Set keeps its entries' values.
                values = collection is RuntimeSet || collectionRef is null && HoldsValues(collection);
                table = collection switch
                {
                    RuntimeSet typed => typed.Table,
                    RuntimeDictionary map => map.Table,
                    _ => null,
                };
                if (table != null)
                {
                    dictionary = collection as RuntimeDictionary;
                    insertions = table.Insertions;
                    slot = -1;
                    return;
                }
                if (collection is RuntimeSet set)
                {
                    localSet = set;
                    setNodes = set.SnapshotNodes();
                    count = setNodes.Length;
                    insertions = set.Insertions;
                    return;
                }
                if (collection is not null and not RuntimeDictionary)
                    version = ObserveEnumeration(collection, collectionRef, ctx);
                if (collection is object?[] array)
                {
                    this.array = array;
                    count = array.Length;
                }
                else if (collection is IDictionary<string, object?> dictionary)
                {
                    this.dictionary = dictionary;
                    if (collectionRef is not null)
                        dictionaryClient = ctx.client;
                    var text = new string[dictionary.Count];
                    dictionary.Keys.CopyTo(text, 0);
                    keys = text;
                    count = text.Length;
                    if (collectionRef?.CollectionMember(ctx.client) is DictionaryMember { keyMemberId: not null } declaration
                        && ctx.client.ReadValue(collectionRef.ownership, collectionRef.valueId, ref collectionRef.node) is ObjectMemberValue row)
                    {
                        var visible = DictionaryIndex(row, collectionRef.ownership, declaration, ctx).VisibleKeys!;
                        projectedKeys = new object[visible.Count];
                        int written = 0;
                        foreach (string slot in text)
                        {
                            if (!visible.TryGetValue(slot, out object? value))
                                continue;
                            text[written] = slot;
                            projectedKeys[written++] = value!;
                        }
                        count = written;
                    }
                }
                Index = -1;
            }

            internal int Index
            {
                get; private set;
            }
            internal readonly object Key => dictionary is RuntimeDictionary runtime ? runtime.ProjectKey(table!.KeyAt(slot)!)
                : keys is null ? Index
                : projectedKeys is null ? keys[Index] : projectedKeys[Index];
            private readonly object[]? projectedKeys;
            internal readonly string? ValueId => values ? null : Raw as string;

            /// <summary>Whether the collection holds values rather than value ids.</summary>
            internal readonly bool Values => values;

            // The current entry's stored value, read again rather than kept:
            // a field store through the cursor's byref costs a write barrier.
            internal readonly object? Raw => array is null ? current : array[Index];

            /// <summary>
            /// Advances to the next entry's stored value; <see cref="ResolveEntry"/>
            /// reads the entry itself when the caller needs more than its id.
            /// </summary>
            internal bool MoveNextUnresolved()
            {
                version?.Check();
                ++Index;
                if (table != null)
                {
                    if (insertions != table.Insertions)
                        throw ModifiedCollection();
                    slot = Index == 0 ? table.FirstSlot : slot < 0 ? -1 : table.NextSlot(slot);
                    if (slot < 0)
                        return false;
                    current = dictionary == null ? table.KeyAt(slot) : table.ValueAt(slot);
                    return true;
                }
                if (localSet is not null)
                {
                    if (insertions != localSet.Insertions)
                        throw ModifiedCollection();
                    while (Index < count && setNodes![Index].List is null)
                        ++Index;
                    if (Index >= count)
                        return false;
                    current = setNodes![Index].Value;
                    return true;
                }
                if (array is not null && version is not null)
                {
                    while (Index < count && version.Skip(array[Index]))
                        ++Index;
                }
                if (keys is not null)
                {
                    if (version is { DictionaryChanged: true } && dictionaryClient is not null)
                    {
                        dictionaryClient.ObserveScriptWrites(collectionRef!.valueId);
                        version.DictionaryChanged = false;
                    }
                    while (Index < count && !dictionary!.TryGetValue((string)keys[Index], out current))
                    {
                        ++Index;
                    }
                }
                if (sequenceContext is null)
                    return Index < count;
                if (!AdvanceSequenceCursor(sequenceCursor, sequenceContext))
                    return false;
                current = sequenceCursor is ScriptCollectionCursor stored
                    ? stored.Raw
                    : ReadSequenceCurrent(sequenceCursor, sequenceContext);
                return true;
            }

            // An exception filter records fatal termination before finally runs.
            internal bool CaptureFailure(Exception error)
            {
                abandon = !NeoScriptErrorClassification.IsAuthoredCatchable(error);
                return false;
            }

            public readonly void Dispose()
            {
                if (sequenceContext is null)
                    return;
                if (abandon)
                {
                    if (sequenceCursor is ScriptCursor runtime)
                        runtime.Abandon();
                }
                else
                    DisposeSequenceCursor(sequenceCursor, sequenceContext);
            }

            /// <summary>
            /// The current entry, returned rather than kept: a field store
            /// through the cursor's byref costs a write barrier.
            /// </summary>
            internal readonly object? ResolveEntry(Context ctx)
            {
                if (sequenceContext is not null)
                    return ReadSequenceCurrent(sequenceCursor, sequenceContext);
                object? raw = Raw;
                if (raw is not string id || values)
                    return raw;
                if (slotTarget is not null)
                    return SlotReferenceOf(id, slotLookup!, slotTarget);
                NeoValueNode? node = collectionRef?.EntryNode(Index, raw);
                object? entry = ResolveValueId(id, ctx, null, entryOwnership, entryMember, ref node);
                collectionRef?.RememberEntryNode(Index, count, raw, node);
                return entry;
            }

            /// <summary>The current stored entry's value row.</summary>
            internal readonly MemberValue ReadEntryRow(Context ctx)
            {
                if (Raw is not string id)
                    throw new NSGetterRuntimeError($"Stored collection entry {Index} has no value id.");
                NeoValueNode? node = collectionRef?.EntryNode(Index, id);
                NeoValueOwnership ownership = entryOwnership ?? ResolveOwnershipForValueId(ctx, id, ref node);
                MemberValue row = ctx.client.ReadTrackedReference(id, ref node, ownership)
                    ?? (ctx.client.FollowSharedRow(id, ref ownership)
                        ? ctx.client.ReadTrackedReference(id, ref node, ownership) : null)
                    ?? throw new NSGetterRuntimeError($"Stored collection entry '{id}' has no row.");
                collectionRef?.RememberEntryNode(Index, count, id, node);
                return row;
            }
        }

        // ---------------------------------------------------------------
        // Helpers
        // ---------------------------------------------------------------

        private static bool JsTruthy(object? value)
        {
            if (value is null)
                return false;
            if (value is bool b)
                return b;
            if (TryAsDouble(value, out double d))
                return d != 0 && !double.IsNaN(d);
            if (value is string s)
                return s.Length > 0;
            return true;
        }

        // Class and collection operators take the reference path. File and sprite
        // values use their exported address, including an absent slice on older files.
        private static bool ValueOperatorEqual(object? a, object? b, Context ctx)
        {
            // Two numbers or two strings, the usual operands, are neither.
            if (a is double x && b is double y)
                return x == y;
            if (a is string s && b is string t)
                return s == t;
            if (TryGetAssetAddress(a, out var left) && TryGetAssetAddress(b, out var right))
                return left == right;
            return JsEqual(a, b, ctx);
        }

        private static bool TryGetAssetAddress(object? value, out (string file, double? slice) address)
        {
            if (value is ValueTuple<string, double?> stored)
            {
                address = stored;
                return true;
            }
            address = default;
            // Never inspect a class row or invoke a dictionary's authored comparer.
            if (value is not IDictionary<string, object?> record || record is RuntimeDictionary or INeoValueReference
                || record.Count is not (1 or 2) || !record.TryGetValue("fileId", out var id) || id is not string file)
                return false;
            if (record.Count == 1)
            {
                address = (file, null);
                return true;
            }
            if (!record.TryGetValue("sliceIndex", out var index) || !TryAsDouble(index, out double slice))
                return false;
            address = (file, slice);
            return true;
        }

        // A later field write can change the raw sprite retained for enumeration.
        // Capture only its inserted key; Contains/Remove probe the address in place.
        internal static object SnapshotSetKey(object key) =>
            TryGetAssetAddress(key, out var address) ? (object)address : key;

        private static bool JsEqual(object? a, object? b, Context ctx)
        {
            if (a is double x && b is double y)
                return x == y;
            if (a is null || b is null)
                return a is null && b is null;
            // P127 §1.2. Boxes and Type values compare by identity, as object == does.
            if (a is NeoBox or NeoTypeValue || b is NeoBox or NeoTypeValue)
                return NeoBox.SameIdentity(a, b);
            if (IsEnumValue(a) || IsEnumValue(b))
                return EnumValueEquals(a, b);
            // Option ids, the usual operands, are never numbers.
            if (a is RuntimeTuple leftTuple && b is RuntimeTuple rightTuple)
                return TupleEqual(leftTuple, rightTuple, leftTuple.TypeInfo, ctx);
            if (a is string sa)
                return b is string sb && sa == sb;
            // Numeric-tolerant equality (int vs double both come through as numbers).
            if (TryAsDouble(a, out double da) && TryAsDouble(b, out double db))
                return da == db;
            if (ReferenceEquals(a, b))
                return true;
            // P112 §3.3: references compare by the row they name.
            if (a is NSSlotReference || b is NSSlotReference)
                return a is NSSlotReference left && b is NSSlotReference right && left.TargetId == right.TargetId;
            if (a is NeoDelegateValue leftDelegate && b is NeoDelegateValue rightDelegate)
                return DelegateEquals(leftDelegate, rightDelegate, ctx);
            if (a is bool ba && b is bool bb)
                return ba == bb;
            // Vectors and colors compare by value, as TS compares their records.
            if (a is NeoVector2Value va && b is NeoVector2Value vb)
            {
                return va.x == vb.x
                    && va.y == vb.y
                    && (va is NeoVector3Value a3
                        ? b is NeoVector3Value b3 && a3.z == b3.z
                        : b is not NeoVector3Value);
            }
            if (a is NeoColorValue ca && b is NeoColorValue cb)
                return ca.r == cb.r && ca.g == cb.g && ca.b == cb.b && ca.a == cb.a;
            return ReferenceEqual(a, b, ctx);
        }

        /// <summary>
        /// Identity equality for Class, interface, and collection values: the
        /// same instance, or two reads of one stored value (raw value ids
        /// included).
        /// </summary>
        internal static bool ReferenceEqual(object? a, object? b, Context ctx)
        {
            // §3.5. A generic `Reference<T>` bound to a slot kind compares values.
            if (a is NSSlotReference || b is NSSlotReference)
                return JsEqual(ReadThroughReference(a, ctx), ReadThroughReference(b, ctx), ctx);
            if (a is null || b is null)
                return a is null && b is null;
            if (NeoBox.SameIdentity(a, b))
                return true;
            if (a is NeoBox aString && aString.ValueType.Head!.Type == MemberKind.String && b is string rawB)
                return string.Equals((string?)aString.Payload, rawB, StringComparison.Ordinal);
            if (b is NeoBox bString && bString.ValueType.Head!.Type == MemberKind.String && a is string rawA)
                return string.Equals(rawA, (string?)bString.Payload, StringComparison.Ordinal);
            object? key = ReferenceKeyOf(a, ctx);
            return key is not null && key.Equals(ReferenceKeyOf(b, ctx));
        }

        /// <summary>
        /// What identity compares: a value id, or a detached object itself
        /// until it attaches. Never attaches rows, so comparing a temporary
        /// leaves it detached.
        /// </summary>
        internal static object? ReferenceKeyOf(object value, Context ctx)
        {
            if (value is NeoBox box)
                return box.IdentityKey;
            if (value is NeoTypeValue)
                return value;
            if (value is string id)
                return id;
            // A list bound to a stored row is that row, whichever array reads it.
            if (value is object?[] array && runtimeLists.Find(array) is { } list)
                return list.reference is { } bound && ReferenceEquals(list.referenceIndex, ctx.rowReverseIndex)
                    ? bound.valueId : list.origin;
            if (value is NSSlotReference slot)
                return slot.TargetId;
            if (value is NeoVariantReference variant)
                return variant;
            if (value is NeoGeneratedClassValue { PendingValue: NeoScriptObject pending })
                return pending.attachedId ?? (object)pending;
            if (value is NeoScriptObject detached)
                return detached.attachedId ?? (object)detached;
            return ValueIdOf(value, ctx);
        }

        /// <summary>
        /// The index of the first entry identical to <paramref name="target"/>,
        /// or -1. Entries compare unresolved: a stored entry is its value id.
        /// </summary>
        private static int ReferenceIndexOf(object? collection, object? target, Context ctx)
        {
            object? targetKey = target is null ? null : ReferenceKeyOf(target, ctx);
            if (collection is object?[] entries)
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    if (IsSameReference(entries[i], target, targetKey, ctx))
                        return i;
                }
                return -1;
            }
            var cursor = new CollectionCursor(collection, ctx);
            try
            {
                while (cursor.MoveNextUnresolved())
                {
                    if (IsSameReference(cursor.Raw, target, targetKey, ctx))
                        return cursor.Index;
                }
                return -1;
            }
            catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
            finally
            {
                cursor.Dispose();
            }
        }

        private static bool IsSameReference(object? entry, object? target, object? targetKey, Context ctx) =>
            ReferenceEquals(entry, target)
            || (targetKey is not null && entry is not null && targetKey.Equals(ReferenceKeyOf(entry, ctx)));

        private static bool SameEntry(KeyValuePair<string, object?> entry, IDictionary<string, object?> other, Context ctx) =>
            other.TryGetValue(entry.Key, out var value) && JsEqual(entry.Value, value, ctx);

        private static double NumericCompare(object? a, object? b)
        {
            if (!TryAsDouble(a, out double da) || !TryAsDouble(b, out double db))
            {
                throw new NSGetterRuntimeError(
                    $"Comparison requires numeric operands; got {ReceiverTypeName(a)} and {ReceiverTypeName(b)}");
            }
            return da - db;
        }

        /// <summary>What a type test in the IR keeps between evaluations.</summary>
        internal sealed class TypeCheckSite
        {
            internal InstanceCheck? checkedClass;
            internal TypeBinding? closedTarget;
        }

        internal sealed class InstanceCheck
        {
            internal readonly object schema;
            internal readonly string source;
            internal readonly TypeInfo target;
            internal readonly bool result;

            // Mixed layers revisit the same small set of classes at each test.
            // Keep the single-class case allocation-free after the first check.
            internal Dictionary<string, bool>? others;

            internal InstanceCheck(object schema, string source, TypeInfo target, bool result)
            {
                this.schema = schema;
                this.source = source;
                this.target = target;
                this.result = result;
            }
        }

        /// <summary>
        /// Runtime tag-check for <c>is</c> and switch type patterns. Mirrors
        /// TS-side <c>runtimeTypeCheck</c>.
        /// </summary>
        private static bool RuntimeTypeCheck(object? value, TypeInfo checkType, Context ctx,
            HashSet<object>? seenCollections = null, TypeCheckSite? site = null)
        {
            if (site != null && checkType is (ClassTypeInfo { typeArguments: null } or InterfaceTypeInfo { typeArguments: null })
                && value is NeoObjectRecord { reference: { classId: string id } row } record
                && ReferenceEquals(record.referenceIndex, ctx.rowReverseIndex) && record.Source.classId == id
                && record.Source.genericBindings == null && !ctx.client.HoldsScriptAliases)
            {
                var schema = ctx.client.SchemaResolution;
                var cached = site.checkedClass;
                if (cached == null || cached.schema != schema || cached.target != checkType)
                {
                    if (checkType is ClassTypeInfo cls && NeoReferenceTypes.IsVariantClass(ctx.client, cls.classId))
                        return CheckType(value, checkType, ctx, seenCollections, site);
                    cached = null;
                }

                // Only the class relationship is reusable. Resolve the row as
                // usual, including capture, replay and any pending replacement.
                if (!ReferenceEquals(record.Source, ctx.client.ReadReplayReference(row.valueId, ref row.node, row.ownership)))
                    return CheckType(value, checkType, ctx, seenCollections, site);
                if (cached != null)
                {
                    if (cached.source == id)
                        return cached.result;
                    if (cached.others != null && cached.others.TryGetValue(id, out bool known))
                        return known;
                }
                if (row.ClassNode(ctx.client, id).Chain[0].genericParams is not { Count: > 0 })
                {
                    bool result = CheckType(value, checkType, ctx, seenCollections, site);
                    if (cached == null)
                        site.checkedClass = new InstanceCheck(schema, id, checkType, result);
                    else
                        (cached.others ??= new Dictionary<string, bool>(StringComparer.Ordinal))[id] = result;
                    return result;
                }
            }
            return CheckType(value, checkType, ctx, seenCollections, site);
        }

        private static bool CheckType(object? value, TypeInfo checkType, Context ctx,
            HashSet<object>? seenCollections = null, TypeCheckSite? site = null)
        {
            // P110 §5. A function's frame always holds a concrete type argument.
            if (checkType.type == MemberKind.Generic && NeoFunctionTypeArguments.IsFunctionGeneric(checkType))
            {
                TypeInfo bound = NeoFunctionTypeArguments.FrameArgument(checkType, ctx.functionTypeArguments, ctx.client);
                return RuntimeTypeCheck(value, bound, ctx, seenCollections);
            }
            if (checkType.type == MemberKind.Null)
                return value is null;
            if (value is null)
                return false;
            if (value is NeoBox box)
                return BoxMatches(box, checkType, ctx);
            // A class type parameter tests as the type its receiver binds. One
            // nothing closes admits any value, as in the Compose runtime.
            if (checkType.type == MemberKind.Generic)
            {
                TypeInfo closed = CloseContextType(checkType, ctx);
                if (closed.type == MemberKind.Generic && !NeoFunctionTypeArguments.IsFunctionGeneric(closed))
                    return true;
                return RuntimeTypeCheck(value, closed, ctx, seenCollections);
            }
            if (value is NeoScriptObject { attachedId: null }
                && checkType.type is not (MemberKind.Class or MemberKind.Interface or MemberKind.Dictionary or MemberKind.Object))
            {
                return false;
            }
            // A collection tests by its own held type, however it was reached.
            if (CollectionElementOf(checkType) is not null && HeldCollectionType(value, ctx) is { } held)
                return CollectionRuntimeType(CloseContextType(checkType, ctx)) is { } target && RecordedTypeMatches(held, target, ctx);
            switch (checkType.type)
            {
                case MemberKind.Tuple:
                    if (value is not RuntimeTuple tuple || TupleTypeInfo.From(checkType) is not { } tupleType)
                        return false;
                    if (tuple.Count != tupleType.elements.Length)
                        return false;
                    for (int i = 0; i < tuple.Count; i++)
                        if (!RuntimeTypeCheck(tuple[i], tupleType.elements[i].typeInfo, ctx, seenCollections))
                            return false;
                    return true;
                case MemberKind.Bool:
                    return value is bool;
                case MemberKind.Int:
                    return TryAsDouble(value, out double di) && NeoNumbers.IsWhole(di);
                case MemberKind.Float:
                    return TryAsDouble(value, out _);
                case MemberKind.String:
                    return value is string;
                case MemberKind.Sprite:
                    return value is IDictionary<string, object?> sprite &&
                        sprite.TryGetValue("fileId", out var spriteFileId) &&
                        spriteFileId is string &&
                        sprite.TryGetValue("sliceIndex", out var sliceIndex) &&
                        TryAsDouble(sliceIndex, out double slice) &&
                        NeoNumbers.IsWhole(slice);
                case MemberKind.Audio:
                    return value is IDictionary<string, object?> audio &&
                        audio.TryGetValue("fileId", out var audioFileId) &&
                        audioFileId is string;
                case MemberKind.Vector2:
                    return IsVector2Value(value, requireIntegers: false);
                case MemberKind.Vector2Int:
                    return IsVector2Value(value, requireIntegers: true);
                case MemberKind.Vector3:
                    return IsVector3Value(value, requireIntegers: false);
                case MemberKind.Vector3Int:
                    return IsVector3Value(value, requireIntegers: true);
                case MemberKind.Color:
                    return IsColorValue(value);
                case MemberKind.Decimal:
                    // Decimal runtime values ARE canonical decimal strings
                    // (specs/decimal-member.md decision 7).
                    return value is string decimalText
                        && NeoDecimalValues.GetViolation(decimalText) == NeoDecimalValues.Violation.None;
                case MemberKind.List:
                case MemberKind.Set:
                    return value is object?[];
                case MemberKind.Lookup:
                    {
                        if (value is not object?[] entries || checkType is not LookupTypeInfo lookup)
                            return false;
                        if (seenCollections?.Contains(value) == true)
                            return false;
                        var seen = seenCollections is null
                            ? new HashSet<object>(ReferenceEqualityComparer.Instance)
                            : new HashSet<object>(seenCollections, ReferenceEqualityComparer.Instance);
                        seen.Add(value);
                        foreach (object? entry in entries)
                        {
                            TypeInfo entryType = lookup.entryTypeInfo;
                            if (entry is null && !entryType.required)
                                continue;
                            if (entry is string && (entryType.type == MemberKind.Enum
                                || entryType.type == MemberKind.DialogueLookup))
                                continue;
                            if (RuntimeTypeCheck(entry, entryType, ctx, seen))
                                continue;
                            object? resolved = ResolveValueIfId(entry, ctx);
                            if (ReferenceEquals(resolved, entry)
                                || !RuntimeTypeCheck(resolved, entryType, ctx, seen))
                                return false;
                        }
                        return true;
                    }
                case MemberKind.Dictionary:
                    return value is IDictionary<string, object?>;
                case MemberKind.Enum:
                    {
                        if (checkType is EnumTypeInfo { enumId: NeoPrimitiveConformance.NumberStylesEnumId })
                            return TryAsDouble(value, out double flags) && NeoNumbers.IsWhole(flags);
                        if (value is not object?[] arr)
                            return false;
                        foreach (var e in arr)
                            if (e is not string)
                                return false;
                        return true;
                    }
                case MemberKind.Class:
                    {
                        if (checkType is ClassTypeInfo variantType
                            && NeoReferenceTypes.IsVariantClass(ctx.client, variantType.classId))
                        {
                            return NeoReferenceTypes.VariantSelectionMatches(
                                ctx.client, value, CloseContextType(variantType, ctx));
                        }
                        if (value is not IDictionary<string, object?>)
                            return false;
                        if (checkType is not ClassTypeInfo classType || !RuntimeClassExtends(value, classType.classId, ctx))
                            return false;
                        var closed = (ClassTypeInfo)CloseContextType(classType, ctx);
                        if (closed.typeArguments is not { Count: > 0 })
                            return true;
                        var env = NeoNSFunctionRuntime.ResolveReceiverGenericEnv(ctx.client, value, ctx, "A Class type check");
                        foreach (var pair in closed.typeArguments)
                        {
                            if (!env.TryGetValue(pair.Key, out var entry) || !entry.IsBound)
                                return false;
                            if (!RuntimeTypesEqual(pair.Value, RowArgumentType(ctx.client, entry, env)))
                                return false;
                        }
                        return true;
                    }
                case MemberKind.Object:
                    // Built-in reference values keep their CLR identity.
                    return ((ObjectTypeInfo)checkType).objectType switch
                    {
                        null => true,
                        NeoObjectTypeKind.Type => value is NeoTypeValue,
                        NeoObjectTypeKind.CultureInfo => value is CultureInfo,
                        NeoObjectTypeKind.NumberFormatInfo => value is NumberFormatInfo,
                        _ => false,
                    };
                case MemberKind.Interface:
                    {
                        if (IsClrFormatProvider(value, checkType))
                            return true;
                        if (IsIntrinsicSequence(value, checkType, ctx))
                            return true;
                        if (value is not IDictionary<string, object?>)
                            return false;
                        string? runtimeClassId = FindRowClassIdByReference(value, ctx);
                        if (string.IsNullOrEmpty(runtimeClassId))
                            return false;
                        if (checkType is not InterfaceTypeInfo interfaceType)
                            return false;
                        var targetInterface = site is null ? RuntimeTypeOf(CloseContextType(interfaceType, ctx))
                            : RuntimeTypeAtSite(interfaceType, ref site.closedTarget, ctx);
                        return NeoInterfaceDispatch.Of(ctx.client).Converts(RuntimeTypeOfValue(value, null, ctx), targetInterface);
                    }
                default:
                    return false;
            }
        }

        /// <summary>
        /// If <paramref name="at"/> is a string id that resolves to a row,
        /// returns the row's value. Single-select Lookup arrays
        /// (<c>string[]</c> of length 1) get one extra unwrap so
        /// <c>this.equipped.name</c> works on a single-select Lookup.
        /// Routes through <see cref="TrackAndUnwrap"/> so the same heap
        /// object round-trips for the same id within a Compute call.
        /// </summary>
        internal static object? ResolveValueIfId(
            object? at,
            Context ctx,
            NeoValueOwnership? preferredOwnership = null,
            JsonMember? member = null)
        {
            NeoValueNode? node = null;
            return ResolveValueIfId(at, ctx, preferredOwnership, member, ref node);
        }

        /// <summary>
        /// <see cref="ResolveValueIfId(object?, Context, NeoValueOwnership?, JsonMember?)"/>
        /// through the id's node when the caller keeps one.
        /// </summary>
        private static object? ResolveValueIfId(
            object? at,
            Context ctx,
            NeoValueOwnership? preferredOwnership,
            JsonMember? member,
            ref NeoValueNode? node)
        {
            if (at is not string id)
                return at;
            NeoValueOwnership? declared = preferredOwnership is null && member is not null
                ? ctx.client.ConcreteDeclaredOwnership(member)
                : null;
            return ResolveValueId(id, ctx, preferredOwnership, declared, member, ref node);
        }

        /// <param name="declaredOwnership">
        /// <paramref name="member"/>'s concrete declared ownership, which
        /// decides when there is no <paramref name="preferredOwnership"/>.
        /// </param>
        private static object? ResolveValueId(
            string id,
            Context ctx,
            NeoValueOwnership? preferredOwnership,
            NeoValueOwnership? declaredOwnership,
            JsonMember? member,
            ref NeoValueNode? node)
        {
            ctx.client.ReadNestedConstructorResult(id);
            NeoValueOwnership ownership = preferredOwnership is NeoValueOwnership parent
                ? ctx.client.ChildValueOwnership(member, parent, id)
                : declaredOwnership ?? ResolveOwnershipForValueId(ctx, id, ref node);
            if (ctx.client.ReadTrackedReference(id, ref node, ownership) is not { } row
                && (!ctx.client.FollowSharedRow(id, ref ownership)
                    || (row = ctx.client.ReadTrackedReference(id, ref node, ownership)) is null))
            {
                // Plain text reaches here too. No grid holds text that isn't an id.
                if (System.Guid.TryParseExact(id, "D", out _) && ctx.client.LoadReferencedPartition(id, null))
                    return ResolveValueId(id, ctx, preferredOwnership, declaredOwnership, member, ref node);
                return id;
            }
            if (row.mapKey is not null && ctx.client.LoadReferencedPartition(id, row))
                return ResolveValueId(id, ctx, preferredOwnership, declaredOwnership, member, ref node);
            return EntryValue(row, ctx, ownership, member, node);
        }

        // The caller already tracked this row or its retained snapshot.
        // The ids of a single selection are never observable as a collection.
        // Read the target directly, keeping the same tracking and stale-id checks.
        private static object? EntryValue(MemberValue row, Context ctx, NeoValueOwnership ownership, JsonMember? member, NeoValueNode? node)
        {
            if (member is LookupMember { Selection: NeoMemberSelectionKind.Single } lookup
                && row is ArrayMemberValue { valueType: null, value: { } ids }
                && (ids.Length == 1 && ids[0] != null || ids.Length == 0 && lookup.Requirement == NeoMemberRequirementKind.Optional))
                return ReadLookupSelection(ids, lookup, ctx, node);
            return EntryValue(UnwrapTrackedRow(row, ctx, ownership, member, node), member, ctx, node);
        }

        /// <summary>A row's read value: a Lookup row reads as its selection.</summary>
        private static object? EntryValue(object? value, JsonMember? member, Context ctx, NeoValueNode? node = null) =>
            member is LookupMember lookup && value is object?[] ids
                ? ReadLookupSelection(ids, lookup, ctx, node)
                : value;

        /// <summary>
        /// A lookup's read value: a single selection's object, otherwise the
        /// selected ids.
        /// </summary>
        /// <param name="lookupNode">The lookup row's node, which keeps its single selection's node.</param>
        private static object? ReadLookupSelection(
            object?[] ids,
            LookupMember lookup,
            Context ctx,
            NeoValueNode? lookupNode = null)
        {
            if (ids.Length == 0
                && lookup.Selection == NeoMemberSelectionKind.Single
                && lookup.Requirement == NeoMemberRequirementKind.Optional)
            {
                return null;
            }
            if (lookup.Selection != NeoMemberSelectionKind.Multi)
            {
                if (ids.Length == 1 && ids[0] is string id)
                    return ReadSingleSelection(id, lookup, ctx, lookupNode);
                if (LookupSlotTarget(lookup, ctx) is { } target)
                    return ids.Length == 0 ? null : SlotReferenceOf(ids[0], lookup, target);
            }
            return ids;
        }

        private static object? ReadSingleSelection(string singleId, LookupMember lookup, Context ctx, NeoValueNode? lookupNode)
        {
            if (LookupSlotTarget(lookup, ctx) is { } target)
                return SlotReferenceOf(singleId, lookup, target);
            NeoValueNode? node = lookupNode?.selectedNode;
            if (node?.id != singleId)
                node = null;
            var singleOwnership = ResolveLookupSelectionOwnership(ctx, lookup, singleId, ref node);
            MemberValue? next = ctx.client.ReadTrackedReference(singleId, ref node, singleOwnership);
            if (lookupNode is not null
                && node is { live: true }
                && !ReferenceEquals(lookupNode.selectedNode, node))
            {
                lookupNode.selectedNode = node;
            }
            if (ctx.client.LoadReferencedPartition(singleId, next))
                return ReadSingleSelection(singleId, lookup, ctx, lookupNode);
            if (next is null)
                throw DanglingReferenceError(lookup.id, singleId, ctx);
            return UnwrapTrackedRow(next, ctx, singleOwnership, null, node);
        }

        private static NeoValueOwnership ResolveLookupSelectionOwnership(
            Context ctx, LookupMember lookup, string selectedId)
        {
            NeoValueNode? node = null;
            return ResolveLookupSelectionOwnership(ctx, lookup, selectedId, ref node);
        }

        private static NeoValueOwnership ResolveLookupSelectionOwnership(
            Context ctx, LookupMember lookup, string selectedId, ref NeoValueNode? node)
        {
            // A sparse selected object can still be an authored row while its
            // fields are overridden in the lookup collection's Save/Session store.
            if (ctx.client.TryGetLookupCollectionOwnership(lookup, out NeoValueOwnership ownership))
                return ownership;
            return ResolveOwnershipForValueId(ctx, selectedId, ref node);
        }

        internal static object? UnwrapGeneratedValue(object? value, Context ctx)
        {
            // A pending C# view hands back its temporary; asking it for an
            // id would make rows nothing here needs.
            if (value is NeoGeneratedClassValue { PendingValue: { } pending })
                value = pending;
            if (value is NeoScriptObject detached)
                return detached.attachedId is null ? detached : ForwardDetached(detached, ctx);
            if (value is INeoValueReference reference
                && !string.IsNullOrEmpty(reference.valueId))
            {
                string id = reference.valueId!;
                RowReference? rowRef = FindRowReference(value, ctx);
                var ownership = value is NeoGeneratedClassValue generated
                    ? generated.ValueOwnership
                    : value is NeoObjectRecord record
                        ? record.valueOwnership
                        : rowRef?.ownership ?? ResolveOwnershipForValueId(ctx, id);
                bool ownRow = rowRef is not null && SameId(rowRef.valueId, id);
                NeoValueNode? node = ownRow ? rowRef!.node : null;
                MemberValue? row = ctx.client.ReadTrackedReference(id, ref node, ownership);
                // A repeat read keeps its node; rewriting it pays a write barrier.
                if (ownRow && !ReferenceEquals(rowRef!.node, node))
                    rowRef.node = node;
                // Older generated callers may wrap a row id without carrying
                // its store. Retain that fallback only when the supplied view
                // cannot resolve the row; a valid sparse view keeps its ownership.
                if (row != null)
                    return UnwrapTrackedRow(row, ctx, ownership, rowRef?.member, node);
                if (value is NeoGeneratedClassValue)
                {
                    ownership = ResolveOwnershipForValueId(ctx, id, ref node);
                    if (ctx.client.ReadTrackedReference(id, ref node, ownership) is { } fallback)
                        return UnwrapTrackedRow(fallback, ctx, ownership, rowRef?.member, node);
                }
            }
            return value;
        }

        private static NeoValueOwnership ResolveOwnershipForValueId(
            Context ctx,
            string valueId)
        {
            NeoValueNode? node = null;
            return ResolveOwnershipForValueId(ctx, valueId, ref node);
        }

        private static NeoValueOwnership ResolveOwnershipForValueId(
            Context ctx,
            string valueId,
            ref NeoValueNode? node)
        {
            return ctx.client.TryGetValueOwnership(valueId, ref node, out NeoValueOwnership ownership)
                ? ownership
                : ctx.valueOwnership;
        }

        // Retention moves a class out of its removed tuple when the batch commits.
        // Resolve its new id before staging a write to the next owner.
        internal static void ObserveReleasedClass(object? value, Context ctx)
        {
            if (value is not NeoObjectRecord { valueId: { } id } record
                || ctx.client.PendingScriptWrites is not { HasReleases: true } batch)
                return;
            // A directly removed class can move with its original id; references to it stay valid.
            if (!batch.TryGetEntryParent(record.valueOwnership, id, out string? parent) || parent is not null)
                ctx.client.CommitRemovedScriptReference(record.valueOwnership, id);
        }

        // Replacing a collection reads it, which commits a held removal of its
        // owner. The owner's row has to move before the write names it.
        internal static void ObserveReleasedOwner(object? owner, Context ctx)
        {
            if (ctx.client.HoldsScriptReleases && FindRowReference(owner, ctx, observe: false) is { } row)
                ctx.client.CommitRemovedScriptReference(row.ownership, row.valueId);
        }

        internal static string? ValueIdOf(object? value, Context ctx)
        {
            if (value is NeoScriptObject detached)
                return AttachDetached(detached, ctx);
            if (value is INeoValueReference reference
                && !string.IsNullOrEmpty(reference.valueId))
            {
                return reference.valueId;
            }
            return FindRowIdByReference(value, ctx);
        }

        /// <summary>
        /// <see cref="ConstructorReferenceOf"/> bound to <paramref name="ctx"/>.
        /// Its own method so the closure is allocated only where the
        /// delegate is built, not on every construction's entry.
        /// </summary>
        private static Func<object?, NeoConstructorValueReference?> ConstructorReferences(Context ctx) =>
            value => ConstructorReferenceOf(value, ctx);

        /// <summary>
        /// Resolves an evaluator-shaped value back to the Neo row it came
        /// from. Internal so the shared construction path in
        /// <see cref="NeoGeneratedTypesSupport"/> can attach an initializer's
        /// product the same way a constructor argument is attached.
        /// </summary>
        internal static NeoConstructorValueReference?
            ConstructorReferenceOf(object? value, Context ctx)
        {
            string? valueId = ValueIdOf(value, ctx);
            if (string.IsNullOrEmpty(valueId))
                return null;
            NeoValueOwnership? ownership = value is NeoGeneratedClassValue generated
                ? generated.ValueOwnership
                : FindRowOwnershipByReference(value, ctx);
            return new NeoConstructorValueReference(valueId!, ownership);
        }

        // ---------------------------------------------------------------
        // Wire-value bridging — turns MemberValue subclasses into the
        // plain CLR shapes the evaluator manipulates (object?[],
        // IDictionary, primitives, etc.).
        // ---------------------------------------------------------------

        private static object? ExtractWireValue(
            MemberValue row,
            NeoValueOwnership ownership,
            JsonMember? member,
            Context ctx)
        {
            if (row.valueType is { } valueType && !ReadsPayload(member))
                return ReadBoxRow(row, valueType, ownership, ctx);
            if (member is ObjectMember { objectType: NeoObjectTypeKind.Type or NeoObjectTypeKind.CultureInfo or NeoObjectTypeKind.NumberFormatInfo } declared
                && row is PayloadMemberValue)
            {
                return ReadDeclaredRow(row, declared, ownership, ctx);
            }
            return row switch
            {
                BoolMemberValue b => b.value,
                NumberMemberValue n => n.value,
                // A Decimal member's row is a StringMemberValue
                // (specs/decimal-member.md decision 5) whose schema
                // member is a DecimalMember — it falls to the raw
                // `s.value` arm here, which is exactly right: the evaluator's
                // decimal representation IS the canonical stored string, and
                // localization never applies. No Decimal case is needed.
                StringMemberValue s => member is StringMember stringMember
                    ? ResolveStringValue(s, stringMember, ctx, ownership)
                    : s.value,
                ArrayMemberValue a => a.value is null
                    ? null
                    : member is EnumMember { Selection: NeoMemberSelectionKind.Single }
                        ? MarkEnumValue(ToObjectArray(a.value))
                        : member is ListMember list && ctx.client.IsUnorderedList(list)
                        ? ToObjectArray(NeoMemberList.ResolveEntryValueIds(ctx.client, a, true))
                        : ToObjectArray(a.value),
                ObjectMemberValue o => o.HasPayload ? new NeoObjectRecord(o, ownership) : null,
                DelegateMemberValue d => ReadDelegate(d, member, ownership, ctx),
                ActionMemberValue a => a.value,
                FileMemberValue f => f.value is null
                    ? null
                    : new Dictionary<string, object?> { ["fileId"] = f.value.fileId },
                SpriteMemberValue sp => sp.value is null
                    ? null
                    : sp.value.RuntimeValue(),
                Vector2MemberValue v => RoundVectorIngress(v.value, member?.kind),
                Vector3MemberValue v => RoundVectorIngress(v.value, member?.kind),
                ColorMemberValue c => c.value,
                // P67 6. A Variant member read hands the runtime the SAME
                // shape a `<Class>.Variants.X` static path does, so the two
                // variant intrinsics need no conversion and no second accepted
                // CLR type. Without this arm the row fell to `_ => null`, so
                // `item.Variant.Initialize()` threw on device while the web
                // evaluator returned the pair, and `item.Variant == null` was
                // unconditionally true on device and false in the editor.
                // P67 6. A Variant member read hands the runtime the SAME
                // shape a `<Class>.Variants.X` static path does, so the two
                // variant intrinsics need no conversion and no second accepted
                // CLR type. Without this arm the row fell to `_ => null`, so
                // `item.Variant.Initialize()` threw on device while the web
                // evaluator returned the pair, and `item.Variant == null` was
                // unconditionally true on device and false in the editor.
                VariantMemberValue vr => vr.value is null
                    ? null
                    : new NeoVariantReference(
                        vr.value.classId,
                        vr.value.variantId,
                        vr.value.rowValueId),
                NullMemberValue _ => null,
                _ => null,
            };
        }

        /// <summary>
        /// Unwraps a row through the per-context cache so the same
        /// heap object round-trips across calls for the same id —
        /// matching the TS evaluator's "JS row.value is the heap
        /// object" reference-stability. First call materialises +
        /// caches; subsequent calls return the cached instance.
        ///
        /// <para>For object-shaped values (records, arrays) also
        /// populates the reverse index so
        /// <see cref="FindRowIdByReference"/> /
        /// <see cref="FindRowClassIdByReference"/> can recover the
        /// source row from the unwrapped value. Skipped for
        /// primitives because boxed-primitive reference equality
        /// would false-positive across rows that share a value.</para>
        /// </summary>
        private static object? TrackAndUnwrap(
            MemberValue row,
            Context ctx,
            NeoValueOwnership ownership,
            JsonMember? member = null,
            NeoValueNode? node = null)
        {
            ctx.client.NoteRowRead(row, node);
            return UnwrapTrackedRow(row, ctx, ownership, member, node);
        }

        private static object? UnwrapTrackedRow(MemberValue row, Context ctx, NeoValueOwnership ownership, JsonMember? member, NeoValueNode? node)
        {
            // Scalars have value semantics and no writable CLR aliases. Read the
            // current row directly instead of allocating cache keys and an index
            // entry just to retain a box. Structured values still need identity,
            // and so does a stored box (P127 §1.3).
            if (row.valueType is null || ReadsPayload(member))
            {
                switch (row)
                {
                    case NumberMemberValue number:
                        return number.BoxedValue;
                    case BoolMemberValue boolean:
                        return Box(boolean.value);
                    case NullMemberValue:
                    case ArrayMemberValue { value: null }:
                    case ObjectMemberValue { HasPayload: false }:
                        return null;
                    case StringMemberValue text:
                        // Translations can change while an evaluation context is retained.
                        return member is StringMember stringMember ? ResolveStringValue(text, stringMember, ctx, ownership) : text.value;
                }
            }
            if (member is TupleMember tuple && row is ArrayMemberValue tupleRow)
                return ReadStoredTuple(tuple, tupleRow, ownership, ctx);
            string? memberId = member?.id;
            if (UnwrapMemo.Find(node, row, ctx, ownership, memberId) is { } remembered)
                return remembered.Value;
            return UnwrapUncached(row, ctx, ownership, member, memberId, node);
        }

        // Its own method so a memo hit's frame stays small.
        private static object? UnwrapUncached(
            MemberValue row,
            Context ctx,
            NeoValueOwnership ownership,
            JsonMember? member,
            string? memberId,
            NeoValueNode? node)
        {
            var rowCacheKey = RowCacheRowKey(ownership, row.id);
            // Private contexts miss publication. Keep a retained array bound
            // to its original row, but rebuild the canonical view for a new row.
            if (ctx.rowUnwrapCache.TryGetValue(rowCacheKey, out var rowKeys) && rowKeys.TryGet(memberId, out var cached)
                && !(member is null or SetMember or ListMember && cached is object?[] && ctx.TryRowReference(cached, out var collection)
                    && collection.member is SetMember or ListMember && !ReferenceEquals(collection.CollectionSource, row)))
            {
                // Private and retired graphs miss native commit notifications.
                // A memo miss gives us the current row, so refresh a stale
                // field map here without tracking every evaluation context.
                if (cached is NeoObjectRecord record && row is ObjectMemberValue current
                    && (!ReferenceEquals(record.Source, current)
                        || current.classId is not null && record.reference?.classId != current.classId))
                    RefreshCachedRowAfterWrite(row, ctx, ownership);
                if (node is { live: true } && cached is NeoObjectRecord { reference: { } receiver } existing
                    && ReferenceEquals(existing.referenceIndex, ctx.rowReverseIndex) && SameId(receiver.valueId, node.id))
                    receiver.node = node;
                UnwrapMemo.Remember(node, row, ctx, ownership, memberId, cached);
                return cached;
            }
            if (member is null && row is ArrayMemberValue or Vector2MemberValue or Vector3MemberValue)
                ctx.client.TryInferMemberForValueId(row.id, out member);
            if (member is TupleMember tuple && row is ArrayMemberValue tupleRow)
                return ReadStoredTuple(tuple, tupleRow, ownership, ctx);
            var unwrapped = ExtractWireValue(row, ownership, member, ctx);
            // Extracting a nested shape can have filled another view.
            ctx.rowUnwrapCache.TryGetValue(rowCacheKey, out rowKeys);
            rowKeys.Set(new View(memberId, unwrapped));
            ctx.client.MarkScriptViews(row.id);
            ctx.rowUnwrapCache[rowCacheKey] = rowKeys;
            // Reverse-index only object-shaped unwraps. Primitive
            // boxes don't have meaningful reference identity for our
            // lookups (two rows with `value = "hi"` would share a
            // boxed string; two rows with `value = 5` would share a
            // boxed double after JIT folding). The TS reference-
            // equality lookup only ever fires for record / array
            // values where this is a non-issue.
            //
            // P42 §3: `NeoVector2Value` (and its `NeoVector3Value`
            // subclass) and `NeoColorValue` join that set. They are
            // reference types materialised per row, so they have exactly
            // the identity records and arrays have — and on the TS side a
            // vector/colour row's `.value` IS the plain record the
            // reference lookup already finds. Without this, a structured
            // leaf receiver cannot be traced back to its row and
            // `Foo.Position.y = 0.25` dies at "Assignment receiver is not
            // backed by a Neo value row." A sprite row needed nothing: it
            // already unwraps to an `IDictionary`. A stored closure traces
            // back to its row to recover its lexical `this` (P60).
            if (unwrapped is IDictionary<string, object?>
                || unwrapped is object?[]
                || unwrapped is NeoVector2Value
                || unwrapped is NeoColorValue
                || unwrapped is NeoDelegateValue
                || unwrapped is NeoActionValue
                || unwrapped is NeoBox)
            {
                string? effectiveClassId = row.classId
                    ?? (member as ClassMember)?.DeclaredClassId;
                var reference = new RowReference(
                    row.id,
                    ownership,
                    effectiveClassId,
                    member);
                if (node is { live: true } && SameId(node.id, row.id))
                    reference.node = node;
                // A private context may miss a native write. Even without a node,
                // compare the source row before reusing an array snapshot.
                if (member is SetMember or ListMember || node is { live: true } && member is DictionaryMember)
                    reference.RecordCollectionSource(ctx.client, row);
                // Records and arrays are built per unwrap; a vector, colour,
                // or delegate is the row's own instance and may already be
                // indexed.
                if (unwrapped is NeoVector2Value or NeoColorValue or NeoDelegateValue or NeoActionValue or NeoBox)
                    SetRowReference(ctx, unwrapped, reference);
                else
                    AddFreshRowReference(ctx, unwrapped!, reference);
            }
            return unwrapped;
        }

        /// <summary>
        /// A row's canonical unwraps, kept on its value node so a reader
        /// holding the node skips the <see cref="Context.rowUnwrapCache"/>
        /// key. Each entry mirrors one cache entry and is forgotten wherever
        /// that entry is removed or moved.
        /// </summary>
        internal sealed class UnwrapMemo
        {
            private const int MaxEntries = 4;

            // Only the owning node keeps this index. A removed node can
            // return its entries without holding any of the client's rows.
            [ThreadStatic] private static Stack<UnwrapMemo>? free;
            private object? cache;
            private MemberValue? row;
            private NeoValueOwnership ownership;
            private string? memberId;
            private object? value;
            private UnwrapMemo? next;
            private int count;

            internal static void Release(NeoValueNode node)
            {
                var memo = node.unwrapMemo;
                node.unwrapMemo = null;
                while (memo != null && (free ??= new()).Count < 256)
                {
                    var next = memo.next;
                    memo.cache = memo.value = null;
                    memo.row = null;
                    memo.memberId = null;
                    memo.next = null;
                    free.Push(memo);
                    memo = next;
                }
            }

            internal object? Value => value;

            /// <summary>
            /// The entry remembering this unwrap, or null. The entry comes
            /// back rather than its value through an out parameter, which
            /// would cost a GC write barrier on every read.
            /// </summary>
            internal static UnwrapMemo? Find(
                NeoValueNode? node,
                MemberValue row,
                Context ctx,
                NeoValueOwnership ownership,
                string? memberId)
            {
                // A dropped node no longer hears invalidations for its id.
                if (node is not { live: true })
                    return null;
                for (UnwrapMemo? memo = node.unwrapMemo; memo is not null; memo = memo.next)
                {
                    if (ReferenceEquals(memo.row, row)
                        && ReferenceEquals(memo.cache, ctx.rowUnwrapCache)
                        && memo.ownership == ownership
                        && SameId(memo.memberId, memberId))
                    {
                        return memo;
                    }
                }
                return null;
            }

            internal static void Remember(
                NeoValueNode? node,
                MemberValue row,
                Context ctx,
                NeoValueOwnership ownership,
                string? memberId,
                object? value)
            {
                if (node is not { live: true })
                    return;
                // Entries of a replaced cache can never match again.
                UnwrapMemo? memos = node.unwrapMemo;
                if (memos is not null && !ReferenceEquals(memos.cache, ctx.rowUnwrapCache))
                    memos = null;
                if (memos?.count >= MaxEntries)
                    return;
                var entry = free is { Count: > 0 } ? free.Pop() : new UnwrapMemo();
                entry.cache = ctx.rowUnwrapCache;
                entry.row = row;
                entry.ownership = ownership;
                entry.memberId = memberId;
                entry.value = value;
                entry.next = memos;
                entry.count = (memos?.count ?? 0) + 1;
                node.unwrapMemo = entry;
            }

            internal static void Forget(Context ctx, string rowId)
            {
                if (ctx.client.ExistingValueNode(rowId) is { } node)
                    Release(node);
            }
        }

        /// <summary>
        /// Evicts every canonical unwrap of <paramref name="ctx"/>'s row cache,
        /// which every context sharing it sees, with the memos mirroring them.
        /// Aliases keep their rows, as they do when
        /// <see cref="InvalidateCachedCollection"/> drops one row's unwraps.
        /// </summary>
        internal static void ClearRowUnwrapCache(Context ctx)
        {
            foreach (RowKey row in ctx.rowUnwrapCache.Keys)
                UnwrapMemo.Forget(ctx, row.rowId);
            ctx.rowUnwrapCache.Clear();
            ctx.BuiltRowAliases?.Prune();
        }

        internal static void InvalidateCachedCollection(
            string rowId, NeoValueOwnership ownership, Context ctx)
        {
            RowKey rowKey = RowCacheRowKey(ownership, rowId);
            if (!ctx.rowUnwrapCache.Remove(rowKey))
                return;
            UnwrapMemo.Forget(ctx, rowId);
            // Existing aliases keep their reverse provenance and resolve the
            // current membership the next time a variable is evaluated.
        }

        /// <summary>
        /// Keeps the per-evaluation row cache coherent after a mutation-capable
        /// NeoScript frame writes a row. Object-shaped rows are patched in
        /// place so an already-bound <c>this</c> / nested Class receiver keeps
        /// both its identity and its updated child ids. Fixed-size arrays are
        /// patched when possible; values whose CLR shape cannot be updated in
        /// place are evicted so the next read materialises the new row value.
        /// </summary>
        // One refresh runs per changed row on every commit, so the walk
        // reuses these collections. A refresh nested inside another (a patch
        // never re-enters, but the caller's handlers may) gets fresh ones.
        private static readonly List<View> refreshKeyScratch = new();
        private static readonly List<object> refreshAliasScratch = new();
        private static readonly HashSet<object> refreshPatchedScratch = new(ReferenceEqualityComparer.Instance);
        private static bool refreshScratchInUse;

        internal static void RefreshCachedRowAfterWrite(
            MemberValue row,
            Context ctx,
            NeoValueOwnership ownership)
        {
            RowKey rowCacheKey = RowCacheRowKey(ownership, row.id);
            ctx.rowUnwrapCache.TryGetValue(
                rowCacheKey,
                out RowViews indexedKeys);
            // One component write usually has one live vector. No callbacks
            // or eviction can run when patching that payload in place.
            if (indexedKeys.Count == 1 && indexedKeys[0].value is NeoVector2Value or NeoColorValue
                && row is Vector2MemberValue or Vector3MemberValue or ColorMemberValue
                && ctx.BuiltRowAliases?.OnlyView(rowCacheKey, indexedKeys[0].value!) != false
                && PatchCachedShape(row, indexedKeys[0].value, ctx))
                return;
            bool pooled = !refreshScratchInUse;
            List<View> matchingKeys = pooled ? refreshKeyScratch : new();
            List<object> aliases = pooled ? refreshAliasScratch : new();
            HashSet<object> patchedObjects = pooled ? refreshPatchedScratch : new(ReferenceEqualityComparer.Instance);
            if (pooled)
                refreshScratchInUse = true;
            try
            {
                for (int i = 0; i < indexedKeys.Count; i++)
                    matchingKeys.Add(indexedKeys[i]);
                ctx.rowAliases.GetPatchableInto(ownership, row.id, aliases);
                if (matchingKeys.Count == 0 && aliases.Count == 0)
                    return;

                for (int index = 0; index < matchingKeys.Count; index++)
                {
                    var key = matchingKeys[index];
                    object? cached = key.value;
                    if (PatchCachedShape(row, cached, ctx))
                    {
                        if (cached is not null)
                            patchedObjects.Add(cached);
                        continue;
                    }

                    indexedKeys.Remove(key.member);
                    UnwrapMemo.Forget(ctx, row.id);
                    // An evicted array resolves through its row from now on, so
                    // later writes need not patch it (see RowAliasIndex.Settle).
                    if (cached is object?[] array && runtimeLists.Find(array) is null
                        && ctx.TryRowReference(array, out var evicted))
                        ctx.BuiltRowAliases?.Settle(array, evicted);
                    // Keep reverse provenance for existing locals/arguments even
                    // when a fixed-size CLR shape (notably object[]) cannot be
                    // patched in place. A future row read materializes a fresh
                    // canonical shape, while the old alias can still resolve and
                    // write through its authoritative backing row.
                }
                if (matchingKeys.Count != indexedKeys.Count && indexedKeys.Count > 0)
                    ctx.rowUnwrapCache[rowCacheKey] = indexedKeys;
                else if (matchingKeys.Count > 0 && indexedKeys.Count == 0)
                {
                    ctx.rowUnwrapCache.Remove(rowCacheKey);
                }

                // A Session constructor graph can be promoted into Save while a
                // local/argument still aliases one of its CLR objects. The
                // canonical unwrap cache has one entry per row, but all existing
                // aliases remain in the reverse index. Patch those aliases too so
                // subsequent reads observe writes through the promoted row.
                for (int index = 0; index < aliases.Count; index++)
                {
                    object alias = aliases[index];
                    if (!ctx.TryRowReference(alias, out var reference))
                        continue;
                    if (reference.classId != row.classId)
                    {
                        SetRowReference(ctx, alias, new RowReference(
                            row.id, ownership, row.classId, reference.member));
                    }
                    if (alias is RuntimeListIdentity list && row is ArrayMemberValue { value: not null } arrayRow)
                        ReadAssignedList(list, arrayRow, reference, ctx);
                    else if (!patchedObjects.Contains(alias))
                        PatchCachedShape(row, alias, ctx);
                }
            }
            finally
            {
                if (pooled)
                {
                    matchingKeys.Clear();
                    aliases.Clear();
                    patchedObjects.Clear();
                    refreshScratchInUse = false;
                }
            }
        }

        private static bool PatchCachedShape(MemberValue row, object? cached, Context ctx)
        {
            // Attached temporaries forward reads to their row; their original
            // slots are not a mutable row snapshot.
            if (cached is NeoScriptObject { attachedId: not null })
                return true;
            if (row is ArrayMemberValue && cached is RuntimeSet set
                && ctx.TryRowReference(set, out var setReference))
            {
                var contents = TrackAndUnwrap(row, ctx, setReference.ownership, setReference.member, setReference.node);
                var cursor = new CollectionCursor(contents, ctx);
                try
                {
                    // Assigning a local Set to a field can publish that same
                    // Set from its own callback. Keep existing nodes when the
                    // stored values already match, without probing its comparer.
                    if (contents is object?[] rows && rows.Length == set.Count)
                    {
                        var current = set.GetEnumerator();
                        using (current)
                        {
                            while (cursor.MoveNextUnresolved() && current.MoveNext())
                                if (!JsEqual(current.Current, cursor.ResolveEntry(ctx), ctx))
                                    break;
                            if (cursor.Index == rows.Length)
                                return true;
                        }
                        cursor = new CollectionCursor(contents, ctx);
                    }
                    set.Clear();
                    while (cursor.MoveNextUnresolved())
                    {
                        object? entry = cursor.ResolveEntry(ctx);
                        set.Add(RuntimeSetKey(entry, set, ctx), entry);
                    }
                }
                catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                finally { cursor.Dispose(); }
                return true;
            }
            if (row is ObjectMemberValue { HasPayload: true } source && cached is NeoObjectRecord view)
            {
                view.Refresh(source);
                return true;
            }
            if (row is ObjectMemberValue { value: not null } objectRow
                && cached is IDictionary<string, object?> record)
            {
                if (record is RuntimeDictionary { HasValueKeys: true } typed)
                {
                    if (FindRowReference(typed, ctx) is not { } dictionaryReference
                        || dictionaryReference.CollectionMember(ctx.client) is not DictionaryMember member)
                        return false;
                    var keys = DictionaryIndex(objectRow, dictionaryReference.ownership, member, ctx).VisibleKeys!;
                    typed.Clear();
                    foreach (var pair in objectRow.value)
                        if (keys.TryGetValue(pair.Key, out var key))
                            typed.AddStoredEntry(pair.Key, key!, pair.Value);
                    return true;
                }
                record.Clear();
                if (objectRow.value is not null)
                {
                    foreach (var pair in objectRow.value)
                    {
                        record[pair.Key] = pair.Value;
                    }
                }
                return true;
            }
            // Unordered membership lives on child rows, not in the container's
            // wire array. Evict its materialized snapshot even when that array
            // is still empty; the next read joins the current membership.
            if (row is ArrayMemberValue && cached is object?[]
                && ctx.TryRowReference(cached, out var reference)
                && reference.member is ListMember list && ctx.client.IsUnorderedList(list))
                return false;
            if (row is ArrayMemberValue arrayRow
                && cached is object?[] array
                && arrayRow.value is not null
                && array.Length == arrayRow.value.Length)
            {
                for (int i = 0; i < array.Length; i++)
                {
                    array[i] = arrayRow.value[i];
                }
                if (ctx.TryRowReference(array, out var patched) && patched.member is SetMember or ListMember)
                    patched.RecordCollectionSource(ctx.client, row);
                return true;
            }
            if (row is FileMemberValue fileRow
                && cached is IDictionary<string, object?> fileRecord)
            {
                fileRecord.Clear();
                if (fileRow.value is not null)
                {
                    fileRecord["fileId"] = fileRow.value.fileId;
                }
                return true;
            }
            if (row is SpriteMemberValue spriteRow
                && cached is IDictionary<string, object?> spriteRecord)
            {
                spriteRecord.Clear();
                if (spriteRow.value is not null)
                {
                    spriteRecord["fileId"] = spriteRow.value.fileId;
                    if (spriteRow.value.StoredSliceIndex is int slice)
                        spriteRecord["sliceIndex"] = slice;
                }
                return true;
            }
            // P42 §3. Vector and colour unwraps are the row's own payload
            // object, so a clone-on-write shadow leaves existing aliases
            // pointing at the pre-write instance. Patch them in place for the
            // same reason the record arms above do — otherwise a NeoScript
            // field write is invisible to a `this` receiver already bound in
            // the current frame. Vector3 is checked before Vector2 because
            // `NeoVector3Value` derives from `NeoVector2Value`.
            if (row is Vector3MemberValue vector3Row
                && cached is NeoVector3Value vector3Cached)
            {
                NeoVector3Value? vector3Next = vector3Row.value;
                if (ReferenceEquals(vector3Next, vector3Cached))
                    return true;
                if (vector3Next is null)
                    return false;
                vector3Cached.x = vector3Next.x;
                vector3Cached.y = vector3Next.y;
                vector3Cached.z = vector3Next.z;
                return true;
            }
            if (row is Vector2MemberValue vector2Row
                && cached is NeoVector2Value vector2Cached
                && cached is not NeoVector3Value)
            {
                NeoVector2Value? vector2Next = vector2Row.value;
                if (ReferenceEquals(vector2Next, vector2Cached))
                    return true;
                if (vector2Next is null)
                    return false;
                vector2Cached.x = vector2Next.x;
                vector2Cached.y = vector2Next.y;
                return true;
            }
            if (row is ColorMemberValue colorRow
                && cached is NeoColorValue colorCached)
            {
                NeoColorValue? colorNext = colorRow.value;
                if (ReferenceEquals(colorNext, colorCached))
                    return true;
                if (colorNext is null)
                    return false;
                colorCached.r = colorNext.r;
                colorCached.g = colorNext.g;
                colorCached.b = colorNext.b;
                colorCached.a = colorNext.a;
                return true;
            }
            return false;
        }

        internal static bool HasClassAliases(Context ctx, NeoValueOwnership ownership, string valueId)
        {
            ctx.allocationTracker.IndexPlacement(ctx, valueId);
            return ctx.rowAliases.HasLive(ctx, RowCacheRowKey(ownership, valueId));
        }

        internal static void RetainRemovedOwnedAliases(
            NeoWritePlan plan, Context ctx, NeoValueOwnership ownership, IReadOnlyList<string> removed,
            HashSet<string>? retained = null)
        {
            if (plan.HeldBy is { } batch)
                foreach (string id in removed)
                    batch.BindRemoved(ownership, id, ctx);
            retained ??= new HashSet<string>();
            HashSet<string>? removedIds = null;
            List<Action>? refills = null;
            foreach (string id in removed)
                if (HasClassAliases(ctx, ownership, id)
                    && plan.Resolve(ownership, id) is { valueType: not null } boxed
                    && PrepareRemovedBox(boxed, ctx, ownership, plan.HeldBy) is { } refill)
                    (refills ??= new()).Add(refill);
            // Removal visits descendants first. Retain parents first so one
            // copy preserves their aliases and all aliased children together.
            // A removed box's holders get their own copy from its refill.
            for (int i = removed.Count - 1; i >= 0; i--)
            {
                string id = removed[i];
                if (retained.Contains(id) || !HasClassAliases(ctx, ownership, id)
                    || plan.Resolve(ownership, id) is not { valueType: null } row)
                    continue;
                JsonMember? member = null;
                if (row is ObjectMemberValue { HasPayload: true } objectRow
                    && NeoGeneratedTypesSupport.ResolveClassValueClassId(ctx.client, id, objectRow) is { } classId)
                    member = NeoGeneratedTypesSupport.UnplacedClassMember(ctx.client, classId, null, row);
                else
                    foreach (object alias in ctx.rowAliases.Get(ownership, id))
                        if (ctx.TryRowReference(alias, out var reference)
                            && reference.member is ListMember or DictionaryMember)
                        {
                            member = reference.member;
                            break;
                        }
                if (member is not null)
                    RetainOwnedAliases(plan, ctx, ownership, id, member, retained, removed: removedIds ??= new(removed, StringComparer.Ordinal));
            }
            if (refills is not null)
                foreach (Action refill in refills)
                    AfterHeldCommit(plan, refill);
        }

        // Held writes are already visible to this invocation, so its aliases
        // follow them now.
        internal static void AfterHeldCommit(NeoWritePlan plan, Action? callback)
        {
            if (callback is null)
                return;
            if (plan.HeldBy is { } batch)
                batch.AfterCommit(callback);
            else
                plan.AfterCommit(callback);
        }

        private static bool ExternallyHeldAlias(object alias, out NeoScriptObject? value)
        {
            value = alias as NeoScriptObject;
            return value?.hasHostReference == true;
        }

        /// <summary>
        /// Reads a removed or replaced box's entries before its aliases are
        /// collected: after a reload, that can create their first live handles.
        /// Returns the step that gives each holder its own copy, or null
        /// without one.
        /// </summary>
        internal static Action? PrepareRemovedBox(MemberValue? row, Context ctx, NeoValueOwnership ownership, NeoWriteBatch? batch)
        {
            if (row?.valueType is not { } held || ctx.client.TypeRules.Box(held).Member is not { } member
                || member is not (ListMember or DictionaryMember))
                return null;
            var holders = new List<object>();
            ctx.rowAliases.GetInto(ownership, row.id, holders);
            holders.RemoveAll(static alias => alias is RuntimeListIdentity);
            // A local the held batch stored has no alias of the row yet. It leads,
            // so every holder joins the identity its variables already share.
            if (batch?.AttachmentForRow(ownership, row.id) is { Value: { } inserted } attachment
                && ReferenceEquals(attachment.Context.rowReverseIndex, ctx.rowReverseIndex))
                holders.Insert(0, inserted);
            if (holders.Count == 0)
                return null;
            // A held edit of the entries reaches the row and the cached ones only once it commits.
            if (batch?.PendingRow(ownership, row.id) is { } edited)
                batch.Plan.Set(ownership, row = edited);
            InvalidateCachedCollection(row.id, ownership, ctx);
            object values = CopiedCollectionContents(TrackAndUnwrap(row, ctx, ownership, member)!, ctx, shallow: true);
            static object? Contents(object holder) => holder is NeoBox box ? box.Payload : holder;
            // A replaced box's row stays, so what named it must stop.
            void Release(object alias)
            {
                if (alias is object?[] list && runtimeLists.Find(list) is { } identity)
                    ctx.rowAliases.DetachRuntimeList(ctx, ownership, row.id, identity);
                if (ctx.TryRowReference(alias, out var reference) && reference.valueId == row.id && reference.ownership == ownership)
                {
                    ctx.rowAliases.Remove(alias, reference);
                    RemoveRowReference(ctx, alias);
                }
            }
            return () =>
            {
                // Every holder names one collection from here on, so an edit
                // through one reads back through the others. A stored
                // dictionary's view has no entries of its own.
                object? local = null;
                foreach (object holder in holders)
                    if (Contents(holder) is RuntimeSet or IDictionary<string, object?> and not NeoObjectRecord)
                    {
                        local = Contents(holder);
                        break;
                    }
                if (local is RuntimeSet set && values is object?[] members)
                {
                    set.Clear();
                    foreach (object? item in members)
                        set.Add(RuntimeSetKey(item, set, ctx), item);
                    KeepDerived(set, null, values: true);
                }
                else if (local is IDictionary<string, object?> dictionary && values is IDictionary<string, object?> items)
                {
                    dictionary.Clear();
                    foreach (var item in items)
                        dictionary.Add(item.Key, item.Value);
                    KeepDerived(dictionary, null, values: true);
                }
                local ??= values;
                RuntimeListIdentity? shared = null;
                foreach (object holder in holders)
                {
                    var box = holder as NeoBox;
                    object? contents = Contents(holder);
                    Release(holder);
                    if (contents is not null)
                        Release(contents);
                    if (contents is object?[] origin && local is object?[] entries)
                    {
                        var identity = runtimeLists.GetValue(origin, static array => new RuntimeListIdentity(array));
                        ReplaceRuntimeList(origin, entries);
                        shared ??= identity;
                        if (!ReferenceEquals(shared, identity))
                        {
                            runtimeLists.AddOrUpdate(origin, shared);
                            runtimeLists.AddOrUpdate(identity.origin, shared);
                            runtimeLists.AddOrUpdate(entries, shared);
                        }
                        box?.ReleaseCollection(entries);
                    }
                    else if (contents is object?[] or RuntimeSet or IDictionary<string, object?>)
                    {
                        if (contents is NeoObjectRecord view)
                            view.detachedTo = local;
                        else if (!ReferenceEquals(contents, local))
                            detachedCollectionAliases.AddOrUpdate(contents, local);
                        // A variable bound while the row was stored may write it now.
                        detachedCollectionAliases.AddOrUpdate(local, local);
                        box?.ReleaseCollection(local);
                    }
                }
                NoteCollectionAlias();
            };
        }

        /// <summary>
        /// <see cref="PrepareRemovedBox"/> for a slot about to store
        /// <paramref name="next"/>. A slot assigned the box it holds keeps it.
        /// </summary>
        internal static Action? PrepareReplacedBox(
            MemberValue? row, object? next, Context ctx, NeoValueOwnership ownership, NeoWriteBatch? batch = null)
        {
            var box = next as NeoBox;
            if (row?.valueType is null
                || box?.Payload is { } contents && FindRowReference(contents, ctx) is { } held
                    && held.valueId == row.id && held.ownership == ownership)
                return null;
            Action? released = PrepareRemovedBox(row, ctx, ownership, batch);
            if (batch?.AttachmentForRow(ownership, row.id) is not { } attachment)
                return released;
            return () =>
            {
                batch.LetGo(attachment);
                released?.Invoke();
            };
        }

        // A removed owned aggregate survives only through ordinary evaluator aliases.
        // Its stored identity still retires, so explicit References do not follow it.
        internal static void RetainRemovedCollectionAlias(
            NeoWritePlan plan, Context ctx, NeoValueOwnership ownership, string id,
            IReadOnlyDictionary<string, JsonMember?> members,
            Dictionary<(NeoValueOwnership scope, string id), string> retained, HashSet<string> removed, NeoWriteBatch batch)
        {
            var pendingAlias = batch.AttachmentForRow(ownership, id);
            if (pendingAlias is not null && !ReferenceEquals(pendingAlias.Context.rowReverseIndex, ctx.rowReverseIndex))
                pendingAlias = null;
            if (!HasClassAliases(ctx, ownership, id) && pendingAlias is null)
                return;
            var row = plan.Resolve(ownership, id);
            // PrepareRemovedBox gave each holder of a removed box its own copy.
            if (row?.valueType is not null)
                return;
            members.TryGetValue(id, out JsonMember? member);
            member ??= pendingAlias?.Member;
            if (row is ObjectMemberValue { classId: { } classId } classRow)
                member = NeoGeneratedTypesSupport.UnplacedClassMember(ctx.client, classId, null, classRow);
            if (member is null)
                foreach (object alias in ctx.rowAliases.Get(ownership, id))
                    if (ctx.TryRowReference(alias, out var reference)
                        && reference.ownership == ownership && reference.valueId == id && reference.member is not null)
                    {
                        member = reference.member;
                        break;
                    }
            if (member is not (ClassMember or ListMember or DictionaryMember))
                return;
            bool alreadyRetained = retained.TryGetValue((ownership, id), out string? rootId);
            // A released row placed again is let go again when it is taken out.
            bool released = ctx.client.IsReleasedRoot(id);
            var remapped = new Dictionary<(NeoValueOwnership scope, string id), string>();
            if (alreadyRetained)
                remapped[(ownership, id)] = rootId!;
            else
            {
                rootId = ctx.client.StageClassRetention(plan, ownership, id, member, remapped, removed);
                // Another slot still holds the row, so its aliases keep it.
                if (rootId == id)
                    return;
                foreach (var pair in remapped)
                {
                    retained[pair.Key] = pair.Value;
                    ctx.client.Random.PreserveInstanceOnMove(plan, pair.Key.scope, pair.Key.id,
                        NeoValueOwnership.Session, pair.Value);
                }
            }
            // Commit eviction removes provenance. Capture only this graph's
            // reverse-indexed aliases, and restore them after full success.
            var aliases = new List<(object alias, RowReference reference, string target)>();
            var views = new List<(RowViews views, string target)>();
            NeoScriptObject? escapedAlias = null;
            foreach (var pair in remapped)
            {
                if (ctx.rowUnwrapCache.TryGetValue(RowCacheRowKey(pair.Key.scope, pair.Key.id), out var cached))
                    views.Add((cached, pair.Value));
                foreach (object alias in ctx.rowAliases.Get(pair.Key.scope, pair.Key.id))
                    if (ctx.TryRowReference(alias, out var reference)
                        && reference.ownership == pair.Key.scope && reference.valueId == pair.Key.id)
                    {
                        aliases.Add((alias, reference, pair.Value));
                        if (escapedAlias is null && ExternallyHeldAlias(alias, out var escaped))
                            escapedAlias = escaped;
                    }
            }
            var insertedAliases = new List<(NeoWriteBatch.Attachment attachment, string target)>();
            foreach (var pair in remapped)
                if (batch.AttachmentForRow(pair.Key.scope, pair.Key.id) is { } attachment
                    && ReferenceEquals(attachment.Context.rowReverseIndex, ctx.rowReverseIndex))
                    insertedAliases.Add((attachment, pair.Value));
            string retainedRoot = rootId!;
            batch.AfterPublication(() =>
            {
                if (!ctx.client.HasWritableValue(NeoValueOwnership.Session, retainedRoot))
                    return;
                if (!alreadyRetained)
                {
                    if (member is ListMember or DictionaryMember)
                        ctx.client.RegisterRetainedRootContract(retainedRoot, member);
                    batch.RegisterRetainedRoot(retainedRoot, member, ctx.allocationTracker);
                    if (released)
                        ctx.client.MarkReleasedRoot(retainedRoot);
                }
                foreach (var inserted in insertedAliases)
                    if (ctx.client.HasWritableValue(NeoValueOwnership.Session, inserted.target))
                        NeoGeneratedTypesSupport.CollectionInsertion.BindAliases(inserted.attachment.Value, inserted.attachment.Member!,
                            inserted.target, NeoValueOwnership.Session, ctx);
                foreach (var captured in aliases)
                {
                    if (!ctx.client.HasWritableValue(NeoValueOwnership.Session, captured.target))
                        continue;
                    SetRowReference(ctx, captured.alias, new RowReference(captured.target,
                        NeoValueOwnership.Session, captured.reference.classId,
                        RetainedMember(plan, captured.target, captured.reference.member)));
                    if (captured.alias is NeoObjectRecord record && record.valueId == captured.reference.valueId)
                        record.Rebind(captured.target, NeoValueOwnership.Session);
                    if (captured.alias is NeoScriptObject detached && detached.attachedId == captured.reference.valueId)
                        detached.attachedId = captured.target;
                }
                if (escapedAlias is not null)
                    batch.PreserveRetainedAlias(escapedAlias, ctx);
                // The row keeps its views. A new one per move would leave
                // every earlier one for the next move to rebind.
                foreach (var kept in views)
                    if (ctx.client.HasWritableValue(NeoValueOwnership.Session, kept.target))
                        SetRowViews(ctx, RowCacheRowKey(NeoValueOwnership.Session, kept.target), kept.views);
                foreach (var pair in remapped)
                    if (plan.Resolve(NeoValueOwnership.Session, pair.Value) is { } retainedRow)
                        RefreshCachedRowAfterWrite(retainedRow, ctx, NeoValueOwnership.Session);
            });
        }

        /// <summary>
        /// A collection slot let go of its row: aliases of the row keep its
        /// contents as a released row of their own (P127 §8.1).
        /// </summary>
        internal static void RetainCollectionAliases(
            NeoWritePlan plan,
            Context ctx,
            NeoValueOwnership ownership,
            string valueId,
            JsonMember member)
        {
            if (member is ListMember or DictionaryMember)
                RetainOwnedAliases(plan, ctx, ownership, valueId, member, null);
        }

        // Replacement must retire the old rows, including explicit Reference<T>
        // targets. Move evaluator aliases to a Session copy, reclaimed unless it escapes.
        internal static void RetainClassAliases(
            NeoWritePlan plan,
            Context ctx,
            NeoValueOwnership ownership,
            string valueId,
            JsonMember? member,
            HashSet<string>? retained = null)
        {
            // An object slot's class value is retained as a class slot's is (P127 §1.2).
            if (member is ClassMember or ObjectMember
                && plan.Resolve(ownership, valueId) is ObjectMemberValue { HasPayload: true, valueType: null } row
                && (member is ClassMember || !string.IsNullOrEmpty(row.classId)))
                RetainOwnedAliases(plan, ctx, ownership, valueId, member, retained);
        }

        private static void RetainOwnedAliases(
            NeoWritePlan plan, Context ctx, NeoValueOwnership ownership, string valueId,
            JsonMember member, HashSet<string>? retained, MemberValue? replacement = null, HashSet<string>? removed = null)
        {
            if (plan.Resolve(ownership, valueId) is null || !HasClassAliases(ctx, ownership, valueId))
                return;
            var remapped = new Dictionary<(NeoValueOwnership scope, string id), string>();
            string rootId = ctx.client.StageClassRetention(plan, ownership, valueId, member, remapped, removed);
            // Another slot still holds the row, so its aliases keep it.
            if (rootId == valueId)
                return;
            // What the replacement still holds keeps its aliases too.
            if (replacement is not null)
                ctx.client.ExceptOwned(plan, ownership, replacement, member, remapped);
            foreach (var pair in remapped)
            {
                if (pair.Key.scope == ownership)
                    retained?.Add(pair.Key.id);
                plan.HeldBy?.BindRemoved(pair.Key.scope, pair.Key.id, ctx);
                ctx.client.Random.PreserveInstanceOnMove(plan, pair.Key.scope, pair.Key.id, NeoValueOwnership.Session, pair.Value);
            }
            if (member is ListMember or DictionaryMember)
                plan.HeldBy?.NoteLetGoCollection(rootId);
            // The marks live on the retained row, which only a commit stores.
            plan.AfterCommit(() =>
            {
                if (member is ListMember or DictionaryMember)
                    ctx.client.RegisterRetainedRootContract(rootId, member);
                ctx.client.MarkReleasedRoot(rootId);
            });
            void Retarget()
            {
                ctx.allocationTracker.RegisterSessionRoot(ctx.client, rootId);
                var aliases = new List<object>();
                NeoScriptObject? escapedAlias = null;
                foreach (var pair in remapped)
                {
                    RetargetCachedRowAfterShadow(ctx, null, pair.Key.scope, pair.Key.id,
                        NeoValueOwnership.Session, pair.Value, aliases, plan);
                    if (escapedAlias is null)
                        foreach (object alias in aliases)
                            if (ExternallyHeldAlias(alias, out var escaped))
                            {
                                escapedAlias = escaped;
                                break;
                            }
                    if (plan.Resolve(NeoValueOwnership.Session, pair.Value) is { } row)
                        RefreshCachedRowAfterWrite(row, ctx, NeoValueOwnership.Session);
                }
                if (escapedAlias is not null)
                    ctx.allocationTracker.MarkEscaped(escapedAlias, ctx);
            }
            // Held collection writes are already visible to this invocation.
            // Its aliases and allocation tracker must follow the same boundary.
            if (plan.HeldBy is { } batch)
                batch.AfterCommit(Retarget);
            else
                plan.AfterCommit(Retarget);
        }

        /// <summary>
        /// Retargets the cached CLR aliases of <paramref name="movedRowIds"/>,
        /// which were atomically moved from one writable store to another.
        /// Row ids remain stable during a Session-to-Save promotion; only
        /// provenance changes.
        /// </summary>
        internal static void RetargetCachedRowsAfterMove(
            Context ctx,
            NeoValueOwnership sourceOwnership,
            NeoValueOwnership targetOwnership,
            IEnumerable<string> movedRowIds)
        {
            if (sourceOwnership == targetOwnership)
                return;
            ctx.client.NoteMovedBy(movedRowIds, ctx);
            List<object>? aliases = null;
            foreach (string rowId in movedRowIds)
            {
                if (!MayCacheRow(ctx, sourceOwnership, rowId)
                    || ctx.client.HasWritableValue(sourceOwnership, rowId)
                    || !ctx.client.HasWritableValue(targetOwnership, rowId))
                    continue;
                aliases ??= new List<object>();
                aliases.Clear();
                ctx.allocationTracker.IndexPlacement(ctx, rowId);
                ctx.rowAliases.GetInto(sourceOwnership, rowId, aliases);
                foreach (object alias in aliases)
                {
                    if (ctx.TryRowReference(alias, out var row) && row.ownership == sourceOwnership)
                    {
                        SetRowReference(ctx, alias, new RowReference(rowId, targetOwnership, row.classId, row.member));
                        if (alias is NeoObjectRecord record)
                            record.Rebind(rowId, targetOwnership);
                    }
                }
                RetargetCachedRow(
                    ctx,
                    sourceOwnership,
                    rowId,
                    targetOwnership,
                    rowId);
            }
        }

        /// <summary>
        /// Retargets cached CLR aliases when retention or a shadow import
        /// moves their instance to another row. Locals keep naming that
        /// instance after its original slot is replaced.
        /// </summary>
        /// <param name="assigned">The value the write assigned.</param>
        /// <returns>The detached object that now names the leaf, or null.</returns>
        internal static NeoScriptObject? RetargetCachedRowAfterShadow(
            Context ctx,
            object? assigned,
            NeoValueOwnership sourceOwnership,
            string sourceId,
            NeoValueOwnership targetOwnership,
            string targetId,
            List<object>? aliasScratch = null,
            NeoWritePlan? retainedBy = null)
        {
            NeoScriptObject? moved = assigned switch
            {
                NeoScriptObject detached => detached,
                NeoGeneratedClassValue { PendingValue: NeoScriptObject pending } => pending,
                NeoObjectRecord record => record.attachedObject,
                _ => null,
            };
            // Only the object whose own row moved follows it; an owned one keeps its id.
            if (moved is not null && SameId(moved.attachedId, sourceId))
                moved.attachedId = targetId;
            else
                moved = null;
            List<object> aliases = aliasScratch ?? new List<object>();
            aliases.Clear();
            ctx.allocationTracker.IndexPlacement(ctx, sourceId);
            ctx.rowAliases.GetInto(sourceOwnership, sourceId, aliases);
            foreach (object alias in aliases)
            {
                if (!ctx.TryRowReference(alias, out var row)
                    || row.ownership != sourceOwnership || row.valueId != sourceId)
                    continue;
                SetRowReference(ctx, alias, new RowReference(targetId, targetOwnership, row.classId,
                    retainedBy is null ? row.member : RetainedMember(retainedBy, targetId, row.member)));
                // A record names its row by id, which a shadow changes.
                if (alias is NeoObjectRecord record && record.valueId == sourceId)
                    record.Rebind(targetId, targetOwnership);
                if (alias is NeoScriptObject detached && detached.attachedId == sourceId)
                    detached.attachedId = targetId;
            }
            RetargetCachedRow(ctx, sourceOwnership, sourceId, targetOwnership, targetId);
            return moved;
        }

        /// <summary>
        /// The member an alias of retained row <paramref name="id"/> reads it
        /// through. The slot that let it go may have typed it by a param,
        /// which nothing binds once another slot takes the row.
        /// </summary>
        private static JsonMember? RetainedMember(NeoWritePlan plan, string id, JsonMember? member) =>
            member is ListMember or DictionaryMember
                && plan.Resolve(NeoValueOwnership.Session, id)?.typeSource is { ValueId: null, Type: { } type }
                && !(member is ListMember list && plan.Client.IsUnorderedList(list))
                    ? NeoTypeBindingViews.View(type) : member;

        private static void RetargetCachedRow(
            Context ctx,
            NeoValueOwnership sourceOwnership,
            string sourceId,
            NeoValueOwnership targetOwnership,
            string targetId)
        {
            ctx.client.MoveCalledCollection(sourceOwnership, sourceId, targetOwnership, targetId);
            RowKey sourceRowKey = RowCacheRowKey(sourceOwnership, sourceId);
            if (!ctx.rowUnwrapCache.TryGetValue(
                    sourceRowKey,
                    out RowViews sourceKeys))
            {
                return;
            }
            UnwrapMemo.Forget(ctx, sourceId);
            if (!SameId(sourceId, targetId))
                UnwrapMemo.Forget(ctx, targetId);
            // Locals of the moving graph keep the canonical unwrap.
            SetRowViews(ctx, RowCacheRowKey(targetOwnership, targetId), sourceKeys);
            ctx.rowUnwrapCache.Remove(sourceRowKey);
        }

        private static void SetRowViews(Context ctx, RowKey row, in RowViews views)
        {
            ctx.rowUnwrapCache.TryGetValue(row, out var kept);
            for (int i = 0; i < views.Count; i++)
                kept.Set(views[i]);
            ctx.client.MarkScriptViews(row.rowId);
            ctx.rowUnwrapCache[row] = kept;
        }

        internal static void EvictCachedRows(
            Context ctx,
            NeoValueOwnership ownership,
            IEnumerable<string> rowIds)
        {
            foreach (string rowId in rowIds)
                EvictCachedRow(ctx, ownership, rowId);
        }

        /// <summary>
        /// Whether a write to the row may need <see cref="RefreshCachedRowAfterWrite"/>
        /// or <see cref="EvictCachedRow"/>: the context unwrapped it, or an
        /// alias may name it. An alias index no write built yet may hold any.
        /// </summary>
        internal static bool MayCacheRow(Context ctx, NeoValueOwnership ownership, string rowId)
        {
            RowKey key = RowCacheRowKey(ownership, rowId);
            return ctx.rowUnwrapCache.ContainsKey(key)
                || ctx.BuiltRowAliases is not { } aliases
                || aliases.Contains(key);
        }

        internal static void EvictCachedRow(Context ctx, NeoValueOwnership ownership, string rowId) =>
            EvictCachedRow(ctx, RowCacheRowKey(ownership, rowId));

        internal static bool HasScriptView(Context ctx, string rowId)
        {
            int hash = rowId.GetHashCode();
            bool HasView(RowKey key) => ctx.rowUnwrapCache.ContainsKey(key) || ctx.BuiltRowAliases?.Contains(key) == true;
            return HasView(new RowKey(NeoValueOwnership.Save, rowId, hash))
                || HasView(new RowKey(NeoValueOwnership.Session, rowId, hash))
                || HasView(new RowKey(NeoValueOwnership.User, rowId, hash));
        }

        internal static void EvictAllStores(Context ctx, string rowId)
        {
            int hash = rowId.GetHashCode();
            EvictCachedRow(ctx, new RowKey(NeoValueOwnership.Save, rowId, hash));
            EvictCachedRow(ctx, new RowKey(NeoValueOwnership.Session, rowId, hash));
            EvictCachedRow(ctx, new RowKey(NeoValueOwnership.User, rowId, hash));
        }

        private static void EvictCachedRow(Context ctx, RowKey rowKey)
        {
            if (ctx.rowUnwrapCache.Remove(rowKey))
                UnwrapMemo.Forget(ctx, rowKey.rowId);
            ctx.rowAliases.Evict(ctx, rowKey);
        }

        private static string OwnershipName(NeoValueOwnership ownership) => ownership switch
        {
            NeoValueOwnership.Asset => "Asset",
            NeoValueOwnership.Save => "Save",
            NeoValueOwnership.Session => "Session",
            _ => ownership.ToString(),
        };

        private static RowKey RowCacheRowKey(
            NeoValueOwnership ownership,
            string rowId) =>
            new RowKey(ownership, rowId);

        /// <summary>A stored string row's read value. The member's text variables read the instance that holds the row.</summary>
        internal static string? ResolveStringValue(
            StringMemberValue value,
            StringMember member,
            Context ctx,
            NeoValueOwnership ownership)
        {
            if (value.value == null)
                return null;
            if (!NeoMemberString.IsLocalized(member, value))
            {
                if (!NeoMemberString.FillsPlain(member, value))
                    return value.value;
                return ResolveStringVariables(value, member, ctx, ownership);
            }
            if (member.textVariables == null)
                return ctx.client.ReadLocalization().ResolveTextTemplate(value.value);
            return ResolveStringVariables(value, member, ctx, ownership);
        }

        // Out of line, so a read through a member without variables keeps
        // nothing live across a call.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string ResolveStringVariables(
            StringMemberValue value,
            StringMember member,
            Context ctx,
            NeoValueOwnership ownership)
        {
            NeoClient client = ctx.client;
            // The instance a field read named, taken before a variable
            // reads another field's text.
            if (client.textReceiverArmed)
            {
                client.textReceiverArmed = false;
                return NeoTextInterpolator.InterpolateMember(
                    client, value.value!, member, value, NeoTextOwner.OfReceiver(client.textReceiver!, client.textReceiverThis, ownership, ctx));
            }
            return NeoTextInterpolator.InterpolateMember(client, value.value!, member, value, NeoTextOwner.OfRow(value, ownership, ctx));
        }

        // Only the current row view carries the store's validation guarantee.
        // A retained alias, converted sequence or host collection still needs
        // normal conversion and validation at the call boundary.
        internal static bool MatchesStoredCollection(object? value, TypeInfo type, Context ctx)
        {
            if (value is not (object?[] or NeoObjectRecord { HasLocalFields: false })
                || FindRowReference(value, ctx) is not { } row
                || ctx.client.PendingScriptWrites?.Touches(row.valueId, row.node) == true
                || !row.IsCurrentCollection(ctx.client)
                || !ctx.rowUnwrapCache.TryGetValue(RowCacheRowKey(row.ownership, row.valueId), out var views))
                return false;
            for (int i = 0; i < views.Count; i++)
                if (ReferenceEquals(views[i].value, value))
                    return row.HeldType(ctx.client) is { } held && NeoClient.TypeInfoMatches(held, type);
            return false;
        }

        // Always a new array, even when empty: an unwrapped List is keyed by
        // reference, and a shared empty array would alias every empty row.
        private static object?[] ToObjectArray(IReadOnlyList<string> arr)
        {
            var result = new object?[arr.Count];
            if (arr is NeoClient.Membership membership)
                membership.CopyTo(result);
            else if (arr is ICollection source)
                source.CopyTo(result, 0);
            else
                for (int i = 0; i < arr.Count; i++)
                    result[i] = arr[i];
            return result;
        }

        internal static NeoScriptObject? PlacementLocal(object? value) => value is NeoObjectRecord r ? r.attachedObject : value as NeoScriptObject;

        // Stored fields are already a string-to-id dictionary. Share it for
        // reads and build a private object map only for mutation or enumeration.
        internal static NeoResolvedNSFunction? TryBoundReceiver(object? receiver, Context ctx, CallSiteTarget site)
        {
            if (receiver is not NeoObjectRecord { reference: { } row } record || !ReferenceEquals(record.referenceIndex, ctx.rowReverseIndex))
                return null;
            for (CallSiteTarget? target = site; target != null; target = target.next)
                if (target.receiverClassId == null || SameId(row.classId, target.receiverClassId))
                    return target.function;
            return null;
        }

        internal static bool MatchesCallReceiver(object? receiver, Context ctx, string? id) =>
            receiver is NeoObjectRecord { reference: { } row } record && ReferenceEquals(record.referenceIndex, ctx.rowReverseIndex)
                && IsSettled(receiver, ctx) && (id == null || row.classId == id);

        // A flat query result holds only rows already owned by the shared
        // client cache. Its backing array has no link to the evaluation frame.
        internal static bool IsSharedRowList(object? value, Context ctx)
        {
            if (value is not object?[] rows)
                return false;
            foreach (var row in rows)
                if (row is not NeoObjectRecord { reference: not null, HasLocalFields: false, attachedObject: null, detachedTo: null } record ||
                    !ReferenceEquals(record.referenceIndex, ctx.rowReverseIndex))
                    return false;
            return true;
        }

        private sealed class NeoObjectRecord
            : IDictionary<string, object?>, IReadOnlyDictionary<string, object?>, IDictionary, INeoValueReference
        {
            public string? valueId
            {
                get; private set;
            }
            public NeoValueOwnership valueOwnership
            {
                get; private set;
            }

            /// <summary>The detached object that attached to this record's row, if one did.</summary>
            internal NeoScriptObject? attachedObject;

            /// <summary>The local dictionary this view follows once its field took another one.</summary>
            internal object? detachedTo;
            internal ObjectMemberValue Source
            {
                get; private set;
            }
            private Dictionary<string, object?>? copy;
            internal bool HasLocalFields => copy != null;
            internal RuntimeSetReferences? setReferences;

            /// <summary>Names the leaf a shadow moved this record's row onto, as does the object that attached to it.</summary>
            internal void Rebind(string id, NeoValueOwnership ownership)
            {
                if (valueId is string previousId)
                    setReferences?.Retarget(previousId, id);
                valueId = id;
                valueOwnership = ownership;
                if (attachedObject is not null)
                    attachedObject.attachedId = id;
            }

            /// <summary>
            /// This record's entry in <see cref="referenceIndex"/>, so a read
            /// finds its row without the weak-table lookup.
            /// </summary>
            internal RowReference? reference;
            internal RowReferences? referenceIndex;

            private struct ChildSlot
            {
                internal MergedSchemaEntry entry;
                internal string id;
                internal NeoValueNode? node;
                // The virtual-children epoch an absent member's child id was
                // resolved at; -1 for an id the member stores.
                internal long virtualEpoch;
            }

            // A virtual field can remember its id from the parent link even
            // before it has a node. ResolveValueId still checks the current
            // overlay on every read. Explicit fields need a live node.
            [ThreadStatic] private static Stack<ChildSlot[]>? spareChildren;
            private ChildSlot[]? children;

            internal void ReleaseChildren()
            {
                if (children is { Length: 4 } slots && (spareChildren ??= new()).Count < 128)
                {
                    Array.Clear(slots, 0, slots.Length);
                    spareChildren.Push(slots);
                }
                children = null;
                childCount = 0;
            }
            private int childCount;

            /// <summary>
            /// Explicit links survive until the record changes. An omitted
            /// field also depends on the expansion that supplied its default.
            /// </summary>
            internal bool TryCachedSlot(MergedSchemaEntry entry, NeoClient? client, NeoValueNode? parent, out int index, out bool isDefault)
            {
                for (int i = 0; i < childCount; i++)
                {
                    ref var child = ref children![i];
                    if (!ReferenceEquals(child.entry, entry))
                        continue;
                    isDefault = child.virtualEpoch >= 0;
                    index = i;
                    return !isDefault || client != null && child.node is not { live: false } && child.virtualEpoch == client.VirtualChildrenStamp(parent);
                }
                index = -1;
                isDefault = false;
                return false;
            }

            internal string StoredId(int slot) => children![slot].id;

            internal NeoValueNode? StoredNode(int slot) => children![slot].node;

            /// <summary><see cref="RememberChildNode"/> for the slot <see cref="TryCachedSlot"/> found.</summary>
            internal void RememberStoredNode(int slot, NeoValueNode? node)
            {
                if (node is { live: true } && !ReferenceEquals(children![slot].node, node))
                    children[slot].node = node;
            }

            public NeoObjectRecord(ObjectMemberValue row, NeoValueOwnership ownership)
            {
                valueId = row.id;
                valueOwnership = ownership;
                Source = row;
            }

            internal void Refresh(ObjectMemberValue source)
            {
                Source = source;
                childCount = 0;
                // Existing Keys and Values views must continue to follow the record.
                if (copy != null)
                    CopyFields(copy);
            }

            private void CopyFields(Dictionary<string, object?> target)
            {
                target.Clear();
                foreach (var pair in Source.value!)
                    target.Add(pair.Key, pair.Value);
            }

            private Dictionary<string, object?> Map
            {
                get
                {
                    if (copy == null)
                    {
                        var map = new Dictionary<string, object?>(Count);
                        CopyFields(map);
                        copy = map;
                    }
                    return copy;
                }
            }

            private Dictionary<string, object?> Mutable
            {
                get
                {
                    childCount = 0;
                    return Map;
                }
            }

            public bool TryGetValue(string key, out object? value)
            {
                if (copy != null)
                    return copy.TryGetValue(key, out value);
                value = Source.StoredFieldId(key);
                return value != null || Source.HasField(key);
            }

            public bool ContainsKey(string key) => copy?.ContainsKey(key) ?? Source.HasField(key);
            public int Count => copy?.Count ?? Source.value!.Count;
            public object? this[string key]
            {
                get => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);
                set => Mutable[key] = value;
            }

            public void Add(string key, object? value) => Mutable.Add(key, value);
            public bool Remove(string key) => Mutable.Remove(key);
            public void Clear() => Mutable.Clear();
            public bool IsReadOnly => false;
            public ICollection<string> Keys => Map.Keys;
            public ICollection<object?> Values => Map.Values;
            IEnumerable<string> IReadOnlyDictionary<string, object?>.Keys => Keys;
            IEnumerable<object?> IReadOnlyDictionary<string, object?>.Values => Values;
            public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => Map.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            void ICollection<KeyValuePair<string, object?>>.Add(KeyValuePair<string, object?> item) => Add(item.Key, item.Value);
            bool ICollection<KeyValuePair<string, object?>>.Remove(KeyValuePair<string, object?> item) =>
                ((ICollection<KeyValuePair<string, object?>>)Mutable).Remove(item);
            bool ICollection<KeyValuePair<string, object?>>.Contains(KeyValuePair<string, object?> item) =>
                ((ICollection<KeyValuePair<string, object?>>)Map).Contains(item);
            void ICollection<KeyValuePair<string, object?>>.CopyTo(KeyValuePair<string, object?>[] array, int index) =>
                ((ICollection<KeyValuePair<string, object?>>)Map).CopyTo(array, index);
            bool IDictionary.IsFixedSize => false;
            bool ICollection.IsSynchronized => false;
            object ICollection.SyncRoot => this;
            ICollection IDictionary.Keys => Map.Keys;
            ICollection IDictionary.Values => Map.Values;
            void ICollection.CopyTo(Array array, int index) => ((ICollection)Map).CopyTo(array, index);
            IDictionaryEnumerator IDictionary.GetEnumerator() => ((IDictionary)Map).GetEnumerator();
            bool IDictionary.Contains(object key) => key is string text && ContainsKey(text);
            object? IDictionary.this[object key]
            {
                get => key is string text && TryGetValue(text, out var value) ? value : null;
                set => this[(string)key] = value;
            }
            void IDictionary.Add(object key, object? value) => Add((string)key, value);
            void IDictionary.Remove(object key)
            {
                if (key is string text)
                    Remove(text);
            }

            internal NeoValueNode? ChildNode(MergedSchemaEntry entry, object? id)
            {
                for (int i = 0; i < childCount; i++)
                {
                    ref ChildSlot slot = ref children![i];
                    if (ReferenceEquals(slot.entry, entry))
                        return ReferenceEquals(slot.id, id) ? slot.node : null;
                }
                return null;
            }

            /// <param name="virtualEpoch">For an absent member's virtual child, the epoch it was resolved at.</param>
            internal void RememberChildNode(MergedSchemaEntry entry, object? id, NeoValueNode? node, long virtualEpoch = -1)
            {
                if (id is not string childId || node is { live: false } || node == null && virtualEpoch < 0)
                    return;
                for (int i = 0; i < childCount; i++)
                {
                    ref ChildSlot slot = ref children![i];
                    if (!ReferenceEquals(slot.entry, entry))
                        continue;
                    // A repeat read finds its own slot unchanged.
                    if (!ReferenceEquals(slot.node, node) || !ReferenceEquals(slot.id, childId))
                    {
                        slot.id = childId;
                        slot.node = node;
                    }
                    slot.virtualEpoch = virtualEpoch;
                    return;
                }
                children ??= spareChildren is { Count: > 0 } ? spareChildren.Pop() : new ChildSlot[4];
                if (childCount == children.Length)
                    Array.Resize(ref children, childCount * 2);
                children[childCount++] = new ChildSlot { entry = entry, id = childId, node = node, virtualEpoch = virtualEpoch };
            }

        }

        private static bool IsPrimitiveArray(Newtonsoft.Json.Linq.JArray entries)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Type is Newtonsoft.Json.Linq.JTokenType.Array or Newtonsoft.Json.Linq.JTokenType.Object)
                    return false;
            }
            return true;
        }

        private static object?[] CopyEntries(object?[] template)
        {
            var copy = new object?[template.Length];
            for (int i = 0; i < template.Length; i++)
                copy[i] = template[i];
            return copy;
        }

        private static object? UnwrapJToken(Newtonsoft.Json.Linq.JToken? token)
        {
            if (token is null)
                return null;
            switch (token.Type)
            {
                case Newtonsoft.Json.Linq.JTokenType.Null:
                case Newtonsoft.Json.Linq.JTokenType.Undefined:
                    return null;
                case Newtonsoft.Json.Linq.JTokenType.Boolean:
                    return token.Value<bool>();
                case Newtonsoft.Json.Linq.JTokenType.Integer:
                    return token.Value<double>();
                case Newtonsoft.Json.Linq.JTokenType.Float:
                    return token.Value<double>();
                case Newtonsoft.Json.Linq.JTokenType.String:
                    return token.Value<string>();
                case Newtonsoft.Json.Linq.JTokenType.Array:
                    {
                        var arr = (Newtonsoft.Json.Linq.JArray)token;
                        var result = new object?[arr.Count];
                        for (int i = 0; i < arr.Count; i++)
                            result[i] = UnwrapJToken(arr[i]);
                        return result;
                    }
                case Newtonsoft.Json.Linq.JTokenType.Object:
                    {
                        var obj = (Newtonsoft.Json.Linq.JObject)token;
                        var result = new Dictionary<string, object?>();
                        foreach (var kvp in obj)
                            result[kvp.Key] = UnwrapJToken(kvp.Value);
                        return result;
                    }
                default:
                    return token.ToString();
            }
        }

        // A return, not an out parameter: Mono write-barriers every
        // reference stored through a byref. Records are the common receiver,
        // and a sealed class test is one compare.
        private static IDictionary<string, object?>? AsObjectRecord(object? value) =>
            value as NeoObjectRecord ?? value as IDictionary<string, object?>;

        // NeoScript numbers are doubles, so that test inlines into the caller.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryAsDouble(object? value, out double result)
        {
            if (value is double d)
            {
                result = d;
                return true;
            }
            return TryAsOtherDouble(value, out result);
        }

        private static bool TryAsOtherDouble(object? value, out double result)
        {
            // Objects, arrays and strings, the common non-numbers, need one test.
            if (value is not ValueType)
            {
                result = 0;
                return false;
            }
            switch (value)
            {
                case float f:
                    result = f;
                    return true;
                case int i:
                    result = i;
                    return true;
                case long l:
                    result = l;
                    return true;
                case short sh:
                    result = sh;
                    return true;
                case decimal dec:
                    result = (double)dec;
                    return true;
                default:
                    result = 0;
                    return false;
            }
        }

        private static bool TryReadVectorComponent(
            object? value,
            string key,
            out double component)
        {
            component = 0;
            if (value is Vector2 vector2 && value is not Vector3)
            {
                if (key == "x")
                {
                    component = vector2.x;
                    return true;
                }
                if (key == "y")
                {
                    component = vector2.y;
                    return true;
                }
                return false;
            }
            if (value is Vector2Int vector2Int && value is not Vector3Int)
            {
                if (key == "x")
                {
                    component = vector2Int.x;
                    return true;
                }
                if (key == "y")
                {
                    component = vector2Int.y;
                    return true;
                }
                return false;
            }
            if (value is Vector3 vector3)
            {
                if (key == "x")
                {
                    component = vector3.x;
                    return true;
                }
                if (key == "y")
                {
                    component = vector3.y;
                    return true;
                }
                if (key == "z")
                {
                    component = vector3.z;
                    return true;
                }
                return false;
            }
            if (value is Vector3Int vector3Int)
            {
                if (key == "x")
                {
                    component = vector3Int.x;
                    return true;
                }
                if (key == "y")
                {
                    component = vector3Int.y;
                    return true;
                }
                if (key == "z")
                {
                    component = vector3Int.z;
                    return true;
                }
                return false;
            }
            if (value is NeoVector2Value v2)
            {
                if (key == "x")
                {
                    component = v2.x;
                    return true;
                }
                if (key == "y")
                {
                    component = v2.y;
                    return true;
                }
                if (value is NeoVector3Value v3 && key == "z")
                {
                    component = v3.z;
                    return true;
                }
                return false;
            }
            if (value is IDictionary<string, object?> dict)
            {
                bool isVector2 = IsVector2Value(dict, requireIntegers: false);
                bool isVector3 = IsVector3Value(dict, requireIntegers: false);
                if (!isVector2 && !isVector3)
                    return false;
                if (key == "z" && !isVector3)
                    return false;
                if (key != "x" && key != "y" && key != "z")
                    return false;
                if (!dict.TryGetValue(key, out var raw))
                    return false;
                if (!TryAsDouble(raw, out double numeric))
                    return false;
                component = numeric;
                return true;
            }
            return false;
        }

        /// <summary>
        /// P42 §3 / §1.1. Reads one colour channel — <c>r</c>, <c>g</c>,
        /// <c>b</c>, or <c>a</c> — off whatever CLR shape a Color receiver
        /// arrived as. The sibling of <see cref="TryReadVectorComponent"/>,
        /// and deliberately separate from it: a colour is four channels in
        /// <c>[0, 1]</c>, not a four-component vector, and merging the two
        /// would make <c>Position.a</c> and <c>Tint.z</c> silently readable.
        /// </summary>
        private static bool TryReadColorComponent(
            object? value,
            string key,
            out float component)
        {
            component = 0;
            if (key != "r" && key != "g" && key != "b" && key != "a")
            {
                return false;
            }
            if (value is Color color)
            {
                component = ReadColorChannel(color, key);
                return true;
            }
            if (value is NeoReadOnlyColor wrapper)
            {
                component = ReadColorChannel(wrapper.Value, key);
                return true;
            }
            if (value is NeoColorValue colorValue)
            {
                component = key switch
                {
                    "r" => colorValue.r,
                    "g" => colorValue.g,
                    "b" => colorValue.b,
                    _ => colorValue.a,
                };
                return true;
            }
            if (value is IDictionary<string, object?> dict && IsColorValue(dict))
            {
                if (!dict.TryGetValue(key, out var raw))
                    return false;
                if (!TryAsDouble(raw, out double numeric))
                    return false;
                component = (float)numeric;
                return true;
            }
            return false;
        }

        private static float ReadColorChannel(Color color, string key)
        {
            return key switch
            {
                "r" => color.r,
                "g" => color.g,
                "b" => color.b,
                _ => color.a,
            };
        }

        private static bool IsVector2Value(object? value, bool requireIntegers)
        {
            if (value is Vector2 vector2 && value is not Vector3)
            {
                return !requireIntegers || (IsInteger(vector2.x) && IsInteger(vector2.y));
            }
            if (value is Vector2Int && value is not Vector3Int)
                return true;
            if (value is NeoReadOnlyVector2 wrapper)
            {
                Vector2 vector = wrapper.Value;
                return !requireIntegers || (IsInteger(vector.x) && IsInteger(vector.y));
            }
            if (value is NeoReadOnlyVector2Int)
                return true;
            if (value is NeoVector2Value v2 && value is not NeoVector3Value)
            {
                return !requireIntegers || (IsInteger(v2.x) && IsInteger(v2.y));
            }
            if (value is not RuntimeDictionary && value is IDictionary<string, object?> dict && dict.Count == 2)
            {
                return TryAsDouble(dict.TryGetValue("x", out var x) ? x : null, out double xv)
                    && TryAsDouble(dict.TryGetValue("y", out var y) ? y : null, out double yv)
                    && (!requireIntegers || (IsInteger(xv) && IsInteger(yv)));
            }
            return false;
        }

        private static bool IsVector3Value(object? value, bool requireIntegers)
        {
            if (value is Vector3 vector3)
            {
                return !requireIntegers ||
                    (IsInteger(vector3.x) && IsInteger(vector3.y) && IsInteger(vector3.z));
            }
            if (value is Vector3Int)
                return true;
            if (value is NeoReadOnlyVector3 wrapper)
            {
                Vector3 vector = wrapper.Value;
                return !requireIntegers ||
                    (IsInteger(vector.x) && IsInteger(vector.y) && IsInteger(vector.z));
            }
            if (value is NeoReadOnlyVector3Int)
                return true;
            if (value is NeoVector3Value v3)
            {
                return !requireIntegers ||
                    (IsInteger(v3.x) && IsInteger(v3.y) && IsInteger(v3.z));
            }
            if (value is not RuntimeDictionary && value is IDictionary<string, object?> dict && dict.Count == 3)
            {
                return TryAsDouble(dict.TryGetValue("x", out var x) ? x : null, out double xv)
                    && TryAsDouble(dict.TryGetValue("y", out var y) ? y : null, out double yv)
                    && TryAsDouble(dict.TryGetValue("z", out var z) ? z : null, out double zv)
                    && (!requireIntegers || (IsInteger(xv) && IsInteger(yv) && IsInteger(zv)));
            }
            return false;
        }

        private static bool IsColorValue(object? value)
        {
            if (value is Color)
                return true;
            if (value is NeoReadOnlyColor)
                return true;
            if (value is NeoColorValue)
                return true;
            if (value is not RuntimeDictionary && value is IDictionary<string, object?> dict && dict.Count == 4)
            {
                return TryAsDouble(dict.TryGetValue("r", out var r) ? r : null, out double rv)
                    && TryAsDouble(dict.TryGetValue("g", out var g) ? g : null, out double gv)
                    && TryAsDouble(dict.TryGetValue("b", out var b) ? b : null, out double bv)
                    && TryAsDouble(dict.TryGetValue("a", out var a) ? a : null, out double av)
                    && IsColorComponent(rv)
                    && IsColorComponent(gv)
                    && IsColorComponent(bv)
                    && IsColorComponent(av);
            }
            return false;
        }

        private static bool IsColorComponent(double value)
        {
            return value >= 0 && value <= 1;
        }

        private static bool IsInteger(double value)
        {
            return NeoNumbers.IsWhole(value);
        }

        private static string ReceiverTypeName(object? receiver)
        {
            if (receiver is null)
                return "null";
            if (receiver is string)
                return "string";
            if (receiver is bool)
                return "boolean";
            if (TryAsDouble(receiver, out _))
                return "number";
            if (receiver is object?[])
                return "array";
            if (receiver is IDictionary<string, object?>)
                return "object";
            return NeoDiagnostic.NameOf(receiver);
        }

        // ---------------------------------------------------------------
        // Reference-equality lookups against the project's value rows.
        // Mirrors the TS-side reliance on `ctx.vm.values.find(r => r.value === value)`.
        // ---------------------------------------------------------------

        /// <param name="row">The row <paramref name="value"/> was unwrapped from, when the caller just read it.</param>
        internal static string? FindRowClassIdByReference(object? value, Context ctx, MemberValue? row = null)
        {
            // A record or an object in slots is no layer view, and is one compare to rule out.
            if (value is not (NeoObjectRecord or NeoScriptObject)
                && value is NeoWorldLayerRuntime.LayerView or NeoGeneratedTileLayerValue or NeoGeneratedObjectLayerValue)
                return ((NeoGeneratedClassValue)value).classId;
            // The row the value came from names its class, as its reverse
            // index entry would.
            if (!string.IsNullOrEmpty(row?.classId))
                return row!.classId;
            if (value is NeoScriptObject { attachedId: null } detached)
                return detached.plan.classId;
            // Prefer the context's exact ownership-qualified reverse index.
            // The same stable id may legitimately exist in Session and Save
            // with different runtime classes; id-only lookup would select the
            // wrong overlay for an unwrapped NeoObjectRecord.
            if (FindRowReference(value, ctx) is { } rowRef)
            {
                return ClassIdOfRowReference(rowRef, ctx, row);
            }
            return FindReferencedClassId(value, ctx);
        }

        /// <summary>
        /// Whether <paramref name="value"/>'s runtime Class is
        /// <paramref name="expectedClassId"/> or extends it: the
        /// <see cref="NeoClient.ClassChainContains"/> test on
        /// <see cref="FindRowClassIdByReference"/>, answered from the class
        /// node a row's reference keeps.
        /// </summary>
        /// <summary>
        /// P113 §5. Whether a row of <paramref name="rowClassId"/> implements
        /// <paramref name="interfaceType"/> with its type arguments. The row's
        /// arguments resolve through its instance environment, and the checked
        /// type's parameters through the frame and the receiver (§4.3).
        /// </summary>
        internal static bool RuntimeClassExtends(object? value, string expectedClassId, Context ctx)
        {
            if (value is not NeoScriptObject { attachedId: null } && FindRowReference(value, ctx) is { } rowRef)
            {
                string? classId = ClassIdOfRowReference(rowRef, ctx);
                if (string.IsNullOrEmpty(classId))
                    return false;
                return classId == expectedClassId || ClassNodeExtends(rowRef, classId!, expectedClassId, ctx);
            }
            string? runtimeClassId = FindRowClassIdByReference(value, ctx);
            return !string.IsNullOrEmpty(runtimeClassId)
                && ctx.client.ClassChainContains(runtimeClassId!, expectedClassId);
        }

        // Its own method so the exception region stays off the caller's frame.
        private static bool ClassNodeExtends(RowReference rowRef, string classId, string expectedClassId, Context ctx)
        {
            try
            {
                return rowRef.ClassNode(ctx.client, classId).Extends(expectedClassId);
            }
            catch (CircularInheritanceError)
            {
                return false;
            }
        }

        /// <param name="row">The row <paramref name="rowRef"/> names, when the caller just read it.</param>
        private static string? ClassIdOfRowReference(RowReference rowRef, Context ctx, MemberValue? row = null)
        {
            {
                if ((row ?? ctx.client.ReadReplayReference(
                        rowRef.valueId,
                        ref rowRef.node,
                        rowRef.ownership)) is not { } indexedRow)
                {
                    // Declaration-default rows are synthetic and
                    // intentionally do not live in the client's persisted
                    // value maps. Preserve the effective Class provenance
                    // captured while unwrapping so a readonly Class default
                    // typed as an abstract base can still dispatch through its
                    // concrete runtime override surface.
                    return rowRef.classId;
                }
                if (!string.IsNullOrEmpty(indexedRow.classId))
                {
                    return indexedRow.classId;
                }
                // A row read through a List or Dictionary member is that
                // collection, never a Class row.
                return rowRef.classId ?? (rowRef.member is not (ListMember or DictionaryMember)
                    && ctx.client.TryInferMemberForValueId(
                        rowRef.valueId,
                        out JsonMember? indexedMember)
                    && indexedMember is ClassMember indexedClassMember
                        ? indexedClassMember.DeclaredClassId
                        : null);
            }
        }

        private static string? FindReferencedClassId(object? value, Context ctx)
        {
            if (value is INeoValueReference valueReference
                && !string.IsNullOrEmpty(valueReference.valueId))
            {
                NeoValueOwnership ownership = value is NeoGeneratedClassValue generated
                    ? generated.ValueOwnership
                    : ResolveOwnershipForValueId(ctx, valueReference.valueId!);
                if (!ctx.client.TryGetValue(
                        ownership,
                        valueReference.valueId!,
                        out MemberValue? referencedRow))
                {
                    return null;
                }
                if (!string.IsNullOrEmpty(referencedRow.classId))
                    return referencedRow.classId;
                if (ctx.client.TryInferMemberForValueId(
                        valueReference.valueId!, out JsonMember? referencedMember)
                    && referencedMember is ClassMember referencedClassMember)
                {
                    return referencedClassMember.DeclaredClassId;
                }
            }
            return null;
        }

        // ---------------------------------------------------------------
        // Project enumeration helpers — wrap the NeoClient's keyed-by-id
        // dicts behind enumerable accessors so the evaluator (and helpers
        // like FindSchemaPlacement) can iterate.
        // ---------------------------------------------------------------

        private static IEnumerable<NeoSchemaClass> EnumerateClasses(NeoClient client)
        {
            foreach (NeoSchemaClass schemaClass in client.classes.Values)
                yield return schemaClass;
        }

        // Both EnumerateAllMembers and EnumerateAllValues need access
        // to the client's underlying maps. NeoClient currently doesn't
        // expose them as IEnumerable, so we'd need a small accessor
        // there. For the first cut, route through the public
        // ProjectData / ProjectSaveData since the evaluator itself
        // doesn't need the full set most of the time — just the
        // FindSchemaPlacement and FindRowClassIdByReference paths.
        //
        // Simplest fix: expose IReadOnlyDictionary-typed views on
        // NeoClient. Done in NeoClient updates below — see
        // `NeoClient.members` / `NeoClient.values` / `NeoClient.classes` /
        // `NeoClient.enums`.

        private static IEnumerable<KeyValuePair<string, JsonMember>> EnumerateAllMembers(NeoClient client)
        {
            foreach (var kvp in client.members)
                yield return kvp;
        }

        private static IEnumerable<KeyValuePair<string, MemberValue>> EnumerateAllValues(NeoClient client)
        {
            // Save-side wins by id (matches NeoClient.TryGetValue).
            var seen = new HashSet<string>();
            foreach (var kvp in client.sessionValues)
            {
                seen.Add(kvp.Key);
                yield return kvp;
            }
            foreach (var kvp in client.saveValues)
            {
                seen.Add(kvp.Key);
                yield return kvp;
            }
            foreach (var kvp in client.values)
            {
                if (seen.Contains(kvp.Key))
                    continue;
                yield return kvp;
            }
        }

        // ---------------------------------------------------------------
        // String formatting for `$"..."` interpolation
        // ---------------------------------------------------------------

        internal static string FormatDebugValue(object? value, TypeInfo type, Context ctx)
        {
            if (value is not null && type.type is MemberKind.Generic or MemberKind.Interface)
            {
                type = CloseContextType(type, ctx);
                if (ctx.client.IsSequenceType(type))
                    return NeoScriptDebug.FormatValue($"<{NeoReferenceTypes.Format(ctx.client, type)} unenumerated>", MemberKind.String);
            }
            if (value is not null && type is InterfaceTypeInfo interfaceType)
                return NeoScriptDebug.FormatValue($"(Interface<{interfaceType.interfaceId}>, Value<{FindRowIdByReference(value, ctx) ?? "<unknown>"}>)", MemberKind.String);
            if (type is LookupTypeInfo { entryTypeInfo: EnumTypeInfo enumType })
                type = enumType;
            if (value is not null && type.type is MemberKind.Class or MemberKind.List or MemberKind.Set or MemberKind.Dictionary or MemberKind.Lookup)
                return NeoScriptDebug.FormatValue(FormatForInterp(value, type, ctx), MemberKind.String);
            if (type.type == MemberKind.Enum && value is object?[] values)
            {
                int count = Math.Min(values.Length, 64);
                ctx.client.TryGetEnum(((EnumTypeInfo)type).enumId, out JsonEnum? schema);
                var text = new System.Text.StringBuilder();
                for (int i = 0; i < count; i++)
                {
                    if (values[i] is not string id)
                        continue;
                    string label = id;
                    if (schema != null && schema.options.TryGetValue(id, out var option))
                        label = ctx.client.ReadLocalization().TryResolveText(option.text, out var localized) ? localized : option.text;
                    if (text.Length != 0)
                        text.Append(", ");
                    text.Append(label, 0, Math.Min(label.Length, Math.Max(0, 4097 - text.Length)));
                    if (text.Length > 4096)
                        break;
                }
                if (values.Length > count && text.Length <= 4096)
                    text.Append("… [truncated]");
                return NeoScriptDebug.FormatValue(text.ToString(), MemberKind.String);
            }
            return NeoScriptDebug.FormatValue(value, type.type);
        }

        private static string FormatForInterp(object? value, TypeInfo sourceType, Context ctx)
        {
            if (value is null)
                return "";
            if (value is NeoBox or NeoTypeValue)
                return ObjectText(value, null, ctx) ?? "";
            if (sourceType is not PrimitiveTypeInfo && sourceType is not EnumTypeInfo)
                sourceType = CloseContextType(sourceType, ctx);
            if (sourceType is InterfaceTypeInfo && ctx.client.IsSequenceType(sourceType))
                return $"<{NeoReferenceTypes.Format(ctx.client, sourceType)} unenumerated>";
            if (sourceType is LookupTypeInfo { entryTypeInfo: EnumTypeInfo enumType })
            {
                sourceType = enumType;
            }
            switch (sourceType.type)
            {
                case MemberKind.Enum:
                    {
                        string enumId = (sourceType as EnumTypeInfo)?.enumId ?? "";
                        var ids = new List<string>();
                        if (value is object?[] arr)
                        {
                            foreach (var e in arr)
                                if (e is string s)
                                    ids.Add(s);
                        }
                        if (!ctx.client.TryGetEnum(enumId, out JsonEnum? jsonEnum))
                        {
                            return string.Join(", ", ids);
                        }
                        var labels = new List<string>(ids.Count);
                        foreach (var id in ids)
                        {
                            if (!jsonEnum.options.TryGetValue(id, out var opt))
                            {
                                labels.Add(id);
                            }
                            else if (ctx.client.ReadLocalization().TryResolveText(opt.text, out var localized))
                            {
                                labels.Add(localized);
                            }
                            else
                            {
                                labels.Add(opt.text);
                            }
                        }
                        return string.Join(", ", labels);
                    }
                case MemberKind.Class:
                    {
                        string classId = (sourceType as ClassTypeInfo)?.classId ?? "";
                        string typeName = ctx.client.TryGetClass(classId, out NeoSchemaClass? ct)
                            ? ct.name
                            : classId;
                        string rowId = FindRowIdByReference(value, ctx) ?? "<unknown>";
                        return $"(Class<{typeName}>, Value<{rowId}>)";
                    }
                case MemberKind.List:
                case MemberKind.Set:
                    {
                        var entryType = (sourceType as CollectionTypeInfo)?.entryTypeInfo;
                        string entryName = entryType is null ? "unknown" : DescribeRuntimeType(entryType, ctx);
                        string rowId = FindRowIdByReference(value, ctx) ?? "<unknown>";
                        return $"({sourceType.type}<{entryName}>, Value<{rowId}>)";
                    }
                case MemberKind.Dictionary:
                    {
                        var entryType = (sourceType as CollectionTypeInfo)?.entryTypeInfo;
                        string entryName = entryType is null ? "unknown" : DescribeRuntimeType(entryType, ctx);
                        string rowId = FindRowIdByReference(value, ctx) ?? "<unknown>";
                        return $"(Dictionary<{entryName}>, Value<{rowId}>)";
                    }
                case MemberKind.Lookup:
                    {
                        var entryType = (sourceType as LookupTypeInfo)?.entryTypeInfo;
                        string entryName = entryType is null ? "unknown" : DescribeRuntimeType(entryType, ctx);
                        string rowId = FindRowIdByReference(value, ctx) ?? "<unknown>";
                        return $"(Set<{entryName}>, Value<{rowId}>)";
                    }
                default:
                    return value.ToString() ?? "";
            }
        }

        private static string DescribeRuntimeType(TypeInfo t, Context ctx)
        {
            switch (t.type)
            {
                case MemberKind.Null:
                    return "null";
                case MemberKind.Bool:
                    return "bool";
                case MemberKind.Int:
                    return "int";
                case MemberKind.Float:
                    return "float";
                case MemberKind.String:
                    return "string";
                case MemberKind.Sprite:
                    return "SpriteInfo";
                case MemberKind.Audio:
                    return "AudioClipInfo";
                case MemberKind.Vector2:
                    return "Vector2";
                case MemberKind.Vector2Int:
                    return "Vector2Int";
                case MemberKind.Vector3:
                    return "Vector3";
                case MemberKind.Vector3Int:
                    return "Vector3Int";
                case MemberKind.Color:
                    return "Color";
                case MemberKind.Class:
                    {
                        string classId = (t as ClassTypeInfo)?.classId ?? "";
                        return ctx.client.TryGetClass(classId, out NeoSchemaClass? ct) ? ct.name : classId;
                    }
                case MemberKind.Enum:
                    {
                        string enumId = (t as EnumTypeInfo)?.enumId ?? "";
                        return ctx.client.TryGetEnum(enumId, out JsonEnum? je) ? je.name : enumId;
                    }
                case MemberKind.List:
                    {
                        var inner = (t as CollectionTypeInfo)?.entryTypeInfo;
                        return inner is null ? "List<unknown>" : $"List<{DescribeRuntimeType(inner, ctx)}>";
                    }
                case MemberKind.Set:
                    {
                        var inner = (t as CollectionTypeInfo)?.entryTypeInfo;
                        return inner is null ? "Set<unknown>" : $"Set<{DescribeRuntimeType(inner, ctx)}>";
                    }
                case MemberKind.Dictionary:
                    {
                        var inner = (t as CollectionTypeInfo)?.entryTypeInfo;
                        return inner is null
                            ? "Dictionary<unknown>"
                            : $"Dictionary<{DescribeRuntimeType(inner, ctx)}>";
                    }
                case MemberKind.Lookup:
                    {
                        var inner = (t as LookupTypeInfo)?.entryTypeInfo;
                        return inner is null ? "Set<unknown>" : $"Set<{DescribeRuntimeType(inner, ctx)}>";
                    }
                default:
                    return "unknown";
            }
        }

        internal static string? FindRowIdByReference(object? value, Context ctx)
        {
            return FindRowReference(value, ctx)?.valueId;
        }

        /// <summary>
        /// The declared entry member of a collection's entries: a List or
        /// Dictionary row's own, or its source's for a Where result.
        /// </summary>
        private static JsonMember? CollectionEntryMember(
            RowReference? collectionRef,
            object? collection,
            Context ctx) =>
            collectionRef is not null
                ? collectionRef.EntryMember(ctx.client)
                : DerivedEntryMember(collection);

        internal static JsonMember? CollectionEntryMember(object? collection, Context ctx) =>
            collection is EnumerableQuery query
                ? CollectionEntryMember(query.Source, ctx)
                : CollectionEntryMember(FindRowReference(collection, ctx), collection, ctx);

        /// <summary>
        /// <paramref name="value"/> as C# reads it. A stored List or
        /// Dictionary, or a query over one, holds its entries as row ids only
        /// the evaluator resolves, so it becomes a copy of its entry values.
        /// </summary>
        private static object? ResolveNestedRuntimeSets(object? value, Context ctx, bool exportDictionaries)
        {
            if (value is object?[] array)
            {
                object?[]? copy = null;
                for (int i = 0; i < array.Length; i++)
                {
                    object? entry = ResolveCollectionValues(array[i], ctx, exportDictionaries);
                    if (ReferenceEquals(entry, array[i]))
                        continue;
                    copy ??= (object?[])array.Clone();
                    copy[i] = entry;
                }
                return copy ?? array;
            }
            if (value is IDictionary<string, object?> dictionary && value is not (NeoObjectRecord or NeoScriptObject))
            {
                // The generated host readers consume CLR snapshots, not evaluator tables.
                Dictionary<string, object?>? copy = value is RuntimeDictionary
                    ? new Dictionary<string, object?>(dictionary.Count, StringComparer.Ordinal) : null;
                foreach (var pair in dictionary)
                {
                    object? entry = ResolveCollectionValues(pair.Value, ctx, exportDictionaries);
                    if (ReferenceEquals(entry, pair.Value) && copy is null)
                        continue;
                    copy ??= new Dictionary<string, object?>(dictionary,
                        dictionary is Dictionary<string, object?> concrete ? concrete.Comparer : StringComparer.Ordinal);
                    copy[pair.Key] = entry;
                }
                return copy ?? dictionary;
            }
            return value;
        }

        internal static object? ResolveHostCollection(object? value, Context ctx) =>
            ResolveCollectionValues(value, ctx, exportDictionaries: true);

        // Storage must retain the runtime dictionary's comparer and row origin.
        // Only a C# boundary exports it as a CLR dictionary snapshot.
        internal static object? ResolveStoredCollection(object? value, Context ctx) =>
            ResolveCollectionValues(value, ctx, exportDictionaries: false);

        private static object? ResolveCollectionValues(object? value, Context ctx, bool exportDictionaries)
        {
            if (exportDictionaries && value is ClrFormatProvider provider)
                return provider.Source;
            if (!exportDictionaries && value is RuntimeDictionary)
                return value;
            // A detached class also implements IDictionary. Looking it up as
            // a stored dictionary would materialize it on the host boundary.
            if (value is NeoScriptObject)
                return value;
            if (exportDictionaries && value is IDictionary<string, object?> dictionary
                && (value is RuntimeDictionary { HasValueKeys: true }
                    || FindRowReference(value, ctx)?.CollectionMember(ctx.client) is DictionaryMember { keyMemberId: not null }))
            {
                // A host projection must keep equal hashes, reference keys, and insertion order.
                var pairs = new List<KeyValuePair<object, object?>>(dictionary.Count);
                var cursor = new CollectionCursor(dictionary, ctx);
                try
                {
                    while (cursor.MoveNextUnresolved())
                        pairs.Add(new KeyValuePair<object, object?>(cursor.Key, ResolveCollectionValues(cursor.ResolveEntry(ctx), ctx, true)));
                }
                catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                finally { cursor.Dispose(); }
                return pairs;
            }
            if (value is RuntimeTuple tuple)
            {
                var elements = new object?[tuple.Count];
                for (int i = 0; i < elements.Length; i++)
                {
                    object? element = RuntimeCollection(ReadNestedCollectionAlias(tuple[i], ctx), ctx);
                    // A local Set stays itself, so the element it is stored as becomes its row.
                    elements[i] = !exportDictionaries && element is RuntimeSet && FindRowReference(element, ctx) is null
                        ? element
                        : ResolveCollectionValues(element, ctx, exportDictionaries);
                }
                return new RuntimeTuple(elements, tuple.TypeInfo);
            }
            if (value is RuntimeSet set)
            {
                var exported = new object?[set.Count];
                int index = 0;
                foreach (object? entry in set)
                    exported[index++] = ResolveCollectionValues(entry, ctx, exportDictionaries);
                return exported;
            }
            if (value is not (object?[] or IDictionary<string, object?>))
                return value;
            RowReference? rowRef = FindRowReference(value, ctx);
            JsonMember? entryMember;
            if (rowRef is not null)
            {
                if (rowRef.CollectionMember(ctx.client) is not (ListMember or DictionaryMember))
                    return value;
                entryMember = rowRef.EntryMember(ctx.client);
            }
            // A class record is never a derived collection.
            else if (value is NeoObjectRecord || (entryMember = DerivedEntryMember(value)) is null)
                return ResolveNestedRuntimeSets(value, ctx, exportDictionaries);
            bool nested = entryMember is null or ListMember or DictionaryMember or TupleMember;
            bool values = rowRef is null && HoldsValues(value);
            NeoValueOwnership? ownership = rowRef?.ownership;
            if (value is object?[] rows)
            {
                var entries = new object?[rows.Length];
                for (int i = 0; i < rows.Length; i++)
                {
                    object? entry = values ? rows[i] : ResolveListEntry(rows, i, rowRef, ownership, ctx, entryMember);
                    entries[i] = nested ? ResolveCollectionValues(entry, ctx, exportDictionaries) : entry;
                }
                return entries;
            }
            // Reading a stored dictionary's row publishes its held writes.
            if (value is NeoObjectRecord && rowRef is not null
                && ctx.client.ReadValue(rowRef.ownership, rowRef.valueId, ref rowRef.node) is { } row)
                value = TrackAndUnwrap(row, ctx, rowRef.ownership, rowRef.member, rowRef.node)!;
            var stored = (IDictionary<string, object?>)value;
            var resolved = new Dictionary<string, object?>(stored.Count,
                stored is Dictionary<string, object?> concrete ? concrete.Comparer : StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> pair in stored)
            {
                object? entry = values ? pair.Value : ResolveValueIfId(pair.Value, ctx, ownership, entryMember);
                resolved.Add(pair.Key, nested ? ResolveCollectionValues(entry, ctx, exportDictionaries) : entry);
            }
            if (!exportDictionaries && rowRef is not null)
                NeoGeneratedTypesSupport.RecordConstructorCollectionOrigin(resolved, rowRef);
            return resolved;
        }

        /// <summary>
        /// <paramref name="args"/> with each collection resolved by
        /// <see cref="ResolveHostCollection"/>: in place when the caller
        /// <paramref name="owned"/> the array, otherwise in a copy it then owns.
        /// </summary>
        internal static object?[] ResolveHostArguments(object?[] args, Context ctx, ref bool owned)
        {
            for (int i = 0; i < args.Length; i++)
            {
                object? resolved = ResolveHostCollection(args[i], ctx);
                if (ReferenceEquals(resolved, args[i]))
                    continue;
                if (!owned)
                {
                    args = (object?[])args.Clone();
                    owned = true;
                }
                args[i] = resolved;
            }
            return args;
        }

        /// <summary>
        /// Records what <paramref name="derived"/> holds: the entry member of
        /// the value ids it re-emits, and whether its entries are values. An
        /// empty array has no entries to resolve and can be a shared instance
        /// (<c>List.ToArray</c> returns one), so it is skipped.
        /// </summary>
        internal static T KeepDerived<T>(T derived, JsonMember? entryMember, bool values) where T : class
        {
            object? tag = values ? HeldValuesOf(entryMember) : entryMember;
            if (tag is not null && derived is not object?[] { Length: 0 })
                DerivedCollections.AddOrUpdate(derived, tag);
            return derived;
        }

        /// <summary>
        /// Gives a normalized <paramref name="copy"/> what
        /// <paramref name="source"/> holds, so a copy of a Where result still
        /// resolves its entries. Strings that re-emit no value ids, like a
        /// C# caller's, are values.
        /// </summary>
        internal static T KeepDerivedOf<T>(object source, T copy, TypeInfo? entryType) where T : class
        {
            JsonMember? entryMember = DerivedEntryMember(source);
            bool values = HoldsValues(source) || entryMember is null && HoldsStringValues(entryType);
            return KeepDerived(copy, entryMember, values);
        }

        private static HeldValues HeldValuesOf(JsonMember? entryMember) =>
            entryMember is null ? HeldValues.WithoutEntryMember : new HeldValues(entryMember);

        /// <summary>The entry member of the value ids <paramref name="collection"/> re-emits.</summary>
        private static JsonMember? DerivedEntryMember(object? collection)
        {
            if (collection is null || !DerivedCollections.TryGetValue(collection, out object? tag))
                return null;
            return tag switch
            {
                JsonMember entryMember => entryMember,
                HeldValues values => values.entryMember,
                _ => null,
            };
        }

        /// <summary>
        /// Whether <paramref name="collection"/> holds values rather than
        /// value ids. An empty array holds nothing to resolve, and what a
        /// local Add puts in is a value.
        /// </summary>
        internal static bool HoldsValues(object? collection) =>
            collection is object?[] { Length: 0 }
            || collection is not null
                && DerivedCollections.TryGetValue(collection, out object? tag)
                && tag is HeldValues;

        /// <summary>Whether entries of <paramref name="entryType"/> are strings that name no row.</summary>
        private static bool HoldsStringValues(TypeInfo? entryType) =>
            entryType?.type is MemberKind.String or MemberKind.Decimal;

        /// <summary>Whether a resolved query result holds a string, which is then a value.</summary>
        private static bool HasString(object?[] entries)
        {
            foreach (object? entry in entries)
                if (entry is string)
                    return true;
            return false;
        }

        internal static JsonMember? FindRowMemberByReference(object? value, Context ctx) =>
            FindRowReference(value, ctx)?.member;

        internal static NeoValueOwnership? FindRowOwnershipByReference(object? value, Context ctx) =>
            FindRowOwnershipByReference(value, ctx, out _);

        internal static NeoValueOwnership? FindRowOwnershipByReference(object? value, Context ctx, out RowReference? rowRef)
        {
            if (value is NeoScriptObject { attachedId: null })
            {
                rowRef = null;
                return NeoValueOwnership.Session;
            }
            rowRef = FindRowReference(value, ctx);
            return RowOwnership(rowRef, value);
        }

        /// <summary>
        /// Entry <paramref name="index"/> of a row-backed list, read through
        /// the list row's entry nodes the way a cursor reads it, so a repeat
        /// read skips the id lookup.
        /// </summary>
        internal static object? ResolveListEntry(
            object?[] rows,
            int index,
            RowReference? listRef,
            NeoValueOwnership? ownership,
            Context ctx,
            JsonMember? member = null)
        {
            object? raw = rows[index];
            NeoValueNode? node = listRef?.EntryNode(index, raw);
            object? entry = ResolveValueIfId(raw, ctx, ownership, member, ref node);
            listRef?.RememberEntryNode(index, rows.Length, raw, node);
            return entry;
        }

        // Row-backed arguments can cross evaluator contexts. Their original
        // reverse index is then unavailable, but the record still carries
        // the exact selected store, including sparse authored fallbacks.
        internal static NeoValueOwnership? RowOwnership(RowReference? rowRef, object? value) =>
            rowRef?.ownership ?? (value as NeoObjectRecord)?.valueOwnership;

        /// <summary>Unwraps a memoized row result the way the evaluation that produced it did.</summary>
        internal static object? UnwrapMemoizedRow(MemberValue row, Context ctx, RowReference reference) =>
            TrackAndUnwrap(row, ctx, reference.ownership, reference.member, reference.node);

        /// <summary>Container recipes retain shared entries and preserve live slot origins.</summary>
        internal sealed class MemoizedCollection
        {
            internal object?[]? entries;
            internal JsonMember? entryMember;
            internal NeoGeneratedTypesSupport.DetachedCollectionOrigin? detached;
            internal RowReference? row;
            internal string[]? keys;
            internal NeoHashTable<object?, object?>.KeyIndex? index;
            internal TypeBinding? keyType;
            internal object? comparer;
            internal RuntimeTuple? tuple;
            internal bool isSet;
            internal bool referenceEntries;
            internal bool enumEntries;
            internal bool decimalEntries;
        }

        internal static MemoizedCollection? MemoizableCollection(object value, Context ctx, NeoClient.GetterCaptureFrame capture)
        {
            // Share the owned-child lookup cache across all eagerly constructed siblings.
            ctx.allocationTracker.MarkEscaped(value, ctx);
            return Capture(value);

            MemoizedCollection? Capture(object source)
            {
                if (source is object?[] or RuntimeDictionary or RuntimeSet && NeoGeneratedTypesSupport.TryGetDetachedCollectionOrigin(source, out var origin))
                {
                    origin!.owner.ShareGetterResult();
                    ctx.client.ReadOwnResult(in capture, origin.owner);
                    return new MemoizedCollection { detached = origin };
                }
                RowReference? sourceRef = FindRowReference(source, ctx);
                if (sourceRef is not null || NeoGeneratedTypesSupport.TryGetConstructorCollectionOrigin(source, out sourceRef))
                {
                    ctx.client.ShareConstructedGetterRow(sourceRef!, source, ctx, capture, markEscaped: false);
                    return new MemoizedCollection { row = sourceRef };
                }
                // A released or foreign class record has no row in this context.
                // Caching its fields as dictionary entries would lose its identity.
                if (source is NeoObjectRecord)
                    return null;
                var memo = new MemoizedCollection { entryMember = DerivedEntryMember(source) };
                if (source is RuntimeSet { Equality: { } equality } setSource)
                {
                    // Rebuild a caller-owned set only when hashing its entries
                    // cannot call user code or observe mutable fields.
                    if (!equality.UsesDefault || (setSource.Count != 0 && !equality.Default.RawIdentity))
                        return null;
                    memo.keyType = equality.Default.Type;
                    memo.comparer = equality.Comparer;
                }
                if (source is RuntimeDictionary typedDictionary)
                {
                    // Rebuilding string/enum keys with their default equality is safe;
                    // an authored comparer must not acquire extra calls on cache hits.
                    if (typedDictionary.HasValueKeys || !typedDictionary.Equality.UsesDefault)
                        return null;
                    memo.keyType = typedDictionary.Equality.Default.Type;
                    memo.comparer = typedDictionary.Equality.Comparer;
                }
                // Build one recipe. The source arrays may be shared, so never
                // replace entries in them. Dense dictionaries already have slots.
                object?[] recipe;
                if (source is RuntimeDictionary typed && memo.keyType!.Head!.Type == MemberKind.String
                    && typed.Table.CanShareKeys)
                {
                    memo.index = new NeoHashTable<object?, object?>.KeyIndex(typed.Table);
                    recipe = new object?[typed.Count];
                    for (int i = 0; i < recipe.Length; i++)
                        recipe[i] = typed.Table.ValueAt(i);
                }
                else if (source is IDictionary<string, object?> dictionary)
                {
                    memo.keys = new string[dictionary.Count];
                    recipe = new object?[dictionary.Count];
                    int i = 0;
                    foreach (var pair in dictionary)
                    {
                        memo.keys[i] = pair.Key;
                        recipe[i++] = pair.Value;
                    }
                }
                else if (source is RuntimeSet set)
                {
                    memo.isSet = true;
                    memo.referenceEntries = set.Reference;
                    memo.enumEntries = set.EnumEntries;
                    memo.decimalEntries = set.DecimalEntries;
                    recipe = (object?[])set.Snapshot().Clone();
                }
                else if (source is RuntimeTuple tuple)
                {
                    memo.tuple = tuple;
                    recipe = new object?[tuple.Count];
                    for (int i = 0; i < recipe.Length; i++)
                        recipe[i] = tuple[i];
                }
                else
                {
                    var list = (object?[])source;
                    recipe = new object?[list.Length];
                    Array.Copy(list, recipe, list.Length);
                }
                for (int i = 0; i < recipe.Length; i++)
                {
                    object? entry = recipe[i];
                    if (entry is null or string or bool or double or int or long or float)
                        continue;
                    else if (entry is NeoScriptObject { attachedId: null } constructed)
                    {
                        constructed.ShareGetterResult();
                        ctx.client.ReadOwnResult(in capture, constructed);
                    }
                    else if (FindRowReference(entry, ctx) is { } entryRef)
                    {
                        ctx.client.ShareConstructedGetterRow(entryRef, entry, ctx, capture, markEscaped: false);
                        recipe[i] = entryRef;
                    }
                    else if (entry is object?[] or IDictionary<string, object?> or RuntimeSet or RuntimeTuple
                        && Capture(entry) is { } nestedRecipe)
                        recipe[i] = nestedRecipe;
                    else
                        return null;
                }
                if (memo.tuple is null)
                    memo.entries = HoldsValues(source) ? KeepDerived(recipe, null, true) : recipe;
                return memo;
            }
        }

        private static bool ResolveMemoizedEntry(object? entry, Context ctx, out object? value)
        {
            if (entry is MemoizedCollection nested)
            {
                value = ResolveMemoizedCollection(nested, ctx);
                return value != null;
            }
            if (entry is RowReference reference)
            {
                var row = ctx.client.ReadTrackedReference(reference.valueId, ref reference.node, reference.ownership);
                value = row is null ? null : UnwrapTrackedRow(row, ctx, reference.ownership, reference.member, reference.node);
                return row != null;
            }
            value = entry;
            return true;
        }

        /// <summary>Resolve row and live slot aliases; derived containers remain caller-owned.</summary>
        internal static object? ResolveMemoizedCollection(MemoizedCollection memo, Context ctx, CollectionSnapshot? consumer = null)
        {
            if (memo.detached is { } detached)
                return ReadDetachedCollectionAlias(detached, ctx);
            if (memo.row is { } rowRef)
                return ctx.client.ReadTrackedReference(rowRef.valueId, ref rowRef.node, rowRef.ownership) is { } rowValue
                    ? UnwrapTrackedRow(rowValue, ctx, rowRef.ownership, rowRef.member, rowRef.node)
                    : null;
            // Tuple slots are immutable and retain handle identity for captured
            // collections. Their contents were shared during capture above.
            if (memo.tuple is { } tuple)
                return tuple;
            object?[] recipe = memo.entries!;
            // An empty derived result has neither entries to resolve nor a
            // stored identity to observe. The memo hit still replays its reads.
            if (consumer is not null && recipe.Length == 0)
                return consumer.borrowedList = Array.Empty<object?>();
            bool lend = consumer is not null && memo.entryMember is null
                && memo.keys is null && memo.index is null && !memo.isSet;
            var entries = lend ? TemporaryLists.Rent(recipe.Length) : new object?[memo.index?.Capacity ?? recipe.Length];
            for (int i = 0; i < recipe.Length; i++)
            {
                if (!ResolveMemoizedEntry(recipe[i], ctx, out entries[i]))
                    return null;
            }
            if (memo.index is { } index)
            {
                var equality = new BoundEquality(memo.keyType!, memo.comparer, ctx);
                var table = index.Bind(equality, equality.KeyText, entries);
                return KeepDerived(new RuntimeDictionary(equality, table), memo.entryMember, HoldsValues(recipe));
            }
            if (memo.keys is { } keys)
            {
                IDictionary<string, object?> result = memo.keyType is { } keyType
                    ? new RuntimeDictionary(new BoundEquality(keyType, memo.comparer, ctx), keys.Length)
                    : new Dictionary<string, object?>(keys.Length, StringComparer.Ordinal);
                for (int i = 0; i < keys.Length; i++)
                    result.Add(keys[i], entries[i]);
                return KeepDerived(result, memo.entryMember, HoldsValues(recipe));
            }
            if (memo.isSet && memo.keyType is { } elementType)
            {
                var equality = new BoundEquality(elementType, memo.comparer, ctx);
                var table = new NeoHashTable<object?, object?>(equality, NeoHashTableKind.Set, entries.Length);
                foreach (object? entry in entries)
                    table.Add(entry, entry, NeoInsertBehavior.None);
                return KeepDerived(new RuntimeSet(table, equality), memo.entryMember, HoldsValues(recipe));
            }
            if (memo.isSet)
                return MakeRuntimeSet(entries, memo.referenceEntries, memo.enumEntries, ctx, cache: false, decimalEntries: memo.decimalEntries);
            if (lend)
                consumer!.borrowedList = entries;
            return KeepDerived(entries, lend ? null : memo.entryMember, HoldsValues(recipe));
        }

        /// <summary>
        /// List arrays only the interpreter holds, pooled per small length and
        /// thread. A memoized getter hit lends one to a foreach; a grid query's
        /// result stays exclusive until anything else can see it, so a Where
        /// over the call filters it in place; and a local the scope layout
        /// proves never escapes returns its array when its body completes.
        /// </summary>
        internal static class TemporaryLists
        {
            private const int MaxPooledLength = 32;

            [ThreadStatic]
            private static object?[]?[]? free;
            [ThreadStatic]
            private static object?[]? exclusive;

            internal static object?[] Rent(int length)
            {
                if (length == 0 || length > MaxPooledLength || free?[length] is not object?[] entries)
                    return new object?[length];
                free[length] = null;
                return entries;
            }

            /// <summary>Takes back an array nothing else holds.</summary>
            internal static void Return(object?[] entries)
            {
                if (ReferenceEquals(entries, exclusive))
                    exclusive = null;
                if (entries.Length == 0 || entries.Length > MaxPooledLength)
                    return;
                DerivedCollections.Remove(entries);
                // A reused array is a new list, so its type record goes with its identity.
                runtimeLists.Remove(entries);
                Array.Clear(entries, 0, entries.Length);
                (free ??= new object?[MaxPooledLength + 1][])[entries.Length] = entries;
            }

            internal static void MarkExclusive(object?[] entries) => exclusive = entries;

            /// <summary>Claims <paramref name="collection"/> when it is the exclusive array.</summary>
            internal static bool TakeExclusive(object? collection)
            {
                if (collection is null || !ReferenceEquals(collection, exclusive))
                    return false;
                exclusive = null;
                return true;
            }

            /// <summary>A value something now retains is no longer exclusive.</summary>
            internal static void Forget(object? value)
            {
                if (ReferenceEquals(value, exclusive))
                    exclusive = null;
            }
        }

        /// <summary>
        /// The stored row an unwrapped value came from, or null. Returned
        /// rather than written through an <c>out</c>: a reference stored
        /// through a byref pays a GC write barrier.
        /// </summary>
        /// <summary>
        /// Whether <paramref name="value"/> has a type the reverse index keys:
        /// the unwraps <see cref="TrackAndUnwrap"/> indexes. Scalars and
        /// detached objects never are, and skip the table's locked lookup.
        /// </summary>
        private static bool MayBeRowAlias(object? value) =>
            value is RuntimeSet or IDictionary<string, object?> or NeoVector2Value or NeoColorValue or NeoDelegateValue or NeoActionValue or NeoBox
            || AsList(value) is not null;

        // Placement can receive a record created by another evaluator. Enroll
        // that argument so commit-time ownership changes also reach its alias.
        internal static void TrackPlacementAlias(object? value, Context ctx)
        {
            if (value is NeoObjectRecord record
                && !ReferenceEquals(record.referenceIndex, ctx.rowReverseIndex)
                && record.reference is { } source && record.valueId is { } id)
                SetRowReference(ctx, record, new RowReference(id, record.valueOwnership, source.classId, source.member));
        }

        internal static RowReference? FindRowReference(object? value, Context ctx, bool observe = true)
        {
            if (observe && value is not null && ctx.client.HoldsScriptAliases)
            {
                ctx.client.CommitRemovedScriptAlias(value, ctx);
                ctx.client.CommitScriptAttachment(value);
            }
            // A static receiver, among others.
            if (value is null)
                return null;
            if (value is NeoObjectRecord objectRecord)
            {
                // A record carries its own entry: it is indexed exactly when
                // it names this index.
                return ReferenceEquals(objectRecord.referenceIndex, ctx.rowReverseIndex)
                    ? objectRecord.reference
                    : null;
            }
            // A detached object finds its row through the record it forwards to.
            if (value is RuntimeDictionary or RuntimeSet
                || AsList(value) is not null
                || value is IDictionary<string, object?> and not NeoScriptObject)
            {
                return ctx.CollectionRowReference(value);
            }
            RowReference? rowRef;
            if (MayBeRowAlias(value) && ctx.TryRowReference(value!, out rowRef))
                return rowRef;
            // Anything that needs a detached object's row gets it. Rows
            // collected since have no reference, as a collected record has none.
            if (value is NeoScriptObject detached
                && !AttachedRowCollected(detached, ctx)
                && ForwardDetached(detached, ctx) is { } record
                && ctx.TryRowReference(record, out rowRef))
                return rowRef;
            object? leafOwner = (value as NeoVector2Value)?.detachedOwner
                ?? (value as NeoColorValue)?.detachedOwner;
            return leafOwner is NeoScriptObject owner && TryFindDetachedLeafRow(value!, owner, ctx, out rowRef)
                ? rowRef
                : null;
        }

        private static System.Text.StringBuilder? concatenation;

        // One reused builder: only the joined string allocates.
        // It is taken while in use, so a nested join builds its own.
        private static string Concatenate(object?[] operands)
        {
            System.Text.StringBuilder builder = concatenation ?? new System.Text.StringBuilder();
            concatenation = null;
            foreach (var o in operands)
                builder.Append(StringifyForInterp(o));
            string joined = builder.ToString();
            builder.Clear();
            concatenation = builder;
            return joined;
        }

        /// <param name="value">An <see cref="EvaluateValue"/> result.</param>
        private static string StringifyOperand(object? value, double number) =>
            ArithmeticValue.IsBare(value)
                ? NeoNumbers.Format(number)
                : StringifyForInterp(value);

        private static string StringifyForInterp(object? v)
        {
            if (v is null)
                return "";
            if (v is string s)
                return s;
            if (v is bool b)
                return b ? "true" : "false";
            if (TryAsDouble(v, out double d))
                return NeoNumbers.Format(d);
            return Newtonsoft.Json.JsonConvert.SerializeObject(v);
        }
    }
}
