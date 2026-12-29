// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using JsonMember = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Tests
{
    public partial class NSFunctionRuntimeTests
    {
        [Test]
        public void PreparedSlotsPreserveShadowingExternalScopesAndLayoutChanges()
        {
            var argument = Argument("amount", MemberKind.Int);
            var body = Action(IntType(), new[] { argument }, VariableDeclaration("saved", Number(1), IntType()), Return(Variable("saved")));
            var layout = new NeoScriptScopeLayout(body);
            var scope = new NeoScriptScope(layout);
            scope.SetEvaluationValue("saved", NSGetterEvaluator.ArithmeticValue.BareNumber, 7d);
            var pointer = Variable("saved");
            var aliasIndex = new object();
            NSGetterEvaluator.RowReference? noAlias = null;
            Assert.That(scope.ReadVariable(pointer, aliasIndex, out bool found, out _, ref noAlias), Is.EqualTo(7d));
            Assert.That(found, Is.True);
            Assert.That(scope.TryReadNumber(pointer, out double number), Is.True);
            Assert.That(number, Is.EqualTo(7d));
            var child = scope.CreateChild();
            child["saved"] = 99d;
            Assert.That(child.ReadVariable(pointer, aliasIndex, out found, out _, ref noAlias), Is.EqualTo(99d));
            Assert.That(found, Is.True);
            scope.ResetLocals();
            Assert.That(scope.ReadVariable(pointer, aliasIndex, out found, out _, ref noAlias), Is.Null);
            Assert.That(found, Is.False);
            Assert.That(scope.TryReadNumber(pointer, out _), Is.False);
            var changedBody = Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(),
                VariableDeclaration("other", Number(0), IntType()), VariableDeclaration("saved", Number(1), IntType()), Return(Variable("saved")));
            var changed = new NeoScriptScope(new NeoScriptScopeLayout(changedBody));
            changed["saved"] = 42d;
            Assert.That(changed.ReadVariable(pointer, aliasIndex, out found, out _, ref noAlias), Is.EqualTo(42d));
            Assert.That(found, Is.True);
            Assert.That(JObject.FromObject(pointer).Property("runtimeBinding"), Is.Null);
            var external = new Dictionary<string, object?>();
            var wrapped = new NeoScriptScope(external);
            wrapped.SetEvaluationValue("saved", NSGetterEvaluator.ArithmeticValue.BareNumber, 12d);
            Assert.That(external["saved"], Is.EqualTo(12d));
            external["saved"] = 13d;
            Assert.That(wrapped.TryGetValue("saved", out var visible), Is.True);
            Assert.That(visible, Is.EqualTo(13d));
        }

        [Test]
        public void ListAliasMemoHoldsUntilAListAliasChangesOrTheSlotChanges()
        {
            var body = Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(),
                VariableDeclaration("items", Number(0), IntType()), Return(Variable("items")));
            var scope = new NeoScriptScope(new NeoScriptScopeLayout(body));
            var list = new object?[] { 1d };
            scope["items"] = list;
            var pointer = Variable("items");
            var aliasIndex = new object();
            NSGetterEvaluator.RowReference? rowAlias = null;
            bool Remembered(object index)
            {
                rowAlias = null;
                Assert.That(scope.ReadVariable(pointer, index, out _, out bool remembered, ref rowAlias), Is.SameAs(list));
                return remembered;
            }

            Assert.That(Remembered(aliasIndex), Is.False, "Nothing was remembered yet.");
            scope.RememberListAlias(pointer, list, aliasIndex, NSGetterEvaluator.CollectionAliasEpoch, null);
            Assert.That(Remembered(aliasIndex), Is.True);
            Assert.That(rowAlias, Is.Null, "A plain list names no row.");
            Assert.That(Remembered(new object()), Is.False, "Another alias index was not checked.");

            NSGetterEvaluator.NoteCollectionAlias();
            Assert.That(Remembered(aliasIndex), Is.False, "A list became an alias since.");

            var row = new NSGetterEvaluator.RowReference("items-row", NeoValueOwnership.Save);
            scope.RememberListAlias(pointer, list, aliasIndex, NSGetterEvaluator.CollectionAliasEpoch, row);
            Assert.That(Remembered(aliasIndex), Is.True);
            Assert.That(rowAlias, Is.SameAs(row));
            NSGetterEvaluator.NoteCollectionAlias();
            Assert.That(Remembered(aliasIndex), Is.False, "A list alias changed since.");

            scope.RememberListAlias(pointer, list, aliasIndex, NSGetterEvaluator.CollectionAliasEpoch, null);
            scope["items"] = list;
            Assert.That(Remembered(aliasIndex), Is.False, "A write clears the slot's memo.");
        }

        [Test]
        public void ArrayAliasCacheHoldsAMissUntilTheCollectionAliasEpochMoves()
        {
            using var client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var context = new NSGetterEvaluator.Context(client, null, null);
            var list = new object?[] { 1d };
            var fresh = new object?[] { 2d };
            var row = new NSGetterEvaluator.RowReference("items-row", NeoValueOwnership.Save);

            Assert.That(context.CollectionRowReference(list), Is.Null);
            context.rowReverseIndex.Add(list, row);
            Assert.That(context.CollectionRowReference(list), Is.Null, "A miss holds while the epoch stands.");
            NSGetterEvaluator.NoteCollectionAlias();
            Assert.That(context.CollectionRowReference(list), Is.SameAs(row), "A moved epoch looks the list up again.");

            context.NoteFreshList(fresh);
            Assert.That(context.CollectionRowReference(fresh), Is.Null);
            Assert.That(context.ArrayDetachedOrigin(fresh), Is.Null);
            context.rowReverseIndex.Add(fresh, row);
            NSGetterEvaluator.NoteCollectionAlias();
            Assert.That(context.CollectionRowReference(fresh), Is.SameAs(row), "A fresh note is only as current as its epoch.");
        }

        [Test]
        public void ConstructionSiteBuffersServeOneConstructionAtATimeAndReleaseTheirValues()
        {
            var siteFields = new[]
            {
                new FunctionClassConstructorField { schemaKey = "Value", memberId = "value-member" },
            };
            var resolved = new NeoGeneratedTypesSupport.NeoResolvedDeclaredConstructor
            {
                link = new NeoGeneratedTypesSupport.NeoResolvedConstructorLink
                {
                    record = new ConstructorRecord
                    {
                        argumentTypes = new[] { Argument("amount", MemberKind.Int), Argument("label", MemberKind.String) },
                    },
                },
                // The call supplies only the first parameter.
                argumentPositions = new[] { 0 },
            };
            var buffers = new NeoGeneratedTypesSupport.ConstructionSiteBuffers();

            Assert.That(buffers.TryRent(), Is.True);
            var fields = buffers.Fields(siteFields);
            var arguments = buffers.Arguments(resolved);
            Assert.That(fields[0].schemaKey, Is.EqualTo("Value"));
            Assert.That(fields[0].memberId, Is.EqualTo("value-member"));
            Assert.That(arguments[1], Is.SameAs(NeoGeneratedTypesSupport.OmittedArgument));
            fields[0].value = "outer";
            arguments[0] = 1d;
            Assert.That(buffers.TryRent(), Is.False, "A reentrant construction builds its own buffers.");

            buffers.Return();
            Assert.That(fields[0].value, Is.Null, "The returned fields keep no values alive.");
            Assert.That(arguments, Is.All.Null, "The returned arguments keep no values alive.");
            Assert.That(buffers.TryRent(), Is.True);
            Assert.That(buffers.Fields(siteFields), Is.SameAs(fields));
            Assert.That(buffers.Arguments(resolved), Is.SameAs(arguments));
            Assert.That(arguments[1], Is.SameAs(NeoGeneratedTypesSupport.OmittedArgument), "An omitted parameter is marked again.");
            buffers.Return();
        }

        [Test]
        public void DirectContextPoolClearsBindingsAndDropsInvalidatedGraphs()
        {
            using var client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var first = client.RentDirectFunctionContext(NeoValueOwnership.Session);
            first.BindThis(new object());
            var overlapping = client.RentDirectFunctionContext(NeoValueOwnership.Session);
            Assert.That(overlapping, Is.Not.SameAs(first));
            client.ReturnDirectFunctionContext(first, 1);
            var reused = client.RentDirectFunctionContext(NeoValueOwnership.Session);
            Assert.That(reused, Is.SameAs(first));
            Assert.That(reused.thisValue, Is.Null);
            var callStack = new[] { "bound-function" };
            var handlers = new StubHandlers(() => null);
            reused.BindFunction(callStack, null);
            reused.BindFrameHandlers(-1, handlers);
            client.ReturnDirectFunctionContext(reused, 1);
            var function = client.RentDirectFunctionContext(NeoValueOwnership.Session, function: true);
            Assert.That(function, Is.SameAs(first));
            Assert.That(function.functionCallStack, Is.SameAs(callStack), "A direct function call keeps the binding it binds again.");
            Assert.That(function.expressionHandlers, Is.SameAs(handlers));
            client.ReturnDirectFunctionContext(function, 1);
            reused = client.RentDirectFunctionContext(NeoValueOwnership.Session);
            Assert.That(reused, Is.SameAs(first));
            Assert.That(reused.functionCallStack, Is.Empty, "Any other renter starts outside a function.");
            Assert.That(reused.expressionHandlers, Is.Null);
            client.ReturnDirectFunctionContext(reused, 1);
            client.InvalidateSchemaResolutionCaches();
            // Every slot, not just the count: a slot above the count still
            // retains its context.
            var pool = (object?[])typeof(NeoClient).GetField("directFunctionContexts",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(client)!;
            Assert.That(pool, Is.All.Null);
            client.ReturnDirectFunctionContext(overlapping, 1);
            Assert.That(pool, Is.All.Null, "Invalidation while a frame is checked out must not retain the old graph on return.");
            var fresh = client.RentDirectFunctionContext(NeoValueOwnership.Session);
            Assert.That(fresh, Is.Not.SameAs(first));
            fresh.WithThis(new object()); // Forked frames may retain shared state.
            client.ReturnDirectFunctionContext(fresh, 1);
            Assert.That(pool, Is.All.Null);
        }

        [Test]
        public void StaticFunctionFactoryReusesOnlyLiveWrappersForTheCurrentClientAndSchema()
        {
            var function = ScriptFunction("static-cached", "StaticCached", false, IntType(), Array.Empty<FunctionArgumentTypeInfo>(),
                Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(Number(3))));
            function.Modifier = NeoMemberModifierKind.Static;
            using var client = BuildClient(new JsonMember[] { function }, ReceiverClass());
            using var other = BuildClient(new JsonMember[] { function }, ReceiverClass());
            var first = NeoMemberNSFunction.GetOrCreateStatic(client, function.id);
            Assert.That(NeoMemberNSFunction.GetOrCreateStatic(client, function.id), Is.SameAs(first));
            Assert.That(NeoMemberNSFunction.GetOrCreateStatic(other, function.id), Is.Not.SameAs(first));
            Assert.That(first.InvokeStatic(Array.Empty<object?>()), Is.EqualTo(3));
            first.Dispose();
            var second = NeoMemberNSFunction.GetOrCreateStatic(client, function.id);
            Assert.That(second, Is.Not.SameAs(first));
            ((NSFunctionMember)client.members[function.id]).action =
                Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(Number(8)));
            client.InvalidateSchemaResolutionCaches();
            var replaced = NeoMemberNSFunction.GetOrCreateStatic(client, function.id);
            Assert.That(replaced, Is.Not.SameAs(second));
            Assert.That(replaced.InvokeStatic(Array.Empty<object?>()), Is.EqualTo(8));
        }

        [Test]
        public void ContextPoolPreservesOtherOwnerships()
        {
            using var client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var save = client.RentDirectFunctionContext(NeoValueOwnership.Save);
            client.ReturnDirectFunctionContext(save, null);
            var session = client.RentDirectFunctionContext(NeoValueOwnership.Session);
            client.ReturnDirectFunctionContext(session, null);
            Assert.That(client.RentDirectFunctionContext(NeoValueOwnership.Save), Is.SameAs(save));
            Assert.That(client.RentDirectFunctionContext(NeoValueOwnership.Session), Is.SameAs(session));
        }

        [TestCase(0d, 0d)]
        [TestCase(double.PositiveInfinity, double.PositiveInfinity)]
        [TestCase(double.NaN, 1d)]
        [TestCase(-2d, 1d)]
        public void UnboxedNumericComparisonsUseIeeeSemantics(double left, double right)
        {
            using var client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var context = new NSGetterEvaluator.Context(client, null, null);
            var scope = new NeoScriptScope();
            scope.SetEvaluationValue("left", NSGetterEvaluator.ArithmeticValue.BareNumber, left);
            scope.SetEvaluationValue("right", NSGetterEvaluator.ArithmeticValue.BareNumber, right);
            foreach (string op in new[] { OperatorKind.EqualTo, OperatorKind.DoesNotEqual,
                OperatorKind.GreaterThan, OperatorKind.GreaterThanOrEqualTo, OperatorKind.LessThan, OperatorKind.LessThanOrEqualTo })
            {
                var expression = Compare(op, Variable("left"), Variable("right"));
                bool expected = op switch
                {
                    OperatorKind.EqualTo => left == right,
                    OperatorKind.DoesNotEqual => left != right,
                    OperatorKind.GreaterThan => left > right,
                    OperatorKind.GreaterThanOrEqualTo => left >= right,
                    OperatorKind.LessThan => left < right,
                    _ => left <= right,
                };
                Assert.That(NSGetterEvaluator.EvalBooleanExpression(expression, scope, context), Is.EqualTo(expected), op);
            }
        }

        [Test]
        public void EvaluatorMessageLocatesNestedListFailureWithoutChangingAuthoredError()
        {
            var read = new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                keyOf = new KeyOf { pointer = List(), key = Number(0) },
                source = new NeoScriptSourcePosition { line = 24, column = 17 },
            };
            var innerBody = Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(read));
            innerBody.source = new NeoScriptSourceInfo { name = "PlacedObject.Despawn", uri = "Classes/PlacedObject.neo", coordinateSpace = NeoScriptCoordinateSpace.File };
            var inner = ScriptFunction("trace-remove", "Despawn", false, IntType(), Array.Empty<FunctionArgumentTypeInfo>(), innerBody);
            var call = Call(inner.id, "trace-remove-call");
            call.source = new NeoScriptSourcePosition { line = 11, column = 5 };
            var outerBody = Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(call));
            outerBody.source = new NeoScriptSourceInfo { name = "Destructible.Break", uri = "Classes/Destructible.neo", coordinateSpace = NeoScriptCoordinateSpace.File };
            var outer = ScriptFunction("trace-break", "Break", false, IntType(), Array.Empty<FunctionArgumentTypeInfo>(), outerBody);
            using var client = BuildClient(new JsonMember[] { inner, outer }, ReceiverClass(("Despawn", inner.id), ("Break", outer.id)));
            var node = new NeoMemberNSFunction(client, outer, null);
            var error = Assert.Catch<NSGetterRuntimeError>(() => node.Invoke("receiver-value", Array.Empty<object?>()))!;
            const string raw = "Index was out of range. Must be non-negative and less than the size of the collection. (Parameter 'index')";
            Assert.AreEqual(raw + "\n  NeoScript PlacedObject.Despawn (Classes/PlacedObject.neo:24:17)\n  NeoScript Destructible.Break (Classes/Destructible.neo:11:5)", error.Message);
            Assert.AreEqual(raw, error.Payload.Message);
            Assert.AreEqual(error.Message, NeoScriptDebug.FormatError(error));
            StringAssert.Contains(error.Message, error.ToString());
            var reentry = ((NeoScriptException)error).ForNativeReentry();
            Assert.AreEqual(error.Message, reentry.Message);
            Assert.AreEqual(raw, reentry.Payload.Message);
        }

        [Test]
        public void ANewDebugSinkHearsAFunctionThatAlreadyRan()
        {
            var body = Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(),
                VariableDeclaration("answer", Number(1), IntType()),
                new DebugInstruction { severity = NeoScriptDebugSeverity.Log, message = Variable("answer"), messageType = IntType() },
                Return(Variable("answer")));
            var log = ScriptFunction("sink-log", "Log", false, IntType(), Array.Empty<FunctionArgumentTypeInfo>(), body);
            using var client = BuildClient(new JsonMember[] { log }, ReceiverClass(("Log", log.id)));
            var node = new NeoMemberNSFunction(client, log, null);
            int first = 0;
            int second = 0;
            client.ScriptDebugSink = _ => first++;
            node.Invoke("receiver-value", Array.Empty<object?>());
            client.ScriptDebugSink = _ => second++;
            node.Invoke("receiver-value", Array.Empty<object?>());
            Assert.AreEqual((1, 1), (first, second));
        }

        [Test]
        public void DebugTraceSurvivesNestedDeferredCallsAndOverlappingInvocations()
        {
            var native = NativeFunction("trace-fetch", "Fetch", true);
            var wait = Call(native.id, "trace-wait");
            wait.source = new NeoScriptSourcePosition { line = 12, column = 9 };
            var innerBody = Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(),
                VariableDeclaration("answer", wait, IntType()),
                new DebugInstruction { severity = NeoScriptDebugSeverity.Warning, message = Variable("answer"), messageType = IntType(), source = new NeoScriptSourcePosition { line = 13, column = 3 } },
                Return(Variable("answer")));
            innerBody.source = new NeoScriptSourceInfo { name = "Trace.Inner", uri = "Trace.neo", coordinateSpace = NeoScriptCoordinateSpace.File };
            var inner = ScriptFunction("trace-inner", "Inner", true, IntType(), Array.Empty<FunctionArgumentTypeInfo>(), innerBody);
            var call = Call(inner.id, "trace-inner-call");
            call.source = new NeoScriptSourcePosition { line = 4, column = 7 };
            var outerBody = Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(call));
            outerBody.source = new NeoScriptSourceInfo { name = "Trace.Outer", uri = "Trace.neo", coordinateSpace = NeoScriptCoordinateSpace.File };
            var outer = ScriptFunction("trace-outer", "Outer", true, IntType(), Array.Empty<FunctionArgumentTypeInfo>(), outerBody);
            using var client = BuildClient(new JsonMember[] { native, inner, outer }, ReceiverClass(("Fetch", native.id), ("Inner", inner.id), ("Outer", outer.id)));
            var pending = new List<NeoDeferredFunction<int>>();
            var events = new List<NeoScriptDebugEvent>();
            client.ScriptDebugSink = events.Add;
            client.RegisterDeferredNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
            {
                [native.id] = (_, _, _, _, handle) => pending.Add(NeoDeferredFunction<int>.From(handle)),
            });
            var node = new NeoMemberNSFunction(client, outer, null);
            var first = node.InvokeAsync("receiver-value", Array.Empty<object?>());
            var second = node.InvokeAsync("receiver-value", Array.Empty<object?>());
            pending[1].Complete(2);
            pending[0].Complete(1);
            Assert.AreEqual(1, first.GetAwaiter().GetResult());
            Assert.AreEqual(2, second.GetAwaiter().GetResult());
            CollectionAssert.AreEqual(new[] { "2", "1" }, events.ConvertAll(value => value.Message));
            foreach (var value in events)
            {
                Assert.AreEqual(2, value.Frames.Count);
                Assert.AreEqual("Trace.Inner", value.Frames[0].Name);
                Assert.AreEqual(13, value.Frames[0].Line);
                Assert.AreEqual("Trace.Outer", value.Frames[1].Name);
                Assert.AreEqual(4, value.Frames[1].Line);
                Assert.AreEqual(7, value.Frames[1].Column);
            }
            var failed = node.InvokeAsync("receiver-value", Array.Empty<object?>());
            pending[2].Fail(new NSGetterRuntimeError("deferred failure"));
            var error = Assert.Catch<NSGetterRuntimeError>(() => failed.GetAwaiter().GetResult())!;
            Assert.AreEqual(2, error.NeoScriptFrames!.Count);
            Assert.AreEqual("Trace.Inner", error.NeoScriptFrames[0].Name);
            Assert.AreEqual(12, error.NeoScriptFrames[0].Line);
            Assert.AreEqual(9, error.NeoScriptFrames[0].Column);
            Assert.AreEqual("Trace.Outer", error.NeoScriptFrames[1].Name);
            StringAssert.Contains("NeoScript Trace.Inner", NeoScriptDebug.FormatError(error));
            StringAssert.Contains("NeoScript Trace.Inner", error.Message);
            Assert.AreEqual(error.Message, NeoScriptDebug.FormatError(error));
            StringAssert.Contains("Trace.neo:12:9", error.ToString());

        }

        [Test]
        public void NumericLocalsSurviveDeferredCallsAndOtherInvocations()
        {
            var native = NativeFunction("numeric-fetch", "Fetch", true);
            var function = ScriptFunction("numeric-deferred", "NumericDeferred", true, IntType(), Array.Empty<FunctionArgumentTypeInfo>(),
                Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(),
                    VariableDeclaration("saved", Add(Number(2), Number(3)), IntType()),
                    Return(Add(Variable("saved"), Call(native.id, "fetch-numeric")))));
            using var client = BuildClient(new JsonMember[] { native, function }, ReceiverClass(("Fetch", native.id), ("NumericDeferred", function.id)));
            var pending = new List<NeoDeferredFunction<int>>();
            client.RegisterDeferredNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
            {
                [native.id] = (_, _, _, _, handle) => pending.Add(NeoDeferredFunction<int>.From(handle)),
            });
            var node = new NeoMemberNSFunction(client, function, null);
            var task = node.InvokeAsync("receiver-value", Array.Empty<object?>());
            // A second frame of the same body suspends beside the first.
            var overlapping = node.InvokeAsync("receiver-value", Array.Empty<object?>());
            Assert.That(task.IsCompleted, Is.False);
            Assert.That(overlapping.IsCompleted, Is.False);
            pending[1].Complete(1);
            Assert.That(overlapping.GetAwaiter().GetResult(), Is.EqualTo(6));
            pending[0].Complete(7);
            Assert.That(task.GetAwaiter().GetResult(), Is.EqualTo(12));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StoredCollectionsReachCSharpAsEntryValues(bool where)
        {
            // Stored collections hold child row ids, which only NeoScript resolves.
            var word = new StringMember { id = "word", kind = MemberKind.String };
            var words = new ListMember { id = "words", kind = MemberKind.List, entryMemberId = word.id };
            var scores = new DictionaryMember { id = "scores", kind = MemberKind.Dictionary, entryMemberId = word.id };
            var listType = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = StringType() };
            var listArgument = new FunctionArgumentTypeInfo
            {
                name = "words",
                type = MemberKind.List,
                required = true,
                entryTypeInfo = StringType(),
            };
            var dictionaryArgument = new FunctionArgumentTypeInfo
            {
                name = "scores",
                type = MemberKind.Dictionary,
                required = true,
                entryTypeInfo = StringType(),
            };
            var collect = NativeFunction("collect", "Collect", false);
            collect.argumentTypes = new[] { listArgument, dictionaryArgument };
            var collectLater = NativeFunction("collect-later", "CollectLater", true);
            collectLater.argumentTypes = new[] { listArgument };
            CallFunctionPointer collectCall = Call(collect.id, "collect");
            collectCall.args = new Pointer[] { Key(Variable("__this__"), "Words"), Key(Variable("__this__"), "Scores") };
            CallFunctionPointer collectLaterCall = Call(collectLater.id, "collect-later");
            collectLaterCall.args = new Pointer[] { Key(Variable("__this__"), "Words") };
            // A Where result holds its source's row ids too.
            Pointer returned = where ? KeepAll(Key(Variable("__this__"), "Words"), StringType()) : Key(Variable("__this__"), "Words");
            var function = ScriptFunction("words-of", "WordsOf", true, listType, Array.Empty<FunctionArgumentTypeInfo>(),
                Action(listType, Array.Empty<FunctionArgumentTypeInfo>(),
                    VariableDeclaration("now", collectCall, IntType()),
                    VariableDeclaration("later", collectLaterCall, IntType()),
                    Return(returned)));
            var words2 = ScriptFunction("words2", "Words2", false, listType, Array.Empty<FunctionArgumentTypeInfo>(),
                Action(listType, Array.Empty<FunctionArgumentTypeInfo>(), Return(returned)));
            var wordsDelegate = new DelegateMember
            {
                id = "words-delegate",
                projectId = ProjectId,
                name = "WordsDelegate",
                kind = MemberKind.NSDelegate,
                returnTypeInfo = listType,
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                defaultValue = new DelegateMemberValueBase
                {
                    value = new NeoDelegateValue { memberId = words2.id, valueId = "receiver-value" },
                },
            };
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Words"] = "words-value";
            receiver.value["Scores"] = "scores-value";
            using var client = BuildClient(new JsonMember[] { word, words, scores, collect, collectLater, function, words2, wordsDelegate },
                ReceiverClass(("Words", words.id), ("Scores", scores.id), ("WordsOf", function.id), ("Words2", words2.id)),
                additionalValues: new MemberValue[]
                {
                    receiver,
                    new ArrayMemberValue { id = "words-value", value = new[] { "word-1", "word-2" } },
                    new ObjectMemberValue { id = "scores-value", value = new Dictionary<string, string> { ["best"] = "word-2" } },
                    new StringMemberValue { id = "word-1", value = "first" },
                    new StringMemberValue { id = "word-2", value = "second" },
                });
            var received = new List<object?>();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                [collect.id] = (_, _, args, _) =>
                {
                    received.Add(args[0]);
                    received.Add(args[1]);
                    return 0;
                },
            });
            client.RegisterDeferredNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
            {
                [collectLater.id] = (_, _, args, _, handle) =>
                {
                    received.Add(args[0]);
                    NeoDeferredFunction<int>.From(handle).Complete(0);
                },
            });

            object? result = new NeoMemberNSFunction(client, function, null)
                .InvokeAsync(receiver.id, Array.Empty<object?>()).GetAwaiter().GetResult();

            var expected = new object?[] { "first", "second" };
            Assert.That(received[0], Is.EqualTo(expected));
            Assert.That(received[1], Is.EqualTo(new Dictionary<string, object?> { ["best"] = "second" }));
            Assert.That(received[2], Is.EqualTo(expected));
            Assert.That(result, Is.EqualTo(expected));
            Assert.That(new NeoMemberDelegate(client, wordsDelegate, null).Invoke(), Is.EqualTo(expected));
        }

        // `collection.Where(entry => true)`.
        private static FunctionPointer KeepAll(Pointer collection, TypeInfo entryType) => new()
        {
            type = PointerKind.Function,
            function = new WhereFunction
            {
                type = FunctionKind.Where,
                info = new FunctionCollectionBoolInfo
                {
                    collectionPointer = collection,
                    function = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[] { Parameter("entry", entryType) },
                        typeInfo = new PrimitiveTypeInfo { type = MemberKind.Bool, required = true },
                        instructions = new Instruction[] { Return(Boolean(true)) },
                    },
                },
            },
        };

        [TestCase(0)]
        [TestCase(16)]
        public void AllocationExperiment_NumericLocals(int locals)
        {
            var argument = Argument("amount", MemberKind.Int);
            var instructions = new List<Instruction>();
            string previous = "__arg_0__";
            for (int i = 0; i < locals; i++)
            {
                string id = "local-" + i;
                instructions.Add(VariableDeclaration(id, Add(Variable(previous), Number(1)), IntType()));
                previous = id;
            }
            instructions.Add(Return(Variable(previous)));
            var function = ScriptFunction("numeric-experiment", "NumericExperiment", false, IntType(), new[] { argument },
                Action(IntType(), new[] { argument }, instructions.ToArray()));
            function.Modifier = NeoMemberModifierKind.Static;
            using var client = BuildClient(new JsonMember[] { function }, ReceiverClass());
            var node = new NeoMemberNSFunction(client, function.id, null, NeoValueOwnership.Session);
            var args = new object?[] { 17 };
            for (int i = 0; i < 100; i++)
                node.InvokeStatic(args);
            var recorder = UnityEngine.Profiling.Recorder.Get("GC.Alloc");
            recorder.enabled = false;
            recorder.FilterToCurrentThread();
            var watch = new System.Diagnostics.Stopwatch();
            object? result = null;
            recorder.enabled = true;
            watch.Start();
            try
            {
                for (int i = 0; i < 10000; i++)
                    result = node.InvokeStatic(args);
            }
            finally { watch.Stop(); recorder.enabled = false; recorder.CollectFromAllThreads(); }
            Assert.That(result, Is.EqualTo(17 + locals));
            TestContext.WriteLine($"Numeric locals={locals}: {recorder.sampleBlockCount / 10000d} allocations/call; {watch.Elapsed.TotalMilliseconds / 10d} us/call");
        }

        [Test]
        public void AllocationExperiment_NestedNumericMath()
        {
            Pointer MathCall(string op, params Pointer[] args) => new FunctionPointer
            {
                type = PointerKind.Function,
                function = new MathOpFunction
                {
                    type = FunctionKind.MathOp,
                    info = new FunctionMathOpInfo { op = op, argPointers = args }
                },
            };
            var argument = Argument("amount", MemberKind.Int);
            var expression = MathCall(MathOpKind.Clamp,
                MathCall(MathOpKind.Abs, Add(Variable("__arg_0__"), Number(-20))), Number(0), Number(10));
            var function = ScriptFunction("math-experiment", "MathExperiment", false, IntType(), new[] { argument },
                Action(IntType(), new[] { argument }, Return(expression)));
            function.Modifier = NeoMemberModifierKind.Static;
            using var client = BuildClient(new JsonMember[] { function }, ReceiverClass());
            var node = new NeoMemberNSFunction(client, function.id, null, NeoValueOwnership.Session);
            var args = new object?[] { 17 };
            for (int i = 0; i < 100; i++)
                node.InvokeStatic(args);
            var recorder = UnityEngine.Profiling.Recorder.Get("GC.Alloc");
            recorder.enabled = false;
            recorder.FilterToCurrentThread();
            object? result = null;
            recorder.enabled = true;
            try
            {
                for (int i = 0; i < 10000; i++)
                    result = node.InvokeStatic(args);
            }
            finally { recorder.enabled = false; recorder.CollectFromAllThreads(); }
            Assert.That(result, Is.EqualTo(3));
            TestContext.WriteLine($"Nested numeric math: {recorder.sampleBlockCount / 10000d} allocations/call");
        }

        [Test]
        public void ArithmeticIntermediatesPreserveMixedValuesAndEvaluationOrder()
        {
            using var client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var context = new NSGetterEvaluator.Context(client, null, null);
            var scope = new NeoScriptScope(1);
            Assert.That(NSGetterEvaluator.EvaluatePointer(Add(Multiply(Number(2), Number(3)), Text(" apples")), scope, context), Is.EqualTo("6 apples"));
            var sum = Add(Variable("wide"), Text("1"));
            ((ArithmeticOperation)sum.operation).arithmetic.isDecimal = true;
            scope["wide"] = 9007199254740993L;
            Assert.Catch<NSGetterRuntimeError>(() => NSGetterEvaluator.EvaluatePointer(sum, scope, context));
            scope["wide"] = 10L;
            Assert.That(NSGetterEvaluator.EvaluatePointer(sum, scope, context), Is.EqualTo("11"));
            int calls = 0;
            context = context.WithExpressionHandlers(new StubHandlers(() =>
            {
                calls++;
                return 2d;
            }));
            var divide = Add(Number(1), Number(0));
            ((ArithmeticOperation)divide.operation).arithmetic.type = ArithmeticOpKind.Division;
            ((ArithmeticOperation)divide.operation).arithmetic.pointers = new Pointer[] { Number(1), Number(0), Call("effect", "effect") };
            Assert.Catch<NSGetterRuntimeError>(() => NSGetterEvaluator.EvaluatePointer(divide, scope, context));
            Assert.That(calls, Is.EqualTo(1), "All operands execute before the arithmetic fold reports division by zero.");
        }

        private sealed class StubHandlers : NSGetterEvaluator.Context.ExpressionHandlers
        {
            private readonly Func<object?> call;

            internal StubHandlers(Func<object?> call)
            {
                this.call = call;
            }

            internal override object? Call(CallFunctionPointer pointer, NeoScriptScope scope, NSGetterEvaluator.Context ctx) => call();

            internal override object? Initialize(ObjectInitializerPointer pointer, NeoScriptScope scope, NSGetterEvaluator.Context ctx) => null;

            internal override object? Increment(IncrementPointer pointer, NeoScriptScope scope, NSGetterEvaluator.Context ctx) => null;
        }

        [Test]
        public void GetterAndDelegateScopesRemainIndependentAfterFailureAndReuse()
        {
            using var client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var context = new NSGetterEvaluator.Context(client, null, null);
            var arg = Argument("amount", MemberKind.Int);
            var identity = Action(IntType(), new[] { arg }, Return(Variable("__arg_0__")));
            var broken = Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(Variable("missing")));
            Assert.Catch<NSGetterRuntimeError>(() => NSGetterEvaluator.Evaluate(broken, context));
            Assert.That(NSGetterEvaluator.Evaluate(identity, context, new object?[] { 17 }), Is.EqualTo(17));
            var closure = new NeoDelegateValue { action = identity };
            Assert.That(NSGetterEvaluator.InvokeDelegate(closure, new object?[] { 99 }, context), Is.EqualTo(99));
            Assert.Catch<NSGetterRuntimeError>(() => NSGetterEvaluator.InvokeDelegate(new NeoDelegateValue { action = broken }, Array.Empty<object?>(), context));
            Assert.That(NSGetterEvaluator.Evaluate(identity, context, new object?[] { 31 }), Is.EqualTo(31));
            Assert.That(context.allocationTracker.ActiveExecutionCount, Is.Zero);
        }

        [Test]
        public void StaticGetterReadRunsInItsFrameWithoutAllocating()
        {
            var getter = new NSPropertyMember
            {
                id = "static-getter",
                projectId = ProjectId,
                name = "Five",
                kind = MemberKind.NSProperty,
                Modifier = NeoMemberModifierKind.Static,
                code = "return 5;",
                returnTypeInfo = IntType(),
                getter = Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(Number(5))),
                createdAt = "x",
                updatedAt = "x",
            };
            var read = new CallGetterPointer
            {
                type = PointerKind.CallGetter,
                memberId = getter.id,
                receiver = CallReceiver.Static(getter.id),
            };
            using var client = BuildClient(new JsonMember[] { getter }, ReceiverClass());
            var context = new NSGetterEvaluator.Context(client, null, null);
            var scope = new NeoScriptScope(0);
            Assert.That(NSGetterEvaluator.EvaluatePointer(read, scope, context), Is.EqualTo(5));
            Assert.That(context.expressionHandlers, Is.Null, "The getter's frame restores the caller's handlers.");

            var property = new NeoMemberNSProperty(client, getter, null);
            // The first reads fill the client's context pool.
            Assert.That(property.Compute().value, Is.EqualTo(5));
            Assert.That(property.Compute().value, Is.EqualTo(5));

            var recorder = UnityEngine.Profiling.Recorder.Get("GC.Alloc");
            recorder.enabled = false;
            recorder.FilterToCurrentThread();
            recorder.enabled = true;
            try
            {
                for (int i = 0; i < 100; i++)
                {
                    NSGetterEvaluator.EvaluatePointer(read, scope, context);
                    property.Compute();
                }
            }
            finally
            {
                recorder.enabled = false;
                recorder.CollectFromAllThreads();
            }
            Assert.That(recorder.sampleBlockCount, Is.Zero, "A read neither forks its context nor binds the receiver by name.");
        }

        [Test]
        public void NativeCallSitePreparesArgumentsInItsPooledBufferWithoutAllocating()
        {
            var native = NativeFunction("prepared", "Prepared", false);
            native.argumentTypes = new[] { Argument("value", MemberKind.Int) };
            using var client = BuildClient(new JsonMember[] { native }, ReceiverClass((native.name, native.id)));
            object?[]? received = null;
            object? first = null;
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                [native.id] = (_, _, args, _) =>
                {
                    received = args;
                    first = args[0];
                    return args[0];
                },
            });
            var context = new NSGetterEvaluator.Context(client, null, null);
            var scope = new NeoScriptScope(1);
            scope["__this__"] = NSGetterEvaluator.UnwrapRow(ObjectValue("receiver-value", "receiver-class"), context);
            var call = Call(native.id, "prepared-arguments");
            call.args = new Pointer[] { Number(17) };
            Assert.That(NSGetterEvaluator.EvaluatePointer(call, scope, context), Is.EqualTo(17));
            // The number literal arrives as the declared Int.
            Assert.That(first, Is.TypeOf<int>().And.EqualTo(17));
            object?[] buffer = received!;
            Assert.That(buffer[0], Is.Null, "The site clears its buffer once the call returns.");
            call.args = new Pointer[] { Number(99) };
            Assert.That(NSGetterEvaluator.EvaluatePointer(call, scope, context), Is.EqualTo(99));
            Assert.That(received, Is.SameAs(buffer), "Every call reuses the site's buffer.");

            var recorder = UnityEngine.Profiling.Recorder.Get("GC.Alloc");
            recorder.enabled = false;
            recorder.FilterToCurrentThread();
            recorder.enabled = true;
            try
            {
                for (int i = 0; i < 100; i++)
                    NSGetterEvaluator.EvaluatePointer(call, scope, context);
            }
            finally
            {
                recorder.enabled = false;
                recorder.CollectFromAllThreads();
            }
            Assert.That(recorder.sampleBlockCount, Is.Zero);
        }

        [Test]
        public void ImmediateStaticFunction_WarmCallsHaveBoundedAllocations()
        {
            var argument = new FunctionArgumentTypeInfo { name = "amount", type = MemberKind.Int, required = true };
            var function = ScriptFunction("allocation-identity", "Identity", false, IntType(), new[] { argument },
                Action(IntType(), new[] { argument }, Return(Variable("__arg_0__"))));
            function.Modifier = NeoMemberModifierKind.Static;
            using var client = BuildClient(new JsonMember[] { function }, ReceiverClass());
            var node = new NeoMemberNSFunction(client, function.id, null, NeoValueOwnership.Session);
            var args = new object?[] { 17 };
            for (int i = 0; i < 10; i++)
                node.InvokeStatic(args);

            // Unity Mono's GC byte counter is unreliable. The profiler counts real
            // allocations on this thread, excluding fixture and argument setup.
            var recorder = UnityEngine.Profiling.Recorder.Get("GC.Alloc");
            recorder.enabled = false;
            recorder.FilterToCurrentThread();
            object? result = null;
            recorder.enabled = true;
            try
            {
                for (int i = 0; i < 100; i++)
                    result = node.InvokeStatic(args);
            }
            finally
            {
                recorder.enabled = false;
                recorder.CollectFromAllThreads();
            }
            TestContext.WriteLine($"Warm interpreted identity: {recorder.sampleBlockCount / 100d} allocations/call");
            Assert.That(recorder.sampleBlockCount, Is.LessThanOrEqualTo(700));
            Assert.That(result, Is.EqualTo(17));
        }

        [Test]
        public void WarmFunction_UsesReplacementBodyAndParameterLayoutAfterInvalidation()
        {
            var argument = new FunctionArgumentTypeInfo { name = "amount", type = MemberKind.Int, required = true };
            var function = ScriptFunction("replaceable", "Replaceable", false, IntType(), new[] { argument },
                Action(IntType(), new[] { argument }, Return(Variable("__arg_0__"))));
            function.Modifier = NeoMemberModifierKind.Static;
            using var client = BuildClient(new JsonMember[] { function }, ReceiverClass());
            var node = new NeoMemberNSFunction(client, function.id, null, NeoValueOwnership.Session);
            Assert.That(node.InvokeStatic(new object?[] { 17 }), Is.EqualTo(17));

            var current = (NSFunctionMember)client.members[function.id];
            current.argumentTypes = new[] { argument, argument };
            current.action = Action(IntType(), current.argumentTypes,
                Return(Add(Variable("mod-left"), Variable("mod-right"))));
            current.action.parameters[2].id = "mod-left";
            current.action.parameters[3].id = "mod-right";
            client.InvalidateSchemaResolutionCaches();

            Assert.That(node.InvokeStatic(new object?[] { 3, 4 }), Is.EqualTo(7));
            Assert.That(node.InvokeStatic(new object?[] { 20, 30 }), Is.EqualTo(50));
        }

        [Test]
        public void ScopeLayout_OnlyALocalNothingElseCanHoldIsATemporaryList()
        {
            CollectionTypeInfo listType = ListType(IntType());
            var delegateType = new DelegateTypeInfo
            {
                type = MemberKind.NSDelegate,
                required = true,
                returnTypeInfo = listType,
                argumentTypes = Array.Empty<TypeInfo>()
            };
            Pointer Where() => new FunctionPointer
            {
                type = PointerKind.Function,
                function = new WhereFunction
                {
                    type = FunctionKind.Where,
                    info = new FunctionCollectionBoolInfo
                    {
                        collectionPointer = List(Number(1), Number(2)),
                        function = new FunctionWithReturnType
                        {
                            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                            parameters = new[] { LocalVariable("entry", Variable("entry"), IntType()) },
                            instructions = new Instruction[] { Return(Boolean(true)) },
                            typeInfo = BoolType(),
                        },
                    },
                },
            };
            Pointer Count() => new FunctionPointer
            {
                type = PointerKind.Function,
                function = new CountFunction
                {
                    type = FunctionKind.Count,
                    info = new FunctionCollectionOptionalBoolInfo { collectionPointer = Variable("xs") },
                },
            };
            int[]? TemporarySlots(params Instruction[] uses)
            {
                var instructions = new Instruction[uses.Length + 1];
                instructions[0] = VariableDeclaration("xs", Where(), listType);
                uses.CopyTo(instructions, 1);
                return new NeoScriptScopeLayout(LoopAction(instructions)).temporaryListSlots;
            }

            Assert.IsNotNull(TemporarySlots(Return(Count())), "A list only an operator reads is temporary.");
            Assert.IsNull(TemporarySlots(AssignLocal("xs", List(Number(3)), listType), Return(Count())), "reassigned");
            Assert.IsNull(TemporarySlots(Return(Variable("xs"))), "returned");
            Assert.IsNull(TemporarySlots(Return(new DelegateClosurePointer
            {
                type = PointerKind.DelegateClosure,
                typeInfo = delegateType,
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[] { Parameter("__this__", NullType()), Parameter("__root__", NullType()),
                        Parameter("__capture_0_0__", listType) },
                    instructions = new Instruction[] { Return(Variable("__capture_0_0__")) },
                    typeInfo = listType,
                },
                captures = new Pointer[] { Variable("xs") },
                code = "() => xs",
            })), "captured");
            Assert.IsNull(TemporarySlots(
                new ForEachInstruction
                {
                    type = InstructionKind.ForEach,
                    binding = new LoopBinding
                    {
                        id = "item",
                        typeInfo = IntType(),
                        isReadonly = true,
                        writability = WritabilityKind.ReadOnly,
                    },
                    collectionPointer = Variable("xs"),
                    collectionTypeInfo = listType,
                    instructions = Array.Empty<Instruction>(),
                },
                Return(Number(0))), "iterated");
        }

        [Test]
        public void ImmediateFunction_ReturnedClosureRetainsValuesAfterScopeReuse()
        {
            var argument = new FunctionArgumentTypeInfo { name = "amount", type = MemberKind.Int, required = true };
            var delegateType = new DelegateTypeInfo
            {
                type = MemberKind.NSDelegate,
                required = true,
                returnTypeInfo = IntType(),
                argumentTypes = Array.Empty<TypeInfo>()
            };
            var closure = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[] { Parameter("__this__", NullType()), Parameter("__root__", NullType()),
                    Parameter("__capture_0_0__", IntType()) },
                instructions = new Instruction[] { Return(Variable("__capture_0_0__")) },
                typeInfo = IntType(),
            };
            var function = ScriptFunction("capture", "Capture", false, delegateType, new[] { argument },
                Action(delegateType, new[] { argument },
                    VariableDeclaration("saved-numeric", Add(Variable("__arg_0__"), Number(1)), IntType()),
                    Return(new DelegateClosurePointer
                    {
                        type = PointerKind.DelegateClosure,
                        typeInfo = delegateType,
                        action = closure,
                        captures = new Pointer[] { Variable("saved-numeric") },
                        code = "() => amount + 1",
                    })));
            function.Modifier = NeoMemberModifierKind.Static;
            using var client = BuildClient(new JsonMember[] { function }, ReceiverClass());
            var node = new NeoMemberNSFunction(client, function.id, null, NeoValueOwnership.Session);
            var first = (NeoDelegateValue)node.InvokeStatic(new object?[] { 17 })!;
            var second = (NeoDelegateValue)node.InvokeStatic(new object?[] { 99 })!;
            var context = client.CreateGetterContext(NeoValueOwnership.Session);
            Assert.That(NSGetterEvaluator.InvokeDelegate(first, Array.Empty<object?>(), context), Is.EqualTo(18));
            Assert.That(NSGetterEvaluator.InvokeDelegate(second, Array.Empty<object?>(), context), Is.EqualTo(100));
        }

        [Test]
        public void ImmediateFunction_NestedCallsKeepTheOuterArguments()
        {
            var argument = new FunctionArgumentTypeInfo { name = "amount", type = MemberKind.Int, required = true };
            var inner = ScriptFunction("inner", "Inner", false, IntType(), new[] { argument },
                Action(IntType(), new[] { argument }, Return(Variable("__arg_0__"))));
            inner.Modifier = NeoMemberModifierKind.Static;
            var call = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberId = inner.id,
                receiver = CallReceiver.Static(inner.id),
                args = new Pointer[] { Variable("__arg_0__") },
                callSiteId = "nested-identity"
            };
            var outer = ScriptFunction("outer", "Outer", false, IntType(), new[] { argument },
                Action(IntType(), new[] { argument }, Return(Add(call, Variable("__arg_0__")))));
            outer.Modifier = NeoMemberModifierKind.Static;
            using var client = BuildClient(new JsonMember[] { inner, outer }, ReceiverClass());
            var node = new NeoMemberNSFunction(client, outer.id, null, NeoValueOwnership.Session);
            for (int i = 0; i < 10; i++)
                Assert.That(node.InvokeStatic(new object?[] { i }), Is.EqualTo(i * 2));
        }

        [Test]
        public void PooledArgumentArrays_NestedCallsOfOneArityEachGetTheirOwn()
        {
            object?[] outerArgs = NeoArgumentArrays.Rent(1);
            object?[] nestedArgs = NeoArgumentArrays.Rent(1);
            Assert.That(nestedArgs, Is.Not.SameAs(outerArgs), "A nested rent finds the slot taken.");
            outerArgs[0] = 1;
            nestedArgs[0] = 2;
            NeoArgumentArrays.Return(nestedArgs);
            Assert.That(outerArgs[0], Is.EqualTo(1));
            NeoArgumentArrays.Return(outerArgs);
            Assert.That(outerArgs[0], Is.Null, "A returned array keeps no argument alive.");

            // Outer(amount) => Native(amount) + amount, where Native's handler
            // calls Inner(amount * 10) from C# while Outer's array is rented.
            var argument = new FunctionArgumentTypeInfo { name = "amount", type = MemberKind.Int, required = true };
            var inner = ScriptFunction("inner", "Inner", false, IntType(), new[] { argument },
                Action(IntType(), new[] { argument }, Return(Variable("__arg_0__"))));
            inner.Modifier = NeoMemberModifierKind.Static;
            var native = NativeFunction("native", "Native", false);
            native.argumentTypes = new[] { argument };
            native.Modifier = NeoMemberModifierKind.Static;
            var call = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberId = native.id,
                receiver = CallReceiver.Static(native.id),
                args = new Pointer[] { Variable("__arg_0__") },
                callSiteId = "nested-native",
            };
            var outer = ScriptFunction("outer", "Outer", false, IntType(), new[] { argument },
                Action(IntType(), new[] { argument }, Return(Add(call, Variable("__arg_0__")))));
            outer.Modifier = NeoMemberModifierKind.Static;
            using var client = BuildClient(new JsonMember[] { inner, native, outer }, ReceiverClass());
            var innerNode = new NeoMemberNSFunction(client, inner.id, null, NeoValueOwnership.Session);
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                [native.id] = (_, _, args, _) => innerNode.InvokeStatic((object?)(Convert.ToInt32(args[0]) * 10)),
            });
            var outerNode = new NeoMemberNSFunction(client, outer.id, null, NeoValueOwnership.Session);
            for (int i = 1; i < 4; i++)
                Assert.That(outerNode.InvokeStatic((object?)i), Is.EqualTo(i * 11));
        }

        [Test]
        public void Switch_WithMoreLabelsThanItScansFindsEverySection()
        {
            // Ten sections, the last with two labels: past eight labels the
            // index is a map instead of a scan.
            var argument = new FunctionArgumentTypeInfo { name = "amount", type = MemberKind.Int, required = true };
            var sections = new SwitchSection[10];
            for (int index = 0; index < sections.Length; index++)
            {
                sections[index] = new SwitchSection
                {
                    labels = index == sections.Length - 1
                        ? new[] { Number(index).value, Number(index + 1).value }
                        : new[] { Number(index).value },
                    instructions = new Instruction[] { Return(Number(index * 100)) },
                };
            }
            var function = ScriptFunction("switch", "Switch", false, IntType(), new[] { argument },
                Action(IntType(), new[] { argument }, new SwitchInstruction
                {
                    type = InstructionKind.Switch,
                    selector = Variable("__arg_0__"),
                    selectorTypeInfo = IntType(),
                    sections = sections,
                    defaultInstructions = new Instruction[] { Return(Number(-1)) },
                }));
            function.Modifier = NeoMemberModifierKind.Static;
            using var client = BuildClient(new JsonMember[] { function }, ReceiverClass());
            var node = new NeoMemberNSFunction(client, function.id, null, NeoValueOwnership.Session);

            for (int index = 0; index < sections.Length; index++)
                Assert.That(node.InvokeStatic((object?)index), Is.EqualTo(index * 100), $"case {index}");
            Assert.That(node.InvokeStatic((object?)10), Is.EqualTo(900), "a section's second label");
            Assert.That(node.InvokeStatic((object?)42), Is.EqualTo(-1), "default");
        }

        [Test]
        public void ScopeLayout_ReusesIdleScopeClearsReferencesAndBoundsRetainedStorage()
        {
            var layout = new NeoScriptScopeLayout(Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(Number(0))));
            var scope = layout.RentScope();
            scope["argument"] = new object();
            scope.MarkReadOnly("argument", "read-only iterator");
            var overlapping = layout.RentScope();
            Assert.That(overlapping, Is.Not.SameAs(scope));
            layout.ReturnScope(scope);
            var reused = layout.RentScope();
            Assert.That(reused, Is.SameAs(scope));
            Assert.That(reused.LocalBindingCount, Is.Zero);
            Assert.That(reused.TryGetValue("argument", out _), Is.False);
            Assert.That(reused.TryGetReadOnlyError("argument", out _), Is.False);
            for (int i = 0; i < 1024; i++)
                reused[$"dynamic-{i}"] = i;
            layout.ReturnScope(reused);
            Assert.That(layout.RentScope(), Is.Not.SameAs(reused));
        }

        [Test]
        public void ScopeLayout_ReleasesKeptArgumentsWhenTheClientCloses()
        {
            var layout = new NeoScriptScopeLayout(Action(IntType(), new[] { Argument("amount", MemberKind.Int) }, Return(Number(0))));
            var scope = layout.RentScope();
            using (var client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass()))
            {
                scope.SetParameter(0, new object());
                scope.SetParameter(1, new object());
                scope.SetParameter(2, new object());
                layout.ReturnScope(scope, client, 3);
                Assert.That(scope.LocalBindingCount, Is.EqualTo(3));
            }
            Assert.That(layout.RentScope(), Is.SameAs(scope));
            Assert.That(scope.LocalBindingCount, Is.Zero);
        }

        [Test]
        public void ScopeLayout_AbandonedScopeLeavesThePoolOpen()
        {
            var layout = new NeoScriptScopeLayout(Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(Number(0))));
            var thrown = layout.RentScope();
            layout.AbandonScope(thrown);
            var next = layout.RentScope();
            Assert.That(next, Is.Not.SameAs(thrown), "A continuation may still hold an abandoned scope.");
            layout.ReturnScope(next);
            Assert.That(layout.RentScope(), Is.SameAs(next), "The layout pools again after a body throws.");
        }

        [TestCase(MemberKind.Vector2)]
        [TestCase(MemberKind.Vector2Int)]
        [TestCase(MemberKind.Vector3)]
        [TestCase(MemberKind.Vector3Int)]
        [TestCase(MemberKind.Color)]
        public void StoredStructuredArgumentsInCollectionsNormalizeAfterJsonReplay(MemberKind kind)
        {
            using NeoClient client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var entry = new PrimitiveTypeInfo { type = kind, required = true };
            var type = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = entry };
            var components = kind == MemberKind.Color
                ? new Dictionary<string, object?> { ["r"] = .25d, ["g"] = .5d, ["b"] = .75d, ["a"] = 1d }
                : new Dictionary<string, object?> { ["x"] = 2L, ["y"] = -3L, ["z"] = 4L };
            if (kind == MemberKind.Vector2 || kind == MemberKind.Vector2Int)
                components.Remove("z");
            var result = (object?[])NeoScriptValueMarshaller.Normalize(client, NeoValueOwnership.Session,
                new object[] { components }, type, ctx, "replayed offsets")!;
            Assert.That(result.Length, Is.EqualTo(1));
            if (kind == MemberKind.Color)
                Assert.That(NeoGeneratedTypesSupport.ReadColorValue(result[0])!.Value.g, Is.EqualTo(.5f));
            else if (kind == MemberKind.Vector2 || kind == MemberKind.Vector2Int)
                Assert.That(NeoGeneratedTypesSupport.ReadVector2Value(result[0])!.Value.y, Is.EqualTo(-3f));
            else
                Assert.That(NeoGeneratedTypesSupport.ReadVector3Value(result[0])!.Value.z, Is.EqualTo(4f));
            Assert.Throws<InvalidOperationException>(() => NeoScriptValueMarshaller.Normalize(client,
                NeoValueOwnership.Session, new object[] { new Dictionary<string, object>() }, type, ctx, "invalid offsets"));
        }

        [Test]
        public void GetterWithoutAllocationsDoesNotTraverseReturnGraphForEscapeTracking()
        {
            using NeoClient client = BuildClient(System.Array.Empty<JsonMember>(), ReceiverClass());
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            int enumerations = 0;
            System.Collections.Generic.IEnumerable<object> ReturnedValues()
            {
                enumerations++;
                yield return new object();
            }
            ctx.allocationTracker.MarkEscaped(ReturnedValues(), ctx);
            Assert.AreEqual(0, enumerations, "No temporary allocations means no escape graph needs scanning.");
        }

        [Test]
        public void StaticFunction_UsesTheCompilerThisAndRootEnvelope()
        {
            var argument = new FunctionArgumentTypeInfo { name = "amount", type = MemberKind.Int, required = true };
            var function = ScriptFunction("static-identity", "Identity", false, IntType(), new[] { argument },
                Action(IntType(), new[] { argument }, Return(Variable("__arg_0__"))));
            function.Modifier = NeoMemberModifierKind.Static;
            using NeoClient client = BuildClient(new JsonMember[] { function }, ReceiverClass());
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            Assert.AreEqual(17, NeoNSFunctionRuntime.InvokeImmediate(client, function.id, null, new object?[] { 17 }, ctx));
            Assert.Catch<NSGetterRuntimeError>(() => NeoNSFunctionRuntime.InvokeImmediate(client, function.id, new object(), new object?[] { 17 }, ctx));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RowBackedCollectionArguments_ValidateChildValuesAndKeepIdentity(bool dictionary)
        {
            var row = new NumberMemberValue { id = "entry", value = 23, createdAt = "x", updatedAt = "x" };
            MemberValue collection = dictionary
                ? new ObjectMemberValue { id = "collection", value = new Dictionary<string, string> { ["key"] = row.id } }
                : new ArrayMemberValue { id = "collection", value = new[] { row.id } };
            using NeoClient client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass(), additionalValues: new[] { row, collection });
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            object value = NSGetterEvaluator.UnwrapRow(collection, ctx, NeoValueOwnership.Asset)!;
            var type = new CollectionTypeInfo { type = dictionary ? MemberKind.Dictionary : MemberKind.List, required = true, entryTypeInfo = IntType() };
            Assert.AreSame(value, NeoScriptValueMarshaller.Normalize(client, NeoValueOwnership.Asset, value, type, ctx, "collection argument"));
            type.entryTypeInfo = new PrimitiveTypeInfo { type = MemberKind.Bool, required = true };
            Assert.Throws<InvalidOperationException>(() => NeoScriptValueMarshaller.Normalize(client, NeoValueOwnership.Asset, value, type, ctx, "collection argument"));
        }

        [Test]
        public void RowBackedCollectionReturns_ResolveEntriesWithContainerOwnership(
            [Values(false, true)] bool dictionary,
            [Values(false, true)] bool classEntries,
            [Values(NeoValueOwnership.Asset, NeoValueOwnership.Save)] NeoValueOwnership ownership)
        {
            TypeInfo entryType = classEntries
                ? new ClassTypeInfo { type = MemberKind.Class, classId = "receiver-class", required = true }
                : IntType();
            var type = new CollectionTypeInfo
            {
                type = dictionary ? MemberKind.Dictionary : MemberKind.List,
                required = true,
                entryTypeInfo = entryType,
            };
            var argument = new FunctionArgumentTypeInfo
            {
                name = "entries",
                type = type.type,
                required = true,
                entryTypeInfo = entryType,
            };
            var function = ScriptFunction("collection-identity", "Identity", false, type,
                new[] { argument }, Action(type, new[] { argument }, Return(Variable("__arg_0__"))));
            function.Modifier = NeoMemberModifierKind.Static;
            MemberValue entry = classEntries
                ? ObjectValue("entry", "receiver-class")
                : new NumberMemberValue { id = "entry", value = 23, createdAt = "x", updatedAt = "x" };
            MemberValue collection = dictionary
                ? new ObjectMemberValue { id = "collection", value = new Dictionary<string, string> { ["key"] = entry.id } }
                : new ArrayMemberValue { id = "collection", value = new[] { entry.id } };
            // The asset collision must not win over a Save collection's child.
            MemberValue assetEntry = ownership == NeoValueOwnership.Save
                ? new StringMemberValue { id = entry.id, value = "wrong ownership", createdAt = "x", updatedAt = "x" }
                : entry;
            using NeoClient client = BuildClient(new JsonMember[] { function }, ReceiverClass((function.name, function.id)),
                additionalValues: new[] { assetEntry, collection });
            if (ownership == NeoValueOwnership.Save)
            {
                client.SetWritableValue(ownership, entry);
                client.SetWritableValue(ownership, collection);
            }
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            object value = NSGetterEvaluator.UnwrapRow(collection, ctx, ownership)!;
            Assert.AreSame(value, NeoNSFunctionRuntime.InvokeImmediate(client, function.id, null, new[] { value }, ctx));
        }

        [Test]
        public void FilteredClassListKeepsItsOwnedEntriesAcrossScriptCalls()
        {
            var item = new ClassMember { id = "item", kind = MemberKind.Class, DeclaredClassId = "receiver-class" };
            var items = new ListMember { id = "items", kind = MemberKind.List, entryMemberId = item.id };
            var itemType = new ClassTypeInfo { type = MemberKind.Class, classId = "receiver-class", required = true };
            var listType = ListType(itemType);
            var filter = ScriptFunction("filter", "Filter", false, listType, Array.Empty<FunctionArgumentTypeInfo>(),
                Action(listType, Array.Empty<FunctionArgumentTypeInfo>(), Return(KeepAll(Key(Variable("__this__"), "Items"), itemType))));
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Items"] = "items-value";
            using var client = BuildClient(new JsonMember[] { item, items, filter },
                ReceiverClass(("Items", items.id), ("Filter", filter.id)),
                additionalValues: new MemberValue[] { receiver, ObjectValue("child", "receiver-class"),
                    new ArrayMemberValue { id = "items-value", value = new[] { "child" } } });
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            object? result = NeoNSFunctionRuntime.InvokeImmediate(client, filter.id,
                NSGetterEvaluator.UnwrapRow(receiver, ctx, NeoValueOwnership.Asset), Array.Empty<object?>(), ctx);
            var entries = (object?[])NSGetterEvaluator.ResolveHostCollection(result, ctx)!;
            Assert.That(((INeoValueReference)entries[0]!).valueId, Is.EqualTo("child"));
        }

        [Test]
        public void DictionaryOfLookupsResolvesSelectionsOutsideTheDictionaryStore()
        {
            var item = ObjectValue("inventory", "receiver-class");
            var holders = new ArrayMemberValue { id = "holders", value = new[] { item.id } };
            var index = new ObjectMemberValue { id = "index", value = new Dictionary<string, string> { ["slug"] = holders.id } };
            using var client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            client.SetWritableValue(NeoValueOwnership.Save, item);
            client.SetWritableValue(NeoValueOwnership.Session, holders);
            client.SetWritableValue(NeoValueOwnership.Session, index);
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            object? dictionary = NSGetterEvaluator.UnwrapRow(index, ctx, NeoValueOwnership.Session);
            var lookup = new LookupTypeInfo
            {
                type = MemberKind.Lookup,
                required = true,
                entryTypeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = "receiver-class", required = true },
            };
            NeoScriptValueMarshaller.ValidateResolvedRuntimeValue(client, dictionary, DictionaryType(lookup), ctx, "receiver");
            object? set = NSGetterEvaluator.UnwrapRow(holders, ctx, NeoValueOwnership.Session);
            Assert.That(NeoScriptValueMarshaller.NormalizeResolved(client, NeoValueOwnership.Session, set, lookup, ctx, "return"), Is.SameAs(set));
        }

        [Test]
        public void RowBackedClassListReturns_RejectAnEntryOfAnotherClass()
        {
            var other = new NeoSchemaClass
            {
                id = "other-class",
                projectId = ProjectId,
                name = "Other",
                schema = new Dictionary<string, string>(),
                createdAt = "x",
                updatedAt = "x",
            };
            var type = new CollectionTypeInfo
            {
                type = MemberKind.List,
                required = true,
                entryTypeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = "receiver-class", required = true },
            };
            var collection = new ArrayMemberValue { id = "collection", value = new[] { "entry", "stranger" } };
            using NeoClient client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass(), new[] { other },
                new MemberValue[] { ObjectValue("entry", "receiver-class"), ObjectValue("stranger", "other-class"), collection });
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            object value = NSGetterEvaluator.UnwrapRow(collection, ctx, NeoValueOwnership.Asset)!;

            var error = Assert.Throws<InvalidOperationException>(() => NeoScriptValueMarshaller.NormalizeResolved(
                client, NeoValueOwnership.Asset, value, type, ctx, "return"));

            StringAssert.Contains("entry 1 of return has runtime Class 'other-class'", error!.Message);
            Assert.AreSame(value, NeoScriptValueMarshaller.Normalize(client, NeoValueOwnership.Asset, value, type, ctx, "argument"),
                "Structural normalization leaves the Class identity to resolved boundaries.");
        }

        [Test]
        public void DelegateDto_UsesOrdinal25RecursiveSignatureAndCallIr()
        {
            const string json = @"{
                'id':'selector','projectId':'project-function','name':'Selector','kind':25,
                'requirement':1,
                'returnTypeInfo':{'type':21,'required':true,'ownerClassId':'track','genericParamId':'child'},
                'argumentTypes':[{'name':'amount','type':2,'required':true}],
                'defaultValue':{'value':{'code':'amount => amount','action':{
                    'compilerRevision':16,
                    'parameters':[
                        {'id':'__this__','typeInfo':{'type':7,'required':true,'classId':'receiver-class'},'pointer':{'type':'variable','variableId':'__this__'}},
                        {'id':'__root__','typeInfo':{'type':7,'required':true,'classId':'root-class'},'pointer':{'type':'variable','variableId':'__root__'}},
                        {'id':'__arg_0__','typeInfo':{'type':2,'required':true},'pointer':{'type':'variable','variableId':'__arg_0__'}}
                    ],
                    'instructions':[{'type':'return','pointer':{'type':'variable','variableId':'__arg_0__'}}],
                    'typeInfo':{'type':21,'required':true,'ownerClassId':'track','genericParamId':'child'}
                }}},'createdAt':'x','updatedAt':'x'
            }";

            var member = (DelegateMember)JsonConvert.DeserializeObject<JsonMember>(json)!;

            Assert.AreEqual(25, (int)member.kind);
            Assert.IsInstanceOf<GenericTypeInfo>(member.returnTypeInfo);
            Assert.AreEqual("amount", member.argumentTypes[0].name);
            Assert.AreEqual(16, member.defaultValue!.value!.action!.compilerRevision);

            const string callJson = @"{
                'type':'functionCall','call':{
                    'type':'callDelegate',
                    'delegate':{'type':'variable','variableId':'selector'},
                    'args':[{'type':'value','value':{'typeInfo':{'type':2,'required':true},'value':3}}],
                    'callSiteId':'delegate-0'
                }
            }";
            var instruction = (FunctionCallInstruction)
                JsonConvert.DeserializeObject<Instruction>(callJson)!;
            var call = (CallDelegatePointer)instruction.call;
            Assert.AreEqual("delegate-0", call.callSiteId);
            Assert.AreEqual(1, call.args.Length);
        }

        [Test]
        public void NullableDelegateDto_RoundTripsExplicitNull()
        {
            const string json = @"{
                'id':'selector','projectId':'project-function','name':'Selector','kind':25,
                'requirement':0,
                'returnTypeInfo':{'type':'Void','required':true},
                'argumentTypes':[],
                'defaultValue':{'value':null},
                'createdAt':'x','updatedAt':'x'
            }";

            var member = (DelegateMember)JsonConvert.DeserializeObject<JsonMember>(json)!;

            Assert.IsInstanceOf<DelegateMemberValueBase>(member.defaultValue);
            Assert.IsNull(member.defaultValue!.value);
            string stored = JsonConvert.SerializeObject(new DelegateMemberValue
            {
                id = "nullable-delegate-value",
                createdAt = "x",
                updatedAt = "x",
                value = null,
            });
            StringAssert.Contains("\"value\":null", stored);
        }

        [Test]
        public void DelegateApi_EnumeratesVariantsThroughSixteenParameters()
        {
            Assert.AreEqual(1, typeof(NeoDelegate<>).GetGenericArguments().Length);
            Assert.AreEqual(9, typeof(NeoDelegate<,,,,,,,,>).GetGenericArguments().Length);
            Assert.AreEqual(17, typeof(NeoDelegate<,,,,,,,,,,,,,,,,>).GetGenericArguments().Length);
            Assert.AreEqual(
                System.Reflection.GenericParameterAttributes.Covariant,
                typeof(NeoDelegate<>).GetGenericArguments()[0].GenericParameterAttributes);
            Assert.AreEqual(
                System.Reflection.GenericParameterAttributes.Contravariant,
                typeof(NeoDelegate<,>).GetGenericArguments()[1].GenericParameterAttributes);
            Type[] sixteenParameterDelegateArguments =
                typeof(NeoDelegate<,,,,,,,,,,,,,,,,>).GetGenericArguments();
            Assert.AreEqual(
                System.Reflection.GenericParameterAttributes.Covariant,
                sixteenParameterDelegateArguments[0].GenericParameterAttributes);
            for (int index = 1; index < sixteenParameterDelegateArguments.Length; index++)
            {
                Assert.AreEqual(
                    System.Reflection.GenericParameterAttributes.Contravariant,
                    sixteenParameterDelegateArguments[index].GenericParameterAttributes);
            }

            SelectorBase selector = new SelectorChild();
            Assert.AreEqual("child", selector.Selector());

            NeoDelegate<string, object> acceptsObject = _ => "input";
            NeoDelegate<string, string> acceptsString = acceptsObject;
            Assert.AreEqual("input", acceptsString("child"));

            Assert.AreEqual(
                "system_88c5d17a-b73e-47a1-a96e-4ebe16e6d200",
                NeoSelectorRefreshKind.OnLoad.OptionId());
            Assert.AreEqual(
                "system_dc350ac4-de4b-4d1c-9b46-097dc5b4180f",
                NeoSelectorRefreshKind.PerFrame.OptionId());
        }

        private abstract class SelectorBase
        {
            public abstract NeoDelegate<object> Selector
            {
                get;
            }
        }

        private sealed class SelectorChild : SelectorBase
        {
            private static readonly NeoDelegate<string> ChildSelector = () => "child";

            public override NeoDelegate<object> Selector => ChildSelector;
        }

        [TestCase(NeoValueOwnership.Session)]
        [TestCase(NeoValueOwnership.Save)]
        public void CrossContextClassArgumentRetainsSelectedOwnership(NeoValueOwnership ownership)
        {
            var count = new IntMember { id = "count", name = "Count", kind = MemberKind.Int };
            var config = ObjectValue("selected-config", "receiver-class");
            config.value!["Count"] = "count-value";
            using NeoClient client = BuildClient(new JsonMember[] { count }, ReceiverClass(("Count", count.id)),
                additionalValues: new MemberValue[] { config,
                    new NumberMemberValue { id = "count-value", value = 1 } });
            client.SetWritableValue(NeoValueOwnership.Save, new NumberMemberValue { id = "count-value", value = 9 });
            client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = "count-value", value = 17 });
            var source = new NSGetterEvaluator.Context(client, null, null);
            object argument = NSGetterEvaluator.UnwrapRow(config, source, ownership)!;
            var destination = new NSGetterEvaluator.Context(client, null, null);
            object? normalized = NeoScriptValueMarshaller.Normalize(client, NeoValueOwnership.Asset, argument,
                new ClassTypeInfo { type = MemberKind.Class, classId = "receiver-class", required = true },
                destination, "cross-context delegate argument");
            Assert.AreEqual(ownership, NSGetterEvaluator.FindRowOwnershipByReference(normalized, destination));
            Assert.AreEqual(ownership == NeoValueOwnership.Save ? 9d : 17d,
                NSGetterEvaluator.EvaluatePointer(new KeyOfPointer
                {
                    type = PointerKind.KeyOf,
                    keyOf = new KeyOf { pointer = Variable("selected"), key = Text("Count") },
                    memberId = count.id,
                }, new Dictionary<string, object?> { ["selected"] = normalized }, destination));
        }

        [Test]
        public void SingleLookupAssignmentStoresTheSelectedObjectIdentity()
        {
            var entry = new ClassMember { id = "entry", kind = MemberKind.Class, DeclaredClassId = "receiver-class" };
            var collection = new ListMember { id = "choices", kind = MemberKind.List, entryMemberId = entry.id, valueId = "choices-value" };
            var lookup = new LookupMember
            {
                id = "selected",
                name = "Selected",
                kind = MemberKind.Lookup,
                collectionMemberId = collection.id,
                collectionValueId = collection.valueId,
                Storage = NeoMemberStorage.Save,
                Selection = NeoMemberSelectionKind.Single
            };
            var target = ObjectValue("selected-value", "receiver-class");
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Selected"] = "selection-value";
            var function = ScriptFunction("select", "Select", false, IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(), Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(),
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        operatorValue = "=",
                        target = new WriteTarget
                        {
                            pointer = Key(Variable("__this__"), "Selected"),
                            typeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = "receiver-class", required = false },
                            writability = WritabilityKind.Save
                        },
                        pointer = new ReferencePointer { type = PointerKind.Reference, valueId = target.id }
                    }, Return(Number(1))));
            using var client = BuildClient(new JsonMember[] { entry, collection, lookup, function },
                ReceiverClass(("Selected", lookup.id), ("Select", function.id)),
                additionalValues: new MemberValue[] { receiver, target,
                    new ArrayMemberValue { id = collection.valueId!, value = new[] { target.id } },
                    new ArrayMemberValue { id = "selection-value", value = null } });
            client.SetWritableValue(NeoValueOwnership.Save, receiver);
            new NeoMemberNSFunction(client, function, null, NeoValueOwnership.Save).Invoke(receiver.id, Array.Empty<object?>());
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "selection-value", out ArrayMemberValue? selected));
            CollectionAssert.AreEqual(new[] { target.id }, selected!.value);
            Assert.IsFalse(client.HasWritableValue(NeoValueOwnership.Save, target.id), "A selection must not clone its asset.");
        }

        [TestCase(NeoValueOwnership.Session)]
        [TestCase(NeoValueOwnership.Save)]
        public void LookupSelectionKeepsCollectionOwnershipForSparseEntry(NeoValueOwnership ownership)
        {
            var count = new IntMember { id = "count", name = "Count", kind = MemberKind.Int };
            var entry = new ClassMember { id = "config-entry", kind = MemberKind.Class, DeclaredClassId = "receiver-class" };
            var collection = new ListMember { id = "configs", kind = MemberKind.List, entryMemberId = entry.id, valueId = "configs-value" };
            var lookup = new LookupMember { id = "config", kind = MemberKind.Lookup, collectionMemberId = collection.id };
            var config = ObjectValue("selected-config", "receiver-class");
            config.value!["Count"] = "count-value";
            using NeoClient client = BuildClient(new JsonMember[] { count, entry, collection, lookup }, ReceiverClass(("Count", count.id)),
                additionalValues: new MemberValue[] { config,
                    new NumberMemberValue { id = "count-value", value = 1 },
                    new ArrayMemberValue { id = "config-lookup", value = new[] { config.id } } });
            client.SetWritableValue(ownership, new ArrayMemberValue { id = collection.valueId!, value = new[] { config.id } });
            client.SetWritableValue(ownership, new NumberMemberValue { id = "count-value", value = 9 });
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var selected = NSGetterEvaluator.ResolveValueIfId("config-lookup", ctx, NeoValueOwnership.Asset, lookup);
            var selectedOwnership = NSGetterEvaluator.FindRowOwnershipByReference(selected, ctx);
            Assert.AreEqual(ownership, selectedOwnership);
            Assert.AreEqual(9d, NSGetterEvaluator.EvaluatePointer(new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                keyOf = new KeyOf { pointer = Variable("selected"), key = Text("Count") },
                memberId = count.id,
            }, new Dictionary<string, object?> { ["selected"] = selected }, ctx));
        }

        [TestCase(NeoValueOwnership.Session, NeoMemberStorage.Session)]
        [TestCase(NeoValueOwnership.Save, NeoMemberStorage.Save)]
        public void MemberReadHonorsItsDeclaredStorage(NeoValueOwnership ownership, NeoMemberStorage storage)
        {
            var member = new IntMember { id = "cross-storage", name = "Count", kind = MemberKind.Int, Storage = storage };
            using NeoClient client = BuildClient(new JsonMember[] { member }, ReceiverClass(("Count", member.id)));
            var row = new NumberMemberValue { id = "cross-storage-value", value = 23 };
            client.SetWritableValue(ownership, row);
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            Assert.AreEqual(23d, NSGetterEvaluator.ResolveValueIfId(row.id, ctx,
                ownership == NeoValueOwnership.Session ? NeoValueOwnership.Save : NeoValueOwnership.Session, member));
        }

        [TestCase(NeoValueOwnership.Asset, NeoMemberStorage.Session, WritabilityKind.Session)]
        [TestCase(NeoValueOwnership.Save, NeoMemberStorage.Session, WritabilityKind.Session)]
        [TestCase(NeoValueOwnership.Session, NeoMemberStorage.Save, WritabilityKind.Save)]
        public void FieldWriteHonorsStorageBoundary(NeoValueOwnership parentOwnership,
            NeoMemberStorage storage, string writability)
        {
            var count = new IntMember
            {
                id = "count",
                name = "Count",
                kind = MemberKind.Int,
                Storage = storage,
                valueId = "count-value",
                defaultValue = new NumberMemberValueBase { value = 0 }
            };
            var function = ScriptFunction("set-count", "SetCount", false, IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(), Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(),
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        operatorValue = "=",
                        target = new WriteTarget { pointer = Key(Variable("__this__"), "Count"), typeInfo = IntType(), writability = writability },
                        pointer = Number(7)
                    }, Return(Key(Variable("__this__"), "Count"))));
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Count"] = "count-value";
            using var client = BuildClient(new JsonMember[] { count, function }, ReceiverClass(("Count", count.id), ("SetCount", function.id)),
                additionalValues: new MemberValue[] { receiver, new NumberMemberValue { id = "count-value", value = 0 } });
            if (parentOwnership != NeoValueOwnership.Asset)
                client.SetWritableValue(parentOwnership, receiver);
            var node = new NeoMemberNSFunction(client, function, null, parentOwnership);
            Assert.AreEqual(7d, node.Invoke("receiver-value", Array.Empty<object?>()));
            var targetOwnership = storage == NeoMemberStorage.Session ? NeoValueOwnership.Session : NeoValueOwnership.Save;
            Assert.IsTrue(client.TryGetValue(targetOwnership, "count-value", out NumberMemberValue? changed));
            Assert.AreEqual(7d, changed!.value);
            Assert.IsFalse(client.HasWritableValue(targetOwnership, "receiver-value"), "A field write must not copy its parent into the field's store.");
        }

        [Test]
        public void ScalarFieldWriteReplacesOnlyTheChildRow()
        {
            var count = new IntMember
            {
                id = "count",
                name = "Count",
                kind = MemberKind.Int,
                Storage = NeoMemberStorage.Save,
                valueId = "count-value",
                defaultValue = new NumberMemberValueBase { value = 0 }
            };
            var function = ScriptFunction("set-count", "SetCount", false, IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(), Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(),
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        operatorValue = "=",
                        target = new WriteTarget { pointer = Key(Variable("__this__"), "Count"), typeInfo = IntType(), writability = WritabilityKind.Save },
                        pointer = Number(7)
                    }, Return(Key(Variable("__this__"), "Count"))));
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Count"] = "count-value";
            using var client = BuildClient(new JsonMember[] { count, function }, ReceiverClass(("Count", count.id), ("SetCount", function.id)),
                additionalValues: new MemberValue[] { receiver, new NumberMemberValue { id = "count-value", value = 0 } });
            client.SetWritableValue(NeoValueOwnership.Save, receiver);
            client.SetWritableValue(NeoValueOwnership.Save, new NumberMemberValue { id = "count-value", value = 0 });
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "receiver-value", out ObjectMemberValue? before));
            var published = new List<string>();
            client.OnWritableValueChanged += (_, id) => published.Add(id);
            var node = new NeoMemberNSFunction(client, function, null, NeoValueOwnership.Save);
            Assert.AreEqual(7d, node.Invoke("receiver-value", Array.Empty<object?>()));
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "count-value", out NumberMemberValue? changed));
            Assert.AreEqual(7d, changed!.value);
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "receiver-value", out ObjectMemberValue? after));
            Assert.AreSame(before, after, "Replacing a bound scalar child must not clone or recommit its parent.");
            CollectionAssert.AreEqual(new[] { "count-value" }, published, "Only the replaced child publishes.");
        }

        [Test]
        public void ScalarFieldWriteCommitsTheExecutionAtomically()
        {
            var count = new IntMember
            {
                id = "count",
                name = "Count",
                kind = MemberKind.Int,
                Storage = NeoMemberStorage.Save,
                valueId = "count-value",
                defaultValue = new NumberMemberValueBase { value = 0 }
            };
            var function = ScriptFunction("set-count", "SetCount", false, IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(), Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(),
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        operatorValue = "=",
                        target = new WriteTarget { pointer = Key(Variable("__this__"), "Count"), typeInfo = IntType(), writability = WritabilityKind.Save },
                        pointer = Number(7)
                    }, Return(Key(Variable("__this__"), "Count"))));
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Count"] = "count-value";
            using var client = BuildClient(new JsonMember[] { count, function }, ReceiverClass(("Count", count.id), ("SetCount", function.id)),
                additionalValues: new MemberValue[] { receiver, new NumberMemberValue { id = "count-value", value = 0 } });
            client.SetWritableValue(NeoValueOwnership.Save, receiver);
            client.SetWritableValue(NeoValueOwnership.Save, new NumberMemberValue { id = "count-value", value = 0 });
            int plans = 0;
            client.OnWritableValuesPublished += (_, _) => plans++;
            long revision = client.WriteRevision;
            var node = new NeoMemberNSFunction(client, function, null, NeoValueOwnership.Save);
            Assert.AreEqual(7d, node.Invoke("receiver-value", Array.Empty<object?>()));
            Assert.AreEqual(1, plans, "NeoScript leaf writes share the execution plan so a later listener admission failure can roll them back.");
            Assert.AreEqual(revision + 1, client.WriteRevision, "A leaf replacement is one revision.");
            Assert.IsTrue(client.TryGetWritableValue(NeoValueOwnership.Save, "count-value", out NumberMemberValue? stored));
            Assert.AreEqual(7d, stored!.value);
            Assert.AreEqual(7d, node.Invoke("receiver-value", Array.Empty<object?>()));
            Assert.AreEqual(revision + 1, client.WriteRevision, "Assigning the value the store already holds writes nothing.");
        }

        [TestCase(MemberKind.Sprite)]
        [TestCase(MemberKind.Audio)]
        public void AssetFieldWriteCommitsTheExecutionAtomically(MemberKind kind)
        {
            bool sprite = kind == MemberKind.Sprite;
            JsonMember asset = sprite
                ? new SpriteMember { id = "asset", name = "Asset", kind = kind, Storage = NeoMemberStorage.Save, valueId = "asset-value" }
                : new AudioMember { id = "asset", name = "Asset", kind = kind, Storage = NeoMemberStorage.Save, valueId = "asset-value" };
            object Asset(int slice) => sprite
                ? new SpriteValue { fileId = "sheet", sliceIndex = slice }
                : new FileValue { fileId = $"clip-{slice}" };
            MemberValue Row(int slice) => sprite
                ? new SpriteMemberValue { id = "asset-value", value = (SpriteValue)Asset(slice) }
                : new FileMemberValue { id = "asset-value", value = (FileValue)Asset(slice) };
            var assetType = new PrimitiveTypeInfo { type = kind, required = true };
            FunctionArgumentTypeInfo assetArgument = Argument("Next", kind);
            var function = ScriptFunction("set-asset", "SetAsset", false, assetType,
                new[] { assetArgument }, Action(assetType, new[] { assetArgument },
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        operatorValue = "=",
                        target = new WriteTarget { pointer = Key(Variable("__this__"), "Asset"), typeInfo = assetType, writability = WritabilityKind.Save },
                        pointer = Variable("__arg_0__")
                    }, Return(Key(Variable("__this__"), "Asset"))));
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Asset"] = "asset-value";
            using var client = BuildClient(new JsonMember[] { asset, function }, ReceiverClass(("Asset", asset.id), ("SetAsset", function.id)),
                additionalValues: new MemberValue[] { receiver, Row(1) });
            client.SetWritableValue(NeoValueOwnership.Save, receiver);
            client.SetWritableValue(NeoValueOwnership.Save, Row(1));
            int plans = 0;
            client.OnWritableValuesPublished += (_, _) => plans++;
            long revision = client.WriteRevision;
            var node = new NeoMemberNSFunction(client, function, null, NeoValueOwnership.Save);

            node.Invoke("receiver-value", new[] { Asset(1) });
            Assert.AreEqual(revision, client.WriteRevision, "Assigning the value the store already holds writes nothing.");

            node.Invoke("receiver-value", new[] { Asset(2) });
            Assert.AreEqual(1, plans, "NeoScript leaf writes share the execution plan so a later listener admission failure can roll them back.");
            Assert.AreEqual(revision + 1, client.WriteRevision, "A leaf replacement is one revision.");
            Assert.IsTrue(client.TryGetWritableValue(NeoValueOwnership.Save, "asset-value", out MemberValue? written));
            Assert.IsTrue(MemberValueFactory.MatchesLeaf(asset, Asset(2), written!));
        }

        [Test]
        public void GeneratedLeafSetterStoresTheChildWithoutAWritePlan()
        {
            var count = new IntMember
            {
                id = "count",
                name = "Count",
                kind = MemberKind.Int,
                Storage = NeoMemberStorage.Save,
                valueId = "count-value",
                defaultValue = new NumberMemberValueBase { value = 0 }
            };
            var receiverMember = new ClassMember
            {
                id = "receiver-member",
                projectId = ProjectId,
                name = "Receiver",
                kind = MemberKind.Class,
                DeclaredClassId = "receiver-class",
                valueId = "receiver-value",
                Storage = NeoMemberStorage.Save,
                createdAt = "x",
                updatedAt = "x"
            };
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Count"] = "count-value";
            using var client = BuildClient(new JsonMember[] { count, receiverMember }, ReceiverClass(("Count", count.id)),
                additionalValues: new MemberValue[] { receiver, new NumberMemberValue { id = "count-value", value = 0 } });
            client.SetWritableValue(NeoValueOwnership.Save, receiver);
            client.SetWritableValue(NeoValueOwnership.Save, new NumberMemberValue { id = "count-value", value = 0 });
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "receiver-value", out ObjectMemberValue? before));
            using var node = new NeoMemberClassWritable(client, receiverMember, "receiver-value", NeoValueOwnership.Save);
            int plans = 0;
            var published = new List<string>();
            client.OnWritableValuesPublished += (_, _) => plans++;
            client.OnWritableValueChanged += (_, id) => published.Add(id);
            long revision = client.WriteRevision;

            node.SetSerializedValue("Count", NeoValueWritePayload.FromValue(7));
            Assert.AreEqual(7d, node.Get<NeoMemberInt>("Count").value!.value);
            Assert.AreEqual(0, plans);
            Assert.AreEqual(revision + 1, client.WriteRevision);
            CollectionAssert.AreEqual(new[] { "count-value" }, published, "Only the replaced child publishes.");
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "receiver-value", out ObjectMemberValue? after));
            Assert.AreSame(before, after, "The parent row is untouched.");

            node.SetSerializedValue("Count", NeoValueWritePayload.FromValue(7));
            Assert.AreEqual(revision + 1, client.WriteRevision, "Setting the value the store already holds writes nothing.");
        }

        [Test]
        public void SharedEvaluationCacheKeepsRowIdentityAcrossEvaluationsAndWrites()
        {
            var count = new IntMember
            {
                id = "count",
                name = "Count",
                kind = MemberKind.Int,
                Storage = NeoMemberStorage.Save,
                valueId = "count-value",
                defaultValue = new NumberMemberValueBase { value = 0 }
            };
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Count"] = "count-value";
            using var client = BuildClient(new JsonMember[] { count }, ReceiverClass(("Count", count.id)),
                additionalValues: new MemberValue[] { receiver,
                    new NumberMemberValue { id = "count-value", value = 0 }, new NumberMemberValue { id = "count-value-2", value = 1 } });
            client.SetWritableValue(NeoValueOwnership.Save, receiver);
            client.SetWritableValue(NeoValueOwnership.Save, new NumberMemberValue { id = "count-value", value = 0 });
            client.SetWritableValue(NeoValueOwnership.Save, new NumberMemberValue { id = "count-value-2", value = 1 });
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "receiver-value", out ObjectMemberValue? row));

            object? first = NSGetterEvaluator.UnwrapRow(row!, client.CreateGetterContext(NeoValueOwnership.Save), NeoValueOwnership.Save);
            object? second = NSGetterEvaluator.UnwrapRow(row!, client.CreateGetterContext(NeoValueOwnership.Save), NeoValueOwnership.Save);
            Assert.AreSame(first, second, "Separate evaluations unwrap one row to one CLR shape.");

            var rebound = ObjectValue("receiver-value", "receiver-class");
            rebound.value!["Count"] = "count-value-2";
            client.SetWritableValue(NeoValueOwnership.Save, rebound);
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "receiver-value", out ObjectMemberValue? written));
            object? third = NSGetterEvaluator.UnwrapRow(written!, client.CreateGetterContext(NeoValueOwnership.Save), NeoValueOwnership.Save);
            Assert.AreSame(first, third, "A write patches the cached shape in place.");
            Assert.AreEqual("count-value-2", ((IDictionary<string, object?>)first!)["Count"]);

            client.InvalidateSchemaResolutionCaches();
            object? fourth = NSGetterEvaluator.UnwrapRow(written!, client.CreateGetterContext(NeoValueOwnership.Save), NeoValueOwnership.Save);
            Assert.AreNotSame(first, fourth, "A schema reset drops the shared shapes.");
        }

        [Test]
        public void MemberReadSiteResolvesEachReceiverClassAndSchemaReset()
        {
            var saved = new IntMember { id = "saved-count", name = "Count", kind = MemberKind.Int, Storage = NeoMemberStorage.Save };
            var authored = new IntMember { id = "authored-count", name = "Count", kind = MemberKind.Int };
            var other = new NeoSchemaClass
            {
                id = "other-class",
                projectId = ProjectId,
                name = "Other",
                schema = new Dictionary<string, string> { ["Count"] = authored.id },
                createdAt = "x",
                updatedAt = "x",
            };
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Count"] = "receiver-count";
            var otherValue = ObjectValue("other-value", "other-class");
            otherValue.value!["Count"] = "other-count";
            using var client = BuildClient(new JsonMember[] { saved, authored }, ReceiverClass(("Count", saved.id)),
                new[] { other }, new MemberValue[] { receiver, otherValue,
                    new NumberMemberValue { id = "receiver-count", value = 1 },
                    new NumberMemberValue { id = "other-count", value = 2 } });
            client.SetWritableValue(NeoValueOwnership.Save, new NumberMemberValue { id = "receiver-count", value = 9 });
            client.SetWritableValue(NeoValueOwnership.Save, new NumberMemberValue { id = "other-count", value = 8 });
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            KeyOfPointer read = Key(Variable("x"), "Count");

            for (int i = 0; i < 2; i++)
            {
                Assert.AreEqual(9d, Read("receiver-value"), "The Save-declared member reads its Save row.");
                Assert.AreEqual(2d, Read("other-value"), "One site reads each receiver Class's own member.");
            }

            other.schema["Count"] = saved.id;
            client.InvalidateSchemaResolutionCaches();
            ctx = new NSGetterEvaluator.Context(client, null, null);
            Assert.AreEqual(8d, Read("other-value"), "A schema reset re-resolves the site.");

            object? Read(string valueId)
            {
                Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Asset, valueId, out MemberValue? row));
                object x = NSGetterEvaluator.UnwrapRow(row!, ctx, NeoValueOwnership.Asset)!;
                return NSGetterEvaluator.EvaluatePointer(read, new Dictionary<string, object?> { ["x"] = x }, ctx);
            }
        }

        [Test]
        public void CallSiteDispatchesEachReceiverClassAndSchemaReset()
        {
            NSFunctionMember first = Returning("first-value", 1);
            NSFunctionMember second = Returning("second-value", 2);
            var other = new NeoSchemaClass
            {
                id = "other-class",
                projectId = ProjectId,
                name = "Other",
                schema = new Dictionary<string, string> { ["Value"] = second.id },
                createdAt = "x",
                updatedAt = "x",
            };
            using var client = BuildClient(new JsonMember[] { first, second }, ReceiverClass(("Value", first.id)),
                new[] { other }, new MemberValue[] { ObjectValue("other-value", "other-class") });
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var call = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberKey = "Value",
                receiver = CallReceiver.Instance(Variable("x")),
                args = Array.Empty<Pointer>(),
                callSiteId = "value-0",
            };

            for (int i = 0; i < 2; i++)
            {
                Assert.AreEqual(1L, Invoke("receiver-value"));
                Assert.AreEqual(2L, Invoke("other-value"), "One site dispatches each receiver Class's own function.");
            }

            other.schema["Value"] = first.id;
            client.InvalidateSchemaResolutionCaches();
            ctx = new NSGetterEvaluator.Context(client, null, null);
            Assert.AreEqual(1L, Invoke("other-value"), "A schema reset re-resolves the site.");

            Assert.IsNotNull(call.resolvedTargets);
            client.Dispose();
            Assert.IsNull(call.resolvedTargets, "Shared IR must not keep a disposed client's resolutions.");

            long Invoke(string valueId)
            {
                Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Asset, valueId, out MemberValue? row));
                object x = NSGetterEvaluator.UnwrapRow(row!, ctx, NeoValueOwnership.Asset)!;
                return Convert.ToInt64(NSGetterEvaluator.EvaluatePointer(call, new Dictionary<string, object?> { ["x"] = x }, ctx));
            }

            static NSFunctionMember Returning(string id, int value) => ScriptFunction(id, "Value", false, IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(), Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Literal(IntType(), new JValue(value)))));
        }

        [Test]
        public void CallSiteWithoutAReceiverClassReusesItsTargetUntilASchemaReset()
        {
            NSFunctionMember function = ScriptFunction("value", "Value", false, IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(), Returning(1));
            using var client = BuildClient(new JsonMember[] { function }, ReceiverClass(("Value", function.id)));
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var call = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberId = function.id,
                receiver = CallReceiver.Instance(Variable("x")),
                args = Array.Empty<Pointer>(),
                callSiteId = "value-0",
            };

            Assert.AreEqual(1L, Invoke());
            var target = call.uncachedTarget;
            Assert.IsNotNull(target, "A receiver with no Class resolves outside the site's chain.");
            Assert.IsNull(call.resolvedTargets);
            Assert.AreEqual(1L, Invoke());
            Assert.AreSame(target, call.uncachedTarget, "A repeat call reuses the site's last target.");

            ((NSFunctionMember)client.members[function.id]).action = Returning(2);
            client.InvalidateSchemaResolutionCaches();
            Assert.IsNull(call.uncachedTarget);
            ctx = new NSGetterEvaluator.Context(client, null, null);
            Assert.AreEqual(2L, Invoke(), "A schema reset re-resolves the site.");

            client.Dispose();
            Assert.IsNull(call.uncachedTarget, "Shared IR must not keep a disposed client's resolutions.");

            long Invoke() => Convert.ToInt64(NSGetterEvaluator.EvaluatePointer(call,
                new Dictionary<string, object?> { ["x"] = new Dictionary<string, object?>() }, ctx));

            static FunctionWithReturnType Returning(int value) => Action(IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(), Return(Literal(IntType(), new JValue(value))));
        }

        [Test]
        public void WarmIdentityCallStillChecksTheCompilerRevision()
        {
            var type = new ClassTypeInfo { type = MemberKind.Class, classId = "receiver-class", required = true };
            var args = Array.Empty<FunctionArgumentTypeInfo>();
            var identity = ScriptFunction("identity", "Identity", false, type, args,
                Action(type, args, Return(Variable("__this__"))));
            var row = ObjectValue("owner", type.classId);
            using var client = BuildClient(new JsonMember[] { identity }, ReceiverClass(("Identity", identity.id)),
                additionalValues: new MemberValue[] { row });
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var receiver = NSGetterEvaluator.UnwrapRow(client.values[row.id], ctx, NeoValueOwnership.Asset);
            var scope = new NeoScriptScope();
            var call = Call(identity.id, "identity-site");
            var resolved = NeoNSFunctionRuntime.ResolveSignature(client, identity.id);
            object? Invoke() => NeoNSFunctionRuntime.RunInner(client, resolved, receiver, scope, ctx,
                NeoScriptExecutionOptions.ForDirectFunction(client), call);

            Assert.AreSame(receiver, Invoke());
            Assert.AreSame(receiver, Invoke());
            var body = ((NSFunctionMember)client.members[identity.id]).action!;
            body.compilerRevision = FunctionWithReturnType.CurrentCompilerRevision + 1;
            Assert.Throws<NeoScriptPreExecutionValidationError>(() => Invoke());
        }

        [Test]
        public void TableLookupReevaluatesTheFallbackForEachOwner()
        {
            var type = new ClassTypeInfo { type = MemberKind.Class, classId = "receiver-class", required = true };
            var entry = new ClassMember { id = "entry", kind = MemberKind.Class, DeclaredClassId = type.classId };
            var table = new ListMember { id = "table", kind = MemberKind.List, entryMemberId = entry.id };
            var code = new IntMember { id = "code", kind = MemberKind.Int };
            var amount = new IntMember { id = "amount", kind = MemberKind.Int };
            var args = new[] { Argument("key", MemberKind.Int) };
            var loop = new ForEachInstruction
            {
                type = InstructionKind.ForEach,
                binding = new LoopBinding { id = "item", typeInfo = type, isReadonly = true, writability = WritabilityKind.ReadOnly },
                collectionPointer = Key(Variable("__this__"), "Table"),
                collectionTypeInfo = ListType(type),
                instructions = new Instruction[]
                {
                    If(Compare(OperatorKind.EqualTo, Key(Variable("item"), "Code"), Variable("__arg_0__")),
                        Return(Key(Variable("item"), "Amount"))),
                },
            };
            var lookup = ScriptFunction("lookup", "Lookup", false, IntType(), args,
                Action(IntType(), args, loop, Return(Key(Variable("__this__"), "Amount"))));
            var item = ObjectValue("item", type.classId);
            item.value!["Code"] = "key";
            item.value["Amount"] = "price";
            var a = ObjectValue("first", type.classId);
            var b = ObjectValue("second", type.classId);
            a.value!["Table"] = b.value!["Table"] = "rows";
            a.value["Amount"] = "first-price";
            b.value["Amount"] = "second-price";
            using var client = BuildClient(new JsonMember[] { lookup, table, entry, code, amount },
                ReceiverClass(("Lookup", lookup.id), ("Table", table.id), ("Code", code.id), ("Amount", amount.id)),
                additionalValues: new MemberValue[]
                {
                    a, b, item,
                    new ArrayMemberValue { id = "rows", value = new[] { item.id } },
                    new NumberMemberValue { id = "key", value = 1 },
                    new NumberMemberValue { id = "price", value = 7 },
                    new NumberMemberValue { id = "first-price", value = 11 },
                    new NumberMemberValue { id = "second-price", value = 13 },
                });
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var resolved = NeoNSFunctionRuntime.ResolveSignature(client, lookup.id);
            var call = Call(lookup.id, "lookup-site");
            call.args = new Pointer[] { Variable("key") };
            double Read(ObjectMemberValue owner, double key)
            {
                var receiver = NSGetterEvaluator.UnwrapRow(client.values[owner.id], ctx, NeoValueOwnership.Asset);
                var scope = new NeoScriptScope { ["key"] = key };
                return Convert.ToDouble(NeoNSFunctionRuntime.RunInner(client, resolved, receiver, scope, ctx,
                    NeoScriptExecutionOptions.ForDirectFunction(client), call));
            }

            Assert.AreEqual(7, Read(a, 1));
            Assert.That(resolved.Selection, Is.Not.Null);
            Assert.AreEqual(7, Read(b, 1));
            Assert.AreEqual(11, Read(a, 2));
            Assert.AreEqual(13, Read(b, 2));
        }

        [Test]
        public void RepeatedMemberReadsFollowAChildRebind()
        {
            var child = new ClassMember
            {
                id = "child",
                name = "Child",
                kind = MemberKind.Class,
                DeclaredClassId = "receiver-class",
                Storage = NeoMemberStorage.Save,
            };
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Child"] = "first-child";
            using var client = BuildClient(new JsonMember[] { child }, ReceiverClass(("Child", child.id)),
                additionalValues: new MemberValue[] { receiver,
                    ObjectValue("first-child", "receiver-class"), ObjectValue("second-child", "receiver-class") });
            client.SetWritableValue(NeoValueOwnership.Save, receiver);
            KeyOfPointer read = Key(Variable("x"), "Child");

            object? first = Read();
            Assert.AreSame(first, Read(), "Repeated reads return the child's one CLR shape.");
            Assert.AreEqual("first-child", NSGetterEvaluator.FindRowIdByReference(first, client.CreateGetterContext(NeoValueOwnership.Save)));

            var rebound = ObjectValue("receiver-value", "receiver-class");
            rebound.value!["Child"] = "second-child";
            client.SetWritableValue(NeoValueOwnership.Save, rebound);
            object? second = Read();
            Assert.AreNotSame(first, second);
            Assert.AreEqual("second-child", NSGetterEvaluator.FindRowIdByReference(second, client.CreateGetterContext(NeoValueOwnership.Save)));
            Assert.AreSame(second, Read());

            object? Read()
            {
                var ctx = client.CreateGetterContext(NeoValueOwnership.Save);
                Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "receiver-value", out MemberValue? row));
                object x = NSGetterEvaluator.UnwrapRow(row!, ctx, NeoValueOwnership.Save)!;
                return NSGetterEvaluator.EvaluatePointer(read, new Dictionary<string, object?> { ["x"] = x }, ctx);
            }
        }

        [Test]
        public void RepeatedMemberReadsFollowARecordMutatedThroughIDictionary()
        {
            var child = new ClassMember
            {
                id = "child",
                name = "Child",
                kind = MemberKind.Class,
                DeclaredClassId = "receiver-class",
                Storage = NeoMemberStorage.Save,
            };
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Child"] = "first-child";
            using var client = BuildClient(new JsonMember[] { child }, ReceiverClass(("Child", child.id)),
                additionalValues: new MemberValue[] { receiver,
                    ObjectValue("first-child", "receiver-class"), ObjectValue("second-child", "receiver-class") });
            client.SetWritableValue(NeoValueOwnership.Save, receiver);
            var ctx = client.CreateGetterContext(NeoValueOwnership.Save);
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "receiver-value", out MemberValue? row));
            var record = (IDictionary<string, object?>)NSGetterEvaluator.UnwrapRow(row!, ctx, NeoValueOwnership.Save)!;
            var scope = new Dictionary<string, object?> { ["x"] = record };
            KeyOfPointer read = Key(Variable("x"), "Child");
            string? ReadId() => NSGetterEvaluator.FindRowIdByReference(NSGetterEvaluator.EvaluatePointer(read, scope, ctx), ctx);

            Assert.AreEqual("first-child", ReadId());
            Assert.AreEqual("first-child", ReadId(), "A repeat read is served from the record's child slot.");
            record["Child"] = "second-child";
            Assert.AreEqual("second-child", ReadId(), "A generic write drops the slot.");
            ((System.Collections.IDictionary)record)["Child"] = "first-child";
            Assert.AreEqual("first-child", ReadId(), "A non-generic write drops the slot.");
            record.Remove("Child");
            record.Add("Child", "second-child");
            Assert.AreEqual("second-child", ReadId(), "Remove and Add drop the slot.");
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public void DelegateMemberLiteral_BindsInstanceAtCreation(bool isStatic, bool explicitlyBound)
        {
            var receiverType = new ClassTypeInfo
            {
                type = MemberKind.Class,
                required = true,
                classId = "receiver-class",
            };
            TypeInfo returnType = isStatic ? IntType() : receiverType;
            var function = ScriptFunction("select-self", "SelectSelf", false, returnType,
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(returnType, Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(isStatic ? Literal(IntType(), new JValue(17)) : Variable("__this__"))));
            if (isStatic)
                function.Modifier = NeoMemberModifierKind.Static;
            using NeoClient client = BuildClient(new JsonMember[] { function },
                ReceiverClass(("SelectSelf", function.id)), additionalValues: new MemberValue[]
                {
                    ObjectValue("other-receiver", "receiver-class"),
                });
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            Assert.True(client.TryGetValue(NeoValueOwnership.Asset, "receiver-value", out MemberValue? row));
            object receiver = NSGetterEvaluator.UnwrapRow(row!, ctx, NeoValueOwnership.Asset)!;
            Assert.True(client.TryGetValue(NeoValueOwnership.Asset, "other-receiver", out MemberValue? otherRow));
            object other = NSGetterEvaluator.UnwrapRow(otherRow!, ctx, NeoValueOwnership.Asset)!;
            var type = new DelegateTypeInfo
            {
                type = MemberKind.NSDelegate,
                required = true,
                returnTypeInfo = returnType,
                argumentTypes = Array.Empty<TypeInfo>(),
            };
            var literal = Literal(type, new JObject
            {
                ["memberId"] = function.id,
                ["valueId"] = explicitlyBound ? new JValue("other-receiver") : JValue.CreateNull(),
            });
            object? bound = NSGetterEvaluator.EvaluatePointer(literal,
                new Dictionary<string, object?>(), ctx.WithThis(receiver));
            // Persisting the selector must retain the receiver, independently of lexical context.
            var persisted = JsonConvert.DeserializeObject<NeoDelegateValue>(JsonConvert.SerializeObject(bound))!;
            Assert.AreEqual(isStatic ? null : explicitlyBound ? "other-receiver" : "receiver-value", persisted.valueId);
            object? result = NSGetterEvaluator.InvokeDelegate(persisted, Array.Empty<object?>(), ctx.WithThis(other));
            if (isStatic)
                Assert.AreEqual(17L, Convert.ToInt64(result));
            else
                Assert.AreEqual(explicitlyBound ? "other-receiver" : "receiver-value",
                NSGetterEvaluator.FindRowIdByReference(result, ctx));
            Assert.AreEqual(explicitlyBound ? "other-receiver" : null,
                literal.value.value!["valueId"]?.Value<string>(), "The compiled literal must remain reusable.");
        }

        [Test]
        public void DelegateClosure_CapturesLexicalThisAndBindsArguments()
        {
            NeoClient client = BuildClient(
                Array.Empty<JsonMember>(),
                ReceiverClass(),
                additionalValues: new MemberValue[]
                {
                    new NumberMemberValue
                    {
                        id = "count-a", value = 7, createdAt = "x", updatedAt = "x",
                    },
                    new NumberMemberValue
                    {
                        id = "count-b", value = 100, createdAt = "x", updatedAt = "x",
                    },
                });
            FunctionWithReturnType closureAction = Action(
                IntType(),
                new[] { Argument("amount", MemberKind.Int) },
                Return(Add(Key(Variable("__this__"), "Count"), Variable("__arg_0__"))));
            closureAction.compilerRevision = FunctionWithReturnType.CurrentCompilerRevision;
            var delegateType = new DelegateTypeInfo
            {
                type = MemberKind.NSDelegate,
                required = true,
                returnTypeInfo = IntType(),
                argumentTypes = new TypeInfo[] { IntType() },
            };
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[]
                {
                    Parameter("__this__", new ClassTypeInfo
                    {
                        type = MemberKind.Class, required = true, classId = "receiver-class",
                    }),
                    Parameter("__root__", new ClassTypeInfo
                    {
                        type = MemberKind.Class, required = true, classId = "root-class",
                    }),
                },
                instructions = new Instruction[]
                {
                    Return(Literal(
                        delegateType,
                        JObject.FromObject(new NeoDelegateValue
                        {
                            action = closureAction,
                        }))),
                },
                typeInfo = delegateType,
            };
            var authoredThis = new Dictionary<string, object?> { ["Count"] = "count-a" };
            var callerThis = new Dictionary<string, object?> { ["Count"] = "count-b" };
            var authoredContext = new NSGetterEvaluator.Context(
                client, authoredThis, new Dictionary<string, object?>());
            object? closure = NSGetterEvaluator.Evaluate(getter, authoredContext);

            object? result = NSGetterEvaluator.InvokeDelegate(
                closure!,
                new object?[] { 5 },
                new NSGetterEvaluator.Context(
                    client,
                    callerThis,
                    new Dictionary<string, object?>()));

            Assert.AreEqual(12L, Convert.ToInt64(result));
        }

        [Test]
        public void DelegateClosurePointer_CapturesOuterArgumentsAndRoundTrips()
        {
            var delegateType = new DelegateTypeInfo
            {
                type = MemberKind.NSDelegate,
                required = true,
                returnTypeInfo = IntType(),
                argumentTypes = new TypeInfo[] { IntType() },
            };
            var closureAction = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[]
                {
                    Parameter("__this__", NullType()),
                    Parameter("__root__", NullType()),
                    Parameter("__lambda_0_arg_0__", IntType()),
                    Parameter("__capture_0_0__", IntType()),
                    Parameter("__capture_0_1__", IntType()),
                },
                instructions = new Instruction[]
                {
                    Return(Add(
                        Add(
                            Variable("__lambda_0_arg_0__"),
                            Variable("__capture_0_0__")),
                        Variable("__capture_0_1__"))),
                },
                typeInfo = IntType(),
            };
            var factory = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[]
                {
                    Parameter("__this__", NullType()),
                    Parameter("__root__", NullType()),
                    Parameter("__arg_0__", IntType()),
                    Parameter("__arg_1__", IntType()),
                },
                instructions = new Instruction[]
                {
                    Return(new DelegateClosurePointer
                    {
                        type = PointerKind.DelegateClosure,
                        typeInfo = delegateType,
                        action = closureAction,
                        captures = new Pointer[]
                        {
                            Variable("__arg_0__"),
                            Variable("__arg_1__"),
                        },
                        code = "(int value) => value + min + max",
                    }),
                },
                typeInfo = delegateType,
            };
            NeoClient client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var context = new NSGetterEvaluator.Context(
                client,
                thisValue: null,
                rootValue: null);

            object? closure = NSGetterEvaluator.Evaluate(
                factory,
                context,
                new object?[] { 3, 7 });
            string persistedJson = JsonConvert.SerializeObject(closure);
            NeoDelegateValue persisted =
                JsonConvert.DeserializeObject<NeoDelegateValue>(persistedJson)!;

            CollectionAssert.AreEqual(new object?[] { 3L, 7L }, persisted.captures);
            object? result = NSGetterEvaluator.InvokeDelegate(
                persisted,
                new object?[] { 5 },
                context);
            Assert.AreEqual(15L, Convert.ToInt64(result));
        }

        [Test]
        public void DelegateMemberDefault_AcceptsRevisionTwelveLambdaParameterIdsAtLoad()
        {
            var argument = new FunctionArgumentTypeInfo
            {
                name = "value",
                type = MemberKind.Int,
                required = true,
            };
            var action = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[]
                {
                    Parameter("__this__", NullType()),
                    Parameter("__root__", NullType()),
                    Parameter("__lambda_0_arg_0__", IntType()),
                },
                instructions = new Instruction[]
                {
                    Return(Variable("__lambda_0_arg_0__")),
                },
                typeInfo = IntType(),
            };
            var member = new DelegateMember
            {
                id = "revision-twelve-delegate-default",
                projectId = ProjectId,
                name = "Transform",
                kind = MemberKind.NSDelegate,
                Requirement = NeoMemberRequirementKind.Required,
                returnTypeInfo = IntType(),
                argumentTypes = new[] { argument },
                defaultValue = new DelegateMemberValueBase
                {
                    value = new NeoDelegateValue { action = action },
                },
                createdAt = "x",
                updatedAt = "x",
            };

            Assert.DoesNotThrow(() => BuildClient(
                new JsonMember[] { member },
                ReceiverClass((member.name, member.id))));
        }

        [Test]
        public void GenericEquals_DispatchesRuntimeOverrideBeforeValueEqualityFallback()
        {
            var otherArgument = new FunctionArgumentTypeInfo
            {
                name = "other",
                type = MemberKind.Class,
                required = true,
                classId = "receiver-class",
            };
            FunctionWithReturnType equalsAction = Action(
                BoolType(),
                new[] { otherArgument },
                Return(Boolean(false)));
            equalsAction.compilerRevision = FunctionWithReturnType.CurrentCompilerRevision;
            NSFunctionMember equals = ScriptFunction(
                "generic-equals",
                "Equals",
                deferred: false,
                BoolType(),
                new[] { otherArgument },
                equalsAction);
            ObjectMemberValue left = ObjectValue("generic-equals-left", "receiver-class");
            ObjectMemberValue right = ObjectValue("generic-equals-right", "receiver-class");
            NeoClient client = BuildClient(
                new JsonMember[] { equals },
                ReceiverClass(("Equals", equals.id)),
                additionalValues: new MemberValue[] { left, right });
            var call = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberKey = "Equals",
                receiver = CallReceiver.Instance(Variable("__this__")),
                args = new Pointer[] { Variable("__root__") },
                missingMemberFallback = "valueEquality",
                callSiteId = "generic-equals-0",
            };
            var body = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[]
                {
                    Parameter("__this__", new ClassTypeInfo
                    {
                        type = MemberKind.Class,
                        required = true,
                        classId = "receiver-class",
                    }),
                    Parameter("__root__", new ClassTypeInfo
                    {
                        type = MemberKind.Class,
                        required = true,
                        classId = "receiver-class",
                    }),
                },
                instructions = new Instruction[] { Return(call) },
                typeInfo = BoolType(),
            };

            object? result = NSGetterEvaluator.Evaluate(
                body,
                new NSGetterEvaluator.Context(client, left.value, right.value));

            Assert.AreEqual(false, result);
        }

        [Test]
        public void GenericEquals_FallsBackForValuesWithoutACustomMember()
        {
            var call = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberKey = "Equals",
                receiver = CallReceiver.Instance(Number(7)),
                args = new Pointer[] { Number(7) },
                missingMemberFallback = "valueEquality",
                callSiteId = "generic-equals-fallback",
            };
            FunctionWithReturnType body = Action(
                BoolType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Return(call));
            body.compilerRevision = FunctionWithReturnType.CurrentCompilerRevision;
            NeoClient client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());

            object? result = NSGetterEvaluator.Evaluate(
                body,
                new NSGetterEvaluator.Context(client, null, null));

            Assert.AreEqual(true, result);
        }

        [Test]
        public void GenericEquals_RejectsACustomMemberThatDoesNotReturnBool()
        {
            var otherArgument = new FunctionArgumentTypeInfo
            {
                name = "other",
                type = MemberKind.Class,
                required = true,
                classId = "receiver-class",
            };
            FunctionWithReturnType equalsAction = Action(
                IntType(),
                new[] { otherArgument },
                Return(Number(1)));
            equalsAction.compilerRevision = FunctionWithReturnType.CurrentCompilerRevision;
            NSFunctionMember equals = ScriptFunction(
                "invalid-generic-equals",
                "Equals",
                deferred: false,
                IntType(),
                new[] { otherArgument },
                equalsAction);
            ObjectMemberValue receiver = ObjectValue(
                "invalid-generic-equals-receiver",
                "receiver-class");
            NeoClient client = BuildClient(
                new JsonMember[] { equals },
                ReceiverClass(("Equals", equals.id)),
                additionalValues: new MemberValue[] { receiver });
            var call = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberKey = "Equals",
                receiver = CallReceiver.Instance(Number(1)),
                args = new Pointer[] { Number(1) },
                missingMemberFallback = "valueEquality",
                callSiteId = "generic-equals-invalid",
            };

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.ValidateValueEqualitySignature(
                    call,
                    equals.id,
                    new NSGetterEvaluator.Context(client, receiver.value, null)))!;
            StringAssert.Contains("must return bool", error.Message);
        }

        [Test]
        public void DelegateMemberTarget_InvokesBoundNSFunctionReceiver()
        {
            FunctionArgumentTypeInfo amount = Argument("amount", MemberKind.Int);
            FunctionWithReturnType action = Action(
                IntType(),
                new[] { amount },
                Return(Add(Key(Variable("__this__"), "Count"), Variable("__arg_0__"))));
            var function = ScriptFunction(
                "delegate-target-function",
                "Compute",
                deferred: false,
                IntType(),
                new[] { amount },
                action);
            var count = new IntMember
            {
                id = "delegate-target-count",
                projectId = ProjectId,
                name = "Count",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = "x",
                updatedAt = "x",
            };
            ObjectMemberValue receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Count"] = "delegate-target-count-value";
            NeoClient client = BuildClient(
                new JsonMember[] { function, count },
                ReceiverClass(("Count", count.id), ("Compute", function.id)),
                additionalValues: new MemberValue[]
                {
                    receiver,
                    new NumberMemberValue
                    {
                        id = "delegate-target-count-value",
                        value = 9,
                        createdAt = "x",
                        updatedAt = "x",
                    },
                });
            var ctx = new NSGetterEvaluator.Context(
                client,
                thisValue: null,
                rootValue: new Dictionary<string, object?>());

            object? result = NSGetterEvaluator.InvokeDelegate(
                new NeoDelegateValue
                {
                    memberId = function.id,
                    valueId = "receiver-value",
                },
                new object?[] { 4 },
                ctx);

            Assert.AreEqual(13L, Convert.ToInt64(result));
        }

        [Test]
        public void DelegateMemberTarget_ReportsRecursiveTargetChain()
        {
            DelegateMember first = DelegateMemberTarget(
                "delegate-a", "First", "delegate-b");
            DelegateMember second = DelegateMemberTarget(
                "delegate-b", "Second", "delegate-a");
            NeoClient client = BuildClient(
                new JsonMember[] { first, second },
                ReceiverClass());
            var ctx = new NSGetterEvaluator.Context(
                client,
                thisValue: null,
                rootValue: new Dictionary<string, object?>());

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.InvokeDelegate(
                    new NeoDelegateValue
                    {
                        memberId = first.id,
                        valueId = null,
                    },
                    Array.Empty<object?>(),
                    ctx))!;

            StringAssert.Contains("First[default] -> Second[default] -> First[default]", error.Message);
        }

        [Test]
        public void MemberDto_UsesOrdinal23AndGeneralFunctionCallIr()
        {
            const string json = @"{
                'id':'fn','projectId':'project-function','name':'Compute','kind':23,
                'code':'return RequiredLevel;','returnTypeInfo':{'type':2,'required':true},
                'argumentTypes':[{'name':'RequiredLevel','type':2,'required':true}],
                'createdAt':'x','updatedAt':'x',
                'action':{
                    'parameters':[
                        {'id':'__this__','typeInfo':{'type':7,'required':true,'classId':'receiver-class'},'pointer':{'type':'variable','variableId':'__this__'}},
                        {'id':'__root__','typeInfo':{'type':7,'required':true,'classId':'root-class'},'pointer':{'type':'variable','variableId':'__root__'}},
                        {'id':'__arg_0__','typeInfo':{'type':2,'required':true},'pointer':{'type':'variable','variableId':'__arg_0__'}}
                    ],
                    'instructions':[{'type':'return','pointer':{'type':'callFunction','memberId':'other','receiver':{'kind':'instance','pointer':{'type':'variable','variableId':'__this__'}},'args':[],'callSiteId':'call-0'}}],
                    'typeInfo':{'type':2,'required':true}
                }
            }";

            JsonMember member = JsonConvert.DeserializeObject<JsonMember>(json)!;

            var function = (NSFunctionMember)member;
            Assert.AreEqual((MemberKind)23, function.kind);
            Assert.AreEqual("RequiredLevel", function.argumentTypes[0].name);
            var call = (CallFunctionPointer)((ReturnInstruction)function.action.instructions[0]).pointer!;
            Assert.AreEqual("call-0", call.callSiteId);
            StringAssert.Contains("\"kind\":23", JsonConvert.SerializeObject(member));
        }

        [Test]
        public void Json_LoopInstructionsRejectMalformedNestedWireShapes()
        {
            JObject validFor = ValidForInstructionJson();
            Assert.IsInstanceOf<ForInstruction>(
                JsonConvert.DeserializeObject<Instruction>(validFor.ToString()));

            JObject explicitNullFor = (JObject)validFor.DeepClone();
            explicitNullFor["iterator"]!["target"]!["writability"] =
                JValue.CreateNull();
            var parsedExplicitNullFor = (ForInstruction)
                JsonConvert.DeserializeObject<Instruction>(
                    explicitNullFor.ToString())!;
            Assert.IsNull(((AssignInstruction)parsedExplicitNullFor.iterator).target.writability);

            JObject malformed = (JObject)validFor.DeepClone();
            malformed["initializer"]!["id"] = "";
            AssertInstructionRejected(malformed);

            malformed = (JObject)validFor.DeepClone();
            ((JObject)malformed["initializer"]!).Remove("pointer");
            AssertInstructionRejected(malformed);

            malformed = (JObject)validFor.DeepClone();
            ((JObject)malformed["condition"]!).Remove("condition");
            AssertInstructionRejected(malformed);

            malformed = (JObject)validFor.DeepClone();
            malformed["iterator"]!["type"] = InstructionKind.FunctionCall;
            AssertInstructionRejected(malformed);

            malformed = (JObject)validFor.DeepClone();
            ((JObject)malformed["iterator"]!).Remove("target");
            AssertInstructionRejected(malformed);

            JObject validForEach = ValidForEachInstructionJson();
            Assert.IsInstanceOf<ForEachInstruction>(
                JsonConvert.DeserializeObject<Instruction>(validForEach.ToString()));

            JObject explicitNullForEach = (JObject)validForEach.DeepClone();
            explicitNullForEach["binding"]!["writability"] =
                JValue.CreateNull();
            var parsedExplicitNullForEach = (ForEachInstruction)
                JsonConvert.DeserializeObject<Instruction>(
                    explicitNullForEach.ToString())!;
            Assert.IsNull(parsedExplicitNullForEach.binding.writability);

            malformed = (JObject)validForEach.DeepClone();
            malformed["binding"]!["id"] = "";
            AssertInstructionRejected(malformed);

            malformed = (JObject)validForEach.DeepClone();
            malformed["binding"]!["readonly"] = false;
            AssertInstructionRejected(malformed);

            malformed = (JObject)validForEach.DeepClone();
            malformed["collectionTypeInfo"]!["required"] = false;
            AssertInstructionRejected(malformed);

            malformed = (JObject)validForEach.DeepClone();
            malformed["collectionTypeInfo"]!["type"] = (int)MemberKind.Int;
            AssertInstructionRejected(malformed);

            malformed = (JObject)validForEach.DeepClone();
            ((JObject)malformed["collectionTypeInfo"]!).Remove("entryTypeInfo");
            AssertInstructionRejected(malformed);

            malformed = (JObject)validForEach.DeepClone();
            malformed["instructions"] = new JObject();
            AssertInstructionRejected(malformed);
        }

        [Test]
        public void ExecutionResult_ThenPreservesAnExistingFailure()
        {
            var error = new NSGetterRuntimeError("original");
            NeoScriptExecutionResult failed =
                NeoScriptExecutionResult.Failed(error);
            int continuationCalls = 0;

            NeoScriptExecutionResult chained = failed.Then(_ =>
            {
                continuationCalls++;
                return NeoScriptExecutionResult.Completed(
                    returned: false,
                    returnValue: null);
            });

            Assert.AreEqual(failed, chained);
            Assert.AreSame(error, chained.Failure);
            Assert.AreEqual(0, continuationCalls);
        }

        [Test]
        public void Json_TryInstructionRejectsMalformedNestedWireShapes()
        {
            JObject valid = ValidTryInstructionJson();
            Instruction parsed = JsonConvert.DeserializeObject<Instruction>(
                valid.ToString())!;
            Assert.IsInstanceOf<TryInstruction>(parsed);
            Assert.IsInstanceOf<TryInstruction>(
                JsonConvert.DeserializeObject<Instruction>(
                    JsonConvert.SerializeObject(parsed)));

            JObject recursive = (JObject)valid.DeepClone();
            JObject filter = (JObject)recursive["catches"]![0]!["filter"]!;
            JToken condition = filter["condition"]!.DeepClone();
            filter["connective"] = new JObject
            {
                ["type"] = LogicalOpKind.And,
                ["to"] = new JObject
                {
                    ["condition"] = condition.DeepClone(),
                    ["connective"] = new JObject
                    {
                        ["type"] = LogicalOpKind.Or,
                        ["to"] = new JObject
                        {
                            ["condition"] = condition.DeepClone()
                        }
                    }
                }
            };
            Assert.IsInstanceOf<TryInstruction>(
                JsonConvert.DeserializeObject<Instruction>(
                    recursive.ToString()));

            JObject malformed = (JObject)valid.DeepClone();
            malformed["instructions"] = new JObject();
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["instructions"]![0]!["type"] = "unknownInstruction";
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["catches"]![0]!["filter"]!["condition"]!["type"] =
                "unknownComparison";
            AssertInstructionRejected(malformed);

            malformed = (JObject)recursive.DeepClone();
            malformed["catches"]![0]!["filter"]!["connective"]!["type"] =
                "unknownConnective";
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["catches"] = new JArray();
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["catches"]![0]!["binding"]!["readonly"] = false;
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["catches"]![0]!["binding"]!["typeInfo"]!["type"] =
                (int)MemberKind.Int;
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["catches"]![1]!["binding"]!["id"] = "message";
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["catches"]![0]!["filter"] = null;
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["catches"]![0]!["filter"] = new JObject();
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["catches"]![0]!["instructions"] = new JObject();
            AssertInstructionRejected(malformed);
        }

        [Test]
        public void Json_SwitchInstructionRejectsMalformedNestedWireShapes()
        {
            JObject valid = ValidSwitchInstructionJson();
            Instruction parsed = JsonConvert.DeserializeObject<Instruction>(
                valid.ToString())!;
            Assert.IsInstanceOf<SwitchInstruction>(parsed);
            Assert.IsInstanceOf<SwitchInstruction>(
                JsonConvert.DeserializeObject<Instruction>(
                    JsonConvert.SerializeObject(parsed)));

            JObject malformed = (JObject)valid.DeepClone();
            ((JObject)malformed).Remove("selector");
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["selectorTypeInfo"]!["type"] = (int)MemberKind.Float;
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["sections"] = new JObject();
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["sections"]![0]!["labels"] = new JArray();
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["sections"]![0]!["labels"]![0]!["typeInfo"]!["required"] = false;
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            ((JArray)malformed["sections"]![0]!["labels"]!).Add(
                malformed["sections"]![0]!["labels"]![0]!.DeepClone());
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["defaultInstructions"] = new JObject();
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["sections"]![0]!["labels"]![0]!["value"] =
                9007199254740992L;
            AssertInstructionRejected(malformed);

            malformed = (JObject)valid.DeepClone();
            malformed["selectorTypeInfo"]!["required"] = true;
            malformed["sections"]![0]!["labels"]![0] = JObject.Parse(@"{
                'typeInfo':{'type':0,'required':true},
                'value':null
            }");
            AssertInstructionRejected(malformed);

            AssertInstructionRejected(JObject.Parse("{'type':'switcheroo'}"));
        }

        [Test]
        public void Invoke_BindsTypedArgumentsAndReturnsValue()
        {
            FunctionArgumentTypeInfo argument = Argument("RequiredLevel", MemberKind.Int);
            NSFunctionMember function = ScriptFunction(
                "fn-identity",
                "Identity",
                deferred: false,
                IntType(),
                new[] { argument },
                Action(
                    IntType(),
                    new[] { argument },
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = Variable("__arg_0__"),
                    }));
            NeoClient client = BuildClient(
                new[] { function },
                ReceiverClass(("Identity", function.id)));
            var node = new NeoMemberNSFunction(client, function, null);

            object? result = node.Invoke("receiver-value", new object?[] { 9 });

            Assert.AreEqual(9, result);
            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(
                () => node.Invoke("receiver-value", Array.Empty<object?>()))!;
            StringAssert.Contains("expects 1 arguments", error.Message);
            StringAssert.Contains("stale/corrupt", error.Message);

            error = Assert.Catch<NSGetterRuntimeError>(
                () => node.Invoke("receiver-value", new object?[] { "nine" }))!;
            StringAssert.Contains("argument 0 'RequiredLevel'", error.Message);
            StringAssert.Contains("declared Int", error.Message);
            StringAssert.Contains("stale/corrupt", error.Message);
        }

        [Test]
        public void Invoke_PassesNonFiniteFloatsAndRejectsNonFiniteInts()
        {
            FunctionArgumentTypeInfo floatArgument = Argument(
                "FloatValue",
                MemberKind.Float);
            NSFunctionMember floatArgumentFunction = ScriptFunction(
                "fn-finite-float-argument",
                "FiniteFloatArgument",
                deferred: false,
                IntType(),
                new[] { floatArgument },
                Action(
                    IntType(),
                    new[] { floatArgument },
                    Return(Number(1))));
            FunctionArgumentTypeInfo intArgument = Argument(
                "IntValue",
                MemberKind.Int);
            NSFunctionMember intArgumentFunction = ScriptFunction(
                "fn-finite-int-argument",
                "FiniteIntArgument",
                deferred: false,
                IntType(),
                new[] { intArgument },
                Action(
                    IntType(),
                    new[] { intArgument },
                    Return(Number(1))));

            double[] nonFinite =
            {
                double.NaN,
                double.PositiveInfinity,
                double.NegativeInfinity,
            };
            var functions = new List<JsonMember>
            {
                floatArgumentFunction,
                intArgumentFunction,
            };
            var members = new List<(string key, string memberId)>
            {
                (floatArgumentFunction.name, floatArgumentFunction.id),
                (intArgumentFunction.name, intArgumentFunction.id),
            };
            var floatReturns = new List<NSFunctionMember>();
            var intReturns = new List<NSFunctionMember>();
            for (int i = 0; i < nonFinite.Length; i++)
            {
                NSFunctionMember floatReturn = ScriptFunction(
                    $"fn-non-finite-float-return-{i}",
                    $"NonFiniteFloatReturn{i}",
                    deferred: false,
                    FloatType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Action(
                        FloatType(),
                        Array.Empty<FunctionArgumentTypeInfo>(),
                        Return(Floating(nonFinite[i], FloatType()))));
                NSFunctionMember intReturn = ScriptFunction(
                    $"fn-non-finite-int-return-{i}",
                    $"NonFiniteIntReturn{i}",
                    deferred: false,
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Action(
                        IntType(),
                        Array.Empty<FunctionArgumentTypeInfo>(),
                        Return(Floating(nonFinite[i], IntType()))));
                functions.Add(floatReturn);
                functions.Add(intReturn);
                members.Add((floatReturn.name, floatReturn.id));
                members.Add((intReturn.name, intReturn.id));
                floatReturns.Add(floatReturn);
                intReturns.Add(intReturn);
            }
            NeoClient client = BuildClient(
                functions.ToArray(),
                ReceiverClass(members.ToArray()));

            // P127 §12.1: a float holds NaN and both infinities.
            foreach (double value in nonFinite)
            {
                Assert.AreEqual(1, Convert.ToInt32(new NeoMemberNSFunction(
                    client,
                    floatArgumentFunction,
                    null).Invoke(
                        "receiver-value",
                        new object?[] { value })));
                Assert.Catch<NSGetterRuntimeError>(() =>
                    new NeoMemberNSFunction(
                        client,
                        intArgumentFunction,
                        null).Invoke(
                            "receiver-value",
                            new object?[] { value }));
            }
            for (int i = 0; i < floatReturns.Count; i++)
            {
                Assert.AreEqual(nonFinite[i], Convert.ToDouble(new NeoMemberNSFunction(client, floatReturns[i], null).Invoke(
                    "receiver-value",
                    Array.Empty<object?>())));
            }
            foreach (NSFunctionMember function in intReturns)
            {
                Assert.Catch<NSGetterRuntimeError>(() =>
                    new NeoMemberNSFunction(client, function, null).Invoke(
                        "receiver-value",
                        Array.Empty<object?>()));
            }
        }

        // P127 §12.1: a declaration default stores float.NaN, the infinities
        // and -0 as their symbols, and reads them as floats. The compose
        // stored-floats-evaluate.test.ts "reads float symbols in a
        // declaration default".
        [Test]
        public void DeclarationDefaultsReadStoredFloatSymbols()
        {
            JsonMember Declared(string json) => JsonConvert.DeserializeObject<JsonMember>(json.Replace('\'', '"'))!;
            JsonMember ratio = Declared($"{{'id':'ratio','projectId':'{ProjectId}','name':'ratio','kind':4,'requirement':1,'defaultValue':{{'value':'-Infinity'}},'createdAt':'x','updatedAt':'x'}}");
            JsonMember zero = Declared($"{{'id':'zero','projectId':'{ProjectId}','name':'zero','kind':4,'requirement':1,'defaultValue':{{'value':'-0'}},'createdAt':'x','updatedAt':'x'}}");
            JsonMember pos = Declared($"{{'id':'pos','projectId':'{ProjectId}','name':'pos','kind':14,'requirement':1,'defaultValue':{{'value':{{'x':'NaN','y':'Infinity'}}}},'createdAt':'x','updatedAt':'x'}}");
            NSFunctionMember Read(string id, Pointer pointer) => ScriptFunction(
                id, id, deferred: false, FloatType(), Array.Empty<FunctionArgumentTypeInfo>(),
                Action(FloatType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(pointer)));
            NSFunctionMember ratioPlusOne = Read("ratio-plus-one", Add(Key(Variable("__this__"), "ratio"), Floating(1, FloatType())));
            NSFunctionMember posX = Read("pos-x", Key(Key(Variable("__this__"), "pos"), "x"));
            NSFunctionMember posYPlusOne = Read("pos-y-plus-one", Add(Key(Key(Variable("__this__"), "pos"), "y"), Floating(1, FloatType())));
            NSFunctionMember zeroRead = Read("zero-read", Key(Variable("__this__"), "zero"));
            // Each field row is materialized from its declaration default.
            MemberValue FromDefault(JsonMember member) =>
                MemberValueFactory.CreateFromDefault(member, $"{member.id}-value", default, default)!;
            ObjectMemberValue receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["ratio"] = "ratio-value";
            receiver.value["zero"] = "zero-value";
            receiver.value["pos"] = "pos-value";
            using NeoClient client = BuildClient(
                new[] { ratio, zero, pos, ratioPlusOne, posX, posYPlusOne, zeroRead },
                ReceiverClass(("ratio", ratio.id), ("zero", zero.id), ("pos", pos.id)),
                additionalValues: new[] { receiver, FromDefault(ratio), FromDefault(zero), FromDefault(pos) });
            double Invoke(NSFunctionMember function) =>
                Convert.ToDouble(new NeoMemberNSFunction(client, function, null).Invoke("receiver-value", Array.Empty<object?>()));

            Assert.That(Invoke(ratioPlusOne), Is.EqualTo(double.NegativeInfinity));
            Assert.That(Invoke(posX), Is.NaN);
            Assert.That(Invoke(posYPlusOne), Is.EqualTo(double.PositiveInfinity));
            Assert.That(1 / Invoke(zeroRead), Is.EqualTo(double.NegativeInfinity));
        }

        [Test]
        public void Invoke_NormalizesEnumOptionsToEvaluatorWireShape()
        {
            const string enumId = "enum-required-level";
            var returnType = new EnumTypeInfo
            {
                type = MemberKind.Enum,
                required = true,
                enumId = enumId,
            };
            FunctionArgumentTypeInfo argument = Argument(
                "RequiredLevel",
                MemberKind.Enum);
            argument.enumId = enumId;
            NSFunctionMember function = ScriptFunction(
                "fn-enum-identity",
                "EnumIdentity",
                deferred: false,
                returnType,
                new[] { argument },
                Action(
                    returnType,
                    new[] { argument },
                    Return(Variable("__arg_0__"))));
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("EnumIdentity", function.id)));
            var node = new NeoMemberNSFunction(client, function, null);

            object? result = node.Invoke(
                "receiver-value",
                new object?[] { NeoTestEnumOptions.FromOptionId("level-3") });

            Assert.IsInstanceOf<object?[]>(result);
            CollectionAssert.AreEqual(new[] { "level-3" }, (object?[])result!);
        }

        [Test]
        public void Normalize_EnumOptionsCopyACallersStringArray()
        {
            using NeoClient client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            EnumTypeInfo type = EnumType("enum-direction");
            string[] typed = { "option-east" };
            var normalized = (object?[])NeoScriptValueMarshaller.Normalize(
                client, NeoValueOwnership.Session, typed, type, ctx, "direction")!;
            typed[0] = "option-west";
            Assert.AreNotSame(typed, normalized);
            CollectionAssert.AreEqual(new object?[] { "option-east" }, normalized);

            object?[] runtime = { "option-east" };
            Assert.AreSame(runtime, NeoScriptValueMarshaller.Normalize(
                client, NeoValueOwnership.Session, runtime, type, ctx, "direction"));
        }

        [Test]
        public void ResolvedSites_AreDroppedWithTheSchemaAndMatchOnlyTheirType()
        {
            using NeoClient client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var site = new object();
            var resolved = new List<string>();
            NeoGeneratedTypesSupport.CacheResolvedSite(client, site, resolved);
            Assert.IsTrue(NeoGeneratedTypesSupport.TryGetResolvedSite(client, site, out List<string> hit));
            Assert.AreSame(resolved, hit);
            Assert.IsFalse(NeoGeneratedTypesSupport.TryGetResolvedSite(client, site, out Dictionary<string, string> _));

            client.InvalidateSchemaResolutionCaches();
            Assert.IsFalse(NeoGeneratedTypesSupport.TryGetResolvedSite(client, site, out List<string> _));
        }

        [Test]
        public void Invoke_NormalizesDialogueReferenceArgumentsToExactWireShapes()
        {
            var dialogueType = new PrimitiveTypeInfo
            {
                type = MemberKind.DialogueLookup,
                required = true,
            };
            FunctionArgumentTypeInfo dialogueArgument = Argument(
                "Dialogue",
                MemberKind.DialogueLookup);
            NSFunctionMember singleFunction = ScriptFunction(
                "fn-dialogue-identity",
                "DialogueIdentity",
                deferred: false,
                dialogueType,
                new[] { dialogueArgument },
                Action(
                    dialogueType,
                    new[] { dialogueArgument },
                    Return(Variable("__arg_0__"))));

            var stringType = new PrimitiveTypeInfo
            {
                type = MemberKind.String,
                required = true,
            };
            var dialogueListType = new CollectionTypeInfo
            {
                type = MemberKind.List,
                required = true,
                entryTypeInfo = stringType,
            };
            FunctionArgumentTypeInfo dialogueListArgument = Argument(
                "Dialogues",
                MemberKind.List);
            dialogueListArgument.entryTypeInfo = stringType;
            NSFunctionMember listFunction = ScriptFunction(
                "fn-dialogue-list-identity",
                "DialogueListIdentity",
                deferred: false,
                dialogueListType,
                new[] { dialogueListArgument },
                Action(
                    dialogueListType,
                    new[] { dialogueListArgument },
                    Return(Variable("__arg_0__"))));

            NeoClient client = BuildClient(
                new JsonMember[] { singleFunction, listFunction },
                ReceiverClass(
                    ("DialogueIdentity", singleFunction.id),
                    ("DialogueListIdentity", listFunction.id)));

            object? singleResult = new NeoMemberNSFunction(
                client,
                singleFunction,
                null).Invoke(
                    "receiver-value",
                    new object?[] { new NeoDialogueReference("dialogue-1") });
            CollectionAssert.AreEqual(
                new[] { "dialogue-1" },
                (object?[])singleResult!);

            object? listResult = new NeoMemberNSFunction(
                client,
                listFunction,
                null).Invoke(
                    "receiver-value",
                    new object?[]
                    {
                        new[]
                        {
                            new NeoDialogueReference("dialogue-1"),
                            new NeoDialogueReference("dialogue-2"),
                        },
                    });
            CollectionAssert.AreEqual(
                new[] { "dialogue-1", "dialogue-2" },
                (object?[])listResult!);

            Assert.Catch<NSGetterRuntimeError>(() =>
                new NeoMemberNSFunction(client, singleFunction, null).Invoke(
                    "receiver-value",
                    new object?[] { "dialogue-1" }));
            Assert.Catch<NSGetterRuntimeError>(() =>
                new NeoMemberNSFunction(client, singleFunction, null).Invoke(
                    "receiver-value",
                    new object?[]
                    {
                        new[]
                        {
                            new NeoDialogueReference("dialogue-1"),
                            new NeoDialogueReference("dialogue-2"),
                        },
                    }));

            FunctionMember deserialized =
                JsonConvert.DeserializeObject<FunctionMember>(
                    "{'kind':13,'returnTypeInfo':{'type':18,'required':true}}")!;
            Assert.AreEqual(
                MemberKind.DialogueLookup,
                deserialized.returnTypeInfo.type);
        }

        [Test]
        public void Invoke_SetSelectionsRoundTripAsFlatIds(
            [Values(false, true)] bool dialogue,
            [Values(false, true)] bool wrappers,
            [Values(false, true)] bool empty)
        {
            TypeInfo entryType = dialogue
                ? new PrimitiveTypeInfo { type = MemberKind.DialogueLookup, required = true }
                : new EnumTypeInfo { type = MemberKind.Enum, required = true, enumId = "levels" };
            var setType = new LookupTypeInfo
            {
                type = MemberKind.Lookup,
                required = true,
                entryTypeInfo = entryType,
            };
            FunctionArgumentTypeInfo argument = Argument("Selections", MemberKind.Lookup);
            argument.entryTypeInfo = entryType;
            NSFunctionMember function = ScriptFunction(
                "fn-set-identity", "SetIdentity", false, setType, new[] { argument },
                Action(setType, new[] { argument }, Return(Variable("__arg_0__"))));
            using NeoClient client = BuildClient(
                new JsonMember[] { function }, ReceiverClass((function.name, function.id)));
            string[] ids = empty ? Array.Empty<string>() : new[] { "selection-1", "selection-2" };
            object input = ids;
            if (wrappers)
            {
                var selections = new object[ids.Length];
                for (int i = 0; i < ids.Length; i++)
                    selections[i] = dialogue
                        ? (object)new NeoDialogueReference(ids[i])
                        : NeoTestEnumOptions.FromOptionId(ids[i]);
                input = selections;
            }

            var node = new NeoMemberNSFunction(client, function, null);
            object? result = node.Invoke("receiver-value", new object?[] { input });

            Assert.IsInstanceOf<object?[]>(result);
            CollectionAssert.AreEqual(ids, (object?[])result!);
            CollectionAssert.AreEqual(ids,
                (object?[])node.Invoke("receiver-value", new[] { result })!);
        }

        [Test]
        public void Invoke_RowBackedSetSelectionsKeepCollectionIdentity(
            [Values(false, true)] bool dialogue)
        {
            TypeInfo entryType = dialogue
                ? new PrimitiveTypeInfo { type = MemberKind.DialogueLookup, required = true }
                : new EnumTypeInfo { type = MemberKind.Enum, required = true, enumId = "levels" };
            var setType = new LookupTypeInfo
            {
                type = MemberKind.Lookup,
                required = true,
                entryTypeInfo = entryType,
            };
            FunctionArgumentTypeInfo argument = Argument("Selections", MemberKind.Lookup);
            argument.entryTypeInfo = entryType;
            NSFunctionMember function = ScriptFunction(
                "fn-set-identity", "SetIdentity", false, setType, new[] { argument },
                Action(setType, new[] { argument }, Return(Variable("__arg_0__"))));
            function.Modifier = NeoMemberModifierKind.Static;
            var row = new ArrayMemberValue
            {
                id = "selections",
                value = new[] { "selection-1", "selection-2" },
            };
            using NeoClient client = BuildClient(
                new JsonMember[] { function }, ReceiverClass((function.name, function.id)),
                additionalValues: new MemberValue[]
                {
                    row,
                    new NumberMemberValue { id = "selection-1", value = 42 },
                });
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            object selections = NSGetterEvaluator.UnwrapRow(row, ctx, NeoValueOwnership.Asset)!;

            Assert.AreSame(selections,
                NeoNSFunctionRuntime.InvokeImmediate(client, function.id, null, new[] { selections }, ctx));
        }

        [Test]
        public void Invoke_LocalSelectionSetDeduplicatesAddAndRemovesById(
            [Values(false, true)] bool dialogue,
            [Values(false, true)] bool remove)
        {
            TypeInfo entryType = dialogue
                ? new PrimitiveTypeInfo { type = MemberKind.DialogueLookup, required = true }
                : new EnumTypeInfo { type = MemberKind.Enum, required = true, enumId = "levels" };
            var setType = new LookupTypeInfo
            {
                type = MemberKind.Lookup,
                required = true,
                entryTypeInfo = entryType,
            };
            FunctionArgumentTypeInfo selections = Argument("Selections", MemberKind.Lookup);
            selections.entryTypeInfo = entryType;
            FunctionArgumentTypeInfo selected = Argument("Selected", entryType.type);
            if (!dialogue)
                selected.enumId = "levels";
            var arguments = new[] { selections, selected };
            CollectionCallInstruction Mutate(string mutation) => new()
            {
                type = InstructionKind.CollectionCall,
                target = new WriteTarget
                {
                    pointer = Variable("__arg_0__"),
                    typeInfo = setType,
                    writability = WritabilityKind.Local,
                },
                mutation = mutation,
                args = new[] { Variable("__arg_1__") },
            };
            var instructions = new List<Instruction>
            {
                Mutate(CollectionMutationKind.Add),
                Mutate(CollectionMutationKind.Add),
            };
            if (remove)
                instructions.Add(Mutate(CollectionMutationKind.Remove));
            instructions.Add(Return(Variable("__arg_0__")));
            NSFunctionMember function = ScriptFunction(
                "fn-local-set", "LocalSet", false, setType, arguments,
                Action(setType, arguments, instructions.ToArray()));
            using NeoClient client = BuildClient(
                new JsonMember[] { function }, ReceiverClass((function.name, function.id)));
            object selection = dialogue
                ? (object)new NeoDialogueReference("selected-id")
                : NeoTestEnumOptions.FromOptionId("selected-id");

            object? result = new NeoMemberNSFunction(client, function, null).Invoke(
                "receiver-value", new object?[] { new[] { "keep-id" }, selection });

            CollectionAssert.AreEqual(
                remove ? new[] { "keep-id" } : new[] { "keep-id", "selected-id" },
                (object?[])result!);
        }

        [Test]
        public void Invoke_NestedLocalSetsCrossHostBoundariesAsArrays()
        {
            var setType = new LookupTypeInfo { type = MemberKind.Lookup, required = true, entryTypeInfo = IntType() };
            var nestedType = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = setType };
            var argument = Argument("sets", MemberKind.List);
            argument.entryTypeInfo = setType;
            var native = NativeFunction("accept-sets", "AcceptSets", false);
            native.argumentTypes = new[] { argument };
            var call = Call(native.id, "accept-nested");
            call.args = new[] { Variable("__arg_0__") };
            var function = ScriptFunction("nested-sets", "NestedSets", false, nestedType, new[] { argument },
                Action(nestedType, new[] { argument },
                    VariableDeclaration("accepted", call, IntType()), Return(Variable("__arg_0__"))));
            using var client = BuildClient(new JsonMember[] { native, function },
                ReceiverClass((native.name, native.id), (function.name, function.id)));
            object? received = null;
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                [native.id] = (_, _, args, _) =>
                {
                    received = args[0];
                    return 0;
                },
            });
            object? result = new NeoMemberNSFunction(client, function, null).Invoke("receiver-value",
                new object?[] { new object?[] { new object?[] { 1, 2, 2 } } });
            foreach (object? boundary in new[] { received, result })
            {
                Assert.IsInstanceOf<object?[]>(boundary);
                object? nested = ((object?[])boundary!)[0];
                Assert.IsInstanceOf<object?[]>(nested);
                CollectionAssert.AreEqual(new object?[] { 1, 2 }, (object?[])nested!);
            }
        }

        private System.Func<int, (NeoClient client, System.Action run)> SetOperations(string mode)
        {
            bool reference = mode.Contains("reference");
            bool bounded = mode.StartsWith("lookup-");
            TypeInfo entryType = reference
                ? new ClassTypeInfo { type = MemberKind.Class, required = true, classId = "receiver-class" }
                : IntType();
            var setType = new LookupTypeInfo { type = MemberKind.Lookup, required = true, entryTypeInfo = entryType };
            if (bounded)
            {
                setType.collectionMemberId = "bench-choices";
                setType.collectionValueId = "bench-pool";
            }
            var setArgument = Argument("set", MemberKind.Lookup);
            setArgument.entryTypeInfo = entryType;
            var itemArgument = Argument("item", entryType.type);
            if (reference)
                itemArgument.classId = "receiver-class";
            var helperArguments = new[] { setArgument, itemArgument };
            CollectionCallInstruction Mutation(string id, string mutation, Pointer item) => new()
            {
                type = InstructionKind.CollectionCall,
                mutation = mutation,
                reference = reference,
                target = new WriteTarget { pointer = Variable(id), typeInfo = setType, writability = bounded ? WritabilityKind.Save : WritabilityKind.Local },
                args = new[] { item },
            };
            NSFunctionMember helper = ScriptFunction("bench-set-add", "AddToSet", false, IntType(), helperArguments,
                Action(IntType(), helperArguments, Mutation("__arg_0__", CollectionMutationKind.Add, Variable("__arg_1__")), Return(Number(0))));
            Pointer item = reference
                ? new KeyOfPointer { type = PointerKind.KeyOf, keyOf = new KeyOf { pointer = Reference("bench-pool"), key = Variable("i") } }
                : Variable("i");
            var addCall = Call(helper.id, "bench-add");
            addCall.args = new[] { Variable("set"), item };
            Pointer Count() => new FunctionPointer
            {
                type = PointerKind.Function,
                function = new CountFunction
                {
                    type = FunctionKind.Count,
                    info = new FunctionCollectionOptionalBoolInfo { collectionPointer = Variable("set") }
                }
            };
            Pointer Contains() => new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ContainsFunction
                {
                    type = FunctionKind.Contains,
                    info = new FunctionCollectionContainsInfo { collectionPointer = Variable("set"), valuePointer = item, reference = reference }
                }
            };
            ForInstruction Loop(params Instruction[] instructions) => new()
            {
                type = InstructionKind.For,
                initializer = LocalVariable("i", Number(0), IntType()),
                condition = Compare(OperatorKind.LessThan, Variable("i"), Variable("__arg_0__")),
                iterator = AssignLocal("i", Add(Variable("i"), Number(1)), IntType()),
                instructions = instructions,
            };
            var countArgument = Argument("count", MemberKind.Int);
            NSFunctionMember function = ScriptFunction("bench-set", "BuildSet", false, IntType(), new[] { countArgument },
                Action(IntType(), new[] { countArgument },
                    VariableDeclaration("set", bounded ? Key(Variable("__this__"), "Selected") : new FunctionPointer
                    {
                        type = PointerKind.Function,
                        function = new CollectionQueryFunction
                        {
                            type = FunctionKind.CollectionQuery,
                            info = new FunctionCollectionQueryInfo { op = "ToSet", collectionPointer = List(), reference = reference }
                        }
                    }, setType),
                    Loop(mode == "value" || bounded ? Mutation("set", CollectionMutationKind.Add, item) : new FunctionCallInstruction { type = InstructionKind.FunctionCall, call = addCall },
                        If(Compare(OperatorKind.EqualTo, Contains(), Boolean(false)), Return(Number(-1))),
                        If(Compare(OperatorKind.DoesNotEqual, Count(), Add(Variable("i"), Number(1))), Return(Number(-2)))),
                    Loop(Mutation("set", CollectionMutationKind.Remove, item),
                        If(Compare(OperatorKind.EqualTo, Contains(), Boolean(true)), Return(Number(-3)))),
                    Return(Count())));
            (NeoClient client, System.Action run) Prepare(int count)
            {
                var rows = new List<MemberValue>();
                if (reference || bounded)
                {
                    var ids = new string[count];
                    for (int i = 0; i < count; i++)
                    {
                        ids[i] = "bench-item-" + i;
                        rows.Add(reference ? ObjectValue(ids[i], "receiver-class") : new NumberMemberValue { id = ids[i], value = i });
                    }
                    rows.Add(new ArrayMemberValue { id = "bench-pool", value = ids });
                }
                var members = new List<JsonMember> { helper, function };
                var receiverClass = ReceiverClass((helper.name, helper.id), (function.name, function.id));
                ObjectMemberValue? receiver = null;
                if (bounded)
                {
                    JsonMember entry = reference ? new ClassMember { id = "bench-entry", kind = MemberKind.Class, DeclaredClassId = "receiver-class" }
                        : new IntMember { id = "bench-entry", kind = MemberKind.Int };
                    members.Add(entry);
                    members.Add(new ListMember { id = "bench-choices", kind = MemberKind.List, entryMemberId = entry.id, valueId = "bench-pool" });
                    members.Add(new LookupMember
                    {
                        id = "bench-selected",
                        name = "Selected",
                        kind = MemberKind.Lookup,
                        collectionMemberId = "bench-choices",
                        collectionValueId = "bench-pool",
                        Storage = NeoMemberStorage.Save,
                        Selection = NeoMemberSelectionKind.Multi
                    });
                    receiverClass.schema["Selected"] = "bench-selected";
                    receiver = ObjectValue("receiver-value", "receiver-class");
                    receiver.value!["Selected"] = "bench-selection";
                    rows.Add(receiver);
                    rows.Add(new ArrayMemberValue { id = "bench-selection", value = Array.Empty<string>() });
                }
                var client = BuildClient(members.ToArray(), receiverClass, additionalValues: rows.ToArray());
                if (receiver is not null)
                {
                    client.SetWritableValue(NeoValueOwnership.Save, receiver);
                    client.SetWritableValue(NeoValueOwnership.Save, new ArrayMemberValue { id = "bench-selection", value = Array.Empty<string>() });
                }
                var node = new NeoMemberNSFunction(client, function, null, bounded ? NeoValueOwnership.Save : NeoValueOwnership.Asset);
                object?[] args = { count };
                void Run() => Assert.AreEqual(0, Convert.ToInt32(node.Invoke("receiver-value", args)));
                return (client, Run);
            }
            return Prepare;
        }

        [Test]
        public void PendingLookupRecognizesTheNextSelectionAfterContains()
        {
            // The first Contains builds the index. The next Add selects a
            // different existing row without probing the set first.
            var lookup = SetOperations("lookup-value")(2);
            using var client = lookup.client;
            lookup.run();
        }

        [TestCase("value")]
        [TestCase("reference")]
        [TestCase("parameter")]
        [TestCase("lookup-reference")]
        [TestCase("lookup-value")]
        public void Invoke_LocalSetOperationsScaleLinearly(string mode)
        {
            var prepare = SetOperations(mode);
            const int n = 4000;
            var smallCase = prepare(n);
            using var smallClient = smallCase.client;
            var largeCase = prepare(n * 2);
            using var largeClient = largeCase.client;
            for (int i = 0; i < 2; i++)
            {
                smallCase.run();
                largeCase.run();
            }
            double Measure(System.Action run)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                run();
                watch.Stop();
                return watch.Elapsed.TotalMilliseconds;
            }
            var smallSamples = new double[5];
            var largeSamples = new double[5];
            // Alternate order so changes over time do not track input size.
            for (int i = 0; i < smallSamples.Length; i++)
            {
                if (i % 2 == 0)
                {
                    smallSamples[i] = Measure(smallCase.run);
                    largeSamples[i] = Measure(largeCase.run);
                }
                else
                {
                    largeSamples[i] = Measure(largeCase.run);
                    smallSamples[i] = Measure(smallCase.run);
                }
            }
            Array.Sort(smallSamples);
            Array.Sort(largeSamples);
            double small = smallSamples[2], large = largeSamples[2];
            TestContext.WriteLine($"Set {mode}: n={n}, n_ms={small:F2}, 2n_ms={large:F2}, ratio={large / small:F2}");
            Assert.Less(large / small, 3.3);
        }

        [Test]
        public void ResolvedSetSelectionsRejectInvalidIds([Values(false, true)] bool dialogue)
        {
            using NeoClient client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var setType = new LookupTypeInfo
            {
                type = MemberKind.Lookup,
                required = true,
                entryTypeInfo = dialogue
                    ? new PrimitiveTypeInfo { type = MemberKind.DialogueLookup, required = true }
                    : new EnumTypeInfo { type = MemberKind.Enum, required = true, enumId = "levels" },
            };
            foreach (object? invalidId in new object?[] { null, "", 42, new[] { "nested-id" } })
            {
                var error = Assert.Throws<InvalidOperationException>(() =>
                    NeoScriptValueMarshaller.ValidateResolvedRuntimeValue(
                        client, new[] { invalidId }, setType, ctx, "selections"));
                StringAssert.Contains("nonempty selection id", error!.Message);
            }
        }

        [Test]
        public void Invoke_MarshalsReceiverGenericDecimalReturn()
        {
            const string genericClassId = "generic-decimal-receiver-class";
            const string genericParamId = "generic-decimal-receiver-param";
            var returnType = new GenericTypeInfo
            {
                type = MemberKind.Generic,
                required = true,
                ownerClassId = genericClassId,
                genericParamId = genericParamId,
            };
            NSFunctionMember function = ScriptFunction(
                "fn-generic-decimal-return",
                "GenericDecimalReturn",
                deferred: false,
                returnType,
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    returnType,
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Number(7))));
            var binding = new DecimalMember
            {
                id = "member-generic-decimal-binding",
                projectId = ProjectId,
                name = "Generic Decimal Binding",
                kind = MemberKind.Decimal,
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = "x",
                updatedAt = "x",
            };
            var genericClass = new NeoSchemaClass
            {
                id = genericClassId,
                projectId = ProjectId,
                name = "GenericDecimalReceiver",
                schema = new Dictionary<string, string>
                {
                    [function.name] = function.id,
                },
                genericParams = new List<GenericParamDeclaration>
                {
                    new() { id = genericParamId, name = "T" },
                },
                createdAt = "x",
                updatedAt = "x",
            };
            var concreteClass = new NeoSchemaClass
            {
                id = "receiver-class",
                projectId = ProjectId,
                name = "ConcreteDecimalReceiver",
                schema = new Dictionary<string, string>(),
                extendsClassId = genericClass.id,
                extendsGenericBindings = new Dictionary<string, TypeBinding>
                {
                    [genericParamId] = TestTypeBindings.Of(binding),
                },
                createdAt = "x",
                updatedAt = "x",
            };
            NeoClient client = BuildClient(
                new JsonMember[] { function, binding },
                concreteClass,
                new[] { genericClass });

            object? result = new NeoMemberNSFunction(
                client,
                function,
                null).Invoke(
                    "receiver-value",
                    Array.Empty<object?>());

            Assert.AreEqual("7", result);
        }

        [TestCase(false, true)]
        [TestCase(true, false)]
        public void BaseDispatch_PreservesGenericNullability(bool useRequired, bool bindingRequired)
        {
            const string genericClassId = "nullable-base-class";
            const string genericParamId = "nullable-base-param";
            var genericType = new GenericTypeInfo
            {
                type = MemberKind.Generic,
                required = useRequired,
                ownerClassId = genericClassId,
                genericParamId = genericParamId,
            };
            var argument = new FunctionArgumentTypeInfo
            {
                name = "value",
                type = MemberKind.Generic,
                required = useRequired,
                ownerClassId = genericClassId,
                genericParamId = genericParamId,
            };
            var baseFunction = ScriptFunction("nullable-base", "Echo", false, genericType,
                new[] { argument }, Action(genericType, new[] { argument }, Return(Variable("__arg_0__"))));
            var baseCall = Call(baseFunction.id, "nullable-base-call");
            baseCall.dispatch = "base";
            baseCall.args = new Pointer[] { Variable("__arg_0__") };
            // A closed subclass compiles its override against the bound
            // type. An authored `T?` is always nullable, so `T?` over `int`
            // is `int?`, and so is `T` over `int?`.
            bool boundRequired = useRequired && bindingRequired;
            FunctionArgumentTypeInfo boundArgument = Argument("value", MemberKind.Int, boundRequired);
            var derivedFunction = ScriptFunction("nullable-derived", "Echo", false, genericType,
                new[] { argument }, Action(IntType(boundRequired), new[] { boundArgument }, Return(baseCall)));
            derivedFunction.extendsMemberId = baseFunction.id;
            derivedFunction.returnTypeInfo = null!;
            derivedFunction.argumentTypes = null!;
            derivedFunction.DeclaredDispatch = null;
            var binding = new IntMember
            {
                id = "nullable-int-binding",
                projectId = ProjectId,
                name = "Int Binding",
                kind = MemberKind.Int,
                Requirement = bindingRequired ? NeoMemberRequirementKind.Required : NeoMemberRequirementKind.Optional,
                createdAt = "x",
                updatedAt = "x",
            };
            var baseClass = ReceiverClass(("Echo", baseFunction.id));
            baseClass.id = genericClassId;
            baseClass.genericParams = new List<GenericParamDeclaration>
            {
                new() { id = genericParamId, name = "T" },
            };
            var derivedClass = ReceiverClass(("Echo", derivedFunction.id));
            derivedClass.extendsClassId = baseClass.id;
            derivedClass.extendsGenericBindings = new Dictionary<string, TypeBinding>
            {
                [genericParamId] = TestTypeBindings.Of(binding),
            };
            using NeoClient client = BuildClient(new JsonMember[] { baseFunction, derivedFunction, binding },
                derivedClass, new[] { baseClass });
            object? input = boundRequired ? 7 : null;
            object? result = new NeoMemberNSFunction(client, baseFunction, null)
                .Invoke("receiver-value", new[] { input });
            if (input is null)
                Assert.IsNull(result);
            else
                Assert.AreEqual(7, Convert.ToInt32(result));
        }

        /// <summary>
        /// #255: <c>MinIntWatcher : ValueWatcher&lt;int&gt;</c> overrides
        /// <c>T Apply(T next)</c>, and <c>ClampedIntWatcher : MinIntWatcher</c>
        /// overrides it again. The compiler emits both override actions with
        /// the bound <c>int</c>, so validation must close the inherited open
        /// signature through each override's class before comparing. A
        /// generic subclass that forwards <c>T</c> still compiles against the
        /// open parameter.
        /// </summary>
        [Test]
        public void ClosedSubclassOverridesOfAGenericVirtualValidateAndDispatch()
        {
            const string watcherClassId = "watcher-class";
            const string watcherParamId = "watcher-t";
            var openType = new GenericTypeInfo
            {
                type = MemberKind.Generic,
                required = true,
                ownerClassId = watcherClassId,
                genericParamId = watcherParamId,
            };
            var openArgument = new FunctionArgumentTypeInfo
            {
                name = "next",
                type = MemberKind.Generic,
                required = true,
                ownerClassId = watcherClassId,
                genericParamId = watcherParamId,
            };
            FunctionArgumentTypeInfo intArgument = Argument("next", MemberKind.Int);
            var baseApply = ScriptFunction("watcher-apply", "Apply", false, openType,
                new[] { openArgument }, Action(openType, new[] { openArgument }, Return(Variable("__arg_0__"))));
            var minApply = ScriptFunction("min-apply", "Apply", false, IntType(),
                new[] { intArgument }, Action(IntType(), new[] { intArgument },
                    Return(Add(Variable("__arg_0__"), Number(1)))));
            var minBaseCall = Call(minApply.id, "clamped-base-call");
            minBaseCall.dispatch = "base";
            minBaseCall.args = new Pointer[] { Variable("__arg_0__") };
            var clampedApply = ScriptFunction("clamped-apply", "Apply", false, IntType(),
                new[] { intArgument }, Action(IntType(), new[] { intArgument },
                    Return(Add(minBaseCall, Number(10)))));
            var forwardedType = new GenericTypeInfo
            {
                type = MemberKind.Generic,
                required = true,
                ownerClassId = "forward-watcher-class",
                genericParamId = "forward-u",
            };
            var forwardedArgument = NeoFunctionTypeArguments.AsArgument(forwardedType, "next");
            var forwardApply = ScriptFunction("forward-apply", "Apply", false, forwardedType,
                new[] { forwardedArgument }, Action(forwardedType, new[] { forwardedArgument }, Return(Variable("__arg_0__"))));
            foreach (NSFunctionMember overrideApply in new[] { minApply, clampedApply, forwardApply })
            {
                overrideApply.returnTypeInfo = null!;
                overrideApply.argumentTypes = null!;
                overrideApply.DeclaredDispatch = null;
            }
            minApply.extendsMemberId = baseApply.id;
            clampedApply.extendsMemberId = minApply.id;
            forwardApply.extendsMemberId = baseApply.id;
            var intBinding = new IntMember
            {
                id = "watcher-int-binding",
                projectId = ProjectId,
                name = "Int Binding",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = "x",
                updatedAt = "x",
            };
            var watcherClass = ReceiverClass(("Apply", baseApply.id));
            watcherClass.id = watcherClassId;
            watcherClass.genericParams = new List<GenericParamDeclaration>
            {
                new() { id = watcherParamId, name = "T" },
            };
            var minClass = ReceiverClass(("Apply", minApply.id));
            minClass.id = "min-watcher-class";
            minClass.extendsClassId = watcherClass.id;
            minClass.extendsGenericBindings = new Dictionary<string, TypeBinding>
            {
                [watcherParamId] = TestTypeBindings.Of(intBinding),
            };
            var clampedClass = ReceiverClass(("Apply", clampedApply.id));
            clampedClass.extendsClassId = minClass.id;
            var forwardClass = ReceiverClass(("Apply", forwardApply.id));
            forwardClass.id = "forward-watcher-class";
            forwardClass.genericParams = new List<GenericParamDeclaration>
            {
                new() { id = "forward-u", name = "U" },
            };
            forwardClass.extendsClassId = watcherClass.id;
            forwardClass.extendsGenericBindings = new Dictionary<string, TypeBinding>
            {
                [watcherParamId] = TestTypeBindings.Open(forwardClass.id, "forward-u"),
            };

            using NeoClient client = BuildClient(
                new JsonMember[] { baseApply, minApply, clampedApply, forwardApply, intBinding },
                clampedClass,
                new[] { watcherClass, minClass, forwardClass });

            Assert.AreEqual(16d, new NeoMemberNSFunction(client, baseApply, null)
                .Invoke("receiver-value", new object?[] { 5 }));
        }

        [Test]
        public void Invoke_RejectsWrongNominalClassAndNestedListReturnValues()
        {
            var expectedClass = new NeoSchemaClass
            {
                id = "expected-return-class",
                projectId = ProjectId,
                name = "ExpectedReturn",
                schema = new Dictionary<string, string>(),
                createdAt = "x",
                updatedAt = "x",
            };
            var classReturnType = new ClassTypeInfo
            {
                type = MemberKind.Class,
                required = true,
                classId = expectedClass.id,
            };
            NSFunctionMember wrongClass = ScriptFunction(
                "fn-wrong-class-return",
                "WrongClassReturn",
                deferred: false,
                classReturnType,
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    classReturnType,
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Variable("__this__"))));
            var listReturnType = new CollectionTypeInfo
            {
                type = MemberKind.List,
                required = true,
                entryTypeInfo = IntType(),
            };
            NSFunctionMember wrongList = ScriptFunction(
                "fn-wrong-list-return",
                "WrongListReturn",
                deferred: false,
                listReturnType,
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    listReturnType,
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(new ValuePointer
                    {
                        type = PointerKind.Value,
                        value = new Value
                        {
                            typeInfo = listReturnType,
                            value = new JArray("not-an-int"),
                        },
                    })));
            NeoClient client = BuildClient(
                new JsonMember[] { wrongClass, wrongList },
                ReceiverClass(
                    (wrongClass.name, wrongClass.id),
                    (wrongList.name, wrongList.id)),
                new[] { expectedClass });

            NSGetterRuntimeError classError =
                Assert.Catch<NSGetterRuntimeError>(() =>
                    new NeoMemberNSFunction(
                        client,
                        wrongClass,
                        null).Invoke(
                            "receiver-value",
                            Array.Empty<object?>()))!;
            StringAssert.Contains("expected-return-class", classError.Message);
            Assert.Catch<NSGetterRuntimeError>(() =>
                new NeoMemberNSFunction(
                    client,
                    wrongList,
                    null).Invoke(
                        "receiver-value",
                        Array.Empty<object?>()));
        }

        [Test]
        public void Invoke_SubstitutesGenericSignatureFromConcreteReceiver()
        {
            const string genericClassId = "generic-receiver-class";
            const string genericParamId = "generic-receiver-param";
            const string enumId = "enum-generic-level";
            var returnType = new GenericTypeInfo
            {
                type = MemberKind.Generic,
                required = true,
                ownerClassId = genericClassId,
                genericParamId = genericParamId,
            };
            var argument = new FunctionArgumentTypeInfo
            {
                name = "Value",
                type = MemberKind.Generic,
                required = true,
                ownerClassId = genericClassId,
                genericParamId = genericParamId,
            };
            NSFunctionMember function = ScriptFunction(
                "fn-generic-identity",
                "GenericIdentity",
                deferred: false,
                returnType,
                new[] { argument },
                Action(
                    returnType,
                    new[] { argument },
                    Return(Variable("__arg_0__"))));
            var binding = new EnumMember
            {
                id = "member-generic-enum-binding",
                projectId = ProjectId,
                name = "Generic Enum Binding",
                kind = MemberKind.Enum,
                enumId = enumId,
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = "x",
                updatedAt = "x",
            };
            var genericClass = new NeoSchemaClass
            {
                id = genericClassId,
                projectId = ProjectId,
                name = "GenericReceiver",
                schema = new Dictionary<string, string>
                {
                    ["GenericIdentity"] = function.id,
                },
                genericParams = new List<GenericParamDeclaration>
                {
                    new()
                    {
                        id = genericParamId,
                        name = "T",
                    },
                },
                createdAt = "x",
                updatedAt = "x",
            };
            var concreteClass = new NeoSchemaClass
            {
                id = "receiver-class",
                projectId = ProjectId,
                name = "ConcreteReceiver",
                schema = new Dictionary<string, string>(),
                extendsClassId = genericClass.id,
                extendsGenericBindings = new Dictionary<string, TypeBinding>
                {
                    [genericParamId] = TestTypeBindings.Of(binding),
                },
                createdAt = "x",
                updatedAt = "x",
            };
            NeoClient client = BuildClient(
                new JsonMember[] { function, binding },
                concreteClass,
                new[] { genericClass });
            var ctx = new NSGetterEvaluator.Context(
                client,
                thisValue: null,
                rootValue: null,
                valueOwnership: NeoValueOwnership.Asset);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Asset,
                "receiver-value",
                out MemberValue? receiverRow));
            object receiver = NSGetterEvaluator.UnwrapRow(
                receiverRow!,
                ctx,
                NeoValueOwnership.Asset)!;
            NeoResolvedNSFunction resolvedFunction =
                NeoNSFunctionRuntime.ResolveSignature(client, function.id);
            IReadOnlyDictionary<string, NeoGenericEnvEntry> firstEnv =
                NeoNSFunctionRuntime.ResolveReceiverGenericEnv(
                    client,
                    receiver,
                    ctx,
                    resolvedFunction);
            IReadOnlyDictionary<string, NeoGenericEnvEntry> secondEnv =
                NeoNSFunctionRuntime.ResolveReceiverGenericEnv(
                    client,
                    receiver,
                    ctx,
                    resolvedFunction);
            Assert.AreSame(firstEnv, secondEnv);
            Assert.AreEqual(1, ctx.genericEnvironmentCache.Count);
            var node = new NeoMemberNSFunction(client, function, null);

            object? result = node.Invoke(
                "receiver-value",
                new object?[] { NeoTestEnumOptions.FromOptionId("generic-level-2") });

            Assert.IsInstanceOf<object?[]>(result);
            CollectionAssert.AreEqual(
                new[] { "generic-level-2" },
                (object?[])result!);
        }

        [Test]
        public void GenericSignatureSubstitution_ClosesConstructedClassAndNestedCollectionTypes()
        {
            const string functionParamId = "function-param";
            const string forwardedParamId = "forwarded-param";
            const string boxParamId = "box-param";
            const string enumId = "enum-constructed-generic";
            var enumBinding = new EnumMember
            {
                id = "member-constructed-enum-binding",
                projectId = ProjectId,
                name = "Constructed Enum Binding",
                kind = MemberKind.Enum,
                enumId = enumId,
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = "x",
                updatedAt = "x",
            };
            var classBinding = new ClassMember
            {
                id = "member-constructed-class-binding",
                projectId = ProjectId,
                name = "Constructed Box Binding",
                kind = MemberKind.Class,
                DeclaredClassId = "box-class",
                classArguments = new Dictionary<string, TypeBinding>
                {
                    [boxParamId] = TestTypeBindings.Open("receiver-class", forwardedParamId),
                },
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = "x",
                updatedAt = "x",
            };
            var boxClass = new NeoSchemaClass
            {
                id = "box-class",
                projectId = ProjectId,
                name = "Box",
                schema = new Dictionary<string, string>(),
                genericParams = new List<GenericParamDeclaration>
                {
                    new() { id = boxParamId, name = "TValue" },
                },
                createdAt = "x",
                updatedAt = "x",
            };
            NeoClient client = BuildClient(
                new JsonMember[] { enumBinding, classBinding },
                ReceiverClass(),
                new[] { boxClass });
            var env = new Dictionary<string, NeoGenericEnvEntry>
            {
                [functionParamId] = NeoGenericEnvEntry.Bound(classBinding.id),
                [forwardedParamId] = NeoGenericEnvEntry.Bound(enumBinding.id),
            };

            var direct = (ClassTypeInfo)NeoNSFunctionRuntime.ResolveInvocationTypeInfo(
                client,
                new GenericTypeInfo
                {
                    type = MemberKind.Generic,
                    required = true,
                    genericParamId = functionParamId,
                },
                env);

            Assert.AreEqual(classBinding.DeclaredClassId, direct.classId);
            Assert.IsNotNull(direct.typeArguments);
            var directEnum = (EnumTypeInfo)direct.typeArguments![boxParamId];
            Assert.AreEqual(enumId, directEnum.enumId);

            var nested = (CollectionTypeInfo)NeoNSFunctionRuntime.ResolveInvocationTypeInfo(
                client,
                new CollectionTypeInfo
                {
                    type = MemberKind.List,
                    required = true,
                    entryTypeInfo = new ClassTypeInfo
                    {
                        type = MemberKind.Class,
                        required = true,
                        classId = boxClass.id,
                        typeArguments = new Dictionary<string, TypeInfo>
                        {
                            [boxParamId] = new GenericTypeInfo
                            {
                                type = MemberKind.Generic,
                                required = true,
                                genericParamId = forwardedParamId,
                            },
                        },
                    },
                },
                env);

            var nestedClass = (ClassTypeInfo)nested.entryTypeInfo;
            var nestedEnum = (EnumTypeInfo)nestedClass.typeArguments![boxParamId];
            Assert.AreEqual(enumId, nestedEnum.enumId);

            var open = new GenericTypeInfo { type = MemberKind.Generic, required = true, genericParamId = forwardedParamId };
            var sequence = new FunctionArgumentTypeInfo
            {
                type = MemberKind.Interface,
                required = true,
                interfaceId = NeoSequenceContract.Enumerable,
                typeArguments = new() { [NeoSequenceContract.EnumerableElement] = open },
            };
            var parameter = (InterfaceTypeInfo)NeoNSFunctionRuntime.ResolveInvocationTypeInfo(client, sequence, env);
            Assert.AreEqual(NeoSequenceContract.Enumerable, parameter.interfaceId);
            Assert.AreEqual(enumId, ((EnumTypeInfo)parameter.typeArguments![NeoSequenceContract.EnumerableElement]).enumId);
            Assert.AreSame(open, sequence.typeArguments[NeoSequenceContract.EnumerableElement]);
            Assert.AreSame(parameter, NeoNSFunctionRuntime.ResolveInvocationTypeInfo(client, parameter, env));

            var returned = new InterfaceTypeInfo
            {
                type = MemberKind.Interface,
                required = false,
                interfaceId = NeoSequenceContract.Enumerator,
                typeArguments = new() { [NeoSequenceContract.EnumeratorElement] = open },
            };
            var cursor = (InterfaceTypeInfo)NeoNSFunctionRuntime.ResolveInvocationTypeInfo(client, returned, env);
            Assert.IsFalse(cursor.required);
            Assert.AreEqual(enumId, ((EnumTypeInfo)cursor.typeArguments![NeoSequenceContract.EnumeratorElement]).enumId);

            var set = (LookupTypeInfo)NeoNSFunctionRuntime.ResolveInvocationTypeInfo(
                client,
                new LookupTypeInfo
                {
                    type = MemberKind.Lookup,
                    required = true,
                    entryTypeInfo = new GenericTypeInfo
                    {
                        type = MemberKind.Generic,
                        required = true,
                        genericParamId = forwardedParamId,
                    },
                },
                env);
            Assert.IsNull(set.collectionMemberId);
            Assert.IsNull(set.collectionValueId);
            Assert.AreEqual(enumId, ((EnumTypeInfo)set.entryTypeInfo).enumId);
        }

        [Test]
        public void GenericSignatureSubstitution_RejectsConstructedBindingCycles()
        {
            const string functionParamId = "function-param-cycle";
            const string boxParamId = "box-param-cycle";
            var cyclicBinding = new ClassMember
            {
                id = "member-cyclic-class-binding",
                projectId = ProjectId,
                name = "Cyclic Box Binding",
                kind = MemberKind.Class,
                DeclaredClassId = "cyclic-box-class",
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = "x",
                updatedAt = "x",
            };
            // Box<F> bound to F: reading F reads Box<F> again.
            cyclicBinding.classArguments = new Dictionary<string, TypeBinding>
            {
                [boxParamId] = TestTypeBindings.Open("receiver-class", functionParamId),
            };
            NeoClient client = BuildClient(
                new JsonMember[] { cyclicBinding },
                ReceiverClass());

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NeoNSFunctionRuntime.ResolveInvocationTypeInfo(
                    client,
                    new GenericTypeInfo
                    {
                        type = MemberKind.Generic,
                        required = true,
                        genericParamId = functionParamId,
                    },
                    new Dictionary<string, NeoGenericEnvEntry>
                    {
                        [functionParamId] = NeoGenericEnvEntry.Bound(
                            cyclicBinding.id),
                    }))!;

            StringAssert.Contains("binding member cycle", error.Message);
            StringAssert.Contains(cyclicBinding.id, error.Message);
        }

        [Test]
        public void Invoke_NormalizesAssetDtosToEvaluatorWireShapes()
        {
            var spriteType = new PrimitiveTypeInfo
            {
                type = MemberKind.Sprite,
                required = true,
            };
            FunctionArgumentTypeInfo spriteArgument = Argument(
                "Portrait",
                MemberKind.Sprite);
            NSFunctionMember spriteFunction = ScriptFunction(
                "fn-sprite-identity",
                "SpriteIdentity",
                deferred: false,
                spriteType,
                new[] { spriteArgument },
                Action(
                    spriteType,
                    new[] { spriteArgument },
                    Return(Variable("__arg_0__"))));

            var audioType = new PrimitiveTypeInfo
            {
                type = MemberKind.Audio,
                required = true,
            };
            FunctionArgumentTypeInfo audioArgument = Argument(
                "Voice",
                MemberKind.Audio);
            NSFunctionMember audioFunction = ScriptFunction(
                "fn-audio-identity",
                "AudioIdentity",
                deferred: false,
                audioType,
                new[] { audioArgument },
                Action(
                    audioType,
                    new[] { audioArgument },
                    Return(Variable("__arg_0__"))));

            NeoClient client = BuildClient(
                new JsonMember[] { spriteFunction, audioFunction },
                ReceiverClass(
                    ("SpriteIdentity", spriteFunction.id),
                    ("AudioIdentity", audioFunction.id)));

            object? spriteResult = new NeoMemberNSFunction(
                client,
                spriteFunction,
                null).Invoke(
                    "receiver-value",
                    new object?[]
                    {
                        new SpriteValue
                        {
                            fileId = "portrait-file",
                            sliceIndex = 2,
                        },
                    });
            object? audioResult = new NeoMemberNSFunction(
                client,
                audioFunction,
                null).Invoke(
                    "receiver-value",
                    new object?[]
                    {
                        new FileValue { fileId = "voice-file" },
                    });

            Assert.IsInstanceOf<IDictionary<string, object?>>(spriteResult);
            var spriteWire = (IDictionary<string, object?>)spriteResult!;
            Assert.AreEqual("portrait-file", spriteWire["fileId"]);
            Assert.AreEqual(2, spriteWire["sliceIndex"]);

            Assert.IsInstanceOf<IDictionary<string, object?>>(audioResult);
            var audioWire = (IDictionary<string, object?>)audioResult!;
            Assert.AreEqual("voice-file", audioWire["fileId"]);
        }

        [Test]
        public void Invoke_NestedImmediateNSFunctionDispatchesThroughGeneralCallPointer()
        {
            NSFunctionMember inner = ScriptFunction(
                "fn-inner",
                "Inner",
                deferred: false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Number(7))));
            NSFunctionMember outer = ScriptFunction(
                "fn-outer",
                "Outer",
                deferred: false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Call(inner.id, "nested-inner"))));
            NeoClient client = BuildClient(
                new JsonMember[] { inner, outer },
                ReceiverClass(("Inner", inner.id), ("Outer", outer.id)));
            var node = new NeoMemberNSFunction(client, outer, null);

            Assert.AreEqual(7L, Convert.ToInt64(
                node.Invoke("receiver-value", Array.Empty<object?>())));
        }

        [Test]
        public void Invoke_RecursiveNSFunctionStopsAtNamedDepthLimit()
        {
            NSFunctionMember recursive = ScriptFunction(
                "fn-recursive",
                "RecurseForever",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Number(0))));
            recursive.action = Action(
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Return(Call(recursive.id, "recursive-call")));
            NeoClient client = BuildClient(
                new JsonMember[] { recursive },
                ReceiverClass(("RecurseForever", recursive.id)));
            var node = new NeoMemberNSFunction(client, recursive, null);

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                node.Invoke("receiver-value", Array.Empty<object?>()))!;

            StringAssert.Contains("call depth exceeded 64", error.Message);
            StringAssert.Contains("RecurseForever -> RecurseForever", error.Message);
        }

        [Test]
        public void Invoke_RepeatedCallSiteInCollectionLambdaUsesDistinctDynamicFrames()
        {
            FunctionArgumentTypeInfo nativeArgument = Argument("Value", MemberKind.Int);
            FunctionMember native = NativeFunction("fn-map", "MapValue", deferred: false);
            native.argumentTypes = new[] { nativeArgument };
            var listType = new CollectionTypeInfo
            {
                type = MemberKind.List,
                required = true,
                entryTypeInfo = IntType(),
            };
            var lambda = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[] { Parameter("entry", IntType()) },
                instructions = new Instruction[]
                {
                    Return(new CallFunctionPointer
                    {
                        type = PointerKind.CallFunction,
                        memberId = native.id,
                        receiver = CallReceiver.Instance(Variable("__this__")),
                        args = new Pointer[] { Variable("entry") },
                        callSiteId = "map-each",
                    }),
                },
                typeInfo = IntType(),
            };
            var select = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new SelectFunction
                {
                    type = FunctionKind.Select,
                    info = new FunctionCollectionSelectInfo
                    {
                        collectionPointer = new ListLiteralPointer
                        {
                            type = PointerKind.ListLiteral,
                            typeInfo = listType,
                            entries = new Pointer[] { Number(1), Number(2) },
                        },
                        function = lambda,
                    },
                },
            };
            NSFunctionMember function = ScriptFunction(
                "fn-select",
                "SelectValues",
                deferred: false,
                listType,
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    listType,
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(select)));
            NeoClient client = BuildClient(
                new JsonMember[] { native, function },
                ReceiverClass(("MapValue", native.id), ("SelectValues", function.id)));
            int invocationCount = 0;
            client.RegisterNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    [native.id] = (_, _, args, _) =>
                    {
                        invocationCount++;
                        return args[0];
                    },
                });
            var node = new NeoMemberNSFunction(client, function, null);

            var result = (object?[])node.Invoke(
                "receiver-value",
                Array.Empty<object?>())!;

            Assert.AreEqual(2, invocationCount);
            Assert.AreEqual(1L, Convert.ToInt64(result[0]));
            Assert.AreEqual(2L, Convert.ToInt64(result[1]));
        }

        [Test]
        public void Invoke_BaseMemberUsesDerivedNSFunctionBodyAndInheritedSignature()
        {
            NSFunctionMember baseFunction = ScriptFunction(
                "fn-base",
                "Compute",
                deferred: false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Number(1))));
            NSFunctionMember overrideFunction = new()
            {
                id = "fn-derived",
                projectId = ProjectId,
                name = "Compute",
                kind = MemberKind.NSFunction,
                code = "return 2;",
                extendsMemberId = baseFunction.id,
                returnTypeInfo = null!,
                argumentTypes = null!,
                DeclaredDispatch = null,
                action = Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Number(2))),
                createdAt = "x",
                updatedAt = "x",
            };
            var baseClass = ReceiverClass(("Compute", baseFunction.id));
            var derivedClass = ReceiverClass(("Compute", overrideFunction.id));
            derivedClass.id = "derived-receiver-class";
            derivedClass.name = "DerivedReceiver";
            derivedClass.extendsClassId = baseClass.id;
            var derivedValue = ObjectValue("derived-receiver-value", derivedClass.id);
            NeoClient client = BuildClient(
                new JsonMember[] { baseFunction, overrideFunction },
                baseClass,
                new[] { derivedClass },
                new MemberValue[] { derivedValue });
            var node = new NeoMemberNSFunction(client, baseFunction, null);

            Assert.AreEqual(2L, Convert.ToInt64(
                node.Invoke(derivedValue.id, Array.Empty<object?>())));
        }

        [Test]
        public void Invoke_DispatchesThroughAnOverrideChainDeeperThanTheOldCap()
        {
            // #2487. C# puts no limit on override depth; the walks used to stop at 32.
            const int depth = 40;
            NSFunctionMember baseFunction = ScriptFunction(
                "fn-0",
                "Compute",
                deferred: false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Number(0))));
            var functions = new List<JsonMember> { baseFunction };
            NeoSchemaClass baseClass = ReceiverClass(("Compute", baseFunction.id));
            var classes = new List<NeoSchemaClass>();
            string parentClassId = baseClass.id;
            for (int level = 1; level < depth; level++)
            {
                functions.Add(new NSFunctionMember
                {
                    id = $"fn-{level}",
                    projectId = ProjectId,
                    name = "Compute",
                    kind = MemberKind.NSFunction,
                    code = $"return {level};",
                    extendsMemberId = $"fn-{level - 1}",
                    returnTypeInfo = null!,
                    argumentTypes = null!,
                    DeclaredDispatch = null,
                    action = Action(
                        IntType(),
                        Array.Empty<FunctionArgumentTypeInfo>(),
                        Return(Number(level))),
                    createdAt = "x",
                    updatedAt = "x",
                });
                NeoSchemaClass levelClass = ReceiverClass(("Compute", $"fn-{level}"));
                levelClass.id = $"receiver-class-{level}";
                levelClass.name = $"Receiver{level}";
                levelClass.extendsClassId = parentClassId;
                classes.Add(levelClass);
                parentClassId = levelClass.id;
            }
            var leafValue = ObjectValue("leaf-receiver-value", parentClassId);
            NeoClient client = BuildClient(
                functions.ToArray(),
                baseClass,
                classes.ToArray(),
                new MemberValue[] { leafValue });
            var node = new NeoMemberNSFunction(client, baseFunction, null);

            Assert.AreEqual(depth - 1L, Convert.ToInt64(
                node.Invoke(leafValue.id, Array.Empty<object?>())));
            Assert.AreEqual(0, NSGetterEvaluator.CallableArguments(client, $"fn-{depth - 1}")!.Length);
        }

        [TestCase(32)]
        [TestCase(64)]
        [TestCase(128)]
        public void OverrideChainSignature_FoldsEveryRowInOneWalk(int depth)
        {
            // #2487. Resolving the leaf caches every row's signature, so the
            // other rows resolve without walking: N rows, not N²/2 hops.
            var functions = new List<JsonMember>
            {
                ScriptFunction(
                    "fn-0",
                    "Compute",
                    deferred: false,
                    IntType(),
                    new[] { Argument("p0", MemberKind.Int) },
                    Action(
                        IntType(),
                        new[] { Argument("p0", MemberKind.Int) },
                        Return(Number(0)))),
            };
            for (int level = 1; level < depth; level++)
            {
                functions.Add(new NSFunctionMember
                {
                    id = $"fn-{level}",
                    projectId = ProjectId,
                    name = "Compute",
                    kind = MemberKind.NSFunction,
                    code = $"return {level};",
                    extendsMemberId = $"fn-{level - 1}",
                    returnTypeInfo = null!,
                    argumentTypes = null!,
                    argumentNames = level % 2 == 0 ? new[] { $"p{level}" } : null,
                    DeclaredDispatch = null,
                    action = Action(
                        IntType(),
                        new[] { Argument("p", MemberKind.Int) },
                        Return(Number(level))),
                    createdAt = "x",
                    updatedAt = "x",
                });
            }
            NeoClient client = BuildClient(
                functions.ToArray(),
                ReceiverClass(("Compute", "fn-0")));

            NeoResolvedNSFunction leaf = NeoNSFunctionRuntime.ResolveSignature(client, $"fn-{depth - 1}");

            Assert.AreEqual($"p{depth - 2}", leaf.ArgumentTypes[0].name);
            for (int level = 0; level < depth; level++)
            {
                Assert.IsTrue(
                    client.TryGetCallableSignature($"fn-{level}", out NeoChainSignature? signature),
                    $"fn-{level} was not cached by the leaf's walk.");
                Assert.AreEqual($"p{level - level % 2}", signature!.ArgumentTypes[0].name);
            }
        }

        [Test]
        public void OverrideChainCycle_ThrowsNamingTheMember()
        {
            NSFunctionMember first = ScriptFunction(
                "fn-a",
                "Compute",
                deferred: false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Number(1))));
            first.extendsMemberId = "fn-b";
            first.returnTypeInfo = null!;
            first.argumentTypes = null!;
            NSFunctionMember second = ScriptFunction(
                "fn-b",
                "Compute",
                deferred: false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Number(2))));
            second.extendsMemberId = "fn-a";
            second.returnTypeInfo = null!;
            second.argumentTypes = null!;
            first.DeclaredDispatch = null;
            second.DeclaredDispatch = null;

            var error = Assert.Catch(() => BuildClient(
                new JsonMember[] { first, second },
                ReceiverClass(("Compute", first.id))));
            StringAssert.Contains("Circular override chain detected at 'fn-", error.Message);
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void BaseDispatch_PreservesReceiverArgumentsAndInheritedGetter(bool deferred, bool explicitArgument)
        {
            var argument = Argument("amount", MemberKind.Int);
            argument.defaultValue = new ParameterDefaultValue { value = 3 };
            var native = NativeFunction("base-offset", "Offset", false);
            var nativeOverride = NativeFunction("derived-offset", "Offset", false);
            nativeOverride.extendsMemberId = native.id;
            nativeOverride.returnTypeInfo = null!;
            nativeOverride.argumentTypes = null!;
            nativeOverride.DeclaredDispatch = null;
            var nativeCall = Call(native.id, "base-native");
            nativeCall.dispatch = "base";
            var baseGetter = new NSPropertyMember
            {
                id = "base-property",
                projectId = ProjectId,
                name = "Score",
                kind = MemberKind.NSProperty,
                code = "return Offset();",
                returnTypeInfo = IntType(),
                getter = Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(nativeCall)),
                createdAt = "x",
                updatedAt = "x",
            };
            var baseGetterCall = new CallGetterPointer
            {
                type = PointerKind.CallGetter,
                memberId = baseGetter.id,
                receiver = CallReceiver.Instance(Variable("__this__")),
                dispatch = "base",
            };
            var derivedGetter = new NSPropertyMember
            {
                id = "derived-property",
                projectId = ProjectId,
                name = "Score",
                kind = MemberKind.NSProperty,
                extendsMemberId = baseGetter.id,
                code = "return base.Score + 1;",
                returnTypeInfo = null!,
                getter = Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(Add(baseGetterCall, Number(1)))),
                createdAt = "x",
                updatedAt = "x",
            };
            var virtualGetterCall = new CallGetterPointer
            {
                type = PointerKind.CallGetter,
                memberId = baseGetter.id,
                receiver = CallReceiver.Instance(Variable("__this__")),
            };
            var baseFunction = ScriptFunction("base-compute", "Compute", deferred, IntType(), new[] { argument },
                Action(IntType(), new[] { argument }, Return(Add(Variable("__arg_0__"), virtualGetterCall))));
            var baseCall = Call(baseFunction.id, "base-compute-call");
            baseCall.dispatch = "base";
            if (explicitArgument)
                baseCall.args = new Pointer[] { Number(5) };
            var derivedFunction = ScriptFunction("derived-compute", "Compute", deferred, IntType(), new[] { argument },
                Action(IntType(), new[] { argument }, Return(Add(baseCall, Number(1)))));
            derivedFunction.extendsMemberId = baseFunction.id;
            derivedFunction.returnTypeInfo = null!;
            derivedFunction.argumentTypes = null!;
            derivedFunction.DeclaredDispatch = null;
            var baseClass = ReceiverClass(("Compute", baseFunction.id), ("Score", baseGetter.id), ("Offset", native.id));
            var derivedClass = ReceiverClass(("Compute", derivedFunction.id), ("Score", derivedGetter.id), ("Offset", nativeOverride.id));
            derivedClass.id = "derived-receiver-class";
            derivedClass.name = "DerivedReceiver";
            derivedClass.extendsClassId = baseClass.id;
            var derivedValue = ObjectValue("derived-receiver-value", derivedClass.id);
            using NeoClient client = BuildClient(
                new JsonMember[] { baseFunction, derivedFunction, baseGetter, derivedGetter, native, nativeOverride },
                baseClass, new[] { derivedClass }, new MemberValue[] { derivedValue });
            int nativeCalls = 0;
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                [native.id] = (_, receiver, args, _) =>
                {
                    nativeCalls++;
                    Assert.IsNotNull(receiver);
                    Assert.AreEqual(0, args.Length);
                    return 7;
                },
                [nativeOverride.id] = (_, _, _, _) => throw new Exception("Base native call dispatched to the override."),
            });
            var node = new NeoMemberNSFunction(client, baseFunction, null);
            object? result = deferred
                ? node.InvokeAsync(derivedValue.id, Array.Empty<object?>()).GetAwaiter().GetResult()
                : node.Invoke(derivedValue.id, Array.Empty<object?>());
            Assert.AreEqual(explicitArgument ? 14L : 12L, Convert.ToInt64(result));
            Assert.AreEqual(1, nativeCalls);
        }

        [TestCase(PointerKind.CallGetter)]
        [TestCase(PointerKind.CallFunction)]
        public void BaseDispatch_ValidatesWireReceiverAndMember(string kind)
        {
            var call = JObject.FromObject(new CallFunctionPointer
            {
                type = kind,
                memberId = "base-member",
                dispatch = "base",
                receiver = CallReceiver.Instance(Variable("__this__")),
                args = Array.Empty<Pointer>(),
                callSiteId = "base-call",
            });
            call.Remove("memberKey");
            Assert.DoesNotThrow(() => call.ToObject<Pointer>());
            foreach (string invalid in new[] { "static", "memberKey", "dispatch" })
            {
                var malformed = (JObject)call.DeepClone();
                if (invalid == "static")
                    malformed["receiver"] = JObject.FromObject(CallReceiver.Static("base-member"));
                else if (invalid == "memberKey")
                {
                    malformed.Remove("memberId");
                    malformed["memberKey"] = "Compute";
                }
                else
                    malformed["dispatch"] = "virtual";
                Assert.Throws<JsonSerializationException>(() => malformed.ToObject<Pointer>(), invalid);
            }
        }

        [Test]
        public void SavedClosure_RoundTripsUnknownTypeDiscriminator()
        {
            var closure = new NeoDelegateValue
            {
                action = new FunctionWithReturnType
                {
                    typeInfo = IntType(),
                    parameters = new[] { Parameter("__this__", new UnknownTypeInfo { type = MemberKind.Unknown, required = true }) },
                    instructions = Array.Empty<Instruction>(),
                },
            };
            var json = JObject.FromObject(closure);
            Assert.AreEqual("Unknown", (string?)json["action"]!["parameters"]![0]!["typeInfo"]!["type"]);
            var restored = json.ToObject<NeoDelegateValue>();
            Assert.IsInstanceOf<UnknownTypeInfo>(restored!.action!.parameters![0].typeInfo);
            Assert.AreEqual(MemberKind.Int, restored.action.typeInfo.type);
        }

        [Test]
        public void DelegateReturnType_RoundTripsVoidDiscriminator()
        {
            var type = new DelegateTypeInfo
            {
                type = MemberKind.NSDelegate,
                returnTypeInfo = new VoidTypeInfo { type = MemberKind.Void, required = true },
                argumentTypes = Array.Empty<TypeInfo>(),
            };
            var json = JObject.FromObject(type);
            Assert.AreEqual("Void", (string?)json["returnTypeInfo"]!["type"]);
            Assert.IsInstanceOf<VoidTypeInfo>(json.ToObject<DelegateTypeInfo>()!.returnTypeInfo);
        }

        [Test]
        public void Invoke_WritesGenericFieldsUsingSavePlacement()
        {
            const string param = "watcher-param";
            var current = new GenericMember
            {
                id = "watcher-current",
                name = "Current",
                projectId = ProjectId,
                kind = MemberKind.Generic,
                genericParamId = param,
            };
            var previous = new GenericMember
            {
                id = "watcher-previous",
                name = "Previous",
                projectId = ProjectId,
                kind = MemberKind.Generic,
                genericParamId = param,
            };
            AssignInstruction Assign(string key, Pointer value) => new()
            {
                type = InstructionKind.Assign,
                operatorValue = "=",
                pointer = value,
                target = new WriteTarget
                {
                    pointer = Key(Variable("__this__"), key),
                    typeInfo = IntType(),
                    writability = WritabilityKind.Save,
                },
            };
            var function = ScriptFunction("watcher-set", "Set", false, IntType(),
                new[] { Argument("value", MemberKind.Int) },
                Action(IntType(), new[] { Argument("value", MemberKind.Int) },
                    Assign("Current", Variable("__arg_0__")),
                    Assign("Previous", Key(Variable("__this__"), "Current")),
                    Return(Key(Variable("__this__"), "Previous"))));
            var binding = new IntMember
            {
                id = "watcher-int",
                name = "Int",
                projectId = ProjectId,
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
            };
            var placement = new ClassMember
            {
                id = "watcher-placement",
                name = "Watcher",
                projectId = ProjectId,
                kind = MemberKind.Class,
                DeclaredClassId = "receiver-class",
                classArguments = new Dictionary<string, TypeBinding>
                {
                    [param] = TestTypeBindings.Of(binding),
                },
            };
            var watcherClass = ReceiverClass(("Current", current.id), ("Previous", previous.id), ("Set", function.id));
            watcherClass.genericParams = new List<GenericParamDeclaration> { new() { id = param, name = "T" } };
            var rootClass = new NeoSchemaClass
            {
                id = "root-class",
                name = "Root",
                projectId = ProjectId,
                schema = new Dictionary<string, string> { ["Watcher"] = placement.id },
            };
            using NeoClient client = BuildClient(new JsonMember[] { current, previous, function, binding, placement }, watcherClass, new[] { rootClass });
            var root = ObjectValue("root-save-value", "root-class");
            root.value!["Watcher"] = "saved-watcher";
            client.SetWritableValue(NeoValueOwnership.Save, root);
            client.SetWritableValue(NeoValueOwnership.Save, ObjectValue("saved-watcher", watcherClass.id));
            var node = new NeoMemberNSFunction(client, function, null, NeoValueOwnership.Save);
            Assert.AreEqual(12L, Convert.ToInt64(node.Invoke("saved-watcher", new object?[] { 12 })));
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "saved-watcher", out ObjectMemberValue? saved));
            string currentId = saved!.value!["Current"];
            string previousId = saved.value["Previous"];
            Assert.AreEqual(23L, Convert.ToInt64(node.Invoke("saved-watcher", new object?[] { 23 })));
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "saved-watcher", out saved));
            Assert.AreEqual(currentId, saved!.value!["Current"]);
            Assert.AreEqual(previousId, saved.value["Previous"]);
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, currentId, out NumberMemberValue? number));
            Assert.AreEqual(23d, number!.value);
        }

        // A `T Value` row that omits Value: closed over `int?` it reads null;
        // closed over `int`, or placed as a partial payload, it has no value.
        [TestCase(false, false, true)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        public void Invoke_OmittedGenericFieldReadsNullOnlyWhenClosedOptional(bool requiredArgument, bool partialPayload, bool readsNull)
        {
            const string param = "omitted-param";
            var value = new GenericMember
            {
                id = "omitted-value",
                name = "Value",
                projectId = ProjectId,
                kind = MemberKind.Generic,
                Requirement = NeoMemberRequirementKind.Required,
                genericParamId = param,
            };
            var function = ScriptFunction("omitted-read", "Read", false, IntType(required: false),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(IntType(required: false), Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Key(Key(Key(Variable("__root__"), "Save"), "Holder"), "Value"))));
            var placement = new ClassMember
            {
                id = "omitted-placement",
                name = "Holder",
                projectId = ProjectId,
                kind = MemberKind.Class,
                DeclaredClassId = "receiver-class",
                classArguments = new Dictionary<string, TypeBinding>
                {
                    [param] = TestTypeBindings.Of(MemberKind.Int, requiredArgument),
                },
            };
            if (partialPayload)
                placement.Payload = NeoMemberPayloadKind.Partial;
            var holderClass = ReceiverClass(("Value", value.id), ("Read", function.id));
            holderClass.genericParams = new List<GenericParamDeclaration> { new() { id = param, name = "T" } };
            var rootClass = new NeoSchemaClass
            {
                id = "root-class",
                name = "Root",
                projectId = ProjectId,
                schema = new Dictionary<string, string> { ["Holder"] = placement.id },
            };
            using NeoClient client = BuildClient(new JsonMember[] { value, function, placement }, holderClass, new[] { rootClass });
            var root = ObjectValue("root-save-value", "root-class");
            root.value!["Holder"] = "saved-holder";
            client.SetWritableValue(NeoValueOwnership.Save, root);
            client.SetWritableValue(NeoValueOwnership.Save, ObjectValue("saved-holder", holderClass.id));
            var node = new NeoMemberNSFunction(client, function, null, NeoValueOwnership.Save);
            if (readsNull)
            {
                Assert.IsNull(node.Invoke("saved-holder", Array.Empty<object?>()));
                return;
            }
            var error = Assert.Catch(() => node.Invoke("saved-holder", Array.Empty<object?>()));
            StringAssert.Contains("Missing key 'Value' on object", error!.Message);
        }

        [Test]
        public void Invoke_MutationBodyReturnsTheUpdatedSaveValue()
        {
            FunctionArgumentTypeInfo argument = Argument("RequiredLevel", MemberKind.Int);
            NSFunctionMember function = ScriptFunction(
                "fn-mutate",
                "SetLevel",
                deferred: false,
                IntType(),
                new[] { argument },
                Action(
                    IntType(),
                    new[] { argument },
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        target = new WriteTarget
                        {
                            pointer = RootLevel(),
                            typeInfo = IntType(),
                            writability = WritabilityKind.Save,
                        },
                        operatorValue = "=",
                        pointer = Variable("__arg_0__"),
                    },
                    Return(RootLevel())));
            NeoClient client = BuildMutationClient(function);
            var node = new NeoMemberNSFunction(client, function, null);

            object? result = node.Invoke(
                "receiver-value",
                new object?[] { 12 });

            Assert.AreEqual(12L, Convert.ToInt64(result));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                "save-level-value",
                out NumberMemberValue? level));
            Assert.AreEqual(12d, level!.value);
        }

        [Test]
        public void Invoke_ReadYourWritesRefreshesPreviouslyReadMember()
        {
            NSFunctionMember function = ScriptFunction(
                "fn-toggle-flag",
                "ToggleFlag",
                deferred: false,
                BoolType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    BoolType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        target = new WriteTarget
                        {
                            pointer = ThisFlag(),
                            typeInfo = BoolType(),
                            writability = WritabilityKind.Save,
                        },
                        operatorValue = "=",
                        pointer = EqualTo(ThisFlag(), Boolean(false)),
                    },
                    Return(ThisFlag())));
            NeoClient client = BuildBooleanMutationClient(function, nested: false);
            var node = new NeoMemberNSFunction(
                client,
                function,
                null,
                NeoValueOwnership.Save);

            object? result = node.Invoke(
                "root-save-value",
                Array.Empty<object?>());

            Assert.AreEqual(false, result);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                "save-flag-value",
                out BoolMemberValue? flag));
            Assert.AreEqual(false, flag!.value);
        }

        [Test]
        public void Invoke_ReadYourWritesRefreshesNestedClassMember()
        {
            NSFunctionMember function = ScriptFunction(
                "fn-toggle-nested-flag",
                "ToggleNestedFlag",
                deferred: false,
                BoolType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    BoolType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        target = new WriteTarget
                        {
                            pointer = ThisNestedFlag(),
                            typeInfo = BoolType(),
                            writability = WritabilityKind.Save,
                        },
                        operatorValue = "=",
                        pointer = EqualTo(ThisNestedFlag(), Boolean(false)),
                    },
                    Return(ThisNestedFlag())));
            NeoClient client = BuildBooleanMutationClient(function, nested: true);
            var node = new NeoMemberNSFunction(
                client,
                function,
                null,
                NeoValueOwnership.Save);

            object? result = node.Invoke(
                "root-save-value",
                Array.Empty<object?>());

            Assert.AreEqual(false, result);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                "save-flag-value",
                out BoolMemberValue? flag));
            Assert.AreEqual(false, flag!.value);
        }

        [Test]
        public void ObjectInitializer_UsesCurrentLocalsForPlainFields()
        {
            var first = new IntMember { id = "init-first", name = "First", kind = MemberKind.Int };
            var shape = new NeoSchemaClass
            {
                id = "init-class",
                name = "Initialized",
                projectId = ProjectId,
                schema = new Dictionary<string, string> { ["First"] = first.id },
            };
            var type = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = shape.id };
            var target = Key(Variable("bound"), "First");
            target.memberId = first.id;
            var initializer = new ObjectInitializerPointer
            {
                type = PointerKind.ObjectInitializer,
                receiver = LocalVariable("created", new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new ClassConstructorFunction
                    {
                        type = FunctionKind.ClassConstructor,
                        info = new FunctionClassConstructorInfo
                        {
                            schemaClassInfo = type,
                            fields = Array.Empty<FunctionClassConstructorField>(),
                        },
                    },
                }, type),
                assignments = new[]
                {
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        bindings = new[] { LocalVariable("bound", Variable("created"), type) },
                        operatorValue = "=",
                        pointer = Variable("__arg_0__"),
                        target = new WriteTarget { pointer = target, typeInfo = IntType(), writability = WritabilityKind.Session },
                    },
                },
            };
            var args = new[] { Argument("input", MemberKind.Int) };
            var body = Action(IntType(), args, Return(Key(initializer, "First")));
            var function = ScriptFunction("init-script", "Initialize", false, IntType(), args, body);
            using var client = BuildClient(new JsonMember[] { first, function },
                ReceiverClass(("Initialize", function.id)), new[] { shape });
            var node = new NeoMemberNSFunction(client, function, null);
            Assert.That(node.Invoke("receiver-value", new object?[] { 7 }), Is.EqualTo(7));
            Assert.That(node.Invoke("receiver-value", new object?[] { 11 }), Is.EqualTo(11));
            Assert.That(initializer.instructions, Is.Null);

        }

        [TestCase(false)]
        [TestCase(true)]
        public void ObjectInitializer_ResumesWithoutRepeatingConstructionOrAssignments(bool fail)
        {
            var first = new IntMember { id = "init-first", name = "First", kind = MemberKind.Int };
            var second = new IntMember { id = "init-second", name = "Second", kind = MemberKind.Int };
            var property = new NSPropertyMember
            {
                id = "init-property",
                name = "Computed",
                kind = MemberKind.NSProperty,
                returnTypeInfo = IntType(),
                code = "return this.First;",
                setterCode = "this.First = value;",
                getter = Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(Key(Variable("__this__"), "First"))),
                setter = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = new Instruction[] { new AssignInstruction
                    {
                        type = InstructionKind.Assign, operatorValue = "=", pointer = Variable("__value__"),
                        target = new WriteTarget { pointer = Key(Variable("__this__"), "First"), typeInfo = IntType(), writability = WritabilityKind.Session },
                    } },
                },
            };
            var shape = new NeoSchemaClass
            {
                id = "init-class",
                name = "Initialized",
                projectId = ProjectId,
                schema = new Dictionary<string, string> { ["First"] = first.id, ["Second"] = second.id, ["Computed"] = property.id },
            };
            var type = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = shape.id };
            var fetch = NativeFunction("init-fetch", "Fetch", true);
            var count = NativeFunction("init-count", "Count", false);
            var initializer = new ObjectInitializerPointer
            {
                type = PointerKind.ObjectInitializer,
                receiver = LocalVariable("initialized", new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new ClassConstructorFunction
                    {
                        type = FunctionKind.ClassConstructor,
                        info = new FunctionClassConstructorInfo
                        {
                            schemaClassInfo = type,
                            fields = new[]
                            {
                                new FunctionClassConstructorField { schemaKey = "First", memberId = first.id, valuePointer = Call(count.id, "construction") },
                                new FunctionClassConstructorField { schemaKey = "Second", memberId = second.id, valuePointer = Number(0) },
                            },
                        },
                    },
                }, type),
                assignments = new[]
                {
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign, operatorValue = "=", pointer = Call(count.id, "first-assignment"),
                        target = new WriteTarget
                        {
                            pointer = new CallGetterPointer { type = PointerKind.CallGetter, memberId = property.id, receiver = CallReceiver.Instance(Variable("initialized")) },
                            typeInfo = IntType(), writability = WritabilityKind.Setter,
                        },
                    },
                    SetField("Second", Add(Key(Variable("initialized"), "First"), Call(fetch.id, "initializer-fetch"))),
                    SetField("First", Call(fetch.id, "initializer-second-fetch")),
                    SetField("Second", Add(Key(Variable("initialized"), "First"), Key(Variable("initialized"), "Second"))),
                },
            };
            // Exercise the wire discriminator rather than only CLR construction.
            initializer = (ObjectInitializerPointer)JsonConvert.DeserializeObject<Pointer>(JsonConvert.SerializeObject(initializer))!;
            var function = ScriptFunction("init-script", "Initialize", true, IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Add(Key(initializer, "Second"), Call(fetch.id, "after-initializer")))));
            using NeoClient client = BuildClient(new JsonMember[] { first, second, property, fetch, count, function },
                ReceiverClass(("Fetch", fetch.id), ("Count", count.id), ("Initialize", function.id)),
                new[] { shape });
            int immediateCalls = 0;
            int deferredCalls = 0;
            NeoDeferredFunction<int>? pending = null;
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                [count.id] = (_, _, _, _) => ++immediateCalls,
            });
            client.RegisterDeferredNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
            {
                [fetch.id] = (_, _, _, _, handle) =>
                {
                    deferredCalls++;
                    pending = NeoDeferredFunction<int>.From(handle);
                },
            });
            Task<object?> task = new NeoMemberNSFunction(client, function, null).InvokeAsync("receiver-value", Array.Empty<object?>());
            Assert.IsFalse(task.IsCompleted);
            Assert.AreEqual(2, immediateCalls);
            pending!.Complete(10);
            Assert.IsFalse(task.IsCompleted);
            Assert.AreEqual(2, deferredCalls);
            Assert.AreEqual(2, immediateCalls, "Construction and earlier assignments must survive both pauses.");
            if (fail)
            {
                pending!.Fail(new NSGetterRuntimeError("initializer failed"));
                Assert.Catch<NSGetterRuntimeError>(() => task.GetAwaiter().GetResult());
                Assert.AreEqual(2, immediateCalls);
                Assert.AreEqual(2, deferredCalls, "A failed initializer must not evaluate the enclosing expression's next operand.");
                return;
            }
            pending!.Complete(20);
            Assert.IsFalse(task.IsCompleted);
            Assert.AreEqual(3, deferredCalls);
            Assert.AreEqual(2, immediateCalls);
            pending!.Complete(30);
            Assert.AreEqual(62, Convert.ToInt32(task.GetAwaiter().GetResult()));
            Assert.AreEqual(2, immediateCalls);

            AssignInstruction SetField(string key, Pointer value) => new()
            {
                type = InstructionKind.Assign,
                operatorValue = "=",
                pointer = value,
                target = new WriteTarget { pointer = Key(Variable("initialized"), key), typeInfo = IntType(), writability = WritabilityKind.Session },
            };
        }

        [Test]
        public void InvokeAsync_TwoDeferredCallsResumeLeftToRightExactlyOnce()
        {
            FunctionMember native = NativeFunction("fn-native", "Fetch", deferred: true);
            Pointer first = Call(native.id, "fetch-first");
            Pointer second = Call(native.id, "fetch-second");
            NSFunctionMember function = ScriptFunction(
                "fn-deferred-script",
                "ComputeLater",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Add(first, second))));
            NeoClient client = BuildClient(
                new JsonMember[] { native, function },
                ReceiverClass(("Fetch", native.id), ("ComputeLater", function.id)));
            int invocationCount = 0;
            NeoDeferredFunction<int>? firstPending = null;
            NeoDeferredFunction<int>? secondPending = null;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [native.id] = (_, _, _, _, deferred) =>
                    {
                        invocationCount++;
                        var typed = NeoDeferredFunction<int>.From(deferred);
                        if (invocationCount == 1)
                            firstPending = typed;
                        else
                            secondPending = typed;
                    },
                });
            var node = new NeoMemberNSFunction(client, function, null);

            Task<object?> task = node.InvokeAsync(
                "receiver-value",
                Array.Empty<object?>());

            Assert.IsFalse(task.IsCompleted);
            Assert.AreEqual(1, invocationCount);
            Assert.IsNotNull(firstPending);
            firstPending!.Complete(10);
            Assert.AreEqual(2, invocationCount);
            Assert.IsNotNull(secondPending);
            Assert.IsFalse(task.IsCompleted);
            secondPending!.Complete(20);

            Assert.AreEqual(30L, Convert.ToInt64(task.GetAwaiter().GetResult()));
            Assert.AreEqual(2, invocationCount, "Resuming must not replay either call site.");
        }

        [Test]
        public void InvokeAsync_NestedDeferredNSFunctionResumesOuterTask()
        {
            FunctionMember native = NativeFunction("fn-native", "Fetch", deferred: true);
            NSFunctionMember inner = ScriptFunction(
                "fn-inner-deferred",
                "InnerDeferred",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Call(native.id, "nested-native"))));
            NSFunctionMember outer = ScriptFunction(
                "fn-outer-deferred",
                "OuterDeferred",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Call(inner.id, "nested-script"))));
            NeoClient client = BuildClient(
                new JsonMember[] { native, inner, outer },
                ReceiverClass(
                    ("Fetch", native.id),
                    ("InnerDeferred", inner.id),
                    ("OuterDeferred", outer.id)));
            NeoDeferredFunction<int>? pending = null;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [native.id] = (_, _, _, _, deferred) =>
                        pending = NeoDeferredFunction<int>.From(deferred),
                });
            var node = new NeoMemberNSFunction(client, outer, null);

            Task<object?> task = node.InvokeAsync(
                "receiver-value",
                Array.Empty<object?>());

            Assert.IsFalse(task.IsCompleted);
            Assert.IsNotNull(pending);
            pending!.Complete(41);
            Assert.AreEqual(41L, Convert.ToInt64(task.GetAwaiter().GetResult()));
        }

        [Test]
        public void InvokeAsync_NestedDeferredNSFunctionInlineCompletionReturnsCompletedTask()
        {
            FunctionMember native = NativeFunction("fn-native", "Fetch", deferred: true);
            NSFunctionMember inner = ScriptFunction(
                "fn-inner-inline",
                "InnerInline",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Call(native.id, "inline-native"))));
            NSFunctionMember outer = ScriptFunction(
                "fn-outer-inline",
                "OuterInline",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Call(inner.id, "inline-script"))));
            NeoClient client = BuildClient(
                new JsonMember[] { native, inner, outer },
                ReceiverClass(
                    ("Fetch", native.id),
                    ("InnerInline", inner.id),
                    ("OuterInline", outer.id)));
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [native.id] = (_, _, _, _, deferred) =>
                        NeoDeferredFunction<int>.From(deferred)
                            .Complete(43),
                });
            var node = new NeoMemberNSFunction(client, outer, null);

            Task<object?> task = node.InvokeAsync(
                "receiver-value",
                Array.Empty<object?>());

            Assert.IsTrue(task.IsCompleted);
            Assert.AreEqual(43L, Convert.ToInt64(task.GetAwaiter().GetResult()));
        }

        [Test]
        public void Invoke_ImmediateNSFunctionRejectsDeferredNativeModeBeforeInvoker()
        {
            FunctionMember native = NativeFunction("fn-native", "Fetch", deferred: true);
            NSFunctionMember function = ScriptFunction(
                "fn-invalid-mode",
                "InvalidMode",
                deferred: false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Call(native.id, "invalid-deferred-call"))));
            NeoClient client = BuildClient(
                new JsonMember[] { native, function },
                ReceiverClass(("Fetch", native.id), ("InvalidMode", function.id)));
            int invocationCount = 0;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [native.id] = (_, _, _, _, _) => invocationCount++,
                });
            var node = new NeoMemberNSFunction(client, function, null);

            NeoDeferredFunctionRuntimeError error =
                Assert.Throws<NeoDeferredFunctionRuntimeError>(() =>
                    node.Invoke("receiver-value", Array.Empty<object?>()))!;

            StringAssert.Contains("deferred-mode mismatch", error.Message);
            StringAssert.Contains("stale/corrupt", error.Message);
            Assert.AreEqual(0, invocationCount);
        }

        [Test]
        public void DirectDeferredNativeCallRejectsImmediateSignature()
        {
            FunctionMember native = NativeFunction(
                "fn-immediate-native",
                "ImmediateNative",
                deferred: false);
            NeoClient client = BuildClient(
                new JsonMember[] { native },
                ReceiverClass(("ImmediateNative", native.id)));
            int invocationCount = 0;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [native.id] = (_, _, _, _, _) => invocationCount++,
                });

            Task<int> task = client.InvokeDeferredNativeFunction<int>(
                native.id,
                receiver: null,
                args: Array.Empty<object?>());
            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                task.GetAwaiter().GetResult())!;

            StringAssert.Contains("Function 'ImmediateNative'", error.Message);
            StringAssert.Contains("deferred-mode mismatch", error.Message);
            StringAssert.Contains("stale/corrupt", error.Message);
            Assert.AreEqual(0, invocationCount);
        }

        [Test]
        public void InvokeAsync_ClientDisposeCancelsPendingContinuation()
        {
            FunctionMember native = NativeFunction("fn-native", "Fetch", deferred: true);
            NSFunctionMember function = ScriptFunction(
                "fn-deferred-script",
                "ComputeLater",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Call(native.id, "fetch"))));
            NeoClient client = BuildClient(
                new JsonMember[] { native, function },
                ReceiverClass(("Fetch", native.id), ("ComputeLater", function.id)));
            NeoDeferredFunction<int>? pending = null;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [native.id] = (_, _, _, _, deferred) =>
                        pending = NeoDeferredFunction<int>.From(deferred),
                });
            var node = new NeoMemberNSFunction(client, function, null);
            Task<object?> task = node.InvokeAsync(
                "receiver-value",
                Array.Empty<object?>());

            client.Dispose();

            Assert.IsNotNull(pending);
            Assert.IsTrue(pending!.CancellationToken.IsCancellationRequested);
            Assert.IsTrue(task.IsCanceled);
            Assert.Throws<ObjectDisposedException>(() => pending.Complete(1));
        }

        [Test]
        public void Construction_RejectsNSFunctionOverrideThatRepeatsSignature()
        {
            NSFunctionMember baseFunction = ScriptFunction(
                "fn-base",
                "Compute",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(Number(1))));
            NSFunctionMember invalidOverride = ScriptFunction(
                "fn-invalid",
                "Compute",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(IntType(), Array.Empty<FunctionArgumentTypeInfo>(), Return(Number(2))));
            invalidOverride.extendsMemberId = baseFunction.id;

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                BuildClient(
                    new JsonMember[] { baseFunction, invalidOverride },
                    ReceiverClass(("Compute", baseFunction.id))))!;

            StringAssert.Contains("must inherit returnTypeInfo", error.Message);
        }

        [Test]
        public void Construction_RejectsEmptyLocalCode()
        {
            NSFunctionMember function = ScriptFunction(
                "fn-empty",
                "Empty",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Number(1))));
            function.code = "   ";

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                BuildClient(
                    new JsonMember[] { function },
                    ReceiverClass(("Empty", function.id))))!;

            StringAssert.Contains("local code must not be empty", error.Message);
        }

        [Test]
        public void Construction_RejectsUnknownNonNullBodyMode()
        {
            NSFunctionMember function = ScriptFunction(
                "fn-body-mode",
                "BodyMode",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Return(Number(1))));
            function.DeclaredBodyMode = (NeoFunctionBodyKind)99;

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                BuildClient(
                    new JsonMember[] { function },
                    ReceiverClass(("BodyMode", function.id))))!;

            StringAssert.Contains("unsupported bodyMode ordinal '99'", error.Message);
        }

        [Test]
        public void Construction_RejectsStaleStructuredArgumentType()
        {
            FunctionArgumentTypeInfo declared = Argument("Target", MemberKind.Class);
            declared.classId = "class-a";
            FunctionArgumentTypeInfo compiled = Argument("Target", MemberKind.Class);
            compiled.classId = "class-b";
            NSFunctionMember function = ScriptFunction(
                "fn-stale-argument",
                "StaleArgument",
                false,
                IntType(),
                new[] { declared },
                Action(
                    IntType(),
                    new[] { compiled },
                    Return(Number(1))));

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                BuildClient(
                    new JsonMember[] { function },
                    ReceiverClass(("StaleArgument", function.id))))!;

            StringAssert.Contains("argument 0 type does not match", error.Message);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InsertRetainsReceiverBeforeArgumentChangesItsPath(bool deferred)
        {
            var entry = new IntMember { id = "insert-entry", kind = MemberKind.Int, Requirement = NeoMemberRequirementKind.Required };
            var items = new ListMember
            {
                id = "insert-items",
                name = "Items",
                kind = MemberKind.List,
                entryMemberId = entry.id,
                Storage = NeoMemberStorage.Session,
                Requirement = NeoMemberRequirementKind.Required,
            };
            var change = NativeFunction("insert-change", "Change", deferred);
            var function = ScriptFunction("insert-receiver", "InsertReceiver", deferred,
                IntType(), Array.Empty<FunctionArgumentTypeInfo>(), LoopAction(
                    new CollectionCallInstruction
                    {
                        type = InstructionKind.CollectionCall,
                        mutation = CollectionMutationKind.Insert,
                        target = new WriteTarget
                        {
                            pointer = new KeyOfPointer
                            {
                                type = PointerKind.KeyOf,
                                keyOf = new KeyOf { pointer = Reference("receiver-value"), key = Text("Items") },
                                memberId = items.id,
                            },
                            typeInfo = ListType(IntType()),
                            writability = WritabilityKind.Session,
                        },
                        args = new Pointer[] { Number(0), Call(change.id, "insert-change-call") },
                    },
                    Return(Number(0))));
            using var client = BuildClient(new JsonMember[] { entry, items, change, function },
                ReceiverClass(("Items", items.id), ("Change", change.id), ("InsertReceiver", function.id)));
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Items"] = "first-list";
            client.SetWritableValue(NeoValueOwnership.Session, receiver);
            client.SetWritableValue(NeoValueOwnership.Session, new ArrayMemberValue { id = "first-list", value = new[] { "first-entry" } });
            client.SetWritableValue(NeoValueOwnership.Session, new ArrayMemberValue { id = "second-list", value = new[] { "second-entry" } });
            client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = "first-entry", value = 1 });
            client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = "second-entry", value = 2 });
            void ChangePath()
            {
                var next = ObjectValue("receiver-value", "receiver-class");
                next.value!["Items"] = "second-list";
                client.SetWritableValue(NeoValueOwnership.Session, next);
            }
            NeoDeferredFunction<int>? pending = null;
            if (deferred)
                client.RegisterDeferredNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [change.id] = (_, _, _, _, handle) =>
                    {
                        ChangePath();
                        pending = NeoDeferredFunction<int>.From(handle);
                    },
                });
            else
                client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    [change.id] = (_, _, _, _) =>
                    {
                        ChangePath();
                        return 9;
                    },
                });
            var node = new NeoMemberNSFunction(client, function, null);
            Task<object?> task = deferred
                ? node.InvokeAsync("receiver-value", Array.Empty<object?>())
                : Task.FromResult(node.Invoke("receiver-value", Array.Empty<object?>()));
            if (deferred)
            {
                Assert.IsFalse(task.IsCompleted);
                pending!.Complete(9);
            }
            task.GetAwaiter().GetResult();
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, "first-list", out ArrayMemberValue? first));
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, "second-list", out ArrayMemberValue? second));
            Assert.AreEqual(2, first!.value!.Length);
            Assert.AreEqual(1, second!.value!.Length);
        }

        [Test]
        public void InsertRejectsClassAlreadyOwnedAtTheInsertionIndex()
        {
            var classType = new ClassTypeInfo { type = MemberKind.Class, classId = "receiver-class", required = true };
            var entry = new ClassMember { id = "insert-class-entry", kind = MemberKind.Class, DeclaredClassId = "receiver-class" };
            var items = new ListMember
            {
                id = "insert-owned-items",
                name = "Items",
                kind = MemberKind.List,
                entryMemberId = entry.id,
                Storage = NeoMemberStorage.Session,
                Requirement = NeoMemberRequirementKind.Required,
            };
            var function = ScriptFunction("insert-owned", "InsertOwned", false,
                IntType(), Array.Empty<FunctionArgumentTypeInfo>(), LoopAction(
                    new CollectionCallInstruction
                    {
                        type = InstructionKind.CollectionCall,
                        mutation = CollectionMutationKind.Insert,
                        target = new WriteTarget
                        {
                            pointer = Reference("owned-list"),
                            typeInfo = ListType(classType),
                            writability = WritabilityKind.Session,
                        },
                        args = new Pointer[] { Number(0), Reference("owned-item") },
                    },
                    Return(Number(0))));
            using var client = BuildClient(new JsonMember[] { entry, items, function },
                ReceiverClass(("Items", items.id), ("InsertOwned", function.id)));
            var receiver = ObjectValue("receiver-value", "receiver-class");
            receiver.value!["Items"] = "owned-list";
            client.SetWritableValue(NeoValueOwnership.Session, receiver);
            client.SetWritableValue(NeoValueOwnership.Session, new ArrayMemberValue { id = "owned-list", value = new[] { "owned-item" } });
            client.SetWritableValue(NeoValueOwnership.Session, ObjectValue("owned-item", "receiver-class"));
            var error = Assert.Catch<NSGetterRuntimeError>(() =>
                new NeoMemberNSFunction(client, function, null).Invoke("receiver-value", Array.Empty<object?>()))!;
            StringAssert.Contains("already owned", error.Message);
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, "owned-list", out ArrayMemberValue? list));
            CollectionAssert.AreEqual(new[] { "owned-item" }, list!.value);
        }

        [Test]
        public void Invoke_ForLoopConsumesContinueAndBreakAtTheNearestLoop()
        {
            FunctionWithReturnType body = LoopAction(
                VariableDeclaration("sum", Number(0), IntType()),
                new ForInstruction
                {
                    type = InstructionKind.For,
                    initializer = LocalVariable("i", Number(0), IntType()),
                    condition = Compare(
                        OperatorKind.LessThan,
                        Variable("i"),
                        Number(6)),
                    iterator = AssignLocal(
                        "i",
                        Add(Variable("i"), Number(1)),
                        IntType()),
                    instructions = new Instruction[]
                    {
                        If(Compare(
                            OperatorKind.EqualTo,
                            Variable("i"),
                            Number(2)),
                            new ContinueInstruction
                            {
                                type = InstructionKind.Continue,
                            }),
                        If(Compare(
                            OperatorKind.EqualTo,
                            Variable("i"),
                            Number(5)),
                            new BreakInstruction
                            {
                                type = InstructionKind.Break,
                            }),
                        AssignLocal(
                            "sum",
                            Add(Variable("sum"), Variable("i")),
                            IntType()),
                    },
                },
                Return(Variable("sum")));
            NSFunctionMember function = ScriptFunction(
                "fn-for-loop",
                "ForLoop",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("ForLoop", function.id)));

            object? result = new NeoMemberNSFunction(client, function, null)
                .Invoke("receiver-value", Array.Empty<object?>());

            Assert.AreEqual(8L, Convert.ToInt64(result));
        }

        [Test]
        public void Invoke_PooledLoopBodyScopesUnwindOnBreakReturnAndThrow()
        {
            static ForInstruction CountTo(string id, int limit, params Instruction[] body) => new()
            {
                type = InstructionKind.For,
                initializer = LocalVariable(id, Number(0), IntType()),
                condition = Compare(OperatorKind.LessThan, Variable(id), Number(limit)),
                iterator = AssignLocal(id, Add(Variable(id), Number(1)), IntType()),
                instructions = body,
            };
            // Both bodies declare a local, so each runs in a pooled scope, and
            // the inner body's assignment lands in the function scope that
            // declared `sum`.
            NSFunctionMember nested = ScriptFunction(
                "fn-nested-loop-locals",
                "NestedLoopLocals",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                LoopAction(
                    VariableDeclaration("sum", Number(0), IntType()),
                    CountTo(
                        "i",
                        3,
                        VariableDeclaration("doubled", Add(Variable("i"), Variable("i")), IntType()),
                        CountTo(
                            "j",
                            2,
                            VariableDeclaration("inner", Add(Variable("doubled"), Variable("j")), IntType()),
                            If(Compare(OperatorKind.EqualTo, Variable("j"), Number(1)),
                                new BreakInstruction { type = InstructionKind.Break }),
                            AssignLocal("sum", Add(Variable("sum"), Variable("inner")), IntType())),
                        If(Compare(OperatorKind.EqualTo, Variable("i"), Number(2)),
                            Return(Variable("sum")))),
                    Return(Number(-1))));
            NSFunctionMember throwing = ScriptFunction(
                "fn-throwing-loop-locals",
                "ThrowingLoopLocals",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                TryAction(
                    IntType(),
                    VariableDeclaration("sum", Number(0), IntType()),
                    TryBlock(
                        new Instruction[]
                        {
                            CountTo(
                                "i",
                                3,
                                VariableDeclaration("next", Add(Variable("i"), Number(1)), IntType()),
                                If(Compare(OperatorKind.EqualTo, Variable("next"), Number(2)),
                                    Throw(Text("boom"))),
                                AssignLocal("sum", Add(Variable("sum"), Variable("next")), IntType())),
                        },
                        Catch("message", null, AssignLocal("sum", Add(Variable("sum"), Number(100)), IntType()))),
                    Return(Variable("sum"))));
            NeoClient client = BuildClient(
                new JsonMember[] { nested, throwing },
                ReceiverClass(("NestedLoopLocals", nested.id), ("ThrowingLoopLocals", throwing.id)));
            var nestedNode = new NeoMemberNSFunction(client, nested, null);
            var throwingNode = new NeoMemberNSFunction(client, throwing, null);

            for (int attempt = 0; attempt < 3; attempt++)
            {
                Assert.AreEqual(6L, Convert.ToInt64(nestedNode.Invoke("receiver-value", Array.Empty<object?>())));
                Assert.AreEqual(101L, Convert.ToInt64(throwingNode.Invoke("receiver-value", Array.Empty<object?>())));
            }
        }

        [Test]
        public void Invoke_ReentrantForLoopRunsKeepTheirOwnState()
        {
            // f(n) = the sum over i < n of 1 + f(n - 1): every recursive call
            // runs the same for instruction while its caller's run is open.
            FunctionArgumentTypeInfo argument = Argument("n", MemberKind.Int);
            CallFunctionPointer recurse = Call("fn-reentrant-loop", "recurse");
            recurse.args = new Pointer[] { Add(Variable("__arg_0__"), Number(-1)) };
            NSFunctionMember function = ScriptFunction(
                "fn-reentrant-loop",
                "ReentrantLoop",
                false,
                IntType(),
                new[] { argument },
                Action(
                    IntType(),
                    new[] { argument },
                    VariableDeclaration("total", Number(0), IntType()),
                    new ForInstruction
                    {
                        type = InstructionKind.For,
                        initializer = LocalVariable("i", Number(0), IntType()),
                        condition = Compare(OperatorKind.LessThan, Variable("i"), Variable("__arg_0__")),
                        iterator = AssignLocal("i", Add(Variable("i"), Number(1)), IntType()),
                        instructions = new Instruction[]
                        {
                            AssignLocal("total", Add(Add(Variable("total"), Number(1)), recurse), IntType()),
                        },
                    },
                    Return(Variable("total"))));
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("ReentrantLoop", function.id)));
            var node = new NeoMemberNSFunction(client, function, null);

            for (int attempt = 0; attempt < 2; attempt++)
                Assert.AreEqual(15L, Convert.ToInt64(node.Invoke("receiver-value", new object?[] { 3 })));
        }

        [Test]
        public void ArrayLiteralComparand_ComparesByValue()
        {
            using var client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var context = new NSGetterEvaluator.Context(client, null, null);
            ValuePointer need = Literal(EnumType("kind"), new JArray("need"));
            OperationPointer isNeed = EqualTo(Variable("kind"), need);
            var scope = new NeoScriptScope(1);
            foreach (string kind in new[] { "need", "like", "need" })
            {
                scope["kind"] = new object?[] { kind };
                Assert.That(NSGetterEvaluator.EvaluatePointer(isNeed, scope, context), Is.EqualTo(kind == "need"));
            }
        }

        [Test]
        public void Invoke_ForEachRejectsLocalClear()
        {
            CollectionTypeInfo listType = ListType(IntType());
            FunctionWithReturnType body = LoopAction(
                VariableDeclaration(
                    "items",
                    List(Number(1), Number(2), Number(3)),
                    listType),
                VariableDeclaration("sum", Number(0), IntType()),
                new ForEachInstruction
                {
                    type = InstructionKind.ForEach,
                    binding = new LoopBinding
                    {
                        id = "item",
                        typeInfo = IntType(),
                        isReadonly = true,
                        writability = WritabilityKind.ReadOnly,
                    },
                    collectionPointer = Variable("items"),
                    collectionTypeInfo = listType,
                    instructions = new Instruction[]
                    {
                        new CollectionCallInstruction
                        {
                            type = InstructionKind.CollectionCall,
                            target = new WriteTarget
                            {
                                pointer = Variable("items"),
                                typeInfo = listType,
                                writability = WritabilityKind.Local,
                            },
                            mutation = CollectionMutationKind.Clear,
                            args = Array.Empty<Pointer>(),
                        },
                        AssignLocal(
                            "sum",
                            Add(Variable("sum"), Variable("item")),
                            IntType()),
                    },
                },
                Return(Variable("sum")));
            NSFunctionMember function = ScriptFunction(
                "fn-foreach-snapshot",
                "ForEachSnapshot",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("ForEachSnapshot", function.id)));

            Assert.That(() => new NeoMemberNSFunction(client, function, null)
                .Invoke("receiver-value", Array.Empty<object?>()),
                Throws.Exception.With.Message.Contains("Collection was modified; enumeration operation may not execute."));
        }

        [Test]
        public void Invoke_LocalStringNamingARowStaysAString()
        {
            CollectionTypeInfo listType = ListType(StringType());
            CollectionTypeInfo dictionaryType = DictionaryType(StringType());
            VariablePointer ids = Variable("ids");
            FunctionWithReturnType body = LoopAction(
                VariableDeclaration("ids", List(), listType),
                new CollectionCallInstruction
                {
                    type = InstructionKind.CollectionCall,
                    target = new WriteTarget { pointer = ids, typeInfo = listType, writability = WritabilityKind.Local },
                    mutation = CollectionMutationKind.Add,
                    args = new Pointer[] { Text("other-row") },
                },
                VariableDeclaration("byKey", Dictionary(dictionaryType, ("k", "other-row")), dictionaryType),
                VariableDeclaration("hits", Number(0), IntType()),
                If(
                    Compare(OperatorKind.EqualTo, new KeyOfPointer { type = PointerKind.KeyOf, keyOf = new KeyOf { pointer = ids, key = Number(0) } }, Text("other-row")),
                    AssignLocal("hits", Add(Variable("hits"), Number(1)), IntType())),
                If(
                    Compare(OperatorKind.EqualTo, Key(Variable("byKey"), "k"), Text("other-row")),
                    AssignLocal("hits", Add(Variable("hits"), Number(10)), IntType())),
                new ForEachInstruction
                {
                    type = InstructionKind.ForEach,
                    binding = new LoopBinding
                    {
                        id = "id",
                        typeInfo = StringType(),
                        isReadonly = true,
                        writability = WritabilityKind.ReadOnly,
                    },
                    collectionPointer = ids,
                    collectionTypeInfo = listType,
                    instructions = new Instruction[]
                    {
                        If(
                            Compare(OperatorKind.EqualTo, Variable("id"), Text("other-row")),
                            AssignLocal("hits", Add(Variable("hits"), Number(100)), IntType())),
                    },
                },
                new CollectionCallInstruction
                {
                    type = InstructionKind.CollectionCall,
                    target = new WriteTarget { pointer = ids, typeInfo = listType, writability = WritabilityKind.Local },
                    mutation = CollectionMutationKind.Remove,
                    args = new Pointer[] { Text("other-row") },
                },
                Return(Add(
                    Variable("hits"),
                    Multiply(
                        new FunctionPointer
                        {
                            type = PointerKind.Function,
                            function = new CountFunction
                            {
                                type = FunctionKind.Count,
                                info = new FunctionCollectionOptionalBoolInfo { collectionPointer = ids },
                            },
                        },
                        Number(1000)))));
            NSFunctionMember function = ScriptFunction(
                "fn-local-string-ids",
                "LocalStringIds",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            using NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("LocalStringIds", function.id)));
            client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = "other-row", value = 7 });

            object? result = new NeoMemberNSFunction(client, function, null)
                .Invoke("receiver-value", Array.Empty<object?>());

            // Index read, Dictionary read, and foreach see the string; Remove empties the list.
            Assert.AreEqual(111L, Convert.ToInt64(result));
        }

        [Test]
        public void Invoke_CallerStringNamingARowStaysAString()
        {
            var ids = new FunctionArgumentTypeInfo { name = "ids", type = MemberKind.List, required = true, entryTypeInfo = StringType() };
            var byKey = new FunctionArgumentTypeInfo { name = "byKey", type = MemberKind.Dictionary, required = true, entryTypeInfo = StringType() };
            FunctionArgumentTypeInfo[] arguments = { ids, byKey };
            FunctionWithReturnType body = Action(
                IntType(),
                arguments,
                VariableDeclaration("hits", Number(0), IntType()),
                If(
                    Compare(OperatorKind.EqualTo, new KeyOfPointer { type = PointerKind.KeyOf, keyOf = new KeyOf { pointer = Variable("__arg_0__"), key = Number(0) } }, Text("other-row")),
                    AssignLocal("hits", Add(Variable("hits"), Number(1)), IntType())),
                If(
                    Compare(OperatorKind.EqualTo, Key(Variable("__arg_1__"), "k"), Text("other-row")),
                    AssignLocal("hits", Add(Variable("hits"), Number(10)), IntType())),
                new ForEachInstruction
                {
                    type = InstructionKind.ForEach,
                    binding = new LoopBinding
                    {
                        id = "id",
                        typeInfo = StringType(),
                        isReadonly = true,
                        writability = WritabilityKind.ReadOnly,
                    },
                    collectionPointer = Variable("__arg_0__"),
                    collectionTypeInfo = ListType(StringType()),
                    instructions = new Instruction[]
                    {
                        If(
                            Compare(OperatorKind.EqualTo, Variable("id"), Text("other-row")),
                            AssignLocal("hits", Add(Variable("hits"), Number(100)), IntType())),
                    },
                },
                Return(Variable("hits")));
            NSFunctionMember function = ScriptFunction("fn-caller-string-ids", "CallerStringIds", false, IntType(), arguments, body);
            using NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("CallerStringIds", function.id)));
            client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = "other-row", value = 7 });

            object? result = new NeoMemberNSFunction(client, function, null).Invoke(
                "receiver-value",
                new object?[] { new[] { "other-row" }, new Dictionary<string, string> { ["k"] = "other-row" } });

            // Index read, Dictionary read, and foreach see the caller's strings.
            Assert.AreEqual(111L, Convert.ToInt64(result));
        }

        [Test]
        public void Invoke_LiteralStringNamingARowStaysAString([Values(false, true)] bool generic)
        {
            // A generic entry type binds at runtime, so the literal's own type says nothing.
            TypeInfo entryType = generic
                ? new GenericTypeInfo { type = MemberKind.Generic, required = true, ownerClassId = "receiver-class", genericParamId = "t" }
                : StringType();
            var literal = new ListLiteralPointer { type = PointerKind.ListLiteral, typeInfo = ListType(entryType), entries = new Pointer[] { Text("other-row") } };
            NSFunctionMember function = ScriptFunction(
                "fn-literal-string-ids",
                "LiteralStringIds",
                false,
                StringType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                LoopAction(
                    StringType(),
                    VariableDeclaration("ids", literal, ListType(entryType)),
                    Return(new KeyOfPointer { type = PointerKind.KeyOf, keyOf = new KeyOf { pointer = Variable("ids"), key = Number(0) } })));
            using NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("LiteralStringIds", function.id)));
            client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = "other-row", value = 7 });

            Assert.AreEqual("other-row", new NeoMemberNSFunction(client, function, null)
                .Invoke("receiver-value", Array.Empty<object?>()));
        }

        [Test]
        public void Invoke_ReusedForEachIteratesOnlyTheCurrentRunsEntries()
        {
            CollectionTypeInfo listType = ListType(IntType());
            FunctionArgumentTypeInfo argument = Argument("items", MemberKind.List);
            argument.entryTypeInfo = IntType();
            NSFunctionMember function = ScriptFunction(
                "fn-foreach-reused", "ForEachReused", false, IntType(), new[] { argument },
                Action(IntType(), new[] { argument },
                    VariableDeclaration("sum", Number(0), IntType()),
                    new ForEachInstruction
                    {
                        type = InstructionKind.ForEach,
                        binding = new LoopBinding
                        {
                            id = "item",
                            typeInfo = IntType(),
                            isReadonly = true,
                            writability = WritabilityKind.ReadOnly,
                        },
                        collectionPointer = Variable("__arg_0__"),
                        collectionTypeInfo = listType,
                        instructions = new Instruction[]
                        {
                            AssignLocal(
                                "sum",
                                Add(Variable("sum"), Variable("item")),
                                IntType()),
                        },
                    },
                    Return(Variable("sum"))));
            using NeoClient client = BuildClient(
                new JsonMember[] { function }, ReceiverClass((function.name, function.id)));
            var node = new NeoMemberNSFunction(client, function, null);

            // The second and third runs reuse the first run's larger snapshot buffer.
            Assert.AreEqual(6L, Convert.ToInt64(node.Invoke("receiver-value", new object?[] { new object?[] { 1, 2, 3 } })));
            Assert.AreEqual(4L, Convert.ToInt64(node.Invoke("receiver-value", new object?[] { new object?[] { 4 } })));
            Assert.AreEqual(0L, Convert.ToInt64(node.Invoke("receiver-value", new object?[] { Array.Empty<object?>() })));
        }

        [Test]
        public void AddingToASharedEmptyArrayLeavesOtherEmptyListsEmpty()
        {
            FunctionArgumentTypeInfo argument = Argument("items", MemberKind.List);
            argument.entryTypeInfo = IntType();
            CollectionTypeInfo listType = ListType(IntType());
            FunctionWithReturnType body = Action(IntType(), new[] { argument },
                VariableDeclaration("held", Variable("__arg_0__"), listType),
                new CollectionCallInstruction
                {
                    type = InstructionKind.CollectionCall,
                    mutation = CollectionMutationKind.Add,
                    target = new WriteTarget { pointer = Variable("held"), typeInfo = listType, writability = WritabilityKind.Local },
                    args = new[] { Number(1) },
                },
                Return(new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new CountFunction
                    {
                        type = FunctionKind.Count,
                        info = new FunctionCollectionOptionalBoolInfo { collectionPointer = Variable("held") },
                    },
                }));
            using NeoClient client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            foreach (object?[] empty in new[] { Array.Empty<object?>(), Array.Empty<string>() })
                for (int run = 0; run < 2; run++)
                    Assert.That(NSGetterEvaluator.Evaluate(body, ctx, new object?[] { empty }), Is.EqualTo(1d), $"{empty.GetType()}, run {run}");
        }

        [Test]
        public void AGenericBindingTypesItsOwnListForASharedEmptyArray()
        {
            using NeoClient client = BuildClient(Array.Empty<JsonMember>(), ReceiverClass());
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            ctx.BindFunctionTypeArguments(new TypeInfo[] { ListType(IntType()) });
            var parameter = new FunctionGenericTypeInfo { type = MemberKind.Generic, required = true, ownerMemberId = "caller", index = 0 };
            foreach (object?[] empty in new[] { Array.Empty<object?>(), Array.Empty<string>() })
            {
                object bound = NSGetterEvaluator.CoerceNumericBinding(empty, parameter, "items", ctx)!;
                Assert.That(NSGetterEvaluator.SequenceType(bound, client), Is.Not.Null, empty.GetType().Name);
                Assert.That(NSGetterEvaluator.SequenceType(empty, client), Is.Null, empty.GetType().Name);
            }
        }

        [Test]
        public void Invoke_ForEachDictionaryKeepsInsertionOrder()
        {
            PrimitiveTypeInfo stringType = StringType();
            CollectionTypeInfo dictionaryType = DictionaryType(stringType);
            FunctionWithReturnType body = LoopAction(
                stringType,
                VariableDeclaration("seen", Text(""), stringType),
                new ForEachInstruction
                {
                    type = InstructionKind.ForEach,
                    binding = new LoopBinding
                    {
                        id = "item",
                        typeInfo = stringType,
                        isReadonly = true,
                        writability = WritabilityKind.ReadOnly,
                    },
                    collectionPointer = Dictionary(
                        dictionaryType,
                        ("10", "A"),
                        ("2", "B"),
                        ("a", "C"),
                        ("01", "D"),
                        ("4294967294", "E"),
                        ("4294967295", "F"),
                        ("0", "G")),
                    collectionTypeInfo = dictionaryType,
                    instructions = new Instruction[]
                    {
                        AssignLocal(
                            "seen",
                            Add(Variable("seen"), Variable("item")),
                            stringType),
                    },
                },
                Return(Variable("seen")));
            NSFunctionMember function = ScriptFunction(
                "fn-foreach-insertion-order",
                "ForEachInsertionOrder",
                false,
                stringType,
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("ForEachInsertionOrder", function.id)));

            object? result = new NeoMemberNSFunction(client, function, null)
                .Invoke("receiver-value", Array.Empty<object?>());

            // Integer-like keys keep their place, as in .NET (#2451).
            Assert.AreEqual("ABCDEFG", result);
        }

        [Test]
        public void Invoke_ForEachLookupReadsLiveTargetAfterSessionShadowRemoval()
        {
            var entryReference = new ReferenceTypeInfo
            {
                type = MemberKind.Reference,
                required = true,
                targetTypeInfo = IntType(),
            };
            LookupTypeInfo lookupType = LookupType(entryReference);
            FunctionMember removeShadow = NativeFunction(
                "fn-remove-lookup-shadow",
                "RemoveLookupShadow",
                deferred: false);
            FunctionWithReturnType body = LoopAction(
                VariableDeclaration("seen", Number(0), IntType()),
                new ForEachInstruction
                {
                    type = InstructionKind.ForEach,
                    binding = new LoopBinding
                    {
                        id = "item",
                        typeInfo = entryReference,
                        isReadonly = true,
                        writability = WritabilityKind.ReadOnly,
                    },
                    collectionPointer = Reference(LookupSelectorValueId),
                    collectionTypeInfo = lookupType,
                    instructions = new Instruction[]
                    {
                        AssignLocal(
                            "seen",
                            Add(
                                Multiply(Variable("seen"), Number(10)),
                                new DerefPointer { type = PointerKind.Deref, pointer = Variable("item") }),
                            IntType()),
                        new FunctionCallInstruction
                        {
                            type = InstructionKind.FunctionCall,
                            call = Call(
                                removeShadow.id,
                                "remove-lookup-shadow"),
                        },
                    },
                },
                Return(Variable("seen")));
            NSFunctionMember function = ScriptFunction(
                "fn-foreach-lookup-overlay",
                "ForEachLookupOverlay",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildLookupOverlayClient(
                removeShadow,
                function);
            int removalCalls = 0;
            client.RegisterNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    [removeShadow.id] = (currentClient, _, _, _) =>
                    {
                        removalCalls++;
                        currentClient.RemoveWritableValueAndDescendantsIfUnlinked(
                            NeoValueOwnership.Session,
                            LookupTargetValueId,
                            new IntMember { id = "lookup-target-removal" });
                        return 0;
                    },
                });

            object? result = new NeoMemberNSFunction(client, function, null)
                .Invoke("receiver-value", Array.Empty<object?>());

            // P112 lookups snapshot references, whose reads follow the live row.
            // Removing the Session shadow exposes the still-owned authored value.
            Assert.AreEqual(91L, Convert.ToInt64(result));
            Assert.AreEqual(2, removalCalls);
            Assert.IsFalse(client.HasWritableValue(
                NeoValueOwnership.Session,
                LookupTargetValueId));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Asset,
                LookupTargetValueId,
                out NumberMemberValue? authored));
            Assert.AreEqual(1, authored!.value);
        }

        [Test]
        public void Invoke_LookupWherePredicateUsesSessionTargetOverlay()
        {
            NSFunctionMember function = LookupWhereOverlayFunction();
            NeoClient client = BuildLookupOverlayClient(function);

            object? result = new NeoMemberNSFunction(client, function, null)
                .Invoke("receiver-value", Array.Empty<object?>());

            Assert.AreEqual(2L, Convert.ToInt64(result));
        }

        [TestCase(NeoValueOwnership.Session, true)]
        [TestCase(NeoValueOwnership.Save, true)]
        [TestCase(NeoValueOwnership.Session, false)]
        [TestCase(NeoValueOwnership.Save, false)]
        public void Invoke_LookupReferenceRequiresLiveSourceMembership(NeoValueOwnership ownership, bool remove)
        {
            NSFunctionMember function = LookupWhereOverlayFunction();
            NeoClient client = BuildLookupOverlayClient(function);
            client.SetWritableValue(
                ownership,
                new ArrayMemberValue
                {
                    id = LookupSourceListValueId,
                    value = remove ? Array.Empty<string>() : new[] { LookupTargetValueId },
                    createdAt = "x",
                    updatedAt = "x",
                });

            if (!remove)
            {
                Assert.AreEqual(2L, Convert.ToInt64(new NeoMemberNSFunction(client, function, null)
                    .Invoke("receiver-value", Array.Empty<object?>())));
                return;
            }
            var error = Assert.Catch<NSGetterRuntimeError>(() =>
                new NeoMemberNSFunction(client, function, null)
                    .Invoke("receiver-value", Array.Empty<object?>()));

            StringAssert.Contains("no longer exists", error!.Message);
        }

        private static NSFunctionMember LookupWhereOverlayFunction()
        {
            var predicate = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[]
                {
                    // P112 §3.1: a Lookup over a scalar list selects references.
                    Parameter("entry", new ReferenceTypeInfo
                    {
                        type = MemberKind.Reference,
                        required = true,
                        targetTypeInfo = IntType(),
                    }),
                },
                instructions = new Instruction[]
                {
                    Return(EqualTo(
                        new DerefPointer
                        {
                            type = PointerKind.Deref,
                            pointer = Variable("entry"),
                        },
                        Number(9))),
                },
                typeInfo = BoolType(),
            };
            var where = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new WhereFunction
                {
                    type = FunctionKind.Where,
                    info = new FunctionCollectionBoolInfo
                    {
                        collectionPointer = Reference(LookupSelectorValueId),
                        function = predicate,
                    },
                },
            };
            var count = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new CountFunction
                {
                    type = FunctionKind.Count,
                    info = new FunctionCollectionOptionalBoolInfo
                    {
                        collectionPointer = where,
                    },
                },
            };
            return ScriptFunction(
                "fn-lookup-where-overlay",
                "LookupWhereOverlay",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                LoopAction(Return(count)));
        }

        [Test]
        public void Invoke_ForEachCoercesExplicitIntBindingToDecimal()
        {
            PrimitiveTypeInfo decimalType = DecimalType();
            CollectionTypeInfo listType = ListType(IntType());
            FunctionWithReturnType body = LoopAction(
                decimalType,
                new ForEachInstruction
                {
                    type = InstructionKind.ForEach,
                    binding = new LoopBinding
                    {
                        id = "item",
                        typeInfo = decimalType,
                        isReadonly = true,
                        writability = WritabilityKind.ReadOnly,
                    },
                    collectionPointer = List(Number(42)),
                    collectionTypeInfo = listType,
                    instructions = new Instruction[]
                    {
                        Return(Variable("item")),
                    },
                },
                Return(Text("unreachable")));
            NSFunctionMember function = ScriptFunction(
                "fn-foreach-decimal-binding",
                "ForEachDecimalBinding",
                false,
                decimalType,
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("ForEachDecimalBinding", function.id)));

            object? result = new NeoMemberNSFunction(client, function, null)
                .Invoke("receiver-value", Array.Empty<object?>());

            Assert.AreEqual("42", result);
        }

        [Test]
        public void Invoke_ThrowEscapesNestedLoopsUnchanged()
        {
            CollectionTypeInfo listType = ListType(IntType());
            NSFunctionMember function = ScriptFunction(
                "fn-loop-throw",
                "LoopThrow",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                LoopAction(
                    new ForInstruction
                    {
                        type = InstructionKind.For,
                        initializer = LocalVariable("i", Number(0), IntType()),
                        condition = Compare(
                            OperatorKind.LessThan,
                            Variable("i"),
                            Number(1)),
                        iterator = AssignLocal(
                            "i",
                            Add(Variable("i"), Number(1)),
                            IntType()),
                        instructions = new Instruction[]
                        {
                            new ForEachInstruction
                            {
                                type = InstructionKind.ForEach,
                                binding = new LoopBinding
                                {
                                    id = "item",
                                    typeInfo = IntType(),
                                    isReadonly = true,
                                    writability = WritabilityKind.ReadOnly,
                                },
                                collectionPointer = List(Number(1)),
                                collectionTypeInfo = listType,
                                instructions = new Instruction[]
                                {
                                    new ThrowInstruction
                                    {
                                        type = InstructionKind.Throw,
                                        pointer = Text("nested loop failure"),
                                    },
                                },
                            },
                        },
                    },
                    Return(Number(0))));
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("LoopThrow", function.id)));

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                new NeoMemberNSFunction(client, function, null)
                    .Invoke("receiver-value", Array.Empty<object?>()))!;

            Assert.AreEqual("nested loop failure", error.Message);
        }

        [Test]
        public void Invoke_ForEachBindingRemainsReadOnlyWithStaleTargetStamp()
        {
            CollectionTypeInfo listType = ListType(IntType());
            NSFunctionMember function = ScriptFunction(
                "fn-foreach-readonly",
                "ForEachReadOnly",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                LoopAction(
                    new ForEachInstruction
                    {
                        type = InstructionKind.ForEach,
                        binding = new LoopBinding
                        {
                            id = "item",
                            typeInfo = IntType(),
                            isReadonly = true,
                            writability = WritabilityKind.ReadOnly,
                        },
                        collectionPointer = List(Number(1)),
                        collectionTypeInfo = listType,
                        instructions = new Instruction[]
                        {
                            // Deliberately lie in the target stamp. Runtime
                            // loop state must still enforce binding readonly.
                            AssignLocal("item", Number(2), IntType()),
                        },
                    },
                    Return(Number(0))));
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("ForEachReadOnly", function.id)));

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                new NeoMemberNSFunction(client, function, null)
                    .Invoke("receiver-value", Array.Empty<object?>()))!;

            StringAssert.Contains("read-only foreach iterator", error.Message);
        }

        [Test]
        public void Invoke_NestedForEachWithReusedBindingIdKeepsOuterBindingReadOnly()
        {
            CollectionTypeInfo listType = ListType(IntType());
            var inner = new ForEachInstruction
            {
                type = InstructionKind.ForEach,
                binding = new LoopBinding
                {
                    id = "item",
                    typeInfo = IntType(),
                    isReadonly = true,
                    writability = WritabilityKind.ReadOnly,
                },
                collectionPointer = List(Number(2)),
                collectionTypeInfo = listType,
                instructions = Array.Empty<Instruction>(),
            };
            NSFunctionMember function = ScriptFunction(
                "fn-nested-foreach-readonly",
                "NestedForEachReadOnly",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                LoopAction(
                    new ForEachInstruction
                    {
                        type = InstructionKind.ForEach,
                        binding = new LoopBinding
                        {
                            id = "item",
                            typeInfo = IntType(),
                            isReadonly = true,
                            writability = WritabilityKind.ReadOnly,
                        },
                        collectionPointer = List(Number(1)),
                        collectionTypeInfo = listType,
                        instructions = new Instruction[]
                        {
                            inner,
                            // Malformed nested IR reused the outer binding id.
                            // Finishing the inner loop must not remove the
                            // outer loop's runtime read-only registration.
                            AssignLocal("item", Number(3), IntType()),
                        },
                    },
                    Return(Number(0))));
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("NestedForEachReadOnly", function.id)));

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                new NeoMemberNSFunction(client, function, null)
                    .Invoke("receiver-value", Array.Empty<object?>()))!;

            StringAssert.Contains("read-only foreach iterator", error.Message);
        }

        [Test]
        public void Invoke_LoopBodyUsesAFreshChildScopeForEveryIteration()
        {
            FunctionWithReturnType body = LoopAction(
                new ForInstruction
                {
                    type = InstructionKind.For,
                    initializer = LocalVariable("i", Number(0), IntType()),
                    condition = Compare(
                        OperatorKind.LessThan,
                        Variable("i"),
                        Number(2)),
                    iterator = AssignLocal(
                        "i",
                        Add(Variable("i"), Number(1)),
                        IntType()),
                    instructions = new Instruction[]
                    {
                        If(
                            Compare(
                                OperatorKind.EqualTo,
                                Variable("i"),
                                Number(0)),
                            VariableDeclaration(
                                "bodyOnly",
                                Number(7),
                                IntType())),
                        If(
                            Compare(
                                OperatorKind.EqualTo,
                                Variable("i"),
                                Number(1)),
                            Return(Variable("bodyOnly"))),
                    },
                },
                Return(Number(0)));

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                InvokeTryBody(body, IntType()))!;

            StringAssert.Contains("bodyOnly", error.Message);
            StringAssert.Contains("not in scope", error.Message);
        }

        /// <summary>
        /// One host call can run any number of loop iterations across its
        /// nested calls; a night over a large garden is one such call.
        /// </summary>
        [Test]
        public void Invoke_NestedNSFunctionCallsHaveNoSharedIterationCap()
        {
            NSFunctionMember inner = ScriptFunction(
                "fn-loop-budget-inner",
                "LoopBudgetInner",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                LoopAction(
                    new ForInstruction
                    {
                        type = InstructionKind.For,
                        initializer = LocalVariable("i", Number(0), IntType()),
                        condition = Compare(
                            OperatorKind.LessThan,
                            Variable("i"),
                            Number(6000)),
                        iterator = AssignLocal(
                            "i",
                            Add(Variable("i"), Number(1)),
                            IntType()),
                        instructions = Array.Empty<Instruction>(),
                    },
                    Return(Number(0))));
            NSFunctionMember outer = ScriptFunction(
                "fn-loop-budget-outer",
                "LoopBudgetOuter",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                LoopAction(
                    new FunctionCallInstruction
                    {
                        type = InstructionKind.FunctionCall,
                        call = Call(inner.id, "loop-budget-inner-first"),
                    },
                    new FunctionCallInstruction
                    {
                        type = InstructionKind.FunctionCall,
                        call = Call(inner.id, "loop-budget-inner-second"),
                    },
                    Return(Number(0))));
            NeoClient client = BuildClient(
                new JsonMember[] { inner, outer },
                ReceiverClass(
                    ("LoopBudgetInner", inner.id),
                    ("LoopBudgetOuter", outer.id)));

            Assert.AreEqual(0d, new NeoMemberNSFunction(client, outer, null)
                .Invoke("receiver-value", Array.Empty<object?>()));
        }

        [Test]
        public void Invoke_TrySkipsUnavailableInvokersAndSanitizesHostExceptions()
        {
            FunctionMember native = NativeFunction(
                "fn-host-boundary",
                "HostBoundary",
                deferred: false);
            NSFunctionMember function = ScriptFunction(
                "fn-try-host-boundary",
                "TryHostBoundary",
                deferred: false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                TryAction(
                    IntType(),
                    TryBlock(
                        new Instruction[]
                        {
                            new FunctionCallInstruction
                            {
                                type = InstructionKind.FunctionCall,
                                call = Call(native.id, "host-boundary"),
                            },
                            Return(Number(0)),
                        },
                        Catch("message", null, Return(Number(1))))));
            NeoClient client = BuildClient(
                new JsonMember[] { native, function },
                ReceiverClass(
                    ("HostBoundary", native.id),
                    ("TryHostBoundary", function.id)));
            NSGetterRuntimeError unavailable =
                Assert.Catch<NSGetterRuntimeError>(() =>
                    new NeoMemberNSFunction(client, function, null)
                        .Invoke("receiver-value", Array.Empty<object?>()))!;
            StringAssert.Contains("requires constructing", unavailable.Message);

            var hostError = new InvalidOperationException("host failure");
            client.RegisterNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    [native.id] = (_, _, _, _) => throw hostError,
                });
            UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception, new System.Text.RegularExpressions.Regex("host failure"));
            Assert.AreEqual(1, Convert.ToInt32(new NeoMemberNSFunction(client, function, null)
                .Invoke("receiver-value", Array.Empty<object?>())));
        }

        [Test]
        public void Invoke_TryDoesNotCatchCalledBodyValidationFailures()
        {
            FunctionWithReturnType futureRevision = Action(
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Return(Number(0)));
            futureRevision.compilerRevision = FunctionWithReturnType.CurrentCompilerRevision + 1;
            AssertCalledValidationBypassesCatch(
                ScriptFunction(
                    "fn-future-revision-callee",
                    "FutureRevisionCallee",
                    false,
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    futureRevision),
                "this SDK executes only revision "
                    + FunctionWithReturnType.CurrentCompilerRevision);

            CollectionTypeInfo listType = ListType(IntType());
            AssertCalledValidationBypassesCatch(
                ScriptFunction(
                    "fn-malformed-loop-callee",
                    "MalformedLoopCallee",
                    false,
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    LoopAction(
                        new ForEachInstruction
                        {
                            type = InstructionKind.ForEach,
                            binding = new LoopBinding
                            {
                                id = "item",
                                typeInfo = IntType(),
                                isReadonly = false,
                            },
                            collectionPointer = List(Number(1)),
                            collectionTypeInfo = listType,
                            instructions = Array.Empty<Instruction>(),
                        },
                        Return(Number(0)))),
                "foreach loop contains malformed metadata");

            AssertCalledValidationBypassesCatch(
                ScriptFunction(
                    "fn-malformed-switch-callee",
                    "MalformedSwitchCallee",
                    false,
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    SwitchAction(
                        Switch(
                            Number(1),
                            IntType(),
                            new[]
                            {
                                new SwitchSection
                                {
                                    labels = Array.Empty<Value>(),
                                    instructions = Array.Empty<Instruction>(),
                                },
                            }),
                        Return(Number(0)))),
                "malformed case section");

            AssertCalledValidationBypassesCatch(
                ScriptFunction(
                    "fn-malformed-try-callee",
                    "MalformedTryCallee",
                    false,
                    IntType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    TryAction(
                        IntType(),
                        new TryInstruction
                        {
                            type = InstructionKind.Try,
                            instructions = Array.Empty<Instruction>(),
                            catches = Array.Empty<CatchClause>(),
                        },
                        Return(Number(0)))),
                "missing its body or catch clauses");
        }

        [Test]
        public void Invoke_TryDoesNotCatchMalformedNestedControlFlowMetadata()
        {
            Instruction[] malformedInstructions =
            {
                Switch(
                    Number(1),
                    IntType(),
                    new[]
                    {
                        new SwitchSection
                        {
                            labels = Array.Empty<Value>(),
                            instructions = Array.Empty<Instruction>(),
                        },
                    }),
                new TryInstruction
                {
                    type = InstructionKind.Try,
                    instructions = Array.Empty<Instruction>(),
                    catches = Array.Empty<CatchClause>(),
                },
            };

            foreach (Instruction malformed in malformedInstructions)
            {
                FunctionWithReturnType body = TryAction(
                    IntType(),
                    TryBlock(
                        new[] { malformed },
                        Catch("message", null, Return(Number(1)))),
                    Return(Number(0)));

                Assert.Throws<NeoScriptPreExecutionValidationError>(() =>
                    InvokeTryBody(body, IntType()));
            }
        }

        [Test]
        public void Invoke_TryStillCatchesDeliberateCalledRuntimeErrors()
        {
            NSFunctionMember callee = ScriptFunction(
                "fn-called-runtime-error",
                "CalledRuntimeError",
                false,
                StringType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                Action(
                    StringType(),
                    Array.Empty<FunctionArgumentTypeInfo>(),
                    Throw(Text("called boom"))));
            NSFunctionMember caller = ScriptFunction(
                "fn-catch-called-runtime-error",
                "CatchCalledRuntimeError",
                false,
                StringType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                TryAction(
                    StringType(),
                    TryBlock(
                        new Instruction[]
                        {
                            new FunctionCallInstruction
                            {
                                type = InstructionKind.FunctionCall,
                                call = Call(callee.id, "called-runtime-error"),
                            },
                            Return(Text("wrong")),
                        },
                        Catch(
                            "message",
                            null,
                            Return(Variable("message"))))));
            NeoClient client = BuildClient(
                new JsonMember[] { callee, caller },
                ReceiverClass(
                    (callee.name, callee.id),
                    (caller.name, caller.id)));

            object? result = new NeoMemberNSFunction(client, caller, null)
                .Invoke("receiver-value", Array.Empty<object?>());

            Assert.AreEqual("called boom", result);
        }

        [Test]
        public void Invoke_TryCatchFiltersScopesAndSelectedCatchFailures()
        {
            object? result = InvokeTryBody(
                TryAction(
                    IntType(),
                    VariableDeclaration("count", Number(0), IntType()),
                    TryBlock(
                        new Instruction[]
                        {
                            AssignLocal("count", Number(2), IntType()),
                            Throw(Text("original")),
                        },
                        Catch(
                            "first",
                            Compare(
                                OperatorKind.EqualTo,
                                Variable("first"),
                                Text("other")),
                            AssignLocal("count", Number(99), IntType())),
                        Catch(
                            "selected",
                            Compare(
                                OperatorKind.EqualTo,
                                Variable("selected"),
                                Text("original")),
                            AssignLocal("count", Number(3), IntType())),
                        Catch(
                            "fallback",
                            null,
                            AssignLocal("count", Number(100), IntType()))),
                    Return(Variable("count"))),
                IntType());
            Assert.AreEqual(3L, Convert.ToInt64(result));

            result = InvokeTryBody(
                TryAction(
                    StringType(),
                    TryBlock(
                        new Instruction[] { Throw(Text("original")) },
                        Catch(
                            "filtered",
                            Compare(
                                OperatorKind.EqualTo,
                                Variable("missing"),
                                Text("never")),
                            Return(Text("wrong"))),
                        Catch(
                            "fallback",
                            null,
                            Return(Variable("fallback"))))),
                StringType());
            Assert.AreEqual("original", result);

            FunctionWithReturnType unmatched = TryAction(
                IntType(),
                TryBlock(
                    new Instruction[] { Throw(Text("original")) },
                    Catch(
                        "message",
                        Compare(
                            OperatorKind.EqualTo,
                            Variable("message"),
                            Text("different")),
                        Return(Number(1)))),
                Return(Number(0)));
            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                InvokeTryBody(unmatched, IntType()))!;
            Assert.AreEqual("original", error.Message);

            result = InvokeTryBody(
                TryAction(
                    StringType(),
                    TryBlock(
                        new Instruction[]
                        {
                            TryBlock(
                                new Instruction[] { Throw(Text("original")) },
                                Catch(
                                    "inner",
                                    Compare(
                                        OperatorKind.EqualTo,
                                        Variable("inner"),
                                        Text("original")),
                                    Throw(Text("selected"))),
                                Catch(
                                    "innerFallback",
                                    null,
                                    Return(Text("wrong")))),
                        },
                        Catch(
                            "outer",
                            null,
                            Return(Variable("outer"))))),
                StringType());
            Assert.AreEqual("selected", result);

            FunctionWithReturnType readOnly = TryAction(
                IntType(),
                TryBlock(
                    new Instruction[] { Throw(Text("original")) },
                    Catch(
                        "message",
                        null,
                        AssignLocal("message", Text("changed"), StringType()),
                        Return(Number(0)))));
            error = Assert.Catch<NSGetterRuntimeError>(() =>
                InvokeTryBody(readOnly, IntType()))!;
            Assert.AreEqual(
                "Cannot assign to a read-only catch binding.",
                error.Message);

            result = InvokeTryBody(
                TryAction(
                    IntType(),
                    TryBlock(
                        new Instruction[] { Return(Number(7)) },
                        Catch("message", null, Return(Number(0))))),
                IntType());
            Assert.AreEqual(7L, Convert.ToInt64(result));
        }

        [Test]
        public void Invoke_TryPropagatesLoopControl()
        {
            FunctionWithReturnType body = TryAction(
                IntType(),
                VariableDeclaration("sum", Number(0), IntType()),
                new ForInstruction
                {
                    type = InstructionKind.For,
                    initializer = LocalVariable("i", Number(0), IntType()),
                    condition = Compare(
                        OperatorKind.LessThan,
                        Variable("i"),
                        Number(4)),
                    iterator = AssignLocal(
                        "i",
                        Add(Variable("i"), Number(1)),
                        IntType()),
                    instructions = new Instruction[]
                    {
                        TryBlock(
                            new Instruction[]
                            {
                                If(
                                    Compare(
                                        OperatorKind.EqualTo,
                                        Variable("i"),
                                        Number(1)),
                                    new ContinueInstruction
                                    {
                                        type = InstructionKind.Continue,
                                    }),
                                If(
                                    Compare(
                                        OperatorKind.EqualTo,
                                        Variable("i"),
                                        Number(3)),
                                    new BreakInstruction
                                    {
                                        type = InstructionKind.Break,
                                    }),
                                AssignLocal(
                                    "sum",
                                    Add(Variable("sum"), Number(1)),
                                    IntType()),
                            },
                            Catch("message", null, Return(Number(99)))),
                    },
                },
                Return(Variable("sum")));
            Assert.AreEqual(
                2L,
                Convert.ToInt64(InvokeTryBody(body, IntType())));
        }

        [Test]
        public void Invoke_SwitchMatchesEverySupportedLabelShape()
        {
            Assert.AreEqual(
                1,
                InvokeSwitchCase(Number(2), IntType(), SwitchLabel(IntType(), 2)));
            Assert.AreEqual(
                1,
                InvokeSwitchCase(Text("east"), StringType(), SwitchLabel(StringType(), "east")));
            Assert.AreEqual(
                1,
                InvokeSwitchCase(Boolean(true), BoolType(), SwitchLabel(BoolType(), true)));

            EnumTypeInfo enumType = EnumType("enum-direction");
            Assert.AreEqual(
                1,
                InvokeSwitchCase(
                    Literal(enumType, new JArray("option-east")),
                    enumType,
                    SwitchLabel(EnumType("enum-direction"), new JArray("option-east"))));

            PrimitiveTypeInfo optionalInt = IntType(required: false);
            Assert.AreEqual(
                1,
                InvokeSwitchCase(
                    Literal(optionalInt, JValue.CreateNull()),
                    optionalInt,
                    SwitchLabel(NullType(), JValue.CreateNull())));
        }

        [Test]
        public void Invoke_SwitchCachedLabelsMatchNegativeZeroAndStayValidAcrossCalls()
        {
            Assert.AreEqual(
                1,
                InvokeSwitchCase(Literal(IntType(), new JValue(-0d)), IntType(), SwitchLabel(IntType(), 0)));
            Assert.AreEqual(
                1,
                InvokeSwitchCase(Number(0), IntType(), SwitchLabel(IntType(), new JValue(-0d))));

            FunctionArgumentTypeInfo argument = Argument("Selector", MemberKind.Int);
            SwitchSection Section(int label, int result) => new()
            {
                labels = new[] { SwitchLabel(IntType(), label) },
                instructions = new Instruction[] { Return(Number(result)) },
            };
            NSFunctionMember function = ScriptFunction(
                "fn-switch-repeat",
                "SwitchRepeat",
                false,
                IntType(),
                new[] { argument },
                Action(
                    IntType(),
                    new[] { argument },
                    Switch(
                        Variable("__arg_0__"),
                        IntType(),
                        new[] { Section(0, 10), Section(2, 12) },
                        new Instruction[] { Return(Number(-1)) })));
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("SwitchRepeat", function.id)));
            var node = new NeoMemberNSFunction(client, function, null);
            foreach (var (selector, expected) in new[] { (0, 10L), (2, 12L), (3, -1L), (2, 12L), (0, 10L) })
                Assert.AreEqual(expected, Convert.ToInt64(node.Invoke("receiver-value", new object?[] { selector })));
        }

        [Test]
        public void Invoke_SwitchStackedLabelsPrecedeDefaultAndConsumeBreak()
        {
            FunctionWithReturnType body = SwitchAction(
                VariableDeclaration("result", Number(0), IntType()),
                Switch(
                    Number(2),
                    IntType(),
                    new[]
                    {
                        new SwitchSection
                        {
                            labels = new[]
                            {
                                SwitchLabel(IntType(), 1),
                                SwitchLabel(IntType(), 2),
                            },
                            instructions = new Instruction[]
                            {
                                AssignLocal("result", Number(7), IntType()),
                                new BreakInstruction
                                {
                                    type = InstructionKind.Break,
                                },
                            },
                        },
                    },
                    new Instruction[]
                    {
                        AssignLocal("result", Number(9), IntType()),
                        new BreakInstruction { type = InstructionKind.Break },
                    }),
                Switch(
                    Number(99),
                    IntType(),
                    new[]
                    {
                        new SwitchSection
                        {
                            labels = new[] { SwitchLabel(IntType(), 1) },
                            instructions = new Instruction[]
                            {
                                AssignLocal("result", Number(99), IntType()),
                                new BreakInstruction
                                {
                                    type = InstructionKind.Break,
                                },
                            },
                        },
                    }),
                Return(Variable("result")));
            NSFunctionMember function = ScriptFunction(
                "fn-switch-stacked",
                "SwitchStacked",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("SwitchStacked", function.id)));

            object? result = new NeoMemberNSFunction(client, function, null)
                .Invoke("receiver-value", Array.Empty<object?>());

            Assert.AreEqual(7L, Convert.ToInt64(result));
        }

        [Test]
        public void Invoke_SwitchPropagatesContinueToLoopButConsumesItsOwnBreak()
        {
            FunctionWithReturnType body = SwitchAction(
                VariableDeclaration("sum", Number(0), IntType()),
                new ForInstruction
                {
                    type = InstructionKind.For,
                    initializer = LocalVariable("i", Number(0), IntType()),
                    condition = Compare(
                        OperatorKind.LessThan,
                        Variable("i"),
                        Number(4)),
                    iterator = AssignLocal(
                        "i",
                        Add(Variable("i"), Number(1)),
                        IntType()),
                    instructions = new Instruction[]
                    {
                        Switch(
                            Variable("i"),
                            IntType(),
                            new[]
                            {
                                new SwitchSection
                                {
                                    labels = new[]
                                    {
                                        SwitchLabel(IntType(), 1),
                                    },
                                    instructions = new Instruction[]
                                    {
                                        new ContinueInstruction
                                        {
                                            type = InstructionKind.Continue,
                                        },
                                    },
                                },
                                new SwitchSection
                                {
                                    labels = new[]
                                    {
                                        SwitchLabel(IntType(), 3),
                                    },
                                    instructions = new Instruction[]
                                    {
                                        new BreakInstruction
                                        {
                                            type = InstructionKind.Break,
                                        },
                                    },
                                },
                            }),
                        AssignLocal(
                            "sum",
                            Add(Variable("sum"), Number(10)),
                            IntType()),
                    },
                },
                Return(Variable("sum")));
            NSFunctionMember function = ScriptFunction(
                "fn-switch-loop-control",
                "SwitchLoopControl",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("SwitchLoopControl", function.id)));

            object? result = new NeoMemberNSFunction(client, function, null)
                .Invoke("receiver-value", Array.Empty<object?>());

            Assert.AreEqual(30L, Convert.ToInt64(result));
        }

        [Test]
        public void Invoke_SwitchSectionLocalsDoNotEscape()
        {
            FunctionWithReturnType body = SwitchAction(
                Switch(
                    Number(1),
                    IntType(),
                    new[]
                    {
                        new SwitchSection
                        {
                            labels = new[] { SwitchLabel(IntType(), 1) },
                            instructions = new Instruction[]
                            {
                                VariableDeclaration(
                                    "section-only",
                                    Number(7),
                                    IntType()),
                                new BreakInstruction
                                {
                                    type = InstructionKind.Break,
                                },
                            },
                        },
                    }),
                Return(Variable("section-only")));
            NSFunctionMember function = ScriptFunction(
                "fn-switch-scope",
                "SwitchScope",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("SwitchScope", function.id)));

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                new NeoMemberNSFunction(client, function, null)
                    .Invoke("receiver-value", Array.Empty<object?>()))!;

            StringAssert.Contains("Variable 'section-only' is not in scope", error.Message);
        }

        [Test]
        public void Invoke_SwitchInsideForEachPreservesIteratorReadOnlyBinding()
        {
            CollectionTypeInfo listType = ListType(IntType());
            NSFunctionMember function = ScriptFunction(
                "fn-switch-foreach-readonly",
                "SwitchForEachReadOnly",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                SwitchAction(
                    new ForEachInstruction
                    {
                        type = InstructionKind.ForEach,
                        binding = new LoopBinding
                        {
                            id = "item",
                            typeInfo = IntType(),
                            isReadonly = true,
                            writability = WritabilityKind.ReadOnly,
                        },
                        collectionPointer = List(Number(1)),
                        collectionTypeInfo = listType,
                        instructions = new Instruction[]
                        {
                            Switch(
                                Number(1),
                                IntType(),
                                new[]
                                {
                                    new SwitchSection
                                    {
                                        labels = new[]
                                        {
                                            SwitchLabel(IntType(), 1),
                                        },
                                        instructions = new Instruction[]
                                        {
                                            // Deliberately malformed IR:
                                            // the switch child scope must
                                            // retain the enclosing foreach
                                            // iterator's read-only metadata.
                                            AssignLocal(
                                                "item",
                                                Number(2),
                                                IntType()),
                                            new BreakInstruction
                                            {
                                                type = InstructionKind.Break,
                                            },
                                        },
                                    },
                                }),
                        },
                    },
                    Return(Number(0))));
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("SwitchForEachReadOnly", function.id)));

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                new NeoMemberNSFunction(client, function, null)
                    .Invoke("receiver-value", Array.Empty<object?>()))!;

            StringAssert.Contains("read-only foreach iterator", error.Message);
        }

        [Test]
        public void Invoke_SwitchRejectsMismatchedSelectorAndDuplicateLabels()
        {
            SwitchInstruction mismatch = Switch(
                Text("1"),
                IntType(),
                new[]
                {
                    new SwitchSection
                    {
                        labels = new[] { SwitchLabel(IntType(), 1) },
                        instructions = new Instruction[]
                        {
                            new BreakInstruction { type = InstructionKind.Break },
                        },
                    },
                });
            NSGetterRuntimeError error = InvokeSwitchError(mismatch);
            StringAssert.Contains("selector is inconsistent", error.Message);

            SwitchInstruction mismatchedLabel = Switch(
                Number(1),
                IntType(),
                new[]
                {
                    new SwitchSection
                    {
                        labels = new[] { SwitchLabel(StringType(), "1") },
                        instructions = new Instruction[]
                        {
                            new BreakInstruction { type = InstructionKind.Break },
                        },
                    },
                });
            error = InvokeSwitchError(mismatchedLabel, validation: true);
            StringAssert.Contains("case label is inconsistent", error.Message);

            SwitchInstruction duplicate = Switch(
                Number(1),
                IntType(),
                new[]
                {
                    new SwitchSection
                    {
                        labels = new[] { SwitchLabel(IntType(), 1) },
                        instructions = new Instruction[]
                        {
                            new BreakInstruction { type = InstructionKind.Break },
                        },
                    },
                    new SwitchSection
                    {
                        labels = new[] { SwitchLabel(IntType(), 1) },
                        instructions = new Instruction[]
                        {
                            new BreakInstruction { type = InstructionKind.Break },
                        },
                    },
                });
            error = InvokeSwitchError(duplicate, validation: true);
            StringAssert.Contains("duplicate normalized case label", error.Message);

            SwitchInstruction fallthrough = Switch(
                Number(1),
                IntType(),
                new[]
                {
                    new SwitchSection
                    {
                        labels = new[] { SwitchLabel(IntType(), 1) },
                        instructions = Array.Empty<Instruction>(),
                    },
                });
            error = InvokeSwitchError(fallthrough, validation: true);
            StringAssert.Contains("selected section reached its end", error.Message);
        }

        [Test]
        public void InvokeAsync_TryBodyFilterAndCatchResumeWithoutReplay()
        {
            FunctionMember tryPause = NativeFunction(
                "fn-try-pause",
                "TryPause",
                deferred: true);
            FunctionMember filterPause = NativeFunction(
                "fn-filter-pause",
                "FilterPause",
                deferred: true);
            FunctionMember catchPause = NativeFunction(
                "fn-catch-pause",
                "CatchPause",
                deferred: true);
            NSFunctionMember function = ScriptFunction(
                "fn-try-resume",
                "TryResume",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                TryAction(
                    IntType(),
                    VariableDeclaration("count", Number(0), IntType()),
                    TryBlock(
                        new Instruction[]
                        {
                            AssignLocal(
                                "count",
                                Add(Variable("count"), Number(1)),
                                IntType()),
                            new FunctionCallInstruction
                            {
                                type = InstructionKind.FunctionCall,
                                call = Call(tryPause.id, "try-pause"),
                            },
                            Throw(Text("boom")),
                        },
                        Catch(
                            "message",
                            Compare(
                                OperatorKind.EqualTo,
                                Call(filterPause.id, "filter-pause"),
                                Number(1)),
                            AssignLocal(
                                "count",
                                Add(Variable("count"), Number(1)),
                                IntType()),
                            new FunctionCallInstruction
                            {
                                type = InstructionKind.FunctionCall,
                                call = Call(catchPause.id, "catch-pause"),
                            },
                            Return(Variable("count"))),
                        Catch("fallback", null, Return(Number(99))))));
            NeoClient client = BuildClient(
                new JsonMember[] { tryPause, filterPause, catchPause, function },
                ReceiverClass(
                    ("TryPause", tryPause.id),
                    ("FilterPause", filterPause.id),
                    ("CatchPause", catchPause.id),
                    ("TryResume", function.id)));
            NeoDeferredFunction<int>? pendingTry = null;
            NeoDeferredFunction<int>? pendingFilter = null;
            NeoDeferredFunction<int>? pendingCatch = null;
            int tryCalls = 0;
            int filterCalls = 0;
            int catchCalls = 0;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [tryPause.id] = (_, _, _, _, deferred) =>
                    {
                        tryCalls++;
                        pendingTry = NeoDeferredFunction<int>.From(deferred);
                    },
                    [filterPause.id] = (_, _, _, _, deferred) =>
                    {
                        filterCalls++;
                        pendingFilter = NeoDeferredFunction<int>.From(deferred);
                    },
                    [catchPause.id] = (_, _, _, _, deferred) =>
                    {
                        catchCalls++;
                        pendingCatch = NeoDeferredFunction<int>.From(deferred);
                    },
                });

            Task<object?> task = new NeoMemberNSFunction(client, function, null)
                .InvokeAsync("receiver-value", Array.Empty<object?>());
            Assert.AreEqual(1, tryCalls);
            pendingTry!.Complete(0);
            Assert.AreEqual(1, filterCalls);
            pendingFilter!.Complete(1);
            Assert.AreEqual(1, catchCalls);
            pendingCatch!.Complete(0);

            Assert.AreEqual(2L, Convert.ToInt64(task.GetAwaiter().GetResult()));
            Assert.AreEqual(1, tryCalls);
            Assert.AreEqual(1, filterCalls);
            Assert.AreEqual(1, catchCalls);
        }

        [Test]
        public void InvokeAsync_TryFailureBoundaryAndFilterFailurePreserveSemantics()
        {
            FunctionMember fail = NativeFunction(
                "fn-try-fail",
                "TryFail",
                deferred: true);
            NSFunctionMember caught = ScriptFunction(
                "fn-catch-deferred",
                "CatchDeferred",
                deferred: true,
                StringType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                TryAction(
                    StringType(),
                    TryBlock(
                        new Instruction[]
                        {
                            new FunctionCallInstruction
                            {
                                type = InstructionKind.FunctionCall,
                                call = Call(fail.id, "try-fail"),
                            },
                            Return(Text("wrong")),
                        },
                        Catch(
                            "message",
                            null,
                            Return(Variable("message"))))));
            NeoClient client = BuildClient(
                new JsonMember[] { fail, caught },
                ReceiverClass(("TryFail", fail.id), ("CatchDeferred", caught.id)));
            NeoDeferredFunction<int>? pending = null;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [fail.id] = (_, _, _, _, deferred) =>
                        pending = NeoDeferredFunction<int>.From(deferred),
                });
            Task<object?> caughtTask =
                new NeoMemberNSFunction(client, caught, null).InvokeAsync(
                    "receiver-value",
                    Array.Empty<object?>());
            pending!.Fail(new NeoDeferredFunctionRuntimeError("deferred boom"));
            Assert.AreEqual(
                "deferred boom",
                caughtTask.GetAwaiter().GetResult());

            client = BuildClient(
                new JsonMember[] { fail, caught },
                ReceiverClass(("TryFail", fail.id), ("CatchDeferred", caught.id)));
            pending = null;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [fail.id] = (_, _, _, _, deferred) =>
                        pending = NeoDeferredFunction<int>.From(deferred),
                });
            Task<object?> hostTask =
                new NeoMemberNSFunction(client, caught, null).InvokeAsync(
                    "receiver-value",
                    Array.Empty<object?>());
            var hostError = new InvalidOperationException("host failure");
            UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception, new System.Text.RegularExpressions.Regex("host failure"));
            pending!.Fail(hostError);
            Assert.AreEqual(NeoErrorContract.HostMessage, hostTask.GetAwaiter().GetResult());

            FunctionMember filterFail = NativeFunction(
                "fn-filter-fail",
                "FilterFail",
                deferred: true);
            NSFunctionMember filterFunction = ScriptFunction(
                "fn-filter-failure",
                "FilterFailure",
                deferred: true,
                StringType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                TryAction(
                    StringType(),
                    TryBlock(
                        new Instruction[] { Throw(Text("original")) },
                        Catch(
                            "filtered",
                            Compare(
                                OperatorKind.EqualTo,
                                Call(filterFail.id, "filter-fail"),
                                Number(1)),
                            Return(Text("wrong"))),
                        Catch(
                            "fallback",
                            null,
                            Return(Variable("fallback"))))));
            client = BuildClient(
                new JsonMember[] { filterFail, filterFunction },
                ReceiverClass(
                    ("FilterFail", filterFail.id),
                    ("FilterFailure", filterFunction.id)));
            pending = null;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [filterFail.id] = (_, _, _, _, deferred) =>
                        pending = NeoDeferredFunction<int>.From(deferred),
                });
            Task<object?> filterTask =
                new NeoMemberNSFunction(client, filterFunction, null).InvokeAsync(
                    "receiver-value",
                    Array.Empty<object?>());
            pending!.Fail(new NSGetterRuntimeError("filter failure"));
            Assert.AreEqual("original", filterTask.GetAwaiter().GetResult());
        }

        [Test]
        public void InvokeAsync_SelectedCatchFailureSkipsSiblingsAndReachesOuterTry()
        {
            FunctionMember fail = NativeFunction(
                "fn-selected-catch-fail",
                "SelectedCatchFail",
                deferred: true);
            NSFunctionMember function = ScriptFunction(
                "fn-selected-catch",
                "SelectedCatch",
                deferred: true,
                StringType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                TryAction(
                    StringType(),
                    TryBlock(
                        new Instruction[]
                        {
                            TryBlock(
                                new Instruction[] { Throw(Text("original")) },
                                Catch(
                                    "inner",
                                    Compare(
                                        OperatorKind.EqualTo,
                                        Variable("inner"),
                                        Text("original")),
                                    new FunctionCallInstruction
                                    {
                                        type = InstructionKind.FunctionCall,
                                        call = Call(fail.id, "selected-fail"),
                                    },
                                    Return(Text("wrong-selected"))),
                                Catch(
                                    "innerFallback",
                                    null,
                                    Return(Text("wrong-sibling")))),
                        },
                        Catch(
                            "outer",
                            null,
                            Return(Variable("outer"))))));
            NeoClient client = BuildClient(
                new JsonMember[] { fail, function },
                ReceiverClass(
                    ("SelectedCatchFail", fail.id),
                    ("SelectedCatch", function.id)));
            NeoDeferredFunction<int>? pending = null;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [fail.id] = (_, _, _, _, deferred) =>
                        pending = NeoDeferredFunction<int>.From(deferred),
                });

            Task<object?> task = new NeoMemberNSFunction(client, function, null)
                .InvokeAsync("receiver-value", Array.Empty<object?>());
            pending!.Fail(new NSGetterRuntimeError("selected"));

            Assert.AreEqual("selected", task.GetAwaiter().GetResult());

            // Also cover a synchronous selected-catch error thrown while the
            // inner try is itself recovering from a deferred body failure.
            function.action = TryAction(
                StringType(),
                TryBlock(
                    new Instruction[]
                    {
                        TryBlock(
                            new Instruction[]
                            {
                                new FunctionCallInstruction
                                {
                                    type = InstructionKind.FunctionCall,
                                    call = Call(fail.id, "protected-fail"),
                                },
                                Return(Text("wrong-protected")),
                            },
                            Catch(
                                "inner",
                                Compare(
                                    OperatorKind.EqualTo,
                                    Variable("inner"),
                                    Text("original")),
                                Throw(Text("selected"))),
                            Catch(
                                "innerFallback",
                                null,
                                Return(Text("wrong-sibling")))),
                    },
                    Catch(
                        "outer",
                        null,
                        Return(Variable("outer")))));
            client = BuildClient(
                new JsonMember[] { fail, function },
                ReceiverClass(
                    ("SelectedCatchFail", fail.id),
                    ("SelectedCatch", function.id)));
            pending = null;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [fail.id] = (_, _, _, _, deferred) =>
                        pending = NeoDeferredFunction<int>.From(deferred),
                });
            task = new NeoMemberNSFunction(client, function, null)
                .InvokeAsync("receiver-value", Array.Empty<object?>());
            pending!.Fail(new NSGetterRuntimeError("original"));

            Assert.AreEqual("selected", task.GetAwaiter().GetResult());
        }

        [Test]
        public void InvokeAsync_SwitchSelectorAndBodyResumeWithoutReplay()
        {
            FunctionMember selector = NativeFunction(
                "fn-switch-selector",
                "SwitchSelector",
                deferred: true);
            FunctionMember pause = NativeFunction(
                "fn-switch-pause",
                "SwitchPause",
                deferred: true);
            FunctionWithReturnType body = SwitchAction(
                VariableDeclaration("count", Number(0), IntType()),
                Switch(
                    Call(selector.id, "switch-selector"),
                    IntType(),
                    new[]
                    {
                        new SwitchSection
                        {
                            labels = new[] { SwitchLabel(IntType(), 2) },
                            instructions = new Instruction[]
                            {
                                AssignLocal(
                                    "count",
                                    Add(Variable("count"), Number(1)),
                                    IntType()),
                                new FunctionCallInstruction
                                {
                                    type = InstructionKind.FunctionCall,
                                    call = Call(pause.id, "switch-body-pause"),
                                },
                                Return(Variable("count")),
                            },
                        },
                    },
                    new Instruction[] { Return(Number(99)) }));
            NSFunctionMember function = ScriptFunction(
                "fn-switch-resume",
                "SwitchResume",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { selector, pause, function },
                ReceiverClass(
                    ("SwitchSelector", selector.id),
                    ("SwitchPause", pause.id),
                    ("SwitchResume", function.id)));
            NeoDeferredFunction<int>? pendingSelector = null;
            NeoDeferredFunction<int>? pendingBody = null;
            int selectorCalls = 0;
            int bodyCalls = 0;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [selector.id] = (_, _, _, _, deferred) =>
                    {
                        selectorCalls++;
                        pendingSelector = NeoDeferredFunction<int>.From(deferred);
                    },
                    [pause.id] = (_, _, _, _, deferred) =>
                    {
                        bodyCalls++;
                        pendingBody = NeoDeferredFunction<int>.From(deferred);
                    },
                });
            var node = new NeoMemberNSFunction(client, function, null);

            Task<object?> task = node.InvokeAsync(
                "receiver-value",
                Array.Empty<object?>());
            Assert.AreEqual(1, selectorCalls);
            Assert.AreEqual(0, bodyCalls);
            pendingSelector!.Complete(2);
            Assert.AreEqual(1, selectorCalls);
            Assert.AreEqual(1, bodyCalls);
            Assert.IsFalse(task.IsCompleted);
            pendingBody!.Complete(0);

            Assert.AreEqual(1L, Convert.ToInt64(task.GetAwaiter().GetResult()));
            Assert.AreEqual(1, selectorCalls);
            Assert.AreEqual(1, bodyCalls);
        }

        [Test]
        public void Invoke_RejectsLeakedBreakAsStaleIr()
        {
            NSFunctionMember function = ScriptFunction(
                "fn-leaked-break",
                "LeakedBreak",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                LoopAction(new BreakInstruction
                {
                    type = InstructionKind.Break,
                }));
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("LeakedBreak", function.id)));

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                new NeoMemberNSFunction(client, function, null)
                    .Invoke("receiver-value", Array.Empty<object?>()))!;

            StringAssert.Contains("unconsumed break transfer", error.Message);
            StringAssert.Contains("stale or corrupt", error.Message);
        }

        [Test]
        public void InvokeAsync_ForInitializerAndIteratorResumeWithoutReplay()
        {
            FunctionMember initialize = NativeFunction(
                "fn-loop-initialize",
                "Initialize",
                deferred: true);
            FunctionMember iterate = NativeFunction(
                "fn-loop-iterate",
                "Iterate",
                deferred: true);
            FunctionWithReturnType body = LoopAction(
                VariableDeclaration("count", Number(0), IntType()),
                new ForInstruction
                {
                    type = InstructionKind.For,
                    initializer = LocalVariable(
                        "i",
                        Call(initialize.id, "loop-initialize"),
                        IntType()),
                    condition = Compare(
                        OperatorKind.LessThan,
                        Variable("i"),
                        Number(1)),
                    iterator = AssignLocal(
                        "i",
                        Call(iterate.id, "loop-iterate"),
                        IntType()),
                    instructions = new Instruction[]
                    {
                        AssignLocal(
                            "count",
                            Add(Variable("count"), Number(1)),
                            IntType()),
                    },
                },
                Return(Variable("count")));
            NSFunctionMember function = ScriptFunction(
                "fn-loop-resume-phases",
                "LoopResumePhases",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { initialize, iterate, function },
                ReceiverClass(
                    ("Initialize", initialize.id),
                    ("Iterate", iterate.id),
                    ("LoopResumePhases", function.id)));
            NeoDeferredFunction<int>? pendingInitialize = null;
            NeoDeferredFunction<int>? pendingIterate = null;
            int initializeCalls = 0;
            int iterateCalls = 0;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [initialize.id] = (_, _, _, _, deferred) =>
                    {
                        initializeCalls++;
                        pendingInitialize = NeoDeferredFunction<int>.From(deferred);
                    },
                    [iterate.id] = (_, _, _, _, deferred) =>
                    {
                        iterateCalls++;
                        pendingIterate = NeoDeferredFunction<int>.From(deferred);
                    },
                });
            var node = new NeoMemberNSFunction(client, function, null);

            Task<object?> task = node.InvokeAsync(
                "receiver-value",
                Array.Empty<object?>());
            Assert.IsFalse(task.IsCompleted);
            Assert.AreEqual(1, initializeCalls);
            pendingInitialize!.Complete(0);
            Assert.AreEqual(1, iterateCalls);
            Assert.IsFalse(task.IsCompleted);
            pendingIterate!.Complete(1);

            Assert.AreEqual(1L, Convert.ToInt64(task.GetAwaiter().GetResult()));
            Assert.AreEqual(1, initializeCalls);
            Assert.AreEqual(1, iterateCalls);
        }

        [Test]
        public void InvokeAsync_ForBodyResumeDoesNotReplayCompletedWrites()
        {
            FunctionMember pause = NativeFunction(
                "fn-loop-pause-body",
                "PauseBody",
                deferred: true);
            FunctionWithReturnType body = LoopAction(
                VariableDeclaration("count", Number(0), IntType()),
                new ForInstruction
                {
                    type = InstructionKind.For,
                    initializer = LocalVariable("i", Number(0), IntType()),
                    condition = Compare(
                        OperatorKind.LessThan,
                        Variable("i"),
                        Number(2)),
                    iterator = AssignLocal(
                        "i",
                        Add(Variable("i"), Number(1)),
                        IntType()),
                    instructions = new Instruction[]
                    {
                        AssignLocal(
                            "count",
                            Add(Variable("count"), Number(1)),
                            IntType()),
                        new FunctionCallInstruction
                        {
                            type = InstructionKind.FunctionCall,
                            call = Call(pause.id, "loop-pause-body"),
                        },
                    },
                },
                Return(Variable("count")));
            NSFunctionMember function = ScriptFunction(
                "fn-loop-resume-body",
                "LoopResumeBody",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { pause, function },
                ReceiverClass(
                    ("PauseBody", pause.id),
                    ("LoopResumeBody", function.id)));
            NeoDeferredFunction<int>? pending = null;
            int invocationCount = 0;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [pause.id] = (_, _, _, _, deferred) =>
                    {
                        invocationCount++;
                        pending = NeoDeferredFunction<int>.From(deferred);
                    },
                });
            var node = new NeoMemberNSFunction(client, function, null);

            Task<object?> task = node.InvokeAsync(
                "receiver-value",
                Array.Empty<object?>());
            Assert.AreEqual(1, invocationCount);
            pending!.Complete(0);
            Assert.AreEqual(2, invocationCount);
            Assert.IsFalse(task.IsCompleted);
            pending!.Complete(0);

            Assert.AreEqual(2L, Convert.ToInt64(task.GetAwaiter().GetResult()));
            Assert.AreEqual(2, invocationCount);
        }

        [Test]
        public void InvokeAsync_ForConditionResumeDoesNotReplayTheCheck()
        {
            FunctionMember check = NativeFunction(
                "fn-loop-check-condition",
                "CheckCondition",
                deferred: true,
                BoolType());
            FunctionWithReturnType body = LoopAction(
                VariableDeclaration("count", Number(0), IntType()),
                new ForInstruction
                {
                    type = InstructionKind.For,
                    initializer = LocalVariable("i", Number(0), IntType()),
                    condition = Compare(
                        OperatorKind.EqualTo,
                        Call(check.id, "loop-check-condition"),
                        Boolean(true)),
                    iterator = AssignLocal(
                        "i",
                        Add(Variable("i"), Number(1)),
                        IntType()),
                    instructions = new Instruction[]
                    {
                        AssignLocal(
                            "count",
                            Add(Variable("count"), Number(1)),
                            IntType()),
                    },
                },
                Return(Variable("count")));
            NSFunctionMember function = ScriptFunction(
                "fn-loop-resume-condition",
                "LoopResumeCondition",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { check, function },
                ReceiverClass(
                    ("CheckCondition", check.id),
                    ("LoopResumeCondition", function.id)));
            NeoDeferredFunction<bool>? pending = null;
            int invocationCount = 0;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [check.id] = (_, _, _, _, deferred) =>
                    {
                        invocationCount++;
                        pending = NeoDeferredFunction<bool>.From(deferred);
                    },
                });
            var node = new NeoMemberNSFunction(client, function, null);

            Task<object?> task = node.InvokeAsync(
                "receiver-value",
                Array.Empty<object?>());
            Assert.AreEqual(1, invocationCount);
            Assert.IsFalse(task.IsCompleted);
            pending!.Complete(true);
            Assert.AreEqual(2, invocationCount);
            Assert.IsFalse(task.IsCompleted);
            pending!.Complete(false);

            Assert.AreEqual(1L, Convert.ToInt64(task.GetAwaiter().GetResult()));
            Assert.AreEqual(2, invocationCount);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InvokeAsync_ConditionalLoopBodyResumeDoesNotReplayCompletedWrites(bool doWhile)
        {
            FunctionMember pause = NativeFunction(
                "fn-loop-pause-body",
                "PauseBody",
                deferred: true);
            FunctionWithReturnType body = LoopAction(
                VariableDeclaration("count", Number(0), IntType()),
                ConditionalLoop(doWhile,
                    Compare(
                        OperatorKind.LessThan,
                        Variable("count"),
                        Number(2)),
                    new Instruction[]
                    {
                        AssignLocal(
                            "count",
                            Add(Variable("count"), Number(1)),
                            IntType()),
                        new FunctionCallInstruction
                        {
                            type = InstructionKind.FunctionCall,
                            call = Call(pause.id, "loop-pause-body"),
                        },
                    }
                ),
                Return(Variable("count")));
            NSFunctionMember function = ScriptFunction(
                "fn-loop-resume-body",
                "LoopResumeBody",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { pause, function },
                ReceiverClass(
                    ("PauseBody", pause.id),
                    ("LoopResumeBody", function.id)));
            NeoDeferredFunction<int>? pending = null;
            int invocationCount = 0;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [pause.id] = (_, _, _, _, deferred) =>
                    {
                        invocationCount++;
                        pending = NeoDeferredFunction<int>.From(deferred);
                    },
                });
            var node = new NeoMemberNSFunction(client, function, null);

            Task<object?> task = node.InvokeAsync(
                "receiver-value",
                Array.Empty<object?>());
            Assert.AreEqual(1, invocationCount);
            pending!.Complete(0);
            Assert.AreEqual(2, invocationCount);
            Assert.IsFalse(task.IsCompleted);
            pending!.Complete(0);

            Assert.AreEqual(2L, Convert.ToInt64(task.GetAwaiter().GetResult()));
            Assert.AreEqual(2, invocationCount);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InvokeAsync_ConditionalLoopConditionResumeDoesNotReplayTheCheck(bool doWhile)
        {
            FunctionMember check = NativeFunction(
                "fn-loop-check-condition",
                "CheckCondition",
                deferred: true,
                BoolType());
            FunctionWithReturnType body = LoopAction(
                VariableDeclaration("count", Number(0), IntType()),
                ConditionalLoop(doWhile,
                    Compare(
                        OperatorKind.EqualTo,
                        Call(check.id, "loop-check-condition"),
                        Boolean(true)),
                    new Instruction[]
                    {
                        AssignLocal(
                            "count",
                            Add(Variable("count"), Number(1)),
                            IntType()),
                    }
                ),
                Return(Variable("count")));
            NSFunctionMember function = ScriptFunction(
                "fn-loop-resume-condition",
                "LoopResumeCondition",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { check, function },
                ReceiverClass(
                    ("CheckCondition", check.id),
                    ("LoopResumeCondition", function.id)));
            NeoDeferredFunction<bool>? pending = null;
            int invocationCount = 0;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [check.id] = (_, _, _, _, deferred) =>
                    {
                        invocationCount++;
                        pending = NeoDeferredFunction<bool>.From(deferred);
                    },
                });
            var node = new NeoMemberNSFunction(client, function, null);

            Task<object?> task = node.InvokeAsync(
                "receiver-value",
                Array.Empty<object?>());
            Assert.AreEqual(1, invocationCount);
            Assert.IsFalse(task.IsCompleted);
            pending!.Complete(true);
            Assert.AreEqual(2, invocationCount);
            Assert.IsFalse(task.IsCompleted);
            pending!.Complete(false);

            Assert.AreEqual(doWhile ? 2L : 1L, Convert.ToInt64(task.GetAwaiter().GetResult()));
            Assert.AreEqual(2, invocationCount);
        }

        private static WhileInstruction ConditionalLoop(
            bool doWhile,
            BooleanExpression condition,
            Instruction[] instructions)
        {
            WhileInstruction loop = doWhile ? new DoWhileInstruction() : new WhileInstruction();
            loop.type = doWhile ? InstructionKind.DoWhile : InstructionKind.While;
            loop.condition = condition;
            loop.instructions = instructions;
            return loop;
        }

        [Test]
        public void InvokeAsync_ForEachReceiverResumeEvaluatesReceiverOnce()
        {
            CollectionTypeInfo listType = ListType(IntType());
            FunctionMember load = NativeFunction(
                "fn-foreach-load",
                "LoadItems",
                deferred: true,
                listType);
            FunctionWithReturnType body = LoopAction(
                VariableDeclaration("sum", Number(0), IntType()),
                new ForEachInstruction
                {
                    type = InstructionKind.ForEach,
                    binding = new LoopBinding
                    {
                        id = "item",
                        typeInfo = IntType(),
                        isReadonly = true,
                        writability = WritabilityKind.ReadOnly,
                    },
                    collectionPointer = Call(load.id, "foreach-load"),
                    collectionTypeInfo = listType,
                    instructions = new Instruction[]
                    {
                        AssignLocal(
                            "sum",
                            Add(Variable("sum"), Variable("item")),
                            IntType()),
                    },
                },
                Return(Variable("sum")));
            NSFunctionMember function = ScriptFunction(
                "fn-foreach-resume-receiver",
                "ForEachResumeReceiver",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { load, function },
                ReceiverClass(
                    ("LoadItems", load.id),
                    ("ForEachResumeReceiver", function.id)));
            NeoDeferredFunction<object?[]>? pending = null;
            int invocationCount = 0;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [load.id] = (_, _, _, _, deferred) =>
                    {
                        invocationCount++;
                        pending = NeoDeferredFunction<object?[]>.From(deferred);
                    },
                });
            var node = new NeoMemberNSFunction(client, function, null);

            Task<object?> task = node.InvokeAsync(
                "receiver-value",
                Array.Empty<object?>());
            Assert.AreEqual(1, invocationCount);
            Assert.IsFalse(task.IsCompleted);
            pending!.Complete(new object?[] { 1, 2 });

            Assert.AreEqual(3L, Convert.ToInt64(task.GetAwaiter().GetResult()));
            Assert.AreEqual(1, invocationCount);
        }

        [Test]
        public void InvokeAsync_ForEachBodyResumeDoesNotReplayCompletedWrites()
        {
            FunctionMember pause = NativeFunction(
                "fn-foreach-pause-body",
                "PauseForEachBody",
                deferred: true);
            CollectionTypeInfo listType = ListType(IntType());
            FunctionWithReturnType body = LoopAction(
                VariableDeclaration("count", Number(0), IntType()),
                new ForEachInstruction
                {
                    type = InstructionKind.ForEach,
                    binding = new LoopBinding
                    {
                        id = "item",
                        typeInfo = IntType(),
                        isReadonly = true,
                        writability = WritabilityKind.ReadOnly,
                    },
                    collectionPointer = List(Number(1), Number(2)),
                    collectionTypeInfo = listType,
                    instructions = new Instruction[]
                    {
                        AssignLocal(
                            "count",
                            Add(Variable("count"), Number(1)),
                            IntType()),
                        new FunctionCallInstruction
                        {
                            type = InstructionKind.FunctionCall,
                            call = Call(pause.id, "foreach-pause-body"),
                        },
                    },
                },
                Return(Variable("count")));
            NSFunctionMember function = ScriptFunction(
                "fn-foreach-resume-body",
                "ForEachResumeBody",
                deferred: true,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { pause, function },
                ReceiverClass(
                    ("PauseForEachBody", pause.id),
                    ("ForEachResumeBody", function.id)));
            NeoDeferredFunction<int>? pending = null;
            int invocationCount = 0;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [pause.id] = (_, _, _, _, deferred) =>
                    {
                        invocationCount++;
                        pending = NeoDeferredFunction<int>.From(deferred);
                    },
                });
            var node = new NeoMemberNSFunction(client, function, null);

            Task<object?> task = node.InvokeAsync(
                "receiver-value",
                Array.Empty<object?>());
            Assert.AreEqual(1, invocationCount);
            pending!.Complete(0);
            Assert.AreEqual(2, invocationCount);
            Assert.IsFalse(task.IsCompleted);
            pending!.Complete(0);

            Assert.AreEqual(2L, Convert.ToInt64(task.GetAwaiter().GetResult()));
            Assert.AreEqual(2, invocationCount);
        }

        private const string ProjectId = "project-function";
        private const string LookupEntryMemberId = "member-lookup-overlay-entry";
        private const string LookupSourceMemberId = "member-lookup-overlay-source";
        private const string LookupSourceListValueId = "value-lookup-overlay-source";
        private const string LookupSelectorMemberId = "member-lookup-overlay-selector";
        private const string LookupSelectorValueId = "value-lookup-overlay-selector";
        private const string LookupTargetValueId = "value-lookup-overlay-target";

        private static NeoClient BuildClient(
            JsonMember[] callables,
            NeoSchemaClass receiverClass,
            NeoSchemaClass[]? additionalClasses = null,
            MemberValue[]? additionalValues = null,
            Dictionary<string, Interface>? interfaces = null)
        {
            ClassMember assets = RootMember("root-assets", "Assets", "root-assets-value");
            ClassMember save = RootMember("root-save", "Save", "root-save-value", NeoMemberStorage.Save);
            ClassMember session = RootMember("root-session", "Session", "root-session-value", NeoMemberStorage.Session);
            var members = new Dictionary<string, JsonMember>
            {
                [assets.id] = assets,
                [save.id] = save,
                [session.id] = session,
            };
            foreach (JsonMember callable in callables)
                members[callable.id] = callable;

            var classes = new Dictionary<string, NeoSchemaClass>
            {
                ["root-class"] = new NeoSchemaClass
                {
                    id = "root-class",
                    projectId = ProjectId,
                    name = "Root",
                    schema = new Dictionary<string, string>(),
                    createdAt = "x",
                    updatedAt = "x",
                },
                [receiverClass.id] = receiverClass,
            };
            if (additionalClasses is not null)
            {
                foreach (NeoSchemaClass schemaClass in additionalClasses)
                {
                    classes[schemaClass.id] = schemaClass;
                }
            }

            var values = new Dictionary<string, MemberValue>
            {
                [assets.valueId!] = ObjectValue(assets.valueId!, "root-class"),
                [save.valueId!] = ObjectValue(save.valueId!, "root-class"),
                [session.valueId!] = ObjectValue(session.valueId!, "root-class"),
                ["receiver-value"] = ObjectValue("receiver-value", receiverClass.id),
            };
            if (additionalValues is not null)
            {
                foreach (MemberValue value in additionalValues)
                    values[value.id] = value;
            }

            return NeoTestSaveStack.ClientFromSchema(new ProjectData
            {
                project = new Project
                {
                    id = ProjectId,
                    name = "NSFunction Tests",
                    rootAssetsMemberId = assets.id,
                    rootSaveFileMemberId = save.id,
                    rootSessionMemberId = session.id,
                    createdAt = "x",
                    updatedAt = "x",
                },
                members = members,
                values = values,
                classes = classes,
                interfaces = interfaces ?? new Dictionary<string, Interface>(),
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>(),
            }.WithUserRoot());
        }

        private static NeoClient BuildLookupOverlayClient(
            params JsonMember[] callables)
        {
            var entryMember = new IntMember
            {
                id = LookupEntryMemberId,
                projectId = ProjectId,
                name = "LookupEntry",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = "x",
                updatedAt = "x",
            };
            var sourceMember = new ListMember
            {
                id = LookupSourceMemberId,
                projectId = ProjectId,
                name = "LookupSource",
                kind = MemberKind.List,
                entryMemberId = entryMember.id,
                valueId = LookupSourceListValueId,
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = "x",
                updatedAt = "x",
            };
            var selectorMember = new LookupMember
            {
                id = LookupSelectorMemberId,
                projectId = ProjectId,
                name = "LookupSelector",
                kind = MemberKind.Lookup,
                collectionMemberId = sourceMember.id,
                collectionValueId = sourceMember.valueId,
                Selection = NeoMemberSelectionKind.Multi,
                valueId = LookupSelectorValueId,
                Storage = NeoMemberStorage.Save,
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = "x",
                updatedAt = "x",
            };
            var members = new List<JsonMember>
            {
                entryMember,
                sourceMember,
                selectorMember,
            };
            members.AddRange(callables);
            NeoClient client = BuildClient(
                members.ToArray(),
                ReceiverClass(Array.ConvertAll(
                    callables,
                    member => (member.name, member.id))),
                additionalValues: new MemberValue[]
                {
                    new NumberMemberValue
                    {
                        id = LookupTargetValueId,
                        value = 1,
                        createdAt = "x",
                        updatedAt = "x",
                    },
                    new ArrayMemberValue
                    {
                        id = LookupSourceListValueId,
                        value = new[] { LookupTargetValueId },
                        createdAt = "x",
                        updatedAt = "x",
                    },
                    new ArrayMemberValue
                    {
                        id = LookupSelectorValueId,
                        value = new[]
                        {
                            LookupTargetValueId,
                            LookupTargetValueId,
                        },
                        createdAt = "x",
                        updatedAt = "x",
                    },
                });
            client.SetWritableValue(
                NeoValueOwnership.Save,
                new ArrayMemberValue
                {
                    id = LookupSelectorValueId,
                    value = new[]
                    {
                        LookupTargetValueId,
                        LookupTargetValueId,
                    },
                    createdAt = "x",
                    updatedAt = "x",
                });
            client.SetWritableValue(
                NeoValueOwnership.Session,
                new NumberMemberValue
                {
                    id = LookupTargetValueId,
                    value = 9,
                    createdAt = "x",
                    updatedAt = "x",
                });
            return client;
        }

        private static NeoClient BuildMutationClient(NSFunctionMember function)
        {
            ClassMember assets = RootMember("root-assets", "Assets", "root-assets-value");
            ClassMember save = new()
            {
                id = "root-save",
                projectId = ProjectId,
                name = "Save",
                kind = MemberKind.Class,
                DeclaredClassId = "save-root-class",
                valueId = "root-save-value",
                Storage = NeoMemberStorage.Save,
                createdAt = "x",
                updatedAt = "x",
            };
            ClassMember session = RootMember("root-session", "Session", "root-session-value", NeoMemberStorage.Session);
            var levelMember = new IntMember
            {
                id = "save-level",
                projectId = ProjectId,
                name = "Level",
                kind = MemberKind.Int,
                valueId = "save-level-value",
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = "x",
                updatedAt = "x",
            };
            ObjectMemberValue saveValue = ObjectValue(save.valueId!, "save-root-class");
            saveValue.value!["Level"] = levelMember.valueId!;

            return NeoTestSaveStack.ClientFromSchema(new ProjectData
            {
                project = new Project
                {
                    id = ProjectId,
                    name = "NSFunction Mutation Test",
                    rootAssetsMemberId = assets.id,
                    rootSaveFileMemberId = save.id,
                    rootSessionMemberId = session.id,
                    createdAt = "x",
                    updatedAt = "x",
                },
                members = new Dictionary<string, JsonMember>
                {
                    [assets.id] = assets,
                    [save.id] = save,
                    [session.id] = session,
                    [levelMember.id] = levelMember,
                    [function.id] = function,
                },
                values = new Dictionary<string, MemberValue>
                {
                    [assets.valueId!] = ObjectValue(assets.valueId!, "root-class"),
                    [save.valueId!] = saveValue,
                    [session.valueId!] = ObjectValue(session.valueId!, "root-class"),
                    ["receiver-value"] = ObjectValue("receiver-value", "receiver-class"),
                    [levelMember.valueId!] = new NumberMemberValue
                    {
                        id = levelMember.valueId!,
                        value = 1,
                        createdAt = "x",
                        updatedAt = "x",
                    },
                },
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    ["root-class"] = new NeoSchemaClass
                    {
                        id = "root-class",
                        projectId = ProjectId,
                        name = "Root",
                        schema = new Dictionary<string, string>(),
                        createdAt = "x",
                        updatedAt = "x",
                    },
                    ["save-root-class"] = new NeoSchemaClass
                    {
                        id = "save-root-class",
                        projectId = ProjectId,
                        name = "SaveRoot",
                        schema = new Dictionary<string, string>
                        {
                            ["Level"] = levelMember.id,
                        },
                        createdAt = "x",
                        updatedAt = "x",
                    },
                    ["receiver-class"] = ReceiverClass(("SetLevel", function.id)),
                },
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>(),
            }.WithUserRoot());
        }

        private static NeoClient BuildBooleanMutationClient(
            NSFunctionMember function,
            bool nested)
        {
            ClassMember assets = RootMember(
                "root-assets",
                "Assets",
                "root-assets-value");
            ClassMember save = new()
            {
                id = "root-save",
                projectId = ProjectId,
                name = "Save",
                kind = MemberKind.Class,
                DeclaredClassId = "save-root-class",
                valueId = "root-save-value",
                Storage = NeoMemberStorage.Save,
                createdAt = "x",
                updatedAt = "x",
            };
            ClassMember session = RootMember(
                "root-session",
                "Session",
                "root-session-value",
                NeoMemberStorage.Session);
            var flagMember = new BoolMember
            {
                id = "save-flag",
                projectId = ProjectId,
                name = "Flag",
                kind = MemberKind.Bool,
                valueId = "save-flag-value",
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = "x",
                updatedAt = "x",
            };
            var members = new Dictionary<string, JsonMember>
            {
                [assets.id] = assets,
                [save.id] = save,
                [session.id] = session,
                [flagMember.id] = flagMember,
                [function.id] = function,
            };
            var saveSchema = new Dictionary<string, string>
            {
                [function.name] = function.id,
            };
            var values = new Dictionary<string, MemberValue>
            {
                [assets.valueId!] = ObjectValue(assets.valueId!, "root-class"),
                [save.valueId!] = ObjectValue(save.valueId!, "save-root-class"),
                [session.valueId!] = ObjectValue(session.valueId!, "root-class"),
                [flagMember.valueId!] = new BoolMemberValue
                {
                    id = flagMember.valueId!,
                    value = true,
                    createdAt = "x",
                    updatedAt = "x",
                },
            };
            var classes = new Dictionary<string, NeoSchemaClass>
            {
                ["root-class"] = new NeoSchemaClass
                {
                    id = "root-class",
                    projectId = ProjectId,
                    name = "Root",
                    schema = new Dictionary<string, string>(),
                    createdAt = "x",
                    updatedAt = "x",
                },
            };
            ObjectMemberValue saveValue = (ObjectMemberValue)values[save.valueId!];
            if (nested)
            {
                var childMember = new ClassMember
                {
                    id = "save-child",
                    projectId = ProjectId,
                    name = "Child",
                    kind = MemberKind.Class,
                    DeclaredClassId = "save-child-class",
                    valueId = "save-child-value",
                    Requirement = NeoMemberRequirementKind.Required,
                    createdAt = "x",
                    updatedAt = "x",
                };
                members[childMember.id] = childMember;
                saveSchema[childMember.name] = childMember.id;
                saveValue.value![childMember.name] = childMember.valueId!;
                ObjectMemberValue childValue = ObjectValue(
                    childMember.valueId!,
                    childMember.DeclaredClassId);
                childValue.value![flagMember.name] = flagMember.valueId!;
                values[childValue.id] = childValue;
                classes["save-child-class"] = new NeoSchemaClass
                {
                    id = "save-child-class",
                    projectId = ProjectId,
                    name = "SaveChild",
                    schema = new Dictionary<string, string>
                    {
                        [flagMember.name] = flagMember.id,
                    },
                    createdAt = "x",
                    updatedAt = "x",
                };
            }
            else
            {
                saveSchema[flagMember.name] = flagMember.id;
                saveValue.value![flagMember.name] = flagMember.valueId!;
            }
            classes["save-root-class"] = new NeoSchemaClass
            {
                id = "save-root-class",
                projectId = ProjectId,
                name = "SaveRoot",
                schema = saveSchema,
                createdAt = "x",
                updatedAt = "x",
            };

            return NeoTestSaveStack.ClientFromSchema(new ProjectData
            {
                project = new Project
                {
                    id = ProjectId,
                    name = "NSFunction Boolean Mutation Test",
                    rootAssetsMemberId = assets.id,
                    rootSaveFileMemberId = save.id,
                    rootSessionMemberId = session.id,
                    createdAt = "x",
                    updatedAt = "x",
                },
                members = members,
                values = values,
                classes = classes,
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>(),
            }.WithUserRoot());
        }

        private static ClassMember RootMember(
            string id,
            string name,
            string valueId,
            NeoMemberStorage storage = NeoMemberStorage.Inherit) => new()
            {
                id = id,
                projectId = ProjectId,
                name = name,
                kind = MemberKind.Class,
                DeclaredClassId = "root-class",
                valueId = valueId,
                Storage = storage,
                createdAt = "x",
                updatedAt = "x",
            };

        private static NeoSchemaClass ReceiverClass(
            params (string key, string memberId)[] members)
        {
            var schema = new Dictionary<string, string>();
            foreach (var member in members)
                schema[member.key] = member.memberId;
            return new NeoSchemaClass
            {
                id = "receiver-class",
                projectId = ProjectId,
                name = "Receiver",
                schema = schema,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static NSFunctionMember ScriptFunction(
            string id,
            string name,
            bool deferred,
            TypeInfo returnType,
            FunctionArgumentTypeInfo[] arguments,
            FunctionWithReturnType action) => new()
            {
                id = id,
                projectId = ProjectId,
                name = name,
                kind = MemberKind.NSFunction,
                code = "compiled test function",
                returnTypeInfo = returnType,
                argumentTypes = arguments,
                Dispatch = deferred ? NeoFunctionDispatchKind.Asynchronous : NeoFunctionDispatchKind.Synchronous,
                action = action,
                createdAt = "x",
                updatedAt = "x",
            };

        private static DelegateMember DelegateMemberTarget(
            string id,
            string name,
            string targetMemberId) => new()
            {
                id = id,
                projectId = ProjectId,
                name = name,
                kind = MemberKind.NSDelegate,
                Requirement = NeoMemberRequirementKind.Required,
                returnTypeInfo = IntType(),
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                defaultValue = new DelegateMemberValueBase
                {
                    value = new NeoDelegateValue
                    {
                        memberId = targetMemberId,
                        valueId = null,
                    },
                },
                createdAt = "x",
                updatedAt = "x",
            };

        private static FunctionMember NativeFunction(
            string id,
            string name,
            bool deferred,
            TypeInfo? returnType = null) => new()
            {
                id = id,
                projectId = ProjectId,
                name = name,
                kind = MemberKind.Function,
                returnTypeInfo = returnType ?? IntType(),
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                Dispatch = deferred ? NeoFunctionDispatchKind.Asynchronous : NeoFunctionDispatchKind.Synchronous,
                createdAt = "x",
                updatedAt = "x",
            };

        private static FunctionWithReturnType Action(
            TypeInfo returnType,
            FunctionArgumentTypeInfo[] arguments,
            params Instruction[] instructions)
        {
            var parameters = new Variable[arguments.Length + 2];
            parameters[0] = Parameter(
                "__this__",
                new ClassTypeInfo
                {
                    type = MemberKind.Class,
                    required = true,
                    classId = "receiver-class",
                });
            parameters[1] = Parameter(
                "__root__",
                new ClassTypeInfo
                {
                    type = MemberKind.Class,
                    required = true,
                    classId = "root-class",
                });
            for (int i = 0; i < arguments.Length; i++)
            {
                parameters[i + 2] = Parameter($"__arg_{i}__", arguments[i]);
            }
            return new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = parameters,
                instructions = instructions,
                typeInfo = returnType,
            };
        }

        private static FunctionWithReturnType LoopAction(
            params Instruction[] instructions)
        {
            return LoopAction(IntType(), instructions);
        }

        private static FunctionWithReturnType LoopAction(
            TypeInfo returnType,
            params Instruction[] instructions) =>
            Action(
                returnType,
                Array.Empty<FunctionArgumentTypeInfo>(),
                instructions);

        private static FunctionWithReturnType TryAction(
            TypeInfo returnType,
            params Instruction[] instructions) =>
            Action(
                returnType,
                Array.Empty<FunctionArgumentTypeInfo>(),
                instructions);

        private static TryInstruction TryBlock(
            Instruction[] instructions,
            params CatchClause[] catches) => new()
            {
                type = InstructionKind.Try,
                instructions = instructions,
                catches = catches,
            };

        private static CatchClause Catch(
            string bindingId,
            BooleanExpression? filter,
            params Instruction[] instructions) => new()
            {
                binding = new CatchBinding
                {
                    id = bindingId,
                    typeInfo = StringType(),
                    isReadonly = true,
                },
                filter = filter,
                instructions = instructions,
            };

        private static ThrowInstruction Throw(Pointer pointer) => new()
        {
            type = InstructionKind.Throw,
            pointer = pointer,
        };

        private static FunctionWithReturnType SwitchAction(
            params Instruction[] instructions) =>
            Action(
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                instructions);

        private static SwitchInstruction Switch(
            Pointer selector,
            TypeInfo selectorTypeInfo,
            SwitchSection[] sections,
            Instruction[]? defaultInstructions = null) => new()
            {
                type = InstructionKind.Switch,
                selector = selector,
                selectorTypeInfo = selectorTypeInfo,
                sections = sections,
                defaultInstructions = defaultInstructions,
            };

        private static Value SwitchLabel(TypeInfo typeInfo, object value) => new()
        {
            typeInfo = typeInfo,
            value = value as JToken ?? JToken.FromObject(value),
        };

        private static long InvokeSwitchCase(
            Pointer selector,
            TypeInfo selectorTypeInfo,
            Value label)
        {
            SwitchInstruction instruction = Switch(
                selector,
                selectorTypeInfo,
                new[]
                {
                    new SwitchSection
                    {
                        labels = new[] { label },
                        instructions = new Instruction[]
                        {
                            Return(Number(1)),
                        },
                    },
                },
                new Instruction[] { Return(Number(0)) });
            NSFunctionMember function = ScriptFunction(
                "fn-switch-value",
                "SwitchValue",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                SwitchAction(instruction));
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("SwitchValue", function.id)));
            object? result = new NeoMemberNSFunction(client, function, null)
                .Invoke("receiver-value", Array.Empty<object?>());
            return Convert.ToInt64(result);
        }

        private static void AssertCalledValidationBypassesCatch(
            NSFunctionMember callee,
            string expectedMessage)
        {
            NSFunctionMember caller = ScriptFunction(
                "fn-validation-caller-" + callee.id,
                "ValidationCaller" + callee.name,
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                TryAction(
                    IntType(),
                    TryBlock(
                        new Instruction[]
                        {
                            new FunctionCallInstruction
                            {
                                type = InstructionKind.FunctionCall,
                                call = Call(
                                    callee.id,
                                    "validate-" + callee.id),
                            },
                            Return(Number(0)),
                        },
                        Catch("message", null, Return(Number(1))))));
            NeoClient client = BuildClient(
                new JsonMember[] { callee, caller },
                ReceiverClass(
                    (callee.name, callee.id),
                    (caller.name, caller.id)));

            NeoScriptPreExecutionValidationError error =
                Assert.Throws<NeoScriptPreExecutionValidationError>(() =>
                    new NeoMemberNSFunction(client, caller, null)
                        .Invoke("receiver-value", Array.Empty<object?>()))!;
            StringAssert.Contains(expectedMessage, error.Message);
        }

        private static object? InvokeTryBody(
            FunctionWithReturnType body,
            TypeInfo returnType)
        {
            NSFunctionMember function = ScriptFunction(
                "fn-try-test",
                "TryTest",
                false,
                returnType,
                Array.Empty<FunctionArgumentTypeInfo>(),
                body);
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("TryTest", function.id)));
            return new NeoMemberNSFunction(client, function, null)
                .Invoke("receiver-value", Array.Empty<object?>());
        }

        private static NSGetterRuntimeError InvokeSwitchError(
            SwitchInstruction instruction,
            bool validation = false)
        {
            NSFunctionMember function = ScriptFunction(
                "fn-switch-error",
                "SwitchError",
                false,
                IntType(),
                Array.Empty<FunctionArgumentTypeInfo>(),
                SwitchAction(instruction, Return(Number(0))));
            NeoClient client = BuildClient(
                new JsonMember[] { function },
                ReceiverClass(("SwitchError", function.id)));
            return validation
                ? Assert.Throws<NeoScriptPreExecutionValidationError>(() =>
                    new NeoMemberNSFunction(client, function, null)
                        .Invoke("receiver-value", Array.Empty<object?>()))!
                : Assert.Catch<NSGetterRuntimeError>(() =>
                    new NeoMemberNSFunction(client, function, null)
                        .Invoke("receiver-value", Array.Empty<object?>()))!;
        }

        private static Variable LocalVariable(
            string id,
            Pointer pointer,
            TypeInfo typeInfo) => new()
            {
                id = id,
                pointer = pointer,
                typeInfo = typeInfo,
            };

        private static VariableInstruction VariableDeclaration(
            string id,
            Pointer pointer,
            TypeInfo typeInfo) => new()
            {
                type = InstructionKind.Variable,
                variable = LocalVariable(id, pointer, typeInfo),
            };

        private static AssignInstruction AssignLocal(
            string id,
            Pointer pointer,
            TypeInfo typeInfo) => new()
            {
                type = InstructionKind.Assign,
                target = new WriteTarget
                {
                    pointer = Variable(id),
                    typeInfo = typeInfo,
                    writability = WritabilityKind.Local,
                },
                operatorValue = "=",
                pointer = pointer,
            };

        private static IfInstruction If(
            BooleanExpression expression,
            params Instruction[] instructions) => new()
            {
                type = InstructionKind.If,
                branches = new[]
            {
                new ConditionalBranch
                {
                    expression = expression,
                    instructions = instructions,
                },
            },
            };

        private static BooleanExpression Compare(
            string operatorKind,
            Pointer left,
            Pointer right) => new()
            {
                condition = new Condition
                {
                    type = operatorKind,
                    operand1 = left,
                    operand2 = right,
                },
            };

        private static CollectionTypeInfo ListType(TypeInfo entryTypeInfo) => new()
        {
            type = MemberKind.List,
            required = true,
            entryTypeInfo = entryTypeInfo,
        };

        private static CollectionTypeInfo DictionaryType(TypeInfo entryTypeInfo) => new()
        {
            type = MemberKind.Dictionary,
            required = true,
            entryTypeInfo = entryTypeInfo,
        };

        private static LookupTypeInfo LookupType(TypeInfo entryTypeInfo) => new()
        {
            type = MemberKind.Lookup,
            required = true,
            entryTypeInfo = entryTypeInfo,
            collectionMemberId = LookupSourceMemberId,
            collectionValueId = LookupSourceListValueId,
        };

        private static ListLiteralPointer List(params Pointer[] entries) => new()
        {
            type = PointerKind.ListLiteral,
            entries = entries,
        };

        private static DictLiteralPointer Dictionary(
            CollectionTypeInfo typeInfo,
            params (string key, string value)[] entries)
        {
            var pairs = new DictLiteralPair[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                pairs[i] = new DictLiteralPair
                {
                    key = Text(entries[i].key),
                    value = Text(entries[i].value),
                };
            }
            return new DictLiteralPointer
            {
                type = PointerKind.DictLiteral,
                typeInfo = typeInfo,
                entries = pairs,
            };
        }

        private static Variable Parameter(string id, TypeInfo typeInfo) => new()
        {
            id = id,
            typeInfo = typeInfo,
            pointer = Variable(id),
        };

        private static FunctionArgumentTypeInfo Argument(
            string name,
            MemberKind type,
            bool required = true) => new()
            {
                name = name,
                type = type,
                required = required,
            };

        private static PrimitiveTypeInfo IntType(bool required = true) => new()
        {
            type = MemberKind.Int,
            required = required,
        };

        private static PrimitiveTypeInfo NullType() => new()
        {
            type = MemberKind.Null,
            required = true,
        };

        private static EnumTypeInfo EnumType(
            string enumId,
            bool required = true) => new()
            {
                type = MemberKind.Enum,
                required = required,
                enumId = enumId,
            };

        private static PrimitiveTypeInfo BoolType() => new()
        {
            type = MemberKind.Bool,
            required = true,
        };

        private static PrimitiveTypeInfo FloatType() => new()
        {
            type = MemberKind.Float,
            required = true,
        };

        private static PrimitiveTypeInfo StringType() => new()
        {
            type = MemberKind.String,
            required = true,
        };

        private static PrimitiveTypeInfo DecimalType() => new()
        {
            type = MemberKind.Decimal,
            required = true,
        };

        private static void AssertInstructionRejected(JObject instruction)
        {
            Assert.Throws<JsonSerializationException>(() =>
                JsonConvert.DeserializeObject<Instruction>(instruction.ToString()));
        }

        private static JObject ValidForInstructionJson() => JObject.Parse(@"{
            'type':'for',
            'initializer':{
                'id':'i',
                'typeInfo':{'type':2,'required':true},
                'pointer':{'type':'value','value':{'typeInfo':{'type':2,'required':true},'value':0}}
            },
            'condition':{'condition':{
                'type':'lessThan',
                'operand1':{'type':'variable','variableId':'i'},
                'operand2':{'type':'value','value':{'typeInfo':{'type':2,'required':true},'value':1}}
            }},
            'iterator':{
                'type':'assign',
                'target':{
                    'pointer':{'type':'variable','variableId':'i'},
                    'typeInfo':{'type':2,'required':true},
                    'writability':'local'
                },
                'operator':'++',
                'pointer':{'type':'value','value':{'typeInfo':{'type':2,'required':true},'value':1}}
            },
            'instructions':[]
        }");

        private static JObject ValidForEachInstructionJson() => JObject.Parse(@"{
            'type':'forEach',
            'binding':{
                'id':'item',
                'typeInfo':{'type':2,'required':true},
                'readonly':true,
                'writability':'readOnly'
            },
            'collectionPointer':{
                'type':'listLiteral',
                'typeInfo':{'type':6,'required':true,'entryTypeInfo':{'type':2,'required':true}},
                'entries':[]
            },
            'collectionTypeInfo':{
                'type':6,
                'required':true,
                'entryTypeInfo':{'type':2,'required':true}
            },
            'instructions':[]
        }");

        private static JObject ValidTryInstructionJson() => JObject.Parse(@"{
            ""type"":""try"",
            ""instructions"":[{
                ""type"":""throw"",
                ""pointer"":{""type"":""value"",""value"":{""typeInfo"":{""type"":3,""required"":true},""value"":""boom""}}
            }],
            ""catches"":[
                {
                    ""binding"":{
                        ""id"":""message"",
                        ""typeInfo"":{""type"":3,""required"":true},
                        ""readonly"":true
                    },
                    ""filter"":{
                        ""condition"":{
                            ""type"":""equalTo"",
                            ""operand1"":{""type"":""variable"",""variableId"":""message""},
                            ""operand2"":{""type"":""value"",""value"":{""typeInfo"":{""type"":3,""required"":true},""value"":""boom""}}
                        }
                    },
                    ""instructions"":[]
                },
                {
                    ""binding"":{
                        ""id"":""fallbackMessage"",
                        ""typeInfo"":{""type"":3,""required"":true},
                        ""readonly"":true
                    },
                    ""filter"":null,
                    ""instructions"":[]
                }
            ]
        }");

        private static JObject ValidSwitchInstructionJson() => JObject.Parse(@"{
            'type':'switch',
            'selector':{
                'type':'value',
                'value':{
                    'typeInfo':{'type':2,'required':false},
                    'value':1
                }
            },
            'selectorTypeInfo':{'type':2,'required':false},
            'sections':[
                {
                    'labels':[
                        {
                            'typeInfo':{'type':2,'required':true},
                            'value':1
                        }
                    ],
                    'instructions':[{'type':'break'}]
                }
            ],
            'defaultInstructions':null
        }");

        private static ReturnInstruction Return(Pointer pointer) => new()
        {
            type = InstructionKind.Return,
            pointer = pointer,
        };

        private static VariablePointer Variable(string id) => new()
        {
            type = PointerKind.Variable,
            variableId = id,
        };

        private static ReferencePointer Reference(string valueId) => new()
        {
            type = PointerKind.Reference,
            valueId = valueId,
        };

        private static ValuePointer Number(int value) => new()
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = IntType(),
                value = JToken.FromObject(value),
            },
        };

        private static ValuePointer Literal(TypeInfo typeInfo, JToken value) => new()
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = typeInfo,
                value = value,
            },
        };

        private static ValuePointer Boolean(bool value) => new()
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = BoolType(),
                value = JToken.FromObject(value),
            },
        };

        private static ValuePointer Floating(double value, TypeInfo typeInfo) => new()
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = typeInfo,
                value = new JValue(value),
            },
        };

        private static ValuePointer Text(string value) => new()
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
                value = JToken.FromObject(value),
            },
        };

        private static KeyOfPointer Key(Pointer receiver, string key) => new()
        {
            type = PointerKind.KeyOf,
            keyOf = new KeyOf
            {
                pointer = receiver,
                key = Text(key),
            },
        };

        private static KeyOfPointer RootLevel() =>
            Key(Key(Variable("__root__"), "Save"), "Level");

        private static KeyOfPointer ThisFlag() =>
            Key(Variable("__this__"), "Flag");

        private static KeyOfPointer ThisNestedFlag() =>
            Key(Key(Variable("__this__"), "Child"), "Flag");

        private static CallFunctionPointer Call(string memberId, string callSiteId) => new()
        {
            type = PointerKind.CallFunction,
            memberId = memberId,
            receiver = CallReceiver.Instance(Variable("__this__")),
            args = Array.Empty<Pointer>(),
            callSiteId = callSiteId,
        };

        private static OperationPointer Add(Pointer left, Pointer right) => new()
        {
            type = PointerKind.Operation,
            operation = new ArithmeticOperation
            {
                type = OperationKind.Arithmetic,
                arithmetic = new ArithmeticOpInfo
                {
                    type = ArithmeticOpKind.Addition,
                    pointers = new[] { left, right },
                },
            },
        };

        private static OperationPointer Multiply(Pointer left, Pointer right) => new()
        {
            type = PointerKind.Operation,
            operation = new ArithmeticOperation
            {
                type = OperationKind.Arithmetic,
                arithmetic = new ArithmeticOpInfo
                {
                    type = ArithmeticOpKind.Multiplication,
                    pointers = new[] { left, right },
                },
            },
        };

        private static OperationPointer EqualTo(Pointer left, Pointer right) => new()
        {
            type = PointerKind.Operation,
            operation = new BooleanOperation
            {
                type = OperationKind.Boolean,
                expression = new BooleanExpression
                {
                    condition = new Condition
                    {
                        type = OperatorKind.EqualTo,
                        operand1 = left,
                        operand2 = right,
                    },
                },
            },
        };

        private static ObjectMemberValue ObjectValue(
            string id,
            string classId) => new()
            {
                id = id,
                classId = classId,
                value = new Dictionary<string, string>(),
                createdAt = "x",
                updatedAt = "x",
            };
    }
}
