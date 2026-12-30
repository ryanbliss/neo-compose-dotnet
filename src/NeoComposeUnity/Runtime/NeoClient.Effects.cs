// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NeoCompose.Runtime.Json;
using UnityEngine;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        // P97 effects: an @effect function runs for every live instance of
        // its class, then again whenever a read of its last run changes. Its
        // reads sit in the getter memo's dependency index under an Effect
        // key, so a change queues it where it would forget a getter. The
        // queue drains at the outermost getter-change release, before the
        // watchers hear the settled getters. P98's lifecycle hooks share the
        // tracker and the drain (NeoClient.LifecycleHooks.cs).

        /// <summary>How often one effect may run in a drain before it stops for that drain.</summary>
        public const int EffectRunsPerDrain = 100;

        private sealed class EffectState
        {
            internal readonly GetterMemoKey key;
            internal readonly MergedSchemaEntry entry;
            internal NeoMemberNSFunction? function;
            // The last run's reads, indexed under the effect's key.
            internal GetterMemoEntry? dependency;
            internal int drain;
            // Saturates at EffectRunsPerDrain + 1, alongside the queue flags.
            internal ushort runs;
            internal bool queued;
            internal bool stopped;
            internal EffectSchedule? schedule;

            internal EffectState(GetterMemoKey key, MergedSchemaEntry entry)
            {
                this.key = key;
                this.entry = entry;
                if (entry.member is NSFunctionMember { Effect: NeoEffectKind.Throttle or NeoEffectKind.Debounce } function)
                    schedule = new EffectSchedule(this, function.resolvedShape?.EffectSource ?? function);
            }
        }

        private sealed class EffectInstance
        {
            internal readonly string id;
            internal readonly NeoClassNode node;
            internal readonly NeoValueOwnership ownership;
            internal readonly GetterMemoKey[] keys;
            internal string? containerId;
            // Its OnLoad is queued and has not run.
            internal bool loadPending;

            internal EffectInstance(string id, NeoClassNode node, NeoValueOwnership ownership, GetterMemoKey[] keys, string? containerId)
            {
                this.id = id;
                this.node = node;
                this.ownership = ownership;
                this.keys = keys;
                this.containerId = containerId;
            }
        }

        private bool scriptRuntimeRequested;
        // Whether a requested schema has a tracked class: without one, every
        // hook below stays a field check.
        private bool instancesTracked;
        private readonly Dictionary<GetterMemoKey, EffectState> effectsByKey = new();
        private readonly Dictionary<string, EffectInstance> effectInstances = new(StringComparer.Ordinal);
        // A stopped state may stay queued; the drain skips it.
        private readonly Queue<EffectState> pendingEffects = new();
        // Rows whose effect instances a drain must start, stop or keep.
        private readonly List<string> dirtyEffectRows = new();
        private readonly HashSet<string> dirtyEffectRowSet = new(StringComparer.Ordinal);
        // Writable effect rows no live graph holds yet: a later commit may
        // attach one by writing only its new parent.
        private readonly HashSet<string> effectOrphans = new(StringComparer.Ordinal);
        private bool effectOrphansDirty;
        private bool effectRescanPending;
        // A boundary released effects it could not run, which the blocker's
        // own exit runs.
        private bool effectDrainDeferred;
        private readonly Dictionary<string, bool> effectLiveness = new(StringComparer.Ordinal);
        private readonly List<string> effectLivenessPath = new();
        private readonly Dictionary<(string memberId, NeoValueOwnership ownership), NeoMemberNSFunction> effectFunctions = new();
        // The run's own capture, which native calls suspend.
        private IdBuffer? effectReadCapture;
        // The running effect, which its own writes never queue (P97 §2.4).
        private GetterMemoKey? runningEffect;
        private int effectDrain;

        /// <summary>
        /// Starts the project's <c>@effect</c> functions and lifecycle hooks.
        /// Each effect runs once for every live instance, then again whenever
        /// what it read changes. <c>OnLoad</c> runs as an instance becomes
        /// live and <c>OnUnload</c> as it stops, and renderers deliver the
        /// Unity hooks. The generated client wrapper calls this once its
        /// native function invokers are registered. Idempotent.
        /// </summary>
        public void StartScriptRuntime()
        {
            EnsureNotDisposed();
            if (scriptRuntimeRequested)
                return;
            scriptRuntimeRequested = true;
            ApplyScriptRuntimeSchema();
        }

        /// <summary>
        /// Construct a generated client and spread the initial hooks and effects across frames.
        /// The factory must wrap this newly loaded client. Cancellation disposes the project.
        /// </summary>
        public async Awaitable<T> StartProjectAsync<T>(Func<NeoClient, T> create,
            System.Threading.CancellationToken cancellationToken = default) where T : NeoProjectClient
        {
            EnsureNotDisposed();
            if (scriptRuntimeRequested || getterChangeHolds != 0 || !CanDrainEffects)
                throw new InvalidOperationException("Project startup requires a newly loaded client.");
            T? project = null;
            bool held = true;
            HoldGetterChanges();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var budget = System.Diagnostics.Stopwatch.StartNew();
                var wrapper = create(this);
                if (!ReferenceEquals(wrapper.Client, this))
                    throw new InvalidOperationException("The project must wrap the supplied client.");
                project = wrapper;
                if (EffectsPending)
                {
                    effectDrain++;
                    try
                    {
                        while (!RunPendingScripts(budget, SaveOptions.InitializationBudget))
                        {
                            await YieldInitializationAsync(cancellationToken);
                            EnsureNotDisposed();
                            budget.Restart();
                        }
                    }
                    finally
                    {
                        EndLifecycleDrain();
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                // Publishing queued changes can itself throw from a listener.
                held = false;
                ReleaseGetterChanges();
                return project;
            }
            catch
            {
                project?.Dispose();
                Dispose();
                // Stop pending scripts before releasing a cancelled startup.
                if (held)
                    ReleaseGetterChanges();
                throw;
            }
        }

        private void ApplyScriptRuntimeSchema()
        {
            if (!scriptRuntimeRequested)
                return;
            DisposeEffectFunctions();
            ApplyLifecycleSchema();
            bool tracked = (schemaHooks & NeoLifecycleHooks.Data) != 0;
            foreach (Member member in data.members.Values)
            {
                if (tracked)
                    break;
                tracked = member is NSFunctionMember { DeclaredEffect: not null and not NeoEffectKind.None };
            }
            scriptRuntimeStarted = tracked || (schemaHooks & NeoLifecycleHooks.Unity) != 0;
            if (tracked)
            {
                instancesTracked = true;
                effectRescanPending = true;
            }
            else
                StopEffects();
            HoldGetterChanges();
            try
            {
                foreach (NeoTileGridRenderer renderer in gridRenderers)
                    if (renderer != null)
                        renderer.RefreshLifecycleHooks();
            }
            finally
            {
                ReleaseGetterChanges();
            }
        }

        private void StopEffects()
        {
            instancesTracked = false;
            // A run these stop while it is under way keeps no reads.
            foreach (EffectState state in effectsByKey.Values)
            {
                state.stopped = true;
                if (state.schedule != null)
                    CancelDeadline(state.schedule);
                if (state.dependency is { } dependency)
                    DropDependent(dependency);
            }
            effectsByKey.Clear();
            effectInstances.Clear();
            pendingEffects.Clear();
            activationControls = null;
            pendingEffectSuspects.Clear();
            dirtyEffectRows.Clear();
            dirtyEffectRowSet.Clear();
            effectOrphans.Clear();
            effectOrphansDirty = false;
            effectRescanPending = false;
            effectDrainDeferred = false;
            pendingUnloads.Clear();
            pendingLoads.Clear();
            DisposeEffectFunctions();
        }

        private void DisposeEffectFunctions()
        {
            foreach (NeoMemberNSFunction function in effectFunctions.Values)
                function.Dispose();
            effectFunctions.Clear();
            foreach (EffectState state in effectsByKey.Values)
                state.function = null;
        }

        private bool EffectsPending
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                return scriptRuntimeStarted
                    && (pendingEffects.Count != 0
                        || pendingEffectSuspects.Count != 0
                        || dirtyEffectRows.Count != 0
                        || effectOrphansDirty
                        || effectRescanPending
                        || LifecycleHooksPending);
            }
        }

        // An effect is its own outermost execution: it never runs inside
        // another, a replay, a candidate read or a dependency capture.
        private bool CanDrainEffects =>
            !isDisposed
            && scriptWriteDepth == 0
            && commitsUnderScriptBatch == 0
            && candidateReplay is null
            && candidateReadPlan is null
            && replayAllocationScope is null
            && nestedConstructorCapture is null
            && !isReplayingVirtualInstance
            && getterReadCapture is null
            && getterValueReadCapture is null
            && capturedValueReads is null;

        /// <summary>A write or removal at <paramref name="id"/> in one store; <paramref name="value"/> is null for a removal.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void NoteEffectRowChange(NeoValueOwnership ownership, string id, MemberValue? value)
        {
            if (instancesTracked)
                TrackEffectRowChange(ownership, id, value);
        }

        private void TrackEffectRowChange(NeoValueOwnership ownership, string id, MemberValue? value)
        {
            // Only a row that holds others can attach an orphan's ancestor.
            if (effectOrphans.Count != 0 && value is ObjectMemberValue or ArrayMemberValue)
                effectOrphansDirty = true;
            // A row's kind is its member's, so only an object row or a
            // removal can start, keep or stop an instance. Authored removals
            // leave a null tombstone instead of deleting the writable row.
            if (value is not (null or ObjectMemberValue or { IsRemoved: true }))
                return;
            if (effectInstances.TryGetValue(id, out EffectInstance? tracked))
            {
                // A write that leaves an instance in place, in a store no
                // nearer than the one it resolves from, keeps it live.
                if (value is ObjectMemberValue { IsRemoved: false } row
                    && row.classId == tracked.node.Id
                    && EffectiveContainer(row) == tracked.containerId
                    && ownership <= tracked.ownership)
                    return;
                MarkEffectRow(id);
            }
            else if (value is null
                ? effectOrphans.Contains(id)
                : value is ObjectMemberValue { IsRemoved: false, classId: { } classId }
                    && ResolveClassNode(classId).Tracked)
                MarkEffectRow(id);
        }

        private void MarkEffectRow(string id)
        {
            if (dirtyEffectRowSet.Add(id))
                dirtyEffectRows.Add(id);
        }

        /// <summary>A loaded or unloaded authored row: its instance, and the effects that read it or its container.</summary>
        private void NoteEffectPartitionRow(MemberValue row)
        {
            ForgetRandomInstance(row.id, NeoValueOwnership.Asset);
            if (!instancesTracked)
                return;
            if (effectInstances.ContainsKey(row.id)
                || row is ObjectMemberValue { classId: { } classId } && ResolveClassNode(classId).Tracked)
                MarkEffectRow(row.id);
            // Its arguments may make or unmake a definition, and everything it owns.
            if (row is ObjectMemberValue { constructorArgs: { Count: > 0 } })
                effectRescanPending = true;
            InvalidateGetterMemoForRow(row.id);
            if (!string.IsNullOrEmpty(row.containerId))
                InvalidateGetterMemoForRow(row.containerId!, containerChange: true);
        }

        /// <summary>
        /// A loaded partition may hold orphaned writable rows; an unloaded one
        /// may have held live ones.
        /// </summary>
        private void NoteEffectPartitionChange(bool loaded)
        {
            if (!instancesTracked)
                return;
            if (loaded)
            {
                if (effectOrphans.Count != 0)
                    effectOrphansDirty = true;
                return;
            }
            foreach (var pair in effectInstances)
                if (pair.Value.ownership != NeoValueOwnership.Asset)
                    MarkEffectRow(pair.Key);
        }

        /// <summary>A static binding changed, which may attach an orphan.</summary>
        private void NoteEffectBindingChange()
        {
            if (instancesTracked && effectOrphans.Count != 0)
                effectOrphansDirty = true;
        }

        private void QueueEffect(GetterMemoKey key)
        {
            if (runningEffect is { } running && running.Equals(key))
                return;
            if (effectsByKey.TryGetValue(key, out EffectState? state) && !state.queued)
            {
                if (state.schedule is { } schedule)
                    ScheduleChange(schedule);
                else
                    Enqueue(state);
            }
        }

        private void Enqueue(EffectState state)
        {
            if (state.queued)
                return;
            state.queued = true;
            pendingEffects.Enqueue(state);
        }

        private void DrainEffects()
        {
            if (!CanDrainEffects)
            {
                effectDrainDeferred = true;
                return;
            }
            effectDrainDeferred = false;
            effectDrain++;
            try
            {
                RunPendingScripts();
            }
            finally
            {
                EndLifecycleDrain();
            }
        }

        // Each step runs the first pending OnUnload, OnLoad, Unity event or
        // effect, in that order (P98 §2.3).
        private bool RunPendingScripts(System.Diagnostics.Stopwatch? budget = null, double milliseconds = 0)
        {
            do
            {
                SyncEffectInstances();
                ArmGetterSubscriptions();
                if (RunPendingLifecycleHook())
                    continue;
                if (pendingEffectSuspects.Count != 0)
                    VerifyEffectSuspects();
                if (pendingEffects.Count == 0)
                    return true;
                EffectState state = pendingEffects.Dequeue();
                state.queued = false;
                if (state.stopped || state.schedule is { suspended: true, flush: false })
                    continue;
                GetterMemoKey key = state.key;
                if (state.drain != effectDrain)
                {
                    state.drain = effectDrain;
                    state.runs = 0;
                }
                if (state.runs == EffectRunsPerDrain)
                {
                    state.runs++;
                    Debug.LogException(new NeoEffectCycleException(
                        ClassIdOfEffect(key), key.memberId, key.rowId,
                        $"Effect '{state.entry.member?.name}' on '{key.rowId}' ran {EffectRunsPerDrain} times in one drain and stops until its next change. Effects that write what each other read keep triggering each other."));
                    ListenToEveryRead(state);
                    continue;
                }
                if (state.runs > EffectRunsPerDrain)
                    continue;
                state.runs++;
                if (state.schedule is { } schedule)
                    BeginScheduledRun(schedule, Now(schedule));
                RunEffect(state);
            }
            while (budget == null || budget.Elapsed.TotalMilliseconds < milliseconds);
            return false;
        }

        /// <summary>Runs effects a blocked boundary released, once the blocker exits.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void DrainDeferredEffects()
        {
            if (effectDrainDeferred && getterChangeHolds == 0 && CanDrainEffects)
            {
                HoldGetterChanges();
                ReleaseGetterChanges();
            }
        }

        private void RunEffect(EffectState state)
        {
            // Value callbacks the run's writes reach run after its capture:
            // what they read is never the effect's.
            BeginChangeBatch();
            try
            {
                RunEffectCaptured(state);
            }
            finally
            {
                EndChangeBatch();
            }
        }

        private void RunEffectCaptured(EffectState state)
        {
            GetterMemoKey key = state.key;
            // Its previous reads stay indexed through the run, since a run
            // usually reads the same rows again.
            GetterCaptureFrame enclosing = BeginGetterReadCapture(readsOnly: true, edges: true);
            effectReadCapture = getterReadCapture;
            runningEffect = key;
            GetterCaptureFrame capture;
            try
            {
                (state.function ??= EffectFunction(state.entry, key.ownership)).Invoke(key.rowId, Array.Empty<object?>());
            }
            catch (Exception exception)
            {
                if (!NeoScript.NeoScriptErrorClassification.IsLoggedHostFailure(exception))
                    Debug.LogException(new NeoEffectException(
                    ClassIdOfEffect(key), key.memberId, key.rowId,
                    $"Effect '{state.entry.member?.name}' on '{key.rowId}' failed: {exception.Message}",
                    exception));
            }
            finally
            {
                runningEffect = null;
                effectReadCapture = null;
                capture = EndGetterReadCapture(enclosing);
            }
            // A run that detached its own instance stopped it, which
            // unindexed its reads.
            if (state.stopped || state.schedule is { disconnected: true })
            {
                RecycleGetterCapture(capture);
                return;
            }
            // A deterministic run repeats its reads, which revives the entry
            // the run replaces. An effect that read dependency nodes indexes
            // only its own reads and depends on the nodes: a node that
            // changes makes it suspect, and it runs only when a node's value
            // moved. Otherwise it indexes every read.
            bool node = capture.deps is { Count: > 0 } deps && AllCurrent(deps);
            if (!node)
                capture = Flatten(capture);
            state.dependency = IndexDependent(key, state.dependency, capture);
            state.dependency.debounce = state.schedule?.kind == NeoEffectKind.Debounce;
            LinkDependencies(state.dependency, node, node ? capture.deps : null);
            if (node && state.runs == EffectRunsPerDrain)
                RefreshReplay(state.dependency);
        }

        // Effects whose node dependencies changed, to verify before the
        // drain decides what runs.
        private readonly List<GetterMemoEntry> pendingEffectSuspects = new();

        /// <summary>
        /// Indexes a capped effect on every row and cell its last run read.
        /// A capped effect missed its rerun, so its old nodes might no
        /// longer be present when another input changes.
        /// </summary>
        private void ListenToEveryRead(EffectState state)
        {
            if (state.dependency is { replayStale: true } stale)
                RefreshReplay(stale);
            if (state.dependency is not { replayReads: { } full } entry)
                return;
            IdBuffer reads = RentReadList();
            reads.AddRange(full);
            GridReadBuffer? gridReads = null;
            if ((entry.replayGridReads ?? entry.gridReads) is { } grid)
            {
                gridReads = RentGridReads();
                gridReads.AddRange(grid);
            }
            state.dependency = IndexDependent(state.key, entry, new GetterCaptureFrame(reads, gridReads, null, null, 0));
            LinkDependencies(state.dependency, false, null);
        }

        private void VerifyEffectSuspects()
        {
            for (int i = 0; i < pendingEffectSuspects.Count; i++)
            {
                GetterMemoEntry entry = pendingEffectSuspects[i];
                if (!entry.suspect || (entry.forgotten && !entry.delayed) || entry.abandoned)
                    continue;
                if (entry.key.kind == DependentKind.Getter)
                {
                    VerifySuspect(entry);
                    continue;
                }
                // A queued effect runs anyway, and relinks when it does.
                if (effectsByKey.TryGetValue(entry.key, out EffectState? state) && state.queued)
                    continue;
                // Only the final permitted run can reach ListenToEveryRead.
                // Keep its verified reads before any dependency is abandoned.
                if (VerifySuspect(entry) && state is not null && state.drain == effectDrain
                    && state.runs == EffectRunsPerDrain)
                    RefreshReplay(entry);
            }
            pendingEffectSuspects.Clear();
        }

        // Shared by effects and data hooks.
        /// <summary>The cached function an effect or lifecycle hook runs as.</summary>
        internal NeoMemberNSFunction EffectFunction(MergedSchemaEntry entry, NeoValueOwnership ownership)
        {
            if (!effectFunctions.TryGetValue((entry.memberId, ownership), out NeoMemberNSFunction? function))
                effectFunctions[(entry.memberId, ownership)] = function =
                    new NeoMemberNSFunction(this, (NSFunctionMember)entry.member!, null, ownership);
            return function;
        }

        private string ClassIdOfEffect(GetterMemoKey key) =>
            effectInstances.TryGetValue(key.rowId, out EffectInstance? instance) ? instance.node.Id : "";

        /// <summary>Whether a native call runs inside an effect's own capture, which it must not record into.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool InEffectCapture() =>
            effectReadCapture is not null && ReferenceEquals(getterReadCapture, effectReadCapture);

        /// <summary>Starts, replaces or stops the instances at the changed rows.</summary>
        private void SyncEffectInstances()
        {
            if (effectRescanPending)
            {
                effectRescanPending = false;
                MarkEveryEffectRow();
            }
            if (effectOrphansDirty)
            {
                effectOrphansDirty = false;
                foreach (string id in effectOrphans)
                    MarkEffectRow(id);
            }
            if (dirtyEffectRows.Count == 0)
                return;
            // An instance's ancestors are shared, so each is walked once.
            effectLiveness.Clear();
            for (int i = 0; i < dirtyEffectRows.Count; i++)
                SyncEffectInstance(dirtyEffectRows[i]);
            dirtyEffectRows.Clear();
            dirtyEffectRowSet.Clear();
            effectLiveness.Clear();
            if (activationControls is { } controls)
            {
                activationControls = null;
                foreach (var (row, member, control) in controls)
                    if (ReferenceEquals(ResolveValueRow(row.id), row))
                        ControlEffect(row.id, member, control);
            }
        }

        // First runs go by store, then by row order (P97 §2.7). A virtual
        // row belongs to its root's store.
        private void MarkEveryEffectRow()
        {
            List<string>? virtualSave = null;
            List<string>? virtualSession = null;
            // A user client holds only User behaviour (P104 §4.2).
            if (IsUserClient)
            {
                foreach (MemberValue row in AuthoredUserRows())
                    if (IsEffectRow(row))
                        MarkEffectRow(row.id);
            }
            else
            {
                MarkEffectRows(data.values);
            }
            foreach (var pair in rowIndex)
            {
                if (pair.Value.row == null || !IsEffectRow(pair.Value.row))
                    continue;
                var ownership = pair.Value.owner;
                if (ownership == NeoValueOwnership.Asset)
                    MarkEffectRow(pair.Key);
                else if (ownership == PersistedOwnership)
                    (virtualSave ??= new List<string>()).Add(pair.Key);
                else
                    (virtualSession ??= new List<string>()).Add(pair.Key);
            }
            MarkEffectRows(persistedValues);
            if (virtualSave is not null)
                foreach (string id in virtualSave)
                    MarkEffectRow(id);
            MarkEffectRows(sessionValues);
            if (virtualSession is not null)
                foreach (string id in virtualSession)
                    MarkEffectRow(id);
            foreach (string id in effectInstances.Keys)
                MarkEffectRow(id);
        }

        private void MarkEffectRows(IEnumerable<KeyValuePair<string, MemberValue>> rows)
        {
            foreach (var pair in rows)
                if (IsEffectRow(pair.Value))
                    MarkEffectRow(pair.Key);
        }

        private bool IsEffectRow(MemberValue row) =>
            row is ObjectMemberValue { IsRemoved: false, classId: { } classId }
            && ResolveClassNode(classId).Tracked;

        private void SyncEffectInstance(string id)
        {
            NeoClassNode? node = null;
            string? containerId = null;
            if (TryGetCommittedOwnership(id, out NeoValueOwnership ownership)
                && RunsBehaviourFor(ownership)
                && ResolveValueRow(id) is ObjectMemberValue { IsRemoved: false, classId: { } classId } row)
            {
                NeoClassNode candidate = ResolveClassNode(classId);
                if (candidate.Tracked)
                {
                    node = candidate;
                    containerId = EffectiveContainer(row);
                }
            }
            bool live = node is not null && IsEffectInstanceLive(ownership, id);
            // An instance is its id and class, so a restart that keeps both
            // runs only an OnLoad it gained. A schema reload, which drops every
            // class node, is no transition either (P98 §2.2).
            NeoLifecycleHooks previousHooks = NeoLifecycleHooks.None;
            if (effectInstances.TryGetValue(id, out EffectInstance? tracked))
            {
                if (live && ReferenceEquals(tracked.node, node) && tracked.ownership == ownership)
                {
                    tracked.containerId = containerId;
                    return;
                }
                bool sameInstance = live && tracked.node.Id == node!.Id;
                // One whose OnLoad has not run yet still owes it.
                if (sameInstance && !tracked.loadPending)
                    previousHooks = tracked.node.Hooks;
                StopEffectInstance(id, tracked, unload: !sameInstance && tracked.node.live);
            }
            if (live)
            {
                effectOrphans.Remove(id);
                StartEffectInstance(id, node!, ownership, containerId, previousHooks);
            }
            else if (node is not null && ownership != NeoValueOwnership.Asset)
                effectOrphans.Add(id);
            else
                effectOrphans.Remove(id);
        }

        private void StartEffectInstance(
            string id,
            NeoClassNode node,
            NeoValueOwnership ownership,
            string? containerId,
            NeoLifecycleHooks previousHooks)
        {
            MergedSchemaEntry[] effects = node.Effects;
            var keys = new GetterMemoKey[effects.Length];
            for (int i = 0; i < effects.Length; i++)
            {
                var key = new GetterMemoKey(ownership, id, effects[i].memberId, ownership, DependentKind.Effect);
                keys[i] = key;
                var state = new EffectState(key, effects[i]);
                effectsByKey[key] = state;
                Enqueue(state);
            }
            var instance = new EffectInstance(id, node, ownership, keys, containerId);
            effectInstances[id] = instance;
            if ((node.Hooks & ~previousHooks & NeoLifecycleHooks.OnLoad) != 0)
            {
                instance.loadPending = true;
                pendingLoads.Enqueue(instance);
            }
        }

        private void StopEffectInstance(string id, EffectInstance instance, bool unload)
        {
            // An instance that never ran its OnLoad was never seen live.
            if (instance.loadPending)
                instance.loadPending = false;
            else if (unload && (instance.node.Hooks & NeoLifecycleHooks.OnUnload) != 0)
                pendingUnloads.Enqueue(instance);
            foreach (GetterMemoKey key in instance.keys)
            {
                if (!effectsByKey.Remove(key, out EffectState? state))
                    continue;
                state.stopped = true;
                if (state.schedule is { } schedule)
                    CancelDeadline(schedule);
                if (state.dependency is { } dependency)
                    DropDependent(dependency);
            }
            effectInstances.Remove(id);
        }

        // A row is live while its owned parents lead to its store's root, a
        // static binding, or an authored row nothing owns, such as a
        // partition's (P97 §2.1). A row that only defines a value is not: a
        // variant's graph, an authored row only constructor arguments name,
        // such as a variant's overrides template, and every row they own.
        private bool IsEffectInstanceLive(NeoValueOwnership ownership, string id)
        {
            effectLivenessPath.Clear();
            string current = id;
            bool live = false;
            // An owned chain is a tree, so a cycle is malformed data.
            for (int depth = 0; depth < 256; depth++)
            {
                if (effectLiveness.TryGetValue(current, out live))
                    break;
                effectLivenessPath.Add(current);
                if (ownership == NeoValueOwnership.Asset && VariantGraphs.ContainsKey(current))
                    break;
                if (!TryFindOwnedParent(ownership, current, out string? parent))
                {
                    live = ownership == NeoValueOwnership.Asset && !IsConstructorInput(current);
                    break;
                }
                if (parent.StartsWith("static:", StringComparison.Ordinal))
                {
                    live = true;
                    break;
                }
                if (parent.StartsWith("member:", StringComparison.Ordinal))
                {
                    live = ownership == NeoValueOwnership.Asset
                        || IsRootMemberEdge(parent)
                        || IsStaticDefaultEdge(parent, ownership, current);
                    break;
                }
                if (!TryGetCommittedOwnership(parent, out ownership))
                    break;
                current = parent;
            }
            foreach (string visited in effectLivenessPath)
                effectLiveness[visited] = live;
            return live;
        }

        // Whether constructor arguments are all that name an unowned authored row.
        private bool IsConstructorInput(string id)
        {
            if (!ValueInferenceIndex.Parents.TryGetValue(id, out var parents))
                return false;
            foreach (var parent in parents)
                if (parent.Value is not ObjectMemberValue row || row.StoresChild(id))
                    return false;
            return true;
        }

        private bool IsRootMemberEdge(string edge)
        {
            Project project = data.project;
            return IsMemberEdge(edge, project.rootSaveFileMemberId)
                || IsMemberEdge(edge, project.rootSessionMemberId)
                || IsMemberEdge(edge, project.rootUserMemberId);
        }

        // An unrebound writable static holds its default through its member edge.
        private bool IsStaticDefaultEdge(string edge, NeoValueOwnership ownership, string id) =>
            TryGetMember(edge.Substring("member:".Length), out Member? member)
            && member.Modifier == NeoMemberModifierKind.Static
            && IsStaticBoundTo(member, ownership, id);

        private static bool IsMemberEdge(string edge, string? memberId) =>
            memberId is not null
            && edge.Length == "member:".Length + memberId.Length
            && string.CompareOrdinal(edge, "member:".Length, memberId, 0, memberId.Length) == 0;
    }
}
