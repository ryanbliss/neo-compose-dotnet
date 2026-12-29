// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript.Numerics;
using EvaluationValue = NeoCompose.Runtime.NeoScript.NSGetterEvaluator.ArithmeticValue;

namespace NeoCompose.Runtime.NeoScript
{
    internal sealed class NeoScriptVariableBinding
    {
        internal readonly NeoScriptScopeLayout Layout;
        internal readonly int Slot;
        internal NeoScriptVariableBinding(NeoScriptScopeLayout layout, int slot)
        {
            Layout = layout;
            Slot = slot;
        }
    }

    internal sealed class NeoScriptScopeLayout : ISchemaResolutionSite
    {
        internal NeoScriptExecutor.GeneratorExecution? spareGenerator;
        internal Instruction[]? replayInstructions;
        internal bool replayableGenerator;
        internal bool directYields;
        // Scopes whose dynamic bindings grew past this are dropped rather than retained.
        private const int MaxPooledBindings = 128;

        internal readonly Dictionary<string, int> Slots = new(StringComparer.Ordinal);

        // A deferred callback outlives the creating frame. Only retain the
        // bindings it reads. If a new instruction is unknown to the walker,
        // keep the complete frame as we do for a generator.
        private string[]? queryReads;

        /// <summary>
        /// Whether a deferred callback's body may read <c>__root__</c> or
        /// <c>__context__</c> by name, so each call has to bind them. True
        /// until <see cref="CaptureQuery"/> has walked the body, and for a
        /// body the walker does not know.
        /// </summary>
        internal bool QueryReadsFrame { get; private set; } = true;

        private NeoScriptScope? sharedQueryScope;

        /// <summary>
        /// The capture of a body known to name no outer variable and neither
        /// frame parameter: an empty scope that nothing reads or writes by
        /// name, so every query over the body shares one. Null until
        /// <see cref="CaptureQuery"/> has walked the body, or when it captures.
        /// </summary>
        internal NeoScriptScope? SharedQueryScope => queryReads is { Length: 0 } && !QueryReadsFrame
            ? sharedQueryScope ??= new NeoScriptScope(new Dictionary<string, object?>(StringComparer.Ordinal))
            : null;

        internal Dictionary<string, object?> CaptureQuery(Instruction[] instructions, NeoScriptScope parent)
        {
            if (queryReads is null)
                FindQueryReads(instructions);
            if (queryReads is null)
                return parent.Materialize();
            var capture = new Dictionary<string, object?>(queryReads.Length, StringComparer.Ordinal);
            foreach (string id in queryReads)
                if (parent.TryGetValue(id, out object? value))
                    capture.Add(id, value);
            return capture;
        }

        // Its own method: the walker's closure would otherwise be allocated
        // on every capture. Leaves queryReads null when the walker does not know the IR.
        private void FindQueryReads(Instruction[] instructions)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                NeoScriptIrWalker.AnyPointer(instructions, pointer =>
                {
                    if (pointer is VariablePointer variable && !Slots.ContainsKey(variable.variableId))
                        ids.Add(variable.variableId);
                    return false;
                });
            }
            catch (NotSupportedException)
            {
                return;
            }
            queryReads = new string[ids.Count];
            ids.CopyTo(queryReads);
            QueryReadsFrame = ids.Contains(RootParameterId) || ids.Contains(ContextParameterId);
        }

        // A synchronous body's scope is idle again before the body's next
        // call, so one retained scope serves every call but a recursive one.
        // The scope stays on the layout and a flag tracks its use, so a call
        // stores no reference into the layout (each one pays a GC write barrier).
        // A plain flag, like the IR's other caches: evaluation is single-threaded.
        private NeoScriptScope? pooledScope;
        private bool pooledScopeInUse;
        private object? pooledResolution;
        // Idle scopes of calls that ran while the pooled one was in use, as
        // each level of a recursion does.
        private NeoScriptScope?[]? spareScopes;
        private int spareCount;
        private const int MaxSpareScopes = 32;

        void ISchemaResolutionSite.ForgetResolution()
        {
            // A running call owns its frame until it returns.
            pooledResolution = null;
            if (!pooledScopeInUse)
                pooledScope?.ResetLocals();
            spareScopes = null;
            spareCount = 0;
        }

        /// <summary>
        /// Whether a constructor body's parameters are the positional
        /// <c>__this__</c>, <c>__root__</c>, <c>__arg_N__</c> envelope;
        /// null until its first call checks.
        /// </summary>
        internal bool? constructorEnvelope;

        internal NeoScriptScopeLayout(FunctionWithReturnType body)
            : this(body.parameters, body.instructions)
        {
            if (body.generator != null)
            {
                // Every resume binds both caller values, including when
                // the compiler omitted an unused parameter.
                Add(RootParameterId);
                Add(ContextParameterId);
                rootSlot = Slots[RootParameterId];
                contextSlot = Slots[ContextParameterId];
            }
        }

        internal NeoScriptScopeLayout(Variable[]? parameters, Instruction[] instructions)
        {
            // Parameter i is slot i, so a call binds its arguments by position.
            foreach (var parameter in parameters ?? Array.Empty<Variable>())
            {
                if (Slots.ContainsKey(parameter.id))
                    throw new InvalidOperationException(
                        $"NeoScript body declares parameter '{parameter.id}' twice; its compiled IR is stale or corrupt.");
                if (parameter.id == RootParameterId)
                    rootSlot = Slots.Count;
                else if (parameter.id == ThisParameterId)
                    thisSlot = Slots.Count;
                else if (parameter.id == ContextParameterId)
                    contextSlot = Slots.Count;
                else if (parameter.id == ValueParameterId)
                    valueSlot = Slots.Count;
                Slots.Add(parameter.id, Slots.Count);
            }
            AddDeclarations(instructions);
            AddPatternDeclarations(instructions);
            temporaryListSlots = FindTemporaryListSlots(instructions);
            body = instructions;
        }

        // The instructions whose reads decide vectorPrivateSlots.
        private readonly Instruction[] body;

        // Per slot, whether the body reads its binding only for components.
        // Null until a vector assignment first asks.
        private bool[]? vectorPrivateSlots;

        /// <summary>
        /// Whether every read of <paramref name="slot"/>'s binding in the
        /// body copies components out of it: a vector operation's operand,
        /// a component key's receiver, or a tuple item read's tuple, or calls
        /// it as a delegate. A vector, tuple or delegate only that slot holds
        /// is then seen by no one else, so a write may reuse it. False
        /// for a binding a nested body (a closure or query callback) reads,
        /// which may keep what it read, and for any body the walker does not know.
        /// </summary>
        internal bool IsVectorPrivate(int slot) =>
            (vectorPrivateSlots ??= FindVectorPrivateSlots())[slot];

        // A result used only for primitive fields never exposes its identity.
        // As for vectors, a capture or an unknown instruction rules out reuse.
        private Dictionary<CallFunctionPointer, bool>? placementReads;

        internal bool ReadsOnlyResultFields(CallFunctionPointer site)
        {
            placementReads ??= new();
            if (placementReads.TryGetValue(site, out bool known))
                return known;
            placementReads[site] = false;
            foreach (var instruction in body)
            {
                if (instruction is not VariableInstruction local || !ReferenceEquals(local.variable.pointer, site))
                    continue;
                var exposed = new HashSet<string>(StringComparer.Ordinal);
                var reads = new HashSet<Pointer>();
                try
                {
                    CollectAssignedLocals(body, reads, exposed);
                    NeoScriptIrWalker.AnyPointer(body, pointer => ClassifyVectorRead(pointer, reads, exposed, placement: true));
                }
                catch (NotSupportedException)
                {
                    return false;
                }
                return placementReads[site] = !exposed.Contains(local.variable.id);
            }
            return false;
        }

        // Native layer placement consumes a cell by value. Check its actual
        // resolved implementation before allowing parameter-buffer reuse.
        private CallFunctionPointer?[]? cellArguments;

        internal bool ConsumesCell(int slot, NeoClient client)
        {
            if (cellArguments == null)
                FindCellArguments();
            return cellArguments![slot] is
            {
                resolvedTargets: { nativeFunction.layerMethod.operation: "TrySpawn" or "TrySet" } target,
                receiver.pointer: FunctionPointer { function: WorldLayerFunction layer }
            }
                && ReferenceEquals(target.schemaResolution, client.SchemaResolution)
                && target.receiverClassId == layer.info.layerClassId;
        }

        private void FindCellArguments()
        {
            cellArguments = new CallFunctionPointer?[Slots.Count];
            var reads = new HashSet<Pointer>();
            var exposed = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                CollectAssignedLocals(body, reads, exposed);
                NeoScriptIrWalker.AnyPointer(body, pointer =>
                {
                    if (pointer is CallFunctionPointer
                        {
                            args.Length: 2, interfaceMember: null,
                            receiver.pointer: FunctionPointer { function: WorldLayerFunction }
                        } call
                        && call.args[0] is VariablePointer argument && Slots.TryGetValue(argument.variableId, out int index)
                        && cellArguments[index] == null)
                    {
                        cellArguments[index] = call;
                        reads.Add(argument);
                    }
                    return ClassifyVectorRead(pointer, reads, exposed);
                });
            }
            catch (NotSupportedException)
            {
                Array.Clear(cellArguments, 0, cellArguments.Length);
            }
            foreach (var name in exposed)
                if (Slots.TryGetValue(name, out int index))
                    cellArguments[index] = null;
        }

        private bool[] FindVectorPrivateSlots()
        {
            var slots = new bool[Slots.Count];
            var exposed = new HashSet<string>(StringComparer.Ordinal);
            var componentReads = new HashSet<Pointer>();
            try
            {
                CollectAssignedLocals(body, componentReads, exposed);
                // Pre-order: a component reader marks its local before the walk reaches it.
                NeoScriptIrWalker.AnyPointer(body, pointer => ClassifyVectorRead(pointer, componentReads, exposed));
            }
            catch (NotSupportedException)
            {
                return slots;
            }
            foreach (KeyValuePair<string, int> pair in Slots)
                slots[pair.Value] = !exposed.Contains(pair.Key);
            return slots;
        }

        // Assignment targets are writes, not reads. Loop and deconstruction
        // bindings save and restore by name, so they count as exposed.
        private static void CollectAssignedLocals(Instruction[]? instructions, HashSet<Pointer> written, HashSet<string> exposed)
        {
            foreach (Instruction instruction in instructions ?? Array.Empty<Instruction>())
            {
                switch (instruction)
                {
                    case AssignInstruction assign:
                        if (assign.target.pointer is VariablePointer target)
                            written.Add(target);
                        foreach (Variable binding in assign.bindings ?? Array.Empty<Variable>())
                            exposed.Add(binding.id);
                        break;
                    case IfInstruction conditional:
                        foreach (ConditionalBranch branch in conditional.branches ?? Array.Empty<ConditionalBranch>())
                            CollectAssignedLocals(branch.instructions, written, exposed);
                        CollectAssignedLocals(conditional.elseInstructions, written, exposed);
                        break;
                    case WhileInstruction loop:
                        CollectAssignedLocals(loop.instructions, written, exposed);
                        break;
                    case ForInstruction loop:
                        exposed.Add(loop.initializer.id);
                        if (loop.iterator is AssignInstruction { target: { pointer: VariablePointer iterated } })
                            written.Add(iterated);
                        CollectAssignedLocals(loop.instructions, written, exposed);
                        break;
                    case ForEachInstruction loop:
                        exposed.Add(loop.binding.id);
                        CollectAssignedLocals(loop.instructions, written, exposed);
                        break;
                    case SwitchInstruction selection:
                        foreach (SwitchSection section in selection.sections ?? Array.Empty<SwitchSection>())
                            CollectAssignedLocals(section.instructions, written, exposed);
                        CollectAssignedLocals(selection.defaultInstructions, written, exposed);
                        break;
                    case TryInstruction guarded:
                        CollectAssignedLocals(guarded.instructions, written, exposed);
                        foreach (CatchClause clause in guarded.catches ?? Array.Empty<CatchClause>())
                            CollectAssignedLocals(clause.instructions, written, exposed);
                        CollectAssignedLocals(guarded.finallyInstructions, written, exposed);
                        break;
                    case CollectionCallInstruction { comparison: { } comparison }:
                        ExposeReads(comparison.instructions, exposed);
                        break;
                }
            }
        }

        private static bool ClassifyVectorRead(Pointer pointer, HashSet<Pointer> componentReads, HashSet<string> exposed, bool placement = false)
        {
            switch (pointer)
            {
                case VariablePointer variable:
                    if (!componentReads.Contains(variable))
                        exposed.Add(variable.variableId);
                    break;
                case FunctionPointer { function: VectorOpFunction operation } when !placement:
                    // Each operand's components are copied out (ReadVectorOperand).
                    foreach (Pointer argument in operation.info.argPointers ?? Array.Empty<Pointer>())
                    {
                        if (argument is VariablePointer operand)
                            componentReads.Add(operand);
                    }
                    break;
                case KeyOfPointer { keyOf: { pointer: VariablePointer receiver, key: ValuePointer key } }
                    when key.value?.value is Newtonsoft.Json.Linq.JValue { Value: string name }
                        && (placement ? name is "Ok" or "Message" or "ErrorCode" : name.Length == 1 && "xyzrgba".IndexOf(name[0]) >= 0):
                    componentReads.Add(receiver);
                    break;
                // A tuple item read hands back the item, never the tuple.
                case FunctionPointer { function: TupleElementFunction { info: { tuplePointer: VariablePointer tuple } } } when !placement:
                    componentReads.Add(tuple);
                    break;
                // A call reads the delegate's target, never hands it on.
                case CallDelegatePointer { @delegate: VariablePointer callee } when !placement:
                    componentReads.Add(callee);
                    break;
                case FunctionPointer { function: var function }:
                    ExposeCallbackReads(function, exposed);
                    break;
                case DelegateClosurePointer closure:
                    ExposeReads(closure.action.instructions, exposed);
                    break;
                case LetPointer let:
                    foreach (Variable binding in let.bindings)
                        exposed.Add(binding.id);
                    break;
                case OutPointer output:
                    foreach (Variable binding in output.bindings ?? Array.Empty<Variable>())
                        exposed.Add(binding.id);
                    break;
            }
            return false;
        }

        // A callback body may run later from a capture of what it read.
        private static void ExposeCallbackReads(Function function, HashSet<string> exposed)
        {
            switch (function)
            {
                case SelectFunction select:
                    ExposeReads(select.info.function.instructions, exposed);
                    break;
                case WhereFunction where:
                    ExposeReads(where.info.function.instructions, exposed);
                    break;
                case FirstFunction first:
                    ExposeReads(first.info.function?.instructions, exposed);
                    break;
                case FirstOrDefaultFunction first:
                    ExposeReads(first.info.function?.instructions, exposed);
                    break;
                case CountFunction count:
                    ExposeReads(count.info.function?.instructions, exposed);
                    break;
                case CollectionQueryFunction query:
                    ExposeReads(query.info.valueFunction?.instructions, exposed);
                    ExposeReads(query.info.function?.instructions, exposed);
                    break;
            }
        }

        private static void ExposeReads(Instruction[]? instructions, HashSet<string> exposed)
        {
            if (instructions is null)
                return;
            NeoScriptIrWalker.AnyPointer(instructions, pointer =>
            {
                if (pointer is VariablePointer variable)
                    exposed.Add(variable.variableId);
                return false;
            });
        }

        /// <summary>
        /// Slots of locals no one else can hold the list of: declared once
        /// from an eager Where, whose result is a fresh array, and otherwise
        /// only read as the collection an operator consumes. A completed body
        /// returns their arrays to <see cref="NSGetterEvaluator.TemporaryLists"/>.
        /// </summary>
        internal readonly int[]? temporaryListSlots;

        private int[]? FindTemporaryListSlots(Instruction[] instructions)
        {
            Dictionary<string, Pointer?>? declared = null;
            CollectDeclarations(instructions, ref declared);
            HashSet<string>? candidates = null;
            foreach (KeyValuePair<string, Pointer?> declaration in declared ?? new Dictionary<string, Pointer?>())
            {
                // A Where's list keeps its type record, which a returned array drops.
                if (declaration.Value is FunctionPointer { function: WhereFunction { info: { lazyElementType: null } } }
                    or SequenceConversionPointer { operation: "retainCollectionType", pointer: FunctionPointer { function: WhereFunction { info: { lazyElementType: null } } } })
                    (candidates ??= new HashSet<string>(StringComparer.Ordinal)).Add(declaration.Key);
            }
            if (candidates is null)
                return null;
            var consumed = new HashSet<Pointer>();
            try
            {
                // Pre-order: an operator marks its collection before the
                // walk reaches it, and any other read or write escapes.
                NeoScriptIrWalker.AnyPointer(instructions, pointer =>
                {
                    if (pointer is FunctionPointer { function: var function }
                        && ConsumedCollection(function) is VariablePointer source)
                        consumed.Add(source);
                    else if (pointer is VariablePointer variable && !consumed.Contains(variable))
                        candidates.Remove(variable.variableId);
                    return candidates.Count == 0;
                });
            }
            catch (NotSupportedException)
            {
                return null;
            }
            if (candidates.Count == 0)
                return null;
            var slots = new int[candidates.Count];
            int index = 0;
            foreach (string id in candidates)
                slots[index++] = Slots[id];
            return slots;
        }

        // Each slot's declaration initializer; null when the id is declared
        // more than once or binds a loop, so it never qualifies.
        private static void CollectDeclarations(Instruction[] instructions, ref Dictionary<string, Pointer?>? declared)
        {
            foreach (var instruction in instructions)
            {
                switch (instruction)
                {
                    case VariableInstruction variable:
                        declared ??= new Dictionary<string, Pointer?>(StringComparer.Ordinal);
                        declared[variable.variable.id] = declared.ContainsKey(variable.variable.id)
                            ? null
                            : variable.variable.pointer;
                        break;
                    case ForEachInstruction forEach:
                        (declared ??= new Dictionary<string, Pointer?>(StringComparer.Ordinal))[forEach.binding.id] = null;
                        break;
                    case ForInstruction loop:
                        (declared ??= new Dictionary<string, Pointer?>(StringComparer.Ordinal))[loop.initializer.id] = null;
                        break;
                    case IfInstruction conditional:
                        foreach (var branch in conditional.branches)
                            CollectDeclarations(branch.instructions, ref declared);
                        if (conditional.elseInstructions is not null)
                            CollectDeclarations(conditional.elseInstructions, ref declared);
                        break;
                }
            }
        }

        /// <summary>The collection an operator reads entries of without keeping it.</summary>
        private static Pointer? ConsumedCollection(Function function) => function switch
        {
            CountFunction count => count.info.collectionPointer,
            ContainsFunction contains => contains.info.collectionPointer,
            IndexOfFunction indexOf => indexOf.info.collectionPointer,
            FirstFunction first => first.info.collectionPointer,
            FirstOrDefaultFunction first => first.info.collectionPointer,
            ListIndexFunction index => index.info.collectionPointer,
            WhereFunction where when where.info.lazyElementType is null => where.info.collectionPointer,
            SelectFunction select when select.info.lazyElementType is null => select.info.collectionPointer,
            CollectionQueryFunction query when query.info.lazyElementType is null => query.info.collectionPointer,
            _ => null,
        };

        private const string RootParameterId = "__root__";
        private const string ThisParameterId = "__this__";
        private const string ContextParameterId = "__context__";
        internal const string ValueParameterId = "__value__";

        // The pooled scope keeps its root parameter between calls: the root
        // outlives them, and rebinding the same one then skips its store's
        // write barrier.
        internal readonly int rootSlot = -1;
        // The receiver, dialogue context and setter value parameters' slots, or -1.
        internal readonly int thisSlot = -1;
        internal readonly int contextSlot = -1;
        internal readonly int valueSlot = -1;

        // The bindings this scope holds: its locals, the locals of if
        // branches (which run in it), and the bindings of loops run in it.
        // Anything else still binds through the scope's dictionary.
        private void AddDeclarations(Instruction[] instructions)
        {
            foreach (var instruction in instructions)
            {
                switch (instruction)
                {
                    case AssignInstruction assign:
                        foreach (Variable binding in assign.bindings ?? Array.Empty<Variable>())
                            Add(binding.id);
                        break;
                    case VariableInstruction variable:
                        Add(variable.variable.id);
                        break;
                    case ForEachInstruction forEach:
                        Add(forEach.binding.id);
                        AddRunInPlaceDeclarations(forEach.instructions);
                        break;
                    case ForInstruction loop:
                        Add(loop.initializer.id);
                        if (loop.iterator is AssignInstruction iterator)
                            foreach (Variable binding in iterator.bindings ?? Array.Empty<Variable>())
                                Add(binding.id);
                        AddRunInPlaceDeclarations(loop.instructions);
                        break;
                    case WhileInstruction loop:
                        AddRunInPlaceDeclarations(loop.instructions);
                        break;
                    case SwitchInstruction switchInstruction:
                        foreach (var section in switchInstruction.sections)
                            AddRunInPlaceDeclarations(section.instructions);
                        if (switchInstruction.defaultInstructions is not null)
                            AddRunInPlaceDeclarations(switchInstruction.defaultInstructions);
                        break;
                    case IfInstruction conditional:
                        foreach (var branch in conditional.branches)
                        {
                            AddDeclarations(branch.instructions);
                        }
                        if (conditional.elseInstructions is not null)
                            AddDeclarations(conditional.elseInstructions);
                        break;
                }
            }
        }

        // Pattern bindings are declared in expressions, so this walks them all.
        // Ids are unique within a body, so one that a nested body declares only
        // leaves a slot unused here.
        private void AddPatternDeclarations(Instruction[] instructions)
        {
            HashSet<string>? armBindings = null;
            try
            {
                NeoScriptIrWalker.AnyPointer(instructions, pointer =>
                {
                    switch (pointer)
                    {
                        case IsCheckPointer { bindingId: { } id }:
                            Add(id);
                            break;
                        case SwitchExpressionPointer selection:
                            armBindings ??= new HashSet<string>(StringComparer.Ordinal);
                            armBindings.Add(selection.selectorId);
                            foreach (SwitchExpressionArm arm in selection.arms)
                            {
                                if (arm.pattern.bindingId is { } binding)
                                    armBindings.Add(binding);
                            }
                            break;
                        // An arm binds only what it reads.
                        case VariablePointer variable when armBindings?.Contains(variable.variableId) == true:
                            Add(variable.variableId);
                            break;
                    }
                    return false;
                });
            }
            catch (NotSupportedException)
            {
                // A binding without a slot goes through the scope's dictionary.
            }
        }

        // A loop or switch body without locals runs in this scope, so the
        // loop bindings nested in it are this layout's too.
        private void AddRunInPlaceDeclarations(Instruction[] body)
        {
            if (!DeclaresLocals(body))
                AddDeclarations(body);
        }

        /// <summary>
        /// Whether a block declares a local into the scope it runs in. If
        /// branches run in their enclosing scope, so their locals count.
        /// </summary>
        internal static bool DeclaresLocals(Instruction[] instructions)
        {
            for (int i = 0; i < instructions.Length; i++)
            {
                switch (instructions[i])
                {
                    case AssignInstruction { bindings: { Length: > 0 } }:
                    case VariableInstruction:
                        return true;
                    case IfInstruction conditional:
                        foreach (var branch in conditional.branches)
                        {
                            if (DeclaresLocals(branch.instructions))
                                return true;
                        }
                        if (conditional.elseInstructions is not null
                            && DeclaresLocals(conditional.elseInstructions))
                        {
                            return true;
                        }
                        break;
                }
            }
            return false;
        }

        private void Add(string id)
        {
            if (!Slots.ContainsKey(id))
                Slots.Add(id, Slots.Count);
        }

        internal NeoScriptScope RentScope()
        {
            if (pooledScopeInUse)
                return RentSpareScope();
            pooledScopeInUse = true;
            return pooledScope ??= new NeoScriptScope(this);
        }

        private NeoScriptScope RentSpareScope()
        {
            NeoScriptScope scope;
            if (spareCount == 0)
            {
                scope = new NeoScriptScope(this);
            }
            else
            {
                scope = spareScopes![--spareCount]!;
                spareScopes[spareCount] = null;
            }
            scope.rentedSpare = true;
            return scope;
        }

        /// <summary>Releases a completed body's scope for the body's next call.</summary>
        /// <param name="client">The client whose root and arguments may stay in this frame between calls.</param>
        /// <param name="boundParameters">
        /// How many leading parameter slots every call binds. Those keep their
        /// values, as a callback's do, so rebinding an unchanged argument
        /// skips its store's write barrier.
        /// </param>
        internal void ReturnScope(NeoScriptScope scope, NeoClient? client = null, int boundParameters = 0)
        {
            if (temporaryListSlots is not null)
                scope.ReturnTemporaryLists(temporaryListSlots);
            bool pooled = ReferenceEquals(scope, pooledScope);
            // An abandoned scope, or one already returned, is not a spare.
            if (!pooled && (!scope.rentedSpare || spareCount == MaxSpareScopes))
                return;
            // Only a dynamic binding grows the dictionary.
            if (scope.hasDynamicBindings && scope.BindingCapacity > MaxPooledBindings)
            {
                if (pooled)
                    pooledScope = null;
            }
            else
            {
                // The layout lives on shared IR. Keep the write-barrier
                // shortcut only while the owning client is alive.
                if (client is null || client.IsDisposed)
                {
                    scope.ResetLocals();
                }
                else
                {
                    if (!ReferenceEquals(pooledResolution, client.SchemaResolution))
                    {
                        client.RememberSchemaResolutionSite(this);
                        pooledResolution = client.SchemaResolution;
                    }
                    scope.ResetLocals(rootSlot, boundParameters);
                }
                scope.hasDynamicBindings = false;
                scope.ReleaseParent();
                if (!pooled)
                {
                    scope.rentedSpare = false;
                    (spareScopes ??= new NeoScriptScope?[MaxSpareScopes])[spareCount++] = scope;
                }
            }
            if (pooled)
                pooledScopeInUse = false;
        }

        /// <summary>
        /// Gives up a scope whose body threw or suspended. A continuation may
        /// still hold it, so the layout forgets it and pools a fresh one.
        /// </summary>
        internal void AbandonScope(NeoScriptScope scope)
        {
            if (!ReferenceEquals(scope, pooledScope))
            {
                scope.rentedSpare = false;
                return;
            }
            pooledScope = null;
            pooledScopeInUse = false;
        }
    }

    /// <summary>
    /// A local list that <c>Add</c> grows in amortized steps. A list value
    /// is an exact-length array, so a read takes a snapshot, kept until the
    /// next Add. An array a read was handed is never written again.
    /// </summary>
    internal sealed class LocalList
    {
        private object?[] entries;
        private int count;
        private readonly Member? entryMember;
        private readonly bool values;
        private object?[]? snapshot;
        internal object?[]? IdentityOrigin;

        /// <summary><paramref name="list"/> with <paramref name="entry"/> added.</summary>
        internal LocalList(object?[] list, object? entry, Member? entryMember, bool values)
        {
            // The first Add allocates exactly, as a one-off Add did.
            entries = new object?[list.Length + 1];
            Array.Copy(list, entries, list.Length);
            entries[list.Length] = entry;
            count = entries.Length;
            this.entryMember = entryMember;
            this.values = values;
        }

        /// <summary>
        /// Whether a read holds the list as it stands. Only then can anything
        /// else have learned of it, as a row's or detached object's list.
        /// </summary>
        internal bool Read => snapshot is not null;

        internal bool IsSnapshot(object?[] list) => ReferenceEquals(snapshot, list);

        internal int Count => count;

        /// <summary>Whether its entries are values, as its snapshot records.</summary>
        internal bool HoldsValues => values;

        /// <summary>The entry at <paramref name="index"/>, which the caller range-checked against <see cref="Count"/>.</summary>
        internal object? EntryAt(int index) => entries[index];

        // An in-place Sort rewrote this snapshot. Adopt its contents; the full
        // buffer makes the next Add allocate instead of changing the shared array.
        internal void AcceptSnapshot(object?[] list)
        {
            entries = list;
            count = list.Length;
            snapshot = list;
        }

        internal void Add(object? entry)
        {
            // A full array may be a read's snapshot: grow into a new one.
            if (count == entries.Length)
                Array.Resize(ref entries, Math.Max(4, count * 2));
            entries[count++] = entry;
            snapshot = null;
        }

        /// <summary>Repeats an index write to <paramref name="list"/>, when it is this list's snapshot.</summary>
        internal bool SetEntry(object?[] list, int index, object? entry)
        {
            if (!IsSnapshot(list))
                return false;
            entries[index] = entry;
            return true;
        }

        internal void MarkRetained(NSGetterEvaluator.Context ctx, HashSet<object>? visited, Dictionary<string, HashSet<string>?> children, NeoScriptExecutor.GeneratorRetention? retention,
            Dictionary<string, NeoScriptAllocationTracker>? retainedOwners = null)
        {
            for (int index = 0; index < count; index++)
                ctx.allocationTracker.MarkEscaped(entries[index], ctx, visited, children, retention, retainedOwners);
        }

        internal object?[] Snapshot()
        {
            if (snapshot is not null)
                return snapshot;
            object?[] exact = entries;
            if (count != entries.Length)
            {
                exact = new object?[count];
                Array.Copy(entries, exact, count);
            }
            NSGetterEvaluator.KeepDerived(exact, entryMember, values);
            if (IdentityOrigin is not null)
                NSGetterEvaluator.LinkRuntimeListSnapshot(IdentityOrigin, exact);
            return snapshot = exact;
        }
    }

    /// <summary>
    /// A lexical NeoScript scope frame. Writes stay local while reads and
    /// read-only diagnostics walk the parent chain.
    /// </summary>
    internal sealed class NeoScriptScope
    {
        private readonly Dictionary<string, EvaluationValue>? bindings;
        private NeoScriptExecutor.GeneratorRetention? retention;
        // Set by every dynamic binding and cleared only when the layout pools
        // the scope, which checks the dictionary's growth first. A frame that
        // binds only slots skips the dictionary's Clear and capacity calls.
        internal bool hasDynamicBindings;
        // Whether the scope is one its layout rented while its pooled scope
        // was in use, and takes back as a spare.
        internal bool rentedSpare;
        private readonly Dictionary<string, object?>? externalBindings;
        // NeoClient.Materializing, kept so a local read tests it without
        // the static field's helper call.
        private readonly NeoClient.MaterializingClient materializing = NeoClient.Materializing;

        /// <summary><see cref="NeoClient.MaterializesRoot"/>.</summary>
        internal bool MaterializesRoot
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => materializing.client is not null;
        }
        /// <summary>
        /// Read-only marks, one per enclosing foreach or catch binding, so a
        /// scan beats hashing every assignment's id. A nested mark of one id
        /// stacks; one binding id is one declaration, so its marks carry the
        /// same error.
        /// </summary>
        private ReadOnlyMark[] readOnlyMarks = Array.Empty<ReadOnlyMark>();
        private int readOnlyMarkCount;

        private struct ReadOnlyMark
        {
            internal string bindingId;
            internal string error;
        }

        private readonly NeoScriptScopeLayout? layout;
        // A layout slot holds a value, or a number no box holds. The two live
        // in separate arrays: the GC write barrier treats a struct with a
        // reference field as a range copy, a lone reference as one card mark,
        // and a number not at all. A value sits in a struct because an
        // object[] store runs the runtime's covariance check, and a field
        // store skips it; a constant null stored in a field also skips the
        // barrier.
        private struct Slot
        {
            internal object? value;
            // The alias index and list alias epoch as of which value, a
            // list, aliased rowAlias's row, or no row or detached slot when
            // rowAlias is null.
            internal object? aliasIndex;
            internal NSGetterEvaluator.RowReference? rowAlias;
            internal int aliasEpoch;
        }

        private const byte EmptySlot = 0;
        private const byte ValueSlot = 1;
        private const byte NumberSlot = 2;
        // A LocalList that Add grows.
        private const byte ListSlot = 3;
        private readonly Slot[] slotValues = Array.Empty<Slot>();
        private readonly double[] slotNumbers = Array.Empty<double>();
        private readonly byte[] slotKinds = Array.Empty<byte>();
        private int occupiedCount;
        // Whether a slot may be a list slot: set when one becomes one, and
        // cleared only when every slot is.
        private bool mayHoldLists;

        internal NeoScriptScope(int capacity = 0)
        {
            bindings = new Dictionary<string, EvaluationValue>(capacity, StringComparer.Ordinal);
        }

        internal NeoScriptScope(NeoScriptScopeLayout layout)
        {
            bindings = new Dictionary<string, EvaluationValue>(StringComparer.Ordinal);
            this.layout = layout;
            slotValues = new Slot[layout.Slots.Count];
            slotNumbers = new double[layout.Slots.Count];
            slotKinds = new byte[layout.Slots.Count];
        }

        internal NeoScriptScope(Dictionary<string, object?> rootBindings)
        {
            externalBindings = rootBindings ?? throw new ArgumentNullException(nameof(rootBindings));
        }

        private NeoScriptScope(NeoScriptScope parent, int capacity, bool block = false)
        {
            parentScope = parent ?? throw new ArgumentNullException(nameof(parent));
            retention = parent.retention;
            bindings = new Dictionary<string, EvaluationValue>(capacity, StringComparer.Ordinal);
            this.block = block;
        }

        // A statement block's locals end with it, while its assignments to
        // enclosing bindings land where those bindings were declared.
        private bool block;

        internal NeoScriptScope? Parent => parentScope;
        // A plain field so ReleaseParent's null store pays no write barrier;
        // one through a property setter does.
        private NeoScriptScope? parentScope;

        /// <summary>Adopts a pooled scope as a child of <paramref name="parent"/>, or releases it.</summary>
        internal void BindParent(NeoScriptScope? parent)
        {
            parentScope = parent;
            retention = parent?.retention;
            block = false;
        }

        // A constant null store skips the GC write barrier that storing a
        // null argument pays.
        internal void ReleaseParent()
        {
            parentScope = null;
            retention = null;
            block = false;
        }

        /// <summary>Adopts a pooled scope as a statement block of <paramref name="parent"/>.</summary>
        internal void BindBlock(NeoScriptScope parent)
        {
            parentScope = parent;
            retention = parent.retention;
            block = true;
        }
        internal int LocalBindingCount => externalBindings?.Count ?? bindings!.Count + occupiedCount;
        // Dynamic binding storage only: slots are sized by the layout.
        internal int BindingCapacity => externalBindings?.EnsureCapacity(0) ?? bindings!.EnsureCapacity(0);

        internal object? this[string bindingId]
        {
            set => SetLocal(bindingId, value);
        }

        internal NeoScriptScope CreateChild(int capacity = 0) =>
            new(this, capacity);

        internal NeoScriptScope CreateBlock() =>
            new(this, 0, block: true);

        /// <summary>
        /// Writes the binding <paramref name="variable"/> names in the nearest
        /// block that holds it, else declares it in the nearest frame. Frames
        /// answer from the pointer's cached slot, so a write hashes only
        /// frames that hold dynamic bindings.
        /// </summary>
        /// <param name="value">A value, or an <see cref="NSGetterEvaluator.EvaluateValue"/> result.</param>
        internal void Assign(VariablePointer variable, object? value, double number = 0)
        {
            NeoScriptScope target = this;
            while (true)
            {
                int slot = target.OccupiedSlot(variable);
                if (slot >= 0)
                {
                    if (target.slotKinds[slot] == ValueSlot && target.slotValues[slot].value is NeoOutReference reference)
                        reference.Write(EvaluationValue.Box(value, number));
                    else
                        target.SetSlot(slot, value, number);
                    return;
                }
                if (!target.block || target.ContainsDynamicLocal(variable.variableId))
                    break;
                target = target.Parent!;
            }
            if (target.TryGetDynamicValue(variable, out EvaluationValue current) && current.Box() is NeoOutReference alias)
                alias.Write(EvaluationValue.Box(value, number));
            else
                target.SetEvaluationValue(variable.variableId, value, number);
        }

        /// <summary>
        /// <see cref="Assign"/> for a number into a slot that holds one,
        /// under no read-only binding. False, having stored nothing, when
        /// the general path must decide.
        /// </summary>
        internal bool TryAssignNumber(VariablePointer variable, double number)
        {
            NeoScriptScope? target = NumberSlotHolder(variable);
            if (target is null)
                return false;
            // Only a mark of this name refuses, as the general path's check does.
            // A foreach iterator marks the scope a body assigns through.
            if (IsMarkedReadOnly(variable))
                return false;
            target.slotNumbers[variable.runtimeBinding!.Slot] = number;
            return true;
        }

        /// <summary>
        /// Assigns <paramref name="variable"/> <paramref name="info"/>'s
        /// result for its own number and <paramref name="operand"/>'s, a
        /// local or a number literal, as reading both operands and then
        /// <see cref="TryAssignNumber"/> would. Slots are found as
        /// TryAssignNumber finds them: a read through blocks that hold no
        /// binding of the name finds the same slot, and outside a
        /// materializing root it notes nothing. False, having read and
        /// stored nothing, when the general path must decide.
        /// </summary>
        internal bool TryCompoundNumber(VariablePointer variable, Pointer operand, ArithmeticOpInfo info)
        {
            if (materializing.client is not null)
                return false;
            NeoScriptScope? target = NumberSlotHolder(variable);
            if (target is null)
                return false;
            double right;
            if (operand is VariablePointer other)
            {
                NeoScriptScope? holder = NumberSlotHolder(other);
                if (holder is null)
                    return false;
                right = holder.slotNumbers[other.runtimeBinding!.Slot];
            }
            else
            {
                right = ((ValuePointer)operand).primitiveNumber;
            }
            ref double slot = ref target.slotNumbers[variable.runtimeBinding!.Slot];
            if (!NSGetterEvaluator.TryApplyNumberStep(info, slot, right, out double number) || IsMarkedReadOnly(variable))
                return false;
            slot = number;
            return true;
        }

        /// <summary>
        /// The number <paramref name="variable"/>'s slot holds, as reading it
        /// as an operand would, when <see cref="TryAssignNumber"/> could then
        /// store into that slot: outside a materializing root, which notes
        /// reads, and under no read-only mark of the name. False, having
        /// read nothing, when the general path must decide.
        /// </summary>
        internal bool TryReadCompoundTarget(VariablePointer variable, out double number)
        {
            NeoScriptScope? target = materializing.client is null ? NumberSlotHolder(variable) : null;
            if (target is null || IsMarkedReadOnly(variable))
            {
                number = 0;
                return false;
            }
            number = target.slotNumbers[variable.runtimeBinding!.Slot];
            return true;
        }

        // The scope whose number slot holds the variable, through blocks
        // that hold no binding of its name; else null.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NeoScriptScope? NumberSlotHolder(VariablePointer variable)
        {
            NeoScriptVariableBinding? binding = variable.runtimeBinding;
            if (binding is null)
                return null;
            NeoScriptScope target = this;
            while (!ReferenceEquals(binding.Layout, target.layout))
            {
                // Assign passes a block that holds no binding of the name.
                if (!target.block
                    || target.hasDynamicBindings
                    || target.externalBindings is not null
                    || !LacksSlot(variable, target.layout))
                {
                    return null;
                }
                target = target.parentScope!;
            }
            return target.slotKinds[binding.Slot] == NumberSlot ? target : null;
        }

        /// <summary>
        /// <see cref="Assign"/> for text into a slot that holds a value
        /// other than an out reference, under no read-only binding of the
        /// name. False, having stored nothing, when the general path must decide.
        /// </summary>
        internal bool TryAssignText(VariablePointer variable, string text)
        {
            NeoScriptVariableBinding? binding = variable.runtimeBinding;
            if (binding is null)
                return false;
            NeoScriptScope target = this;
            while (!ReferenceEquals(binding.Layout, target.layout))
            {
                // Assign passes a block that holds no binding of the name.
                if (!target.block
                    || target.hasDynamicBindings
                    || target.externalBindings is not null
                    || !LacksSlot(variable, target.layout))
                {
                    return false;
                }
                target = target.parentScope!;
            }
            int slot = binding.Slot;
            if (target.slotKinds[slot] != ValueSlot || target.slotValues[slot].value is NeoOutReference)
                return false;
            if (IsMarkedReadOnly(variable))
                return false;
            target.SetSlotValue(slot, text);
            return true;
        }

        /// <summary>
        /// Appends <paramref name="suffix"/> to the text this frame's own
        /// slot holds for <paramref name="variable"/>, under no read-only
        /// mark of the name. False, having stored nothing, when the general
        /// read and <see cref="TryAssignText"/> must decide.
        /// </summary>
        internal bool TryAppendOwnText(VariablePointer variable, string suffix)
        {
            NeoScriptVariableBinding? binding = variable.runtimeBinding;
            if (binding is null || !ReferenceEquals(binding.Layout, layout) || materializing.client is not null)
                return false;
            int slot = binding.Slot;
            if (slotKinds[slot] != ValueSlot || slotValues[slot].value is not string text)
                return false;
            if (IsMarkedReadOnly(variable))
                return false;
            SetSlotValue(slot, string.Concat(text, suffix));
            return true;
        }

        /// <summary>
        /// Adds <paramref name="by"/> to the Int this frame's own number slot
        /// holds for <paramref name="variable"/>, wrapping as unchecked int
        /// arithmetic does. False, having stored nothing, when the general
        /// read and <see cref="TryAssignNumber"/> must decide.
        /// </summary>
        internal bool TryStepOwnNumber(VariablePointer variable, long by)
        {
            NeoScriptVariableBinding? binding = variable.runtimeBinding;
            if (binding is null || !ReferenceEquals(binding.Layout, layout) || materializing.client is not null)
                return false;
            int slot = binding.Slot;
            if (slotKinds[slot] != NumberSlot)
                return false;
            if (IsMarkedReadOnly(variable))
                return false;
            slotNumbers[slot] = unchecked((int)(NeoInt32.Wrap(slotNumbers[slot]) + by));
            return true;
        }

        // Per slot, a vector or color payload that nothing but this frame
        // holds: the slot itself, while it holds it. Kept across resets, so a
        // re-entered declaration fills it again rather than allocating.
        private object?[]? ownedVectors;

        /// <summary>
        /// The slot this frame's declaration of <paramref name="variable"/>
        /// stores into, when a vector may be written into that slot's own
        /// buffer (<see cref="IsVectorBufferSlot"/>); else -1.
        /// </summary>
        internal int VectorDeclarationSlot(Variable variable)
        {
            NeoScriptVariableBinding? binding = variable.runtimeBinding;
            if (binding is null || !ReferenceEquals(binding.Layout, layout))
                return -1;
            return IsVectorBufferSlot(binding.Slot) ? binding.Slot : -1;
        }

        /// <summary>
        /// The frame whose value slot <paramref name="variable"/> assigns, as
        /// <see cref="Assign"/> finds it, when a vector may be written into
        /// that slot's own buffer: the slot holds no out reference and no
        /// read-only mark names the binding. Else null.
        /// </summary>
        internal NeoScriptScope? VectorAssignmentHolder(VariablePointer variable)
        {
            NeoScriptVariableBinding? binding = variable.runtimeBinding;
            if (binding is null)
                return null;
            NeoScriptScope target = this;
            while (!ReferenceEquals(binding.Layout, target.layout))
            {
                // Assign passes a block that holds no binding of the name.
                if (!target.block
                    || target.hasDynamicBindings
                    || target.externalBindings is not null
                    || !LacksSlot(variable, target.layout))
                {
                    return null;
                }
                target = target.parentScope!;
            }
            int slot = binding.Slot;
            if (target.slotKinds[slot] != ValueSlot
                || target.slotValues[slot].value is NeoOutReference
                || !target.IsVectorBufferSlot(slot)
                || IsMarkedReadOnly(variable))
            {
                return null;
            }
            return target;
        }

        // Whether a vector may be written into the slot's own buffer: the body
        // reads the binding only for components, and nothing records what this
        // frame stores (a materializing root notes reads, a generator retains).
        internal bool ConsumesCell(int slot, NeoClient client) =>
            materializing.client == null && retention == null && layout?.ConsumesCell(slot, client) == true;

        internal bool ReadsOnlyResultFields(CallFunctionPointer? site) =>
            site != null && materializing.client is null && retention is null && layout?.ReadsOnlyResultFields(site) == true;

        private bool IsVectorBufferSlot(int slot) =>
            materializing.client is null
            && retention is null
            && layout!.IsVectorPrivate(slot);

        /// <summary>The buffer <paramref name="slot"/> owns, or null, for the caller to fill.</summary>
        internal ref object? OwnedVector(int slot) =>
            ref (ownedVectors ??= new object?[slotKinds.Length])[slot];

        /// <summary>Stores the buffer <paramref name="slot"/> owns as the slot's value.</summary>
        internal void StoreOwnedVector(int slot) => SetSlotValue(slot, ownedVectors![slot]);

        /// <summary>
        /// What the value slot <paramref name="variable"/> names holds, as
        /// stored (an out reference is not read through), found as
        /// <see cref="ReadVariable"/> finds it: through blocks that hold no
        /// binding of the name. Outside a materializing root, which notes
        /// reads. False, having read nothing, when the general read must decide.
        /// </summary>
        internal bool TryReadSlotValue(VariablePointer variable, out object? value)
        {
            value = null;
            NeoScriptVariableBinding? binding = variable.runtimeBinding;
            if (binding is null || materializing.client is not null)
                return false;
            NeoScriptScope target = this;
            while (!ReferenceEquals(binding.Layout, target.layout))
            {
                if (!target.block
                    || target.hasDynamicBindings
                    || target.externalBindings is not null
                    || !LacksSlot(variable, target.layout))
                {
                    return false;
                }
                target = target.parentScope!;
            }
            int slot = binding.Slot;
            if (target.slotKinds[slot] != ValueSlot)
                return false;
            value = target.slotValues[slot].value;
            return true;
        }

        // Whether BindSlot already found that the layout declares no slot for the variable.
        private static bool LacksSlot(VariablePointer variable, NeoScriptScopeLayout? layout)
        {
            if (layout is null)
                return true;
            var absent = variable.absentLayouts;
            if (absent is not null)
            {
                foreach (var known in absent)
                {
                    if (ReferenceEquals(known, layout))
                        return true;
                }
            }
            return false;
        }

        private bool ContainsDynamicLocal(string bindingId) =>
            externalBindings?.ContainsKey(bindingId) ?? (bindings!.Count != 0 && bindings.ContainsKey(bindingId));

        internal bool ContainsLocal(string bindingId) =>
            externalBindings?.ContainsKey(bindingId) ?? (bindings!.ContainsKey(bindingId)
                || layout is not null && layout.Slots.TryGetValue(bindingId, out int slot) && slotKinds[slot] != EmptySlot);

        internal void SetLocal(string bindingId, object? value)
        {
            if (layout is not null && layout.Slots.TryGetValue(bindingId, out int slot))
            {
                SetSlotValue(slot, value);
                return;
            }
            if (retention is not null && bindingId != "__root__" && bindingId != "__context__")
                retention.Track(value);
            if (externalBindings is not null)
                externalBindings[bindingId] = value;
            else
            {
                bindings![bindingId] = new EvaluationValue(value);
                hasDynamicBindings = true;
            }
        }

        /// <summary>
        /// Stores <paramref name="value"/> in the slot this frame's layout
        /// declares for the binding, kept in <paramref name="cachedBinding"/>.
        /// False, having stored nothing, when it declares none.
        /// </summary>
        internal bool TrySetOwnSlot(string bindingId, ref NeoScriptVariableBinding? cachedBinding, object? value)
        {
            if (layout is null)
                return false;
            NeoScriptVariableBinding? binding = cachedBinding;
            if (!ReferenceEquals(binding?.Layout, layout))
            {
                if (!layout.Slots.TryGetValue(bindingId, out int slot))
                    return false;
                cachedBinding = binding = new NeoScriptVariableBinding(layout, slot);
            }
            SetSlotValue(binding!.Slot, value);
            return true;
        }

        /// <summary>Empties the slot <see cref="TrySetOwnSlot"/> stored into, if this frame holds it.</summary>
        internal void ClearOwnSlot(NeoScriptVariableBinding? binding)
        {
            if (binding is not null && ReferenceEquals(binding.Layout, layout))
                ClearSlot(binding.Slot);
        }

        /// <param name="value">An <see cref="NSGetterEvaluator.EvaluateValue"/> result.</param>
        internal void SetEvaluationValue(string bindingId, object? value, double number)
        {
            retention?.Track(value);
            if (externalBindings is not null)
                externalBindings[bindingId] = EvaluationValue.Box(value, number);
            else if (layout is not null && layout.Slots.TryGetValue(bindingId, out int slot))
                SetSlot(slot, value, number);
            else
            {
                bindings![bindingId] = new EvaluationValue(value, number);
                hasDynamicBindings = true;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SetParameter(int index, object? value)
        {
            // A pooled frame's kept root is usually the one being bound.
            if (slotKinds[index] == ValueSlot && ReferenceEquals(slotValues[index].value, value))
                return;
            SetSlotValue(index, value);
        }

        /// <summary><see cref="SetParameter(int, object)"/> for an unboxed number.</summary>
        internal void SetParameter(int index, double number) => SetSlotNumber(index, number);

        private void SetSlot(int slot, object? value, double number)
        {
            if (!EvaluationValue.IsBare(value))
            {
                SetSlotValue(slot, value);
                return;
            }
            SetSlotNumber(slot, number);
        }

        private void SetSlotNumber(int slot, double number)
        {
            byte kind = slotKinds[slot];
            if (kind != NumberSlot)
            {
                // An empty slot already holds null: only a value slot's
                // reference needs the barriered store that drops it.
                if (kind == EmptySlot)
                    occupiedCount++;
                else
                    slotValues[slot].value = null;
                slotKinds[slot] = NumberSlot;
            }
            slotNumbers[slot] = number;
        }

        private void SetSlotValue(int slot, object? value)
        {
            if (retention is not null && slot != layout?.rootSlot && slot != layout?.contextSlot)
                retention.Track(value);
            if (slotKinds[slot] == EmptySlot)
                occupiedCount++;
            slotKinds[slot] = ValueSlot;
            // A cleared slot holds null, and a rebound one often the same
            // value: skip that store's write barrier.
            ref var entry = ref slotValues[slot];
            if (!ReferenceEquals(entry.value, value))
                entry.value = value;
            entry.aliasEpoch = 0;
        }

        // A number slot boxes on read, as the stored struct did.
        private object? SlotValue(int slot) => slotKinds[slot] switch
        {
            NumberSlot => NSGetterEvaluator.Box(slotNumbers[slot]),
            ListSlot => ((LocalList)slotValues[slot].value!).Snapshot(),
            _ => slotValues[slot].value,
        };

        /// <summary>
        /// The <see cref="LocalList"/> the slot local <paramref name="variable"/>
        /// holds, read without taking its snapshot, or null.
        /// </summary>
        internal LocalList? ReadLocalList(VariablePointer variable)
        {
            // Only a list slot holds one, so a chain without any finds none
            // whatever binds the name, without hashing a dynamic binding.
            NeoScriptScope? holder = this;
            while (holder is not null && !holder.mayHoldLists)
                holder = holder.parentScope;
            if (holder is null)
                return null;
            for (NeoScriptScope? scope = this; scope is not null; scope = scope.Parent)
            {
                var binding = variable.runtimeBinding;
                if (binding is not null && !ReferenceEquals(binding.Layout, scope.layout) && scope.KnownAbsent(variable))
                    continue;
                int slot = scope.OccupiedSlot(variable);
                if (slot >= 0)
                    return scope.slotKinds[slot] == ListSlot ? (LocalList)scope.slotValues[slot].value! : null;
                if (scope.TryGetDynamicValue(variable, out _))
                    return null;
            }
            return null;
        }

        /// <summary>
        /// <see cref="ReadLocalList"/> when this frame's own slot holds the
        /// list, where <see cref="AssignLocalList"/> would store it too; else null.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal LocalList? ReadOwnLocalList(VariablePointer variable)
        {
            var binding = variable.runtimeBinding;
            if (binding is null || !ReferenceEquals(binding.Layout, layout) || slotKinds[binding.Slot] != ListSlot)
                return null;
            return (LocalList)slotValues[binding.Slot].value!;
        }

        /// <summary>
        /// Whether this frame's own slot holds the variable as a value or a
        /// number, where <see cref="ReadLocalList"/> stops and finds no list.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool HoldsOwnNonList(VariablePointer variable)
        {
            var binding = variable.runtimeBinding;
            if (binding is null || !ReferenceEquals(binding.Layout, layout))
                return false;
            byte kind = slotKinds[binding.Slot];
            return kind != EmptySlot && kind != ListSlot;
        }

        /// <summary>
        /// Stores <paramref name="list"/> in the slot that holds
        /// <paramref name="variable"/>, as <see cref="Assign"/> would its
        /// snapshot. False when the variable is not a slot local.
        /// </summary>
        internal bool AssignLocalList(VariablePointer variable, LocalList list)
        {
            NeoScriptScope target = this;
            while (true)
            {
                int slot = target.OccupiedSlot(variable);
                if (slot >= 0)
                {
                    if (target.slotKinds[slot] != ListSlot || !ReferenceEquals(target.slotValues[slot].value, list))
                    {
                        target.SetSlotValue(slot, list);
                        target.slotKinds[slot] = ListSlot;
                        target.mayHoldLists = true;
                    }
                    return true;
                }
                if (!target.block || target.ContainsDynamicLocal(variable.variableId))
                    return false;
                target = target.Parent!;
            }
        }

        /// <param name="value">An <see cref="NSGetterEvaluator.EvaluateValue"/> result.</param>
        internal void SetEvaluationValue(Variable variable, object? value, double number) =>
            SetEvaluationValue(variable.id, ref variable.runtimeBinding, value, number);

        /// <summary><see cref="SetEvaluationValue(Variable, object, double)"/> for a bare number.</summary>
        internal void SetNumber(Variable variable, double number, object bareNumber)
        {
            NeoScriptVariableBinding? binding = variable.runtimeBinding;
            if (binding is not null && ReferenceEquals(binding.Layout, layout))
                SetSlotNumber(binding.Slot, number);
            else
                SetEvaluationValue(variable.id, ref variable.runtimeBinding, bareNumber, number);
        }

        /// <summary>Binds a <c>foreach</c> variable to its next entry.</summary>
        internal void SetLocal(LoopBinding loopBinding, object? value) =>
            SetEvaluationValue(loopBinding.id, ref loopBinding.runtimeBinding, value, 0);

        /// <summary>
        /// <see cref="SetLocal(LoopBinding, object)"/> for a number no box
        /// holds, so the body's arithmetic reads it unboxed.
        /// </summary>
        /// <param name="bareNumber">The context's <see cref="NSGetterEvaluator.ArithmeticValue.BareNumber"/>.</param>
        internal void SetLocalNumber(LoopBinding loopBinding, double number, object bareNumber)
        {
            NeoScriptVariableBinding? binding = loopBinding.runtimeBinding;
            if (binding is not null && ReferenceEquals(binding.Layout, layout))
                SetSlotNumber(binding.Slot, number);
            else
                SetEvaluationValue(loopBinding.id, ref loopBinding.runtimeBinding, bareNumber, number);
        }

        // The declaration's slot is cached on it, so a rebinding hashes nothing.
        private void SetEvaluationValue(string bindingId, ref NeoScriptVariableBinding? cachedBinding, object? value, double number)
        {
            if (layout is null)
            {
                SetEvaluationValue(bindingId, value, number);
                return;
            }
            var binding = cachedBinding;
            if (!ReferenceEquals(binding?.Layout, layout))
            {
                if (!layout.Slots.TryGetValue(bindingId, out int slot))
                {
                    SetEvaluationValue(bindingId, value, number);
                    return;
                }
                cachedBinding = binding = new NeoScriptVariableBinding(layout, slot);
            }
            SetSlot(binding!.Slot, value, number);
        }

        internal object? ReadObject(VariablePointer variable)
        {
            for (var env = this; env != null; env = env.Parent)
            {
                if (env.materializing.client != null)
                    return null;
                int index = env.OccupiedSlot(variable);
                if (index >= 0)
                    return env.slotKinds[index] == ValueSlot ? env.slotValues[index].value : null;
                if (env.TryGetDynamicValue(variable, out _))
                    return null;
            }
            return null;
        }

        /// <summary>
        /// Reads a variable through the scope chain. Each frame answers from
        /// the pointer's cached slot when the frame's layout declared it, so a
        /// read from a nested block or callback hashes only frames that hold
        /// dynamic bindings. The value comes back as the return value: copying
        /// the stored struct through an <c>out</c> would pay a GC write barrier
        /// for its reference on every read. <paramref name="remembered"/> is
        /// true when the value is a list <see cref="RememberListAlias"/>
        /// recorded for <paramref name="aliasIndex"/> since no list became an
        /// alias; <paramref name="rowAlias"/> then gets the row it aliased,
        /// if any, and is left alone otherwise.
        /// </summary>
        internal object? ReadVariable(
            VariablePointer variable,
            object aliasIndex,
            out bool found,
            out bool remembered,
            ref NSGetterEvaluator.RowReference? rowAlias)
        {
            if (materializing.client is not null && NeoClient.TracksLocalTaint)
                NeoClient.NoteLocalRead(variable.variableId);
            for (NeoScriptScope? scope = this; scope is not null; scope = scope.Parent)
            {
                int slot = scope.OccupiedSlot(variable);
                if (slot >= 0)
                {
                    found = true;
                    byte kind = scope.slotKinds[slot];
                    if (kind != ValueSlot)
                    {
                        remembered = false;
                        return kind == NumberSlot
                            ? NSGetterEvaluator.Box(scope.slotNumbers[slot])
                            : ((LocalList)scope.slotValues[slot].value!).Snapshot();
                    }
                    // Only RememberListAlias sets the epoch, on the list the
                    // slot still holds, and every store resets it.
                    ref Slot stored = ref scope.slotValues[slot];
                    remembered = stored.aliasEpoch == NSGetterEvaluator.CollectionAliasEpoch
                        && ReferenceEquals(stored.aliasIndex, aliasIndex);
                    if (remembered && stored.rowAlias is not null)
                        rowAlias = stored.rowAlias;
                    return NeoOutReference.Value(stored.value);
                }
                if (scope.TryGetDynamicValue(variable, out EvaluationValue value))
                {
                    found = true;
                    remembered = false;
                    return NeoOutReference.Value(value.Box());
                }
            }
            found = false;
            remembered = false;
            return null;
        }

        /// <summary>
        /// The list a slot local holds as a plain value, when
        /// <see cref="RememberListAlias"/> recorded that it aliases no row in
        /// <paramref name="aliasIndex"/> since no list became an alias: what
        /// <see cref="ReadVariable"/> finds, remembered, with no row alias.
        /// The slot is found as <see cref="NumberSlotHolder"/> finds it, and
        /// outside a materializing root a read notes nothing. Else null.
        /// </summary>
        internal object?[]? ReadRememberedList(VariablePointer variable, object aliasIndex)
        {
            NeoScriptVariableBinding? binding = variable.runtimeBinding;
            if (binding is null || materializing.client is not null)
                return null;
            NeoScriptScope target = this;
            while (!ReferenceEquals(binding.Layout, target.layout))
            {
                if (!target.block
                    || target.hasDynamicBindings
                    || target.externalBindings is not null
                    || !LacksSlot(variable, target.layout))
                {
                    return null;
                }
                target = target.parentScope!;
            }
            int slot = binding.Slot;
            if (target.slotKinds[slot] != ValueSlot)
                return null;
            ref Slot stored = ref target.slotValues[slot];
            // An exact list type is one compare; any other value is left to the general read.
            if (stored.value is not { } value
                || value.GetType() != typeof(object[])
                || stored.aliasEpoch != NSGetterEvaluator.CollectionAliasEpoch
                || !ReferenceEquals(stored.aliasIndex, aliasIndex)
                || stored.rowAlias is not null)
            {
                return null;
            }
            return (object?[])value;
        }

        /// <summary>
        /// Records that the slot <paramref name="variable"/> reads, while it
        /// still holds <paramref name="list"/>, aliased
        /// <paramref name="rowAlias"/>'s row, or nothing when it is null, in
        /// <paramref name="aliasIndex"/> as of <paramref name="epoch"/>, read
        /// before the lookups that found the alias.
        /// </summary>
        internal void RememberListAlias(
            VariablePointer variable,
            object?[] list,
            object aliasIndex,
            int epoch,
            NSGetterEvaluator.RowReference? rowAlias)
        {
            for (NeoScriptScope? scope = this; scope is not null; scope = scope.Parent)
            {
                int slot = scope.OccupiedSlot(variable);
                if (slot >= 0)
                {
                    ref Slot stored = ref scope.slotValues[slot];
                    if (ReferenceEquals(stored.value, list))
                    {
                        // Each reference store pays a GC write barrier; a
                        // constant null or an unchanged index skips it.
                        if (!ReferenceEquals(stored.aliasIndex, aliasIndex))
                            stored.aliasIndex = aliasIndex;
                        if (rowAlias is null)
                            stored.rowAlias = null;
                        else
                            stored.rowAlias = rowAlias;
                        stored.aliasEpoch = epoch;
                    }
                    return;
                }
                if (scope.TryGetDynamicValue(variable, out _))
                    return;
            }
        }

        /// <summary><see cref="ReadVariable"/> for arithmetic: false unless the variable holds a number.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryReadNumber(VariablePointer variable, out double number) =>
            TryReadOwnNumber(variable, out number) || TryReadChainedNumber(variable, out number);

        /// <summary>The usual number read: this frame's own number slot.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryReadOwnNumber(VariablePointer variable, out double number)
        {
            var binding = variable.runtimeBinding;
            if (binding is not null && ReferenceEquals(binding.Layout, layout) && materializing.client is null)
            {
                int slot = binding.Slot;
                if (slotKinds[slot] == NumberSlot)
                {
                    number = slotNumbers[slot];
                    return true;
                }
            }
            number = 0;
            return false;
        }

        /// <summary>
        /// What this frame's own slot holds when that is a plain value, as
        /// stored: an out reference is not read through.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryReadOwnValue(VariablePointer variable, out object? value)
        {
            var binding = variable.runtimeBinding;
            if (binding is not null && ReferenceEquals(binding.Layout, layout) && materializing.client is null)
            {
                int slot = binding.Slot;
                if (slotKinds[slot] == ValueSlot)
                {
                    value = slotValues[slot].value;
                    return true;
                }
            }
            value = null;
            return false;
        }

        /// <summary><see cref="TryReadNumber"/> through the scope chain.</summary>
        internal bool TryReadChainedNumber(VariablePointer variable, out double number)
        {
            if (materializing.client is not null && NeoClient.TracksLocalTaint)
                NeoClient.NoteLocalRead(variable.variableId);
            for (NeoScriptScope? scope = this; scope is not null; scope = scope.Parent)
            {
                // OccupiedSlot, reading the slot's kind once.
                var binding = variable.runtimeBinding;
                if (binding is not null && !ReferenceEquals(binding.Layout, scope.layout) && scope.KnownAbsent(variable))
                    continue;
                int slot = binding is not null && ReferenceEquals(binding.Layout, scope.layout)
                    ? binding.Slot
                    : scope.BindSlot(variable);
                if (slot >= 0)
                {
                    byte kind = scope.slotKinds[slot];
                    if (kind == NumberSlot)
                    {
                        number = scope.slotNumbers[slot];
                        return true;
                    }
                    if (kind != EmptySlot)
                        return NSGetterEvaluator.TryAsDouble(NeoOutReference.Value(scope.slotValues[slot].value), out number);
                }
                if (scope.TryGetDynamicValue(variable, out EvaluationValue value))
                {
                    if (value.IsNumber)
                    {
                        number = value.Number;
                        return true;
                    }
                    return NSGetterEvaluator.TryAsDouble(NeoOutReference.Value(value.Box()), out number);
                }
            }
            number = 0;
            return false;
        }

        // The occupied slot this frame's layout declared for the variable, or -1.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int OccupiedSlot(VariablePointer variable)
        {
            // A binding always names a layout, so a scope without one misses.
            var binding = variable.runtimeBinding;
            if (binding is null || !ReferenceEquals(binding.Layout, layout))
                return BindSlot(variable);
            return slotKinds[binding.Slot] != EmptySlot ? binding.Slot : -1;
        }

        // A read's scope chain is lexical, so the layouts a pointer walks
        // through without a slot are few and are remembered, not rehashed.
        private const int MaxAbsentLayouts = 4;

        // Whether this frame neither declares the variable nor binds it
        // dynamically, the miss BindSlot and TryGetDynamicValue would find.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool KnownAbsent(VariablePointer variable)
        {
            var absent = variable.absentLayouts;
            if (absent is null || externalBindings is not null || layout is null || bindings!.Count > 0)
                return false;
            foreach (var known in absent)
            {
                if (ReferenceEquals(known, layout))
                    return true;
            }
            return false;
        }

        private int BindSlot(VariablePointer variable)
        {
            if (externalBindings is not null || layout is null)
                return -1;
            var absent = variable.absentLayouts;
            if (absent is not null)
                foreach (var known in absent)
                    if (ReferenceEquals(known, layout))
                        return -1;
            if (!layout.Slots.TryGetValue(variable.variableId, out int slot))
            {
                if (absent is null || absent.Length < MaxAbsentLayouts)
                {
                    var grown = new NeoScriptScopeLayout[(absent?.Length ?? 0) + 1];
                    absent?.CopyTo(grown, 0);
                    grown[^1] = layout;
                    variable.absentLayouts = grown;
                }
                return -1;
            }
            variable.runtimeBinding = new NeoScriptVariableBinding(layout, slot);
            return slotKinds[slot] != EmptySlot ? slot : -1;
        }

        // A binding outside the layout's slots: an external or dynamic one.
        private bool TryGetDynamicValue(VariablePointer variable, out EvaluationValue value)
        {
            if (externalBindings is not null)
            {
                bool found = externalBindings.TryGetValue(variable.variableId, out var external);
                value = new EvaluationValue(external);
                return found;
            }
            if (bindings!.Count > 0)
                return bindings.TryGetValue(variable.variableId, out value);
            value = default;
            return false;
        }

        /// <param name="keptSlot">A slot to leave bound, or -1.</param>
        /// <param name="keptParameters">How many leading slots to leave bound.</param>
        /// <summary>Returns the arrays the layout proved only these slots hold.</summary>
        internal void ReturnTemporaryLists(int[] slots)
        {
            foreach (int slot in slots)
            {
                if (slotKinds[slot] == ValueSlot && slotValues[slot].value is object?[] entries)
                    NSGetterEvaluator.TemporaryLists.Return(entries);
            }
        }

        internal void ResetLocals(int keptSlot = -1, int keptParameters = 0)
        {
            if (hasDynamicBindings)
                bindings!.Clear();
            if (occupiedCount > 0)
            {
                // Frames hold a handful of slots: a loop beats Array.Clear's
                // native call. It starts past the kept parameters.
                for (int i = keptParameters; i < slotKinds.Length; i++)
                {
                    if (slotKinds[i] == EmptySlot || i == keptSlot)
                        continue;
                    slotKinds[i] = EmptySlot;
                    slotValues[i].value = null;
                    slotValues[i].aliasIndex = null;
                    slotValues[i].rowAlias = null;
                    occupiedCount--;
                }
                if (keptSlot < 0 && keptParameters == 0)
                    mayHoldLists = false;
            }
            externalBindings?.Clear();
            ClearReadOnlyMarks();
        }

        /// <summary>
        /// Clears locals created by the previous callback body while retaining
        /// the callback's fixed parameter slots for overwrite on the next
        /// entry. The parameter layout is prepared once per operator.
        /// </summary>
        internal void ResetInvocationLocals(int parameterCount)
        {
            // A frame without dynamic bindings holds only its slots, so it
            // skips reading the dictionary's count.
            if (occupiedCount > parameterCount
                || (hasDynamicBindings || externalBindings is not null) && LocalBindingCount > parameterCount)
            {
                ResetLocals();
            }
            ClearReadOnlyMarks();
        }

        internal void BindGeneratorFrame(object? root, object? context)
        {
            SetParameter(layout!.rootSlot, root);
            SetParameter(layout.contextSlot, context);
        }

        internal void ClearGeneratorFrame()
        {
            ClearSlot(layout!.rootSlot);
            ClearSlot(layout.contextSlot);
        }

        private bool ClearSlot(int slot)
        {
            if (slotKinds[slot] == EmptySlot)
                return false;
            slotKinds[slot] = EmptySlot;
            slotValues[slot].value = null;
            slotValues[slot].aliasIndex = null;
            slotValues[slot].rowAlias = null;
            occupiedCount--;
            return true;
        }

        internal bool Remove(string bindingId)
        {
            if (externalBindings is not null)
                return externalBindings.Remove(bindingId);
            return layout is not null && layout.Slots.TryGetValue(bindingId, out int slot) && ClearSlot(slot)
                || bindings!.Remove(bindingId);
        }

        internal bool Remove(LoopBinding loopBinding)
        {
            var binding = loopBinding.runtimeBinding;
            if (binding is null || externalBindings is not null || !ReferenceEquals(binding.Layout, layout))
                return Remove(loopBinding.id);
            return ClearSlot(binding.Slot) || bindings!.Count != 0 && bindings.Remove(loopBinding.id);
        }

        /// <summary><see cref="TryGetValue(string, out object)"/> through the binding's cached slot.</summary>
        internal bool TryGetValue(LoopBinding loopBinding, out object? value)
        {
            var binding = loopBinding.runtimeBinding;
            if (binding is null || externalBindings is not null || !ReferenceEquals(binding.Layout, layout))
                return TryGetValue(loopBinding.id, out value);
            int slot = binding.Slot;
            if (slotKinds[slot] != EmptySlot)
            {
                value = NeoOutReference.Value(SlotValue(slot));
                return true;
            }
            if (bindings!.Count > 0 && bindings.TryGetValue(loopBinding.id, out var stored))
            {
                value = NeoOutReference.Value(stored.Box());
                return true;
            }
            if (Parent is not null)
                return Parent.TryGetValue(loopBinding.id, out value);
            value = null;
            return false;
        }

        internal bool TryGetValue(string bindingId, out object? value)
        {
            if (externalBindings is not null)
            {
                if (externalBindings.TryGetValue(bindingId, out value))
                {
                    value = NeoOutReference.Value(value);
                    return true;
                }
            }
            else
            {
                if (layout is not null && layout.Slots.TryGetValue(bindingId, out int slot) && slotKinds[slot] != EmptySlot)
                {
                    value = NeoOutReference.Value(SlotValue(slot));
                    return true;
                }
                if (bindings!.Count > 0 && bindings.TryGetValue(bindingId, out var stored))
                {
                    value = NeoOutReference.Value(stored.Box());
                    return true;
                }
            }
            if (Parent is not null)
                return Parent.TryGetValue(bindingId, out value);
            value = null;
            return false;
        }

        internal void MarkReadOnly(string bindingId, string error)
        {
            if (readOnlyMarkCount == readOnlyMarks.Length)
                Array.Resize(ref readOnlyMarks, Math.Max(2, readOnlyMarkCount * 2));
            readOnlyMarks[readOnlyMarkCount++] = new ReadOnlyMark { bindingId = bindingId, error = error };
        }

        internal void UnmarkReadOnly(string bindingId)
        {
            int index = ReadOnlyMarkIndex(bindingId);
            if (index < 0)
                return;
            readOnlyMarkCount--;
            Array.Copy(readOnlyMarks, index + 1, readOnlyMarks, index, readOnlyMarkCount - index);
            readOnlyMarks[readOnlyMarkCount] = default;
        }

        private void ClearReadOnlyMarks()
        {
            if (readOnlyMarkCount == 0)
                return;
            Array.Clear(readOnlyMarks, 0, readOnlyMarkCount);
            readOnlyMarkCount = 0;
        }

        private int ReadOnlyMarkIndex(string bindingId)
        {
            for (int index = readOnlyMarkCount - 1; index >= 0; index--)
            {
                string? marked = readOnlyMarks[index].bindingId;
                if (ReferenceEquals(marked, bindingId))
                    return index;
                // Short names of one length are common: a differing first
                // character rejects without the full comparison's call.
                if (marked is not null
                    && bindingId is not null
                    && (marked.Length != bindingId.Length || marked.Length != 0 && marked[0] != bindingId[0]))
                {
                    continue;
                }
                if (string.Equals(marked, bindingId))
                    return index;
            }
            return -1;
        }

        /// <summary>
        /// <see cref="TryGetReadOnlyError"/> without its error. Marks are
        /// rare, so the usual chain answers from its counts without a call.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsMarkedReadOnly(VariablePointer variable)
        {
            // One walk: TryGetReadOnlyError's, which skips unmarked scopes.
            for (NeoScriptScope? scope = this; scope is not null; scope = scope.parentScope)
            {
                if (scope.readOnlyMarkCount != 0 && scope.ReadOnlyMarkIndex(variable.variableId) >= 0)
                    return true;
            }
            return false;
        }

        internal bool TryGetReadOnlyError(string bindingId, out string? error)
        {
            for (NeoScriptScope? scope = this; scope is not null; scope = scope.Parent)
            {
                // Only foreach iterators and catch messages mark a scope.
                if (scope.readOnlyMarkCount == 0)
                    continue;
                int index = scope.ReadOnlyMarkIndex(bindingId);
                if (index >= 0)
                {
                    error = scope.readOnlyMarks[index].error;
                    return true;
                }
            }
            error = null;
            return false;
        }

        internal void EndRetention()
        {
            retention = null;
            ResetLocals();
        }

        internal void RetainBindings(NeoScriptExecutor.GeneratorRetention owner)
        {
            retention = owner;
            if (externalBindings is not null)
                foreach (var value in externalBindings.Values)
                    owner.Track(value);
            else
                foreach (var binding in bindings!.Values)
                    owner.Track(binding.Box());
            for (int slot = 0; slot < slotKinds.Length; slot++)
                if (slotKinds[slot] != EmptySlot)
                    owner.Track(SlotValue(slot));
        }

        /// <summary>
        /// Makes rows for the detached objects this frame's own bindings hold.
        /// A suspended frame keeps them past this turn, as it keeps the rows
        /// an object built as rows has, so its cleanup collects them alike.
        /// </summary>
        internal void AttachDetachedBindings(NSGetterEvaluator.Context ctx)
        {
            List<NeoScriptObject>? detached = null;
            if (externalBindings is not null)
            {
                foreach (object? value in externalBindings.Values)
                {
                    if (value is NeoScriptObject { attachedId: null } local)
                        (detached ??= new()).Add(local);
                }
            }
            else
            {
                foreach (EvaluationValue binding in bindings!.Values)
                {
                    if (binding.Box() is NeoScriptObject { attachedId: null } local)
                        (detached ??= new()).Add(local);
                }
            }
            for (int slot = 0; slot < slotKinds.Length; slot++)
            {
                if (slotKinds[slot] == ValueSlot && slotValues[slot].value is NeoScriptObject { attachedId: null } local)
                    (detached ??= new()).Add(local);
            }
            if (detached is null)
                return;
            foreach (NeoScriptObject local in detached)
                NSGetterEvaluator.AttachDetached(local, ctx);
        }

        internal Dictionary<string, object?> Materialize()
        {
            var result = Parent?.Materialize()
                ?? new Dictionary<string, object?>(StringComparer.Ordinal);
            if (externalBindings is not null)
                foreach (var binding in externalBindings)
                    result[binding.Key] = binding.Value;
            else if (bindings is not null)
                foreach (var binding in bindings)
                    result[binding.Key] = binding.Value.Box();
            if (layout is not null)
                foreach (var pair in layout.Slots)
                    if (slotKinds[pair.Value] != EmptySlot)
                        result[pair.Key] = SlotValue(pair.Value);
            return result;
        }
    }
}
