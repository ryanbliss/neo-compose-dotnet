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
        // A write unloads outgoing instances on the live graph. The effect
        // drain loads the new occupants and handles non-plan transitions
        // (partition teardown, changes in reachability and renderer events).

        // A null message moves the entry to its GameObject's state.
        private readonly struct UnityHookEvent
        {
            internal readonly NeoLifecycleEntry entry;
            internal readonly NeoLifecycleHooks message;
            internal readonly INeoWorldObjectValue? other;
            internal readonly Vector2 normal;
            internal readonly Vector2 relativeVelocity;

            internal UnityHookEvent(
                NeoLifecycleEntry entry,
                NeoLifecycleHooks message,
                INeoWorldObjectValue? other,
                Vector2 normal,
                Vector2 relativeVelocity)
            {
                this.entry = entry;
                this.message = message;
                this.other = other;
                this.normal = normal;
                this.relativeVelocity = relativeVelocity;
            }
        }

        // Whether the schema has a tracked class or a Unity hook.
        private bool scriptRuntimeStarted;
        // Every hook some class implements.
        private NeoLifecycleHooks schemaHooks;
        private readonly Dictionary<string, NeoLifecycleHooks> interfaceHooks = new(StringComparer.Ordinal);
        private readonly Queue<EffectInstance> pendingUnloads = new();
        // An instance stopped before its OnLoad ran stays queued; the drain skips it.
        private readonly Queue<EffectInstance> pendingLoads = new();
        private readonly Queue<UnityHookEvent> pendingUnityEvents = new();
        // Hook runs per instance id or Unity entry in this drain.
        private readonly Dictionary<object, int> lifecycleRuns = new();
        private Dictionary<Collider2D, INeoWorldObjectValue>? colliderValues;

        /// <summary>Whether renderers deliver Unity hooks: the runtime started and some class has one.</summary>
        internal bool UnityHooksActive =>
            scriptRuntimeStarted && !isDisposed && (schemaHooks & NeoLifecycleHooks.Unity) != 0;

        /// <summary>Whether renderers relay physics messages and index colliders.</summary>
        internal bool PhysicsHooksActive =>
            scriptRuntimeStarted && !isDisposed && (schemaHooks & NeoLifecycleHooks.Physics) != 0;

        private bool LifecycleHooksPending
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                return pendingUnloads.Count != 0
                    || pendingLoads.Count != 0
                    || pendingUnityEvents.Count != 0
                    || departedNodes.Count != 0;
            }
        }

        /// <summary>The union of every class's hooks, from each interface closure once.</summary>
        private void ApplyLifecycleSchema()
        {
            NeoLifecycleHooks hooks = NeoLifecycleHooks.None;
            foreach (NeoSchemaClass schemaClass in data.classes.Values)
                hooks |= OwnInterfaceHooks(schemaClass);
            schemaHooks = hooks;
            if ((hooks & NeoLifecycleHooks.Physics) == 0)
                colliderValues = null;
            else
                colliderValues ??= new Dictionary<Collider2D, INeoWorldObjectValue>();
        }

        private NeoLifecycleHooks ClassHooks(IList<NeoSchemaClass> chain)
        {
            NeoLifecycleHooks hooks = NeoLifecycleHooks.None;
            for (int i = 0; i < chain.Count; i++)
                hooks |= OwnInterfaceHooks(chain[i]);
            return hooks;
        }

        private NeoLifecycleHooks OwnInterfaceHooks(NeoSchemaClass schemaClass)
        {
            NeoLifecycleHooks hooks = NeoLifecycleHooks.None;
            if (schemaClass.implementsInterfaces is { } constructions)
                foreach (InterfaceConstruction construction in constructions)
                    hooks |= InterfaceHooks(construction.interfaceId);
            return hooks;
        }

        private NeoLifecycleHooks InterfaceHooks(string interfaceId)
        {
            if (interfaceHooks.TryGetValue(interfaceId, out NeoLifecycleHooks hooks))
                return hooks;
            // An extension cycle contributes nothing more.
            interfaceHooks[interfaceId] = NeoLifecycleHooks.None;
            hooks = NeoLifecycleHookTable.ForInterface(interfaceId);
            if (data.interfaces.TryGetValue(interfaceId, out Interface? contract)
                && contract.extendsInterfaces is { } parents)
                foreach (InterfaceConstruction parent in parents)
                    hooks |= InterfaceHooks(parent.interfaceId);
            interfaceHooks[interfaceId] = hooks;
            return hooks;
        }

        private bool HasUnloadHook(string id) =>
            effectInstances.TryGetValue(id, out var instance) && (instance.node.Hooks & NeoLifecycleHooks.OnUnload) != 0;

        // The incoming rows are visible only to validation. Resolve the final
        // class there so a store transfer or a restored default of the same
        // class never looks like a despawn.
        private List<EffectInstance>? OutgoingInstances(NeoWritePlan plan, CandidateReplay? replay)
        {
            if (!instancesTracked || (schemaHooks & NeoLifecycleHooks.OnUnload) == 0 || effectInstances.Count == 0)
                return null;
            List<EffectInstance>? outgoing = null;
            foreach (var pair in plan.Rows)
                if (pair.Value is null or { IsRemoved: true } or ObjectMemberValue)
                    Check(pair.Key.id);
            if (replay != null)
                foreach (string id in replay.HiddenVirtualIds)
                    Check(id);
            return outgoing;

            void Check(string id)
            {
                if (!effectInstances.TryGetValue(id, out var instance) || instance.loadPending || !instance.node.live
                    || (instance.node.Hooks & NeoLifecycleHooks.OnUnload) == 0)
                    return;
                if (plan.Resolve(id) is ObjectMemberValue { IsRemoved: false } next && next.classId == instance.node.Id
                    && (!string.IsNullOrEmpty(next.containerId) || instance.containerId == null || plan.DetachedObjects?.ContainsKey(id) != true))
                    return;
                (outgoing ??= new()).Add(instance);
            }
        }

        // Return true when the hook changed an input and validation must restart.
        private bool UnloadBeforeWrite(NeoWritePlan plan, CandidateReplay? replay, ref bool holdingGetters)
        {
            if (OutgoingInstances(plan, replay) is not { } outgoing)
                return false;
            if (plan.BaseRevision < foreignWriteRevision)
                throw new InvalidOperationException("The data graph changed during candidate validation.");
            using var live = ReadCommitted();
            if (!holdingGetters)
            {
                HoldGetterChanges();
                holdingGetters = true;
            }
            long revision = WriteRevision;
            int version = plan.Version;
            RunUnloadHooks(plan, outgoing);
            return revision != WriteRevision || version != plan.Version;
        }

        private void RunUnloadHooks(NeoWritePlan plan, List<EffectInstance> outgoing)
        {
            // Remember only containers the edit replaces or removes. A hook
            // may replace a container through a native call. Only a private
            // object can gain fields in place, so track its stored count too.
            List<(NeoValueOwnership store, MemberValue row, int fields)>? containers = null;
            foreach (var pair in plan.Rows)
            {
                if (pair.Value is not (null or ArrayMemberValue or ObjectMemberValue or { IsRemoved: true }))
                    continue;
                if (GetWritableStore(pair.Key.ownership).values.TryGetValue(pair.Key.id, out var row)
                    && row is ArrayMemberValue or ObjectMemberValue)
                {
                    (containers ??= new()).Add((pair.Key.ownership, row, (row as ObjectMemberValue)?.StoredCount ?? 0));
                }
            }
            // The validated edit is suspended while the live graph runs its
            // hooks. Earlier script writes and hook writes belong to the same
            // batch, including when a native caller started this edit.
            int held = commitsUnderScriptBatch;
            if (scriptWriteBatch is { IsStaging: true })
                throw new InvalidOperationException("Cannot unload an instance during a collection mutation.");
            // Only suspend this edit's hold. An enclosing commit still owns
            // its batch and cannot let the hook publish it underneath it.
            if (held > 1)
                throw new InvalidOperationException("Cannot unload an instance during a nested batch commit.");
            commitsUnderScriptBatch = 0;
            EnterScriptWrites();
            try
            {
                foreach (var instance in outgoing)
                {
                    if (!effectInstances.TryGetValue(instance.id, out var current) || !ReferenceEquals(current, instance))
                        continue;
                    // Stop first so a hook removing itself cannot run twice.
                    StopEffectInstance(instance.id, instance, unload: false);
                    MarkEffectRow(instance.id);
                    RunDataHook(instance, NeoLifecycleHooks.OnUnload, departure: false);
                }
                // Structural writes can change a container. Check the live
                // graph before taking any leaves from the caller's batch.
                if (CommittableScriptWrites is { OnlyLeaves: false })
                    CommitScriptWrites();
                CheckContainers();
                if (CommittableScriptWrites is { OnlyLeaves: true, HeldLeaves: { } leaves } batch)
                {
                    batch.TakeLeaves();
                    foreach (var leaf in leaves)
                        if (!plan.Rows.ContainsKey((leaf.Ownership, leaf.Row.id)))
                            plan.SetLeaf(leaf.Ownership, leaf.Row, leaf.ChangedField, NeoWritePlan.LeafStage.Held);
                    batch.ReturnLeaves(leaves);
                    ParkLeaves(batch);
                }
            }
            finally
            {
                try
                {
                    ExitScriptWrites();
                }
                finally { commitsUnderScriptBatch = held; }
            }

            void CheckContainers()
            {
                if (containers == null)
                    return;
                foreach (var (store, before, fields) in containers)
                {
                    var current = GetWritableStore(store).values.GetValueOrDefault(before.id);
                    if (ReferenceEquals(current, before) && ((current as ObjectMemberValue)?.StoredCount ?? 0) == fields)
                        continue;
                    var next = plan.Rows[(store, before.id)];
                    if (next is { IsRemoved: false } && !ReferenceEquals(current, before))
                        throw new InvalidOperationException($"OnUnload changed container '{before.id}' while it was being replaced.");
                    if (current == null || next is { IsRemoved: false } && next.classId == current.classId)
                        continue;

                    // A child opened or inserted by the hook was absent when
                    // removal was prepared. Keep any links the new class uses.
                    Member? member = null;
                    if (current.classId == null)
                        TryInferMemberForValueId(current.id, out member);
                    foreach (var child in new OwnedChildLinks(this, current, member, storedOnly: true))
                    {
                        if (plan.WritesRow(child.valueId) || next is ObjectMemberValue obj && obj.StoresChild(child.valueId))
                            continue;
                        var owner = ChildOwnership(child.member, store);
                        if (owner != NeoValueOwnership.Asset && GetWritableStore(owner).values.ContainsKey(child.valueId))
                            StageUnlinkedRemovals(plan, owner, child.valueId, child.member);
                    }
                }
            }
        }

        /// <summary>Runs the first pending OnUnload, OnLoad or Unity event, if any.</summary>
        private bool RunPendingLifecycleHook()
        {
            if (pendingUnloads.Count != 0)
            {
                EffectInstance instance = pendingUnloads.Dequeue();
                RunDataHook(instance, NeoLifecycleHooks.OnUnload, departure: departedNodes.ContainsKey(instance.id));
                return true;
            }
            if (pendingLoads.Count != 0)
            {
                EffectInstance instance = pendingLoads.Dequeue();
                if (instance.loadPending)
                {
                    instance.loadPending = false;
                    RunDataHook(instance, NeoLifecycleHooks.OnLoad, departure: false);
                }
                return true;
            }
            if (pendingUnityEvents.Count != 0)
            {
                UnityHookEvent next = pendingUnityEvents.Dequeue();
                if (next.message == NeoLifecycleHooks.None)
                    next.entry.Advance();
                else
                    next.entry.Deliver(next.message, next.other, next.normal, next.relativeVelocity);
                return true;
            }
            return false;
        }

        private void RunDataHook(EffectInstance instance, NeoLifecycleHooks hook, bool departure)
        {
            MergedSchemaEntry entry = instance.node.HookMember(hook);
            if (!CountLifecycleRun(instance.id, instance.node.Id, entry, instance.id))
                return;
            RunLifecycleHook(
                instance.node,
                hook,
                EffectFunction(entry, instance.ownership),
                instance.id,
                Array.Empty<object?>(),
                departure);
        }

        /// <summary>
        /// Counts one drain run of a hook on <paramref name="key"/>, an
        /// instance id or a Unity entry, against <see cref="EffectRunsPerDrain"/>.
        /// </summary>
        /// <returns>False once the limit stops it for the rest of the drain.</returns>
        internal bool CountLifecycleRun(object key, string classId, MergedSchemaEntry entry, string instanceId)
        {
            lifecycleRuns.TryGetValue(key, out int runs);
            lifecycleRuns[key] = ++runs;
            if (runs <= EffectRunsPerDrain)
                return true;
            if (runs == EffectRunsPerDrain + 1)
            {
                Debug.LogException(new NeoEffectCycleException(
                    classId, entry.memberId, instanceId,
                    $"Lifecycle hooks on '{instanceId}' ran {EffectRunsPerDrain} times in one drain and stop until the next one, at '{entry.member?.name}'. Hooks that keep undoing each other's writes keep triggering each other."));
            }
            return false;
        }

        /// <summary>
        /// Runs one hook the drain reached. Its writes commit and its change
        /// callbacks deliver when it returns. A failure is logged, never
        /// thrown (P98 §2.5).
        /// </summary>
        /// <param name="departure">An OnUnload, OnDisable or OnDestroy whose receiver left the data: departed rows win over a replacement.</param>
        internal void RunLifecycleHook(
            NeoClassNode node,
            NeoLifecycleHooks hook,
            NeoMemberNSFunction function,
            string instanceId,
            object?[] args,
            bool departure)
        {
            BeginChangeBatch();
            DepartedReads enclosing = departedReads;
            departedReads = departure ? DepartedReads.Prefer
                : (hook & NeoLifecycleHooks.Data) != 0 ? DepartedReads.None : DepartedReads.Fallback;
            try
            {
                function.Invoke(instanceId, args);
            }
            catch (Exception exception)
            {
                LogLifecycleHookFailure(node, hook, instanceId, exception);
            }
            finally
            {
                departedReads = enclosing;
                EndChangeBatch();
            }
        }

        /// <summary>
        /// Runs a per-frame, application or Start hook as its own outermost
        /// execution. Its writes commit, its change callbacks deliver and the
        /// drain runs before it returns. It runs outside any drain, so it
        /// reads departed rows no more than an effect does (P98 §2.4).
        /// </summary>
        /// <param name="entry">The receiver's entry, read only to log a failure.</param>
        internal void RunOutermostHook(
            NeoLifecycleEntry entry,
            NeoLifecycleHooks hook,
            NeoMemberNSFunction function,
            string instanceId,
            object?[] args)
        {
            HoldGetterChanges();
            BeginChangeBatch();
            try
            {
                function.Invoke(instanceId, args);
            }
            catch (Exception exception)
            {
                entry.LogFailure(hook, exception);
            }
            finally
            {
                try
                {
                    EndChangeBatch();
                }
                finally
                {
                    ReleaseGetterChanges();
                }
            }
        }

        internal static void LogLifecycleHookFailure(NeoClassNode node, NeoLifecycleHooks hook, string instanceId, Exception exception)
        {
            if (NeoScript.NeoScriptErrorClassification.IsLoggedHostFailure(exception))
                return;
            MergedSchemaEntry entry = node.HookMember(hook);
            Debug.LogException(new NeoLifecycleHookException(
                node.Id, entry.memberId, instanceId,
                $"Lifecycle hook '{entry.member?.name}' on '{instanceId}' failed: {exception.Message}",
                exception));
        }

        private void EndLifecycleDrain()
        {
            if (lifecycleRuns.Count != 0)
                lifecycleRuns.Clear();
            if (departedNodes.Count != 0)
                ReleaseDepartedRows();
        }

        /// <summary>Queues a hooked GameObject's move to its current state.</summary>
        internal void QueueUnityTransition(NeoLifecycleEntry entry)
        {
            if (entry.queued || !UnityHooksActive)
                return;
            entry.queued = true;
            pendingUnityEvents.Enqueue(new UnityHookEvent(entry, NeoLifecycleHooks.None, null, default, default));
        }

        /// <summary>Queues a physics message a relay heard, and runs it when the drain may run.</summary>
        internal void QueueUnityMessage(
            NeoLifecycleEntry entry,
            NeoLifecycleHooks message,
            Collider2D other,
            Vector2 normal,
            Vector2 relativeVelocity)
        {
            if (!UnityHooksActive)
                return;
            INeoWorldObjectValue? otherValue = null;
            colliderValues?.TryGetValue(other, out otherValue);
            pendingUnityEvents.Enqueue(new UnityHookEvent(entry, message, otherValue, normal, relativeVelocity));
            DrainScriptRuntime();
        }

        /// <summary>Runs what is pending unless a boundary is open, which runs it when it closes.</summary>
        internal void DrainScriptRuntime()
        {
            if (getterChangeHolds != 0 || !EffectsPending)
                return;
            HoldGetterChanges();
            ReleaseGetterChanges();
        }

        /// <summary>Indexes a collider a renderer hosts for <paramref name="value"/>, so a physics message names it.</summary>
        internal void IndexCollider(Collider2D collider, INeoWorldObjectValue value)
        {
            if (colliderValues is not null && PhysicsHooksActive)
                colliderValues[collider] = value;
        }

        internal void UnindexCollider(Collider2D? collider)
        {
            if (colliderValues is not null && !ReferenceEquals(collider, null))
                colliderValues.Remove(collider);
        }

        /// <summary>
        /// Disposal runs no drain afterward, so every live instance's OnUnload
        /// runs first, while the client is whole. The runtime stops before
        /// they run, so nothing they write starts an instance, queues an
        /// effect or reaches a Unity hook.
        /// </summary>
        private void StopScriptRuntime()
        {
            List<EffectInstance>? unloads = null;
            if (instancesTracked && (schemaHooks & NeoLifecycleHooks.OnUnload) != 0)
                foreach (EffectInstance instance in effectInstances.Values)
                    if (!instance.loadPending && (instance.node.Hooks & NeoLifecycleHooks.OnUnload) != 0)
                        (unloads ??= new List<EffectInstance>()).Add(instance);
            StopEffects();
            pendingUnityEvents.Clear();
            scriptRuntimeStarted = false;
            if (unloads is null)
                return;
            foreach (EffectInstance instance in unloads)
            {
                HoldGetterChanges();
                try
                {
                    RunDataHook(instance, NeoLifecycleHooks.OnUnload, departure: false);
                }
                finally
                {
                    ReleaseGetterChanges();
                }
            }
            lifecycleRuns.Clear();
            DisposeEffectFunctions();
        }
    }
}
