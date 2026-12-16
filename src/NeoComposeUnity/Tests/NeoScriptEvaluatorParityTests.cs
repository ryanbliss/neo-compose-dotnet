// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using NeoCompose.Runtime;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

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
        // it and it never runs here: it overflows the stack (issue 698).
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
