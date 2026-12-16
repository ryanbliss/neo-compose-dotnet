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
            // A list changed through a function parameter does not stop the caller's enumeration.
            ["CsQyMutSourceAny"] = Issues + "693",
            ["CsQyMutSourceCount"] = Issues + "693",
            ["CsQyMutSourceWhereCount"] = Issues + "693",
            ["CsQyMutSourceFirst"] = Issues + "693",
            ["CsLsForeachAddViaCall"] = Issues + "693",

            // A variable holding a field's list follows the field after the field is replaced.
            ["CsSdHeldAcrossReplace"] = Issues + "694",
            ["TrSlotTupleReplace"] = Issues + "694",
            ["TrSlotLocalReplace"] = Issues + "694",
            ["TrSlotListOfReplace"] = Issues + "694",
            // A local list stored into a static field becomes a copy.
            ["rvopusAddKeepsSelf"] = Issues + "694",
            ["rvopus2StaticSwap"] = Issues + "694",

            // An index write to a local list filled from a stored enum set reverts when the list grows.
            ["EsListSlotWriteAfterForeach"] = Issues + "695",

            // A method group taken in a base class method does not dispatch to the override.
            ["BkMgDetachedLoopVirtual"] = Issues + "696",
            ["BkMgStoredLoopVirtual"] = Issues + "696",
            ["BkMgThisGrab"] = Issues + "696",
            ["BkMgThisGrabDetached"] = Issues + "696",
            ["BkMgStoreStaticList"] = Issues + "696",
            ["BkMgDictOfGroups"] = Issues + "696",

            // A delegate throws after its stored receiver is removed from its list.
            ["BkMgStoreStaticListRemoveItem"] = Issues + "697",
        };

        // CsDoCtorLocalList takes a parameter, so the source pins no return for
        // it and it never runs here: it overflows the stack (issue 698). The
        // DisposeMidRun functions take one too and run only in their own test.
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
