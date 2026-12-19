// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime.NeoScript
{
    internal static class NeoSequenceContract
    {
        internal const string Enumerable = "system_d1413390-a2a6-4137-a8f8-e931da847345";
        internal const string Enumerator = "system_1604985c-2d92-4aca-9fcb-16a667aaaf1a";
        internal const string EnumerableElement = "system_b0cbeea1-21c9-4164-b6de-20f4f3fbbfa2";
        internal const string EnumeratorElement = "system_8c8392fe-41f0-4116-9ac8-e325a187d8aa";
        internal const string GetEnumerator = "system_a14c079d-7999-4125-81e0-8cc7226dbcd6";
        internal const string Current = "system_a4ee2931-f6c6-41cb-8ee9-4fc1b12d97ff";
        internal const string MoveNext = "system_f0c37057-082c-4a23-8c9f-27ea9a17b5be";
        internal const string Dispose = "system_9b9cd079-e20d-47e5-8d86-11080b867fe8";
        internal static readonly TypeInfo Int = new PrimitiveTypeInfo { type = MemberKind.Int, required = true };
    }

    public static partial class NSGetterEvaluator
    {
        internal sealed class SequenceOwners
        {
            private readonly List<NeoClient.SequenceGeneration> owners = new(1);
            private List<NeoClient.SequenceGeneration>? merged;

            internal void Attach(NeoClient.SequenceGeneration group)
            {
                if (group.Live && !owners.Contains(group))
                    owners.Add(group);
            }

            internal void Inherit(SequenceOwners? source)
            {
                if (source is null)
                    return;
                foreach (var group in source.owners)
                    Attach(group);
            }

            internal IReadOnlyList<NeoClient.SequenceGeneration>? Enter(NeoClient client)
            {
                var previous = client.ActiveSequenceOwners;
                if (previous == null)
                {
                    client.ActiveSequenceOwners = owners;
                    return null;
                }
                // A nested cursor normally has just its own getter and its
                // immediate caller. Merge the two without hashing per step.
                if (ReferenceEquals(previous, owners) || ReferenceEquals(previous, merged))
                    return previous;
                merged ??= new List<NeoClient.SequenceGeneration>(previous.Count + owners.Count);
                merged.Clear();
                for (int i = 0; i < previous.Count; i++)
                    if (previous[i].Live)
                        merged.Add(previous[i]);
                foreach (var owner in owners)
                    if (owner.Live && !merged.Contains(owner))
                        merged.Add(owner);
                client.ActiveSequenceOwners = merged;
                return previous;
            }
        }

        internal static void AttachSequenceOwner(object? value, NeoClient.SequenceGeneration? owner)
        {
            if (owner is null)
                return;
            if (value is GeneratorSequence or RangeSequence or QuerySequence or CollectionView && value is ScriptSequence sequence)
                (sequence.Dependencies ??= new()).Attach(owner);
            else if (value is GeneratorCursor or QueryCursor && value is ScriptCursor cursor)
                (cursor.Dependencies ??= new()).Attach(owner);
        }

        // Only read-only generator getters can replay. A function returning
        // the same sequence type may have effects on every enumeration.
        internal static bool CanReplayGenerator(FunctionWithReturnType getter)
        {
            if (getter.generator?.kind != "enumerable")
                return false;
            var layout = getter.scopeLayout ??= new NeoScriptScopeLayout(getter);
            if (!ReferenceEquals(layout.replayInstructions, getter.instructions))
            {
                layout.replayInstructions = getter.instructions;
                layout.replayableGenerator = ReadOnlyScan(getter.instructions, null, null);
                layout.directYields = layout.replayableGenerator && Array.TrueForAll(getter.instructions, op => op is YieldReturnInstruction);
            }
            return layout.replayableGenerator;
        }

        // A caller that can mutate between yields needs a real continuation.
        // Appending to an unread local list cannot affect the source.
        private static bool ReadOnlyScan(Instruction[] instructions, NeoScriptScope? consumer, Context? ctx)
        {
            try
            {
                return ReadOnlyLoop(instructions, consumer, ctx) && !NeoScriptIrWalker.AnyPointer(instructions,
                    pointer => pointer is VariablePointer { variableId: "__context__" }
                        || pointer is not (VariablePointer or ValuePointer or KeyOfPointer or IsCheckPointer
                            or OperationPointer or CallGetterPointer or ForceUnwrapPointer or CoalescePointer));
            }
            catch (NotSupportedException)
            {
                return false;
            }
        }

        private static bool ReadOnlyLoop(Instruction[] instructions, NeoScriptScope? consumer, Context? ctx)
        {
            foreach (var instruction in instructions)
                switch (instruction)
                {
                    case ForEachInstruction loop when consumer == null && ReadOnlyLoop(loop.instructions, null, null):
                    case YieldReturnInstruction or YieldBreakInstruction or BreakInstruction when consumer == null:
                    case ContinueInstruction:
                        break;
                    case CollectionCallInstruction { mutation: CollectionMutationKind.Add, target: { pointer: VariablePointer local, typeInfo.type: MemberKind.List } }
                        when consumer != null && (consumer.ReadLocalList(local) is { Read: false }
                            || consumer.TryReadOwnValue(local, out var held) && held is object?[] { Length: 0 } empty
                                && !NeoGeneratedTypesSupport.TryGetDetachedCollectionOrigin(empty, out _)
                                && FindRowReference(empty, ctx!, observe: false) == null):
                        break;
                    case IfInstruction conditional:
                        foreach (var branch in conditional.branches)
                            if (!ReadOnlyLoop(branch.instructions, consumer, ctx))
                                return false;
                        if (conditional.elseInstructions != null && !ReadOnlyLoop(conditional.elseInstructions, consumer, ctx))
                            return false;
                        break;
                    default:
                        return false;
                }
            return true;
        }

        internal static void ConsumeImmediately(object? cursor, ForEachInstruction? loop = null,
            NeoScriptScope? scope = null, Context? ctx = null, bool scoped = false)
        {
            if (cursor is not GeneratorCursor generator)
                return;
            generator.Immediate = loop == null || ReadOnlyScan(loop.instructions, scope, ctx);
            // The cursor belongs to this foreach. A non-suspending loop
            // closes it before the caller can reclaim any temporary rows.
            generator.Scoped = scoped && ctx?.allocationTracker.ActiveExecutionCount > 0;
        }

        internal static void TrackSequenceGetter(NeoClient client, object? value, FunctionWithReturnType getter,
            NeoClient.GetterMemoKey key, NeoClient.GetterCaptureFrame reads)
        {
            bool replayable = value is GeneratorSequence && CanReplayGenerator(getter);
            var owner = client.MemoizeSequenceReads(key, reads, replayable ? getter.instructions : null);
            if (owner != null && replayable && value is GeneratorSequence generator)
            {
                generator.capture.Generation = owner;
                generator.capture.Entry = client.SequenceEntry(key);
                if (generator.capture.Entry?.sequenceValues != null && !client.WatchesGetters(key.rowId))
                    return;
            }
            AttachSequenceOwner(value, owner);
        }

        private static object? DispatchSequenceGetter(string memberId, object? receiver, FunctionWithReturnType getter,
            RowReference receiverRef, Context ctx, TypeInfo[]? typeArguments, IReadOnlyList<string> stack)
        {
            NeoClient client = ctx.client;
            var enclosing = client.BeginGetterReadCapture(edges: false);
            object? result = null;
            try
            {
                result = EvaluateGetterFrame(memberId, receiver, ctx, getter, typeArguments, null, null, stack: stack);
                return result;
            }
            finally
            {
                var capture = client.EndGetterReadCapture(enclosing);
                TrackSequenceGetter(client, result, getter, GetterMemoKeyOf(receiverRef, memberId, ctx), capture);
            }
        }

        internal abstract class ScriptSequence
        {
            internal readonly NeoClient Owner;
            internal readonly TypeInfo ElementType;
            internal SequenceOwners? Dependencies;

            protected ScriptSequence(NeoClient owner, TypeInfo elementType)
            {
                Owner = owner;
                ElementType = elementType;
            }

            internal ScriptCursor GetEnumerator(Context ctx)
            {
                RequireSequenceClient(Owner, ctx);
                var previous = ctx.client.ActiveSequenceOwners;
                Dependencies?.Enter(ctx.client);
                try
                {
                    ScriptCursor cursor = CreateCursor(ctx);
                    if (Dependencies is not null)
                        (cursor.Dependencies ??= new()).Inherit(Dependencies);
                    return cursor;
                }
                finally
                {
                    ctx.client.ActiveSequenceOwners = previous;
                }
            }

            protected abstract ScriptCursor CreateCursor(Context ctx);
        }

        internal abstract class ScriptCursor
        {
            private enum CursorState
            {
                NotStarted, Running, Yielded, Completed, Disposed
            }
            private CursorState state;
            private object? current;
            internal readonly NeoClient Owner;
            internal readonly TypeInfo ElementType;
            internal SequenceOwners? Dependencies;

            protected ScriptCursor(NeoClient owner, TypeInfo elementType)
            {
                Owner = owner;
                ElementType = elementType;
            }

            internal bool MoveNext(Context ctx)
            {
                RequireSequenceClient(Owner, ctx);
                if (state == CursorState.Running)
                    throw new NSGetterRuntimeError("Cannot advance a cursor while it is already running.");
                if (state is CursorState.Completed or CursorState.Disposed)
                    return false;
                state = CursorState.Running;
                var previous = ctx.client.ActiveSequenceOwners;
                Dependencies?.Enter(ctx.client);
                try
                {
                    if (Advance(ctx, out current))
                    {
                        state = CursorState.Yielded;
                        return true;
                    }
                    state = CursorState.Completed;
                    current = null;
                    Release();
                    Dependencies = null;
                    return false;
                }
                catch
                {
                    state = CursorState.Completed;
                    current = null;
                    Release();
                    throw;
                }
                finally
                {
                    ctx.client.ActiveSequenceOwners = previous;
                }
            }

            internal object? Current(Context ctx)
            {
                RequireSequenceClient(Owner, ctx);
                if (state != CursorState.Yielded && !(ExternalPosition && state == CursorState.NotStarted))
                    throw new NSGetterRuntimeError("Current requires a cursor positioned on a yielded value.");
                if (!ExternalPosition)
                    return current;
                var previous = ctx.client.ActiveSequenceOwners;
                Dependencies?.Enter(ctx.client);
                try
                {
                    return ReadCurrent(ctx);
                }
                finally
                {
                    ctx.client.ActiveSequenceOwners = previous;
                }
            }

            protected virtual bool ExternalPosition => false;
            protected virtual object? ReadCurrent(Context ctx) => current;

            internal void Dispose(Context ctx)
            {
                RequireSequenceClient(Owner, ctx);
                if (state == CursorState.Running)
                    throw new NSGetterRuntimeError("Cannot dispose a cursor while it is running.");
                if (state == CursorState.Disposed)
                    return;
                var previous = ctx.client.ActiveSequenceOwners;
                Dependencies?.Enter(ctx.client);
                state = CursorState.Disposed;
                current = null;
                try
                {
                    Close(ctx);
                }
                finally
                {
                    ctx.client.ActiveSequenceOwners = previous;
                    Release();
                    Dependencies = null;
                }
            }

            internal void Abandon()
            {
                state = CursorState.Disposed;
                current = null;
                Release();
                Dependencies = null;
            }

            protected abstract bool Advance(Context ctx, out object? value);
            protected virtual void Close(Context ctx)
            {
            }
            protected virtual void Release()
            {
            }
        }

        internal static object CreateGenerator(FunctionWithReturnType body, NeoScriptScope scope, Context ctx)
        {
            // The generator already holds its receiver and rebinds the other
            // two frame parameters on resume. Capture only additional locals.
            bool receiverOnly = scope.Parent == null && scope.LocalBindingCount == 3
                && scope.ContainsLocal("__root__") && scope.ContainsLocal("__context__")
                && scope.TryGetValue("__this__", out var self) && ReferenceEquals(self, ctx.thisValue)
                && self is NeoObjectRecord { HasLocalFields: false } && !ctx.client.HoldsScriptAliases
                && FindRowReference(self, ctx) is { ownership: not NeoValueOwnership.Session };
            var capture = new GeneratorCapture(body, receiverOnly ? null : scope.Materialize(), ctx.thisValue, ctx.rootValue,
                ctx.functionTypeArguments is { } arguments ? (TypeInfo[])arguments.Clone() : null,
                CloseContextType(body.generator!.elementType, ctx));
            if (capture.Bindings != null)
                ctx.allocationTracker.MarkCaptured(capture.Bindings, ctx);
            return body.generator.kind == "enumerable"
                ? new GeneratorSequence(ctx.client, capture)
                : new GeneratorCursor(ctx.client, capture);
        }

        private sealed class GeneratorCapture
        {
            internal NeoClient.SequenceGeneration? Generation;
            internal NeoClient.GetterMemoEntry? Entry;
            internal bool PrepareReplay(Context ctx) => Entry != null && Generation is { Live: true, volatileSource: false }
                && ReferenceEquals(Generation.replayBody, Body.instructions) && ctx.client.PrepareSequenceReplay(Entry)
                && Entry.key.readOwnership == ctx.valueOwnership;

            internal readonly FunctionWithReturnType Body;
            internal readonly Dictionary<string, object?>? Bindings;
            internal readonly object? Receiver;
            internal readonly object? Root;
            internal readonly bool DynamicRoot;
            internal readonly TypeInfo[]? TypeArguments;
            internal readonly TypeInfo ElementType;
            internal GeneratorCapture(FunctionWithReturnType body, Dictionary<string, object?>? bindings,
                object? receiver, object? root, TypeInfo[]? typeArguments, TypeInfo elementType)
            {
                Body = body;
                Bindings = bindings;
                // Dialogue context is obtained from the caller on each operation.
                Bindings?.Remove("__context__");
                Bindings?.Remove("__root__");
                Receiver = receiver;
                DynamicRoot = NeoScriptValueMarshaller.IsContextRoot(root);
                Root = DynamicRoot ? null : root;
                TypeArguments = typeArguments;
                ElementType = elementType;
            }
        }

        private sealed class GeneratorSequence : ScriptSequence
        {
            internal readonly GeneratorCapture capture;
            internal GeneratorSequence(NeoClient owner, GeneratorCapture capture) : base(owner, capture.ElementType)
            {
                this.capture = capture;
            }
            protected override ScriptCursor CreateCursor(Context ctx) => new GeneratorCursor(Owner, capture);
        }

        private sealed class GeneratorCursor : ScriptCursor
        {
            private GeneratorCapture? capture;
            private NeoScriptExecutor.GeneratorExecution? execution;
            private NeoScriptScope? scope;
            internal GeneratorCursor(NeoClient owner, GeneratorCapture capture) : base(owner, capture.ElementType)
            {
                this.capture = capture;
            }

            internal bool Immediate;
            internal bool Scoped;
            // Keep large streams lazy with bounded speculation, even for nested loops.
            private const int ReplayLimit = 4096;
            private List<object?>? recording;
            private List<object?>? replay;
            private int position;

            protected override bool Advance(Context ctx, out object? value)
            {
                var entry = capture!.Entry;
                bool eligible = capture.PrepareReplay(ctx);
                if (scope == null && replay == null && eligible)
                {
                    if (entry!.sequenceValues == null)
                        recording = new List<object?>();
                    // An empty scan completes before control can return to a mutating caller.
                    else if (entry.sequenceValues.Count == 0 || Immediate || capture.Body.scopeLayout!.directYields)
                    {
                        replay = entry.sequenceValues;
                        Owner.ReplayGetterReads(entry);
                    }
                }
                if (replay != null)
                {
                    if (eligible)
                    {
                        if (position == replay.Count)
                        {
                            value = null;
                            return false;
                        }
                        value = replay[position];
                        if (value is not RowReference row)
                        {
                            position++;
                            return true;
                        }
                        if (Owner.ReadReplayReference(row.valueId, ref row.node, row.ownership) is { IsRemoved: false } stored)
                        {
                            value = UnwrapMemoizedRow(stored, ctx, row);
                            position++;
                            return true;
                        }
                    }
                    // Only consecutive, unconditional yields can resume by
                    // instruction index. A conditional may have changed truth.
                    replay = null;
                    if (position != 0 && !capture.Body.scopeLayout!.directYields)
                        throw new NSGetterRuntimeError("The source changed during a read-only enumeration.");
                }
                if (!eligible)
                    recording = null;
                bool yielded = AdvanceBody(ctx, out value);
                if (recording != null && capture.PrepareReplay(ctx))
                {
                    if (!yielded)
                        entry!.sequenceValues ??= recording;
                    else if (recording.Count == ReplayLimit)
                    {
                        capture.Generation!.volatileSource = true;
                        recording = null;
                    }
                    else if (value is null or bool or int or double or float or long or string)
                        recording.Add(value);
                    else if (value is NeoObjectRecord { HasLocalFields: false } && FindRowReference(value, ctx) is { } reference)
                        recording.Add(reference);
                    else
                        recording = null;
                }
                else
                    recording = null;
                return yielded;
            }

            private bool AdvanceBody(Context ctx, out object? value)
            {
                if (scope is null)
                {
                    execution = NeoScriptExecutor.GeneratorExecution.Rent(capture!.Body, ElementType);
                    execution.ResumeAt(position, Immediate);
                    scope = execution.Scope;
                    if (capture.Bindings == null)
                        scope.SetLocal("__this__", capture.Receiver);
                    else
                        foreach (var binding in capture.Bindings)
                            scope.SetLocal(binding.Key, binding.Value);
                    if (!Scoped)
                        scope.RetainBindings(execution.Retention);
                }
                bool yielded = Operate(ctx, false);
                value = yielded ? execution!.Current : null;
                return yielded;
            }

            protected override void Close(Context ctx)
            {
                if (execution is not null)
                    Operate(ctx, true);
            }

            private bool Operate(Context ctx, bool closing)
            {
                GeneratorCapture captured = capture!;
                object? callerRoot = ctx.rootValue;
                Context? previousContext = ctx.client.ActiveScriptContext;
                int frame = ctx.EnterThis(captured.Receiver);
                bool tracking = false, writing = false, tracing = false;
                var previousRetention = ctx.allocationTracker.ActiveGeneratorRetention;
                if (!Scoped)
                {
                    execution!.Retention.ParentActive = previousRetention;
                    ctx.allocationTracker.ActiveGeneratorRetention = execution.Retention;
                }
                try
                {
                    ctx.BindRoot(captured.DynamicRoot ? NeoScriptValueMarshaller.ResolveRoot(ctx.client, ctx) : captured.Root);
                    ctx.BindFunctionTypeArguments(captured.TypeArguments);
                    scope!.BindGeneratorFrame(ctx.rootValue, ctx.contextValue);
                    NeoScriptExecutor.PrepareFunctionContext(ctx, NeoScriptExecutionOptions.ForImmediate(ctx.client), frame);
                    // A nested scan already belongs to the caller's transaction
                    // and allocation lifetime. An escaped cursor owns each resume.
                    if (!ReferenceEquals(previousContext, ctx) || ctx.allocationTracker.ActiveExecutionCount == 0
                        || !ctx.client.InScriptWrites)
                    {
                        ctx.allocationTracker.EnterExecution();
                        tracking = true;
                        ctx.client.EnterScriptWrites();
                        writing = true;
                        ctx.client.ActiveScriptContext = ctx;
                    }
                    ctx.trace.Push(captured.Body);
                    tracing = true;
                    if (closing)
                        execution!.Close(ctx);
                    else if (execution!.Run(ctx).IsYielded)
                    {
                        if (!Scoped)
                            execution.MarkRetained(ctx);
                        return true;
                    }
                    return false;
                }
                finally
                {
                    if (!Scoped)
                    {
                        ctx.allocationTracker.ActiveGeneratorRetention = previousRetention;
                        execution!.Retention.ParentActive = null;
                    }
                    scope!.ClearGeneratorFrame();
                    if (tracing)
                        ctx.trace.Pop();
                    try
                    {
                        try
                        {
                            if (tracking)
                                ctx.allocationTracker.ExitExecution(ctx.client, ctx, default);
                        }
                        finally
                        {
                            if (writing)
                                ctx.client.ExitScriptWrites();
                        }
                    }
                    finally
                    {
                        ctx.client.ActiveScriptContext = previousContext;
                        ctx.BindRoot(callerRoot);
                        ctx.ExitFunction(frame);
                    }
                }
            }

            protected override void Release()
            {
                recording = null;
                replay = null;
                execution?.Abandon();
                execution = null;
                scope = null;
                capture = null;
            }
        }

        private sealed class RangeSequence : ScriptSequence
        {
            private readonly long start;
            private readonly long end;
            internal RangeSequence(NeoClient owner, long start, long end) : base(owner, NeoSequenceContract.Int)
            {
                this.start = start;
                this.end = end;
            }
            protected override ScriptCursor CreateCursor(Context ctx) => new RangeCursor(Owner, start, end);
        }

        private sealed class RangeCursor : ScriptCursor
        {
            private long next;
            private readonly long end;
            internal RangeCursor(NeoClient owner, long start, long end) : base(owner, NeoSequenceContract.Int)
            {
                next = start;
                this.end = end;
            }
            protected override bool Advance(Context ctx, out object? value)
            {
                if (next >= end)
                {
                    value = null;
                    return false;
                }
                value = (double)next++;
                return true;
            }
        }

        private sealed class ScriptCollectionCursor : ScriptCursor
        {
            private CollectionSnapshot? leased = CollectionSnapshot.Rent();
            private CollectionSnapshot snapshot => leased!;
            private readonly LookupMember? slotLookup;
            private readonly TypeInfo? slotTarget;
            private int index;
            internal bool Values => snapshot.Values;
            internal object? Raw => snapshot.Raw(index - 1);
            internal ScriptCollectionCursor(object? collection, TypeInfo elementType, Context ctx) : base(ctx.client, elementType)
            {
                snapshot.Begin(collection, ctx);
                // A query reads a Lookup of slot references as a direct query does.
                slotTarget = SlotSelection(FindRowReference(collection, ctx), ctx, out slotLookup);
            }
            protected override bool Advance(Context ctx, out object? value)
            {
                if (!snapshot.MoveNext(ref index))
                {
                    value = null;
                    return false;
                }
                if (slotTarget is not null && snapshot.Raw(index) is string id)
                    value = SlotReferenceOf(id, slotLookup!, slotTarget);
                else
                    value = snapshot.Resolve(index, ctx);
                index++;
                return true;
            }
            protected override void Release()
            {
                leased?.Return();
                leased = null;
            }
        }

        private static void RequireSequenceClient(NeoClient owner, Context ctx)
        {
            if (owner.IsDisposed)
                throw new ObjectDisposedException(nameof(NeoClient));
            if (!ReferenceEquals(owner, ctx.client))
                throw new NSGetterRuntimeError("A sequence belongs to a different project client.");
        }

        private static readonly CallFunctionPointer AcquireCall = SequenceCall("GetEnumerator");
        private static readonly CallFunctionPointer MoveCall = SequenceCall("MoveNext");
        private static readonly CallFunctionPointer DisposeCall = SequenceCall("Dispose");

        private static CallFunctionPointer SequenceCall(string key) => new()
        {
            type = PointerKind.CallFunction,
            memberKey = key,
            args = Array.Empty<Pointer>(),
            callSiteId = "$sequence:" + key,
            receiver = CallReceiver.Instance(new VariablePointer { type = PointerKind.Variable, variableId = "$sequence" }),
        };

        // An authored GetEnumerator that only returns this.Items.GetEnumerator()
        // reads the same tracked collection as a direct foreach. Check the dispatched
        // body and field so an override with its own work still makes the scan volatile.
        private static bool ForwardsCollectionCursor(string? classId, NeoResolvedNSFunction? function, NeoClient client) =>
            function?.ArgumentTypes.Length == 0
            && function.Action is { generator: null, instructions: { Length: 1 } body }
            && body[0] is ReturnInstruction { pointer: SequenceConversionPointer { operation: "getEnumerator", pointer: KeyOfPointer field } }
            && IsThis(field.keyOf.pointer)
            && StoredFieldOnThis(field, classId, client) is ListMember or DictionaryMember;

        private static object? InvokeSequenceMember(object? receiver, CallFunctionPointer call, Context ctx)
        {
            CallSiteTarget? target = ResolveCallTarget(call, receiver, ctx);
            if (ctx.client.ActiveSequenceOwners != null
                && target?.memberId?.StartsWith("system_", StringComparison.Ordinal) != true
                && target?.forwardsCollectionCursor != true)
                ctx.client.ObserveVolatileSequence();
            if (target?.function is { } function)
                return NeoNSFunctionRuntime.InvokeImmediate(ctx.client, function, receiver, Array.Empty<object?>(), ctx);
            if (target?.native is not null)
                return InvokeNativeFunction(target.memberId, target.nativeFunction, receiver, Array.Empty<object?>(), ctx);
            throw new NSGetterRuntimeError($"Sequence member '{call.memberKey}' could not be resolved on its receiver.");
        }

        internal static object? AcquireSequenceCursor(object? value, TypeInfo elementType, Context ctx)
        {
            if (value is ScriptSequence sequence)
            {
                if (ctx.client.ActiveSequenceOwners != null && sequence is not GeneratorSequence { capture.Generation.Live: true })
                    ctx.client.ObserveVolatileSequence();
                return sequence.GetEnumerator(ctx);
            }
            if (value is ScriptCursor)
                throw new NSGetterRuntimeError("An IEnumerator is not an IEnumerable. Advance it directly or collect it into a List.");
            if (FindRowClassIdByReference(value, ctx) is not null)
                return InvokeSequenceMember(value, AcquireCall, ctx);
            if (elementType is not PrimitiveTypeInfo
                && (ctx.functionTypeArguments is { Length: > 0 } || NeoNSFunctionRuntime.ContainsGeneric(elementType)))
                elementType = CloseContextType(elementType, ctx);
            return new ScriptCollectionCursor(value, elementType, ctx);
        }

        internal static bool AdvanceSequenceCursor(object? value, Context ctx)
        {
            if (value is ScriptCursor cursor)
                return cursor.MoveNext(ctx);
            return InvokeSequenceMember(value, MoveCall, ctx) is bool result
                ? result : throw new NSGetterRuntimeError("MoveNext must return bool.");
        }

        internal static object? ReadSequenceCurrent(object? value, Context ctx)
        {
            if (value is ScriptCursor cursor)
                return cursor.Current(ctx);
            object? result = DispatchSchemaMember(value, "Current", ctx);
            return Dispatched(result) ? result : throw new NSGetterRuntimeError("The cursor has no Current member.");
        }

        internal static void DisposeSequenceCursor(object? value, Context ctx)
        {
            if (value is ScriptCursor cursor)
                cursor.Dispose(ctx);
            else
                InvokeSequenceMember(value, DisposeCall, ctx);
        }

        internal static T TagSequenceCollection<T>(T value, TypeInfo? type, Context ctx) where T : class =>
            CollectionElementOf(type) is null ? value : TagSequenceCollectionType(value, type!, ctx);

        /// <summary>
        /// A collection the runtime builds keeps its type from birth, as a
        /// literal does, so a later variance conversion has a record to keep.
        /// </summary>
        private static T CreatedCollection<T>(T value, MemberKind kind, TypeInfo? entry, Context ctx, string? keyEnumId = null, TypeInfo? keyTypeInfo = null) where T : class =>
            entry is null or UnknownTypeInfo
                ? value
                : TagSequenceCollectionType(value, new CollectionTypeInfo { type = kind, required = true, keyEnumId = keyEnumId, keyTypeInfo = keyTypeInfo, entryTypeInfo = entry }, ctx);

        /// <summary>A query source's element type; null when it has none.</summary>
        private static TypeInfo? QueryElementType(object? source, Context ctx) => source switch
        {
            EnumerableQuery query => query.ElementType,
            ScriptSequence sequence => sequence.ElementType,
            _ => SequenceCollectionElement(source, ctx),
        };

        /// <summary>A List, Set, Dictionary or Lookup type's element; null for any other type.</summary>
        private static TypeInfo? CollectionElementOf(TypeInfo? type) => type switch
        {
            CollectionTypeInfo collection => collection.entryTypeInfo,
            LookupTypeInfo lookup => lookup.entryTypeInfo,
            FunctionArgumentTypeInfo argument when argument.type is MemberKind.List
                or MemberKind.Set or MemberKind.Dictionary or MemberKind.Lookup => argument.entryTypeInfo,
            _ => null,
        };

        /// <summary>
        /// A collection type as its value holds it: List, Set or Dictionary
        /// with its key and element, a Lookup as the Set it reads as. Null
        /// for any other type.
        /// </summary>
        private static CollectionTypeInfo? CollectionRuntimeType(TypeInfo type) => NeoTypeRules.Plain(type) switch
        {
            CollectionTypeInfo { type: MemberKind.List or MemberKind.Set or MemberKind.Dictionary } collection => new CollectionTypeInfo
            {
                type = collection.type,
                required = true,
                keyEnumId = collection.keyEnumId,
                keyTypeInfo = collection.keyTypeInfo,
                entryTypeInfo = collection.entryTypeInfo,
            },
            LookupTypeInfo lookup => new CollectionTypeInfo { type = MemberKind.Set, required = true, entryTypeInfo = lookup.entryTypeInfo },
            _ => null,
        };

        internal static object SequenceCollectionIdentity(object value) =>
            value is object?[] array && runtimeLists.Find(array) is { } identity
                ? identity.origin : value;

        // A pooled array gives up its list identity on return. The tag
        // belongs to that identity, never to the reusable array.
        internal struct SequenceTag
        {
            private object? owner;
            private TypeInfo? type;

            internal TypeInfo? GetOrSet(NeoClient client, TypeInfo? declared)
            {
                if (owner == null && declared != null)
                {
                    owner = client.SequenceTypeOwner;
                    type = declared;
                }
                return ReferenceEquals(owner, client.SequenceTypeOwner) ? type : null;
            }
        }

        // Keep foreign collections and cross-client aliases independent.
        internal static TypeInfo? SequenceType(object value, NeoClient client, TypeInfo? declared = null)
        {
            var key = CollectionTypeKey(value);
            var held = key switch
            {
                RuntimeListIdentity list => list.sequenceTag.GetOrSet(client, declared),
                RuntimeSet set => set.sequenceTag.GetOrSet(client, declared),
                RuntimeDictionary map => map.sequenceTag.GetOrSet(client, declared),
                _ => null,
            };
            if (held != null)
                return held;
            if (declared == null)
                return client.SequenceCollectionTypes?.Find(key);
            (client.SequenceCollectionTypes ??= new()).Add(key, declared);
            return declared;
        }

        private static object CollectionTypeKey(object value) =>
            value is object?[] array && runtimeLists.Find(array) is { } identity
                ? identity : value;

        private static T TagSequenceCollectionType<T>(T value, TypeInfo type, Context ctx) where T : class
        {
            if (SequenceType(value, ctx.client) is not null)
                return value;
            if (value is object?[] { Length: 0 } empty && ReferenceEquals(empty, Array.Empty<object?>()))
                value = (T)(object)NewCollectionEntries(0);
            // Type metadata needs stable identity even for a fresh literal.
            // Only bindings/captures mark it shared with another holder.
            if (value is object?[] list)
                runtimeLists.GetValue(list, array => new RuntimeListIdentity(array));
            if (NeoNSFunctionRuntime.ContainsGeneric(type)
                && ctx.functionTypeArguments is null
                && (ctx.thisValue is null || NeoNSFunctionRuntime.ResolveReceiverGenericEnv(ctx.client, ctx.thisValue, ctx, "Collection element").Count == 0))
                return value;
            if (CollectionRuntimeType(CloseContextType(type, ctx)) is { } closed)
                SequenceType(value, ctx.client, closed);
            return value;
        }

        /// <summary>
        /// A collection's held element, else a derived collection's entry
        /// member type.
        /// </summary>
        private static TypeInfo? SequenceCollectionElement(object? value, Context ctx)
        {
            if (value is null)
                return null;
            if (HeldCollectionType(value, ctx) is { } held)
                return CollectionElementOf(held);
            if (CollectionEntryMember(value, ctx) is { } member)
                return NeoNSFunctionRuntime.TypeInfoFromBindingMember(ctx.client, member,
                    new Dictionary<string, NeoGenericEnvEntry>(), new HashSet<string>());
            return null;
        }

        /// <summary>
        /// P127 §4.8. A held collection type tests as the compiler converts it:
        /// a <c>List&lt;ItemCrit&gt;</c> is a <c>List&lt;Crit&gt;</c>, and a value
        /// element matches only itself.
        /// </summary>
        private static bool RecordedTypeMatches(TypeInfo recorded, CollectionTypeInfo target, Context ctx) =>
            NeoNSFunctionRuntime.ContainsGeneric(recorded) || NeoNSFunctionRuntime.ContainsGeneric(target)
                ? RuntimeTypesEqual(recorded, target)
                : NeoInterfaceDispatch.Of(ctx.client).HeldCollectionConverts(RuntimeTypeOf(recorded), RuntimeTypeOf(target));

        /// <summary>A collection's held runtime type; null for any other value.</summary>
        private static TypeBinding? RecordedCollectionType(object value, Context ctx) =>
            HeldCollectionType(value, ctx) is { } held ? HeldTypeOf(held) : null;

        /// <summary>
        /// The type a widened collection recorded, else a stored collection's
        /// own member type. A stored collection reached raw, such as a host
        /// view passed as <c>IEnumerable</c>, has no record.
        /// </summary>
        private static TypeInfo? HeldCollectionType(object value, Context ctx)
        {
            if (SequenceType(value, ctx.client) is { } recorded)
                return recorded;
            // A stored dictionary and a class row are both records; the row's member tells them apart.
            if (value is not (object?[] or LocalList or RuntimeSet or IDictionary<string, object?>) || value is NeoScriptObject)
                return null;
            return FindRowReference(value, ctx, observe: false)?.HeldType(ctx.client);
        }

        /// <summary>
        /// A stored collection's own type: its member's kind and key, and its
        /// entry under the owner's bindings. Null for any other row, and for
        /// one whose entry stays open.
        /// </summary>
        private static CollectionTypeInfo? StoredCollectionType(RowReference row, NeoClient client)
        {
            Json.Member? member = row.CollectionMember(client);
            switch (member)
            {
                case EnumMember { Selection: NeoMemberSelectionKind.Multi } enumSet:
                    return SetOf(new EnumTypeInfo { type = MemberKind.Enum, required = true, enumId = enumSet.enumId });
                case DialogueLookupMember { Selection: NeoMemberSelectionKind.Multi }:
                    return SetOf(new PrimitiveTypeInfo { type = MemberKind.String, required = true });
                case LookupMember { Selection: NeoMemberSelectionKind.Multi } lookup:
                    if (lookup.declaredTypeInfo is { } declared && NeoNSFunctionRuntime.ContainsGeneric(declared))
                        return null;
                    return CollectionRuntimeType(NeoNSFunctionRuntime.TypeInfoFromBindingMember(client, lookup,
                        NeoGenericResolution.EmptyEnv, new HashSet<string>())) is { } set
                        ? SetOf(set.entryTypeInfo is ReferenceTypeInfo reference ? reference.targetTypeInfo : set.entryTypeInfo)
                        : null;
                case ListMember or DictionaryMember when row.EntryMember(client) is { } entry and not GenericMember:
                    TypeInfo entryType = NeoNSFunctionRuntime.TypeInfoFromBindingMember(client, entry,
                        entry.ownerEnvironment ?? NeoGenericResolution.EmptyEnv, new HashSet<string>());
                    if (NeoNSFunctionRuntime.ContainsGeneric(entryType))
                        return null;
                    return new CollectionTypeInfo
                    {
                        type = member.kind,
                        required = true,
                        keyEnumId = (member as DictionaryMember)?.keyEnumId,
                        keyTypeInfo = member is DictionaryMember { keyMemberId: not null } dictionary
                            ? NeoTypeBindings.ToTypeInfo(DictionaryKeyType(dictionary, client,
                                client.ReadValue(row.ownership, row.valueId, ref row.node))) : null,
                        entryTypeInfo = entryType,
                    };
                default:
                    return null;
            }
        }

        private static CollectionTypeInfo SetOf(TypeInfo entry) =>
            new()
            {
                type = MemberKind.Set,
                required = true,
                entryTypeInfo = entry
            };

        internal static bool IsIntrinsicSequence(object? value, TypeInfo type, Context ctx)
        {
            string? interfaceId = type switch
            {
                InterfaceTypeInfo protocol => protocol.interfaceId,
                FunctionArgumentTypeInfo argument when argument.type == MemberKind.Interface => argument.interfaceId,
                _ => null,
            };
            Dictionary<string, TypeInfo>? arguments = type switch
            {
                InterfaceTypeInfo protocol => protocol.typeArguments,
                FunctionArgumentTypeInfo argument => argument.typeArguments,
                _ => null,
            };
            string key;
            TypeInfo? element;
            if (value is not null && interfaceId is not null && arguments is not null && NeoCollectionContract.IsCollection(interfaceId))
                return CollectionMatches(value, interfaceId, arguments, ctx);
            if (interfaceId == NeoSequenceContract.Enumerable)
            {
                key = NeoSequenceContract.EnumerableElement;
                element = value is ScriptSequence sequence ? sequence.ElementType : SequenceCollectionElement(value, ctx);
            }
            else if (interfaceId == NeoSequenceContract.Enumerator)
            {
                key = NeoSequenceContract.EnumeratorElement;
                element = (value as ScriptCursor)?.ElementType;
            }
            else
                return false;
            return element is not null && arguments is { Count: 1 }
                && arguments.TryGetValue(key, out var expected)
                && SequenceElementConverts(HeldEntryType(element), HeldEntryType(CloseContextType(expected, ctx)), ctx);
        }

        /// <summary>
        /// An entry type as its value holds it: a reference as its target and
        /// a Lookup as the Set it reads as, at every level.
        /// </summary>
        private static TypeInfo HeldEntryType(TypeInfo type)
        {
            if (type is ReferenceTypeInfo reference)
                return HeldEntryType(reference.targetTypeInfo);
            if (CollectionRuntimeType(type) is not { } held)
                return type;
            held.required = type.required;
            held.entryTypeInfo = HeldEntryType(held.entryTypeInfo);
            return held;
        }

        /// <summary>P127 §4.8. A sequence's element converts to the expected one at the interface's parameter.</summary>
        private static bool SequenceElementConverts(TypeInfo element, TypeInfo expected, Context ctx)
        {
            if (RuntimeTypesEqual(element, expected))
                return true;
            if (NeoNSFunctionRuntime.ContainsGeneric(element) || NeoNSFunctionRuntime.ContainsGeneric(expected))
                return false;
            return NeoInterfaceDispatch.Of(ctx.client).SequenceElementConverts(RuntimeTypeOf(element), RuntimeTypeOf(expected));
        }

        internal static bool TrySequenceCall(CallFunctionPointer call, object? receiver, Context ctx, out object? value)
        {
            value = null;
            if (call.memberId == NeoSequenceContract.GetEnumerator && receiver is ScriptSequence sequence)
            {
                value = sequence.GetEnumerator(ctx);
                return true;
            }
            if (call.memberId == NeoSequenceContract.GetEnumerator && SequenceCollectionElement(receiver, ctx) is { } element)
            {
                value = AcquireSequenceCursor(receiver, element, ctx);
                return true;
            }
            if (receiver is ScriptCursor cursor)
            {
                if (call.memberId == NeoSequenceContract.MoveNext)
                {
                    value = cursor.MoveNext(ctx);
                    return true;
                }
                if (call.memberId == NeoSequenceContract.Dispose)
                {
                    cursor.Dispose(ctx);
                    return true;
                }
            }
            return false;
        }

        private static object? RetainSequenceCollectionType(object? value, TypeInfo type, Context ctx)
        {
            if (type is TupleTypeInfo tupleType && value is RuntimeTuple tuple)
            {
                object?[]? replacements = null;
                for (int index = 0; index < tuple.Count; index++)
                {
                    object? retained = RetainSequenceCollectionType(tuple[index], tupleType.elements[index].typeInfo, ctx);
                    if (!ReferenceEquals(retained, tuple[index]))
                    {
                        if (replacements is null)
                        {
                            replacements = new object?[tuple.Count];
                            for (int slot = 0; slot < tuple.Count; slot++)
                                replacements[slot] = tuple[slot];
                        }
                        replacements[index] = retained;
                    }
                }
                return replacements is null ? tuple : new RuntimeTuple(replacements, tuple.TypeInfo, literal: tuple.Literal);
            }
            if (value is NeoObjectRecord or NeoScriptObject)
                return value;
            if (value is not (object?[] or LocalList or RuntimeSet or IDictionary<string, object?>))
                return value;
            return TagSequenceCollection(value, CloseContextType(type, ctx), ctx);
        }

        private sealed class EnumerableQuery
        {
            // Settable only for a call site's scratch query, which no script
            // value ever holds (see ContainsInConversion).
            internal object? Source;
            internal TypeInfo ElementType;
            internal EnumerableQuery(object? source, TypeInfo elementType)
            {
                Source = source;
                ElementType = elementType;
            }
        }

        // Normalize built-in List query inputs to the common enumerable protocol.
        private static object? ListQueryReceiver(object? source, Context ctx) =>
            source is object?[]? QueryEnumerable(source, ctx) : source;

        private static EnumerableQuery QueryEnumerable(object? source, Context ctx) =>
            source as EnumerableQuery ?? new EnumerableQuery(source,
                source is ScriptSequence sequence ? sequence.ElementType :
                SequenceCollectionElement(source, ctx) ?? new UnknownTypeInfo { required = true });

        private static object? EvalSequenceConversion(SequenceConversionPointer conversion, NeoScriptScope scope, Context ctx)
        {
            object? source = EvalPointer(conversion.pointer, scope, ctx);
            if (conversion.optional && source is null)
                return null;
            if (conversion.operation is "retainCollectionType" or "readOnlyView" or "mutableView" or "dictionaryPairs")
            {
                source = RetainSequenceCollectionType(source, conversion.collectionType!, ctx);
                if (source is null || conversion.operation == "retainCollectionType")
                    return source;
                if (HeldCollectionType(source, ctx) is not CollectionTypeInfo collection)
                    throw new NSGetterRuntimeError("Expected a collection for a live view.");
                bool writable = conversion.operation == "mutableView";
                if (writable && (CollectionRuntimeType(CloseContextType(conversion.collectionType!, ctx)) is not { } declared
                    || !RuntimeTypesEqual(collection, declared)))
                    throw new NSGetterRuntimeError("A mutable view requires the collection's exact type.", NeoErrorContract.NeoInvalidCastError);
                return new CollectionView(ctx.client, source, collection, !writable);
            }
            if (conversion.operation == "queryEnumerable")
                return new EnumerableQuery(source, CloseContextType(conversion.elementType, ctx));
            if (conversion.operation == "collectEnumerable" && source is QuerySequence { Order: { } order, Window: null } query)
            {
                RequireSequenceClient(query.Owner, ctx);
                var previous = ctx.client.ActiveSequenceOwners;
                using var depthScope = new QueryDepthScope(ctx, query);
                query.Dependencies?.Enter(ctx.client);
                try
                {
                    var sorted = order.Sort(ctx, null, collect: true);
                    for (int i = 0; i < sorted.Length; i++)
                        sorted[i] = CoerceNumericBinding(sorted[i], conversion.elementType, "sequence entry", ctx);
                    return CreatedCollection(KeepDerived(sorted.Length == 0 ? NewCollectionEntries(0) : sorted, null, true),
                        MemberKind.List, conversion.elementType, ctx);
                }
                finally
                {
                    ctx.client.ActiveSequenceOwners = previous;
                }
            }
            object? cursor = conversion.operation == "collectEnumerator" ? source : AcquireSequenceCursor(source, conversion.elementType, ctx);
            if (conversion.operation == "getEnumerator")
                return cursor;
            if (conversion.operation != "collectEnumerator")
                ConsumeImmediately(cursor);
            var values = new List<object?>();
            bool cleanup = true;
            try
            {
                while (AdvanceSequenceCursor(cursor, ctx))
                    values.Add(CoerceNumericBinding(ReadSequenceCurrent(cursor, ctx), conversion.elementType, "sequence entry", ctx));
            }
            catch (Exception error)
            {
                cleanup = NeoScriptErrorClassification.IsAuthoredCatchable(error);
                throw;
            }
            finally
            {
                if (cleanup)
                    DisposeSequenceCursor(cursor, ctx);
                else if (cursor is ScriptCursor runtime)
                    runtime.Abandon();
            }
            return CreatedCollection(KeepDerived(values.Count == 0 ? NewCollectionEntries(0) : values.ToArray(), null, true),
                MemberKind.List, conversion.elementType, ctx);
        }

        private static object EvalRange(RangePointer range, NeoScriptScope scope, Context ctx)
        {
            object? start = EvalPointer(range.start, scope, ctx);
            object? end = EvalPointer(range.end, scope, ctx);
            return new RangeSequence(ctx.client, RangeBound(start, "start"), RangeBound(end, "end"));
        }

        internal static long RangeBound(object? value, string name)
        {
            if (value is not double number || double.IsNaN(number) || Math.Truncate(number) != number || Math.Abs(number) > 9007199254740991d)
                throw new NSGetterRuntimeError($"Range {name} must be a safe int.");
            return (long)number;
        }
    }
}
