// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    public class NeoScriptSequenceTests
    {
        private NeoClient client = null!;
        private NSGetterEvaluator.Context context = null!;
        private JObject bodies = null!;
        private static JObject? sharedBodies;

        [SetUp]
        public void Setup()
        {
            client = NeoTestSaveStack.LoadClient(File.ReadAllText("Packages/com.ryanbliss.neocompose/Tests/synth-example.json"));
            context = new NSGetterEvaluator.Context(client, null, null);
            bodies = sharedBodies ??= (JObject)JObject.Parse(NeoScriptSequenceParityFixture.Json)["bodies"]!;
        }

        [TearDown]
        public void Teardown() => client.Dispose();

        private object? Run(string name, params object?[] arguments) =>
            NSGetterEvaluator.Evaluate(bodies[name]!.ToObject<FunctionWithReturnType>()!, context, arguments);

        [TestCase(MemberKind.Vector2, "Vector2")]
        [TestCase(MemberKind.Color, "Color")]
        [TestCase(MemberKind.Enum, "Element")]
        public void InterpolationAndDebugUseTheClosedSequenceLabel(MemberKind kind, string label)
        {
            client.ProjectDataForRuntime.interfaces[NeoSequenceContract.Enumerable] = new Interface
            {
                id = NeoSequenceContract.Enumerable,
                name = "IEnumerable",
                genericParams = new() { new() { id = NeoSequenceContract.EnumerableElement, name = "T" } },
            };
            TypeInfo element = kind == MemberKind.Enum
                ? new EnumTypeInfo { type = kind, required = false, enumId = "enum-element" }
                : new PrimitiveTypeInfo { type = kind, required = false };
            var sequence = new InterfaceTypeInfo
            {
                type = MemberKind.Interface,
                required = true,
                interfaceId = NeoSequenceContract.Enumerable,
                typeArguments = new()
                {
                    [NeoSequenceContract.EnumerableElement] = new CollectionTypeInfo
                    {
                        type = MemberKind.List,
                        required = true,
                        entryTypeInfo = element
                    }
                },
            };
            var generic = new FunctionGenericTypeInfo { type = MemberKind.Generic, required = true, index = 0, ownerMemberId = "Format" };
            object? value = Run("QueryCleanup");
            var scope = new NeoScriptScope(new Dictionary<string, object?> { ["value"] = value });
            context.BindFunctionTypeArguments(new TypeInfo[] { sequence });
            string expected = $"<IEnumerable<List<{label}?>> unenumerated>";
            foreach (TypeInfo type in new TypeInfo[] { sequence, generic })
            {
                var pointer = new StringifyPointer
                {
                    type = PointerKind.Stringify,
                    sourceType = type,
                    pointer = new VariablePointer { type = PointerKind.Variable, variableId = "value" }
                };
                Assert.That(NSGetterEvaluator.EvaluatePointer(pointer, scope, context), Is.EqualTo(expected));
                Assert.That(NSGetterEvaluator.FormatDebugValue(value, type, context), Is.EqualTo(expected));
            }
        }

        [Test]
        public void DebugTruncatesLongSequenceNames()
        {
            client.ProjectDataForRuntime.interfaces[NeoSequenceContract.Enumerable] = new Interface
            {
                id = NeoSequenceContract.Enumerable,
                name = new string('s', 5000)
            };
            var type = new InterfaceTypeInfo { type = MemberKind.Interface, required = true, interfaceId = NeoSequenceContract.Enumerable };
            string formatted = NSGetterEvaluator.FormatDebugValue(Run("QueryCleanup"), type, context);
            Assert.That(formatted.Length, Is.EqualTo(4096));
            Assert.That(formatted, Does.EndWith("… [truncated]"));
        }

        [Test]
        public void ReturnedCollectionCursorKeepsItsClosedElementOutsideTheGenericCall()
        {
            var parameter = new FunctionGenericTypeInfo { type = MemberKind.Generic, required = true, ownerMemberId = "get", index = 0 };
            context.BindFunctionTypeArguments(new TypeInfo[] { NeoSequenceContract.Int });
            var scope = new NeoScriptScope(new Dictionary<string, object?> { ["items"] = new object?[] { 2d } });
            var cursor = NSGetterEvaluator.EvaluatePointer(new SequenceConversionPointer
            {
                type = PointerKind.SequenceConversion,
                operation = "getEnumerator",
                pointer = new VariablePointer { type = PointerKind.Variable, variableId = "items" },
                elementType = parameter,
            }, scope, context);
            context.BindFunctionTypeArguments(null);
            var protocol = new InterfaceTypeInfo
            {
                type = MemberKind.Interface,
                required = true,
                interfaceId = NeoSequenceContract.Enumerator,
                typeArguments = new() { [NeoSequenceContract.EnumeratorElement] = NeoSequenceContract.Int },
            };
            Assert.That(NSGetterEvaluator.IsIntrinsicSequence(cursor, protocol, context), Is.True);
            using var view = NeoSequences.ReadEnumerator<int>(client, cursor, NeoSequenceContract.Int, value => Convert.ToInt32(value))!;
            Assert.That(view.MoveNext(), Is.True);
            Assert.That(view.Current, Is.EqualTo(2));
            Assert.That(view.MoveNext(), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OnlyDirectCollectionForwardersKeepAnEnclosingScanReplayable(bool extraWork)
        {
            var data = NeoTestExport.Read(File.ReadAllText("Packages/com.ryanbliss.neocompose/Tests/generic-sequence-return-export.json"));
            var enumerable = data.classes.Values.Single(type => type.name == "StatusEffects");
            var body = ((NSFunctionMember)data.members[enumerable.schema["GetEnumerator"]]).action!;
            if (extraWork)
                body.instructions = new[] { new IfInstruction { type = InstructionKind.If, branches = Array.Empty<ConditionalBranch>() }, body.instructions[0] };
            using var fixture = NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
            var probe = data.classes.Values.Single(type => type.name == "Probe");
            var loop = ((NSFunctionMember)data.members[probe.schema["ConcreteLoop"]]).action;
            var call = (CallFunctionPointer)((ReturnInstruction)loop.instructions[0]).pointer!;
            var ctx = new NSGetterEvaluator.Context(fixture, null, null);
            var effects = NSGetterEvaluator.EvaluatePointer(call.receiver.pointer!, new NeoScriptScope(0), ctx);
            var generation = new NeoClient.SequenceGeneration("row", "getter") { replayBody = Array.Empty<Instruction>() };
            fixture.ActiveSequenceOwners = new[] { generation };
            try
            {
                var cursor = NSGetterEvaluator.AcquireSequenceCursor(effects, NeoSequenceContract.Int, ctx);
                NSGetterEvaluator.DisposeSequenceCursor(cursor, ctx);
                Assert.That(generation.volatileSource, Is.EqualTo(extraWork));
            }
            finally
            {
                fixture.ActiveSequenceOwners = null;
            }
        }

        [Test]
        public void OverflowDispatchDistinguishesClassesSharingOneMember()
        {
            var data = NeoTestExport.Read(File.ReadAllText("Packages/com.ryanbliss.neocompose/Tests/generic-sequence-return-export.json"));
            var enumerable = data.classes.Values.Single(type => type.name == "StatusEffects");
            using var fixture = NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
            var probe = data.classes.Values.Single(type => type.name == "Probe");
            var loop = ((NSFunctionMember)data.members[probe.schema["ConcreteLoop"]]).action;
            var call = (CallFunctionPointer)((ReturnInstruction)loop.instructions[0]).pointer!;
            var ctx = new NSGetterEvaluator.Context(fixture, null, null);
            var effects = NSGetterEvaluator.EvaluatePointer(call.receiver.pointer!, new NeoScriptScope(0), ctx);
            // Fill one site with distinct dispatch classes that all share one implementation.
            var site = new CallFunctionPointer { memberKey = "GetEnumerator", receiver = call.receiver };
            string memberId = enumerable.schema["GetEnumerator"];
            for (int i = 0; i < NSGetterEvaluator.CallSiteTarget.MaxTargets; i++)
                site.resolvedTargets = new NSGetterEvaluator.CallSiteTarget(fixture, $"prior-{i}", memberId, site.resolvedTargets);
            site.uncachedTarget = new NSGetterEvaluator.CallSiteTarget(fixture, "overflow", memberId, null);
            var target = NSGetterEvaluator.ResolveCallTarget(site, effects, ctx);
            Assert.That(target!.memberId, Is.EqualTo(memberId));
            Assert.That(target.receiverClassId, Is.EqualTo(enumerable.id));
            Assert.That(NSGetterEvaluator.ResolveCallTarget(site, effects, ctx), Is.SameAs(target));
        }

        [Test]
        public void ClassGenericGetEnumeratorReturnsAClosedCursorToItsHost()
        {
            // The exported StatusEffects<T> implements IEnumerable<T> with Effects.GetEnumerator().
            var data = NeoTestExport.Read(File.ReadAllText("Packages/com.ryanbliss.neocompose/Tests/generic-sequence-return-export.json"));
            using var fixture = NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
            var probe = data.classes.Values.Single(type => type.name == "Probe");
            var result = NeoMemberNSFunction.GetOrCreateStatic(fixture, probe.schema["ClassCursor"]).InvokeStatic(Array.Empty<object?>());
            using var cursor = NeoSequences.ReadEnumerator<int>(fixture, result, NeoSequenceContract.Int, Convert.ToInt32)!;
            Assert.That(cursor.MoveNext(), Is.True);
            Assert.That(cursor.Current, Is.EqualTo(7));
            Assert.That(cursor.MoveNext(), Is.False);
            Assert.That(NeoMemberNSFunction.GetOrCreateStatic(fixture, probe.schema["ConcreteLoop"]).InvokeStatic(Array.Empty<object?>()),
                Is.EqualTo(3));
        }

        [Test]
        public void InterpolationResolvesAMethodParameterForwardingAClassParameter()
        {
            var classParameter = new GenericTypeInfo { type = MemberKind.Generic, required = true, ownerClassId = "class-holder", genericParamId = "T" };
            var methodParameter = new FunctionGenericTypeInfo { type = MemberKind.Generic, required = true, ownerMemberId = "format", index = 0 };
            context.BindFunctionTypeArguments(new TypeInfo[] { classParameter });
            context.initializerGenericEnv = new Dictionary<string, NeoGenericEnvEntry> { ["T"] = NeoGenericEnvEntry.Bound("member-element") };
            var options = client.ProjectDataForRuntime.enums["enum-element"].options;
            var option = options.First();
            var scope = new NeoScriptScope(new Dictionary<string, object?> { ["value"] = new object?[] { option.Key } });
            var value = new VariablePointer { type = PointerKind.Variable, variableId = "value" };
            string Interpolate(TypeInfo type) => (string)NSGetterEvaluator.EvaluatePointer(
                new StringifyPointer { type = PointerKind.Stringify, sourceType = type, pointer = value }, scope, context)!;
            string expected = Interpolate(new EnumTypeInfo { type = MemberKind.Enum, required = true, enumId = "enum-element" });
            Assert.That(Interpolate(classParameter), Is.EqualTo(expected));
            Assert.That(Interpolate(methodParameter), Is.EqualTo(expected));
        }

        [Test]
        public void EnumerableQueriesPreserveListAndDictionaryCalls()
        {
            object? left = Run("Powers", 3d);
            object? right = Run("Powers", 2d);
            Assert.That(Run("QueryZip", left, right), Is.EqualTo(new[] { 2d, 4d }));
            Assert.That(Run("QueryConcat", left, right), Is.EqualTo(new[] { 1d, 2d, 4d, 1d, 2d }));
            Assert.That(Run("QueryFlatten", new object[] { new[] { left, right } }), Is.EqualTo(new[] { 1d, 2d, 4d, 1d, 2d }));
            Assert.That(Run("QueryCount", left), Is.EqualTo(3d));
            Assert.That(Run("QueryOrdered", left), Is.EqualTo(new[] { 4d, 2d, 1d }));
            Assert.That(Run("QueryList", new object[] { new object[] { 1d, 2d, 4d } }), Is.EqualTo(6d));
            var dictionary = new Dictionary<string, object?> { ["a"] = 3d, ["b"] = 7d };
            Assert.That(Run("QueryDictionary", dictionary), Is.EqualTo(3d));
            Assert.That(Run("QueryDictionarySequence", dictionary), Is.EqualTo(10d));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void QueryMutationInvalidatesOldAndNewIr(bool oldQueryIr)
        {
            var body = (JObject)bodies["QueryMutation"]!.DeepClone();
            if (oldQueryIr)
            {
                foreach (var marker in body.Descendants().OfType<JProperty>().Where(p => p.Name == "lazyElementType").ToArray())
                    marker.Remove();
                foreach (var pointer in body.Descendants().OfType<JObject>()
                    .Where(value => (string?)value["operation"] == "queryEnumerable").ToArray())
                    pointer.Replace(pointer["pointer"]!.DeepClone());
            }
            Assert.That(() => NSGetterEvaluator.Evaluate(body.ToObject<FunctionWithReturnType>()!, context),
                Throws.Exception.With.Message.Contains("Collection was modified; enumeration operation may not execute."));
        }

        [Test]
        public void DeferredQueriesReadThroughAliasesAndRetainCallbacks()
        {
            Assert.That(Run("QueryLive"), Is.EqualTo(37d));
            var powers = Run("Powers", 3d);
            var query = Run("QueryDeferred", powers, 1d);
            Assert.That(Run("QueryFirst", query), Is.EqualTo(4d));
            Assert.That(Run("Collect", query), Is.EqualTo(new[] { 4d, 8d }));
            var ordered = Run("QueryChain", powers);
            Assert.That(Run("QueryFirst", ordered), Is.EqualTo(4d));
            Assert.That(Run("QueryIndex", ordered, 1d), Is.EqualTo(2d));
            Assert.That(Run("QueryCount", ordered), Is.EqualTo(3d));
            Assert.That(Run("Collect", ordered), Is.EqualTo(new[] { 4d, 2d, 1d }));
        }

        [Test]
        public void DeferredTerminalsCheckTheSequenceOwner()
        {
            object? source = Run("QueryChain", Run("Powers", 3d));
            using var other = NeoTestSaveStack.LoadClient(File.ReadAllText("Packages/com.ryanbliss.neocompose/Tests/synth-example.json"));
            context = new NSGetterEvaluator.Context(other, null, null);
            foreach (var name in new[] { "QueryFirst", "QueryCount", "Collect" })
                Assert.That(() => Run(name, source), Throws.Exception.With.Message.Contains("different project client"));
            Assert.That(() => Run("QueryIndex", source, 1d), Throws.Exception.With.Message.Contains("different project client"));
        }

        [Test]
        public void RejectsExcessiveDeferredQueryDepthBeforeAdvancing()
        {
            object? query = Run("Powers", 1d);
            for (int i = 0; i < 64; i++)
                query = Run("QueryTake", query, 1d);
            Assert.That(Run("QueryFirst", query), Is.EqualTo(1d));
            Assert.That(() => Run("QueryTake", query, 1d), Throws.Exception.With.Message.Contains("query depth exceeded"));
        }

        [Test]
        public void NestedSelectManyResultsCountTowardTheDepthLimit()
        {
            object? query = Run("Powers", 1d);
            for (int i = 0; i < 63; i++)
                query = Run("QueryNested", query);
            var atLimit = Run("QueryTake", query, 1d);
            query = Run("QueryNested", query);
            var mixed = Run("QueryTake", query, 1d);
            var deep = Run("QueryNested", query);
            foreach (var name in new[] { "QueryCount", "QueryContains", "Collect" })
            {
                Assert.That(() => Run(name, deep), Throws.Exception.With.Message.Contains("query depth exceeded"));
                Assert.That(() => Run(name, mixed), Throws.Exception.With.Message.Contains("query depth exceeded"));
                Assert.That(Run(name, atLimit), Is.EqualTo(Run(name, query)));
            }
            Assert.That(Run("QueryCount", query), Is.EqualTo(1d));
            Assert.That(Run("QueryContains", query), Is.False);
            Assert.That(Run("Collect", query), Is.EqualTo(new object?[] { 1d }));
        }

        [Test]
        public void NestedQueryCountsCheckForOverflow()
        {
            object source = Enumerable.Repeat<object?>(1d, 46341).ToArray();
            Assert.That(() => Run("QueryFlatSize", source), Throws.Exception.With.Message.Contains("overflow"));
        }

        [Test]
        public void DeferredTakeReopensItsGeneratorWithoutReadingPastTheLimit()
        {
            object? query = Run("QueryTake", Run("QueryShortCircuit"), 1d);
            Assert.That(Run("QueryCount", query), Is.EqualTo(1d));
            Assert.That(Run("QueryFirst", query), Is.EqualTo(1d));
            Assert.That(Run("QueryCount", Run("QueryTake", Run("QueryCleanup"), 0d)), Is.EqualTo(0d));
            object? cleanup = Run("QueryTake", Run("QueryCleanup"), 1d);
            Assert.That(() => Run("QueryFirst", cleanup), Throws.Exception.With.Message.Contains("query cleanup"));
        }

        [Test]
        public void QueryShortCircuitDisposesEnteredGenerators()
        {
            Assert.That(Run("QueryAny", Run("QueryShortCircuit")), Is.True);
            Assert.That(Run("QueryFirst", Run("QueryShortCircuit")), Is.EqualTo(1d));
            Assert.That(() => Run("QueryAny", Run("QueryCleanup")), Throws.Exception.With.Message.Contains("query cleanup"));
            Assert.That(() => Run("QueryZip", Run("QueryCleanup"), Array.Empty<object>()), Throws.Exception.With.Message.Contains("query cleanup"));
        }

        [Test]
        public void CollectionTypesSurviveInterfaceGenericAndTypeTestBoundaries()
        {
            Assert.That(Run("EmptyAliases"), Is.True);
            Assert.That(Run("Inspect", new object[] { Array.Empty<object>() }), Is.True);
            Assert.That(Run("Inspect", new object[] { new object[] { 1d, 2d } }), Is.True);
            context.BindFunctionTypeArguments(new TypeInfo[] { new CollectionTypeInfo
            {
                type = MemberKind.List, required = true, entryTypeInfo = NeoSequenceContract.Int
            } });
            Assert.That(Run("InspectGeneric", new object[] { Array.Empty<object>() }), Is.True);
            context.BindFunctionTypeArguments(null);
            Assert.That(Run("InspectNested", new object[] { new object[] { Array.Empty<object>(), new object[] { 1d } } }), Is.EqualTo(2d));
        }

        [TestCase("InspectInner")]
        [TestCase("InspectTuple")]
        [TestCase("InspectSwitch")]
        public void GenericOperandTypesCloseAtTypeTests(string name)
        {
            var list = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = NeoSequenceContract.Int };
            context.BindFunctionTypeArguments(new TypeInfo[] { list });
            Assert.That(Run(name, new object[] { new object[] { new object[0] } }), Is.True);
            context = new NSGetterEvaluator.Context(client, null, null);
            context.BindFunctionTypeArguments(new TypeInfo[] { NeoSequenceContract.Int });
            Assert.That(Run(name, new object[] { new object[] { 1d } }), Is.False);
            list = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true } };
            context = new NSGetterEvaluator.Context(client, null, null);
            context.BindFunctionTypeArguments(new TypeInfo[] { list });
            Assert.That(Run(name, new object[] { new object[] { new object[0] } }), Is.False);
        }

        [Test]
        public void NonSequenceCapabilityGuardDoesNotResolveGenericBindings()
        {
            Assert.That(Run("CapabilityGuard", new object[] { new object[] { new Dictionary<string, object?>() } }), Is.False);
        }

        [Test]
        public void WideningRetainsCollectionsThroughMergesTuplesAndLocalIndexWrites()
        {
            Assert.That(Run("WidenedMerges", false, 0d), Is.True);
            Assert.That(Run("WidenedMerges", true, 1d), Is.True);
            Assert.That(Run("WidenedTuple"), Is.True);
            Assert.That(Run("WidenedAlias"), Is.True);
            Assert.That(Run("LocalSequenceSlots"), Is.True);
            Assert.That(Run("Sum", Run("WidenedReturn", null, new object[] { 1d, 2d })), Is.EqualTo(3d));
        }

        [Test]
        public void TypedLoopAndCallbackBindingsRetainSequenceTypes()
        {
            Assert.That(Run("TypedBindings"), Is.True);
            Assert.That(Run("TypedSequenceLoop", Run("ListGenerator")), Is.True);
            Assert.That(Run("Sum", Run("TypedYield", Run("ListGenerator"))), Is.EqualTo(2d));
            context = new NSGetterEvaluator.Context(client, null, null);
            context.BindFunctionTypeArguments(new TypeInfo[] { new CollectionTypeInfo
            {
                type = MemberKind.List, required = true, entryTypeInfo = NeoSequenceContract.Int
            } });
            Assert.That(Run("ConstraintSum", new object[] { new object[] { 1d, 2d } }), Is.EqualTo(3d));
        }

        [Test]
        public void GeneratorKeepsLoopStateAndCanBeEnumeratedIndependently()
        {
            object? values = Run("Powers", 4d);
            Assert.That(Run("Sum", values), Is.EqualTo(15d));
            Assert.That(Run("Sum", values), Is.EqualTo(15d));
            Assert.That(Run("Collect", Run("Flow")), Is.EqualTo(new object[] { 1d, 30d, 4d }));
        }

        [Test]
        public void CleanupRunsOnceForEnteredRegionsAndNeverForUnstartedCursor()
        {
            Assert.That(Run("Unstarted", Run("Cleanup")), Is.EqualTo(7d));
            Assert.That(() => Run("Started", Run("Cleanup")), Throws.Exception.With.Message.Contains("cleanup"));
        }

        [Test]
        public void CleanupErrorHasTheGeneratorsOwnSourceFrame()
        {
            var error = Assert.Catch(() => Run("Started", Run("Cleanup")));
            var frames = (IReadOnlyList<NeoScriptStackFrame>)error!.Data["neoScriptFrames"]!;
            Assert.That(frames.Any(frame => frame.Name == (string)bodies["Cleanup"]!["source"]!["name"]!), Is.True);
        }

        [Test]
        public void CurrentAndRemainingMaterializationShareCursorPosition()
        {
            object? sequence = Run("Powers", 3d);
            var cursor = (NSGetterEvaluator.ScriptCursor)Run("Cursor", sequence)!;
            Assert.That(() => cursor.Current(context), Throws.TypeOf<NSGetterRuntimeError>());
            Assert.That(cursor.MoveNext(context), Is.True);
            Assert.That(cursor.Current(context), Is.EqualTo(1d));
            Assert.That(cursor.Current(context), Is.EqualTo(1d));
            Assert.That(Run("Remaining", cursor), Is.EqualTo(new object[] { 2d, 4d }));
            Assert.That(cursor.MoveNext(context), Is.False);
            Assert.That(() => cursor.Current(context), Throws.TypeOf<NSGetterRuntimeError>());
            Assert.That(Run("Remaining", cursor), Is.Empty);
        }

        [Test]
        public void RangesAreUpperExclusiveAndEmptyWhenReversed()
        {
            Assert.That(Run("Collect", Run("Range", 2d, 5d)), Is.EqualTo(new object[] { 2d, 3d, 4d }));
            Assert.That(Run("Collect", Run("Range", 5d, 2d)), Is.Empty);
        }

        [Test]
        public void DirectAndGeneratorRangesRejectUnsafeBoundsBeforeIteration()
        {
            Assert.That(Run("DirectRange", 2d, 5d), Is.EqualTo(9d));
            Assert.That(() => Run("DirectRange", 0d, 9007199254740992d), Throws.Exception.With.Message.Contains("safe int"));
            Assert.That(() => Run("Sum", Run("Powers", 9007199254740992d)), Throws.Exception.With.Message.Contains("safe int"));
        }

        [TestCase("First")]
        [TestCase("Break")]
        public void EarlyExitUnwindsFinallyBlocksInOrder(string consumer)
        {
            var log = NSGetterEvaluator.KeepDerived(new Dictionary<string, object?> { ["value"] = 0d }, null, true);
            Run(consumer, Run("CleanupOrder", log));
            Assert.That(log["value"], Is.EqualTo(23d));
        }

        [Test]
        public void NestedGenericAndContextualConversionsMatchTheSharedFixture()
        {
            object? values = Run("Range", 1d, 3d);
            Assert.That(Run("Collect", Run("Nested", values)), Is.EqualTo(new object[] { 10d, 11d, 20d, 21d }));
            Assert.That(Run("Boundaries", values), Is.EqualTo(12d));
            context.BindFunctionTypeArguments(new TypeInfo[] { NeoSequenceContract.Int });
            object? one = Run("One", 42d);
            context.BindFunctionTypeArguments(null);
            Assert.That(Run("Collect", one), Is.EqualTo(new object[] { 42d }));
            Assert.That(Run("Collect", Run("Coalesce", null, values)), Is.EqualTo(new object[] { 1d, 2d }));
            Assert.That(Run("CoalesceList", null, values), Is.EqualTo(new object[] { 1d, 2d }));
            Assert.That(Run("Remaining", Run("CoalesceCursor", null, values)), Is.EqualTo(new object[] { 1d, 2d }));
        }

        [Test]
        public void RetentionTrackingDoesNotKeepDiscardedLocalGraphsAlive()
        {
            var retention = new NeoScriptExecutor.GeneratorRetention();
            WeakReference discarded = TrackTemporaryGraph(retention, context);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.That(discarded.IsAlive, Is.False);
            GC.KeepAlive(retention);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static WeakReference TrackTemporaryGraph(NeoScriptExecutor.GeneratorRetention retention, NSGetterEvaluator.Context context)
        {
            var value = new LocalList(new object[] { 1d }, 2d, null, true);
            retention.Track(value);
            retention.Flush(context);
            return new WeakReference(value);
        }

        [Test]
        public void ScopedBreakUnwindsTheCursorAndLeavesTheGeneratorReusable()
        {
            context.allocationTracker.EnterExecution();
            try
            {
                var growing = Run("Growing", 3d);
                Assert.That(Run("Break", growing), Is.EqualTo(0d));
                Assert.IsNull(context.allocationTracker.ActiveGeneratorRetention);
                Assert.That(Run("Collect", growing), Is.EqualTo(new object[] { 0d, 1d, 2d, 2d }));
            }
            finally
            {
                context.allocationTracker.ExitExecution(client, context, default);
            }
        }

        [Test]
        public void ThrowingScopedLoopKeepsTheOuterGeneratorsRetention()
        {
            var tracker = context.allocationTracker;
            tracker.EnterExecution();
            var outer = new NeoScriptExecutor.GeneratorRetention();
            tracker.ActiveGeneratorRetention = outer;
            try
            {
                Assert.That(() => Run("Sum", Run("Powers", 9007199254740992d)),
                    Throws.Exception.With.Message.Contains("safe int"));
                Assert.AreSame(outer, tracker.ActiveGeneratorRetention);
                Assert.That(Run("Sum", Run("Graph", 8d)), Is.EqualTo(8d));
                Assert.AreSame(outer, tracker.ActiveGeneratorRetention);
            }
            finally
            {
                tracker.ActiveGeneratorRetention = null;
                tracker.ExitExecution(client, context, default);
            }
        }

        [Test]
        public void GrowingLocalGraphsSurviveSuspension()
        {
            Assert.That(Run("Collect", Run("Growing", 3d)), Is.EqualTo(new object[] { 0d, 1d, 2d, 2d }));
            Assert.That(Run("Sum", Run("Graph", 8d)), Is.EqualTo(8d));
        }

        [TestCase("InterfaceDefault")]
        [TestCase("ListDefault")]
        [TestCase("DictionaryDefault")]
        public void InitializersRejectRuntimeSequencesAtAnyStoredDepth(string name)
        {
            var body = bodies[name]!.ToObject<FunctionWithReturnType>()!;
            var member = new ClassMember { id = "default-sequence", name = "Values", kind = MemberKind.Class };
            var init = new InitializerBody { code = "runtime factory", compiled = body };
            Assert.That(() => NeoGeneratedTypesSupport.EvaluateInitializer(client, context, default, null, member, init, null),
                Throws.Exception.With.Message.Contains("requires an authored class"));
        }

        [Test]
        public void StaleYieldMetadataIsRejectedBeforeExecution()
        {
            var body = bodies["Powers"]!.ToObject<FunctionWithReturnType>()!;
            body.generator = null;
            Assert.That(() => NSGetterEvaluator.Evaluate(body, context, new object?[] { 3d }), Throws.Exception.With.Message.Contains("Yield"));
        }
    }
}
