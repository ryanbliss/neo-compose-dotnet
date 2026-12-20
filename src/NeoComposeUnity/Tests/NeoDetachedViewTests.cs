// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using JsonMember = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Tests
{
    /// <summary>
    /// A NeoScript temporary returned to C# is read through its generated view
    /// without becoming rows, and becomes rows the moment C# needs one: its
    /// id, a write, a subscription.
    /// </summary>
    public sealed class NeoDetachedViewTests
    {
        private const string ProjectId = "project-detached-view";

        [Test]
        public void ReturnedTemporary_ReadsWithoutRows()
        {
            NeoClient client = BuildClient();
            int before = client.sessionValues.Count;

            TestReport report = ReadReport(client, EvaluateReport(client), out object? result);

            Assert.AreEqual(5, report.Total);
            Assert.IsTrue(report.Ok, "An unwritten member reads its literal default.");
            Assert.AreEqual(1, report.Lines.Count);
            TestLine line = report.Lines[0];
            Assert.AreEqual(3, line.Score);
            Assert.AreEqual("a", line.Label);
            Assert.AreSame(line, report.Lines[0]);
            Assert.AreSame(report.Lines, report.Lines);
            Assert.AreSame(report, ReadReport(client, result));
            foreach (TestLine entry in report.Lines)
                Assert.AreSame(line, entry);
            Assert.AreEqual(before, client.sessionValues.Count, "Nothing needed a row yet.");
        }

        [Test]
        public void ReturnedTemporary_ComputesPropertiesAndCallsFunctionsWithoutRows()
        {
            NeoClient client = BuildClient();
            TestLine line = ReadReport(client, EvaluateReport(client), out _).Lines[0];
            int before = client.sessionValues.Count;

            Assert.AreEqual(6, line.Doubled);
            Assert.AreEqual(12, line.Scaled(4));
            Assert.AreEqual(312345, line.Digits(1, 2, 3, 4, 5), "Five arguments pass as an array, in order.");
            Assert.AreEqual(before, client.sessionValues.Count, "A getter or call on a temporary runs on it as itself.");

            string id = line.valueId!;

            Assert.Greater(client.sessionValues.Count, before);
            Assert.AreEqual(6, line.Doubled, "An attached view computes on its row.");
            Assert.AreEqual(9, line.Scaled(3));
            Assert.AreEqual(354321, line.Digits(5, 4, 3, 2, 1));
            Assert.AreEqual(id, line.valueId);
        }

        [Test]
        public void ReturnedTemporary_GetterReturnsStoredListEntryValues()
        {
            NeoClient client = BuildClient();
            TestLine line = ReadReport(client, EvaluateReport(client), out _).Lines[0];
            int before = client.sessionValues.Count;

            var choices = (object?[])line.StoredChoices!;

            Assert.AreEqual(before, client.sessionValues.Count, "The read ran on the temporary.");
            Assert.AreEqual(1, choices.Length);
            Assert.IsNotInstanceOf<string>(choices[0], "C# gets the entry, not its row id.");
            Assert.AreEqual("line-a", NeoGeneratedTypesSupport.ValueId(choices[0]));
        }

        [Test]
        public void GetterReturningATemporary_ReadsWithoutRows()
        {
            NeoClient client = BuildClient();
            using var line = new NeoMemberClass(client, "member-report-line", "line-a", NeoValueOwnership.Asset);
            int before = client.sessionValues.Count;

            NSGetterResult result = line.Get<NeoMemberNSProperty>("Summary").Compute("line-a");

            Assert.IsTrue(result.ok, result.error);
            Assert.IsInstanceOf<NeoScriptObject>(result.value);
            Assert.IsNull(((NeoScriptObject)result.value!).attachedId, "Deciding what the memo keeps attaches nothing.");
            Assert.AreEqual(1, ReadReport(client, result.value).Total);
            Assert.AreEqual(before, client.sessionValues.Count, "A getter's temporary needs no row, as a function's doesn't.");
        }

        [Test]
        public void GetterReturningATemporary_ReportsWhatItReadOnEveryRead()
        {
            NeoClient client = BuildClient();
            using var line = new NeoMemberClass(client, "member-report-line", "line-a", NeoValueOwnership.Asset);
            NeoMemberNSProperty summary = line.Get<NeoMemberNSProperty>("Summary");
            var first = new HashSet<string>();
            using (client.CaptureValueReads(first))
                Assert.IsTrue(summary.Compute("line-a").ok);

            // A hit replays the original evaluation's value reads.
            var second = new HashSet<string>();
            using (client.CaptureValueReads(second))
                Assert.IsTrue(summary.Compute("line-a").ok);

            CollectionAssert.Contains(first, "line-a-score");
            CollectionAssert.AreEquivalent(first, second, "An enclosing capture still hears every value read.");
        }

        [Test]
        public void GetterThatReturnedATemporary_KeepsAKeepableResultOnTheNextRead()
        {
            NeoClient client = BuildClient();
            Assert.IsTrue(client.TryGetMember("member-line-summary", out NSPropertyMember? summaryMember));
            // if (this.Score == 0) return null; return new Report { Total = this.Score, ... };
            summaryMember!.getter.instructions = new Instruction[]
            {
                new IfInstruction
                {
                    type = InstructionKind.If,
                    branches = new[]
                    {
                        new ConditionalBranch
                        {
                            expression = new BooleanExpression
                            {
                                condition = new Condition
                                {
                                    type = OperatorKind.EqualTo,
                                    operand1 = ThisScore(),
                                    operand2 = Literal(0, MemberKind.Int),
                                },
                            },
                            instructions = new Instruction[]
                            {
                                new ReturnInstruction
                                {
                                    type = InstructionKind.Return,
                                    pointer = new ValuePointer
                                    {
                                        type = PointerKind.Value,
                                        value = new Value
                                        {
                                            typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                                            value = JValue.CreateNull(),
                                        },
                                    },
                                },
                            },
                        },
                    },
                },
                new ReturnInstruction { type = InstructionKind.Return, pointer = Report(ThisScore()) },
            };
            TestLine line = ReadReport(client, EvaluateReport(client), out _).Lines[0];
            string id = line.valueId!;
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, id, out ObjectMemberValue? row));
            string scoreId = row!.value!["Score"];
            NeoMemberNSProperty summary = line.BackingNode.Get<NeoMemberNSProperty>("Summary");
            var key = new NeoClient.GetterMemoKey(
                NeoValueOwnership.Session, id, "member-line-summary", NeoValueOwnership.Session);
            Assert.IsInstanceOf<NeoScriptObject>(summary.Compute(id).value);

            // Invalidation can change the result's representation.
            client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = scoreId, value = 0 });
            Assert.IsNull(summary.Compute(id).value);
            Assert.IsNotNull(client.FindMemoizedGetter(key), "The first rebuilt result is kept, including null.");
            var captured = new HashSet<string>();
            using (client.CaptureValueReads(captured))
                Assert.IsNull(summary.Compute(id).value);
            CollectionAssert.Contains(captured, scoreId, "The kept result replays the value ids it read.");
        }

        [TestCase("list", false)]
        [TestCase("values", false)]
        [TestCase("list", true)]
        [TestCase("values", true)]
        [TestCase("dictionary", false)]
        [TestCase("dictionary", true)]
        [TestCase("set", false)]
        [TestCase("set", true)]
        [TestCase("tuple", false)]
        [TestCase("tuple", true)]
        [TestCase("tuple-list", false)]
        [TestCase("tuple-list", true)]
        public void ConstructedListGetter_SharesEntriesAcrossExecutionsAndInvalidation(string shape, bool materialize)
        {
            var finalize = new FunctionMember
            {
                id = "finalize-report",
                name = "FinalizeReport",
                projectId = ProjectId,
                kind = MemberKind.Function,
                Modifier = NeoMemberModifierKind.Static,
                returnTypeInfo = ReportType,
                argumentTypes = new[] { new FunctionArgumentTypeInfo { name = "report", type = MemberKind.Class, classId = "class-report", required = true } },
                Dispatch = NeoFunctionDispatchKind.Synchronous,
            };
            using NeoClient client = BuildClient(extraMember: finalize);
            int evaluations = 0;
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                [finalize.id] = (_, _, args, _) =>
                {
                    evaluations++;
                    if (materialize)
                    {
                        TestReport result = ReadReport(client, args[0]);
                        _ = result.valueId;
                        result.Total += 1;
                    }
                    return args[0];
                },
            });
            Assert.IsTrue(client.TryGetMember("member-line-summary", out NSPropertyMember? property));
            var listType = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = ReportType };
            var entry = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberId = finalize.id,
                receiver = CallReceiver.Static(finalize.id),
                args = new Pointer[] { Report(ThisScore()) },
                callSiteId = "finalize-report-call",
            };
            Pointer resultPointer = shape is "values" or "dictionary"
                ? new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new CollectionQueryFunction
                    {
                        type = FunctionKind.CollectionQuery,
                        info = new FunctionCollectionQueryInfo
                        {
                            op = "Values",
                            collectionPointer = new DictLiteralPointer
                            {
                                type = PointerKind.DictLiteral,
                                typeInfo = new CollectionTypeInfo { type = MemberKind.Dictionary, required = true, entryTypeInfo = ReportType },
                                entries = new[] { new DictLiteralPair { key = Literal("need", MemberKind.String), value = entry } },
                            },
                        },
                    },
                }
                : new ListLiteralPointer { type = PointerKind.ListLiteral, typeInfo = listType, entries = new Pointer[] { entry } };
            TypeInfo resultType = listType;
            if (shape == "dictionary")
            {
                resultPointer = ((CollectionQueryFunction)((FunctionPointer)resultPointer).function).info.collectionPointer;
                resultType = new CollectionTypeInfo { type = MemberKind.Dictionary, required = true, entryTypeInfo = ReportType };
            }
            else if (shape == "set")
            {
                resultPointer = new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new CollectionQueryFunction
                    {
                        type = FunctionKind.CollectionQuery,
                        info = new FunctionCollectionQueryInfo { op = "ToSet", reference = true, collectionPointer = resultPointer },
                    },
                };
                resultType = new CollectionTypeInfo { type = MemberKind.Set, required = true, entryTypeInfo = ReportType };
            }
            if (shape is "tuple" or "tuple-list")
            {
                var tupleType = new TupleTypeInfo
                {
                    type = MemberKind.Tuple,
                    required = true,
                    elements = new[] { new TupleElementTypeInfo { typeInfo = shape == "tuple-list" ? listType : ReportType }, new TupleElementTypeInfo { typeInfo = IntType } },
                };
                resultType = tupleType;
                resultPointer = new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new TupleCreateFunction
                    {
                        type = FunctionKind.TupleCreate,
                        info = new FunctionTupleCreateInfo { typeInfo = tupleType, elementPointers = new Pointer[] { shape == "tuple-list" ? resultPointer : entry, Literal(1, MemberKind.Int) } },
                    },
                };
            }
            object? Entry(object? result)
            {
                if (result is IDictionary<string, object?> dictionary)
                    return dictionary["need"];
                if (result is RuntimeSet set)
                    return set.Snapshot()[0];
                if (result is RuntimeTuple tuple)
                {
                    if (shape == "tuple-list")
                        return ((object?[])tuple[0]!)[0];
                    return tuple[0];
                }
                return ((object?[])result!)[0];
            }
            property!.returnTypeInfo = resultType;
            property.getter.typeInfo = resultType;
            property.getter.instructions = new Instruction[] { new ReturnInstruction { type = InstructionKind.Return, pointer = resultPointer } };
            TestLine owner = ReadReport(client, EvaluateReport(client), out _).Lines[0];
            string receiverId = owner.valueId!;
            NeoMemberNSProperty getter = owner.BackingNode.Get<NeoMemberNSProperty>("Summary");
            object? Read()
            {
                NSGetterResult result = getter.Compute(receiverId);
                Assert.IsTrue(result.ok, result.error);
                return Entry(result.value);
            }
            object? first = Read();
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Session, receiverId, property.id, NeoValueOwnership.Session);
            NeoClient.GetterMemoEntry memo = client.FindMemoizedGetter(key)!;
            Assert.IsNotNull(memo);
            Assert.IsFalse(memo.valueless);
            Assert.IsNotNull(memo.list);
            TestReport report = ReadReport(client, first);
            for (int i = 0; i < 100; i++)
                Assert.AreSame(report, ReadReport(client, Read()));
            var call = new CallGetterPointer
            {
                type = PointerKind.CallGetter,
                memberId = property.id,
                receiver = CallReceiver.Instance(new ReferencePointer { type = PointerKind.Reference, valueId = receiverId }),
            };
            Assert.AreSame(report, ReadReport(client, Entry(Evaluate(client, resultType, call, NeoValueOwnership.Session))));
            if (shape == "tuple-list")
            {
                var firstTuple = (RuntimeTuple)Evaluate(client, resultType, call, NeoValueOwnership.Session)!;
                var secondTuple = (RuntimeTuple)Evaluate(client, resultType, call, NeoValueOwnership.Session)!;
                Assert.AreSame(firstTuple[0], secondTuple[0], "Tuple list handles keep their identity.");
                var held = (object?[])firstTuple[0]!;
                var mutationScope = new Dictionary<string, object?> { ["held"] = held, ["entry"] = held[0] };
                NeoScriptExecutor.Execute(client, new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = new Instruction[]
                    {
                        new CollectionCallInstruction
                        {
                            type = InstructionKind.CollectionCall,
                            target = new WriteTarget { pointer = Variable("held"), typeInfo = listType, writability = WritabilityKind.Local },
                            mutation = CollectionMutationKind.Add,
                            args = new Pointer[] { Variable("entry") },
                        },
                    },
                }, mutationScope, client.CreateGetterContext(NeoValueOwnership.Session));
                // Reading a tuple element follows its existing live list handle.
                // The list a memoized tuple holds is still shared, so this add
                // reaches the getter's later answers. neo test gives each read
                // its own list.
                var readElement = new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new TupleElementFunction
                    {
                        type = FunctionKind.TupleElement,
                        info = new FunctionTupleElementInfo { tuplePointer = call, index = 0 },
                    },
                };
                var currentList = (object?[])Evaluate(client, listType, readElement, NeoValueOwnership.Session)!;
                Assert.AreEqual(2, currentList.Length);
            }
            Assert.AreEqual(1, evaluations, "Hits retain values, not merely dependencies.");
            string id = report.valueId!;
            report.Total = 19;
            // A caller's write is its own: the next read gets a new result.
            TestReport rebuilt = ReadReport(client, Read());
            Assert.AreNotEqual(id, rebuilt.valueId);
            Assert.AreEqual(materialize ? 4 : 3, rebuilt.Total);
            Assert.AreSame(rebuilt, ReadReport(client, Read()));
            Assert.AreEqual(2, evaluations);
            memo = client.FindMemoizedGetter(key)!;
            Assert.IsNotNull(memo.list);
            Assert.AreNotEqual(id, client.ImportValueReference(NeoValueOwnership.Save, id));
            var heard = new List<TestReport>();
            using IDisposable watch = owner.WatchAnyChange((_, changed, _) =>
            {
                if (changed.member.id == property.id)
                    heard.Add(ReadReport(client, Read()));
            });
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, receiverId, out ObjectMemberValue? row));
            client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = row!.value!["Score"], value = 8 });
            Assert.AreEqual(1, heard.Count);
            Assert.AreEqual(3, evaluations, "Notification preparation, callback, and consumer share one rebuild.");
            Assert.AreSame(heard[0], ReadReport(client, Read()));
            Assert.AreEqual(materialize ? 9 : 8, heard[0].Total);
            Assert.AreEqual(19, report.Total, "Existing holders retain the retired result.");
            client.Dispose();
            Assert.IsNull(memo.list, "Disposal releases cached graphs, including entries retained by a property view.");
            Assert.IsNull(client.FindMemoizedGetter(key));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ConstructedListGetter_ACallerWriteToItsFieldListIsItsOwn(bool nested)
        {
            using NeoClient client = BuildClient();
            Assert.IsTrue(client.TryGetMember("member-line-summary", out NSPropertyMember? property));
            var listType = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = LineType };
            var resultType = nested
                ? new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = listType }
                : listType;
            Pointer field = Key(Report(ThisScore()), "Lines");
            property!.returnTypeInfo = resultType;
            property.getter.typeInfo = resultType;
            property.getter.instructions = new Instruction[]
            {
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = nested ? new ListLiteralPointer { type = PointerKind.ListLiteral, typeInfo = resultType, entries = new[] { field } } : field,
                },
            };
            using var line = new NeoMemberClass(client, "member-report-line", "line-a", NeoValueOwnership.Asset);
            var getter = line.Get<NeoMemberNSProperty>("Summary");
            object?[] Read()
            {
                var result = getter.Compute("line-a");
                Assert.IsTrue(result.ok, result.error);
                var value = (object?[])result.value!;
                return nested ? (object?[])value[0]! : value;
            }
            var first = Read();
            Assert.AreSame(first[0], Read()[0]);
            Assert.IsTrue(NeoGeneratedTypesSupport.TryGetDetachedCollectionOrigin(first, out var origin));
            TestReport owner = ReadReport(client, origin!.owner);
            TestLine added = NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass(client,
                Evaluate(client, LineType, Line()), true, TestLine.Create, TestLine.CreateWritable, TestLine.CreateDetached);
            owner.Lines.Add(added);
            Assert.AreEqual(1, Read().Length, "The next read gets a new list.");
            Assert.AreSame(Read()[0], Read()[0]);
            _ = owner.valueId;
            Assert.AreEqual(2, owner.Lines.Count, "The caller keeps the list it wrote, materialized or not.");
            Assert.AreEqual(1, Read().Length);
        }

        [TestCase(32)]
        [TestCase(256)]
        public void ConstructedListGetter_EagerSiblingProjectionEvaluatesOnce(int count)
        {
            var finalize = new FunctionMember
            {
                id = "finalize-report",
                name = "FinalizeReport",
                projectId = ProjectId,
                kind = MemberKind.Function,
                Modifier = NeoMemberModifierKind.Static,
                returnTypeInfo = ReportType,
                argumentTypes = new[] { new FunctionArgumentTypeInfo { name = "report", type = MemberKind.Class, classId = "class-report", required = true } },
                Dispatch = NeoFunctionDispatchKind.Synchronous,
            };
            using NeoClient client = BuildClient(extraMember: finalize);
            int evaluations = 0;
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                [finalize.id] = (_, _, args, _) =>
                {
                    evaluations++;
                    _ = ReadReport(client, args[0]).valueId;
                    return args[0];
                },
            });
            Assert.IsTrue(client.TryGetMember("member-line-summary", out NSPropertyMember? property));
            var listType = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = LineType };
            var lines = new Pointer[count];
            for (int i = 0; i < count; i++)
                lines[i] = Line();
            var report = Report(ThisScore());
            ((ClassConstructorFunction)report.function).info.fields[1].valuePointer = new ListLiteralPointer
            {
                type = PointerKind.ListLiteral,
                typeInfo = listType,
                entries = lines,
            };
            property!.returnTypeInfo = listType;
            property.getter.typeInfo = listType;
            property.getter.instructions = new Instruction[]
            {
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = new FunctionPointer
                    {
                        type = PointerKind.Function,
                        function = new CollectionQueryFunction
                        {
                            type = FunctionKind.CollectionQuery,
                            info = new FunctionCollectionQueryInfo
                            {
                                op = "Reverse",
                                collectionPointer = Key(new CallFunctionPointer
                                {
                                    type = PointerKind.CallFunction, memberId = finalize.id, receiver = CallReceiver.Static(finalize.id),
                                    args = new Pointer[] { report }, callSiteId = "finalize-report-call",
                                }, "Lines"),
                            },
                        },
                    },
                },
            };
            using var source = new NeoMemberClass(client, "member-report-line", "line-a", NeoValueOwnership.Asset);
            var getter = source.Get<NeoMemberNSProperty>("Summary");
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var first = getter.Compute("line-a");
            timer.Stop();
            Assert.IsTrue(first.ok, first.error);
            double cold = timer.Elapsed.TotalMilliseconds;
            var entries = (object?[])first.value!;
            Assert.AreEqual(count, entries.Length);
            string? id = NeoGeneratedTypesSupport.ValueId(entries[0]);
            timer.Restart();
            for (int i = 0; i < 100; i++)
            {
                var result = getter.Compute("line-a");
                Assert.IsTrue(result.ok, result.error);
                Assert.AreEqual(id, NeoGeneratedTypesSupport.ValueId(((object?[])result.value!)[0]));
            }
            timer.Stop();
            Assert.AreEqual(1, evaluations);
            TestContext.WriteLine($"eager siblings={count} cold-ms={cold:F3} cached-read-ms={timer.Elapsed.TotalMilliseconds / 100:F4} evaluations={evaluations}");
        }

        [Test]
        public void ConstructedGetter_SharesItsResultAcrossExecutionsUntilACallerWrites()
        {
            using NeoClient client = BuildClient();
            using var line = new NeoMemberClass(client, "member-report-line", "line-a", NeoValueOwnership.Asset);
            NeoMemberNSProperty getter = line.Get<NeoMemberNSProperty>("Summary");
            object? first = getter.Compute("line-a").value;
            TestReport report = ReadReport(client, first);
            var call = new CallGetterPointer
            {
                type = PointerKind.CallGetter,
                memberId = "member-line-summary",
                receiver = CallReceiver.Instance(new ReferencePointer { type = PointerKind.Reference, valueId = "line-a" }),
            };
            Assert.AreSame(first, getter.Compute("line-a").value);
            Assert.AreSame(first, Evaluate(client, ReportType, call, NeoValueOwnership.Asset), "Nested dispatch shares the C# memo.");
            Assert.AreSame(first, Evaluate(client, ReportType, call, NeoValueOwnership.Asset), "A later execution keeps the result alive.");
            report.Total = 19;
            TestReport next = ReadReport(client, getter.Compute("line-a").value);
            Assert.AreNotSame(report, next, "A caller's write is its own.");
            Assert.AreEqual(1, next.Total);
            Assert.AreSame(next, ReadReport(client, Evaluate(client, ReportType, call, NeoValueOwnership.Asset)));
            string id = report.valueId!;
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, id, out ObjectMemberValue? _));
            Assert.AreEqual(19, report.Total);
            Assert.AreNotEqual(id, ReadReport(client, getter.Compute("line-a").value).valueId);
        }

        [Test]
        public void ConstructedGetter_WatcherRebuildsOnceAndForgettingReleasesTheResult()
        {
            using NeoClient client = BuildClient();
            TestLine line = ReadReport(client, EvaluateReport(client), out _).Lines[0];
            string id = line.valueId!;
            NeoMemberNSProperty getter = line.BackingNode.Get<NeoMemberNSProperty>("Summary");
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Session, id, "member-line-summary", NeoValueOwnership.Session);
            object? first = getter.Compute(id).value;
            NeoClient.GetterMemoEntry entry = client.FindMemoizedGetter(key)!;
            Assert.IsNotNull(entry);
            Assert.IsFalse(entry.valueless);
            var heard = new List<object?>();
            using IDisposable watch = line.WatchAnyChange((_, changed, _) =>
            {
                if (changed.member.id == "member-line-summary")
                    heard.Add(getter.Compute(id).value);
            });
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, id, out ObjectMemberValue? row));
            client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = row!.value!["Score"], value = 8 });
            Assert.AreEqual(1, heard.Count);
            Assert.AreNotSame(first, heard[0]);
            Assert.AreSame(heard[0], getter.Compute(id).value, "The watcher already rebuilt it.");
            Assert.AreEqual(8, ReadReport(client, heard[0]).Total);
            Assert.IsTrue(entry.forgotten);
            Assert.IsNull(entry.scalar, "A property node retaining a forgotten entry must not retain its constructed graph.");
            Assert.AreEqual(3, ReadReport(client, first).Total, "Existing holders retain the old value.");
            client.EnterScriptWrites();
            try
            {
                client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = row.value["Score"], value = 9 });
                client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = row.value["Score"], value = 10 });
                Assert.AreEqual(1, heard.Count, "A held execution defers notifications.");
            }
            finally
            {
                client.ExitScriptWrites();
            }
            Assert.AreEqual(2, heard.Count, "The execution produces one notification and rebuild.");
            Assert.AreEqual(10, ReadReport(client, heard[1]).Total);
            Assert.AreSame(heard[1], getter.Compute(id).value);
        }

        [TestCase(NeoValueOwnership.Session)]
        [TestCase(NeoValueOwnership.Save)]
        public void ConstructedGetter_AssignmentCopiesItsOwnedGraph(NeoValueOwnership destination)
        {
            using NeoClient client = BuildClient();
            using var line = new NeoMemberClass(client, "member-report-line", "line-a", NeoValueOwnership.Asset);
            NeoMemberNSProperty getter = line.Get<NeoMemberNSProperty>("Summary");
            TestReport report = ReadReport(client, getter.Compute("line-a").value);
            string original = report.valueId!;
            string copy = client.ImportValueReference(destination, original);
            Assert.AreNotEqual(original, copy);
            Assert.IsTrue(client.TryGetValue(destination, copy, out ObjectMemberValue? copied));
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, original, out ObjectMemberValue? source));
            Assert.AreNotEqual(source!.value!["Lines"], copied!.value!["Lines"]);
            client.SetWritableValue(destination, new NumberMemberValue { id = copied.value["Total"], value = 25 });
            Assert.AreEqual(1, report.Total);
            report.Total = 33;
            Assert.IsTrue(client.TryGetValue(destination, copied.value["Total"], out NumberMemberValue? copiedTotal));
            Assert.AreEqual(25, copiedTotal!.value);
            Assert.AreEqual(1, ReadReport(client, getter.Compute("line-a").value).Total, "The caller's write is its own.");
            // Owned children of the shared result also copy when assigned.
            string child = report.Lines[0].valueId!;
            Assert.AreNotEqual(child, client.ImportValueReference(destination, child));
            TestLine added = NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass(
                client, Evaluate(client, LineType, Line()), true, TestLine.Create, TestLine.CreateWritable, TestLine.CreateDetached);
            report.Lines.Add(added);
            string addedId = added.valueId!;
            Assert.AreNotEqual(addedId, client.ImportValueReference(destination, addedId),
                "A child added after materialization inherits the shared owner's copy semantics.");
        }

        [Test]
        public void ConstructedGetter_AnOuterGetterKeepsItsAnswerAfterACallerWritesToTheSharedResult()
        {
            using NeoClient client = BuildClient();
            ConfigureSummaryTotalGetter(client);
            using var line = new NeoMemberClass(client, "member-report-line", "line-a", NeoValueOwnership.Asset);
            NeoMemberNSProperty summary = line.Get<NeoMemberNSProperty>("Summary");
            NeoMemberNSProperty total = line.Get<NeoMemberNSProperty>("Doubled");
            object? shared = summary.Compute("line-a").value;
            Assert.AreEqual(1, Convert.ToInt32(total.Compute("line-a").value));
            ReadReport(client, shared).Total = 29;
            Assert.AreEqual(1, Convert.ToInt32(total.Compute("line-a").value));
            Assert.AreNotSame(shared, summary.Compute("line-a").value, "The caller keeps the result it wrote.");
            Assert.AreEqual(29, ReadReport(client, shared).Total);
        }

        private static void ConfigureSummaryTotalGetter(NeoClient client, string field = "Total")
        {
            Assert.IsTrue(client.TryGetMember("member-line-doubled", out NSPropertyMember? outer));
            outer!.getter.instructions = new Instruction[]
            {
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = Key(new CallGetterPointer
                    {
                        type = PointerKind.CallGetter, memberId = "member-line-summary",
                        receiver = CallReceiver.Instance(Variable("__this__")),
                    }, field),
                },
            };
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ConstructedGetter_AttachedDuringEvaluationDoesNotDependOnItsOwnOutput(bool importSharedChild)
        {
            var finalize = new FunctionMember
            {
                id = "finalize-report",
                name = "FinalizeReport",
                projectId = ProjectId,
                kind = MemberKind.Function,
                Modifier = NeoMemberModifierKind.Static,
                returnTypeInfo = ReportType,
                argumentTypes = new[] { new FunctionArgumentTypeInfo { name = "report", type = MemberKind.Class, classId = "class-report", required = true } },
                Dispatch = NeoFunctionDispatchKind.Synchronous,
            };
            using NeoClient client = BuildClient(extraMember: finalize);
            using var line = new NeoMemberClass(client, "member-report-line", "line-a", NeoValueOwnership.Asset);
            NeoMemberNSProperty getter = line.Get<NeoMemberNSProperty>("Summary");
            string? sharedChildId = importSharedChild
                ? ReadReport(client, getter.Compute("line-a").value).Lines[0].valueId
                : null;
            client.InvalidateGetterMemo();
            int evaluations = 0;
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                [finalize.id] = (_, _, args, _) =>
                {
                    evaluations++;
                    TestReport report = ReadReport(client, args[0]);
                    _ = report.valueId;
                    report.Total += 1;
                    if (importSharedChild)
                        NeoGeneratedTypesSupport.SetValue((NeoMemberClassWritable)report.Lines[0].BackingNode,
                            "Score", NeoGeneratedTypesSupport.Value(report.Lines[0].Score + 1));
                    return args[0];
                },
            });
            Assert.IsTrue(client.TryGetMember("member-line-summary", out NSPropertyMember? property));
            property!.getter.instructions = new Instruction[]
            {
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = new CallFunctionPointer
                    {
                        type = PointerKind.CallFunction, memberId = finalize.id, receiver = CallReceiver.Static(finalize.id),
                        args = new Pointer[] { Report(ThisScore(), sharedChildId is null ? null : new ReferencePointer { type = PointerKind.Reference, valueId = sharedChildId }) }, callSiteId = "finalize-report-call",
                    },
                },
            };
            ConfigureSummaryTotalGetter(client);
            NeoMemberNSProperty outerGetter = line.Get<NeoMemberNSProperty>("Doubled");
            Assert.AreEqual(2, Convert.ToInt32(outerGetter.Compute("line-a").value), "Construct inside a nested getter first.");
            NSGetterResult first = getter.Compute("line-a");
            Assert.IsTrue(first.ok, first.error);
            TestReport report = ReadReport(client, first.value);
            Assert.AreEqual(2, report.Total);
            Assert.AreEqual(report.valueId, ReadReport(client, getter.Compute("line-a").value).valueId);
            Assert.AreEqual(1, evaluations, "Reading and writing the newly constructed output never invalidates its own getter.");
            report.Total = 17;
            Assert.AreEqual(2, Convert.ToInt32(outerGetter.Compute("line-a").value), "A caller's write is its own, so the enclosing getter keeps its answer.");
            TestReport rebuilt = ReadReport(client, getter.Compute("line-a").value);
            Assert.AreNotEqual(report.valueId, rebuilt.valueId);
            Assert.AreEqual(2, rebuilt.Total);
            Assert.AreEqual(2, evaluations);
            if (importSharedChild)
            {
                Assert.AreEqual(4, report.Lines[0].Score);
                Assert.AreNotEqual(sharedChildId, report.Lines[0].valueId);
                NeoGeneratedTypesSupport.SetValue((NeoMemberClassWritable)report.Lines[0].BackingNode,
                    "Score", NeoGeneratedTypesSupport.Value(41));
                Assert.AreEqual(rebuilt.valueId, ReadReport(client, getter.Compute("line-a").value).valueId);
                Assert.AreEqual(2, evaluations, "A write to the caller's old result leaves the new one alone.");
            }
            Assert.AreNotEqual(report.valueId, client.ImportValueReference(NeoValueOwnership.Save, report.valueId!));
            Assert.AreNotEqual(rebuilt.valueId, client.ImportValueReference(NeoValueOwnership.Save, rebuilt.valueId!));
        }

        [Test]
        public void ConstructedGetter_ClassCloneSurvivesNestedScalarConsumersAndCopiesOnAssignment()
        {
            using NeoClient client = BuildClient();
            TestLine source = ReadReport(client, EvaluateReport(client), out _).Lines[0];
            string id = source.valueId!;
            Assert.IsTrue(client.TryGetMember("member-line-summary", out NSPropertyMember? property));
            property!.returnTypeInfo = LineType;
            property.getter.typeInfo = LineType;
            property.getter.instructions = new Instruction[]
            {
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = new FunctionPointer
                    {
                        type = PointerKind.Function,
                        function = new ClassCloneFunction
                        {
                            type = FunctionKind.ClassClone,
                            info = new FunctionClassCloneInfo { receiverPointer = Variable("__this__"), schemaClassInfo = LineType },
                        },
                    },
                },
            };
            ConfigureSummaryTotalGetter(client, "Score");
            NeoMemberNSProperty getter = source.BackingNode.Get<NeoMemberNSProperty>("Summary");
            NeoMemberNSProperty outer = source.BackingNode.Get<NeoMemberNSProperty>("Doubled");
            Assert.AreEqual(3, Convert.ToInt32(outer.Compute(id).value));
            TestLine ReadClone() => NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass(
                client, getter.Compute(id).value, true, TestLine.Create, TestLine.CreateWritable, TestLine.CreateDetached);
            TestLine clone = ReadClone();
            string cloneId = clone.valueId!;
            Assert.AreEqual(3, clone.Score, "The memo retains the clone after the outer execution returns a scalar.");
            NeoGeneratedTypesSupport.SetValue((NeoMemberClassWritable)clone.BackingNode, "Score", NeoGeneratedTypesSupport.Value(17));
            Assert.AreEqual(3, Convert.ToInt32(outer.Compute(id).value), "A caller's write is its own.");
            Assert.AreNotEqual(cloneId, ReadClone().valueId);
            Assert.AreEqual(3, ReadClone().Score);
            Assert.AreNotEqual(cloneId, client.ImportValueReference(NeoValueOwnership.Save, cloneId));
            NeoGeneratedTypesSupport.SetValue((NeoMemberClassWritable)source.BackingNode, "Score", NeoGeneratedTypesSupport.Value(8));
            Assert.AreNotEqual(cloneId, ReadClone().valueId);
            Assert.AreEqual(8, ReadClone().Score);
            Assert.AreEqual(17, clone.Score);
        }

        [Test]
        public void ReturnedTemporary_AttachesWhenItsIdIsNeeded()
        {
            NeoClient client = BuildClient();
            TestReport report = ReadReport(client, EvaluateReport(client), out object? result);
            NeoList<TestLine> lines = report.Lines;
            TestLine line = lines[0];
            int before = client.sessionValues.Count;

            string id = report.valueId!;

            Assert.Greater(client.sessionValues.Count, before);
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, id, out ObjectMemberValue? row));
            Assert.AreEqual("class-report", row!.classId);
            Assert.AreEqual(5, report.Total);
            Assert.AreEqual(1, lines.Count, "A list read before the owner attached reads its row after.");
            Assert.AreEqual(3, lines[0].Score);
            Assert.IsNotNull(line.valueId, "The entry attached with its owner.");
            Assert.AreEqual(3, line.Score);
            Assert.AreSame(report, ReadReport(client, result));
        }

        [Test]
        public void ReadingItsId_KeepsTheView()
        {
            NeoClient client = BuildClient();
            TestLine line = NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass(
                client,
                Evaluate(client, LineType, Line()),
                true,
                null,
                TestLine.CreateWritable,
                TestLine.CreateDetached);

            string id = line.valueId!;

            Assert.IsNotNull(line.PendingValue, "An id needs the rows, not a node.");
            Assert.AreSame(line, NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass(
                client,
                Evaluate(client, LineType, new ReferencePointer { type = PointerKind.Reference, valueId = id }),
                true,
                null,
                TestLine.CreateWritable,
                TestLine.CreateDetached));
            Assert.AreEqual(3, line.Score);
            Assert.AreEqual(id, line.valueId);
        }

        [Test]
        public void ReturnedTemporary_WritesLandOnItsRow()
        {
            NeoClient client = BuildClient();
            TestReport report = ReadReport(client, EvaluateReport(client), out _);
            NeoList<TestLine> lines = report.Lines;

            report.Total = 9;
            lines.RemoveAt(0);

            Assert.AreEqual(9, report.Total);
            Assert.AreEqual(0, lines.Count);
            Assert.AreEqual(0, report.Lines.Count);
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, report.valueId!, out ObjectMemberValue? row));
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, row!.value!["Total"], out NumberMemberValue? total));
            Assert.AreEqual(9, Convert.ToInt32(total!.BoxedValue));
        }

        [Test]
        public void DisposingAPendingView_MakesNoRows()
        {
            NeoClient client = BuildClient();
            int before = client.sessionValues.Count;
            TestReport report = ReadReport(client, EvaluateReport(client), out _);

            report.Dispose();

            Assert.AreEqual(before, client.sessionValues.Count);
        }

        [Test]
        public void UnsavedTemporary_IsReadOnly()
        {
            NeoClient client = BuildClient();

            TestReport report = NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass(
                client,
                EvaluateReport(client),
                false,
                null,
                TestReport.CreateWritable,
                TestReport.CreateDetached);

            Assert.IsTrue(report.IsReadOnly);
            Assert.IsFalse(report.TryWritable(out TestReport _));
            Assert.AreEqual(5, report.Total);
        }

        [Test]
        public void DisposedView_IsNotReused()
        {
            NeoClient client = BuildClient();
            TestReport report = ReadReport(client, EvaluateReport(client), out object? result);
            int before = client.sessionValues.Count;

            report.Dispose();
            TestReport again = ReadReport(client, result);

            Assert.AreNotSame(report, again);
            Assert.AreEqual(5, again.Total);
            Assert.Throws<ObjectDisposedException>(() => _ = report.valueId);
            Assert.AreEqual(before, client.sessionValues.Count, "A disposed view never attaches.");
        }

        [Test]
        public void PendingView_ReadByNeoScript_DoesNotAttach()
        {
            NeoClient client = BuildClient();
            TestReport report = ReadReport(client, EvaluateReport(client), out _);
            int before = client.sessionValues.Count;

            object? total = NSGetterEvaluator.Evaluate(
                new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true },
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = new KeyOfPointer
                            {
                                type = PointerKind.KeyOf,
                                keyOf = new KeyOf
                                {
                                    pointer = new VariablePointer { type = PointerKind.Variable, variableId = "__this__" },
                                    key = Literal("Total", MemberKind.String),
                                },
                            },
                        },
                    },
                },
                new NSGetterEvaluator.Context(client, report, null));

            Assert.AreEqual(5, Convert.ToInt32(total));
            Assert.IsNotNull(report.PendingValue);
            Assert.AreEqual(before, client.sessionValues.Count);
        }

        [Test]
        public void ListAdd_ThroughAPendingView_AttachesTheOwner()
        {
            NeoClient client = BuildClient();
            TestReport report = ReadReport(client, EvaluateReport(client), out _);
            NeoList<TestLine> lines = report.Lines;
            TestLine added = NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass(
                client,
                Evaluate(client, LineType, Line()),
                true,
                null,
                TestLine.CreateWritable,
                TestLine.CreateDetached);

            lines.Add(added);

            Assert.IsNull(report.PendingValue);
            Assert.AreEqual(2, lines.Count);
            Assert.AreEqual(2, report.Lines.Count);
            Assert.AreEqual(added.valueId, lines[1].valueId);
        }

        [Test]
        public void RemovingAnEntry_KeepsTheComputedNodeItsSiblingsShare()
        {
            NeoClient client = BuildClient();
            TestReport report = ReadReport(client, EvaluateReport(client), out _);
            NeoList<TestLine> lines = report.Lines;
            lines.Add(NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass(
                client,
                Evaluate(client, LineType, Line()),
                true,
                null,
                TestLine.CreateWritable,
                TestLine.CreateDetached));
            NeoMember kept = lines[0].BackingNode.Get<NeoMember>("Doubled");
            Assert.AreSame(kept, lines[1].BackingNode.Get<NeoMember>("Doubled"),
                "A value-less member's node is shared by every instance.");

            lines.RemoveAt(1);

            Assert.IsFalse(kept.isDisposed, "The remaining entry still holds the shared node.");
            Assert.AreSame(kept, lines[0].BackingNode.Get<NeoMember>("Doubled"));
            Assert.AreEqual(6, lines[0].Doubled);
        }

        [Test]
        public void Subscribing_AttachesThePendingView()
        {
            NeoClient client = BuildClient();
            TestReport report = ReadReport(client, EvaluateReport(client), out _);
            int before = client.sessionValues.Count;

            using IDisposable subscription = report.WatchAnyChange((_, _, _) => { });

            Assert.IsNull(report.PendingValue);
            Assert.Greater(client.sessionValues.Count, before);
        }

        [Test]
        public void DecliningFactory_TakesTheRowPath()
        {
            // A base class's factory declines a subclass it has no arm for.
            NeoClient client = BuildClient();
            int before = client.sessionValues.Count;

            TestReport report = NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass(
                client,
                EvaluateReport(client),
                true,
                null,
                TestReport.CreateWritable,
                static (_, _, _) => null);

            Assert.IsNull(report.PendingValue);
            Assert.IsNotNull(report.valueId);
            Assert.Greater(client.sessionValues.Count, before);
            Assert.AreEqual(5, report.Total);
        }

        [TestCase(2.5)]
        [TestCase(double.PositiveInfinity)]
        public void NonIntegralInt_IsNotStoredInASlot(double total)
        {
            // `new Report { Total = 2.5 }`: an Int slot takes only integral
            // numbers, so the construction takes the row path.
            NeoClient client = BuildClient();

            Assert.IsNotInstanceOf<NeoScriptObject>(Evaluate(client, ReportType, Report(Literal(total, MemberKind.Float))));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LookupField_LivesInASlot(bool fromDefault)
        {
            // `new Pick { Choice = line }`, or `new Pick()` whose Choice
            // defaults to that line: the slot holds the selected ids, and a
            // read resolves them as the row's read does.
            NeoClient client = BuildClient(choiceDefault: fromDefault);
            int before = client.sessionValues.Count;
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var scope = new Dictionary<string, object?>
            {
                ["pick"] = NSGetterEvaluator.EvaluatePointer(
                    fromDefault
                        ? Construct(PickType)
                        : Construct(PickType, Field("Choice", "member-pick-choice", Reference("line-a"))),
                    new Dictionary<string, object?>(),
                    ctx),
            };

            object? label = NSGetterEvaluator.EvaluatePointer(
                Key(Key(Variable("pick"), "Choice"), "Label"),
                scope,
                ctx);

            Assert.IsInstanceOf<NeoScriptObject>(scope["pick"]);
            var pick = (NeoScriptObject)scope["pick"]!;
            Assert.AreEqual("line-a", pick.Slot(pick.plan.slotByKey["Choice"]));
            Assert.AreEqual("asset line", label);
            Assert.AreEqual(before, client.sessionValues.Count, "Nothing needed a row yet.");
            // Its row, once needed, holds the same selection.
            string id = NSGetterEvaluator.AttachDetached(pick, null);
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, id, out ObjectMemberValue? row));
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, row!.value!["Choice"], out ArrayMemberValue? choice));
            CollectionAssert.AreEqual(new[] { "line-a" }, choice!.value);
        }

        [Test]
        public void ReferenceEquality_ComparesTemporariesWithoutRows()
        {
            // Twin temporaries are distinct by identity; comparing them, or
            // looking one up in a list, never attaches either one.
            NeoClient client = BuildClient();
            int before = client.sessionValues.Count;
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var scope = new Dictionary<string, object?>();
            foreach (string name in new[] { "a", "b" })
            {
                scope[name] = NSGetterEvaluator.EvaluatePointer(
                    Construct(PickType, Field("Choice", "member-pick-choice", Reference("line-a"))),
                    scope,
                    ctx);
            }
            scope["picks"] = new object?[] { scope["a"] };
            object? Equal(string left, string right) => NSGetterEvaluator.EvaluatePointer(
                new OperationPointer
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
                                operand1 = Variable(left),
                                operand2 = Variable(right),
                                reference = true,
                            },
                        },
                    },
                },
                scope,
                ctx);
            object? Contains(string target) => NSGetterEvaluator.EvaluatePointer(
                new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new ContainsFunction
                    {
                        type = FunctionKind.Contains,
                        info = new FunctionCollectionContainsInfo
                        {
                            collectionPointer = Variable("picks"),
                            valuePointer = Variable(target),
                            reference = true,
                        },
                    },
                },
                scope,
                ctx);

            Assert.AreEqual(false, Equal("a", "b"));
            Assert.AreEqual(true, Equal("a", "a"));
            Assert.AreEqual(false, Contains("b"));
            Assert.AreEqual(true, Contains("a"));
            Assert.IsNull(((NeoScriptObject)scope["a"]!).attachedId);
            Assert.IsNull(((NeoScriptObject)scope["b"]!).attachedId);
            Assert.AreEqual(before, client.sessionValues.Count, "Nothing needed a row.");
        }

        [Test]
        public void LookupField_ResolvesFromCSharpWithoutRows()
        {
            // `new Pick { Choice = line }` read from C#: the slot's selected id
            // resolves to the line without building the temporary's rows.
            NeoClient client = BuildClient();
            int before = client.sessionValues.Count;
            object? result = Evaluate(
                client,
                PickType,
                Construct(PickType, Field("Choice", "member-pick-choice", Reference("line-a"))));
            TestPick pick = NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass(
                client,
                result,
                true,
                null,
                TestPick.CreateWritable,
                TestPick.CreateDetached);

            TestLine choice = pick.Choice;

            Assert.AreEqual("asset line", choice.Label);
            Assert.AreEqual(1, choice.Score);
            Assert.AreEqual(before, client.sessionValues.Count, "Nothing needed a row yet.");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MultiSelection_BuildsRows(bool lookup)
        {
            // A multi-selection can be mutated through a variable holding
            // it, which only a row tracks.
            NeoClient client = lookup
                ? BuildClient(choiceSelection: NeoMemberSelectionKind.Multi)
                : BuildClient(modeSelection: NeoMemberSelectionKind.Multi);

            object? picked = Evaluate(
                client,
                PickType,
                Construct(PickType, Field("Choice", "member-pick-choice", Reference("line-a"))));

            Assert.IsNotInstanceOf<NeoScriptObject>(picked);
        }

        [Test]
        public void EnumAlias_ReadsTheSlot()
        {
            // `var mode = pick.Mode; pick.Mode = .B; mode` reads .B, as an
            // alias of the member's row does. So does an alias of what that
            // read returned, through a second assignment.
            NeoClient client = BuildClient();
            int before = client.sessionValues.Count;
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var scope = new Dictionary<string, object?>
            {
                ["a"] = new object?[] { "option-a" },
                ["b"] = new object?[] { "option-b" },
            };
            scope["pick"] = NSGetterEvaluator.EvaluatePointer(
                Construct(PickType, Field("Choice", "member-pick-choice", Reference("line-a"))),
                scope,
                ctx);
            scope["mode"] = NSGetterEvaluator.EvaluatePointer(Key(Variable("pick"), "Mode"), scope, ctx);

            void AssignMode(string option) => NeoScriptExecutor.Execute(client, new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                instructions = new Instruction[]
                {
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        target = new WriteTarget
                        {
                            pointer = Key(Variable("pick"), "Mode"),
                            typeInfo = new EnumTypeInfo
                            {
                                type = MemberKind.Enum,
                                required = true,
                                enumId = "enum-mode",
                            },
                            writability = WritabilityKind.Local,
                        },
                        operatorValue = "=",
                        pointer = Variable(option),
                    },
                },
            }, scope, ctx);

            AssignMode("b");
            scope["again"] = NSGetterEvaluator.EvaluatePointer(Variable("mode"), scope, ctx);
            Assert.That(scope["again"], Is.EqualTo(new object?[] { "option-b" }));
            AssignMode("a");

            Assert.That(
                NSGetterEvaluator.EvaluatePointer(Variable("again"), scope, ctx),
                Is.EqualTo(new object?[] { "option-a" }));
            Assert.IsNull(((NeoScriptObject)scope["pick"]!).attachedId);
            Assert.AreEqual(before, client.sessionValues.Count, "Nothing needed a row.");
        }

        [TestCase(null)]
        [TestCase("member-report-lines")]
        public void ProbingPendingCollectionsKeepsAnUnrelatedReceiverDetached(string? memberId)
        {
            using NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var scope = new NeoScriptScope();
            var report = (NeoScriptObject)NSGetterEvaluator.EvaluatePointer(Report(Literal(5, MemberKind.Int)), scope, ctx)!;
            scope["report"] = report;
            client.SetWritableValue(NeoValueOwnership.Session, new ArrayMemberValue { id = "other", value = Array.Empty<string>() });
            client.EnterScriptWrites();
            try
            {
                var batch = client.ScriptWriteBatch("other")!;
                batch.Stage(write => write.List(NeoValueOwnership.Session, "other", ctx, null));
                var field = Key(Variable("report"), "Lines");
                field.memberId = memberId;
                var pending = NSGetterEvaluator.EvalPendingCollection(field,
                    NSGetterEvaluator.PendingRead.Count, scope, ctx, out var lines);
                Assert.IsNull(pending);
                Assert.AreEqual(1, ((object?[])lines!).Length);
                Assert.IsNull(report.attachedId);
            }
            finally
            {
                client.ExitScriptWrites();
            }
        }

        [TestCase(CollectionMutationKind.Add, 2)]
        [TestCase(CollectionMutationKind.Insert, 2)]
        [TestCase(CollectionMutationKind.Clear, 0)]
        public void ListAlias_MutatesTheSlot(string mutation, int expected)
        {
            // `var lines = report.Lines; lines.<mutation>(...)` mutates the
            // report's list, as an alias of a row-backed list does. An Add
            // appends to the slot; anything else goes through the row.
            NeoClient client = BuildClient();
            int before = client.sessionValues.Count;
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var scope = new Dictionary<string, object?>();
            scope["report"] = NSGetterEvaluator.EvaluatePointer(Report(Literal(5, MemberKind.Int)), scope, ctx);
            scope["lines"] = NSGetterEvaluator.EvaluatePointer(Key(Variable("report"), "Lines"), scope, ctx);

            NeoScriptExecutor.Execute(client, new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                instructions = new Instruction[]
                {
                    new CollectionCallInstruction
                    {
                        type = InstructionKind.CollectionCall,
                        target = new WriteTarget
                        {
                            pointer = Variable("lines"),
                            typeInfo = new CollectionTypeInfo
                            {
                                type = MemberKind.List,
                                required = true,
                                entryTypeInfo = LineType,
                            },
                            writability = WritabilityKind.Local,
                        },
                        mutation = mutation,
                        args = mutation == CollectionMutationKind.Add
                            ? new Pointer[] { Line() }
                            : mutation == CollectionMutationKind.Insert
                                ? new Pointer[] { Literal(0, MemberKind.Int), Line() }
                                : Array.Empty<Pointer>(),
                    },
                },
            }, scope, ctx);

            var report = (NeoScriptObject)scope["report"]!;
            Assert.AreEqual(expected, ((object?[])NSGetterEvaluator.EvaluatePointer(Key(Variable("report"), "Lines"), scope, ctx)!).Length);
            Assert.AreEqual(expected, ((object?[])NSGetterEvaluator.EvaluatePointer(Variable("lines"), scope, ctx)!).Length);
            if (mutation == CollectionMutationKind.Add)
            {
                Assert.IsNull(report.attachedId);
                Assert.AreEqual(before, client.sessionValues.Count, "An Add needs no row.");
            }
            else
            {
                Assert.IsNotNull(report.attachedId);
            }
        }

        [Test]
        public void ListAdd_SealsItsAppendBufferWhenTheExecutionExits()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var scope = new Dictionary<string, object?>();
            var add = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                instructions = new Instruction[]
                {
                    new CollectionCallInstruction
                    {
                        type = InstructionKind.CollectionCall,
                        target = new WriteTarget
                        {
                            pointer = Variable("lines"),
                            typeInfo = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = LineType },
                            writability = WritabilityKind.Local,
                        },
                        mutation = CollectionMutationKind.Add,
                        args = new Pointer[] { Line() },
                    },
                },
            };
            object?[] Lines(NeoScriptObject report)
            {
                scope["report"] = report;
                return (object?[])NSGetterEvaluator.EvaluatePointer(Key(Variable("report"), "Lines"), scope, ctx)!;
            }

            var reports = new NeoScriptObject[2];
            var sealedLines = new object?[2][];
            for (int run = 0; run < reports.Length; run++)
            {
                scope["report"] = reports[run] = (NeoScriptObject)NSGetterEvaluator.EvaluatePointer(Report(Literal(5, MemberKind.Int)), scope, ctx)!;
                scope["lines"] = NSGetterEvaluator.EvaluatePointer(Key(Variable("report"), "Lines"), scope, ctx);
                NeoScriptExecutor.Execute(client, add, scope, ctx);
                for (int index = 0; index < reports[run].SlotCount; index++)
                    Assert.IsNotInstanceOf<List<object?>>(reports[run].Slot(index), "The exit sealed the append buffer.");
                sealedLines[run] = Lines(reports[run]);
            }
            // The second run appended through the buffer the first returned.
            for (int run = 0; run < reports.Length; run++)
            {
                Assert.AreSame(sealedLines[run], Lines(reports[run]));
                Assert.AreEqual(2, sealedLines[run].Length);
                Assert.IsNotNull(sealedLines[run][1]);
            }
            Assert.AreNotSame(sealedLines[0][1], sealedLines[1][1]);
        }

        [TestCase(NeoScriptObject.InlineSlots + 1)]
        [TestCase(65)]
        public void WideTemporary_KeepsEverySlotApart(int width)
        {
            // Past InlineSlots the slots live in an array; past 64 so do their states.
            NeoClient client = BuildClient(wideMembers: width);
            int before = client.sessionValues.Count;
            ClassTypeInfo wideType = ClassType("class-wide");
            var fields = new List<FunctionClassConstructorField>();
            for (int index = 0; index < width; index += 2)
                fields.Add(Field($"W{index}", $"member-wide-{index}", Literal(index * 10, MemberKind.Int)));
            var wide = (NeoScriptObject)Evaluate(client, wideType, Construct(wideType, fields.ToArray()))!;
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var scope = new Dictionary<string, object?> { ["wide"] = wide };
            int Read(int index) => Convert.ToInt32(NSGetterEvaluator.EvaluatePointer(Key(Variable("wide"), $"W{index}"), scope, ctx));

            for (int index = 0; index < width; index++)
                Assert.AreEqual(index % 2 == 0 ? index * 10 : index, Read(index), $"W{index}");
            Assert.IsNull(wide.attachedId);
            Assert.AreEqual(before, client.sessionValues.Count, "Nothing needed a row.");

            string id = NSGetterEvaluator.FindRowIdByReference(wide, ctx)!;
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, id, out ObjectMemberValue? row));
            for (int index = 0; index < width; index += 2)
            {
                Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, row!.value![$"W{index}"], out NumberMemberValue? stored), $"W{index}");
                Assert.AreEqual(index * 10, Convert.ToInt32(stored!.BoxedValue), $"W{index}");
            }
            for (int index = 0; index < width; index++)
                Assert.AreEqual(index % 2 == 0 ? index * 10 : index, Read(index), $"W{index} after attaching");
        }

        [Test]
        public void DetachedAddFallbackRetainsOwnerAcrossArgumentSideEffects(
            [Values(false, true)] bool alias,
            [Values(false, true)] bool materialize,
            [Values(false, true)] bool deferred)
        {
            var change = new FunctionMember
            {
                id = "change-detached-receiver",
                name = "ChangeDetachedReceiver",
                projectId = ProjectId,
                kind = MemberKind.Function,
                Modifier = NeoMemberModifierKind.Static,
                returnTypeInfo = LineType,
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                Dispatch = deferred ? NeoFunctionDispatchKind.Asynchronous : NeoFunctionDispatchKind.Synchronous,
            };
            NeoClient client = BuildClient(extraMember: change);
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var scope = new NeoScriptScope();
            scope["report"] = NSGetterEvaluator.EvaluatePointer(Report(Literal(5, MemberKind.Int)), scope, ctx);
            scope.TryGetValue("report", out object? originalValue);
            var original = (NeoScriptObject)originalValue!;
            scope["lines"] = NSGetterEvaluator.EvaluatePointer(Key(Variable("report"), "Lines"), scope, ctx);
            object? replacement = NSGetterEvaluator.EvaluatePointer(Report(Literal(7, MemberKind.Int)), scope, ctx);
            var storedLine = (NeoScriptObject)NSGetterEvaluator.EvaluatePointer(Line(), scope, ctx)!;
            NSGetterEvaluator.AttachDetached(storedLine, ctx);
            TestLine storedView = NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass(
                client, NSGetterEvaluator.ForwardDetached(storedLine, ctx), true, null,
                TestLine.CreateWritable, TestLine.CreateDetached);
            object? ChangeReceiver()
            {
                if (materialize)
                {
                    NSGetterEvaluator.AttachDetached(original, ctx);
                    return NSGetterEvaluator.EvaluatePointer(Line(), scope, ctx);
                }
                scope["report"] = replacement;
                scope["lines"] = NSGetterEvaluator.EvaluatePointer(Key(Variable("report"), "Lines"), scope, ctx);
                return storedView;
            }
            NeoDeferredFunctionBase? pending = null;
            object? argument = null;
            if (deferred)
                client.RegisterDeferredNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    [change.id] = (_, _, _, _, handle) =>
                    {
                        argument = ChangeReceiver();
                        pending = handle;
                    },
                });
            else
                client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    [change.id] = (_, _, _, _) => ChangeReceiver(),
                });
            NeoScriptExecutionResult execution = NeoScriptExecutor.Execute(client, new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                instructions = new Instruction[]
                {
                    new CollectionCallInstruction
                    {
                        type = InstructionKind.CollectionCall, mutation = CollectionMutationKind.Add,
                        target = new WriteTarget
                        {
                            pointer = alias ? Variable("lines") : Key(Variable("report"), "Lines"),
                            typeInfo = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = LineType },
                            writability = WritabilityKind.Local,
                        },
                        args = new Pointer[]
                        {
                            new CallFunctionPointer
                            {
                                type = PointerKind.CallFunction, memberId = change.id,
                                receiver = CallReceiver.Static(change.id), args = Array.Empty<Pointer>(),
                                callSiteId = "change-detached-receiver-call",
                            },
                        },
                    },
                },
            }, scope, ctx, deferred ? NeoScriptExecutionOptions.ForDirectFunction(client) : null);
            if (deferred)
            {
                Assert.IsTrue(execution.IsPaused);
                bool settled = false;
                execution.WhenDeferredSettled(_ => settled = true, error => throw error);
                pending!.StateCore.Complete(argument);
                Assert.IsTrue(settled);
            }
            scope["original"] = original;
            Assert.AreEqual(2, ((object?[])NSGetterEvaluator.EvaluatePointer(Key(Variable("original"), "Lines"), scope, ctx)!).Length);
            Assert.AreEqual(materialize ? 2 : 1, ((object?[])NSGetterEvaluator.EvaluatePointer(Key(Variable("report"), "Lines"), scope, ctx)!).Length);
        }

        private static TestReport ReadReport(NeoClient client, object? result) =>
            ReadReport(client, result, out _);

        private static TestReport ReadReport(NeoClient client, object? result, out object? value)
        {
            value = result;
            return NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass(
                client,
                result,
                true,
                null,
                TestReport.CreateWritable,
                TestReport.CreateDetached);
        }

        private static readonly ClassTypeInfo LineType = ClassType("class-line");
        private static readonly ClassTypeInfo ReportType = ClassType("class-report");
        private static readonly ClassTypeInfo PickType = ClassType("class-pick");

        /// <summary><c>return new Report { Total = 5, Lines = [new Line { Score = 3, Label = "a" }] };</c></summary>
        private static object? EvaluateReport(NeoClient client)
        {
            object? result = Evaluate(client, ReportType, Report(Literal(5, MemberKind.Int)));
            Assert.IsInstanceOf<NeoScriptObject>(result);
            return result;
        }

        /// <summary><c>new Line { Score = 3, Label = "a" }</c></summary>
        private static FunctionPointer Line() => Construct(
            LineType,
            Field("Score", "member-line-score", Literal(3, MemberKind.Int)),
            Field("Label", "member-line-label", Literal("a", MemberKind.String)));

        /// <summary><c>new Report { Total = total, Lines = [Line()] }</c></summary>
        private static FunctionPointer Report(Pointer total, Pointer? line = null) =>
            Construct(
                ReportType,
                Field("Total", "member-report-total", total),
                Field("Lines", "member-report-lines", new ListLiteralPointer
                {
                    type = PointerKind.ListLiteral,
                    typeInfo = new CollectionTypeInfo
                    {
                        type = MemberKind.List,
                        required = true,
                        entryTypeInfo = LineType,
                    },
                    entries = new Pointer[] { line ?? Line() },
                }));

        /// <summary><c>return value;</c></summary>
        private static object? Evaluate(NeoClient client, TypeInfo type, Pointer value, NeoValueOwnership ownership = NeoValueOwnership.Save) =>
            NSGetterEvaluator.Evaluate(
                new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = type,
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction { type = InstructionKind.Return, pointer = value },
                    },
                },
                new NSGetterEvaluator.Context(client, null, null, valueOwnership: ownership));

        private static ClassTypeInfo ClassType(string classId) => new()
        {
            type = MemberKind.Class,
            required = true,
            classId = classId,
        };

        private static FunctionPointer Construct(
            ClassTypeInfo type,
            params FunctionClassConstructorField[] fields) => new()
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = type,
                        fields = fields,
                    },
                },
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

        private static KeyOfPointer Key(Pointer receiver, string key) => new()
        {
            type = PointerKind.KeyOf,
            keyOf = new KeyOf
            {
                pointer = receiver,
                key = Literal(key, MemberKind.String),
            },
        };

        private static FunctionClassConstructorField Field(string key, string memberId, Pointer value) => new()
        {
            schemaKey = key,
            memberId = memberId,
            valuePointer = value,
        };

        private static ValuePointer Literal(object value, MemberKind kind) => new()
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = new PrimitiveTypeInfo { type = kind, required = true },
                value = JToken.FromObject(value),
            },
        };

        private static readonly PrimitiveTypeInfo IntType = new() { type = MemberKind.Int, required = true };

        private static Variable Parameter(string id, TypeInfo typeInfo) => new()
        {
            id = id,
            typeInfo = typeInfo,
            pointer = Variable(id),
        };

        /// <summary><c>this.Score</c></summary>
        private static KeyOfPointer ThisScore() => new()
        {
            type = PointerKind.KeyOf,
            keyOf = new KeyOf { pointer = Variable("__this__"), key = Literal("Score", MemberKind.String) },
            memberId = "member-line-score",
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

        private static NeoClient BuildClient(
            NeoMemberSelectionKind choiceSelection = NeoMemberSelectionKind.Single,
            bool choiceDefault = false,
            NeoMemberSelectionKind modeSelection = NeoMemberSelectionKind.Single,
            JsonMember? extraMember = null,
            int wideMembers = 0)
        {
            var roots = new[]
            {
                RootMember("root-assets", "Assets", NeoMemberStorage.Immutable, "value-assets"),
                RootMember("root-save", "Save", NeoMemberStorage.Save, "value-save"),
                RootMember("root-session", "Session", NeoMemberStorage.Session, "value-session"),
            };
            var members = new Dictionary<string, JsonMember>
            {
                ["member-report-total"] = new IntMember
                {
                    id = "member-report-total",
                    projectId = ProjectId,
                    name = "Total",
                    kind = MemberKind.Int,
                    Requirement = NeoMemberRequirementKind.Required,
                    defaultValue = new NumberMemberValueBase { value = 0 },
                },
                ["member-report-ok"] = new BoolMember
                {
                    id = "member-report-ok",
                    projectId = ProjectId,
                    name = "Ok",
                    kind = MemberKind.Bool,
                    Requirement = NeoMemberRequirementKind.Required,
                    defaultValue = new BoolMemberValueBase { value = true },
                },
                ["member-report-lines"] = new ListMember
                {
                    id = "member-report-lines",
                    projectId = ProjectId,
                    name = "Lines",
                    kind = MemberKind.List,
                    Requirement = NeoMemberRequirementKind.Required,
                    entryMemberId = "member-report-line",
                    defaultValue = new ArrayMemberValueBase { value = Array.Empty<string>() },
                },
                ["member-report-line"] = new ClassMember
                {
                    id = "member-report-line",
                    projectId = ProjectId,
                    name = "Line",
                    kind = MemberKind.Class,
                    Requirement = NeoMemberRequirementKind.Required,
                    DeclaredClassId = "class-line",
                },
                ["member-line-score"] = new IntMember
                {
                    id = "member-line-score",
                    projectId = ProjectId,
                    name = "Score",
                    kind = MemberKind.Int,
                    Requirement = NeoMemberRequirementKind.Required,
                    defaultValue = new NumberMemberValueBase { value = 0 },
                },
                ["member-line-label"] = new StringMember
                {
                    id = "member-line-label",
                    projectId = ProjectId,
                    name = "Label",
                    kind = MemberKind.String,
                    Requirement = NeoMemberRequirementKind.Required,
                    Format = NeoStringFormatKind.Plain,
                    defaultValue = new StringMemberValueBase { value = "" },
                },
            };
            // `int Doubled => this.Score * 2;` and `int Scaled(int factor) => this.Score * factor;` on Line.
            members["member-line-doubled"] = new NSPropertyMember
            {
                id = "member-line-doubled",
                projectId = ProjectId,
                name = "Doubled",
                kind = MemberKind.NSProperty,
                code = "return this.Score * 2;",
                getter = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = IntType,
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = Multiply(ThisScore(), Literal(2, MemberKind.Int)),
                        },
                    },
                },
                returnTypeInfo = IntType,
            };
            // `Report Summary => new Report { Total = this.Score, Lines = [new Line { Score = 3, Label = "a" }] };` on Line.
            members["member-line-summary"] = new NSPropertyMember
            {
                id = "member-line-summary",
                projectId = ProjectId,
                name = "Summary",
                kind = MemberKind.NSProperty,
                code = "return new Report { Total = this.Score, Lines = [new Line { Score = 3, Label = \"a\" }] };",
                getter = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = ReportType,
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = Report(Key(Variable("__this__"), "Score")),
                        },
                    },
                },
                returnTypeInfo = ReportType,
            };
            members["member-line-scaled"] = new NSFunctionMember
            {
                id = "member-line-scaled",
                projectId = ProjectId,
                name = "Scaled",
                kind = MemberKind.NSFunction,
                code = "return this.Score * factor;",
                returnTypeInfo = IntType,
                argumentTypes = new[] { new FunctionArgumentTypeInfo { name = "factor", type = MemberKind.Int, required = true } },
                Dispatch = NeoFunctionDispatchKind.Synchronous,
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        Parameter("__this__", LineType),
                        Parameter("__root__", ClassType("class-root")),
                        Parameter("__arg_0__", IntType),
                    },
                    typeInfo = IntType,
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = Multiply(ThisScore(), Variable("__arg_0__")),
                        },
                    },
                },
            };
            // `int Digits(int a, int b, int c, int d, int e) => Score * 100000 + a * 10000 + b * 1000 + c * 100 + d * 10 + e;`
            var digitArguments = new FunctionArgumentTypeInfo[5];
            var digitParameters = new Variable[7];
            var digitTerms = new Pointer[6];
            digitParameters[0] = Parameter("__this__", LineType);
            digitParameters[1] = Parameter("__root__", ClassType("class-root"));
            digitTerms[0] = Multiply(ThisScore(), Literal(100000, MemberKind.Int));
            for (int index = 0; index < digitArguments.Length; index++)
            {
                digitArguments[index] = new FunctionArgumentTypeInfo { name = $"d{index}", type = MemberKind.Int, required = true };
                digitParameters[index + 2] = Parameter($"__arg_{index}__", IntType);
                digitTerms[index + 1] = Multiply(Variable($"__arg_{index}__"), Literal((int)Math.Pow(10, 4 - index), MemberKind.Int));
            }
            members["member-line-digits"] = new NSFunctionMember
            {
                id = "member-line-digits",
                projectId = ProjectId,
                name = "Digits",
                kind = MemberKind.NSFunction,
                code = "return this.Score * 100000 + d0 * 10000 + d1 * 1000 + d2 * 100 + d3 * 10 + d4;",
                returnTypeInfo = IntType,
                argumentTypes = digitArguments,
                Dispatch = NeoFunctionDispatchKind.Synchronous,
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = digitParameters,
                    typeInfo = IntType,
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = new OperationPointer
                            {
                                type = PointerKind.Operation,
                                operation = new ArithmeticOperation
                                {
                                    type = OperationKind.Arithmetic,
                                    arithmetic = new ArithmeticOpInfo { type = ArithmeticOpKind.Addition, pointers = digitTerms },
                                },
                            },
                        },
                    },
                },
            };
            // `List<Line> StoredChoices => Assets.Choices;` on Line.
            var choicesType = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = LineType };
            members["member-line-stored-choices"] = new NSPropertyMember
            {
                id = "member-line-stored-choices",
                projectId = ProjectId,
                name = "StoredChoices",
                kind = MemberKind.NSProperty,
                code = "return Assets.Choices;",
                getter = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = choicesType,
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = new ReferencePointer { type = PointerKind.Reference, valueId = "value-choices" },
                        },
                    },
                },
                returnTypeInfo = choicesType,
            };
            // `class Pick { Line Choice; Mode Mode = .A; }`, Choice a lookup into an asset list of lines.
            members["member-choices"] = new ListMember
            {
                id = "member-choices",
                projectId = ProjectId,
                name = "Choices",
                kind = MemberKind.List,
                entryMemberId = "member-report-line",
                valueId = "value-choices",
            };
            members["member-pick-choice"] = new LookupMember
            {
                id = "member-pick-choice",
                projectId = ProjectId,
                name = "Choice",
                kind = MemberKind.Lookup,
                Requirement = NeoMemberRequirementKind.Required,
                collectionMemberId = "member-choices",
                collectionValueId = "value-choices",
                Selection = choiceSelection,
                defaultValue = choiceDefault
                    ? new ArrayMemberValueBase { value = new[] { "line-a" } }
                    : null,
            };
            members["member-pick-mode"] = new EnumMember
            {
                id = "member-pick-mode",
                projectId = ProjectId,
                name = "Mode",
                kind = MemberKind.Enum,
                Requirement = NeoMemberRequirementKind.Required,
                enumId = "enum-mode",
                Selection = modeSelection,
                defaultValue = new ArrayMemberValueBase { value = new[] { "option-a" } },
            };
            foreach (ClassMember root in roots)
                members[root.id] = root;
            if (extraMember is not null)
                members[extraMember.id] = extraMember;
            var data = new ProjectData
            {
                project = new Project
                {
                    id = ProjectId,
                    name = "Detached views",
                    rootAssetsMemberId = "root-assets",
                    rootSaveFileMemberId = "root-save",
                    rootSessionMemberId = "root-session",
                },
                members = members,
                values = new Dictionary<string, MemberValue>
                {
                    ["value-assets"] = RootValue("value-assets"),
                    ["value-save"] = RootValue("value-save"),
                    ["value-session"] = RootValue("value-session"),
                    ["value-choices"] = new ArrayMemberValue { id = "value-choices", value = new[] { "line-a" } },
                    ["line-a"] = new ObjectMemberValue
                    {
                        id = "line-a",
                        classId = "class-line",
                        value = new Dictionary<string, string>
                        {
                            ["Score"] = "line-a-score",
                            ["Label"] = "line-a-label",
                        },
                    },
                    ["line-a-score"] = new NumberMemberValue { id = "line-a-score", value = 1 },
                    ["line-a-label"] = new StringMemberValue { id = "line-a-label", value = "asset line" },
                },
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    ["class-root"] = SchemaClass("class-root", "Root"),
                    ["class-report"] = SchemaClass(
                        "class-report",
                        "Report",
                        ("Total", "member-report-total"),
                        ("Ok", "member-report-ok"),
                        ("Lines", "member-report-lines")),
                    ["class-line"] = SchemaClass(
                        "class-line",
                        "Line",
                        ("Score", "member-line-score"),
                        ("Label", "member-line-label"),
                        ("Doubled", "member-line-doubled"),
                        ("StoredChoices", "member-line-stored-choices"),
                        ("Summary", "member-line-summary"),
                        ("Scaled", "member-line-scaled"),
                        ("Digits", "member-line-digits")),
                    ["class-pick"] = SchemaClass(
                        "class-pick",
                        "Pick",
                        ("Choice", "member-pick-choice"),
                        ("Mode", "member-pick-mode")),
                },
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>
                {
                    ["enum-mode"] = new NeoCompose.Runtime.Json.Enum
                    {
                        id = "enum-mode",
                        projectId = ProjectId,
                        name = "Mode",
                        options = new Dictionary<string, EnumOption>
                        {
                            ["option-a"] = new EnumOption { text = "A" },
                            ["option-b"] = new EnumOption { text = "B" },
                        },
                        optionKeyOrder = new List<string> { "option-a", "option-b" },
                    },
                },
            }.WithUserRoot();
            // class Wide { int W0 = 0; int W1 = 1; ... }
            var wideSchema = new (string key, string memberId)[wideMembers];
            for (int index = 0; index < wideMembers; index++)
            {
                string memberId = $"member-wide-{index}";
                members[memberId] = new IntMember
                {
                    id = memberId,
                    projectId = ProjectId,
                    name = $"W{index}",
                    kind = MemberKind.Int,
                    Requirement = NeoMemberRequirementKind.Required,
                    defaultValue = new NumberMemberValueBase { value = index },
                };
                wideSchema[index] = ($"W{index}", memberId);
            }
            if (wideMembers > 0)
                data.classes["class-wide"] = SchemaClass("class-wide", "Wide", wideSchema);
            return NeoTestSaveStack.ClientFromSchema(data);
        }

        private static ClassMember RootMember(string id, string name, NeoMemberStorage storage, string valueId) => new()
        {
            id = id,
            projectId = ProjectId,
            name = name,
            kind = MemberKind.Class,
            Requirement = NeoMemberRequirementKind.Required,
            DeclaredClassId = "class-root",
            Storage = storage,
            valueId = valueId,
        };

        private static ObjectMemberValue RootValue(string id) => new()
        {
            id = id,
            classId = "class-root",
            value = new Dictionary<string, string>(),
        };

        private static NeoSchemaClass SchemaClass(string id, string name, params (string key, string memberId)[] schema)
        {
            var entries = new Dictionary<string, string>();
            foreach (var (key, memberId) in schema)
                entries[key] = memberId;
            return new NeoSchemaClass
            {
                id = id,
                projectId = ProjectId,
                name = name,
                schema = entries,
            };
        }

        /// <summary>The shape generated C# takes for <c>class Report</c>.</summary>
        private sealed class TestReport : NeoGeneratedClassValue
        {
            private TestReport(NeoClient client, NeoMemberClass node)
                : base(client, node, "class-report", false, node.ownership)
            {
            }

            private TestReport(NeoClient client, NeoDetachedValue value, bool isReadOnly)
                : base(client, value, isReadOnly)
            {
            }

            internal static TestReport CreateWritable(NeoClient client, NeoMemberClassWritable node) =>
                NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                    client,
                    node,
                    static (factoryClient, factoryNode) => new TestReport(factoryClient, factoryNode));

            internal static TestReport CreateDetached(NeoClient client, NeoDetachedValue value, bool saved) =>
                new(client, value, !saved);

            public int Total
            {
                get
                {
                    if (TryReadDetached("Total", out object? detachedValue))
                        return Convert.ToInt32(detachedValue);
                    return NeoGeneratedTypesSupport.ReadInt(node.Get<NeoMemberInt>("Total"))
                        ?? throw new InvalidOperationException("Required int 'Total' has no value.");
                }
                set
                {
                    NeoGeneratedTypesSupport.SetValue(writableNode, "Total", NeoGeneratedTypesSupport.Value(value));
                }
            }

            public bool Ok
            {
                get
                {
                    if (TryReadDetached("Ok", out object? detachedValue))
                        return (bool)detachedValue!;
                    return node.Get<NeoMemberBool>("Ok").value?.value
                        ?? throw new InvalidOperationException("Required bool 'Ok' has no value.");
                }
            }

            public NeoList<TestLine> Lines
            {
                get
                {
                    if (TryReadDetached("Lines", out _))
                    {
                        if (TryGetDetachedView<NeoList<TestLine>>("Lines", out var detachedView))
                            return detachedView;
                        return DetachedList<TestLine>(
                            "Lines",
                            entry => NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass(client, entry, true, TestLine.Create, TestLine.CreateWritable, TestLine.CreateDetached),
                            (client, child) => TestLine.CreateWritable(client, (NeoMemberClassWritable)child),
                            item => NeoGeneratedTypesSupport.ValueReference(item));
                    }
                    var memberNode = writableNode.Get<NeoMemberListWritable>("Lines");
                    if (TryGetStoredView<NeoList<TestLine>>("Lines", memberNode, out var cached))
                        return cached;
                    return CacheStoredView("Lines", memberNode, new NeoList<TestLine>(
                        client,
                        memberNode,
                        () => writableNode.GetOrCreateCollection<NeoMemberListWritable>("Lines"),
                        (client, child) => TestLine.CreateWritable(client, (NeoMemberClassWritable)child),
                        item => NeoGeneratedTypesSupport.ValueReference(item)));
                }
            }
        }

        /// <summary>The shape generated C# takes for <c>class Line</c>.</summary>
        private sealed class TestLine : NeoGeneratedClassValue
        {
            private TestLine(NeoClient client, NeoMemberClass node)
                : base(client, node, "class-line", false, node.ownership)
            {
            }

            private TestLine(NeoClient client, NeoDetachedValue value, bool isReadOnly)
                : base(client, value, isReadOnly)
            {
            }

            internal static TestLine Create(NeoClient client, NeoMemberClass node) =>
                new(client, node);

            internal static TestLine CreateWritable(NeoClient client, NeoMemberClassWritable node) =>
                NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                    client,
                    node,
                    static (factoryClient, factoryNode) => new TestLine(factoryClient, factoryNode));

            internal static TestLine CreateDetached(NeoClient client, NeoDetachedValue value, bool saved) =>
                new(client, value, !saved);

            public int Score
            {
                get
                {
                    if (TryReadDetached("Score", out object? detachedValue))
                        return Convert.ToInt32(detachedValue);
                    return NeoGeneratedTypesSupport.ReadInt(node.Get<NeoMemberInt>("Score"))
                        ?? throw new InvalidOperationException("Required int 'Score' has no value.");
                }
            }

            public string Label
            {
                get
                {
                    if (TryReadDetached("Label", out object? detachedValue))
                        return (string)detachedValue!;
                    return node.Get<NeoMemberString>("Label").value?.value
                        ?? throw new InvalidOperationException("Required string 'Label' has no value.");
                }
            }

            public int Doubled
            {
                get
                {
                    var result = ComputeProperty("Doubled");
                    if (!result.ok)
                        throw new InvalidOperationException(result.error ?? "NSProperty evaluation failed.");
                    return Convert.ToInt32(result.value);
                }
            }

            public object? StoredChoices => ComputeProperty("StoredChoices").value;

            public int Scaled(int factor) => Convert.ToInt32(InvokeFunction("Scaled", (object?)factor));

            public int Digits(int a, int b, int c, int d, int e) =>
                Convert.ToInt32(InvokeFunction("Digits", new object?[] { a, b, c, d, e }));
        }

        private sealed class TestPick : NeoGeneratedClassValue
        {
            private TestPick(NeoClient client, NeoMemberClass node)
                : base(client, node, "class-pick", false, node.ownership)
            {
            }

            private TestPick(NeoClient client, NeoDetachedValue value, bool isReadOnly)
                : base(client, value, isReadOnly)
            {
            }

            internal static TestPick CreateWritable(NeoClient client, NeoMemberClassWritable node) =>
                NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                    client,
                    node,
                    static (factoryClient, factoryNode) => new TestPick(factoryClient, factoryNode));

            internal static TestPick CreateDetached(NeoClient client, NeoDetachedValue value, bool saved) =>
                new(client, value, !saved);

            public TestLine Choice
            {
                get
                {
                    if (TryReadDetachedLookup("Choice", out NeoMember? detachedSelection))
                        return TestLine.Create(client, (NeoMemberClass)detachedSelection!);
                    return TestLine.Create(client, (NeoMemberClass)node.Get<NeoMemberLookup>("Choice").GetFirstSelected()!);
                }
            }
        }
    }
}
