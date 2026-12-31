// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Runs each static <c>Probe</c> function of
    /// <c>evaluator-parity-source.json</c> three times on one client and
    /// compares every result with the value the TypeScript runtime pinned.
    /// Each case is a small program aimed at one evaluator fast path: the
    /// second and third runs go through the per-site caches the first run
    /// warmed. The CLI compiled <c>evaluator-parity-export.json</c> from
    /// that source.
    /// </summary>
    public sealed class NeoScriptEvaluatorParityTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";
        private const int Runs = 3;

        private const string Issues = "https://github.com/ryanbliss/neo-compose-dotnet/issues/";

        /// <summary>
        /// Cases that fail because of a runtime bug that predates them, each
        /// with the issue that tracks it. A listed case is reported as skipped.
        /// </summary>
        private static readonly Dictionary<string, string> KnownFailures = new(StringComparer.Ordinal)
        {
            // A delegate throws after its stored receiver is removed from its list.
            ["BkMgStoreStaticListRemoveItem"] = Issues + "697",
        };

        // CsDoCtorLocalList and the DisposeMidRun functions take a parameter, so
        // the source pins no return for them and each runs in its own test.
        public static IEnumerable<TestCaseData> Cases()
        {
            JObject source = NeoScriptProbeFixture.Source(Path.Combine(PackageRoot, "evaluator-parity-source.json"));
            foreach (JProperty pinned in source["returns"]!.Children<JProperty>())
            {
                var data = new TestCaseData(pinned.Name, pinned.Value.ToObject<object>()).SetName(pinned.Name);
                if (KnownFailures.TryGetValue(pinned.Name, out string? reason))
                    data.Ignore(reason);
                yield return data;
            }
        }

        [Test]
        public void ClosedClientIsCollectedAfterEveryCase()
        {
            var names = new List<string>();
            foreach (JProperty pinned in NeoScriptProbeFixture.Source(Path.Combine(PackageRoot, "evaluator-parity-source.json"))["returns"]!.Children<JProperty>())
            {
                if (!KnownFailures.ContainsKey(pinned.Name))
                    names.Add(pinned.Name);
            }
            Assert.That(
                NeoScriptProbeFixture.HeldAfterClose(
                    Path.Combine(PackageRoot, "evaluator-parity-export.json"),
                    Path.Combine(PackageRoot, "evaluator-parity-export.locale.json"),
                    names),
                Is.False);
        }

        // Each logs every element, and the debug sink disposes the client at
        // the last. The rest of the run must not park anything that keeps it.
        // The count's next advance checks its client, so that run fails.
        [TestCase("DisposeMidRunLoop", false)]
        [TestCase("DisposeMidRunCount", true)]
        public void ClientDisposedMidRunIsCollected(string name, bool runFails)
        {
            if (runFails)
                LogAssert.Expect(LogType.Exception, new Regex("ObjectDisposedException"));
            Assert.That(HeldAfterDisposedMidRun(() => RunAndDisposeMidRun(name)), Is.False);
        }

        // Two clients share the IR. The first parks a loop state over a
        // stored list, which keeps that client. The second runs the same
        // loop over a local list and disposes the first at its last element.
        // The state the second parks must not keep the first.
        [Test]
        public void ClientDisposedDuringAnotherClientsRunIsCollected()
        {
            var survivor = new StrongBox<NeoClient?>();
            try
            {
                Assert.That(HeldAfterDisposedMidRun(() => RunAndDisposeOtherMidRun("DisposeOtherLoop", survivor)), Is.False);
                Assert.IsFalse(survivor.Value!.IsDisposed);
            }
            finally
            {
                survivor.Value?.Dispose();
            }
        }

        /// <summary>
        /// Runs <paramref name="run"/> on a worker thread and checks the client
        /// it returns while that thread still lives: a thread-static slot dies
        /// with its thread, so a temporary stack alone would hide a parked count.
        /// </summary>
        private static bool HeldAfterDisposedMidRun(Func<WeakReference> run)
        {
            WeakReference? closed = null;
            ExceptionDispatchInfo? failure = null;
            using var ran = new ManualResetEventSlim();
            using var checkedClient = new ManualResetEventSlim();
            var worker = new Thread(() =>
            {
                try
                {
                    closed = run();
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                }
                ran.Set();
                checkedClient.Wait();
            });
            worker.Start();
            ran.Wait();
            try
            {
                failure?.Throw();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                return closed!.IsAlive;
            }
            finally
            {
                checkedClient.Set();
                worker.Join();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference RunAndDisposeMidRun(string name)
        {
            NeoClient client = NeoScriptProbeFixture.Client(
                Path.Combine(PackageRoot, "evaluator-parity-export.json"),
                Path.Combine(PackageRoot, "evaluator-parity-export.locale.json"));
            NeoMemberNSFunction function = NeoScriptProbeFixture.Function(client, name);
            bool dispose = false;
            client.ScriptDebugSink = debug =>
            {
                if (dispose && debug.Message == "3")
                    client.Dispose();
            };
            // A first run warms the caches the disposing run then goes through.
            function.InvokeStatic(1);
            dispose = true;
            try
            {
                function.InvokeStatic(1);
            }
            catch (Exception)
            {
                // A run whose client went away may fail. Only what it leaves behind is under test.
            }
            Assert.IsTrue(client.IsDisposed, $"{name} never logged its last element");
            return new WeakReference(client);
        }

        /// <summary>
        /// Runs <paramref name="name"/> twice on one client with a positive
        /// argument, then once on a second client with zero, whose debug sink
        /// disposes the first at the last element. Returns the first client
        /// and leaves the second in <paramref name="survivor"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference RunAndDisposeOtherMidRun(string name, StrongBox<NeoClient?> survivor)
        {
            NeoClient? first = NeoScriptProbeFixture.Client(
                Path.Combine(PackageRoot, "evaluator-parity-export.json"),
                Path.Combine(PackageRoot, "evaluator-parity-export.locale.json"));
            NeoClient second = NeoScriptProbeFixture.Client(
                Path.Combine(PackageRoot, "evaluator-parity-export.json"),
                Path.Combine(PackageRoot, "evaluator-parity-export.locale.json"));
            survivor.Value = second;
            NeoMemberNSFunction stored = NeoScriptProbeFixture.Function(first, name);
            NeoMemberNSFunction local = NeoScriptProbeFixture.Function(second, name);
            Member function = first.members.Values.Single(member => member is NSFunctionMember && member.name == name);
            Assert.AreSame(function, second.members[function.id], $"{name} is not one parsed function shared by both clients");
            // The second run reads the list from committed rows and parks it.
            stored.InvokeStatic(1);
            stored.InvokeStatic(1);
            var closed = new WeakReference(first);
            // The sink reads the captured variable, so clearing it below
            // drops the sink's reference to the first client.
            second.ScriptDebugSink = debug =>
            {
                if (debug.Message == "3")
                    first?.Dispose();
            };
            local.InvokeStatic(0);
            Assert.IsTrue(first.IsDisposed, $"{name} never logged its last element");
            second.ScriptDebugSink = null;
            first = null;
            return closed;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SharedListenerDispatchesOnEachOwnerWithoutChangingItsDeclaration(bool native)
        {
            string path = Path.Combine(PackageRoot, "evaluator-parity-export.json");
            var data = native ? NeoTestExport.Read(File.ReadAllText(path)) : NeoTestExport.ReadShared(path);
            var item = data.classes.Values.Single(c => c.name == "BkItem");
            var derived = data.classes.Values.Single(c => c.name == "BkItem2");
            if (native)
            {
                FunctionMember Method(string id, string? parent) => new()
                {
                    id = id,
                    name = "Native",
                    projectId = data.project.id,
                    kind = MemberKind.Function,
                    Modifier = NeoMemberModifierKind.Virtual,
                    extendsMemberId = parent,
                    returnTypeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true },
                    argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                    Dispatch = NeoFunctionDispatchKind.Synchronous,
                };
                data.members["base-native"] = Method("base-native", null);
                data.members["derived-native"] = Method("derived-native", "base-native");
                item.schema["Native"] = "base-native";
                derived.schema["Native"] = "derived-native";
            }
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false,
                localization: NeoTestExport.Localization(data, Path.Combine(PackageRoot, "evaluator-parity-export.locale.json")));
            if (native)
                client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    ["base-native"] = (_, _, _, _) => 2,
                    ["derived-native"] = (_, _, _, _) => 108,
                });
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            string declared = item.schema[native ? "Native" : "W"];
            var listener = new NeoDelegateValue { memberId = declared };
            object Owner(string classId)
            {
                string valueId = classId + "-value";
                client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = valueId, value = 7 });
                var row = new ObjectMemberValue { id = classId + "-owner", classId = classId, value = new() { ["V"] = valueId } };
                client.SetWritableValue(NeoValueOwnership.Session, row);
                return NSGetterEvaluator.UnwrapRow(row, ctx, NeoValueOwnership.Session)!;
            }
            object plain = Owner(item.id);
            object special = Owner(derived.id);
            object?[] args = native ? Array.Empty<object?>() : new object?[] { 1d };
            object? Invoke(object owner) => NSGetterEvaluator.InvokeDelegate(listener, args, ctx, owner);

            Assert.AreEqual(2, Invoke(plain));
            var baseTarget = listener.resolvedTarget;
            Assert.AreEqual(108, Invoke(special));
            var overrideTarget = listener.resolvedTarget;
            Assert.AreNotSame(baseTarget, overrideTarget);
            Assert.AreEqual(2, Invoke(plain));
            Assert.AreSame(baseTarget, listener.resolvedTarget);
            Assert.AreEqual(108, Invoke(special));
            Assert.AreSame(overrideTarget, listener.resolvedTarget);
            var second = new NeoDelegateValue { memberId = declared };
            Assert.AreEqual(108, NSGetterEvaluator.InvokeDelegate(second, args, ctx, special));
            Assert.AreSame(overrideTarget, second.resolvedTarget);
            Assert.AreEqual(declared, listener.memberId);
        }

        [Test]
        public void ConstructorAddsItselfToALocalList()
        {
            using NeoClient client = NeoScriptProbeFixture.Client(
                Path.Combine(PackageRoot, "evaluator-parity-export.json"),
                Path.Combine(PackageRoot, "evaluator-parity-export.locale.json"));
            NeoMemberNSFunction function = NeoScriptProbeFixture.Function(client, "CsDoCtorLocalList");
            for (int run = 1; run <= Runs; run++)
                Assert.AreEqual(14266, function.InvokeStatic(0), $"run {run} of {Runs}");
        }

        [TestCaseSource(nameof(Cases))]
        public void CaseReturnsItsPinnedValueOnEveryRun(string name, object? expected)
        {
            using NeoClient client = NeoScriptProbeFixture.Client(
                Path.Combine(PackageRoot, "evaluator-parity-export.json"),
                Path.Combine(PackageRoot, "evaluator-parity-export.locale.json"));
            NeoMemberNSFunction function = NeoScriptProbeFixture.Function(client, name);
            object?[] none = Array.Empty<object?>();
            for (int run = 1; run <= Runs; run++)
            {
                object? actual;
                try
                {
                    actual = function.InvokeStatic(none);
                }
                catch (Exception error)
                {
                    Assert.Fail($"{name} run {run} of {Runs} threw: {error}");
                    return;
                }
                Assert.AreEqual(expected, actual, $"{name} run {run} of {Runs}");
            }
        }
    }
}
